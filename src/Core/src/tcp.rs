//! Optional direct TLS transport. One authenticated stream per flow. A SYN
//! or TLS handshake cannot select a target; both must pass the AWA preface.
use crate::{
    engine::{Engine, State, reason},
    flow::{self, HEADER_LEN, Link, Session},
    http, identity,
};
use anyhow::{Context, Result, bail, ensure};
use futures_util::{StreamExt, stream::FuturesUnordered};
use std::{
    net::{IpAddr, SocketAddr},
    sync::Arc,
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpSocket, TcpStream},
    sync::Semaphore,
    time::{sleep, timeout},
};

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
fn listen(v6: bool, port: u16, punch: bool) -> Result<TcpListener> {
    let s = socket(v6, punch)?;
    s.bind(bind_addr(v6, port))?;
    Ok(s.listen(64)?)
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
                node.state().tcp_ports[family] = 0;
            }
        }
        tokio::select! {_=node.shutdown.cancelled()=>break,_=sleep(Duration::from_millis(500))=>{}}
    }
}
async fn incoming_stream(node: Arc<Engine>, stream: TcpStream) -> Result<()> {
    let identity = node.identity.get().context("not_ready")?;
    stream.set_nodelay(true)?;
    let mut tls = tokio_rustls::TlsAcceptor::from(identity.server.clone())
        .accept(stream)
        .await?;
    ensure!(
        tls.get_ref().1.alpn_protocol() == Some(identity::ALPN),
        "peer_protocol"
    );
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
    let mut header = [0u8; HEADER_LEN];
    tls.read_exact(&mut header).await?;
    let link = Link::tcp(Box::new(tls));
    if header.starts_with(b"AWAT") {
        let id = hex::encode(&header[4..20]);
        let st = node.state();
        let s = st.sessions.get(&id).context("unknown_session")?;
        if s.is_offline() {
            ensure!(
                st.profile
                    .personal
                    .pair
                    .as_ref()
                    .is_some_and(|p| p.peer == peer)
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

async fn contact(
    node: &Engine,
    peer: &str,
    addr: SocketAddr,
    port: u16,
    reuse: bool,
    reverse: bool,
) -> Result<(http::Tunnel, bool)> {
    let stream = async {
        if reuse && cfg!(unix) && port != 0 {
            let sock = socket(addr.is_ipv6(), true)?;
            if sock.bind(bind_addr(addr.is_ipv6(), port)).is_ok() {
                return Ok::<_, anyhow::Error>(sock.connect(addr).await?);
            }
        }
        Ok(TcpStream::connect(addr).await?)
    }
    .await
    .context("direct_unreachable")?;
    stream.set_nodelay(true)?;
    // Both peers can complete connect() during a simultaneous open. In that
    // case the origin already sent ClientHello. A regular reverse connection
    // reaches a passive server, which waits for our own ClientHello instead.
    let simultaneous = if reverse && reuse {
        let mut first = [0u8; 1];
        matches!(
            timeout(Duration::from_millis(130), stream.peek(&mut first)).await,
            Ok(Ok(1))
        )
    } else {
        false
    };
    let tls = http::peer_tls(
        node.identity.get().context("not_ready")?,
        peer,
        !simultaneous,
        stream,
    )
    .await?;
    Ok((tls, simultaneous))
}
async fn race(node: &Arc<Engine>, s: &Session, hosts: &[SocketAddr]) -> Result<(Link, bool)> {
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
            contact(node, &s.peer, addr, port, reuse, !s.outgoing).await
        });
    }
    while let Some(result) = paths.next().await {
        match result {
            Ok((wire, simultaneous)) => return Ok((Link::tcp(wire), simultaneous)),
            Err(e) if reason(&e) == "direct_unreachable" => {}
            Err(e) => return Err(e),
        }
    }
    bail!("direct_unreachable")
}
pub async fn dial(node: &Arc<Engine>, s: &Session, hosts: &[SocketAddr]) -> Result<Link> {
    if hosts.is_empty() || !node.state().profile.personal.tcp {
        bail!("direct_unreachable")
    }
    timeout(Duration::from_millis(1800), async {
        tokio::select! {
            biased;
            link=s.reverse_tcp()=>Ok(link),
            result=race(node,s,hosts)=>match result{
                Err(e) if reason(&e)=="direct_unreachable" && (!s.is_offline() || node.state().profile.personal.punch)=>
                    timeout(Duration::from_millis(220),s.reverse_tcp()).await.map_err(|_|e),
                result=>result.map(|(link,_)|link)
            }
        }
    })
    .await
    .context("direct_unreachable")?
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
            let (wire, simultaneous) = contact(&node, &peer, dest, port, true, true).await?;
            let mut link = Link::tcp(wire);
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
            let (mut link, simultaneous) = race(&node, &s, &hosts).await?;
            ensure!(s.awaiting_direct() && s.valid(), "expired");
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
