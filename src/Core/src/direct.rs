//! QUIC transport. Each authorized TCP flow gets a stream. UDP associations
//! share the same authenticated connection, keyed by the session ID.
use crate::{
    engine::Engine,
    flow::{HEADER_LEN, Link, Session},
    identity::{self, Identity},
    model::*,
};
use anyhow::{Context, Result, bail, ensure};
pub(crate) mod traversal;
use bytes::Bytes;
use futures_util::{StreamExt, stream::FuturesUnordered};
use quinn::{
    Connection, Endpoint, TransportConfig,
    crypto::rustls::{QuicClientConfig, QuicServerConfig},
};
use rustls::pki_types::CertificateDer;
use socket2::{Domain, Socket, Type};
use std::{
    collections::HashMap,
    net::{IpAddr, SocketAddr, UdpSocket},
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    sync::{Mutex as AsyncMutex, Semaphore},
    time::{sleep, timeout},
};
use traversal::TraversalSession;

/// Prepare the complete configuration before committing a pairing change.
pub(crate) struct Handshake {
    pub(crate) server: quinn::ServerConfig,
    pub(crate) clients: [quinn::ClientConfig; 2],
}

impl Handshake {
    pub fn new(id: &Identity, congestion: Congestion) -> Result<Self> {
        let config = transport(congestion, 120);
        let mut server = quinn::ServerConfig::with_crypto(Arc::new(QuicServerConfig::try_from(
            id.server.clone(),
        )?));
        server
            .transport_config(config.clone())
            .max_incoming(64)
            .incoming_buffer_size(64 * 1024)
            .incoming_buffer_size_total(1024 * 1024);
        let mut client =
            quinn::ClientConfig::new(Arc::new(QuicClientConfig::try_from(id.client.clone())?));
        client.transport_config(config);
        let mut low_rtt_client = client.clone();
        low_rtt_client.transport_config(transport(congestion, 60));
        Ok(Self {
            server,
            clients: [client, low_rtt_client],
        })
    }
}

struct Interface {
    endpoint: Endpoint,
    clients: std::sync::RwLock<[quinn::ClientConfig; 2]>,
    sender: UdpSocket,
    probe: Arc<crate::stun::Probe>,
    port: u16,
    ipv6: bool,
    portable: bool,
}

// An invitation already reserves the data port for NAT traversal. If the
// owner enables direct replies, hand the *same* Quinn driver to Direct
// afterwards. Two readers on duplicated UDP descriptors would lose packets.
pub(crate) struct Reserved {
    pub socket: UdpSocket,
    pub io: Option<EndpointIo>,
}

pub(crate) struct EndpointIo {
    pub endpoint: Endpoint,
    pub probe: Arc<crate::stun::Probe>,
    portable: bool,
}

impl EndpointIo {
    fn new(socket: &UdpSocket) -> Result<Self> {
        use quinn::Runtime;
        let runtime = Arc::new(quinn::TokioRuntime);
        let result = runtime.wrap_udp_socket(socket.try_clone()?);
        let portable = result.is_err();
        #[cfg(windows)]
        let raw = match result {
            Ok(s) => s,
            Err(_) => Arc::new(crate::portable_udp::PlainUdp(
                tokio::net::UdpSocket::from_std(socket.try_clone()?)?,
            )),
        };
        #[cfg(not(windows))]
        let raw = result?;
        let probe = Arc::new(crate::stun::Probe::default());
        let endpoint = Endpoint::new_with_abstract_socket(
            Default::default(),
            None,
            Arc::new(crate::stun::Shared(raw, probe.clone())),
            runtime,
        )?;
        Ok(Self {
            endpoint,
            probe,
            portable,
        })
    }
}

/// A scanner may dial from an existing socket, but must never change its
/// server configuration. A paired host uses a separate, invitation-only port.
pub(crate) fn invitation_clients(node: &Engine) -> Vec<Endpoint> {
    if let Some(direct) = node.direct.get() {
        return direct
            .interfaces
            .iter()
            .map(|i| i.endpoint.clone())
            .collect();
    }
    invitation_endpoints(node)
}

pub(crate) fn invitation_socket(ipv6: bool) -> Result<(UdpSocket, EndpointIo)> {
    let socket = Interface::socket(ipv6, 0)?;
    let io = EndpointIo::new(&socket)?;
    Ok((socket, io))
}

// One temporary client on the existing transport. Never alter the
// listener, an explicitly bound source or a user-configured UDP mapping.
pub(crate) fn alternate_invitation_client(node: &Engine) -> Option<Endpoint> {
    if node.opts.mode == Mode::Relay
        || matches!(node.opts.udp_port, Some(1..))
        || !node.state().profile.personal.transport.quic()
    {
        return None;
    }
    let (socket, io) = invitation_socket(false).ok()?;
    let port = socket.local_addr().ok()?.port();
    (port >= 1024 && !Direct::reserved(node).contains(&(false, port))).then_some(io.endpoint)
}

pub(crate) fn invitation_endpoints(node: &Engine) -> Vec<Endpoint> {
    let mut slots = node.pending_udp.lock().unwrap();
    slots
        .iter_mut()
        .flatten()
        .filter_map(|slot| {
            if slot.io.is_none() {
                slot.io = EndpointIo::new(&slot.socket).ok();
            }
            slot.io.as_ref().map(|io| io.endpoint.clone())
        })
        .collect()
}

#[derive(Default)]
struct Slot {
    connection: Option<Connection>,
    generation: u64,
    blocked: Option<FailedPath>,
    recovering: Option<Recovering>,
}

// The old transport can still carry existing streams while new dials fall
// back. Keep at most one candidate in the same peer and grant generation.
// A fresh authenticated frame only permits a probe, never a target open.
struct Recovering {
    connection: Connection,
    network: usize,
    frames: (u64, u64),
}

impl Slot {
    fn suspend(&mut self) {
        if let Some(connection) = self.connection.take()
            && connection.close_reason().is_none()
        {
            let rx = connection.stats().frame_rx;
            self.recovering = Some(Recovering {
                connection,
                network: crate::connectivity::generation(),
                frames: (rx.stream, rx.datagram),
            });
        }
    }

    fn check_recovery(&mut self) {
        let Some(old) = &self.recovering else {
            return;
        };
        if old.network != crate::connectivity::generation()
            || old.connection.close_reason().is_some()
        {
            self.recovering = None;
            return;
        }
        let rx = old.connection.stats().frame_rx;
        if self.connection.is_none() && (rx.stream, rx.datagram) != old.frames {
            self.connection = self.recovering.take().map(|old| old.connection);
            self.blocked = None;
        }
    }
}

/// Only transport timeouts on an identical pair of candidate lists can
/// influence the next automatic attempt. The slot also scopes this to one
/// peer and one control generation. Never cache authentication failures.
struct FailedPath {
    network: usize,
    local: Vec<SocketAddr>,
    remote: Vec<SocketAddr>,
    at: Instant,
    pause: Duration,
}

impl FailedPath {
    fn recent(&self, local: &[SocketAddr], remote: &[SocketAddr]) -> bool {
        self.network == crate::connectivity::generation()
            && self.local == local
            && self.remote == remote
            && self.at.elapsed() < Duration::from_secs(60)
    }
    fn cooling(&self) -> bool {
        self.network == crate::connectivity::generation() && self.at.elapsed() < self.pause
    }
    fn next_delay(previous: Option<Duration>) -> Duration {
        previous.map_or(Duration::from_secs(5), |delay| {
            (delay * 2).min(Duration::from_secs(30))
        })
    }
}

type Cached = Arc<AsyncMutex<Slot>>;
pub struct Direct {
    interfaces: Vec<Interface>,
    cache: Mutex<HashMap<String, Cached>>,
    streams: Arc<Semaphore>,
    connections: Arc<Semaphore>,
    pulses: Semaphore,
    pools: Semaphore,
    returns: traversal::ReturnWindow,
}

// Only the initial estimate and opening timeout change. The first peer
// sample replaces the estimate. Requiring both measurements avoids treating
// a nearby controller as evidence that the publisher is also nearby.
struct DialTiming {
    low_rtt: bool,
    timeout: Duration,
}

impl DialTiming {
    fn new(auto: bool, retry: bool, ping_us: Option<u32>, grant_us: Option<u64>) -> Self {
        let low_rtt = auto
            && !retry
            && matches!(ping_us, Some(0..=20_000))
            && matches!(grant_us, Some(0..=35_000));
        // Leave time for two PTOs (3 + 6 initial RTTs), candidate pacing
        // and the returning flight. A repeated miss on unchanged addresses
        // already has independent backoff. Never shorten direct-only calls.
        let ms = match (auto, ping_us) {
            (true, Some(_)) if low_rtt => 725,
            (true, Some(us)) if retry => (260 + u64::from(us) / 250).min(1250),
            (true, Some(us)) => (1120 + u64::from(us) / 100).clamp(1250, 1900),
            _ => 1900,
        };
        Self {
            low_rtt,
            timeout: Duration::from_millis(ms),
        }
    }
}

