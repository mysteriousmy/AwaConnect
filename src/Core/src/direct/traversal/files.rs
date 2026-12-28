//! Independent file/QR pairing with an explicitly enabled automatic STUN
//! provider. Temporary contacts fit in the existing signed address lists.
//! They expire with the exchange and are never written into the profile.
use super::*;
use crate::{
    engine::State,
    offline::{Hints, Settings},
    stun::refresh::public,
};
use futures_util::{StreamExt, stream::FuturesUnordered};
use tokio::{net::UdpSocket, time::timeout};

// One primary and one LAN candidate still fit in the eight-address file.
const BACKUPS: usize = 6;
const WINDOW: Duration = Duration::from_secs(36);
const SAMPLE_LIFETIME: u64 = 90;
// A responder can still be waiting for the issuer to open the reply.
// All readers share the outer WINDOW and the original signed deadline.
const DELIVERY_WAIT: Duration = Duration::from_secs(27);
// The signed peer set never grows during a handoff. Open only one
// sending batch at a time, then keep a bounded, receive-only tail.
const BATCH_OVERLAP: Duration = Duration::from_millis(4060);
const LOCAL_DIAL: Duration = Duration::from_millis(8350);
// Let the other user open a newly shared app. Extra time is receive-only,
// shared across all batches and bounded by the original exchange.
const OPEN_GRACE: Duration = Duration::from_secs(12);
const MAX_RETIRED: usize = 13 * (WIDE - 1);
const FOREGROUND_BATCHES: usize = 25;
const MUTUAL_BATCHES: usize = 52;
// Start with the regular cadence. Only grow the LOCAL batch when both
// signed samples are complete and there is an actual application demand.
const SMALL_BATCHES: usize = 6;
const LARGE_BATCH: usize = 64;
const LARGE_LIMIT: usize =
    SMALL_BATCHES * (WIDE - 1) + (MUTUAL_BATCHES - SMALL_BATCHES) * LARGE_BATCH;
const _: () = assert!(LARGE_LIMIT + 256 + 720 <= 4096);
const IDLE_ALLOWANCE: usize = 86;
const INITIAL: [u64; 4] = [155, 1090, 2070, 3240];
// A responder has no delivery confirmation until the first authenticated
// path. Cover both a quick QR round trip and a slower file transfer. A
// local application moves only the unused part into foreground checks.
const PASSIVE: [(u64, usize); 9] = [
    (350, 14),
    (1800, 12),
    (3900, 10),
    (6600, 10),
    (9480, 10),
    (12800, 8),
    (17300, 8),
    (21700, 7),
    (26400, 7),
];

// Cap the receive-only window separately from the number of contacts.
// Keep room for the active batch, the retirement channel and applications.
// Retiring an older socket never replenishes the sending allowance.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Tail(usize);
impl Tail {
    const TIGHT: usize = 8 * LARGE_BATCH;
    const MEDIUM: usize = 19 * LARGE_BATCH;

    #[cfg(any(target_os = "linux", target_os = "android", windows, test))]
    fn budget(limit: usize, open: usize, issued: usize) -> Option<Self> {
        let (slots, other) = match limit {
            4096.. => (LARGE_LIMIT, 256),
            2048.. => (Self::MEDIUM, 192),
            1024.. => (Self::TIGHT, 128),
            _ => return None,
        };
        (open <= other + issued.min(slots)).then_some(Self(slots))
    }

    fn linger(self, remaining: Duration) -> Duration {
        if self.0 == LARGE_LIMIT {
            return remaining;
        }
        // Give a new batch room before the next retirements arrive.
        let batches = self.0 / LARGE_BATCH - 1;
        remaining.min(Schedule::Large.interval() * batches as u32)
    }

    fn available(issued: usize) -> Option<Self> {
        #[cfg(any(target_os = "linux", target_os = "android"))]
        {
            let mut fd = libc::rlimit {
                rlim_cur: 0,
                rlim_max: 0,
            };
            // SAFETY: fd points to a writable rlimit. Never change it.
            if unsafe { libc::getrlimit(libc::RLIMIT_NOFILE, &mut fd) } != 0 {
                return None;
            }
            let open = std::fs::read_dir("/proc/self/fd")
                .ok()?
                .take(257 + issued.min(LARGE_LIMIT))
                .count();
            let plan = Self::budget(fd.rlim_cur as usize, open, issued)?;
            Capacity::has_memory(1536).then_some(plan)
        }
        #[cfg(windows)]
        {
            let (handles, mib) = crate::windows::socket_resources()?;
            (mib >= 1536).then_some(())?;
            Self::budget(4096, handles as usize, issued)
        }
        #[cfg(not(any(windows, target_os = "linux", target_os = "android")))]
        {
            let _ = issued;
            None
        }
    }
}
const _: () = assert!(Tail::TIGHT + 128 + LARGE_BATCH * 2 + 256 <= 1024);
const _: () = assert!(Tail::MEDIUM + 192 + LARGE_BATCH * 2 + 512 <= 2048);

impl Capacity {
    fn listeners(self) -> usize {
        match self {
            Self::Basic => IDLE_ALLOWANCE,
            Self::Rolling => MAX_RETIRED,
            Self::Full => MUTUAL_BATCHES * (WIDE - 1),
        }
    }

