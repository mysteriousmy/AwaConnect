//! Alternative transports for one broker reservation. Only the outer tunnel
//! varies. We always run the same mutually authenticated peer TLS inside it.
use crate::{
    http::{self, Tunnel},
    identity::{self, Identity},
    offline::Carrier,
};
use anyhow::{Context, Result, bail, ensure};
use bytes::Bytes;
use futures_util::{Sink, Stream};
use http_body_util::Full;
use hyper::{Request, StatusCode};
use hyper_util::rt::TokioIo;
use std::{
    io,
    net::SocketAddr,
    pin::Pin,
    sync::Arc,
    task::{Context as Cx, Poll, ready},
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, ReadBuf},
    time::timeout,
};
use tokio_tungstenite::{
    client_async_with_config,
    tungstenite::{Message, client::IntoClientRequest, protocol::WebSocketConfig},
};
use url::Host;

const PROTOCOL: &str = "awaconnect-stream-v1";
const CHUNK: usize = 16 * 1024;
pub enum Pending {
    Https(Box<http::Secure>, String, Carrier, bool),
    Quic(quinn::Connection, bool),
}
#[derive(Clone, Copy, Default)]
pub struct Available {
    pub extended: bool,
    pub quic: Option<SocketAddr>,
    retry: Option<(usize, Instant)>,
}

impl Available {
    pub fn new(extended: bool, quic: Option<SocketAddr>) -> Self {
        Self {
            extended,
            quic,
            retry: None,
        }
    }

    pub fn deferred(&self, network: usize) -> bool {
        self.retry
            .is_some_and(|(route, until)| route == network && Instant::now() < until)
    }

    // One blocked UDP path must not cost a separate timeout on every
    // application port. Never defer a pin or carry a miss across networks.
    pub fn for_attempt(mut self, wanted: Carrier, network: usize) -> Self {
        if wanted == Carrier::Auto && self.deferred(network) {
            self.quic = None;
        }
        self
    }

    pub fn completed(&mut self, attempted: Self, wanted: Carrier, actual: &str, network: usize) {
        if attempted.quic.is_none() || attempted.quic != self.quic {
            return;
        }
        if actual == "quic" {
            self.retry = None;
        } else if wanted == Carrier::Auto {
            self.retry = Some((network, Instant::now() + Duration::from_secs(20)));
        }
    }
}

