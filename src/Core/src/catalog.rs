//! Authorized discovery travels inside the end-to-end channel. Even the
//! coordinator cannot enumerate targets, app templates or LAN prefixes.
use crate::{
    api,
    engine::{Engine, State},
    flow::{self, Link, Session},
    mesh,
    model::*,
    pump::Port,
};
use anyhow::{Context, Result, ensure};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{collections::BTreeMap, net::SocketAddr, sync::Arc, time::Duration};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    sync::oneshot,
    time::timeout,
};

pub const CATALOG: &str = "00000000000000000000000000000000";
const LIMIT: usize = 64 * 1024;
pub enum Response {
    List(oneshot::Sender<(Vec<Share>, bool)>),
    Notify(Notice),
}

// A short invalidation, never a grant. The nonce is unrelated to the
// mapping IDs, the config tag and the revisions of other recipients.
pub const NOTICE_REVISION: u32 = 2;
pub const NOTICE_LEN: usize = 13;

#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Notice([u8; NOTICE_LEN]);

impl Notice {
    fn new(kind: u8) -> Self {
        let mut data = [0; NOTICE_LEN];
        data[..4].copy_from_slice(b"AWC1");
        data[4] = kind;
        getrandom::fill(&mut data[5..]).expect("operating system random source unavailable");
        Self(data)
    }
    pub fn parse(data: &[u8]) -> Option<Self> {
        (data.len() == NOTICE_LEN && &data[..4] == b"AWC1" && matches!(data[4], 1..=3))
            .then(|| Self(data.try_into().unwrap()))
    }
    pub fn bytes(&self) -> &[u8] {
        &self.0
    }
    pub fn view(&self) -> Value {
        json!({"id":hex::encode(&self.0[5..]),"change":match self.0[4] {
            1 => "added", 2 => "removed", _ => "changed"
        }})
    }
}

// Observe committed configuration only. The existing housekeeping tick
// coalesces e.g. seven Moonlight ports, and also catches timed expirations.
// No list copies, network traffic or new timer while the tag is unchanged.
#[derive(Default)]
pub struct Publisher {
    tag: String,
    expires: u64,
    visible: BTreeMap<String, BTreeMap<String, u32>>,
    pending: BTreeMap<String, (Mode, Notice)>,
}

impl State {
    // Preserve intermediate, already committed catalogs too. A caller can
    // fetch and import a short-lived share between two housekeeping ticks.
    pub fn observe_catalog(&mut self, time: u64) {
        if self.publisher.tag != self.config_tag || self.publisher.expires <= time {
            let mut publisher = std::mem::take(&mut self.publisher);
            publisher.collect(self, time);
            self.publisher = publisher;
        }
    }
}

impl Publisher {
    pub fn update(node: &Arc<Engine>) {
        let mut st = node.state();
        let time = now();
        st.observe_catalog(time);
        st.check_catalogs(node, time);
        if st.publisher.pending.is_empty() {
            return;
        }
        let active = st
            .sessions
            .values()
            .filter(|s| s.is_notice() && s.outgoing)
            .count();
        let slots = 4usize
            .saturating_sub(active)
            .min((MAX_FLOWS / 2).saturating_sub(st.sessions.len()));
        for _ in 0..slots {
            let Some((peer, (mode, notice))) = st.publisher.pending.pop_first() else {
                break;
            };
            drop(st);
            let _ = open(node, peer, mode, Response::Notify(notice));
            st = node.state();
        }
    }

