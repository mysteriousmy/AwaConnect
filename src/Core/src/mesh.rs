//! A point-to-point adapter is a separate, explicit local grant. Enrollment,
//! importing a descriptor or even an authenticated offer cannot bring up a NIC.
use crate::{
    engine::{DatagramDrop, Engine, State},
    flow::Session,
    model::*,
    pump::{self, PendingPacket, Port},
};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Serialize};
use std::{
    net::{Ipv4Addr, Ipv6Addr, SocketAddr},
    str::FromStr,
    sync::{Arc, Mutex, Weak},
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    sync::mpsc,
};
use tokio_util::sync::CancellationToken;

pub(crate) mod alias;
mod members;
pub use members::Members;
mod fragments;
mod packet;
mod routing;
pub use routing::Routing;
pub type Aliases = std::collections::BTreeMap<Prefix, Prefix>;
pub(crate) mod peering;
pub(crate) use packet::{Budget, Filter, Replies, Scope, checksum, internet};
#[cfg(target_os = "linux")]
pub(crate) use packet::{SPECIAL, mac};

pub const MAX_FRAME: usize = 1500 + 14;
pub const fn default_mtu() -> u16 {
    1420
}
pub(crate) fn standard_mtu(mtu: &u16) -> bool {
    *mtu == default_mtu()
}

/// Do not combine a subnet grant with multicast, Ethernet or an exit.
#[derive(Clone, Copy, Debug, Default, Serialize, Deserialize, PartialEq, Eq, clap::ValueEnum)]
#[repr(u8)]
#[serde(rename_all = "lowercase")]
pub enum Kind {
    #[default]
    Classic = 0,
    Dual = 1,
    Discovery = 2,
    Bridge = 3,
    Exit = 4,
}
impl Kind {
    pub fn dual(self) -> bool {
        matches!(self, Self::Dual | Self::Discovery)
    }
    pub fn name(self) -> &'static str {
        match self {
            Self::Classic => "classic",
            Self::Dual => "dual",
            Self::Discovery => "discovery",
            Self::Bridge => "bridge",
            Self::Exit => "exit",
        }
    }
    pub(crate) fn classic(&self) -> bool {
        *self == Self::Classic
    }
}

