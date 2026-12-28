//! Public addresses are only hints. Offline access requires a verified grant
//! received on this profile's pinned control channel AND a current local ACL.
use crate::{
    engine::{Engine, State},
    model::*,
    store::{self, Store},
};
use anyhow::{Context, Result, ensure};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use rcgen::PublicKeyData;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::BTreeMap,
    net::{IpAddr, SocketAddr},
    sync::Arc,
    time::{Duration, Instant},
};

pub(crate) const FILE: &str = "offline-v1.cache";

#[derive(Default, Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum Carrier {
    #[default]
    Auto,
    Tcp,
    Wss,
    H2,
    Quic,
}

/// Only locally initiated data and catalog flows use this preference.
/// A pin narrows the process and listener policies, never relaxes them.
#[derive(Default, Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum Outbound {
    #[default]
    Auto,
    Quic,
    Tcp,
    Relay,
}

impl Outbound {
    fn automatic(&self) -> bool {
        *self == Self::Auto
    }

    pub fn restrict(self, mode: Mode) -> Result<Mode> {
        mode.combine(match self {
            Self::Auto => Mode::Auto,
            Self::Quic | Self::Tcp => Mode::Direct,
            Self::Relay => Mode::Relay,
        })
        .context("path_conflict")
    }

    pub fn quic(self) -> bool {
        matches!(self, Self::Auto | Self::Quic)
    }
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields, rename_all = "camelCase")]
pub struct Settings {
    pub simple: Option<bool>,
    pub paused: bool,
    pub resume: std::collections::BTreeSet<String>,
    // Keep the local port choice for an explicit reconnect. A remote
    // catalog change must never delete a user's access configuration.
    #[serde(skip_serializing_if = "std::collections::BTreeSet::is_empty")]
    pub withdrawn: std::collections::BTreeSet<String>,
    pub account: Option<crate::personal::Account>,
    pub tcp: bool,
    pub punch: bool,
    pub lan: bool,
    pub stun: Option<SocketAddr>,
    #[serde(skip_serializing_if = "crate::stun::refresh::Provider::off")]
    pub auto_ipv4: crate::stun::refresh::Provider,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub nat_check: bool,
    pub helper: Option<crate::helper::Config>,
    pub gateway: Option<crate::gateway::Consent>,
    #[serde(skip_serializing_if = "Outbound::automatic")]
    pub transport: Outbound,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub traversal_retries: Option<u8>,
    pub carrier: Carrier,
    pub days: BTreeMap<String, BTreeMap<String, u8>>,
    #[serde(default, deserialize_with = "crate::pairing::read_book")]
    pub pair: Option<crate::pairing::Book>,
    pub offer: Option<crate::pairing::Pending>,
}

impl Settings {
    pub const DEFAULT_RETRIES: u8 = 2;
    pub const MAX_RETRIES: u8 = 4;

    pub fn retry_limit(&self) -> u8 {
        self.traversal_retries.unwrap_or(Self::DEFAULT_RETRIES)
    }