fn transport(congestion: Congestion, initial_ms: u64) -> Arc<TransportConfig> {
    let mut params = TransportConfig::default();
    match congestion {
        Congestion::Auto => {
            params.congestion_controller_factory(Arc::new(crate::streaming::Adaptive))
        }
        Congestion::Cubic => params
            .congestion_controller_factory(Arc::new(quinn::congestion::CubicConfig::default())),
        Congestion::Bbr => {
            params.congestion_controller_factory(Arc::new(quinn::congestion::BbrConfig::default()))
        }
    };
    let small = cfg!(target_pointer_width = "32");
    let window: u32 = if small {
        2 * 1024 * 1024
    } else {
        16 * 1024 * 1024
    };
    params
        .max_concurrent_uni_streams(0u32.into())
        .max_concurrent_bidi_streams((MAX_FLOWS as u32).into())
        .stream_receive_window((window / 2).into())
        .receive_window(window.into())
        .send_window(window as u64)
        .datagram_receive_buffer_size(Some(if small { 65536 } else { 524288 }))
        // About two full-size datagrams including session tags and
        // Quinn's bookkeeping. Leave the rest in the application queue,
        // where waiting packets still have individual expiry times.
        .datagram_send_buffer_size(4608)
        .initial_rtt(Duration::from_millis(initial_ms))
        // Only silent paths need PING. Keep the transport and its streams
        // recoverable much longer than the UI's reachability window.
        .keep_alive_interval(Some(Duration::from_secs(1)))
        .max_idle_timeout(Some(Duration::from_secs(25).try_into().unwrap()));
    Arc::new(params)
}

impl Interface {
    async fn delayed(
        &self,
        addr: SocketAddr,
        peer: &str,
        low_rtt: bool,
        delay: Duration,
    ) -> Result<Connection> {
        if !delay.is_zero() {
            sleep(delay).await;
        }
        self.connect(addr, peer, low_rtt).await
    }
    async fn connect(&self, addr: SocketAddr, expected: &str, low_rtt: bool) -> Result<Connection> {
        let client = self.clients.read().unwrap()[usize::from(low_rtt)].clone();
        let opening = self
            .endpoint
            .connect_with(client, addr, PEER_NAME)
            .context("direct_unreachable")?;
        match opening.await {
            Ok(conn) => {
                if peer_id(&conn).context("peer_tls")? != expected {
                    conn.close(1u32.into(), b"denied");
                    bail!("identity_mismatch");
                }
                Ok(conn)
            }
            Err(quinn::ConnectionError::TimedOut | quinn::ConnectionError::Reset) => {
                bail!("direct_unreachable")
            }
            Err(_) => bail!("peer_tls"),
        }
    }

    fn automatic(
        id: &Identity,
        ipv6: bool,
        hint: u16,
        congestion: Congestion,
        reserved: &[(bool, u16)],
    ) -> Result<Self> {
        let busy = |port| reserved.contains(&(ipv6, port));
        if hint >= 32768
            && !busy(hint)
            && let Ok(preferred) = Self::create(id, ipv6, hint, congestion)
        {
            return Ok(preferred);
        }
        // The OS may hand us a port used by an inactive UDP mapping.
        for _ in 0..8 {
            let interface = Self::create(id, ipv6, 0, congestion)?;
            if !busy(interface.port) {
                return Ok(interface);
            }
        }
        bail!("udp_port_busy")
    }

    fn create(id: &Identity, ipv6: bool, port: u16, congestion: Congestion) -> Result<Self> {
        Self::from_socket(
            id,
            ipv6,
            Reserved {
                socket: Self::socket(ipv6, port)?,
                io: None,
            },
            congestion,
        )
    }
    // Only the winning check socket becomes a data socket. Avoid giving
    // every short-lived listener a full streaming queue while it waits
    // for a small challenge. No change to the main QUIC listeners.
    fn check_socket() -> Result<UdpSocket> {
        let socket = Socket::new(Domain::IPV4, Type::DGRAM, None)?;
        let _ = socket.set_recv_buffer_size(32 * 1024);
        Self::bind_udp(socket, SocketAddr::from(([0; 4], 0)))
    }

    fn socket(ipv6: bool, port: u16) -> Result<UdpSocket> {
        let socket = Socket::new(
            if ipv6 { Domain::IPV6 } else { Domain::IPV4 },
            Type::DGRAM,
            None,
        )?;
        let addr: SocketAddr = if ipv6 {
            socket.set_only_v6(true)?;
            ([0u16; 8], port).into()
        } else {
            ([0u8; 4], port).into()
        };
        Self::data_window(&socket);
        Self::bind_udp(socket, addr)
    }

    fn bind_udp(socket: Socket, addr: SocketAddr) -> Result<UdpSocket> {
        socket.bind(&addr.into())?;
        socket.set_nonblocking(true)?;
        Ok(socket.into())
    }

    fn data_window(socket: &Socket) {
        // One UDP socket per address family carries every peer's QUIC
        // packets. Brief scheduling gaps can overflow the OS receive queue
        // even with no loss on the link. Keep the request bounded, avoid
        // replacing larger defaults, and accept platform caps or refusal.
        let burst = if cfg!(target_pointer_width = "32") {
            256 * 1024
        } else if cfg!(any(target_os = "android", target_env = "musl")) {
            512 * 1024
        } else {
            1024 * 1024
        };
        if socket.recv_buffer_size().is_ok_and(|bytes| bytes < burst) {
            let _ = socket.set_recv_buffer_size(burst);
        }
    }
    fn from_socket(
        id: &Identity,
        ipv6: bool,
        reserved: Reserved,
        congestion: Congestion,
    ) -> Result<Self> {
        let Reserved { socket: sender, io } = reserved;
        let port = sender.local_addr()?.port();
        let tls = Handshake::new(id, congestion)?;
        let EndpointIo {
            endpoint,
            probe,
            portable,
        } = match io {
            Some(io) => io,
            None => EndpointIo::new(&sender)?,
        };
        endpoint.set_server_config(Some(tls.server));
        Ok(Self {
            endpoint,
            clients: std::sync::RwLock::new(tls.clients),
            sender,
            probe,
            port,
            ipv6,
            portable,
        })
    }
}

pub(crate) fn allowed(addr: SocketAddr, local: bool) -> bool {
    let ip = addr.ip();
    if addr.port() < 1024
        || ip.is_unspecified()
        || ip.is_multicast()
        || (!local && ip.is_loopback())
    {
        return false;
    }
    match addr {
        SocketAddr::V4(v4) => {
            let [a, _, _, d] = v4.ip().octets();
            !v4.ip().is_link_local() && a > 0 && a < 224 && d != 255 && d != 0
        }
        SocketAddr::V6(v6) => {
            v6.scope_id() == 0 && !v6.ip().is_unicast_link_local() && v6.ip().to_ipv4().is_none()
                || (local && v6.ip().is_loopback())
        }
    }
}

fn own_endpoint(addr: SocketAddr, port: u16, hosts: [Option<IpAddr>; 2]) -> bool {
    addr.port() == port && (addr.ip().is_loopback() || hosts.contains(&Some(addr.ip())))
}

pub(crate) fn internal(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(v4) => v4.is_private() || matches!(v4.octets(), [100, 64..=127, _, _]),
        IpAddr::V6(v6) => v6.is_unique_local(),
    }
}

// Only pace the first QUIC packet to a likely external NAT mapping. The
// controller releases the two sides together. Our grant elapsed time roughly
// equals the sum of the two control RTTs. If the publisher's RTT is greater,
// its first outbound UDP packet may reach its gateway later than our Initial.
// A short bounded wait can avoid losing that Initial. No new probes, clocks
// from the peer, changes to the handshake, or changes to the fallback budget.
fn candidate_delay(
    addr: SocketAddr,
    candidates: &[SocketAddr],
    index: u64,
    rtt_us: Option<u32>,
    grant_us: Option<u64>,
) -> Duration {
    let stagger = Duration::from_millis(index * 10);
    let Some((local, elapsed)) = rtt_us.zip(grant_us) else {
        return stagger;
    };
    let first = candidates.iter().find(|a| a.is_ipv4() == addr.is_ipv4());
    if internal(addr.ip()) || !first.is_some_and(|a| internal(a.ip())) {
        return stagger;
    }
    let local = u64::from(local);
    let gap = elapsed.saturating_sub(2 * local);
    let margin = (local / 8).clamp(2_000, 10_000);
    let extra = index.saturating_sub(1) * 5_000;
    Duration::from_micros(gap.saturating_add(margin + extra).min(160_000))
}

