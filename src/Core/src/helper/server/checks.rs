//! A helper exchanges only fresh, observed public endpoints. No device
//! sends a port number, address list or destination range in a ready frame.
use super::*;
use crate::direct::traversal::{HELPER_EXPANDED, MUTUAL_EXTRA};
use crate::stun::refresh::public;

const COOLDOWN: Duration = Duration::from_secs(4);
const EXPIRY: Duration = Duration::from_millis(650);
const MAX_TICKETS: usize = 448;

struct Ready {
    peer: String,
    sid: String,
    at: Instant,
    round: u8,
    caller: bool,
    wide: bool,
    preserved: bool,
    follow_up: bool,
}
impl Ready {
    fn matches(&self, me: &str, other: &Self) -> bool {
        self.peer == me
            && self.sid == other.sid
            && self.round == other.round
            && self.caller != other.caller
            && self.at.elapsed() < Duration::from_millis(1100)
    }
}

#[derive(Default)]
pub(super) struct Participation {
    ready: Option<Ready>,
    issued: Option<Ready>,
}
impl Participation {
    pub(super) fn forget(&mut self, peer: &str) {
        if self.ready.as_ref().is_some_and(|r| r.peer == peer) {
            self.ready = None;
        }
    }
    fn allows(&self, ready: &Ready) -> bool {
        match (ready.round, &self.issued) {
            (1, previous) => previous.as_ref().is_none_or(|p| p.at.elapsed() >= COOLDOWN),
            (2, Some(first)) => {
                first.round == 1
                    && first.peer == ready.peer
                    && first.sid == ready.sid
                    && first.caller == ready.caller
                    && first.wide == ready.wide
                    && (Duration::from_millis(850)..COOLDOWN).contains(&first.at.elapsed())
            }
            _ => false,
        }
    }
}

struct Slots {
    device: String,
    primary: SocketAddr,
    ports: Vec<u16>,
}
struct Batch {
    sides: [Slots; 2],
    sid: String,
    round: u8,
    at: Instant,
}
#[derive(Default)]
pub(super) struct Batches {
    pending: BTreeMap<String, Batch>,
    tickets: BTreeMap<String, (String, usize, usize)>,
}
impl Batches {
    pub(super) fn contains(&self, key: &str) -> bool {
        self.tickets.contains_key(key)
    }
    fn take(&mut self, nonce: &str) -> Option<Batch> {
        let active = self.pending.remove(nonce)?;
        self.tickets.retain(|_, (n, _, _)| n != nonce);
        Some(active)
    }
    pub(super) fn withdraw(&mut self, peer: &str) {
        self.pending
            .retain(|_, b| b.sides.iter().all(|s| s.device != peer));
        self.tickets
            .retain(|_, (n, _, _)| self.pending.contains_key(n));
    }
}

impl Device {
    fn primary(&self) -> Option<SocketAddr> {
        self.observed
            .filter(|(a, t)| {
                t.elapsed() < Duration::from_secs(22) && public(*a) && a.ip() == self.addr.ip()
            })
            .map(|(a, _)| a)
    }
    fn check_message(&self, message: Signal) {
        let _ = self.send.try_send(Event::Check {
            message: Box::new(message),
        });
    }
}

impl Server {
    pub(super) fn check_ready(
        self: &Arc<Self>,
        me: &str,
        run: &str,
        round: u8,
        body: [u8; 49],
    ) -> Result<()> {
        let flags = body[0];
        ensure!(flags & !15 == 0, "helper_protocol");
        let ready = Ready {
            peer: hex::encode(&body[1..33]),
            sid: hex::encode(&body[33..]),
            round,
            at: Instant::now(),
            caller: flags & 1 != 0,
            wide: flags & 2 != 0,
            preserved: flags & 4 != 0,
            follow_up: flags & 8 != 0,
        };
        let mut book = self.book.lock().unwrap();
        let me_entry = book.devices.get(me).context("not_ready")?;
        ensure!(
            me_entry.run == run
                && me_entry.peers.contains(&ready.peer)
                && (!ready.follow_up || (me_entry.expanded && ready.wide && !ready.preserved)),
            "forbidden"
        );
        if let Some(nonce) = book.prepare(me, ready) {
            // No periodic wakeup. Deliver a partial list once, even after
            // loss of the last UDP registration. Never reuse a spent key.
            let server = Arc::downgrade(self);
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(345)).await;
                if let Some(server) = server.upgrade() {
                    server.book.lock().unwrap().exchange(&nonce);
                }
            });
        }
        Ok(())
    }
}

