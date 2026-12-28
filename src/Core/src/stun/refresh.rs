//! Opt-in IPv4 discovery on the QUIC socket. A STUN reply is a candidate,
//! never a peer identity. Only authenticated QUIC can seed the durable cache.
use crate::{
    connectivity, direct,
    engine::{Engine, State as Runtime},
    model::Mode,
    offline::Settings,
};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::BTreeMap,
    net::SocketAddr,
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::time::timeout;
use tokio_util::sync::CancellationToken;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum Provider {
    #[default]
    Off,
    Custom,
    Cloudflare,
}

impl Provider {
    pub fn off(&self) -> bool {
        *self == Self::Off
    }
    pub fn validate(self, stun: Option<SocketAddr>) -> Result<()> {
        ensure!(
            match self {
                Self::Off => true,
                Self::Cloudflare => stun.is_none(),
                Self::Custom => stun.is_some_and(|a| a.is_ipv4() && direct::allowed(a, false)),
            },
            "invalid_request"
        );
        Ok(())
    }
}

// The preset currently resolves to 162.159.207.0:3478. A final zero
// octet is not necessarily a network address. Keep the conservative
// candidate policy for addresses received from peers or configured by hand.
pub(super) fn preset_endpoint(addr: SocketAddr) -> bool {
    addr == SocketAddr::from(([162, 159, 207, 0], 3478))
}

pub fn public(addr: SocketAddr) -> bool {
    match addr {
        SocketAddr::V4(v4) => crate::gateway::routable(*v4.ip()) && direct::allowed(addr, false),
        _ => false,
    }
}

const FRESH: Duration = Duration::from_secs(55);
const REFRESH: Duration = Duration::from_secs(18);
const DNS_TTL: Duration = Duration::from_secs(300);

#[derive(Clone, Copy, PartialEq, Eq)]
struct Target {
    service: Provider,
    server: Option<SocketAddr>,
    network: usize,
}
impl Target {
    fn from(pref: &Settings, mode: Mode) -> Option<Self> {
        if pref.auto_ipv4.off() || !pref.transport.quic() || mode == Mode::Relay {
            return None;
        }
        Some(Self {
            service: pref.auto_ipv4,
            server: pref.stun,
            network: connectivity::generation(),
        })
    }
    async fn resolve(self, cached: Option<SocketAddr>) -> Option<SocketAddr> {
        match self.service {
            Provider::Off => None,
            Provider::Custom => self.server.filter(SocketAddr::is_ipv4),
            Provider::Cloudflare => {
                if cached.is_some() {
                    return cached;
                }
                // Do not let DNS (including a TUN's synthetic IP pool) redirect
                // a public preset to an internal or link-local service.
                timeout(
                    Duration::from_millis(1300),
                    tokio::net::lookup_host(("stun.cloudflare.com", 3478)),
                )
                .await
                .ok()?
                .ok()?
                .find(|addr| public(*addr) || preset_endpoint(*addr))
            }
        }
    }
}

// An explicit, one-shot comparison on the *active* data socket. Never
// subscribe the user to a public service or persist this sample in settings.
#[derive(Default)]
pub struct Comparison {
    generation: u64,
    network: usize,
    started: Option<Instant>,
    first: Option<SocketAddr>,
    second: Option<SocketAddr>,
    local_port: u16,
    result: &'static str,
}

impl Comparison {
    fn valid(&self, st: &Runtime) -> bool {
        self.generation == st.generation
            && self.network == connectivity::generation()
            && st.online()
            && st.profile.personal.transport.quic()
            && self.first == st.observed[0]
    }
    pub fn candidate(&self, st: &Runtime) -> Option<SocketAddr> {
        self.second
            .filter(|_| self.valid(st) && self.started.is_some_and(|at| at.elapsed() < FRESH))
    }
    pub fn view(&self, st: &Runtime) -> Value {
        let Some(at) = self
            .started
            .filter(|at| at.elapsed() < Duration::from_secs(300) && self.valid(st))
        else {
            return json!({"state":"idle"});
        };
        json!({"state":self.result, "age":at.elapsed().as_secs(),
            "preserved":self.first.zip(self.second).map(|(a,b)| a.port()==self.local_port && b.port()==self.local_port),
            "active":self.candidate(st).is_some()})
    }
}

