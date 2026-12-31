//! Authorized discovery travels inside the end-to-end channel. Even the
//! coordinator cannot enumerate targets, app templates or LAN prefixes.
use crate::{
    api,
    direct::traversal::Report,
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
const LEGACY_LIMIT: usize = 64 * 1024;
// A complete directory may contain 64 grants of up to 64 prefixes each.
// Negotiate this larger bound only for peers that understand routed grants.
const ROUTED_LIMIT: usize = 192 * 1024;
pub struct Directory {
    list: Vec<Share>,
    full: bool,
    path: &'static str,
    carrier: &'static str,
}
pub enum Response {
    List(oneshot::Sender<Directory>, Search),
    Notify(Notice),
}

enum Fetched {
    Directory(String, Directory),
    // Attach the result of the real data grant to this exact probe, even
    // when several listeners and peers are active at once.
    Fallback(Option<Arc<Report>>),
}

#[derive(Clone, Copy, Default, PartialEq, Eq)]
pub struct Search {
    pub index: u8,
    pub limit: u8,
    pub preparing_app: bool,
    // An explicit connect still needs its first attempt when the number
    // of *additional* tries is zero. Background refreshes stay passive.
    pub foreground: bool,
}
impl Search {
    fn advance(&mut self, error: &str) -> bool {
        if error != "retry_traversal" || self.index >= self.limit {
            return false;
        }
        self.index += 1;
        true
    }

    // A fresh set takes 3.6 s plus the pause and control round trips.
    // Leave a separate final allowance for authorization and fallback.
    fn budget(self) -> Duration {
        Duration::from_secs((11 + 5 * u64::from(self.limit)).min(28))
    }
}

#[cfg(test)]
#[test]
fn retries_only_advance_on_a_complete_pre_connection_miss() {
    use crate::offline::Settings;
    let saved: Settings = serde_json::from_str("{}").unwrap();
    assert_eq!(saved.retry_limit(), 2);
    assert!(
        serde_json::to_value(&saved)
            .unwrap()
            .get("traversalRetries")
            .is_none()
    );
    for limit in 0..=Settings::MAX_RETRIES {
        let mut search = Search {
            limit,
            ..Default::default()
        };
        for error in [
            "forbidden",
            "expired",
            "app_fallback",
            "peer_tls",
            "path_timeout",
            "discovery_failed",
        ] {
            assert!(!search.advance(error));
        }
        assert_eq!(search.index, 0);
        for index in 1..=limit {
            assert!(search.advance("retry_traversal"));
            assert_eq!(search.index, index);
        }
        assert!(!search.advance("retry_traversal"));
        assert!(search.budget() < Duration::from_secs(30));
    }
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
            if kind == 1 && st.offline_peer(&peer) {
                st.file_checks.shared_with(&peer);
            }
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
        "ports":ports,"preferredPort":first.preferred_port,"code":code(list)?}),
    )
}

// The caller supplies an existing access ID, never a host, URL or port.
// Go through the normal listener so permissions, pins, transport policy
// and the per-route inspection record are identical to a Moonlight request.
pub async fn check_moonlight(node: &Engine, id: &str) -> Result<Value> {
    let (address, stop) = {
        let st = node.state();
        let entries = &st.profile.accesses;
        let entry = entries
            .iter()
            .find(|a| a.id == id)
            .context("unknown_route")?;
        let bundle = entry.share.bundle.as_ref().context("moonlight_listener")?;
        ensure!(
            bundle.app == Preset::Moonlight
                && entry.source.is_none()
                && entry.enabled
                && entry.listen.ip().is_loopback(),
            "moonlight_listener"
        );
        let route = entries
            .iter()
            .find(|a| {
                a.source.is_none()
                    && a.enabled
                    && a.share.peer == entry.share.peer
                    && a.listen.ip() == entry.listen.ip()
                    && a.listen.port() == 47989
                    && a.share.protocol == Protocol::Tcp
                    && a.share.bundle.as_ref().is_some_and(|b| {
                        b.id == bundle.id && b.app == Preset::Moonlight && b.slot == 1
                    })
            })
            .context("moonlight_listener")?;
        let listener = st
            .listeners
            .get(&route.id)
            .filter(|l| l.addr == route.listen && l.fault.is_none())
            .context("moonlight_listener")?;
        (listener.addr, listener.stop.clone())
    };
    let start = std::time::Instant::now();
    let check = async {
        let mut socket = tokio::net::TcpStream::connect(address)
            .await
            .context("moonlight_listener")?;
        socket
            .write_all(
                b"GET /serverinfo HTTP/1.1\r\nHost: 127.0.0.1:47989\r\nConnection: close\r\n\r\n",
            )
            .await
            .context("moonlight_unreachable")?;
        // No redirects, credentials or response bodies in the control API.
        let mut status = [0; 13];
        socket
            .read_exact(&mut status)
            .await
            .context("moonlight_unreachable")?;
        ensure!(
            matches!(&status[..9], b"HTTP/1.1 " | b"HTTP/1.0 ") && &status[9..] == b"200 ",
            "moonlight_response"
        );
        let elapsed = start.elapsed().as_millis() as u64;
        // Discard the small server-info document without holding a peer that
        // keeps sending or ignores Connection: close.
        let _ = timeout(
            Duration::from_millis(250),
            tokio::io::copy(&mut socket.take(32 * 1024), &mut tokio::io::sink()),
        )
        .await;
        Ok(json!({"http":200, "elapsedMs":elapsed}))
    };
    tokio::select! {
        biased;
        _ = stop.cancelled() => anyhow::bail!("moonlight_listener"),
        result = timeout(Duration::from_secs(29), check) => result.context("moonlight_unreachable")?,
    }
}

