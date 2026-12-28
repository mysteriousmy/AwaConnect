//! Independent peers have no broker to announce a new listener or coordinate
//! two TCP SYNs. Use mutual TLS on a previously authorized QUIC path for this
//! small control exchange. It cannot carry application data or grant access.
use crate::{
    direct,
    engine::{Engine, State},
    flow::{HEADER_LEN, Session},
    model::*,
    offline::Hints,
};
use anyhow::{Context, Result, ensure};
use bytes::Bytes;
use quinn::Connection;
use std::{
    net::SocketAddr,
    sync::{Arc, Weak},
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    time::timeout,
};

pub const MAGIC: &[u8; 4] = b"AWX1";
pub const SIZE: usize = 10;
const TTL: u64 = 86400;

#[derive(Default)]
pub struct Control {
    // Must never extend the lifetime of an idle link.
    path: Weak<Connection>,
    last: Option<(SocketAddr, [u8; SIZE], u64)>,
    // A UDP-blocked network should cost one short probe, not one per TCP
    // flow in a multi-port app. Never skip the only way to learn an address.
    timed_out: Option<Instant>,
    requests: std::collections::VecDeque<(Instant, [u8; 16])>,
    dialing: bool,
}

impl Control {
    pub fn close(self) {
        if let Some(c) = self.path.upgrade() {
            c.close(1u32.into(), b"disconnect");
        }
    }
}

fn paired(st: &State, peer: &str) -> bool {
    st.profile.personal.paired(peer).is_some() && st.offline_peer(peer)
}

// Never accept an address supplied by a control message. The IP always comes
// from a path validated by QUIC. The peer attests its actual listener port,
// which may differ from the QUIC port, and a TCP gateway lease if available.
fn ports(st: &State, remote: SocketAddr) -> [u8; SIZE] {
    let mut buf = [0; SIZE];
    buf[..4].copy_from_slice(b"AWH1");
    if st.profile.personal.tcp {
        let port = st.tcp_ports[usize::from(remote.is_ipv6())];
        buf[4] = 1 | (u8::from(st.profile.personal.punch) << 1);
        buf[5..7].copy_from_slice(&port.to_be_bytes());
        if let Some(mapped) = st.mapped[1]
            .filter(|addr| addr.is_ipv4() == remote.is_ipv4() && !direct::internal(remote.ip()))
        {
            buf[7..9].copy_from_slice(&mapped.port().to_be_bytes());
        }
    }
    buf
}

fn parse(ip: SocketAddr, buf: &[u8; SIZE], local: bool) -> Option<Vec<SocketAddr>> {
    if &buf[..4] != b"AWH1"
        || !matches!(buf[4], 0 | 1 | 3)
        || buf[9] != 0
        || !direct::allowed(ip, local)
    {
        return None;
    }
    let mut tcp = Vec::with_capacity(2);
    for n in [7, 5] {
        let port = u16::from_be_bytes([buf[n], buf[n + 1]]);
        if port == 0 {
            continue;
        }
        let addr = SocketAddr::new(ip.ip(), port);
        if buf[4] == 0 || !direct::allowed(addr, local) {
            return None;
        }
        if !tcp.contains(&addr) {
            tcp.push(addr)
        }
    }
    Some(tcp)
}

fn learn(
    st: &mut State,
    peer: &str,
    remote: SocketAddr,
    buf: [u8; SIZE],
) -> Option<Vec<SocketAddr>> {
    if !paired(st, peer) {
        return None;
    }
    let tcp = parse(remote, &buf, st.local.is_some_and(|ip| ip.is_loopback()))?;
    let control = st.coord.entry(peer.to_owned()).or_default();
    control.timed_out = None;
    if buf[4] != 0 && tcp.is_empty() {
        return Some(tcp);
    } // listener is starting
    let time = now();
    if let Some((previous, old, at)) = control.last {
        if previous == remote && old == buf && at.saturating_add(3600) > time {
            return Some(tcp);
        }
        // Throttle repeated, authenticated but unwanted updates.
        if previous != remote && at == time {
            return Some(tcp);
        }
    }
    control.last = Some((remote, buf, time));
    let mut hints = Hints::new(vec![remote], tcp.clone());
    hints.expires = time + TTL;
    st.remember_path(peer, hints);
    Some(tcp)
}

