//! Optional, independent address rendezvous. An assistant only learns
//! public device IDs, presence, outer addresses and, with mutual opt-in,
//! opaque relay traffic. It signs no permissions, has no route catalog and
//! cannot ask a client to dial a service or trust a new device.
use crate::{
    direct,
    engine::{Engine, State},
    flow::{self, Link},
    http, identity,
    model::*,
    offline::Hints,
    pairing,
};
use anyhow::{Context, Result, ensure};
use base64::{
    Engine as _,
    engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
};
use rcgen::PublicKeyData;
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use std::{
    collections::{BTreeMap, BTreeSet},
    net::SocketAddr,
    sync::Arc,
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpStream,
    time::timeout,
};

#[cfg(not(target_os = "android"))]
pub mod server;
const ALPN: &[u8] = b"awa-rendezvous/1";
const PREFIX: &str = "awahelp1.";
const MAX: usize = 14000;

#[derive(Clone, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Card {
    pub address: SocketAddr,
    root: String,
}
impl Card {
    pub fn encode(&self) -> Result<String> {
        Ok(format!(
            "{PREFIX}{}",
            URL_SAFE_NO_PAD.encode(serde_json::to_vec(self)?)
        ))
    }
    pub fn parse(text: &str) -> Result<Self> {
        ensure!(text.len() < 4096, "invalid_helper");
        let data =
            URL_SAFE_NO_PAD.decode(text.trim().strip_prefix(PREFIX).context("invalid_helper")?)?;
        let c: Self = serde_json::from_slice(&data)?;
        ensure!(direct::allowed(c.address, true), "invalid_helper");
        identity::bootstrap(&c.root)?;
        Ok(c)
    }
    pub fn fingerprint(&self) -> String {
        digest(self.root.as_bytes())
    }
}