pub fn marker() -> SocketAddr {
    SocketAddr::from(([127, 0, 0, 1], 0))
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(try_from = "String", into = "String")]
pub struct Prefix {
    pub base: Ipv4Addr,
    pub bits: u8,
}
impl FromStr for Prefix {
    type Err = &'static str;
    fn from_str(value: &str) -> std::result::Result<Self, Self::Err> {
        let (address, bits) = value.split_once('/').ok_or("invalid_subnet")?;
        let base: Ipv4Addr = address.parse().map_err(|_| "invalid_subnet")?;
        let bits: u8 = bits.parse().map_err(|_| "invalid_subnet")?;
        let prefix = Self { base, bits };
        if !(16..=32).contains(&bits)
            || !base.is_private()
            || (u32::from(base) & prefix.mask()) != u32::from(base)
            || !prefix.last().is_private()
            || prefix.to_string() != value
        {
            return Err("invalid_subnet");
        }
        Ok(prefix)
    }
}
impl TryFrom<String> for Prefix {
    type Error = &'static str;
    fn try_from(v: String) -> std::result::Result<Self, Self::Error> {
        v.parse()
    }
}
impl From<Prefix> for String {
    fn from(v: Prefix) -> Self {
        v.to_string()
    }
}
impl std::fmt::Display for Prefix {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}/{}", self.base, self.bits)
    }
}
impl Prefix {
    fn mask(self) -> u32 {
        u32::MAX << (32 - self.bits)
    }
    pub fn last(self) -> Ipv4Addr {
        (u32::from(self.base) | !self.mask()).into()
    }
    pub fn contains(self, ip: Ipv4Addr) -> bool {
        u32::from(ip) & self.mask() == u32::from(self.base)
    }
    pub(crate) fn usable(self, ip: Ipv4Addr) -> bool {
        self.contains(ip) && (self.bits >= 31 || ip != self.base && ip != self.last())
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Network {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub members: Option<Members>,
    pub host: Ipv4Addr,
    pub client: Ipv4Addr,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub subnet: Option<Prefix>,
    #[serde(default, skip_serializing_if = "Routing::empty")]
    pub routing: Routing,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub mesh: bool,
    #[serde(default, skip_serializing_if = "Kind::classic")]
    pub kind: Kind,
    #[serde(default = "default_mtu", skip_serializing_if = "standard_mtu")]
    pub mtu: u16,
}

/// Names and enrollment order may change. The network and both SPKI pins are
/// stable across restarts and certificate renewals. Only /32 routes are used.
pub fn address(instance: &str, id: &str) -> Ipv4Addr {
    use aws_lc_rs::digest::{SHA256, digest};
    let net = digest(&SHA256, instance.as_bytes());
    let host = digest(&SHA256, format!("awa-ip1/{instance}/{id}").as_bytes());
    Ipv4Addr::new(
        10,
        64 + net.as_ref()[0] % 96,
        host.as_ref()[0],
        1 + host.as_ref()[1] % 254,
    )
}
impl Network {
    pub fn new(host: Option<Ipv4Addr>, subnet: Option<Prefix>, mapping: &str) -> Result<Self> {
        let hash = hex::decode(&mapping[..6])?;
        let host = host.unwrap_or(Ipv4Addr::new(
            10,
            192 + (hash[0] % 32),
            hash[1],
            (hash[2] & 252) | 1,
        ));
        let client = Ipv4Addr::from(u32::from(host).wrapping_add(1));
        let n = Self {
            host,
            client,
            subnet,
            routing: Routing::default(),
            mesh: false,
            kind: Kind::Classic,
            members: None,
            mtu: default_mtu(),
        };
        ensure!(n.valid(), "invalid_network");
        Ok(n)
    }
    pub fn group(instance: &str, owner: &str, guest: &str, subnet: Option<Prefix>) -> Self {
        Self {
            host: address(instance, owner),
            client: address(instance, guest),
            mesh: true,
            kind: Kind::Classic,
            members: None,
            mtu: default_mtu(),
            subnet,
            routing: Routing::default(),
        }
    }
    pub fn bound(&self, instance: &str, owner: &str, guest: &str) -> bool {
        !self.mesh
            || (self.host == address(instance, owner) && self.client == address(instance, guest))
    }
    pub fn with_options(mut self, kind: Kind, mtu: u16) -> Result<Self> {
        self.kind = kind;
        self.mtu = mtu;
        ensure!(self.valid(), "invalid_network");
        Ok(self)
    }
    pub fn extended(&self) -> bool {
        !self.routing.empty()
            || self.members.is_some()
            || !self.kind.classic()
            || !standard_mtu(&self.mtu)
    }
    // Only links that own the full segment have a directed broadcast.
    // Multi-peer links use disjoint /32 routes, never a synthetic LAN.
    pub fn segment(&self) -> Option<Prefix> {
        let bits = match self.kind {
            Kind::Bridge => 28,
            Kind::Discovery if !self.mesh => 30,
            _ => return None,
        };
        Some(Prefix {
            base: (self.host.to_bits() & (u32::MAX << (32 - bits))).into(),
            bits,
        })
    }
    pub fn valid(&self) -> bool {
        let host = self.host.octets();
        let client = self.client.octets();
        self.members.as_ref().is_none_or(|m| m.valid(self))
            && (1280..=1500).contains(&self.mtu)
            && (self.subnet.is_none() || self.kind.classic())
            && (!self.mesh || !matches!(self.kind, Kind::Bridge | Kind::Exit))
            && (self.kind != Kind::Bridge || host[3] % 16 == 1)
            && host[0] == 10
            && (if self.mesh {
                host[..2] == client[..2]
                    && (64..160).contains(&host[1])
                    && self.host != self.client
                    && [host[3], client[3]].iter().all(|v| (1..=254).contains(v))
            } else {
                host[3] % 4 == 1 && u32::from(self.client) == u32::from(self.host) + 1
            })
            && self.routing.valid(self.subnet)
            && self
                .subnets()
                .all(|s| !s.contains(self.host) && !s.contains(self.client))
    }
    /// The old 13-byte declaration is unchanged for a classic link. Bit 6
    /// commits both endpoints to the exact profile and MTU before activation.
    /// No target address can be supplied by a remote packet or catalog entry.
    pub fn declaration(&self) -> Vec<u8> {
        let mut data = vec![0u8; if self.extended() { 16 } else { 13 }];
        data[..4].copy_from_slice(&self.host.octets());
        data[4..8].copy_from_slice(&self.client.octets());
        if let Some(net) = self.subnet {
            data[8..12].copy_from_slice(&net.base.octets());
            data[12] = net.bits;
        }
        if self.mesh {
            data[12] |= 128;
        }
        if self.extended() {
            data[12] |= 64;
            data[13] = self.kind as u8;
            data[14..].copy_from_slice(&self.mtu.to_be_bytes());
            if !self.routing.empty() {
                data[13] |= 64;
                data.extend_from_slice(&self.routing.commitment());
            } else if let Some(m) = &self.members {
                data[13] |= 128;
                data.extend_from_slice(
                    &aws_lc_rs::digest::digest(&aws_lc_rs::digest::SHA256, m.wire().as_bytes())
                        .as_ref()[..16],
                );
            }
        }
        data
    }
    #[cfg(test)]
    fn packet(&self, from_client: bool, p: &[u8]) -> bool {
        Filter::classic(self.clone())
            .classify(from_client, p)
            .is_some()
    }
}

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq, Debug)]
#[serde(deny_unknown_fields)]
pub struct Plan {
    pub id: String,
    pub device: String,
    pub peer: String,
    pub revision: u32,
    pub publish: bool,
    pub network: Network,
    /// Local-only. Pinned in the reviewed adapter plan, absent from peer traffic.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub alias: Option<Prefix>,
    #[serde(default, skip_serializing_if = "Aliases::is_empty")]
    pub aliases: Aliases,
}
impl Plan {
    #[cfg(not(target_os = "android"))]
    pub fn gateway(&self) -> bool {
        self.publish && self.network.subnet.is_some()
    }
    pub fn local(&self) -> Ipv4Addr {
        if self.publish {
            self.network.host
        } else {
            self.network.client
        }
    }
    pub fn remote(&self) -> Ipv4Addr {
        if self.publish {
            self.network.client
        } else {
            self.network.host
        }
    }
    // Per-device ULA. Use the first 40 bits of the SPKI digest as the
    // global ID and the approved IPv4 address to distinguish its adapters.
    fn ipv6(id: &str, ip: Ipv4Addr) -> Ipv6Addr {
        let mut bytes = [0; 16];
        bytes[0] = 0xfd;
        hex::decode_to_slice(&id[..10], &mut bytes[1..6]).expect("validated device ID");
        bytes[12..].copy_from_slice(&ip.octets());
        bytes.into()
    }
    pub fn local6(&self) -> Option<Ipv6Addr> {
        self.network
            .kind
            .dual()
            .then(|| Self::ipv6(&self.device, self.local()))
    }
    pub fn remote6(&self) -> Option<Ipv6Addr> {
        self.network
            .kind
            .dual()
            .then(|| Self::ipv6(&self.peer, self.remote()))
    }
    pub fn mtu(plans: &[Self]) -> u16 {
        plans
            .iter()
            .map(|p| p.network.mtu)
            .min()
            .unwrap_or_else(default_mtu)
    }
    pub fn read(p: &Profile, id: &str) -> Result<Self> {
        let device = p.id.clone();
        if let Some(s) = p.services.iter().find(|s| s.id == id) {
            let network = s.network.clone().context("invalid_network")?;
            let peer = s.allow.first().context("not_trusted")?;
            ensure!(
                s.allow.len() == 1 && s.permits(peer, Protocol::Ip, s.revision),
                "forbidden"
            );
            return Ok(Self {
                id: id.into(),
                device,
                peer: peer.clone(),
                revision: s.revision,
                publish: true,
                aliases: Aliases::default(),
                alias: None,
                network,
            });
        }
        let a = p
            .accesses
            .iter()
            .find(|a| a.id == id && a.enabled)
            .context("unknown_route")?;
        let network = a.share.network.clone().context("invalid_network")?;
        Ok(Self {
            id: id.into(),
            device,
            peer: a.share.peer.clone(),
            revision: a.share.revision,
            publish: false,
            alias: a.alias,
            aliases: a.aliases.clone(),
            network,
        })
    }
    /// No subnet-only guest gets a route or packet permission to the gateway host.
    #[cfg(any(not(target_os = "android"), test))]
    pub fn host_route(&self) -> bool {
        self.publish
            || self.network.kind != Kind::Exit
                && (!self.network.mesh || self.network.subnet.is_none())
    }
    pub fn group(p: &Profile, first: &Plan) -> Result<Vec<Self>> {
        let mut plans = vec![first.clone()];
        if first.network.mesh {
            for id in p
                .services
                .iter()
                .map(|s| &s.id)
                .chain(p.accesses.iter().map(|a| &a.id))
            {
                if *id != first.id
                    && let Ok(plan) = Self::read(p, id)
                    && plan.network.mesh
                {
                    plans.push(plan);
                }
            }
        }
        Self::check(&plans)?;
        Ok(plans)
    }
    /// The unprivileged agent AND the privileged worker check this independently.
    pub fn check(plans: &[Self]) -> Result<()> {
        ensure!(
            !plans.is_empty() && plans.len() <= MAX_ROUTES,
            "invalid_network"
        );
        ensure!(
            plans
                .iter()
                .map(|p| p.network.subnets().count())
                .sum::<usize>()
                <= 256,
            "too_many_subnets"
        );
        for (i, a) in plans.iter().enumerate() {
            ensure!(
                (!a.publish || a.alias.is_none() && a.aliases.is_empty())
                    && a.network.valid_aliases(a.alias, &a.aliases),
                "invalid_alias"
            );
            ensure!(
                is_hex(&a.id, 32)
                    && is_hex(&a.device, 64)
                    && is_hex(&a.peer, 64)
                    && a.peer != a.device
                    && a.revision > 0
                    && a.network.valid()
                    && a.network
                        .members
                        .as_ref()
                        .is_none_or(|m| !a.network.kind.dual()
                            || m.v6_owner(
                                a.network.host,
                                Self::ipv6(
                                    if a.publish { &a.peer } else { &a.device },
                                    a.network.client
                                )
                            ) == Some(a.network.client))
                    && (plans.len() == 1 || a.network.mesh)
                    && a.local() == plans[0].local()
                    && a.device == plans[0].device,
                "invalid_network"
            );
            for b in &plans[..i] {
                ensure!(
                    a.id != b.id && (a.remote() != b.remote() || a.peer == b.peer),
                    "address_collision"
                );
                // At most one host link and one explicitly scoped subnet per peer.
                if a.peer == b.peer {
                    ensure!(
                        a.network.subnet.is_some() != b.network.subnet.is_some(),
                        "subnet_overlap"
                    );
                }
                for (x, y) in [(a, b), (b, a)] {
                    for (ip, _) in x.member_routes() {
                        ensure!(
                            ip != y.remote()
                                && !y.member_routes().any(|(other, _)| ip == other)
                                && y.local_subnets().all(|s| !s.contains(ip)),
                            "subnet_overlap"
                        );
                    }
                    for s in x.local_subnets() {
                        ensure!(!s.contains(y.remote()), "subnet_overlap");
                        for t in y.local_subnets() {
                            ensure!(
                                x.publish && y.publish
                                    || (!s.contains(t.base) && !t.contains(s.base)),
                                "subnet_overlap"
                            );
                        }
                    }
                }
            }
        }
        Ok(())
    }
    #[cfg(not(target_os = "android"))]
    pub fn overlaps6(&self, base: Ipv6Addr, bits: u8) -> bool {
        (1..=128).contains(&bits)
            && self
                .local6()
                .into_iter()
                .chain(self.routes6())
                .any(|ip| (ip.to_bits() ^ base.to_bits()) >> (128 - bits) == 0)
    }
    // Android checks LinkProperties before asking VpnService to create the TUN.
    #[cfg(any(not(target_os = "android"), test))]
    pub fn overlaps(&self, base: Ipv4Addr, bits: u8) -> bool {
        if bits == 0 || bits > 32 {
            return false;
        }
        let mask = u32::MAX << (32 - bits);
        let lo = u32::from(base) & mask;
        let hi = lo | !mask;
        self.network
            .segment()
            .is_some_and(|s| lo <= u32::from(s.last()) && hi >= u32::from(s.base))
            || (lo..=hi).contains(&u32::from(self.local()))
            || self.host_route() && (lo..=hi).contains(&u32::from(self.remote()))
            || self
                .member_routes()
                .any(|(ip, _)| (lo..=hi).contains(&ip.to_bits()))
            || !self.publish
                && self
                    .local_subnets()
                    .any(|s| lo <= u32::from(s.last()) && hi >= u32::from(s.base))
    }
}