pub async fn compare(node: &Engine) -> Result<()> {
    let direct = node.direct.get().context("no_candidates")?;
    let start = Instant::now();
    let network = connectivity::generation();
    let first = {
        let mut st = node.state();
        ensure!(
            st.online() && st.profile.personal.transport.quic() && node.opts.mode != Mode::Relay,
            "transport_disabled"
        );
        let first = st.observed[0]
            .filter(|a| public(*a))
            .context("no_candidates")?;
        ensure!(
            !st.comparison.valid(&st)
                || st
                    .comparison
                    .started
                    .is_none_or(|at| at.elapsed() >= Duration::from_secs(6)),
            "busy"
        );
        st.comparison = Comparison {
            generation: st.generation,
            network,
            started: Some(start),
            first: Some(first),
            second: None,
            local_port: direct.ports()[0],
            result: "checking",
        };
        first
    };
    let server = Target {
        service: Provider::Cloudflare,
        server: None,
        network,
    }
    .resolve(None)
    .await;
    let reply = match server {
        Some(server) if network == connectivity::generation() => {
            direct.stun(server).await.ok().filter(|a| public(*a))
        }
        _ => None,
    };
    let mut st = node.state();
    if st.comparison.started == Some(start) && st.comparison.valid(&st) {
        st.comparison.second = reply;
        st.comparison.result = match reply {
            Some(addr) if first == addr => "same",
            Some(addr) if first.ip() == addr.ip() => "portChanged",
            Some(_) => "ipChanged",
            None if server.is_none() => "dns",
            None => "unreachable",
        };
    }
    Ok(())
}

#[derive(Default)]
pub struct State {
    target: Option<Target>,
    last: Option<Instant>,
    resolver: Option<(Instant, SocketAddr)>,
    observed: Option<(Instant, SocketAddr)>,
    error: Option<&'static str>,
    failures: u8,
    unavailable: bool,
    job: Option<CancellationToken>,
    peers: BTreeMap<String, Remote>,
}
impl State {
    pub fn reset(&mut self) {
        if let Some(cancel) = self.job.take() {
            cancel.cancel();
        }
        *self = Self::default();
    }
    pub fn forget(&mut self, peer: &str) {
        self.peers.remove(peer);
    }
    // A port-dependent gateway can use a different port towards this
    // host. A fresh authenticated handshake is stronger evidence than the
    // other side's claim about its own external port.
    pub fn proved(&mut self, peer: &str, addr: SocketAddr) {
        if let Some(remote) = self.peers.get_mut(peer)
            && remote.address.ip() == addr.ip()
            && remote.at.elapsed() < Duration::from_secs(4)
        {
            remote.proved = Some(addr);
        }
    }
    fn current(&self, target: Target) -> Option<SocketAddr> {
        self.observed
            .filter(|(at, _)| self.target == Some(target) && at.elapsed() < FRESH)
            .map(|x| x.1)
    }
    fn cached(&self, target: Target) -> Option<SocketAddr> {
        self.resolver
            .filter(|(at, _)| self.target == Some(target) && at.elapsed() < DNS_TTL)
            .map(|x| x.1)
    }
    fn record(&mut self, target: Target, server: Option<SocketAddr>, result: Option<SocketAddr>) {
        if target.network != connectivity::generation() {
            return;
        }
        if self.target != Some(target) {
            self.reset();
            self.target = Some(target);
        }
        let at = Instant::now();
        if let Some(addr) = result.filter(|a| public(*a)) {
            if self.cached(target).is_none() {
                self.resolver = server.map(|s| (at, s));
            }
            if self.current(target) != Some(addr) {
                // A new public port needs a new reciprocal check even when
                // the other endpoint did not move.
                self.peers.clear();
            }
            self.observed = Some((at, addr));
            self.error = None;
            self.failures = 0;
        } else {
            self.error = Some(if server.is_none() {
                "dns"
            } else if result.is_some() {
                "private"
            } else {
                "unreachable"
            });
            self.failures = self.failures.saturating_add(1);
            self.resolver = None;
        }
        self.last = Some(at);
    }
}

fn can_refresh(st: &Runtime) -> bool {
    st.profile
        .personal
        .pair
        .as_ref()
        .is_some_and(|p| p.peers.keys().any(|peer| st.offline_peer(peer)))
}