fn open(
    node: &Arc<Engine>,
    peer: String,
    mode: Mode,
    response: Response,
) -> Result<(String, Arc<Session>)> {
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
            Response::List(..) => 1,
            Response::Notify(_) => NOTICE_REVISION,
        },
        name: "Catalog".into(),
        protocol: Protocol::Catalog,
        network: None,
        bundle: None,
        preferred_port: None,
    };
    let access = Access {
        id: CATALOG.into(),
        aliases: Default::default(),
        alias: None,
        share,
        listen: mesh::marker(),
        source: None,
        mode,
        enabled: true,
    };
    let attempt = Arc::new(crate::attempt::Attempt::new());
    let session = flow::open_local(node, &access, Port::Catalog(Some(response)), &attempt)?;
    Ok((instance, session))
}

// The automatic app preparation uses the same authenticated coordination
// channel but never reconciles or edits listeners. Each application socket
// still opens a separate, currently authorized stream on the winning path.
async fn fetch(
    node: &Arc<Engine>,
    peer: &str,
    mode: Mode,
    mut search: Search,
    generation: u64,
    network: usize,
) -> Result<Fetched> {
    timeout(search.budget(), async {
        if search.foreground {
            loop {
                let observation = node.address_arrived.notified();
                let remaining = {
                    let st = node.state();
                    if !st.approved(peer) || st.generation != generation || st.recent_quic(peer) {
                        break;
                    }
                    crate::direct::traversal::pending(node, &st)
                };
                let Some(remaining) = remaining else { break };
                if timeout(remaining, observation).await.is_err() {
                    break;
                }
            }
        }
        loop {
            if search.index > 0 || search.preparing_app {
                let st = node.state();
                ensure!(
                    generation == st.generation
                        && network == crate::connectivity::generation()
                        && st.approved(peer)
                        && st.profile.personal.transport == crate::offline::Outbound::Auto
                        && st.profile.personal.retry_limit() == search.limit
                        && !node.shutdown.is_cancelled(),
                    "peer_unreachable"
                );
            }
            let (tx, rx) = oneshot::channel();
            let (instance, session) =
                open(node, peer.to_owned(), mode, Response::List(tx, search))?;
            let guard = session.stop.clone().drop_guard();
            if let Ok(directory) = rx.await {
                guard.disarm();
                return Ok::<_, anyhow::Error>(Fetched::Directory(instance, directory));
            }
            session.stop.cancelled().await;
            let error = session
                .attempt
                .as_ref()
                .context("discovery_failed")?
                .discovery_error();
            if search.preparing_app && error == "app_fallback" {
                return Ok(Fetched::Fallback(session.traversal.lock().unwrap().clone()));
            }
            if !search.advance(error) {
                return Err(anyhow::anyhow!(error));
            }
            let delay = Report::retry_delay(session.traversal.lock().unwrap().as_deref());
            tokio::time::sleep(delay).await;
        }
    })
    .await
    .context("discovery_failed")?
}

pub(crate) async fn prepare_app(
    node: &Arc<Engine>,
    peer: &str,
    limit: u8,
    generation: u64,
    network: usize,
) -> Result<Option<Arc<Report>>, &'static str> {
    let search = Search {
        index: 0,
        limit,
        preparing_app: true,
        foreground: true,
    };
    match fetch(node, peer, Mode::Auto, search, generation, network).await {
        Ok(Fetched::Directory(..)) => Ok(None),
        Ok(Fetched::Fallback(trace)) => Ok(trace),
        Err(e) => Err(crate::engine::reason(&e)),
    }
}

