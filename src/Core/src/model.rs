use anyhow::{Result, ensure};
use base64::{
    Engine as _,
    engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    net::{IpAddr, SocketAddr},
    time::{SystemTime, UNIX_EPOCH},
};
use zeroize::Zeroize;

pub const VERSION: u8 = 1;
pub const MAX_ROUTES: usize = 64;
pub const MAX_FLOWS: usize = if cfg!(target_pointer_width = "32") {
    64
} else {
    256
};
pub const MAX_DATAGRAM: usize = 16_384;
pub const DATAGRAM_QUEUE: usize = if cfg!(target_pointer_width = "32") {
    64
} else {
    128
};
pub const MAX_TIMESTAMP: u64 = 253402300799; // Last second representable by DateTimeOffset.
pub const PROTOCOL: &str = "awaconnect.v1";
pub const PEER_NAME: &str = "peer.awaconnect.invalid";

pub fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

pub fn id(n: usize) -> String {
    let mut bytes = vec![0; n];
    // Never fall back to a time-based identifier if the OS RNG fails.
    getrandom::fill(&mut bytes).expect("operating system random source unavailable");
    hex::encode(bytes)
}

pub fn is_hex(input: &str, n: usize) -> bool {
    input.len() == n
        && input
            .bytes()
            .all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
}

pub fn name_ok(name: &str) -> bool {
    // The .NET enrollment endpoint checks each UTF-16 unit for a letter,
    // decimal digit or an explicit separator. Rust's is_alphanumeric also
    // accepts e.g. superscripts and combining marks. Freeze the v1 ranges at
    // compile time, with no Unicode database or runtime JSON parser required.
    const RANGES: &[[u16; 2]] = &include!("../../Protocol/name-v1.json");
    (1..=48).contains(&name.encode_utf16().count())
        && !name.starts_with(' ')
        && !name.ends_with(' ')
        && name.encode_utf16().all(|unit| {
            let i = RANGES.partition_point(|&[_, end]| end < unit);
            RANGES.get(i).is_some_and(|&[start, _]| start <= unit)
        })
}

// Read and update pre-v1 development profiles without locking out their
// owners. Never accept this broader set at enrollment or on the wire.
fn stored_name_ok(name: &str) -> bool {
    (1..=48).contains(&name.encode_utf16().count())
        && name.trim() == name
        && name
            .chars()
            .all(|c| (c as u32 <= 0xffff && c.is_alphanumeric()) || " ._-()".contains(c))
}

pub fn digest(input: &[u8]) -> String {
    use aws_lc_rs::digest::{SHA256, digest};
    hex::encode(digest(&SHA256, input))
}

pub fn local_target(addr: SocketAddr) -> bool {
    if addr.port() == 0 || matches!(addr, SocketAddr::V6(ip) if ip.scope_id() != 0) {
        return false;
    }
    match addr.ip() {
        IpAddr::V4(ip) => ip.is_loopback() || ip.is_private() && !matches!(ip.octets()[3], 0 | 255),
        IpAddr::V6(ip) => ip.is_loopback() || ip.is_unique_local(),
    }
}

pub fn loopback_listener(addr: SocketAddr) -> bool {
    addr.ip().is_loopback() && !matches!(addr, SocketAddr::V6(ip) if ip.scope_id() != 0)
}

#[derive(Clone, Copy, Debug, Serialize, PartialEq, Eq, clap::ValueEnum, Default)]
#[serde(rename_all = "lowercase")]
pub enum Congestion {
    #[default]
    Auto,
    Cubic,
    Bbr,
}

#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq, clap::ValueEnum, Default)]
#[serde(rename_all = "lowercase")]
pub enum Mode {
    #[default]
    Auto,
    Direct,
    Relay,
}

impl Mode {
    pub fn combine(self, rule: Self) -> Option<Self> {
        match (self, rule) {
            (Self::Relay, Self::Direct) | (Self::Direct, Self::Relay) => None,
            (Self::Auto, mode) | (mode, Self::Auto) => Some(mode),
            _ => Some(self),
        }
    }
}

#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum Protocol {
    Tcp,
    Udp,
    Ip,
    Catalog,
}