    fn collect(&mut self, st: &mut State, time: u64) {
        self.pending
            .retain(|peer, _| st.profile.trusted.contains_key(peer));
        let initial = self.tag.is_empty();
        self.tag.clone_from(&st.config_tag);
        self.expires = u64::MAX;
        let mut next = BTreeMap::<String, BTreeMap<String, u32>>::new();
        for s in &st.profile.services {
            if !s.enabled || s.bundle.as_ref().is_some_and(|b| b.slot != 0) {
                continue;
            }
            if s.expires != 0 {
                if s.expires <= time {
                    continue;
                }
                self.expires = self.expires.min(s.expires);
            }
            for peer in &s.allow {
                next.entry(peer.clone())
                    .or_default()
                    .insert(s.id.clone(), s.revision);
            }
        }
        let mut old = std::mem::replace(&mut self.visible, next);
        if initial {
            return;
        }
        let mut changes = Vec::new();
        for (peer, current) in &self.visible {
            let previous = old.remove(peer).unwrap_or_default();
            if *current == previous {
                continue;
            }
            // An unrelated offline grant cannot announce a service which
            // could not be returned by an offline directory lookup.
            if !st.approved(peer)
                && st.profile.personal.pair.is_none()
                && !st.profile.services.iter().any(|s| {
                    current.get(&s.id).is_some_and(|rev| {
                        previous.get(&s.id) != Some(rev)
                            && st
                                .offline_until(peer, &s.id, s.revision, s.protocol, false)
                                .is_some()
                    })
                })
                && !previous.keys().any(|id| !current.contains_key(id))
            {
                continue;
            }
            let added = current.keys().any(|id| !previous.contains_key(id));
            let removed = previous.keys().any(|id| !current.contains_key(id));
            changes.push((
                peer.clone(),
                match (added, removed) {
                    (true, false) => 1,
                    (false, true) => 2,
                    _ => 3,
                },
            ));
        }
        changes.extend(old.into_keys().map(|p| (p, 2)));
        // A TCP-only or relayed connection has no reverse QUIC datagrams.
        // One bounded, ordinary authenticated control stream, no retry loop.
        for (peer, kind) in changes {
            self.pending.remove(&peer);
            let notice = Notice::new(kind);
            if let Some(mode) = st.queue_notice(&peer, notice) {
                self.pending.insert(peer, (mode, notice));
            }
        }
    }
}

#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum Preset {
    Ssh,
    Rdp,
    Moonlight,
    Http,
    Https,
    Vnc,
    Smb,
    Minecraft,
}
impl Preset {
    // (protocol, destination, local default). The recipient derives ports
    // from this table, never from an arbitrary remote bind request.
    pub fn ports(self) -> &'static [(Protocol, u16, u16)] {
        use Protocol::{Tcp, Udp};
        match self {
            Self::Ssh => &[(Tcp, 22, 24022)],
            Self::Rdp => &[(Tcp, 3389, 23389), (Udp, 3389, 23389)],
            Self::Moonlight => &[
                (Tcp, 47984, 47984),
                (Tcp, 47989, 47989),
                (Tcp, 48010, 48010),
                (Udp, 47998, 47998),
                (Udp, 47999, 47999),
                (Udp, 48000, 48000),
                (Udp, 48010, 48010),
            ],
            Self::Http => &[(Tcp, 80, 28080)],
            Self::Https => &[(Tcp, 443, 28443)],
            Self::Vnc => &[(Tcp, 5900, 25900)],
            Self::Smb => &[(Tcp, 445, 24445)],
            Self::Minecraft => &[(Tcp, 25565, 25565)],
        }
    }
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Bundle {
    pub id: String,
    pub app: Preset,
    pub slot: u8,
}