// On the ordinary housekeeping tick, no allocation and no task until due.
// Refreshes never block the control channel or an existing application flow.
pub fn schedule(node: &Arc<Engine>, force: bool) {
    let mut st = node.state();
    let choice = Target::from(&st.profile.personal, node.opts.mode);
    if choice != st.ipv4.target {
        st.ipv4.reset();
        st.ipv4.target = choice;
    }
    let Some(target) = choice else { return };
    if !can_refresh(&st) {
        // An active invitation can keep the socket alive for its own TTL.
        // Once the last grant and offer have gone, discard ongoing work.
        if st.ipv4.last.is_some()
            && !st
                .profile
                .personal
                .offer
                .as_ref()
                .is_some_and(|o| o.expires > crate::model::now())
        {
            st.ipv4.reset();
            st.ipv4.target = Some(target);
        }
        return;
    }
    st.ipv4.unavailable = !node.direct.get().is_some_and(|d| d.capabilities().0);
    if st.ipv4.unavailable {
        return;
    }
    let v = &mut st.ipv4;
    let delay = if force {
        Duration::from_secs(3)
    } else if v.failures > 0 {
        Duration::from_secs(3 << (v.failures - 1).min(5))
    } else {
        REFRESH
    };
    if v.job.is_some() || v.last.is_some_and(|t| t.elapsed() < delay) {
        return;
    }
    let cached = v.cached(target);
    let start = Instant::now();
    let cancel = node.shutdown.child_token();
    v.job = Some(cancel.clone());
    v.last = Some(start);
    drop(st);

    let node = node.clone();
    tokio::spawn(async move {
        let run = async {
            let server = target.resolve(cached).await;
            let result = if let Some(server) = server {
                super::observe(&node, server).await.ok()
            } else {
                None
            };
            (server, result)
        };
        let (server, result) = tokio::select! {
            biased;
            _=cancel.cancelled()=>return,
            v=run=>v
        };
        let mut st = node.state();
        if st.ipv4.target == Some(target) && st.ipv4.last == Some(start) {
            st.ipv4.job = None;
            if can_refresh(&st) {
                st.ipv4.record(target, server, result);
            }
        }
    });
}

// A custom, manual-only STUN configuration remains manual-only. In
// automatic mode a blocked probe must not break LAN/IPv6 QR pairing.
pub async fn server_for_export(node: &Engine, pref: &Settings) -> Option<SocketAddr> {
    if pref.auto_ipv4.off() {
        return pref.stun;
    }
    let target = Target::from(pref, node.opts.mode)?;
    let cached = node.state().ipv4.cached(target);
    target.resolve(cached).await
}

pub async fn for_export(node: &Engine, pref: &Settings) -> Result<Option<SocketAddr>> {
    if pref.auto_ipv4.off() {
        return match pref.stun {
            Some(server) => Ok(Some(
                super::observe(node, server)
                    .await
                    .context("stun_unreachable")?,
            )),
            None => Ok(None),
        };
    }
    let Some(target) = Target::from(pref, node.opts.mode) else {
        return Ok(None);
    };
    {
        let st = node.state();
        if st
            .ipv4
            .observed
            .is_some_and(|(at, _)| at.elapsed() < Duration::from_secs(4))
            && let Some(addr) = st.ipv4.current(target)
        {
            return Ok(Some(addr));
        }
    }
    let server = server_for_export(node, pref).await;
    let result = if let Some(server) = server {
        super::observe(node, server).await.ok()
    } else {
        None
    };
    let mut st = node.state();
    if Target::from(&st.profile.personal, node.opts.mode) == Some(target) && st.ipv4.job.is_none() {
        st.ipv4.record(target, server, result);
    }
    Ok(result.filter(|a| public(*a) && target.network == connectivity::generation()))
}

pub fn keep_server(st: &Runtime, mode: Mode) -> Option<SocketAddr> {
    let pref = &st.profile.personal;
    if pref.auto_ipv4.off() {
        return pref.stun;
    }
    st.ipv4.cached(Target::from(pref, mode)?)
}