pub async fn discover(node: &Arc<Engine>, peer: String, mode: Mode, retry: bool) -> Result<Value> {
    let (tag, ticket, generation, search) = {
        let st = node.state();
        let foreground = retry
            && mode == Mode::Auto
            && st.profile.personal.transport == crate::offline::Outbound::Auto;
        (
            st.config_tag.clone(),
            st.catalog_notice(&peer),
            st.generation,
            Search {
                foreground,
                limit: if foreground {
                    st.profile.personal.retry_limit()
                } else {
                    0
                },
                ..Default::default()
            },
        )
    };
    let network = crate::connectivity::generation();
    let Fetched::Directory(
        instance,
        Directory {
            list,
            full,
            path,
            carrier,
        },
    ) = fetch(node, &peer, mode, search, generation, network).await?
    else {
        anyhow::bail!("discovery_failed")
    };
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
                if !seen.contains(&a.share.mapping)
                    || a.share.network.is_some()
                        && list.iter().any(|s| {
                            s.mapping == a.share.mapping
                                && (s.revision != a.share.revision || s.network != a.share.network)
                        })
                {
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
    if path == "relay" {
        node.state()
            .relay_verified(&peer, carrier, generation, network);
    }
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
    Ok(json!({"items":items, "path":path, "carrier":carrier}))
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
    candidates.sort_by_key(|a| a.listen.port() != 0);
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
    // The list reader and the notice recipient write the last application
    // byte. A relay can reset its tunnel when the local stream is dropped,
    // even though the outer HTTP/2 driver has only queued that byte.
    let network = crate::connectivity::generation();
    let drain_ack = !link.direct
        && matches!(
            (&response, session.is_notice()),
            (Some(Response::List(..)), false) | (None, true)
        );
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
        } else if let Some(Response::List(response, _)) = response {
            let size = link.wire.read_u32().await? as usize;
            let limit = if link.negotiated().routed() {
                ROUTED_LIMIT
            } else {
                LEGACY_LIMIT
            };
            ensure!((2..=limit).contains(&size), "peer_protocol");
            let mut bytes = vec![0u8; size];
            link.wire.read_exact(&mut bytes).await?;
            let entries: Vec<Share> = serde_json::from_slice(&bytes)?;
            ensure!(session.valid() && entries.len() <= MAX_ROUTES, "forbidden");
            link.wire.write_u8(0).await?;
            link.wire.flush().await?;
            // A center outage restricts the listing to cached grants. Its
            // omissions are never evidence that access was withdrawn.
            let full = !session.is_offline() || node.state().profile.personal.pair.is_some();
            let _ = response.send(Directory {
                list: entries,
                full,
                path: if link.direct { "direct" } else { "relay" },
                carrier: link.carrier,
            });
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
                            && (protocol.routed()
                                || b.network.as_ref().is_none_or(|n| n.routing.empty()))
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
                    .filter_map(|b| {
                        let mut s = api::share(&st.profile, b).ok()?;
                        // A legacy peer rejects the entire directory on an
                        // unknown field. Keep the service, omit only the hint.
                        if !protocol.port_hints() {
                            s.preferred_port = None;
                        }
                        Some(s)
                    })
                    .collect::<Vec<_>>()
            };
            let body = serde_json::to_vec(&entries)?;
            let limit = if protocol.routed() {
                ROUTED_LIMIT
            } else {
                LEGACY_LIMIT
            };
            ensure!(session.valid() && body.len() <= limit, "forbidden");
            link.wire.write_u32(body.len() as u32).await?;
            link.wire.write_all(&body).await?;
            link.wire.flush().await?;
            ensure!(link.wire.read_u8().await? == 0, "peer_protocol");
            if !link.direct && session.valid() {
                node.state().relay_verified(
                    &session.peer,
                    link.carrier,
                    session.generation,
                    network,
                );
            }
        }
        let _ = link.wire.shutdown().await;
        Ok::<(), anyhow::Error>(())
    })
    .await??;
    if drain_ack {
        // The other endpoint closes its inner TLS stream only after reading
        // the ACK. Keep the relay alive until then, without delaying delivery
        // of the list or making a slow/legacy peer hold resources indefinitely.
        let _ = timeout(Duration::from_secs(2), link.wire.read_u8()).await;
    }
    Ok(())
}

pub fn destination(host: std::net::IpAddr, port: u16) -> SocketAddr {
    SocketAddr::new(host, port)
}
