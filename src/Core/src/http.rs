//! Bounded HTTP/1.1 helpers. No system proxy, ambient trust root or redirect.
use crate::{
    identity::{self, Identity, PeerProtocol},
    model::*,
    store::Store,
};
use anyhow::{Context, Result, bail, ensure};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use bytes::Bytes;
use http_body_util::{BodyExt, Full, Limited};
use hyper::{Request, Response, StatusCode, body::Incoming, client::conn::http1};
use hyper_util::rt::TokioIo;
use rustls::{ClientConfig, pki_types::ServerName};
use serde::Deserialize;
use serde_json::json;
use std::{
    net::{IpAddr, SocketAddr},
    sync::Arc,
    time::Duration,
};
use tokio::{
    io::{AsyncRead, AsyncWrite},
    net::TcpStream,
    time::timeout,
};
use tokio_rustls::{TlsAcceptor, TlsConnector, client::TlsStream};
use tokio_tungstenite::{
    WebSocketStream, client_async_with_config,
    tungstenite::{Error, client::IntoClientRequest, protocol::WebSocketConfig},
};
use url::{Host, Position, Url};

pub trait Duplex: AsyncRead + AsyncWrite + Send + Unpin {}
impl<T: AsyncRead + AsyncWrite + Send + Unpin> Duplex for T {}
pub type Tunnel = Box<dyn Duplex>;
pub(crate) type Secure = TlsStream<TcpStream>;
pub type Control = WebSocketStream<Secure>;

pub fn authority(url: &Url) -> &str {
    &url[Position::BeforeHost..Position::AfterPort]
}

pub(crate) async fn connect(
    url: &Url,
    config: Arc<ClientConfig>,
) -> Result<(Secure, Option<SocketAddr>)> {
    let connection = connect_alpn(url, config).await?;
    ensure!(
        connection.0.get_ref().1.alpn_protocol() == Some(&b"http/1.1"[..]),
        "center_protocol"
    );
    Ok(connection)
}

pub(crate) async fn connect_alpn(
    url: &Url,
    config: Arc<ClientConfig>,
) -> Result<(Secure, Option<SocketAddr>)> {
    let host = match url.host().context("invalid_endpoint")? {
        Host::Domain(d) => d.to_string(),
        Host::Ipv4(ip) => ip.to_string(),
        Host::Ipv6(ip) => ip.to_string(),
    };
    let (socket, alternate) = crate::dial::tcp(
        &host,
        url.port_or_known_default().context("invalid_endpoint")?,
    )
    .await?;
    Ok((secure_socket(socket, host, config).await?, alternate))
}

async fn secure_socket(
    socket: TcpStream,
    host: String,
    config: Arc<ClientConfig>,
) -> Result<Secure> {
    let name = ServerName::try_from(host)?;
    socket.set_nodelay(true)?;
    let stream = TlsConnector::from(config)
        .connect(name, socket)
        .await
        .map_err(|e| {
            // A reset/EOF while the service is restarting conveys no signed
            // decision. Certificate and TLS protocol failures remain fatal.
            let name = match e.kind() {
                std::io::ErrorKind::ConnectionAborted
                | std::io::ErrorKind::ConnectionReset
                | std::io::ErrorKind::UnexpectedEof
                | std::io::ErrorKind::BrokenPipe
                | std::io::ErrorKind::TimedOut
                | std::io::ErrorKind::NotConnected => "center_unreachable",
                _ => "center_tls",
            };
            anyhow::Error::new(e).context(name)
        })?;
    Ok(stream)
}

