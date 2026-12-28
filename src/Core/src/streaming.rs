//! Per-connection sender policy. An authenticated catalog connection may
//! later carry video in either direction. Do not change unrelated paths.
use portable_atomic::AtomicU64;
use quinn::congestion::{Controller, ControllerFactory, ControllerMetrics, Cubic, CubicConfig};
use quinn_proto::RttEstimator;
use std::{
    any::Any,
    sync::{
        Arc,
        atomic::{AtomicUsize, Ordering::Relaxed},
    },
    time::{Duration, Instant},
};

pub const IDLE: Duration = Duration::from_secs(2);
pub struct Adaptive;
impl ControllerFactory for Adaptive {
    fn build(self: Arc<Self>, now: Instant, mtu: u16) -> Box<dyn Controller> {
        Box::new(Policy {
            ordinary: Cubic::new(Arc::new(CubicConfig::default()), now, mtu),
            mtu,
            active: Arc::new(Activity {
                origin: now,
                last: AtomicU64::new(0),
                users: AtomicUsize::new(0),
            }),
            media: None,
        })
    }
}

// Like other delay-based media controllers, track standing queue delay and
// ACKed bytes. All units are bytes and elapsed time, not frame contents.
// Quinn retains pacing, RTT sampling, path validation, loss detection & PTO.
#[derive(Clone)]
struct Media {
    bytes: u64,
    since: Instant,
    acked: u64,
    lost: u64,
    excess: u64,
    peak: u64,
    rtt: Duration,
    base: Duration,
    floor: Duration,
    sample_start: Instant,
    recovery: Option<Instant>,
}
impl Media {
    const MAX: u64 = 8 * 1024 * 1024;
    fn new(now: Instant, bytes: u64) -> Self {
        Self {
            bytes,
            since: now,
            acked: 0,
            lost: 0,
            excess: 0,
            peak: 0,
            rtt: Duration::ZERO,
            base: Duration::ZERO,
            floor: Duration::MAX,
            sample_start: now,
            recovery: None,
        }
    }
    fn ack(&mut self, now: Instant, sent: Instant, bytes: u64, rtt: &RttEstimator) {
        // Quinn refreshes the smoothed estimator *after* on_end_acks.
        // Bootstrap with the shortest actual ACK from this video period.
        if self.base.is_zero() {
            if sent < self.since {
                return;
            }
            self.floor = self.floor.min(now.saturating_duration_since(sent));
            self.rtt = self.floor;
        } else {
            self.rtt = rtt.get();
        }
        self.acked += bytes;
    }
    fn loss(&mut self, now: Instant, sent: Instant, persistent: bool, lost: u64, mtu: u64) {
        self.lost += lost;
        if persistent {
            *self = Self::new(now, 2 * mtu);
            self.recovery = Some(now);
        } else if lost == 0 && self.recovery.is_none_or(|last| sent > last) {
            // Explicit ECN. Never reduce more than once per recovery period.
            self.bytes = (self.bytes * 7 / 10).max(2 * mtu);
            self.recovery = Some(now);
        }
    }
    fn adjust(&mut self, now: Instant, flight: u64, mtu: u64) {
        self.peak = self.peak.max(flight);
        let elapsed = now.saturating_duration_since(self.since);
        // A link opened for discovery can be hours older than the video.
        // A cellular route change can raise the propagation delay by tens of
        // milliseconds. Using the connection lifetime minimum here would
        // mistake that entire difference for a queue, down to a two-MTU window.
        let warm = self.base.is_zero();
        let congested = self.rtt.saturating_sub(self.base) > Duration::from_millis(25);
        let period = if warm {
            self.rtt.max(Duration::from_millis(35))
        } else if congested {
            // A sudden bandwidth collapse can take the observed RTT above
            // a video packet's whole useful life. Drain on the earlier clock.
            self.base.max(Duration::from_millis(5))
        } else {
            // Wait for the previous change to travel through the path.
            self.rtt.max(Duration::from_millis(5))
        };
        if self.acked == 0 || elapsed < period {
            return;
        }
        // Keep a low water mark from the last full sample and this sample.
        // Always follow a falling RTT immediately, age out a stale minimum
        // after several ACK rounds even with a continuously busy socket.
        self.floor = self.floor.min(self.rtt);
        if warm
            || now.duration_since(self.sample_start)
                >= (self.base * 4).max(Duration::from_millis(100))
        {
            self.base = self.floor;
            self.floor = Duration::MAX;
            self.sample_start = now;
        }
        self.base = self.base.min(self.rtt);
        let delay = self.rtt.saturating_sub(self.base);
        // A single lost packet can represent most of a sparse flight.
        // Carry only sustained excess loss across rounds, including when
        // the path has a shallow queue and delay alone is uninformative.
        self.excess = (self.excess + self.lost).saturating_sub((self.acked + self.lost) * 3 / 100);
        let high_loss = self.excess >= 3 * mtu;
        if high_loss {
            self.excess = 0;
        }
        let busy = self.peak * 4 >= self.bytes * 3 || self.acked >= self.bytes;
        if high_loss || (busy && delay > Duration::from_millis(9)) {
            let bdp = self.acked as u128 * (self.base.as_micros() + 5_000) / elapsed.as_micros();
            let decreased = if high_loss {
                self.bytes * 4 / 5
            } else {
                self.bytes * 19 / 20
            };
            let floor = if high_loss || congested {
                self.bytes * 7 / 10
            } else {
                self.bytes * 17 / 20
            };
            self.bytes = (bdp as u64).clamp(floor, decreased).max(2 * mtu);
        } else if busy
            && delay < Duration::from_millis(5)
            && self
                .recovery
                .is_none_or(|t| now.duration_since(t) > self.rtt)
        {
            let gain = if self.lost > 0 {
                self.bytes / 12
            } else {
                self.bytes / 5
            };
            self.bytes = (self.bytes + self.acked.min(gain)).min(Self::MAX);
        }
        self.since = now;
        self.acked = 0;
        self.lost = 0;
        self.peak = 0;
    }
}

