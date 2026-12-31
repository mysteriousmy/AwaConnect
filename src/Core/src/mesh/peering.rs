//! Optional shortcuts between members of ONE live virtual network. A second
//! UDP socket keeps guest certificates out of the normal device trust store.
//! Closing the publisher's lease destroys the shortcut and its credentials.
//! Failure is local to this optimization; the normal IP pump stays active.
use super::{Adapter, Filter, Members, Scope, Writer};
use crate::{
    direct::{self, Handshake},
    engine::{Engine, State},
    flow::Session,
    fragments,
    model::{MAX_ROUTES, PEER_NAME, Protocol, id, is_hex},
};
use anyhow::{Context, Result, bail, ensure};
use bytes::Bytes;
use futures_util::{StreamExt, stream::FuturesUnordered};
use quinn::{Connection, Endpoint, crypto::rustls::QuicClientConfig};
use serde::{Deserialize, Serialize};
use std::{
    collections::BTreeMap,
    net::{Ipv4Addr, SocketAddr, UdpSocket},
    sync::{Arc, Mutex, Weak, atomic::Ordering::Relaxed},
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    time::{sleep, timeout},
};

pub(crate) const ALPN: &[u8] = b"awaconnect-introduce/1";
const LEASE: Duration = Duration::from_secs(5);
const OPEN: Duration = Duration::from_secs(4);
const LIMIT: usize = 128 * 1024;
const MAX_LINKS: usize = 8;

#[derive(Default)]
pub struct Paths {
    registered: Mutex<Option<Registration>>,
    links: Mutex<BTreeMap<Ipv4Addr, Leg>>,
}

struct Registration {
    connection: Connection,
    grant: Weak<Session>,
    ticket: String,
}

struct Leg {
    conn: Connection,
    grant: Weak<Session>,
    heard: Instant,
    sequence: u32,
}
impl Leg {
    fn live(&self) -> bool {
        self.heard.elapsed() < Duration::from_secs(3)
            && self.conn.close_reason().is_none()
            && self.grant.upgrade().is_some_and(|s| s.valid())
    }
    fn send(&mut self, p: &[u8]) -> bool {
        if !self.live() {
            return false;
        }
        let capacity = self.conn.max_datagram_size().unwrap_or(0);
        // send_datagram evicts older frames when its buffer fills. Check the
        // entire packet before committing any fragment. The caller can still
        // use the group owner's route when the shortcut is congested.
        let required = if p.len() <= capacity {
            p.len()
        } else {
            p.len() + p.len().div_ceil(fragments::CHUNK) * fragments::HEADER
        };
        if self.conn.datagram_send_buffer_space() < required {
            return false;
        }
        if p.len() <= capacity {
            return self.conn.send_datagram(Bytes::copy_from_slice(p)).is_ok();
        }
        if capacity < fragments::CHUNK + fragments::HEADER {
            return false;
        }
        self.sequence = self.sequence.wrapping_add(1);
        for part in 0..p.len().div_ceil(fragments::CHUNK) {
            let frame = fragments::encode(&[0; 16], self.sequence, p, part);
            if self.conn.send_datagram(frame.freeze().slice(16..)).is_err() {
                return false;
            }
        }
        true
    }
}
impl Paths {
    pub fn active(&self) -> Vec<Ipv4Addr> {
        self.links
            .lock()
            .unwrap()
            .iter()
            .filter_map(|(ip, l)| l.live().then_some(*ip))
            .collect()
    }
    pub fn try_direct(&self, ip: Ipv4Addr, p: &[u8]) -> bool {
        self.links
            .lock()
            .unwrap()
            .get_mut(&ip)
            .is_some_and(|link| link.send(p))
    }
}
impl Writer {
    pub fn prefer_direct(&self) -> bool {
        !self.publish
            && self
                .filter
                .network
                .members
                .as_ref()
                .is_some_and(Members::direct)
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Member {
    device: String,
    ip: Ipv4Addr,
    endpoint: SocketAddr,
    issuer: String,
    ticket: String,
}

struct Registered<'a>(&'a Adapter, usize);
impl Drop for Registered<'_> {
    fn drop(&mut self) {
        let mut slot = self.0.paths.registered.lock().unwrap();
        if slot
            .as_ref()
            .is_some_and(|r| r.connection.stable_id() == self.1)
        {
            *slot = None;
        }
    }
}

