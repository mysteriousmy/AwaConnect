//! Keep a short-lived set of local bindings between authorized checks
//! when BOTH mappings change. No task and no receive/send operation run
//! in the gap. The next grant must prove every outbound destination again.
//! A current challenge can arrive on a binding from the previous grant.
use super::*;
use std::net::UdpSocket;

// A fixed upper bound per process, independent of device and peer count.
// Keep registered sockets and local-only senders separate. Only registered
// sockets can become anchors. A retired local sender can only receive.
pub(super) const ANCHORS: usize = 6;
const MAX_BOUND: usize = 72;
const IDLE: Duration = Duration::from_millis(3200);
const LIFETIME: Duration = Duration::from_millis(13200);

// The two peers use three cohorts each. One changes every grant,
// the other every other grant. Six grants therefore cover six distinct
// combinations while keeping at most 69 (expanded: 120) temporary sockets.
const COHORT: usize = WIDE - 1;
const _: () = assert!(3 * COHORT < MAX_BOUND);
const EXPANDED_BOUND: usize = 3 * MUTUAL_EXTRA + 1;
// Spend the same local budget earlier if both registrations were complete
// and the first rotation really missed. No inferred or extra remote ports.
const LOCAL_BATCHES: [usize; 6] = [0, 120, 120, 80, 40, 40];
const LOCAL_LIMIT: usize = 400;
const _: () = assert!(LOCAL_LIMIT + EXPANDED_BOUND <= 528);

#[derive(Default)]
pub(super) struct Contacts(Vec<u16>);
impl Contacts {
    // The IP is pinned in Scope. Record only successful sends. This set
    // permits a reply to a fresh challenge, never an outbound destination.
    pub(super) fn record(&mut self, port: u16, width: usize) {
        if self.0.len() < 2 * width && !self.0.contains(&port) {
            self.0.push(port);
        }
    }

    pub(super) fn saw(&self, port: u16) -> bool {
        self.0.contains(&port)
    }
}

type Saved = (UdpSocket, Contacts);
pub(super) type SocketSlot = (Option<usize>, Option<tokio::net::UdpSocket>, Contacts);

#[derive(Default)]
pub(super) struct LocalChecks {
    pub(super) listening: Vec<SocketSlot>,
    pub(super) fresh: Vec<SocketSlot>,
}

impl LocalChecks {
    // Called once, only after a complete new pair of registration lists.
    // Use the OS ephemeral allocator, excluding configured application ports.
    pub(super) fn bind(fresh: &mut [SocketSlot], reserved: &[(bool, u16)]) {
        for (_, socket, _) in fresh {
            let Ok(fd) = Interface::check_socket() else {
                break;
            };
            let Ok(addr) = fd.local_addr() else { continue };
            if addr.port() < 1024 || reserved.contains(&(false, addr.port())) {
                continue;
            }
            *socket = tokio::net::UdpSocket::from_std(fd).ok();
        }
    }
}

#[derive(Default)]
pub(in crate::direct) struct ReturnWindow {
    bindings: Mutex<Option<Bindings>>,
    // Independent of the control channel, peer and session. Even a
    // reconnect cannot replenish a burst of expanded grants.
    expanded: Mutex<Vec<Instant>>,
    local: Mutex<Vec<(Instant, usize)>>,
}

impl ReturnWindow {
    // Same process-wide rolling interval as the grants. Failure, network
    // changes or switching peers do not refill the local socket allowance.
    pub(super) fn reserve_local(&self, now: Instant, count: usize) -> usize {
        let mut recent = self.local.lock().unwrap();
        recent.retain(|&(t, _)| now.saturating_duration_since(t) < Duration::from_secs(30));
        let used = recent.iter().map(|(_, n)| n).sum::<usize>();
        let granted = count.min(LOCAL_LIMIT.saturating_sub(used));
        if granted > 0 {
            recent.push((now, granted));
        }
        granted
    }

    // A single observer has no second port to compare. Only offer a
    // follow-up when the previous paced check registered a complete set,
    // observed remapping and exhausted its pairs with no valid reply.
    pub(super) fn follow_up(&self, owner: &CheckRun<'_>, remote: SocketAddr) -> bool {
        self.bindings.lock().unwrap().as_ref().is_some_and(|old| {
            old.complete && !old.expired() && old.scope.rotating && old.scope.matches(owner, remote)
        })
    }