pub fn valid(protocol: Protocol, network: Option<&mesh::Network>, bundle: Option<&Bundle>) -> bool {
    match (protocol, network, bundle) {
        (Protocol::Ip, Some(net), None) => net.valid(),
        (p, None, Some(b)) => {
            is_hex(&b.id, 32)
                && b.app
                    .ports()
                    .get(b.slot as usize)
                    .is_some_and(|(q, _, _)| *q == p)
        }
        (p, None, None) => p.port(),
        _ => false,
    }
}
pub fn same(a: &Option<Bundle>, b: &Option<Bundle>) -> bool {
    matches!((a,b),(Some(a),Some(b)) if a.id==b.id && a.app==b.app)
}
fn complete(items: &[Share]) -> bool {
    let Some(first) = items.first() else {
        return false;
    };
    let Some(group) = first.bundle.as_ref() else {
        return items.len() == 1;
    };
    items.len() == group.app.ports().len()
        && items.iter().enumerate().all(|(i, s)| {
            s.peer == first.peer
                && s.instance == first.instance
                && same(&s.bundle, &first.bundle)
                && s.bundle.as_ref().unwrap().slot as usize == i
                && s.revision == first.revision
                && s.name == first.name
                && items[..i].iter().all(|prev| prev.mapping != s.mapping)
        })
}
pub fn code(shares: &[Share]) -> Result<String> {
    ensure!(complete(shares), "invalid_share");
    if shares[0].bundle.is_none() {
        return shares[0].encode();
    }
    Ok(format!(
        "awa2.{}",
        URL_SAFE_NO_PAD.encode(serde_json::to_vec(shares)?)
    ))
}
pub fn decode(p: &Profile, raw: &str) -> Result<Vec<Share>> {
    let mut list = if let Some(blob) = raw.trim().strip_prefix("awa2.") {
        ensure!(raw.len() <= 8192, "invalid_share");
        let bytes = URL_SAFE_NO_PAD.decode(blob).context("invalid_share")?;
        let list: Vec<Share> = serde_json::from_slice(&bytes).context("invalid_share")?;
        ensure!(
            list.first().is_some_and(|s| s.bundle.is_some()),
            "invalid_share"
        );
        list
    } else {
        vec![Share::decode(raw).context("invalid_share")?]
    };
    for share in &mut list {
        share.validate_with(name_ok)?;
        api::validate_import(p, share)?;
    }
    ensure!(complete(&list), "invalid_share");
    Ok(list)
}
pub fn export(p: &Profile, service: &Service) -> Result<String> {
    if service.bundle.is_none() {
        return api::share(p, service)?.encode();
    }
    let mut items = p
        .services
        .iter()
        .filter(|b| same(&b.bundle, &service.bundle))
        .map(|b| api::share(p, b))
        .collect::<Result<Vec<_>>>()?;
    items.sort_by_key(|s| s.bundle.as_ref().unwrap().slot);
    code(&items)
}
pub fn describe(list: &[Share]) -> Result<Value> {
    ensure!(complete(list), "invalid_share");
    let first = &list[0];
    let ports = list
        .iter()
        .map(|s| match &s.bundle {
            Some(b) => b.app.ports()[b.slot as usize].2,
            None => 0,
        })
        .collect::<Vec<_>>();
    Ok(
        json!({"name":first.name,"peer":first.peer,"protocol":first.protocol,"mapping":first.mapping,
        "revision":first.revision,"network":first.network,"preset":first.bundle.as_ref().map(|b|b.app),
        "ports":ports,"code":code(list)?}),
    )
}

fn open(
    node: &Arc<Engine>,
    peer: String,
    mode: Mode,
    response: Response,
) -> Result<(
    String,
    Arc<crate::attempt::Attempt>,
    tokio_util::sync::CancellationToken,
)> {
    let instance = node
        .state()
        .profile
        .network_for(&peer)
        .context("not_ready")?
        .to_string();
    let share = Share {
        version: VERSION,
        instance: instance.clone(),
        peer: peer.clone(),
        mapping: CATALOG.into(),
        revision: match &response {
            Response::List(_) => 1,
            Response::Notify(_) => NOTICE_REVISION,
        },
        name: "Catalog".into(),
        protocol: Protocol::Catalog,
        network: None,
        bundle: None,
    };
    let access = Access {
        id: CATALOG.into(),
        share,
        listen: mesh::marker(),
        source: None,
        mode,
        enabled: true,
    };
    let attempt = Arc::new(crate::attempt::Attempt::new());
    let stop = flow::open_local(node, &access, Port::Catalog(Some(response)), &attempt)?;
    Ok((instance, attempt, stop))
}

