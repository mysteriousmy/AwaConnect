//! Optional Binding probe for file pairing. The QUIC socket itself sends
//! the request. A response is just a short-lived hint, never authentication.
use crate::{direct, engine::Engine};
use anyhow::{Context, Result, bail, ensure};
use quinn::{
    AsyncUdpSocket, UdpPoller,
    udp::{RecvMeta, Transmit},
};
use std::{
    io::{self, IoSliceMut},
    net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr},
    pin::Pin,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    task::{Context as Cx, Poll, ready},
    time::Duration,
};
use tokio::{net::UdpSocket, sync::oneshot, time::timeout};
pub mod behavior;
pub(crate) mod profile;
pub mod refresh;
const COOKIE: [u8; 4] = [0x21, 0x12, 0xa4, 0x42];

fn request() -> [u8; 20] {
    let mut msg = [0; 20];
    msg[1] = 1;
    msg[4..8].copy_from_slice(&COOKIE);
    getrandom::fill(&mut msg[8..]).expect("system random source unavailable");
    msg
}
fn parse(req: &[u8; 20], packet: &[u8]) -> Option<SocketAddr> {
    binding(req, packet).map(|b| b.mapped)
}
#[derive(Debug)]
struct Binding {
    mapped: SocketAddr,
    other: Option<SocketAddr>,
    origin: Option<SocketAddr>,
}

fn binding(req: &[u8; 20], packet: &[u8]) -> Option<Binding> {
    if packet.len() < 20
        || packet[..2] != [1, 1]
        || packet[4..20] != req[4..20]
        || usize::from(u16::from_be_bytes([packet[2], packet[3]])) + 20 != packet.len()
    {
        return None;
    }
    let (mut mapped, mut other, mut origin) = (None, None, None);
    let mut pos = 20;
    while pos + 4 <= packet.len() {
        let kind = u16::from_be_bytes([packet[pos], packet[pos + 1]]);
        let len = u16::from_be_bytes([packet[pos + 2], packet[pos + 3]]) as usize;
        pos += 4;
        let raw = packet.get(pos..pos + len)?;
        pos += len.next_multiple_of(4);
        if !matches!(kind, 0x20 | 0x802b | 0x802c) {
            continue;
        }
        if !((len == 8 && raw[..2] == [0, 1]) || (len == 20 && raw[..2] == [0, 2])) {
            return None;
        }
        let key = if kind == 0x20 {
            &req[4..]
        } else {
            &[0; 16][..]
        };
        let port = u16::from_be_bytes([raw[2] ^ key[0], raw[3] ^ key[1]]);
        let mut addr = [0u8; 16];
        for (i, b) in raw[4..].iter().enumerate() {
            addr[i] = *b ^ key[i];
        }
        let ip = if len == 8 {
            IpAddr::V4(Ipv4Addr::from(<[u8; 4]>::try_from(&addr[..4]).ok()?))
        } else {
            IpAddr::V6(Ipv6Addr::from(addr))
        };
        let field = match kind {
            0x20 => &mut mapped,
            0x802b => &mut origin,
            _ => &mut other,
        };
        if field.replace(SocketAddr::new(ip, port)).is_some() {
            return None;
        }
    }
    let mapped = mapped?;
    (pos == packet.len() && direct::allowed(mapped, false)).then_some(Binding {
        mapped,
        other,
        origin,
    })
}

