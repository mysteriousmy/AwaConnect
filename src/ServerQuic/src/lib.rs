//! Optional Quinn front end for the Linux and Windows center. Each verified
//! connection becomes a private socket pair: leaf length (u16 BE), DER leaf,
//! 16-byte SID, opaque payload. Only the broker can acknowledge a reservation.
#![cfg(any(target_os = "linux", windows))]
mod observation;
use anyhow::{Context, Result, ensure};
use quinn::{Endpoint, Incoming, ServerConfig, TransportConfig, crypto::rustls::QuicServerConfig};
use rustls::{
    RootCertStore,
    crypto::aws_lc_rs::default_provider,
    pki_types::{CertificateDer, PrivatePkcs8KeyDer},
    server::WebPkiClientVerifier,
};
use std::{net::SocketAddr, sync::Arc, thread, time::Duration};
use tokio::{
    io::AsyncWriteExt,
    sync::{Semaphore, oneshot},
    time::timeout,
};

// SOCKET is pointer-sized on Windows. Do not truncate it to a Unix fd.
type Dispatch = extern "C" fn(usize, isize);

#[cfg(target_os = "linux")]
async fn socket_pair() -> Result<(std::os::unix::net::UnixStream, tokio::net::UnixStream)> {
    let (managed, native) = std::os::unix::net::UnixStream::pair()?;
    native.set_nonblocking(true)?;
    Ok((managed, tokio::net::UnixStream::from_std(native)?))
}

#[cfg(windows)]
async fn socket_pair() -> Result<(std::net::TcpStream, tokio::net::TcpStream)> {
    // Winsock has no socketpair. Only the Rust end may be associated with
    // Tokio's IOCP. The other socket is handed to the .NET completion port.
    let listener = tokio::net::TcpListener::bind(SocketAddr::from(([127, 0, 0, 1], 0))).await?;
    let address = listener.local_addr()?;
    let managed = tokio::task::spawn_blocking(move || {
        std::net::TcpStream::connect_timeout(&address, Duration::from_secs(2))
    })
    .await??;
    let (native, peer) = listener.accept().await?;
    // Reject a competing local connection before exchanging even a single
    // byte. Keep both ends alive while comparing the complete TCP tuple.
    ensure!(
        peer == managed.local_addr()? && native.local_addr()? == managed.peer_addr()?,
        "unexpected relay socket"
    );
    managed.set_nodelay(true)?;
    native.set_nodelay(true)?;
    Ok((managed, native))
}
pub struct Service {
    stop: oneshot::Sender<()>,
    thread: thread::JoinHandle<()>,
}

fn configuration(leaf: &[u8], key: &[u8], issuer: &[u8]) -> Result<ServerConfig> {
    let provider = Arc::new(default_provider());
    let mut roots = RootCertStore::empty();
    roots.add(CertificateDer::from(issuer.to_vec()))?;
    let verifier =
        WebPkiClientVerifier::builder_with_provider(Arc::new(roots), provider.clone()).build()?;
    let mut tls = rustls::ServerConfig::builder_with_provider(provider)
        .with_protocol_versions(&[&rustls::version::TLS13])?
        .with_client_cert_verifier(verifier)
        .with_single_cert(
            vec![CertificateDer::from(leaf.to_vec())],
            PrivatePkcs8KeyDer::from(key.to_vec()).into(),
        )?;
    tls.send_tls13_tickets = 0;
    tls.max_early_data_size = 0;
    tls.alpn_protocols = vec![b"awaconnect-relay/1".to_vec()];
    let mut config = ServerConfig::with_crypto(Arc::new(QuicServerConfig::try_from(tls)?));
    let mut transport = TransportConfig::default();
    transport
        .max_concurrent_bidi_streams(1u32.into())
        .max_concurrent_uni_streams(0u32.into())
        .datagram_receive_buffer_size(None)
        .datagram_send_buffer_size(0)
        .max_idle_timeout(Some(Duration::from_secs(35).try_into()?))
        .congestion_controller_factory(Arc::new(quinn::congestion::BbrConfig::default()))
        .send_window(2 * 1024 * 1024)
        .receive_window((2u32 * 1024 * 1024).into());
    config
        .transport_config(Arc::new(transport))
        .max_incoming(128)
        .incoming_buffer_size(16 * 1024);
    Ok(config)
}

