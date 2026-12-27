//! A port-preserving NAT may expose exactly one usable TCP four-tuple.
//! Share that authenticated socket, never a grant. Each H2 stream must
//! still carry the ordinary 41-byte, broker-authorized AWA1 preface.
use super::{Engine, Link, Session, State, flow, http, identity};
use anyhow::{Context, Result, ensure};
use bytes::Bytes;
use futures_util::{StreamExt, stream::FuturesUnordered};
use hyper::{Request, Response, StatusCode, Version};
use std::{
    sync::{Arc, Weak},
    time::{Duration, Instant},
};
use tokio::{
    io::AsyncReadExt,
    sync::Mutex,
    time::{interval, timeout},
};

pub const ALPN: &[u8] = b"awaconnect-tcp/1";
const REQUEST: &str = "https://peer.awaconnect.invalid/stream";
const WINDOW: u32 = 512 * 1024;
const CONNECTION_WINDOW: u32 = if cfg!(target_pointer_width = "32") {
    1024 * 1024
} else {
    4 * 1024 * 1024
};
const IDLE: Duration = Duration::from_secs(25);

pub type Slot = Arc<Mutex<Option<Path>>>;

pub struct Path {
    send: h2::client::SendRequest<Bytes>,
    active: Weak<()>,
    generation: u64,
    network: usize,
    remote: std::net::SocketAddr,
}

pub fn server(id: &identity::Identity, allow: bool) -> Arc<rustls::ServerConfig> {
    if !allow {
        return id.server.clone();
    }
    let mut cfg = (*id.server).clone();
    cfg.alpn_protocols.insert(0, ALPN.to_vec());
    Arc::new(cfg)
}

pub fn possible(st: &State, s: &Session) -> bool {
    !s.is_offline()
        && super::consenting(st)
        && s.generation == st.generation
        && st.approved(&s.peer)
}

pub fn slot(st: &mut State, s: &Session) -> Option<Slot> {
    if !possible(st, s) || st.tcp_observer.is_none() {
        return None;
    }
    Some(st.tcp_paths.entry(s.peer.clone()).or_default().clone())
}

// Each in-use tunnel owns a strong reference too. Dropping a cache entry
// (e.g. on reconnect) must not reset streams which still have a live grant.
async fn idle(active: &Arc<()>) {
    let mut since = Instant::now();
    let mut tick = interval(Duration::from_secs(5));
    loop {
        tick.tick().await;
        if Arc::strong_count(active) > 1 {
            since = Instant::now();
        } else if since.elapsed() >= IDLE {
            return;
        }
    }
}

impl Path {
    pub fn current(&self, s: &Session, hosts: &[std::net::SocketAddr]) -> bool {
        self.generation == s.generation
            && self.network == crate::connectivity::generation()
            && self.active.strong_count() > 0
            && hosts.contains(&self.remote)
    }

    pub async fn new(
        node: &Engine,
        s: &Session,
        io: http::Tunnel,
        remote: std::net::SocketAddr,
    ) -> Result<Self> {
        let permit = node
            .tcp_channels
            .clone()
            .try_acquire_owned()
            .context("capacity")?;
        let (send, driver) = h2::client::Builder::new()
            .initial_window_size(WINDOW)
            .initial_connection_window_size(CONNECTION_WINDOW)
            .max_send_buffer_size(128 * 1024)
            .max_header_list_size(2048)
            .enable_push(false)
            .handshake::<_, Bytes>(io)
            .await
            .context("direct_unreachable")?;
        let active = Arc::new(());
        let path = Self {
            send,
            active: Arc::downgrade(&active),
            generation: s.generation,
            network: crate::connectivity::generation(),
            remote,
        };
        let stop = node.shutdown.clone();
        tokio::spawn(async move {
            let _permit = permit;
            tokio::select! { _=driver=>{}, _=stop.cancelled()=>{}, _=idle(&active)=>{} }
        });
        Ok(path)
    }

    // No SID, preface, target or user payload has been sent at this point.
    pub async fn open(&self) -> Result<Link> {
        let active = self.active.upgrade().context("direct_unreachable")?;
        let request = Request::post(REQUEST).version(Version::HTTP_2).body(())?;
        let mut send = self
            .send
            .clone()
            .ready()
            .await
            .context("direct_unreachable")?;
        let (response, tx) = send
            .send_request(request, false)
            .context("direct_unreachable")?;
        let response = response.await.context("direct_unreachable")?;
        ensure!(response.status() == StatusCode::OK, "peer_protocol");
        Ok(Link::tcp(
            crate::carriers::direct_stream(response.into_body(), tx, active),
            crate::identity::PeerProtocol::Multiplex,
        ))
    }
}

async fn receive(
    node: &Arc<Engine>,
    peer: &str,
    generation: u64,
    mut io: http::Tunnel,
) -> Result<()> {
    let mut header = [0u8; flow::HEADER_LEN];
    io.read_exact(&mut header).await?;
    ensure!(&header[..4] == b"AWA1", "forbidden");
    let sid = hex::encode(&header[4..20]);
    let st = node.state();
    let session = st.sessions.get(&sid).context("forbidden")?;
    ensure!(
        generation == st.generation
            && possible(&st, session)
            && session.peer == peer
            && !session.outgoing
            && session.header() == header
            && session.awaiting_direct(),
        "forbidden"
    );
    session.offer_direct(Link::tcp(io, crate::identity::PeerProtocol::Multiplex));
    Ok(())
}

pub fn serve(node: Arc<Engine>, peer: String, io: http::Tunnel) -> Result<()> {
    let generation = {
        let st = node.state();
        ensure!(super::consenting(&st) && st.approved(&peer), "forbidden");
        st.generation
    };
    let permit = node
        .tcp_channels
        .clone()
        .try_acquire_owned()
        .context("capacity")?;
    tokio::spawn(async move {
        let _permit = permit;
        let handshake = h2::server::Builder::new()
            .initial_window_size(WINDOW)
            .initial_connection_window_size(CONNECTION_WINDOW)
            .max_send_buffer_size(128 * 1024)
            .max_header_list_size(2048)
            .max_concurrent_streams(crate::model::MAX_FLOWS as u32)
            .handshake::<_, Bytes>(io);
        let Ok(Ok(mut connection)) = timeout(Duration::from_secs(3), handshake).await else {
            return;
        };
        let active = Arc::new(());
        let expired = idle(&active);
        tokio::pin!(expired);
        let mut pending = FuturesUnordered::new();
        loop {
            tokio::select! {
                _=node.shutdown.cancelled()=>break,
                _=&mut expired=>break,
                Some(_)=pending.next(), if !pending.is_empty()=>{},
                incoming=connection.accept()=>{
                    let Some(Ok((request,mut response)))=incoming else {break};
                    if request.method()!=hyper::Method::POST || request.uri()!=REQUEST
                        || !request.headers().is_empty() || pending.len()>=16 {
                        response.send_reset(h2::Reason::REFUSED_STREAM);
                        continue;
                    }
                    let Ok(tx)=response.send_response(Response::new(()),false) else {continue};
                    let io=crate::carriers::direct_stream(request.into_body(),tx,active.clone());
                    pending.push(timeout(Duration::from_secs(3), receive(&node,&peer,generation,io)));
                }
            }
        }
    });
    Ok(())
}
