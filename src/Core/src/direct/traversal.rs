//! Grant-scoped reciprocal UDP checks. A check can identify a candidate
//! on a socket we already own. It cannot open a stream or grant access.
use super::{Direct, Interface, Session};
use crate::{
    connectivity,
    engine::Engine,
    model::{Protocol, Signal, is_hex, now},
};
use quinn::Connection;
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    net::{IpAddr, SocketAddr},
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{
            AtomicBool, AtomicU32,
            Ordering::{Acquire, Relaxed, Release},
        },
    },
    time::{Duration, Instant},
};
use tokio::{
    sync::{SemaphorePermit, mpsc},
    time::sleep,
};

pub(crate) mod assisted;
pub(crate) mod files;
mod returns;
pub(super) use returns::ReturnWindow;

const INDICATION: [u8; 8] = [0, 0x11, 0, 0, 0x21, 0x12, 0xa4, 0x42];
const STEP: Duration = Duration::from_millis(160);
const STEPS: usize = 20;
const LIMIT: usize = 8;
const WIDE: usize = 24;
// Only negotiated by two 64-bit peers. Re-register the same 23 slots,
// and pace at most one group of 23 checks every 38 ms. The 1380 ms grant
// deadline, one active pool, and the broker cooldown remain unchanged.
const ROTATION: u8 = 4;
const PACED_MIXED: u8 = 5;
const PACED_SINGLE: u8 = 6;
const PACED_STEP: Duration = Duration::from_millis(38);
// Requires the center and both clients to agree on a fresh change of
// mapping on both ends. One new 40-way permutation every 22 ms still
// completes within the same grant. Retained sockets never initiate.
const EXPANDED: u8 = 7;
// A single helper cannot infer the mapping profile. Its separate plan
// requires a completed, unsuccessful smaller exchange on both devices.
pub(crate) const HELPER_EXPANDED: u8 = 8;
pub(crate) const MUTUAL_EXTRA: usize = 40;
const MUTUAL_STEP: Duration = Duration::from_millis(22);
const CAN_EXPAND: bool = cfg!(all(target_pointer_width = "64", not(feature = "router")));
const MAX_SLOTS: usize = if CAN_EXPAND { MUTUAL_EXTRA } else { WIDE - 1 };
const MAX_WAIT_MS: u32 = 4000;
const WAIT_MARGIN: Duration = Duration::from_millis(25);
const HEAD_START: Duration = Duration::from_millis(380);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Capacity {
    Basic,
    Rolling,
    Full,
}

impl Capacity {
    #[cfg(any(target_os = "linux", target_os = "android", test))]
    fn available_kib(info: &str) -> Option<u64> {
        info.lines().find_map(|line| {
            let mut fields = line.strip_prefix("MemAvailable:")?.split_ascii_whitespace();
            let kib = fields.next()?.parse().ok()?;
            (fields.next()? == "kB").then_some(kib)
        })
    }

    #[cfg(any(target_os = "linux", target_os = "android"))]
    fn has_memory(mib: u64) -> bool {
        std::fs::read_to_string("/proc/meminfo")
            .is_ok_and(|info| Self::available_kib(&info).is_some_and(|kib| kib >= mib * 1024))
    }

    #[cfg(any(windows, test))]
    fn windows(resources: Option<(u32, u64)>) -> Self {
        // Windows sockets use handles, not the C runtime file table.
        // Reserve the larger exchange for an otherwise idle process.
        match resources {
            Some((0..=512, 1024..)) => Self::Full,
            Some((0..=1024, 256..)) => Self::Rolling,
            _ => Self::Basic,
        }
    }

    // A coordinated exchange retains at most 400 local sockets. An offline
    // handoff can keep many more. Do not require the latter's descriptor
    // budget for the former, or count its own listeners as unrelated load.
    #[cfg(any(target_os = "linux", target_os = "android", test))]
    fn fits_tighter_limit(open: usize, retained: Option<usize>) -> bool {
        // Called only above the 1,024 descriptor floor. Leave at least
        // 392 descriptors free even if the next batch fills another cohort.
        retained.is_some_and(|known| known <= open && open - known <= 192 && open <= 512)
    }

    fn check() -> Self {
        Self::measure(None)
    }

    fn measure(_retained: Option<usize>) -> Self {
        if cfg!(any(target_pointer_width = "32", feature = "router")) {
            return Self::Basic;
        }
        #[cfg(unix)]
        {
            let mut limits = libc::rlimit {
                rlim_cur: 0,
                rlim_max: 0,
            };
            // SAFETY: limits is a valid, writable rlimit for this call.
            if unsafe { libc::getrlimit(libc::RLIMIT_NOFILE, &mut limits) } != 0
                || limits.rlim_cur < 1024
            {
                return Self::Basic;
            }
            #[cfg(any(target_os = "linux", target_os = "android"))]
            {
                let Ok(open) = std::fs::read_dir("/proc/self/fd") else {
                    return Self::Basic;
                };
                // Count handles only. Never adjust an OS limit.
                let open = open.take(513).count();
                if open > 512 {
                    return Self::Basic;
                }
                if (limits.rlim_cur >= 2048 || Self::fits_tighter_limit(open, _retained))
                    && Self::has_memory(1024)
                {
                    return Self::Full;
                }
            }
        }
        #[cfg(windows)]
        {
            Self::windows(crate::windows::socket_resources())
        }
        #[cfg(not(windows))]
        {
            Self::Rolling
        }
    }
}

pub(crate) fn expanded_supported() -> bool {
    CAN_EXPAND && Capacity::check() != Capacity::Basic
}

// A v2 round starts the broker's per-device interval. Count both the
// elapsed checks and the next primary dial toward it. Never compare
// wall clocks across hosts. Older brokers keep the conservative pause.
fn retry_pause(elapsed: Option<Duration>) -> Duration {
    match elapsed {
        Some(elapsed) => (Duration::from_millis(MAX_WAIT_MS.into()) + WAIT_MARGIN)
            .saturating_sub(HEAD_START)
            .saturating_sub(elapsed),
        None => Duration::from_millis(800),
    }
}

fn extra_limit(second: bool) -> usize {
    if second && cfg!(target_pointer_width = "64") {
        WIDE - 1
    } else {
        LIMIT - 1
    }
}

// Each direction gets a different transaction id. Never put an actual
// session id, certificate or device id in a plaintext indication.
fn packet(sid: &str, outgoing: bool) -> [u8; 20] {
    use aws_lc_rs::digest::{Context, SHA256};
    let mut ctx = Context::new(&SHA256);
    ctx.update(b"awaconnect.check.v1");
    ctx.update(&[u8::from(outgoing)]);
    ctx.update(sid.as_bytes());
    let mut bytes = [0; 20];
    bytes[..8].copy_from_slice(&INDICATION);
    bytes[8..].copy_from_slice(&ctx.finish().as_ref()[..12]);
    bytes
}

#[derive(Default)]
struct Round {
    sent: AtomicU32,
    received: AtomicU32,
    changed: AtomicU32,
    auxiliary: AtomicU32,
    paired: AtomicU32,
    pair_sent: AtomicU32,
    local_sockets: AtomicU32,
    local_sent: AtomicU32,
    local_listening: AtomicU32,
    cross_sent: AtomicU32,
    cross_received: AtomicU32,
    peers_ms: OnceLock<u64>,
    sockets: AtomicU32,
    listening: AtomicU32,
    candidates: AtomicU32,
    pattern: OnceLock<&'static str>,
    peer_mapping: OnceLock<&'static str>,
    strategy: OnceLock<&'static str>,
}
impl Round {
    fn view(&self, index: usize) -> Value {
        json!({"round":index, "sent":self.sent.load(Relaxed), "received":self.received.load(Relaxed),
            "changed":self.changed.load(Relaxed),"auxiliary":self.auxiliary.load(Relaxed),"paired":self.paired.load(Relaxed),"sockets":self.sockets.load(Relaxed),
            "pairSent":self.pair_sent.load(Relaxed),"peersMs":self.peers_ms.get(),
            "localSockets":self.local_sockets.load(Relaxed),"localSent":self.local_sent.load(Relaxed),
            "localListening":self.local_listening.load(Relaxed),
            "crossSent":self.cross_sent.load(Relaxed),"crossReceived":self.cross_received.load(Relaxed),
            "strategy":self.strategy.get(),"listening":self.listening.load(Relaxed),
            "candidates":self.candidates.load(Relaxed),"pattern":self.pattern.get(),"peerMapping":self.peer_mapping.get()})
    }
}

pub(crate) struct IndependentPath {
    pub(crate) trace: Arc<Report>,
    pub(crate) transport: std::sync::Weak<Connection>,
}

