//! Personal account enrollment and controller receipts. A password can only
//! request approval of a new device key. Only independently confirmed keys
//! in the personal roster are pinned here. Legacy trust remains manual.
use crate::{
    api::{self, Action},
    catalog::Preset,
    engine::{Engine, State},
    http, identity,
    model::*,
    store::Store,
};
use anyhow::{Context, Result, bail, ensure};
use base64::{
    Engine as _,
    engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
};
use bytes::Bytes;
use http_body_util::Full;
use hyper::{Request, StatusCode};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::BTreeSet,
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::time::timeout;
use zeroize::Zeroizing;

#[derive(Clone, Serialize, Deserialize, Default)]
#[serde(default, deny_unknown_fields)]
pub struct Account {
    pub login: String,
    pub code: String,
    pub expires: u64,
    pub members: BTreeSet<String>,
    pub blocked: BTreeSet<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct CenterCard {
    title: String,
    endpoint: String,
    root: String,
    instance: String,
}
#[derive(Deserialize)]
struct Receipt {
    membership: Issued,
    code: String,
    expires: u64,
}
#[derive(Deserialize)]
struct Issued {
    id: String,
    issuer: String,
    certificate: String,
    expires: u64,
}
#[derive(Serialize, Deserialize, Clone)]
pub struct RequestInfo {
    id: String,
    name: String,
    expires: u64,
}
#[derive(Deserialize)]
struct Stop {
    reference: String,
    device: String,
    mapping: String,
}
#[derive(Deserialize)]
struct Directory {
    members: BTreeSet<String>,
    manager: bool,
    requests: Vec<RequestInfo>,
    stops: Vec<Stop>,
}
#[derive(Default)]
pub struct Status {
    pub manager: bool,
    requests: Vec<RequestInfo>,
    synced: u64,
    pub dirty: bool,
    failure: Option<&'static str>,
}

impl State {
    pub fn login_card(&self) -> Result<Value> {
        ensure!(self.online(), "not_ready");
        let member = self.profile.center.as_ref().context("not_ready")?;
        let account = self
            .profile
            .personal
            .account
            .as_ref()
            .context("not_ready")?;
        // Do not copy the device certificate, private material, or approval code.
        let card = CenterCard {
            title: String::new(),
            endpoint: member.endpoint.clone(),
            root: member.root.clone(),
            instance: member.instance.clone(),
        };
        let login = URL_SAFE_NO_PAD.encode(&account.login);
        let encoded = URL_SAFE_NO_PAD.encode(serde_json::to_vec(&card)?);
        Ok(json!({"card":format!("awalogin1.{login}.{encoded}")}))
    }

    pub fn account_view(&self) -> Value {
        let Some(data) = &self.profile.personal.account else {
            return Value::Null;
        };
        let status = &self.personal_status;
        let pending = !data.code.is_empty() && !self.online();
        json!({"account":data.login,"manager":status.manager,"members":data.members,"synced":status.synced,
            "requests":status.requests.iter().filter(|r|r.expires>now()).collect::<Vec<_>>(),
            "code":(pending&&data.expires>now()&&self.phase!="revoked").then_some(&data.code),
            "expires":data.expires,"pending":pending,"failure":status.failure})
    }
}

async fn card(location: &str) -> Result<CenterCard> {
    let location = location.trim();
    let bytes = if let Some(encoded) = location.strip_prefix("awacenter1.") {
        URL_SAFE_NO_PAD
            .decode(encoded)
            .context("invalid_endpoint")?
    } else if location.starts_with('{') {
        location.as_bytes().to_vec()
    } else {
        // Public management origins need a platform-independent Web PKI
        // root bundle. No redirects, ambient credentials or cleartext.
        let address = if location.contains("://") {
            location.to_owned()
        } else {
            format!("https://{location}")
        };
        let url = identity::https(&address)?;
        let roots = rustls::RootCertStore {
            roots: webpki_roots::TLS_SERVER_ROOTS.to_vec(),
        };
        let mut config = rustls::ClientConfig::builder_with_provider(Arc::new(
            rustls::crypto::aws_lc_rs::default_provider(),
        ))
        .with_safe_default_protocol_versions()?
        .with_root_certificates(roots)
        .with_no_client_auth();
        config.alpn_protocols = vec![b"http/1.1".to_vec()];
        let (wire, _) = http::connect(&url, Arc::new(config)).await?;
        let request = Request::get("/api/connect")
            .header("Host", http::authority(&url))
            .header("X-Awa-Admin", "1")
            .body(Full::new(Bytes::new()))?;
        let res = http::call(wire, request)
            .await
            .context("center_unreachable")?;
        ensure!(res.status() == StatusCode::OK, "personal_disabled");
        http::limited(res, 8192).await?.to_vec()
    };
    let view: CenterCard = serde_json::from_slice(&bytes).context("invalid_endpoint")?;
    identity::https(&view.endpoint)?;
    ensure!(
        view.title.len() <= 256 && view.instance == digest(&STANDARD.decode(&view.root)?),
        "instance_mismatch"
    );
    identity::bootstrap(&view.root)?;
    Ok(view)
}

pub async fn inspect(location: &str) -> Result<Value> {
    let c = timeout(Duration::from_secs(8), card(location))
        .await
        .context("center_timeout")??;
    Ok(
        json!({"title":c.title,"endpoint":c.endpoint,"instance":c.instance,
        "center":format!("awacenter1.{}",URL_SAFE_NO_PAD.encode(serde_json::to_vec(&c)?))}),
    )
}

async fn post(
    endpoint: &str,
    config: Arc<rustls::ClientConfig>,
    path: &str,
    body: Vec<u8>,
) -> Result<Bytes> {
    let url = identity::https(endpoint)?;
    let (wire, _) = http::connect(&url, config).await?;
    let request = Request::post(path)
        .header("Host", http::authority(&url))
        .header("Content-Type", "application/json")
        .body(Full::new(Bytes::from(body)))?;
    let res = http::call(wire, request)
        .await
        .context("center_unreachable")?;
    match res.status() {
        StatusCode::OK | StatusCode::NO_CONTENT => http::limited(res, 65536).await,
        StatusCode::TOO_MANY_REQUESTS => bail!("rate_limited"),
        StatusCode::FORBIDDEN if path.ends_with("/login") => bail!("invalid_credentials"),
        StatusCode::FORBIDDEN if path.ends_with("/review") || path.ends_with("/transfer") => {
            bail!("invalid_code")
        }
        StatusCode::FORBIDDEN => bail!("forbidden"),
        _ => bail!("personal_unavailable"),
    }
}

#[derive(Serialize)]
struct Login<'a> {
    account: &'a str,
    password: &'a str,
    name: &'a str,
    csr: String,
}