impl Book {
    fn prepare(&mut self, me: &str, ready: Ready) -> Option<String> {
        let peer = ready.peer.clone();
        if !self.mutual(me, &peer, false) || !self.devices[me].checks.allows(&ready) {
            return None;
        }
        let primary = [self.devices[me].primary()?, self.devices[&peer].primary()?];
        let other = &self.devices[&peer].checks;
        let Some(pending) = other
            .ready
            .as_ref()
            .filter(|p| p.matches(me, &ready) && other.allows(p))
        else {
            self.devices.get_mut(me)?.checks.ready = Some(ready);
            return None;
        };
        let wide = ready.wide && pending.wide;
        // Port preservation is just a scheduling hint. It is not a
        // measurement of filtering or proof of the client's address.
        let mixed = ready.preserved != pending.preserved;
        let rotating = wide && self.devices[me].rotating && self.devices[&peer].rotating;
        let mutual = rotating && !ready.preserved && !pending.preserved;
        let prior = |device: &Device, remote: &str| {
            device.expanded
                && device.checks.issued.as_ref().is_some_and(|last| {
                    last.peer == remote
                        && last.wide
                        && !last.preserved
                        && last.at.elapsed() < Duration::from_secs(8)
                })
        };
        let expanded = mutual
            && ready.follow_up
            && pending.follow_up
            && prior(&self.devices[me], &peer)
            && prior(&self.devices[&peer], me)
            && self.checks.tickets.len() + 2 * MUTUAL_EXTRA <= MAX_TICKETS;
        let count = if expanded {
            MUTUAL_EXTRA
        } else if wide && (mutual || mixed || ready.round == 2) {
            23
        } else {
            7
        };
        if self.checks.tickets.len() + 2 * count > MAX_TICKETS {
            return None;
        }
        let sid = ready.sid.clone();
        let round = ready.round;
        let pending = self.devices.get_mut(&peer)?.checks.ready.take()?;
        let nonce = id(12);
        let flags = [ready.preserved, pending.preserved];
        for (i, (device, mut consent)) in [(me, ready), (peer.as_str(), pending)]
            .into_iter()
            .enumerate()
        {
            let mut keys = Vec::with_capacity(count);
            for idx in 0..count {
                let key = id(12);
                self.checks
                    .tickets
                    .insert(key.clone(), (nonce.clone(), i, idx));
                keys.push(key);
            }
            let own = self.devices.get_mut(device)?;
            own.check_message(Signal {
                peer: consent.peer.clone(),
                nonce: nonce.clone(),
                nonces: keys,
                round: Some(round),
                candidates: vec![primary[1 - i]],
                traversal: if expanded {
                    Some(HELPER_EXPANDED)
                } else if mutual {
                    Some(4)
                } else if rotating && mixed {
                    Some(5)
                } else if mixed && wide {
                    Some(3)
                } else if round == 1 {
                    Some(2)
                } else {
                    None
                },
                nat_profile: if !expanded && (mixed || mutual) {
                    if flags[1 - i] { "same" } else { "changed" }.into()
                } else {
                    String::new()
                },
                ..Signal::new("checkRound", &sid)
            });
            // The cooldown is per search, not per pool. A second pool
            // must not reset the start of the four-second interval.
            consent.at = if round == 2 {
                own.checks.issued.as_ref()?.at
            } else {
                Instant::now()
            };
            own.checks.issued = Some(consent);
            own.checks.ready = None;
        }
        self.checks.pending.insert(
            nonce.clone(),
            Batch {
                sides: [me, &peer].map(|device| Slots {
                    device: device.into(),
                    primary: primary[usize::from(device != me)],
                    ports: vec![0; count],
                }),
                sid,
                round,
                at: Instant::now(),
            },
        );
        Some(nonce)
    }
    pub(super) fn observe_check(&mut self, key: &str, addr: SocketAddr) {
        let Some((nonce, i, idx)) = self.checks.tickets.get(key) else {
            return;
        };
        let Some(batch) = self.checks.pending.get_mut(nonce) else {
            return;
        };
        let side = &mut batch.sides[*i];
        if batch.at.elapsed() > EXPIRY
            || !public(addr)
            || side.primary.ip() != addr.ip()
            || side.primary == addr
            || side.ports.contains(&addr.port())
        {
            return;
        }
        side.ports[*idx] = addr.port();
        let (nonce, _, _) = self.checks.tickets.remove(key).unwrap();
        if batch.sides.iter().all(|s| !s.ports.contains(&0)) {
            self.exchange(&nonce);
        }
    }
    fn exchange(&mut self, nonce: &str) {
        let Some(batch) = self.checks.take(nonce) else {
            return;
        };
        let [a, b] = &batch.sides;
        if batch.at.elapsed() > EXPIRY
            || !self.mutual(&a.device, &b.device, false)
            || batch
                .sides
                .iter()
                .any(|s| self.devices[&s.device].primary() != Some(s.primary))
        {
            return;
        }
        for (own, remote) in [(a, b), (b, a)] {
            self.devices[&own.device].check_message(Signal {
                peer: remote.device.clone(),
                round: Some(batch.round),
                nonce: nonce.into(),
                ports: own.ports.clone(),
                candidates: remote
                    .ports
                    .iter()
                    .filter(|&&p| p >= 1024)
                    .map(|&p| SocketAddr::new(remote.primary.ip(), p))
                    .collect(),
                ..Signal::new("checkPeers", &batch.sid)
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn endpoint(host: u8, port: u16) -> SocketAddr {
        SocketAddr::from(([203, 0, 113, host], port))
    }
    fn setup() -> (Book, mpsc::Receiver<Event>, mpsc::Receiver<Event>) {
        let mut book = Book::default();
        let mut add = |id: &str, other: &str, n| {
            let (send, rx) = mpsc::channel(16);
            book.devices.insert(
                id.into(),
                Device {
                    checks: Default::default(),
                    rotating: false,
                    expanded: false,
                    run: format!("run-{id}"),
                    network: "shared".into(),
                    coordinated: true,
                    relay: false,
                    last_wake: None,
                    reverse: None,
                    addr: endpoint(n, 4200),
                    observed: Some((endpoint(n, 5200), Instant::now())),
                    updated: Instant::now(),
                    tcp: true,
                    last_tcp: None,
                    challenge: String::new(),
                    homes: Default::default(),
                    peers: BTreeSet::from([other.to_owned()]),
                    send,
                },
            );
            rx
        };
        let a = add("a", "b", 1);
        let b = add("b", "a", 2);
        (book, a, b)
    }
    fn ack(peer: &str) -> Ready {
        Ready {
            peer: peer.into(),
            sid: "session".into(),
            round: 1,
            at: Instant::now(),
            caller: peer == "b",
            wide: true,
            preserved: peer == "a",
            follow_up: false,
        }
    }
    fn grant(rx: &mut mpsc::Receiver<Event>) -> Signal {
        let Event::Check { message } = rx.try_recv().unwrap() else {
            panic!("expected a check")
        };
        *message
    }
    #[test]
    fn larger_helper_grants_require_prior_mutual_checks_and_two_fresh_requests() {
        for (both_new, request, expected) in
            [(true, true, 40), (false, true, 23), (true, false, 23)]
        {
            let (mut book, mut a, mut b) = setup();
            for (id, device) in &mut book.devices {
                device.expanded = both_new || id == "a";
                device.rotating = true;
            }
            for (round, size) in [(1, 23), (2, expected)] {
                assert!(
                    book.prepare(
                        "a",
                        Ready {
                            round,
                            follow_up: true,
                            ..ack("b")
                        }
                    )
                    .is_none()
                );
                let nonce = book
                    .prepare(
                        "b",
                        Ready {
                            round,
                            preserved: false,
                            follow_up: request,
                            ..ack("a")
                        },
                    )
                    .unwrap();
                for grant in [grant(&mut a), grant(&mut b)] {
                    assert_eq!(grant.nonces.len(), size);
                    if size == 40 {
                        assert_eq!(grant.traversal, Some(HELPER_EXPANDED));
                        assert!(grant.nat_profile.is_empty());
                    } else {
                        assert_eq!(grant.traversal, Some(4));
                    }
                }
                book.checks.take(&nonce);
                for device in book.devices.values_mut() {
                    device.checks.issued.as_mut().unwrap().at -= Duration::from_secs(1);
                }
            }
        }
    }

    #[test]
    fn rotation_needs_both_watches_and_both_wide_pools() {
        for (left, right, wide, mixed, first, second) in [
            (false, true, true, false, Some(2), None),
            (true, false, true, false, Some(2), None),
            (true, true, false, false, Some(2), None),
            (true, true, true, false, Some(4), Some(4)),
            (true, true, true, true, Some(5), Some(5)),
            (true, false, true, true, Some(3), Some(3)),
        ] {
            let (mut book, mut a, mut b) = setup();
            book.devices.get_mut("a").unwrap().rotating = left;
            book.devices.get_mut("b").unwrap().rotating = right;
            for (round, plan) in [(1, first), (2, second)] {
                assert!(book.prepare("a", Ready { round, ..ack("b") }).is_none());
                let nonce = book
                    .prepare(
                        "b",
                        Ready {
                            round,
                            wide,
                            preserved: mixed,
                            ..ack("a")
                        },
                    )
                    .unwrap();
                let expected = if wide && (round == 2 || plan != Some(2)) {
                    23
                } else {
                    7
                };
                for grant in [grant(&mut a), grant(&mut b)] {
                    assert_eq!(grant.traversal, plan);
                    assert_eq!(grant.nonces.len(), expected);
                    assert_eq!(grant.nonce, nonce);
                }
                book.checks.take(&nonce);
                for device in book.devices.values_mut() {
                    device.checks.issued.as_mut().unwrap().at -= Duration::from_secs(1);
                }
            }
        }
    }

    #[test]
    fn readiness_requires_opposite_fresh_roles_and_live_mutual_pairing() {
        let (mut book, mut a, mut b) = setup();
        assert!(book.prepare("a", ack("b")).is_none());
        for ready in [
            Ready {
                caller: true,
                ..ack("a")
            },
            Ready {
                sid: "elsewhere".into(),
                ..ack("a")
            },
            Ready {
                round: 2,
                ..ack("a")
            },
        ] {
            assert!(book.prepare("b", ready).is_none());
        }
        book.devices
            .get_mut("a")
            .unwrap()
            .checks
            .ready
            .as_mut()
            .unwrap()
            .at -= Duration::from_secs(2);
        assert!(book.prepare("b", ack("a")).is_none());
        book.devices.get_mut("b").unwrap().peers.clear();
        assert!(book.prepare("a", ack("b")).is_none());
        assert!(book.checks.tickets.is_empty() && a.try_recv().is_err() && b.try_recv().is_err());
    }
    #[test]
    fn partial_registration_rejects_replay_duplicates_private_or_wrong_ip() {
        let (mut book, mut a, mut b) = setup();
        book.prepare("a", ack("b"));
        let nonce = book.prepare("b", ack("a")).unwrap();
        let left = grant(&mut a);
        let right = grant(&mut b);
        assert_eq!(left.traversal, Some(3));
        assert_eq!(right.traversal, Some(3));
        assert_eq!(left.nonces.len(), 23);
        assert_eq!(book.checks.tickets.len(), 46);
        let first = &left.nonces[0];
        for bad in [
            endpoint(2, 6100),
            endpoint(1, 80),
            endpoint(1, 5200),
            SocketAddr::from(([10, 0, 0, 1], 6200)),
        ] {
            book.observe_check(first, bad);
            assert!(book.checks.contains(first));
        }
        book.observe_check(first, endpoint(1, 6100));
        book.observe_check(first, endpoint(1, 7100));
        book.observe_check(&left.nonces[1], endpoint(1, 6100));
        assert!(book.checks.contains(&left.nonces[1]));
        book.observe_check(&right.nonces[2], endpoint(2, 6200));
        book.exchange(&nonce);
        book.exchange(&nonce);
        let x = grant(&mut a);
        let y = grant(&mut b);
        assert_eq!(x.candidates, [endpoint(2, 6200)]);
        assert_eq!(y.candidates, [endpoint(1, 6100)]);
        assert_eq!(&x.ports[..3], &[6100, 0, 0]);
        assert_eq!(&y.ports[..3], &[0, 0, 6200]);
        assert!(book.checks.tickets.is_empty() && book.checks.pending.is_empty());
        assert!(a.try_recv().is_err() && b.try_recv().is_err());
    }
    #[test]
    fn withdraw_changed_observation_or_expiry_discard_pending_list() {
        for failure in 0..3 {
            let (mut book, mut a, mut b) = setup();
            book.prepare(
                "a",
                Ready {
                    wide: false,
                    ..ack("b")
                },
            );
            let key = book.prepare("b", ack("a")).unwrap();
            let left = grant(&mut a);
            assert_eq!(left.nonces.len(), 7);
            let _ = grant(&mut b);
            match failure {
                0 => book.withdraw("b"),
                1 => {
                    book.devices.get_mut("b").unwrap().observed =
                        Some((endpoint(2, 5277), Instant::now()))
                }
                _ => book.checks.pending.get_mut(&key).unwrap().at -= Duration::from_secs(1),
            }
            book.observe_check(&left.nonces[0], endpoint(1, 6100));
            book.exchange(&key);
            assert!(book.checks.tickets.is_empty() && book.checks.pending.is_empty());
            assert!(!matches!(a.try_recv(), Ok(Event::Check { .. })));
        }
    }
    #[test]
    fn second_pool_cannot_restart_or_shortcut_cooldown() {
        let (mut book, _a, _b) = setup();
        book.prepare("a", ack("b"));
        book.prepare("b", ack("a")).unwrap();
        let then = Instant::now() - Duration::from_millis(1200);
        for d in book.devices.values_mut() {
            assert!(!d.checks.allows(&Ready {
                round: 2,
                ..ack(&d.checks.issued.as_ref().unwrap().peer)
            }));
            d.checks.issued.as_mut().unwrap().at = then;
        }
        book.prepare(
            "a",
            Ready {
                round: 2,
                ..ack("b")
            },
        );
        book.prepare(
            "b",
            Ready {
                round: 2,
                ..ack("a")
            },
        )
        .unwrap();
        let rule = &mut book.devices.get_mut("a").unwrap().checks;
        assert_eq!(rule.issued.as_ref().unwrap().at, then);
        assert!(
            !rule.allows(&ack("b"))
                && !rule.allows(&Ready {
                    round: 2,
                    ..ack("b")
                })
        );
        rule.issued.as_mut().unwrap().at = Instant::now() - COOLDOWN;
        assert!(rule.allows(&ack("b")));
    }
    #[test]
    fn stream_wake_is_mutual_witnessed_and_rate_limited() {
        let (mut book, _a, mut b) = setup();
        book.devices.get_mut("b").unwrap().tcp = false;
        book.offer_stream("a", "b", true);
        assert!(b.try_recv().is_err());
        book.devices.get_mut("b").unwrap().tcp = true;
        book.offer_stream("a", "b", false);
        book.offer_stream("a", "b", true);
        book.offer_stream("a", "b", true);
        for expected in [false, true] {
            let Event::TcpPeer {
                peer,
                address,
                connect,
            } = b.try_recv().unwrap()
            else {
                panic!("missing offer")
            };
            assert_eq!(peer, "a");
            assert_eq!(address, endpoint(1, 4200));
            assert_eq!(connect, expected);
        }
        assert!(b.try_recv().is_err());
    }
}
