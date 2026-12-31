use crate::{direct::Direct, flow::Session, identity::Identity, model::*, store::Store};
use anyhow::{Context, Result, ensure};
use portable_atomic::{AtomicU64, Ordering::Relaxed};
use serde::Serialize;
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, HashMap, VecDeque},
    net::{IpAddr, SocketAddr},
    path::PathBuf,
    sync::{Arc, Mutex, MutexGuard, OnceLock},
    time::Instant,
};
use tokio::sync::{Notify, mpsc};
use tokio_util::sync::CancellationToken;

#[derive(Clone)]
pub struct Options {
    pub mode: Mode,
    pub congestion: Congestion,
    pub udp_port: Option<u16>,
    pub web: Option<SocketAddr>,
    pub web_root: Option<PathBuf>,
    pub advertise: Vec<IpAddr>,
}

#[derive(Default)]
pub struct Totals {
    pub sent: AtomicU64,
    pub received: AtomicU64,
    pub udp_drops: UdpDrops,
    pub direct: AtomicU64,
    pub relay: AtomicU64,
    pub failed: AtomicU64,
}

#[derive(Debug, PartialEq, Eq)]
pub enum DatagramDrop {
    Oversized,
    Capacity,
    Expired,
    Closed,
}

impl<T> From<mpsc::error::TrySendError<T>> for DatagramDrop {
    fn from(error: mpsc::error::TrySendError<T>) -> Self {
        match error {
            mpsc::error::TrySendError::Full(_) => Self::Capacity,
            mpsc::error::TrySendError::Closed(_) => Self::Closed,
        }
    }
}

#[derive(Default)]
pub struct UdpDrops {
    oversized: AtomicU64,
    capacity: AtomicU64,
    expired: AtomicU64,
    closed: AtomicU64,
}

impl UdpDrops {
    pub fn record(&self, reason: DatagramDrop) {
        let counter = match reason {
            DatagramDrop::Oversized => &self.oversized,
            DatagramDrop::Capacity => &self.capacity,
            DatagramDrop::Expired => &self.expired,
            DatagramDrop::Closed => &self.closed,
        };
        counter.fetch_add(1, Relaxed);
    }

    // The v1 total and the breakdown must agree, even while a socket
    // thread is discarding late packets. Read each counter only once.
    fn snapshot(&self) -> (u64, Value) {
        let oversized = self.oversized.load(Relaxed);
        let capacity = self.capacity.load(Relaxed);
        let expired = self.expired.load(Relaxed);
        let closed = self.closed.load(Relaxed);
        let total = oversized
            .saturating_add(capacity)
            .saturating_add(expired)
            .saturating_add(closed);
        (
            total,
            json!({ "oversized": oversized, "capacity": capacity, "expired": expired, "closed": closed }),
        )
    }
}

#[derive(Serialize)]
pub struct Event {
    at: u64,
    code: &'static str,
    #[serde(skip_serializing_if = "Option::is_none")]
    route: Option<String>,
}

#[derive(Clone)]
pub struct Listener {
    pub addr: SocketAddr,
    pub stop: CancellationToken,
    pub fault: Option<&'static str>,
    pub latest: Option<Arc<crate::attempt::Attempt>>,
}

// Total application payload per peer, regardless of the carrier. Move
// completed streams into this accumulator under the existing session lock.
// No new atomic increments, lookups or locks on the per-packet path.
#[derive(Default, Clone, Copy, Serialize)]
struct PeerBytes {
    sent: u64,
    received: u64,
}

impl PeerBytes {
    fn include(&mut self, session: &Session) {
        self.sent = self.sent.saturating_add(session.sent.load(Relaxed));
        self.received = self.received.saturating_add(session.received.load(Relaxed));
    }
}

// Volatile, per trusted key. A roster heartbeat, a bound listener and a
// successful TLS handshake alone are not evidence of a usable peer channel.
// Never hold a Connection here: observing a link must not keep it alive.
#[derive(Default)]
struct PeerContact {
    at: u64,
    path: &'static str,
    carrier: &'static str,
    verified: Option<VerifiedRelay>,
    completed: PeerBytes,
    // Stable connection ID -> whether this path has stopped responding.
    quic: HashMap<usize, bool>,
    // Only the last difficult direct path per peer may stay warm longer.
    // Remember IDs, never an extra strong reference to its UDP endpoint.
    coordinated: Option<(usize, u64, usize)>,
    failure: Option<&'static str>,
    received: Option<crate::catalog::Notice>,
    tcp_miss: Option<(crate::tcp::Route, Instant)>,
    reconcile: u8,
    reconcile_mode: Mode,
    probe_after: u64,
    retry_after: u64,
    checking: bool,
    pending: Option<(crate::catalog::Notice, u8)>,
}

// Proof that a directory transaction completed. This is deliberately
// neither an active application stream nor a reason to keep a grant alive.
struct VerifiedRelay {
    at: Instant,
    generation: u64,
    network: usize,
    transport: crate::offline::Outbound,
    carrier: crate::offline::Carrier,
}

impl PeerContact {
    fn queue_check(&mut self, mode: Mode) {
        self.reconcile = 2;
        self.reconcile_mode = mode;
    }