impl Direct {
    pub fn open_connections(&self) -> usize {
        self.interfaces
            .iter()
            .map(|i| i.endpoint.open_connections())
            .sum()
    }

    pub fn ports(&self) -> [u16; 2] {
        let mut ports = [0; 2];
        for i in &self.interfaces {
            ports[usize::from(i.ipv6)] = i.port;
        }
        ports
    }
    pub fn capabilities(&self) -> (bool, bool, bool) {
        (
            self.get([127, 0, 0, 1].into()).is_some(),
            self.get([0u16; 8].into()).is_some(),
            self.interfaces.iter().any(|i| i.portable),
        )
    }
    pub async fn stun(&self, server: SocketAddr) -> Result<SocketAddr> {
        let iface = self.get(server.ip()).context("no_candidates")?;
        iface.probe.query(&iface.sender, server).await
    }

    pub fn reserve(node: &Engine, index: usize, previous: u16) -> Result<u16> {
        let mut slots = node.pending_udp.lock().unwrap();
        if slots[index].is_none() {
            let fixed = node.opts.udp_port.filter(|p| *p >= 1024);
            let hint = fixed.unwrap_or_else(|| {
                if node.opts.udp_port.is_none() && previous >= 32768 {
                    previous
                } else {
                    0
                }
            });
            let socket = match Interface::socket(index != 0, hint) {
                Ok(socket) => socket,
                Err(_) if fixed.is_none() => Interface::socket(index != 0, 0)?,
                Err(_) => bail!("udp_port_busy"),
            };
            slots[index] = Some(Reserved { socket, io: None });
        }
        Ok(slots[index]
            .as_ref()
            .context("no_candidates")?
            .socket
            .local_addr()?
            .port())
    }

    fn reserved(node: &Engine) -> Vec<(bool, u16)> {
        let st = node.state();
        let p = &st.profile;
        p.accesses
            .iter()
            .filter(|a| a.share.protocol == Protocol::Udp)
            .map(|a| a.listen)
            .chain(
                p.services
                    .iter()
                    .filter(|s| s.protocol == Protocol::Udp)
                    .map(|s| s.target),
            )
            .map(|a| (a.is_ipv6(), a.port()))
            .collect()
    }

    pub fn create(id: &Identity, node: &Engine) -> Result<Self> {
        let mut interfaces = vec![];
        let congestion = node.opts.congestion;
        let requested = node.opts.udp_port;
        let previous = if requested.is_none() {
            node.store.previous_ports()
        } else {
            [0; 2]
        };
        let mut assigned = previous;
        // A single-port NAT may keep the previous internal endpoint in
        // conntrack after an upgrade. Rebinding its local UDP port lets
        // fresh TLS and QUIC handshakes use that mapping immediately.
        let reserved = Self::reserved(node);
        for ipv6 in [false, true] {
            let index = usize::from(ipv6);
            let reservation = node.pending_udp.lock().unwrap()[index].take();
            let result = if let Some(socket) = reservation {
                Interface::from_socket(id, ipv6, socket, congestion)
            } else if let Some(port @ 1024..) = requested {
                Interface::create(id, ipv6, port, congestion)
            } else {
                Interface::automatic(id, ipv6, previous[index], congestion, &reserved)
            };
            match result {
                Ok(interface) => {
                    assigned[index] = interface.port;
                    interfaces.push(interface);
                }
                Err(e)
                    if requested.is_some_and(|p| p != 0)
                        && e.downcast_ref::<std::io::Error>()
                            .is_some_and(|e| e.kind() == std::io::ErrorKind::AddrInUse) =>
                {
                    bail!("udp_port_busy")
                }
                Err(_) => {}
            }
        }
        ensure!(!interfaces.is_empty(), "direct_unreachable");
        if requested.is_none() && assigned != previous {
            // Persistence is an optimization. A cache write failure cannot
            // disable a working transport or change live authorizations.
            let _ = node.store.remember_ports(assigned);
        }
        Ok(Self {
            interfaces,
            cache: Mutex::new(HashMap::new()),
            streams: Arc::new(Semaphore::new(MAX_FLOWS + 16)),
            connections: Arc::new(Semaphore::new(64)),
            pulses: Semaphore::new(4),
            pools: Semaphore::new(1),
            returns: Default::default(),
        })
    }

    fn get(&self, ip: IpAddr) -> Option<&Interface> {
        self.interfaces.iter().find(|i| i.ipv6 == ip.is_ipv6())
    }

    // Both households can use the same private IP and UDP port. Never
    // handshake with our own wildcard socket when both sides initiate.
    // Only use kernel-selected local IPs here, never advertised or observed
    // addresses. A real remote certificate mismatch remains a hard failure.
    fn outbound(&self, addr: SocketAddr, hosts: [Option<IpAddr>; 2]) -> Option<&Interface> {
        let interface = self.get(addr.ip())?;
        (allowed(addr, hosts[0].is_some_and(|ip| ip.is_loopback()))
            && !own_endpoint(addr, interface.port, hosts))
        .then_some(interface)
    }

    pub fn candidates(
        &self,
        state: &crate::engine::State,
        advertise: &[IpAddr],
    ) -> Vec<SocketAddr> {
        let mut addresses = Vec::new();
        let loopback = state.local.is_some_and(|ip| ip.is_loopback());
        for addr in state
            .local
            .into_iter()
            .chain(state.alternate)
            .chain(advertise.iter().copied())
            .filter_map(|ip| self.get(ip).map(|i| SocketAddr::new(ip, i.port)))
            .chain(state.observed.into_iter().flatten())
            .chain(state.mapped[0])
            .chain(state.comparison.candidate(state))
        {
            if allowed(addr, loopback) && !addresses.contains(&addr) && addresses.len() < 8 {
                addresses.push(addr);
            }
        }
        addresses
    }

    pub fn discover(&self, routes: &crate::http::Routes, nonce: &str) {
        self.probe(routes.remote, nonce);
        if let Some((_, alternate)) = routes.alternate {
            self.probe(alternate, nonce);
        }
    }

    pub fn probe(&self, server: SocketAddr, nonce: &str) {
        let Some(i) = self.get(server.ip()) else {
            return;
        };
        if !is_hex(nonce, 24) || server.port() == 0 {
            return;
        }
        let mut packet = [0u8; 20];
        packet[..8].copy_from_slice(&[0, 1, 0, 0, 0x21, 0x12, 0xa4, 0x42]);
        if hex::decode_to_slice(nonce, &mut packet[8..]).is_ok() {
            let _ = i.sender.send_to(&packet, server);
        }
    }

    // Each small indication to an approved candidate helps open
    // the outbound NAT binding. The QUIC handshake proves actual reachability.
    pub fn punch(&self, addresses: &[SocketAddr], hosts: [Option<IpAddr>; 2]) {
        let mut bytes = [0u8; 20];
        bytes[..8].copy_from_slice(&[0, 0x11, 0, 0, 0x21, 0x12, 0xa4, 0x42]);
        if getrandom::fill(&mut bytes[8..]).is_err() {
            return;
        }
        for &addr in addresses.iter().take(8) {
            if let Some(i) = self.outbound(addr, hosts) {
                let _ = i.sender.send_to(&bytes, addr);
            }
        }
    }

    pub fn update_handshake(&self, next: Handshake) {
        for interface in &self.interfaces {
            *interface.clients.write().unwrap() = next.clients.clone();
            interface
                .endpoint
                .set_server_config(Some(next.server.clone()));
        }
    }

