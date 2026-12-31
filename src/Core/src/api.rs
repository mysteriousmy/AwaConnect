//! Single operation surface used by the native UI, WebAssembly UI and CLI.
use crate::{
    catalog::{self, Bundle, Preset},
    engine::{Engine, Listener, reason},
    flow::Bound,
    http,
    identity::Identity,
    mesh::{self, Kind, Network, Prefix},
    model::*,
};
use anyhow::{Context, Result, bail, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{collections::BTreeSet, net::SocketAddr, sync::Arc};
use tokio_util::sync::CancellationToken;

#[derive(Serialize, Deserialize, clap::Subcommand)]
#[serde(tag = "op", rename_all = "camelCase", deny_unknown_fields)]
pub enum Action {
    /// Local device, roster, mappings, sessions and counters.
    Status {},
    /// Inspect network behavior without printing endpoints. --refresh only
    /// probes services explicitly enabled in paths.
    Nat {
        /// Compare the center observation with one Cloudflare STUN lookup on the QUIC socket.
        #[arg(long, conflicts_with = "refresh")]
        #[serde(default)]
        compare: bool,
        #[arg(long)]
        #[serde(default)]
        refresh: bool,
    },
    /// Change device-wide appearance and GitHub update preferences. Omitted fields are kept.
    Preferences {
        #[arg(long, value_enum)]
        theme: Option<crate::updates::Hue>,
        #[arg(long)]
        dark: Option<bool>,
        #[arg(long)]
        reduced: Option<bool>,
        #[arg(long)]
        #[serde(rename = "autoUpdate")]
        auto_update: Option<bool>,
    },
    /// Query the latest stable GitHub release. No download or installation.
    Updates {
        #[arg(long)]
        #[serde(default)]
        automatic: bool,
    },
    /// Redacted data only. No names, keys, endpoint addresses or identifiers.
    Diagnose {},
    /// Request a new device certificate for this exact key via authenticated TLS.
    Renew {},
    /// Verify and save a new HTTPS address for the same pinned instance. Ends all streams.
    Relocate {
        #[arg(long)]
        endpoint: String,
        #[arg(long)]
        fingerprint: String,
    },
    /// Redeem an invitation after checking the independent instance fingerprint.
    #[command(skip)]
    Join {
        invite: Invitation,
        fingerprint: String,
        name: Option<String>,
    },
    /// Confirm a full public key fingerprint verified out of band.
    Trust {
        /// Require the configTag from a previous status snapshot.
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        id: String,
    },
    /// Stop access by one device and remove its pin.
    Untrust {
        #[arg(long)]
        id: String,
    },
    /// Request just the services this trusted device shares with us.
    Discover {
        #[arg(long)]
        id: String,
        #[arg(long, value_enum,default_value_t=Mode::Auto)]
        #[serde(default)]
        mode: Mode,
        /// Apply the configured retry budget before falling back to the relay.
        #[arg(long)]
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        retry: bool,
    },
    /// Check a saved Moonlight loopback entry through its normal TCP route.
    CheckMoonlight {
        #[arg(long)]
        id: String,
    },
    /// Inspect an individual or grouped share locally, without binding ports.
    Preview {
        #[arg(long)]
        code: String,
    },
    /// Show exact local adapter settings. This action never creates an interface.
    NetworkPlan {
        #[arg(long)]
        id: String,
    },
    /// List eligible private routes on this gateway. No peers are contacted.
    LanRoutes,
    /// Replace one LAN grant. Current sessions close, and both sides must review the new routes.
    UpdateLan {
        #[arg(long)]
        id: String,
        #[arg(long)]
        subnet: Option<Prefix>,
        #[command(flatten)]
        #[serde(default, skip_serializing_if = "mesh::Routing::empty")]
        routing: mesh::Routing,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
    },
    /// Set the receiver's local subnet alias. Stop the link before changing it.
    NetworkAlias {
        #[arg(long)]
        id: String,
        /// auto, next, off, or a private CIDR with the same prefix length.
        #[arg(long)]
        alias: String,
        /// The original prefix to change. Defaults to the first subnet.
        #[arg(long)]
        #[serde(skip_serializing_if = "Option::is_none")]
        subnet: Option<Prefix>,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
    },
    /// Close only this adapter and drop its leased IP session.
    NetworkDown {
        #[arg(long)]
        id: String,
    },
    /// Share a point-to-point virtual network with one trusted device.
    PublishNetwork {
        #[arg(long)]
        days: Option<u8>,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        name: String,
        #[arg(long)]
        peer: String,
        #[arg(long)]
        host: Option<std::net::Ipv4Addr>,
        /// Linux or OpenWrt only. Canonical private IPv4 CIDR, /16 through /32.
        #[arg(long)]
        subnet: Option<Prefix>,
        #[command(flatten)]
        #[serde(default, skip_serializing_if = "mesh::Routing::empty")]
        routing: mesh::Routing,
        /// Virtual network profile. Only classic permits --subnet. Bridge and exit are point-to-point.
        #[arg(long, value_enum, default_value = "classic")]
        #[serde(default, skip_serializing_if = "Kind::classic")]
        kind: Kind,
        /// Link MTU (1280 through 1500).
        #[arg(long,default_value_t=mesh::default_mtu())]
        #[serde(
            default = "mesh::default_mtu",
            skip_serializing_if = "mesh::standard_mtu"
        )]
        mtu: u16,
        #[arg(long, default_value_t = 0)]
        #[serde(default)]
        expires: u64,
    },
    /// Create individually revocable edges sharing the same virtual adapter.
    PublishMesh {
        #[arg(long)]
        days: Option<u8>,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        name: String,
        #[arg(long, value_delimiter = ',')]
        allow: Vec<String>,
        /// Allow the selected members to reach one another through this device.
        #[arg(long)]
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        interconnect: bool,
        /// Try short-lived QUIC links for group traffic only. Requires --interconnect.
        #[arg(long, requires = "interconnect")]
        #[serde(
            default,
            rename = "memberDirect",
            skip_serializing_if = "std::ops::Not::not"
        )]
        member_direct: bool,
        /// Expose only the specified LAN destination(s), never the gateway itself.
        #[arg(long)]
        subnet: Option<Prefix>,
        #[command(flatten)]
        #[serde(default, skip_serializing_if = "mesh::Routing::empty")]
        routing: mesh::Routing,
        /// Virtual network profile. Only classic permits --subnet. Bridge and exit are point-to-point.
        #[arg(long, value_enum, default_value = "classic")]
        #[serde(default, skip_serializing_if = "Kind::classic")]
        kind: Kind,
        /// Link MTU (1280 through 1500).
        #[arg(long,default_value_t=mesh::default_mtu())]
        #[serde(
            default = "mesh::default_mtu",
            skip_serializing_if = "mesh::standard_mtu"
        )]
        mtu: u16,
        #[arg(long, default_value_t = 0)]
        #[serde(default)]
        expires: u64,
    },
    /// Publish a named app and all its TCP/UDP services atomically.
    Preset {
        #[arg(long)]
        days: Option<u8>,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        name: String,
        #[arg(long, value_enum)]
        preset: Preset,
        #[arg(long)]
        host: std::net::IpAddr,
        #[arg(long, value_delimiter = ',')]
        allow: Vec<String>,
        #[arg(long, default_value_t = 0)]
        #[serde(default)]
        expires: u64,
    },
    /// Activate all ports in an app together. LAN binding requires one explicit source.
    Connect {
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        code: String,
        #[arg(long)]
        bind: Option<std::net::IpAddr>,
        #[arg(long)]
        source: Option<std::net::Ipv4Addr>,
        #[arg(long)]
        port: Option<u16>,
        /// For a routed LAN only. Omit to handle conflicts automatically.
        #[arg(long)]
        #[serde(skip_serializing_if = "Option::is_none")]
        alias: Option<String>,
        #[arg(long,value_enum,default_value_t=Mode::Auto)]
        #[serde(default)]
        mode: Mode,
    },
    /// Publish one fixed service. An empty allow list is private.
    Publish {
        #[arg(long)]
        days: Option<u8>,
        /// Require the configTag from a previous status snapshot.
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        name: String,
        #[arg(long, value_enum)]
        protocol: Protocol,
        #[arg(long)]
        target: SocketAddr,
        /// Suggest the target's port for automatic loopback listeners. Fall back if busy.
        #[arg(long)]
        #[serde(
            default,
            rename = "samePort",
            skip_serializing_if = "std::ops::Not::not"
        )]
        same_port: bool,
        #[arg(long, value_delimiter = ',')]
        #[serde(default)]
        allow: Vec<String>,
        #[arg(long, default_value_t = 0)]
        #[serde(default)]
        expires: u64,
    },
    /// Replace an allow list and expiry, incrementing the mapping version.
    Permit {
        /// Require the configTag from a previous status snapshot.
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        id: String,
        /// Change same-port preference for a custom TCP/UDP service. Omit to keep it.
        #[arg(long, num_args = 0..=1, default_missing_value = "true")]
        #[serde(rename = "samePort", skip_serializing_if = "Option::is_none")]
        same_port: Option<bool>,
        #[arg(long, value_delimiter = ',')]
        #[serde(default)]
        allow: Vec<String>,
        #[arg(long, default_value_t = 0)]
        #[serde(default)]
        expires: u64,
    },
    /// Create a public mapping description without address or credentials.
    Export {
        #[arg(long)]
        id: String,
    },
    /// Import a shared mapping and listen only on a loopback socket.
    Attach {
        /// Require the configTag from a previous status snapshot.
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        code: String,
        #[arg(long, default_value = "127.0.0.1:0")]
        listen: SocketAddr,
        #[arg(long,value_enum,default_value_t=Mode::Auto)]
        #[serde(default)]
        mode: Mode,
    },
    /// Change the local listener, policy or version of an imported mapping.
    Edit {
        /// Require the configTag from a previous status snapshot.
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        id: String,
        #[arg(long)]
        code: Option<String>,
        #[arg(long)]
        listen: Option<SocketAddr>,
        #[arg(long, value_enum)]
        mode: Option<Mode>,
    },
    /// Resume a saved mapping.
    Enable {
        /// Require the configTag from a previous status snapshot.
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
        #[arg(long)]
        id: String,
    },
    /// Revoke active sessions and stop listening for a mapping.
    Disable {
        #[arg(long)]
        id: String,
    },
    /// Forget a mapping.
    Remove {
        #[arg(long)]
        id: String,
    },
    /// End one active flow without changing its mapping.
    Disconnect {
        #[arg(long)]
        id: String,
    },
    /// End this device's live connections while retaining its trusted pin and permissions.
    DisconnectPeer {
        #[arg(long)]
        id: String,
    },
    /// Discard controller state and reconnect now.
    Reconnect {},
    /// Open the installed WebAssembly console on loopback until disabled or restarted.
    WebEnable {
        #[arg(long, default_value_t = 0)]
        #[serde(default)]
        port: u16,
    },
    /// Close the listener and revoke the active session and outstanding code.
    WebDisable {},
    /// Request a one-time local web login code.
    WebCode {},
    /// Expire all web sessions and outstanding codes.
    WebLock {},
    /// Log out the current browser.
    #[command(skip)]
    Logout {},
    /// Allow the specified peer to continue direct access to this share during an outage. Zero removes the permission.
    Offline {
        #[arg(long)]
        id: String,
        #[arg(long)]
        peer: String,
        #[arg(long)]
        days: u8,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
    },
    /// Review the private default gateway fingerprint before consenting to port mapping.
    Gateway {},
    /// Review a helper card without making a network request.
    HelperPreview {
        #[arg(long)]
        card: String,
    },
    /// Public helper card with no private credentials.
    HelperCard {},
    /// Public center card and account only. Never serialize a membership or login receipt.
    LoginCard {},
    /// Configure outbound transport, direct TCP, LAN discovery, and relay carrier.
    Paths {
        /// Pin new outbound connections. quic/tcp are direct only, relay forbids direct.
        #[arg(long)]
        #[serde(skip_serializing_if = "Option::is_none")]
        transport: Option<crate::offline::Outbound>,
        /// Extra coordinated IPv4 attempts in automatic mode (0-4, default 2).
        #[arg(long)]
        #[serde(rename = "traversalRetries", skip_serializing_if = "Option::is_none")]
        traversal_retries: Option<u8>,
        #[arg(long)]
        tcp: Option<bool>,
        #[arg(long)]
        lan: Option<bool>,
        /// Exact gateway token returned by gateway. Use "off" to revoke consent.
        #[arg(long)]
        gateway: Option<String>,
        /// Optional STUN server IP:port for signed file exchanges. Set "off" to clear.
        #[arg(long)]
        stun: Option<String>,
        /// Automatic IPv4 discovery for independent pairs. Cloudflare is
        /// opt-in. For a self-hosted service use custom with --stun IP:port.
        #[arg(long, value_enum)]
        #[serde(rename = "autoIpv4", skip_serializing_if = "Option::is_none")]
        auto_ipv4: Option<crate::stun::refresh::Provider>,
        /// Enable optional UDP NAT discovery with your STUN service and
        /// share the result category (no addresses) on authenticated catalogs.
        #[arg(long)]
        #[serde(rename = "natCheck", skip_serializing_if = "Option::is_none")]
        nat_check: Option<bool>,
        /// Trusted helper card. Use off to remove it.
        #[arg(long)]
        helper: Option<String>,
        #[arg(long)]
        #[serde(rename = "helperRelay")]
        helper_relay: Option<bool>,
        #[arg(long)]
        #[serde(rename = "mapTcp")]
        map_tcp: Option<bool>,
        #[arg(long)]
        punch: Option<bool>,
        #[arg(long)]
        carrier: Option<crate::offline::Carrier>,
        #[arg(long)]
        personal: Option<bool>,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
    },
    #[command(skip)]
    PairInspect { document: String },
    #[command(skip)]
    PairExport {
        days: Option<u8>,
        peer: Option<String>,
        #[serde(default)]
        fixed: Vec<SocketAddr>,
        #[serde(default, rename = "autoReply")]
        auto_reply: bool,
    },
    #[command(skip)]
    PairSend {
        document: String,
        fingerprint: String,
        #[serde(default)]
        fixed: Vec<SocketAddr>,
    },
    #[command(skip)]
    PairFinish {
        ticket: String,
        fingerprint: String,
        #[serde(default)]
        manual: bool,
    },
    #[command(skip)]
    PairCancel {
        ticket: String,
        #[serde(default)]
        reject: bool,
    },
    #[command(skip)]
    PairImport {
        document: String,
        fingerprint: String,
        #[serde(default)]
        fixed: Vec<SocketAddr>,
    },
    /// Retrieve the public center card for a management domain.
    Center {
        #[arg(long)]
        center: String,
    },
    #[command(skip)]
    Login {
        center: String,
        account: String,
        password: String,
        name: Option<String>,
    },
    #[command(skip)]
    Transfer {
        code: String,
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
    },
    /// Confirm or deny a pending personal device from a managing device.
    Review {
        #[arg(long)]
        id: String,
        #[arg(long, default_value = "")]
        code: String,
        #[arg(long)]
        approve: bool,
    },
    /// Pause all outgoing shares, or resume only those paused here.
    Sharing {
        #[arg(long,action=clap::ArgAction::Set)]
        enabled: bool,
        #[arg(long)]
        #[serde(rename = "ifMatch", skip_serializing_if = "Option::is_none")]
        if_match: Option<String>,
    },
    /// Switch local identities. Use the current id and configTag from status.
    SwitchNetwork {
        #[arg(long)]
        network: crate::store::NetworkKind,
        #[arg(long)]
        fingerprint: String,
        #[arg(long)]
        #[serde(rename = "ifMatch")]
        if_match: String,
    },
    /// Permanently erase BOTH local identities and settings. Native IPC only.
    Reset {
        /// Exact current device id from status, never a prefix.
        #[arg(long)]
        fingerprint: String,
        #[arg(long)]
        #[serde(rename = "ifMatch")]
        if_match: String,
    },
    /// Gracefully stop the agent and all active connections. Local IPC only.
    Stop {},
}