    fn recheck_link(&mut self, mode: Mode, was_up: bool, time: u64) {
        // Back off after a failed dial. A working link that has since
        // dropped is a new event even if a previous read is still in flight.
        if !was_up && (self.checking || self.reconcile != 0 || self.probe_after > time) {
            return;
        }
        self.queue_check(mode);
        self.probe_after = time + 30;
    }

    fn start_check(&mut self, time: u64) -> Option<(Mode, u8)> {
        if self.checking || self.reconcile == 0 || self.retry_after > time {
            return None;
        }
        self.checking = true;
        self.retry_after = time + 2;
        // Take just this batch. A later notice or lost link owns its own
        // attempts and must survive completion of the current check.
        let retries = std::mem::take(&mut self.reconcile) - 1;
        Some((self.reconcile_mode, retries))
    }

    fn finish_check(&mut self, ok: bool, retries: u8) {
        self.checking = false;
        if !ok {
            self.reconcile = self.reconcile.max(retries);
        }
    }
}

pub struct State {
    pub profile: Profile,
    pub preferences: crate::updates::Preferences,
    pub nat: crate::stun::behavior::State,
    pub ipv4: crate::stun::refresh::State,
    pub(crate) file_checks: crate::direct::traversal::files::FileChecks,
    // QUIC id, valid only while this exact bidirectional accept loop runs.
    pub(crate) independent_paths: HashMap<usize, crate::direct::traversal::IndependentPath>,
    pub(crate) last_traversal: Option<Arc<crate::direct::traversal::Report>>,
    pub(crate) preparing: crate::flow::Preparations,
    pub offline: crate::offline::Cache,
    pub helper: crate::helper::Status,
    pub personal_status: crate::personal::Status,
    pub proof_key: String,
    pub tcp_ports: [u16; 2],
    pub tcp_observer: Option<crate::tcp::Observer>,
    pub tcp_paths: HashMap<String, crate::tcp::Slot>,
    pub discovery_port: u16,
    pub gateway: [crate::gateway::Status; 2],
    pub mapped: [Option<SocketAddr>; 2],
    pub nearby: BTreeMap<String, crate::offline::Hints>,
    pub hints: BTreeMap<String, crate::offline::Hints>,
    pub coord: HashMap<String, crate::coord::Control>,
    pub publisher: crate::catalog::Publisher,
    // Optimistic concurrency for local editors. Never a credential. A fresh
    // process invalidates outstanding edits even if a backup was restored.
    pub config_tag: String,
    pub phase: &'static str,
    pub members: BTreeMap<String, Member>,
    pub sessions: HashMap<String, Arc<Session>>,
    contacts: HashMap<String, PeerContact>,
    pub exchange: Option<crate::pairing::exchange::Exchange>,
    pub paired_ticket: Option<String>,
    pub listeners: HashMap<String, Listener>,
    pub adapters: HashMap<String, Arc<crate::mesh::Adapter>>,
    pub adapter_socket: Option<String>,
    pub generation: u64,
    pub sender: Option<mpsc::Sender<Signal>>,
    pub observed: [Option<SocketAddr>; 2],
    pub(crate) observer: Option<crate::stun::profile::NatProfile>,
    pub comparison: crate::stun::refresh::Comparison,
    pub alternate: Option<IpAddr>,
    pub local: Option<IpAddr>,
    pub carriers: crate::carriers::Available,
    pub relay: bool,
    pub ping: Option<u32>,
    pub last_sync: u64,
    last_sync_monotonic: Option<Instant>,
    pub management: Vec<SocketAddr>,
    pub web: Option<SocketAddr>,
    history: VecDeque<Event>,
}

impl State {
    pub fn connected(
        &mut self,
        peer: &str,
        path: &'static str,
        link: &crate::flow::Link,
        coordinated: bool,
    ) {
        if !self.profile.trusted.contains_key(peer) {
            return;
        }
        let contact = self.contacts.entry(peer.to_owned()).or_default();
        if path != contact.path || link.carrier != contact.carrier {
            contact.verified = None;
        }
        contact.at = now();
        contact.path = path;
        contact.carrier = link.carrier;
        contact.failure = None;
        if link.direct {
            contact.tcp_miss = None;
        }
        // A peer can open links in both directions. Closing an old one must
        // never clear a newer one or another concurrent usable path.
        if link.direct
            && let Some(c) = &link.quic
            && c.close_reason().is_none()
        {
            contact.quic.insert(c.stable_id(), false);
            if coordinated {
                contact.coordinated = Some((
                    c.stable_id(),
                    self.generation,
                    crate::connectivity::generation(),
                ));
            }
        }
    }

    pub fn quic_interrupted(&mut self, peer: &str, connection: usize, interrupted: bool) {
        if let Some(contact) = self.contacts.get_mut(peer)
            && let Some(flag) = contact.quic.get_mut(&connection)
        {
            *flag = interrupted;
            if !interrupted {
                contact.failure = None;
            }
        }
    }

    pub(crate) fn defer_tcp(&self, peer: &str, route: &crate::tcp::Route) -> bool {
        self.contacts.get(peer).is_some_and(|c| {
            c.path == "relay"
                && c.failure.is_none()
                && c.tcp_miss.as_ref().is_some_and(|(old, at)| {
                    old == route && at.elapsed() < std::time::Duration::from_secs(15)
                })
        })
    }