    pub(super) fn allow_expanded(&self, now: Instant) -> bool {
        let mut recent = self.expanded.lock().unwrap();
        recent.retain(|&t| now.saturating_duration_since(t) < Duration::from_secs(30));
        if recent.len() >= 6 {
            return false;
        }
        recent.push(now);
        true
    }
}

struct Scope {
    generation: u64,
    network: usize,
    peer: String,
    outgoing: bool,
    server: SocketAddr,
    primary: SocketAddr,
    rotating: bool,
    cohort: usize,
}

impl Scope {
    fn matches(&self, owner: &CheckRun<'_>, remote: SocketAddr) -> bool {
        self.peer == owner.trace.peer
            && self.outgoing == owner.trace.outgoing
            && self.network == owner.trace.network
            && self.generation == owner.trace.generation
            && self.server == owner.server
            && self.primary == remote
    }

    fn bound(&self) -> usize {
        if self.cohort == MUTUAL_EXTRA {
            EXPANDED_BOUND
        } else {
            MAX_BOUND
        }
    }
}

pub(super) struct Bindings {
    scope: Scope,
    complete: bool,
    misses: u8,
    local: Vec<Saved>,
    started: Instant,
    last: Instant,
    anchors: Vec<Saved>,
    passive: Vec<Saved>,
    // Only used for sorting this grant's verified list. Never emit to a
    // saved port or accept a token from any previous check.
    preferred: Vec<u16>,
}

impl Bindings {
    fn expired(&self) -> bool {
        self.last.elapsed() >= IDLE || self.started.elapsed() >= LIFETIME
    }

    pub(super) fn resume(
        owner: &CheckRun<'_>,
        primary: SocketAddr,
        rotating: bool,
        width: usize,
    ) -> Self {
        let cohort = width.max(COHORT);
        if let Some(store) = owner.node.direct.get()
            && let Some(mut old) = store.returns.bindings.lock().unwrap().take()
            && !old.expired()
            && old.scope.matches(owner, primary)
            && old.scope.rotating == rotating
            && (old.scope.cohort == cohort || (old.complete && old.scope.cohort < cohort))
        {
            // Retain the first, smaller set during a negotiated increase.
            // Do not reset the start time. Any renewed sockets must still
            // register under this grant before initiating a new pair.
            old.scope.cohort = cohort;
            old.complete = false;
            if rotating && old.scope.outgoing && old.passive.len() > 2 * cohort {
                // Renew the oldest cohort. Nothing may send until a new
                // registration for that binding succeeds.
                let n = (old.passive.len() - 2 * cohort).min(cohort);
                old.anchors.extend(old.passive.drain(..n));
            }
            // Leave room before any new bind, even after a partial grant.
            old.passive.truncate(old.scope.bound() - 1 - cohort);
            return old;
        }
        let started = Instant::now();
        Self {
            scope: Scope {
                generation: owner.trace.generation,
                network: owner.trace.network,
                peer: owner.trace.peer.clone(),
                outgoing: owner.trace.outgoing,
                server: owner.server,
                primary,
                rotating,
                cohort,
            },
            complete: false,
            misses: 0,
            local: Vec::new(),
            started,
            last: started,
            anchors: Vec::new(),
            passive: Vec::new(),
            preferred: Vec::new(),
        }
    }

    pub(super) fn take(&mut self) -> Option<Saved> {
        self.anchors.pop()
    }

    fn eligible(&self, capacity: Capacity) -> bool {
        self.scope.rotating
            && self.scope.cohort == MUTUAL_EXTRA
            && capacity == Capacity::Full
            && (1..=5).contains(&self.misses)
            && !self.expired()
    }

