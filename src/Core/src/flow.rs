//! Online authorization is per stream or UDP source. The stream preface binds
//! the controller's proposal to the authenticated channel before dialing a target.
use crate::{
    attempt::Attempt,
    engine::{DatagramDrop, Engine, Listener, State, reason},
    http::Tunnel,
    identity::PeerProtocol,
    model::*,
    offline::{Carrier, Outbound},
    pump::{self, PendingPacket, Port},
};
use anyhow::{Context, Result, bail, ensure};
use bytes::Bytes;
use portable_atomic::AtomicU64;
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    net::SocketAddr,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::Relaxed},
    },
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, UdpSocket},
    sync::mpsc,
    time::{interval, timeout},
};
use tokio_util::sync::CancellationToken;

mod preparation;
pub(crate) use preparation::Preparations;

pub const HEADER_LEN: usize = 41;

// Both carriers use exactly the same header. The two IDs have already
// passed length and alphabet checks before a Session can be created.
pub(crate) fn preface(
    sid: &str,
    mapping: &str,
    revision: u32,
    protocol: Protocol,
) -> [u8; HEADER_LEN] {
    let mut out = [0; HEADER_LEN];
    out[..4].copy_from_slice(b"AWA1");
    hex::decode_to_slice(sid, &mut out[4..20]).unwrap();
    hex::decode_to_slice(mapping, &mut out[20..36]).unwrap();
    out[36..40].copy_from_slice(&revision.to_be_bytes());
    out[40] = match protocol {
        Protocol::Tcp => 1,
        Protocol::Udp => 2,
        Protocol::Ip => 3,
        Protocol::Catalog => 4,
    };
    out
}

pub struct Link {
    pub protocol: PeerProtocol,
    pub direct: bool,
    pub carrier: &'static str,
    pub wire: Tunnel,
    pub quic: Option<quinn::Connection>,
}

impl Link {
    pub fn tcp(wire: Tunnel, protocol: PeerProtocol) -> Self {
        Self {
            protocol,
            direct: true,
            carrier: "tcp",
            wire,
            quic: None,
        }
    }
    pub fn supports_networks(&self) -> bool {
        self.negotiated().extended()
    }
    pub fn negotiated(&self) -> PeerProtocol {
        match self.quic.as_ref() {
            None => self.protocol,
            Some(conn) => conn
                .handshake_data()
                .and_then(|h| h.downcast::<quinn::crypto::rustls::HandshakeData>().ok())
                .and_then(|h| PeerProtocol::negotiated(h.protocol.as_deref(), false).ok())
                .unwrap_or(PeerProtocol::Legacy),
        }
    }
    pub fn quic(wire: Tunnel, conn: quinn::Connection) -> Self {
        Self {
            direct: true,
            carrier: "quic",
            wire,
            protocol: PeerProtocol::Legacy,
            quic: Some(conn),
        }
    }
}

enum Message {
    Ready(Box<Signal>),
    Direct(Link),
    Relay,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum RelayStep {
    AwaitReady,
    AwaitSelection,
    Selected,
}
struct Lease {
    until: u64,
    deadline: Instant,
    renew: Instant,
    last_request: Option<Instant>,
}

impl Lease {
    // Monotonic time covers a backwards wall-clock adjustment. Absolute
    // expiry covers suspend on systems whose monotonic clock pauses in sleep.
    fn live(&self, time: u64, instant: Instant, created: u64, start: Instant) -> bool {
        self.until > time
            && instant < self.deadline
            && time.saturating_add(2)
                >= created.saturating_add(instant.saturating_duration_since(start).as_secs())
    }
}

struct DatagramRoute {
    connection: usize,
    send: mpsc::Sender<Bytes>,
    recv: Option<mpsc::Receiver<Bytes>>,
}

pub struct Session {
    pub sid: String,
    pub route: String,
    pub peer: String,
    pub generation: u64,
    pub outgoing: bool,
    pub stop: CancellationToken,
    pub protocol: Protocol,
    pub video: bool,
    pub video_drops: AtomicU64,
    pub streaming_until: AtomicU64,
    pub sent: AtomicU64,
    pub received: AtomicU64,
    pub activity: AtomicU64,
    pub start: Instant,
    pub path: Mutex<&'static str>,
    pub handshake: AtomicU64,
    pub attempt: Option<Arc<Attempt>>,
    connection: Mutex<Option<quinn::Connection>>,
    mapping: String,
    revision: u32,
    pub mode: Mode,
    transport: Outbound,
    relay_carrier: Carrier,
    helper_only: bool,
    policy_expiry: u64,
    created: u64,
    granted: Mutex<Lease>,
    selected: AtomicBool,
    reversed: Mutex<Option<quinn::Connection>>,
    wake: tokio::sync::Notify,
    reverse_started: AtomicBool,
    pub(crate) search: crate::catalog::Search,
    pub(crate) rounds: std::sync::OnceLock<crate::direct::traversal::Rounds>,
    pub(crate) traversal: Mutex<Option<Arc<crate::direct::traversal::Report>>>,
    draining: AtomicBool,
    autonomous: AtomicBool,
    tcp_reverse: Mutex<Option<Link>>,
    tcp_ready: tokio::sync::Notify,
    carrier: Mutex<&'static str>,
    inbox: mpsc::Sender<Message>,
    udp: Mutex<Option<DatagramRoute>>,
}

type Preflight = Option<Box<(Link, Instant)>>;

enum Request {
    Connect(Port, Arc<Attempt>, Preflight),
    Forward(SocketAddr),
}

struct Job {
    session: Arc<Session>,
    messages: mpsc::Receiver<Message>,
    request: Request,
}

impl Session {
    fn prepare(
        st: &State,
        route: &str,
        share: &Share,
        mode: Mode,
        signal: Signal,
        request: Request,
        expiry: u64,
    ) -> Job {
        let (inbox, messages) = mpsc::channel(4);
        let start = Instant::now();
        let session = Arc::new(Self {
            sid: signal.sid,
            route: route.into(),
            peer: signal.peer,
            generation: st.generation,
            outgoing: matches!(request, Request::Connect(..)),
            search: match &request {
                Request::Connect(
                    Port::Catalog(Some(crate::catalog::Response::List(_, search))),
                    ..,
                ) => *search,
                _ => crate::catalog::Search::default(),
            },
            attempt: match &request {
                Request::Connect(_, attempt, _) => Some(attempt.clone()),
                Request::Forward(_) => None,
            },
            stop: match &request {
                Request::Connect(_, attempt, _) => attempt.stop.clone(),
                Request::Forward(_) => CancellationToken::new(),
            },
            protocol: share.protocol,
            video: share.bundle.as_ref().is_some_and(|b| {
                b.app == crate::catalog::Preset::Moonlight
                    && b.app
                        .ports()
                        .get(usize::from(b.slot))
                        .is_some_and(|p| p.0 == Protocol::Udp && p.1 == 47998)
            }),
            video_drops: AtomicU64::new(if matches!(request, Request::Connect(..)) {
                u64::MAX
            } else {
                0
            }),
            streaming_until: AtomicU64::new(0),
            sent: AtomicU64::new(0),
            received: AtomicU64::new(0),
            activity: AtomicU64::new(0),
            mapping: share.mapping.clone(),
            revision: share.revision,
            mode,
            transport: st.profile.personal.transport,
            relay_carrier: st.profile.personal.carrier,
            helper_only: mode == Mode::Relay
                && st.profile.personal.transport == Outbound::Relay
                && st.profile.personal.pair.is_some()
                && matches!(request, Request::Connect(..)),
            created: now(),
            policy_expiry: expiry,
            granted: Mutex::new(Lease {
                until: 0,
                deadline: start + Duration::from_secs(10),
                renew: start,
                last_request: None,
            }),
            start,
            path: Mutex::new("opening"),
            handshake: AtomicU64::new(0),
            connection: Mutex::new(None),
            selected: AtomicBool::new(false),
            reversed: Mutex::new(None),
            wake: tokio::sync::Notify::new(),
            reverse_started: AtomicBool::new(false),
            rounds: Default::default(),
            traversal: Mutex::default(),
            draining: AtomicBool::new(false),
            autonomous: AtomicBool::new(false),
            tcp_reverse: Mutex::new(None),
            tcp_ready: tokio::sync::Notify::new(),
            carrier: Mutex::new("pending"),
            inbox,
            udp: Mutex::new(None),
        });
        Job {
            session,
            messages,
            request,
        }
    }

