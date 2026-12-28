//! Optional TCP simultaneous open during a signed file handoff. Only
//! people who already enabled TCP punching AND their own automatic STUN
//! observer use this. One measured tuple, no periodic TCP discovery.
use super::*;
use crate::{
    connectivity,
    model::now,
    offline::{Hints, Outbound, Settings},
    stun::refresh::{Provider, public},
};
use tokio::sync::{mpsc, oneshot};

pub(crate) const SUPPORTED: bool = cfg!(any(
    target_os = "linux",
    target_os = "android",
    target_os = "macos"
));

pub(crate) fn enabled(p: &Settings) -> bool {
    SUPPORTED
        && p.helper.is_none()
        && p.tcp
        && p.punch
        && matches!(p.transport, Outbound::Auto | Outbound::Tcp)
        && p.auto_ipv4 == Provider::Custom
}

pub(crate) async fn observe(
    node: &Engine,
    p: &Settings,
    hints: &Hints,
    server: SocketAddr,
    primary: Option<SocketAddr>,
) -> Option<(u16, SocketAddr)> {
    if !enabled(p)
        || p.stun != Some(server)
        || !public(server)
        || hints.tcp.len() >= 8
        || hints.tcp.iter().copied().any(public)
    {
        return None;
    }
    let port = node.state().tcp_ports[0];
    let local = if port >= 1024 {
        port
    } else {
        hints
            .tcp
            .iter()
            .find(|a| a.is_ipv4() && a.port() >= 1024)?
            .port()
    };
    let addr = timeout(
        Duration::from_millis(390),
        crate::stun::observe_tcp(local, server),
    )
    .await
    .ok()??;
    (public(addr)
        && primary.is_none_or(|a| a.ip() == addr.ip())
        && hints.udp.iter().all(|&a| !public(a) || a.ip() == addr.ip())
        && !hints.tcp.contains(&addr))
    .then_some((local, addr))
}

type Claim = oneshot::Sender<TcpStream>;
pub(crate) struct Rendezvous {
    peer: String,
    at: u64,
    network: usize,
    start: Instant,
    expires: u64,
    port: u16,
    remote: SocketAddr,
    parallel_udp: bool,
    tx: mpsc::Sender<Claim>,
}

impl Rendezvous {
    pub(crate) fn start(
        node: &Arc<Engine>,
        peer: &str,
        at: u64,
        expires: u64,
        (port, remote): (u16, SocketAddr),
        issuer: bool,
        parallel_udp: bool,
    ) -> Arc<Self> {
        let (tx, rx) = mpsc::channel(1);
        let instance = Arc::new(Self {
            peer: peer.into(),
            at,
            expires,
            port,
            remote,
            parallel_udp,
            network: connectivity::generation(),
            start: Instant::now(),
            tx,
        });
        let owner = instance.clone();
        let node = node.clone();
        tokio::spawn(async move {
            let cancelled = async {
                loop {
                    sleep(Duration::from_millis(250)).await;
                    let st = node.state();
                    if owner.expired() || !owner.same_pair(&st) || st.recent_quic(&owner.peer) {
                        return;
                    }
                }
            };
            tokio::select! {
                _=node.shutdown.cancelled()=>{},
                _=cancelled=>{},
                _=owner.run(&node,rx,issuer)=>{}
            }
        });
        instance
    }
    pub(crate) fn expired(&self) -> bool {
        self.network != connectivity::generation()
            || self.expires <= now()
            || self.start.elapsed() >= Duration::from_secs(35)
    }
    fn same_pair(&self, st: &State) -> bool {
        enabled(&st.profile.personal)
            && st.offline_peer(&self.peer)
            && st
                .profile
                .personal
                .paired(&self.peer)
                .is_some_and(|p| p.hints.at == self.at)
            && st
                .file_checks
                .tcp
                .as_ref()
                .is_some_and(|r| std::ptr::eq(self, r.as_ref()))
    }
    fn live(&self, st: &State) -> bool {
        !self.expired() && self.same_pair(st) && st.tcp_ports[0] == self.port
    }
    async fn run(
        &self,
        node: &Arc<Engine>,
        mut rx: mpsc::Receiver<Claim>,
        issuer: bool,
    ) -> Result<()> {
        // Let simpler paths complete. TCP is prepared only if the same
        // listener is bound to the port used for the observation.
        sleep(Duration::from_millis(if self.parallel_udp {
            1250
        } else {
            420
        }))
        .await;
        {
            let st = node.state();
            ensure!(
                self.live(&st)
                    && !st.recent_quic(&self.peer)
                    && !candidates(&st, &node.opts.advertise).contains(&self.remote),
                "forbidden"
            );
        }
        let socket = observe_on(self.port, self.remote).await?;
        socket.set_nodelay(true)?;
        // Either device can initiate the first application. A short bias
        // on the issuer resolves simultaneous local claims on a fast link.
        let outgoing = async {
            let claim = rx.recv().await?;
            if issuer {
                sleep(Duration::from_millis(120)).await;
            }
            Some(claim)
        };
        let mut b = [0];
        tokio::select! {
            biased;
            bytes=socket.peek(&mut b)=>{
                ensure!(bytes?==1 && self.live(&node.state()),"forbidden");
                let identity=node.identity.get().context("not_ready")?;
                let (wire,proto)=timeout(Duration::from_secs(3),
                    http::negotiated_peer_tls(&identity,&self.peer,false,socket,true)).await??;
                ensure!(proto==PeerProtocol::Multiplex && self.live(&node.state()),"forbidden");
                mux::serve(node.clone(),self.peer.clone(),wire)?;
            }
            Some(claim)=outgoing=>{
                if self.live(&node.state()) {
                    let _=claim.send(socket);
                }
            }
        }
        Ok(())
    }
}

pub(crate) fn parallel_udp(st: &State, peer: &str) -> bool {
    st.file_checks
        .tcp
        .as_ref()
        .is_some_and(|r| r.peer == peer && r.parallel_udp && r.live(st))
}

pub(crate) fn endpoint(st: &State, peer: &str) -> Option<SocketAddr> {
    let r = st.file_checks.tcp.as_ref()?;
    (r.peer == peer && r.live(st)).then_some(r.remote)
}

// The raw socket is not a Link. Enforce the same pinned peer identity
// and transport negotiation as on an ordinary outgoing TCP connection.
pub(super) async fn claim(
    node: &Engine,
    s: &Session,
    candidate: SocketAddr,
) -> Result<Option<Handshake>> {
    let (remote, rx) = {
        let st = node.state();
        let Some(addr) = endpoint(&st, &s.peer).filter(|a| *a == candidate) else {
            return Ok(None);
        };
        ensure!(
            s.is_offline() && !s.is_notice() && s.usable_path(&st),
            "forbidden"
        );
        let (tx, rx) = oneshot::channel();
        if st
            .file_checks
            .tcp
            .as_ref()
            .is_none_or(|r| r.tx.try_send(tx).is_err())
        {
            return Ok(None);
        }
        (addr, rx)
    };
    let stream = rx.await.context("direct_unreachable")?;
    let identity = node.identity.get().context("not_ready")?;
    let (wire, protocol) =
        http::negotiated_peer_tls(&identity, &s.peer, true, stream, true).await?;
    ensure!(
        protocol == PeerProtocol::Multiplex && endpoint(&node.state(), &s.peer) == Some(remote),
        "forbidden"
    );
    Ok(Some(Handshake {
        wire,
        protocol,
        remote,
        simultaneous: true,
    }))
}