async fn open_quic(
    identity: &Identity,
    url: &url::Url,
    remote: SocketAddr,
    video_sender: bool,
) -> Result<quinn::Connection> {
    let host = match url.host().context("invalid_endpoint")? {
        Host::Domain(d) => d.to_owned(),
        Host::Ipv6(ip) => ip.to_string(),
        Host::Ipv4(ip) => ip.to_string(),
    };
    let mut tls = (*identity.center).clone();
    tls.alpn_protocols = vec![b"awaconnect-relay/1".to_vec()];
    let mut config = quinn::ClientConfig::new(Arc::new(
        quinn::crypto::rustls::QuicClientConfig::try_from(tls)?,
    ));
    let mut limits = quinn::TransportConfig::default();
    // This endpoint carries a single grant. Do not let several seconds of
    // stale video disappear into an ordered stream during a capacity drop.
    if video_sender {
        limits
            .send_window(96 * 1024)
            .congestion_controller_factory(Arc::new(quinn::congestion::BbrConfig::default()));
    }
    limits
        .max_concurrent_uni_streams(0u32.into())
        .max_concurrent_bidi_streams(0u32.into())
        .keep_alive_interval(Some(Duration::from_secs(10)))
        .initial_rtt(Duration::from_millis(90));
    config.transport_config(Arc::new(limits));
    let bind = if remote.is_ipv4() {
        SocketAddr::from(([0; 4], 0))
    } else {
        SocketAddr::from(([0; 8], 0))
    };
    let endpoint = quinn::Endpoint::client(bind).context("relay_unreachable")?;
    let opening = endpoint
        .connect_with(config, remote, &host)
        .context("relay_unreachable")?;
    match opening.await {
        Ok(conn) => Ok(conn),
        Err(quinn::ConnectionError::TransportError(e))
            if (0x100..0x200).contains(&u64::from(e.code)) =>
        {
            bail!("center_tls")
        }
        Err(_) => bail!("relay_unreachable"),
    }
}
pub async fn prepare(
    identity: &Identity,
    endpoint: &str,
    wanted: Carrier,
    available: Available,
    video_sender: bool,
) -> Result<Pending> {
    let url = identity::https(endpoint)?;
    if matches!(wanted, Carrier::Quic | Carrier::Auto)
        && let Some(remote) = available.quic
    {
        let limit = if wanted == Carrier::Auto { 500 } else { 3000 };
        match timeout(
            Duration::from_millis(limit),
            open_quic(identity, &url, remote, video_sender),
        )
        .await
        {
            Ok(Ok(conn)) => return Ok(Pending::Quic(conn, video_sender)),
            Ok(Err(e)) if e.to_string() == "center_tls" => return Err(e),
            _ => {}
        }
    }
    ensure!(wanted != Carrier::Quic, "relay_unavailable");
    let mut tls = (*identity.center).clone();
    let automatic = wanted == Carrier::Auto && available.extended;
    if wanted == Carrier::H2 {
        tls.alpn_protocols = vec![b"h2".to_vec()];
    }
    if automatic {
        tls.alpn_protocols = vec![b"h2".to_vec(), b"http/1.1".to_vec()];
    }
    let (stream, _) = http::connect_alpn(&url, Arc::new(tls)).await?;
    let protocol = match stream.get_ref().1.alpn_protocol() {
        Some(b"h2") if automatic || wanted == Carrier::H2 => Carrier::H2,
        Some(b"http/1.1") if automatic || wanted == Carrier::Wss => Carrier::Wss,
        Some(b"http/1.1") if matches!(wanted, Carrier::Tcp | Carrier::Auto) => Carrier::Tcp,
        _ => bail!("center_protocol"),
    };
    Ok(Pending::Https(
        Box::new(stream),
        http::authority(&url).into(),
        protocol,
        video_sender,
    ))
}
impl Pending {
    async fn attach(self, sid: &str) -> Result<(Tunnel, &'static str)> {
        let (pipe, kind) = match self {
            Self::Quic(conn, _) => {
                let (mut tx, mut rx) = conn.open_bi().await.context("relay_unreachable")?;
                tx.write_all(&hex::decode(sid)?)
                    .await
                    .context("relay_unreachable")?;
                ensure!(
                    rx.read_u8().await.context("relay_rejected")? == 1,
                    "relay_rejected"
                );
                let tunnel: Tunnel = Box::new(tokio::io::join(rx, tx));
                return Ok((tunnel, "quic"));
            }
            Self::Https(wire, host, Carrier::Wss, _) => {
                let mut req = format!("wss://{host}/v1/relay").into_client_request()?;
                req.headers_mut().insert("Awa-Session", sid.parse()?);
                req.headers_mut()
                    .insert("Sec-WebSocket-Protocol", PROTOCOL.parse()?);
                let cfg = WebSocketConfig::default()
                    .max_frame_size(Some(128 * 1024))
                    .max_message_size(Some(128 * 1024))
                    .read_buffer_size(CHUNK)
                    .write_buffer_size(0)
                    .max_write_buffer_size(256 * 1024);
                let (ws, response) = client_async_with_config(req, *wire, Some(cfg))
                    .await
                    .context("relay_rejected")?;
                ensure!(
                    response
                        .headers()
                        .get("Sec-WebSocket-Protocol")
                        .is_some_and(|v| v == PROTOCOL),
                    "relay_rejected"
                );
                (Pipe::WebSocket(Box::new(ws)), "wss")
            }
            Self::Https(wire, host, Carrier::H2, video_sender) => {
                let mut builder = h2::client::Builder::new();
                if video_sender {
                    builder.max_send_buffer_size(2 * CHUNK);
                }
                let (sender, driver) = builder
                    .initial_window_size(1024 * 1024)
                    .initial_connection_window_size(2 * 1024 * 1024)
                    .max_header_list_size(8192)
                    .handshake::<_, Bytes>(*wire)
                    .await
                    .context("relay_unreachable")?;
                tokio::spawn(async move {
                    let _ = driver.await;
                });
                let req = Request::post(format!("https://{host}/v1/relay"))
                    .version(hyper::Version::HTTP_2)
                    .header("Awa-Session", sid)
                    .header("Awa-Protocol", PROTOCOL)
                    .header("Content-Type", "application/octet-stream")
                    .body(())?;
                let (response, tx) = sender.ready().await?.send_request(req, false)?;
                let response = response.await.context("relay_rejected")?;
                ensure!(
                    response.status() == StatusCode::OK
                        && response
                            .headers()
                            .get("Content-Type")
                            .is_some_and(|v| v == "application/octet-stream"),
                    "relay_rejected"
                );
                (Pipe::H2(response.into_body(), tx), "h2")
            }
            Self::Https(wire, host, Carrier::Tcp, _) => {
                let req = Request::get("/v1/relay")
                    .header("Host", host)
                    .header("Connection", "Upgrade")
                    .header("Upgrade", PROTOCOL)
                    .header("Awa-Session", sid)
                    .body(Full::<Bytes>::default())?;
                let res = http::call(*wire, req).await.context("relay_unreachable")?;
                ensure!(
                    res.status() == StatusCode::SWITCHING_PROTOCOLS
                        && res.headers().get("Upgrade").is_some_and(|v| v == PROTOCOL),
                    "relay_rejected"
                );
                return Ok((
                    Box::new(TokioIo::new(
                        hyper::upgrade::on(res).await.context("relay_unreachable")?,
                    )),
                    "tcp",
                ));
            }
            _ => bail!("relay_unavailable"),
        };
        Ok((
            Box::new(Framed {
                pipe,
                rest: Bytes::new(),
                direct: None,
                finished: false,
            }),
            kind,
        ))
    }
    pub async fn secure(
        self,
        identity: &Identity,
        sid: &str,
        peer: &str,
        outgoing: bool,
    ) -> Result<(Tunnel, &'static str, crate::identity::PeerProtocol)> {
        let video = match &self {
            Self::Quic(conn, true) => Some(conn.clone()),
            _ => None,
        };
        let (stream, kind) = self.attach(sid).await?;
        let (inner, protocol) =
            http::peer_tls(identity, peer, outgoing, http::RelaySocket(stream)).await?;
        if protocol.receipts()
            && let Some(conn) = video
        {
            // New peers bound the whole path, not just the first hop.
            conn.set_send_window(2 * 1024 * 1024);
        }
        Ok((inner, kind, protocol))
    }
}