pub(crate) struct Report {
    at: u64,
    start: Instant,
    outgoing: bool,
    search: crate::catalog::Search,
    peer: String,
    generation: u64,
    network: usize,
    elapsed: OnceLock<u64>,
    cooldown_ms: OnceLock<u32>,
    first_grant: OnceLock<Instant>,
    hit: OnceLock<&'static str>,
    path: OnceLock<&'static str>,
    rounds: [Round; 3],
}
impl Report {
    fn start(
        peer: &str,
        outgoing: bool,
        generation: u64,
        search: crate::catalog::Search,
    ) -> Arc<Self> {
        Arc::new(Self {
            at: now(),
            start: Instant::now(),
            peer: peer.to_owned(),
            generation,
            outgoing,
            search,
            network: connectivity::generation(),
            elapsed: OnceLock::new(),
            cooldown_ms: OnceLock::new(),
            first_grant: OnceLock::new(),
            hit: OnceLock::new(),
            path: OnceLock::new(),
            rounds: Default::default(),
        })
    }
    pub(crate) fn retry_delay(trace: Option<&Self>) -> Duration {
        retry_pause(
            trace
                .and_then(|t| t.first_grant.get())
                .map(Instant::elapsed),
        )
    }
    pub(super) fn assisted_pause(&self, search: crate::catalog::Search) -> Option<Duration> {
        (self.search == search
            && self.network == connectivity::generation()
            && self.used_second_pool()
            && self.first_grant.get().is_some())
        .then(|| Self::retry_delay(Some(self)))
    }
    pub(crate) fn used_second_pool(&self) -> bool {
        self.rounds[2].sockets.load(Relaxed) > 1 && self.rounds[2].sent.load(Relaxed) > 0
    }
    fn finish(&self) {
        let _ = self.elapsed.set(self.start.elapsed().as_millis() as u64);
    }
    // Only transports for which both peers run a reciprocal accept loop
    // are marked. Authorization of the actual stream is still mandatory.
    pub(crate) fn matches_offline(&self, st: &crate::engine::State, peer: &str) -> bool {
        self.peer == peer
            && self.generation == st.generation
            && self.network == connectivity::generation()
            && st.profile.personal.paired(peer).is_some()
            && st.offline_peer(peer)
    }
    pub(crate) fn connected_offline(&self) -> bool {
        self.path.set("quic").is_ok()
    }
    pub(crate) fn connected(&self, quic: bool, direct: bool) -> bool {
        let _ = self.path.set(if quic {
            "quic"
        } else if direct {
            "tcp"
        } else {
            "relay"
        });
        if quic && !self.outgoing {
            let _ = self.hit.set("incoming");
        }
        quic && self.rounds[1..]
            .iter()
            .any(|r| r.received.load(Relaxed) != 0)
    }
    pub(crate) fn view(&self, st: &crate::engine::State) -> Option<Value> {
        if self.start.elapsed() >= Duration::from_secs(600)
            || self.generation != st.generation
            || self.network != connectivity::generation()
            || !st.profile.trusted.contains_key(&self.peer)
        {
            return None;
        }
        let rounds: Vec<_> = self
            .rounds
            .iter()
            .enumerate()
            .filter(|(_, r)| r.sockets.load(Relaxed) > 0)
            .map(|(i, r)| r.view(i))
            .collect();
        Some(
            json!({"at":self.at,"outgoing":self.outgoing,"retry":self.search.index > 0, "retryIndex":self.search.index,
            "retryLimit":self.search.limit, "preparingApp":self.search.preparing_app,
            "durationMs":self.elapsed.get(),"age":self.start.elapsed().as_secs(),"cooldownMs":self.cooldown_ms.get(),
            "hit":self.hit.get(),"path":self.path.get(),"rounds":rounds}),
        )
    }
}

struct Receiver {
    addresses: Arc<[SocketAddr]>,
    trace: Arc<Report>,
    round: usize,
    hit: mpsc::Sender<SocketAddr>,
}

// No work on the ordinary QUIC receive path except an atomic load. The
// map is bounded by the number of concurrent, authorized dialing jobs.
#[derive(Default)]
pub(crate) struct Watchers {
    enabled: AtomicBool,
    waiting: Mutex<HashMap<[u8; 20], Receiver>>,
}
impl std::fmt::Debug for Watchers {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Watchers")
    }
}
impl Watchers {
    pub(crate) fn active(&self) -> bool {
        self.enabled.load(Acquire)
    }
    pub(crate) fn receive(&self, src: SocketAddr, data: &[u8]) {
        if data.len() != 20 || !data.starts_with(&INDICATION) {
            return;
        }
        let table = self.waiting.lock().unwrap();
        let Some(rx) = table.get(data) else { return };
        if !rx.addresses.iter().any(|a| a.ip() == src.ip()) {
            return;
        }
        let known = rx.addresses.contains(&src);
        if !known && !crate::stun::refresh::public(src) {
            return;
        }
        let entry = &rx.trace.rounds[rx.round];
        entry.received.fetch_add(1, Relaxed);
        if !known {
            entry.changed.fetch_add(1, Relaxed);
        }
        // No unverified address is taken from a payload. A match is local
        // to this round and never changes the persistent candidate cache.
        let _ = rx.hit.try_send(src);
    }
    fn subscribe(&self, cookie: [u8; 20], receiver: Receiver) -> Option<Watch<'_>> {
        let mut table = self.waiting.lock().unwrap();
        if table.len() >= 8 || table.contains_key(&cookie) {
            return None;
        }
        table.insert(cookie, receiver);
        self.enabled.store(true, Release);
        Some(Watch {
            source: self,
            cookie,
        })
    }
}
struct Watch<'a> {
    source: &'a Watchers,
    cookie: [u8; 20],
}
impl Drop for Watch<'_> {
    fn drop(&mut self) {
        let mut table = self.source.waiting.lock().unwrap();
        table.remove(&self.cookie);
        self.source.enabled.store(!table.is_empty(), Release);
    }
}

// Negotiated with both devices through the authenticated control channel.
// It is never set on relay, TCP-only, fixed UDP or notification requests.
pub(crate) fn supported(node: &Engine, st: &crate::engine::State) -> bool {
    !matches!(node.opts.udp_port, Some(1..))
        && st.observer.as_ref().and_then(|o| o.controller()).is_some()
        && st.observed[0].is_some_and(crate::stun::refresh::public)
}

// A roster may arrive just before the first observation on resume. The
// deadline belongs to the control generation, never to a packet or retry.
pub(crate) fn pending(node: &Engine, st: &crate::engine::State) -> Option<Duration> {
    if matches!(node.opts.udp_port, Some(1..)) || st.observed[1].is_some() {
        return None;
    }
    st.observer.as_ref()?.pending()
}

pub(crate) struct Rounds {
    tx: mpsc::Sender<Signal>,
    rx: Mutex<Option<mpsc::Receiver<Signal>>>,
}
impl Rounds {
    pub(crate) fn new() -> Self {
        let (tx, rx) = mpsc::channel(4);
        Self {
            tx,
            rx: Mutex::new(Some(rx)),
        }
    }
    pub(crate) fn receive(&self, msg: Signal) {
        if msg.op == "checkWait" {
            if msg.round == Some(1)
                && matches!(msg.retry_after_ms, Some(1..=MAX_WAIT_MS))
                && msg.nonce.is_empty()
                && msg.nonces.is_empty()
                && msg.ports.is_empty()
                && msg.candidates.is_empty()
                && msg.tcp.is_empty()
                && msg.traversal.is_none()
            {
                let _ = self.tx.try_send(msg);
            }
            return;
        }
        if !matches!(msg.round, Some(1 | 2)) || !is_hex(&msg.nonce, 24) {
            return;
        }
        let limit = extra_limit(
            msg.round == Some(2)
                || matches!(
                    msg.traversal,
                    Some(3 | ROTATION | PACED_MIXED | PACED_SINGLE)
                )
                || msg.op == "checkPeers",
        );
        let valid = match msg.op.as_str() {
            "checkRound" => {
                let count = msg.nonces.len();
                let allowed = match msg.traversal {
                    None => count == LIMIT - 1 || count == limit,
                    Some(2) => msg.round == Some(1) && count == LIMIT - 1,
                    Some(EXPANDED) => {
                        CAN_EXPAND && count == MUTUAL_EXTRA && msg.nat_profile == "changed"
                    }
                    Some(HELPER_EXPANDED) => {
                        CAN_EXPAND && count == MUTUAL_EXTRA && msg.nat_profile.is_empty()
                    }
                    Some(plan) if count == WIDE - 1 && count == limit => match plan {
                        ROTATION => msg.nat_profile == "changed",
                        PACED_SINGLE => msg.nat_profile.is_empty(),
                        3 | PACED_MIXED => matches!(msg.nat_profile.as_str(), "same" | "changed"),
                        _ => false,
                    },
                    _ => false,
                };
                allowed
                    && msg.candidates.len() == 1
                    && msg.ports.is_empty()
                    && msg.tcp.is_empty()
                    && msg.nonces.iter().enumerate().all(|(i, key)| {
                        is_hex(key, 24) && key != &msg.nonce && !msg.nonces[..i].contains(key)
                    })
                    && matches!(msg.nat_profile.as_str(), "" | "same" | "changed")
            }
            "checkPeers" => {
                msg.nonces.is_empty()
                    && msg.candidates.len() <= msg.ports.len()
                    && (msg.ports.len() == LIMIT - 1
                        || msg.ports.len() == limit
                        || (CAN_EXPAND && msg.ports.len() == MUTUAL_EXTRA))
            }
            _ => false,
        };
        if valid {
            let _ = self.tx.try_send(msg);
        }
    }
}

// A sampled pattern is descriptive only. Neither this value nor a
// predicted port can ever become a destination.
fn pattern(local: &[u16], seen: &[u16]) -> &'static str {
    if local.len() != seen.len() || seen.len() < 4 || seen.iter().any(|&v| v < 1024) {
        return "insufficient";
    }
    if local == seen {
        return "preserved";
    }
    let stride = i32::from(seen[1]) - i32::from(seen[0]);
    if stride != 0
        && seen
            .windows(2)
            .all(|p| i32::from(p[1]) - i32::from(p[0]) == stride)
    {
        "sequential"
    } else {
        "irregular"
    }
}

type Pairings = [Option<(SocketAddr, u8)>; MAX_SLOTS];

// The controller may observe the sockets out of order. Match by rank
// in the two *observed* sets, dropping missing and duplicate samples.
fn pairs(local: &[u16], observed: &[u16], remote: &[SocketAddr]) -> Pairings {
    let mut pairs = [None; MAX_SLOTS];
    if !(local.len() == LIMIT - 1 || local.len() == WIDE - 1 || local.len() == MAX_SLOTS)
        || observed.len() != local.len()
    {
        return pairs;
    }
    let mut order: Vec<_> = observed
        .iter()
        .copied()
        .enumerate()
        .filter(|&(i, p)| p >= 1024 && local[i] >= 1024)
        .collect();
    order.sort_unstable_by_key(|&(_, p)| p);
    order.dedup_by_key(|x| x.1);
    let mut peers = remote.to_vec();
    peers.sort_unstable_by_key(SocketAddr::port);
    peers.dedup();
    for (rank, ((idx, _), addr)) in order.into_iter().zip(peers).enumerate() {
        pairs[idx] = Some((addr, rank as u8));
    }
    pairs
}