    pub fn start(&self, node: &Arc<Engine>) {
        for interface in &self.interfaces {
            let endpoint = interface.endpoint.clone();
            let node = node.clone();
            let budget = self.connections.clone();
            tokio::spawn(async move {
                loop {
                    let pending = tokio::select! {
                        _=node.shutdown.cancelled()=>break,
                        Some(incoming)=endpoint.accept()=>incoming,
                        else=>break,
                    };
                    let expected = {
                        let st = node.state();
                        st.allow_incoming()
                            || st.adapters.values().any(|a| {
                                a.plan.publish
                                    && a.plan.network.members.as_ref().is_some_and(|g| g.direct())
                            })
                    };
                    if !expected {
                        pending.ignore();
                        continue;
                    }
                    let Ok(permit) = budget.clone().try_acquire_owned() else {
                        pending.ignore();
                        continue;
                    };
                    if budget.available_permits() < 40 && pending.may_retry() {
                        let _ = pending.retry();
                        continue;
                    }
                    let node = node.clone();
                    tokio::spawn(async move {
                        let _permit = permit;
                        let Ok(Ok(conn)) =
                            timeout(Duration::from_secs(4), async { pending.await }).await
                        else {
                            return;
                        };
                        let Ok(peer) = peer_id(&conn) else { return };
                        if conn
                            .handshake_data()
                            .and_then(|h| h.downcast::<quinn::crypto::rustls::HandshakeData>().ok())
                            .is_some_and(|h| {
                                h.protocol.as_deref() == Some(crate::mesh::peering::ALPN)
                            })
                        {
                            let _ = crate::mesh::peering::broker(&node, &conn, &peer).await;
                            conn.close(0u32.into(), b"finished");
                            return;
                        }
                        let valid = {
                            let st = node.state();
                            st.offline_peer(&peer)
                                || st.approved(&peer)
                                    && st
                                        .sessions
                                        .values()
                                        .any(|s| s.peer == peer && s.awaiting_direct())
                        };
                        if !valid {
                            conn.close(1u32.into(), b"denied");
                            return;
                        }
                        // Cache the authenticated source before the first
                        // timer tick. A short verification stream may finish
                        // and close before the scheduler polls maintenance.
                        let source = conn.remote_address();
                        let learned = {
                            let mut st = node.state();
                            let previous = st.verified_v4(&peer);
                            st.remember_v4(&peer, source);
                            previous != Some(source) && st.verified_v4(&peer) == Some(source)
                        };
                        if learned {
                            node.address_arrived.notify_waiters();
                        }
                        serve(node, conn, peer, None).await;
                    });
                }
                endpoint.close(0u32.into(), b"shutdown");
            });
        }
    }

    // A control outage can mean either a restart (even on the exact same
    // UDP port) or a still-running process with valid leased streams. Do
    // not reuse its transport or backoff for new grants. Keep existing
    // streams alive under their original deadlines.
    pub fn forget_path(&self, peer: &str) {
        self.cache.lock().unwrap().remove(peer);
    }

    pub fn discard(&self, peer: &str) {
        if let Some(c) = self.cache.lock().unwrap().remove(peer)
            && let Ok(guard) = c.try_lock()
        {
            if let Some(conn) = guard.connection.as_ref() {
                conn.close(1u32.into(), b"policy");
            }
            if let Some(old) = &guard.recovering {
                old.connection.close(1u32.into(), b"policy");
            }
        }
    }

    // Called after a real stream completes authorization. The end-to-end
    // accept loop must support dialing back. No STUN response, TLS-only
    // probe or helper control socket enters this cache.
    pub(crate) fn remember_incoming(
        &self,
        st: &crate::engine::State,
        s: &Session,
        conn: &Connection,
    ) {
        if s.outgoing
            || s.rounds.get().is_none()
            || s.is_offline()
            || s.generation != st.generation
            || !st.approved(&s.peer)
            || !st.profile.personal.transport.quic()
            || conn.close_reason().is_some()
        {
            return;
        }
        let slot = self
            .cache
            .lock()
            .unwrap()
            .entry(s.peer.clone())
            .or_default()
            .clone();
        // A newly authorized, coordinated stream can recover before the
        // previous socket is marked interrupted. Prefer that proven path
        // for new opens in both directions. Existing streams keep their
        // own connection handles. Never wait under the engine lock.
        let Ok(mut guard) = slot.try_lock() else {
            return;
        };
        if guard.generation == s.generation
            && guard.connection.as_ref().is_some_and(|c| {
                c.stable_id() == conn.stable_id()
                    || (!st.keep_coordinated(&s.peer, conn.stable_id())
                        && c.close_reason().is_none()
                        && !st.path_interrupted(&s.peer, c.stable_id()))
            })
        {
            return;
        }
        *guard = Slot {
            generation: s.generation,
            connection: Some(conn.clone()),
            ..Default::default()
        };
    }

    // A busy slot will be checked again on the next housekeeping tick.
    fn cached(&self, peer: &str, connection: usize) -> bool {
        let Some(slot) = self.cache.lock().unwrap().get(peer).cloned() else {
            return false;
        };
        let Ok(guard) = slot.try_lock() else {
            return true;
        };
        guard
            .connection
            .as_ref()
            .is_some_and(|c| c.stable_id() == connection)
    }

    // Signal candidates early only on a fresh path. Skip concurrent connects,
    // reusable links and the short negative cache. Do not wait for a slot
    // lock while holding the engine lock.
    pub fn cold(&self, peer: &str, generation: u64, mode: Mode) -> bool {
        let Some(slot) = self.cache.lock().unwrap().get(peer).cloned() else {
            return true;
        };
        let Ok(guard) = slot.try_lock() else {
            return false;
        };
        guard.generation != generation
            || (guard
                .connection
                .as_ref()
                .is_none_or(|c| c.close_reason().is_some())
                && (mode != Mode::Auto
                    || guard
                        .blocked
                        .as_ref()
                        .is_none_or(|blocked| !blocked.cooling())))
    }

    // Probe only an already authenticated transport, on its established
    // address. No dialing, session ID or target traffic until the new grant.
    pub async fn preflight(
        &self,
        node: &Engine,
        peer: &str,
        generation: u64,
    ) -> Option<Result<(Link, Instant)>> {
        let slot = self.cache.lock().unwrap().get(peer)?.clone();
        let conn = {
            let mut guard = slot.try_lock().ok()?;
            if guard.generation != generation {
                return None;
            }
            guard.check_recovery();
            guard
                .connection
                .as_ref()
                .filter(|c| {
                    c.close_reason().is_none()
                        && !node.state().path_interrupted(peer, c.stable_id())
                })?
                .clone()
        };
        Some(
            probe_slot(&slot, conn)
                .await
                .map(|link| (link, Instant::now())),
        )
    }

    // A short control-only path for previously paired devices. Never put
    // this connection into the data cache or change the selected transport.
    pub async fn control_link(
        &self,
        node: &Engine,
        peer: &str,
        candidates: Vec<SocketAddr>,
    ) -> Result<Connection> {
        let hosts = {
            let st = node.state();
            [st.local, st.alternate]
        };
        let _slot = self.connections.try_acquire().context("capacity")?;
        let mut pending = FuturesUnordered::new();
        for (idx, addr) in candidates.into_iter().take(8).enumerate() {
            if let Some(interface) = self.outbound(addr, hosts) {
                pending.push(async move {
                    if idx > 0 {
                        sleep(Duration::from_millis(55 * idx as u64)).await
                    }
                    interface.connect(addr, peer, false).await
                });
            }
        }
        while let Some(next) = pending.next().await {
            match next {
                Ok(conn) => return Ok(conn),
                Err(e) if crate::engine::reason(&e) == "identity_mismatch" => return Err(e),
                _ => {}
            }
        }
        bail!("direct_unreachable")
    }

    // Check a backup candidate without replacing a working v6/LAN connection.
    // AWAQ carries no mapping id and cannot open an application port.
    pub async fn verify_address(
        &self,
        node: &Engine,
        peer: &str,
        address: SocketAddr,
    ) -> Result<()> {
        let conn = self.control_link(node, peer, vec![address]).await?;
        let result = probe(conn.clone()).await;
        conn.close(0u32.into(), b"address checked");
        result.map(|_| ())
    }