    pub(crate) fn quic_active(&self) -> bool {
        self.connection
            .lock()
            .unwrap()
            .as_ref()
            .is_some_and(|c| c.close_reason().is_none())
    }
    pub fn uses_quic(&self, connection: usize) -> bool {
        self.connection
            .lock()
            .unwrap()
            .as_ref()
            .is_some_and(|c| c.stable_id() == connection)
    }
    pub fn view(&self, state: &State) -> Value {
        let (ping, family, quic, interrupted) = self
            .connection
            .lock()
            .unwrap()
            .as_ref()
            .map(|c| {
                // These counters belong to the physical QUIC path. They are
                // shared by all mappings on it. Never expose socket addresses.
                let p = c.stats().path;
                (
                    Some(p.rtt.as_micros() as u64),
                    Some(crate::dial::family(c.remote_address().ip())),
                    Some(json!({
                        "minRttUs":p.min_rtt.as_micros() as u64,
                        "cwnd":p.cwnd,"mtu":p.current_mtu,
                        "packetsSent":p.sent_packets,"packetsLost":p.lost_packets,
                        "congestionEvents":p.congestion_events
                    })),
                    c.close_reason().is_some() || state.path_interrupted(&self.peer, c.stable_id()),
                )
            })
            .unwrap_or_else(|| {
                let lost = crate::connectivity::loss().is_some_and(|at| {
                    self.start < at && at.elapsed() >= crate::connectivity::HANDOVER
                });
                (None, None, None, lost)
            });
        let until = self.granted.lock().unwrap().until;
        let drops = self.video_drops.load(Relaxed);
        let video_drops = (self.video && drops != u64::MAX).then_some(drops);
        let sending_video = self.video
            && self.streaming_until.load(Relaxed) > self.start.elapsed().as_millis() as u64;
        json!({"id":self.sid,"route":self.route,"peer":self.peer,"protocol":self.protocol,
            "outgoing":self.outgoing,"path":*self.path.lock().unwrap(),"started":self.created,
            "sent":self.sent.load(Relaxed),"received":self.received.load(Relaxed),"rttUs":ping,
            "family":family,"quic":quic,"video":self.video,"videoDrops":video_drops,"senderControl":sending_video.then_some("stream"),"setupUs":self.handshake.load(Relaxed),"until":until,
            "offline":self.is_offline(),"carrier":*self.carrier.lock().unwrap(),
            "interrupted":interrupted, "draining":self.draining.load(Relaxed)})
    }
    pub fn header(&self) -> [u8; HEADER_LEN] {
        let mut head = preface(&self.sid, &self.mapping, self.revision, self.protocol);
        if self.is_offline() {
            head[..4].copy_from_slice(b"AWAO");
        }
        head
    }
    // Only the preparatory directory request can ask for a fresh grant.
    // Never replay a target connection, notification, or application data.
    pub(crate) fn retry_traversal(&self) -> bool {
        self.search.index < self.search.limit
            && self.protocol == Protocol::Catalog
            && !self.is_notice()
            && self.mode == Mode::Auto
            && !self.is_offline()
            && self.valid()
            && self
                .traversal
                .lock()
                .unwrap()
                .as_ref()
                .is_some_and(|t| t.used_second_pool())
    }
    // Only an interactive directory read or a device-local listener may
    // spend the configured retry budget. A helper must have negotiated
    // the checks protocol, and must be present before the first attempt.
    pub(crate) fn assisted_limit(&self, st: &State) -> u8 {
        if !self.outgoing
            || !self.is_offline()
            || self.is_notice()
            || self.mode == Mode::Relay
            || !self.transport.quic()
            || !st.profile.personal.transport.quic()
            || !st.helper.checks
            || !st.helper.connected
            || st.profile.personal.helper.is_none()
            || st.profile.personal.paired(&self.peer).is_none()
            || !self.usable_path(st)
        {
            return 0;
        }
        if self.protocol == Protocol::Catalog {
            return self.search.limit.min(st.profile.personal.retry_limit());
        }
        if self.protocol.port()
            && st.profile.accesses.iter().any(|a| {
                a.id == self.route
                    && a.enabled
                    && a.listen.ip().is_loopback()
                    && a.source.is_none()
                    && a.share.peer == self.peer
                    && a.share.revision == self.revision
            })
        {
            return st.profile.personal.retry_limit();
        }
        0
    }
    pub fn awaiting_direct(&self) -> bool {
        self.mode != Mode::Relay
            && !self.selected.load(Relaxed)
            && !self.stop.is_cancelled()
            && (!self.outgoing || *self.path.lock().unwrap() == "opening")
    }
    pub fn offer_reverse(&self, conn: quinn::Connection) {
        if self.outgoing
            && self.transport.quic()
            && self.awaiting_direct()
            && self.valid()
            && *self.path.lock().unwrap() == "opening"
        {
            let mut slot = self.reversed.lock().unwrap();
            if slot.is_none() {
                *slot = Some(conn);
                self.wake.notify_one();
            }
        }
    }
    pub async fn reverse(&self) -> quinn::Connection {
        loop {
            self.wake.notified().await;
            if let Some(c) = self.reversed.lock().unwrap().take()
                && c.close_reason().is_none()
            {
                return c;
            }
        }
    }
    pub fn offer_tcp(&self, link: Link) {
        if self.transport == Outbound::Quic {
            return;
        }
        let mut slot = self.tcp_reverse.lock().unwrap();
        if slot.is_none() {
            *slot = Some(link);
            self.tcp_ready.notify_one();
        }
    }
    pub async fn reverse_tcp(&self) -> Link {
        loop {
            self.tcp_ready.notified().await;
            if let Some(link) = self.tcp_reverse.lock().unwrap().take() {
                return link;
            }
        }
    }
    pub fn offer_direct(&self, link: Link) {
        if self.awaiting_direct() && !self.selected.swap(true, Relaxed) {
            let _ = self.inbox.try_send(Message::Direct(link));
        }
    }
    fn reserve_datagrams(&self, link: &Link) {
        let Some(quic) = &link.quic else {
            return;
        };
        if !matches!(self.protocol, Protocol::Udp | Protocol::Ip) {
            return;
        }
        let (send, recv) = mpsc::channel(if self.video && self.outgoing { 256 } else { 64 });
        *self.udp.lock().unwrap() = Some(DatagramRoute {
            connection: quic.stable_id(),
            send,
            recv: Some(recv),
        });
    }
    pub fn data_channel(&self) -> Result<mpsc::Receiver<Bytes>> {
        self.udp
            .lock()
            .unwrap()
            .as_mut()
            .and_then(|r| r.recv.take())
            .context("not_ready")
    }
    pub fn deliver(&self, id: usize, packet: Bytes) -> Result<(), DatagramDrop> {
        if self.stop.is_cancelled() || !self.valid() {
            return Err(DatagramDrop::Closed);
        }
        self.udp
            .lock()
            .unwrap()
            .as_ref()
            .filter(|r| r.connection == id)
            .ok_or(DatagramDrop::Closed)?
            .send
            .try_send(packet)
            .map_err(Into::into)
    }

