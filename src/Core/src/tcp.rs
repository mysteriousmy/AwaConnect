//! Optional direct TLS transport. One authorized stream per flow. A SYN
//! or TLS handshake cannot select a target; both must pass the AWA preface.
pub(crate) mod files;
pub(crate) mod mux;
use crate::{
    engine::{Engine, State, reason},
    flow::{self, HEADER_LEN, Link, Session},
    http,
    identity::{self, PeerProtocol},
};
use anyhow::{Context, Result, bail, ensure};
use futures_util::{StreamExt, stream::FuturesUnordered};
pub use mux::Slot;
use std::{
    net::{IpAddr, SocketAddr},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpSocket, TcpStream},
    sync::Semaphore,
    time::{sleep, timeout},
};

pub(crate) fn independent_endpoint(st: &State, peer: &str) -> Option<SocketAddr> {
    st.helper
        .streams
        .endpoint(st, peer)
        .or_else(|| files::endpoint(st, peer))
}

fn socket(v6: bool, reuse: bool) -> Result<TcpSocket> {
    let sock = if v6 {
        TcpSocket::new_v6()?
    } else {
        TcpSocket::new_v4()?
    };
    if v6 {
        socket2::SockRef::from(&sock).set_only_v6(true)?;
    }
    #[cfg(unix)]
    if reuse {
        sock.set_reuseaddr(true)?;
    }
    #[cfg(any(target_os = "linux", target_os = "android", target_os = "macos"))]
    if reuse {
        sock.set_reuseport(true)?;
    }
    let _ = reuse;
    Ok(sock)
}
fn bind_addr(v6: bool, port: u16) -> SocketAddr {
    if v6 {
        SocketAddr::from(([0u16; 8], port))
    } else {
        SocketAddr::from(([0u8; 4], port))
    }
}
// Never advertise the ephemeral fallback socket as a listening port.
pub(crate) async fn observe_on(port: u16, server: SocketAddr) -> Result<TcpStream> {
    ensure!(port >= 1024 && server.is_ipv4(), "not_ready");
    let sock = socket(false, true)?;
    sock.bind(bind_addr(false, port))?;
    Ok(sock.connect(server).await?)
}

fn listen(v6: bool, port: u16, punch: bool) -> Result<TcpListener> {
    let s = socket(v6, punch)?;
    s.bind(bind_addr(v6, port))?;
    Ok(s.listen(64)?)
}

// The controller can observe the source of a second TLS connection from
// our *actual* listener port. Never infer a TCP mapping from the UDP port.
// One active observation per control generation, only for opt-in listeners.
pub struct Observer {
    server: SocketAddr,
    next: Instant,
    pending: Option<(Instant, tokio_util::sync::CancellationToken)>,
    address: Option<(SocketAddr, u16, usize, Instant)>,
}

impl Observer {
    pub fn new(routes: &http::Routes) -> Option<Self> {
        (cfg!(any(
            target_os = "linux",
            target_os = "android",
            target_os = "macos"
        )) && routes.tcp_observer
            && routes.remote.is_ipv4()
            && !routes.remote.ip().is_loopback()
            && crate::direct::internal(routes.local))
        .then(|| Self {
            server: routes.remote,
            next: Instant::now(),
            pending: None,
            address: None,
        })
    }
}

fn consenting(st: &State) -> bool {
    let p = &st.profile.personal;
    p.tcp && p.punch && st.tcp_ports[0] >= 1024 && st.online()
}

pub fn observed(st: &State) -> Option<SocketAddr> {
    let (addr, port, network, expires) = st.tcp_observer.as_ref()?.address?;
    (consenting(st)
        && st.tcp_ports[0] == port
        && network == crate::connectivity::generation()
        && Instant::now() < expires)
        .then_some(addr)
}