// The socket is bound to the actual TCP listener port, with the destination
// fixed to the negotiated control endpoint. Never follow a redirect.
pub(crate) async fn observed_tcp(
    socket: TcpStream,
    endpoint: &str,
    identity: &Identity,
) -> Result<SocketAddr> {
    let url = identity::https(endpoint)?;
    let host = url.host().context("invalid_endpoint")?;
    let host = match host {
        Host::Domain(d) => d.to_string(),
        Host::Ipv4(ip) => ip.to_string(),
        Host::Ipv6(ip) => ip.to_string(),
    };
    let io = secure_socket(socket, host, identity.center.clone()).await?;
    ensure!(
        io.get_ref().1.alpn_protocol() == Some(&b"http/1.1"[..]),
        "center_protocol"
    );
    let request = Request::get("/v1/path/tcp")
        .header("Host", authority(&url))
        .header("Connection", "close")
        .body(Full::new(Bytes::new()))?;
    let res = call(io, request).await?;
    ensure!(res.status() == StatusCode::NO_CONTENT, "center_protocol");
    Ok(res
        .headers()
        .get("Awa-Observed-Tcp")
        .context("center_protocol")?
        .to_str()?
        .parse()?)
}

pub async fn call(
    io: impl Duplex + 'static,
    req: Request<Full<Bytes>>,
) -> Result<Response<Incoming>> {
    let (mut send, connection) = http1::Builder::new()
        .max_buf_size(32 * 1024)
        .handshake(TokioIo::new(io))
        .await?;
    tokio::spawn(async move {
        let _ = connection.with_upgrades().await;
    });
    Ok(send.send_request(req).await?)
}

pub async fn limited(res: Response<Incoming>, limit: usize) -> Result<Bytes> {
    Ok(Limited::new(res.into_body(), limit)
        .collect()
        .await
        .map_err(|_| anyhow::anyhow!("invalid_response"))?
        .to_bytes())
}

#[derive(Deserialize)]
struct Enrollment {
    id: String,
    issuer: String,
    certificate: String,
    expires: u64,
}

pub async fn enroll(
    store: &Store,
    name: &str,
    id: &str,
    invitation: &Invitation,
    expected: &str,
) -> Result<Membership> {
    let instance = invitation.fingerprint()?;
    ensure!(
        is_hex(expected, 64) && expected == instance,
        "instance_mismatch"
    );
    let url = identity::https(&invitation.endpoint)?;
    let key = store.key()?;
    let csr = rcgen::CertificateParams::new(Vec::<String>::new())?.serialize_request(&key)?;
    let body = json!({"name":name, "token":invitation.token,"csr":STANDARD.encode(csr.der())});
    let req = Request::post("/v1/enroll")
        .header("Host", authority(&url))
        .header("Content-Type", "application/json")
        .body(Full::new(Bytes::from(serde_json::to_vec(&body)?)))?;
    let operation = async {
        let (wire, _) = connect(&url, identity::bootstrap(&invitation.root)?).await?;
        let res = call(wire, req).await.context("center_unreachable")?;
        match res.status() {
            StatusCode::OK => {}
            StatusCode::FORBIDDEN => bail!("invite_rejected"),
            StatusCode::TOO_MANY_REQUESTS => bail!("rate_limited"),
            _ => bail!("center_protocol"),
        }
        let info: Enrollment =
            serde_json::from_slice(&limited(res, 8192).await?).context("center_protocol")?;
        ensure!(id == info.id && info.expires > now(), "identity_mismatch");
        let membership = Membership {
            endpoint: invitation.endpoint.clone(),
            root: invitation.root.clone(),
            issuer: info.issuer,
            certificate: info.certificate,
            instance,
            expires: info.expires,
        };
        identity::validate_issued(&membership).context("invalid_certificate")?;
        Identity::build(store, id, &membership).context("identity_mismatch")?;
        Ok(membership)
    };
    timeout(Duration::from_secs(10), operation)
        .await
        .context("center_timeout")?
}

/// Verify a new address under this instance's root without presenting a
/// client certificate, an invitation, or session headers. No redirects.
pub async fn check_move(
    previous: &Membership,
    endpoint: &str,
    fingerprint: &str,
) -> Result<String> {
    ensure!(previous.instance == fingerprint, "instance_mismatch");
    let url = identity::https(endpoint)?;
    ensure!(
        url != identity::https(&previous.endpoint)?,
        "endpoint_unchanged"
    );
    let req = Request::get("/healthz")
        .header("Host", authority(&url))
        .body(Full::new(Bytes::new()))?;
    let operation = async {
        let (wire, _) = connect(&url, identity::bootstrap(&previous.root)?).await?;
        let res = call(wire, req).await.context("center_unreachable")?;
        ensure!(res.status() == StatusCode::NO_CONTENT, "center_protocol");
        Ok(format!("https://{}", authority(&url)))
    };
    timeout(Duration::from_secs(8), operation)
        .await
        .context("center_timeout")?
}

