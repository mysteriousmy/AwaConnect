use quinn::crypto::rustls::{QuicClientConfig, QuicServerConfig};
use quinn::{ClientConfig, Endpoint, ServerConfig, TokioRuntime, TransportConfig};
use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer};
use rustls::server::WebPkiClientVerifier;
use std::{fs, net::UdpSocket, sync::Arc};

#[cfg(any(feature = "nat", feature = "router"))]
mod nat;
#[cfg(feature = "router")]
pub use nat::peer;

pub type Result<T> = std::result::Result<T, Box<dyn std::error::Error + Send + Sync>>;
const ALPN: &[u8] = b"awa-lab/1";

fn cert(n: &str) -> Result<CertificateDer<'static>> {
    Ok(CertificateDer::from(fs::read(format!("certs/{n}.der"))?))
}

fn key(n: &str) -> Result<PrivateKeyDer<'static>> {
    Ok(PrivatePkcs8KeyDer::from(fs::read(format!("certs/{n}.pk8"))?).into())
}

fn roots() -> Result<rustls::RootCertStore> {
    let mut s = rustls::RootCertStore::empty();
    s.add(cert("ca")?)?;
    Ok(s)
}

fn settings() -> Arc<TransportConfig> {
    let mut t = TransportConfig::default();
    t.datagram_receive_buffer_size(Some(262144))
        .datagram_send_buffer_size(262144);
    Arc::new(t)
}

fn listen_config(id: &str) -> Result<ServerConfig> {
    let verifier = WebPkiClientVerifier::builder_with_provider(
        Arc::new(roots()?),
        Arc::new(rustls::crypto::aws_lc_rs::default_provider()),
    )
    .build()?;
    let mut tls = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::aws_lc_rs::default_provider(),
    ))
    .with_protocol_versions(&[&rustls::version::TLS13])?
    .with_client_cert_verifier(verifier)
    .with_single_cert(vec![cert(id)?], key(id)?)?;
    tls.alpn_protocols = vec![ALPN.into()];
    tls.max_early_data_size = 0;
    let mut cfg = ServerConfig::with_crypto(Arc::new(QuicServerConfig::try_from(tls)?));
    cfg.transport_config(settings());
    Ok(cfg)
}

fn dial_config(id: &str) -> Result<ClientConfig> {
    let mut tls = rustls::ClientConfig::builder_with_provider(Arc::new(
        rustls::crypto::aws_lc_rs::default_provider(),
    ))
    .with_protocol_versions(&[&rustls::version::TLS13])?
    .with_root_certificates(roots()?)
    .with_client_auth_cert(vec![cert(id)?], key(id)?)?;
    tls.alpn_protocols = vec![ALPN.into()];
    tls.enable_early_data = false;
    let mut cfg = ClientConfig::new(Arc::new(QuicClientConfig::try_from(tls)?));
    cfg.transport_config(settings());
    Ok(cfg)
}

fn ep(s: UdpSocket, cfg: Option<ServerConfig>) -> Result<Endpoint> {
    let address = s.local_addr()?;
    s.set_read_timeout(None)?;
    s.set_nonblocking(true)?;
    let e = Endpoint::new(Default::default(), cfg, s, Arc::new(TokioRuntime))?;
    if e.local_addr()? != address {
        return Err("local endpoint changed".into());
    }
    Ok(e)
}

// Validate the negotiated protocol and compare a test leaf only after rustls has
// validated the chain, certificate usage, and (on the client) host name.
fn paired(c: &quinn::Connection, peer: &str) -> Result<bool> {
    let chain = c
        .peer_identity()
        .ok_or("no peer certificate")?
        .downcast::<Vec<CertificateDer<'static>>>()
        .map_err(|_| "unexpected cert type")?;
    let leaf = chain.first().ok_or("empty peer certificate chain")?;
    let h = c
        .handshake_data()
        .ok_or("missing TLS information")?
        .downcast::<quinn::crypto::rustls::HandshakeData>()
        .map_err(|_| "missing ALPN")?;
    if h.protocol.as_deref() != Some(ALPN) {
        return Err("ALPN mismatch".into());
    }
    Ok(leaf == &cert(peer)?)
}