pub async fn login(
    store: &Store,
    p: &mut Profile,
    location: String,
    account: String,
    password: String,
    name: Option<String>,
) -> Result<Value> {
    let password = Zeroizing::new(password);
    ensure!(p.personal.pair.is_none(), "already_joined");
    if let Some(n) = name {
        p.name = n
    }
    ensure!(
        name_ok(&p.name) && account.len() <= 48 && password.len() <= 512,
        "invalid_request"
    );
    let op = async {
        let c = card(&location).await?;
        if let Some(old) = p.center.as_ref() {
            let pending = p
                .personal
                .account
                .as_ref()
                .is_some_and(|a| !a.code.is_empty());
            ensure!(
                pending && old.instance == c.instance && old.endpoint == c.endpoint,
                "already_joined"
            );
        }
        let request = rcgen::CertificateParams::new(Vec::<String>::new())?
            .serialize_request(&store.key()?)?;
        let body = serde_json::to_vec(&Login {
            account: &account,
            password: &password,
            name: &p.name,
            csr: STANDARD.encode(request.der()),
        })?;
        let bytes = post(
            &c.endpoint,
            identity::bootstrap(&c.root)?,
            "/v1/personal/login",
            body,
        )
        .await?;
        let r: Receipt = serde_json::from_slice(&bytes).context("center_protocol")?;
        ensure!(
            r.code.len() == 8
                && r.code.bytes().all(|b| b.is_ascii_digit())
                && r.expires > now()
                && r.expires <= now() + 610,
            "center_protocol"
        );
        ensure!(
            r.membership.id == p.id && r.membership.expires > now(),
            "identity_mismatch"
        );
        let m = Membership {
            endpoint: c.endpoint,
            root: c.root,
            instance: c.instance,
            issuer: r.membership.issuer,
            certificate: r.membership.certificate,
            expires: r.membership.expires,
        };
        identity::validate_issued(&m).context("invalid_certificate")?;
        p.center = Some(m);
        p.personal.offer = None;
        p.personal.simple = Some(true);
        p.personal.tcp = true;
        p.personal.account = Some(Account {
            login: account,
            code: r.code.clone(),
            expires: r.expires,
            ..Default::default()
        });
        Ok(json!({"id":p.id,"code":r.code,"expires":r.expires,"phase":"pending"}))
    };
    timeout(Duration::from_secs(12), op)
        .await
        .context("center_timeout")?
}