    fn linger(self, age: Option<Duration>, offering: bool) -> Duration {
        if self == Self::Full
            && let Some(age) = age
        {
            let deadline = if offering {
                LOCAL_DIAL + OPEN_GRACE
            } else {
                LOCAL_DIAL
            };
            deadline.saturating_sub(age)
        } else {
            BATCH_OVERLAP
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Schedule {
    Basic,
    Paced,
    Mutual,
    Large,
}
impl Schedule {
    fn select(capacity: Capacity, local: usize, peer: usize) -> Self {
        match capacity {
            Capacity::Basic => Self::Basic,
            Capacity::Full if local == BACKUPS && peer == BACKUPS => Self::Mutual,
            _ => Self::Paced,
        }
    }
    fn active(self, demand: bool, retries: u8) -> Self {
        if matches!(self, Self::Mutual | Self::Large) && (!demand || retries < 2) {
            Self::Paced
        } else {
            self
        }
    }
    fn batches(self) -> usize {
        match self {
            Self::Basic => INITIAL.len(),
            Self::Paced => FOREGROUND_BATCHES,
            Self::Mutual | Self::Large => MUTUAL_BATCHES,
        }
    }
    fn interval(self) -> Duration {
        Duration::from_millis(if matches!(self, Self::Mutual | Self::Large) {
            150
        } else {
            310
        })
    }
    fn delay(self, batch: usize) -> Option<Duration> {
        if self == Self::Basic {
            INITIAL.get(batch).copied().map(Duration::from_millis)
        } else {
            (batch < self.batches())
                .then(|| Duration::from_millis(130) + self.interval() * batch as u32)
        }
    }
    fn allowance(self, retries: u8) -> usize {
        if cfg!(target_pointer_width = "32") {
            return 6 * (2 + usize::from(retries.min(2)));
        }
        // Every batch shares the same counter, even after a late wakeup.
        if self != Self::Basic && retries > 0 {
            if self == Self::Large && retries >= 2 {
                return LARGE_LIMIT;
            }
            let batches = if retries == 1 { 11 } else { self.batches() };
            batches * (WIDE - 1)
        } else {
            30 + 28 * usize::from(retries.min(2))
        }
    }
    fn dwell(self, last: bool) -> Duration {
        // The mutual schedule can hand a socket to the receive-only pool
        // earlier. It remains eligible until the original exchange cutoff.
        Duration::from_millis(match (self, last) {
            (Self::Large, true) => 23,
            (Self::Large, false) => 8,
            (Self::Mutual, true) => 34,
            (Self::Mutual, false) => 11,
            (Self::Paced, true) => 110,
            (Self::Paced, false) => 26,
            (Self::Basic, true) => 310,
            (Self::Basic, false) => 82,
        })
    }

    fn batch(self, remaining: usize, passive: Option<usize>, foreground: usize) -> usize {
        if self == Self::Large && passive.is_none() && foreground > SMALL_BATCHES {
            remaining.min(LARGE_BATCH)
        } else {
            slots(remaining, passive)
        }
    }
}

fn slots(available: usize, passive: Option<usize>) -> usize {
    let n = match (cfg!(target_pointer_width = "32"), passive) {
        (true, Some(_)) => 3,
        (true, None) => 6,
        (_, Some(i)) => PASSIVE.get(i).map_or(0, |s| s.1),
        (_, None) => WIDE - 1,
    };
    available.min(n)
}

// Leave room for the application's actual authorization within its 10 s
// setup limit. The normal two tries use a single frozen address set.
fn retries(st: &State) -> u8 {
    st.profile.personal.retry_limit().min(2)
}
fn budget(st: &State) -> Duration {
    Duration::from_millis(3800 + u64::from(retries(st)) * 2480)
}

#[derive(Default)]
pub(crate) struct FileChecks {
    pub(crate) tcp: Option<Arc<crate::tcp::files::Rendezvous>>,
    issued: Option<Bundle>,
    update: Option<AddressHalf>,
    matched: Option<Exchange>,
    ready: Option<Ready>,
    active: Option<(String, std::sync::Weak<Demand>)>,
}

pub(crate) struct Bundle {
    document: String,
    expires: u64,
    network: usize,
    stable: bool,
    tcp: Option<u16>,
    sockets: Vec<UdpSocket>,
}
// A caller may open a local application several seconds after exporting
// the reply. A single durable signal eliminates races between batches.
#[derive(Default)]
struct Demand {
    // Set by the holder of the per-peer dial slot. Other local ports
    // might already have sessions, but cannot yet receive this offer.
    dialing: Mutex<Option<String>>,
    at: OnceLock<Instant>,
    wake: tokio::sync::Notify,
}
impl Demand {
    fn request(&self, sid: &str) {
        *self.dialing.lock().unwrap() = Some(sid.to_owned());
        self.accelerate();
    }
    fn offering(&self) -> bool {
        // Only a local offer to this exact peer can wake a job without
        // a local dial. A new local request never extends this deadline.
        self.at.get().is_some() && self.dialing.lock().unwrap().is_none()
    }
    fn accelerate(&self) {
        if self.at.set(Instant::now()).is_ok() {
            self.wake.notify_one();
        }
    }
    async fn until(&self, wait: Duration) {
        if self.at.get().is_none() {
            let _ = timeout(wait, self.wake.notified()).await;
        }
    }
}
struct Exchange {
    committed: bool,
    refresh: bool,
    trace: OnceLock<Arc<Report>>,
    ticket: String,
    issuer: bool,
    overlap: bool,
    demand: Arc<Demand>,
    bundle: Bundle,
    peer: String,
    addresses: Vec<SocketAddr>,
    primary: Option<SocketAddr>,
    tcp: Option<SocketAddr>,
    at: u64,
}
struct Ready {
    peer: String,
    at: u64,
    network: usize,
    started: Instant,
    conn: Connection,
}

fn enabled(settings: &Settings) -> bool {
    settings.helper.is_none() && settings.transport.quic() && !settings.auto_ipv4.off()
}

// Keep only actual registrations with the current external IPv4 address.
// An unreachable observer or too few answers leaves the normal file intact.
impl Bundle {
    pub(crate) async fn collect(
        node: &Engine,
        settings: &Settings,
        hints: &mut Hints,
        expires: u64,
        primary: Option<SocketAddr>,
    ) -> Option<Self> {
        let tcp_enabled = crate::tcp::files::enabled(settings);
        if node.opts.mode == crate::model::Mode::Relay
            || matches!(node.opts.udp_port, Some(1..))
            || !hints.fixed.is_empty()
        {
            return None;
        }
        let primary = primary.filter(|a| {
            enabled(settings)
                && public(*a)
                && hints.udp.len() <= 6
                && hints.udp.contains(a)
                && hints.udp.iter().all(|b| !public(*b) || b == a)
        });
        let network = connectivity::generation();
        let server = if primary.is_some() {
            crate::stun::refresh::server_for_export(node, settings).await?
        } else if tcp_enabled {
            settings.stun?
        } else {
            return None;
        };
        if !server.is_ipv4() || server.port() < 1024 {
            return None;
        }
        let capacity = if primary.is_some() {
            LIMIT.saturating_sub(hints.udp.len()).min(BACKUPS)
        } else {
            0
        };
        let reserved = Direct::reserved(node);
        let mut requests = FuturesUnordered::new();
        for _ in 0..capacity {
            let Ok(socket) = Interface::check_socket() else {
                continue;
            };
            let Ok(addr) = socket.local_addr() else {
                continue;
            };
            if addr.port() < 1024 || reserved.contains(&(false, addr.port())) {
                continue;
            }
            requests.push(async move {
                let udp = UdpSocket::from_std(socket).ok()?;
                let mapped = crate::stun::observe_socket(&udp, server).await.ok()?;
                (primary.is_some_and(|p| p.ip() == mapped.ip()) && public(mapped))
                    .then_some((mapped, udp))
            });
        }
        let mut addresses = Vec::new();
        let mut sockets = Vec::new();
        let mut stable = true;
        // One short attempt. Never extend the normal STUN retry window.
        let udp = timeout(Duration::from_millis(245), async {
            while let Some(reply) = requests.next().await {
                if let Some((mapped, socket)) = reply
                    && Some(mapped) != primary
                    && !addresses.contains(&mapped)
                {
                    stable &= socket.local_addr().is_ok_and(|a| a.port() == mapped.port());
                    addresses.push(mapped);
                    sockets.push(socket);
                }
            }
        });
        let (_, tcp) = tokio::join!(
            udp,
            crate::tcp::files::observe(node, settings, hints, server, primary)
        );
        if sockets.len() < 2 {
            sockets.clear();
            addresses.clear();
        }
        if (sockets.is_empty() && tcp.is_none()) || network != connectivity::generation() {
            return None;
        }
        if let Some((_, addr)) = tcp {
            hints.tcp.insert(0, addr);
        }
        hints.udp.extend(addresses);
        Some(Self {
            document: String::new(),
            expires: expires.min(hints.at.saturating_add(SAMPLE_LIFETIME)),
            network,
            stable,
            tcp: tcp.map(|(port, _)| port),
            sockets,
        })
    }
}

// The v1 signed packet rejects additional fields. A typed nonce keeps its
// 32-hex representation (96 fresh random bits after the 4-byte type).
// The nonce is public, never a key or proof. Grants and replies are tied
// to the complete signed packet's fingerprint. Legacy files and static
// endpoints must not be guessed to be a request for simultaneous open.
const TEMP_PREFIX: &str = "a7ac0f1";
const REMAPPED_PREFIX: &str = "a7ac0f2";
impl Bundle {
    pub(crate) fn nonce(&self) -> String {
        let flags = self.sockets.len() | if self.tcp.is_some() { 8 } else { 0 };
        // A scheduling hint from the sender, never a reason to send to a
        // new destination. No profile or local socket number is disclosed.
        let prefix = if self.stable {
            TEMP_PREFIX
        } else {
            REMAPPED_PREFIX
        };
        format!("{prefix}{flags:x}{}", crate::model::id(12))
    }
}

struct Slots {
    remapped: bool,
    primary: Option<SocketAddr>,
    start: usize,
    tcp: bool,
}
fn slots_from(nonce: &str, hints: &Hints) -> Option<Slots> {
    if !hints.fixed.is_empty() || !crate::model::is_hex(nonce, 32) {
        return None;
    }
    let remapped = nonce.starts_with(REMAPPED_PREFIX);
    let suffix = nonce.strip_prefix(if remapped {
        REMAPPED_PREFIX
    } else {
        TEMP_PREFIX
    })?;
    let flags = usize::from_str_radix(suffix.get(..1)?, 16).ok()?;
    let tcp = flags & 8 != 0;
    let count = flags & 7;
    if !(count == 0 && tcp && !remapped || (2..=BACKUPS).contains(&count)) {
        return None;
    }
    let start = hints.udp.len().checked_sub(count)?;
    let (normal, extra) = hints.udp.split_at(start);
    let primary = normal.iter().copied().find(|&a| public(a));
    if !extra.is_empty() {
        let first = primary?;
        if normal.iter().any(|&a| public(a) && a != first)
            || extra.iter().enumerate().any(|(i, &a)| {
                !public(a) || a.ip() != first.ip() || a == first || extra[..i].contains(&a)
            })
        {
            return None;
        }
    }
    if tcp {
        let addr = *hints.tcp.first()?;
        if !public(addr)
            || hints.tcp[1..].iter().copied().any(public)
            || normal.iter().any(|&a| public(a) && a.ip() != addr.ip())
        {
            return None;
        }
    }
    Some(Slots {
        remapped,
        primary,
        start,
        tcp,
    })
}

// The invitation listener uses only the ordinary primary endpoints.
pub(crate) fn invitation<'a>(nonce: &str, hints: &'a Hints) -> &'a [SocketAddr] {
    let end = slots_from(nonce, hints).map_or(hints.udp.len(), |s| s.start);
    &hints.udp[..end]
}

// Local, one-use state for refreshing an existing pair. The normal address
// file keeps its long lifetime. Only two reciprocal, fresh address documents
// can activate a rendezvous. A single import never spends a socket budget.
mod updates;
pub(crate) use updates::AddressHalf;

struct Remote {
    remapped: bool,
    at: u64,
    primary: Option<SocketAddr>,
    addresses: Vec<SocketAddr>,
    tcp: Option<SocketAddr>,
}

impl Remote {
    fn take(nonce: &str, hints: &mut Hints) -> Option<Self> {
        let Slots {
            remapped,
            primary,
            start,
            tcp,
        } = slots_from(nonce, hints)?;
        Some(Self {
            remapped,
            at: hints.at,
            primary,
            addresses: hints.udp.split_off(start),
            tcp: tcp.then(|| hints.tcp.remove(0)),
        })
    }

