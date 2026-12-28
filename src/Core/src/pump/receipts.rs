//! End-to-end feedback for relayed video. The two carrier connections
//! terminate at the relay, so their ACKs cannot reveal a slow second hop.
//! Receipts ride the existing authenticated peer TLS stream. They never
//! open a connection, authorize a mapping or count as application traffic.
use super::{MAX_DATAGRAM, Relaxed};
use anyhow::{Context, Result, ensure};
use portable_atomic::AtomicU64;
use std::{
    collections::VecDeque,
    time::{Duration, Instant},
};
use tokio::sync::Notify;

// Only on a negotiated v5+ relayed UDP stream. A marked datagram requests
// the cumulative offset (including length prefixes) after local delivery.
// The reverse direction uses an otherwise invalid length and a u64 offset.
pub(super) const REQUEST: u16 = 0x8000;
pub(super) const RECEIPT: u16 = 0xffff;
// The sender may append a changed queue-drop count immediately after a
// marked datagram. Neither control frame advances the payload offset.
pub(super) const DROPS: u16 = 0xfffe;
const QUANTUM: u64 = 32 * 1024;
// In a v6 relay the video client can request one delivery sample in its
// preface. The host may send it BEFORE media. It occupies window credit
// and solicits one ordinary receipt, never an application datagram.
pub(super) const SAMPLE: u16 = 0xfffd;
pub(super) const SAMPLE_SIZE: usize = 48 * 1024;
pub(super) const SAMPLE_CHUNK: usize = 4096;
const _: () = assert!(SAMPLE_CHUNK <= MAX_DATAGRAM && SAMPLE_SIZE.is_multiple_of(SAMPLE_CHUNK));
const _: () = assert!(SAMPLE_SIZE as u64 >= QUANTUM && SAMPLE_SIZE as u64 <= MIN);
const COOLDOWN: Duration = Duration::from_secs(10);
static LAST_SAMPLE: std::sync::Mutex<Option<Instant>> = std::sync::Mutex::new(None);
const MIN: u64 = 128 * 1024;
const START: u64 = 320 * 1024;
const MAX: u64 = if cfg!(target_pointer_width = "32") {
    512 * 1024
} else {
    2 * 1024 * 1024
};
const _: () =
    assert!(QUANTUM + 2 * (MAX_DATAGRAM + 2) as u64 <= MIN && MIN <= START && START <= MAX);

// One reader and one writer in the same session. Coalesce progress if the
// reverse carrier is busy. No timer, packet allocation or idle heartbeat.
#[derive(Default)]
pub(super) struct Progress {
    latest: AtomicU64,
    arrival: std::sync::Mutex<Option<(u64, Instant)>>,
    signal: Notify,
}

impl Progress {
    pub fn record(&self, position: u64) -> Result<()> {
        self.publish(position, None)
    }

    pub fn acknowledge(&self, position: u64, at: Instant) -> Result<()> {
        self.publish(position, Some(at))
    }

    fn publish(&self, position: u64, arrival: Option<Instant>) -> Result<()> {
        let before = self.latest.load(Relaxed);
        ensure!(position.saturating_sub(before) >= QUANTUM, "peer_protocol");
        if let Some(at) = arrival {
            *self.arrival.lock().unwrap() = Some((position, at));
        }
        self.latest.store(position, Relaxed);
        self.signal.notify_one();
        Ok(())
    }

    pub async fn changed(&self, previous: u64) -> u64 {
        loop {
            let value = self.latest.load(Relaxed);
            if value != previous {
                return value;
            }
            self.signal.notified().await;
        }
    }
}

// The limit applies to the process, including reconnects to other peers.
pub(super) fn take_sample(now: Instant) -> bool {
    let Ok(mut last) = LAST_SAMPLE.try_lock() else {
        return false;
    };
    if last.is_some_and(|t| now.saturating_duration_since(t) < COOLDOWN) {
        return false;
    }
    *last = Some(now);
    true
}

pub(super) fn reply(position: u64) -> [u8; 10] {
    let mut out = [0xff; 10];
    out[2..].copy_from_slice(&position.to_be_bytes());
    out
}

