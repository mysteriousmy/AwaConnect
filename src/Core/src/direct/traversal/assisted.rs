//! Rendezvous for independent paired devices. A pending reverse request
//! correlates the two halves. A helper cannot create a local Session.
use super::*;
use std::sync::Weak;

type Frame = [u8; 50];
struct Pending {
    peer: String,
    sid: String,
    inbox: Weak<Rounds>,
}
pub(crate) struct Line {
    ready: mpsc::Sender<Frame>,
    expanded: bool,
    server: SocketAddr,
    network: usize,
    pending: Mutex<Option<Pending>>,
}
struct Receiving(Option<Arc<Report>>);
impl Drop for Receiving {
    fn drop(&mut self) {
        if let Some(trace) = &self.0 {
            trace.finish();
        }
    }
}
struct Attempt {
    node: Arc<Engine>,
    expanded: bool,
    peer: String,
    sid: String,
    outgoing: bool,
    network: usize,
    server: SocketAddr,
    ready: mpsc::Sender<Frame>,
}
impl Line {
    pub(crate) fn new(
        server: SocketAddr,
        network: usize,
        expanded: bool,
    ) -> (Self, mpsc::Receiver<Frame>) {
        let (ready, rx) = mpsc::channel(2);
        (
            Self {
                ready,
                expanded,
                server,
                network,
                pending: Mutex::default(),
            },
            rx,
        )
    }
    pub(crate) fn receive(&self, message: Signal) {
        if matches!(message.op.as_str(), "checkRound" | "checkPeers")
            && message.traversal != Some(EXPANDED)
            && (self.expanded
                || (message.ports.len() < WIDE && message.traversal != Some(HELPER_EXPANDED)))
            && let Some(active) = self.pending.lock().unwrap().as_ref()
            && message.sid == active.sid
            && message.peer == active.peer
            && let Some(inbox) = active.inbox.upgrade()
        {
            inbox.receive(message);
        }
    }
    pub(crate) fn start(&self, node: Arc<Engine>, peer: String, sid: String, outgoing: bool) {
        let mut slot = self.pending.lock().unwrap();
        if slot.as_ref().is_some_and(|p| p.inbox.strong_count() != 0) {
            return;
        }
        let inbox = Arc::new(Rounds::new());
        *slot = Some(Pending {
            peer: peer.clone(),
            sid: sid.clone(),
            inbox: Arc::downgrade(&inbox),
        });
        let attempt = Attempt {
            node,
            expanded: self.expanded,
            peer,
            sid,
            outgoing,
            network: self.network,
            server: self.server,
            ready: self.ready.clone(),
        };
        tokio::spawn(async move {
            let result = tokio::select! {
                _=attempt.node.shutdown.cancelled()=>return,
                _=attempt.ready.closed()=>return,
                result=attempt.run(&inbox)=>result,
            };
            drop(inbox);
            if let Some((conn, trace)) = result {
                super::super::serve_return(attempt.node, conn, attempt.peer, Some(trace)).await;
            }
        });
    }
}

impl Attempt {
    fn pending(&self, st: &crate::engine::State) -> Option<Arc<Session>> {
        st.sessions
            .get(&self.sid)
            .filter(|s| {
                s.outgoing
                    && s.peer == self.peer
                    && s.awaiting_direct()
                    && s.is_offline()
                    && !s.is_notice()
                    && s.usable_path(st)
            })
            .cloned()
    }
    fn allowed(&self, st: &crate::engine::State, remote: SocketAddr) -> bool {
        self.network == connectivity::generation()
            && !self.node.shutdown.is_cancelled()
            && !self.ready.is_closed()
            && st.helper.checks
            && st
                .profile
                .personal
                .helper
                .as_ref()
                .is_some_and(|h| h.card.address == self.server)
            && st.profile.personal.transport.quic()
            && st.offline_peer(&self.peer)
            && st.profile.personal.paired(&self.peer).is_some()
            && st
                .helper
                .hint(&self.peer)
                .is_some_and(|h| h.udp.contains(&remote))
            && if self.outgoing {
                self.pending(st).is_some()
            } else {
                !st.recent_quic(&self.peer)
            }
    }
    async fn run(&self, inbox: &Rounds) -> Option<(Connection, Arc<Report>)> {
        let direct = self.node.direct.get()?;
        let main = direct.get(IpAddr::from([0; 4]))?;
        sleep(HEAD_START).await;
        let (remote, primary, trace) = {
            let mut st = self.node.state();
            let remote = *st.helper.hint(&self.peer)?.udp.first()?;
            let primary = st.helper.endpoint()?;
            if !self.allowed(&st, remote)
                || !crate::stun::refresh::public(remote)
                || !crate::stun::refresh::public(primary)
                || direct.outbound(remote, [st.local, st.alternate]).is_none()
            {
                return None;
            }
            let trace = if self.outgoing {
                self.pending(&st)?.traversal.lock().unwrap().clone()?
            } else {
                let t = Report::start(&self.peer, false, st.generation, Default::default());
                st.last_traversal = Some(t.clone());
                t
            };
            (remote, primary, trace)
        };
        let _receiving = Receiving((!self.outgoing).then(|| trace.clone()));
        let _slot = direct.pools.try_acquire().ok()?;
        let mut rx = inbox.rx.lock().unwrap().take()?;
        let mut used = Direct::reserved(&self.node);
        let mut frame = [0; 50];
        frame[1] = u8::from(self.outgoing)
            | (u8::from(cfg!(target_pointer_width = "64")) << 1)
            | (u8::from(primary.port() == main.port) << 2);
        hex::decode_to_slice(&self.peer, &mut frame[2..34]).ok()?;
        hex::decode_to_slice(&self.sid, &mut frame[34..]).ok()?;
        let live = || self.allowed(&self.node.state(), remote);
        let checks = CheckRun {
            node: &self.node,
            main,
            trace: &trace,
            valid: &live,
            server: self.server,
            single_observer: (primary.port() != main.port).then_some(Role::Mutual),
        };
        for round in 1..=2u8 {
            if !live() {
                return None;
            }
            frame[0] = round + 2;
            let follow_up = self.expanded
                && primary.port() != main.port
                && direct.returns.follow_up(&checks, remote)
                && expanded_supported();
            frame[1] = (frame[1] & 7) | (u8::from(follow_up) << 3);
            self.ready.try_send(frame).ok()?;
            let next = async {
                while let Some(msg) = rx.recv().await {
                    if msg.op == "checkRound" && msg.round == Some(round) {
                        return Some(msg);
                    }
                }
                None
            };
            let grant = tokio::time::timeout(Duration::from_millis(1000), next)
                .await
                .ok()??;
            if grant.candidates.as_slice() != [remote] || !live() {
                return None;
            }
            if grant.traversal == Some(HELPER_EXPANDED)
                && (!follow_up
                    || !direct.returns.follow_up(&checks, remote)
                    || !direct.returns.allow_expanded(Instant::now()))
            {
                return None;
            }
            let Some(conn) = checks
                .execute(round as usize, grant, &mut used, &mut rx)
                .await
            else {
                continue;
            };
            if !live() {
                return None;
            }
            if self.outgoing {
                self.pending(&self.node.state())?
                    .offer_reverse(conn.clone());
            } else if conn.side() == quinn::Side::Client
                && !super::super::send_reverse(&conn, &self.sid).await
            {
                return None;
            }
            return Some((conn, trace));
        }
        None
    }
}