// A complete IPv4 datagram may be much larger than a TUN frame. Keep an
// independent byte bound for assembled traffic. Ordinary non-fragmented frames
// use only the existing queue and never acquire the extra permit.
const ASSEMBLED_BYTES: usize = 256 * 1024;
type Packet = (
    Weak<Session>,
    Vec<u8>,
    Option<tokio::sync::OwnedSemaphorePermit>,
);
pub struct Writer {
    session: Weak<Session>,
    filter: Filter,
    budget: Mutex<Budget>,
    fragments: Mutex<fragments::Fragments>,
    publish: bool,
    tx: mpsc::Sender<Packet>,
    assembled: Arc<tokio::sync::Semaphore>,
}
impl Writer {
    pub fn submit(&self, node: &Engine, s: &Session, p: &[u8]) -> Result<(), DatagramDrop> {
        if !s.valid() {
            return Err(DatagramDrop::Closed);
        }
        match self.filter.classify(self.publish, p) {
            None => return Err(DatagramDrop::Closed),
            Some(Scope::Fragment) => {
                let Some(data) = self.fragments.lock().unwrap().accept(p) else {
                    return Ok(());
                };
                if !self.filter.assembled(self.publish, &data) {
                    return Err(DatagramDrop::Closed);
                }
                let bytes = self
                    .assembled
                    .clone()
                    .try_acquire_many_owned(data.len() as u32)
                    .map_err(|_| DatagramDrop::Capacity)?;
                self.tx
                    .try_reserve()?
                    .send((self.session.clone(), data, Some(bytes)));
                return Ok(());
            }
            Some(Scope::Group | Scope::Feedback) if !self.budget.lock().unwrap().allow() => {
                return Err(DatagramDrop::Capacity);
            }
            Some(Scope::Member(dst)) if self.publish => return self.forward(node, s, Some(dst), p),
            Some(Scope::Group) if self.publish && self.filter.network.members.is_some() => {
                // Deliver one copy to the host too. Only explicitly enabled
                // discovery frames can be fanned out within this roster.
                let _ = self.forward(node, s, None, p);
            }
            _ => {}
        }
        let slot = self.tx.try_reserve()?;
        slot.send((self.session.clone(), p.to_vec(), None));
        Ok(())
    }
}
pub struct PacketPort {
    pub recv: mpsc::Receiver<PendingPacket>,
    pub send: Writer,
}
pub struct Adapter {
    pub plan: Plan,
    pub(super) paths: peering::Paths,
    pub stop: CancellationToken,
    ready: std::sync::atomic::AtomicBool,
    from_os: Mutex<Option<mpsc::Sender<PendingPacket>>>,
    to_os: mpsc::Sender<Packet>,
    assembled: Arc<tokio::sync::Semaphore>,
}
impl Adapter {
    pub fn ready(&self) -> bool {
        self.ready.load(std::sync::atomic::Ordering::Acquire)
    }
    pub fn port(&self) -> Result<Port> {
        let mut current = self.from_os.lock().unwrap();
        ensure!(
            !self.stop.is_cancelled() && current.as_ref().is_none_or(|tx| tx.is_closed()),
            "adapter_busy"
        );
        let (tx, recv) = mpsc::channel(DATAGRAM_QUEUE);
        *current = Some(tx);
        Ok(Port::Ip(Box::new(PacketPort {
            recv,
            send: Writer {
                session: Weak::new(),
                filter: Filter::new(&self.plan),
                budget: Mutex::new(Budget::new()),
                fragments: Default::default(),
                publish: self.plan.publish,
                tx: self.to_os.clone(),
                assembled: self.assembled.clone(),
            },
        })))
    }
}
impl PacketPort {
    pub fn declaration(&self) -> Vec<u8> {
        self.send.filter.network.declaration()
    }
    pub fn extended(&self) -> bool {
        self.send.filter.network.extended()
    }
    pub fn routed(&self) -> bool {
        !self.send.filter.network.routing.empty()
    }
    pub fn bind(&mut self, session: &Arc<Session>) {
        self.send.session = Arc::downgrade(session);
        if !self.send.publish && self.send.filter.network.kind == Kind::Exit {
            // The only origin of a zero length record on this local channel.
            // The packet filter rejects empty wire packets before queueing.
            if self
                .send
                .tx
                .try_send((self.send.session.clone(), Vec::new(), None))
                .is_err()
            {
                session.stop.cancel();
            }
        }
    }
}
pub fn detach(st: &mut State, id: &str) {
    if let Some(a) = st.adapters.remove(id) {
        a.stop.cancel();
        st.cancel_route(id);
        st.event("adapter_down", Some(id));
    }
}