// This caps the sum in flight across both hops. The transport still owns
// pacing, loss recovery and congestion control. Grow only if the sender was
// blocked and delivery remained prompt, and drain on sustained queue delay.
pub(super) struct Window {
    sent: u64,
    confirmed: u64,
    marked: u64,
    capacity: u64,
    pending: VecDeque<(u64, Instant)>,
    floor: Duration,
    recent: Duration,
    sample_start: Instant,
    best: Duration,
    sampled: u64,
    reported: Option<(u64, Instant)>,
    adjusted: Instant,
    blocked: bool,
    pub congested: bool,
}
impl Window {
    pub fn new() -> Self {
        let now = Instant::now();
        Self {
            sent: 0,
            confirmed: 0,
            marked: 0,
            capacity: START,
            pending: VecDeque::new(),
            floor: Duration::MAX,
            recent: Duration::MAX,
            sample_start: now,
            best: Duration::MAX,
            sampled: 0,
            reported: None,
            adjusted: now,
            blocked: false,
            congested: false,
        }
    }

    pub fn sample(&mut self, now: Instant) {
        debug_assert_eq!(self.sent, 0);
        self.sent = SAMPLE_SIZE as u64;
        self.marked = self.sent;
        self.pending.push_back((self.sent, now));
    }

    fn confirm(&mut self, offset: u64, now: Instant) -> Result<()> {
        ensure!(
            offset > self.confirmed && offset <= self.sent,
            "peer_protocol"
        );
        let stamp = loop {
            let Some((pos, stamp)) = self.pending.pop_front() else {
                anyhow::bail!("peer_protocol")
            };
            ensure!(pos <= offset, "peer_protocol");
            if pos == offset {
                break stamp;
            }
        };
        self.confirmed = offset;
        self.adjust(now, now.duration_since(stamp));
        Ok(())
    }

    fn adjust(&mut self, now: Instant, delay: Duration) {
        // A short loss/retransmission spike isn't a standing queue. Sample
        // the shortest feedback delay over one flight and age the path
        // minimum so a network handover cannot lock us at the minimum.
        self.floor = self.floor.min(delay);
        self.recent = self.recent.min(delay);
        self.best = self.best.min(delay);
        let elapsed = now.duration_since(self.adjusted);
        if elapsed < self.floor.max(Duration::from_millis(25)) {
            return;
        }
        let excess = self.best.saturating_sub(self.floor);
        self.congested = self.best > Duration::from_millis(75)
            && (excess > Duration::from_millis(24) || self.best > Duration::from_millis(160));
        // If the window never filled, the application is already keeping
        // up. A higher propagation RTT alone must not choke that rate.
        if self.blocked
            && self.best > Duration::from_millis(75)
            && excess > Duration::from_millis(30)
        {
            // Keep enough credit for the observed delivery rate over a
            // flight, including one outstanding receipt and a full batch.
            let delivered = self.confirmed - self.sampled;
            let flight =
                (delivered as f64 * self.floor.as_secs_f64() / elapsed.as_secs_f64()) as u64;
            self.capacity = (self.capacity * 3 / 4)
                .max(flight + 2 * QUANTUM)
                .clamp(MIN, self.capacity);
        } else if self.blocked
            && !self.congested
            && (self.best < Duration::from_millis(55) || excess < Duration::from_millis(15))
        {
            self.capacity = (self.capacity + self.capacity / 3).min(MAX);
        }
        if now.duration_since(self.sample_start) >= Duration::from_millis(750) {
            self.floor = self.recent;
            self.recent = Duration::MAX;
            self.sample_start = now;
        }
        self.sampled = self.confirmed;
        self.adjusted = now;
        self.best = Duration::MAX;
        self.blocked = false;
    }

    pub async fn ready(&mut self, progress: &Progress) -> Result<()> {
        loop {
            if progress.latest.load(Relaxed) > self.confirmed {
                // The application can remain idle for seconds after a
                // receipt. Use its actual arrival, not the next write.
                // Only a changed receipt needs the timestamp lock.
                let (offset, at) = progress.arrival.lock().unwrap().context("peer_protocol")?;
                self.confirm(offset, at)?;
            }
            if self.sent - self.confirmed + (MAX_DATAGRAM + 2) as u64 <= self.capacity {
                return Ok(());
            }
            self.blocked = true;
            tokio::time::timeout(Duration::from_secs(5), progress.changed(self.confirmed)).await?;
        }
    }