pub async fn discover(node: &Arc<Engine>, peer: String, mode: Mode) -> Result<Value> {
    let (tag, ticket) = {
        let st = node.state();
        (st.config_tag.clone(), st.catalog_notice(&peer))
    };
    let (tx, rx) = oneshot::channel();
    let (instance, attempt, stop) = open(node, peer.clone(), mode, Response::List(tx))?;
    // A disconnected caller must not leave a discovery attempt running.
    // On failure the response sender is dropped just before launch records
    // the reason and cancels this session's token.
    let guard = stop.clone().drop_guard();
    let (list, full) = timeout(Duration::from_secs(11), async {
        match rx.await {
            Ok(list) => Ok(list),
            Err(_) => {
                stop.cancelled().await;
                Err(anyhow::anyhow!(attempt.discovery_error()))
            }
        }
    })
    .await
    .context("discovery_failed")??;
    guard.disarm();
    let (items, changes) = {
        let state = node.state();
        ensure!(
            state.approved(&peer) || state.offline_peer(&peer),
            "forbidden"
        );
        let mut items = Vec::new();
        let mut seen = std::collections::BTreeSet::new();
        for s in &list {
            s.validate_with(name_ok)?;
            ensure!(
                s.peer == peer && s.instance == instance && seen.insert(&s.mapping),
                "invalid_share"
            );
        }
        for s in &list {
            if s.bundle.is_none() {
                items.push(describe(std::slice::from_ref(s))?);
                continue;
            }
            if s.bundle.as_ref().unwrap().slot != 0 {
                continue;
            }
            let mut group: Vec<_> = list
                .iter()
                .filter(|o| same(&o.bundle, &s.bundle))
                .cloned()
                .collect();
            group.sort_by_key(|s| s.bundle.as_ref().unwrap().slot);
            if complete(&group) {
                items.push(describe(&group)?);
            }
        }
        let mut changes = None;
        if full && state.config_tag == tag && ticket == state.catalog_notice(&peer) {
            let mut close = Vec::new();
            let imports = &state.profile.accesses;
            for a in imports.iter().filter(|a| a.enabled && a.share.peer == peer) {
                if !seen.contains(&a.share.mapping) {
                    close.push(a.id.clone());
                }
            }
            if !close.is_empty() {
                // Complete bundles are a single local action. Do not apply
                // partial lists from a defective peer to individual ports.
                ensure!(
                    imports
                        .iter()
                        .filter(|a| a.enabled && a.share.peer == peer && a.share.bundle.is_some())
                        .all(|a| !close.contains(&a.id)
                            || !imports.iter().any(|b| b.share.peer == peer
                                && same(&a.share.bundle, &b.share.bundle)
                                && seen.contains(&b.share.mapping))),
                    "invalid_share"
                );
            }
            let repair = imports.iter().any(|a| {
                a.share.peer == peer
                    && a.share.protocol.port()
                    && a.source.is_none()
                    && seen.contains(&a.share.mapping)
                    && (state.profile.personal.withdrawn.contains(&a.id)
                        || a.enabled && !listening(&state, a))
            });
            if !close.is_empty() || repair {
                changes = Some(close);
            }
        }
        (items, changes)
    };
    if let Some(close) = changes {
        // Complete the commit even when the requester goes away. A caller
        // that stays should see the repaired listeners before opening an app.
        let writer = node.clone();
        let result =
            tokio::spawn(async move { reconcile(&writer, &peer, tag, ticket, close, list).await })
                .await?;
        if result.is_err() {
            node.state().event("save_failed", None);
        }
        result?;
    }
    Ok(json!({"items":items}))
}

fn listening(st: &State, a: &Access) -> bool {
    st.listeners
        .get(&a.id)
        .is_some_and(|l| l.fault.is_none() && !l.stop.is_cancelled())
}