    pub fn paired(&self, peer: &str) -> Option<&crate::pairing::Grant> {
        self.pair.as_ref()?.peers.get(peer)
    }
    pub fn validate(&self, p: &Profile) -> Result<()> {
        ensure!(self.retry_limit() <= Self::MAX_RETRIES, "invalid_profile");
        ensure!(self.transport != Outbound::Tcp || self.tcp, "path_conflict");
        self.auto_ipv4.validate(self.stun)?;
        ensure!(
            self.withdrawn
                .iter()
                .all(|key| p.accesses.iter().any(|a| !a.enabled && &a.id == key)),
            "invalid_profile"
        );
        ensure!(
            !self.paused || p.services.iter().all(|s| !s.enabled),
            "invalid_profile"
        );
        ensure!(self.resume.is_empty() || self.paused, "invalid_profile");
        ensure!(
            self.gateway.as_ref().is_none_or(|g| is_hex(&g.token, 64)),
            "invalid_profile"
        );
        if let Some(data) = &self.account {
            ensure!(
                p.center.is_some()
                    && data.members.len() <= 64
                    && data
                        .members
                        .iter()
                        .chain(data.blocked.iter())
                        .all(|k| is_hex(k, 64))
                    && (data.code.is_empty()
                        || data.code.len() == 8 && data.code.bytes().all(|b| b.is_ascii_digit())),
                "invalid_profile"
            );
        }
        ensure!(
            self.days.values().map(|peers| peers.len()).sum::<usize>() <= 256,
            "capacity"
        );
        for (key, peers) in &self.days {
            let svc = p
                .services
                .iter()
                .find(|b| &b.id == key)
                .context("invalid_service")?;
            ensure!(
                peers
                    .iter()
                    .all(|(k, d)| svc.allow.contains(k) && matches!(d, 1 | 7 | 30)),
                "invalid_service"
            );
        }
        if let Some(pair) = &self.pair {
            pair.validate(p)?;
        }
        if self.offer.is_some() {
            ensure!(
                p.center.is_none() && self.account.is_none(),
                "invalid_profile"
            );
        }
        Ok(())
    }
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct Hints {
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub fixed: Vec<SocketAddr>,
    pub udp: Vec<SocketAddr>,
    pub tcp: Vec<SocketAddr>,
    pub at: u64,
    pub expires: u64,
}
impl Hints {
    pub fn new(udp: Vec<SocketAddr>, tcp: Vec<SocketAddr>) -> Self {
        Self {
            fixed: vec![],
            udp,
            tcp,
            at: now(),
            expires: 0,
        }
    }
    pub fn merge(&mut self, other: &Self) {
        for addr in &other.fixed {
            if self.udp.len() < 8 && !self.udp.contains(addr) {
                self.udp.push(*addr);
            }
        }
        if other.expires != 0 && other.expires <= now() {
            return;
        }
        self.at = self.at.max(other.at);
        for (a, b) in [(&mut self.udp, &other.udp), (&mut self.tcp, &other.tcp)] {
            for addr in b {
                if a.len() < 8 && !a.contains(addr) {
                    a.push(*addr)
                }
            }
        }
    }
}

#[derive(Clone, Serialize, Deserialize)]
struct Record {
    statement: String,
    signature: String,
    signer: String,
}
#[derive(Clone, Serialize, Deserialize)]
struct Grant {
    record: Record,
    instance: String,
    owner: String,
    guest: String,
    mapping: String,
    revision: u32,
    protocol: Protocol,
    issued: u64,
    until: u64,
}
pub fn verify_p256(spki: &[u8], data: &[u8], signature: &[u8]) -> Result<()> {
    let prefix = hex::decode("3059301306072a8648ce3d020106082a8648ce3d03010703420004")?;
    ensure!(
        spki.len() == 91 && spki.starts_with(&prefix),
        "invalid_certificate"
    );
    use aws_lc_rs::signature::{ECDSA_P256_SHA256_ASN1, UnparsedPublicKey};
    UnparsedPublicKey::new(&ECDSA_P256_SHA256_ASN1, &spki[26..])
        .verify(data, signature)
        .map_err(|_| anyhow::anyhow!("identity_mismatch"))
}
impl Grant {
    fn check(record: Record) -> Result<Self> {
        let invalid = || anyhow::anyhow!("offline_denied");
        let spki = STANDARD.decode(&record.signer)?;
        verify_p256(
            &spki,
            record.statement.as_bytes(),
            &STANDARD.decode(&record.signature)?,
        )
        .map_err(|_| invalid())?;
        let fields: Vec<_> = record.statement.split('|').collect();
        let [
            "awa-offline-v1",
            instance,
            owner,
            guest,
            mapping,
            revision,
            protocol,
            issued,
            until,
        ] = fields.as_slice()
        else {
            return Err(invalid());
        };
        let protocol = match *protocol {
            "tcp" => Protocol::Tcp,
            "udp" => Protocol::Udp,
            "ip" => Protocol::Ip,
            _ => return Err(invalid()),
        };
        let (issued, until, revision) = (
            issued.parse::<u64>()?,
            until.parse::<u64>()?,
            revision.parse::<u32>()?,
        );
        ensure!(
            is_hex(owner, 64)
                && is_hex(guest, 64)
                && owner != guest
                && is_hex(mapping, 32)
                && revision > 0
                && issued <= now() + 5
                && until > now()
                && until > issued
                && until - issued <= 30 * 86400,
            "offline_expired"
        );
        Ok(Self {
            instance: instance.to_string(),
            owner: owner.to_string(),
            guest: guest.to_string(),
            mapping: mapping.to_string(),
            revision,
            protocol,
            issued,
            until,
            record,
        })
    }
    fn peer<'a>(&'a self, p: &Profile) -> Option<&'a str> {
        if self.owner == p.id {
            Some(&self.guest)
        } else if self.guest == p.id {
            Some(&self.owner)
        } else {
            None
        }
    }
    fn usable(&self, p: &Profile) -> bool {
        if p.network_id() != Some(self.instance.as_str())
            || !self
                .peer(p)
                .is_some_and(|peer| p.trusted.contains_key(peer))
            || self.until <= now()
        {
            return false;
        }
        if self.owner == p.id {
            let days = p
                .personal
                .days
                .get(&self.mapping)
                .and_then(|v| v.get(&self.guest))
                .copied()
                .unwrap_or(0);
            if self.until > self.issued + u64::from(days) * 86400
                || !p.services.iter().any(|b| {
                    b.id == self.mapping && b.permits(&self.guest, self.protocol, self.revision)
                })
            {
                return false;
            }
        }
        p.center.as_ref().is_some_and(|m| m.expires >= self.until)
    }
}

