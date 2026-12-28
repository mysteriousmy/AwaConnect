//! Short-lived delivery of an existing signed reply. Receiving bytes cannot
//! register a device. Only the local approval path commits the offered pair.
//! A pending scanner has no identity installed, permissions or service routes.
use super::{Credential, Grant, Packet, Pending, import, local_ips};
use crate::{
    api::{self, Action},
    direct,
    engine::Engine,
    identity::{self, Identity},
    model::{PEER_NAME, Profile, digest, id, now},
};
use anyhow::{Context, Result, bail, ensure};
use futures_util::{StreamExt, stream::FuturesUnordered};
use quinn::{
    Connection, Endpoint, RecvStream, SendStream, TransportConfig,
    crypto::rustls::{QuicClientConfig, QuicServerConfig},
};
use serde_json::{Value, json};
use std::{
    net::SocketAddr,
    sync::Arc,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use tokio::{
    sync::{Semaphore, oneshot},
    time::{sleep, timeout},
};
use tokio_util::sync::CancellationToken;

const ALPN: &[u8] = b"awaconnect-pair/1";
const RECEIVED: u8 = 1;
const ACCEPTED: u8 = 2;
const DECLINED: u8 = 3;
const OPEN: Duration = Duration::from_secs(4);
const REACH: Duration = Duration::from_secs(30);

struct Incoming {
    name: String,
    fingerprint: String,
    document: String,
    remote: SocketAddr,
    decision: oneshot::Sender<bool>,
}

struct Draft {
    name: String,
    peer: String,
    remote: String,
    credential: Credential,
    grant: Grant,
    reply: Value,
    phase: &'static str,
    deadline: Instant,
    round: u32,
}

enum Role {
    Host {
        sockets: Vec<Endpoint>,
        incoming: Option<Incoming>,
    },
    Scanner(Box<Draft>),
}

pub(crate) struct Exchange {
    ticket: String,
    expires: u64,
    stop: CancellationToken,
    role: Role,
}
impl Drop for Exchange {
    fn drop(&mut self) {
        self.stop.cancel();
        if let Role::Host { sockets, .. } = &self.role {
            for socket in sockets {
                socket.set_server_config(None);
            }
        }
    }
}

impl Exchange {
    fn new(node: &Arc<Engine>, expires: u64, role: Role) -> Self {
        let ticket = id(16);
        let timeout_ticket = ticket.clone();
        let stop = node.shutdown.child_token();
        let timer = stop.clone();
        let weak = Arc::downgrade(node);
        tokio::spawn(async move {
            tokio::select! {
                _=timer.cancelled()=>return,
                _=sleep(Duration::from_secs(expires.saturating_sub(now()).min(super::FRESH)))=>{}
            }
            if let Some(engine) = weak.upgrade() {
                let _op = engine.operations.lock().await;
                let mut st = engine.state();
                if st
                    .exchange
                    .as_ref()
                    .is_some_and(|e| e.matches(&timeout_ticket))
                {
                    st.exchange = None;
                }
            }
        });
        Self {
            ticket,
            expires,
            stop,
            role,
        }
    }
    fn matches(&self, ticket: &str) -> bool {
        self.ticket == ticket && !self.stop.is_cancelled()
    }
    pub fn status(&self) -> Value {
        if self.expires <= now() {
            return Value::Null;
        }
        let mut v = json!({"ticket":self.ticket,"expires":self.expires});
        match &self.role {
            Role::Host {
                incoming: Some(r), ..
            } => {
                v["phase"] = json!("incoming");
                v["name"] = json!(r.name);
                v["fingerprint"] = json!(r.fingerprint);
            }
            Role::Host { .. } => v["phase"] = json!("listening"),
            Role::Scanner(d) => {
                v["phase"] = json!(d.phase);
                v["name"] = json!(d.name);
                v["fingerprint"] = d.reply["fingerprint"].clone();
                if d.phase == "sending" {
                    v["round"] = json!(d.round);
                    v["remaining"] = json!(
                        d.deadline
                            .saturating_duration_since(Instant::now())
                            .as_millis()
                            .div_ceil(1000)
                    );
                }
            }
        }
        v
    }
    // Called only after the durable profile replacement. Neither an unrelated
    // manual import nor cancellation can acknowledge another device's reply.
    pub fn complete(mut self, confirmed: Option<&str>) {
        if let Role::Host { incoming, .. } = &mut self.role
            && let Some(req) = incoming.take()
        {
            let _ = req
                .decision
                .send(confirmed == Some(req.fingerprint.as_str()));
        }
    }
}

pub fn cancel(node: &Engine, ticket: &str, reject: bool) -> Result<()> {
    let mut st = node.state();
    let Some(exchange) = &st.exchange else {
        ensure!(!reject, "pair_mismatch");
        return Ok(());
    };
    ensure!(exchange.matches(ticket), "pair_mismatch");
    ensure!(
        !reject || matches!(exchange.role, Role::Host { .. }),
        "pair_mismatch"
    );
    st.exchange = None;
    Ok(())
}

// One bidirectional stream. No early data, application streams, datagrams,
// or unbounded frame buffers on this pre-approval endpoint.
fn transport() -> TransportConfig {
    let mut t = TransportConfig::default();
    t.max_concurrent_bidi_streams(1u32.into())
        .max_concurrent_uni_streams(0u32.into())
        .receive_window(18_432u32.into())
        .stream_receive_window(18_432u32.into())
        .send_window(18_432)
        .datagram_receive_buffer_size(None)
        .max_idle_timeout(Some(quinn::IdleTimeout::from(quinn::VarInt::from_u32(
            16000,
        ))))
        .initial_rtt(Duration::from_millis(150));
    t
}

/// Return sockets exist only for the lifetime of the displayed invitation.
/// The existing QUIC endpoint keeps mandatory mTLS throughout the exchange.
#[derive(Default)]
pub struct Callback {
    pub addresses: Vec<SocketAddr>,
    sockets: Vec<Endpoint>,
    keep: Option<(std::net::UdpSocket, SocketAddr)>,
}
pub async fn prepare(node: &Engine, p: &Profile) -> Result<Callback> {
    super::can_pair(node, p)?;
    let mut cb = Callback::default();
    if p.personal.pair.is_none() {
        return Ok(cb);
    }
    ensure!(node.direct.get().is_some(), "not_ready");
    let local = super::local_candidates(node);
    let stun = crate::stun::refresh::server_for_export(node, &p.personal).await;
    for ipv6 in [false, true] {
        let Ok((socket, io)) = direct::invitation_socket(ipv6) else {
            continue;
        };
        let port = socket.local_addr()?.port();
        for &ip in local.iter().filter(|ip| ip.is_ipv6() == ipv6) {
            let a = SocketAddr::new(ip, port);
            if direct::allowed(a, true) && !cb.addresses.contains(&a) {
                cb.addresses.push(a)
            }
        }
        if let Some(server) = stun.filter(|a| a.is_ipv6() == ipv6)
            && let Ok(observed) = io.probe.query(&socket, server).await
            && (p.personal.auto_ipv4.off() || crate::stun::refresh::public(observed))
        {
            cb.addresses.insert(0, observed);
            cb.keep = Some((socket, server));
        }
        cb.sockets.push(io.endpoint);
    }
    cb.addresses.truncate(8);
    ensure!(!cb.addresses.is_empty(), "no_candidates");
    Ok(cb)
}

pub fn listen(node: &Arc<Engine>, callback: Callback) -> Result<String> {
    let (local, offer) = {
        let st = node.state();
        (
            st.profile.id.clone(),
            st.profile.personal.offer.clone().context("pair_mismatch")?,
        )
    };
    ensure!(offer.expires > now(), "pair_expired");
    let tls =
        identity::invitation_server(&node.store, &local, &offer.credential.certificate, ALPN)?;
    let mut cfg = quinn::ServerConfig::with_crypto(Arc::new(QuicServerConfig::try_from(tls)?));
    cfg.transport_config(Arc::new(transport()))
        .max_incoming(8)
        .incoming_buffer_size(16384)
        .incoming_buffer_size_total(65536);
    let sockets = if node.identity.get().is_none() {
        direct::invitation_endpoints(node)
    } else {
        callback.sockets
    };
    ensure!(!sockets.is_empty(), "no_candidates");
    let session = Exchange::new(
        node,
        offer.expires,
        Role::Host {
            sockets: sockets.clone(),
            incoming: None,
        },
    );
    let ticket = session.ticket.clone();
    let stop = session.stop.clone();
    node.state().exchange = Some(session);
    if let Some((socket, addr)) = callback.keep {
        let stop = stop.clone();
        tokio::spawn(async move {
            loop {
                tokio::select! {
                    _=stop.cancelled()=>return,
                    _=sleep(Duration::from_secs(15))=>crate::stun::indicate(&socket,addr)
                }
            }
        });
    }
    let context = Arc::new(ContextIn {
        node: node.clone(),
        ticket: ticket.clone(),
        local,
        offer,
        budget: Arc::new(Semaphore::new(4)),
        stop,
        config: Arc::new(cfg),
    });
    for socket in sockets {
        socket.set_server_config(Some((*context.config).clone()));
        tokio::spawn(context.clone().accept(socket));
    }
    Ok(ticket)
}

struct ContextIn {
    node: Arc<Engine>,
    ticket: String,
    local: String,
    offer: Pending,
    budget: Arc<Semaphore>,
    stop: CancellationToken,
    config: Arc<quinn::ServerConfig>,
}
impl ContextIn {
    async fn accept(self: Arc<Self>, socket: Endpoint) {
        loop {
            let incoming = tokio::select! {
                biased;
                _=self.stop.cancelled()=>return,
                next=socket.accept()=>match next {Some(v)=>v, None=>return},
            };
            if self.stop.is_cancelled() || self.offer.expires <= now() {
                incoming.ignore();
                return;
            }
            if !incoming.remote_address_validated() {
                let _ = incoming.retry();
                continue;
            }
            let Ok(permit) = self.budget.clone().try_acquire_owned() else {
                incoming.ignore();
                continue;
            };
            let owner = self.clone();
            tokio::spawn(async move {
                let _permit = permit;
                let _ = owner.receive(incoming).await;
            });
        }
    }

    async fn read(
        &self,
        incoming: quinn::Incoming,
    ) -> Result<(Connection, SendStream, String, String)> {
        let conn = incoming.accept_with(self.config.clone())?.await?;
        let (tx, mut rx) = conn.accept_bi().await?;
        // Prove access to this exact invitation before parsing certificates.
        let mut proof = [0u8; 64];
        rx.read_exact(&mut proof).await?;
        ensure!(
            bool::from(proof.ct_eq(self.offer.hash.as_bytes())),
            "pair_mismatch"
        );
        let document = String::from_utf8(rx.read_to_end(16384).await?)?;
        let packet = Packet::open(&document)?;
        ensure!(self.offer.matches(&self.local, &packet), "pair_mismatch");
        Ok((conn, tx, document, packet.name))
    }

    async fn receive(&self, incoming: quinn::Incoming) -> Result<()> {
        let (conn, mut tx, document, name) = tokio::select! {
            _=self.stop.cancelled()=>return Ok(()),
            res=timeout(OPEN,self.read(incoming))=>res??,
        };
        let fp = digest(document.trim().as_bytes());
        let (decision, rx) = oneshot::channel();
        {
            let mut st = self.node.state();
            let session = st
                .exchange
                .as_mut()
                .filter(|s| s.matches(&self.ticket))
                .context("pair_expired")?;
            let Role::Host { incoming, .. } = &mut session.role else {
                bail!("pair_mismatch")
            };
            ensure!(incoming.is_none(), "control_busy");
            *incoming = Some(Incoming {
                name,
                fingerprint: fp.clone(),
                document,
                remote: conn.remote_address(),
                decision,
            });
        }
        let waiting = async {
            tx.write_all(&[RECEIVED]).await?;
            let approve = tokio::select! {
                reply=rx=>reply.unwrap_or(false),
                _=conn.closed()=>return Ok::<_,anyhow::Error>(()),
            };
            tx.write_all(&[if approve { ACCEPTED } else { DECLINED }])
                .await?;
            tx.finish()?;
            let _ = timeout(Duration::from_secs(2), tx.stopped()).await;
            Ok(())
        }
        .await;
        // A scanner can leave before the user decides. Release that single
        // slot without invalidating the still-visible invitation.
        let mut st = self.node.state();
        if let Some(s) = &mut st.exchange
            && s.matches(&self.ticket)
            && let Role::Host { incoming, .. } = &mut s.role
            && incoming.as_ref().is_some_and(|r| r.fingerprint == fp)
        {
            *incoming = None;
        }
        waiting
    }
}

// Once the scanner has inspected the invitation, build the same response as
// file pairing on a private profile copy. Nothing is saved on this path.
pub async fn send(
    node: &Arc<Engine>,
    mut sandbox: Profile,
    document: &str,
    fingerprint: &str,
    fixed: Vec<SocketAddr>,
) -> Result<Value> {
    let offer = Packet::open(document)?;
    ensure!(
        offer.kind == "offer" && digest(document.trim().as_bytes()) == fingerprint,
        "pair_mismatch"
    );
    let (reply, _, _) = import(node, &mut sandbox, document, fingerprint, fixed).await?;
    let mut book = sandbox.personal.pair.take().context("pair_mismatch")?;
    let grant = book.peers.remove(&offer.sender).context("pair_mismatch")?;
    let response = reply["document"]
        .as_str()
        .context("pair_mismatch")?
        .to_owned();
    let fp = reply["fingerprint"]
        .as_str()
        .context("pair_mismatch")?
        .to_owned();
    ensure!(offer.expires > now(), "pair_expired");
    let budget = REACH.min(Duration::from_secs(offer.expires.saturating_sub(now())));
    let exchange = Exchange::new(
        node,
        offer.expires,
        Role::Scanner(Box::new(Draft {
            peer: offer.sender.clone(),
            remote: offer.network.clone(),
            credential: book.credential,
            grant,
            name: offer.name.clone(),
            reply,
            phase: "sending",
            deadline: Instant::now() + budget,
            round: 1,
        })),
    );
    let ticket = exchange.ticket.clone();
    let stop = exchange.stop.clone();
    node.state().exchange = Some(exchange);
    let output =
        json!({"ticket":ticket,"fingerprint":fp,"name":offer.name,"expires":offer.expires});
    dispatch(
        node.clone(),
        ticket,
        offer,
        fingerprint.to_owned(),
        response,
        fp,
        stop,
    );
    Ok(output)
}

fn dispatch(
    node: Arc<Engine>,
    ticket: String,
    offer: Packet,
    proof: String,
    response: String,
    fp: String,
    stop: CancellationToken,
) {
    tokio::spawn(async move {
        let outcome = tokio::select! {
            _=stop.cancelled()=>return,
            outcome=deliver(&node,&ticket,&offer,&proof,&response)=>outcome,
        };
        match outcome {
            Ok(true) => {
                if set_phase(&node, &ticket, "accepted")
                    && api::execute(
                        &node,
                        Action::PairFinish {
                            ticket: ticket.clone(),
                            fingerprint: fp,
                            manual: false,
                        },
                    )
                    .await
                    .is_err()
                {
                    set_phase(&node, &ticket, "saveFailed");
                }
            }
            Ok(false) => {
                set_phase(&node, &ticket, "declined");
            }
            Err(e) => {
                let phase = match crate::engine::reason(&e) {
                    "identity_mismatch" | "peer_tls" | "invalid_pair" | "peer_protocol" => {
                        "invalid"
                    }
                    _ => "unreachable",
                };
                set_phase(&node, &ticket, phase);
            }
        }
    });
}

fn set_phase(node: &Engine, ticket: &str, phase: &'static str) -> bool {
    let mut st = node.state();
    if let Some(s) = &mut st.exchange
        && s.matches(ticket)
        && s.expires > now()
        && let Role::Scanner(d) = &mut s.role
    {
        // A lost decision is not an undelivered request. Keep it distinct
        // from old peers without a listener and never offer a manual commit.
        d.phase = if phase == "unreachable" && d.phase == "waiting" {
            "lost"
        } else {
            phase
        };
        true
    } else {
        false
    }
}

async fn open(
    ep: Endpoint,
    addr: SocketAddr,
    offer: &Packet,
    cfg: &quinn::ClientConfig,
    delay: Duration,
) -> Result<Connection> {
    sleep(delay).await;
    let opening = ep
        .connect_with(cfg.clone(), addr, PEER_NAME)
        .context("direct_unreachable")?;
    let c = match timeout(OPEN, opening).await {
        Ok(Ok(c)) => c,
        Err(_) | Ok(Err(quinn::ConnectionError::TimedOut | quinn::ConnectionError::Reset)) => {
            bail!("direct_unreachable")
        }
        Ok(Err(_)) => bail!("peer_tls"),
    };
    ensure!(
        direct::peer_id(&c).context("peer_tls")? == offer.sender,
        "identity_mismatch"
    );
    Ok(c)
}

async fn connect(
    node: &Engine,
    offer: &Packet,
    cfg: &quinn::ClientConfig,
    mut alternate: bool,
) -> Result<Connection> {
    let sockets = direct::invitation_clients(node);
    let local = local_ips(node);
    let mut attempts = FuturesUnordered::new();
    let mut fallback = None;
    let destinations = offer.return_addresses();
    for (i, &addr) in destinations.iter().take(8).enumerate() {
        if !direct::allowed(addr, local.iter().flatten().any(|ip| ip.is_loopback())) {
            continue;
        }
        let Some(ep) = sockets
            .iter()
            .find(|ep| ep.local_addr().is_ok_and(|a| a.is_ipv6() == addr.is_ipv6()))
        else {
            continue;
        };
        if addr.port() == ep.local_addr()?.port()
            && (addr.ip().is_loopback() || local.contains(&Some(addr.ip())))
        {
            continue;
        }
        attempts.push(open(
            ep.clone(),
            addr,
            offer,
            cfg,
            Duration::from_millis(i as u64 * 45),
        ));
        if alternate && crate::stun::refresh::public(addr) {
            alternate = false;
            // Only after the user asks to send a request. Try the exact
            // signed invitation address once more from a clean source.
            // Ordinary LAN and IPv6 successes allocate no extra socket.
            fallback = Some(addr);
        }
    }
    let mut fallback_timer = Box::pin(sleep(Duration::from_millis(650)));
    let mut invalid = None;
    while !attempts.is_empty() || fallback.is_some() {
        let result = tokio::select! {
            biased;
            Some(result)=attempts.next(), if !attempts.is_empty()=>result,
            _=&mut fallback_timer,if fallback.is_some()=>{
                if let Some(addr)=fallback.take()
                    && let Some(ep)=direct::alternate_invitation_client(node) {
                    attempts.push(open(ep,addr,offer,cfg,Duration::ZERO));
                }
                continue;
            }
        };
        match result {
            Ok(c) => return Ok(c),
            Err(e) if crate::engine::reason(&e) == "direct_unreachable" => {}
            Err(e) => invalid = Some(e),
        }
    }
    Err(invalid.unwrap_or_else(|| anyhow::anyhow!("direct_unreachable")))
}

// Retry only the QUIC handshake, not a delivered response or a user decision.
// The scanner always keeps the original signed document and fingerprint.
async fn reach(node: &Engine, ticket: &str, offer: &Packet) -> Result<Connection> {
    let cred = offer.credential.as_ref().context("invalid_pair")?;
    let tls = identity::client_for(&cred.issuer, ALPN)?;
    let mut cfg = quinn::ClientConfig::new(Arc::new(QuicClientConfig::try_from(tls)?));
    let mut params = transport();
    params.keep_alive_interval(Some(Duration::from_secs(5)));
    cfg.transport_config(Arc::new(params));
    let mut round = 0;
    loop {
        round += 1;
        {
            let mut st = node.state();
            let session = st
                .exchange
                .as_mut()
                .filter(|x| x.matches(ticket) && x.expires > now())
                .context("pair_expired")?;
            let Role::Scanner(d) = &mut session.role else {
                bail!("pair_mismatch")
            };
            d.round = round;
        }
        match connect(node, offer, &cfg, round == 1).await {
            Err(e) if crate::engine::reason(&e) == "direct_unreachable" => {
                sleep(Duration::from_millis((round as u64 * 300).min(1500))).await;
            }
            other => return other,
        }
    }
}

async fn deliver(
    node: &Engine,
    ticket: &str,
    offer: &Packet,
    proof: &str,
    document: &str,
) -> Result<bool> {
    let (conn, mut rx) = timeout(REACH, async {
        let conn = reach(node, ticket, offer).await?;
        ensure!(set_phase(node, ticket, "delivering"), "pair_expired");
        let (mut tx, mut rx) = conn.open_bi().await?;
        tx.write_all(proof.as_bytes()).await?;
        tx.write_all(document.as_bytes()).await?;
        tx.finish()?;
        let mut ack = [0u8; 1];
        rx.read_exact(&mut ack).await?;
        ensure!(ack == [RECEIVED], "invalid_pair");
        Ok::<(Connection, RecvStream), anyhow::Error>((conn, rx))
    })
    .await??;
    ensure!(set_phase(node, ticket, "waiting"), "pair_expired");
    let decision = rx.read_to_end(1).await?;
    conn.close(0u32.into(), b"done");
    match decision.as_slice() {
        [ACCEPTED] => Ok(true),
        [DECLINED] => Ok(false),
        _ => bail!("invalid_pair"),
    }
}

// Revalidate the exact reviewed transcript under the ordinary mutation lock.
// Manual fallback deliberately keeps the original file/QR import semantics.
pub async fn finish(
    node: &Engine,
    p: &mut Profile,
    ticket: &str,
    fp: &str,
    manual: bool,
) -> Result<(Value, Arc<Identity>)> {
    super::can_pair(node, p)?;
    let (document, remote) = {
        let st = node.state();
        let exchange = st
            .exchange
            .as_ref()
            .filter(|s| s.matches(ticket))
            .context("pair_mismatch")?;
        ensure!(exchange.expires > now(), "pair_expired");
        match &exchange.role {
            Role::Host {
                incoming: Some(r), ..
            } if !manual && fp == r.fingerprint => (r.document.clone(), r.remote),
            Role::Scanner(d) if d.reply["fingerprint"] == fp => {
                ensure!(
                    matches!(d.phase, "accepted" | "saveFailed")
                        || manual && d.phase == "unreachable",
                    "pair_mismatch"
                );
                let result = if manual {
                    d.reply.clone()
                } else {
                    json!({"kind":"paired","id":d.peer,"until":d.grant.until})
                };
                let (peer, name, credential, remote, grant) = (
                    d.peer.clone(),
                    d.name.clone(),
                    d.credential.clone(),
                    d.remote.clone(),
                    d.grant.clone(),
                );
                drop(st);
                let id = super::install(node, p, peer, name, credential, remote, grant)?;
                return Ok((result, id));
            }
            _ => bail!("pair_mismatch"),
        }
    };
    let (output, id, _) = import(node, p, &document, fp, vec![]).await?;
    // A scanner behind a NAT may have no public candidate in its QR. Only
    // use the observed mapping after the user approved the signed reply.
    if let Some(pair) = p
        .personal
        .pair
        .as_mut()
        .and_then(|b| b.peers.get_mut(output["id"].as_str()?))
        && direct::allowed(remote, false)
        && !pair.hints.udp.contains(&remote)
    {
        pair.hints.udp.insert(0, remote);
        pair.hints.udp.truncate(8);
    }
    Ok((output, id.context("invalid_pair")?))
}