    pub async fn dial(
        &self,
        node: &Arc<Engine>,
        session: &Session,
        mut candidates: Vec<SocketAddr>,
        fallback: bool,
    ) -> Result<Link> {
        ensure!(
            session.is_offline() || !candidates.is_empty(),
            "direct_unreachable"
        );
        let slot = self
            .cache
            .lock()
            .unwrap()
            .entry(session.peer.clone())
            .or_default()
            .clone();
        let mut guard = slot.lock().await;
        if guard.generation != session.generation {
            *guard = Slot {
                generation: session.generation,
                ..Default::default()
            };
        }
        guard.check_recovery();
        if session.is_offline()
            && guard
                .connection
                .as_ref()
                .is_none_or(|c| c.close_reason().is_some())
            && let Some(conn) = node.state().independent_return(&session.peer)
            && guard
                .recovering
                .as_ref()
                .is_none_or(|old| old.connection.stable_id() != conn.stable_id())
        {
            guard.connection = Some(conn);
            guard.blocked = None;
        }
        if let Some(conn) = guard.connection.as_ref().filter(|c| {
            c.close_reason().is_none()
                && !node.state().path_interrupted(&session.peer, c.stable_id())
        }) {
            let conn = conn.clone();
            drop(guard);
            return probe_slot(&slot, conn).await;
        }
        // An interrupted path can still carry its existing streams later.
        guard.suspend();
        // Keep the per-peer slot across helper re-coordination. A TCP
        // and a UDP listener opening together must not fund two searches.
        // No stream or application data is opened until one attempt wins.
        let limit = if session.is_offline() {
            session.assisted_limit(&node.state())
        } else {
            0
        };
        let mut search = session.search;
        if limit > 0 {
            search.limit = limit;
        }
        let network = crate::connectivity::generation();
        let (connection, reversed) = loop {
            let answer = self
                .dial_once(node, session, candidates, fallback, &mut guard, search)
                .await;
            let error = match answer {
                Ok(connected) => break connected,
                Err(error) => error,
            };
            if search.index >= limit || crate::engine::reason(&error) != "direct_unreachable" {
                return Err(error);
            }
            let pause = session
                .traversal
                .lock()
                .unwrap()
                .as_ref()
                .and_then(|r| r.assisted_pause(search));
            let Some(wait) = pause else {
                return Err(error);
            };
            sleep(wait).await;
            let st = node.state();
            ensure!(
                session.awaiting_direct() && session.usable_path(&st),
                "forbidden"
            );
            if network != crate::connectivity::generation() || session.assisted_limit(&st) != limit
            {
                bail!("direct_unreachable");
            }
            candidates = st.hints_for(&session.peer).udp;
            guard.blocked = None;
            search.index += 1;
        };
        guard.recovering = None;
        guard.connection = Some(connection.clone());
        drop(guard);
        if !reversed {
            tokio::spawn(serve(
                node.clone(),
                connection.clone(),
                session.peer.clone(),
                Some(Outgoing {
                    generation: session.generation,
                    reciprocal: session.rounds.get().is_some() && !session.is_offline(),
                }),
            ));
        } else {
            node.state().event("reverse_direct", Some(&session.route));
        }
        open(connection).await
    }

    async fn dial_once(
        &self,
        node: &Arc<Engine>,
        session: &Session,
        mut candidates: Vec<SocketAddr>,
        fallback: bool,
        guard: &mut Slot,
        search: crate::catalog::Search,
    ) -> Result<(Connection, bool)> {
        let (hosts, local, rtt, assisted) = {
            let st = node.state();
            let addrs = self.candidates(&st, &node.opts.advertise);
            let assisted = session.is_offline()
                && !session.is_notice()
                && st.profile.personal.helper.is_some()
                && st.offline_peer(&session.peer);
            ([st.local, st.alternate], addrs, st.ping, assisted)
        };
        if assisted {
            crate::helper::request(node, &session.peer, &session.sid);
        }
        let auto = fallback && session.mode == Mode::Auto;
        let network = crate::connectivity::generation();
        let retry = guard
            .blocked
            .as_ref()
            .filter(|failed| auto && failed.recent(&local, &candidates));
        let file_attempt = traversal::files::offer(node, session);
        if file_attempt.is_none()
            && retry.is_some_and(FailedPath::cooling)
            && !(search.foreground && session.rounds.get().is_some())
            && !(assisted && session.protocol == Protocol::Catalog)
        {
            bail!("direct_unreachable");
        }
        let traversal = TraversalSession::new(self, node, session, &candidates, hosts, search);
        let prior = retry.map(|failed| failed.pause);
        guard.blocked = None;
        let mut attempts = FuturesUnordered::new();
        let grant_us = session.attempt.as_ref().and_then(|a| a.grant_us());
        let timing = DialTiming::new(auto, prior.is_some(), rtt, grant_us);
        for (idx, (addr, interface)) in candidates
            .iter()
            .copied()
            .take(8)
            .filter_map(|a| self.outbound(a, hosts).map(|interface| (a, interface)))
            .enumerate()
        {
            let delay = candidate_delay(addr, &candidates, idx as u64, rtt, grant_us);
            attempts.push(interface.delayed(addr, &session.peer, timing.low_rtt, delay));
        }
        let listen_for_return = assisted
            || (session.is_offline()
                && !session.is_notice()
                && node
                    .state()
                    .profile
                    .personal
                    .paired(&session.peer)
                    .is_some());
        if attempts.is_empty() && !listen_for_return {
            bail!("direct_unreachable");
        }
        // Older v1 brokers ignore candidates on open. They need this message
        // after ready. New brokers forward no more than one punch per grant.
        if !session.is_offline() {
            node.state().signal(
                session.generation,
                Signal {
                    candidates: local.clone(),
                    ..Signal::new("punch", &session.sid)
                },
            )?;
        }
        let budget = if let Some(window) = file_attempt {
            window
        } else if assisted && node.state().helper.checks {
            Duration::from_millis(3800)
        } else if assisted && attempts.is_empty() {
            Duration::from_millis(2700)
        } else if (!auto || session.rounds.get().is_some())
            && session.protocol == Protocol::Catalog
            && !session.is_notice()
        {
            Duration::from_millis(3600)
        } else {
            timing.timeout
        };
        let connection = async {
            let reverse = session.reverse();
            let pulse = TraversalSession::race(&traversal);
            let deadline = TraversalSession::deadline(&traversal, budget);
            tokio::pin!(reverse, pulse, deadline);
            // Subscribe before reading the latest observations. Append at
            // most two new candidates during this dial, without replaying
            // an application request or waiting for old paths to time out.
            let mut added = 0;
            let mut inspect = listen_for_return;
            loop {
                let arrived = node.address_arrived.notified();
                if inspect {
                    inspect = false;
                    let st = node.state();
                    ensure!(session.usable_path(&st), "forbidden");
                    ensure!(
                        network == crate::connectivity::generation(),
                        "direct_unreachable"
                    );
                    let helper = st
                        .helper
                        .hint(&session.peer)
                        .and_then(|h| h.udp.first())
                        .copied();
                    if let Some(addr) = [st.verified_v4(&session.peer), helper]
                        .into_iter()
                        .flatten()
                        .find(|a| !candidates.contains(a))
                        && let Some(interface) = self.outbound(addr, hosts)
                    {
                        candidates.push(addr);
                        added += 1;
                        inspect = added < 2;
                        attempts.push(interface.delayed(
                            addr,
                            &session.peer,
                            false,
                            Duration::ZERO,
                        ));
                    }
                }
                tokio::select! {
                    _=&mut deadline=>bail!("direct_unreachable"),
                    conn=&mut pulse => return Ok((conn,false)),
                    _=session.stop.cancelled()=>bail!("direct_unreachable"),
                    _=arrived,if listen_for_return && added<2=>{inspect=true;},
                    conn=&mut reverse=>return Ok((conn,true)),
                    Some(result)=attempts.next(),if !attempts.is_empty()=>match result{
                        Ok(conn)=>return Ok((conn,false)),
                        Err(e) if e.to_string()=="direct_unreachable"=>continue,
                        Err(e)=>return Err(e),
                    }
                }
            }
        }
        .await;
        drop(attempts);
        let (connection, reversed) = match connection {
            Ok(conn) => conn,
            Err(e) if crate::engine::reason(&e) != "direct_unreachable" => return Err(e),
            _ => {
                if auto && !session.retry_traversal() {
                    guard.blocked = Some(FailedPath {
                        network,
                        local,
                        remote: candidates,
                        at: Instant::now(),
                        pause: FailedPath::next_delay(prior),
                    });
                }
                bail!("direct_unreachable")
            }
        };
        ensure!(session.usable_path(&node.state()), "forbidden");
        if let Some(t) = &traversal {
            t.won(reversed);
        }
        drop(traversal);
        Ok((connection, reversed))
    }
}

/// A NAT may allocate a different public source port when contacting the
/// other endpoint. If A is reachable, B can establish the QUIC connection.
/// Only use the exact candidates of this grant. Never guess adjacent ports.
pub fn reverse_dial(
    node: Arc<Engine>,
    s: Arc<Session>,
    addresses: Vec<SocketAddr>,
    hosts: [Option<IpAddr>; 2],
) {
    tokio::spawn(async move {
        let Some(direct) = node.direct.get() else {
            return;
        };
        if addresses.is_empty()
            || !s.awaiting_direct()
            || !s.valid()
            || !s.usable_path(&node.state())
        {
            return;
        }
        let conn = {
            let Ok(_slot) = direct.connections.clone().try_acquire_owned() else {
                return;
            };
            let traversal = TraversalSession::new(direct, &node, &s, &addresses, hosts, s.search);
            let connect = async {
                // Indications start immediately. Give forward QUIC a head start.
                sleep(Duration::from_millis(125)).await;
                if !s.awaiting_direct() || !s.valid() || !s.usable_path(&node.state()) {
                    return None;
                }
                let mut attempts = FuturesUnordered::new();
                for &addr in addresses.iter().take(8) {
                    if let Some(i) = direct.outbound(addr, hosts) {
                        attempts.push(i.connect(addr, &s.peer, false));
                    }
                }
                while let Some(result) = attempts.next().await {
                    if let Ok(conn) = result {
                        return Some(conn);
                    }
                }
                None
            };
            // The caller may still be probing a cached connection when
            // the grant arrives. Keep the receiver available for that time.
            let budget = if s.rounds.get().is_some() {
                Duration::from_millis(3500) + MAX_PREFLIGHT
            } else {
                Duration::from_millis(3500)
            };
            let conn = tokio::select! {
                _=s.stop.cancelled()=>return,
                _=TraversalSession::deadline(&traversal, budget)=>return,
                c=TraversalSession::race(&traversal)=>c,
                Some(c)=connect=>c,
            };
            if !s.awaiting_direct() || !s.valid() || !s.usable_path(&node.state()) {
                return;
            }
            if let Some(t) = &traversal {
                t.won(true);
            }
            conn
        };
        if conn.side() == quinn::Side::Client && !send_reverse(&conn, &s.sid).await {
            return;
        }
        // Only A can open the granted data stream, regardless of which
        // endpoint successfully initiated the QUIC transport.
        serve(node.clone(), conn, s.peer.clone(), None).await;
    });
}