#[derive(Serialize, Deserialize, Default)]
struct Saved {
    device: String,
    instance: String,
    floor: u64,
    denied: bool,
    grants: Vec<Record>,
    hints: BTreeMap<String, Hints>,
    #[serde(default)]
    confirmed: BTreeMap<String, (SocketAddr, u64)>,
    #[serde(default)]
    signed: BTreeMap<String, Hints>,
    // Omit when empty to preserve signatures of legacy caches.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    verified_v4: BTreeMap<String, (SocketAddr, u64)>,
}
// Endorse the pinned control channel's signing key and the cached state
// with this device's key. A substituted key in a copied record must not
// become a trust anchor when the device restarts without its controller.
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Sealed {
    data: Saved,
    signature: String,
}
impl Saved {
    fn payload(&self) -> Result<Vec<u8>> {
        let mut bytes = b"awaconnect-offline-cache-v1\0".to_vec();
        serde_json::to_writer(&mut bytes, self)?;
        Ok(bytes)
    }
}
impl Sealed {
    fn open(store: &Store, id: &str) -> Result<Saved> {
        let record: Self = store::read_json(&store.path(FILE))?;
        let local = STANDARD.encode(store.key()?.subject_public_key_info());
        crate::pairing::verify(id, &local, &record.data.payload()?, &record.signature)?;
        Ok(record.data)
    }
}
struct Snapshot {
    saved: Saved,
    sequence: u64,
    writer: Arc<std::sync::Mutex<u64>>,
}
impl Snapshot {
    fn write(self, store: &Store) -> Result<()> {
        let mut written = self.writer.lock().unwrap();
        if *written >= self.sequence {
            return Ok(());
        }
        let signature = crate::pairing::sign(store, &self.saved.payload()?)?;
        let bytes = serde_json::to_vec(&Sealed {
            data: self.saved,
            signature,
        })?;
        ensure!(bytes.len() as u64 <= store::MAX_PROFILE_BYTES, "capacity");
        store.atomic(FILE, &bytes)?;
        *written = self.sequence;
        Ok(())
    }
}
pub struct Cache {
    grants: Vec<Grant>,
    hints: BTreeMap<String, Hints>,
    confirmed: BTreeMap<String, (SocketAddr, u64)>,
    signed: BTreeMap<String, Hints>,
    verified_v4: BTreeMap<String, (SocketAddr, u64)>,
    pub due: u64,
    cursor: usize,
    persist_sequence: u64,
    writer: Arc<std::sync::Mutex<u64>>,
    dirty: bool,
    denied: bool,
    floor: u64,
    start: Instant,
    wall: u64,
}
impl Cache {
    pub fn load(store: &Store, p: &Profile) -> Self {
        let time = now();
        let mut c = Self {
            grants: vec![],
            hints: BTreeMap::new(),
            confirmed: BTreeMap::new(),
            signed: BTreeMap::new(),
            verified_v4: BTreeMap::new(),
            due: 0,
            cursor: 0,
            persist_sequence: 0,
            writer: Default::default(),
            dirty: false,
            denied: false,
            floor: time,
            start: Instant::now(),
            wall: time,
        };
        let Ok(saved) = Sealed::open(store, &p.id) else {
            return c;
        };
        if saved.device != p.id || Some(saved.instance.as_str()) != p.network_id() {
            return c;
        }
        c.denied = saved.denied;
        c.floor = c.floor.max(saved.floor);
        if !c.clock_ok() {
            return c;
        }
        c.grants = saved
            .grants
            .into_iter()
            .filter_map(|r| Grant::check(r).ok())
            .filter(|g| g.usable(p))
            .collect();
        c.hints = saved.hints;
        c.confirmed = saved.confirmed;
        c.signed = saved.signed;
        c.verified_v4 = saved.verified_v4;
        c
    }
    fn clock_ok(&self) -> bool {
        now() + 2 >= self.floor.max(self.wall + self.start.elapsed().as_secs())
    }
    pub fn revoke(&mut self) {
        if self.denied {
            return;
        }
        self.grants.clear();
        self.hints.clear();
        self.confirmed.clear();
        self.signed.clear();
        self.verified_v4.clear();
        self.denied = true;
        self.dirty = true;
    }
    pub fn remove(&mut self, peer: &str) {
        self.grants.retain(|g| g.guest != peer && g.owner != peer);
        self.hints.remove(peer);
        self.confirmed.remove(peer);
        self.signed.remove(peer);
        self.verified_v4.remove(peer);
        self.dirty = true;
    }
    fn save(&mut self, p: &Profile) -> Snapshot {
        self.floor = now().max(self.floor);
        self.dirty = false;
        self.persist_sequence += 1;
        Snapshot {
            sequence: self.persist_sequence,
            writer: self.writer.clone(),
            saved: Saved {
                device: p.id.clone(),
                instance: p.network_id().unwrap_or_default().to_string(),
                floor: self.floor,
                denied: self.denied,
                hints: self.hints.clone(),
                confirmed: self.confirmed.clone(),
                signed: self.signed.clone(),
                verified_v4: self.verified_v4.clone(),
                grants: self.grants.iter().map(|g| g.record.clone()).collect(),
            },
        }
    }
}

