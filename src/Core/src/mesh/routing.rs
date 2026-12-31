//! A LAN grant is a bounded, canonical set of disjoint private IPv4 prefixes.
//! The first stays in the legacy field. No route, alias or protocol is inferred
//! from a remote packet. Receiver aliases are deliberately outside this record.
use super::{Network, Prefix};
use anyhow::{Result, ensure};
use serde::{Deserialize, Serialize};
use std::{fmt, net::Ipv4Addr, str::FromStr};

pub const MAX_PREFIXES: usize = 64;

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(try_from = "String", into = "String")]
pub enum Protocols {
    #[default]
    Standard,
    All,
    Selected(Vec<u8>),
}

impl Protocols {
    pub fn standard(&self) -> bool {
        *self == Self::Standard
    }
    pub fn permits(&self, number: u8) -> bool {
        match self {
            Self::Standard => matches!(number, 1 | 6 | 17),
            Self::All => (1..=254).contains(&number),
            Self::Selected(numbers) => numbers.binary_search(&number).is_ok(),
        }
    }
}

impl FromStr for Protocols {
    type Err = &'static str;
    fn from_str(value: &str) -> Result<Self, Self::Err> {
        match value {
            "standard" => Ok(Self::Standard),
            "all" => Ok(Self::All),
            _ => {
                let mut numbers = Vec::new();
                for field in value.split(',') {
                    let number = field.parse::<u8>().map_err(|_| "invalid_protocols")?;
                    if !(1..=254).contains(&number)
                        || field != number.to_string()
                        || numbers.len() >= 32
                    {
                        return Err("invalid_protocols");
                    }
                    numbers.push(number);
                }
                numbers.sort_unstable();
                numbers.dedup();
                Ok(Self::Selected(numbers))
            }
        }
    }
}
impl TryFrom<String> for Protocols {
    type Error = &'static str;
    fn try_from(value: String) -> Result<Self, Self::Error> {
        value.parse()
    }
}
impl From<Protocols> for String {
    fn from(value: Protocols) -> Self {
        value.to_string()
    }
}
impl fmt::Display for Protocols {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Standard => f.write_str("standard"),
            Self::All => f.write_str("all"),
            Self::Selected(values) => {
                for (i, v) in values.iter().enumerate() {
                    if i != 0 {
                        f.write_str(",")?;
                    }
                    write!(f, "{v}")?;
                }
                Ok(())
            }
        }
    }
}

#[derive(Clone, Default, Debug, PartialEq, Eq, Serialize, Deserialize, clap::Args)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
pub struct Routing {
    /// Private IPv4 CIDRs, comma-separated. Can be used with or instead of --subnet.
    #[arg(long, value_delimiter = ',')]
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub routes: Vec<Prefix>,
    /// Keep the client's virtual IP. The LAN must route its /32 back via this gateway.
    #[arg(long)]
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub preserve_source: bool,
    /// standard, all, or an exact IPv4 protocol list such as 1,6,17,47. Custom lists require native routing.
    #[arg(long, default_value = "standard")]
    #[serde(default, skip_serializing_if = "Protocols::standard")]
    pub protocols: Protocols,
    /// Also let approved LAN hosts initiate connections to the virtual client.
    #[arg(long)]
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub allow_inbound: bool,
}
impl Routing {
    pub fn empty(&self) -> bool {
        self.routes.is_empty()
            && !self.preserve_source
            && !self.allow_inbound
            && self.protocols.standard()
    }
    pub fn normalize(&mut self, first: &mut Option<Prefix>) -> Result<()> {
        if let Some(net) = first.take() {
            self.routes.push(net);
        }
        self.routes.sort_unstable();
        self.routes.dedup();
        ensure!(self.routes.len() <= MAX_PREFIXES, "too_many_subnets");
        ensure!(
            self.routes.windows(2).all(|p| !p[0].overlaps(p[1])),
            "subnet_overlap"
        );
        if !self.routes.is_empty() {
            *first = Some(self.routes.remove(0));
        }
        ensure!(self.valid(*first), "invalid_routing");
        Ok(())
    }
    pub(super) fn valid(&self, first: Option<Prefix>) -> bool {
        let Some(mut previous) = first else {
            return self.empty();
        };
        if self.routes.len() >= MAX_PREFIXES
            || !self.preserve_source && (self.allow_inbound || !self.protocols.standard())
        {
            return false;
        }
        for &next in &self.routes {
            if next.base <= previous.last() {
                return false;
            }
            previous = next;
        }
        true
    }
    pub fn flags(&self) -> u8 {
        u8::from(self.preserve_source) | (u8::from(self.allow_inbound) << 1)
    }
    pub(super) fn commitment(&self) -> [u8; 16] {
        use aws_lc_rs::digest::{SHA256, digest};
        let mut bytes = Vec::with_capacity(8 + self.routes.len() * 5);
        bytes.extend_from_slice(b"awa-lan-1");
        bytes.extend([self.flags(), self.routes.len() as u8]);
        for route in &self.routes {
            bytes.extend(route.base.octets());
            bytes.push(route.bits);
        }
        bytes.extend(self.protocols.to_string().bytes());
        digest(&SHA256, &bytes).as_ref()[..16].try_into().unwrap()
    }
}