pub fn receive(node: &Engine, conn: &Connection, peer: &str, packet: &[u8]) {
    if let Ok(buf) = packet.try_into() {
        learn(&mut node.state(), peer, conn.remote_address(), buf);
    }
}

#[derive(Default)]
pub struct Announce {
    previous: Option<(SocketAddr, [u8; SIZE])>,
    left: u8,
    refresh: u64,
}
impl Announce {
    pub fn tick(&mut self, node: &Engine, conn: &Arc<Connection>, peer: &str) {
        let addr = conn.remote_address();
        let buf = {
            let mut st = node.state();
            if !paired(&st, peer) {
                return;
            }
            if self.previous.is_none()
                || st
                    .coord
                    .get(peer)
                    .is_none_or(|c| c.path.strong_count() == 0)
            {
                st.coord.entry(peer.to_owned()).or_default().path = Arc::downgrade(conn);
            }
            ports(&st, addr)
        };
        let fingerprint = (addr, buf);
        if self.previous != Some(fingerprint) || self.refresh <= now() {
            self.previous = Some(fingerprint);
            self.refresh = now() + 1800;
            self.left = 3;
        }
        if self.left != 0 && conn.datagram_send_buffer_space() >= SIZE {
            let _ = conn.send_datagram(Bytes::copy_from_slice(&buf));
            self.left -= 1;
        }
    }
}

pub async fn answer(
    node: &Arc<Engine>,
    conn: &Connection,
    peer: &str,
    io: &mut (impl AsyncReadExt + AsyncWriteExt + Unpin),
) -> Result<()> {
    let mut offer = [0; SIZE];
    let mut header = [0; HEADER_LEN];
    io.read_exact(&mut offer).await?;
    io.read_exact(&mut header).await?;
    let addr = conn.remote_address();
    let (reply, reverse) = {
        let mut st = node.state();
        ensure!(paired(&st, peer) && st.allow_incoming(), "forbidden");
        let tcp =
            learn(&mut st, peer, addr, offer).ok_or_else(|| anyhow::anyhow!("invalid_request"))?;
        let local = ports(&st, addr);
        let mut reverse = None;
        if offer[4] == 3
            && local[4] == 3
            && let Some(dest) = tcp.first()
        {
            ensure!(crate::flow::can_coordinate(&st, peer, &header), "forbidden");
            let requests = &mut st.coord.get_mut(peer).context("forbidden")?.requests;
            requests.retain(|(t, _)| t.elapsed() < Duration::from_secs(2));
            let sid: [u8; 16] = header[4..20].try_into().unwrap();
            if requests.len() < 16 && !requests.iter().any(|(_, id)| id == &sid) {
                requests.push_back((Instant::now(), sid));
                reverse = Some(*dest);
            }
        }
        (local, reverse)
    };
    io.write_all(&reply).await?;
    io.flush().await?;
    if let Some(dest) = reverse {
        crate::tcp::paired_reverse(node.clone(), peer.to_string(), header, dest);
    }
    Ok(())
}