impl State {
    /// Persist a revocation before reporting success. The sequenced writer
    /// prevents a delayed background snapshot from undoing the withdrawal.
    pub fn commit_offline(&mut self, store: &Store) {
        if self.offline.dirty && self.offline.save(&self.profile).write(store).is_err() {
            self.offline.dirty = true;
            self.event("save_failed", None);
            // Missing cache means no offline privileges on the next boot.
            let _ = std::fs::remove_file(store.path(FILE));
        }
    }
    pub fn allow_incoming(&self) -> bool {
        self.sessions.values().any(|s| s.awaiting_direct())
            || self.profile.trusted.keys().any(|p| self.offline_peer(p))
    }
    pub fn personal_view(&self) -> Value {
        let pref = &self.profile.personal;
        let active:Vec<_>=self.offline.grants.iter().filter(|g| g.until>now()).map(|g|
            json!({"peer":g.peer(&self.profile),"mapping":g.mapping,"until":g.until,"outgoing":g.owner!=self.profile.id})).collect();
        let addresses: std::collections::BTreeMap<_, _> = self
            .profile
            .network_id()
            .map(|net| {
                self.profile
                    .trusted
                    .keys()
                    .chain(std::iter::once(&self.profile.id))
                    .map(|id| (id, crate::mesh::address(net, id)))
                    .collect()
            })
            .unwrap_or_default();
        json!({"nearby":self.nearby.iter().filter(|(_,h)|pref.lan && h.expires>now()).map(|(p,_)|p).collect::<Vec<_>>(),"addresses":addresses,"simple":pref.simple,"paused":pref.paused,"resumable":pref.resume.len(),"lan":pref.lan,"tcp":pref.tcp,"punch":pref.punch,
            "transport":pref.transport,"carrier":pref.carrier,"traversalRetries":pref.retry_limit(),"days":pref.days,"permits":active,"pair":pref.pair.is_some() && !self.profile.trusted.is_empty(),"pairUntil":pref.pair.as_ref().filter(|b|b.peers.len()==1).and_then(|b|b.peers.values().next()).map(|g|g.until),"inviting":pref.offer.as_ref().is_some_and(|p|p.expires>now()),
            "extended":!self.proof_key.is_empty(),"tcpPorts":self.tcp_ports,"observedTcp":crate::tcp::observed(self).is_some(),
            "stun":pref.stun,"helper":pref.helper.as_ref().map(|c|json!({"address":c.card.address,"fingerprint":c.card.fingerprint(),
                "connected":self.helper.connected,"coordinated":self.helper.coordinated,"checks":self.helper.checks,"tcpPeers":self.helper.streams.count(self),
                "observedIpv4":self.helper.endpoint().is_some_and(crate::stun::refresh::public),
                "relay":c.relay,"active":self.helper.relay,
                "observed":self.helper.peers.keys().filter(|p|self.helper.hint(p).is_some() && self.offline_peer(p)).collect::<Vec<_>>() })),"gateway":pref.gateway,"mapping":self.gateway,"mappedUdp":self.mapped[0].is_some(),"mappedTcp":self.mapped[1].is_some()})
    }
    pub fn prune_offline(&mut self) {
        let before = self.offline.grants.len();
        self.offline.grants.retain(|g| g.usable(&self.profile));
        self.offline.dirty |= before != self.offline.grants.len();
        self.offline
            .confirmed
            .retain(|p, (_, until)| self.profile.trusted.contains_key(p) && *until > now());
        self.offline
            .verified_v4
            .retain(|p, (_, until)| self.profile.trusted.contains_key(p) && *until > now());
        self.offline
            .signed
            .retain(|p, _| self.profile.trusted.contains_key(p));
        self.offline
            .hints
            .retain(|p, _| self.profile.trusted.contains_key(p));
        self.hints
            .retain(|p, _| self.profile.trusted.contains_key(p));
    }
    pub fn resync_offline(&mut self, store: &Store) {
        let old = self.offline.grants.len();
        self.offline.grants.retain(|g| {
            g.peer(&self.profile)
                .is_some_and(|id| self.members.contains_key(id))
        });
        self.offline
            .hints
            .retain(|key, _| self.members.contains_key(key));
        self.offline
            .confirmed
            .retain(|key, _| self.members.contains_key(key));
        self.offline
            .verified_v4
            .retain(|key, _| self.members.contains_key(key));
        self.offline
            .signed
            .retain(|key, _| self.members.contains_key(key));
        self.offline.dirty |= self.offline.denied || old != self.offline.grants.len();
        self.offline.denied = false;
        self.offline.due = 0;
        self.offline.cursor = 0;
        if old != self.offline.grants.len() {
            self.commit_offline(store);
        }
    }
    pub fn offline_peer(&self, peer: &str) -> bool {
        self.profile.trusted.contains_key(peer)
            && !self.offline.denied
            && self.offline.clock_ok()
            && !matches!(
                self.phase,
                "revoked"
                    | "pending"
                    | "peer_tls"
                    | "identity_mismatch"
                    | "invalid_certificate"
                    | "center_protocol"
                    | "forbidden"
            )
            && (self
                .profile
                .personal
                .paired(peer)
                .is_some_and(|g| g.until > now())
                || (self
                    .profile
                    .center
                    .as_ref()
                    .is_some_and(|c| c.expires > now())
                    && (!self.online() || self.members.contains_key(peer))
                    && self
                        .offline
                        .grants
                        .iter()
                        .any(|g| g.until > now() && g.peer(&self.profile) == Some(peer))))
    }
    pub fn offline_until(
        &self,
        peer: &str,
        mapping: &str,
        revision: u32,
        protocol: Protocol,
        outgoing: bool,
    ) -> Option<u64> {
        if !self.offline_peer(peer) {
            return None;
        }
        if let Some(pair) = self.profile.personal.paired(peer) {
            return Some(pair.until);
        }
        self.offline
            .grants
            .iter()
            .filter(|g| {
                g.peer(&self.profile) == Some(peer)
                    && (g.owner != self.profile.id) == outgoing
                    && (protocol == Protocol::Catalog
                        || (g.mapping == mapping
                            && g.revision == revision
                            && g.protocol == protocol))
            })
            .map(|g| g.until)
            .max()
            .filter(|t| *t > now())
    }
    pub fn signed_at(&self, peer: &str) -> u64 {
        self.offline
            .signed
            .get(peer)
            .map_or(0, |h| h.at)
            .max(self.profile.personal.paired(peer).map_or(0, |p| p.hints.at))
    }
    pub fn remember_signed(&mut self, peer: &str, h: Hints) {
        self.offline.signed.insert(peer.to_owned(), h);
        self.offline.dirty = true;
    }
    // Only a QUIC connection whose mTLS identity was already verified may
    // populate this address. Track path migration separately from file hints.
    pub fn verified_v4(&self, peer: &str) -> Option<SocketAddr> {
        let time = now();
        [&self.offline.verified_v4, &self.offline.confirmed]
            .into_iter()
            .filter_map(|entries| entries.get(peer))
            .find(|(a, t)| *t > time && crate::stun::refresh::public(*a))
            .map(|(a, _)| *a)
    }
    pub fn remember_v4(&mut self, peer: &str, addr: SocketAddr) {
        if !crate::stun::refresh::public(addr)
            || !self.offline_peer(peer)
            || self.profile.personal.paired(peer).is_none()
        {
            return;
        }
        self.ipv4.proved(peer, addr);
        if self
            .offline
            .verified_v4
            .get(peer)
            .is_some_and(|(a, t)| *a == addr && *t > now() + 23 * 3600)
        {
            return;
        }
        self.offline
            .verified_v4
            .insert(peer.to_string(), (addr, now() + 86400));
        self.offline.dirty = true;
    }
    pub fn remember_quic(&mut self, peer: &str, addr: SocketAddr) {
        self.remember_v4(peer, addr);
        if !self.offline_peer(peer)
            || !crate::direct::allowed(addr, false)
            || self
                .offline
                .confirmed
                .get(peer)
                .is_some_and(|(a, t)| *a == addr && *t > now() + 23 * 3600)
        {
            return;
        }
        self.offline
            .confirmed
            .insert(peer.to_owned(), (addr, now() + 86400));
        self.offline.dirty = true;
    }
    pub fn hints_for(&self, peer: &str) -> Hints {
        let mut h = Hints::default();
        if self.profile.personal.lan
            && let Some(found) = self.nearby.get(peer)
        {
            h.merge(found);
            // Reserve space for the most recent successful route, a new
            // rendezvous hint and the verified alternate address family.
            h.udp.truncate(5);
        }
        if let Some((addr, until)) = self.offline.confirmed.get(peer)
            && *until > now()
            && !h.udp.contains(addr)
            && h.udp.len() < 8
        {
            h.udp.push(*addr);
        }
        if let Some(hint) = self.helper.hint(peer) {
            h.merge(hint);
        }
        if let Some(addr) = self.verified_v4(peer)
            && !h.udp.contains(&addr)
            && h.udp.len() < 8
        {
            h.udp.push(addr);
        }
        if let Some(s) = self.offline.signed.get(peer) {
            h.merge(s);
        }
        if let Some(hint) = self
            .hints
            .get(peer)
            .filter(|h| h.at.saturating_add(120) > now() && (h.expires == 0 || h.expires > now()))
        {
            h.merge(hint);
        }
        if let Some(remote) = self.offline.hints.get(peer) {
            h.merge(remote)
        }
        if let Some(pair) = self.profile.personal.paired(peer) {
            h.merge(&pair.hints);
            // With a native route at both ends, race global IPv6 before
            // public IPv4. Do not reorder LAN options or established paths.
            if self
                .local
                .into_iter()
                .chain(self.alternate)
                .any(|a| a.is_ipv6() && !crate::direct::internal(a))
                && h.udp
                    .iter()
                    .any(|a| a.is_ipv6() && !crate::direct::internal(a.ip()))
            {
                h.udp.sort_by_key(|a| crate::stun::refresh::public(*a));
            }
        }
        h
    }
    pub fn remember_path(&mut self, peer: &str, hints: Hints) {
        if !self.profile.trusted.contains_key(peer)
            || (hints.udp.is_empty() && hints.tcp.is_empty())
        {
            return;
        }
        self.hints.insert(peer.to_string(), hints.clone());
        if !self.offline_peer(peer) {
            return;
        }
        if let Some(prev) = self.offline.hints.get(peer)
            && prev.expires == hints.expires
            && prev.udp == hints.udp
            && prev.tcp == hints.tcp
        {
            return;
        }
        self.offline.hints.insert(peer.to_string(), hints);
        self.offline.dirty = true;
    }
    pub fn receive_permit(&mut self, msg: Signal) -> Result<()> {
        ensure!(
            self.online() && !self.proof_key.is_empty(),
            "offline_denied"
        );
        let record = Record {
            statement: msg.proof,
            signature: msg.signature,
            signer: self.proof_key.clone(),
        };
        let g = Grant::check(record)?;
        let peer = g.peer(&self.profile).context("offline_denied")?.to_string();
        ensure!(
            g.usable(&self.profile) && self.members.contains_key(&peer),
            "offline_denied"
        );
        self.offline
            .grants
            .retain(|r| r.owner != g.owner || r.guest != g.guest || r.mapping != g.mapping);
        ensure!(self.offline.grants.len() < 512, "capacity");
        self.offline.grants.push(g);
        self.personal_status.dirty = true;
        self.offline.dirty = true;
        self.remember_path(&peer, Hints::new(msg.candidates, msg.tcp));
        Ok(())
    }
}