    pub(super) fn local_checks(&mut self) -> LocalChecks {
        if self.scope.cohort != MUTUAL_EXTRA
            || self.misses == 0
            || !self.eligible(Capacity::measure(Some(self.local.len())))
        {
            self.local.clear();
            return LocalChecks::default();
        }
        let listening: Vec<_> = self
            .local
            .drain(..)
            .filter_map(|(fd, contacts)| {
                Some((
                    None,
                    Some(tokio::net::UdpSocket::from_std(fd).ok()?),
                    contacts,
                ))
            })
            .collect();
        let batch = LOCAL_BATCHES[usize::from(self.misses)];
        let fresh = (0..batch.min(LOCAL_LIMIT.saturating_sub(listening.len())))
            .map(|i| (Some(i), None, Contacts::default()))
            .collect();
        LocalChecks { listening, fresh }
    }

    pub(super) fn attach(&mut self, sockets: &mut Vec<SocketSlot>) -> Vec<u16> {
        for (s, contacts) in self
            .passive
            .drain(..)
            .take(self.scope.bound().saturating_sub(sockets.len() + 1))
        {
            if let Ok(sock) = tokio::net::UdpSocket::from_std(s) {
                sockets.push((None, Some(sock), contacts));
            }
        }
        std::mem::take(&mut self.preferred)
    }

    pub(super) fn save(
        mut self,
        round: &ExtraRound<'_, '_>,
        sockets: Vec<SocketSlot>,
        local: LocalChecks,
    ) {
        let owner = round.owner;
        if !owner.live()
            || self.started.elapsed() >= LIFETIME
            || (round.index == 2
                && owner.trace.outgoing
                && owner.trace.search.index >= owner.trace.search.limit)
        {
            return;
        }
        let Some(plan) = round.pairs.get() else {
            return;
        };
        if plan.ordered.is_empty() {
            return;
        }
        self.complete = round.paced
            && plan.ordered.len() == self.scope.cohort
            && round.stats().received.load(Relaxed) == 0
            && round.stats().pair_sent.load(Relaxed) as usize
                == self.scope.cohort * self.scope.cohort
            && matches!(
                round.stats().pattern.get().copied(),
                Some("irregular" | "sequential")
            );
        self.misses = if self.complete {
            self.misses.saturating_add(1)
        } else {
            0
        };
        if self.complete && self.misses < 6 {
            self.local = local
                .listening
                .into_iter()
                .chain(local.fresh)
                .filter(|(_, _, contacts)| !contacts.0.is_empty())
                .filter_map(|(_, fd, contacts)| Some((fd?.into_std().ok()?, contacts)))
                .take(LOCAL_LIMIT)
                .collect();
        }
        let mut ranked = Vec::new();
        for (idx, socket, contacts) in sockets {
            let Some(s) = socket.and_then(|s| s.into_std().ok()) else {
                continue;
            };
            let s = (s, contacts);
            if let Some(i) = idx
                && let Some((_, rank)) = plan.normal.first[i]
            {
                // Renew the same anchors only when they registered again.
                ranked.push(((i >= round.renewed, rank), s));
            } else {
                self.passive.push(s);
            }
        }
        ranked.sort_unstable_by_key(|v| v.0);
        let renew = if self.scope.rotating {
            if !self.scope.outgoing && round.index == 1 {
                self.scope.cohort
            } else {
                0
            }
        } else {
            ANCHORS
        };
        for (_, s) in ranked {
            if self.anchors.len() < renew {
                self.anchors.push(s);
            } else {
                self.passive.push(s);
            }
        }
        if self.scope.rotating {
            if self.passive.is_empty() && self.anchors.is_empty() {
                return;
            }
        } else {
            if self.anchors.is_empty() {
                return;
            }
            self.preferred
                .extend(plan.ordered.iter().take(ANCHORS).map(SocketAddr::port));
        }
        self.last = Instant::now();
        if let Some(direct) = owner.node.direct.get() {
            *direct.returns.bindings.lock().unwrap() = Some(self);
        }
    }
}