    pub fn stop_helper(&self) {
        if *self.carrier.lock().unwrap() == "helper" {
            self.stop.cancel();
        }
    }
    pub fn is_offline(&self) -> bool {
        self.autonomous.load(Relaxed)
    }
    pub fn is_notice(&self) -> bool {
        self.protocol == Protocol::Catalog && self.revision == crate::catalog::NOTICE_REVISION
    }
    fn permission(&self, st: &State) -> Option<u64> {
        if self.mode == Mode::Relay && !self.helper_only {
            return None;
        }
        st.offline_until(
            &self.peer,
            &self.mapping,
            self.revision,
            self.protocol,
            self.outgoing,
        )
    }
    fn activate_offline(&self, st: &State) -> bool {
        let Some(until) = self.permission(st) else {
            return false;
        };
        let time = now();
        if time >= until {
            return false;
        }
        let mut lease = self.granted.lock().unwrap();
        // A clock adjustment, wake-up or late grant may never resurrect a dead flow.
        if self.stop.is_cancelled()
            || Instant::now() >= lease.deadline
            || lease.until != 0 && time >= lease.until
        {
            return false;
        }
        if lease.until != until {
            lease.until = until;
            lease.deadline = Instant::now() + Duration::from_secs(until - time);
            lease.renew = lease.deadline;
        }
        self.autonomous.store(true, Relaxed);
        if let Some(attempt) = &self.attempt {
            attempt.granted();
        }
        true
    }
    pub(crate) fn usable_path(&self, st: &State) -> bool {
        if self.is_offline() {
            self.permission(st).is_some() && self.valid()
        } else {
            self.generation == st.generation && st.approved(&self.peer)
        }
    }
    pub fn drain(&self, st: &State) {
        if self.is_offline() {
            return;
        }
        let path = *self.path.lock().unwrap();
        if path == "direct" && self.activate_offline(st) {
            return;
        }
        // Never give a still-negotiating clone permission to contact a target.
        // Previously established data is bounded by its original lease.
        if *self.path.lock().unwrap() == "opening" {
            self.stop.cancel();
        }
        self.draining.store(true, Relaxed);
    }

    fn grant(&self, until: u64) -> bool {
        let time = now();
        let instant = Instant::now();
        let mut lease = self.granted.lock().unwrap();
        if self.draining.load(Relaxed)
            || self.is_offline()
            || until <= time
            || until > time + 300
            || until <= lease.until
            || instant >= lease.deadline
            || (lease.until != 0 && time >= lease.until)
        {
            return false;
        }
        let effective = if self.policy_expiry != 0 {
            until.min(self.policy_expiry)
        } else {
            until
        };
        if effective <= time || effective <= lease.until {
            return false;
        }
        let remaining = Duration::from_secs(effective - time);
        lease.deadline = instant + remaining;
        lease.renew = instant + remaining / 2;
        lease.until = effective;
        lease.last_request = None;
        if let Some(attempt) = &self.attempt {
            attempt.granted();
        }
        true
    }

    pub fn valid(&self) -> bool {
        if self.stop.is_cancelled() {
            return false;
        }
        let lease = self.granted.lock().unwrap();
        lease.live(now(), Instant::now(), self.created, self.start)
    }

    fn authorized(&self, st: &State) -> bool {
        if self.stop.is_cancelled() || !self.usable_path(st) || !self.valid() {
            return false;
        }
        if self.protocol == Protocol::Catalog {
            return self.mapping == crate::catalog::CATALOG
                && (self.revision == 1 || self.is_notice());
        }
        if self.protocol == Protocol::Ip && !st.adapters.contains_key(&self.route) {
            return false;
        }
        if self.outgoing {
            st.profile.accesses.iter().any(|a| {
                a.id == self.route
                    && a.enabled
                    && a.share.revision == self.revision
                    && a.share.peer == self.peer
                    && a.share.mapping == self.mapping
                    && a.share.protocol == self.protocol
            })
        } else {
            st.profile.services.iter().any(|b| {
                b.id == self.route
                    && (self.protocol == Protocol::Ip || st.allowed_target(b.target))
                    && b.permits(&self.peer, self.protocol, self.revision)
            })
        }
    }

    async fn monitor(&self, node: &Engine) -> Result<()> {
        let mut timer = interval(Duration::from_millis(125));
        timer.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
        loop {
            timer.tick().await;
            let time = now();
            let instant = Instant::now();
            let elapsed = instant.duration_since(self.start).as_secs();
            let idle = elapsed.saturating_sub(self.activity.load(Relaxed));
            ensure!(time + 2 >= self.created + elapsed, "expired");
            if self.protocol != Protocol::Ip
                && idle
                    >= if self.protocol == Protocol::Udp {
                        45
                    } else {
                        1800
                    }
            {
                return Ok(());
            }
            if self.is_offline() {
                let st = node.state();
                ensure!(
                    self.activate_offline(&st) && self.authorized(&st),
                    "offline_expired"
                );
                continue;
            }
            let refresh = {
                let mut lease = self.granted.lock().unwrap();
                ensure!(
                    lease.deadline > instant && (lease.until == 0 || lease.until > time),
                    "expired"
                );
                if self.outgoing
                    && !self.draining.load(Relaxed)
                    && lease.until != 0
                    && instant >= lease.renew
                    && lease
                        .last_request
                        .is_none_or(|last| instant.duration_since(last) >= Duration::from_secs(1))
                {
                    lease.last_request = Some(instant);
                    true
                } else {
                    false
                }
            };
            if refresh {
                let st = node.state();
                if st.approved(&self.peer) {
                    let _ = st.signal(self.generation, Signal::new("renew", &self.sid));
                }
            }
        }
    }

    async fn ready(&self, node: &Engine, messages: &mut mpsc::Receiver<Message>) -> Result<Signal> {
        let Some(Message::Ready(ready)) = messages.recv().await else {
            bail!("peer_protocol")
        };
        ensure!(
            ready.peer == self.peer && self.authorized(&node.state()),
            "forbidden"
        );
        Ok(*ready)
    }

    async fn via_relay(
        &self,
        node: &Engine,
        messages: &mut mpsc::Receiver<Message>,
        step: RelayStep,
    ) -> Result<Link> {
        let network = crate::connectivity::generation();
        let (endpoint, wanted, available) = {
            let st = node.state();
            ensure!(
                self.mode != Mode::Direct
                    && self.generation == st.generation
                    && st.approved(&self.peer),
                "forbidden"
            );
            ensure!(st.relay, "relay_disabled");
            (
                st.profile
                    .center
                    .as_ref()
                    .context("not_ready")?
                    .endpoint
                    .clone(),
                self.relay_carrier,
                st.carriers.for_attempt(self.relay_carrier, network),
            )
        };
        let identity = node.identity.get().context("not_ready")?;
        let permission = async {
            if step == RelayStep::AwaitReady {
                let ready = self.ready(node, messages).await?;
                ensure!(ready.relay == Some(true), "relay_disabled");
            }
            if step != RelayStep::Selected {
                if self.outgoing {
                    node.state()
                        .signal(self.generation, Signal::new("relay", &self.sid))?;
                }
                let Some(Message::Relay) = messages.recv().await else {
                    bail!("peer_protocol")
                };
            }
            ensure!(
                self.selected.load(Relaxed) && self.authorized(&node.state()),
                "forbidden"
            );
            Ok(())
        };
        // For relay-only links or after the direct path has actually failed,
        // overlap the outer TLS handshake with the remaining control round trip.
        // Both futures belong to this session. No detached socket pool or 0-RTT.
        let dial = crate::carriers::prepare(
            &identity,
            &endpoint,
            wanted,
            available,
            self.video && !self.outgoing,
        );
        let carrier = if step != RelayStep::Selected
            && let Ok(_slot) = node.relay_preflights.try_acquire()
        {
            tokio::try_join!(permission, dial)?.1
        } else {
            permission.await?;
            dial.await?
        };
        // Recheck after the slower operation. Only now can the HTTP Upgrade
        // carry an authorized SID. The inner peer handshake is still mandatory.
        ensure!(self.authorized(&node.state()), "forbidden");
        let (wire, carrier, protocol) = carrier
            .secure(&identity, &self.sid, &self.peer, self.outgoing)
            .await?;
        if available.quic.is_some() {
            let mut st = node.state();
            if st.generation == self.generation && network == crate::connectivity::generation() {
                st.carriers.completed(available, wanted, carrier, network);
            }
        }
        Ok(Link {
            protocol,
            wire,
            direct: false,
            carrier,
            quic: None,
        })
    }