pub async fn renew(identity: &Identity, previous: &Membership, id: &str) -> Result<Membership> {
    let url = identity::https(&previous.endpoint)?;
    let req = Request::post("/v1/renew")
        .header("Host", authority(&url))
        .body(Full::new(Bytes::new()))?;
    let operation = async {
        let (wire, _) = connect(&url, identity.center.clone()).await?;
        let res = call(wire, req).await.context("center_unreachable")?;
        match res.status() {
            StatusCode::OK => {}
            StatusCode::FORBIDDEN | StatusCode::UNAUTHORIZED => bail!("renewal_refused"),
            StatusCode::TOO_MANY_REQUESTS => bail!("rate_limited"),
            _ => bail!("center_protocol"),
        }
        let info: Enrollment =
            serde_json::from_slice(&limited(res, 8192).await?).context("center_protocol")?;
        ensure!(
            info.id == id
                && info.issuer == previous.issuer
                && info.expires >= previous.expires
                && info.expires > now(),
            "identity_mismatch"
        );
        Ok(Membership {
            certificate: info.certificate,
            expires: info.expires,
            ..previous.clone()
        })
    };
    timeout(Duration::from_secs(8), operation)
        .await
        .context("center_timeout")?
}

pub struct Routes {
    pub local: IpAddr,
    pub remote: SocketAddr,
    pub alternate: Option<(IpAddr, SocketAddr)>,
    pub tcp_observer: bool,
}

// UDP connect performs local route selection without sending a packet.
pub(crate) fn route_for(addr: SocketAddr) -> Option<(IpAddr, SocketAddr)> {
    let socket = std::net::UdpSocket::bind(if addr.is_ipv4() {
        "0.0.0.0:0"
    } else {
        "[::]:0"
    })
    .ok()?;
    socket.connect(addr).ok()?;
    Some((socket.local_addr().ok()?.ip(), addr))
}

pub async fn control(identity: &Identity, endpoint: &str, run: &str) -> Result<(Control, Routes)> {
    let url = identity::https(endpoint)?;
    let (stream, alternate) = connect(&url, identity.center.clone()).await?;
    let local = stream.get_ref().0.local_addr()?.ip();
    let remote = stream.get_ref().0.peer_addr()?;
    let mut request = format!("wss://{}/v1/control", authority(&url)).into_client_request()?;
    request
        .headers_mut()
        .insert("Sec-WebSocket-Protocol", PROTOCOL.parse()?);
    request.headers_mut().insert("Awa-Run", run.parse()?);
    request.headers_mut().insert("Awa-Path", "tcp-v1".parse()?);
    request
        .headers_mut()
        .insert("Awa-Traversal", "check-v1".parse()?);
    request
        .headers_mut()
        .insert("Awa-Traversal-Plan", "reciprocal-v2".parse()?);
    // A second observation reuses the main socket. Even a small router
    // can handle optional observations without advertising a larger pool.
    request
        .headers_mut()
        .insert("Awa-Traversal-Observer", "shared-v1".parse()?);
    if cfg!(target_pointer_width = "64") {
        request
            .headers_mut()
            .insert("Awa-Traversal-Pool", "24".parse()?);
        request
            .headers_mut()
            .insert("Awa-Traversal-Adaptive", "1".parse()?);
        request
            .headers_mut()
            .insert("Awa-Traversal-Rotation", "1".parse()?);
        request
            .headers_mut()
            .insert("Awa-Traversal-Single", "1".parse()?);
        if crate::direct::traversal::expanded_supported() {
            request
                .headers_mut()
                .insert("Awa-Traversal-Mutual", "40".parse()?);
        }
    }
    request
        .headers_mut()
        .insert("Awa-Features", "personal-v1".parse()?);
    let config = WebSocketConfig::default()
        .read_buffer_size(16 * 1024)
        .write_buffer_size(4096)
        .max_message_size(Some(48 * 1024))
        .max_frame_size(Some(48 * 1024));
    let (ws, res) = match client_async_with_config(request, stream, Some(config)).await {
        Ok(pair) => pair,
        Err(Error::Http(r)) if r.status().as_u16() == 425 => bail!("pending"),
        Err(Error::Http(r)) if matches!(r.status().as_u16(), 401 | 403) => bail!("revoked"),
        Err(Error::Http(r))
            if r.status().is_server_error() || matches!(r.status().as_u16(), 408 | 429) =>
        {
            bail!("center_unreachable")
        }
        Err(Error::Io(_) | Error::ConnectionClosed | Error::AlreadyClosed) => {
            bail!("center_unreachable")
        }
        Err(_) => bail!("center_protocol"),
    };
    ensure!(
        res.headers()
            .get("Sec-WebSocket-Protocol")
            .is_some_and(|v| v == PROTOCOL),
        "center_protocol"
    );
    Ok((
        ws,
        Routes {
            local,
            remote,
            alternate: alternate.and_then(route_for),
            tcp_observer: res.headers().get("Awa-Path").is_some_and(|h| h == "tcp-v1"),
        },
    ))
}