#[derive(Debug)]
struct Pending {
    peer: SocketAddr,
    req: [u8; 20],
    answer: oneshot::Sender<SocketAddr>,
}
#[derive(Default, Debug)]
pub struct Probe {
    // An export and a background refresh may share one QUIC socket. Never
    // replace another transaction or let its drop guard clear our response.
    serial: tokio::sync::Mutex<()>,
    pub(crate) watchers: crate::direct::traversal::Watchers,
    active: AtomicBool,
    pending: Mutex<Option<Pending>>,
}
impl Probe {
    fn received(&self, from: SocketAddr, bytes: &[u8]) {
        let mut current = self.pending.lock().unwrap();
        if let Some(p) = current.as_ref()
            && p.peer == from
            && let Some(addr) = parse(&p.req, bytes)
            && from.is_ipv4() == addr.is_ipv4()
            && let Some(p) = current.take()
        {
            let _ = p.answer.send(addr);
        }
    }
    pub async fn query(
        &self,
        socket: &std::net::UdpSocket,
        peer: SocketAddr,
    ) -> Result<SocketAddr> {
        struct Reset<'a>(&'a Probe);
        impl Drop for Reset<'_> {
            fn drop(&mut self) {
                self.0.active.store(false, Ordering::Release);
                *self.0.pending.lock().unwrap() = None;
            }
        }
        let _serial = self.serial.lock().await;
        let (answer, mut result) = oneshot::channel();
        let req = request();
        *self.pending.lock().unwrap() = Some(Pending { peer, req, answer });
        self.active.store(true, Ordering::Release);
        let _reset = Reset(self);
        for ms in [350, 700] {
            socket.send_to(&req, peer)?;
            if let Ok(Ok(addr)) = timeout(Duration::from_millis(ms), &mut result).await {
                return Ok(addr);
            }
        }
        bail!("stun_unreachable")
    }
}
#[derive(Debug)]
pub struct Shared(pub Arc<dyn AsyncUdpSocket>, pub Arc<Probe>);
impl AsyncUdpSocket for Shared {
    fn create_io_poller(self: Arc<Self>) -> Pin<Box<dyn UdpPoller>> {
        self.0.clone().create_io_poller()
    }
    fn try_send(&self, t: &Transmit<'_>) -> io::Result<()> {
        self.0.try_send(t)
    }
    fn local_addr(&self) -> io::Result<SocketAddr> {
        self.0.local_addr()
    }
    fn max_transmit_segments(&self) -> usize {
        self.0.max_transmit_segments()
    }
    fn max_receive_segments(&self) -> usize {
        self.0.max_receive_segments()
    }
    fn may_fragment(&self) -> bool {
        self.0.may_fragment()
    }
    fn poll_recv(
        &self,
        cx: &mut Cx<'_>,
        bufs: &mut [IoSliceMut<'_>],
        meta: &mut [RecvMeta],
    ) -> Poll<io::Result<usize>> {
        let n = ready!(self.0.poll_recv(cx, bufs, meta))?;
        let query = self.1.active.load(Ordering::Acquire);
        let checks = self.1.watchers.active();
        if query || checks {
            for (m, b) in meta.iter().zip(bufs).take(n) {
                for packet in b[..m.len].chunks(m.stride.max(1)) {
                    if query && packet.starts_with(&[1, 1]) {
                        self.1.received(m.addr, packet);
                    }
                    if checks {
                        self.1.watchers.receive(m.addr, packet);
                    }
                }
            }
        }
        // Quinn ignores non-QUIC frames (both high bits are zero).
        Poll::Ready(Ok(n))
    }
}
// Hold an explicitly requested mapping while the user transfers an offer.
// Only the sender's reserved QUIC socket may be used. No response is needed.
pub fn indicate(socket: &std::net::UdpSocket, peer: SocketAddr) {
    let mut msg = request();
    msg[1] = 0x11;
    let _ = socket.send_to(&msg, peer);
}
pub fn keep_offer(node: &Engine, peer: SocketAddr) {
    if let Some(sock) = node.pending_udp.lock().unwrap()[usize::from(peer.is_ipv6())].as_ref() {
        indicate(&sock.socket, peer);
    }
}

pub async fn observe(node: &Engine, peer: SocketAddr) -> Result<SocketAddr> {
    ensure!(
        direct::allowed(peer, false) || refresh::preset_endpoint(peer),
        "invalid_request"
    );
    if let Some(active) = node.direct.get() {
        return active.stun(peer).await;
    }
    let (socket, probe) = {
        let reserved = node.pending_udp.lock().unwrap();
        let slot = reserved[usize::from(peer.is_ipv6())]
            .as_ref()
            .context("no_candidates")?;
        (
            slot.socket.try_clone()?,
            slot.io.as_ref().map(|io| io.probe.clone()),
        )
    };
    if let Some(probe) = probe {
        return probe.query(&socket, peer).await;
    }
    let udp = UdpSocket::from_std(socket)?;
    observe_socket(&udp, peer).await
}

// Only used on an explicitly configured custom STUN endpoint, with
// separate TCP listener and simultaneous-open consent. An observation on
// UDP must never be copied into a TCP candidate (RFC 8489 section 6.2.2).
pub(crate) async fn observe_tcp(port: u16, server: SocketAddr) -> Option<SocketAddr> {
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    let mut stream = crate::tcp::observe_on(port, server).await.ok()?;
    let req = request();
    stream.write_all(&req).await.ok()?;
    let mut response = [0u8; 1536];
    stream.read_exact(&mut response[..20]).await.ok()?;
    let len = u16::from_be_bytes([response[2], response[3]]) as usize;
    if !len.is_multiple_of(4) || len > response.len() - 20 {
        return None;
    }
    stream.read_exact(&mut response[20..20 + len]).await.ok()?;
    parse(&req, &response[..20 + len])
}

pub(crate) async fn observe_socket(udp: &UdpSocket, peer: SocketAddr) -> Result<SocketAddr> {
    let req = request();
    let mut buf = [0; 1536];
    for ms in [350, 700] {
        udp.send_to(&req, peer).await?;
        let wait = async {
            loop {
                let (n, src) = udp.recv_from(&mut buf).await?;
                if src == peer
                    && let Some(addr) = parse(&req, &buf[..n])
                    && addr.is_ipv4() == peer.is_ipv4()
                {
                    return Ok(addr);
                }
            }
        };
        if let Ok(answer) = timeout(Duration::from_millis(ms), wait).await {
            return answer;
        }
    }
    bail!("stun_unreachable")
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn transaction_and_lengths_are_checked() {
        let req = request();
        let mut answer = req.to_vec();
        answer[0] = 1;
        answer[3] = 12;
        answer.extend_from_slice(&[
            0,
            32,
            0,
            8,
            0,
            1,
            0x11,
            0x12,
            0x21 ^ 198,
            0x12 ^ 51,
            0xa4 ^ 100,
            0x42 ^ 7,
        ]);
        assert_eq!(
            parse(&req, &answer).unwrap(),
            "198.51.100.7:12288".parse().unwrap()
        );
        answer[11] ^= 1;
        assert_eq!(parse(&req, &answer), None);
        answer[11] ^= 1;
        answer[23] = 4;
        assert_eq!(parse(&req, &answer), None);
    }
}