pub fn measure(node: &Arc<Engine>) {
    let mut st = node.state();
    if !consenting(&st) {
        return;
    }
    let Some(probe) = st.tcp_observer.as_mut() else {
        return;
    };
    let at = Instant::now();
    if at < probe.next {
        return;
    }
    probe.next = at + Duration::from_secs(75);
    let signal = tokio_util::sync::CancellationToken::new();
    probe.pending = Some((at, signal.clone()));
    let done = signal.drop_guard();
    let server = probe.server;
    let network = crate::connectivity::generation();
    let (port, generation) = (st.tcp_ports[0], st.generation);
    let Some(center) = &st.profile.center else {
        return;
    };
    let endpoint = center.endpoint.clone();
    drop(st);
    let node = node.clone();
    tokio::spawn(async move {
        let _done = done;
        let query = async {
            let stream = observe_on(port, server).await?;
            let identity = node.identity.get().context("not_ready")?;
            http::observed_tcp(stream, &endpoint, &identity).await
        };
        let result = tokio::select! {
            _=node.shutdown.cancelled()=>return,
            result=timeout(Duration::from_secs(3), query)=>result,
        };
        let mut st = node.state();
        if st.generation != generation
            || network != crate::connectivity::generation()
            || !consenting(&st)
            || st.tcp_ports[0] != port
        {
            return;
        }
        let Some(probe) = st.tcp_observer.as_mut() else {
            return;
        };
        if let Ok(Ok(addr)) = result
            && addr.is_ipv4()
            && crate::direct::allowed(addr, false)
            && !crate::direct::internal(addr.ip())
        {
            let changed = probe.address.is_none_or(|(previous, ..)| previous != addr);
            probe.address = Some((
                addr,
                port,
                network,
                Instant::now() + Duration::from_secs(120),
            ));
            if changed {
                st.offline.due = 0;
            }
        }
    });
}

// A fresh listener can precede its measured address by three RTTs.
// Avoid racing an incomplete list against the other endpoint's SYN.
// Bound the delay once per observation, not once per queued application.
pub async fn complete(node: &Engine, message: &mut crate::model::Signal) {
    if message.tcp.is_empty() || !matches!(message.op.as_str(), "open" | "accept") {
        return;
    }
    let pending = {
        let st = node.state();
        if !consenting(&st) {
            return;
        }
        if let Some(addr) = observed(&st) {
            if message.tcp.len() < 8 && !message.tcp.contains(&addr) {
                message.tcp.push(addr);
            }
            return;
        }
        st.tcp_observer
            .as_ref()
            .and_then(|probe| probe.pending.clone())
    };
    if let Some((at, done)) = pending {
        let remaining = Duration::from_millis(350).saturating_sub(at.elapsed());
        if !remaining.is_zero() && !done.is_cancelled() {
            let _ = timeout(remaining, done.cancelled()).await;
        }
        let st = node.state();
        if !consenting(&st) {
            message.tcp.clear();
        } else if let Some(addr) = observed(&st)
            && message.tcp.len() < 8
            && !message.tcp.contains(&addr)
        {
            message.tcp.push(addr);
        }
    }
}