// Short control datagram on a *live* end-to-end QUIC path. Older versions
// ignore lengths below the 16-byte application session prefix. The reserved
// bytes are zero and the format carries no device ID or control credentials.
pub const SIZE: usize = 12;
const MAGIC: &[u8; 4] = b"AWV1";
fn packet(addr: SocketAddr) -> Option<[u8; SIZE]> {
    let SocketAddr::V4(addr) = addr else {
        return None;
    };
    let mut buf = [0; SIZE];
    buf[..4].copy_from_slice(MAGIC);
    buf[4..8].copy_from_slice(&addr.ip().octets());
    buf[8..10].copy_from_slice(&addr.port().to_be_bytes());
    Some(buf)
}
fn decode(b: &[u8]) -> Option<SocketAddr> {
    if b.len() != SIZE || &b[..4] != MAGIC || b[10..] != [0, 0] {
        return None;
    }
    let ip: [u8; 4] = b[4..8].try_into().ok()?;
    let a = SocketAddr::from((ip, u16::from_be_bytes([b[8], b[9]])));
    public(a).then_some(a)
}
fn active(st: &Runtime, mode: Mode, peer: &str, id: usize) -> Option<Target> {
    let target = Target::from(&st.profile.personal, mode)?;
    (st.profile.personal.paired(peer).is_some() && st.offline_peer(peer) && st.live_quic(peer, id))
        .then_some(target)
}

#[derive(Default)]
pub struct Announce {
    sent: Option<(SocketAddr, Instant)>,
    replied_to: Option<SocketAddr>,
    repeat: u8,
}
impl Announce {
    pub fn tick(&mut self, node: &Engine, conn: &quinn::Connection, peer: &str) {
        if public(conn.remote_address()) {
            return;
        }
        let Some((address, remote)) = ({
            let st = node.state();
            active(&st, node.opts.mode, peer, conn.stable_id())
                .and_then(|t| st.ipv4.current(t))
                .map(|own| (own, st.ipv4.peers.get(peer).map(|r| r.address)))
        }) else {
            return;
        };
        if self
            .sent
            .is_none_or(|(a, t)| a != address || t.elapsed() >= REFRESH)
            || remote != self.replied_to
        {
            // If the other device was enabled later, reply on the next
            // maintenance tick instead of waiting a whole refresh interval.
            self.replied_to = remote;
            self.sent = Some((address, Instant::now()));
            self.repeat = 2;
        }
        if self.repeat > 0
            && conn.datagram_send_buffer_space() >= SIZE
            && let Some(buf) = packet(address)
        {
            let _ = conn.send_datagram(bytes::Bytes::copy_from_slice(&buf));
            self.repeat -= 1;
        }
    }
}

struct Remote {
    address: SocketAddr,
    at: Instant,
    checked: Instant,
    proved: Option<SocketAddr>,
}

// Start one authenticated check and give the other end a chance if the
// first direction is blocked. A working direct path is never replaced.
pub fn receive(node: &Arc<Engine>, conn: &quinn::Connection, peer: &str, bytes: &[u8]) {
    let Some(addr) = decode(bytes) else {
        return;
    };
    if public(conn.remote_address()) {
        return;
    }
    let connection = conn.stable_id();
    let mut st = node.state();
    let Some(target) = active(&st, node.opts.mode, peer, connection) else {
        return;
    };
    if st.ipv4.current(target).is_none_or(|a| a == addr) {
        return;
    }
    let known = st.verified_v4(peer);
    let first = st.profile.id.as_str() < peer;
    let at = Instant::now();
    let checking = if let Some(current) = st.ipv4.peers.get_mut(peer) {
        // Bound untrusted traffic even on an authenticated link.
        if current.at.elapsed() < Duration::from_secs(5) {
            return;
        }
        let changed = current.address != addr;
        current.address = addr;
        current.at = at;
        if changed || current.proved != known {
            current.proved = None;
        }
        let due = current.proved.is_none()
            && current.checked.elapsed() >= Duration::from_secs(if changed { 5 } else { 30 });
        if due {
            current.checked = at;
        }
        due
    } else {
        st.ipv4.peers.insert(
            peer.to_owned(),
            Remote {
                address: addr,
                at,
                checked: at,
                proved: None,
            },
        );
        true
    };
    if let Some(d) = node.direct.get() {
        d.punch(&[addr], [st.local, st.alternate]);
    }
    if !checking {
        return;
    }
    drop(st);
    let peer = peer.to_owned();
    let node = node.clone();
    tokio::spawn(async move {
        let valid = |st: &Runtime| {
            active(st, node.opts.mode, &peer, connection) == Some(target)
                && st
                    .ipv4
                    .peers
                    .get(&peer)
                    .is_some_and(|r| r.at == at && r.address == addr && r.proved.is_none())
        };
        let check = async {
            tokio::time::sleep(Duration::from_millis(if first { 160 } else { 830 })).await;
            if !valid(&node.state()) {
                return;
            }
            let Some(d) = node.direct.get() else {
                return;
            };
            if d.verify_address(&node, &peer, addr).await.is_ok() {
                let mut st = node.state();
                if valid(&st) {
                    st.remember_v4(&peer, addr);
                    node.address_arrived.notify_waiters();
                }
            }
        };
        tokio::select! {
            _=node.shutdown.cancelled()=>{},
            _=timeout(Duration::from_secs(3),check)=>{}
        }
    });
}