fn issue(node: &Engine, st: &mut State) {
    if !st.online()
        || st.proof_key.is_empty()
        || st.offline.due > now()
        || node.opts.mode == Mode::Relay
    {
        return;
    }
    let fresh = st.offline.due == 0;
    st.offline.due = now() + 3600;
    let udp = node
        .direct
        .get()
        .map(|d| d.candidates(st, &node.opts.advertise))
        .unwrap_or_default();
    let tcp = crate::tcp::candidates(st, &node.opts.advertise);
    let resume = if fresh { 0 } else { st.offline.cursor };
    st.offline.cursor = 0;
    let mut count = 0;
    for b in &st.profile.services {
        let Some(grants) = st.profile.personal.days.get(&b.id) else {
            continue;
        };
        for (peer, days) in grants {
            if !st.approved(peer) || !b.permits(peer, b.protocol, b.revision) {
                continue;
            }
            count += 1;
            if count <= resume {
                continue;
            }
            if count > resume + 24 {
                st.offline.cursor = count - 1;
                st.offline.due = now() + 1;
                return;
            }
            let msg = Signal {
                op: "permit".into(),
                mapping: b.id.clone(),
                revision: Some(b.revision),
                protocol: Some(b.protocol),
                peer: peer.clone(),
                until: Some(b.expires),
                days: Some(*days),
                candidates: udp.clone(),
                tcp: tcp.clone(),
                ..Default::default()
            };
            if st.signal(st.generation, msg).is_err() {
                st.offline.cursor = count - 1;
                st.offline.due = now() + 5;
                return;
            }
        }
    }
}
// A phone behind a filtering gateway may still be able to authenticate
// outbound to its paired desktop. That handshake teaches the desktop
// the actual source even if no helper exists and the user tapped on
// the desktop first. Do this once per signed hint/network, never as a
// periodic QUIC keepalive or on behalf of an unpaired device.
#[derive(Default)]
struct ReturnChecks {
    attempted: BTreeMap<String, u64>,
}
impl ReturnChecks {
    fn candidate(st: &State, peer: &str) -> Option<(u64, SocketAddr)> {
        let grant = st.profile.personal.paired(peer)?;
        if !st.offline_peer(peer)
            || st.recent_quic(peer)
            || st.profile.personal.helper.is_some()
            || !st.profile.personal.transport.quic()
        {
            return None;
        }
        let hints = &grant.hints;
        let fresh = hints.expires == 0 || hints.expires > now();
        let addr = hints
            .fixed
            .iter()
            .chain(hints.udp.iter().filter(|_| fresh))
            .copied()
            .find(|&a| crate::stun::refresh::public(a))?;
        Some((grant.hints.at, addr))
    }
    fn schedule(&mut self, node: &Arc<Engine>, network: usize) {
        let next = {
            let st = node.state();
            let Some(book) = st.profile.personal.pair.as_ref() else {
                self.attempted.clear();
                return;
            };
            self.attempted.retain(|key, _| book.peers.contains_key(key));
            book.peers
                .keys()
                .filter_map(|peer| {
                    let (at, addr) = Self::candidate(&st, peer)?;
                    if self.attempted.get(peer) == Some(&at) {
                        return None;
                    }
                    let dual = st
                        .local
                        .into_iter()
                        .chain(st.alternate)
                        .any(|a| a.is_ipv6())
                        && st
                            .profile
                            .personal
                            .paired(peer)?
                            .hints
                            .udp
                            .iter()
                            .any(SocketAddr::is_ipv6);
                    Some((peer.clone(), at, addr, dual))
                })
                .take(2)
                .collect::<Vec<_>>()
        };
        for (peer, at, addr, dual) in next {
            self.attempted.insert(peer.clone(), at);
            let node = node.clone();
            tokio::spawn(async move {
                let Some(d) = node.direct.get() else {
                    return;
                };
                // Let the normal dual-stack dial use a reachable IPv6
                // route first. A late reverse callback must still match
                // the same signed peer after this grace period.
                if dual {
                    tokio::time::sleep(Duration::from_millis(380)).await;
                }
                if node.shutdown.is_cancelled()
                    || crate::connectivity::generation() != network
                    || Self::candidate(&node.state(), &peer) != Some((at, addr))
                {
                    return;
                }
                tokio::select! {
                    _=node.shutdown.cancelled()=>{},
                    _=tokio::time::timeout(Duration::from_millis(1300),d.verify_address(&node,&peer,addr))=>{}
                }
            });
        }
    }
}