pub fn candidates(st: &State, ads: &[IpAddr]) -> Vec<SocketAddr> {
    if !st.profile.personal.tcp {
        return vec![];
    }
    let mut result = Vec::new();
    let local = st.local.is_some_and(|ip| ip.is_loopback());
    for addr in st
        .local
        .into_iter()
        .chain(st.alternate)
        .chain(ads.iter().copied())
        .map(|ip| SocketAddr::new(ip, st.tcp_ports[usize::from(ip.is_ipv6())]))
        .chain(st.mapped[1])
        .chain(observed(st))
    {
        if crate::direct::allowed(addr, local) && !result.contains(&addr) {
            result.push(addr)
        }
    }
    result.truncate(8);
    result
}
pub async fn supervise(node: Arc<Engine>, v6: bool) {
    let family = usize::from(v6);
    let budget = Arc::new(Semaphore::new(24));
    loop {
        let (enabled, punch) = {
            let st = node.state();
            (st.profile.personal.tcp, st.profile.personal.punch)
        };
        if enabled {
            let requested = node.direct.get().map_or(0, |d| d.ports()[family]);
            let listener = listen(v6, requested, punch).or_else(|e| {
                if node.opts.udp_port.is_none() {
                    listen(v6, 0, punch)
                } else {
                    Err(e)
                }
            });
            if let Ok(listener) = listener
                && let Ok(addr) = listener.local_addr()
            {
                {
                    let mut st = node.state();
                    st.tcp_ports[family] = addr.port();
                    st.offline.due = 0;
                }
                if !v6 && punch {
                    measure(&node);
                }
                let mut check = tokio::time::interval(Duration::from_millis(500));
                loop {
                    tokio::select! {
                        _=node.shutdown.cancelled()=>return,
                        _=check.tick()=>{
                            let st=node.state();
                            if !st.profile.personal.tcp || st.profile.personal.punch!=punch{break}
                        }
                        incoming=listener.accept()=>{
                            let Ok((stream,_))=incoming else {break};
                            if !node.state().allow_incoming(){continue}
                            let Ok(slot)=budget.clone().try_acquire_owned() else {continue};
                            let node=node.clone();
                            tokio::spawn(async move{
                                let _slot=slot;
                                let _=timeout(Duration::from_secs(5),incoming_stream(node,stream)).await;
                            });
                        }
                    }
                }
                let mut st = node.state();
                st.tcp_ports[family] = 0;
                if !v6 && let Some(probe) = st.tcp_observer.as_mut() {
                    probe.address = None;
                    probe.next = Instant::now();
                }
                if !v6 {
                    st.tcp_paths.clear();
                }
            }
        }
        tokio::select! {_=node.shutdown.cancelled()=>break,_=sleep(Duration::from_millis(500))=>{}}
    }
}
async fn incoming_stream(node: Arc<Engine>, stream: TcpStream) -> Result<()> {
    let identity = node.identity.get().context("not_ready")?;
    stream.set_nodelay(true)?;
    let allowed = {
        let st = node.state();
        consenting(&st) || st.helper.streams.listening(&st) || st.file_checks.tcp.is_some()
    };
    let mut tls = tokio_rustls::TlsAcceptor::from(mux::server(&identity, allowed))
        .accept(stream)
        .await?;
    let protocol = PeerProtocol::negotiated(tls.get_ref().1.alpn_protocol(), allowed)?;
    let peer = identity::leaf_id(
        tls.get_ref()
            .1
            .peer_certificates()
            .and_then(|c| c.first())
            .context("peer_tls")?,
    )?;
    {
        let st = node.state();
        ensure!(
            st.profile.personal.tcp && (st.approved(&peer) || st.offline_peer(&peer)),
            "forbidden"
        );
    }
    if protocol.multiplex() {
        return mux::serve(node, peer, Box::new(tls), protocol);
    }
    let mut header = [0u8; HEADER_LEN];
    tls.read_exact(&mut header).await?;
    let link = Link::tcp(Box::new(tls), protocol);
    if header.starts_with(b"AWAT") {
        let id = hex::encode(&header[4..20]);
        let st = node.state();
        let s = st.sessions.get(&id).context("unknown_session")?;
        if s.is_offline() {
            ensure!(
                st.profile.personal.paired(&peer).is_some()
                    && st.profile.personal.punch
                    && st.offline_peer(&peer),
                "forbidden"
            );
            header[..4].copy_from_slice(b"AWAO");
        } else {
            header[..4].copy_from_slice(b"AWA1");
        }
        ensure!(
            s.peer == peer
                && s.outgoing
                && header == s.header()
                && s.valid()
                && s.awaiting_direct(),
            "forbidden"
        );
        s.offer_tcp(link);
    } else {
        flow::accept_direct(&node, &peer, header, link)?;
    }
    Ok(())
}