    async fn connect(
        &self,
        node: &Arc<Engine>,
        messages: &mut mpsc::Receiver<Message>,
        checked: Preflight,
    ) -> Result<Link> {
        if self.helper_only {
            ensure!(
                self.is_offline() && crate::helper::can_relay(&node.state(), &self.peer),
                "helper_unavailable"
            );
            return crate::helper::relay(node, &self.peer, &self.sid, true).await;
        }
        if self.mode == Mode::Relay {
            return self.via_relay(node, messages, RelayStep::AwaitReady).await;
        }
        // Overlap the liveness check with authorization. An ungranted open
        // cannot put a header, target address or payload on the transport.
        let check = async {
            if let Some(checked) = checked {
                Some(Ok(*checked))
            } else if self.transport.quic()
                && let Some(d) = node.direct.get()
            {
                d.preflight(node, &self.peer, self.generation).await
            } else {
                None
            }
        };
        let answer = async {
            if self.is_offline() {
                let st = node.state();
                let mut hints = st.hints_for(&self.peer);
                if !self.is_notice()
                    && let Some(addr) = crate::tcp::independent_endpoint(&st, &self.peer)
                {
                    hints.tcp.retain(|a| *a != addr);
                    hints.tcp.insert(0, addr);
                    hints.tcp.truncate(8);
                }
                return Ok(Signal {
                    peer: self.peer.clone(),
                    candidates: hints.udp,
                    tcp: hints.tcp,
                    ..Default::default()
                });
            }
            self.ready(node, messages).await
        };
        let (answer, cached) = tokio::join!(answer, check);
        let ready = answer?;
        ensure!(self.authorized(&node.state()), "forbidden");
        if !self.is_offline() {
            node.state().remember_path(
                &self.peer,
                crate::offline::Hints::new(ready.candidates.clone(), ready.tcp.clone()),
            );
        }
        if self.is_offline()
            && !self.is_notice()
            && matches!(self.transport, Outbound::Tcp | Outbound::Auto)
            && cached.as_ref().is_none_or(Result::is_err)
            && let Some(link) = crate::tcp::mux::resume(node, self).await?
        {
            return Ok(link);
        }
        // A pinned TCP connection must not even probe an old QUIC path or
        // wait for the automatic mode's QUIC head start.
        if self.transport == Outbound::Tcp {
            let tcp = crate::coord::prepare(node, self, ready.tcp).await?;
            ensure!(!tcp.is_empty(), "tcp_unavailable");
            return crate::tcp::dial(node, self, &tcp).await;
        }
        let backup = self.is_offline()
            && self.mode == Mode::Auto
            && crate::helper::can_relay(&node.state(), &self.peer);
        let tcp_possible = self.transport == Outbound::Auto
            && !ready.tcp.is_empty()
            && node.state().profile.personal.tcp;
        let quic = async {
            let initial_network = crate::connectivity::generation();
            if let Some(direct) = node.direct.get() {
                let result = match cached {
                    Some(Ok((link, at)))
                        if !ready.candidates.is_empty()
                            && link
                                .quic
                                .as_ref()
                                .is_some_and(|c| c.close_reason().is_none())
                            && at.elapsed() < Duration::from_secs(2) =>
                    {
                        Ok(link)
                    }
                    // The cached preflight sent only AWAQ. Its timeout evicts
                    // that slot, so a fresh dial cannot replay an application
                    // request. Never retry protocol or authentication errors.
                    Some(Err(e)) if reason(&e) != "direct_unreachable" => Err(e),
                    _ => {
                        direct
                            .dial(
                                node,
                                self,
                                ready.candidates,
                                ready.relay == Some(true) || tcp_possible || backup,
                            )
                            .await
                    }
                };
                match result {
                    Ok(link) => return Ok(link),
                    Err(e)
                        if reason(&e) == "direct_unreachable"
                            && (self.protocol == Protocol::Catalog
                                && !self
                                    .traversal
                                    .lock()
                                    .unwrap()
                                    .as_ref()
                                    .is_some_and(|r| r.used_second_pool())
                                || (self.protocol.port()
                                    || self.protocol == Protocol::Catalog)
                                    && initial_network != crate::connectivity::generation())
                            && !self.is_notice()
                            && self.is_offline()
                            && !tcp_possible
                            && !backup =>
                    {
                        // During a handover a new route or a verified peer
                        // address may arrive just after the first dial.
                        // A listener may also redial once on a real handover.
                        // No application stream header has been sent yet.
                        tokio::time::sleep(Duration::from_millis(220)).await;
                        let candidates = {
                            let st = node.state();
                            ensure!(self.authorized(&st), "forbidden");
                            st.hints_for(&self.peer).udp
                        };
                        return direct.dial(node, self, candidates, false).await;
                    }
                    Err(e) if reason(&e) == "direct_unreachable" => {}
                    Err(e) => return Err(e),
                }
            }
            bail!("direct_unreachable")
        };
        let mut tried = None;
        let result = if tcp_possible {
            let (warm, defer, lan, paired_tcp) = {
                let st = node.state();
                let warm = crate::tcp::warm(&st, self, &ready.tcp);
                if !warm
                    && !self.is_offline()
                    && self.mode == Mode::Auto
                    && ready.relay == Some(true)
                {
                    let route = crate::tcp::Route::new(node, &st, &ready.tcp);
                    let defer = st.defer_tcp(&self.peer, &route);
                    let lan = route.local_only();
                    if !defer {
                        tried = Some(route);
                    }
                    (false, defer, lan, false)
                } else {
                    (
                        warm,
                        false,
                        false,
                        self.is_offline()
                            && ((st.helper.endpoint().is_some()
                                && st.helper.streams.endpoint(&st, &self.peer).is_some())
                                || crate::tcp::files::parallel_udp(&st, &self.peer)),
                    )
                }
            };
            let tcp = async {
                ensure!(!defer, "direct_unreachable");
                // Let QUIC finish its first coordinated checks. An
                // already authenticated TCP path still gets a fast start.
                tokio::time::sleep(Duration::from_millis(if warm {
                    35
                } else if paired_tcp {
                    2900
                } else {
                    320
                }))
                .await;
                let hosts = crate::coord::prepare(node, self, ready.tcp).await?;
                let dial = crate::tcp::dial(node, self, &hosts);
                if lan {
                    timeout(Duration::from_millis(650), dial)
                        .await
                        .context("direct_unreachable")?
                } else {
                    dial.await
                }
            };
            tokio::pin!(quic, tcp);
            tokio::select! {
                biased;
                primary=&mut quic=>match primary{
                    Err(e) if reason(&e)=="direct_unreachable"=>tcp.await,
                    choice=>choice,
                },
                fallback=&mut tcp=>match fallback{
                    Err(e) if reason(&e)=="direct_unreachable"=>quic.await,
                    choice=>choice,
                }
            }
        } else {
            quic.await
        };
        match result {
            Ok(link) => return Ok(link),
            Err(error) if reason(&error) == "direct_unreachable" && backup => {
                return crate::helper::relay(node, &self.peer, &self.sid, true).await;
            }
            Err(error) if reason(&error) == "direct_unreachable" && !self.is_offline() => {}
            Err(error) => return Err(error),
        }
        ensure!(self.mode != Mode::Direct, "direct_unreachable");
        if self.retry_traversal() {
            ensure!(self.authorized(&node.state()), "forbidden");
            bail!("retry_traversal");
        }
        ensure!(ready.relay == Some(true), "relay_disabled");
        if self.search.preparing_app {
            // The app requests its own relay if needed. Do not create
            // another relay solely to retrieve an unused directory.
            ensure!(self.authorized(&node.state()), "forbidden");
            bail!("app_fallback");
        }
        let link = self
            .via_relay(node, messages, RelayStep::AwaitSelection)
            .await?;
        if let Some(route) = tried {
            node.state().tcp_missed(&self.peer, route);
        }
        Ok(link)
    }