    fn bind(
        self,
        mut bundle: Bundle,
        peer: String,
        issuer: bool,
        ticket: String,
    ) -> Option<Exchange> {
        bundle.expires = bundle.expires.min(self.at.saturating_add(SAMPLE_LIFETIME));
        let tcp = bundle.tcp.and(self.tcp);
        if bundle.expires <= now() || (self.addresses.is_empty() && tcp.is_none()) {
            return None;
        }
        Some(Exchange {
            overlap: cfg!(target_pointer_width = "64") && self.remapped && !bundle.stable,
            tcp,
            bundle,
            issuer,
            demand: Default::default(),
            committed: false,
            refresh: false,
            trace: OnceLock::new(),
            ticket,
            peer,
            primary: self.primary,
            addresses: self.addresses,
            at: self.at,
        })
    }
}

impl FileChecks {
    // Publishing to this exact peer is a foreground action too. It can
    // wake an existing exchange but never start a new one, claim a data
    // session or replenish a partially spent budget.
    pub(crate) fn shared_with(&self, peer: &str) {
        if let Some((target, waiting)) = &self.active
            && target == peer
            && let Some(job) = waiting.upgrade()
        {
            job.accelerate();
        }
    }
    pub(crate) fn issue(&mut self, document: &str, bundle: Option<Bundle>) {
        self.matched = None;
        self.issued = bundle.map(|mut b| {
            b.document = document.into();
            b
        });
    }
    pub(crate) fn prune(&mut self) {
        if self.update.as_ref().is_some_and(AddressHalf::expired) {
            self.update = None;
        }
        if self.tcp.as_ref().is_some_and(|r| r.expired()) {
            self.tcp = None;
        }
        if self
            .issued
            .as_ref()
            .is_some_and(|b| b.expires <= now() || b.network != connectivity::generation())
        {
            self.issued = None;
        }
        if self.matched.as_ref().is_some_and(|x| {
            x.bundle.expires <= now() || x.bundle.network != connectivity::generation()
        }) {
            self.matched = None;
        }
        if self.ready.as_ref().is_some_and(|r| {
            r.started.elapsed() > Duration::from_secs(35)
                || r.conn.close_reason().is_some()
                || r.network != connectivity::generation()
        }) {
            self.ready = None;
        }
    }
    pub(crate) fn commit(&mut self, receipt: Option<&str>) {
        if let Some(exchange) = &mut self.matched {
            if Some(exchange.ticket.as_str()) == receipt {
                exchange.committed = true;
            } else {
                self.matched = None;
            }
        }
    }
    pub(crate) fn prepare(
        &mut self,
        own: &str,
        receipt: &str,
        peer: &str,
        nonce: &str,
        hints: &mut Hints,
    ) {
        let Some(measured) = Remote::take(nonce, hints) else {
            return;
        };
        self.prune();
        if measured.at.saturating_add(SAMPLE_LIFETIME) <= now()
            || !self.issued.as_ref().is_some_and(|b| b.document == own)
        {
            return;
        }
        if let Some(bundle) = self.issued.take() {
            self.matched =
                measured.bind(bundle, peer.to_owned(), own != receipt, receipt.to_owned());
        }
    }
}

// A prepared transport remains separate from the data cache. An approved
// application/catalog request still opens its own checked session.
pub(crate) fn offer(node: &Engine, s: &Session) -> Option<Duration> {
    if !s.is_offline() || s.is_notice() {
        return None;
    }
    let mut st = node.state();
    st.file_checks.prune();
    if st
        .file_checks
        .ready
        .as_ref()
        .is_some_and(|r| r.peer == s.peer && active(&st, &r.peer, r.at, r.network))
        && s.usable_path(&st)
        && let Some(ready) = st.file_checks.ready.take()
    {
        s.offer_reverse(ready.conn);
        return Some(budget(&st));
    }
    if let Some((peer, waiting)) = st.file_checks.active.as_ref()
        && *peer == s.peer
        && s.usable_path(&st)
        && let Some(wake) = waiting.upgrade()
    {
        wake.request(&s.sid);
        return Some(budget(&st));
    }
    None
}

fn active(st: &State, peer: &str, at: u64, network: usize) -> bool {
    let pref = &st.profile.personal;
    network == connectivity::generation()
        && enabled(pref)
        && st.offline_peer(peer)
        && pref.paired(peer).is_some_and(|p| p.hints.at == at)
}

fn sharing(st: &State, peer: &str) -> bool {
    st.profile
        .services
        .iter()
        .any(|s| s.permits(peer, s.protocol, s.revision))
}

pub(crate) fn activate(node: &Arc<Engine>) {
    let mut exchange = {
        let mut st = node.state();
        st.file_checks.prune();
        let Some(exchange) = st.file_checks.matched.take_if(|x| x.committed) else {
            return;
        };
        if let (Some(port), Some(remote)) = (exchange.bundle.tcp, exchange.tcp) {
            st.file_checks.tcp = Some(crate::tcp::files::Rendezvous::start(
                node,
                &exchange.peer,
                exchange.at,
                exchange.bundle.expires,
                (port, remote),
                exchange.issuer,
                !exchange.addresses.is_empty() && !exchange.bundle.sockets.is_empty(),
            ));
        }
        if exchange.addresses.is_empty() || exchange.bundle.sockets.is_empty() {
            return;
        }
        let trace = Report::start(&exchange.peer, false, st.generation, Default::default());
        let info = &trace.rounds[1];
        info.sockets
            .store(exchange.bundle.sockets.len() as u32, Relaxed);
        info.candidates
            .store(1 + exchange.addresses.len() as u32, Relaxed);
        let _ = info.strategy.set("file");
        let _ = exchange.trace.set(trace);
        // A mutual, one-use address refresh is a local action too. The
        // published app and its grant may predate the exchange, so no
        // new-share notification will arrive. Do not republish it.
        if exchange.refresh
            && active(&st, &exchange.peer, exchange.at, exchange.bundle.network)
            && sharing(&st, &exchange.peer)
        {
            exchange.demand.accelerate();
        }
        st.file_checks.active = Some((exchange.peer.clone(), Arc::downgrade(&exchange.demand)));
        exchange
    };
    let node = node.clone();
    tokio::spawn(async move {
        let sockets = std::mem::take(&mut exchange.bundle.sockets);
        let result = tokio::select! {
            _=node.shutdown.cancelled()=>return,
            result=timeout(WINDOW,exchange.run(&node,sockets))=>result,
        };
        if let Ok(Some(conn)) = result {
            exchange.deliver(node, conn).await;
        }
    });
}

// A valid probe can reach a sending socket as well as a listener.
// Give each message a direction and purpose. Temporary sockets decide
// TLS roles from the same signed exchange, not arrival order or port.
// The main Quinn listener always dials back on a matched indication.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Contact {
    Request,
    Confirmed,
    Primary,
    Delivered,
}