    pub fn mark(&mut self, batch: &mut Vec<u8>, last: usize, drops: &AtomicU64) {
        self.sent += batch.len() as u64;
        if self.sent - self.marked >= QUANTUM {
            let now = Instant::now();
            self.marked = self.sent;
            self.pending.push_back((self.marked, now));
            batch[last] |= (REQUEST >> 8) as u8;
            let value = drops.load(Relaxed);
            if self.reported.is_none_or(|(prev, at)| {
                value != prev && now.duration_since(at) >= Duration::from_secs(1)
            }) {
                self.reported = Some((value, now));
                batch.extend_from_slice(&DROPS.to_be_bytes());
                batch.extend_from_slice(&value.to_be_bytes());
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reconnects_cannot_request_extra_startup_credit() {
        let start = Instant::now();
        assert!(take_sample(start));
        assert!(!take_sample(start));
        assert!(!take_sample(start + COOLDOWN - Duration::from_millis(1)));
        assert!(take_sample(start + COOLDOWN));
    }

    #[tokio::test]
    async fn coalesced_sample_and_media_receipt_restores_credit_only_once() {
        let mut w = Window::new();
        let progress = Progress::default();
        let start = Instant::now();
        w.sample(start);
        let drops = AtomicU64::new(0);
        for _ in 0..4 {
            w.mark(&mut vec![0; 8192], 0, &drops);
        }
        assert_eq!(w.sent, SAMPLE_SIZE as u64 + QUANTUM);
        assert_eq!(w.pending.len(), 2);
        progress
            .acknowledge(w.sent, start + Duration::from_millis(42))
            .unwrap();
        w.ready(&progress).await.unwrap();
        w.ready(&progress).await.unwrap();
        assert!(w.pending.is_empty() && w.confirmed == w.sent);
        assert!(progress.acknowledge(SAMPLE_SIZE as u64, start).is_err());
    }

    #[test]
    fn growth_requires_backpressure_and_a_fresh_network_can_recover() {
        let mut w = Window::new();
        let mut now = w.adjusted;
        let mut sample = |w: &mut Window, ms: u64, blocked: bool| {
            now += Duration::from_millis(200);
            w.blocked = blocked;
            w.confirmed += QUANTUM;
            w.adjust(now, Duration::from_millis(ms));
        };
        sample(&mut w, 25, false);
        sample(&mut w, 110, false);
        assert_eq!(w.capacity, START);
        sample(&mut w, 120, true);
        assert!(w.congested && w.capacity < START);
        for _ in 0..12 {
            sample(&mut w, 100, true);
        }
        assert!(w.capacity > START && w.capacity <= MAX && !w.congested);
        for _ in 0..12 {
            sample(&mut w, 5, false);
            sample(&mut w, 170, true);
        }
        assert_eq!(w.capacity, MIN);
    }
    #[tokio::test]
    async fn media_idle_time_is_not_delivery_latency() {
        let progress = Progress::default();
        let mut w = Window::new();
        let sent = Instant::now() - Duration::from_secs(1);
        w.adjusted = sent;
        w.sample_start = sent;
        w.sample(sent);
        progress
            .acknowledge(SAMPLE_SIZE as u64, sent + Duration::from_millis(70))
            .unwrap();
        w.ready(&progress).await.unwrap();
        assert_eq!(w.floor, Duration::from_millis(70));
        assert!(!w.congested && w.pending.is_empty() && w.confirmed == w.sent);
        assert!(progress.acknowledge(w.sent, Instant::now()).is_err());
    }

    #[tokio::test]
    async fn cumulative_receipts_are_bounded_and_must_match_a_request() {
        let progress = Progress::default();
        let mut w = Window::new();
        w.capacity = MIN;
        let drops = AtomicU64::new(8);
        let mut batch = vec![0; 8192];
        for i in 1..=14 {
            batch.truncate(8192);
            batch[512] = 0;
            w.ready(&progress).await.unwrap();
            w.mark(&mut batch, 512, &drops);
            assert_eq!(w.sent, i * 8192);
            assert_eq!(batch.len(), if i == 4 { 8202 } else { 8192 });
            if i == 4 {
                assert_eq!(&batch[8192..8194], &DROPS.to_be_bytes());
                assert_eq!(&batch[8194..], &8u64.to_be_bytes());
            }
            assert_eq!(batch[512] != 0, i % 4 == 0);
        }
        assert_eq!(w.pending.len(), 3);
        assert!(
            tokio::time::timeout(Duration::from_millis(1), w.ready(&progress))
                .await
                .is_err()
        );
        assert!(progress.record(100).is_err());
        progress.acknowledge(2 * QUANTUM, Instant::now()).unwrap();
        w.ready(&progress).await.unwrap();
        assert_eq!(w.pending.len(), 1);
        assert!(progress.record(2 * QUANTUM).is_err());
        progress
            .acknowledge(3 * QUANTUM + 1, Instant::now())
            .unwrap();
        assert!(w.ready(&progress).await.is_err());
        assert_eq!(&reply(1)[..2], &RECEIPT.to_be_bytes());
    }
}