    async fn setup(
        &self,
        node: &Arc<Engine>,
        messages: &mut mpsc::Receiver<Message>,
        request: Request,
    ) -> Result<(Port, Link)> {
        match request {
            Request::Connect(port, attempt, checked) => {
                let mut link = self.connect(node, messages, checked).await?;
                ensure!(self.authorized(&node.state()), "forbidden");
                attempt.encrypted(link.direct, link.carrier);
                self.reserve_datagrams(&link);
                pump::begin(node, self, &port, &mut link)
                    .await
                    .context("interrupted")?;
                let ack = link.wire.read_u8().await.context("interrupted")?;
                match ack {
                    0 => {}
                    1 => {
                        attempt.finish(Some("target_refused"));
                        let _ = timeout(Duration::from_secs(1), link.wire.shutdown()).await;
                        bail!("target_refused")
                    }
                    _ => bail!("forbidden"),
                }
                ensure!(self.authorized(&node.state()), "expired");
                attempt.ready();
                Ok((port, link))
            }
            Request::Forward(target) => {
                let mut link = if self.mode == Mode::Relay {
                    self.via_relay(node, messages, RelayStep::AwaitSelection)
                        .await?
                } else {
                    match messages.recv().await {
                        Some(Message::Direct(link)) => {
                            // The peer can finish QUIC before our independent control
                            // socket delivers its grant. Do not contact the target yet.
                            while !self.valid() {
                                tokio::time::sleep(Duration::from_millis(5)).await;
                            }
                            link
                        }
                        Some(Message::Relay) => {
                            self.via_relay(node, messages, RelayStep::Selected).await?
                        }
                        _ => bail!("peer_protocol"),
                    }
                };
                if !link.direct && !self.is_offline() {
                    let mut header = [0; HEADER_LEN];
                    link.wire.read_exact(&mut header).await?;
                    ensure!(header == self.header(), "peer_protocol");
                }
                ensure!(self.authorized(&node.state()), "forbidden");
                let port = if self.protocol == Protocol::Ip {
                    let adapter = node
                        .state()
                        .adapters
                        .get(&self.route)
                        .context("adapter_unavailable")?
                        .clone();
                    let expected = adapter.plan.network.declaration();
                    ensure!(
                        !adapter.plan.network.extended() || link.supports_networks(),
                        "invalid_network"
                    );
                    ensure!(
                        adapter.plan.network.members.is_none() || link.negotiated().groups(),
                        "invalid_network"
                    );
                    ensure!(
                        adapter.plan.network.routing.empty() || link.negotiated().routed(),
                        "routing_upgrade_required"
                    );
                    let mut network = [0u8; 32];
                    // Reject a legacy/extended mismatch at the common prefix
                    // without waiting for three bytes the other side won't send.
                    link.wire.read_exact(&mut network[..13]).await?;
                    ensure!(network[..13] == expected[..13], "invalid_network");
                    if expected.len() > 13 {
                        link.wire.read_exact(&mut network[13..16]).await?;
                        ensure!(network[13..16] == expected[13..16], "invalid_network");
                        if expected.len() > 16 {
                            link.wire.read_exact(&mut network[16..]).await?;
                        }
                        ensure!(
                            network[13..expected.len()] == expected[13..],
                            "invalid_network"
                        );
                    }
                    adapter.port()?
                } else {
                    match timeout(Duration::from_secs(3), Port::target(self.protocol, target)).await
                    {
                        Ok(Ok(p)) => p,
                        _ => {
                            pump::refuse(&mut link).await;
                            bail!("target_refused")
                        }
                    }
                };
                ensure!(self.authorized(&node.state()), "expired");
                self.reserve_datagrams(&link);
                link.wire.write_u8(0).await?;
                link.wire.flush().await?;
                Ok((port, link))
            }
        }
    }

