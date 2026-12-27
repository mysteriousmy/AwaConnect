//! Explicit, publisher-scoped group. Only virtual destinations are shared,
//! never the names, full device keys, endpoint hints or grants of other guests.
use super::{Kind, Network, Plan, address};
use crate::model::{MAX_ROUTES, id, is_hex};
use anyhow::{Result, ensure};
use serde::{Deserialize, Serialize};
use std::{
    collections::BTreeSet,
    net::{Ipv4Addr, Ipv6Addr},
    sync::Arc,
};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(try_from = "String", into = "String")]
pub struct Members {
    // One random tag per publication, followed by sorted host suffixes
    // under the existing /16. Dual-stack entries also carry the ULA site ID.
    // This stays below the share and command line limits at 64 devices.
    wire: Arc<str>,
    entries: Arc<[Entry]>,
}
#[derive(Debug, Clone, PartialEq, Eq)]
struct Entry {
    suffix: u16,
    site: Option<[u8; 5]>,
}
impl TryFrom<String> for Members {
    type Error = &'static str;
    fn try_from(wire: String) -> Result<Self, Self::Error> {
        let mut parts = wire.split('.');
        let header = parts.next().unwrap_or("");
        if wire.len() > 33 + MAX_ROUTES * 15
            || !matches!(header.as_bytes().first(), Some(b'd' | b'r'))
            || !is_hex(&header[1..], 32)
        {
            return Err("invalid_network");
        }
        let mut entries: Vec<Entry> = Vec::new();
        for item in parts {
            if entries.len() >= MAX_ROUTES
                || !matches!(item.len(), 4 | 14)
                || !is_hex(item, item.len())
            {
                return Err("invalid_network");
            }
            let suffix = u16::from_str_radix(&item[..4], 16).map_err(|_| "invalid_network")?;
            let mut site = None;
            if item.len() == 14 {
                let mut bytes = [0; 5];
                hex::decode_to_slice(&item[4..], &mut bytes).map_err(|_| "invalid_network")?;
                site = Some(bytes);
            }
            if matches!(suffix as u8, 0 | 255)
                || entries
                    .last()
                    .is_some_and(|e| e.suffix >= suffix || site.is_some() != e.site.is_some())
            {
                return Err("invalid_network");
            }
            entries.push(Entry { suffix, site });
        }
        if entries.len() < 2 {
            return Err("invalid_network");
        }
        Ok(Self {
            wire: wire.into(),
            entries: entries.into(),
        })
    }
}
impl From<Members> for String {
    fn from(value: Members) -> String {
        value.wire.to_string()
    }
}

impl Members {
    pub fn new(instance: &str, peers: &BTreeSet<String>, kind: Kind, direct: bool) -> Result<Self> {
        ensure!((2..=MAX_ROUTES).contains(&peers.len()), "invalid_network");
        let mut entries: Vec<_> = peers
            .iter()
            .map(|peer| {
                let suffix = address(instance, peer).to_bits() as u16;
                let site = if kind.dual() { &peer[..10] } else { "" };
                format!("{suffix:04x}{site}")
            })
            .collect();
        entries.sort_unstable();
        format!(
            "{}{}.{}",
            if direct { "d" } else { "r" },
            id(16),
            entries.join(".")
        )
        .try_into()
        .map_err(|_| anyhow::anyhow!("address_collision"))
    }
    pub fn direct(&self) -> bool {
        self.wire.starts_with('d')
    }
    pub fn wire(&self) -> &str {
        &self.wire
    }
    pub fn same_group(&self, b: &Self) -> bool {
        Arc::ptr_eq(&self.wire, &b.wire) || self.wire == b.wire
    }
    pub fn valid(&self, n: &Network) -> bool {
        n.mesh
            && n.subnet.is_none()
            && self.entries[0].site.is_some() == n.kind.dual()
            && !self.contains(n.host, n.host)
            && self.contains(n.host, n.client)
    }
    fn lookup(&self, host: Ipv4Addr, ip: Ipv4Addr) -> Option<&Entry> {
        if host.to_bits() >> 16 != ip.to_bits() >> 16 {
            return None;
        }
        let i = self
            .entries
            .binary_search_by_key(&(ip.to_bits() as u16), |e| e.suffix)
            .ok()?;
        Some(&self.entries[i])
    }
    pub fn contains(&self, host: Ipv4Addr, ip: Ipv4Addr) -> bool {
        self.lookup(host, ip).is_some()
    }
    pub fn v6_owner(&self, host: Ipv4Addr, ip: Ipv6Addr) -> Option<Ipv4Addr> {
        let base = Ipv4Addr::from(ip.to_bits() as u32);
        let site = self.lookup(host, base)?.site?;
        (Self::v6(base, site) == ip).then_some(base)
    }
    fn v6(ip: Ipv4Addr, site: [u8; 5]) -> Ipv6Addr {
        let mut bytes = [0; 16];
        bytes[0] = 0xfd;
        bytes[1..6].copy_from_slice(&site);
        bytes[12..].copy_from_slice(&ip.octets());
        bytes.into()
    }
    pub fn destinations(
        &self,
        host: Ipv4Addr,
    ) -> impl Iterator<Item = (Ipv4Addr, Option<Ipv6Addr>)> + '_ {
        self.entries.iter().map(move |e| {
            let ip = Ipv4Addr::from(host.to_bits() & 0xffff0000 | u32::from(e.suffix));
            (ip, e.site.map(|site| Self::v6(ip, site)))
        })
    }
}

