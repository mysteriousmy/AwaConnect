//! The controller authenticates under a different trust anchor from the peers.
//! Both endpoints additionally pin the subject public key of the negotiated leaf.
use crate::{model::*, store::Store};
use anyhow::{Context, Result, ensure};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use rustls::{
    ClientConfig, RootCertStore, ServerConfig, SignatureScheme,
    client::{ResolvesClientCert, Resumption, WebPkiServerVerifier, danger::ServerCertVerifier},
    crypto::aws_lc_rs::default_provider,
    pki_types::{CertificateDer, ServerName, UnixTime},
    server::{ClientHello, ResolvesServerCert, WebPkiClientVerifier},
    sign::CertifiedKey,
};
use std::sync::{Arc, RwLock};
use url::Url;

const ALPN: &[u8] = b"awaconnect-data/2";
const NETWORK_ALPN: &[u8] = b"awaconnect-data/3";
const GROUP_ALPN: &[u8] = b"awaconnect-data/4";
const RECEIPT_ALPN: &[u8] = b"awaconnect-data/5";
const STARTUP_ALPN: &[u8] = b"awaconnect-data/6";
const PORTS_ALPN: &[u8] = b"awaconnect-data/7";
const ROUTES_ALPN: &[u8] = b"awaconnect-data/8";

/// A v2 peer rejects unknown fields even inside a single network offer. Only
/// advertise those offers on a mutually negotiated v3 (or new mux) channel.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum PeerProtocol {
    Legacy,
    Networks,
    Groups,
    Receipts,
    Startup,
    Ports,
    Multiplex,
    MultiplexPorts,
    Routes,
    MultiplexRoutes,
}

impl PeerProtocol {
    pub fn negotiated(value: Option<&[u8]>, mux: bool) -> Result<Self> {
        match value {
            Some(ALPN) => Ok(Self::Legacy),
            Some(NETWORK_ALPN) => Ok(Self::Networks),
            Some(GROUP_ALPN) => Ok(Self::Groups),
            Some(RECEIPT_ALPN) => Ok(Self::Receipts),
            Some(STARTUP_ALPN) => Ok(Self::Startup),
            Some(ROUTES_ALPN) => Ok(Self::Routes),
            Some(crate::tcp::mux::ROUTES_ALPN) if mux => Ok(Self::MultiplexRoutes),
            Some(PORTS_ALPN) => Ok(Self::Ports),
            Some(crate::tcp::mux::PORTS_ALPN) if mux => Ok(Self::MultiplexPorts),
            Some(crate::tcp::mux::ALPN) if mux => Ok(Self::Multiplex),
            _ => anyhow::bail!("peer_protocol"),
        }
    }
    pub fn groups(self) -> bool {
        matches!(
            self,
            Self::Groups
                | Self::Receipts
                | Self::Startup
                | Self::Ports
                | Self::Multiplex
                | Self::MultiplexPorts
                | Self::Routes
                | Self::MultiplexRoutes
        )
    }
    pub fn receipts(self) -> bool {
        matches!(
            self,
            Self::Receipts | Self::Startup | Self::Ports | Self::Routes
        )
    }
    pub fn startup(self) -> bool {
        matches!(self, Self::Startup | Self::Ports | Self::Routes)
    }
    pub fn multiplex(self) -> bool {
        matches!(
            self,
            Self::Multiplex | Self::MultiplexPorts | Self::MultiplexRoutes
        )
    }
    pub fn port_hints(self) -> bool {
        self.routed() || matches!(self, Self::Ports | Self::MultiplexPorts)
    }
    pub fn routed(self) -> bool {
        matches!(self, Self::Routes | Self::MultiplexRoutes)
    }
    pub fn extended(self) -> bool {
        self != Self::Legacy
    }
}

pub fn leaf_id(leaf: &CertificateDer<'_>) -> Result<String> {
    let end = webpki::EndEntityCert::try_from(leaf).context("invalid_certificate")?;
    Ok(digest(end.subject_public_key_info().as_ref()))
}