// Only categories, never STUN replies, IPs or ports, leave the diagnostics API.
pub fn view(st: &Runtime, mode: Mode) -> Value {
    let pref = &st.profile.personal;
    let enabled = Target::from(pref, mode);
    let v = &st.ipv4;
    let fresh = enabled.and_then(|t| v.current(t)).is_some();
    let status = if pref.auto_ipv4.off() {
        "off"
    } else if enabled.is_none() {
        "transport"
    } else if !can_refresh(st) {
        "unpaired"
    } else if v.unavailable {
        "unavailable"
    } else if fresh {
        "ready"
    } else if v.target != enabled || v.job.is_some() {
        "checking"
    } else {
        v.error.unwrap_or("pending")
    };
    let mut peers = BTreeMap::new();
    if let Some(book) = &pref.pair {
        for peer in book.peers.keys().filter(|p| st.offline_peer(p)) {
            let source = if st
                .helper
                .hint(peer)
                .is_some_and(|h| h.udp.iter().any(|a| public(*a)))
            {
                "helper"
            } else if st.verified_v4(peer).is_some() {
                "verified"
            } else if st.hints_for(peer).udp.iter().any(|a| public(*a)) {
                "candidate"
            } else if v.target == enabled
                && v.peers
                    .get(peer)
                    .is_some_and(|r| r.at.elapsed() < Duration::from_secs(4))
            {
                "checking"
            } else {
                "missing"
            };
            peers.insert(peer.as_str(), source);
        }
    }
    json!({"provider":pref.auto_ipv4,"state":status, "peers":peers,
        "tcpObservation":crate::tcp::files::SUPPORTED})
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ipv4_candidate_rejects_internal_or_malformed_proposals() {
        let addr = "198.51.100.2:42001".parse().unwrap();
        let mut ok = packet(addr).unwrap();
        assert_eq!(decode(&ok), Some(addr));
        assert_eq!(decode(&ok[..11]), None);
        ok[10] = 1;
        assert_eq!(decode(&ok), None);
        for bad in [
            "10.0.0.5:41000",
            "127.0.0.1:8888",
            "192.168.0.1:1080",
            "100.64.0.1:1999",
            "198.18.0.1:9000",
            "169.254.0.1:1280",
            "224.0.0.1:5353",
            "198.51.100.2:53",
            "0.0.0.0:32000",
        ] {
            assert!(
                decode(&packet(bad.parse().unwrap()).unwrap()).is_none(),
                "{bad}"
            );
        }
    }
    #[test]
    fn preset_exception_is_never_a_peer_or_custom_candidate() {
        let special = "162.159.207.0:3478".parse().unwrap();
        assert!(preset_endpoint(special));
        assert!(!preset_endpoint("162.159.207.0:9999".parse().unwrap()));
        assert!(!preset_endpoint("198.51.100.0:3478".parse().unwrap()));
        assert!(!public(special));
        assert!(Provider::Custom.validate(Some(special)).is_err());
    }
    #[test]
    fn custom_never_falls_back_to_another_operator() {
        let s = Some("192.0.2.1:3478".parse().unwrap());
        assert!(Provider::Custom.validate(s).is_ok());
        assert!(Provider::Custom.validate(None).is_err());
        assert!(Provider::Cloudflare.validate(s).is_err());
        assert!(Provider::Off.validate(s).is_ok());
    }
}