// Only the responder can see the issuer's first filter-opening indication
// after sending a signed reply. It can elicit one check on the same socket,
// never acknowledge a handshake or authorize an application.
struct Delivery {
    expected: [u8; 20],
    claimed: OnceLock<()>,
}
impl Delivery {
    fn claim(&self, data: &[u8]) -> bool {
        data == self.expected && self.claimed.set(()).is_ok()
    }
}
struct Tokens {
    send: [u8; 20],
    receive: [u8; 20],
    reply: [u8; 20],
    expected: [u8; 20],
    primary: [u8; 20],
    primary_reply: [u8; 20],
    prime: [u8; 20],
    delivery: Option<Delivery>,
}
impl Tokens {
    fn new(ticket: &str, issuer: bool) -> Self {
        let make = |tag: &str, sender: bool| packet(&format!("file/{tag}/{ticket}"), sender);
        Self {
            send: make("check", issuer),
            receive: make("check", !issuer),
            reply: make("ack", issuer),
            expected: make("ack", !issuer),
            primary: make("main", !issuer),
            primary_reply: make("main", issuer),
            prime: make("prime", issuer),
            delivery: (!issuer).then(|| Delivery {
                expected: make("prime", true),
                claimed: OnceLock::new(),
            }),
        }
    }
    fn parse(&self, data: &[u8], requested: bool) -> Option<Contact> {
        if data == self.receive {
            Some(Contact::Request)
        } else if requested && data == self.expected {
            Some(Contact::Confirmed)
        } else if requested && data == self.primary {
            Some(Contact::Primary)
        } else {
            None
        }
    }
}

impl Exchange {
    fn wait_for_delivery(&self) -> bool {
        cfg!(target_pointer_width = "64") && !self.issuer && !self.bundle.stable
    }