impl Plan {
    // Clients only install exact destinations. The publisher forwards in
    // memory and does not enable kernel forwarding for member traffic.
    pub fn member_routes(&self) -> impl Iterator<Item = (Ipv4Addr, Option<Ipv6Addr>)> + '_ {
        self.network
            .members
            .iter()
            .filter(|_| !self.publish)
            .flat_map(|m| m.destinations(self.network.host))
            .filter(|(ip, _)| *ip != self.network.client)
    }
    #[cfg(any(not(target_os = "android"), test))]
    pub fn routes6(&self) -> impl Iterator<Item = Ipv6Addr> + '_ {
        self.remote6()
            .into_iter()
            .chain(self.member_routes().filter_map(|(_, v6)| v6))
    }
}

use super::{Adapter, DatagramDrop, Engine, Session, Writer, pump};

impl Writer {
    // Incoming traffic has already passed the publishing edge's exact
    // assigned-source check. A transit packet must never reach the host TUN.
    pub(super) fn forward(
        &self,
        node: &Engine,
        source: &Session,
        target: Option<Ipv4Addr>,
        payload: &[u8],
    ) -> Result<(), DatagramDrop> {
        let n = &self.filter.network;
        let group = n.members.as_ref().ok_or(DatagramDrop::Closed)?;
        let mut frame = [0u8; 1500];
        let payload = if target.is_some() {
            let p = &mut frame[..payload.len()];
            p.copy_from_slice(payload);
            let ttl = if p[0] >> 4 == 4 { 8 } else { 7 };
            if p[ttl] <= 1 {
                return Err(DatagramDrop::Expired);
            }
            p[ttl] -= 1;
            if ttl == 8 {
                // Only the TTL word changed in the checked IPv4 header.
                let sum = u32::from(u16::from_be_bytes([p[10], p[11]])) + 0x100;
                p[10..12].copy_from_slice(&((sum + (sum >> 16)) as u16).to_be_bytes());
            }
            &p[..]
        } else {
            payload
        };
        let st = node.state();
        if !source.valid() || !st.adapters.contains_key(&source.route) {
            return Err(DatagramDrop::Closed);
        }
        let eligible = |a: &&Arc<Adapter>| {
            let other = &a.plan.network;
            a.plan.publish
                && other.client != n.client
                && other.host == n.host
                && other.mtu == n.mtu
                && other.kind == n.kind
                && !a.stop.is_cancelled()
                && target.is_none_or(|ip| other.client == ip)
                && other.members.as_ref().is_some_and(|m| group.same_group(m))
        };
        for other in st.adapters.values().filter(eligible) {
            let lock = other.from_os.lock().unwrap();
            let Some(tx) = lock.as_ref() else { continue };
            // The opposite pump applies the destination's live grant before
            // writing, including after queueing or transport backpressure.
            let result = pump::enqueue(tx, payload);
            if target.is_some() {
                return result;
            }
            if let Err(drop) = result {
                node.totals.udp_drops.record(drop)
            }
        }
        if target.is_none() {
            Ok(())
        } else {
            Err(DatagramDrop::Closed)
        }
    }
}
