//! One coordinated search per peer, shared by local listeners and adapters.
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
    recent: HashMap<String, RecentFallback>,
    waiters: usize,
}

struct RecentFallback {
    epoch: Epoch,
    group: String,
    until: Instant,
}

fn group(access: &Access) -> &str {
    access.share.bundle.as_ref().map_or(&access.id, |b| &b.id)
}

pub(super) struct Waiting {
    epoch: Epoch,
    listener: CancellationToken,
    ready: Shared<Prepare>,
    pub(super) fallback: Option<Arc<Report>>,
    pub(super) checked: Preflight,
}

pub(super) fn begin(
    node: &Arc<Engine>,
    access: &Access,
    attempt: &Arc<Attempt>,
) -> Result<Option<Waiting>> {
    if node.opts.mode != Mode::Auto
        || !(access.share.protocol.port() || access.share.protocol == Protocol::Ip)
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
        || !st.approved(peer)
        || !(crate::direct::traversal::supported(node, &st)
            || crate::direct::traversal::pending(node, &st).is_some())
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
    if ready.is_none()
        && let Some(last) = st.preparing.recent.get(peer)
        && last.epoch == epoch
        && last.group == group(access)
        && Instant::now() < last.until
        && !direct.cold(peer, st.generation, Mode::Auto)
    {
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
            && listener_matches(&st, a, access)
            && a.source.is_none()
    }) {
        return Ok(None);
    }
    ensure!(
        st.preparing.waiters < MAX_FLOWS / 2
            && st.sessions.len() + st.preparing.waiters < MAX_FLOWS,
        "capacity"
    );
    let listener = if access.share.protocol == Protocol::Ip {
        st.adapters
            .get(&access.id)
            .context("adapter_unavailable")?
            .stop
            .clone()
    } else {
        let listener = st.listeners.get_mut(&access.id).context("forbidden")?;
        listener.latest = Some(attempt.clone());
        listener.stop.clone()
    };
    ensure!(!listener.is_cancelled(), "forbidden");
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
        checked: None,
    }))
}

impl Waiting {
    // A QUIC handle can survive a suspend or NAT rebinding. Verify the
    // exact stream before granting an application open. On timeout all
    // waiting ports join the same search. Authentication failures are final.
    async fn prepare(&mut self, node: &Arc<Engine>, access: &Access) -> Result<(), &'static str> {
        let peer = &access.share.peer;
        if let Some(direct) = node.direct.get()
            && let Some(result) = direct.preflight(node, peer, self.epoch.generation).await
        {
            match result {
                Ok(link) => {
                    self.checked = Some(Box::new(link));
                    return Ok(());
                }
                Err(e) if reason(&e) == "direct_unreachable" => {}
                Err(e) => return Err(reason(&e)),
            }
        }
        self.fallback = (&mut self.ready).await?;
        if let Some(report) = &self.fallback
            && access.share.protocol.port()
            && (access.share.bundle.is_some() || !report.used_second_pool())
        {
            let mut st = node.state();
            if self.current(&st, access) {
                // Keep the existing exponential backoff if UDP cannot even
                // reach the observer. After real checks, share only a short
                // startup burst (e.g. Moonlight control, video and audio).
                // A manual connect and an unrelated app always get a search.
                let now = Instant::now();
                let ttl = if report.used_second_pool() { 5 } else { 30 };
                st.preparing.recent.retain(|_, last| now < last.until);
                st.preparing.recent.insert(
                    peer.clone(),
                    RecentFallback {
                        epoch: self.epoch,
                        group: group(access).to_owned(),
                        until: now + Duration::from_secs(ttl),
                    },
                );
            }
        }
        Ok(())
    }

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
            let listener = self.listener.clone();
            let result = tokio::select! {
                biased;
                _ = node.shutdown.cancelled() => Err("canceled"),
                _ = listener.cancelled() => Err("canceled"),
                _ = attempt.stop.cancelled() => Err("canceled"),
                path = self.prepare(&node, &access) => path,
            };
            node.state().preparing.waiters -= 1;
            // Consume this port once. A connection failure after this
            // point must never recreate the stream or replay its bytes.
            let result = result.and_then(|()| {
                open_checked(&node, &access, port, &attempt, Some(&mut self))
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
