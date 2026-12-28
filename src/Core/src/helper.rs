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
pub(crate) mod streams;
const ALPN: &[u8] = b"awa-rendezvous/1";
const V2: &[u8] = b"awa-rendezvous/2";
const V3: &[u8] = b"awa-rendezvous/3";
const V4: &[u8] = b"awa-rendezvous/4";
// V5 adds paced, rotating checks. TCP is independently negotiated through
// the signed request only when a local simultaneous-open socket is available.
const V5: &[u8] = b"awa-rendezvous/5";
// The V6 watch can request a larger follow-up after a completed mutual
// check. Other watch versions never receive a new ready flag.
const V6: &[u8] = b"awa-rendezvous/6";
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
    pub coordinated: bool,
    pub checks: bool,
    pub(crate) streams: streams::Streams,
    pub observed: Option<(SocketAddr, u64)>,
    pub network: usize,
    requested: Option<(String, String)>,
    last_reverse: BTreeMap<String, std::time::Instant>,
    last_request: Option<std::time::Instant>,
    last_hint: BTreeMap<String, (std::time::Instant, u8)>,
    pub peers: BTreeMap<String, Hints>,
    pub relay: BTreeSet<String>,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Request {
    device: String,
    network: String,
    targets: BTreeSet<String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    homes: BTreeMap<String, String>,
    relay: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    tcp: bool,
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
    TcpPeer {
        peer: String,
        address: SocketAddr,
        connect: bool,
    },
    Check {
        message: Box<Signal>,
    },
    Probe {
        nonce: String,
        relay: BTreeSet<String>,
    },
    Observed {
        udp: SocketAddr,
    },
    Hint {
        peer: String,
        udp: SocketAddr,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        reverse: Option<String>,
    },
    Withdraw {
        peer: String,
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
    listener: Option<u16>,
) -> Result<(Secure, bool)> {
    let (device, network, homes) = {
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
            targets
                .iter()
                .filter_map(|peer| {
                    let home = st.profile.personal.paired(peer)?.home.as_ref()?;
                    Some((peer.clone(), home.clone()))
                })
                .collect(),
        )
    };
    let mut request = Request {
        device,
        network,
        targets,
        homes,
        action,
        relay: config.relay,
        tcp: false,
    };
    let mut tls = (*identity::bootstrap(&config.card.root)?).clone();
    tls.alpn_protocols = vec![V2.into(), ALPN.into()];
    if matches!(request.action, Action::Watch)
        && config.card.address.is_ipv4()
        && !matches!(node.opts.udp_port, Some(1..))
        && node.opts.mode != Mode::Relay
    {
        tls.alpn_protocols.insert(0, V3.into());
    }
    let io = if let Some(port) = listener
        && matches!(request.action, Action::Watch)
        && let Ok(Ok(bound)) = timeout(
            Duration::from_millis(1200),
            crate::tcp::observe_on(port, config.card.address),
        )
        .await
    {
        tls.alpn_protocols.insert(0, V4.into());
        request.tcp = true;
        bound
    } else {
        TcpStream::connect(config.card.address).await?
    };
    if cfg!(target_pointer_width = "64") && tls.alpn_protocols.iter().any(|a| a == V3) {
        tls.alpn_protocols.insert(0, V5.into());
        if direct::traversal::expanded_supported() {
            tls.alpn_protocols.insert(0, V6.into());
        }
    }
    io.set_nodelay(true)?;
    let mut stream = tokio_rustls::TlsConnector::from(Arc::new(tls))
        .connect(PEER_NAME.try_into()?, io)
        .await?;
    match stream.get_ref().1.alpn_protocol() {
        Some(V4 | V5 | V6) => {}
        Some(V2 | V3) => request.tcp = false,
        Some(ALPN) => {
            request.tcp = false;
            request.homes.clear();
        }
        _ => anyhow::bail!("helper_protocol"),
    }
    let mut challenge = [0; 32];
    stream.read_exact(&mut challenge).await?;
    let key = STANDARD.encode(node.store.key()?.subject_public_key_info());
    let signature = pairing::sign(&node.store, &signed_data(&challenge, &request)?)?;
    let tcp = request.tcp;
    write(
        &mut stream,
        &Signed {
            request,
            key,
            signature,
        },
    )
    .await?;
    Ok((stream, tcp))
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
    let (mut carrier, _) = authenticate(node, &cfg, action, BTreeSet::from([peer.into()]), None)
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
impl Status {
    pub fn endpoint(&self) -> Option<SocketAddr> {
        self.observed
            .filter(|(_, until)| {
                self.connected
                    && self.network == crate::connectivity::generation()
                    && *until > now()
            })
            .map(|x| x.0)
    }
    pub fn hint(&self, peer: &str) -> Option<&Hints> {
        self.peers.get(peer).filter(|h| {
            self.connected && self.network == crate::connectivity::generation() && h.expires > now()
        })
    }
}

// Coalesce a burst of application ports into one request. Neither a
// catalog invalidation nor an existing QUIC session needs another wakeup.
pub fn request(node: &Engine, peer: &str, sid: &str) {
    let mut st = node.state();
    if st.profile.personal.helper.is_none()
        || !st.profile.personal.transport.quic()
        || !st.offline_peer(peer)
        || st
            .helper
            .last_request
            .is_some_and(|t| t.elapsed() < Duration::from_millis(950))
    {
        return;
    }
    st.helper.last_request = Some(std::time::Instant::now());
    st.helper.requested = Some((peer.to_owned(), sid.to_owned()));
    node.refresh_helper.notify_one();
}

fn receive_hint(node: &Arc<Engine>, cfg: &Config, peer: String, udp: SocketAddr) {
    let mut st = node.state();
    if !st.offline_peer(&peer)
        || st.profile.personal.helper.as_ref() != Some(cfg)
        || st.helper.network != crate::connectivity::generation()
    {
        return;
    }
    // A pinned helper supplies candidates, never authority to turn the
    // device into an unbounded UDP sender. Coalesce duplicate hints from
    // simultaneous heartbeats and cap change-triggered repetitions.
    let time = now();
    let new = st.helper.hint(&peer).is_none_or(|h| !h.udp.contains(&udp));
    let at = std::time::Instant::now();
    if let Some((start, changes)) = st.helper.last_hint.get_mut(&peer) {
        if start.elapsed() < Duration::from_millis(500) {
            // The helper may first return an old observation, immediately
            // followed by the peer's newly sampled port.
            if !new || *changes >= 2 {
                return;
            }
            *changes += 1;
        } else {
            (*start, *changes) = (at, 1);
        }
    } else {
        st.helper.last_hint.insert(peer.clone(), (at, 1));
    }
    let mut hint = Hints::new(vec![udp], vec![]);
    hint.expires = time + 24;
    st.helper.peers.insert(peer.clone(), hint);
    node.address_arrived.notify_waiters();
    if !st.profile.personal.transport.quic() {
        return;
    }
    if let Some(d) = node.direct.get() {
        d.punch(&[udp], [st.local, st.alternate]);
    }
    if !new {
        return;
    }
    // The first observation can precede the other endpoint's NAT binding.
    // Only repeat a new path, and recheck permissions before every packet.
    let node = node.clone();
    tokio::spawn(async move {
        for ms in [120, 300] {
            tokio::select! {_=node.shutdown.cancelled()=>return,_=tokio::time::sleep(Duration::from_millis(ms))=>{}}
            let st = node.state();
            if !st.profile.personal.transport.quic()
                || !st.offline_peer(&peer)
                || !st.helper.hint(&peer).is_some_and(|h| h.udp.contains(&udp))
            {
                return;
            }
            if let Some(d) = node.direct.get() {
                d.punch(&[udp], [st.local, st.alternate]);
            }
        }
    });
}
async fn watch(node: &Arc<Engine>, cfg: Config, targets: BTreeSet<String>) -> Result<()> {
    let network = crate::connectivity::generation();
    let listener = streams::listener(node, &cfg);
    let (stream, tcp) = timeout(
        Duration::from_secs(5),
        authenticate(node, &cfg, Action::Watch, targets.clone(), listener),
    )
    .await??;
    let expanded = stream.get_ref().1.alpn_protocol() == Some(V6);
    let rotating = expanded || stream.get_ref().1.alpn_protocol() == Some(V5);
    let (wake, mut requested_tcp) = tokio::sync::mpsc::channel::<(String, String)>(2);
    let checks = rotating || tcp || stream.get_ref().1.alpn_protocol() == Some(V3);
    let coordinated = checks || stream.get_ref().1.alpn_protocol() == Some(V2);
    let (line, mut ready) =
        direct::traversal::assisted::Line::new(cfg.card.address, network, expanded);
    let (mut input, mut output) = tokio::io::split(stream);
    let budget = Arc::new(tokio::sync::Semaphore::new(16));
    let writer = async {
        let mut last = None::<std::time::Instant>;
        let mut heartbeat = std::time::Instant::now();
        let min = Duration::from_millis(if coordinated { 850 } else { 3400 });
        loop {
            tokio::select! {
                Some((peer,sid))=requested_tcp.recv(), if tcp => {
                    if let Some(frame)=streams::frame(node,&peer,&sid) {
                        output.write_all(&frame).await?;
                        output.flush().await?;
                    }
                    continue;
                }
                Some(frame) = ready.recv(), if checks => {
                    output.write_all(&frame).await?;
                    output.flush().await?;
                    continue;
                }
                _=node.refresh_helper.notified()=>{},
                _=tokio::time::sleep(Duration::from_secs(1))=>{}
            }
            if network != crate::connectivity::generation()
                || streams::listener(node, &cfg) != listener
                || !peers(node).is_some_and(|(c, ids)| c == cfg && ids == targets)
            {
                return Ok::<_, anyhow::Error>(());
            }
            if last.is_some_and(|t| t.elapsed() < min) {
                continue;
            }
            let requested = {
                let mut st = node.state();
                st.helper.requested.take().filter(|(peer, sid)| {
                    targets.contains(peer)
                        && st.sessions.get(sid).is_some_and(|s| {
                            &s.peer == peer
                                && s.outgoing
                                && s.is_offline()
                                && s.awaiting_direct()
                                && s.usable_path(&st)
                        })
                })
            };
            if requested.is_none() && heartbeat.elapsed() < Duration::from_secs(10) {
                continue;
            }
            if coordinated && let Some((peer, sid)) = requested {
                // A session id only correlates the return handshake. Neither
                // service names nor local ports are carried by this message.
                let mut frame = [0u8; 49];
                frame[0] = 2;
                hex::decode_to_slice(&peer, &mut frame[1..33])?;
                hex::decode_to_slice(&sid, &mut frame[33..])?;
                output.write_all(&frame).await?;
                if checks {
                    line.start(node.clone(), peer, sid, true);
                }
            } else {
                output.write_u8(1).await?;
            }
            output.flush().await?;
            heartbeat = std::time::Instant::now();
            last = Some(heartbeat);
        }
    };
    let reader = async {
        loop {
            let message: Event = timeout(Duration::from_secs(24), read(&mut input)).await??;
            if network != crate::connectivity::generation()
                || node.state().profile.personal.helper.as_ref() != Some(&cfg)
            {
                return Ok::<_, anyhow::Error>(());
            }
            match message {
                Event::TcpPeer {
                    peer,
                    address,
                    connect,
                } => {
                    ensure!(tcp && targets.contains(&peer), "helper_protocol");
                    streams::receive(node, peer, address, connect);
                }
                Event::Check { message } => {
                    ensure!(
                        checks
                            && targets.contains(&message.peer)
                            && (rotating || !matches!(message.traversal, Some(4 | 5))),
                        "helper_protocol"
                    );
                    line.receive(*message);
                }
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
                    st.helper.coordinated = coordinated;
                    st.helper.checks = checks;
                    if let Some(port) = listener.filter(|_| tcp) {
                        st.helper.streams.attach(port, wake.clone());
                    }
                    st.helper.network = network;
                    st.helper.relay = relay;
                    st.helper.peers.retain(|_, v| v.expires > now());
                    if let Some(d) = node.direct.get() {
                        d.probe(cfg.card.address, &nonce)
                    }
                }
                Event::Observed { udp } => {
                    ensure!(
                        coordinated && direct::allowed(udp, cfg.card.address.ip().is_loopback()),
                        "helper_protocol"
                    );
                    node.state().helper.observed = Some((udp, now() + 24));
                }
                Event::Hint { peer, udp, reverse } => {
                    ensure!(
                        targets.contains(&peer)
                            && direct::allowed(udp, cfg.card.address.ip().is_loopback())
                            && (direct::internal(cfg.card.address.ip())
                                || cfg.card.address.ip().is_loopback()
                                || !direct::internal(udp.ip())),
                        "helper_protocol"
                    );
                    if let Some(sid) = reverse {
                        ensure!(coordinated && is_hex(&sid, 32), "helper_protocol");
                        receive_hint(node, &cfg, peer.clone(), udp);
                        let mut st = node.state();
                        if st
                            .helper
                            .last_reverse
                            .get(&peer)
                            .is_none_or(|t| t.elapsed() >= Duration::from_secs(1))
                            && st.helper.hint(&peer).is_some_and(|h| h.udp.contains(&udp))
                            && st.offline_peer(&peer)
                            && st.profile.personal.transport.quic()
                            && st.profile.personal.paired(&peer).is_some()
                        {
                            st.helper
                                .last_reverse
                                .insert(peer.clone(), std::time::Instant::now());
                            if checks {
                                line.start(node.clone(), peer.clone(), sid.clone(), false);
                            }
                            direct::assisted_reverse(node.clone(), peer, udp, sid, network);
                        }
                    } else {
                        receive_hint(node, &cfg, peer, udp);
                    }
                }
                Event::Withdraw { peer } => {
                    ensure!(coordinated && targets.contains(&peer), "helper_protocol");
                    let mut st = node.state();
                    st.helper.peers.remove(&peer);
                    st.helper.relay.remove(&peer);
                    st.helper.streams.withdraw(&peer);
                    st.helper.last_hint.remove(&peer);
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
        let mut retrying = false;
        if let Some((cfg, targets)) = peers(&node) {
            retrying = true;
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
        tokio::select! {
            _=node.shutdown.cancelled()=>return,
            _=node.refresh_helper.notified()=>{},
            _=crate::connectivity::retry_delay(if retrying {"offline"} else {"unset"},Duration::from_secs(delay))=>{}
        }
    }
}
