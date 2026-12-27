//! Independent two-device relationships. Only public credentials leave a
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
impl Pair {
    pub fn validate(&self, p: &Profile) -> Result<()> {
        ensure!(
            p.center.is_none()
                && is_hex(&self.network, 64)
                && is_hex(&self.peer, 64)
                && p.trusted.keys().all(|id| id == &self.peer)
                && p.id != self.peer
                && self.until <= MAX_TIMESTAMP
                && self.hints.udp.len() <= 8
                && self.hints.tcp.len() <= 8,
            "invalid_profile"
        );
        Ok(())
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

pub fn inspect(input: &str) -> Result<Value> {
    let p = Packet::open(input)?;
    Ok(
        json!({"kind":p.kind,"network":p.network,"id":p.sender,"name":p.name,"target":p.target,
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
    let active = st
        .profile
        .personal
        .pair
        .as_ref()
        .is_some_and(|p| st.offline_peer(&p.peer));
    st.set_phase(if active { "paired" } else { "pair_expired" });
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
pub async fn export(
    node: &Engine,
    p: &mut Profile,
    days: Option<u8>,
    peer: Option<String>,
    fixed: Vec<SocketAddr>,
    response: Option<(&str, u64, u64, &str, &str)>,
) -> Result<Value> {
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
            .pair
            .as_ref()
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
        ensure!(
            p.network_id().is_none() && p.trusted.is_empty() && node.identity.get().is_none(),
            "already_joined"
        );
        ensure!(
            !node.store.separated()
                || node.store.network(p) == crate::store::NetworkKind::Independent,
            "wrong_network"
        );
        let cred = Credential::new(&node.store)?;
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
                id(32),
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
    if let Some(stun) = p.personal.stun {
        let observed = crate::stun::observe(node, stun)
            .await
            .context("stun_unreachable")?;
        if !hints.udp.contains(&observed) {
            hints.udp.insert(0, observed);
        }
    }
    hints.fixed = fixed.clone();
    for addr in fixed {
        if !hints.udp.contains(&addr) {
            hints.udp.insert(0, addr)
        }
    }
    hints.udp.truncate(8);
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
        nonce: id(16),
        reply,
        hints,
        expires,
        until,
        credential,
    };
    let content = packet.pack(&node.store)?;
    let hash = digest(content.as_bytes());
    if kind == "offer" {
        p.personal.offer = Some(Pending {
            credential: packet.credential.context("invalid_pair")?,
            network,
            hash: hash.clone(),
            expires,
            until,
        });
    }
    Ok(
        json!({"kind":kind,"document":content,"expires":expires,"until":until,"fingerprint":hash,"scope":"none"}),
    )
}
pub async fn import(
    node: &Engine,
    p: &mut Profile,
    input: &str,
    fingerprint: &str,
    fixed: Vec<SocketAddr>,
) -> Result<(Value, Option<Arc<Identity>>, Option<(String, Hints)>)> {
    let doc = Packet::open(input)?;
    let hash = digest(input.trim().as_bytes());
    ensure!(hash == fingerprint && p.id != doc.sender, "pair_mismatch");
    if doc.kind == "addresses" {
        let st = node.state();
        ensure!(
            p.network_id() == Some(&doc.network)
                && doc.target == p.id
                && (st.offline_peer(&doc.sender) || st.approved(&doc.sender)),
            "pair_mismatch"
        );
        ensure!(doc.hints.at >= st.signed_at(&doc.sender), "pair_expired");
        if let Some(pair) = p.personal.pair.as_mut() {
            pair.hints = doc.hints.clone();
        }
        return Ok((
            json!({"id":doc.sender,"kind":doc.kind,"expires":doc.expires}),
            None,
            Some((doc.sender, doc.hints)),
        ));
    }
    ensure!(
        !node.store.separated() || node.store.network(p) == crate::store::NetworkKind::Independent,
        "wrong_network"
    );
    ensure!(
        p.network_id().is_none()
            && p.trusted.is_empty()
            && node.identity.get().is_none()
            && node.opts.mode != Mode::Relay,
        "already_joined"
    );
    let (credential, output) = if doc.kind == "offer" {
        let result = export(
            node,
            p,
            None,
            None,
            fixed,
            Some((&doc.network, doc.until, doc.expires, &hash, &doc.sender)),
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
    let pair = Pair {
        network: doc.network,
        peer: doc.sender.clone(),
        issuer: doc.credential.context("invalid_pair")?.issuer,
        credential,
        hints: doc.hints,
        until: doc.until,
    };
    let identity = Arc::new(Identity::standalone(&node.store, &p.id, &pair)?);
    p.personal.offer = None;
    p.trusted.insert(doc.sender, doc.name);
    p.personal.pair = Some(pair);
    Ok((output, Some(identity), None))
}