// A second matching changes only which of our existing sockets contacts
// which observed peer socket. The permutation and its inverse must use
// the same compacted ranks, even when one list is shorter than the other.
struct PairPlan {
    first: Pairings,
    cross: Option<[Option<(SocketAddr, u8)>; LIMIT - 1]>,
}
impl PairPlan {
    fn new(first: Pairings, outgoing: bool, diversify: bool) -> Self {
        let mut plan = Self { first, cross: None };
        let count = plan.first.iter().flatten().count();
        if !diversify || !(2..LIMIT).contains(&count) {
            return plan;
        }
        let mut by_rank = [None; LIMIT - 1];
        for &(addr, rank) in plan.first.iter().flatten() {
            by_rank[rank as usize] = Some(addr);
        }
        let mut cross = [None; LIMIT - 1];
        for (slot, &pair) in cross.iter_mut().zip(&plan.first) {
            if let Some((_, rank)) = pair {
                let other = (rank as usize + if outgoing { 1 } else { count - 1 }) % count;
                // Both ends use the caller's rank to schedule this pair.
                let tick_rank = if outgoing { rank } else { other as u8 };
                *slot = by_rank[other].map(|addr| (addr, tick_rank));
            }
        }
        plan.cross = Some(cross);
        plan
    }

    fn target(&self, idx: usize, cross: bool) -> Option<(SocketAddr, u8)> {
        if cross {
            self.cross.as_ref()?.get(idx).copied().flatten()
        } else {
            self.first[idx]
        }
    }

    fn scheduled(&self, idx: usize, wide: bool, tick: u8) -> Option<(SocketAddr, bool)> {
        // Alternate two-tick groups. Even a partial list that arrived
        // late can try both matchings without extra packets or timers.
        let cross = self.cross.is_some() && matches!(tick, 3 | 4 | 7 | 8);
        let (addr, rank) = self.target(idx, cross)?;
        pair_tick(wide, tick, rank).then_some((addr, cross))
    }
}

// Select from the current authenticated grant. Each plan has its own
// fixed packet budget. Older peers keep their original schedule.
// This type never constructs a network address or predicts a port.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Role {
    Stable,
    Variable,
    Mutual,
}
impl Role {
    fn select(changes: Option<bool>, other: &str) -> Option<Self> {
        match (changes, other) {
            (Some(false), "changed") => Some(Self::Stable),
            (Some(true), "same") => Some(Self::Variable),
            (Some(true), "changed") => Some(Self::Mutual),
            _ => None,
        }
    }
    // A single center may have no alternate observer. In that case only
    // schedule an order for already registered endpoints. Compare a
    // single unambiguous LAN listener to the witnessed public port. Never
    // substitute a reported LAN port for the witnessed destination.
    fn preservation(
        local_port: u16,
        observed: SocketAddr,
        peer: SocketAddr,
        candidates: &[SocketAddr],
    ) -> Option<Self> {
        if local_port < 1024
            || !crate::stun::refresh::public(observed)
            || !crate::stun::refresh::public(peer)
            || !candidates.contains(&peer)
        {
            return None;
        }
        let mut hints = candidates.iter().filter_map(|c| match c {
            SocketAddr::V4(a) if a.ip().is_private() && c.port() >= 1024 => Some(c.port()),
            _ => None,
        });
        let lan = hints.next()?;
        if hints.any(|port| port != lan) {
            return None;
        }
        match (local_port == observed.port(), lan == peer.port()) {
            (true, false) => Some(Self::Stable),
            (false, true) => Some(Self::Variable),
            (false, false) => Some(Self::Mutual),
            _ => None,
        }
    }

    fn name(self, wide: bool) -> &'static str {
        match (wide, self) {
            (_, Self::Mutual) => "mutual",
            (false, _) => "matrix",
            (true, Self::Stable) => "anchors",
            (true, Self::Variable) => "fanout",
        }
    }
    // Work on ranks in the authenticated, compacted observation sets.
    // The stable end should create its filter entry before the
    // variable side sends. Offset the latter by one tick without
    // comparing system clocks. No probe uses an unmeasured target.
    fn tick(self, local: usize, remote: usize, anchors: usize) -> Option<u8> {
        if anchors == WIDE - 1 || anchors == MUTUAL_EXTRA {
            // A cyclic permutation spreads the load evenly across the
            // two freshly compacted lists. A stable end opens its filters
            // before the changing end uses the corresponding destination.
            return Some(
                1 + match self {
                    Self::Mutual => (local + remote) % anchors,
                    Self::Stable => local,
                    Self::Variable => remote + 2,
                } as u8,
            );
        }
        if self == Self::Mutual {
            // Keep the same few verified receive addresses available
            // across grants, giving older bindings time to answer too.
            return (anchors == 0 || remote < anchors).then_some(1 + ((local + remote) % 4) as u8);
        }
        // Each stable socket opens all measured return filters together.
        // The mobile source can correspond to ANY observation in this
        // batch, not necessarily the observation for its own local socket.
        let anchor = if self == Self::Stable { local } else { remote };
        (anchors == 0 || anchor < anchors)
            .then_some(1 + anchor as u8 + u8::from(self == Self::Variable))
    }

    fn primary(self, anchors: usize, tick: u8, paired_tick: u8, rank: Option<u8>) -> bool {
        if anchors > 0 {
            match self {
                Self::Stable => paired_tick == 1 && rank.is_some_and(|r| (r as usize) < anchors),
                Self::Variable => tick == 2,
                Self::Mutual => tick == 1,
            }
        } else {
            matches!(tick, 1 | 3 | 5)
        }
    }

    // Invert the mutual permutation rather than visiting the whole
    // address list on every timer wakeup. A partial registration leaves
    // empty ticks. It must not make another destination run twice.
    fn targets(
        self,
        ordered: &[SocketAddr],
        rank: usize,
        anchors: usize,
        tick: u8,
    ) -> impl Iterator<Item = SocketAddr> + '_ {
        let cyclic = self == Self::Mutual && (anchors == WIDE - 1 || anchors == MUTUAL_EXTRA);
        let entries = if cyclic {
            if (1..=anchors as u8).contains(&tick) {
                let i = (usize::from(tick) - 1 + anchors - rank) % anchors;
                ordered.get(i..=i).unwrap_or_default()
            } else {
                &[]
            }
        } else {
            ordered
        };
        entries.iter().enumerate().filter_map(move |(j, &addr)| {
            (cyclic || self.tick(rank, j, anchors) == Some(tick)).then_some(addr)
        })
    }
}

struct CheckPlan {
    normal: PairPlan,
    ordered: Vec<SocketAddr>,
}
impl CheckPlan {
    fn new(first: Pairings, outgoing: bool, cross: bool, role: Option<Role>) -> Self {
        let ordered = if role.is_some() {
            let mut entries: Vec<_> = first.iter().flatten().copied().collect();
            entries.sort_unstable_by_key(|&(_, rank)| rank);
            entries.into_iter().map(|(addr, _)| addr).collect()
        } else {
            Vec::new()
        };
        Self {
            normal: PairPlan::new(first, outgoing, cross && role.is_none()),
            ordered,
        }
    }
}

fn temporary_client(main: &Interface, sender: std::net::UdpSocket) -> Option<Interface> {
    let port = sender.local_addr().ok()?.port();
    Interface::data_window(&socket2::SockRef::from(&sender));
    let io = super::EndpointIo::new(&sender).ok()?;
    Some(Interface {
        endpoint: io.endpoint,
        probe: io.probe,
        portable: io.portable,
        clients: std::sync::RwLock::new(main.clients.read().unwrap().clone()),
        sender,
        port,
        ipv6: false,
    })
}

struct CrossCheck {
    send: [u8; 20],
    expected: [u8; 20],
}

// Accept a nomination only on the exact socket/address that exchanged
// the checks. The TLS identity and the encrypted probe are mandatory.
async fn accept_pair(
    node: &Engine,
    sender: std::net::UdpSocket,
    src: SocketAddr,
    peer: &str,
    live: &(dyn Fn() -> bool + Sync),
) -> Option<Connection> {
    let identity = node.identity.get()?;
    Interface::data_window(&socket2::SockRef::from(&sender));
    let server = Interface::from_socket(
        &identity,
        false,
        super::Reserved {
            socket: sender,
            io: None,
        },
        node.opts.congestion,
    )
    .ok()?;
    let incoming = server.endpoint.accept().await?;
    if incoming.remote_address() != src || !live() {
        incoming.ignore();
        return None;
    }
    let conn = incoming.await.ok()?;
    if super::peer_id(&conn).ok().as_deref() != Some(peer)
        || conn.remote_address() != src
        || !live()
        || conn
            .handshake_data()
            .and_then(|h| h.downcast::<quinn::crypto::rustls::HandshakeData>().ok())
            .is_none_or(|h| {
                crate::identity::PeerProtocol::negotiated(h.protocol.as_deref(), false).is_err()
            })
    {
        conn.close(1u32.into(), b"denied");
        return None;
    }
    // Several pairs may finish TLS together and in different
    // orders at the two ends. Wait for the caller's encrypted
    // path probe before retiring the other listening sockets.
    let (mut tx, mut rx) = conn.accept_bi().await.ok()?;
    let mut probe = [0u8; 4];
    rx.read_exact(&mut probe).await.ok()?;
    if &probe != b"AWAQ" || !live() {
        return None;
    }
    tx.write_all(b"AWAK").await.ok()?;
    tx.finish().ok()?;
    Some(conn)
}

enum Spoke {
    Ready(Connection),
    Nominate(Connection),
}

// One primary and seven short-lived IPv4 sockets on the first round.
// On a second miss, peers that both negotiated the larger pool can
// try more *actual* mappings at a lower rate per socket.
fn primary_tick(wide: bool, tick: u8) -> bool {
    if wide {
        matches!(tick, 1 | 4)
    } else {
        matches!(tick, 1 | 2 | 4 | 7)
    }
}

fn pair_tick(wide: bool, tick: u8, rank: u8) -> bool {
    if wide {
        // Stagger handshakes across three groups. Even the last group
        // has time for two tries before the socket handoff deadline.
        let start = 1 + rank % 3;
        tick == start || tick == start + 3
    } else {
        let start = 1 + rank % 2;
        tick >= start && tick <= start + 6 && (tick - start).is_multiple_of(2)
    }
}