fn roster(st: &State, owner: &Adapter, members: &Members) -> Vec<Member> {
    let mut result = Vec::new();
    for a in st.adapters.values() {
        let n = &a.plan.network;
        if !a.plan.publish
            || a.plan.id == owner.plan.id
            || a.stop.is_cancelled()
            || !n.members.as_ref().is_some_and(|m| members.same_group(m))
        {
            continue;
        }
        let slot = a.paths.registered.lock().unwrap();
        let Some(reg) = slot.as_ref() else { continue };
        if reg.connection.close_reason().is_some()
            || !reg.grant.upgrade().is_some_and(|s| s.valid())
        {
            continue;
        }
        let peer = &a.plan.peer;
        let Some(issuer) = st
            .profile
            .personal
            .paired(peer)
            .map(|g| &g.issuer)
            .or_else(|| st.profile.center.as_ref().map(|c| &c.issuer))
        else {
            continue;
        };
        // Never forward a guest-supplied destination. Use only the socket
        // observed by the publisher on the mutually authenticated channel.
        result.push(Member {
            device: peer.clone(),
            ip: n.client,
            endpoint: reg.connection.remote_address(),
            issuer: issuer.clone(),
            ticket: reg.ticket.clone(),
        });
    }
    result.sort_unstable_by_key(|m| m.ip);
    result
}

pub async fn broker(node: &Engine, conn: &Connection, peer: &str) -> Result<()> {
    let (mut tx, mut rx) = timeout(OPEN, conn.accept_bi()).await??;
    let mut sid = [0; 16];
    timeout(OPEN, rx.read_exact(&mut sid)).await??;
    let (session, adapter) = {
        let st = node.state();
        let session = st
            .sessions
            .get(&hex::encode(sid))
            .context("forbidden")?
            .clone();
        ensure!(
            session.peer == peer
                && !session.outgoing
                && session.protocol == Protocol::Ip
                && session.valid()
                && session.quic_active(),
            "forbidden"
        );
        let a = st
            .adapters
            .get(&session.route)
            .context("forbidden")?
            .clone();
        ensure!(a.plan.publish && a.plan.peer == peer, "forbidden");
        (session, a)
    };
    let members = adapter
        .plan
        .network
        .members
        .as_ref()
        .filter(|m| m.direct())
        .context("forbidden")?;
    let ticket = id(16);
    {
        let mut slot = adapter.paths.registered.lock().unwrap();
        ensure!(
            slot.as_ref()
                .is_none_or(|r| r.connection.close_reason().is_some()
                    || !r.grant.upgrade().is_some_and(|s| s.valid())),
            "control_busy"
        );
        *slot = Some(Registration {
            connection: conn.clone(),
            grant: Arc::downgrade(&session),
            ticket: ticket.clone(),
        });
    }
    let _registered = Registered(&adapter, conn.stable_id());
    timeout(OPEN, tx.write_all(ticket.as_bytes())).await??;
    let mut previous = None;
    let mut tick = tokio::time::interval(Duration::from_millis(900));
    loop {
        tokio::select! {
            _=session.stop.cancelled()=>return Ok(()),
            _=adapter.stop.cancelled()=>return Ok(()),
            _=conn.closed()=>return Ok(()),
            _=tick.tick()=>{}
        }
        ensure!(session.valid() && session.quic_active(), "forbidden");
        let next = roster(&node.state(), &adapter, members);
        let data = if previous.as_ref() == Some(&next) {
            Vec::new()
        } else {
            let bytes = serde_json::to_vec(&next)?;
            previous = Some(next);
            bytes
        };
        ensure!(data.len() <= LIMIT, "capacity");
        timeout(OPEN, async {
            tx.write_u32(data.len() as u32).await?;
            if !data.is_empty() {
                tx.write_all(&data).await?;
            }
            Ok::<(), anyhow::Error>(())
        })
        .await??;
    }
}