    pub(crate) fn tcp_missed(&mut self, peer: &str, route: crate::tcp::Route) {
        if self.approved(peer) {
            self.contacts.entry(peer.to_owned()).or_default().tcp_miss =
                Some((route, Instant::now()));
        }
    }

    pub fn recent_quic(&self, peer: &str) -> bool {
        self.contacts.get(peer).is_some_and(|c| {
            c.carrier == "quic"
                && c.path == "direct"
                && now().saturating_sub(c.at) <= 1
                && c.quic.values().any(|interrupted| !*interrupted)
        })
    }

    pub fn live_quic(&self, peer: &str, connection: usize) -> bool {
        self.contacts
            .get(peer)
            .and_then(|c| c.quic.get(&connection))
            == Some(&false)
    }

    pub fn keep_coordinated(&self, peer: &str, connection: usize) -> bool {
        self.contacts.get(peer).and_then(|c| c.coordinated)
            == Some((
                connection,
                self.generation,
                crate::connectivity::generation(),
            ))
            && self.profile.personal.transport.quic()
            && self.live_quic(peer, connection)
            && (self.approved(peer)
                || self
                    .independent_paths
                    .get(&connection)
                    .is_some_and(|r| r.trace.matches_offline(self, peer)))
    }

    // A simultaneous outgoing notification may have held the peer slot
    // when the incoming application completed its grant. Pick it up here
    // on demand, without retaining the socket or waiting on a lock.
    pub(crate) fn independent_return(&self, peer: &str) -> Option<quinn::Connection> {
        let id = self.contacts.get(peer)?.coordinated?.0;
        let registered = self.independent_paths.get(&id)?;
        if !self.keep_coordinated(peer, id) || !registered.trace.matches_offline(self, peer) {
            return None;
        }
        let conn = registered.transport.upgrade()?;
        (conn.close_reason().is_none()).then(|| (*conn).clone())
    }

    pub fn path_interrupted(&self, peer: &str, connection: usize) -> bool {
        self.contacts
            .get(peer)
            .and_then(|c| c.quic.get(&connection))
            .copied()
            .unwrap_or(false)
    }

    // Prefer the existing, authenticated path in either direction, including
    // behind a NAT. A notice never opens a listener or imports a share.
    pub fn queue_notice(&mut self, peer: &str, notice: crate::catalog::Notice) -> Option<Mode> {
        if let Some(c) = self.contacts.get_mut(peer) {
            c.pending = None;
        }
        if !self.approved(peer) && !self.offline_peer(peer) {
            return None;
        }
        if let Some(c) = self.contacts.get_mut(peer) {
            if self.profile.personal.transport.quic()
                && c.quic.values().any(|interrupted| !*interrupted)
            {
                c.pending = Some((notice, 3));
                return None;
            }
            if c.path == "relay"
                && c.carrier != "helper"
                && self.profile.personal.transport == crate::offline::Outbound::Auto
            {
                return Some(Mode::Relay);
            }
        }
        Some(Mode::Auto)
    }

    pub fn take_notice(&mut self, peer: &str, connection: usize) -> Option<crate::catalog::Notice> {
        let c = self.contacts.get(peer)?;
        if c.pending.is_none()
            || !self.profile.personal.transport.quic()
            || c.quic.get(&connection) != Some(&false)
            || !self.approved(peer) && !self.offline_peer(peer)
        {
            return None;
        }
        let c = self.contacts.get_mut(peer)?;
        let (notice, remaining) = c.pending?;
        c.pending = (remaining > 1).then_some((notice, remaining - 1));
        Some(notice)
    }

    pub fn receive_notice(&mut self, peer: &str, notice: crate::catalog::Notice) {
        if self.approved(peer) || self.offline_peer(peer) {
            let c = self.contacts.entry(peer.to_owned()).or_default();
            if c.received != Some(notice) {
                c.received = Some(notice);
                if self.profile.accesses.iter().any(|a| {
                    a.share.peer == peer
                        && (a.enabled || self.profile.personal.withdrawn.contains(&a.id))
                }) {
                    // Re-read an authenticated inventory even if the last
                    // local listener was withdrawn. Only reconcile() may
                    // restore an unchanged, previously authorized mapping.
                    c.queue_check(Mode::Auto);
                }
            }
        }
    }

    pub fn catalog_notice(&self, peer: &str) -> Option<crate::catalog::Notice> {
        self.contacts.get(peer)?.received
    }

    // A TCP-only device behind NAT may be able to dial its peer but never
    // receive an inbound notice. An interrupted request can trigger a fresh
    // directory read. It is not evidence of revocation by itself.
    pub fn recheck_access(&mut self, peer: &str, mode: Mode, was_up: bool) {
        if self.profile.personal.pair.is_none() || !self.offline_peer(peer) {
            return;
        }
        self.contacts
            .entry(peer.to_owned())
            .or_default()
            .recheck_link(mode, was_up, now());
    }

