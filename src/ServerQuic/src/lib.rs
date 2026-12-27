//! Optional Quinn front end for the static Linux center. Each verified
//! connection becomes a private socket pair: leaf length (u16 BE), DER leaf,
//! 16-byte SID, opaque payload. Only the broker can acknowledge a reservation.
#![cfg(target_os = "linux")]
use anyhow::{Context, Result, ensure};
use quinn::{Endpoint, Incoming, ServerConfig, TransportConfig, crypto::rustls::QuicServerConfig};
use rustls::{
    RootCertStore,
    crypto::aws_lc_rs::default_provider,
    pki_types::{CertificateDer, PrivatePkcs8KeyDer},
    server::WebPkiClientVerifier,
};
use std::{
    net::SocketAddr,
    os::{fd::IntoRawFd, unix::net::UnixStream},
    sync::Arc,
    thread,
    time::Duration,
};
use tokio::{
    io::AsyncWriteExt,
    sync::{Semaphore, oneshot},
    time::timeout,
};

type Dispatch = extern "C" fn(usize, i32);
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
        .send_window(2 * 1024 * 1024)
        .receive_window((2u32 * 1024 * 1024).into());
    config
        .transport_config(Arc::new(transport))
        .max_incoming(128)
        .incoming_buffer_size(16 * 1024);
    Ok(config)
}

async fn bridge(incoming: Incoming, dispatch: Dispatch, ctx: usize) -> Result<()> {
    let (conn, tx, rx, mut unix) = timeout(Duration::from_secs(8), async {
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
        let (managed, native) = UnixStream::pair()?;
        native.set_nonblocking(true)?;
        let mut unix = tokio::net::UnixStream::from_std(native)?;
        unix.write_u16(der.len() as u16).await?;
        unix.write_all(der).await?;
        unix.write_all(&sid).await?;
        dispatch(ctx, managed.into_raw_fd());
        Ok::<_, anyhow::Error>((conn, tx, rx, unix))
    })
    .await??;
    let mut tunnel = tokio::io::join(rx, tx);
    tokio::select! {
        _=conn.closed()=>{},
        _=tokio::io::copy_bidirectional_with_sizes(&mut unix,&mut tunnel,32768,32768)=>{}
    }
    Ok(())
}

fn launch(
    bind: SocketAddr,
    config: ServerConfig,
    dispatch: Dispatch,
    ctx: usize,
) -> Result<Service> {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    let endpoint = {
        let _guard = runtime.enter();
        Endpoint::server(config, bind)?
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
/// All spans are borrowed only until return. The dispatch callback and opaque
/// context stay valid until stop returns. Dispatch consumes its file descriptor.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awa_quic_start_v1(
    bind: *const u8,
    bind_len: usize,
    leaf: *const u8,
    leaf_len: usize,
    key: *const u8,
    key_len: usize,
    issuer: *const u8,
    issuer_len: usize,
    dispatch: Dispatch,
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
        launch(bind, config, dispatch, ctx)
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