    fn stats(&self) -> &Round {
        &self.trace.get().expect("activated").rounds[1]
    }
    fn live(&self, node: &Engine) -> bool {
        if node.shutdown.is_cancelled() || self.bundle.expires <= now() {
            return false;
        }
        let st = node.state();
        active(&st, &self.peer, self.at, self.bundle.network)
            && !st.recent_quic(&self.peer)
            && st
                .file_checks
                .active
                .as_ref()
                .is_some_and(|(_, w)| w.ptr_eq(&Arc::downgrade(&self.demand)))
    }
    async fn run(&self, node: &Arc<Engine>, sockets: Vec<UdpSocket>) -> Option<Connection> {
        let direct = node.direct.get()?;
        // Allow a LAN, IPv6 or normal primary handshake to win first.
        sleep(Duration::from_millis(190)).await;
        if !self.live(node) {
            return None;
        }
        let main = direct.get(IpAddr::from([0; 4]))?;
        let limit = retries(&node.state());
        let capacity = if !self.bundle.stable
            && sockets.len() >= 4
            && self.addresses.len() >= 4
            && limit > 0
        {
            match Capacity::check() {
                Capacity::Full if !self.overlap || limit < 2 => Capacity::Rolling,
                capacity => capacity,
            }
        } else {
            Capacity::Basic
        };
        let tail = if capacity != Capacity::Basic
            && self.overlap
            && limit >= 2
            && sockets.len() == BACKUPS
            && self.addresses.len() == BACKUPS
        {
            Tail::available(0)
        } else {
            None
        };
        let schedule = if tail.is_some() {
            Schedule::Large
        } else {
            Schedule::select(capacity, sockets.len(), self.addresses.len())
        };
        let tokens = Tokens::new(&self.ticket, self.issuer);
        let mut listeners = FuturesUnordered::new();
        for (index, socket) in sockets.into_iter().enumerate() {
            listeners.push(self.listen(node, socket, &tokens, index == 0));
        }
        let accept = async {
            while let Some(result) = listeners.next().await {
                if result.is_some() {
                    return result;
                }
            }
            None
        };
        let started = Instant::now();
        let handshakes = &tokio::sync::Semaphore::new(2);
        let (tx, rx) = tokio::sync::mpsc::channel(if schedule == Schedule::Large {
            LARGE_BATCH
        } else {
            WIDE
        });
        let retired = (self.overlap || self.wait_for_delivery()).then_some(tx);
        let open = async {
            if self.bundle.stable {
                return None;
            }
            // Offline peers have no readiness signal. Space additional
            // attempts over the signed handoff window instead of exhausting
            // all sockets while the other side is still opening the reply.
            let mut issued = 0;
            let mut background = 0;
            let mut foreground = 0;
            let mut last_batch = None::<Instant>;
            // The invitation issuer has already received the reply.
            // The recipient can instead be waiting for a long file copy.
            loop {
                let permitted = limit.min(retries(&node.state()));
                if issued >= schedule.allowance(permitted) {
                    break;
                }
                if issued >= IDLE_ALLOWANCE && self.demand.at.get().is_none() {
                    self.demand.until(WINDOW).await;
                }
                if !self.issuer && self.demand.at.get().is_none() {
                    let wait = PASSIVE
                        .get(background)
                        .filter(|_| background < 3 * (1 + usize::from(permitted)))
                        .map_or(WINDOW, |&(t, _)| Duration::from_millis(t));
                    self.demand
                        .until(wait.saturating_sub(started.elapsed()))
                        .await;
                }
                let passive = !self.issuer && self.demand.at.get().is_none();
                let active = schedule.active(self.demand.at.get().is_some(), permitted);
                if passive {
                    background += 1;
                } else {
                    // On a late wake let the issuer bind its listener first.
                    let origin = if self.issuer {
                        started
                    } else {
                        *self.demand.at.get()?.max(&started)
                    };
                    let delay = active.delay(foreground)?;
                    let mut remaining = delay.saturating_sub(origin.elapsed());
                    if active != Schedule::Basic
                        && let Some(last) = last_batch
                    {
                        // A delayed QR handoff must never cause catch-up bursts.
                        remaining = remaining.max(active.interval().saturating_sub(last.elapsed()));
                    }
                    sleep(remaining).await;
                    foreground += 1;
                }
                if !self.live(node) {
                    return None;
                }
                let mut available = active.allowance(permitted.min(retries(&node.state())));
                if self.demand.at.get().is_none() {
                    available = available.min(IDLE_ALLOWANCE);
                }
                let remaining = available.saturating_sub(issued);
                let count = active.batch(remaining, passive.then(|| background - 1), foreground);
                if count == 0 {
                    break;
                }
                if active == Schedule::Large
                    && foreground > SMALL_BATCHES
                    && (foreground - SMALL_BATCHES - 1).is_multiple_of(8)
                    && Tail::available(issued) != tail
                {
                    break;
                }
                let _budget = direct.pools.try_acquire().ok()?;
                issued += count;
                last_batch = Some(Instant::now());
                if let Ok(Some(conn)) = timeout(
                    Duration::from_millis(1750),
                    self.try_sources(
                        node,
                        &tokens,
                        count,
                        if passive { Schedule::Basic } else { active },
                        retired.as_ref().filter(|_| self.overlap || passive),
                        handshakes,
                    ),
                )
                .await
                {
                    return Some(conn);
                }
            }
            None
        };
        let cancelled = async {
            while self.live(node) {
                // Withdrawal of the last share must also stop its readers.
                // Check once per timer tick, not once per packet.
                if self.demand.offering() && !sharing(&node.state(), &self.peer) {
                    break;
                }
                sleep(Duration::from_millis(320)).await;
            }
        };
        tokio::select! {
            _=cancelled=>None,
            Some(c)=accept=>Some(c),
            Some(c)=self.primary_anchor(node,main,tokens.receive,&tokens.primary_reply,&tokens.prime)=>Some(c),
            Some(c)=open=>Some(c),
            Some(c)=self.listen_late(node,&tokens,rx,handshakes,capacity,tail), if retired.is_some()=>Some(c),
            else=>None
        }
    }
    // The signed primary already belongs to Quinn. Use its existing
    // indication demultiplexer, never bind a second socket to that port.
    // The stable side initiates TLS after acknowledging a matching receipt.
    async fn primary_anchor(
        &self,
        node: &Engine,
        main: &Interface,
        incoming: [u8; 20],
        reply: &[u8; 20],
        prime: &[u8; 20],
    ) -> Option<Connection> {
        if !self.bundle.stable || !self.live(node) {
            return None;
        }
        let allowed: Arc<[SocketAddr]> =
            self.addresses.iter().copied().chain(self.primary).collect();
        let (tx, mut rx) = mpsc::channel(allowed.len());
        let _guard = main.probe.watchers.subscribe(
            incoming,
            Receiver {
                addresses: allowed.clone(),
                trace: self.trace.get()?.clone(),
                round: 1,
                hit: tx,
            },
        )?;
        self.stats().sockets.fetch_add(1, Relaxed);
        for &address in allowed.iter() {
            if main.sender.send_to(prime, address).is_ok() {
                self.stats().sent.fetch_add(1, Relaxed);
            }
        }
        let mut used = Vec::new();
        while let Some(src) = rx.recv().await {
            // File handoffs have no live broker. Both directions must
            // match the signed contact exactly even after a port rewrite.
            if !self.live(node) {
                return None;
            }
            if !allowed.contains(&src) || used.contains(&src) {
                continue;
            }
            used.push(src);
            if main.sender.send_to(reply, src).is_err() {
                continue;
            }
            self.stats().sent.fetch_add(1, Relaxed);
            let open = async {
                let conn = main.connect(src, &self.peer, false).await.ok()?;
                super::super::probe(conn.clone()).await.ok()?;
                Some(conn)
            };
            if let Ok(Some(conn)) = timeout(Duration::from_millis(1400), open).await
                && self.live(node)
            {
                return Some(conn);
            }
            if used.len() >= 2 {
                break;
            }
        }
        None
    }

    async fn matched(
        &self,
        node: &Engine,
        socket: UdpSocket,
        src: SocketAddr,
        kind: Contact,
        tokens: &Tokens,
    ) -> Option<Spoke> {
        if !self.live(node) || !self.known(src) {
            return None;
        }
        self.stats().received.fetch_add(1, Relaxed);
        let response = match kind {
            Contact::Request => Some(&tokens.reply),
            Contact::Delivered if self.wait_for_delivery() && !self.overlap => Some(&tokens.send),
            Contact::Delivered => return None,
            Contact::Confirmed | Contact::Primary => None,
        };
        if let Some(packet) = response {
            socket.send_to(packet, src).await.ok()?;
            self.stats().sent.fetch_add(1, Relaxed);
        }
        let bound = socket.into_std().ok()?;
        if kind == Contact::Primary || !self.issuer {
            return accept_pair(node, bound, src, &self.peer, &|| self.live(node))
                .await
                .map(Spoke::Ready);
        }
        let main = node.direct.get()?.get(src.ip())?;
        let client = temporary_client(main, bound)?;
        client
            .connect(src, &self.peer, false)
            .await
            .ok()
            .map(Spoke::Nominate)
    }

    fn known(&self, src: SocketAddr) -> bool {
        self.primary == Some(src) || self.addresses.contains(&src)
    }

    async fn listen(
        &self,
        node: &Engine,
        socket: UdpSocket,
        tokens: &Tokens,
        first: bool,
    ) -> Option<Connection> {
        // A registered socket can complete the return path itself.
        // Give a port-preserving peer time to establish its filter.
        let payload = if self.bundle.stable {
            &tokens.prime
        } else {
            sleep(Duration::from_millis(95)).await;
            if !self.live(node) {
                return None;
            }
            &tokens.send
        };
        for &dst in self.addresses.iter().chain(self.primary.iter()) {
            if socket.send_to(payload, dst).await.is_ok() {
                self.stats().sent.fetch_add(1, Relaxed);
            }
        }
        let nominate = first && self.bundle.stable && self.issuer;
        if nominate {
            sleep(STEP).await;
            if !self.live(node) {
                return None;
            }
            if socket
                .send_to(&tokens.send, self.addresses[0])
                .await
                .is_ok()
            {
                self.stats().sent.fetch_add(1, Relaxed);
            }
        }
        let mut buf = [0; 21];
        for _ in 0..32 {
            let (n, src) = socket.recv_from(&mut buf).await.ok()?;
            if !self.known(src) {
                continue;
            }
            let requested = !self.bundle.stable || (nominate && src == self.addresses[0]);
            if let Some(kind) = tokens.parse(&buf[..n], requested) {
                return match self.matched(node, socket, src, kind, tokens).await? {
                    Spoke::Ready(c) => Some(c),
                    Spoke::Nominate(c) => {
                        super::super::probe(c.clone()).await.ok()?;
                        Some(c)
                    }
                };
            }
        }
        None
    }