    // Coalesce bursts. A slow peer cannot consume all the session slots on
    // a router. Never keep a live channel just to check for changes.
    pub fn check_catalogs(&mut self, node: &Arc<Engine>, time: u64) {
        let mut free = 2usize;
        for c in self.contacts.values() {
            if c.checking {
                free = free.saturating_sub(1);
            }
        }
        if free == 0 || self.sessions.len() >= crate::model::MAX_FLOWS / 2 {
            return;
        }
        for (peer, c) in &mut self.contacts {
            let Some((mode, retries)) = c.start_check(time) else {
                continue;
            };
            let node = node.clone();
            let peer = peer.clone();
            tokio::spawn(async move {
                let ok = crate::catalog::discover(&node, peer.clone(), mode, false)
                    .await
                    .is_ok();
                if let Some(contact) = node.state().contacts.get_mut(&peer) {
                    contact.finish_check(ok, retries);
                }
            });
            free -= 1;
            if free == 0 {
                break;
            }
        }
    }

    pub fn receive_quic_notice(
        &mut self,
        peer: &str,
        connection: usize,
        notice: crate::catalog::Notice,
    ) {
        if self
            .contacts
            .get(peer)
            .is_some_and(|c| c.quic.contains_key(&connection))
        {
            self.receive_notice(peer, notice);
        }
    }

    pub fn quic_closed(&mut self, peer: &str, connection: usize) {
        self.independent_paths.remove(&connection);
        if let Some(contact) = self.contacts.get_mut(peer) {
            if contact
                .coordinated
                .is_some_and(|(id, _, _)| id == connection)
            {
                contact.coordinated = None;
            }
            if contact.quic.remove(&connection) == Some(true) && contact.quic.is_empty() {
                contact.failure = Some("connection_lost");
            }
        }
    }

    pub fn connection_failed(&mut self, peer: &str, code: &'static str) {
        if self.profile.trusted.contains_key(peer)
            && matches!(
                code,
                "direct_unreachable"
                    | "relay_unreachable"
                    | "peer_unreachable"
                    | "path_timeout"
                    | "discovery_failed"
            )
        {
            let c = self.contacts.entry(peer.to_owned()).or_default();
            c.verified = None;
            c.failure = Some(code);
        }
    }

    pub fn set_relay_endpoint(&mut self, address: Option<SocketAddr>) {
        if self.carriers.quic != address {
            self.carriers = crate::carriers::Available::new(self.carriers.extended, address);
            for c in self.contacts.values_mut() {
                if c.carrier == "quic" {
                    c.verified = None;
                }
            }
        }
    }

    pub fn relay_verified(&mut self, peer: &str, carrier: &str, generation: u64, network: usize) {
        if self.generation == generation
            && self.approved(peer)
            && let Some(c) = self.contacts.get_mut(peer)
            && c.path == "relay"
            && c.carrier == carrier
            && c.failure.is_none()
        {
            c.verified = Some(VerifiedRelay {
                at: Instant::now(),
                generation,
                network,
                transport: self.profile.personal.transport,
                carrier: self.profile.personal.carrier,
            });
        }
    }

    pub fn retire(&mut self, session: &Session) {
        if self.sessions.remove(&session.sid).is_some()
            && session.protocol != Protocol::Catalog
            && let Some(contact) = self.contacts.get_mut(&session.peer)
        {
            contact.completed.include(session);
        }
    }

    fn contact(
        &self,
        peer: &str,
        allowed: bool,
        traffic: &HashMap<&str, PeerBytes>,
    ) -> Option<Value> {
        let c = self.contacts.get(peer)?;
        let open = allowed && c.quic.values().any(|interrupted| !*interrupted);
        let verified = allowed
            && self.relay
            && self.phase == "online"
            && c.failure.is_none()
            && c.verified.as_ref().is_some_and(|v| {
                v.generation == self.generation
                    && v.network == crate::connectivity::generation()
                    && v.transport == self.profile.personal.transport
                    && v.carrier == self.profile.personal.carrier
                    && v.at.elapsed().as_secs() < 60
            });
        Some(json!({"at":c.at, "path":c.path, "carrier":c.carrier,
            "traffic":traffic.get(peer).unwrap_or(&c.completed),
            "relayVerified":verified,
            "catalog":if allowed {c.received.map(|n|n.view())} else {None},
            "quicOpen":open, "interrupted":allowed && !open && !c.quic.is_empty(), "failure":c.failure}))
    }

    pub fn retain_contacts(&mut self) {
        self.contacts.retain(|k, c| {
            let Some(member) = self.members.get(k) else {
                return false;
            };
            if !member.online {
                c.verified = None;
            }
            true
        });
        self.tcp_paths
            .retain(|k, _| self.members.get(k).is_some_and(|m| m.online));
    }

    fn pressure(&self, direct: Option<&Direct>) -> Value {
        let quic = direct.map_or(0, Direct::open_connections);
        let control = self
            .sender
            .as_ref()
            .map(|s| s.max_capacity().saturating_sub(s.capacity()))
            .unwrap_or(0);
        let Ok(handle) = tokio::runtime::Handle::try_current() else {
            return json!({"pendingControl":control,"quicConnections":quic});
        };
        // This includes the request that took this snapshot. The global
        // queue does not include per-worker queues or kernel socket buffers.
        let metrics = handle.metrics();
        json!({"pendingControl":control,"quicConnections":quic,"liveTasks":metrics.num_alive_tasks(),
               "readyGlobal":metrics.global_queue_depth(),"workers":metrics.num_workers()})
    }