pub async fn transfer(node: &Engine, p: &mut Profile, code: String) -> Result<Value> {
    #[derive(Deserialize)]
    struct Acceptance {
        id: String,
        account: String,
    }
    ensure!(
        code.len() == 8 && code.bytes().all(|b| b.is_ascii_digit()),
        "invalid_code"
    );
    ensure!(
        p.personal.account.is_none() && p.personal.pair.is_none(),
        "already_joined"
    );
    let endpoint = &p.center.as_ref().context("not_ready")?.endpoint;
    let generation = {
        let st = node.state();
        ensure!(
            st.online() && !st.proof_key.is_empty(),
            "unsupported_center"
        );
        st.generation
    };
    let tls = node.identity.get().context("not_ready")?.center.clone();
    let body = serde_json::to_vec(&json!({"code":code}))?;
    let bytes = timeout(
        Duration::from_secs(6),
        post(endpoint, tls, "/v1/personal/transfer", body),
    )
    .await
    .context("center_timeout")??;
    let r: Acceptance = serde_json::from_slice(&bytes).context("center_protocol")?;
    ensure!(
        r.id == p.id && !r.account.is_empty() && r.account.len() <= 192,
        "identity_mismatch"
    );
    {
        let st = node.state();
        ensure!(st.online() && st.generation == generation, "offline");
    }
    p.personal.account = Some(Account {
        login: r.account,
        ..Default::default()
    });
    p.personal.simple = Some(true);
    Ok(json!({"id":p.id,"phase":"online"}))
}

pub async fn review(node: &Engine, id: String, code: String, approve: bool) -> Result<Value> {
    let endpoint = {
        let st = node.state();
        ensure!(
            st.online()
                && st.personal_status.manager
                && st
                    .personal_status
                    .requests
                    .iter()
                    .any(|r| r.id == id && r.expires > now()),
            "forbidden"
        );
        st.profile
            .center
            .as_ref()
            .context("not_ready")?
            .endpoint
            .clone()
    };
    let body = serde_json::to_vec(&json!({"id":id,"code":code,"approve":approve}))?;
    let tls = node.identity.get().context("not_ready")?.center.clone();
    timeout(
        Duration::from_secs(6),
        post(&endpoint, tls, "/v1/personal/review", body),
    )
    .await
    .context("center_timeout")??;
    node.state().personal_status.dirty = true;
    Ok(json!({}))
}

fn report(st: &State, ack: &BTreeSet<String>) -> Result<Vec<u8>> {
    let p = &st.profile;
    // Never transmit local service targets, IP hints, credential material,
    // headers, application data or listener addresses to the dashboard.
    let items: Vec<_> = p
        .services
        .iter()
        .filter(|s| s.bundle.as_ref().is_none_or(|b| b.slot == 0))
        .map(|s| {
            let kind = match s.bundle.as_ref().map(|b| b.app) {
                Some(Preset::Moonlight) => "stream",
                Some(Preset::Rdp) => "desktop",
                _ => match s.protocol {
                    Protocol::Ip => match &s.network {
                        Some(n) if n.subnet.is_some_and(|net| net.bits == 32) => "nas",
                        Some(n) if n.subnet.is_some() => "lan",
                        Some(n) if n.mesh => "mesh",
                        _ => "ip",
                    },
                    Protocol::Udp => "udp",
                    _ => "tcp",
                },
            };
            let offline: Vec<_> = p
                .personal
                .days
                .get(&s.id)
                .into_iter()
                .flatten()
                .map(|(peer, days)| {
                    let until = st
                        .offline_until(peer, &s.id, s.revision, s.protocol, false)
                        .unwrap_or(0);
                    json!({"peer":peer,"days":days,"until":until})
                })
                .collect();
            json!({"id":s.id,"name":s.name,"kind":kind,"enabled":s.enabled,"expires":s.expires,
                  "allow":s.allow,"offline":offline})
        })
        .collect();
    let data =
        json!({"members":st.members.keys().collect::<Vec<_>>(),"items":items,"acknowledged":ack});
    let bytes = serde_json::to_vec(&data)?;
    ensure!(bytes.len() <= 256 * 1024, "capacity");
    Ok(bytes)
}