    async fn run(
        self: &Arc<Self>,
        node: &Arc<Engine>,
        mut messages: mpsc::Receiver<Message>,
        request: Request,
    ) -> Result<()> {
        let extra = if self.is_offline() && self.outgoing {
            self.assisted_limit(&node.state())
        } else {
            0
        };
        let (mut port, link) = timeout(
            Duration::from_secs((10 + 5 * u64::from(extra)).min(28)),
            self.setup(node, &mut messages, request),
        )
        .await
        .context("path_timeout")??;
        if let Port::Ip(p) = &mut port {
            p.bind(self);
        }
        self.handshake
            .store(self.start.elapsed().as_micros() as u64, Relaxed);
        *self.carrier.lock().unwrap() = link.carrier;
        self.tcp_reverse.lock().unwrap().take();
        if self.is_notice() {
            return pump::forward(node, self, port, link)
                .await
                .context("interrupted");
        }
        // Directory reads authenticate a contact but do not open an application
        // flow. Counting an automatic refresh here inflates the relay counter
        // during a short UDP outage, even when each target was dialed once.
        let application = self.protocol != Protocol::Catalog;
        let (path, counter) = if link.direct {
            *self.connection.lock().unwrap() = link.quic.clone();
            ("direct", &node.totals.direct)
        } else {
            ("relay", &node.totals.relay)
        };
        if application {
            counter.fetch_add(1, Relaxed);
        }
        *self.path.lock().unwrap() = path;
        let coordinated = self
            .traversal
            .lock()
            .unwrap()
            .as_ref()
            .is_some_and(|trace| trace.connected(link.quic.is_some(), link.direct));
        {
            let mut state = node.state();
            let independent = self.is_offline()
                && link.direct
                && link.quic.as_ref().is_some_and(|conn| {
                    let Some(check) = state
                        .independent_paths
                        .get(&conn.stable_id())
                        .map(|p| p.trace.clone())
                    else {
                        return false;
                    };
                    if !check.matches_offline(&state, &self.peer) {
                        return false;
                    }
                    // This is the first point where a successful path means
                    // that the peer also authorized an actual application.
                    if check.connected_offline() {
                        state.last_traversal = Some(check);
                    }
                    true
                });
            state.connected(&self.peer, path, &link, coordinated || independent);
            if !self.outgoing
                && self.rounds.get().is_some()
                && let (Some(conn), Some(direct)) = (&link.quic, node.direct.get())
            {
                direct.remember_incoming(&state, self, conn);
            }
            if application {
                state.event(path, Some(&self.route));
            }
        }
        pump::forward(node, self, port, link)
            .await
            .context("interrupted")
    }
}

fn launch(node: Arc<Engine>, job: Job) {
    tokio::spawn(async move {
        let Job {
            session: s,
            messages,
            request,
        } = job;
        let result = tokio::select! {
            biased;
            _=node.shutdown.cancelled()=>Err(anyhow::anyhow!("canceled")),
            _=s.stop.cancelled()=>Err(anyhow::anyhow!("canceled")),
            result=s.monitor(&node)=>result,
            result=s.run(&node,messages,request)=>result,
        };
        let mut state = node.state();
        state.retire(&s);
        let why = result.as_ref().err().map(reason);
        if let Some(attempt) = &s.attempt {
            attempt.finish(why);
        }
        // Virtual links are persistent. For app streams only check a
        // rejected handshake, never a normal EOF or a local app refusal.
        if s.outgoing
            && s.is_offline()
            && !s.stop.is_cancelled()
            && !node.shutdown.is_cancelled()
            && (s.protocol == Protocol::Ip && (why.is_none() || why == Some("interrupted"))
                || s.protocol.port()
                    && matches!(why, Some("interrupted" | "forbidden"))
                    && *s.path.lock().unwrap() == "opening")
        {
            state.recheck_access(&s.peer, s.mode, s.handshake.load(Relaxed) != 0);
        }
        if let Some(code) = why.filter(|c| {
            !matches!(*c, "canceled" | "retry_traversal" | "app_fallback") && !s.is_notice()
        }) {
            if s.outgoing && *s.path.lock().unwrap() == "opening" {
                state.connection_failed(&s.peer, code);
            }
            if s.protocol != Protocol::Catalog {
                node.totals.failed.fetch_add(1, Relaxed);
            }
            state.event(code, Some(&s.route));
        }
        let finish = matches!(why, None | Some("target_refused"));
        let generation = if !finish && s.draining.load(Relaxed) {
            state.generation
        } else {
            s.generation
        };
        if !s.is_offline() {
            let _ = state.signal(
                generation,
                Signal::new(if finish { "finish" } else { "close" }, &s.sid),
            );
        }
        s.stop.cancel();
    });
}

pub(crate) fn start_local(
    node: &Arc<Engine>,
    access: &Access,
    port: Port,
) -> Result<CancellationToken> {
    let attempt = Arc::new(Attempt::new());
    if let Some(waiting) = preparation::begin(node, access, &attempt)? {
        return Ok(waiting.launch(node.clone(), access.clone(), port, attempt));
    }
    let opened = open_local(node, access, port, &attempt);
    if let Err(error) = &opened {
        attempt.finish(Some(reason(error)));
    }
    opened.map(|session| session.stop.clone())
}

pub(crate) fn open_local(
    node: &Arc<Engine>,
    access: &Access,
    port: Port,
    attempt: &Arc<Attempt>,
) -> Result<Arc<Session>> {
    open_checked(node, access, port, attempt, None)
}

// An automatic port may be pinned or unpinned without replacing its socket.
// Match by the actual bound endpoint, including the current listener for :0.
fn listener_matches(st: &State, saved: &Access, active: &Access) -> bool {
    saved.listen == active.listen
        || saved.listen.port() == 0
            && saved.listen.ip() == active.listen.ip()
            && saved.share.protocol.port()
            && st.listeners.get(&saved.id).is_some_and(|l| {
                l.addr == active.listen && l.fault.is_none() && !l.stop.is_cancelled()
            })
}

fn open_checked(
    node: &Arc<Engine>,
    access: &Access,
    port: Port,
    attempt: &Arc<Attempt>,
    prepared: Option<&mut preparation::Waiting>,
) -> Result<Arc<Session>> {
    let mut st = node.state();
    if let Some(waiting) = prepared.as_deref() {
        ensure!(waiting.current(&st, access), "canceled");
    }
    let access = match &port {
        Port::Catalog(Some(_)) if access.share.protocol == Protocol::Catalog => access.clone(),
        _ => {
            let saved = st
                .profile
                .accesses
                .iter()
                .find(|a| {
                    a.id == access.id
                        && a.enabled
                        && listener_matches(&st, a, access)
                        && a.source == access.source
                        && a.share.peer == access.share.peer
                        && a.share.protocol == access.share.protocol
                        && a.share.mapping == access.share.mapping
                        // A listening socket survives a reviewed policy update.
                        // Use the current saved grant, never the old descriptor.
                        && (a.share.revision == access.share.revision
                            || (a.share.protocol.port() && a.share.revision > access.share.revision))
                })
                .cloned()
                .context("forbidden")?;
            if saved.share.protocol == Protocol::Ip {
                ensure!(
                    matches!(port, Port::Ip(_)) && st.adapters.contains_key(&saved.id),
                    "adapter_unavailable"
                );
            } else {
                st.listeners.get_mut(&saved.id).context("forbidden")?.latest =
                    Some(attempt.clone());
            }
            saved
        }
    };
    let share = &access.share;
    let autonomous = !st.approved(&share.peer);
    if autonomous {
        ensure!(
            st.offline_until(
                &share.peer,
                &share.mapping,
                share.revision,
                share.protocol,
                true
            )
            .is_some(),
            if st.online() {
                "peer_offline"
            } else {
                "offline"
            }
        );
    }
    ensure!(st.sessions.len() < MAX_FLOWS, "capacity");
    let mode = node
        .opts
        .mode
        .combine(access.mode)
        .context("path_conflict")?;
    let transport = st.profile.personal.transport;
    let mode = transport.restrict(mode)?;
    if transport == Outbound::Relay && st.profile.personal.pair.is_some() {
        // The independent helper requires a compatible process policy
        // and separate consent at both ends, even when explicitly pinned.
        ensure!(node.opts.mode == Mode::Auto, "path_conflict");
        ensure!(
            crate::helper::can_relay(&st, &share.peer),
            "helper_unavailable"
        );
    }
    ensure!(
        !autonomous || mode != Mode::Relay || st.profile.personal.pair.is_some(),
        "relay_unavailable"
    );
    let mut msg = Signal::new("open", &id(16));
    msg.peer = share.peer.clone();
    msg.mapping = share.mapping.clone();
    msg.protocol = Some(share.protocol);
    msg.revision = Some(share.revision);
    msg.mode = Some(mode);
    // Negotiate coordination on a foreground reconnect even when a
    // cached QUIC link looks alive. The center can grant checks only at
    // open time. We only request the pools if the old path actually fails.
    let reconnect = mode == Mode::Auto
        && !autonomous
        && matches!(&port, Port::Catalog(Some(crate::catalog::Response::List(_, search))) if search.foreground)
        && crate::direct::traversal::supported(node, &st);
    if mode != Mode::Relay
        && transport.quic()
        && let Some(direct) = node.direct.get()
        && (reconnect
            || direct.cold(&share.peer, st.generation, mode)
                && !st.sessions.values().any(|s| {
                    s.outgoing
                        && s.peer == share.peer
                        && s.generation == st.generation
                        && s.awaiting_direct()
                }))
    {
        msg.candidates = direct.candidates(&st, &node.opts.advertise);
        if share.protocol == Protocol::Catalog
            && share.revision == 1
            && crate::direct::traversal::supported(node, &st)
        {
            msg.traversal = Some(1);
        }
    }
    if mode != Mode::Relay && transport != Outbound::Quic && !st.proof_key.is_empty() {
        msg.tcp = crate::tcp::candidates(&st, &node.opts.advertise);
    }
    let sid = msg.sid.clone();
    if !autonomous {
        st.signal(st.generation, msg)?;
    }
    let descriptor = Signal {
        peer: share.peer.clone(),
        sid: sid.clone(),
        ..Default::default()
    };
    let (checked, fallback) = prepared
        .map(|w| (w.checked.take(), w.fallback.take()))
        .unwrap_or_default();
    let job = Session::prepare(
        &st,
        &access.id,
        share,
        mode,
        descriptor,
        Request::Connect(port, attempt.clone(), checked),
        0,
    );
    if autonomous {
        ensure!(job.session.activate_offline(&st), "offline_denied");
    }
    if let Some(trace) = fallback {
        *job.session.traversal.lock().unwrap() = Some(trace);
    }
    let session = job.session.clone();
    st.sessions.insert(sid, session.clone());
    drop(st);
    launch(node.clone(), job);
    Ok(session)
}

// Preflight a request to race an independent TCP simultaneous open. No
// service, listener or grant is created here. accept_direct must revalidate
// the entire request over the new authenticated TCP channel before use.
pub(crate) fn can_coordinate(st: &State, peer: &str, header: &[u8; HEADER_LEN]) -> bool {
    if &header[..4] != b"AWAO"
        || !st.offline_peer(peer)
        || !st.profile.personal.tcp
        || !st.profile.personal.punch
        || st.sessions.len() >= MAX_FLOWS
        || st.sessions.contains_key(&hex::encode(&header[4..20]))
    {
        return false;
    }
    let mapping = hex::encode(&header[20..36]);
    let version = u32::from_be_bytes(header[36..40].try_into().unwrap());
    if header[40] == 4 {
        return mapping == crate::catalog::CATALOG && version == 1;
    }
    let protocol = match header[40] {
        1 => Protocol::Tcp,
        2 => Protocol::Udp,
        3 => Protocol::Ip,
        _ => return false,
    };
    st.profile.services.iter().any(|b| {
        b.id == mapping
            && b.permits(peer, protocol, version)
            && if protocol == Protocol::Ip {
                st.adapters.contains_key(&b.id)
            } else {
                st.allowed_target(b.target)
            }
    })
}

// A negotiated return stream is still a new grant. It cannot create
// an autonomous session or survive a change of controller generation.
// The receiver waits for its independent grant before touching the target.
pub(crate) fn accept_return(
    node: &Engine,
    peer: &str,
    generation: u64,
    header: [u8; HEADER_LEN],
    link: Link,
) -> Result<()> {
    let st = node.state();
    ensure!(
        st.generation == generation
            && st.approved(peer)
            && link.quic.is_some()
            && &header[..4] == b"AWA1",
        "forbidden"
    );
    let sid = hex::encode(&header[4..20]);
    let s = st.sessions.get(&sid).context("forbidden")?;
    ensure!(s.generation == generation && !s.is_offline(), "forbidden");
    deliver_direct(s, peer, header, link)
}

pub(crate) fn accept_direct(
    node: &Arc<Engine>,
    peer: &str,
    header: [u8; HEADER_LEN],
    link: Link,
) -> Result<()> {
    let sid = hex::encode(&header[4..20]);
    let mut st = node.state();
    ensure!(
        link.direct
            || (&header[..4] == b"AWAO"
                && node.opts.mode == Mode::Auto
                && crate::helper::can_relay(&st, peer)),
        "forbidden"
    );
    if &header[..4] == b"AWAO" {
        let protocol = match header[40] {
            1 => Protocol::Tcp,
            2 => Protocol::Udp,
            3 => Protocol::Ip,
            4 => Protocol::Catalog,
            _ => bail!("peer_protocol"),
        };
        let msg = Signal {
            sid: sid.clone(),
            peer: peer.into(),
            mapping: hex::encode(&header[20..36]),
            revision: Some(u32::from_be_bytes(header[36..40].try_into()?)),
            protocol: Some(protocol),
            mode: Some(Mode::Direct),
            ..Default::default()
        };
        accept(node, &mut st, msg, true)?;
    }
    let s = st.sessions.get(&sid).context("forbidden")?;
    deliver_direct(s, peer, header, link)
}

fn deliver_direct(s: &Session, peer: &str, header: [u8; HEADER_LEN], link: Link) -> Result<()> {
    ensure!(
        s.peer == peer && !s.outgoing && s.header() == header,
        "forbidden"
    );
    s.offer_direct(link);
    Ok(())
}

fn accept(node: &Arc<Engine>, st: &mut State, msg: Signal, autonomous: bool) -> Result<()> {
    ensure!(
        (if autonomous {
            st.offline_peer(&msg.peer)
        } else {
            st.approved(&msg.peer)
        }) && st.sessions.len() < MAX_FLOWS
            && !st.sessions.contains_key(&msg.sid),
        "forbidden"
    );
    let mode = node
        .opts
        .mode
        .combine(msg.mode.context("invalid_request")?)
        .context("path_conflict")?;
    let catalog;
    let route = if msg.protocol == Some(Protocol::Catalog) {
        ensure!(
            msg.mapping == crate::catalog::CATALOG
                && matches!(msg.revision, Some(1 | crate::catalog::NOTICE_REVISION)),
            "forbidden"
        );
        catalog = Service {
            id: msg.mapping.clone(),
            name: "Catalog".into(),
            protocol: Protocol::Catalog,
            same_port: false,
            revision: msg.revision.unwrap(),
            enabled: true,
            expires: 0,
            allow: [msg.peer.clone()].into_iter().collect(),
            network: None,
            bundle: None,
            target: crate::mesh::marker(),
        };
        &catalog
    } else {
        st.profile
            .services
            .iter()
            .find(|b| b.id == msg.mapping)
            .context("unknown_route")?
    };
    ensure!(
        route.permits(
            &msg.peer,
            msg.protocol.context("invalid_request")?,
            msg.revision.context("invalid_request")?
        ) && match route.protocol {
            Protocol::Catalog => true,
            Protocol::Ip => st.adapters.contains_key(&route.id),
            _ => st.allowed_target(route.target),
        },
        "forbidden"
    );
    let mut response = Signal::new("accept", &msg.sid);
    response.relay = Some(st.relay && mode != Mode::Direct);
    if mode != Mode::Relay
        && let Some(direct) = node.direct.get()
    {
        response.candidates = direct.candidates(st, &node.opts.advertise);
        if route.protocol == Protocol::Catalog
            && route.revision == 1
            && crate::direct::traversal::supported(node, st)
        {
            response.traversal = Some(1);
        }
    }
    if mode != Mode::Relay && !st.proof_key.is_empty() {
        response.tcp = crate::tcp::candidates(st, &node.opts.advertise);
    }
    ensure!(
        autonomous
            || response.relay == Some(true)
            || !response.candidates.is_empty()
            || !response.tcp.is_empty(),
        "path_conflict"
    );
    let share = Share {
        version: VERSION,
        instance: st.profile.network_id().context("not_ready")?.to_string(),
        peer: st.profile.id.clone(),
        mapping: route.id.clone(),
        revision: route.revision,
        name: route.name.clone(),
        protocol: route.protocol,
        network: route.network.clone(),
        bundle: route.bundle.clone(),
        preferred_port: None,
    };
    let job = Session::prepare(
        st,
        &route.id,
        &share,
        mode,
        msg,
        Request::Forward(route.target),
        route.expires,
    );
    if autonomous {
        ensure!(job.session.activate_offline(st), "offline_denied");
    } else {
        st.signal(st.generation, response)?;
    }
    st.sessions
        .insert(job.session.sid.clone(), job.session.clone());
    launch(node.clone(), job);
    Ok(())
}

pub fn receive(node: &Arc<Engine>, msg: Signal) {
    if !is_hex(&msg.sid, 32) {
        return;
    }
    let mut st = node.state();
    if msg.op == "offer" {
        let sid = msg.sid.clone();
        if accept(node, &mut st, msg, false).is_err() {
            let _ = st.signal(st.generation, Signal::new("deny", &sid));
            st.event("access_denied", None);
        }
        return;
    }
    let Some(s) = st.sessions.get(&msg.sid).cloned() else {
        return;
    };
    if s.generation != st.generation {
        return;
    }
    match msg.op.as_str() {
        "drain" => s.drain(&st),
        "grant" => {
            s.grant(msg.until.unwrap_or_default());
        }
        "checkRound" | "checkPeers" | "checkWait"
            if s.valid() && s.awaiting_direct() && st.approved(&s.peer) =>
        {
            if let Some(rounds) = s.rounds.get() {
                rounds.receive(msg);
            }
        }
        "ready" if s.outgoing && s.valid() => {
            if msg.traversal == Some(1)
                && s.protocol == Protocol::Catalog
                && !s.is_notice()
                && s.transport.quic()
                && s.awaiting_direct()
                && crate::direct::traversal::supported(node, &st)
            {
                s.rounds.get_or_init(crate::direct::traversal::Rounds::new);
            }
            let _ = s.inbox.try_send(Message::Ready(Box::new(msg)));
        }
        "punch" if !s.outgoing && s.valid() && s.awaiting_direct() => {
            if msg.traversal == Some(1)
                && s.protocol == Protocol::Catalog
                && !s.is_notice()
                && crate::direct::traversal::supported(node, &st)
            {
                s.rounds.get_or_init(crate::direct::traversal::Rounds::new);
            }
            st.remember_path(
                &s.peer,
                crate::offline::Hints::new(msg.candidates.clone(), msg.tcp.clone()),
            );
            if st.profile.personal.tcp && st.profile.personal.punch {
                crate::tcp::reverse(node.clone(), s.clone(), msg.tcp);
            }
            if !msg.candidates.is_empty()
                && node.direct.get().is_some()
                && !s.reverse_started.swap(true, Relaxed)
            {
                crate::direct::reverse_dial(
                    node.clone(),
                    s.clone(),
                    msg.candidates,
                    [st.local, st.alternate],
                );
            }
        }
        "relay" if s.mode != Mode::Direct && s.valid() && !s.selected.swap(true, Relaxed) => {
            let _ = s.inbox.try_send(Message::Relay);
        }
        "end" => {
            let code = match msg.code.as_str() {
                "closed" => "closed",
                "expired" => "expired",
                "revoked" => "peer_revoked",
                "offline" => "peer_offline",
                "superseded" => "peer_restarted",
                "relay_disabled" => "relay_disabled",
                "capacity" => "capacity",
                _ => "forbidden",
            };
            if matches!(code, "peer_offline" | "expired" | "peer_restarted")
                && *s.path.lock().unwrap() == "direct"
                && s.activate_offline(&st)
            {
                return;
            }
            if code != "closed" && !s.is_notice() {
                if s.protocol != Protocol::Catalog {
                    node.totals.failed.fetch_add(1, Relaxed);
                }
                st.event(code, Some(&s.route));
            }
            if let Some(attempt) = &s.attempt {
                attempt.finish((code != "closed").then_some(code));
            }
            s.stop.cancel();
        }
        _ => {}
    }
}

pub enum Bound {
    Tcp(TcpListener),
    Udp(Arc<UdpSocket>),
}
impl Bound {
    pub async fn bind(access: &Access) -> Result<Self> {
        ensure!(access.safe_listener(), "loopback_only");
        Ok(match access.share.protocol {
            Protocol::Ip | Protocol::Catalog => bail!("invalid_access"),
            Protocol::Tcp => Self::Tcp(
                TcpListener::bind(access.listen)
                    .await
                    .context("port_busy")?,
            ),
            Protocol::Udp => Self::Udp(Arc::new(
                UdpSocket::bind(access.listen).await.context("port_busy")?,
            )),
        })
    }
    pub fn addr(&self) -> SocketAddr {
        match self {
            Self::Tcp(t) => t.local_addr(),
            Self::Udp(u) => u.local_addr(),
        }
        .expect("bound listener")
    }
    pub fn start(self, node: &Arc<Engine>, mut access: Access) {
        // Only the running listener carries its actual address. The saved
        // preference remains :0 until the recipient explicitly pins it.
        access.listen = self.addr();
        let listener = Listener {
            addr: access.listen,
            stop: CancellationToken::new(),
            fault: None,
            latest: None,
        };
        let stop = listener.stop.clone();
        let mut st = node.state();
        if let Some(old) = st.listeners.insert(access.id.clone(), listener) {
            old.stop.cancel();
        }
        st.event("listening", Some(&access.id));
        drop(st);
        let node = node.clone();
        tokio::spawn(async move {
            tokio::select! {
                biased;
                _=node.shutdown.cancelled()=>{},
                _=stop.cancelled()=>{},
                _=self.listen(&node,&access)=>{
                    let mut st=node.state();
                    if let Some(listener)=st.listeners.get_mut(&access.id){listener.fault=Some("interrupted");}
                    st.event("interrupted",Some(&access.id));
                }
            }
        });
    }