async fn connect_loop(node: &Arc<Engine>, adapter: &Adapter) {
    if adapter.plan.publish {
        return std::future::pending().await;
    }
    let mut delay = 1;
    loop {
        let access = {
            let st = node.state();
            st.profile
                .accesses
                .iter()
                .find(|a| {
                    a.id == adapter.plan.id
                        && a.enabled
                        && (st.approved(&a.share.peer) || st.offline_peer(&a.share.peer))
                })
                .cloned()
        };
        if let Some(a) = access
            && let Ok(port) = adapter.port()
        {
            let then = std::time::Instant::now();
            if let Ok(stop) = crate::flow::start_local(node, &a, port) {
                stop.cancelled().await;
            }
            // A user-reviewed exit is transient. Closing its IPC removes the
            // policy as soon as the authenticated session goes away.
            if adapter.plan.network.kind == Kind::Exit {
                return;
            }
            if then.elapsed() >= Duration::from_secs(10) {
                delay = 1;
            }
        } else {
            delay = 1;
        }
        tokio::time::sleep(Duration::from_secs(delay)).await;
        delay = (delay * 2).min(8);
    }
}

pub async fn register(
    node: &Arc<Engine>,
    plan: Plan,
    mut io: impl AsyncReadExt + AsyncWriteExt + Unpin,
) -> Result<()> {
    let (tx, mut output) = mpsc::channel(64);
    let adapter = Arc::new(Adapter {
        plan: plan.clone(),
        paths: Default::default(),
        stop: CancellationToken::new(),
        ready: std::sync::atomic::AtomicBool::new(plan.publish || plan.network.kind != Kind::Exit),
        from_os: Mutex::new(None),
        to_os: tx,
        assembled: Arc::new(tokio::sync::Semaphore::new(ASSEMBLED_BYTES)),
    });
    {
        let mut st = node.state();
        ensure!(Plan::read(&st.profile, &plan.id)? == plan, "config_changed");
        ensure!(!st.adapters.contains_key(&plan.id), "adapter_busy");
        st.adapters.insert(plan.id.clone(), adapter.clone());
        st.event("adapter_up", Some(&plan.id));
    }
    let transfer = async {
        io.write_u8(0).await?;
        let (mut reader, mut writer) = tokio::io::split(io);
        let read = async {
            let mut buf = [0u8; MAX_FRAME];
            let filter = Filter::new(&plan);
            let mut budget = Budget::new();
            loop {
                let n = reader.read_u16().await? as usize;
                if n == 0 && !adapter.ready() {
                    adapter
                        .ready
                        .store(true, std::sync::atomic::Ordering::Release);
                    continue;
                }
                ensure!(n > 0 && n <= MAX_FRAME, "invalid_network");
                reader.read_exact(&mut buf[..n]).await?;
                match filter.classify(!plan.publish, &buf[..n]) {
                    None => continue,
                    Some(Scope::Member(_)) if plan.publish => continue,
                    Some(Scope::Member(target)) if adapter.paths.try_direct(target, &buf[..n]) => {
                        node.totals
                            .sent
                            .fetch_add(n as u64, std::sync::atomic::Ordering::Relaxed);
                        continue;
                    }
                    Some(Scope::Group | Scope::Feedback) if !budget.allow() => continue,
                    _ => {}
                }
                let current = adapter.from_os.lock().unwrap();
                if let Some(tx) = current.as_ref()
                    && let Err(why) = pump::enqueue(tx, &buf[..n])
                {
                    node.totals.udp_drops.record(why);
                }
            }
        };
        let write = async {
            while let Some((session, packet, _bytes)) = output.recv().await {
                if !session.upgrade().is_some_and(|s| s.valid()) {
                    continue;
                }
                writer.write_u16(packet.len() as u16).await?;
                writer.write_all(&packet).await?;
            }
            Ok::<(), anyhow::Error>(())
        };
        tokio::select! {v=read=>v,v=write=>v}
    };
    // Do not keep a route or NAT rule alive past its local authorization,
    // even while no peer is online. A transient offline peer may reconnect.
    let invalidated = async {
        loop {
            tokio::time::sleep(Duration::from_secs(1)).await;
            let st = node.state();
            if st.phase == "revoked"
                || st
                    .profile
                    .center
                    .as_ref()
                    .map_or_else(|| !st.offline_peer(&plan.peer), |m| m.expires <= now())
                || !st.profile.trusted.contains_key(&plan.peer)
                || (st.online() && !st.members.contains_key(&plan.peer))
                || !Plan::read(&st.profile, &plan.id).is_ok_and(|p| p == plan)
            {
                break;
            }
        }
    };
    let result = tokio::select! {
        biased;
        _=invalidated=>Ok(()),
        _=adapter.stop.cancelled()=>Ok(()),
        _=node.shutdown.cancelled()=>Ok(()),
        r=transfer=>r,
        _=connect_loop(node,&adapter)=>Ok(()),
    };
    let mut st = node.state();
    if st
        .adapters
        .get(&plan.id)
        .is_some_and(|a| Arc::ptr_eq(a, &adapter))
    {
        detach(&mut st, &plan.id);
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ip_packets_require_granted_source_destination_protocol_and_length() {
        let net = Network::new(
            Some("10.213.4.1".parse().unwrap()),
            Some("192.168.55.0/24".parse().unwrap()),
            "123456",
        )
        .unwrap();
        let frame = |src: Ipv4Addr, dst: Ipv4Addr, protocol: u8, flags: u8| {
            let mut p = [0u8; 28];
            p[0] = 0x45;
            p[3] = 28;
            p[6] = flags;
            p[8] = 64;
            p[9] = protocol;
            p[20] = 8;
            p[25] = 8;
            p[12..16].copy_from_slice(&src.octets());
            p[16..20].copy_from_slice(&dst.octets());
            let sum = p[..20]
                .as_chunks::<2>()
                .0
                .iter()
                .map(|a| u16::from_be_bytes([a[0], a[1]]) as u32)
                .sum::<u32>();
            let folded = ((sum & 65535) + (sum >> 16)) as u16;
            p[10..12].copy_from_slice(&(!folded).to_be_bytes());
            p
        };
        let nas = "192.168.55.20".parse().unwrap();
        let datagram = frame(net.client, nas, 17, 0x40);
        assert!(net.packet(true, &datagram));
        assert!(!net.packet(false, &datagram));
        assert!(net.packet(false, &frame(nas, net.client, 17, 0)));
        assert!(net.packet(true, &frame(net.client, net.host, 1, 0)));
        assert!(!net.packet(true, &frame(net.host, nas, 17, 0)));
        assert!(!net.packet(true, &frame(net.client, Ipv4Addr::LOCALHOST, 17, 0)));
        assert!(!net.packet(true, &frame(net.client, net.subnet.unwrap().last(), 17, 0)));
        assert!(!net.packet(true, &frame(net.client, nas, 17, 0x20)));
        assert!(!net.packet(true, &frame(net.client, nas, 47, 0)));
        assert!(!net.packet(true, &datagram[..27]));
        let mut broken = datagram;
        broken[25] = 9;
        assert!(!net.packet(true, &broken));
    }
    #[test]
    fn prefixes_and_conflicts() {
        for bad in [
            "0.0.0.0/0",
            "8.8.8.8/32",
            "10.0.0.0/8",
            "192.168.0.6/24",
            "127.0.0.0/16",
            "192.168.0.0/33",
            "169.254.1.1/32",
        ] {
            assert!(bad.parse::<Prefix>().is_err());
        }
        let subnet = Some("192.168.41.0/24".parse().unwrap());
        let network = Network::new(None, subnet, "123456").unwrap();
        let plan = Plan {
            id: id(16),
            alias: None,
            aliases: Default::default(),
            peer: id(32),
            device: id(32),
            network,
            publish: false,
            revision: 1,
        };
        assert!(plan.overlaps([192, 168, 41, 7].into(), 32));
        assert!(plan.overlaps([192, 168, 0, 0].into(), 16));
        assert!(plan.overlaps(plan.network.host, 32));
        assert!(!plan.overlaps([192, 168, 40, 0].into(), 24));
        assert!(!plan.overlaps([0, 0, 0, 0].into(), 0));
    }
}