async fn reconcile(
    node: &Arc<Engine>,
    directory: Directory,
    generation: u64,
    ack: &mut BTreeSet<String>,
) -> Result<()> {
    ensure!(
        directory.members.len() <= 64
            && directory.members.iter().all(|k| is_hex(k, 64))
            && directory.requests.len() <= 8
            && directory
                .requests
                .iter()
                .all(|r| is_hex(&r.id, 64) && name_ok(&r.name))
            && directory.stops.len() <= 256,
        "center_protocol"
    );
    {
        let _mutations = node.operations.lock().await;
        ensure!(node.reopen.get().is_none(), "restart_pending");
        let (p, removed, changed) = {
            let st = node.state();
            ensure!(
                st.generation == generation
                    && st.online()
                    && directory.members.contains(&st.profile.id),
                "offline"
            );
            let mut p = st.profile.clone();
            let data = p.personal.account.as_mut().context("not_ready")?;
            let next: BTreeSet<_> = directory
                .members
                .into_iter()
                .filter(|k| st.members.contains_key(k))
                .collect();
            let removed: Vec<_> = data.members.difference(&next).cloned().collect();
            let mut changed = !data.code.is_empty() || next != data.members;
            data.code.clear();
            data.expires = 0;
            data.members = next;
            for k in &data.members {
                if k == &p.id || data.blocked.contains(k) || p.trusted.contains_key(k) {
                    continue;
                }
                let member = st.members.get(k).context("not_ready")?;
                p.trusted.insert(k.clone(), member.name.clone());
                changed = true;
            }
            for k in &removed {
                p.trusted.remove(k);
                for s in &mut p.services {
                    s.allow.remove(k);
                }
                for a in &mut p.accesses {
                    if &a.share.peer == k {
                        a.enabled = false;
                    }
                }
                for recipients in p.personal.days.values_mut() {
                    recipients.remove(k);
                }
            }
            (p, removed, changed)
        };
        if changed {
            let writer = node.clone();
            let updated = tokio::task::spawn_blocking(move || {
                writer.store.save(&p)?;
                Ok::<_, anyhow::Error>(p)
            })
            .await??;
            let mut st = node.state();
            st.profile = updated;
            st.config_tag = id(16);
            for k in removed {
                st.offline.remove(&k);
                st.cancel_peer(&k);
                let routes: Vec<_> = st
                    .profile
                    .accesses
                    .iter()
                    .filter(|a| a.share.peer == k)
                    .map(|a| a.id.clone())
                    .collect();
                for route in routes {
                    if let Some(listener) = st.listeners.remove(&route) {
                        listener.stop.cancel();
                    }
                    crate::mesh::detach(&mut st, &route);
                }
                if let Some(d) = node.direct.get() {
                    d.discard(&k);
                }
            }
            st.prune_offline();
            st.commit_offline(&node.store);
            st.offline.due = 0;
            st.personal_status.dirty = true;
            st.event("personal_synced", None);
        }
        let mut st = node.state();
        st.personal_status.manager = directory.manager;
        st.personal_status.requests = directory.requests;
        st.personal_status.synced = now();
        st.personal_status.failure = None;
    }
    ack.clear();
    for task in directory.stops {
        ensure!(
            is_hex(&task.reference, 32) && is_hex(&task.mapping, 32),
            "center_protocol"
        );
        let enabled = {
            let st = node.state();
            ensure!(
                task.device == st.profile.id && st.online() && st.generation == generation,
                "offline"
            );
            st.profile.services.iter().any(|s| {
                s.id == task.mapping && (s.enabled || st.profile.personal.resume.contains(&s.id))
            })
        };
        if enabled {
            api::execute(node, Action::Disable { id: task.mapping }).await?;
        }
        ack.insert(task.reference);
        node.state().personal_status.dirty = true;
    }
    Ok(())
}

pub async fn run(node: Arc<Engine>) {
    let mut tick = tokio::time::interval(Duration::from_millis(750));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let mut next = Instant::now();
    let mut acknowledgements = BTreeSet::new();
    loop {
        tokio::select! {_=node.shutdown.cancelled()=>return,_=tick.tick()=>{}}
        let request = {
            let mut st = node.state();
            if !st.online()
                || st.profile.personal.account.is_none()
                || (!st.personal_status.dirty && Instant::now() < next)
            {
                continue;
            }
            st.personal_status.dirty = false;
            let Some(c) = &st.profile.center else {
                continue;
            };
            (
                c.endpoint.clone(),
                st.generation,
                report(&st, &acknowledgements),
            )
        };
        let operation = async {
            let tls = node.identity.get().context("not_ready")?.center.clone();
            let incoming = post(&request.0, tls, "/v1/personal/sync", request.2?).await?;
            let directory: Directory =
                serde_json::from_slice(&incoming).context("center_protocol")?;
            Ok::<_, anyhow::Error>(directory)
        };
        let fetch = tokio::select! {
            _=node.shutdown.cancelled()=>return,
            result=timeout(Duration::from_secs(8),operation)=>result.context("center_timeout").and_then(|r|r)
        };
        let outcome = match fetch {
            Ok(directory) => reconcile(&node, directory, request.1, &mut acknowledgements).await,
            Err(e) => Err(e),
        };
        let delay = if let Err(e) = outcome {
            let mut st = node.state();
            st.personal_status.failure = Some(crate::engine::reason(&e));
            10
        } else {
            60
        };
        next = Instant::now() + Duration::from_secs(delay);
    }
}