struct Handshake {
    wire: http::Tunnel,
    remote: SocketAddr,
    simultaneous: bool,
    protocol: PeerProtocol,
}

async fn contact(
    node: &Engine,
    peer: &str,
    addr: SocketAddr,
    port: u16,
    reuse: bool,
    reverse: bool,
    multiplex: bool,
) -> Result<Handshake> {
    let (stream, bound) = async {
        if reuse && cfg!(unix) && port != 0 {
            let sock = socket(addr.is_ipv6(), true)?;
            if sock.bind(bind_addr(addr.is_ipv6(), port)).is_ok() {
                // SO_REUSEPORT can allow bind even when another application
                // or catalogue flow owns this exact TCP tuple. Only a local
                // tuple collision may fall back to an ephemeral source port.
                // No TLS handshake or application bytes have been sent.
                match sock.connect(addr).await {
                    Ok(stream) => return Ok::<_, anyhow::Error>((stream, true)),
                    Err(e)
                        if matches!(
                            e.kind(),
                            std::io::ErrorKind::AddrInUse | std::io::ErrorKind::AddrNotAvailable
                        ) => {}
                    Err(e) => return Err(e.into()),
                }
            }
        }
        Ok((TcpStream::connect(addr).await?, false))
    }
    .await
    .context("direct_unreachable")?;
    stream.set_nodelay(true)?;
    // Both peers can complete connect() during a simultaneous open. In that
    // case the origin already sent ClientHello. A regular reverse connection
    // reaches a passive server, which waits for our own ClientHello instead.
    let simultaneous = if reverse && bound {
        let mut first = [0u8; 1];
        matches!(
            timeout(Duration::from_millis(130), stream.peek(&mut first)).await,
            Ok(Ok(1))
        )
    } else {
        false
    };
    let (wire, protocol) = http::negotiated_peer_tls(
        node.identity.get().as_deref().context("not_ready")?,
        peer,
        !simultaneous,
        stream,
        multiplex && (!reverse || simultaneous),
    )
    .await?;
    Ok(Handshake {
        wire,
        remote: addr,
        simultaneous,
        protocol,
    })
}
async fn race(
    node: &Arc<Engine>,
    s: &Session,
    hosts: &[SocketAddr],
    multiplex: bool,
) -> Result<Handshake> {
    let (local, own, ports, punch) = {
        let st = node.state();
        ensure!(st.profile.personal.tcp, "direct_unreachable");
        (
            st.local.is_some_and(|ip| ip.is_loopback()),
            candidates(&st, &node.opts.advertise),
            st.tcp_ports,
            st.profile.personal.punch,
        )
    };
    // Independent notices have no matching simultaneous-open request (see
    // coord::prepare). Reusing our listener can join the peer's concurrent
    // catalog read to this outbound notice. Both would send ClientHello.
    // Keep the listener tuple available for coordinated connections.
    let reuse = punch && !(s.is_offline() && s.is_notice());
    let mut paths = FuturesUnordered::new();
    for (i, addr) in hosts
        .iter()
        .copied()
        .take(8)
        .filter(|a| crate::direct::allowed(*a, local) && !own.contains(a))
        .enumerate()
    {
        paths.push(async move {
            sleep(Duration::from_millis(i as u64 * 65)).await;
            let port = ports[usize::from(addr.is_ipv6())];
            let share = multiplex
                && reuse
                && addr.is_ipv4()
                && !crate::direct::internal(addr.ip())
                && !addr.ip().is_loopback();
            // Race the prepared TCP connection alongside ordinary LAN
            // and IPv6 paths. A slow TCP observer must not block either.
            if share
                && s.is_offline()
                && let Some(handshake) = files::claim(node, s, addr).await?
            {
                return Ok(handshake);
            }
            contact(node, &s.peer, addr, port, reuse, !s.outgoing, share).await
        });
    }
    while let Some(result) = paths.next().await {
        match result {
            Ok(opened) => return Ok(opened),
            Err(e) if reason(&e) == "direct_unreachable" => {}
            Err(e) => return Err(e),
        }
    }
    bail!("direct_unreachable")
}