pub async fn exchange(
    server: UdpSocket,
    client: UdpSocket,
    token: u32,
    scenario: u32,
) -> Result<i64> {
    let dest = server.local_addr()?;
    let origin = client.local_addr()?;
    let (s, c) = match scenario {
        0 => ("server", "client"),
        1 => ("server", "other_client"),
        2 => ("other_server", "client"),
        _ => return Err("unknown scenario".into()),
    };
    let listener = ep(server, Some(listen_config(s)?))?;
    let mut dialer = ep(client, None)?;
    dialer.set_default_client_config(dial_config(c)?);
    let outgoing = dialer.connect(dest, "localhost")?;
    let incoming = async {
        let connection = listener.accept().await.ok_or("no incoming")?.await?;
        Ok::<_, Box<dyn std::error::Error + Send + Sync>>(connection)
    };
    let (a, b) = tokio::try_join!(incoming, async { Ok(outgoing.await?) })?;
    if a.remote_address() != origin || b.remote_address() != dest {
        return Err("UDP port changed".into());
    }
    // Both peers are in this test process. A real pair needs an explicit
    // authorization exchange before either side forwards any application data.
    match (paired(&a, "client")?, paired(&b, "server")?) {
        (false, true) => {
            a.close(4u32.into(), b"client not paired");
            return Ok(-1);
        }
        (true, false) => {
            b.close(4u32.into(), b"server not paired");
            return Ok(-2);
        }
        (false, false) => return Err("both identities mismatched".into()),
        (true, true) => {}
    }

    let max = b.max_datagram_size().ok_or("no DATAGRAM negotiation")?;
    if !matches!(
        b.send_datagram(vec![0; 65536].into()),
        Err(quinn::SendDatagramError::TooLarge)
    ) {
        return Err("oversize datagram not rejected".into());
    }

    let echo = async {
        let (mut tx, mut rx) = a.accept_bi().await?;
        let mut msg = [0; 4];
        rx.read_exact(&mut msg).await?;
        tx.write_all(&msg).await?;
        let packet = a.read_datagram().await?;
        if packet.as_ref() != msg {
            return Err("server received different bytes".into());
        }
        a.send_datagram(packet)?;
        tx.finish()?;
        Ok::<(), Box<dyn std::error::Error + Send + Sync>>(())
    };
    let request = async {
        let (mut tx, mut rx) = b.open_bi().await?;
        tx.write_all(&token.to_be_bytes()).await?;
        tx.finish()?;
        let mut msg = [0; 4];
        rx.read_exact(&mut msg).await?;
        if msg != token.to_be_bytes() {
            return Err("bad stream echo".into());
        }
        b.send_datagram(msg.to_vec().into())?;
        let answer = b.read_datagram().await?;
        if answer.as_ref() != msg {
            return Err("bad datagram echo".into());
        }
        Ok::<u32, Box<dyn std::error::Error + Send + Sync>>(u32::from_be_bytes(
            answer.as_ref().try_into()?,
        ))
    };
    let (_, reply) = tokio::try_join!(echo, request)?;
    b.close(0u32.into(), b"done");
    println!(
        "QUINN_OK server={dest} client={origin} stream=true datagram=true max={max} oversize_rejected=true"
    );
    Ok(reply.into())
}

#[cfg(feature = "native-ffi")]
#[unsafe(no_mangle)]
/// Returns the positive echo token, -1/-2 for a client/server pin mismatch,
/// or zero for a test failure. Only for the local smoke test.
///
/// # Safety
/// Both arguments must be dedicated, live UDP socket descriptors throughout
/// the call. The caller must suspend other I/O and dispose the sockets afterwards.
pub unsafe extern "C" fn awa_echo_fds(
    server: isize,
    client: isize,
    token: u32,
    scenario: u32,
) -> i64 {
    use std::os::fd::BorrowedFd;
    let result = std::panic::catch_unwind(|| -> Result<i64> {
        let fd1 = i32::try_from(server)?;
        let fd2 = i32::try_from(client)?;
        if fd1 < 0 || fd2 < 0 || fd1 == fd2 || token == 0 {
            return Err("invalid arguments".into());
        }
        // SafeSocketHandle keeps each original alive. Duplicate the descriptors
        // for Rust ownership without creating or binding new UDP sockets.
        let a = unsafe { BorrowedFd::borrow_raw(fd1) }.try_clone_to_owned()?;
        let b = unsafe { BorrowedFd::borrow_raw(fd2) }.try_clone_to_owned()?;
        let rt = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()?;
        rt.block_on(async {
            tokio::time::timeout(
                std::time::Duration::from_secs(12),
                exchange(a.into(), b.into(), token, scenario),
            )
            .await?
        })
    });
    match result {
        Ok(Ok(v)) => v,
        Ok(Err(e)) => {
            eprintln!("BRIDGE_FAIL {e}");
            0
        }
        Err(_) => 0,
    }
}