// Run the same TLS handshake on any reliable carrier. The outer relay stream
// conveys no authority and must not be trusted with a session or target byte.
pub(crate) async fn peer_tls(
    identity: &Identity,
    peer: &str,
    outgoing: bool,
    tunnel: impl Duplex + 'static,
) -> Result<(Tunnel, PeerProtocol)> {
    negotiated_peer_tls(identity, peer, outgoing, tunnel, false).await
}

pub(crate) async fn negotiated_peer_tls(
    identity: &Identity,
    peer: &str,
    outgoing: bool,
    tunnel: impl Duplex + 'static,
    multiplex: bool,
) -> Result<(Tunnel, PeerProtocol)> {
    let inner: tokio_rustls::TlsStream<_> = if outgoing {
        let mut cfg = identity.client.clone();
        if multiplex {
            Arc::make_mut(&mut cfg)
                .alpn_protocols
                .insert(0, crate::tcp::mux::ALPN.to_vec());
        }
        TlsConnector::from(cfg)
            .connect(ServerName::try_from(PEER_NAME)?, tunnel)
            .await
            .context("peer_tls")?
            .into()
    } else {
        TlsAcceptor::from(crate::tcp::mux::server(identity, multiplex))
            .accept(tunnel)
            .await
            .context("peer_tls")?
            .into()
    };
    let tls = inner.get_ref().1;
    let negotiated = PeerProtocol::negotiated(tls.alpn_protocol(), multiplex)?;
    identity::check_pin(tls.peer_certificates(), peer)?;
    Ok((Box::new(inner), negotiated))
}

// The inner TLS close_notify is the directional FIN. Propagating it to the
// upgraded HTTP socket would tear down the return channel in Kestrel.
pub(crate) struct RelaySocket(pub Tunnel);
use std::{
    io,
    pin::Pin,
    task::{Context as TaskContext, Poll},
};
impl AsyncRead for RelaySocket {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut TaskContext<'_>,
        buf: &mut tokio::io::ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        Pin::new(&mut self.0).poll_read(cx, buf)
    }
}
impl AsyncWrite for RelaySocket {
    fn poll_write(
        mut self: Pin<&mut Self>,
        cx: &mut TaskContext<'_>,
        buf: &[u8],
    ) -> Poll<io::Result<usize>> {
        Pin::new(&mut self.0).poll_write(cx, buf)
    }
    fn poll_flush(mut self: Pin<&mut Self>, cx: &mut TaskContext<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.0).poll_flush(cx)
    }
    fn poll_shutdown(self: Pin<&mut Self>, cx: &mut TaskContext<'_>) -> Poll<io::Result<()>> {
        self.poll_flush(cx)
    }
}