pub(crate) fn share(p: &Profile, route: &Service) -> Result<Share> {
    let instance = p.network_id().context("not_ready")?.to_string();
    ensure!(route.enabled && !route.allow.is_empty(), "forbidden");
    ensure!(route.expires == 0 || route.expires > now(), "expired");
    Ok(Share {
        version: VERSION,
        instance,
        peer: p.id.clone(),
        mapping: route.id.clone(),
        revision: route.revision,
        name: route.name.clone(),
        protocol: route.protocol,
        network: route.network.clone(),
        bundle: route.bundle.clone(),
        preferred_port: route.same_port.then_some(route.target.port()),
    })
}

fn import(p: &Profile, code: &str) -> Result<Share> {
    let share = Share::decode(code).context("invalid_share")?;
    ensure!(
        share.protocol.port() && share.bundle.is_none(),
        "invalid_share"
    );
    validate_import(p, &share)?;
    Ok(share)
}
pub(crate) fn validate_import(p: &Profile, share: &Share) -> Result<()> {
    ensure!(
        share.instance == p.network_for(&share.peer).context("not_ready")?,
        "instance_mismatch"
    );
    ensure!(p.trusted.contains_key(&share.peer), "not_trusted");
    ensure!(
        share
            .network
            .as_ref()
            .is_none_or(|n| n.bound(&share.instance, &share.peer, &p.id)),
        "invalid_network"
    );
    ensure!(
        !p.accesses.iter().any(|a| a.share.peer == share.peer
            && a.share.mapping == share.mapping
            && a.share.revision > share.revision),
        "stale_share"
    );
    Ok(())
}