// A helper has no authority to create a data session. It may schedule
// the same checks as a center, with its own local liveness predicate.
struct CheckRun<'a> {
    node: &'a Arc<Engine>,
    trace: &'a Arc<Report>,
    valid: &'a (dyn Fn() -> bool + Sync),
    main: &'a Interface,
    server: SocketAddr,
    single_observer: Option<Role>,
}
impl CheckRun<'_> {
    fn live(&self) -> bool {
        (self.valid)()
    }

    async fn execute(
        &self,
        index: usize,
        grant: Signal,
        used: &mut Vec<(bool, u16)>,
        inbox: &mut mpsc::Receiver<Signal>,
    ) -> Option<Connection> {
        let peer = grant.candidates[0];
        if !self.live() || !crate::stun::refresh::public(peer) {
            return None;
        }
        let info = &self.trace.rounds[index];
        if matches!(
            grant.traversal,
            Some(2 | 3 | ROTATION | PACED_MIXED | PACED_SINGLE | EXPANDED | HELPER_EXPANDED)
        ) {
            let _ = self.trace.first_grant.set(Instant::now());
        }
        let _ = info.peer_mapping.set(match grant.nat_profile.as_str() {
            "same" => "same",
            "changed" => "changed",
            _ => "unknown",
        });
        let mut local = vec![0; grant.nonces.len()];
        let paced = matches!(
            grant.traversal,
            Some(ROTATION | PACED_MIXED | PACED_SINGLE | EXPANDED | HELPER_EXPANDED)
        );
        let role = if grant.traversal == Some(PACED_SINGLE) {
            // Independently require a single observer and consistent local
            // hints. The grant supplies no measured mapping profile.
            Some(self.single_observer?)
        } else if matches!(grant.traversal, Some(ROTATION | EXPANDED | HELPER_EXPANDED)) {
            Some(Role::Mutual)
        } else if matches!(grant.traversal, Some(3 | PACED_MIXED)) {
            // The authenticated grant already required two fresh,
            // complementary profiles on the same observation round.
            match grant.nat_profile.as_str() {
                "same" => Some(Role::Variable),
                "changed" => Some(Role::Stable),
                _ => return None,
            }
        } else if grant.nat_profile.is_empty() {
            // A one-observer hint only changes order on the existing
            // pool. It cannot establish how the NAT maps a new peer.
            self.single_observer
        } else {
            let st = self.node.state();
            Role::select(
                st.observer.as_ref().and_then(|o| o.port_changes(&st)),
                &grant.nat_profile,
            )
        };
        let wide = local.len() > LIMIT - 1;
        let _ = info.strategy.set(match role {
            Some(Role::Mutual) if grant.traversal == Some(EXPANDED) => "expanded-rotation",
            Some(Role::Mutual) if grant.traversal == Some(HELPER_EXPANDED) => "helper-rotation",
            Some(Role::Mutual) if paced => "rotation",
            Some(Role::Stable) if paced => "paced-anchors",
            Some(Role::Variable) if paced => "paced-fanout",
            Some(r) => r.name(wide),
            None if grant.traversal == Some(2) => "reciprocal",
            None => "rank",
        });
        let mut held = (role == Some(Role::Mutual) && cfg!(target_pointer_width = "64"))
            .then(|| returns::Bindings::resume(self, peer, paced, grant.nonces.len()));
        let mut renewed = 0;
        let mut sockets = Vec::with_capacity(grant.nonces.len());
        for (idx, key) in grant.nonces.iter().enumerate() {
            let prior = held.as_mut().and_then(returns::Bindings::take);
            let (socket, contacts) = if let Some(existing) = prior {
                renewed = idx + 1;
                existing
            } else if let Ok(new) = Interface::check_socket() {
                (new, returns::Contacts::default())
            } else {
                continue;
            };
            let Ok(bound) = socket.local_addr() else {
                continue;
            };
            if bound.port() < 1024 || (idx >= renewed && used.contains(&(false, bound.port()))) {
                continue;
            }
            used.push((false, bound.port()));
            let mut binding = [0u8; 20];
            binding[..8].copy_from_slice(&[0, 1, 0, 0, 0x21, 0x12, 0xa4, 0x42]);
            if hex::decode_to_slice(key, &mut binding[8..]).is_err()
                || socket.send_to(&binding, self.server).is_err()
            {
                continue;
            }
            if let Ok(sock) = tokio::net::UdpSocket::from_std(socket) {
                local[idx] = bound.port();
                sockets.push((Some(idx), Some(sock), contacts));
            }
        }
        info.sockets.store(1 + sockets.len() as u32, Relaxed);
        info.candidates.store(1, Relaxed);
        let active = sockets.len();
        let preferred = held
            .as_mut()
            .map(|h| h.attach(&mut sockets))
            .unwrap_or_default();
        info.listening
            .store((sockets.len() - active) as u32, Relaxed);
        let mut additional = held
            .as_mut()
            .filter(|_| self.node.state().profile.personal.retry_limit() > 0)
            .map(returns::Bindings::local_checks)
            .unwrap_or_default();
        info.local_listening
            .store(additional.listening.len() as u32, Relaxed);
        let round = ExtraRound {
            paced,
            preferred,
            renewed,
            owner: self,
            index,
            main: self.main,
            remote: peer,
            local,
            packet: packet(&grant.nonce, self.trace.outgoing),
            expected: packet(&grant.nonce, !self.trace.outgoing),
            attempts: tokio::sync::Semaphore::new(2),
            pairs: OnceLock::new(),
            role,
            cross: (grant.traversal == Some(2)).then(|| {
                let label = format!("cross/{}", grant.nonce);
                CrossCheck {
                    send: packet(&label, self.trace.outgoing),
                    expected: packet(&label, !self.trace.outgoing),
                }
            }),
            pair_check: packet(&format!("pair/{}", grant.nonce), self.trace.outgoing),
            pair_expected: packet(&format!("pair/{}", grant.nonce), !self.trace.outgoing),
        };
        if let Ok(Some(conn)) = tokio::time::timeout(
            Duration::from_millis(1380),
            round.run(&mut sockets, &mut additional, used, inbox, &grant.nonce),
        )
        .await
            && self.live()
        {
            let _ = self
                .trace
                .hit
                .set(if index == 1 { "round1" } else { "round2" });
            return Some(conn);
        }
        if let Some(held) = held {
            held.save(&round, sockets, additional);
        }
        None
    }
}

struct ExtraRound<'a, 'b> {
    owner: &'a CheckRun<'b>,
    paced: bool,
    preferred: Vec<u16>,
    renewed: usize,
    index: usize,
    main: &'a Interface,
    remote: SocketAddr,
    local: Vec<u16>,
    packet: [u8; 20],
    expected: [u8; 20],
    attempts: tokio::sync::Semaphore,
    pairs: OnceLock<CheckPlan>,
    role: Option<Role>,
    cross: Option<CrossCheck>,
    pair_check: [u8; 20],
    pair_expected: [u8; 20],
}
impl ExtraRound<'_, '_> {
    fn anchors(&self) -> usize {
        if self.role.is_none() || self.local.len() < WIDE - 1 {
            0
        } else if self.paced {
            self.local.len()
        } else if self.role == Some(Role::Mutual) {
            if self.renewed == returns::ANCHORS {
                returns::ANCHORS
            } else {
                4
            }
        } else {
            self.index + 2
        }
    }
    fn stats(&self) -> &Round {
        &self.owner.trace.rounds[self.index]
    }