// A successful relay after a failed direct race is a useful hint for the
// next port of the same app. Never turn that hint into a routing policy.
#[derive(PartialEq, Eq)]
pub(crate) struct Route {
    generation: u64,
    network: usize,
    punch: bool,
    local: Vec<SocketAddr>,
    remote: Vec<SocketAddr>,
}

impl Route {
    pub fn new(node: &Engine, st: &State, remote: &[SocketAddr]) -> Self {
        Self {
            generation: st.generation,
            network: crate::connectivity::generation(),
            punch: st.profile.personal.punch,
            local: candidates(st, &node.opts.advertise),
            remote: remote.to_vec(),
        }
    }

    // Limit only the speculative LAN race. Explicit TCP, simultaneous
    // open, public addresses and paths without a relay keep the full budget.
    pub fn local_only(&self) -> bool {
        !self.punch && self.remote.iter().all(|a| {
            crate::direct::internal(a.ip())
                || a.ip().is_loopback()
                || matches!(a.ip(), IpAddr::V4(ip) if matches!(ip.octets(), [198, 18 | 19, _, _]))
        })
    }
}

pub fn warm(st: &State, s: &Session, hosts: &[SocketAddr]) -> bool {
    mux::possible(st, s)
        && st.tcp_paths.get(&s.peer).is_some_and(|slot| {
            slot.try_lock()
                .is_ok_and(|guard| guard.as_ref().is_some_and(|path| path.current(s, hosts)))
        })
}

async fn forward(node: &Arc<Engine>, s: &Session, hosts: &[SocketAddr]) -> Result<Link> {
    let slot = mux::slot(&mut node.state(), s);
    let Some(slot) = slot else {
        let h = race(node, s, hosts, false).await?;
        return Ok(Link::tcp(h.wire, h.protocol));
    };
    // A listener tuple can have only one simultaneous open in flight.
    // Join the existing dial before attempting to reuse the same port.
    let mut path = slot.lock().await;
    ensure!(mux::possible(&node.state(), s) && s.valid(), "forbidden");
    if let Some(existing) = path.as_ref().filter(|p| p.current(s, hosts)) {
        match timeout(Duration::from_millis(650), existing.open()).await {
            Ok(Ok(link)) => return Ok(link),
            Ok(Err(e)) if reason(&e) != "direct_unreachable" => return Err(e),
            _ => {}
        }
    }
    *path = None;
    if s.is_offline() {
        crate::helper::streams::request(node, s, hosts);
    }
    let negotiated = race(node, s, hosts, true).await?;
    if !negotiated.protocol.multiplex() {
        return Ok(Link::tcp(negotiated.wire, negotiated.protocol));
    }
    let fresh = mux::Path::new(
        node,
        s,
        negotiated.wire,
        negotiated.protocol,
        negotiated.remote,
    )
    .await?;
    let link = fresh.open().await?;
    ensure!(mux::possible(&node.state(), s) && s.valid(), "forbidden");
    *path = Some(fresh);
    Ok(link)
}
pub async fn dial(node: &Arc<Engine>, s: &Session, hosts: &[SocketAddr]) -> Result<Link> {
    if hosts.is_empty() || !node.state().profile.personal.tcp {
        bail!("direct_unreachable")
    }
    timeout(Duration::from_millis(1800), async {
        tokio::select! {
            biased;
            link=s.reverse_tcp()=>Ok(link),
            result=forward(node,s,hosts)=>match result{
                Err(e) if reason(&e)=="direct_unreachable" && (!s.is_offline() || node.state().profile.personal.punch)=>
                    timeout(Duration::from_millis(220),s.reverse_tcp()).await.map_err(|_|e),
                result=>result
            }
        }
    })
    .await
    .context("direct_unreachable")?
}