#[derive(Clone, PartialEq, Serialize, Deserialize)]
pub struct Config {
    pub card: Card,
    pub relay: bool,
}
#[derive(Default)]
pub struct Status {
    pub connected: bool,
    pub peers: BTreeMap<String, Hints>,
    pub relay: BTreeSet<String>,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Request {
    device: String,
    network: String,
    targets: BTreeSet<String>,
    relay: bool,
    action: Action,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
enum Action {
    Watch,
    Dial(String),
    Answer(String),
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Signed {
    request: Request,
    key: String,
    signature: String,
}
#[derive(Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "camelCase", deny_unknown_fields)]
enum Event {
    Probe {
        nonce: String,
        relay: BTreeSet<String>,
    },
    Hint {
        peer: String,
        udp: SocketAddr,
    },
    Call {
        source: String,
        sid: String,
    },
}
async fn read<T: DeserializeOwned>(io: &mut (impl AsyncReadExt + Unpin)) -> Result<T> {
    let size = io.read_u16().await? as usize;
    ensure!((1..=MAX).contains(&size), "helper_protocol");
    let mut content = vec![0; size];
    io.read_exact(&mut content).await?;
    Ok(serde_json::from_slice(&content)?)
}
async fn write<T: Serialize>(io: &mut (impl AsyncWriteExt + Unpin), payload: &T) -> Result<()> {
    let bytes = serde_json::to_vec(payload)?;
    ensure!(bytes.len() <= MAX, "helper_protocol");
    io.write_u16(bytes.len() as u16).await?;
    io.write_all(&bytes).await?;
    io.flush().await?;
    Ok(())
}
fn signed_data(challenge: &[u8], request: &Request) -> Result<Vec<u8>> {
    let mut bytes = b"awa-assistant-v1\0".to_vec();
    bytes.extend_from_slice(challenge);
    bytes.extend_from_slice(&serde_json::to_vec(request)?);
    Ok(bytes)
}
type Secure = tokio_rustls::client::TlsStream<TcpStream>;
async fn authenticate(
    node: &Engine,
    config: &Config,
    action: Action,
    targets: BTreeSet<String>,
) -> Result<Secure> {
    let (device, network) = {
        let st = node.state();
        ensure!(
            st.profile.personal.helper.as_ref() == Some(config)
                && !targets.is_empty()
                && targets.iter().all(|id| st.offline_peer(id)),
            "forbidden"
        );
        (
            st.profile.id.clone(),
            st.profile.network_id().context("not_ready")?.to_owned(),
        )
    };
    let request = Request {
        device,
        network,
        targets,
        action,
        relay: config.relay,
    };
    let mut tls = (*identity::bootstrap(&config.card.root)?).clone();
    tls.alpn_protocols = vec![ALPN.into()];
    let io = TcpStream::connect(config.card.address).await?;
    io.set_nodelay(true)?;
    let mut stream = tokio_rustls::TlsConnector::from(Arc::new(tls))
        .connect(PEER_NAME.try_into()?, io)
        .await?;
    ensure!(
        stream.get_ref().1.alpn_protocol() == Some(ALPN),
        "helper_protocol"
    );
    let mut challenge = [0; 32];
    stream.read_exact(&mut challenge).await?;
    let key = STANDARD.encode(node.store.key()?.subject_public_key_info());
    let signature = pairing::sign(&node.store, &signed_data(&challenge, &request)?)?;
    write(
        &mut stream,
        &Signed {
            request,
            key,
            signature,
        },
    )
    .await?;
    Ok(stream)
}
pub fn can_relay(st: &State, peer: &str) -> bool {
    st.profile.personal.helper.as_ref().is_some_and(|c| c.relay)
        && st.helper.connected
        && st.helper.relay.contains(peer)
        && st.offline_peer(peer)
}
pub async fn relay(node: &Engine, peer: &str, sid: &str, outgoing: bool) -> Result<Link> {
    let cfg = {
        let st = node.state();
        ensure!(
            can_relay(&st, peer) && node.opts.mode == Mode::Auto,
            "forbidden"
        );
        st.profile
            .personal
            .helper
            .clone()
            .context("invalid_helper")?
    };
    let action = if outgoing {
        Action::Dial(sid.into())
    } else {
        Action::Answer(sid.into())
    };
    let mut carrier = authenticate(node, &cfg, action, BTreeSet::from([peer.into()]))
        .await
        .context("helper_unavailable")?;
    ensure!(carrier.read_u8().await? == 1, "relay_rejected");
    let identity = node.identity.get().context("not_ready")?;
    let (wire, protocol) = http::peer_tls(
        &identity,
        peer,
        outgoing,
        http::RelaySocket(Box::new(carrier)),
    )
    .await?;
    ensure!(
        node.state().profile.personal.helper.as_ref() == Some(&cfg),
        "config_changed"
    );
    Ok(Link {
        protocol,
        wire,
        carrier: "helper",
        direct: false,
        quic: None,
    })
}
fn peers(node: &Engine) -> Option<(Config, BTreeSet<String>)> {
    let st = node.state();
    let cfg = st.profile.personal.helper.clone()?;
    let targets: BTreeSet<_> = st
        .profile
        .trusted
        .keys()
        .filter(|p| st.offline_peer(p))
        .take(64)
        .cloned()
        .collect();
    (!targets.is_empty()).then_some((cfg, targets))
}
async fn watch(node: &Arc<Engine>, cfg: Config, targets: BTreeSet<String>) -> Result<()> {
    let stream = timeout(
        Duration::from_secs(5),
        authenticate(node, &cfg, Action::Watch, targets.clone()),
    )
    .await??;
    let (mut input, mut output) = tokio::io::split(stream);
    let budget = Arc::new(tokio::sync::Semaphore::new(16));
    let writer = async {
        loop {
            for _ in 0..5 {
                tokio::time::sleep(Duration::from_secs(2)).await;
                if !peers(node).is_some_and(|(c, ids)| c == cfg && ids == targets) {
                    return Ok::<_, anyhow::Error>(());
                }
            }
            output.write_u8(1).await?;
            output.flush().await?;
        }
    };
    let reader = async {
        loop {
            let message: Event = timeout(Duration::from_secs(24), read(&mut input)).await??;
            match message {
                Event::Probe { nonce, relay } => {
                    ensure!(
                        is_hex(&nonce, 24) && relay.is_subset(&targets),
                        "helper_protocol"
                    );
                    let mut st = node.state();
                    if !st.helper.connected {
                        st.event("helper_connected", None);
                    }
                    st.helper.connected = true;
                    st.helper.relay = relay;
                    st.helper.peers.retain(|_, v| v.expires > now());
                    if let Some(d) = node.direct.get() {
                        d.probe(cfg.card.address, &nonce)
                    }
                }
                Event::Hint { peer, udp } => {
                    let mut st = node.state();
                    ensure!(
                        targets.contains(&peer)
                            && direct::allowed(udp, cfg.card.address.ip().is_loopback()),
                        "helper_protocol"
                    );
                    if st.offline_peer(&peer) && st.profile.personal.helper.as_ref() == Some(&cfg) {
                        let mut hint = Hints::new(vec![udp], vec![]);
                        hint.expires = now() + 30;
                        st.helper.peers.insert(peer, hint);
                        if let Some(d) = node.direct.get() {
                            d.punch(&[udp], [st.local, st.alternate]);
                        }
                    }
                }
                Event::Call { source, sid } => {
                    ensure!(
                        cfg.relay && targets.contains(&source) && is_hex(&sid, 32),
                        "helper_protocol"
                    );
                    if let Ok(slot) = budget.clone().try_acquire_owned() {
                        let node = node.clone();
                        tokio::spawn(async move {
                            let _slot = slot;
                            let process = async {
                                let mut link = relay(&node, &source, &sid, false).await?;
                                let mut header = [0; flow::HEADER_LEN];
                                link.wire.read_exact(&mut header).await?;
                                ensure!(
                                    &header[..4] == b"AWAO" && hex::encode(&header[4..20]) == sid,
                                    "peer_protocol"
                                );
                                flow::accept_direct(&node, &source, header, link)
                            };
                            let _ = timeout(Duration::from_secs(8), process).await;
                        });
                    }
                }
            }
        }
    };
    tokio::select! {res=writer=>res,res=reader=>res}
}
pub async fn run(node: Arc<Engine>) {
    if node.opts.mode == Mode::Relay {
        return;
    }
    let mut backoff = 1;
    loop {
        let mut delay = 1;
        if let Some((cfg, targets)) = peers(&node) {
            let result =
                tokio::select! {_=node.shutdown.cancelled()=>return,r=watch(&node,cfg,targets)=>r};
            let mut st = node.state();
            if st.helper.connected {
                backoff = 1;
            }
            if result.is_err() {
                if backoff == 1 {
                    st.event("helper_unavailable", None);
                }
                delay = backoff;
                backoff = (backoff * 2).min(30)
            }
            st.helper = Status::default();
        }
        tokio::select! {_=node.shutdown.cancelled()=>return,_=tokio::time::sleep(Duration::from_secs(delay))=>{}}
    }
}