impl Protocol {
    pub fn port(self) -> bool {
        matches!(self, Self::Tcp | Self::Udp)
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Invitation {
    pub version: u8,
    pub endpoint: String,
    pub root: String,
    pub token: String,
    pub expires: u64,
}

impl Drop for Invitation {
    fn drop(&mut self) {
        self.token.zeroize();
    }
}
impl Invitation {
    pub fn fingerprint(&self) -> Result<String> {
        ensure!(
            self.version == VERSION && is_hex(&self.token, 64),
            "invalid_invite"
        );
        ensure!(self.expires > now(), "invite_expired");
        Ok(digest(&STANDARD.decode(&self.root)?))
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Membership {
    pub endpoint: String,
    pub root: String,
    pub issuer: String,
    pub certificate: String,
    pub instance: String,
    pub expires: u64,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Member {
    pub id: String,
    pub name: String,
    pub online: bool,
    /// Observed by this running agent only. Never accepted from a peer.
    #[serde(skip)]
    pub last_seen: Option<u64>,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Service {
    pub id: String,
    pub name: String,
    pub protocol: Protocol,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network: Option<crate::mesh::Network>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub bundle: Option<crate::catalog::Bundle>,
    pub target: SocketAddr,
    #[serde(
        default,
        rename = "samePort",
        skip_serializing_if = "std::ops::Not::not"
    )]
    pub same_port: bool,
    pub allow: BTreeSet<String>,
    pub revision: u32,
    pub expires: u64,
    pub enabled: bool,
}

impl Service {
    pub fn permits(&self, peer: &str, protocol: Protocol, revision: u32) -> bool {
        self.enabled
            && self.revision == revision
            && self.protocol == protocol
            && (self.expires == 0 || now() < self.expires)
            && self.allow.contains(peer)
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Share {
    pub version: u8,
    pub instance: String,
    pub peer: String,
    pub mapping: String,
    pub revision: u32,
    pub name: String,
    pub protocol: Protocol,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network: Option<crate::mesh::Network>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub bundle: Option<crate::catalog::Bundle>,
    // A suggestion for an automatic loopback listener only. The target IP
    // and any non-loopback binding decision stay on their respective hosts.
    #[serde(
        default,
        rename = "preferredPort",
        skip_serializing_if = "Option::is_none"
    )]
    pub preferred_port: Option<u16>,
}

impl Share {
    pub fn encode(&self) -> Result<String> {
        ensure!(name_ok(&self.name), "invalid_name");
        Ok(format!(
            "awa1.{}",
            URL_SAFE_NO_PAD.encode(serde_json::to_vec(self)?)
        ))
    }
    pub fn decode(input: &str) -> Result<Self> {
        ensure!(input.len() <= 4096, "invalid_share");
        let blob = input
            .trim()
            .strip_prefix("awa1.")
            .ok_or_else(|| anyhow::anyhow!("invalid_share"))?;
        let data: Self = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(blob)?)?;
        data.validate_with(name_ok)?;
        Ok(data)
    }
    pub fn validate_with(&self, accepts_name: fn(&str) -> bool) -> Result<()> {
        ensure!(
            self.version == VERSION
                && is_hex(&self.instance, 64)
                && is_hex(&self.peer, 64)
                && is_hex(&self.mapping, 32)
                && (1..=i32::MAX as u32).contains(&self.revision)
                && accepts_name(&self.name)
                && self
                    .preferred_port
                    .is_none_or(|port| port != 0 && self.protocol.port() && self.bundle.is_none())
                && crate::catalog::valid(
                    self.protocol,
                    self.network.as_ref(),
                    self.bundle.as_ref()
                ),
            "invalid_share"
        );
        Ok(())
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Access {
    pub id: String,
    pub share: Share,
    /// A receiving device's private view of a routed LAN. Never part of a share.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub alias: Option<crate::mesh::Prefix>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub aliases: crate::mesh::Aliases,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<std::net::Ipv4Addr>,
    pub listen: SocketAddr,
    pub mode: Mode,
    pub enabled: bool,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Profile {
    pub version: u8,
    pub name: String,
    pub id: String,
    pub center: Option<Membership>,
    pub trusted: BTreeMap<String, String>,
    pub services: Vec<Service>,
    pub accesses: Vec<Access>,
    #[serde(default)]
    pub personal: crate::offline::Settings,
}

impl Access {
    pub fn preferred_listener(&self) -> Option<SocketAddr> {
        let port = self.share.preferred_port?;
        (self.listen.port() == 0
            && self.source.is_none()
            && loopback_listener(self.listen)
            && self.share.protocol.port()
            && self.share.bundle.is_none()
            && port != 0)
            .then(|| SocketAddr::new(self.listen.ip(), port))
    }

    pub fn safe_listener(&self) -> bool {
        if self.share.protocol == Protocol::Ip {
            return self.source.is_none() && self.listen == crate::mesh::marker();
        }
        if let Some(source) = self.source {
            return self.share.protocol.port()
                && self.listen.port() >= 1024
                && self.listen.ip().is_ipv4()
                && !self.listen.ip().is_loopback()
                && local_target(self.listen)
                && self.listen.ip() != IpAddr::V4(source)
                && source.is_private()
                && !matches!(source.octets()[3], 0 | 255);
        }
        self.share.protocol.port() && loopback_listener(self.listen)
    }
    pub fn accepts(&self, addr: SocketAddr) -> bool {
        self.source
            .map_or_else(|| addr.ip().is_loopback(), |ip| addr.ip() == IpAddr::V4(ip))
    }
}

impl Profile {
    // A catalog belongs to its publisher. Two previously independent
    // households can pair without renumbering either one's existing mesh.
    pub fn network_for(&self, peer: &str) -> Option<&str> {
        self.personal
            .paired(peer)
            .and_then(|g| g.home.as_deref())
            .or_else(|| self.network_id())
    }
    pub fn network_id(&self) -> Option<&str> {
        self.center
            .as_ref()
            .map(|m| m.instance.as_str())
            .or_else(|| self.personal.pair.as_ref().map(|p| p.network.as_str()))
    }
    pub fn validate(&self) -> Result<()> {
        ensure!(
            self.version == VERSION && stored_name_ok(&self.name) && is_hex(&self.id, 64),
            "invalid_profile"
        );
        ensure!(
            self.trusted.len() <= 64
                && self
                    .trusted
                    .iter()
                    .all(|(k, v)| k != &self.id && is_hex(k, 64) && stored_name_ok(v)),
            "invalid_trust"
        );
        ensure!(
            self.accesses.len() + self.services.len() <= MAX_ROUTES,
            "capacity"
        );
        self.personal.validate(self)?;
        let mut ids = BTreeSet::new();
        for entry in &self.services {
            ensure!(
                crate::catalog::valid(
                    entry.protocol,
                    entry.network.as_ref(),
                    entry.bundle.as_ref()
                ) && if entry.protocol == Protocol::Ip {
                    entry.target == crate::mesh::marker()
                        && entry.allow.len() <= 1
                        && entry.allow.iter().all(|guest| {
                            entry.network.as_ref().is_some_and(|n| {
                                self.network_id()
                                    .is_some_and(|i| n.bound(i, &self.id, guest))
                            })
                        })
                } else {
                    local_target(entry.target)
                } && (!entry.same_port || entry.protocol.port() && entry.bundle.is_none())
                    && entry.expires <= MAX_TIMESTAMP
                    && stored_name_ok(&entry.name)
                    && is_hex(&entry.id, 32)
                    && ids.insert(&entry.id)
                    && (1..=i32::MAX as u32).contains(&entry.revision)
                    && entry.allow.iter().all(|k| self.trusted.contains_key(k)),
                "invalid_service"
            );
        }
        for access in &self.accesses {
            access.share.validate_with(stored_name_ok)?;
            ensure!(
                access.alias.is_none() && access.aliases.is_empty()
                    || access
                        .share
                        .network
                        .as_ref()
                        .is_some_and(|n| n.valid_aliases(access.alias, &access.aliases)),
                "invalid_alias"
            );
            ensure!(
                is_hex(&access.id, 32)
                    && ids.insert(&access.id)
                    && (self.network_for(&access.share.peer)
                        == Some(access.share.instance.as_str())
                        || !access.enabled
                            && self.personal.pair.is_some()
                            && !self.trusted.contains_key(&access.share.peer))
                    && access.share.network.as_ref().is_none_or(|n| n.bound(
                        &access.share.instance,
                        &access.share.peer,
                        &self.id
                    ))
                    && access.safe_listener()
                    && access.share.peer != self.id
                    && (!access.enabled || self.trusted.contains_key(&access.share.peer)),
                "invalid_access"
            );
        }
        if let Some(first) = self
            .services
            .iter()
            .map(|s| &s.id)
            .chain(self.accesses.iter().map(|a| &a.id))
            .filter_map(|id| crate::mesh::Plan::read(self, id).ok())
            .find(|p| p.network.mesh)
        {
            crate::mesh::Plan::group(self, &first)?;
        }
        Ok(())
    }
}

#[derive(Default, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase", deny_unknown_fields)]
pub struct Signal {
    pub op: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub sid: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub peer: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub mapping: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub revision: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub protocol: Option<Protocol>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub mode: Option<Mode>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub candidates: Vec<SocketAddr>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub tcp: Vec<SocketAddr>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub days: Option<u8>,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub proof: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub signature: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub carrier: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub quic_port: Option<u16>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub relay: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub until: Option<u64>,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub nonce: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stun_port: Option<u16>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stun_alt_port: Option<u16>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub traversal: Option<u8>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub round: Option<u8>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub retry_after_ms: Option<u32>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub nonces: Vec<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub ports: Vec<u16>,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub nat_profile: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub code: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub devices: Option<Vec<Member>>,
}

impl Signal {
    pub fn new(op: &str, sid: &str) -> Self {
        Self {
            op: op.to_string(),
            sid: sid.to_string(),
            ..Default::default()
        }
    }
}