impl Network {
    pub fn with_routing(mut self, routing: Routing) -> Result<Self> {
        self.routing = routing;
        ensure!(self.valid(), "invalid_routing");
        Ok(self)
    }
    pub fn subnets(&self) -> impl Iterator<Item = Prefix> + '_ {
        self.subnet
            .into_iter()
            .chain(self.routing.routes.iter().copied())
    }
    pub fn lan_host(&self, ip: Ipv4Addr) -> bool {
        let Some(first) = self.subnet else {
            return false;
        };
        let routes = &self.routing.routes;
        let i = routes.partition_point(|prefix| prefix.base <= ip);
        (if i == 0 { first } else { routes[i - 1] }).usable(ip)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::mesh::Aliases;

    fn grant() -> Network {
        let mut net = Network::group(
            "test",
            "router",
            "tablet",
            Some("172.24.10.0/24".parse().unwrap()),
        );
        net.routing.routes = vec!["172.24.30.25/32".parse().unwrap()];
        net
    }

    #[test]
    fn canonicalizes_disjoint_ranges_and_limits_before_saving() {
        let mut network = grant();
        let extra = &mut network.routing.routes;
        extra.push("172.24.1.2/32".parse().unwrap());
        extra.push("172.24.1.2/32".parse().unwrap());
        assert!(!network.valid());
        network.routing.normalize(&mut network.subnet).unwrap();
        assert!(network.valid());
        assert_eq!(network.subnets().count(), 3);
        assert_eq!(network.subnet.unwrap().to_string(), "172.24.1.2/32");
        for last in [0, 1, 99, 255] {
            let ip = Ipv4Addr::new(172, 24, 10, last);
            assert_eq!(network.lan_host(ip), matches!(last, 1..=254));
        }
        assert!(network.lan_host(Ipv4Addr::new(172, 24, 30, 25)));
        assert!(!network.lan_host(Ipv4Addr::new(172, 24, 30, 26)));
        network
            .routing
            .routes
            .push("172.24.10.15/32".parse().unwrap());
        assert!(network.routing.normalize(&mut network.subnet).is_err());
        let mut first = None;
        network.routing.routes = (0..64)
            .map(|i| Prefix::host(Ipv4Addr::new(172, 24, 10, i)))
            .collect();
        network.routing.normalize(&mut first).unwrap();
        network
            .routing
            .routes
            .push(Prefix::host(Ipv4Addr::new(172, 24, 10, 64)));
        assert!(network.routing.normalize(&mut first).is_err());
    }

    #[test]
    fn declaration_binds_all_remote_policy_but_keeps_aliases_local() {
        let mut net = grant();
        let base = net.declaration();
        assert_eq!(base.len(), 32);
        assert_eq!(base[13], 64);
        assert_ne!(base[12] & 64, 0);
        net.routing.preserve_source = true;
        let native = net.declaration();
        assert_ne!(base, native);
        net.routing.allow_inbound = true;
        assert_ne!(native, net.declaration());
        net.routing.allow_inbound = false;
        net.routing.protocols = "47,6,17,1,47".parse().unwrap();
        assert_eq!(net.routing.protocols.to_string(), "1,6,17,47");
        assert_ne!(native, net.declaration());
        let before = net.declaration();
        net.routing.routes[0] = Prefix::host(Ipv4Addr::new(172, 24, 30, 26));
        assert_ne!(before, net.declaration());
        net.routing.preserve_source = false;
        assert!(!net.valid());
        net.routing.protocols = Protocols::Standard;
        net.routing.allow_inbound = true;
        assert!(!net.valid());
        for bad in ["", "0", "255", "1,6,", "00", "256", "1,+17", "1, 6"] {
            assert!(bad.parse::<Protocols>().is_err());
        }
    }

    #[test]
    fn reserved_aliases_block_conflicting_routes_and_stay_bound_to_real_prefixes() {
        let mut n = grant();
        let extra = n.routing.routes[0];
        let first = n.subnet.unwrap();
        let occupied = vec![extra];
        let (alias, saved) =
            crate::mesh::alias::assign(&n, occupied.clone(), None, None, None, &Aliases::default())
                .unwrap();
        assert!(alias.is_none());
        let local = saved[&extra];
        assert!(n.valid_aliases(alias, &saved));
        assert!(!n.valid_aliases(Some(first), &saved));
        assert!(!n.valid_aliases(Some("10.230.30.0/24".parse().unwrap()), &saved));
        let (_, changed) = crate::mesh::alias::assign(
            &n,
            occupied.clone(),
            Some(first),
            Some("auto"),
            None,
            &saved,
        )
        .unwrap();
        assert_eq!(saved, changed);
        assert_eq!(local.bits, 32);
        n.routing.protocols = Protocols::All;
        n.routing.preserve_source = true;
        assert!(!n.valid_aliases(alias, &saved));
        assert!(
            crate::mesh::alias::assign(&n, occupied, None, None, None, &Aliases::default())
                .is_err()
        );
    }
}