async fn send_reverse(conn: &Connection, sid: &str) -> bool {
    let mut hello = [0u8; 20];
    hello[..4].copy_from_slice(b"AWAR");
    if hex::decode_to_slice(sid, &mut hello[4..]).is_err() {
        return false;
    }
    matches!(
        timeout(Duration::from_millis(500), async {
            let (mut tx, _rx) = conn.open_bi().await?;
            tx.write_all(&hello).await?;
            tx.finish()?;
            Ok::<(), anyhow::Error>(())
        })
        .await,
        Ok(Ok(()))
    )
}

// The helper cannot grant a mapping or forward application bytes. Try
// exactly one authenticated candidate and offer the resulting transport to
// a matching, still-pending request. The initiator opens the data stream
// and the publisher must still check its complete local grant.
pub fn assisted_reverse(
    node: Arc<Engine>,
    peer: String,
    addr: SocketAddr,
    sid: String,
    network: usize,
) {
    tokio::spawn(async move {
        let Some(direct) = node.direct.get() else {
            return;
        };
        let allowed = || {
            let st = node.state();
            network == crate::connectivity::generation()
                && st.helper.coordinated
                && !st.recent_quic(&peer)
                && st.profile.personal.transport.quic()
                && st.offline_peer(&peer)
                && st.profile.personal.paired(&peer).is_some()
                && st.helper.hint(&peer).is_some_and(|h| h.udp.contains(&addr))
        };
        let attempt = async {
            sleep(Duration::from_millis(150)).await;
            if !allowed() {
                return None;
            }
            let conn = direct.control_link(&node, &peer, vec![addr]).await.ok()?;
            if !allowed() || !send_reverse(&conn, &sid).await {
                return None;
            }
            Some(conn)
        };
        let conn = tokio::select! {
            _=node.shutdown.cancelled()=>return,
            result=timeout(Duration::from_millis(1650),attempt)=>result
        };
        if let Ok(Some(conn)) = conn {
            serve_return(node, conn, peer, None).await;
        }
    });
}

async fn serve_return(
    node: Arc<Engine>,
    conn: Connection,
    peer: String,
    checks: Option<Arc<traversal::Report>>,
) {
    // A successful faster path or a cancelled attempt must not leave
    // an extra connection keeping a router or phone awake for 45s.
    let serving = serve_channel(node.clone(), conn.clone(), peer.clone(), None, checks);
    tokio::pin!(serving);
    tokio::select! {
        _=&mut serving=>return,
        _=sleep(Duration::from_secs(3))=>{}
    }
    let used = {
        let st = node.state();
        let id = conn.stable_id();
        st.live_quic(&peer, id)
            || st
                .sessions
                .values()
                .any(|s| s.peer == peer && s.uses_quic(id))
    };
    if !used {
        conn.close(0u32.into(), b"unused return path");
    }
    serving.await;
}

async fn probe_slot(slot: &Cached, conn: Connection) -> Result<Link> {
    let result = probe(conn.clone()).await;
    if let Err(error) = &result {
        let mut guard = slot.lock().await;
        if guard
            .connection
            .as_ref()
            .is_some_and(|c| c.stable_id() == conn.stable_id())
        {
            if crate::engine::reason(error) == "direct_unreachable" {
                guard.suspend();
            } else {
                guard.connection = None;
                guard.recovering = None;
            }
        }
    }
    result
}

async fn open(connection: Connection) -> Result<Link> {
    let (tx, rx) = connection.open_bi().await.context("direct_unreachable")?;
    Ok(Link::quic(Box::new(tokio::io::join(rx, tx)), connection))
}

// Opening a QUIC stream only allocates local state. Confirm the cached path
// before committing a session ID. A probe alone cannot authorize a target dial.
const MAX_PREFLIGHT: Duration = Duration::from_millis(1650);
async fn probe(connection: Connection) -> Result<Link> {
    let budget = (connection.rtt().saturating_mul(5) + Duration::from_millis(300))
        .clamp(Duration::from_millis(650), MAX_PREFLIGHT);
    let link = timeout(budget, async {
        let mut link = open(connection).await?;
        link.wire
            .write_all(b"AWAQ")
            .await
            .context("direct_unreachable")?;
        link.wire.flush().await.context("direct_unreachable")?;
        let mut ack = [0; 4];
        link.wire
            .read_exact(&mut ack)
            .await
            .context("direct_unreachable")?;
        ensure!(&ack == b"AWAK", "peer_protocol");
        Ok::<_, anyhow::Error>(link)
    })
    .await
    .context("direct_unreachable")??;
    Ok(link)
}

async fn read_header(
    io: &mut (impl AsyncReadExt + AsyncWriteExt + Unpin),
) -> Result<[u8; HEADER_LEN]> {
    let mut header = [0; HEADER_LEN];
    io.read_exact(&mut header[..4]).await?;
    if &header[..4] == crate::coord::MAGIC {
        return Ok(header);
    }
    if &header[..4] == b"AWAR" {
        io.read_exact(&mut header[4..20]).await?;
        return Ok(header);
    }
    if &header[..4] == b"AWAQ" {
        io.write_all(b"AWAK").await?;
        io.flush().await?;
        io.read_exact(&mut header).await?;
    } else {
        io.read_exact(&mut header[4..]).await?;
    }
    ensure!(
        &header[..4] == b"AWA1" || &header[..4] == b"AWAO",
        "peer_protocol"
    );
    Ok(header)
}

pub(crate) fn peer_id(connection: &Connection) -> Result<String> {
    let chain = connection
        .peer_identity()
        .context("missing_certificate")?
        .downcast::<Vec<CertificateDer<'static>>>()
        .map_err(|_| anyhow::anyhow!("invalid_certificate"))?;
    identity::leaf_id(chain.first().context("missing_certificate")?)
}

// Sample already authenticated frames once per physical path, never per
// mapping or application packet. Neither our own sends nor a busy local UDP
// socket can demonstrate reachability. A missed window is NOT a revocation.
struct Reachability {
    frames: [u64; 5],
    sampled: Instant,
    heard: Instant,
    interrupted: bool,
}

impl Reachability {
    fn new(at: Instant) -> Self {
        Self {
            frames: [0; 5],
            sampled: at,
            heard: at,
            interrupted: false,
        }
    }

    fn sample(
        &mut self,
        at: Instant,
        stats: &quinn::ConnectionStats,
        lost: Option<Instant>,
    ) -> Option<bool> {
        let rx = &stats.frame_rx;
        let frames = [rx.acks, rx.ping, rx.stream, rx.datagram, rx.path_response];
        // The sample straddling OnLost can still include pre-loss frames.
        let fresh = self.frames != frames && lost.is_none_or(|when| when <= self.sampled);
        if fresh {
            self.heard = at;
        }
        self.sampled = at;
        self.frames = frames;
        let limit = (Duration::from_secs(1) + stats.path.rtt.saturating_mul(4))
            .clamp(Duration::from_millis(2500), Duration::from_secs(6));
        let local_loss = lost.is_some_and(|when| {
            self.heard < when && at.saturating_duration_since(when) >= crate::connectivity::HANDOVER
        });
        let interrupted = local_loss
            || at.saturating_duration_since(self.heard) >= limit
            || self.interrupted && !fresh;
        if interrupted == self.interrupted {
            return None;
        }
        self.interrupted = interrupted;
        Some(interrupted)
    }
}

#[derive(Clone, Copy)]
struct Outgoing {
    generation: u64,
    reciprocal: bool,
}