    pub fn synced(&mut self) {
        self.last_sync = now();
        self.last_sync_monotonic = Some(Instant::now());
        if self.phase == "online" {
            for m in self.members.values_mut().filter(|m| m.online) {
                m.last_seen = Some(self.last_sync);
            }
        }
    }

    /// Invalidate old readers atomically with the durable address change.
    /// Retain local listeners. Only a new roster can admit a new flow.
    pub fn relocated(&mut self) {
        self.generation = self.generation.wrapping_add(1);
        self.set_phase("connecting");
        self.sender = None;
        self.ping = None;
        self.observed = [None; 2];
        self.tcp_observer = None;
        self.tcp_paths.clear();
        self.alternate = None;
        self.local = None;
        self.relay = false;
        self.last_sync = 0;
        self.last_sync_monotonic = None;
        self.members.clear();
        self.contacts.clear();
        for s in self.sessions.values() {
            s.stop.cancel();
        }
    }

    pub fn online(&self) -> bool {
        let time = now();
        self.phase == "online"
            && self
                .last_sync_monotonic
                .is_some_and(|t| t.elapsed().as_secs() < 8)
            && time >= self.last_sync.saturating_sub(2)
            && time <= self.last_sync.saturating_add(8)
            && self
                .profile
                .center
                .as_ref()
                .is_some_and(|m| m.expires > time)
    }

    fn visible_phase(&self) -> &'static str {
        if self.phase == "online" && !self.online() {
            "syncing"
        } else {
            self.phase
        }
    }

    pub fn approved(&self, peer: &str) -> bool {
        self.online()
            && self.profile.trusted.contains_key(peer)
            && self.members.get(peer).is_some_and(|m| m.online)
    }
    pub fn allowed_target(&self, addr: SocketAddr) -> bool {
        local_target(addr)
            && !self.management.contains(&addr)
            && !self.listeners.values().any(|l| l.addr == addr)
            && !self.profile.accesses.iter().any(|a| a.listen == addr)
    }
    pub fn signal(&self, generation: u64, msg: Signal) -> Result<()> {
        ensure!(
            generation == self.generation && self.phase == "online",
            "offline"
        );
        self.sender
            .as_ref()
            .context("offline")?
            .try_send(msg)
            .map_err(|_| anyhow::anyhow!("control_busy"))
    }
    pub fn event(&mut self, code: &'static str, route: Option<&str>) {
        let time = now();
        if self
            .history
            .front()
            .is_some_and(|p| p.at == time && p.code == code && p.route.as_deref() == route)
        {
            return;
        }
        if self.history.len() >= 64 {
            self.history.pop_back();
        }
        self.history.push_front(Event {
            at: time,
            code,
            route: route.map(str::to_owned),
        });
    }
    pub fn set_phase(&mut self, phase: &'static str) {
        if self.phase != phase {
            self.phase = phase;
            self.event(phase, None);
        }
    }
    pub fn cancel_route(&self, route: &str) {
        for session in self.sessions.values().filter(|s| s.route == route) {
            session.stop.cancel();
        }
    }
    pub fn cancel_peer(&mut self, peer: &str) {
        self.contacts.remove(peer);
        self.nat.forget(peer);
        self.tcp_paths.remove(peer);
        for session in self.sessions.values().filter(|s| s.peer == peer) {
            session.stop.cancel();
        }
    }
}

pub struct Engine {
    pub store: Store,
    pub opts: Options,
    pub totals: Totals,
    pub identity: crate::identity::Active,
    pub direct: OnceLock<Direct>,
    pub pending_udp: Mutex<[Option<crate::direct::Reserved>; 2]>,
    /// Bound speculative TLS connections per local agent, separate from QUIC
    /// and from the controller's limit on actual relay reservations.
    pub relay_preflights: tokio::sync::Semaphore,
    pub tcp_channels: Arc<tokio::sync::Semaphore>,
    pub changed: Notify,
    pub refresh_helper: Notify,
    pub address_arrived: Notify,
    pub paired_addresses: Notify,
    pub operations: tokio::sync::Mutex<()>,
    pub update_lock: tokio::sync::Mutex<()>,
    pub reopen: OnceLock<()>,
    pub shutdown: CancellationToken,
    pub started: Instant,
    state: Mutex<State>,
}