pub fn check_pin(chain: Option<&[CertificateDer<'_>]>, expected: &str) -> Result<()> {
    let leaf = chain
        .and_then(|c| c.first())
        .context("missing_certificate")?;
    ensure!(leaf_id(leaf)? == expected, "identity_mismatch");
    Ok(())
}

fn roots(der: &str) -> Result<RootCertStore> {
    let mut roots = RootCertStore::empty();
    roots.add(CertificateDer::from(STANDARD.decode(der)?))?;
    Ok(roots)
}

/// A new set of independent peer issuers only affects future handshakes.
/// The operation lock serializes updates. Never hold this lock across I/O.
#[derive(Default)]
pub struct Active(RwLock<Option<Arc<Identity>>>);

impl Active {
    pub fn get(&self) -> Option<Arc<Identity>> {
        self.0.read().unwrap().clone()
    }

    pub fn set(&self, next: Arc<Identity>) -> Result<()> {
        let mut current = self.0.write().unwrap();
        ensure!(current.is_none(), "already_joined");
        *current = Some(next);
        Ok(())
    }

    pub fn replace_paired(&self, next: Arc<Identity>) {
        *self.0.write().unwrap() = Some(next);
    }
}

pub struct Identity {
    pub center: Arc<ClientConfig>,
    pub client: Arc<ClientConfig>,
    pub server: Arc<ServerConfig>,
    current: Arc<CurrentCertificate>,
}

// Share one rustls resolver across the QUIC endpoints, control channel, and
// inner relay tunnels. New handshakes see a complete old or new chain. Live
// connections retain their session keys during renewal.
#[derive(Debug)]
struct CurrentCertificate(RwLock<Arc<CertifiedKey>>);

impl ResolvesClientCert for CurrentCertificate {
    fn resolve(&self, _: &[&[u8]], _: &[SignatureScheme]) -> Option<Arc<CertifiedKey>> {
        Some(self.0.read().ok()?.clone())
    }
    fn has_certs(&self) -> bool {
        true
    }
}
impl ResolvesServerCert for CurrentCertificate {
    fn resolve(&self, _: ClientHello<'_>) -> Option<Arc<CertifiedKey>> {
        Some(self.0.read().ok()?.clone())
    }
}

// Validate both roles now, before saving a response. A broken certificate
// cannot replace a still usable one, even if the public key happens to match.
pub fn validate_issued(membership: &Membership) -> Result<()> {
    validate_peer(&membership.certificate, &membership.issuer)
}

pub fn validate_peer(certificate: &str, issuer: &str) -> Result<()> {
    let leaf = CertificateDer::from(STANDARD.decode(certificate)?);
    let ca = Arc::new(roots(issuer)?);
    let provider = Arc::new(default_provider());
    let instant = UnixTime::now();
    WebPkiClientVerifier::builder_with_provider(ca.clone(), provider.clone())
        .build()?
        .verify_client_cert(&leaf, &[], instant)?;
    WebPkiServerVerifier::builder_with_provider(ca, provider)
        .build()?
        .verify_server_cert(&leaf, &[], &ServerName::try_from(PEER_NAME)?, &[], instant)?;
    Ok(())
}

pub fn https(endpoint: &str) -> Result<Url> {
    // Refuse URLs where parsing might discard part of the supplied origin.
    let (scheme, origin) = endpoint.split_once("://").context("invalid_endpoint")?;
    let authority = origin.strip_suffix('/').unwrap_or(origin);
    ensure!(
        scheme.eq_ignore_ascii_case("https")
            && endpoint.len() <= 512
            && !authority.is_empty()
            && !authority.ends_with(':')
            && !authority.contains(['/', '\\', '@', '?', '#', '%'])
            && !authority
                .chars()
                .any(|c| c.is_control() || c.is_whitespace()),
        "invalid_endpoint"
    );
    let url = Url::parse(endpoint).context("invalid_endpoint")?;
    ensure!(
        url.scheme() == "https"
            && url.host().is_some()
            && url.port_or_known_default() != Some(0)
            && url.path() == "/"
            && url.query().is_none()
            && url.fragment().is_none()
            && url.username().is_empty()
            && url.password().is_none(),
        "invalid_endpoint"
    );
    Ok(url)
}

pub fn bootstrap(root: &str) -> Result<Arc<ClientConfig>> {
    client_for(root, b"http/1.1")
}
pub(crate) fn client_for(root: &str, alpn: &[u8]) -> Result<Arc<ClientConfig>> {
    let mut tls = ClientConfig::builder_with_provider(Arc::new(default_provider()))
        .with_protocol_versions(&[&rustls::version::TLS13])?
        .with_root_certificates(roots(root)?)
        .with_no_client_auth();
    tls.alpn_protocols = vec![alpn.to_vec()];
    tls.resumption = Resumption::disabled();
    Ok(Arc::new(tls))
}

fn local_certificate(store: &Store, user: &str, cert: &str) -> Result<Arc<CurrentCertificate>> {
    let chain = vec![CertificateDer::from(STANDARD.decode(cert)?)];
    check_pin(Some(&chain), user)?;
    let pair = store.key()?;
    #[cfg(not(target_os = "android"))]
    let signed = {
        use rustls::pki_types::{PrivateKeyDer, PrivatePkcs8KeyDer};
        let key = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(pair.serialize_der()));
        CertifiedKey::from_der(chain, key, &default_provider())?
    };
    #[cfg(target_os = "android")]
    let signed = CertifiedKey::new(chain, Arc::new(pair));
    signed.keys_match()?;
    Ok(Arc::new(CurrentCertificate(RwLock::new(Arc::new(signed)))))
}

// Only the signed invitation exchange can use this ALPN. No service or
// catalog stream can be opened before mutual device authentication.
pub(crate) fn invitation_server(
    store: &Store,
    user: &str,
    cert: &str,
    alpn: &[u8],
) -> Result<ServerConfig> {
    let mut server = ServerConfig::builder_with_provider(Arc::new(default_provider()))
        .with_protocol_versions(&[&rustls::version::TLS13])?
        .with_no_client_auth()
        .with_cert_resolver(local_certificate(store, user, cert)?);
    server.alpn_protocols = vec![alpn.to_vec()];
    server.send_tls13_tickets = 0;
    server.max_early_data_size = 0;
    Ok(server)
}