    async fn receive_check(
        &self,
        socket: &UdpSocket,
        tokens: &Tokens,
        delivery: Option<&Delivery>,
    ) -> Option<(SocketAddr, Contact)> {
        let mut buf = [0; 21];
        for _ in 0..12 {
            let (n, src) = socket.recv_from(&mut buf).await.ok()?;
            if !self.known(src) {
                continue;
            }
            if let Some(kind) = tokens.parse(&buf[..n], true) {
                return Some((src, kind));
            }
            if delivery.is_some_and(|d| d.claim(&buf[..n])) {
                return Some((src, Contact::Delivered));
            }
        }
        None
    }

    // Earlier sockets can receive a later batch, or the issuer opening a
    // delayed file. Retiring a socket never starts a new sending batch.
    async fn listen_late(
        &self,
        node: &Engine,
        tokens: &Tokens,
        mut retired: tokio::sync::mpsc::Receiver<UdpSocket>,
        handshakes: &tokio::sync::Semaphore,
        capacity: Capacity,
        tail: Option<Tail>,
    ) -> Option<Connection> {
        let mut replies = FuturesUnordered::new();
        let slots = tail.map_or_else(|| capacity.listeners(), |plan| plan.0);
        let delivery = tokens
            .delivery
            .as_ref()
            .filter(|_| !self.overlap && self.wait_for_delivery());
        loop {
            tokio::select! {
                Some(socket) = retired.recv() => {
                    if replies.len() >= slots {
                        continue;
                    }
                    replies.push(async move {
                        let age = self.demand.at.get().map(Instant::elapsed);
                        let wait = if self.wait_for_delivery() && age.is_none() {
                            DELIVERY_WAIT
                        } else {
                            let wait = capacity.linger(age, self.demand.offering());
                            tail.map_or(wait, |plan| plan.linger(wait))
                        };
                        let (src, kind) = timeout(wait,
                            self.receive_check(&socket, tokens, delivery)).await.ok()??;
                        let _permit = handshakes.try_acquire().ok()?;
                        let reply = self.matched(node, socket, src, kind, tokens);
                        timeout(Duration::from_millis(1750), reply).await.ok()?
                    });
                }
                Some(reply) = replies.next(), if !replies.is_empty() => {
                    if !self.live(node) {
                        return None;
                    }
                    match reply {
                        Some(Spoke::Ready(c)) => return Some(c),
                        Some(Spoke::Nominate(c)) if super::super::probe(c.clone()).await.is_ok() => return Some(c),
                        _ => {}
                    }
                }
                else => return None
            }
        }
    }