impl Engine {
    pub fn new(
        store: Store,
        profile: Profile,
        opts: Options,
        shutdown: CancellationToken,
    ) -> Result<Arc<Self>> {
        let phase = if profile.center.is_none() {
            "unpaired"
        } else {
            "connecting"
        };
        let preferences = crate::updates::Preferences::load(&store);
        let offline = crate::offline::Cache::load(&store, &profile);
        let engine = Arc::new(Self {
            store,
            opts,
            totals: Totals::default(),
            identity: Default::default(),
            direct: OnceLock::new(),
            pending_udp: Mutex::new([None, None]),
            relay_preflights: tokio::sync::Semaphore::new(4),
            tcp_channels: Arc::new(tokio::sync::Semaphore::new(24)),
            changed: Notify::new(),
            refresh_helper: Notify::new(),
            address_arrived: Notify::new(),
            paired_addresses: Notify::new(),
            operations: tokio::sync::Mutex::new(()),
            update_lock: tokio::sync::Mutex::new(()),
            reopen: OnceLock::new(),
            shutdown,
            started: Instant::now(),
            state: Mutex::new(State {
                profile,
                preferences,
                nat: Default::default(),
                ipv4: Default::default(),
                file_checks: Default::default(),
                independent_paths: Default::default(),
                last_traversal: None,
                preparing: Default::default(),
                offline,
                helper: Default::default(),
                personal_status: Default::default(),
                proof_key: String::new(),
                tcp_ports: [0; 2],
                tcp_observer: None,
                tcp_paths: HashMap::new(),
                discovery_port: 0,
                gateway: Default::default(),
                mapped: [None; 2],
                nearby: BTreeMap::new(),
                hints: BTreeMap::new(),
                config_tag: id(16),
                phase,
                members: BTreeMap::new(),
                sessions: HashMap::new(),
                contacts: HashMap::new(),
                coord: Default::default(),
                publisher: Default::default(),
                exchange: None,
                paired_ticket: None,
                listeners: HashMap::new(),
                adapters: HashMap::new(),
                adapter_socket: None,
                generation: 0,
                sender: None,
                local: None,
                observed: [None; 2],
                observer: None,
                comparison: Default::default(),
                alternate: None,
                carriers: Default::default(),
                relay: false,
                ping: None,
                last_sync: 0,
                last_sync_monotonic: None,
                management: vec![],
                web: None,
                history: VecDeque::new(),
            }),
        });
        let p = &engine.state().profile;
        if let Some(membership) = &p.center {
            let identity =
                Identity::build(&engine.store, &p.id, membership).context("identity_mismatch")?;
            engine.identity.set(Arc::new(identity)).ok();
        } else if let Some(pair) = &p.personal.pair {
            engine
                .identity
                .set(Arc::new(Identity::standalone(&engine.store, &p.id, pair)?))
                .ok();
        }
        Ok(engine.clone())
    }