impl Identity {
    pub fn prepare_renewal(
        &self,
        membership: &Membership,
        expected: &str,
    ) -> Result<Arc<CertifiedKey>> {
        validate_issued(membership).context("invalid_certificate")?;
        let der = CertificateDer::from(STANDARD.decode(&membership.certificate)?);
        ensure!(leaf_id(&der)? == expected, "identity_mismatch");
        let key = self
            .current
            .0
            .read()
            .expect("certificate unavailable")
            .key
            .clone();
        let next = CertifiedKey::new(vec![der], key);
        next.keys_match().context("identity_mismatch")?;
        Ok(Arc::new(next))
    }

    pub fn activate(&self, key: Arc<CertifiedKey>) {
        *self.current.0.write().expect("certificate unavailable") = key;
    }

    pub fn build(store: &Store, user: &str, membership: &Membership) -> Result<Self> {
        https(&membership.endpoint)?;
        ensure!(
            membership.instance == digest(&STANDARD.decode(&membership.root)?),
            "instance_mismatch"
        );
        Self::from_parts(
            store,
            user,
            &membership.certificate,
            roots(&membership.issuer)?,
            Some(&membership.root),
        )
    }

    pub fn standalone(store: &Store, user: &str, book: &crate::pairing::Book) -> Result<Self> {
        let mut issuers = RootCertStore::empty();
        for grant in book.peers.values() {
            issuers.add(CertificateDer::from(STANDARD.decode(&grant.issuer)?))?;
        }
        // WebPKI requires a nonempty store. Only this device holds the key
        // for its own leaf, and the local ID cannot be its own peer.
        if issuers.is_empty() {
            issuers = roots(&book.credential.issuer)?;
        }
        Self::from_parts(store, user, &book.credential.certificate, issuers, None)
    }
    fn from_parts(
        store: &Store,
        user: &str,
        cert: &str,
        issuers: RootCertStore,
        controller: Option<&str>,
    ) -> Result<Self> {
        let current = local_certificate(store, user, cert)?;
        Self::configs(current, issuers, controller, false)
    }
    /// A private configuration for a single active group. Its issuers are
    /// never installed in the device, controller, pairing or service endpoint.
    pub(crate) fn member_only<'a>(&self, issuers: impl Iterator<Item = &'a str>) -> Result<Self> {
        let mut roots = RootCertStore::empty();
        for issuer in issuers {
            roots.add(CertificateDer::from(STANDARD.decode(issuer)?))?;
        }
        Self::configs(self.current.clone(), roots, None, true)
    }
    fn configs(
        current: Arc<CurrentCertificate>,
        issuers: RootCertStore,
        controller: Option<&str>,
        members: bool,
    ) -> Result<Self> {
        let protocols = if members {
            vec![b"awaconnect-members/1".to_vec()]
        } else {
            vec![
                ROUTES_ALPN.to_vec(),
                PORTS_ALPN.to_vec(),
                STARTUP_ALPN.to_vec(),
                RECEIPT_ALPN.to_vec(),
                GROUP_ALPN.to_vec(),
                NETWORK_ALPN.to_vec(),
                ALPN.to_vec(),
            ]
        };
        let provider = Arc::new(default_provider());
        let base = ClientConfig::builder_with_provider(provider.clone())
            .with_protocol_versions(&[&rustls::version::TLS13])?;
        let mut center = base
            .clone()
            .with_root_certificates(match controller {
                Some(ca) => roots(ca)?,
                None => RootCertStore::empty(),
            })
            .with_client_cert_resolver(current.clone());
        center.alpn_protocols = vec![b"http/1.1".to_vec()];
        center.enable_early_data = false;
        center.resumption = Resumption::disabled();

        let mut client = base
            .with_root_certificates(issuers.clone())
            .with_client_cert_resolver(current.clone());
        client.alpn_protocols = protocols.clone();
        client.enable_early_data = false;
        // Peer certificates use a common SAN. Require fresh mutual authentication
        // at every transport handshake, including connections over a relay.
        client.resumption = Resumption::disabled();
        let verifier =
            WebPkiClientVerifier::builder_with_provider(Arc::new(issuers), provider.clone())
                .build()?;
        let mut server = ServerConfig::builder_with_provider(provider)
            .with_protocol_versions(&[&rustls::version::TLS13])?
            .with_client_cert_verifier(verifier)
            .with_cert_resolver(current.clone());
        server.alpn_protocols = protocols;
        if !members {
            server
                .alpn_protocols
                .push(crate::mesh::peering::ALPN.to_vec());
        }
        server.send_tls13_tickets = 0;
        server.max_early_data_size = 0;
        Ok(Self {
            current,
            center: Arc::new(center),
            client: Arc::new(client),
            server: Arc::new(server),
        })
    }
}