pub async fn run(node: Arc<Engine>) {
    let mut tick = tokio::time::interval(Duration::from_millis(650));
    let mut last = now();
    let mut next_punch = 0;
    let mut network = crate::connectivity::generation();
    let mut since = 0;
    let mut keep = 0;
    let mut returns = ReturnChecks::default();
    #[cfg(target_os = "linux")]
    let mut routes = std::pin::pin!(crate::connectivity::watch_routes());
    #[cfg(target_os = "linux")]
    let mut watching = false;
    loop {
        let wait = async {
            tokio::select! {
                _=node.shutdown.cancelled()=>true,
                _=tick.tick()=>false,
                _=node.paired_addresses.notified()=>{
                    // Prime the signed endpoints as soon as the approval is
                    // committed. Waiting for the next periodic tick leaves
                    // the first IPv6 handshake outside a stateful firewall.
                    next_punch=0;
                    false
                }
            }
        };
        #[cfg(not(target_os = "linux"))]
        let stopping = wait.await;
        #[cfg(target_os = "linux")]
        let stopping = {
            let enabled = {
                let st = node.state();
                let pref = &st.profile.personal;
                node.opts.mode != Mode::Relay
                    && pref.pair.is_some()
                    && (pref.helper.is_some() || !pref.auto_ipv4.off())
            };
            if watching && !enabled {
                routes.set(crate::connectivity::watch_routes());
            }
            watching = enabled;
            tokio::select! {
                stop=wait=>stop,
                _=&mut routes,if enabled=>{
                    routes.set(crate::connectivity::watch_routes());
                    false
                }
            }
        };
        if !stopping {
            crate::catalog::Publisher::update(&node);
            crate::stun::behavior::schedule(&node, false);
            crate::stun::refresh::schedule(&node, false);
        }
        if !stopping && node.opts.mode != Mode::Relay {
            let time = now();
            let current = crate::connectivity::generation();
            if network != current {
                network = current;
                node.address_arrived.notify_waiters();
                returns.attempted.clear();
                node.refresh_helper.notify_one();
                // Reuse the ordinary bounded, authorized punch schedule
                // instead of waiting up to 18 seconds on a new network.
                next_punch = 0;
                since = 0;
                if node.state().profile.personal.pair.is_some() {
                    let [v4, v6] = crate::pairing::local_ips(&node);
                    let mut st = node.state();
                    st.local = v4.or(v6);
                    st.alternate = v6.filter(|ip| Some(*ip) != st.local);
                }
            }
            if time >= keep {
                let stun = {
                    let st = node.state();
                    st.profile
                        .personal
                        .offer
                        .as_ref()
                        .filter(|o| o.expires > time)
                        .and_then(|_| crate::stun::refresh::keep_server(&st, node.opts.mode))
                };
                if let Some(peer) = stun {
                    crate::stun::keep_offer(&node, peer);
                    keep = time + 14;
                }
            }
            if time >= next_punch
                && let Some(d) = node.direct.get()
            {
                let (hosts, targets) = {
                    let st = node.state();
                    let addresses: Vec<_> = st
                        .profile
                        .trusted
                        .keys()
                        .filter(|peer| {
                            !st.approved(peer)
                                && st.offline_peer(peer)
                                && !st.sessions.values().any(|s| {
                                    &s.peer == *peer && *s.path.lock().unwrap() == "direct"
                                })
                        })
                        .flat_map(|peer| st.hints_for(peer).udp)
                        .filter(|a| !a.ip().is_loopback() && !crate::direct::internal(a.ip()))
                        .collect();
                    ([st.local, st.alternate], addresses)
                };
                // Offline peers have no signaling channel to time a concurrent
                // attempt. Keep only authorized, non-LAN mappings reachable.
                if targets.is_empty() {
                    since = 0;
                } else {
                    if since == 0 {
                        since = time;
                    }
                    for batch in targets.chunks(8) {
                        d.punch(batch, hosts);
                    }
                    returns.schedule(&node, network);
                }
                next_punch = time
                    + match time.saturating_sub(since) {
                        _ if since == 0 => 1,
                        0..=10 => 1,
                        11..=45 => 4,
                        _ => 18,
                    };
            }
        }
        let persist = {
            let mut st = node.state();
            issue(&node, &mut st);
            st.file_checks.prune();
            if let Some(direct) = node.direct.get() {
                direct.expire_returns(&st);
            }
            if st.profile.personal.pair.is_some() && st.phase == "paired" {
                let phase = crate::pairing::phase(&st);
                if phase != st.phase {
                    st.set_phase(phase);
                }
            }
            if now() >= last + 300 || stopping {
                st.prune_offline();
                last = now();
                st.offline.dirty |=
                    !st.offline.grants.is_empty() || st.profile.personal.pair.is_some();
            }
            if st.offline.dirty {
                let State {
                    offline, profile, ..
                } = &mut *st;
                Some(offline.save(profile))
            } else {
                None
            }
        };
        if let Some(saved) = persist {
            let copy = node.clone();
            let ok = tokio::task::spawn_blocking(move || saved.write(&copy.store)).await;
            if !matches!(ok, Ok(Ok(()))) {
                let mut st = node.state();
                st.offline.dirty = true;
                st.event("save_failed", None);
            }
        }
        if stopping {
            break;
        }
    }
}

pub fn guess_ip(v6: bool) -> Option<IpAddr> {
    // UDP connect selects a local address. No packet leaves this socket.
    let dest = if v6 { "[2001:db8::1]:9" } else { "192.0.2.1:9" };
    let socket = std::net::UdpSocket::bind(if v6 { "[::]:0" } else { "0.0.0.0:0" }).ok()?;
    socket.connect(dest).ok()?;
    Some(socket.local_addr().ok()?.ip())
}