    async fn spoke(&self, entry: &mut returns::SocketSlot, local_only: bool) -> Option<Spoke> {
        let (id, slot, contacts) = entry;
        let idx = if local_only {
            id.map(|n| n % MUTUAL_EXTRA)
        } else {
            *id
        };
        let socket = slot.as_ref()?;
        let mut buf = [0; 64];
        let wide = self.local.len() > LIMIT - 1;
        let anchors = self.anchors();
        let mut timer = if anchors == MUTUAL_EXTRA {
            // Four groups of ten registered senders. Interleave any
            // additional local groups without enlarging a single burst.
            let offset = if local_only {
                1 + id.unwrap_or_default() / MUTUAL_EXTRA
            } else {
                0
            };
            let phase = (idx.unwrap_or_default() % 4 * 4 + offset) as u32;
            let step = if local_only {
                Duration::from_millis(26)
            } else {
                MUTUAL_STEP
            };
            tokio::time::interval_at(tokio::time::Instant::now() + step * phase / 16, step)
        } else {
            tokio::time::interval(if self.paced { PACED_STEP } else { STEP })
        };
        timer.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
        let mut sent = 0;
        let mut paired_tick = 0;
        let mut reads = 0;
        let (src, paired) = loop {
            tokio::select! {
                _ = timer.tick(), if idx.is_some() && (!self.paced || paired_tick < anchors as u8 + 2) => {
                    let idx = idx?;
                    if (!self.paced && sent >= 9) || !self.owner.live() {
                        return None;
                    }
                    sent += 1;
                    let plan = self.pairs.get();
                    paired_tick += u8::from(plan.is_some());
                    let rank = plan.and_then(|p| p.normal.first[idx].map(|(_, r)| r));
                    if !local_only && self.role.map_or_else(|| primary_tick(wide, sent), |r| r.primary(anchors, sent, paired_tick, rank))
                        && socket.send_to(&self.packet, self.remote).await.is_ok() {
                        self.stats().sent.fetch_add(1, Relaxed);
                    }
                    // Start the pairing clock only once the controller
                    // has delivered the authenticated peer's observations.
                    if let Some(plan) = plan {
                        if let Some(role) = self.role {
                            // Six already-confirmed listeners can leave their
                            // pair sends to the seventeen new sockets. Handshake
                            // and return traffic still use the original binding.
                            if !(role == Role::Mutual && anchors == returns::ANCHORS && idx < self.renewed)
                                && let Some((_, rank)) = plan.normal.first[idx] {
                                for addr in role.targets(&plan.ordered, rank as usize, anchors, paired_tick) {
                                    if socket.send_to(&self.pair_check, addr).await.is_ok()
                                    {
                                        if self.paced && role == Role::Mutual {
                                            contacts.record(addr.port(), anchors);
                                        }
                                        if local_only {
                                            self.stats().local_sent.fetch_add(1, Relaxed);
                                        } else {
                                            self.stats().pair_sent.fetch_add(1, Relaxed);
                                        }
                                        self.stats().sent.fetch_add(1, Relaxed);
                                    }
                                }
                            }
                        } else if let Some((target, cross)) = plan.normal.scheduled(idx, wide, paired_tick) {
                            let payload = if cross { &self.cross.as_ref()?.send } else { &self.pair_check };
                            if socket.send_to(payload, target).await.is_err() {
                                continue;
                            }
                            if cross {
                                self.stats().cross_sent.fetch_add(1, Relaxed);
                            }
                            self.stats().pair_sent.fetch_add(1, Relaxed);
                            self.stats().sent.fetch_add(1, Relaxed);
                        }
                    }
                }
                answer = socket.recv_from(&mut buf) => {
                    let (n, src) = answer.ok()?;
                    reads += 1;
                    if reads > 32 {
                        return None;
                    }
                    if src.ip() != self.remote.ip() || !crate::stun::refresh::public(src) {
                        continue;
                    }
                    let cross = self.cross.as_ref().filter(|c| buf[..n] == c.expected);
                    let paired = cross.is_some() || buf[..n] == self.pair_expected;
                    // A local-only binding was never published. Only the
                    // exact peer tuple it already sent to may answer with a
                    // fresh nonce, even when that binding is now retired.
                    if local_only && !(paired && contacts.saw(src.port())) {
                        continue;
                    }
                    if !paired && buf[..n] != self.expected {
                        continue;
                    }
                    // A retired binding cannot initiate. Reuse only a tuple
                    // proven by this grant, or one that this very socket sent
                    // to under the same scope, with a fresh pair challenge.
                    if (idx.is_none() || (self.paced && self.role == Some(Role::Mutual)))
                        && src != self.remote
                        && !(self.paced && paired && contacts.saw(src.port()))
                        && !self.pairs.get().is_some_and(|plan| plan.ordered.contains(&src)) {
                        continue;
                    }
                    if !self.owner.live() {
                        return None;
                    }
                    self.stats().received.fetch_add(1, Relaxed);
                    self.stats().auxiliary.fetch_add(1, Relaxed);
                    let expected = if paired {
                        self.stats().paired.fetch_add(1, Relaxed);
                        if cross.is_some() {
                            self.stats().cross_received.fetch_add(1, Relaxed);
                        }
                        self.pairs.get().and_then(|a| {
                            if self.role.is_some() && a.ordered.contains(&src) { Some(src) }
                            else { a.normal.target(idx?, cross.is_some()).map(|v| v.0) }
                        })
                    } else {
                        Some(self.remote)
                    };
                    if Some(src) != expected {
                        self.stats().changed.fetch_add(1, Relaxed);
                    }
                    let reply = cross.map_or(&self.pair_check, |c| &c.send);
                    if paired && socket.send_to(reply, src).await.is_ok() {
                        self.stats().sent.fetch_add(1, Relaxed);
                    }
                    break (src, paired);
                }
            }
        };
        // Consume the only reader. The socket stays bound throughout
        // the handoff, including its interface choice and NAT state.
        let sender = slot.take()?.into_std().ok()?;
        if paired && !self.owner.trace.outgoing {
            return accept_pair(
                self.owner.node,
                sender,
                src,
                &self.owner.trace.peer,
                &|| self.owner.live(),
            )
            .await
            .map(Spoke::Ready);
        }
        let _permit = self.attempts.try_acquire().ok()?;
        let client = temporary_client(self.main, sender)?;
        let conn = client
            .connect(src, &self.owner.trace.peer, false)
            .await
            .ok()?;
        Some(if paired {
            Spoke::Nominate(conn)
        } else {
            Spoke::Ready(conn)
        })
    }

    async fn run(
        &self,
        sockets: &mut [returns::SocketSlot],
        additional: &mut returns::LocalChecks,
        reserved: &[(bool, u16)],
        rx: &mut mpsc::Receiver<Signal>,
        nonce: &str,
    ) -> Option<Connection> {
        use futures_util::{StreamExt, stream::FuturesUnordered};
        let started = Instant::now();
        let mut trials: FuturesUnordered<_> = sockets
            .iter_mut()
            .map(|s| self.spoke(s, false))
            .chain(additional.listening.iter_mut().map(|s| self.spoke(s, true)))
            .collect();
        let mut fresh = Some(additional.fresh.as_mut_slice());
        let count = self.local.len();
        let wide = count > LIMIT - 1;
        let (hit_tx, mut hits) = mpsc::channel(count);
        let _watch = self.main.probe.watchers.subscribe(
            self.expected,
            Receiver {
                addresses: Arc::from([self.remote]),
                trace: self.owner.trace.clone(),
                round: self.index,
                hit: hit_tx,
            },
        )?;
        let mut measured = Vec::new();
        let mut got_list = false;
        let mut pulses = tokio::time::interval(if wide { STEP * 3 } else { STEP });
        pulses.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
        let mut remaining = if wide { 2 } else { 4 };
        if self.role.is_some() {
            remaining /= 2;
        }
        let mut answered = Vec::with_capacity(count);
        loop {
            tokio::select! {
                Some(result) = trials.next(), if !trials.is_empty() => {
                    match result {
                        Some(Spoke::Ready(conn)) => return Some(conn),
                        Some(Spoke::Nominate(conn)) => {
                            // Probe just the chosen pair. Never issue a catalog
                            // or application request on competing connections.
                            if self.owner.live() && super::probe(conn.clone()).await.is_ok() {
                                return Some(conn);
                            }
                        }
                        None => {}
                    }
                }
                Some(msg) = rx.recv(), if !got_list => {
                    if msg.op != "checkPeers" || msg.round != Some(self.index as u8) || msg.nonce != nonce
                        || msg.ports.len() != count || msg.candidates.len() > count {
                        continue;
                    }
                    got_list = true;
                    let _ = self.stats().peers_ms.set(started.elapsed().as_millis() as u64);
                    let _ = self.stats().pattern.set(pattern(&self.local, &msg.ports));
                    for addr in msg.candidates {
                        if self.remote.ip() == addr.ip() && self.remote != addr
                            && crate::stun::refresh::public(addr)
                            && !measured.contains(&addr) && measured.len() < count
                        {
                            measured.push(addr);
                        }
                    }
                    let mut plan = CheckPlan::new(
                        pairs(&self.local, &msg.ports, &measured),
                        self.owner.trace.outgoing,
                        self.cross.is_some(),
                        self.role,
                    );
                    if !self.preferred.is_empty() {
                        plan.ordered.sort_by_key(|a| !self.preferred.contains(&a.port()));
                    }
                    // Do not add work for incomplete samples or quiet
                    // paths. Destination addresses come exclusively from
                    // this grant. A local-only socket never registers,
                    // never becomes an anchor and is never reused to send.
                    let complete = self.paced && self.role == Some(Role::Mutual)
                        && count == MUTUAL_EXTRA && plan.ordered.len() == MUTUAL_EXTRA
                        && plan.normal.first.iter().all(Option::is_some)
                        && matches!(self.stats().pattern.get().copied(), Some("irregular" | "sequential"));
                    let _ = self.pairs.set(plan);
                    if complete && let Some(batch) = fresh.take() && !batch.is_empty()
                        && started.elapsed() < Duration::from_millis(240)
                        && self.owner.live() && let Some(direct) = self.owner.node.direct.get() {
                        let granted = direct.returns.reserve_local(Instant::now(), batch.len());
                        let batch = &mut batch[..granted];
                        returns::LocalChecks::bind(batch, reserved);
                        for slot in batch {
                            if slot.1.is_some() {
                                self.stats().local_sockets.fetch_add(1, Relaxed);
                                trials.push(self.spoke(slot, true));
                            }
                        }
                    }
                    self.stats().candidates.store(1 + measured.len() as u32, Relaxed);
                    if wide && self.role == Some(Role::Variable) {
                        pulses.reset_after(STEP*2);
                    } else {
                        pulses.reset_immediately();
                    }
                }
                Some(src) = hits.recv(), if answered.len() < count => {
                    // Even a known port can be the actual source of a peer's
                    // temporary socket. Respond once per matched source,
                    // bounded by the number of issued tickets.
                    if !answered.contains(&src) && self.owner.live()
                        && self.main.sender.send_to(&self.packet, src).is_ok()
                    {
                        answered.push(src);
                        self.stats().sent.fetch_add(1, Relaxed);
                    }
                }
                _ = pulses.tick(), if remaining > 0 => {
                    if !self.owner.live() {
                        return None;
                    }
                    if !got_list {
                        continue;
                    }
                    remaining -= 1;
                    let targets = if wide && matches!(self.role, Some(Role::Variable | Role::Mutual)) {
                        let ordered = &self.pairs.get()?.ordered;
                        &ordered[..ordered.len().min(self.anchors())]
                    } else { &measured[..] };
                    for addr in targets {
                        if self.main.sender.send_to(&self.packet, addr).is_ok() {
                            self.stats().sent.fetch_add(1, Relaxed);
                        }
                    }
                }
                else => return None,
            }
        }
    }
}