fn policy(profile: &Profile, allow: &BTreeSet<String>, expires: u64) -> Result<()> {
    ensure!(expires <= MAX_TIMESTAMP, "invalid_request");
    ensure!(
        allow.iter().all(|k| profile.trusted.contains_key(k)),
        "not_trusted"
    );
    ensure!(
        allow.iter().all(|id| profile
            .personal
            .paired(id)
            .is_none_or(|grant| grant.until > now())),
        "pair_expired"
    );
    ensure!(expires == 0 || expires > now(), "expired");
    Ok(())
}

fn check_listener(node: &Engine, entry: &Access) -> Result<()> {
    ensure!(entry.safe_listener(), "loopback_only");
    ensure!(
        node.opts.mode.combine(entry.mode).is_some(),
        "path_conflict"
    );
    let st = node.state();
    ensure!(
        !st.management.contains(&entry.listen)
            && !st.profile.services.iter().any(|b| b.target == entry.listen),
        "management_target"
    );
    Ok(())
}

pub(crate) async fn reserve(node: &Engine, entry: &Access) -> Result<Bound> {
    // Keep :0 in the profile. On restart or re-enable we can retry the
    // suggestion without changing an explicit port or a LAN listener.
    if let Some(addr) = entry.preferred_listener() {
        let mut preferred = entry.clone();
        preferred.listen = addr;
        match reserve_exact(node, &preferred).await {
            Ok(socket) => return Ok(socket),
            Err(e) if matches!(reason(&e), "port_busy" | "management_target") => {}
            Err(e) => return Err(e),
        }
    }
    reserve_exact(node, entry).await
}

async fn reserve_exact(node: &Engine, entry: &Access) -> Result<Bound> {
    check_listener(node, entry)?;
    let bound = Bound::bind(entry).await?;
    let address = bound.addr();
    let st = node.state();
    ensure!(
        !st.management.contains(&address)
            && !st.profile.services.iter().any(|b| b.target == address),
        "management_target"
    );
    Ok(bound)
}

pub(crate) fn same_access(a: &Access, b: &Access) -> bool {
    a.id == b.id
        || (a.share.peer == b.share.peer
            && a.source == b.source
            && a.listen.ip() == b.listen.ip()
            && catalog::same(&a.share.bundle, &b.share.bundle))
}

pub async fn restore(node: &Arc<Engine>) {
    let mut entries = node.state().profile.accesses.clone();
    entries.retain(|a| a.enabled && a.share.protocol.port());
    // pop() consumes fixed listeners first, including whole app presets.
    entries.sort_by_key(|a| a.listen.port() != 0);
    while let Some(first) = entries.pop() {
        let (mut batch, rest): (Vec<_>, _) =
            entries.into_iter().partition(|a| same_access(a, &first));
        entries = rest;
        batch.push(first);
        // A failed bind must leave the entire preset available for retry.
        let mut held = Vec::with_capacity(batch.len());
        let mut error = None;
        for item in &batch {
            match reserve(node, item).await {
                Ok(bound) => held.push(bound),
                Err(e) => {
                    error = Some((reason(&e), item.id.clone()));
                    break;
                }
            }
        }
        if let Some((failure, failed)) = error {
            drop(held);
            let mut st = node.state();
            for item in batch {
                let code = if item.id == failed {
                    failure
                } else {
                    "bundle_pending"
                };
                st.event(code, Some(&item.id));
                st.listeners.insert(
                    item.id,
                    Listener {
                        addr: item.listen,
                        stop: CancellationToken::new(),
                        fault: Some(code),
                        latest: None,
                    },
                );
            }
        } else {
            for (bound, item) in held.into_iter().zip(batch) {
                bound.start(node, item);
            }
        }
    }
}