// Snapshot clones share only the video activity marker. Live feedback and
// congestion decisions remain under Quinn's connection lock.
#[derive(Clone)]
struct Policy {
    ordinary: Cubic,
    mtu: u16,
    active: Arc<Activity>,
    media: Option<Media>,
}
// An idle UDP association remains open for connection reuse. Its last
// video packet must not keep ordinary transfers in media mode for 45s.
// Use the timestamps already supplied by the packet loop and Quinn.
struct Activity {
    origin: Instant,
    last: AtomicU64,
    users: AtomicUsize,
}
impl Activity {
    fn tick(&self, t: Instant) -> u64 {
        t.saturating_duration_since(self.origin).as_millis() as u64
    }
    fn active(&self, now: Instant) -> bool {
        self.users.load(Relaxed) > 0
            && self.tick(now).saturating_sub(self.last.load(Relaxed)) < IDLE.as_millis() as u64
    }
}
pub struct Lease(Arc<Activity>);
impl Lease {
    pub fn mark(&self, arrived: Instant) {
        let tick = self.0.tick(arrived);
        if tick.saturating_sub(self.0.last.load(Relaxed)) >= 50 {
            self.0.last.fetch_max(tick, Relaxed);
        }
    }
}
impl Drop for Lease {
    fn drop(&mut self) {
        self.0.users.fetch_sub(1, Relaxed);
    }
}
pub fn activate(conn: &quinn::Connection) -> Option<Lease> {
    let policy = conn
        .congestion_state()
        .into_any()
        .downcast::<Policy>()
        .ok()?;
    policy.active.users.fetch_add(1, Relaxed);
    Some(Lease(policy.active))
}
impl Controller for Policy {
    fn on_sent(&mut self, now: Instant, _bytes: u64, _last: u64) {
        if !self.active.active(now) {
            self.media = None;
        } else if self.media.is_none() {
            self.media = Some(Media::new(now, 96 * 1024));
        }
    }
    fn on_ack(
        &mut self,
        now: Instant,
        sent: Instant,
        bytes: u64,
        limited: bool,
        rtt: &RttEstimator,
    ) {
        self.ordinary
            .on_ack(now, sent, bytes, limited || self.media.is_some(), rtt);
        if let Some(m) = &mut self.media {
            m.ack(now, sent, bytes, rtt);
        }
    }
    fn on_end_acks(&mut self, now: Instant, flight: u64, _limited: bool, _largest: Option<u64>) {
        if let Some(m) = &mut self.media {
            m.adjust(now, flight, self.mtu.into());
        }
    }
    fn on_congestion_event(&mut self, now: Instant, sent: Instant, persistent: bool, bytes: u64) {
        self.ordinary
            .on_congestion_event(now, sent, persistent, bytes);
        if let Some(m) = &mut self.media {
            m.loss(now, sent, persistent, bytes, self.mtu.into());
        }
    }
    fn on_mtu_update(&mut self, mtu: u16) {
        self.mtu = mtu;
        self.ordinary.on_mtu_update(mtu);
        if let Some(m) = &mut self.media {
            m.bytes = m.bytes.max(u64::from(mtu) * 2);
        }
    }
    fn window(&self) -> u64 {
        self.media
            .as_ref()
            .map_or_else(|| self.ordinary.window(), |m| m.bytes)
    }
    fn metrics(&self) -> ControllerMetrics {
        let mut stats = self.ordinary.metrics();
        stats.congestion_window = self.window();
        stats
    }
    fn clone_box(&self) -> Box<dyn Controller> {
        Box::new(self.clone())
    }
    fn initial_window(&self) -> u64 {
        self.ordinary.initial_window()
    }
    fn into_any(self: Box<Self>) -> Box<dyn Any> {
        self
    }
}