async fn exchange(
    node: &Arc<Engine>,
    session: &Session,
    conn: &Connection,
) -> Result<Vec<SocketAddr>> {
    let addr = conn.remote_address();
    let local = {
        let st = node.state();
        ensure!(
            paired(&st, &session.peer) && session.usable_path(&st),
            "forbidden"
        );
        ports(&st, addr)
    };
    let (mut tx, mut rx) = conn.open_bi().await?;
    let mut frame = [0; 4 + SIZE + HEADER_LEN];
    frame[..4].copy_from_slice(MAGIC);
    frame[4..4 + SIZE].copy_from_slice(&local);
    frame[4 + SIZE..].copy_from_slice(&session.header());
    tx.write_all(&frame).await?;
    tx.finish()?;
    let mut buf = [0; SIZE];
    rx.read_exact(&mut buf).await?;
    let tcp = learn(&mut node.state(), &session.peer, addr, buf)
        .ok_or_else(|| anyhow::anyhow!("invalid_request"))?;
    if tcp.is_empty() && buf[4] != 0 {
        anyhow::bail!("direct_unreachable")
    }
    Ok(tcp)
}

// No shared blocking dial lock: followers can still use their known TCP
// endpoints. The RAII guard is dropped on cancellation or handover.
struct Dial<'a>(&'a Engine, &'a str);
impl Drop for Dial<'_> {
    fn drop(&mut self) {
        if let Some(c) = self.0.state().coord.get_mut(self.1) {
            c.dialing = false;
        }
    }
}

async fn signal(node: &Arc<Engine>, session: &Session) -> Result<Vec<SocketAddr>> {
    let (path, candidates) = {
        let st = node.state();
        ensure!(
            paired(&st, &session.peer) && session.usable_path(&st),
            "forbidden"
        );
        let live = st
            .coord
            .get(&session.peer)
            .and_then(|c| c.path.upgrade())
            .filter(|c| {
                c.close_reason().is_none() && !st.path_interrupted(&session.peer, c.stable_id())
            });
        (live, st.hints_for(&session.peer).udp)
    };
    if let Some(c) = path {
        return exchange(node, session, &c).await;
    }
    {
        let mut st = node.state();
        ensure!(paired(&st, &session.peer), "forbidden");
        let c = st.coord.entry(session.peer.clone()).or_default();
        ensure!(!c.dialing, "direct_unreachable");
        c.dialing = true;
    }
    let _guard = Dial(node, &session.peer);
    let direct = node
        .direct
        .get()
        .ok_or_else(|| anyhow::anyhow!("direct_unreachable"))?;
    let conn = direct.control_link(node, &session.peer, candidates).await?;
    let result = exchange(node, session, &conn).await;
    conn.close(0u32.into(), b"coordinated");
    result
}

pub async fn prepare(
    node: &Arc<Engine>,
    session: &Session,
    mut known: Vec<SocketAddr>,
) -> Result<Vec<SocketAddr>> {
    if !session.is_offline() || session.is_notice() {
        return Ok(known);
    }
    {
        let st = node.state();
        if !paired(&st, &session.peer) || !st.profile.personal.tcp {
            return Ok(known);
        }
        if crate::tcp::independent_endpoint(&st, &session.peer).is_some_and(|a| known.contains(&a))
        {
            return Ok(known);
        }
        if !known.is_empty()
            && (!st.profile.personal.punch
                || st
                    .coord
                    .get(&session.peer)
                    .and_then(|c| c.timed_out)
                    .is_some_and(|when| when.elapsed() < Duration::from_secs(3)))
        {
            return Ok(known);
        }
    }
    let budget = if known.is_empty() { 1800 } else { 400 };
    match timeout(Duration::from_millis(budget), signal(node, session)).await {
        Ok(Ok(fresh)) => {
            if fresh.is_empty() {
                return Ok(fresh);
            }
            known.retain(|x| !fresh.contains(x));
            known.splice(0..0, fresh);
            known.truncate(8);
        }
        Ok(Err(e))
            if matches!(
                crate::engine::reason(&e),
                "forbidden" | "identity_mismatch" | "peer_tls"
            ) =>
        {
            return Err(e);
        }
        _ if known.is_empty() => anyhow::bail!("direct_unreachable"),
        Err(_) => {
            if let Some(c) = node.state().coord.get_mut(&session.peer) {
                c.timed_out = Some(Instant::now());
            }
        }
        _ => {}
    }
    Ok(known)
}