    async fn listen(self, node: &Arc<Engine>, access: &Access) {
        let fail = |err: anyhow::Error| {
            node.totals.failed.fetch_add(1, Relaxed);
            node.state().event(reason(&err), Some(&access.id));
        };
        match self {
            Self::Tcp(listener) => loop {
                let (tcp, source) = match listener.accept().await {
                    Ok(pair) => pair,
                    Err(e) if e.kind() == std::io::ErrorKind::ConnectionAborted => continue,
                    Err(_) => {
                        tokio::time::sleep(Duration::from_millis(250)).await;
                        continue;
                    }
                };
                if !access.accepts(source) {
                    continue;
                }
                let _ = tcp.set_nodelay(true);
                if let Err(e) = start_local(node, access, Port::Tcp(tcp)) {
                    fail(e);
                }
            },
            Self::Udp(socket) => {
                let mut table: HashMap<
                    SocketAddr,
                    (mpsc::Sender<PendingPacket>, CancellationToken),
                > = HashMap::new();
                let mut buf = vec![0u8; MAX_DATAGRAM + 1];
                let mut sweep = interval(Duration::from_secs(5));
                loop {
                    let received = tokio::select! {
                        r=socket.recv_from(&mut buf)=>r,
                        _=sweep.tick()=>{table.retain(|_,(_,stop)|!stop.is_cancelled());continue;}
                    };
                    let (len, source) = match received {
                        Ok(pair) if pair.0 <= MAX_DATAGRAM => pair,
                        Err(e) if !pump::truncated_datagram(&e) => {
                            tokio::time::sleep(Duration::from_millis(50)).await;
                            continue;
                        }
                        _ => {
                            node.totals.udp_drops.record(DatagramDrop::Oversized);
                            node.state().event("datagram_too_large", Some(&access.id));
                            continue;
                        }
                    };
                    if !access.accepts(source) {
                        continue;
                    }
                    if table
                        .get(&source)
                        .is_none_or(|(tx, s)| s.is_cancelled() || tx.is_closed())
                    {
                        if table.len() >= MAX_FLOWS {
                            table.retain(|_, (_, stop)| !stop.is_cancelled());
                        }
                        if table.len() >= MAX_FLOWS {
                            node.totals.udp_drops.record(DatagramDrop::Capacity);
                            continue;
                        }
                        let (send, recv) = mpsc::channel(DATAGRAM_QUEUE);
                        match start_local(
                            node,
                            access,
                            Port::Source {
                                socket: socket.clone(),
                                source,
                                recv,
                            },
                        ) {
                            Ok(cancel) => {
                                table.insert(source, (send, cancel));
                            }
                            Err(e) => {
                                fail(e);
                                continue;
                            }
                        }
                    }
                    if let Err(reason) = pump::enqueue(&table[&source].0, &buf[..len]) {
                        node.totals.udp_drops.record(reason);
                    }
                }
            }
        }
    }
}

#[cfg(test)]
mod lease_tests {
    use super::*;
    #[test]
    fn either_clock_expires_a_grant_and_clock_rollback_cannot_extend_it() {
        let start = Instant::now();
        let elapsed = |s| start + Duration::from_secs(s);
        let lease = Lease {
            until: 1060,
            deadline: elapsed(60),
            renew: elapsed(30),
            last_request: None,
        };
        assert!(lease.live(1059, elapsed(59), 1000, start));
        assert!(!lease.live(1060, elapsed(59), 1000, start));
        assert!(!lease.live(1059, elapsed(60), 1000, start));
        assert!(!lease.live(1480, elapsed(1), 1000, start));
        assert!(!lease.live(1007, elapsed(20), 1000, start));
        assert!(!Lease { until: 0, ..lease }.live(1000, start, 1000, start));
    }
}