    pub fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().expect("engine state unavailable")
    }

    pub fn status(&self) -> Value {
        let web_available = self.opts.web_root.is_some();
        #[cfg(target_os = "android")]
        let web_available = web_available || crate::android_web::available();
        let state = self.state();
        let p = &state.profile;
        let t = &self.totals;
        let (dropped, udp_drops) = t.udp_drops.snapshot();
        let phase = state.visible_phase();
        let online = phase == "online";
        let (ipv4, ipv6, portable) = self
            .direct
            .get()
            .map(Direct::capabilities)
            .unwrap_or_default();
        let mut traffic = HashMap::new();
        for s in state
            .sessions
            .values()
            .filter(|s| s.protocol != Protocol::Catalog)
        {
            if let Some(contact) = state.contacts.get(&s.peer) {
                traffic
                    .entry(s.peer.as_str())
                    .or_insert(contact.completed)
                    .include(s);
            }
        }
        let mut devices: Vec<_> = state
            .members
            .values()
            .filter(|m| m.id != p.id)
            .map(|m| {
                let offline = state.offline_peer(&m.id);
                json!({"id":m.id,"name":m.name,"online":online&&m.online,
                "trusted":p.trusted.contains_key(&m.id),"offline":offline,"approved":true,"lastSeen":m.last_seen,
                "contact":state.contact(&m.id, offline || online && m.online, &traffic)})
            })
            .collect();
        for (key, name) in &p.trusted {
            if !state.members.contains_key(key) {
                let offline = state.offline_peer(key);
                devices.push(json!({"id":key,"name":name,"online":false,
                "trusted":true,"offline":offline,"approved":false,"lastSeen":null,"pairUntil":p.personal.paired(key).map(|g|g.until),
                "contact":state.contact(key, offline, &traffic)}));
            }
        }
        let accesses:Vec<_>=p.accesses.iter().map(|a|{
            let listener=state.listeners.get(&a.id);
            json!({"id":a.id,"share":a.share,"mode":a.mode,"enabled":a.enabled,"listen":a.listen,"source":a.source,
                "alias":a.alias,"aliases":a.aliases,"withdrawn":p.personal.withdrawn.contains(&a.id),
                "bound":listener.filter(|l|l.fault.is_none()).map(|l|l.addr),
                "error":listener.and_then(|l|l.fault)})
        }).collect();
        let sessions: Vec<_> = state
            .sessions
            .values()
            .filter(|s| !s.is_notice())
            .map(|s| s.view(&state))
            .collect();
        let attempts: Vec<_> = p
            .accesses
            .iter()
            .filter_map(|a| {
                let last = state.listeners.get(&a.id)?.latest.as_ref()?;
                Some(last.view(&a.id))
            })
            .collect();
        let center = p
            .center
            .as_ref()
            .map(|m| json!({"endpoint":m.endpoint,"instance":m.instance,"expires":m.expires}));
        let mut status = json!({
            "version":env!("CARGO_PKG_VERSION"),"api":VERSION,"id":p.id,"name":p.name,"configTag":state.config_tag,
            "phase":phase,"mode":self.opts.mode,"now":now(),"uptime":self.started.elapsed().as_secs(),
            "personal":state.personal_view(),"account":state.account_view(),
            "center":center,"relay":online&&state.relay,"direct":self.direct.get().is_some(),
            "congestion":self.opts.congestion,
            "directIpv4":ipv4,"directIpv6":ipv6,"portableUdp":portable,
            "controlFamily":state.local.map(crate::dial::family),
            "observedFamilies":state.observed.iter().flatten().map(|a|crate::dial::family(a.ip())).collect::<Vec<_>>(),
            "web":state.web,"webAvailable":web_available,"pingUs":state.ping,"lastSync":state.last_sync,
            "adapters":state.adapters.iter().filter_map(|(id,a)|a.ready().then_some(id)).collect::<Vec<_>>(),"adapterAvailable":state.adapter_socket.is_some(),
            "gatewayAvailable":cfg!(target_os="linux"),
            "devices":devices,"services":p.services,"accesses":accesses,"sessions":sessions,"attempts":attempts,
            "pressure":state.pressure(self.direct.get()),"udpDrops":udp_drops,
            "totals":{"sent":t.sent.load(Relaxed),"received":t.received.load(Relaxed),
                "dropped":dropped,"failed":t.failed.load(Relaxed),
                "direct":t.direct.load(Relaxed),"relay":t.relay.load(Relaxed)},
            "events":state.history
        });
        // Only actual listeners are eligible for a firewall request. Never use
        // remote candidates, NAT advertisements, or ports from a share offer.
        let mut udp_ports = self.direct.get().map(Direct::ports).unwrap_or_default();
        status["discoveryPort"] = json!(state.discovery_port);
        status["routedLans"] = json!(true);
        status["subnetAliases"] = json!(true);
        if online && state.relay {
            status["relayQuicPort"] = json!(state.carriers.quic.map_or(0, |a| a.port()));
            if state.carriers.deferred(crate::connectivity::generation()) {
                status["relayQuicDeferred"] = json!(true);
            }
        }
        status["preferences"] = json!(state.preferences);
        status["networkKind"] = json!(self.store.network(p));
        status["networkSeparated"] = json!(self.store.separated());
        status["autoPair"] = json!(true);
        status["multiPair"] = json!(true);
        status["nat"] = state.nat.view(&state, self.opts.mode);
        status["memberRouting"] = json!(true);
        let paths: std::collections::BTreeMap<_, _> = state
            .adapters
            .iter()
            .filter_map(|(id, a)| {
                let active = a.paths.active();
                (!active.is_empty()).then_some((id, active))
            })
            .collect();
        if !paths.is_empty() {
            status["memberPaths"] = json!(paths);
        }
        if let Some(ticket) = &state.paired_ticket {
            status["pairedTicket"] = json!(ticket);
        }
        if let Some(exchange) = &state.exchange {
            status["pairExchange"] = exchange.status();
        }
        drop(state);
        // The QR invitation binds the future data sockets before the peer
        // identity exists. Keep state and socket locks non-overlapping.
        if udp_ports == [0; 2]
            && matches!(
                status["pairExchange"]["phase"].as_str(),
                Some("listening" | "incoming")
            )
            && let Ok(reserved) = self.pending_udp.lock()
        {
            for (port, slot) in udp_ports.iter_mut().zip(reserved.iter()) {
                if let Some(slot) = slot
                    && slot.io.is_some()
                    && let Ok(addr) = slot.socket.local_addr()
                {
                    *port = addr.port();
                }
            }
        }
        status["udpPorts"] = json!(udp_ports);
        status
    }
    pub fn diagnostic(&self) -> Value {
        let state = self.state();
        let t = &self.totals;
        let (dropped, udp_drops) = t.udp_drops.snapshot();
        let (ipv4, ipv6, portable) = self
            .direct
            .get()
            .map(Direct::capabilities)
            .unwrap_or_default();
        json!({"version":env!("CARGO_PKG_VERSION"),"api":VERSION,"os":std::env::consts::OS,
            "arch":std::env::consts::ARCH,"uptime":self.started.elapsed().as_secs(),
            "directIpv4":ipv4,"directIpv6":ipv6,"portableUdp":portable,
            "phase":state.visible_phase(),"mode":self.opts.mode,"pingUs":state.ping,
            "congestion":self.opts.congestion,
            "peers":state.members.len().saturating_sub(1),"services":state.profile.services.len(),
            "accesses":state.profile.accesses.len(),"sessions":state.sessions.len(),
            "pressure":state.pressure(self.direct.get()),
            "direct":t.direct.load(Relaxed),"relay":t.relay.load(Relaxed),
            "dropped":dropped,"udpDrops":udp_drops,"failed":t.failed.load(Relaxed),
            "events":state.history.iter().take(16).map(|e|e.code).collect::<Vec<_>>()})
    }
}