    async fn try_sources(
        &self,
        node: &Engine,
        tokens: &Tokens,
        count: usize,
        schedule: Schedule,
        retired: Option<&tokio::sync::mpsc::Sender<UdpSocket>>,
        handshakes: &tokio::sync::Semaphore,
    ) -> Option<Connection> {
        let reserved = Direct::reserved(node);
        let mut pending = FuturesUnordered::new();
        // Every destination comes
        // from one approved, signed receipt, never a port estimate.
        for stagger in 0..count {
            let Ok(socket) = Interface::check_socket() else {
                continue;
            };
            let Ok(addr) = socket.local_addr() else {
                continue;
            };
            if addr.port() < 1024 || reserved.contains(&(false, addr.port())) {
                continue;
            }
            let Ok(socket) = UdpSocket::from_std(socket) else {
                continue;
            };
            self.stats().sockets.fetch_add(1, Relaxed);
            pending.push(async move {
                if schedule != Schedule::Basic && stagger > 0 {
                    sleep(Duration::from_millis(stagger as u64)).await;
                }
                for &dst in self.addresses.iter().chain(self.primary.iter()) {
                    if !self.live(node) {
                        return None;
                    }
                    if socket.send_to(&tokens.send, dst).await.is_err() {
                        continue;
                    }
                    self.stats().sent.fetch_add(1, Relaxed);
                    let receive = self.receive_check(&socket, tokens, None);
                    // Late acknowledgements for earlier contacts are valid on
                    // the same source socket. Keep a longer final receive window.
                    let last = Some(dst) == self.primary;
                    if let Ok(Some((src, kind))) = timeout(schedule.dwell(last), receive).await {
                        let _permit = handshakes.try_acquire().ok()?;
                        return self.matched(node, socket, src, kind, tokens).await;
                    }
                }
                if let Some(readers) = retired {
                    let _ = readers.try_send(socket);
                }
                None
            });
        }
        while let Some(result) = pending.next().await {
            if !self.live(node) {
                return None;
            }
            match result {
                Some(Spoke::Ready(c)) => return Some(c),
                Some(Spoke::Nominate(c)) if super::super::probe(c.clone()).await.is_ok() => {
                    return Some(c);
                }
                _ => {}
            }
        }
        None
    }
    async fn deliver(self, node: Arc<Engine>, conn: Connection) {
        {
            let mut st = node.state();
            if !active(&st, &self.peer, self.at, self.bundle.network) || st.recent_quic(&self.peer)
            {
                return;
            }
            let trace = self.trace.get().expect("activated").clone();
            let _ = trace.hit.set("file");
            trace.finish();
            // Do not send a winning reverse connection to a queued app
            // port while the actual dialer is holding the per-peer lock.
            if let Some(sid) = self.demand.dialing.lock().unwrap().as_ref()
                && let Some(s) = st.sessions.get(sid)
                && s.peer == self.peer
                && s.is_offline()
                && s.outgoing
                && !s.is_notice()
                && s.awaiting_direct()
                && s.usable_path(&st)
            {
                s.offer_reverse(conn.clone());
            }
            // If this request is cancelled before consuming the offer,
            // the next authorized dial may still use the same transport.
            st.file_checks.ready = Some(Ready {
                peer: self.peer.clone(),
                at: self.at,
                network: self.bundle.network,
                started: Instant::now(),
                conn: conn.clone(),
            });
        }
        drop(self.demand);
        super::super::serve_channel(node, conn, self.peer, None, self.trace.into_inner()).await;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn addr(port: u16) -> SocketAddr {
        SocketAddr::from(([203, 0, 113, 41], port))
    }
    pub(super) const SLOTS: &str = "a7ac0f12000000000000000000000000";
    pub(super) fn signed() -> Hints {
        Hints::new(
            vec![
                addr(6001),
                SocketAddr::from(([192, 168, 5, 1], 6001)),
                addr(6002),
                addr(6003),
            ],
            vec![],
        )
    }
    pub(super) fn sockets() -> Bundle {
        Bundle {
            document: String::new(),
            expires: now() + 60,
            network: connectivity::generation(),
            stable: true,
            tcp: None,
            sockets: Vec::new(),
        }
    }
    #[test]
    fn only_the_right_committed_receipt_can_use_temporary_mappings() {
        let mut files = FileChecks::default();
        files.issue("offer", Some(sockets()));
        let mut hints = signed();
        let normal = invitation(SLOTS, &hints).to_vec();
        assert_eq!(normal.len(), 2);
        files.prepare("different", "reply", "peer", SLOTS, &mut hints);
        assert_eq!(hints.udp, normal);
        assert!(files.matched.is_none() && files.issued.is_some());
        files.prepare("offer", "reply", "peer", SLOTS, &mut signed());
        let exchange = files.matched.as_ref().unwrap();
        assert!(exchange.issuer && !exchange.committed);
        assert_eq!(exchange.primary, Some(addr(6001)));
        assert_eq!(exchange.addresses, [addr(6002), addr(6003)]);
        files.commit(Some("wrong"));
        assert!(files.matched.is_none() && files.issued.is_none());
        files.issue("reply", Some(sockets()));
        files.prepare("reply", "reply", "peer", SLOTS, &mut signed());
        files.commit(Some("reply"));
        let pairing = files.matched.as_mut().unwrap();
        assert!(!pairing.issuer && pairing.committed);
        pairing.bundle.expires = now();
        files.prune();
        assert!(files.matched.is_none());
    }

    #[test]
    fn foreground_overlap_needs_rewritten_ports_on_both_sides() {
        let remapped = SLOTS.replacen(TEMP_PREFIX, REMAPPED_PREFIX, 1);
        for (nonce, stable, expected) in [
            (&remapped[..], false, cfg!(target_pointer_width = "64")),
            (&remapped[..], true, false),
            (SLOTS, false, false),
        ] {
            let mut own = sockets();
            own.stable = stable;
            let peer = Remote::take(nonce, &mut signed()).unwrap();
            let job = peer
                .bind(own, "peer".into(), false, "reply".into())
                .unwrap();
            assert_eq!(job.overlap, expected);
        }
    }

    #[test]
    fn waiting_for_delivery_does_not_extend_the_older_document() {
        let at = now();
        let mut hints = signed();
        let mut local = sockets();
        local.stable = false;
        local.expires = at + SAMPLE_LIFETIME;
        hints.at = at - 60;
        let remote = Remote::take(SLOTS, &mut hints).unwrap();
        let job = remote
            .bind(local, "peer".into(), false, "reply".into())
            .unwrap();
        assert_eq!(job.bundle.expires, at + 30);
        assert_eq!(job.wait_for_delivery(), cfg!(target_pointer_width = "64"));
        assert!(!job.overlap);
        for (issuer, stable) in [(true, false), (false, true)] {
            let mut local = sockets();
            local.stable = stable;
            let remote = Remote::take(SLOTS, &mut signed()).unwrap();
            let job = remote
                .bind(local, "peer".into(), issuer, "reply".into())
                .unwrap();
            assert!(!job.wait_for_delivery());
        }
        let mut expired = signed();
        expired.at = at - SAMPLE_LIFETIME;
        let old = Remote::take(SLOTS, &mut expired).unwrap();
        assert!(
            old.bind(sockets(), "peer".into(), false, "reply".into())
                .is_none()
        );
    }

    #[test]
    fn delayed_delivery_can_elicit_one_check_only_on_the_responder() {
        let issuer = Tokens::new("ticket", true);
        let responder = Tokens::new("ticket", false);
        let old = Tokens::new("old", true);
        assert!(issuer.delivery.is_none());
        let receipt = responder.delivery.as_ref().unwrap();
        for packet in [old.prime, responder.prime, issuer.send, issuer.reply] {
            assert!(!receipt.claim(&packet));
        }
        assert!(!receipt.claim(&issuer.prime[..19]));
        assert!(receipt.claim(&issuer.prime));
        assert!(!receipt.claim(&issuer.prime));
        assert_eq!(responder.parse(&issuer.prime, true), None);
    }

    #[test]
    fn fixed_or_ambiguous_hints_do_not_trigger_automatic_checks() {
        let mut files = FileChecks::default();
        files.issue("offer", Some(sockets()));
        let mut fixed = signed();
        fixed.fixed.push(addr(6400));
        assert_eq!(invitation(SLOTS, &fixed), fixed.udp);
        files.prepare("offer", "reply", "peer", SLOTS, &mut fixed);
        assert_eq!(fixed.udp.len(), 4);
        let mut other = signed();
        other.udp[3] = SocketAddr::from(([203, 0, 113, 42], 6003));
        files.prepare("offer", "reply", "peer", SLOTS, &mut other);
        assert_eq!(other.udp.len(), 4);
        let mut duplicate = signed();
        duplicate.udp[3] = addr(6002);
        files.prepare("offer", "reply", "peer", SLOTS, &mut duplicate);
        assert!(files.matched.is_none());
        let mut stale = sockets();
        stale.network = stale.network.wrapping_add(1);
        files.issue("offer", Some(stale));
        files.prepare("offer", "reply", "peer", SLOTS, &mut signed());
        assert!(files.matched.is_none());
        assert!(!enabled(&Settings::default()));
    }

    #[test]
    fn typed_files_keep_legacy_candidates_and_require_bilateral_tcp() {
        let mut files = FileChecks::default();
        let mut legacy = signed();
        legacy.tcp.push(addr(7200));
        let untagged = "ffffffffffffffffffffffffffffffff";
        assert_eq!(invitation(untagged, &legacy), legacy.udp);
        files.issue("offer", Some(sockets()));
        files.prepare("offer", "reply", "peer", untagged, &mut legacy);
        assert_eq!(legacy.tcp, [addr(7200)]);
        assert!(files.matched.is_none() && files.issued.is_some());
        let mut tcp = sockets();
        tcp.tcp = Some(7201);
        let nonce = tcp.nonce();
        assert_eq!(nonce.len(), 32);
        let mut hint = Hints::new(vec![], vec![addr(7200)]);
        files.prepare("offer", "reply", "peer", &nonce, &mut hint);
        assert!(hint.tcp.is_empty() && files.matched.is_none());
        files.issue("offer", Some(tcp));
        let mut conflicting = Hints::new(
            vec![addr(7300)],
            vec![SocketAddr::from(([203, 0, 113, 42], 7200))],
        );
        files.prepare("offer", "reply", "peer", &nonce, &mut conflicting);
        assert!(files.matched.is_none());
        let mut hint = Hints::new(vec![], vec![addr(7200)]);
        files.prepare("offer", "reply", "peer", &nonce, &mut hint);
        let pair = files.matched.as_ref().unwrap();
        assert!(hint.tcp.is_empty() && pair.primary.is_none() && pair.addresses.is_empty());
        assert_eq!(pair.tcp, Some(addr(7200)));
        assert!(!pair.committed);
    }

    #[test]
    fn check_roles_accept_crossing_requests_but_not_echoes_or_old_tickets() {
        let a = Tokens::new("a", true);
        let b = Tokens::new("a", false);
        let other = Tokens::new("b", false);
        for (ours, theirs) in [(&a, &b), (&b, &a)] {
            assert_eq!(ours.parse(&theirs.send, true), Some(Contact::Request));
            assert_eq!(ours.parse(&theirs.send, false), Some(Contact::Request));
            assert_eq!(ours.parse(&theirs.reply, true), Some(Contact::Confirmed));
            assert_eq!(
                ours.parse(&theirs.primary_reply, true),
                Some(Contact::Primary)
            );
            for data in [
                ours.send,
                ours.reply,
                ours.primary_reply,
                theirs.prime,
                other.send,
                other.reply,
            ] {
                assert_eq!(ours.parse(&data, true), None);
            }
            assert_eq!(ours.parse(&theirs.reply, false), None);
            assert_eq!(ours.parse(&theirs.primary_reply, false), None);
        }
    }

    #[test]
    fn only_a_new_share_for_this_pair_can_wake_a_pending_check() {
        let pending = Arc::new(Demand::default());
        let files = FileChecks {
            active: Some(("phone".into(), Arc::downgrade(&pending))),
            ..FileChecks::default()
        };
        files.shared_with("work");
        assert!(pending.at.get().is_none());
        files.shared_with("phone");
        let at = *pending.at.get().unwrap();
        assert!(pending.offering());
        files.shared_with("phone");
        pending.request("local");
        assert_eq!(pending.at.get(), Some(&at));
        assert!(!pending.offering());
        assert_eq!(pending.dialing.lock().unwrap().as_deref(), Some("local"));
    }

    #[test]
    fn retained_sockets_only_share_the_original_foreground_deadline() {
        assert_eq!(Capacity::Basic.listeners(), IDLE_ALLOWANCE);
        assert!(Capacity::Rolling.listeners() <= 300);
        assert_eq!(Capacity::Full.listeners(), 1196);
        let last = Schedule::Mutual.delay(MUTUAL_BATCHES - 1).unwrap();
        let end = Capacity::Full.linger(Some(Duration::ZERO), false);
        assert!(end > last + Schedule::Mutual.interval() && end < Duration::from_millis(8760));
        assert_eq!(Capacity::Full.linger(Some(last), false), end - last);
        assert_eq!(Capacity::Full.linger(Some(end), false), Duration::ZERO);
        let share_end = end + OPEN_GRACE;
        assert!(share_end < DELIVERY_WAIT && share_end < WINDOW);
        assert_eq!(Capacity::Full.linger(Some(last), true), share_end - last);
        assert_eq!(Capacity::Full.linger(Some(share_end), true), Duration::ZERO);
        for offering in [false, true] {
            assert_eq!(Capacity::Full.linger(None, offering), BATCH_OVERLAP);
            assert_eq!(
                Capacity::Rolling.linger(Some(Duration::ZERO), offering),
                BATCH_OVERLAP
            );
            assert_eq!(
                Capacity::Basic.linger(Some(Duration::ZERO), offering),
                BATCH_OVERLAP
            );
        }
    }

    #[test]
    fn signed_handoff_has_a_finite_cadence_even_when_idle() {
        assert_eq!(
            PASSIVE.iter().map(|(_, n)| *n).sum::<usize>(),
            IDLE_ALLOWANCE
        );
        for schedule in [
            Schedule::Basic,
            Schedule::Paced,
            Schedule::Mutual,
            Schedule::Large,
        ] {
            let count = schedule.batches();
            let mut previous = Duration::ZERO;
            for index in 0..count {
                let t = schedule.delay(index).unwrap();
                assert!(previous < t && t < Duration::from_secs(8));
                if index != 0 {
                    assert!(t - previous >= schedule.interval());
                }
                previous = t;
            }
            assert!(schedule.delay(count).is_none());
        }
        assert!(Schedule::Paced.allowance(4) * (BACKUPS + 1) <= 4025);
        assert!(Schedule::Mutual.allowance(4) * (BACKUPS + 1) <= 8372);
        assert!(Schedule::Large.allowance(4) * (BACKUPS + 1) <= 21574);
        assert_eq!(Schedule::Large.active(false, 2), Schedule::Paced);
        assert_eq!(Schedule::Large.active(true, 1), Schedule::Paced);
        let span = Schedule::Large.dwell(false) * BACKUPS as u32 + Schedule::Large.dwell(true);
        assert!(span + Duration::from_millis(LARGE_BATCH as u64) < Schedule::Large.interval());
        assert_eq!(Schedule::Mutual.allowance(0), Schedule::Basic.allowance(0));
        assert!(Schedule::Basic.allowance(4) <= IDLE_ALLOWANCE);
    }

    #[test]
    fn receive_tail_leaves_space_for_other_flows_and_rechecks_current_pressure() {
        let wait = Duration::from_secs(6);
        assert_eq!(Tail::budget(1023, 16, 0), None);
        for (limit, other, slots, ms) in [
            (1024, 128, Tail::TIGHT, 1050),
            (2048, 192, Tail::MEDIUM, 2700),
            (4096, 256, LARGE_LIMIT, 6000),
        ] {
            let plan = Tail::budget(limit, other, 0).unwrap();
            assert_eq!(plan.0, slots);
            assert_eq!(plan.linger(wait), Duration::from_millis(ms));
            assert_eq!(plan.linger(Duration::ZERO), Duration::ZERO);
            assert_eq!(Tail::budget(limit, other + 1, 0), None);
            assert_eq!(Tail::budget(limit, other + slots, LARGE_LIMIT), Some(plan));
            assert_eq!(Tail::budget(limit, other + slots + 1, LARGE_LIMIT), None);
        }
    }

    #[test]
    fn extra_file_batches_require_capacity_demand_and_complete_signed_samples() {
        assert_eq!(Schedule::select(Capacity::Basic, 6, 6), Schedule::Basic);
        assert_eq!(Schedule::select(Capacity::Rolling, 6, 6), Schedule::Paced);
        assert_eq!(Schedule::select(Capacity::Full, 5, 6), Schedule::Paced);
        assert_eq!(Schedule::select(Capacity::Full, 6, 5), Schedule::Paced);
        let available = Schedule::select(Capacity::Full, 6, 6);
        assert_eq!(available.active(false, 2), Schedule::Paced);
        assert_eq!(available.active(true, 1), Schedule::Paced);
        assert_eq!(available.active(true, 2), Schedule::Mutual);
        let last = available.dwell(false) * BACKUPS as u32 + available.dwell(true);
        assert!(last + Duration::from_millis(WIDE as u64) < available.interval());
    }

    #[test]
    fn a_late_dial_never_restarts_the_pairing_budget() {
        for limit in 0..=4 {
            for schedule in [
                Schedule::Basic,
                Schedule::Paced,
                Schedule::Mutual,
                Schedule::Large,
            ] {
                let allowed = schedule.allowance(limit);
                assert!(
                    allowed
                        <= if cfg!(target_pointer_width = "32") {
                            24
                        } else if schedule == Schedule::Large {
                            LARGE_LIMIT
                        } else if schedule == Schedule::Mutual {
                            1196
                        } else if schedule == Schedule::Paced {
                            575
                        } else {
                            86
                        }
                );
                for passive in 0..=3 * (1 + usize::from(limit.min(2))) {
                    let mut spent = 0;
                    for i in 0..passive {
                        spent += slots(allowed - spent, Some(i));
                    }
                    assert!(spent <= IDLE_ALLOWANCE);
                    for batch in 1..=schedule.batches() {
                        let n = schedule.batch(allowed - spent, None, batch);
                        assert!(n < WIDE || (schedule == Schedule::Large && n <= LARGE_BATCH));
                        spent += n;
                    }
                    assert_eq!(spent, allowed);
                }
            }
        }
    }
}
