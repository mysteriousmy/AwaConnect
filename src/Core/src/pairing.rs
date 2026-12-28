//! Individually approved independent relationships. Only public credentials leave a
//! profile. Confirming both transcript fingerprints over a separate channel
//! is essential: a signature alone cannot authenticate an unknown sender.
use crate::{
    direct,
    engine::Engine,
    identity::{self, Identity},
    model::*,
    offline::{Hints, guess_ip},
    store::Store,
};
use anyhow::{Context, Result, bail, ensure};
use base64::{
    Engine as _,
    engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
};
use rcgen::{
    CertificateParams, CertifiedIssuer, ExtendedKeyUsagePurpose, KeyPair, KeyUsagePurpose,
    PublicKeyData, SigningKey,
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    net::{IpAddr, SocketAddr},
    sync::Arc,
};
pub(crate) mod exchange;

const MAGIC: &str = "awapair1";
const FRESH: u64 = 600;
const MAX_AGE: u64 = 30 * 86400;
const HINT_AGE: u64 = 86400;

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Credential {
    pub certificate: String,
    pub(crate) issuer: String,
}
impl Credential {
    pub(crate) fn new(store: &Store) -> Result<Self> {
        // This CA signs exactly this device's leaf. The ephemeral issuer key
        // is dropped before the document is returned and is never persisted.
        let mut root = CertificateParams::default();
        root.distinguished_name
            .push(rcgen::DnType::CommonName, format!("Awa pair {}", id(12)));
        root.is_ca = rcgen::IsCa::Ca(rcgen::BasicConstraints::Constrained(0));
        root.key_usages = vec![KeyUsagePurpose::KeyCertSign];
        let issuer = CertifiedIssuer::self_signed(
            root,
            KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256)?,
        )?;
        let mut leaf = CertificateParams::new(vec![PEER_NAME.into()])?;
        leaf.key_usages = vec![KeyUsagePurpose::DigitalSignature];
        leaf.extended_key_usages = vec![
            ExtendedKeyUsagePurpose::ServerAuth,
            ExtendedKeyUsagePurpose::ClientAuth,
        ];
        let cert = leaf.signed_by(&store.key()?, &issuer)?;
        Ok(Self {
            certificate: STANDARD.encode(cert.der()),
            issuer: STANDARD.encode(issuer.der()),
        })
    }
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Pending {
    credential: Credential,
    network: String,
    hash: String,
    pub expires: u64,
    until: u64,
}
impl Pending {
    fn matches(&self, local: &str, doc: &Packet) -> bool {
        doc.kind == "reply"
            && doc.target == local
            && doc.sender != local
            && self.network == doc.network
            && self.hash == doc.reply
            && self.expires == doc.expires
            && self.until == doc.until
            && self.expires > now()
    }
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Pair {
    pub credential: Credential,
    pub network: String,
    pub issuer: String,
    pub peer: String,
    pub hints: Hints,
    pub until: u64,
}
/// An edge is a device pin, its issuer, addresses and an independent
/// deadline. Never extend an edge when adding another phone.
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Grant {
    pub issuer: String,
    pub hints: Hints,
    pub until: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub home: Option<String>,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Book {
    pub credential: Credential,
    pub network: String,
    pub peers: std::collections::BTreeMap<String, Grant>,
}

/// Read the original one-phone profile without ever re-trusting a revoked
/// device. The profile's explicit trusted set is reconciled on load.
pub fn read_book<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Option<Book>, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Stored {
        Multi(Book),
        Single(Pair),
    }
    Ok(
        Option::<Stored>::deserialize(d)?.map(|stored| match stored {
            Stored::Multi(book) => book,
            Stored::Single(pair) => Book {
                credential: pair.credential,
                network: pair.network,
                peers: [(
                    pair.peer,
                    Grant {
                        issuer: pair.issuer,
                        hints: pair.hints,
                        until: pair.until,
                        home: None,
                    },
                )]
                .into(),
            },
        }),
    )
}

impl Book {
    pub fn validate(&self, p: &Profile) -> Result<()> {
        ensure!(
            p.center.is_none()
                && is_hex(&self.network, 64)
                && self.peers.len() <= 64
                && self.peers.keys().eq(p.trusted.keys())
                && self.peers.iter().all(|(peer, g)| is_hex(peer, 64)
                    && peer != &p.id
                    && g.until <= MAX_TIMESTAMP
                    && g.hints.udp.len() <= 8
                    && g.hints.tcp.len() <= 8
                    && g.hints.fixed.len() <= 4
                    && g.home.as_ref().is_none_or(|n| is_hex(n, 64))),
            "invalid_profile"
        );
        Ok(())
    }
}

pub(crate) fn can_pair(node: &Engine, p: &Profile) -> Result<()> {
    ensure!(
        node.opts.mode != Mode::Relay && p.center.is_none() && p.personal.account.is_none(),
        "already_joined"
    );
    ensure!(
        !node.store.separated() || node.store.network(p) == crate::store::NetworkKind::Independent,
        "wrong_network"
    );
    Ok(())
}

pub(crate) fn phase(st: &crate::engine::State) -> &'static str {
    if st.profile.trusted.is_empty() {
        "unpaired"
    } else if st.profile.trusted.keys().any(|k| st.offline_peer(k)) {
        "paired"
    } else {
        "pair_expired"
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Packet {
    kind: String,
    network: String,
    sender: String,
    name: String,
    key: String,
    target: String,
    nonce: String,
    reply: String,
    hints: Hints,
    expires: u64,
    until: u64,
    credential: Option<Credential>,
    // Extra invitations cannot change the configuration of a live data
    // socket. The short-lived return addresses are never saved as data hints.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    callback: Vec<SocketAddr>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    home: Option<String>,
}

pub fn sign(store: &Store, data: &[u8]) -> Result<String> {
    Ok(URL_SAFE_NO_PAD.encode(SigningKey::sign(&store.key()?, data)?))
}
pub fn verify(sender: &str, key: &str, data: &[u8], signature: &str) -> Result<()> {
    let der = STANDARD.decode(key)?;
    ensure!(digest(&der) == sender, "identity_mismatch");
    crate::offline::verify_p256(&der, data, &URL_SAFE_NO_PAD.decode(signature)?)
}
impl Packet {
    fn pack(&self, store: &Store) -> Result<String> {
        let body = format!(
            "{MAGIC}.{}",
            URL_SAFE_NO_PAD.encode(serde_json::to_vec(self)?)
        );
        let sig = sign(store, body.as_bytes())?;
        Ok(format!("{body}.{sig}"))
    }
    fn open(input: &str) -> Result<Self> {
        let stripped = input.trim();
        ensure!(input.len() <= 16384, "invalid_pair");
        let (body, sig) = stripped.rsplit_once('.').context("invalid_pair")?;
        let (magic, b64) = body.split_once('.').context("invalid_pair")?;
        ensure!(magic == MAGIC, "invalid_pair");
        let p: Self = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(b64).context("invalid_pair")?)
            .context("invalid_pair")?;
        ensure!(
            name_ok(&p.name)
                && is_hex(&p.network, 64)
                && is_hex(&p.nonce, 32)
                && is_hex(&p.sender, 64),
            "invalid_pair"
        );
        verify(&p.sender, &p.key, body.as_bytes(), sig).context("invalid_pair")?;
        let ttl = if p.kind == "addresses" {
            HINT_AGE
        } else {
            FRESH
        };
        ensure!(
            p.hints.at <= now() + 5
                && p.expires > now()
                && p.expires <= p.hints.at + ttl
                && p.until >= p.expires
                && p.until <= p.hints.at + MAX_AGE
                && p.until <= MAX_TIMESTAMP,
            "pair_expired"
        );
        ensure!(p.hints.expires == p.hints.at + HINT_AGE, "invalid_pair");
        ensure!(
            p.hints.fixed.len() <= 4 && p.hints.fixed.iter().all(|a| direct::allowed(*a, false)),
            "invalid_pair"
        );
        for list in [&p.hints.udp, &p.hints.tcp] {
            ensure!(
                list.len() <= 8 && list.iter().all(|a| direct::allowed(*a, true)),
                "invalid_pair"
            );
        }
        ensure!(
            p.callback.is_empty()
                || p.kind == "offer"
                    && p.callback.len() <= 8
                    && p.callback.iter().all(|a| direct::allowed(*a, true)),
            "invalid_pair"
        );
        ensure!(
            p.home
                .as_ref()
                .is_none_or(|home| p.kind == "reply" && is_hex(home, 64)),
            "invalid_pair"
        );
        match p.kind.as_str() {
            "offer" | "reply" => {
                ensure!(
                    if p.kind == "offer" {
                        p.target.is_empty() && p.reply.is_empty()
                    } else {
                        is_hex(&p.target, 64) && is_hex(&p.reply, 64)
                    },
                    "invalid_pair"
                );
                let cred = p.credential.as_ref().context("invalid_pair")?;
                identity::validate_peer(&cred.certificate, &cred.issuer).context("invalid_pair")?;
                let der =
                    rustls::pki_types::CertificateDer::from(STANDARD.decode(&cred.certificate)?);
                ensure!(identity::leaf_id(&der)? == p.sender, "identity_mismatch");
            }
            "addresses" => ensure!(
                p.credential.is_none() && p.reply.is_empty() && is_hex(&p.target, 64),
                "invalid_pair"
            ),
            _ => bail!("invalid_pair"),
        }
        Ok(p)
    }
}

impl Packet {
    fn return_addresses(&self) -> &[SocketAddr] {
        if self.callback.is_empty() {
            direct::traversal::files::invitation(&self.nonce, &self.hints)
        } else {
            &self.callback
        }
    }
    fn public_ipv6(&self) -> bool {
        self.return_addresses()
            .iter()
            .any(|addr| global_v6(addr.ip()))
    }
}

fn global_v6(ip: IpAddr) -> bool {
    matches!(ip, IpAddr::V6(v6) if v6.octets()[0] & 0xe0 == 0x20)
}

#[test]
fn manual_reply_does_not_mistake_a_local_address_for_ipv6_reachability() {
    for address in [
        "192.0.2.7",
        "10.10.1.1",
        "::",
        "::1",
        "::ffff:192.0.2.7",
        "fe80::1",
        "fd11::1",
        "ff02::1",
    ] {
        assert!(!global_v6(address.parse().unwrap()));
    }
    assert!(global_v6("2001:db8::1".parse().unwrap()));
}

pub fn inspect(input: &str) -> Result<Value> {
    inspect_for(input, None)
}

pub fn inspect_for(input: &str, node: Option<&Engine>) -> Result<Value> {
    let p = Packet::open(input)?;
    // Look up the local route without sending a probe. A dual-stack
    // wildcard socket alone says nothing about internet IPv6 access.
    let prefer_reply = p.kind == "offer"
        && !(p.public_ipv6()
            && match node {
                Some(node) if !node.opts.advertise.is_empty() => {
                    local_candidates(node).into_iter().any(global_v6)
                }
                _ => guess_ip(true).is_some_and(global_v6),
            });
    Ok(
        json!({"kind":p.kind,"network":p.network,"id":p.sender,"name":p.name,"target":p.target,
        "preferReply":prefer_reply,
        "expires":p.expires,"until":p.until,"fingerprint":digest(input.trim().as_bytes()),"hints":p.hints,"scope":"none"}),
    )
}
fn local_candidates(node: &Engine) -> Vec<IpAddr> {
    if node.opts.advertise.is_empty() {
        return crate::interfaces::pairing();
    }
    // Preserve explicit overrides, including loopback-only isolated labs.
    let mut list = [None; 2];
    for ip in &node.opts.advertise {
        list[usize::from(ip.is_ipv6())] = Some(*ip)
    }
    if !list.iter().flatten().any(IpAddr::is_loopback) {
        for (i, ip) in list.iter_mut().enumerate() {
            *ip = ip.or_else(|| guess_ip(i == 1))
        }
    }
    list.into_iter()
        .flatten()
        .chain(node.opts.advertise.iter().copied())
        .collect()
}

pub fn local_ips(node: &Engine) -> [Option<IpAddr>; 2] {
    let candidates = local_candidates(node);
    [
        candidates.iter().copied().find(IpAddr::is_ipv4),
        candidates.iter().copied().find(IpAddr::is_ipv6),
    ]
}

pub fn start(node: &Engine) {
    let [v4, v6] = local_ips(node);
    let mut st = node.state();
    st.local = v4.or(v6);
    st.alternate = v6.filter(|ip| Some(*ip) != st.local);
    let next = phase(&st);
    st.set_phase(next);
}

fn initial_hints(node: &Engine, tcp: bool) -> Result<Hints> {
    let mut ports = node.store.previous_ports();
    let mut udp = vec![];
    for ip in local_candidates(node) {
        let index = usize::from(ip.is_ipv6());
        ports[index] = direct::Direct::reserve(node, index, ports[index])?;
        let addr = SocketAddr::new(ip, ports[index]);
        if direct::allowed(addr, true) && !udp.contains(&addr) {
            udp.push(addr);
        }
    }
    node.store.remember_ports(ports)?;
    Ok(Hints::new(udp.clone(), if tcp { udp } else { vec![] }))
}
use direct::traversal::files::AddressHalf;

pub(crate) struct AddressUpdate {
    pub(crate) peer: String,
    pub(crate) hints: Hints,
    pub(crate) temporary: Option<AddressHalf>,
}

pub(crate) async fn export(
    node: &Engine,
    p: &mut Profile,
    days: Option<u8>,
    peer: Option<String>,
    fixed: Vec<SocketAddr>,
    response: Option<(&str, u64, u64, &str, &str)>,
    callback: Vec<SocketAddr>,
) -> Result<(Value, Option<AddressHalf>)> {
    ensure!(
        node.opts.mode != Mode::Relay
            && fixed.len() <= 4
            && fixed.iter().all(|a| direct::allowed(*a, false)),
        "invalid_request"
    );
    let (kind, network, target, reply, expires, until, credential) = if let Some(peer) = peer {
        let st = node.state();
        ensure!(st.offline_peer(&peer) || st.approved(&peer), "forbidden");
        let until = p
            .personal
            .paired(&peer)
            .map_or(now() + HINT_AGE, |p| p.until.min(now() + HINT_AGE));
        (
            "addresses",
            p.network_id().context("not_ready")?.to_owned(),
            peer,
            String::new(),
            until,
            until,
            None,
        )
    } else {
        can_pair(node, p)?;
        let cred = match &p.personal.pair {
            Some(book) => book.credential.clone(),
            None => Credential::new(&node.store)?,
        };
        if let Some((network, until, expires, reply, to)) = response {
            (
                "reply",
                network.into(),
                to.to_string(),
                reply.to_string(),
                expires,
                until,
                Some(cred),
            )
        } else {
            let d = days.unwrap_or(7);
            ensure!(matches!(d, 1 | 7 | 30), "invalid_request");
            (
                "offer",
                p.network_id().map(str::to_owned).unwrap_or_else(|| id(32)),
                String::new(),
                String::new(),
                now() + FRESH,
                now() + 86400 * u64::from(d),
                Some(cred),
            )
        }
    };
    let mut hints = if let Some(direct) = node.direct.get() {
        let candidates = local_candidates(node);
        let st = node.state();
        Hints::new(
            direct.candidates(&st, &candidates),
            crate::tcp::candidates(&st, &candidates),
        )
    } else {
        initial_hints(node, p.personal.tcp)?
    };
    // A mutually authenticated helper already observes this socket. Do
    // not need a second operator to provide a current public candidate.
    if let Some(observed) = node
        .state()
        .helper
        .endpoint()
        .filter(|a| crate::stun::refresh::public(*a))
        && !hints.udp.contains(&observed)
    {
        hints.udp.insert(0, observed);
    }
    let primary = crate::stun::refresh::for_export(node, &p.personal).await?;
    if let Some(observed) = primary
        && !hints.udp.contains(&observed)
    {
        hints.udp.insert(0, observed);
    }
    hints.fixed = fixed.clone();
    for addr in fixed {
        if !hints.udp.contains(&addr) {
            hints.udp.insert(0, addr)
        }
    }
    hints.udp.truncate(8);
    let samples = if kind != "addresses"
        || (p.center.is_none() && p.personal.paired(&target).is_some())
    {
        direct::traversal::files::Bundle::collect(node, &p.personal, &mut hints, expires, primary)
            .await
    } else {
        None
    };
    ensure!(
        !hints.udp.is_empty() || !hints.tcp.is_empty(),
        "no_candidates"
    );
    hints.expires = hints.at + HINT_AGE;
    let packet = Packet {
        kind: kind.into(),
        network: network.clone(),
        sender: p.id.clone(),
        name: p.name.clone(),
        key: STANDARD.encode(node.store.key()?.subject_public_key_info()),
        target,
        nonce: samples
            .as_ref()
            .map_or_else(|| id(16), direct::traversal::files::Bundle::nonce),
        reply,
        hints,
        expires,
        until,
        credential,
        callback,
        home: p
            .network_id()
            .filter(|net| kind == "reply" && *net != network)
            .map(str::to_owned),
    };
    let content = packet.pack(&node.store)?;
    let has_public_ipv6 = packet.public_ipv6();
    let hash = digest(content.as_bytes());
    let update = if kind == "addresses" {
        samples.map(|bundle| AddressHalf::export(&packet.target, &hash, packet.hints.at, bundle))
    } else {
        node.state().file_checks.issue(&hash, samples);
        None
    };
    if kind == "offer" {
        p.personal.offer = Some(Pending {
            credential: packet.credential.context("invalid_pair")?,
            network,
            hash: hash.clone(),
            expires,
            until,
        });
    }
    let has_public_ipv4 = packet
        .hints
        .udp
        .iter()
        .chain(packet.hints.tcp.iter())
        .copied()
        .any(crate::stun::refresh::public);
    Ok((
        json!({"kind":kind,"document":content,"expires":expires,"until":until,"fingerprint":hash,"scope":"none",
            "hasPublicIpv4":has_public_ipv4, "hasPublicIpv6":has_public_ipv6}),
        update,
    ))
}
pub(crate) async fn import(
    node: &Engine,
    p: &mut Profile,
    input: &str,
    fingerprint: &str,
    fixed: Vec<SocketAddr>,
) -> Result<(Value, Option<Arc<Identity>>, Option<AddressUpdate>)> {
    let mut doc = Packet::open(input)?;
    let hash = digest(input.trim().as_bytes());
    ensure!(hash == fingerprint && p.id != doc.sender, "pair_mismatch");
    if doc.kind == "addresses" {
        let st = node.state();
        ensure!(
            p.network_for(&doc.sender) == Some(&doc.network)
                && doc.target == p.id
                && (st.offline_peer(&doc.sender) || st.approved(&doc.sender)),
            "pair_mismatch"
        );
        ensure!(doc.hints.at >= st.signed_at(&doc.sender), "pair_expired");
        let temporary =
            AddressHalf::import(&doc.sender, &hash, doc.expires, &doc.nonce, &mut doc.hints);
        if let Some(pair) = p
            .personal
            .pair
            .as_mut()
            .and_then(|b| b.peers.get_mut(&doc.sender))
        {
            pair.hints = doc.hints.clone();
        }
        return Ok((
            json!({"id":doc.sender,"kind":doc.kind,"expires":doc.expires}),
            None,
            Some(AddressUpdate {
                peer: doc.sender,
                hints: doc.hints,
                temporary,
            }),
        ));
    }
    can_pair(node, p)?;
    ensure!(
        p.trusted.len() < 64 || p.trusted.contains_key(&doc.sender),
        "capacity"
    );
    let (credential, output) = if doc.kind == "offer" {
        let (result, _) = export(
            node,
            p,
            None,
            None,
            fixed,
            Some((&doc.network, doc.until, doc.expires, &hash, &doc.sender)),
            vec![],
        )
        .await?;
        let answer = Packet::open(result["document"].as_str().context("invalid_pair")?)?;
        (answer.credential.context("invalid_pair")?, result)
    } else {
        let pending = p.personal.offer.take().context("pair_mismatch")?;
        ensure!(pending.matches(&p.id, &doc), "pair_mismatch");
        (
            pending.credential,
            json!({"id":doc.sender,"kind":"paired","until":doc.until}),
        )
    };
    let (own, receipt) = if doc.kind == "reply" {
        (doc.reply.as_str(), hash.as_str())
    } else {
        let ours = output["fingerprint"].as_str().context("invalid_pair")?;
        (ours, ours)
    };
    // The local invitation determines a new device’s own network. A scanner
    // can already belong to a different group, recorded on this edge only.
    let grant = Grant {
        issuer: doc.credential.context("invalid_pair")?.issuer,
        hints: doc.hints,
        until: doc.until,
        home: doc.home,
    };
    let identity = install(
        node,
        p,
        doc.sender.clone(),
        doc.name,
        credential,
        doc.network,
        grant,
    )?;
    // A tentative QR reply is prepared before the scanner confirms.
    // Strip short-lived endpoints from the grant, but do not use them
    // until the exact receipt has been committed by the configuration API.
    if let Some(pair) = p
        .personal
        .pair
        .as_mut()
        .and_then(|b| b.peers.get_mut(&doc.sender))
    {
        node.state()
            .file_checks
            .prepare(own, receipt, &doc.sender, &doc.nonce, &mut pair.hints);
    }
    Ok((output, Some(identity), None))
}

pub(crate) fn install(
    node: &Engine,
    p: &mut Profile,
    peer: String,
    name: String,
    credential: Credential,
    offered: String,
    mut grant: Grant,
) -> Result<Arc<Identity>> {
    can_pair(node, p)?;
    ensure!(
        p.trusted.len() < 64 || p.trusted.contains_key(&peer),
        "capacity"
    );
    ensure!(grant.until > now() && p.id != peer, "pair_expired");
    let book = p.personal.pair.get_or_insert_with(|| Book {
        credential: credential.clone(),
        network: offered.clone(),
        peers: Default::default(),
    });
    ensure!(
        credential.certificate == book.credential.certificate,
        "pair_mismatch"
    );
    let remote = grant.home.take().unwrap_or(offered);
    grant.home = (remote != book.network).then_some(remote);
    if let Some(previous) = book.peers.get(&peer) {
        // A newer invitation must never silently move an already trusted
        // device to a different realm or replace its issuer.
        ensure!(
            previous.issuer == grant.issuer && previous.home == grant.home,
            "pair_mismatch"
        );
    }
    book.peers.insert(peer.clone(), grant);
    let identity = Arc::new(Identity::standalone(&node.store, &p.id, book)?);
    p.personal.offer = None;
    p.trusted.insert(peer, name);
    Ok(identity)
}
