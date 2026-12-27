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
    net::{Ipv4Addr, SocketAddr},
    str::FromStr,
    sync::{Arc, Mutex, Weak},
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    sync::mpsc,
};
use tokio_util::sync::CancellationToken;

pub const MTU: usize = 1420;
pub fn marker() -> SocketAddr {
    SocketAddr::from(([127, 0, 0, 1], 0))
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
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
    fn usable(self, ip: Ipv4Addr) -> bool {
        self.contains(ip) && (self.bits >= 31 || ip != self.base && ip != self.last())
    }
}

#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Network {
    pub host: Ipv4Addr,
    pub client: Ipv4Addr,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub subnet: Option<Prefix>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub mesh: bool,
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
            mesh: false,
        };
        ensure!(n.valid(), "invalid_network");
        Ok(n)
    }
    pub fn group(instance: &str, owner: &str, guest: &str, subnet: Option<Prefix>) -> Self {
        Self {
            host: address(instance, owner),
            client: address(instance, guest),
            mesh: true,
            subnet,
        }
    }
    pub fn bound(self, instance: &str, owner: &str, guest: &str) -> bool {
        !self.mesh || self == Self::group(instance, owner, guest, self.subnet)
    }
    pub fn valid(self) -> bool {
        let host = self.host.octets();
        let client = self.client.octets();
        host[0] == 10
            && (if self.mesh {
                host[..2] == client[..2]
                    && (64..160).contains(&host[1])
                    && self.host != self.client
                    && [host[3], client[3]].iter().all(|v| (1..=254).contains(v))
            } else {
                host[3] % 4 == 1 && u32::from(self.client) == u32::from(self.host) + 1
            })
            && self
                .subnet
                .is_none_or(|s| !s.contains(self.host) && !s.contains(self.client))
    }
    /// Fixed-width address declaration inside the authenticated IP stream.
    /// No target address can be supplied by a remote packet or catalog entry.
    pub fn declaration(self) -> [u8; 13] {
        let mut data = [0u8; 13];
        data[..4].copy_from_slice(&self.host.octets());
        data[4..8].copy_from_slice(&self.client.octets());
        if let Some(net) = self.subnet {
            data[8..12].copy_from_slice(&net.base.octets());
            data[12] = net.bits;
        }
        if self.mesh {
            data[12] |= 128;
        }
        data
    }
    /// Accept only complete IPv4 frames with no IP options, fragments or tunnels.
    /// A network endpoint may never impersonate another client or route arbitrary IPs.
    pub fn packet(self, from_client: bool, p: &[u8]) -> bool {
        if !(20..=MTU).contains(&p.len())
            || p[0] != 0x45
            || u16::from_be_bytes([p[2], p[3]]) as usize != p.len()
            || p[6] & 0xbf != 0
            || p[7] != 0
            || p[8] == 0
        {
            return false;
        }
        let src = Ipv4Addr::from(<[u8; 4]>::try_from(&p[12..16]).unwrap());
        let dst = Ipv4Addr::from(<[u8; 4]>::try_from(&p[16..20]).unwrap());
        let (client, server) = if from_client { (src, dst) } else { (dst, src) };
        if client != self.client
            || ((server != self.host || self.mesh && self.subnet.is_some())
                && !self.subnet.is_some_and(|s| s.usable(server)))
        {
            return false;
        }
        let sum = p[..20]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|w| u32::from(u16::from_be_bytes([w[0], w[1]])))
            .sum::<u32>();
        let sum = (sum >> 16) + (sum & 65535);
        if (sum >> 16) + (sum & 65535) != 65535 {
            return false;
        }
        match p[9] {
            1 => p.len() >= 28 && matches!(p[20], 0 | 8) && p[21] == 0,
            6 => {
                p.len() >= 40
                    && (5..).contains(&(p[32] >> 4))
                    && 20 + usize::from(p[32] >> 4) * 4 <= p.len()
            }
            17 => p.len() >= 28 && u16::from_be_bytes([p[24], p[25]]) as usize == p.len() - 20,
            _ => false,
        }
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
}
impl Plan {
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
    pub fn read(p: &Profile, id: &str) -> Result<Self> {
        let device = p.id.clone();
        if let Some(s) = p.services.iter().find(|s| s.id == id) {
            let network = s.network.context("invalid_network")?;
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
                network,
            });
        }
        let a = p
            .accesses
            .iter()
            .find(|a| a.id == id && a.enabled)
            .context("unknown_route")?;
        let network = a.share.network.context("invalid_network")?;
        Ok(Self {
            id: id.into(),
            device,
            peer: a.share.peer.clone(),
            revision: a.share.revision,
            publish: false,
            network,
        })
    }
    /// No subnet-only guest gets a route or packet permission to the gateway host.
    #[cfg(not(target_os = "android"))]
    pub fn host_route(&self) -> bool {
        self.publish || !self.network.mesh || self.network.subnet.is_none()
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
        for (i, a) in plans.iter().enumerate() {
            ensure!(
                is_hex(&a.id, 32)
                    && is_hex(&a.device, 64)
                    && is_hex(&a.peer, 64)
                    && a.peer != a.device
                    && a.revision > 0
                    && a.network.valid()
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
                    if let Some(s) = x.network.subnet {
                        ensure!(!s.contains(y.remote()), "subnet_overlap");
                        if let Some(t) = y.network.subnet {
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
    // Android checks LinkProperties before asking VpnService to create the TUN.
    #[cfg(any(not(target_os = "android"), test))]
    pub fn overlaps(&self, base: Ipv4Addr, bits: u8) -> bool {
        if bits == 0 || bits > 32 {
            return false;
        }
        let mask = u32::MAX << (32 - bits);
        let lo = u32::from(base) & mask;
        let hi = lo | !mask;
        (lo..=hi).contains(&u32::from(self.local()))
            || (lo..=hi).contains(&u32::from(self.remote()))
            || !self.publish
                && self
                    .network
                    .subnet
                    .is_some_and(|s| lo <= u32::from(s.last()) && hi >= u32::from(s.base))
    }
}

type Packet = (Weak<Session>, Vec<u8>);
pub struct Writer {
    session: Weak<Session>,
    network: Network,
    publish: bool,
    tx: mpsc::Sender<Packet>,
}
impl Writer {
    pub fn submit(&self, s: &Session, p: &[u8]) -> Result<(), DatagramDrop> {
        if !s.valid() || !self.network.packet(self.publish, p) {
            return Err(DatagramDrop::Closed);
        }
        let slot = self.tx.try_reserve()?;
        slot.send((self.session.clone(), p.to_vec()));
        Ok(())
    }
}
pub struct PacketPort {
    pub recv: mpsc::Receiver<PendingPacket>,
    pub send: Writer,
}
pub struct Adapter {
    pub plan: Plan,
    pub stop: CancellationToken,
    from_os: Mutex<Option<mpsc::Sender<PendingPacket>>>,
    to_os: mpsc::Sender<Packet>,
}
impl Adapter {
    pub fn port(&self) -> Result<Port> {
        let mut current = self.from_os.lock().unwrap();
        ensure!(
            !self.stop.is_cancelled() && current.as_ref().is_none_or(|tx| tx.is_closed()),
            "adapter_busy"
        );
        let (tx, recv) = mpsc::channel(DATAGRAM_QUEUE);
        *current = Some(tx);
        Ok(Port::Ip(PacketPort {
            recv,
            send: Writer {
                session: Weak::new(),
                network: self.plan.network,
                publish: self.plan.publish,
                tx: self.to_os.clone(),
            },
        }))
    }
}
impl PacketPort {
    pub fn declaration(&self) -> [u8; 13] {
        self.send.network.declaration()
    }
    pub fn bind(&mut self, session: &Arc<Session>) {
        self.send.session = Arc::downgrade(session);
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
        stop: CancellationToken::new(),
        from_os: Mutex::new(None),
        to_os: tx,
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
            let mut buf = [0u8; MTU];
            loop {
                let n = reader.read_u16().await? as usize;
                ensure!(n <= MTU, "invalid_network");
                reader.read_exact(&mut buf[..n]).await?;
                if !plan.network.packet(!plan.publish, &buf[..n]) {
                    continue;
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
            while let Some((session, packet)) = output.recv().await {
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
            peer: id(32),
            device: id(32),
            network,
            publish: false,
            revision: 1,
        };
        assert!(plan.overlaps([192, 168, 41, 7].into(), 32));
        assert!(plan.overlaps([192, 168, 0, 0].into(), 16));
        assert!(plan.overlaps(network.host, 32));
        assert!(!plan.overlaps([192, 168, 40, 0].into(), 24));
        assert!(!plan.overlaps([0, 0, 0, 0].into(), 0));
    }
}