async fn serve(node: Arc<Engine>, conn: Connection, peer: String, outgoing: Option<Outgoing>) {
    serve_channel(node, conn, peer, outgoing, None).await
}

async fn serve_channel(
    node: Arc<Engine>,
    conn: Connection,
    peer: String,
    outgoing: Option<Outgoing>,
    checks: Option<Arc<traversal::Report>>,
) {
    let mut last_active = Instant::now();
    let mut health = Reachability::new(last_active);
    let mut maintenance = last_active;
    let mut last_sent = 0;
    let connection = conn.stable_id();
    let control = Arc::new(conn.clone());
    if let Some(trace) = checks {
        node.state().independent_paths.insert(
            connection,
            traversal::IndependentPath {
                trace,
                transport: Arc::downgrade(&control),
            },
        );
    }
    let mut announcement = crate::coord::Announce::default();
    let mut ipv4 = crate::stun::refresh::Announce::default();
    let mut check = tokio::time::interval(Duration::from_millis(500));
    check.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let direct = node.direct.get().unwrap();
    let budget = direct.streams.clone();
    loop {
        tokio::select! {
            _=node.shutdown.cancelled()=>break,
            _=conn.closed()=>break,
            _=check.tick()=>{
                let at = Instant::now();
                let stats = conn.stats();
                if let Some(interrupted) = health.sample(at, &stats, crate::connectivity::loss()) {
                    node.state().quic_interrupted(&peer, connection, interrupted);
                }
                if !health.interrupted {
                    announcement.tick(&node,&control,&peer);
                    ipv4.tick(&node,&control,&peer);
                }
                if !health.interrupted && let Some(n) = node.state().take_notice(&peer, connection) {
                    // A control hint must not evict any application datagram.
                    if conn.datagram_send_buffer_space() >= n.bytes().len() {
                        let _ = conn.send_datagram(Bytes::copy_from_slice(n.bytes()));
                    }
                }
                if at < maintenance { continue; }
                maintenance = (maintenance + Duration::from_secs(5)).max(at);
                // A relay or a different QUIC connection to the same peer
                // cannot keep this transport alive. STREAM frames also cover
                // short flows between ticks, unlike automatic QUIC keepalives.
                let sent = stats.frame_tx.stream;
                let mut st=node.state();
                if !st.profile.trusted.contains_key(&peer) || (st.phase=="online" && !st.members.contains_key(&peer)) {break;}
                let attached = st.sessions.values().any(|s|s.peer==peer && s.uses_quic(connection));
                if !health.interrupted && (attached || st.live_quic(&peer,connection)) {
                    st.remember_quic(&peer,conn.remote_address());
                }
                let stale = outgoing.is_some_and(|o|o.generation!=st.generation ||
                    !direct.cached(&peer, connection));
                // Allow outstanding FINs to drain, even on a superseded path.
                if attached || sent != last_sent {
                    last_active = Instant::now();
                } else {
                    // Keep one verified, difficult path through the app switch.
                    // No new grants, extra heartbeats or automatic re-dials.
                    let idle = if stale { 10 }
                        else if !health.interrupted && st.keep_coordinated(&peer, connection) { 120 }
                        else { 45 };
                    if last_active.elapsed() >= Duration::from_secs(idle) {
                        break;
                    }
                }
                last_sent = sent;
            }
            stream=conn.accept_bi()=>{
                let Ok((tx,rx))=stream else{break};
                let Ok(permit)=budget.clone().try_acquire_owned() else{continue;};
                let node=node.clone();
                let peer=peer.clone();
                let conn=conn.clone();
                tokio::spawn(async move{
                    let _permit=permit;
                    let mut io=tokio::io::join(rx,tx);
                    let Ok(Ok(header))=timeout(Duration::from_secs(4),read_header(&mut io)).await else{return};
                    if &header[..4]==crate::coord::MAGIC {
                        let _=timeout(Duration::from_secs(2),crate::coord::answer(&node,&conn,&peer,&mut io)).await;
                        return;
                    }
                    if let Some(origin) = outgoing {
                        if origin.reciprocal && &header[..4] == b"AWA1" {
                            let _ = crate::flow::accept_return(&node, &peer, origin.generation, header,
                                Link::quic(Box::new(io), conn));
                        }
                        return;
                    }
                    let sid=hex::encode(&header[4..20]);
                    if &header[..4]==b"AWAR"{
                        let session=node.state().sessions.get(&sid).cloned();
                        if let Some(s)=session && s.peer==peer && s.outgoing {s.offer_reverse(conn);}
                    }else{
                        let _=crate::flow::accept_direct(&node,&peer,header,Link::quic(Box::new(io),conn));
                    }
                });
            }
            packet=conn.read_datagram()=>{
                let Ok(packet)=packet else{break};
                datagram(&node,&conn,&peer,packet);
            }
        }
    }
    conn.close(0u32.into(), b"idle");
    node.state().quic_closed(&peer, connection);
}

fn datagram(node: &Arc<Engine>, conn: &Connection, peer: &str, packet: Bytes) {
    if packet.len() == crate::stun::refresh::SIZE {
        crate::stun::refresh::receive(node, conn, peer, &packet);
        return;
    }
    if packet.len() == crate::coord::SIZE {
        crate::coord::receive(node, conn, peer, &packet);
        return;
    }
    if packet.len() == crate::catalog::NOTICE_LEN {
        if let Some(n) = crate::catalog::Notice::parse(&packet) {
            node.state().receive_quic_notice(peer, conn.stable_id(), n);
        }
        return;
    }
    if !(17..=16 + crate::fragments::MAX_WIRE).contains(&packet.len()) {
        return;
    }
    let mut key = [0u8; 32];
    if hex::encode_to_slice(&packet[..16], &mut key).is_err() {
        return;
    }
    let session = node
        .state()
        .sessions
        .get(std::str::from_utf8(&key).unwrap())
        .cloned();
    if let Some(s) = session
        && s.peer == peer
        && let Err(reason) = s.deliver(conn.stable_id(), packet.slice(16..))
    {
        node.totals.udp_drops.record(reason);
    }
}

#[cfg(test)]
mod path_tests {
    use super::*;

    #[test]
    fn only_peer_traffic_can_restore_a_silent_path() {
        let start = Instant::now();
        let at = |ms| start + Duration::from_millis(ms);
        let mut health = Reachability::new(start);
        let mut stats = quinn::ConnectionStats::default();
        stats.path.rtt = Duration::from_millis(40);
        stats.frame_tx.stream += 1;
        assert_eq!(health.sample(at(2000), &stats, None), None);
        assert_eq!(health.sample(at(2500), &stats, None), Some(true));
        stats.frame_tx.ping += 1;
        assert_eq!(health.sample(at(3000), &stats, None), None);
        stats.frame_rx.acks += 1;
        assert_eq!(health.sample(at(3500), &stats, None), Some(false));
        stats.path.rtt = Duration::from_secs(2);
        assert_eq!(health.sample(at(9000), &stats, None), None);
        assert_eq!(health.sample(at(9500), &stats, None), Some(true));
    }

    #[test]
    fn handover_ignores_pre_loss_frames_and_waits_for_real_recovery() {
        let start = Instant::now();
        let at = |ms| start + Duration::from_millis(ms);
        let mut health = Reachability::new(start);
        let mut stats = quinn::ConnectionStats::default();
        let lost = Some(at(400));
        stats.frame_rx.ping += 1;
        assert_eq!(health.sample(at(500), &stats, lost), None);
        assert_eq!(health.sample(at(1000), &stats, lost), Some(true));
        assert_eq!(health.sample(at(1500), &stats, None), None);
        stats.frame_rx.datagram += 1;
        assert_eq!(health.sample(at(2000), &stats, None), Some(false));
        assert_eq!(health.sample(at(2500), &stats, Some(at(2400))), None);
        assert_eq!(health.sample(at(3000), &stats, None), None);
    }