async fn bridge(incoming: Incoming, dispatch: Dispatch, ctx: usize) -> Result<()> {
    let (conn, tx, rx, mut local) = timeout(Duration::from_secs(8), async {
        let conn = incoming.await?;
        let chain = conn
            .peer_identity()
            .and_then(|p| p.downcast::<Vec<CertificateDer<'static>>>().ok())
            .context("identity")?;
        let der = chain.first().context("identity")?.as_ref();
        ensure!((1..=4096).contains(&der.len()), "certificate");
        let (tx, mut rx) = conn.accept_bi().await?;
        let mut sid = [0u8; 16];
        rx.read_exact(&mut sid).await?;
        let (managed, mut local) = socket_pair().await?;
        local.write_u16(der.len() as u16).await?;
        local.write_all(der).await?;
        local.write_all(&sid).await?;
        #[cfg(target_os = "linux")]
        let handle = std::os::fd::IntoRawFd::into_raw_fd(managed) as isize;
        #[cfg(windows)]
        let handle = std::os::windows::io::IntoRawSocket::into_raw_socket(managed) as isize;
        dispatch(ctx, handle);
        Ok::<_, anyhow::Error>((conn, tx, rx, local))
    })
    .await??;
    let mut tunnel = tokio::io::join(rx, tx);
    tokio::select! {
        _=conn.closed()=>{},
        _=tokio::io::copy_bidirectional_with_sizes(&mut local,&mut tunnel,32768,32768)=>{}
    }
    Ok(())
}

fn launch(
    bind: SocketAddr,
    config: ServerConfig,
    dispatch: Dispatch,
    observe: Option<observation::Observe>,
    ctx: usize,
) -> Result<Service> {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    let endpoint = {
        let _guard = runtime.enter();
        if let Some(callback) = observe {
            use quinn::Runtime;
            let io = Arc::new(quinn::TokioRuntime);
            let socket = io.wrap_udp_socket(std::net::UdpSocket::bind(bind)?)?;
            let shared = observation::Shared::new(socket, callback, ctx);
            Endpoint::new_with_abstract_socket(
                Default::default(),
                Some(config),
                Arc::new(shared),
                io,
            )?
        } else {
            Endpoint::server(config, bind)?
        }
    };
    let (stop, mut cancel) = oneshot::channel();
    let thread=thread::Builder::new().name("awa-relay".into()).spawn(move||{
        runtime.block_on(async move{
            let limit=Arc::new(Semaphore::new(512));
            loop{
                tokio::select!{
                    _=&mut cancel=>break,
                    attempt=endpoint.accept()=>{
                        let Some(incoming)=attempt else{break};
                        if !incoming.remote_address_validated(){let _=incoming.retry();continue}
                        let Ok(slot)=limit.clone().try_acquire_owned()else{incoming.refuse();continue};
                        tokio::spawn(async move{
                            let _slot=slot;
                            let _=bridge(incoming,dispatch,ctx).await;
                        });
                    }
                }
            }
            endpoint.close(0u32.into(),b"stopping");
        })
    })?;
    Ok(Service { stop, thread })
}

/// # Safety
/// All spans are borrowed only until return. Both callbacks and the opaque
/// context stay valid until stop joins the runtime and its blocking workers.
/// Dispatch consumes its descriptor. Observe borrows 12 bytes for the call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_quic_start_v2(
    bind: *const u8,
    bind_len: usize,
    leaf: *const u8,
    leaf_len: usize,
    key: *const u8,
    key_len: usize,
    issuer: *const u8,
    issuer_len: usize,
    dispatch: Dispatch,
    observe: Option<observation::Observe>,
    ctx: usize,
) -> *mut Service {
    let result = std::panic::catch_unwind(|| -> Result<Service> {
        let span = |p: *const u8, n: usize| -> Result<&[u8]> {
            ensure!(!p.is_null() && (1..=8192).contains(&n), "invalid argument");
            // SAFETY: the caller keeps this range readable throughout the call.
            Ok(unsafe { std::slice::from_raw_parts(p, n) })
        };
        let bind = std::str::from_utf8(span(bind, bind_len)?)?.parse()?;
        let config = configuration(
            span(leaf, leaf_len)?,
            span(key, key_len)?,
            span(issuer, issuer_len)?,
        )?;
        launch(bind, config, dispatch, observe, ctx)
    });
    match result {
        Ok(Ok(s)) => Box::into_raw(Box::new(s)),
        _ => std::ptr::null_mut(),
    }
}

/// # Safety
/// Receives a successful start handle exactly once, outside the dispatch callback.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_quic_stop_v1(handle: *mut Service) {
    if !handle.is_null() {
        // SAFETY: ownership is transferred by the matching SafeHandle.
        let service = unsafe { Box::from_raw(handle) };
        let _ = service.stop.send(());
        let _ = service.thread.join();
    }
}