async fn directory(rx: &mut quinn::RecvStream) -> Result<Vec<Member>> {
    loop {
        let count = timeout(LEASE, rx.read_u32()).await?? as usize;
        if count == 0 {
            continue;
        }
        ensure!(count <= LIMIT, "capacity");
        let mut bytes = vec![0; count];
        timeout(OPEN, rx.read_exact(&mut bytes)).await??;
        let list: Vec<Member> = serde_json::from_slice(&bytes)?;
        ensure!(list.len() < MAX_ROUTES, "invalid_network");
        return Ok(list);
    }
}

// A round owns the server, pending handshakes and live paths. A new roster
// (including revocation) cannot leave behind an earlier direct connection.
struct Round<'a>(&'a Adapter, &'a Endpoint);
impl Drop for Round<'_> {
    fn drop(&mut self) {
        self.1.set_server_config(None);
        let mut links = self.0.paths.links.lock().unwrap();
        for leg in links.values() {
            leg.conn.close(0u32.into(), b"group changed");
        }
        links.clear();
    }
}
pub async fn watch(
    node: &Engine,
    grant: &Session,
    primary: &Connection,
) -> std::convert::Infallible {
    let mut backoff = 1;
    loop {
        let start = Instant::now();
        if grant.valid() {
            let _ = coordinate(node, grant, primary).await;
        }
        if start.elapsed() > Duration::from_secs(10) {
            backoff = 1;
        }
        sleep(Duration::from_secs(backoff)).await;
        backoff = (backoff * 2).min(30);
    }
}

async fn coordinate(node: &Engine, grant: &Session, primary: &Connection) -> Result<()> {
    let (adapter, session, realm) = {
        let st = node.state();
        let session = st.sessions.get(&grant.sid).context("forbidden")?.clone();
        let adapter = st.adapters.get(&grant.route).context("forbidden")?.clone();
        let realm = st
            .profile
            .network_for(&grant.peer)
            .context("not_ready")?
            .to_owned();
        (adapter, session, realm)
    };
    let n = &adapter.plan.network;
    let members = n
        .members
        .as_ref()
        .filter(|m| m.direct())
        .context("forbidden")?;
    let primary = primary.remote_address();
    let (udp, io) = direct::invitation_socket(primary.is_ipv6())?;
    let endpoint = io.endpoint;
    let identity = node.identity.get().context("not_ready")?;
    let mut tls = (*identity.client).clone();
    tls.alpn_protocols = vec![ALPN.to_vec()];
    let secure = quinn::ClientConfig::new(Arc::new(QuicClientConfig::try_from(tls)?));
    let control = timeout(OPEN, endpoint.connect_with(secure, primary, PEER_NAME)?).await??;
    ensure!(
        direct::peer_id(&control)? == grant.peer,
        "identity_mismatch"
    );
    let (mut tx, mut rx) = timeout(OPEN, control.open_bi()).await??;
    timeout(OPEN, tx.write_all(&hex::decode(&grant.sid)?)).await??;
    let mut ticket = [0; 32];
    timeout(OPEN, rx.read_exact(&mut ticket)).await??;
    let ticket = std::str::from_utf8(&ticket)?;
    ensure!(is_hex(ticket, 32), "invalid_network");
    let mut next = directory(&mut rx).await?;
    loop {
        let mut peers = BTreeMap::new();
        for target in next {
            ensure!(
                is_hex(&target.device, 64)
                    && is_hex(&target.ticket, 32)
                    && target.device != adapter.plan.device
                    && target.device != grant.peer
                    && target.issuer.len() <= 8192
                    && target.ip != n.client
                    && members.contains(n.host, target.ip)
                    && super::address(&realm, &target.device) == target.ip
                    && (!n.kind.dual()
                        || members.v6_owner(n.host, super::Plan::ipv6(&target.device, target.ip))
                            == Some(target.ip)),
                "invalid_network"
            );
            if target.endpoint.is_ipv6() != primary.is_ipv6()
                || !direct::allowed(target.endpoint, false)
                || !direct::internal(primary.ip()) && direct::internal(target.endpoint.ip())
            {
                continue;
            }
            ensure!(peers.insert(target.ip, target).is_none(), "invalid_network");
        }
        // Bound the number of handshakes even for a 64-device group.
        // The same circular ordering selects both sides of each pair.
        if peers.len() > MAX_LINKS {
            let mut ips: Vec<_> = peers.keys().copied().collect();
            ips.push(n.client);
            ips.sort_unstable();
            let me = ips.binary_search(&n.client).unwrap();
            peers.retain(|ip, _| {
                let delta = ips.binary_search(ip).unwrap().abs_diff(me);
                delta.min(ips.len() - delta) <= MAX_LINKS / 2
            });
        }
        let links = Group {
            node,
            adapter: &adapter,
            grant: &session,
            endpoint: &endpoint,
            udp: &udp,
            ticket,
            peers,
        };
        tokio::select! {
            biased;
            _=control.closed()=>bail!("disconnected"),
            result=directory(&mut rx)=>next=result?,
            result=links.run()=>return result
        }
    }
}