    #[cfg(all(target_os = "linux", target_pointer_width = "64"))]
    #[tokio::test]
    async fn quic_receives_bursts_up_to_the_local_socket_limit() {
        // Measure the effective ceiling on this test host. Linux may cap
        // SO_RCVBUF and accounts for extra space in the returned size.
        let reference = Socket::new(Domain::IPV4, Type::DGRAM, None).unwrap();
        let initial = reference.recv_buffer_size().unwrap();
        let budget = if cfg!(target_env = "musl") {
            512 * 1024
        } else {
            1024 * 1024
        };
        let expected = if initial < budget && reference.set_recv_buffer_size(budget).is_ok() {
            reference.recv_buffer_size().unwrap()
        } else {
            initial
        };
        let ca = crate::security_tests::TestCa::new();
        let (_, identity) = ca.peer();
        let iface = Interface::create(&identity, false, 0, Congestion::Cubic).unwrap();
        let actual = socket2::SockRef::from(&iface.sender)
            .recv_buffer_size()
            .unwrap();
        assert_eq!(actual, expected);

        // Compare effective kernel sizes instead of assuming the host's
        // SO_RCVBUF minimum/maximum. Promotion keeps the original binding.
        let probe = Interface::check_socket().unwrap();
        let address = probe.local_addr().unwrap();
        let view = socket2::SockRef::from(&probe);
        let small = view.recv_buffer_size().unwrap();
        if reference.set_recv_buffer_size(32 * 1024).is_ok() {
            assert_eq!(small, reference.recv_buffer_size().unwrap());
        }
        Interface::data_window(&view);
        let promoted = view.recv_buffer_size().unwrap();
        if reference.set_recv_buffer_size(budget).is_ok() {
            assert_eq!(promoted, reference.recv_buffer_size().unwrap());
        }
        assert!(promoted >= small);
        assert_eq!(probe.local_addr().unwrap(), address);
    }

    #[tokio::test]
    async fn v1_header_preserves_tcp_prefix_and_probe_does_not_stand_for_a_header() {
        #[derive(serde::Deserialize)]
        struct Vector {
            sid: String,
            mapping: String,
            revision: u32,
            protocol: Protocol,
            hex: String,
        }
        let rows: Vec<Vector> =
            serde_json::from_str(include_str!("../../Protocol/preface-v1.json")).unwrap();
        assert_eq!(
            rows.iter().map(|v| v.protocol).collect::<Vec<_>>(),
            [
                Protocol::Tcp,
                Protocol::Udp,
                Protocol::Ip,
                Protocol::Catalog
            ]
        );
        for v in rows {
            let header = crate::flow::preface(&v.sid, &v.mapping, v.revision, v.protocol);
            assert_eq!(hex::encode(header), v.hex);
            for probe in [false, true] {
                let (mut sender, mut receiver) = tokio::io::duplex(128);
                if probe {
                    sender.write_all(b"AWAQ").await.unwrap();
                }
                sender.write_all(&header).await.unwrap();
                sender.write_all(b"body").await.unwrap();
                sender.shutdown().await.unwrap();
                assert_eq!(read_header(&mut receiver).await.unwrap(), header);
                let mut tail = Vec::new();
                receiver.read_to_end(&mut tail).await.unwrap();
                assert_eq!(tail, b"body");
                receiver.shutdown().await.unwrap();
                tail.clear();
                sender.read_to_end(&mut tail).await.unwrap();
                assert_eq!(tail.as_slice(), if probe { &b"AWAK"[..] } else { &[][..] });
            }
        }
        for bad in [
            &b"AWAQ"[..],
            b"AWAQAWAQ",
            &[0u8; HEADER_LEN],
            &[0u8; HEADER_LEN - 1],
        ] {
            let (mut sender, mut receiver) = tokio::io::duplex(128);
            sender.write_all(bad).await.unwrap();
            sender.shutdown().await.unwrap();
            assert!(read_header(&mut receiver).await.is_err());
        }
    }

    #[test]
    fn only_a_mapping_after_a_private_host_uses_bounded_grant_timing() {
        let private = "192.168.0.10:41001".parse().unwrap();
        let public = "192.0.2.1:49999".parse().unwrap();
        let v6 = "[2001:db8::5]:41001".parse().unwrap();
        let list = [private, public, v6];
        let ms = Duration::from_millis;
        assert_eq!(
            candidate_delay(private, &list, 0, Some(8000), Some(48000)),
            ms(0)
        );
        assert_eq!(
            candidate_delay(public, &list, 1, Some(8000), Some(48000)),
            ms(34)
        );
        assert_eq!(
            candidate_delay(public, &list, 1, Some(8000), Some(8000)),
            ms(2)
        );
        assert_eq!(
            candidate_delay(public, &list, 1, Some(8000), Some(u64::MAX)),
            ms(160)
        );
        assert_eq!(candidate_delay(public, &list, 1, None, Some(48000)), ms(10));
        assert_eq!(candidate_delay(public, &list, 1, Some(8000), None), ms(10));
        assert_eq!(
            candidate_delay(public, &[public], 0, Some(8000), Some(48000)),
            ms(0)
        );
        assert_eq!(
            candidate_delay(v6, &list, 2, Some(8000), Some(48000)),
            ms(20)
        );
    }

    #[tokio::test]
    async fn quic_requires_the_selected_peer_even_with_a_valid_instance_certificate() {
        let ca = crate::security_tests::TestCa::new();
        let (left_id, left) = ca.peer();
        let (right_id, right) = ca.peer();
        let (unrelated_id, _) = ca.peer();
        let a = Interface::create(&left, false, 0, Congestion::Cubic).unwrap();
        let b = Interface::create(&right, false, 0, Congestion::Cubic).unwrap();
        let dest = SocketAddr::from(([127, 0, 0, 1], b.port));
        let connect = |expected: String, low_rtt| {
            let (a, b) = (&a, &b);
            async move {
                timeout(Duration::from_secs(4), async {
                    tokio::join!(a.connect(dest, &expected, low_rtt), async {
                        b.endpoint.accept().await.unwrap().await
                    })
                })
                .await
                .unwrap()
            }
        };
        for low_rtt in [false, true] {
            let (denied, _) = connect(unrelated_id.clone(), low_rtt).await;
            assert_eq!(
                crate::engine::reason(&denied.unwrap_err()),
                "identity_mismatch"
            );
            let (client, server) = connect(right_id.clone(), low_rtt).await;
            assert_eq!(peer_id(&client.unwrap()).unwrap(), right_id);
            assert_eq!(peer_id(&server.unwrap()).unwrap(), left_id);
        }
    }

    #[test]
    fn short_handshake_needs_two_local_timings_and_relay_permission() {
        for (auto, retry, ping, grant, expected, low) in [
            (true, false, Some(20_000), Some(35_000), 725, true),
            (true, false, Some(20_001), Some(35_000), 1320, false),
            (true, false, Some(1_000), Some(35_001), 1250, false),
            (true, false, None, Some(15_000), 1900, false),
            (true, false, Some(1_000), None, 1250, false),
            (true, false, Some(u32::MAX), Some(u64::MAX), 1900, false),
            (false, false, Some(1_000), Some(2_000), 1900, false),
            (true, true, Some(1_000), Some(2_000), 264, false),
        ] {
            let policy = DialTiming::new(auto, retry, ping, grant);
            assert_eq!(policy.low_rtt, low);
            assert_eq!(policy.timeout, Duration::from_millis(expected));
        }
    }

    #[test]
    fn only_exact_local_sockets_are_excluded() {
        let hosts = [
            Some("10.1.0.2".parse().unwrap()),
            Some("fd00::3".parse().unwrap()),
        ];
        for addr in [
            "10.1.0.2:41001",
            "[fd00::3]:41001",
            "127.0.0.1:41001",
            "[::1]:41001",
        ] {
            assert!(own_endpoint(addr.parse().unwrap(), 41001, hosts));
        }
        for addr in [
            "10.1.0.2:41002",
            "[fd00::3]:41002",
            "10.1.0.3:41001",
            "198.51.100.2:41001",
        ] {
            assert!(!own_endpoint(addr.parse().unwrap(), 41001, hosts));
        }
    }

    #[test]
    fn changing_either_endpoint_or_waiting_out_history_restores_the_full_attempt() {
        let left = vec!["192.0.2.10:4999".parse().unwrap()];
        let right = vec!["198.51.100.7:5000".parse().unwrap()];
        let other = vec!["198.51.100.7:5001".parse().unwrap()];
        let mut path = FailedPath {
            network: crate::connectivity::generation(),
            local: left.clone(),
            remote: right.clone(),
            at: Instant::now(),
            pause: FailedPath::next_delay(None),
        };
        assert!(path.recent(&left, &right));
        assert!(!path.recent(&left, &other));
        assert!(!path.recent(&other, &right));
        assert!(path.cooling());
        path.network = path.network.wrapping_add(1);
        assert!(!path.cooling() && !path.recent(&left, &right));
        path.network = crate::connectivity::generation();
        for expected in [5, 10, 20, 30, 30] {
            assert_eq!(path.pause, Duration::from_secs(expected));
            path.pause = FailedPath::next_delay(Some(path.pause));
        }
        // Test times without assuming at least 60 s of process or system uptime.
        if let Some(earlier) = Instant::now().checked_sub(Duration::from_secs(61)) {
            path.at = earlier;
            assert!(!path.cooling());
            assert!(!path.recent(&left, &right));
        }
    }
}