pub(super) struct TraversalSession<'a> {
    node: &'a Arc<Engine>,
    direct: &'a Direct,
    s: &'a Session,
    hosts: [Option<IpAddr>; 2],
    addresses: Arc<[SocketAddr]>,
    packet: [u8; 20],
    expected: [u8; 20],
    trace: Arc<Report>,
    _permit: SemaphorePermit<'a>,
}
impl<'a> TraversalSession<'a> {
    pub(super) fn new(
        direct: &'a Direct,
        node: &'a Arc<Engine>,
        s: &'a Session,
        addresses: &[SocketAddr],
        hosts: [Option<IpAddr>; 2],
        search: crate::catalog::Search,
    ) -> Option<Self> {
        let valid: Vec<_> = addresses
            .iter()
            .copied()
            .take(LIMIT)
            .filter(|&a| direct.outbound(a, hosts).is_some())
            .collect();
        if (valid.is_empty() && !(s.is_offline() && node.state().helper.checks))
            || !s.awaiting_direct()
            || !s.valid()
            || !s.usable_path(&node.state())
        {
            return None;
        }
        let Ok(permit) = direct.pulses.try_acquire() else {
            direct.punch(&valid, hosts);
            return None;
        };
        if s.is_notice() {
            direct.punch(&valid, hosts);
            return None;
        }
        let trace = Report::start(&s.peer, s.outgoing, s.generation, search);
        trace.rounds[0]
            .candidates
            .store(valid.len() as u32, Relaxed);
        trace.rounds[0].sockets.store(
            direct
                .interfaces
                .iter()
                .filter(|i| valid.iter().any(|a| a.is_ipv6() == i.ipv6))
                .count() as u32,
            Relaxed,
        );
        *s.traversal.lock().unwrap() = Some(trace.clone());
        node.state().last_traversal = Some(trace.clone());
        Some(Self {
            node,
            direct,
            s,
            hosts,
            addresses: valid.into(),
            packet: packet(&s.sid, s.outgoing),
            expected: packet(&s.sid, !s.outgoing),
            trace,
            _permit: permit,
        })
    }
    fn live(&self) -> bool {
        self.trace.network == connectivity::generation()
            && !self.node.shutdown.is_cancelled()
            && self.s.awaiting_direct()
            && self.s.valid()
            && self.s.usable_path(&self.node.state())
    }
    fn send(&self, i: &Interface, addr: SocketAddr, round: usize) {
        if i.sender.send_to(&self.packet, addr).is_ok() {
            self.trace.rounds[round].sent.fetch_add(1, Relaxed);
        }
    }
    fn watch<'b>(
        &self,
        i: &'b Interface,
        addrs: Arc<[SocketAddr]>,
        round: usize,
        tx: mpsc::Sender<SocketAddr>,
    ) -> Option<Watch<'b>> {
        i.probe.watchers.subscribe(
            self.expected,
            Receiver {
                addresses: addrs,
                trace: self.trace.clone(),
                round,
                hit: tx,
            },
        )
    }
    async fn primary(&self) -> Connection {
        let (tx, mut rx) = mpsc::channel(4);
        let _guards: Vec<_> = self
            .direct
            .interfaces
            .iter()
            .filter_map(|i| self.watch(i, self.addresses.clone(), 0, tx.clone()))
            .collect();
        let pulses = async {
            for step in 0..=STEPS {
                if step != 0 {
                    sleep(STEP).await;
                }
                if !self.live() {
                    break;
                }
                for &addr in self.addresses.iter() {
                    // Repeat only the public IPv4 path. Avoid repeated
                    // checks of LAN, overlay and IPv6 addresses.
                    if step != 0 && !crate::stun::refresh::public(addr) {
                        continue;
                    }
                    if let Some(i) = self.direct.outbound(addr, self.hosts) {
                        self.send(i, addr, 0);
                    }
                }
            }
            std::future::pending::<()>().await
        };
        let learned = async {
            while let Some(src) = rx.recv().await {
                if self.addresses.contains(&src) {
                    continue;
                }
                if self.live()
                    && let Some(i) = self.direct.outbound(src, self.hosts)
                    && let Ok(conn) = i.connect(src, &self.s.peer, false).await
                {
                    let _ = self.trace.hit.set("peerReflexive");
                    return conn;
                }
                break;
            }
            std::future::pending().await
        };
        tokio::select! {_=pulses=>unreachable!(),conn=learned=>conn}
    }
    // Only the first request can be deferred, once. No extra sockets
    // are allocated until the broker actually grants a round.
    async fn grant(
        &self,
        inbox: &mut mpsc::Receiver<Signal>,
        index: u8,
    ) -> Option<(SocketAddr, Signal)> {
        let mut timeout = Duration::from_secs(1);
        if !self.s.outgoing && index == 1 {
            // The peer first checks its cached transport and then gives
            // the primary socket a head start. Neither consumes a retry.
            timeout += super::MAX_PREFLIGHT;
        }
        loop {
            if !self.live() {
                return None;
            }
            let server = {
                let st = self.node.state();
                if !supported(self.node, &st) {
                    return None;
                }
                let target = st.observer.as_ref()?.controller()?;
                if self.s.outgoing {
                    st.signal(
                        self.s.generation,
                        Signal {
                            round: Some(index),
                            ..Signal::new("traverse", &self.s.sid)
                        },
                    )
                    .ok()?;
                }
                target
            };
            let next = async {
                while let Some(msg) = inbox.recv().await {
                    if matches!(msg.op.as_str(), "checkRound" | "checkWait")
                        && msg.round == Some(index)
                    {
                        return Some(msg);
                    }
                }
                None
            };
            let grant = tokio::time::timeout(timeout, next).await.ok()??;
            if grant.op == "checkRound" {
                return Some((server, grant));
            }
            let delay = grant.retry_after_ms?;
            self.trace.cooldown_ms.set(delay).ok()?;
            let grace = Duration::from_millis(delay.into()) + WAIT_MARGIN;
            if self.s.outgoing {
                sleep(grace).await;
            } else {
                // Only the caller may resubmit. Stay ready for the
                // resulting grant without restarting the whole session.
                timeout += grace;
            }
        }
    }

    pub(super) async fn deadline(this: &Option<Self>, budget: Duration) {
        sleep(budget).await;
        if let Some(ms) = this.as_ref().and_then(|t| t.trace.cooldown_ms.get()) {
            sleep(Duration::from_millis((*ms).into()) + WAIT_MARGIN).await;
        }
    }

    // A signed file or an earlier verified path may still name a
    // reachable peer after the original local mapping stops working.
    // Race one new local binding to that exact address. Never send
    // application bytes on a competing path.
    async fn rebind(&self) -> Option<Connection> {
        if !self.s.is_offline() || !self.s.outgoing || matches!(self.node.opts.udp_port, Some(1..))
        {
            return None;
        }
        let remote = self
            .addresses
            .iter()
            .copied()
            .find(|&a| crate::stun::refresh::public(a))?;
        sleep(HEAD_START).await;
        if !self.live() {
            return None;
        }
        {
            let st = self.node.state();
            if st.profile.personal.paired(&self.s.peer).is_none()
                || !st.profile.personal.transport.quic()
                || st.helper.checks
                || !st.hints_for(&self.s.peer).udp.contains(&remote)
            {
                return None;
            }
        }
        let _slot = self.direct.connections.try_acquire().ok()?;
        let main = self.direct.outbound(remote, self.hosts)?;
        let socket = Interface::socket(false, 0).ok()?;
        let port = socket.local_addr().ok()?.port();
        if port < 1024 || Direct::reserved(self.node).contains(&(false, port)) {
            return None;
        }
        let client = temporary_client(main, socket)?;
        let info = &self.trace.rounds[0];
        info.sockets.fetch_add(1, Relaxed);
        let _ = info.strategy.set("rebind");
        let conn = client.connect(remote, &self.s.peer, false).await.ok()?;
        if !self.live() {
            return None;
        }
        let _ = self.trace.hit.set("rebind");
        Some(conn)
    }

    async fn coordinated(&self) -> Option<Connection> {
        if self.s.protocol != Protocol::Catalog || self.s.is_notice() || self.s.is_offline() {
            return None;
        }
        let mut inbox = self.s.rounds.get()?.rx.lock().unwrap().take()?;
        let main = self.direct.get(IpAddr::from([0u8; 4]))?;
        // The main connection has a head start and the control socket
        // never waits for DNS, a UDP reply or a peer.
        let mut slot = None;
        if self.s.outgoing {
            sleep(HEAD_START).await;
            slot = Some(self.direct.pools.try_acquire().ok()?);
        }
        let mut used = Direct::reserved(self.node);
        for index in 1..=2usize {
            let (server, grant) = self.grant(&mut inbox, index as u8).await?;
            // An incoming request may reuse its existing connection and
            // never ask for a pool. Reserve only for an actual grant.
            if slot.is_none() {
                slot = Some(self.direct.pools.try_acquire().ok()?);
            }
            let peer = grant.candidates[0];
            if !self.live()
                || !crate::stun::refresh::public(peer)
                || !self.addresses.iter().any(|a| a.ip() == peer.ip())
                || self.direct.outbound(peer, self.hosts).is_none()
            {
                return None;
            }
            if grant.traversal == Some(HELPER_EXPANDED) {
                return None;
            }
            if grant.traversal == Some(EXPANDED) {
                let changed = {
                    let st = self.node.state();
                    st.observer
                        .as_ref()
                        .filter(|o| o.controller() == Some(server))
                        .and_then(|o| o.port_changes(&st))
                };
                if changed != Some(true)
                    || !expanded_supported()
                    || !self.direct.returns.allow_expanded(Instant::now())
                {
                    return None;
                }
            }
            let run = CheckRun {
                node: self.node,
                trace: &self.trace,
                valid: &|| self.live(),
                main,
                server,
                single_observer: {
                    let st = self.node.state();
                    st.observer
                        .as_ref()
                        .filter(|o| o.allows_single() && o.controller() == Some(server))
                        .and(st.observed[0])
                        .and_then(|addr| Role::preservation(main.port, addr, peer, &self.addresses))
                },
            };
            if let Some(conn) = run.execute(index, grant, &mut used, &mut inbox).await {
                return Some(conn);
            }
        }
        None
    }

    pub(super) async fn race(this: &Option<Self>) -> Connection {
        let Some(this) = this else {
            return std::future::pending().await;
        };
        tokio::select! {
            conn=this.primary()=>conn,
            Some(conn)=this.coordinated()=>conn,
            Some(conn)=this.rebind()=>conn,
        }
    }
    pub(super) fn won(&self, reversed: bool) {
        let _ = self
            .trace
            .hit
            .set(if reversed { "reverse" } else { "candidate" });
    }
}
impl Drop for TraversalSession<'_> {
    fn drop(&mut self) {
        self.trace.finish();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn address(port: u16) -> SocketAddr {
        SocketAddr::from(([203, 0, 113, 17], port))
    }

    #[test]
    fn paced_checks_are_bounded_on_partial_and_full_lists() {
        for n in 1..WIDE {
            for role in [Role::Mutual, Role::Stable, Role::Variable] {
                let mut ticks = [0usize; WIDE + 2];
                let mut total = if role == Role::Variable { n } else { WIDE - 1 };
                for i in 0..WIDE - 1 {
                    for t in 1..=WIDE as u8 + 1 {
                        total +=
                            usize::from(role.primary(WIDE - 1, t, t, (i < n).then_some(i as u8)));
                    }
                    if i >= n {
                        continue;
                    }
                    let mut used = [false; WIDE + 2];
                    for j in 0..n {
                        let t = role.tick(i, j, WIDE - 1).unwrap() as usize;
                        assert!((1..=WIDE + 1).contains(&t));
                        if role == Role::Mutual {
                            assert!(!used[t]);
                            assert_eq!(role.tick(j, i, WIDE - 1), Some(t as u8));
                        } else if role == Role::Variable {
                            assert_eq!(Role::Stable.tick(j, i, WIDE - 1), Some(t as u8 - 2));
                        }
                        used[t] = true;
                        ticks[t] += 1;
                        total += 1;
                    }
                }
                assert!(ticks.iter().all(|&n| n < WIDE));
                assert!(total < WIDE * WIDE);
            }
        }
    }

    #[test]
    fn mutual_schedule_visits_only_current_registrations_once() {
        for width in [WIDE - 1, MUTUAL_EXTRA] {
            for n in 1..=width {
                let targets: Vec<_> = (0..n).map(|i| address(5000 + i as u16)).collect();
                for i in 0..n {
                    let mut seen = vec![0; n];
                    for t in 0..=width as u8 + 2 {
                        let mut selected = Role::Mutual.targets(&targets, i, width, t);
                        if let Some(addr) = selected.next() {
                            let j = targets.iter().position(|v| *v == addr).unwrap();
                            assert_eq!(Role::Mutual.tick(j, i, width), Some(t));
                            seen[j] += 1;
                            assert!(selected.next().is_none());
                        }
                    }
                    assert!(seen.iter().all(|v| *v == 1));
                }
            }
        }
    }

    #[test]
    fn paced_rounds_require_a_matching_profile_and_exact_size() {
        let rounds = Rounds::new();
        let mut rx = rounds.rx.lock().unwrap().take().unwrap();
        for (version, step, profile, count, expected) in [
            (EXPANDED, 1, "changed", 40, CAN_EXPAND),
            (HELPER_EXPANDED, 2, "", 40, CAN_EXPAND),
            (HELPER_EXPANDED, 2, "changed", 40, false),
            (HELPER_EXPANDED, 1, "", 23, false),
            (EXPANDED, 2, "changed", 40, CAN_EXPAND),
            (EXPANDED, 1, "same", 40, false),
            (EXPANDED, 2, "", 40, false),
            (EXPANDED, 2, "changed", 23, false),
            (EXPANDED, 1, "changed", 41, false),
            (ROTATION, 1, "changed", 40, false),
            (PACED_SINGLE, 1, "", 40, false),
            (ROTATION, 1, "same", 23, false),
            (ROTATION, 1, "", 23, false),
            (ROTATION, 2, "changed", 7, false),
            (ROTATION, 2, "changed", 24, false),
            (PACED_MIXED, 1, "same", 23, true),
            (PACED_MIXED, 2, "same", 7, false),
            (PACED_MIXED, 2, "unknown", 23, false),
            (PACED_SINGLE, 1, "changed", 23, false),
            (PACED_SINGLE, 2, "same", 23, false),
            (PACED_SINGLE, 1, "", 7, false),
            (PACED_SINGLE, 1, "", 23, true),
            (PACED_SINGLE, 2, "", 23, true),
            (ROTATION, 1, "changed", 23, true),
            (ROTATION, 2, "changed", 23, true),
            (PACED_MIXED, 2, "same", 23, true),
            (PACED_MIXED, 2, "changed", 23, true),
        ] {
            rounds.receive(Signal {
                round: Some(step),
                traversal: Some(version),
                nat_profile: profile.into(),
                nonce: "f".repeat(24),
                nonces: (0..count).map(|i| format!("{i:024x}")).collect(),
                candidates: vec![address(5201)],
                ..Signal::new("checkRound", "")
            });
            assert_eq!(
                rx.try_recv().is_ok(),
                expected && cfg!(target_pointer_width = "64")
            );
        }
    }

    #[test]
    fn two_variable_legs_keep_current_anchors_in_the_existing_budget() {
        let role = Role::select(Some(true), "changed").unwrap();
        assert_eq!(role, Role::Mutual);
        for (n, anchors, cap) in [(7, 0, 84), (23, 4, 138), (23, returns::ANCHORS, 138)] {
            for len in 1..=n {
                let mut cost = if anchors == 0 { n * 2 } else { anchors };
                for local in 0..n {
                    for tick in 1..=9 {
                        cost += usize::from(role.primary(anchors, tick, tick, Some(local as u8)));
                    }
                    if local >= len || (anchors == returns::ANCHORS && local < anchors) {
                        continue;
                    }
                    let mut edges = 0;
                    for remote in 0..len {
                        let sent = role.tick(local, remote, anchors);
                        assert_eq!(sent.is_some(), anchors == 0 || remote < anchors);
                        assert!(sent.is_none_or(|t| (1..=4).contains(&t)));
                        edges += usize::from(sent.is_some());
                    }
                    assert!((1..=if anchors == 0 { 7 } else { anchors }).contains(&edges));
                    cost += edges;
                }
                assert!(cost <= cap);
            }
        }
    }

    #[test]
    fn single_observer_uses_only_unambiguous_lan_hints() {
        let a = SocketAddr::from(([192, 0, 2, 7], 5100));
        let b = SocketAddr::from(([198, 51, 100, 8], 8100));
        let lan = SocketAddr::from(([10, 0, 0, 2], 8100));
        let alias = SocketAddr::from(([192, 168, 1, 4], 8101));
        assert_eq!(
            Role::preservation(5100, a, b, &[alias, b]),
            Some(Role::Stable)
        );
        assert_eq!(
            Role::preservation(5101, a, b, &[b, lan]),
            Some(Role::Variable)
        );
        assert_eq!(
            Role::preservation(5101, a, b, &[alias, b]),
            Some(Role::Mutual)
        );
        assert_eq!(Role::preservation(5100, a, b, &[lan, b]), None);
        assert_eq!(Role::preservation(5101, a, b, &[lan, alias, b]), None);
        assert_eq!(Role::preservation(5101, a, b, &[lan]), None);
        assert_eq!(Role::preservation(5101, a, b, &[b]), None);
    }

    #[test]
    fn adaptive_scheduling_is_reciprocal_on_incomplete_samples() {
        assert_eq!(Role::select(Some(false), "changed"), Some(Role::Stable));
        assert_eq!(Role::select(Some(true), "same"), Some(Role::Variable));
        for (own, peer) in [
            (None, "same"),
            (Some(false), ""),
            (Some(true), ""),
            (Some(false), "same"),
        ] {
            assert_eq!(Role::select(own, peer), None);
        }
        for (n, anchors, maximum) in [(7, 0, 84), (23, 3, 95), (23, 4, 119)] {
            let wide = anchors > 0;
            let mut per_side = [0; 2];
            for i in 0..n {
                for j in 0..n {
                    let first = Role::Stable.tick(i, j, anchors);
                    let second = Role::Variable.tick(j, i, anchors);
                    assert_eq!(second, first.map(|t| t + 1));
                    assert_eq!(first.is_some(), !wide || i < anchors);
                    assert!(second.is_none_or(|t| t <= 8));
                    per_side[0] += usize::from(first.is_some());
                    per_side[1] += usize::from(second.is_some());
                }
                for tick in 1..=9 {
                    for (index, role) in [Role::Stable, Role::Variable].iter().enumerate() {
                        per_side[index] +=
                            usize::from(role.primary(anchors, tick, tick, Some(i as u8)));
                    }
                }
            }
            // The main socket sends one compacted list (two if narrow).
            per_side[0] += if wide { n } else { 2 * n };
            per_side[1] += if wide { anchors } else { 2 * n };
            assert_eq!(per_side, [maximum; 2]);
        }
        let sockets = [3000, 3001, 3002, 3003, 3004, 3005, 3006];
        let a = [5001, 0, 5003, 5004, 0, 5006, 5007];
        let b = [0, 4013, 4014, 4012, 4010, 4011, 4015];
        let targets = |v: &[u16]| {
            v.iter()
                .copied()
                .filter(|&p| p != 0)
                .map(address)
                .collect::<Vec<_>>()
        };
        let left = CheckPlan::new(
            pairs(&sockets, &a, &targets(&b)),
            true,
            false,
            Some(Role::Stable),
        );
        let right = CheckPlan::new(
            pairs(&sockets, &b, &targets(&a)),
            false,
            false,
            Some(Role::Variable),
        );
        assert_eq!(left.ordered, (4010..4015).map(address).collect::<Vec<_>>());
        assert_eq!(right.ordered, targets(&a));
        assert!(left.normal.first[1].is_none() && left.normal.first[4].is_none());
    }

    #[test]
    fn adaptive_grants_require_a_distinct_bounded_pool_and_a_valid_profile() {
        let rounds = Rounds::new();
        let mut rx = rounds.rx.lock().unwrap().take().unwrap();
        let grant = || Signal {
            round: Some(1),
            traversal: Some(3),
            nat_profile: "same".into(),
            nonce: "d".repeat(24),
            nonces: (0..WIDE - 1).map(|i| format!("{i:024x}")).collect(),
            candidates: vec![address(5201)],
            ..Signal::new("checkRound", "")
        };
        let mut repeated = grant();
        repeated.nonces[1] = repeated.nonces[0].clone();
        rounds.receive(repeated);
        rounds.receive(Signal {
            nat_profile: "unknown".into(),
            ..grant()
        });
        rounds.receive(Signal {
            nonces: vec![],
            ..grant()
        });
        rounds.receive(Signal {
            traversal: Some(2),
            ..grant()
        });
        rounds.receive(Signal {
            ports: vec![1],
            ..grant()
        });
        let mut too_many = grant();
        too_many.nonces.push("c".repeat(24));
        rounds.receive(too_many);
        assert!(rx.try_recv().is_err());
        rounds.receive(grant());
        assert_eq!(rx.try_recv().is_ok(), cfg!(target_pointer_width = "64"));
    }

    #[test]
    fn first_pool_reduces_traffic_and_late_candidates_still_get_a_turn() {
        let primary = (1..=9).filter(|&tick| primary_tick(false, tick)).count();
        assert_eq!(primary, 4);
        for rank in 0..7 {
            let attempts = |ticks: u8| {
                (1..=ticks)
                    .filter(|&tick| pair_tick(false, tick, rank))
                    .count()
            };
            assert_eq!(attempts(9), 4);
            // Even if the first five ticks went by before checkPeers arrived.
            assert_eq!(attempts(4), 2);
            assert_eq!(attempts(2), 1);
        }
        assert_eq!((primary + 4 + 4) * (LIMIT - 1), 84);
    }

    #[test]
    fn large_linux_exchange_needs_a_valid_memory_observation() {
        let sample = "MemTotal:       4096000 kB\nMemAvailable:    1572864 kB\n";
        assert_eq!(Capacity::available_kib(sample), Some(1536 * 1024));
        for stale in [
            "MemFree: 2048000 kB",
            "MemAvailable: 2097152",
            "MemAvailable: -1 kB",
            "MemAvailable: 9999999 B",
        ] {
            assert_eq!(Capacity::available_kib(stale), None);
        }
    }

    #[test]
    fn only_coordinated_listeners_may_use_the_smaller_descriptor_budget() {
        assert!(!Capacity::fits_tighter_limit(24, None));
        assert!(Capacity::fits_tighter_limit(192, Some(0)));
        assert!(!Capacity::fits_tighter_limit(193, Some(0)));
        assert!(Capacity::fits_tighter_limit(502, Some(360)));
        assert!(!Capacity::fits_tighter_limit(513, Some(360)));
        assert!(!Capacity::fits_tighter_limit(502, Some(240)));
        assert!(!Capacity::fits_tighter_limit(200, Some(201)));
    }

    #[test]
    fn large_windows_exchange_needs_both_handle_and_memory_headroom() {
        assert_eq!(Capacity::windows(None), Capacity::Basic);
        assert_eq!(Capacity::windows(Some((80, 255))), Capacity::Basic);
        assert_eq!(Capacity::windows(Some((1025, 4096))), Capacity::Basic);
        assert_eq!(Capacity::windows(Some((513, 8192))), Capacity::Rolling);
        assert_eq!(Capacity::windows(Some((512, 1023))), Capacity::Rolling);
        assert_eq!(Capacity::windows(Some((512, 1024))), Capacity::Full);
    }

    #[test]
    fn retries_credit_both_the_elapsed_round_and_the_next_primary_dial() {
        assert_eq!(retry_pause(None), Duration::from_millis(800));
        assert_eq!(
            retry_pause(Some(Duration::from_millis(3200))),
            Duration::from_millis(445)
        );
        assert_eq!(retry_pause(Some(Duration::from_secs(5))), Duration::ZERO);
        for ms in [1000, 2400, 3100, 3220, 3500, 3800, 4000] {
            let elapsed = Duration::from_millis(ms);
            assert!(elapsed + retry_pause(Some(elapsed)) + HEAD_START >= Duration::from_secs(4));
        }
    }

    #[test]
    fn alternate_pairs_are_reciprocal_and_never_use_unobserved_ports() {
        let local = [32001, 32002, 32003, 32004, 32005, 32006, 32007];
        let left = [6006, 0, 6003, 6004, 6002, 6005, 6001];
        let right = [7002, 7003, 0, 7006, 0, 7001, 7005];
        let observed = |ports: &[u16]| {
            ports
                .iter()
                .copied()
                .filter(|&p| p != 0)
                .map(address)
                .collect::<Vec<_>>()
        };
        let a = PairPlan::new(pairs(&local, &left, &observed(&right)), true, true);
        let b = PairPlan::new(pairs(&local, &right, &observed(&left)), false, true);
        let mut count = [0; 2];
        for (i, &port) in left.iter().enumerate() {
            let mut targets = Vec::new();
            for tick in 1..=9 {
                if let Some((peer, cross)) = a.scheduled(i, false, tick) {
                    let j = right.iter().position(|&p| p == peer.port()).unwrap();
                    assert_ne!(port, 0);
                    assert_ne!(peer.port(), 0);
                    assert_eq!(b.scheduled(j, false, tick), Some((address(port), cross)));
                    count[usize::from(cross)] += 1;
                    targets.push(peer);
                }
            }
            if targets.is_empty() {
                assert!(port == 0 || port == 6006);
            } else {
                assert_eq!(targets.len(), 4);
                assert_ne!(targets[0], targets[1]);
                assert_eq!(targets[..2], targets[2..]);
            }
        }
        assert_eq!(count, [10, 10]);
    }

    #[test]
    fn old_peer_and_single_observation_keep_the_first_pair() {
        let local = [32001, 32002, 32003, 32004, 32005, 32006, 32007];
        for (v2, remote) in [
            (false, vec![address(6001), address(6002)]),
            (true, vec![address(6001)]),
        ] {
            let plan = PairPlan::new(pairs(&local, &local, &remote), true, v2);
            assert!(plan.cross.is_none());
            assert_eq!(
                (1..=9)
                    .filter_map(|tick| plan.scheduled(0, false, tick))
                    .collect::<Vec<_>>(),
                vec![(address(6001), false); 4]
            );
        }
    }

    #[test]
    fn cooldown_is_only_valid_for_a_bounded_first_round_without_candidates() {
        let rounds = Rounds::new();
        let mut rx = rounds.rx.lock().unwrap().take().unwrap();
        let wait = |ms: u32| Signal {
            round: Some(1),
            retry_after_ms: Some(ms),
            ..Signal::new("checkWait", "")
        };
        rounds.receive(wait(0));
        rounds.receive(wait(MAX_WAIT_MS + 1));
        rounds.receive(Signal {
            round: Some(2),
            ..wait(800)
        });
        rounds.receive(Signal {
            candidates: vec![address(9000)],
            ..wait(800)
        });
        rounds.receive(Signal {
            nonce: "a".repeat(24),
            ..wait(800)
        });
        assert!(rx.try_recv().is_err());
        rounds.receive(wait(MAX_WAIT_MS));
        assert_eq!(rx.try_recv().unwrap().retry_after_ms, Some(MAX_WAIT_MS));
    }

    #[test]
    fn wide_round_is_bounded_and_each_rank_gets_two_chances() {
        assert_eq!(extra_limit(false), 7);
        let primary = (1..=8).filter(|&tick| primary_tick(true, tick)).count();
        assert_eq!(primary, 2);
        for rank in 0..23 {
            let paired = (1..=8).filter(|&tick| pair_tick(true, tick, rank)).count();
            assert_eq!(paired, 2);
        }
        assert_eq!((primary + 2 + 2) * (WIDE - 1), 138);
    }

    #[test]
    fn samples_require_complete_observations_and_do_not_predict() {
        let local = [39002, 41002, 33001, 39005];
        assert_eq!(pattern(&local, &local), "preserved");
        assert_eq!(pattern(&local, &[6012, 6010, 6008, 6006]), "sequential");
        assert_eq!(pattern(&local, &[6012, 6010, 6010, 6006]), "irregular");
        assert_eq!(pattern(&local, &[6012, 6010, 0, 6006]), "insufficient");
        assert_eq!(pattern(&local, &[6012, 6010, 6008]), "insufficient");
    }

    #[test]
    fn pairing_uses_only_measured_slots_in_a_common_order() {
        let local = [32001, 32002, 32003, 0, 32005, 32006, 32007];
        let seen = [2003, 2001, 2002, 2000, 0, 2007, 2007];
        let remote = [5003, 5001, 5004, 5002, 5001].map(address);
        let matched = pairs(&local, &seen, &remote);
        assert_eq!(matched[1], Some((address(5001), 0)));
        assert_eq!(matched[2], Some((address(5002), 1)));
        assert_eq!(matched[0], Some((address(5003), 2)));
        assert!(matched[3].is_none() && matched[4].is_none());
        assert_eq!(matched.iter().flatten().count(), 4);
        assert!(
            pairs(&local, &seen[..5], &remote)
                .iter()
                .all(Option::is_none)
        );
    }

    #[test]
    fn watchers_reject_cross_grant_direction_and_wrong_ip_then_expire() {
        let watchers = Watchers::default();
        let cookie = packet("grant-A", true);
        let trace = Arc::new(Report {
            at: now(),
            start: Instant::now(),
            outgoing: false,
            search: Default::default(),
            peer: String::new(),
            generation: 1,
            network: 0,
            elapsed: OnceLock::new(),
            cooldown_ms: OnceLock::new(),
            first_grant: OnceLock::new(),
            hit: OnceLock::new(),
            path: OnceLock::new(),
            rounds: Default::default(),
        });
        let (hit, mut inbox) = mpsc::channel(4);
        let receiver = || Receiver {
            addresses: Arc::from([address(4700)]),
            trace: trace.clone(),
            round: 1,
            hit: hit.clone(),
        };
        let guard = watchers.subscribe(cookie, receiver()).unwrap();
        assert!(watchers.active());
        assert!(watchers.subscribe(cookie, receiver()).is_none());
        watchers.receive(address(4700), &packet("grant-B", true));
        watchers.receive(address(4700), &packet("grant-A", false));
        watchers.receive(address(4700), &packet("pair/grant-A", true));
        watchers.receive(address(4700), &cookie[..19]);
        watchers.receive("203.0.113.18:4700".parse().unwrap(), &cookie);
        watchers.receive(address(53), &cookie);
        assert!(inbox.try_recv().is_err());
        watchers.receive(address(4700), &cookie);
        watchers.receive(address(5700), &cookie);
        assert_eq!(inbox.try_recv().unwrap(), address(4700));
        assert_eq!(inbox.try_recv().unwrap(), address(5700));
        assert_eq!(trace.rounds[1].received.load(Relaxed), 2);
        assert_eq!(trace.rounds[1].changed.load(Relaxed), 1);
        drop(guard);
        assert!(!watchers.active());
        watchers.receive(address(4700), &cookie);
        assert!(inbox.try_recv().is_err());
    }
}