pub async fn execute(node: &Arc<Engine>, action: Action) -> Result<Value> {
    match action {
        Action::Preferences {
            theme,
            dark,
            reduced,
            auto_update,
        } => {
            return crate::updates::save(node, |v| {
                if let Some(t) = theme {
                    v.theme = t;
                }
                if let Some(d) = dark {
                    v.dark = d;
                }
                if let Some(r) = reduced {
                    v.reduced = r;
                }
                if let Some(u) = auto_update {
                    v.auto_update = u;
                }
            })
            .await;
        }
        Action::Updates { automatic } => return crate::updates::check(node, automatic).await,
        Action::PairInspect { document } => {
            return crate::pairing::inspect_for(&document, Some(node));
        }
        Action::Review { id, code, approve } => {
            return crate::personal::review(node, id, code, approve).await;
        }
        Action::Center { center } => return crate::personal::inspect(&center).await,
        Action::LoginCard {} => return node.state().login_card(),
        Action::HelperCard {} => {
            let st = node.state();
            let card = &st
                .profile
                .personal
                .helper
                .as_ref()
                .context("invalid_helper")?
                .card;
            return Ok(json!({"card":card.encode()?,"address":card.address}));
        }
        Action::HelperPreview { card } => {
            let entry = crate::helper::Card::parse(&card).context("invalid_helper")?;
            return Ok(json!({"address":entry.address,"fingerprint":entry.fingerprint()}));
        }
        Action::Gateway {} => return Ok(crate::gateway::inspect().await.unwrap_or(Value::Null)),
        Action::Status {} => return Ok(node.status()),
        Action::Nat { refresh, compare } => {
            if compare {
                ensure!(!refresh, "invalid_request");
                crate::stun::refresh::compare(node).await?;
                let st = node.state();
                return Ok(st.nat.view(&st, node.opts.mode));
            }
            crate::stun::behavior::schedule(node, refresh);
            crate::stun::refresh::schedule(node, refresh);
            let st = node.state();
            return Ok(st.nat.view(&st, node.opts.mode));
        }
        Action::Discover { id, mode, retry } => {
            return catalog::discover(node, id, mode, retry).await;
        }
        Action::CheckMoonlight { id } => return catalog::check_moonlight(node, &id).await,
        Action::Preview { code } => {
            return catalog::describe(&catalog::decode(&node.state().profile, &code)?);
        }
        Action::LanRoutes => return crate::adapter::lan_routes().await,
        Action::NetworkPlan { id } => return crate::adapter::preview(node, &id).await,
        Action::NetworkDown { id } => {
            let mut st = node.state();
            ensure!(st.adapters.contains_key(&id), "adapter_unavailable");
            mesh::detach(&mut st, &id);
            return Ok(json!({}));
        }
        Action::Diagnose {} => return Ok(node.diagnostic()),
        Action::Reconnect {} => {
            node.changed.notify_one();
            return Ok(json!({}));
        }
        Action::DisconnectPeer { id } => {
            let mut st = node.state();
            ensure!(st.profile.trusted.contains_key(&id), "not_trusted");
            st.cancel_peer(&id);
            if let Some(control) = st.coord.remove(&id) {
                control.close();
            }
            if let Some(d) = node.direct.get() {
                d.discard(&id);
            }
            st.event("disconnected", None);
            return Ok(json!({}));
        }
        Action::Disconnect { id } => {
            let mut st = node.state();
            let active = st.sessions.get(&id).context("unknown_session")?;
            active.stop.cancel();
            st.event("disconnected", None);
            return Ok(json!({}));
        }
        Action::Export { id } => {
            let st = node.state();
            let route = st
                .profile
                .services
                .iter()
                .find(|b| b.id == id)
                .context("unknown_route")?;
            let code = catalog::export(&st.profile, route)?;
            return Ok(json!({"code":code}));
        }
        _ => {}
    }

    // Remote probes must not hold up local revocation or disable. Recheck
    // the address and identity after taking the operation lock.
    let relocation = if let Action::Relocate {
        endpoint,
        fingerprint,
    } = &action
    {
        let previous = node.state().profile.center.clone().context("not_ready")?;
        let next = http::check_move(&previous, endpoint, fingerprint).await?;
        Some((previous.endpoint, next))
    } else {
        None
    };
    let replacement = if matches!(action, Action::Renew {}) {
        let (old, id) = {
            let st = node.state();
            let old = st.profile.center.as_ref().context("not_ready")?;
            ensure!(old.expires > now() && st.online(), "renewal_refused");
            (old.clone(), st.profile.id.clone())
        };
        let active = node.identity.get().context("not_ready")?;
        let next = http::renew(&active, &old, &id).await?;
        let key = active.prepare_renewal(&next, &id)?;
        Some((old.certificate, next, active, key))
    } else {
        None
    };
    // Serialize mutations to keep the durable copy and the live policy in sync.
    // No state lock is held during network requests, file writes or socket binds.
    let _operation = node.operations.lock().await;
    ensure!(node.reopen.get().is_none(), "config_changed");
    let mut p = {
        let state = node.state();
        // Check inside the same operation lock as the durable replacement.
        // Denial, disconnect, removal and disable always remain available.
        if let Action::Trust { if_match, .. }
        | Action::Offline { if_match, .. }
        | Action::Transfer { if_match, .. }
        | Action::Sharing { if_match, .. }
        | Action::Paths { if_match, .. }
        | Action::Preset { if_match, .. }
        | Action::Connect { if_match, .. }
        | Action::UpdateLan { if_match, .. }
        | Action::NetworkAlias { if_match, .. }
        | Action::PublishMesh { if_match, .. }
        | Action::PublishNetwork { if_match, .. }
        | Action::Publish { if_match, .. }
        | Action::Permit { if_match, .. }
        | Action::Attach { if_match, .. }
        | Action::Edit { if_match, .. }
        | Action::Enable { if_match, .. } = &action
            && let Some(expected) = if_match
        {
            ensure!(expected == &state.config_tag, "config_changed");
        }
        state.profile.clone()
    };
    let mut route_id = None;
    let mut close = Vec::new();
    let mut restart = Vec::new();
    let mut evict = None;
    let mut listeners = Vec::new();
    let mut identity = None;
    let mut hints = None;
    let mut address_half = None;
    let mut refresh_pair = false;
    let mut renewal = None;
    let mut listen_for_reply = false;
    let mut callback = crate::pairing::exchange::Callback::default();
    let mut confirmed = None;
    let mut approved_ticket = None;
    let mut output = json!({});
    let group = |id: &str| -> Vec<String> {
        if let Some(service) = p.services.iter().find(|s| s.id == id) {
            return p
                .services
                .iter()
                .filter(|s| s.id == id || catalog::same(&s.bundle, &service.bundle))
                .map(|s| s.id.clone())
                .collect();
        }
        if let Some(access) = p.accesses.iter().find(|s| s.id == id) {
            return p
                .accesses
                .iter()
                .filter(|a| same_access(a, access))
                .map(|s| s.id.clone())
                .collect();
        }
        Vec::new()
    };
    let publish_days = match &action {
        Action::Preset { days, .. }
        | Action::Publish { days, .. }
        | Action::PublishMesh { days, .. }
        | Action::PublishNetwork { days, .. } => {
            ensure!(!p.personal.paused, "sharing_paused");
            if let Some(d) = days
                && *d != 0
            {
                ensure!(matches!(*d, 1 | 7 | 30), "invalid_request");
                let st = node.state();
                ensure!(
                    st.online() && !st.proof_key.is_empty() && node.opts.mode != Mode::Relay,
                    "unsupported_center"
                );
            }
            days.unwrap_or_default()
        }
        _ => 0,
    };
    let original = p.services.len();
    let change = match action {
        Action::Sharing { enabled, .. } => {
            if !enabled {
                for b in &mut p.services {
                    if b.enabled {
                        p.personal.resume.insert(b.id.clone());
                        b.enabled = false;
                        close.push(b.id.clone());
                    }
                }
            } else {
                for b in &mut p.services {
                    if p.personal.resume.contains(&b.id)
                        && !b.allow.is_empty()
                        && (b.expires == 0 || b.expires > now())
                    {
                        ensure!(
                            b.network.is_some() || node.state().allowed_target(b.target),
                            "management_target"
                        );
                        b.enabled = true;
                    }
                }
                p.personal.resume.clear();
            }
            p.personal.paused = !enabled;
            "sharing_changed"
        }
        Action::PairExport {
            days,
            peer,
            fixed,
            auto_reply,
        } => {
            listen_for_reply = auto_reply && peer.is_none();
            if listen_for_reply {
                callback = crate::pairing::exchange::prepare(node, &p).await?;
            }
            (output, address_half) = crate::pairing::export(
                node,
                &mut p,
                days,
                peer,
                fixed,
                None,
                std::mem::take(&mut callback.addresses),
            )
            .await?;
            "pair_exported"
        }
        Action::PairSend {
            document,
            fingerprint,
            fixed,
        } => {
            return crate::pairing::exchange::send(node, p, &document, &fingerprint, fixed).await;
        }
        Action::PairCancel { ticket, reject } => {
            crate::pairing::exchange::cancel(node, &ticket, reject)?;
            if !reject {
                return Ok(json!({}));
            }
            p.personal.offer = None;
            "pair_cancelled"
        }
        Action::PairFinish {
            ticket,
            fingerprint,
            manual,
        } => {
            let (data, id) =
                crate::pairing::exchange::finish(node, &mut p, &ticket, &fingerprint, manual)
                    .await?;
            identity = Some(id);
            output = data;
            approved_ticket = Some(ticket);
            confirmed = Some(fingerprint);
            "paired"
        }
        Action::PairImport {
            document,
            fingerprint,
            fixed,
        } => {
            (output, identity, hints) =
                crate::pairing::import(node, &mut p, &document, &fingerprint, fixed).await?;
            confirmed = Some(fingerprint);
            if identity.is_some() {
                "paired"
            } else {
                "addresses_updated"
            }
        }
        Action::Offline { id, peer, days, .. } => {
            ensure!(matches!(days, 0 | 1 | 7 | 30), "invalid_request");
            let ids = group(&id);
            ensure!(!ids.is_empty(), "unknown_route");
            for key in ids {
                let service = p
                    .services
                    .iter()
                    .find(|svc| svc.id == key)
                    .context("unknown_route")?;
                if days == 0 {
                    p.personal
                        .days
                        .entry(key.clone())
                        .or_default()
                        .remove(&peer);
                } else {
                    let st = node.state();
                    ensure!(
                        p.center.is_some()
                            && node.opts.mode != Mode::Relay
                            && st.online()
                            && !st.proof_key.is_empty(),
                        "unsupported_center"
                    );
                    ensure!(
                        service.permits(&peer, service.protocol, service.revision),
                        "forbidden"
                    );
                    p.personal
                        .days
                        .entry(key.clone())
                        .or_default()
                        .insert(peer.clone(), days);
                }
            }
            route_id = Some(id);
            "offline_changed"
        }
        Action::Paths {
            transport,
            traversal_retries,
            tcp,
            lan,
            gateway,
            stun,
            auto_ipv4,
            nat_check,
            helper,
            helper_relay,
            map_tcp,
            punch,
            carrier,
            personal,
            ..
        } => {
            if let Some(limit) = traversal_retries {
                use crate::offline::Settings;
                ensure!(limit <= Settings::MAX_RETRIES, "invalid_request");
                p.personal.traversal_retries =
                    (limit != Settings::DEFAULT_RETRIES).then_some(limit);
            }
            if let Some(choice) = transport {
                choice.restrict(node.opts.mode)?;
                p.personal.transport = choice;
                if choice == crate::offline::Outbound::Tcp {
                    p.personal.tcp = true;
                }
            }
            if let Some(v) = tcp {
                p.personal.tcp = v;
            }
            ensure!(
                p.personal.transport != crate::offline::Outbound::Tcp || p.personal.tcp,
                "path_conflict"
            );
            if let Some(card) = helper {
                p.personal.helper = if card == "off" {
                    None
                } else {
                    ensure!(node.opts.mode != Mode::Relay, "path_conflict");
                    Some(crate::helper::Config {
                        card: crate::helper::Card::parse(&card).context("invalid_helper")?,
                        relay: helper_relay.unwrap_or(false),
                    })
                };
            } else if let Some(enabled) = helper_relay {
                p.personal.helper.as_mut().context("invalid_helper")?.relay = enabled;
            }
            if let Some(server) = stun {
                // Removing a custom server must never switch on an external one.
                if server == "off"
                    || p.personal.auto_ipv4 == crate::stun::refresh::Provider::Cloudflare
                {
                    p.personal.auto_ipv4 = Default::default();
                }
                p.personal.stun = if server == "off" {
                    None
                } else {
                    let addr = server.parse::<SocketAddr>().context("invalid_request")?;
                    ensure!(crate::direct::allowed(addr, false), "invalid_request");
                    Some(addr)
                }
            }
            if let Some(provider) = auto_ipv4 {
                ensure!(
                    provider.off() || node.opts.mode != Mode::Relay,
                    "path_conflict"
                );
                if provider == crate::stun::refresh::Provider::Cloudflare {
                    ensure!(p.personal.stun.is_none(), "invalid_request");
                }
                provider.validate(p.personal.stun)?;
                p.personal.auto_ipv4 = provider;
            }
            if let Some(enabled) = nat_check {
                p.personal.nat_check = enabled;
            }
            if p.personal.stun.is_none() {
                p.personal.nat_check = false;
            }
            if let Some(token) = gateway {
                if token == "off" {
                    p.personal.gateway = None;
                } else {
                    ensure!(
                        is_hex(&token, 64) && node.opts.mode != Mode::Relay,
                        "invalid_gateway"
                    );
                    ensure!(
                        crate::gateway::inspect()
                            .await
                            .is_some_and(|g| g["token"] == token),
                        "gateway_changed"
                    );
                    ensure!(
                        p.personal.tcp || !map_tcp.unwrap_or(false),
                        "invalid_request"
                    );
                    p.personal.gateway = Some(crate::gateway::Consent {
                        token,
                        tcp: map_tcp.unwrap_or(false),
                    });
                }
            } else {
                ensure!(map_tcp.is_none(), "invalid_request");
            }
            if !p.personal.tcp
                && let Some(g) = &mut p.personal.gateway
            {
                g.tcp = false;
            }
            if let Some(v) = lan {
                p.personal.lan = v;
            }
            if let Some(v) = punch {
                p.personal.punch = v;
            }
            if let Some(v) = carrier {
                p.personal.carrier = v;
            }
            if let Some(v) = personal {
                p.personal.simple = Some(v);
            }
            "paths_changed"
        }
        Action::Transfer { code, .. } => {
            output = crate::personal::transfer(node, &mut p, code).await?;
            "personal_transferred"
        }
        Action::Login {
            center,
            account,
            password,
            name,
        } => {
            ensure!(
                !node.store.separated()
                    || node.store.network(&p) == crate::store::NetworkKind::Center,
                "wrong_network"
            );
            output = crate::personal::login(&node.store, &mut p, center, account, password, name)
                .await?;
            let membership = p.center.as_ref().context("not_ready")?;
            if let Some(active) = node.identity.get() {
                let key = active.prepare_renewal(membership, &p.id)?;
                renewal = Some((active, key));
            } else {
                identity = Some(Arc::new(Identity::build(&node.store, &p.id, membership)?));
            }
            "personal_join"
        }
        Action::Join {
            invite,
            fingerprint,
            name,
        } => {
            ensure!(
                !node.store.separated()
                    || node.store.network(&p) == crate::store::NetworkKind::Center,
                "wrong_network"
            );
            ensure!(
                p.center.is_none() && p.personal.pair.is_none(),
                "already_joined"
            );
            if let Some(value) = name {
                p.name = value;
            }
            ensure!(name_ok(&p.name), "invalid_name");
            let m = http::enroll(&node.store, &p.name, &p.id, &invite, &fingerprint).await?;
            identity = Some(Arc::new(Identity::build(&node.store, &p.id, &m)?));
            p.personal.offer = None;
            p.center = Some(m);
            output = json!({"id":p.id,"phase":"pending"});
            "enrolled"
        }
        Action::Renew {} => {
            let (old, next, active, key) = replacement.context("not_ready")?;
            ensure!(
                node.state().online()
                    && p.center
                        .as_ref()
                        .is_some_and(|c| c.certificate == old && c.endpoint == next.endpoint),
                "renewal_refused"
            );
            renewal = Some((active, key));
            output = json!({"id":p.id,"expires":next.expires});
            p.center = Some(next);
            "certificate_renewed"
        }
        Action::Relocate { fingerprint, .. } => {
            let (old, next) = relocation.context("not_ready")?;
            let center = p.center.as_mut().context("not_ready")?;
            ensure!(center.instance == fingerprint, "instance_mismatch");
            ensure!(center.endpoint == old, "endpoint_changed");
            center.endpoint = next;
            output = json!({"endpoint":center.endpoint,"instance":center.instance});
            "relocated"
        }
        Action::Trust { id, .. } => {
            let st = node.state();
            ensure!(st.online(), "offline");
            ensure!(id != p.id && is_hex(&id, 64), "invalid_trust");
            let peer = st.members.get(&id).context("invalid_trust")?;
            if let Some(acc) = &mut p.personal.account {
                acc.blocked.remove(&id);
            }
            p.trusted.insert(id, peer.name.clone());
            "trusted"
        }
        Action::Untrust { id } => {
            ensure!(p.trusted.remove(&id).is_some(), "not_trusted");
            if let Some(acc) = &mut p.personal.account {
                acc.blocked.insert(id.clone());
            }
            for b in &mut p.services {
                // Revoking one pin does not invalidate the other recipients'
                // mapping versions. Trusting this device again grants no access.
                if b.allow.remove(&id) && b.network.is_some() {
                    close.push(b.id.clone());
                }
            }
            for a in &mut p.accesses {
                if a.share.peer == id {
                    a.enabled = false;
                    close.push(a.id.clone());
                }
            }
            if let Some(book) = &mut p.personal.pair {
                book.peers.remove(&id);
                // Revoke outstanding offers too. A queued approval must never
                // restore a pin that the owner has just removed.
                p.personal.offer = None;
                identity = Some(Arc::new(Identity::standalone(&node.store, &p.id, book)?));
            }
            evict = Some(id);
            "untrusted"
        }
        Action::PublishMesh {
            interconnect,
            member_direct,
            name,
            allow,
            mut subnet,
            mut routing,
            kind,
            mtu,
            expires,
            ..
        } => {
            ensure!(name_ok(&name), "invalid_name");
            routing.normalize(&mut subnet)?;
            ensure!(
                subnet.is_none() || cfg!(target_os = "linux"),
                "gateway_unavailable"
            );
            let peers = allow.into_iter().collect::<BTreeSet<_>>();
            ensure!(!peers.is_empty(), "not_trusted");
            ensure!(
                p.personal.pair.is_some() || node.state().online(),
                "offline"
            );
            policy(&p, &peers, expires)?;
            ensure!(!member_direct || interconnect, "invalid_network");
            let members = if interconnect {
                ensure!(subnet.is_none(), "invalid_network");
                Some(mesh::Members::new(
                    p.network_id().context("not_ready")?,
                    &peers,
                    kind,
                    member_direct,
                )?)
            } else {
                None
            };
            let mut ids = Vec::new();
            for peer in peers {
                let mut network =
                    Network::group(p.network_id().context("not_ready")?, &p.id, &peer, subnet)
                        .with_options(kind, mtu)?
                        .with_routing(routing.clone())?;
                network.members = members.clone();
                ensure!(network.valid(), "address_collision");
                let b = Service {
                    id: id(16),
                    name: name.clone(),
                    protocol: Protocol::Ip,
                    target: mesh::marker(),
                    same_port: false,
                    allow: BTreeSet::from([peer]),
                    revision: 1,
                    expires,
                    enabled: true,
                    network: Some(network),
                    bundle: None,
                };
                ids.push(b.id.clone());
                p.services.push(b);
            }
            output = json!({"id":ids[0],"ids":ids,"adapter":true});
            route_id = Some(ids.remove(0));
            "published"
        }
        Action::PublishNetwork {
            name,
            peer,
            host,
            mut subnet,
            mut routing,
            kind,
            mtu,
            expires,
            ..
        } => {
            ensure!(name_ok(&name), "invalid_name");
            routing.normalize(&mut subnet)?;
            ensure!(
                subnet.is_none() || cfg!(target_os = "linux"),
                "gateway_unavailable"
            );
            ensure!(
                p.personal.pair.is_some() || node.state().online(),
                "offline"
            );
            let allow = BTreeSet::from([peer]);
            policy(&p, &allow, expires)?;
            let mapping = id(16);
            ensure!(
                cfg!(target_os = "linux") || !matches!(kind, Kind::Bridge | Kind::Exit),
                "gateway_unavailable"
            );
            let mut network = Network::new(host, subnet, &mapping)?;
            if host.is_none() && kind == Kind::Bridge {
                network.host = (network.host.to_bits() & !15 | 1).into();
                network.client = (network.host.to_bits() + 1).into();
            }
            let network = network.with_options(kind, mtu)?.with_routing(routing)?;
            let b = Service {
                id: mapping.clone(),
                name,
                protocol: Protocol::Ip,
                target: mesh::marker(),
                same_port: false,
                allow,
                revision: 1,
                expires,
                enabled: true,
                network: Some(network),
                bundle: None,
            };
            output = json!({"id":b.id,"network":b.network,"code":share(&p,&b)?.encode()?});
            route_id = Some(mapping);
            p.services.push(b);
            "published"
        }
        Action::Preset {
            name,
            preset,
            host,
            allow,
            expires,
            ..
        } => {
            ensure!(name_ok(&name), "invalid_name");
            let allow = allow.into_iter().collect::<BTreeSet<_>>();
            policy(&p, &allow, expires)?;
            ensure!(!allow.is_empty(), "not_trusted");
            let batch = id(16);
            let first = p.services.len();
            for (slot, &(protocol, port, _)) in preset.ports().iter().enumerate() {
                let target = catalog::destination(host, port);
                ensure!(local_target(target), "invalid_target");
                ensure!(node.state().allowed_target(target), "management_target");
                p.services.push(Service {
                    id: id(16),
                    name: name.clone(),
                    protocol,
                    target,
                    same_port: false,
                    allow: allow.clone(),
                    revision: 1,
                    expires,
                    enabled: true,
                    network: None,
                    bundle: Some(Bundle {
                        id: batch.clone(),
                        app: preset,
                        slot: slot as u8,
                    }),
                });
            }
            let b = &p.services[first];
            route_id = Some(b.id.clone());
            output = json!({"id":b.id,"count":preset.ports().len(),"code":catalog::export(&p,b)?});
            "published"
        }
        Action::UpdateLan {
            id,
            mut subnet,
            mut routing,
            ..
        } => {
            ensure!(cfg!(target_os = "linux"), "gateway_unavailable");
            routing.normalize(&mut subnet)?;
            let service = p
                .services
                .iter_mut()
                .find(|s| s.id == id)
                .context("unknown_route")?;
            let network = service.network.as_mut().context("invalid_network")?;
            ensure!(
                network.subnet.is_some() && subnet.is_some(),
                "invalid_subnet"
            );
            if network.subnet != subnet || network.routing != routing {
                network.subnet = subnet;
                network.routing = routing;
                ensure!(network.valid(), "invalid_network");
                service.revision = service.revision.checked_add(1).context("invalid_network")?;
                close.push(id.clone());
            }
            output = json!({"id":id,"revision":service.revision,"network":network});
            route_id = Some(id);
            "routes_changed"
        }
        Action::NetworkAlias {
            id, alias, subnet, ..
        } => {
            let index = p
                .accesses
                .iter()
                .position(|a| a.id == id)
                .context("unknown_route")?;
            ensure!(!node.state().adapters.contains_key(&id), "adapter_busy");
            let access = &p.accesses[index];
            let network = access.share.network.as_ref().context("invalid_alias")?;
            ensure!(network.subnet.is_some(), "invalid_alias");
            let routes = mesh::alias::reserved(&p, &id, crate::adapter::local_routes().await);
            let (chosen, aliases) = mesh::alias::assign(
                network,
                routes,
                subnet,
                Some(&alias),
                access.alias,
                &access.aliases,
            )?;
            let target = subnet.or(network.subnet);
            let result = if target == network.subnet {
                chosen
            } else {
                target.and_then(|n| aliases.get(&n).copied())
            };
            output =
                json!({"id":id,"subnet":target,"alias":result,"aliases":aliases,"network":network});
            p.accesses[index].alias = chosen;
            p.accesses[index].aliases = aliases;
            route_id = Some(id);
            "alias_changed"
        }
        Action::Connect {
            code,
            bind,
            source,
            port,
            alias,
            mode,
            ..
        } => {
            p.personal
                .transport
                .restrict(node.opts.mode.combine(mode).context("path_conflict")?)?;
            let list = catalog::decode(&p, &code)?;
            let host = bind.unwrap_or_else(|| std::net::Ipv4Addr::LOCALHOST.into());
            ensure!(host.is_loopback() == source.is_none(), "invalid_bridge");
            let network = list[0].protocol == Protocol::Ip;
            let subnet = list[0].network.as_ref().and_then(|n| n.subnet);
            ensure!(alias.is_none() || subnet.is_some(), "invalid_alias");
            if network && p.personal.pair.is_none() && !node.state().online() {
                ensure!(
                    p.accesses.iter().any(|a| a.enabled
                        && a.share.peer == list[0].peer
                        && a.share.mapping == list[0].mapping
                        && a.share.revision == list[0].revision
                        && a.share.network == list[0].network),
                    "offline"
                );
            }
            ensure!(
                !network || (bind.is_none() && source.is_none() && port.is_none()),
                "invalid_network"
            );
            ensure!(
                port.is_none()
                    || list.len() == 1
                    || list[0]
                        .bundle
                        .as_ref()
                        .is_some_and(|b| b.app == Preset::Rdp),
                "invalid_preset"
            );
            let mut addresses = Vec::new();
            let mut ids = Vec::new();
            for s in list {
                let default_port = s
                    .bundle
                    .as_ref()
                    .map(|b| b.app.ports()[b.slot as usize].2)
                    .unwrap_or_default();
                let listen = if network {
                    mesh::marker()
                } else {
                    SocketAddr::new(host, port.unwrap_or(default_port))
                };
                let previous = p.accesses.iter().position(|a| {
                    a.share.peer == s.peer
                        && a.share.mapping == s.mapping
                        && a.source == source
                        && a.listen.ip() == host
                });
                let mut item = Access {
                    id: id(16),
                    alias: None,
                    aliases: Default::default(),
                    listen,
                    source,
                    mode,
                    enabled: true,
                    share: s,
                };
                ensure!(item.safe_listener(), "invalid_bridge");
                let mut rebind = !network;
                if let Some(i) = previous {
                    let old = &p.accesses[i];
                    ensure!(
                        old.share.protocol == item.share.protocol
                            && (old.share.network == item.share.network
                                || old.share.revision < item.share.revision
                                    && old
                                        .share
                                        .network
                                        .as_ref()
                                        .zip(item.share.network.as_ref())
                                        .is_some_and(|(a, b)| a.subnet.is_some()
                                            && b.subnet.is_some()
                                            && a.host == b.host
                                            && a.client == b.client
                                            && a.mesh == b.mesh
                                            && a.kind == b.kind
                                            && a.mtu == b.mtu))
                            && old.share.bundle == item.share.bundle,
                        "invalid_share"
                    );
                    item.id = old.id.clone();
                    if let Some((before, next)) =
                        old.share.network.as_ref().zip(item.share.network.as_ref())
                    {
                        for (net, local) in before
                            .subnets()
                            .zip(before.local_views(old.alias, &old.aliases))
                        {
                            if net == local || !next.valid_alias_for(net, local) {
                                continue;
                            }
                            if next.subnet == Some(net) {
                                item.alias = Some(local);
                            } else if next.routing.routes.binary_search(&net).is_ok() {
                                item.aliases.insert(net, local);
                            }
                        }
                    }
                    if port.is_none() {
                        item.listen = old.listen;
                    }
                    if old.enabled
                        && let Some(l) = node.state().listeners.get(&old.id).filter(|l| {
                            l.fault.is_none()
                                && !l.stop.is_cancelled()
                                && ((old.listen == item.listen
                                    && old.preferred_listener() == item.preferred_listener())
                                    || item.preferred_listener().unwrap_or(item.listen) == l.addr)
                        })
                    {
                        addresses.push(l.addr);
                        rebind = false;
                    }
                    if old.share.revision != item.share.revision
                        || old.mode != item.mode
                        || old.listen != item.listen
                        || old.preferred_listener() != item.preferred_listener()
                    {
                        if rebind || network {
                            close.push(old.id.clone());
                        } else {
                            restart.push(old.id.clone());
                        }
                    }
                }
                if let Some(net) = item.share.network.as_ref().filter(|n| n.subnet.is_some()) {
                    let active = node.state().adapters.contains_key(&item.id);
                    let changed =
                        previous.is_some_and(|i| p.accesses[i].share.network.as_ref() != Some(net));
                    ensure!(!active || (alias.is_none() && !changed), "adapter_busy");
                    if !active {
                        let routes = mesh::alias::reserved(
                            &p,
                            &item.id,
                            crate::adapter::local_routes().await,
                        );
                        (item.alias, item.aliases) = mesh::alias::assign(
                            net,
                            routes,
                            None,
                            alias.as_deref(),
                            item.alias,
                            &item.aliases,
                        )?;
                    }
                    output["subnet"] = json!(net.subnet);
                    output["alias"] = json!(item.alias);
                    output["aliases"] = json!(item.aliases);
                    output["network"] = json!(net);
                }
                if rebind {
                    let bound = reserve(node, &item).await?;
                    addresses.push(bound.addr());
                    listeners.push((bound, item.clone()));
                }
                ids.push(item.id.clone());
                if let Some(i) = previous {
                    p.accesses[i] = item;
                } else {
                    p.accesses.push(item);
                }
            }
            route_id = Some(ids[0].clone());
            output["id"] = json!(ids[0]);
            output["ids"] = json!(ids);
            output["addresses"] = json!(addresses);
            output["adapter"] = json!(network);
            "attached"
        }
        Action::Publish {
            name,
            protocol,
            target,
            same_port,
            allow,
            expires,
            ..
        } => {
            ensure!(name_ok(&name), "invalid_name");
            ensure!(protocol.port() && local_target(target), "invalid_target");
            ensure!(node.state().allowed_target(target), "management_target");
            let allow = allow.into_iter().collect::<BTreeSet<_>>();
            policy(&p, &allow, expires)?;
            let b = Service {
                id: id(16),
                network: None,
                bundle: None,
                name,
                protocol,
                target,
                same_port,
                allow,
                revision: 1,
                expires,
                enabled: true,
            };
            output = json!({"id":b.id,"revision":1,"code":share(&p,&b).ok().and_then(|s|s.encode().ok())});
            route_id = Some(b.id.clone());
            p.services.push(b);
            "published"
        }
        Action::Permit {
            id,
            allow,
            expires,
            same_port,
            ..
        } => {
            let allow = allow.into_iter().collect::<BTreeSet<_>>();
            policy(&p, &allow, expires)?;
            let ids = group(&id);
            ensure!(
                !ids.is_empty() && p.services.iter().any(|s| s.id == id),
                "unknown_route"
            );
            for b in p.services.iter_mut().filter(|s| ids.contains(&s.id)) {
                if let Some(prefer) = same_port {
                    ensure!(b.protocol.port() && b.bundle.is_none(), "invalid_request");
                    b.same_port = prefer;
                }
                ensure!(b.network.is_none() || allow.len() <= 1, "invalid_network");
                if b.network.is_some() && p.personal.pair.is_none() && !node.state().online() {
                    ensure!(
                        allow.is_subset(&b.allow)
                            && (b.expires == 0 || expires != 0 && expires <= b.expires),
                        "offline"
                    );
                }
                ensure!(
                    b.network.as_ref().is_none_or(|n| !n.mesh) || allow.is_subset(&b.allow),
                    "invalid_network"
                );
                b.allow = allow.clone();
                b.expires = expires;
                b.revision += 1;
                output = json!({"id":id,"revision":b.revision});
            }
            route_id = Some(id);
            close.extend(ids);
            "policy_changed"
        }
        Action::Attach {
            code, listen, mode, ..
        } => {
            p.personal.transport.restrict(mode)?;
            let item = Access {
                id: id(16),
                alias: None,
                aliases: Default::default(),
                share: import(&p, &code)?,
                source: None,
                listen,
                mode,
                enabled: true,
            };
            let bound = reserve(node, &item).await?;
            output = json!({"id":item.id,"bound":bound.addr()});
            route_id = Some(item.id.clone());
            p.accesses.push(item.clone());
            listeners.push((bound, item));
            "attached"
        }
        Action::Edit {
            id,
            code,
            listen,
            mode,
            ..
        } => {
            let replacement = code.as_deref().map(|c| import(&p, c)).transpose()?;
            let a = p
                .accesses
                .iter_mut()
                .find(|a| a.id == id)
                .context("unknown_route")?;
            ensure!(
                a.share.protocol.port() && a.share.bundle.is_none() && a.source.is_none(),
                "invalid_access"
            );
            let previous = a.listen;
            let previous_hint = a.preferred_listener();
            if let Some(s) = replacement {
                ensure!(
                    s.peer == a.share.peer
                        && s.mapping == a.share.mapping
                        && s.protocol == a.share.protocol,
                    "invalid_share"
                );
                ensure!(s.revision >= a.share.revision, "stale_share");
                a.share = s;
            }
            if let Some(addr) = listen {
                a.listen = addr;
            }
            if let Some(m) = mode {
                p.personal.transport.restrict(m)?;
                a.mode = m;
            }
            check_listener(node, a)?;
            if a.enabled
                && (a.listen != previous || a.preferred_listener() != previous_hint)
                && !node.state().listeners.get(&a.id).is_some_and(|l| {
                    l.fault.is_none()
                        && !l.stop.is_cancelled()
                        && a.preferred_listener().unwrap_or(a.listen) == l.addr
                })
            {
                let bound = reserve(node, a).await?;
                listeners.push((bound, a.clone()));
                close.push(id.clone());
            }
            route_id = Some(id.clone());
            output = json!({"id":id,"revision":a.share.revision});
            "updated"
        }
        Action::Enable { id, .. } => {
            let ids = group(&id);
            ensure!(!ids.is_empty(), "unknown_route");
            // Older profiles can contain a paused, unaliased LAN that now
            // overlaps a route added while it was off. Keep any saved choice.
            if let Some(index) = p.accesses.iter().position(|a| a.id == id && !a.enabled)
                && let Some(net) = p.accesses[index]
                    .share
                    .network
                    .as_ref()
                    .filter(|net| net.subnet.is_some())
            {
                let routes = mesh::alias::reserved(&p, &id, crate::adapter::local_routes().await);
                let a = &p.accesses[index];
                let (first, others) =
                    mesh::alias::assign(net, routes, None, None, a.alias, &a.aliases)?;
                p.accesses[index].alias = first;
                p.accesses[index].aliases = others;
            }
            for b in p.services.iter_mut().filter(|s| ids.contains(&s.id)) {
                ensure!(b.expires == 0 || b.expires > now(), "expired");
                ensure!(
                    b.network.is_some() || node.state().allowed_target(b.target),
                    "management_target"
                );
                ensure!(!p.personal.paused, "sharing_paused");
                b.enabled = true;
            }
            for a in p.accesses.iter_mut().filter(|a| ids.contains(&a.id)) {
                ensure!(p.trusted.contains_key(&a.share.peer), "not_trusted");
                if a.share.protocol.port()
                    && (!a.enabled
                        || !node
                            .state()
                            .listeners
                            .get(&a.id)
                            .is_some_and(|l| l.fault.is_none()))
                {
                    let bound = reserve(node, a).await?;
                    output = json!({"id":a.id,"bound":bound.addr()});
                    listeners.push((bound, a.clone()));
                }
                a.enabled = true;
            }
            route_id = Some(id);
            "enabled"
        }
        Action::Disable { id } => {
            let ids = group(&id);
            p.personal.resume.retain(|k| !ids.contains(k));
            p.personal.withdrawn.retain(|k| !ids.contains(k));
            ensure!(!ids.is_empty(), "unknown_route");
            for b in p.services.iter_mut().filter(|s| ids.contains(&s.id)) {
                b.enabled = false;
            }
            for a in p.accesses.iter_mut().filter(|a| ids.contains(&a.id)) {
                a.enabled = false;
            }
            route_id = Some(id);
            close.extend(ids);
            "disabled"
        }
        Action::Remove { id } => {
            let ids = group(&id);
            ensure!(!ids.is_empty(), "unknown_route");
            p.services.retain(|s| !ids.contains(&s.id));
            p.accesses.retain(|a| !ids.contains(&a.id));
            route_id = Some(id);
            close.extend(ids);
            "removed"
        }
        _ => bail!("invalid_request"),
    };
    if publish_days != 0 {
        for b in &p.services[original..] {
            p.personal.days.insert(
                b.id.clone(),
                b.allow.iter().map(|a| (a.clone(), publish_days)).collect(),
            );
        }
    }
    p.personal
        .resume
        .retain(|k| p.services.iter().any(|s| !s.enabled && s.id == *k));
    p.personal
        .withdrawn
        .retain(|key| p.accesses.iter().any(|a| !a.enabled && &a.id == key));
    p.personal.days.retain(|key, peers| {
        let Some(b) = p.services.iter().find(|s| s.id == *key) else {
            return false;
        };
        peers.retain(|peer, _| b.allow.contains(peer));
        !peers.is_empty()
    });
    let handshake = if let Some(id) = identity
        .as_ref()
        .filter(|_| p.personal.pair.is_some() && node.direct.get().is_some())
    {
        Some(crate::direct::Handshake::new(id, node.opts.congestion)?)
    } else {
        None
    };
    let writer = node.clone();
    let updated = tokio::task::spawn_blocking(move || {
        writer.store.save(&p)?;
        Ok::<_, anyhow::Error>(p)
    })
    .await??;
    {
        let mut st = node.state();
        if st.online() && !st.proof_key.is_empty() {
            for peer in updated
                .trusted
                .keys()
                .filter(|p| !st.profile.trusted.contains_key(*p))
            {
                let _ = st.signal(
                    st.generation,
                    Signal {
                        op: "requestPermits".into(),
                        peer: peer.clone(),
                        ..Default::default()
                    },
                );
            }
        }
        if st.profile.personal.auto_ipv4 != updated.personal.auto_ipv4
            || st.profile.personal.stun != updated.personal.stun
            || st.profile.personal.transport != updated.personal.transport
        {
            st.ipv4.reset();
        }
        if st.profile.personal.helper != updated.personal.helper {
            st.helper = Default::default();
            node.refresh_helper.notify_one();
            for s in st.sessions.values() {
                s.stop_helper();
            }
        }
        st.observe_catalog(now());
        if matches!(change, "untrusted" | "pair_cancelled" | "relocated")
            || updated.center.is_some()
            || st.profile.personal.auto_ipv4 != updated.personal.auto_ipv4
            || st.profile.personal.stun != updated.personal.stun
            || st.profile.personal.transport != updated.personal.transport
            || st.profile.personal.helper != updated.personal.helper
            || st.profile.personal.tcp != updated.personal.tcp
            || st.profile.personal.punch != updated.personal.punch
        {
            st.file_checks = Default::default();
        }
        st.profile = updated;
        if change == "paired" {
            st.file_checks
                .commit(output["fingerprint"].as_str().or(confirmed.as_deref()));
            st.paired_ticket = approved_ticket;
        }
        if ((change == "pair_exported" && output["kind"] == "offer")
            || matches!(change, "paired" | "untrusted")
            || st.profile.center.is_some())
            && let Some(exchange) = st.exchange.take()
        {
            exchange.complete(confirmed.as_deref());
        }
        st.personal_status.dirty = true;
        st.prune_offline();
        st.offline.due = 0;
        if renewal.is_none() {
            st.config_tag = id(16);
        }
        if change == "relocated" {
            if let Some(direct) = node.direct.get() {
                for peer in st.profile.trusted.keys() {
                    direct.discard(peer);
                }
            }
            st.relocated();
            node.changed.notify_one();
        }
        if let Some((active, key)) = renewal {
            active.activate(key);
            if change == "personal_join" {
                st.set_phase("pending");
                node.changed.notify_one();
            }
        }
        for id in &close {
            st.cancel_route(id);
            mesh::detach(&mut st, id);
            if let Some(listener) = st.listeners.remove(id) {
                listener.stop.cancel();
            }
        }
        for id in &restart {
            st.cancel_route(id);
            if let Some(listener) = st.listeners.get_mut(id) {
                listener.latest = None;
            }
        }
        if let Some(peer) = evict {
            st.offline.remove(&peer);
            st.cancel_peer(&peer);
            st.nearby.remove(&peer);
            st.hints.remove(&peer);
            if let Some(control) = st.coord.remove(&peer) {
                control.close();
            }
            st.ipv4.forget(&peer);
            st.helper.peers.remove(&peer);
            st.helper.relay.remove(&peer);
            if let Some(d) = node.direct.get() {
                d.discard(&peer);
            }
        }
        if let Some(update) = hints {
            st.remember_signed(&update.peer, update.hints);
            address_half = update.temporary;
        }
        if let Some(half) = address_half
            && st.profile.center.is_none()
            && st.offline_peer(half.peer())
            && st.profile.personal.paired(half.peer()).is_some()
        {
            refresh_pair = st.file_checks.update(half);
        }
        if let Some(identity) = identity {
            if st.profile.personal.pair.is_some() {
                node.identity.replace_paired(identity);
                if let (Some(next), Some(direct)) = (handshake, node.direct.get()) {
                    direct.update_handshake(next);
                }
                let phase = crate::pairing::phase(&st);
                st.set_phase(phase);
            } else {
                node.identity.set(identity)?;
                st.set_phase("pending");
            }
            node.changed.notify_one();
        }
        if change == "updated"
            && let Some(route) = &route_id
        {
            st.cancel_route(route);
        }
        if matches!(
            change,
            "offline_changed"
                | "untrusted"
                | "removed"
                | "disabled"
                | "sharing_changed"
                | "policy_changed"
                | "paired"
                | "addresses_updated"
        ) {
            st.commit_offline(&node.store);
        }
        st.event(change, route_id.as_deref());
    }
    if (change == "paired" || refresh_pair) && node.direct.get().is_some() {
        crate::direct::traversal::files::activate(node);
        node.paired_addresses.notify_one();
    }
    if listen_for_reply && let Ok(ticket) = crate::pairing::exchange::listen(node, callback) {
        output["ticket"] = json!(ticket);
    }
    for (bound, access) in listeners {
        bound.start(node, access);
    }
    Ok(output)
}
