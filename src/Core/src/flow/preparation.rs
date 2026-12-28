//! One cold-path attempt per peer, shared by local TCP and UDP listeners.
//! No listener data is read or sent until its own fresh grant is accepted.
use super::*;
use crate::direct::traversal::Report;
use futures_util::future::{BoxFuture, FutureExt, Shared, WeakShared};

type Prepare = BoxFuture<'static, Result<Option<Arc<Report>>, &'static str>>;

#[derive(Clone, Copy, PartialEq, Eq)]
struct Epoch {
    generation: u64,
    network: usize,
    retries: u8,
}

impl Epoch {
    fn new(st: &State) -> Self {
        Self {
            generation: st.generation,
            network: crate::connectivity::generation(),
            retries: st.profile.personal.retry_limit(),
        }
    }
}

#[derive(Default)]
pub(crate) struct Preparations {
    peers: HashMap<String, (Epoch, WeakShared<Prepare>)>,
    waiters: usize,
}

pub(super) struct Waiting {
    epoch: Epoch,
    listener: CancellationToken,
    ready: Shared<Prepare>,
    pub(super) fallback: Option<Arc<Report>>,
}

pub(super) fn begin(
    node: &Arc<Engine>,
    access: &Access,
    attempt: &Arc<Attempt>,
) -> Result<Option<Waiting>> {
    if node.opts.mode != Mode::Auto
        || !access.share.protocol.port()
        || !access.listen.ip().is_loopback()
        || access.source.is_some()
    {
        return Ok(None);
    }
    let Some(direct) = node.direct.get() else {
        return Ok(None);
    };
    let peer = &access.share.peer;
    let mut st = node.state();
    if st.profile.personal.transport != Outbound::Auto
        || !st.relay
        || !st.approved(peer)
        || !crate::direct::traversal::supported(node, &st)
    {
        return Ok(None);
    }
    let epoch = Epoch::new(&st);
    let ready = st
        .preparing
        .peers
        .get(peer)
        .filter(|(e, _)| *e == epoch)
        .and_then(|(_, weak)| weak.upgrade());
    if ready.is_none() && !direct.cold(peer, st.generation, Mode::Auto) {
        return Ok(None);
    }
    // A saved listener can outlive its descriptor. Check the current
    // policy before preparing and once more before issuing the data open.
    if !st.profile.accesses.iter().any(|a| {
        a.id == access.id
            && a.enabled
            && a.mode == Mode::Auto
            && a.share.peer == *peer
            && a.share.mapping == access.share.mapping
            && a.listen == access.listen
            && a.source.is_none()
    }) {
        return Ok(None);
    }
    ensure!(
        st.preparing.waiters < MAX_FLOWS / 2
            && st.sessions.len() + st.preparing.waiters < MAX_FLOWS,
        "capacity"
    );
    let listener = st.listeners.get_mut(&access.id).context("forbidden")?;
    ensure!(!listener.stop.is_cancelled(), "forbidden");
    listener.latest = Some(attempt.clone());
    let listener = listener.stop.clone();
    let ready = ready.unwrap_or_else(|| {
        let agent = node.clone();
        let key = peer.clone();
        let shared = async move {
            crate::catalog::prepare_app(
                &agent,
                &key,
                epoch.retries,
                epoch.generation,
                epoch.network,
            )
            .await
        }
        .boxed()
        .shared();
        // A weak entry cannot keep a canceled request, port or agent alive.
        st.preparing
            .peers
            .retain(|_, (_, weak)| weak.upgrade().is_some());
        st.preparing.peers.insert(
            peer.clone(),
            (epoch, shared.downgrade().expect("unpolled future")),
        );
        shared
    });
    st.preparing.waiters += 1;
    Ok(Some(Waiting {
        epoch,
        listener,
        ready,
        fallback: None,
    }))
}

impl Waiting {
    pub(super) fn current(&self, st: &State, access: &Access) -> bool {
        !self.listener.is_cancelled()
            && self.epoch == Epoch::new(st)
            && st.approved(&access.share.peer)
            && st.profile.personal.transport == Outbound::Auto
            && st
                .profile
                .accesses
                .iter()
                .any(|a| a.id == access.id && a.mode == Mode::Auto)
    }

    pub(super) fn launch(
        mut self,
        node: Arc<Engine>,
        access: Access,
        port: Port,
        attempt: Arc<Attempt>,
    ) -> CancellationToken {
        let stop = attempt.stop.clone();
        tokio::spawn(async move {
            let result = tokio::select! {
                biased;
                _ = node.shutdown.cancelled() => Err("canceled"),
                _ = self.listener.cancelled() => Err("canceled"),
                _ = attempt.stop.cancelled() => Err("canceled"),
                path = &mut self.ready => path,
            };
            node.state().preparing.waiters -= 1;
            // Consume this port once. A connection failure after this
            // point must never recreate the stream or replay its bytes.
            let result = result.and_then(|trace| {
                self.fallback = trace;
                open_checked(&node, &access, port, &attempt, Some(&self))
                    .map(|_| ())
                    .map_err(|err| reason(&err))
            });
            if let Err(error) = result {
                attempt.finish(Some(error));
                attempt.stop.cancel();
                if error != "canceled" {
                    node.totals.failed.fetch_add(1, Relaxed);
                    node.state().event(error, Some(&access.id));
                }
            }
        });
        stop
    }
}