impl Direct {
    pub(crate) fn expire_returns(&self, st: &crate::engine::State) {
        let mut cache = self.returns.bindings.lock().unwrap();
        if cache.as_ref().is_some_and(|old| {
            old.expired()
                || old.scope.network != connectivity::generation()
                || old.scope.generation != st.generation
                || !st.profile.trusted.contains_key(&old.scope.peer)
                || st.recent_quic(&old.scope.peer)
        }) {
            *cache = None;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn window() -> Bindings {
        let now = Instant::now();
        Bindings {
            complete: false,
            misses: 0,
            local: Vec::new(),
            scope: Scope {
                generation: 7,
                network: 4,
                peer: "phone".into(),
                outgoing: true,
                server: "127.0.0.1:7444".parse().unwrap(),
                primary: "127.0.0.1:40321".parse().unwrap(),
                rotating: false,
                cohort: COHORT,
            },
            started: now,
            last: now,
            anchors: vec![],
            passive: vec![],
            preferred: vec![40322, 40323],
        }
    }

    #[test]
    fn local_budget_is_shared_and_does_not_refill_at_session_boundaries() {
        let cache = ReturnWindow::default();
        let start = Instant::now();
        assert_eq!(LOCAL_BATCHES.iter().sum::<usize>(), LOCAL_LIMIT);
        for n in LOCAL_BATCHES {
            assert!(n <= 3 * MUTUAL_EXTRA);
            assert_eq!(cache.reserve_local(start, n), n);
        }
        assert_eq!(cache.reserve_local(start + Duration::from_secs(29), 120), 0);
        assert_eq!(
            cache.reserve_local(start + Duration::from_secs(30), 120),
            120
        );
    }

    #[test]
    fn local_senders_require_a_full_miss_and_headroom() {
        let mut w = window();
        w.scope.rotating = true;
        w.scope.cohort = MUTUAL_EXTRA;
        for i in 0..=6 {
            w.misses = i;
            assert!(!w.eligible(Capacity::Basic));
            assert!(!w.eligible(Capacity::Rolling));
            assert_eq!(w.eligible(Capacity::Full), (1..=5).contains(&i));
        }
        w.misses = 2;
        w.scope.cohort = COHORT;
        assert!(!w.eligible(Capacity::Full));
        w.scope.cohort = MUTUAL_EXTRA;
        w.last -= IDLE;
        assert!(!w.eligible(Capacity::Full));
    }

    #[test]
    fn return_evidence_is_local_to_the_socket_and_bounded() {
        let mut earlier = Contacts::default();
        let unrelated = Contacts::default();
        for i in 0..COHORT as u16 * 3 {
            earlier.record(5000 + i, COHORT);
            earlier.record(5000 + i, COHORT);
        }
        assert_eq!(earlier.0.len(), 2 * COHORT);
        assert!(earlier.saw(5000));
        assert!(!earlier.saw(5000 + 2 * COHORT as u16));
        assert!(!unrelated.saw(5000));
    }

    #[test]
    fn expanded_grants_are_metered_even_without_retained_sockets() {
        let window = ReturnWindow::default();
        let start = Instant::now();
        for i in 0..6 {
            assert!(window.allow_expanded(start + Duration::from_secs(i)));
        }
        assert!(!window.allow_expanded(start + Duration::from_secs(29)));
        assert!(window.allow_expanded(start + Duration::from_secs(30)));
        assert!(!window.allow_expanded(start + Duration::from_secs(30)));
    }

    #[test]
    fn activity_cannot_extend_the_absolute_expiry() {
        let mut w = window();
        assert!(!w.expired());
        w.last -= IDLE;
        assert!(w.expired());
        w.last = Instant::now();
        w.started -= LIFETIME;
        assert!(w.expired());
    }

    #[tokio::test]
    async fn retained_sockets_are_unranked_and_include_the_main_in_the_cap() {
        let mut w = window();
        for _ in 0..3 {
            let fd = UdpSocket::bind("127.0.0.1:0").unwrap();
            fd.set_nonblocking(true).unwrap();
            w.passive.push((fd, Contacts::default()));
        }
        // Simulate occupied active slots without opening dozens of fds.
        let mut slots: Vec<SocketSlot> = (0..MAX_BOUND - 3)
            .map(|i| (Some(i), None, Contacts::default()))
            .collect();
        let first = slots.len();
        assert_eq!(w.attach(&mut slots), vec![40322, 40323]);
        assert_eq!(slots.len() + 1, MAX_BOUND);
        assert!(
            slots[first..]
                .iter()
                .all(|(i, s, _)| i.is_none() && s.is_some())
        );
        assert!(w.passive.is_empty());
        assert!(w.attach(&mut slots).is_empty());
    }
}