// Only a fresh, authenticated, complete inventory may change listeners.
// Restore exact previously accepted loopback grants, never a new share, a
// changed authorization, a LAN forward, a virtual network or a manual stop.
async fn reconcile(
    node: &Arc<Engine>,
    peer: &str,
    tag: String,
    ticket: Option<Notice>,
    close: Vec<String>,
    list: Vec<Share>,
) -> Result<()> {
    let _operation = node.operations.lock().await;
    let mut profile = {
        let st = node.state();
        if node.reopen.get().is_some()
            || st.config_tag != tag
            || st.catalog_notice(peer) != ticket
            || !(st.approved(peer) || st.profile.personal.pair.is_some() && st.offline_peer(peer))
        {
            return Ok(());
        }
        st.profile.clone()
    };
    for a in &mut profile.accesses {
        if a.share.peer == peer && close.contains(&a.id) {
            a.enabled = false;
            profile.personal.withdrawn.insert(a.id.clone());
        }
    }
    let mut prepared = Vec::new();
    let mut restored = Vec::new();
    let mut candidates: Vec<_> = profile
        .accesses
        .iter()
        .filter(|a| {
            a.share.peer == peer
                && a.share.protocol.port()
                && a.source.is_none()
                && a.listen.ip().is_loopback()
        })
        .cloned()
        .collect();
    while let Some(first) = candidates.pop() {
        let (mut batch, rest): (Vec<_>, _) = candidates
            .into_iter()
            .partition(|a| api::same_access(&first, a));
        candidates = rest;
        batch.push(first);
        let mut offered = Vec::with_capacity(batch.len());
        for a in &batch {
            if !a.enabled && !profile.personal.withdrawn.contains(&a.id) {
                break;
            }
            let Some(s) = list.iter().find(|s| {
                s.mapping == a.share.mapping
                    && s.instance == a.share.instance
                    && s.revision == a.share.revision
                    && s.protocol == a.share.protocol
                    && s.bundle == a.share.bundle
                    && s.name == a.share.name
                    && s.network.is_none()
            }) else {
                break;
            };
            offered.push(s.clone());
        }
        if offered.len() != batch.len() {
            continue;
        }
        offered.sort_by_key(|s| s.bundle.as_ref().map(|b| b.slot));
        if !complete(&offered) {
            continue;
        }
        let mut held = Vec::new();
        let mut failed = false;
        for mut a in batch {
            if a.enabled && listening(&node.state(), &a) {
                continue;
            }
            a.enabled = true;
            match api::reserve(node, &a).await {
                Ok(socket) => held.push((socket, a)),
                Err(e) => {
                    node.state().event(crate::engine::reason(&e), Some(&a.id));
                    failed = true;
                    break;
                }
            }
        }
        if failed {
            continue;
        }
        for (_, a) in &held {
            if profile.personal.withdrawn.remove(&a.id) {
                if let Some(saved) = profile.accesses.iter_mut().find(|x| x.id == a.id) {
                    saved.enabled = true;
                }
                restored.push(a.id.clone());
            }
        }
        prepared.extend(held);
    }
    {
        let st = node.state();
        if node.reopen.get().is_some()
            || st.config_tag != tag
            || st.catalog_notice(peer) != ticket
            || !(st.approved(peer) || st.profile.personal.pair.is_some() && st.offline_peer(peer))
        {
            return Ok(());
        }
    }
    if !close.is_empty() || !restored.is_empty() {
        let writer = node.clone();
        let updated = tokio::task::spawn_blocking(move || {
            writer.store.save(&profile)?;
            Ok::<_, anyhow::Error>(profile)
        })
        .await??;
        let mut st = node.state();
        st.profile = updated;
        st.config_tag = id(16);
        st.personal_status.dirty = true;
        st.prune_offline();
        st.commit_offline(&node.store);
        for key in &close {
            st.cancel_route(key);
            mesh::detach(&mut st, key);
            if let Some(listener) = st.listeners.remove(key) {
                listener.stop.cancel();
            }
        }
        if let Some(id) = close.first() {
            st.event("share_withdrawn", Some(id));
        }
    }
    for (socket, access) in prepared {
        socket.start(node, access);
    }
    Ok(())
}
pub async fn transfer(
    node: &Engine,
    session: &Session,
    response: Option<Response>,
    mut link: Link,
) -> Result<()> {
    timeout(Duration::from_secs(5), async {
        if !session.is_notice() && link.negotiated().groups() {
            let local = {
                let st = node.state();
                ensure!(session.usable_path(&st) && session.valid(), "forbidden");
                st.nat.local(&st, node.opts.mode)
            };
            link.wire.write_u8(local).await?;
            link.wire.flush().await?;
            let peer = link.wire.read_u8().await?;
            let mut st = node.state();
            ensure!(session.usable_path(&st) && session.valid(), "forbidden");
            st.nat.received(&session.peer, peer);
        }
        if session.is_notice() {
            if let Some(Response::Notify(update)) = response {
                link.wire.write_all(update.bytes()).await?;
                link.wire.flush().await?;
                ensure!(link.wire.read_u8().await? == 0, "peer_protocol");
            } else {
                ensure!(response.is_none(), "peer_protocol");
                let mut packet = [0; NOTICE_LEN];
                link.wire.read_exact(&mut packet).await?;
                let notice = Notice::parse(&packet).context("peer_protocol")?;
                {
                    let mut st = node.state();
                    ensure!(session.valid() && session.usable_path(&st), "forbidden");
                    st.receive_notice(&session.peer, notice);
                }
                link.wire.write_u8(0).await?;
                link.wire.flush().await?;
            }
        } else if let Some(Response::List(response)) = response {
            let size = link.wire.read_u32().await? as usize;
            ensure!((2..=LIMIT).contains(&size), "peer_protocol");
            let mut bytes = vec![0u8; size];
            link.wire.read_exact(&mut bytes).await?;
            let entries: Vec<Share> = serde_json::from_slice(&bytes)?;
            ensure!(session.valid() && entries.len() <= MAX_ROUTES, "forbidden");
            link.wire.write_u8(0).await?;
            link.wire.flush().await?;
            // A center outage restricts the listing to cached grants. Its
            // omissions are never evidence that access was withdrawn.
            let full = !session.is_offline() || node.state().profile.personal.pair.is_some();
            let _ = response.send((entries, full));
        } else {
            ensure!(response.is_none(), "peer_protocol");
            let protocol = link.negotiated();
            let networks = protocol.extended();
            let entries = {
                let st = node.state();
                ensure!(session.usable_path(&st), "forbidden");
                st.profile
                    .services
                    .iter()
                    .filter(|b| {
                        b.allow.contains(&session.peer)
                            && (protocol.groups()
                                || b.network.as_ref().is_none_or(|n| n.members.is_none()))
                            && (networks || b.network.as_ref().is_none_or(|net| !net.extended()))
                            && (!session.is_offline()
                                || st
                                    .offline_until(
                                        &session.peer,
                                        &b.id,
                                        b.revision,
                                        b.protocol,
                                        false,
                                    )
                                    .is_some())
                    })
                    .filter_map(|b| api::share(&st.profile, b).ok())
                    .collect::<Vec<_>>()
            };
            let body = serde_json::to_vec(&entries)?;
            ensure!(session.valid() && body.len() <= LIMIT, "forbidden");
            link.wire.write_u32(body.len() as u32).await?;
            link.wire.write_all(&body).await?;
            link.wire.flush().await?;
            ensure!(link.wire.read_u8().await? == 0, "peer_protocol");
        }
        let _ = link.wire.shutdown().await;
        Ok::<(), anyhow::Error>(())
    })
    .await?
}

pub fn destination(host: std::net::IpAddr, port: u16) -> SocketAddr {
    SocketAddr::new(host, port)
}