// The helper only synchronizes two consented, measured listeners.
// It receives no session header. A fresh peer TLS handshake plus the
// independent grant for each inner stream are both still required.
pub(crate) fn assisted_reverse(node: Arc<Engine>, peer: String, dest: SocketAddr) {
    tokio::spawn(async move {
        let attempt = async {
            let port = {
                let st = node.state();
                ensure!(
                    st.helper.streams.endpoint(&st, &peer) == Some(dest)
                        && !candidates(&st, &node.opts.advertise).contains(&dest),
                    "forbidden"
                );
                st.tcp_ports[0]
            };
            let opened = contact(&node, &peer, dest, port, true, true, true).await?;
            ensure!(
                opened.simultaneous && opened.protocol.multiplex() && {
                    let st = node.state();
                    st.helper.streams.endpoint(&st, &peer) == Some(dest)
                },
                "forbidden"
            );
            mux::serve(node.clone(), peer, opened.wire, opened.protocol)
        };
        tokio::select! {
            _=node.shutdown.cancelled()=>{},
            _=timeout(Duration::from_millis(2250),attempt)=>{}
        }
    });
}

pub fn paired_reverse(
    node: Arc<Engine>,
    peer: String,
    expected: [u8; HEADER_LEN],
    dest: SocketAddr,
) {
    tokio::spawn(async move {
        let attempt = async {
            let port = {
                let st = node.state();
                ensure!(flow::can_coordinate(&st, &peer, &expected), "forbidden");
                let own = candidates(&st, &node.opts.advertise);
                ensure!(!own.contains(&dest), "forbidden");
                st.tcp_ports[usize::from(dest.is_ipv6())]
            };
            ensure!(port != 0, "not_ready");
            let Handshake {
                wire,
                protocol,
                simultaneous,
                ..
            } = contact(&node, &peer, dest, port, true, true, false).await?;
            let mut link = Link::tcp(wire, protocol);
            let mut header = expected;
            if !simultaneous {
                header[..4].copy_from_slice(b"AWAT");
                link.wire.write_all(&header).await?;
                link.wire.flush().await?;
            }
            link.wire.read_exact(&mut header).await?;
            ensure!(
                header == expected && flow::can_coordinate(&node.state(), &peer, &expected),
                "forbidden"
            );
            flow::accept_direct(&node, &peer, header, link)?;
            node.state().event("tcp_coordinated", None);
            Ok::<_, anyhow::Error>(())
        };
        tokio::select! {_=node.shutdown.cancelled()=>{},_=timeout(Duration::from_secs(3),attempt)=>{}}
    });
}

pub fn reverse(node: Arc<Engine>, s: Arc<Session>, hosts: Vec<SocketAddr>) {
    if hosts.is_empty() {
        return;
    }
    tokio::spawn(async move {
        let attempt = async {
            sleep(Duration::from_millis(240)).await;
            if !s.awaiting_direct() || !s.valid() || !node.state().approved(&s.peer) {
                return Ok::<(), anyhow::Error>(());
            }
            let Handshake {
                wire,
                simultaneous,
                protocol,
                ..
            } = race(&node, &s, &hosts, true).await?;
            ensure!(s.awaiting_direct() && s.valid(), "expired");
            if protocol.multiplex() {
                return mux::serve(node.clone(), s.peer.clone(), wire, protocol);
            }
            let mut link = Link::tcp(wire, protocol);
            let mut header = s.header();
            if !simultaneous {
                header[..4].copy_from_slice(b"AWAT");
                link.wire.write_all(&header).await?;
                link.wire.flush().await?;
            }
            link.wire.read_exact(&mut header).await?;
            ensure!(s.valid() && header == s.header(), "forbidden");
            s.offer_direct(link);
            Ok(())
        };
        tokio::select! {_=node.shutdown.cancelled()=>{},_=s.stop.cancelled()=>{},_=timeout(Duration::from_secs(5),attempt)=>{}}
    });
}