enum Pipe {
    WebSocket(Box<http::Control>),
    H2(h2::RecvStream, h2::SendStream<Bytes>),
}
struct Framed {
    pipe: Pipe,
    rest: Bytes,
    direct: Option<Arc<()>>,
    finished: bool,
}
pub(crate) fn direct_stream(
    rx: h2::RecvStream,
    tx: h2::SendStream<Bytes>,
    active: Arc<()>,
) -> Tunnel {
    Box::new(Framed {
        pipe: Pipe::H2(rx, tx),
        rest: Bytes::new(),
        direct: Some(active),
        finished: false,
    })
}
impl AsyncRead for Framed {
    fn poll_read(
        self: Pin<&mut Self>,
        cx: &mut Cx<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        let s = self.get_mut();
        while s.rest.is_empty() && buf.remaining() > 0 {
            s.rest = match &mut s.pipe {
                Pipe::H2(rx, _) => match ready!(rx.poll_data(cx)) {
                    Some(Ok(data)) => {
                        rx.flow_control()
                            .release_capacity(data.len())
                            .map_err(io::Error::other)?;
                        data
                    }
                    Some(Err(e)) => return Poll::Ready(Err(io::Error::other(e))),
                    None => return Poll::Ready(Ok(())),
                },
                Pipe::WebSocket(ws) => match ready!(Pin::new(ws.as_mut()).poll_next(cx)) {
                    Some(Ok(Message::Binary(data))) => data,
                    Some(Ok(Message::Ping(_) | Message::Pong(_))) => continue,
                    Some(Ok(Message::Close(_))) | None => return Poll::Ready(Ok(())),
                    _ => return Poll::Ready(Err(io::Error::other("relay_frame"))),
                },
            };
        }
        buf.put_slice(&s.rest.split_to(buf.remaining().min(s.rest.len())));
        Poll::Ready(Ok(()))
    }
}
impl AsyncWrite for Framed {
    fn poll_write(self: Pin<&mut Self>, cx: &mut Cx<'_>, buf: &[u8]) -> Poll<io::Result<usize>> {
        if buf.is_empty() {
            return Poll::Ready(Ok(0));
        }
        let mut n = buf.len().min(CHUNK);
        match &mut self.get_mut().pipe {
            Pipe::H2(_, tx) => {
                tx.reserve_capacity(n);
                while tx.capacity() == 0 {
                    ready!(tx.poll_capacity(cx))
                        .ok_or_else(|| io::Error::other("relay_closed"))?
                        .map_err(io::Error::other)?;
                }
                n = n.min(tx.capacity());
                tx.send_data(Bytes::copy_from_slice(&buf[..n]), false)
                    .map_err(io::Error::other)?;
            }
            Pipe::WebSocket(ws) => {
                let mut ws = Pin::new(ws.as_mut());
                ready!(ws.as_mut().poll_ready(cx)).map_err(io::Error::other)?;
                ws.start_send(Message::Binary(Bytes::copy_from_slice(&buf[..n])))
                    .map_err(io::Error::other)?;
            }
        }
        Poll::Ready(Ok(n))
    }
    fn poll_flush(self: Pin<&mut Self>, cx: &mut Cx<'_>) -> Poll<io::Result<()>> {
        if let Pipe::WebSocket(ws) = &mut self.get_mut().pipe {
            ready!(Pin::new(ws.as_mut()).poll_flush(cx)).map_err(io::Error::other)?;
        }
        Poll::Ready(Ok(()))
    }
    fn poll_shutdown(self: Pin<&mut Self>, cx: &mut Cx<'_>) -> Poll<io::Result<()>> {
        let mut this = self;
        let io = this.as_mut().get_mut();
        // The direct stream is inside mTLS. It has its own FIN. The relay
        // tunnel uses the inner TLS close_notify instead, as before.
        if io.direct.is_some()
            && !io.finished
            && let Pipe::H2(_, tx) = &mut io.pipe
        {
            tx.send_data(Bytes::new(), true).map_err(io::Error::other)?;
            io.finished = true;
        }
        this.poll_flush(cx)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_auto_defers_a_miss_on_the_same_network_and_port() {
        let quic = Some("127.0.0.1:7444".parse().unwrap());
        let mut offered = Available::new(true, quic);
        offered.completed(offered, Carrier::H2, "h2", 1);
        assert!(!offered.deferred(1));
        offered.completed(offered, Carrier::Auto, "h2", 1);
        let expiry = offered.retry;
        let h2 = offered.for_attempt(Carrier::Auto, 1);
        assert!(h2.quic.is_none() && h2.extended);
        offered.completed(h2, Carrier::Auto, "h2", 1);
        assert_eq!(expiry, offered.retry);
        assert_eq!(offered.for_attempt(Carrier::Quic, 1).quic, quic);
        assert_eq!(offered.for_attempt(Carrier::Auto, 2).quic, quic);
        let mut changed = Available::new(true, Some("127.0.0.1:7445".parse().unwrap()));
        changed.completed(offered, Carrier::Auto, "wss", 1);
        assert!(!changed.deferred(1));
        offered.completed(offered, Carrier::Quic, "quic", 1);
        assert!(!offered.deferred(1));
        offered.retry = Some((1, Instant::now()));
        assert_eq!(offered.for_attempt(Carrier::Auto, 1).quic, quic);
    }
}