struct Group<'a> {
    node: &'a Engine,
    adapter: &'a Adapter,
    grant: &'a Arc<Session>,
    endpoint: &'a Endpoint,
    udp: &'a UdpSocket,
    ticket: &'a str,
    peers: BTreeMap<Ipv4Addr, Member>,
}
impl Group<'_> {
    async fn run(&self) -> Result<()> {
        if self.peers.is_empty() {
            return std::future::pending().await;
        }
        let _guard = Round(self.adapter, self.endpoint);
        let identity = self
            .node
            .identity
            .get()
            .context("not_ready")?
            .member_only(self.peers.values().map(|m| m.issuer.as_str()))?;
        let cfg = Handshake::new(&identity, self.node.opts.congestion)?;
        self.endpoint.set_server_config(Some(cfg.server));
        let mut outgoing = FuturesUnordered::new();
        let mut incoming = FuturesUnordered::new();
        for target in self.peers.values() {
            outgoing.push(self.dial(target, &cfg.clients[0]));
        }
        loop {
            tokio::select! {
                Some(pending)=self.endpoint.accept()=>{
                    if incoming.len()>=MAX_LINKS+2 || !self.peers.values().any(|peer|peer.endpoint.ip()==pending.remote_address().ip()) {
                        pending.ignore(); continue
                    }
                    incoming.push(self.accept(pending));
                }
                Some(_)=incoming.next()=>{},
                Some(_)=outgoing.next()=>{},
            }
        }
    }

    async fn dial(&self, target: &Member, client: &quinn::ClientConfig) {
        // Both sides open the NAT binding. One deterministic initiator keeps
        // concurrent handshakes from replacing a healthy path in both directions.
        let mut delay = 1;
        loop {
            if !self.grant.valid() {
                return;
            }
            let connected = self
                .adapter
                .paths
                .links
                .lock()
                .unwrap()
                .get(&target.ip)
                .is_some_and(Leg::live);
            if !connected {
                let _ = self.udp.send_to(&[0], target.endpoint);
                if self.adapter.plan.local() < target.ip {
                    let opened = timeout(OPEN, async {
                        let conn = self
                            .endpoint
                            .connect_with(client.clone(), target.endpoint, PEER_NAME)?
                            .await?;
                        ensure!(
                            direct::peer_id(&conn)? == target.device,
                            "identity_mismatch"
                        );
                        let (mut tx, mut rx) = conn.open_bi().await?;
                        tx.write_all(target.ticket.as_bytes()).await?;
                        tx.write_all(self.ticket.as_bytes()).await?;
                        tx.finish()?;
                        let mut ok = [1; 1];
                        rx.read_exact(&mut ok).await?;
                        ensure!(ok == [0], "forbidden");
                        Ok::<_, anyhow::Error>(conn)
                    })
                    .await;
                    if let Ok(Ok(conn)) = opened {
                        delay = 1;
                        let _ = self.communicate(target.ip, conn).await;
                    }
                }
                delay = (delay * 2).min(30);
            } else {
                delay = 2
            }
            sleep(Duration::from_secs(delay)).await;
        }
    }

    async fn accept(&self, incoming: quinn::Incoming) -> Result<()> {
        let (ip, conn) = timeout(OPEN, async {
            let conn = incoming.await?;
            let peer = direct::peer_id(&conn)?;
            let target = self
                .peers
                .values()
                .find(|p| p.device == peer && p.endpoint.ip() == conn.remote_address().ip())
                .context("forbidden")?;
            ensure!(target.ip < self.adapter.plan.local(), "forbidden");
            let (mut tx, mut rx) = conn.accept_bi().await?;
            let mut proof = [0; 64];
            rx.read_exact(&mut proof).await?;
            ensure!(
                &proof[..32] == self.ticket.as_bytes()
                    && &proof[32..] == target.ticket.as_bytes()
                    && !self
                        .adapter
                        .paths
                        .links
                        .lock()
                        .unwrap()
                        .get(&target.ip)
                        .is_some_and(Leg::live),
                "forbidden"
            );
            tx.write_all(&[0]).await?;
            tx.finish()?;
            Ok::<_, anyhow::Error>((target.ip, conn))
        })
        .await??;
        self.communicate(ip, conn).await
    }

    async fn communicate(&self, ip: Ipv4Addr, conn: Connection) -> Result<()> {
        let paths = &self.adapter.paths;
        let weak = Arc::downgrade(self.grant);
        let mut heartbeat = tokio::time::interval(Duration::from_secs(1));
        let mut fragments = fragments::Reassembly::default();
        let filter = Filter::new(&self.adapter.plan);
        let key = conn.stable_id();
        struct Active<'a>(&'a Paths, Ipv4Addr, usize);
        impl Drop for Active<'_> {
            fn drop(&mut self) {
                let mut peers = self.0.links.lock().unwrap();
                if peers
                    .get(&self.1)
                    .is_some_and(|l| l.conn.stable_id() == self.2)
                    && let Some(leg) = peers.remove(&self.1)
                {
                    leg.conn.close(0u32.into(), b"ended");
                }
            }
        }
        {
            let mut links = paths.links.lock().unwrap();
            ensure!(self.grant.valid() && !links.contains_key(&ip), "forbidden");
            links.insert(
                ip,
                Leg {
                    conn: conn.clone(),
                    grant: weak.clone(),
                    heard: Instant::now(),
                    sequence: 0,
                },
            );
        }
        let _active = Active(paths, ip, key);
        loop {
            tokio::select! {
                _=heartbeat.tick()=>{
                    ensure!(paths.links.lock().unwrap().get(&ip).is_some_and(Leg::live),"disconnected");
                    fragments.expire(Instant::now());
                    // Serialize the heartbeat with whole-packet admission.
                    let links = paths.links.lock().unwrap();
                    if links.contains_key(&ip) && conn.datagram_send_buffer_space() > 0 {
                        conn.send_datagram(Bytes::from_static(&[0xff]))?;
                    }
                }
                frame=conn.read_datagram()=>{
                    let frame=frame?;
                    ensure!(self.grant.valid(),"forbidden");
                    if let Some(path)=paths.links.lock().unwrap().get_mut(&ip){path.heard=Instant::now();}
                    if frame.as_ref()==[0xff]{continue}
                    let data=match frame.first(){
                        Some(1|2)=>match fragments.receive(frame,Instant::now()){
                            Ok(Some(b))=>b,
                            Ok(None)=>continue,
                            Err(())=>bail!("invalid_network"),
                        },
                        _=>frame
                    };
                    // Even an authenticated member may only send packets from
                    // its assigned virtual IP to our own virtual IP. No relay,
                    // catalog, service stream or group broadcast is accepted.
                    ensure!(filter.classify(false,&data)==Some(Scope::Member(ip)),"forbidden");
                    match self.adapter.to_os.try_reserve(){
                        Ok(permit)=>{
                            self.node.totals.received.fetch_add(data.len() as u64,Relaxed);
                            permit.send((weak.clone(),data.to_vec(),None));
                        }
                        Err(reason)=>self.node.totals.udp_drops.record(reason.into())
                    }
                }
            }
        }
    }
}