// Never surface remote error text, URLs, file paths, tokens or payload data.
pub fn reason(err: &anyhow::Error) -> &'static str {
    const KNOWN: &[&str] = &[
        "system_command_failed",
        "permission_denied",
        "not_supported",
        "service_conflict",
        "service_install_failed",
        "service_logon_failed",
        "service_start_failed",
        "service_stop_failed",
        "firewall_changed",
        "firewall_inactive",
        "firewall_failed",
        "firewall_conflict",
        "firewall_unsupported",
        "service_unavailable",
        "service_credentials",
        "service_updated",
        "service_stopped",
        "desktop_missing",
        "login_conflict",
        "confirmation_required",
        "service_installed",
        "no_listeners",
        "moonlight_listener",
        "moonlight_unreachable",
        "moonlight_response",
        "login_unavailable",
        "offline_expired",
        "offline_denied",
        "invalid_release",
        "update_offline",
        "asset_unavailable",
        "update_timeout",
        "invalid_qr",
        "invalid_account",
        "qr_too_large",
        "no_match",
        "ambiguous_name",
        "mapping_paused",
        "pair_cancelled",
        "cancelled",
        "start_failed",
        "active_invite",
        "fingerprint_required",
        "password_stdin_required",
        "invalid_pair",
        "pair_expired",
        "pair_mismatch",
        "peer_unreachable",
        "invalid_gateway",
        "unsupported_center",
        "transport_disabled",
        "tcp_unavailable",
        "identity_changed",
        "keystore_unavailable",
        "insecure_permissions",
        "profile_unavailable",
        "unsafe_path",
        "invalid_profile",
        "invalid_network",
        "invalid_subnet",
        "invalid_alias",
        "invalid_routing",
        "invalid_protocols",
        "routing_upgrade_required",
        "routed_conflict",
        "too_many_subnets",
        "uplink_changed",
        "gateway_ambiguous",
        "alias_unavailable",
        "subnet_overlap",
        "adapter_busy",
        "adapter_unavailable",
        "adapter_denied",
        "forwarding_disabled",
        "firewall_failed",
        "gateway_unavailable",
        "exit_uid_required",
        "invalid_bridge",
        "discovery_failed",
        "retry_traversal",
        "app_fallback",
        "invalid_preset",
        "driver_missing",
        "windows_update_required",
        "network_changed",
        "invalid_backup",
        "backup_mismatch",
        "routes_not_empty",
        "file_exists",
        "invalid_invite",
        "no_candidates",
        "sharing_paused",
        "address_collision",
        "gateway_changed",
        "invalid_gateway",
        "personal_unavailable",
        "invalid_credentials",
        "invalid_code",
        "device_changed",
        "personal_disabled",
        "invite_expired",
        "invite_rejected",
        "renewal_refused",
        "instance_mismatch",
        "invalid_endpoint",
        "endpoint_unchanged",
        "endpoint_changed",
        "invalid_name",
        "invalid_service",
        "invalid_access",
        "invalid_share",
        "invalid_trust",
        "invalid_target",
        "invalid_certificate",
        "missing_certificate",
        "identity_mismatch",
        "peer_tls",
        "peer_protocol",
        "center_timeout",
        "center_unreachable",
        "center_tls",
        "center_protocol",
        "connecting",
        "control_busy",
        "offline",
        "revoked",
        "pending",
        "rate_limited",
        "invalid_helper",
        "helper_unavailable",
        "stun_unreachable",
        "relay_unavailable",
        "relay_unreachable",
        "relay_disabled",
        "relay_rejected",
        "direct_unreachable",
        "path_timeout",
        "path_conflict",
        "peer_offline",
        "target_refused",
        "forbidden",
        "expired",
        "capacity",
        "unknown_route",
        "unknown_session",
        "not_trusted",
        "already_joined",
        "port_busy",
        "loopback_only",
        "canceled",
        "save_failed",
        "not_ready",
        "stale_share",
        "config_changed",
        "wrong_network",
        "restart_pending",
        "management_target",
        "interrupted",
        "invalid_request",
        "web_disabled",
        "web_already_running",
        "agent_already_running",
        "directory_not_empty",
        "agent_unavailable",
        "ipc_unavailable",
        "protected_store",
        "not_initialized",
        "invalid_data_directory",
        "web_root_unsafe",
        "udp_port_busy",
        "service_busy",
        "auth_required",
        "bad_origin",
        "invalid_response",
        "file_too_large",
        "data_directory_required",
    ];
    let msg = err.to_string();
    KNOWN
        .iter()
        .copied()
        .find(|k| *k == msg)
        .unwrap_or("unavailable")
}

#[cfg(test)]
mod contact_tests {
    use super::{Mode, PeerContact};

    #[test]
    fn new_link_loss_survives_a_stale_directory_read() {
        for succeeded in [false, true] {
            let mut contact = PeerContact::default();
            contact.queue_check(Mode::Auto);
            let (_, retries) = contact.start_check(10).unwrap();
            contact.recheck_link(Mode::Direct, true, 11);
            assert_eq!(contact.start_check(12), None);
            contact.finish_check(succeeded, retries);
            assert_eq!(contact.start_check(11), None);
            assert_eq!(contact.start_check(12), Some((Mode::Direct, 1)));
            contact.finish_check(true, 1);
            assert_eq!(contact.start_check(14), None);
        }
    }

    #[test]
    fn rejected_dials_do_not_reset_the_retry_budget() {
        let mut contact = PeerContact::default();
        contact.recheck_link(Mode::Direct, false, 10);
        for (time, retries) in [(10, 1), (12, 0)] {
            assert_eq!(contact.start_check(time), Some((Mode::Direct, retries)));
            contact.recheck_link(Mode::Auto, false, time + 1);
            contact.finish_check(false, retries);
        }
        contact.recheck_link(Mode::Auto, false, 39);
        assert_eq!(contact.start_check(39), None);
        contact.recheck_link(Mode::Auto, false, 40);
        assert_eq!(contact.start_check(40), Some((Mode::Auto, 1)));
    }
}