#[derive(Default)]
pub struct Burst {
    start: Option<Instant>,
    last: Option<Instant>,
    overloaded: Option<Instant>,
    limited: bool,
    size: usize,
}
impl Burst {
    pub fn stalled(&mut self) {
        self.overloaded = Some(Instant::now());
    }
    fn starts(&mut self, time: Instant) -> bool {
        let new = self
            .last
            .is_none_or(|at| time.duration_since(at) >= Duration::from_millis(2))
            || self
                .start
                .is_none_or(|at| time.duration_since(at) >= Duration::from_millis(6));
        self.last = Some(time);
        if new {
            self.start = Some(time);
        }
        new
    }
    // Under normal load admit every packet. Once an expired queue indicates
    // saturation, keep room for short updates. Do not let overlapping large
    // bursts keep the queue at its deadline forever. No parsing or rewrites.
    pub fn admit(&mut self, time: Instant, bytes: usize) -> bool {
        if self.starts(time) {
            self.size = 0;
            self.limited = self
                .overloaded
                .is_some_and(|at| at.elapsed() < Duration::from_secs(1))
                && time.elapsed() > Duration::from_millis(18);
        }
        self.size += bytes;
        !self.limited || self.size <= 24 * 1024
    }
}

// A reliable relay can look writable while retransmissions have already
// delayed the receiver. In that case keep ordinary bursts flowing and
// leave room for a full refresh, without admitting a train of overlapping
// refreshes that could strand audio and input behind seconds of video.
#[derive(Default)]
pub struct RelayBurst {
    burst: Burst,
    history: [usize; 5],
    last_large: Option<Instant>,
    threshold: usize,
}
impl RelayBurst {
    pub fn stalled(&mut self) {
        self.burst.stalled();
    }
    pub fn admit(&mut self, time: Instant, bytes: usize) -> bool {
        let b = &mut self.burst;
        if b.starts(time) {
            self.history.rotate_left(1);
            self.history[4] = b.size;
            let mut previous = self.history;
            previous.sort_unstable();
            self.threshold = (previous[2] + previous[2] / 2).max(16 * 1024);
            b.size = 0;
            b.limited = b
                .overloaded
                .is_some_and(|t| t.elapsed() < Duration::from_millis(500))
                && self
                    .last_large
                    .is_some_and(|t| time.duration_since(t) < Duration::from_millis(220));
        }
        b.size += bytes;
        if b.size <= self.threshold {
            return true;
        }
        if b.limited {
            return false;
        }
        self.last_large = Some(time);
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    const MTU: u64 = 1200;

    fn round(m: &mut Media, rtt: u64, loss: u64) {
        let duration = Duration::from_millis(rtt);
        let end = m.since + duration.max(Duration::from_millis(40));
        m.rtt = duration;
        m.acked = m.bytes;
        if loss != 0 {
            m.loss(end, m.since, false, loss, MTU);
        }
        m.adjust(end, m.bytes, MTU);
    }

    #[test]
    fn old_rtt_floor_cannot_pin_a_busy_mobile_connection() {
        let mut m = Media::new(Instant::now(), 96 * 1024);
        round(&mut m, 18, 0);
        let initial = m.bytes;
        round(&mut m, 34, 0);
        assert!(m.bytes < initial);
        for _ in 0..24 {
            round(&mut m, 34, 0);
        }
        assert_eq!(m.base, Duration::from_millis(34));
        assert!(m.bytes > initial);
        round(&mut m, 18, 0);
        assert_eq!(m.base, Duration::from_millis(18));
        for _ in 0..40 {
            round(&mut m, 18, 0);
        }
        assert_eq!(m.bytes, Media::MAX);
    }

    #[test]
    fn distinguish_isolated_loss_from_queue_pressure_and_ecn() {
        let mut m = Media::new(Instant::now(), 96 * 1024);
        let initial = m.bytes;
        round(&mut m, 35, MTU);
        assert!(m.bytes >= initial);
        let before = m.bytes;
        round(&mut m, 35, 8 * MTU);
        assert!(m.bytes < before);
        let now = m.since;
        let before = m.bytes;
        m.loss(now, now, false, 0, MTU);
        let reduced = m.bytes;
        assert!(reduced < before);
        m.loss(now + Duration::from_millis(1), now, false, 0, MTU);
        assert_eq!(m.bytes, reduced);
        m.loss(now, now, true, 2000, MTU);
        assert_eq!(m.bytes, 2 * MTU);
        assert_eq!(m.excess, 0);
    }

    #[test]
    fn only_active_video_changes_its_own_quic_controller() {
        let origin = Instant::now();
        let make = || {
            Arc::new(Adaptive)
                .build(origin, 1200)
                .into_any()
                .downcast::<Policy>()
                .ok()
                .unwrap()
        };
        let mut path = make();
        let mut other = make();
        let ordinary = path.window();
        let lease = || {
            path.active.users.fetch_add(1, Relaxed);
            Lease(path.active.clone())
        };
        let first = lease();
        let second = lease();
        let now = origin + Duration::from_secs(25);
        first.mark(now);
        path.on_sent(now, 1040, 10);
        other.on_sent(now, 1040, 10);
        assert!(path.media.is_some());
        assert!(other.media.is_none());
        drop(first);
        second.mark(now + Duration::from_secs(1));
        path.on_sent(now + IDLE, 1040, 11);
        assert!(path.media.is_some());
        path.on_sent(now + IDLE + Duration::from_secs(1), 128, 12);
        assert_eq!(path.window(), ordinary);
        second.mark(now + IDLE + Duration::from_secs(2));
        path.on_sent(now + IDLE + Duration::from_secs(2), 1040, 13);
        assert!(path.media.is_some());
        drop(second);
        path.on_sent(now + IDLE + Duration::from_secs(2), 128, 14);
        assert_eq!(path.window(), ordinary);
    }

    #[test]
    fn relay_gives_full_refreshes_room_without_cutting_regular_high_rate_updates() {
        let mut relay = RelayBurst::default();
        let t = Instant::now() - Duration::from_millis(400);
        let frame = |r: &mut RelayBurst, ms, count| {
            (0..count)
                .filter(|_| r.admit(t + Duration::from_millis(ms), 1024))
                .count()
        };
        for ms in [0, 8, 16, 24, 32] {
            assert_eq!(frame(&mut relay, ms, 60), 60);
        }
        assert_eq!(frame(&mut relay, 40, 180), 180);
        relay.stalled();
        assert_eq!(frame(&mut relay, 48, 60), 60);
        assert_eq!(frame(&mut relay, 56, 180), 90);
        assert_eq!(frame(&mut relay, 288, 180), 180);
    }

    #[test]
    fn trim_overlapping_bursts_only_after_local_expiry() {
        let mut bursts = Burst::default();
        let old = Instant::now() - Duration::from_millis(200);
        assert!((0..320).all(|_| bursts.admit(old, 1040)));
        bursts.stalled();
        let delayed = old + Duration::from_millis(20);
        assert!((0..24).all(|_| bursts.admit(delayed, 1024)));
        assert!(!bursts.admit(delayed, 1024));
        assert!(bursts.admit(delayed + Duration::from_millis(3), 1024));
        bursts.overloaded = Some(Instant::now() - Duration::from_secs(2));
        assert!((0..320).all(|_| bursts.admit(delayed + Duration::from_millis(7), 1040)));
    }
}
