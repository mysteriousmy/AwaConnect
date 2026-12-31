//! A subnet alias belongs to one receiving device. On the wire the approved
//! LAN, peer identity and packet policy always retain their original values.
use super::{Aliases, Kind, Network, Plan, Prefix};
use crate::model::Profile;
use anyhow::{Context, Result, ensure};
use std::net::Ipv4Addr;

impl Prefix {
    pub(crate) fn overlaps(self, other: Self) -> bool {
        self.contains(other.base) || other.contains(self.base)
    }

    pub(crate) fn host(ip: Ipv4Addr) -> Self {
        Self { base: ip, bits: 32 }
    }

    /// Keep the host offset, even across an octet boundary. Both prefixes
    /// are canonical and have the same length in an approved plan.
    pub(crate) fn map_host(self, ip: Ipv4Addr, to: Self) -> Option<Ipv4Addr> {
        if self.bits != to.bits || !self.usable(ip) {
            return None;
        }
        Some((to.base.to_bits() | (ip.to_bits() ^ self.base.to_bits())).into())
    }

    /// Kernel routes may be larger than the private prefixes users can share.
    /// Skip default routes. Canonicalize interface addresses to their networks.
    pub(crate) fn route(ip: Ipv4Addr, bits: u8) -> Option<Self> {
        if !(1..=32).contains(&bits) {
            return None;
        }
        Some(Self {
            base: (ip.to_bits() & (u32::MAX << (32 - bits))).into(),
            bits,
        })
    }
}

impl Network {
    pub(crate) fn valid_alias_for(&self, lan: Prefix, alias: Prefix) -> bool {
        self.kind == Kind::Classic
            && self.members.is_none()
            && self.routing.protocols.standard()
            && lan.bits == alias.bits
            && self.subnets().all(|net| !net.overlaps(alias))
            && (16..=32).contains(&alias.bits)
            && alias.base.is_private()
            && alias.last().is_private()
            && alias.base.to_bits() & !alias.mask() == 0
            && !alias.contains(self.host)
            && !alias.contains(self.client)
    }

    pub(crate) fn valid_aliases(&self, first: Option<Prefix>, others: &Aliases) -> bool {
        if first.is_none() && others.is_empty() {
            return true;
        }
        if let Some(alias) = first
            && !self
                .subnet
                .is_some_and(|lan| self.valid_alias_for(lan, alias))
        {
            return false;
        }
        others.len() <= self.routing.routes.len()
            && others.iter().all(|(&lan, &alias)| {
                self.routing.routes.binary_search(&lan).is_ok()
                    && self.valid_alias_for(lan, alias)
                    && first.is_none_or(|p| !p.overlaps(alias))
                    && others.range(..lan).all(|(_, p)| !p.overlaps(alias))
            })
    }

    pub(crate) fn local_views<'a>(
        &'a self,
        first: Option<Prefix>,
        others: &'a Aliases,
    ) -> impl Iterator<Item = Prefix> + 'a {
        first.or(self.subnet).into_iter().chain(
            self.routing
                .routes
                .iter()
                .map(|p| others.get(p).copied().unwrap_or(*p)),
        )
    }
}

impl Plan {
    /// The local gateway still forwards the original LAN. On a receiver
    /// exactly one prefix is routed, never both the alias and the original.
    pub fn local_subnets(&self) -> impl Iterator<Item = Prefix> + '_ {
        self.network.local_views(self.alias, &self.aliases)
    }
}

/// Include saved, not-yet-started links. Two different gateways can share the
/// same real LAN while their local views must be disjoint.
pub(crate) fn reserved(profile: &Profile, except: &str, mut routes: Vec<Prefix>) -> Vec<Prefix> {
    // Pausing a received LAN should not give its address to a different site.
    // A verified withdrawal, unlike an explicit local pause, releases the slot.
    for a in &profile.accesses {
        if !a.enabled
            && a.id != except
            && !profile.personal.withdrawn.contains(&a.id)
            && let Some(net) = a.share.network.as_ref()
        {
            routes.extend(net.local_views(a.alias, &a.aliases));
        }
    }
    for id in profile
        .services
        .iter()
        .filter(|s| s.network.is_some())
        .map(|s| &s.id)
        .chain(
            profile
                .accesses
                .iter()
                .filter(|a| a.enabled && a.share.network.is_some())
                .map(|a| &a.id),
        )
    {
        if id == except {
            continue;
        }
        if let Ok(p) = Plan::read(profile, id) {
            routes.push(Prefix::host(p.local()));
            routes.push(Prefix::host(p.remote()));
            routes.extend(p.member_routes().map(|(ip, _)| Prefix::host(ip)));
            routes.extend(p.network.segment());
            routes.extend(p.local_subnets());
        }
    }
    routes
}

/// Keep the low 16 bits whenever possible, including for single NAS grants.
/// Prefer space outside the normal mesh and point-to-point address pools.
/// A second pass fits smaller subnets around existing routes.
fn candidates(lan: Prefix) -> impl Iterator<Item = Prefix> {
    let blocks = (230..=255)
        .chain(224..230)
        .map(|b| (10, b))
        .chain((16..=31).map(|b| (172, b)))
        .chain([(192, 168)])
        .chain((0..64).chain(160..192).map(|b| (10, b)));
    let [_, _, third, fourth] = lan.base.octets();
    let block = move |(a, b), offset: u8| Prefix {
        base: Ipv4Addr::new(a, b, third.wrapping_add(offset), fourth),
        bits: lan.bits,
    };
    let step = 1usize << (24 - lan.bits.min(24));
    blocks
        .clone()
        .map(move |pair| block(pair, 0))
        .chain(blocks.flat_map(move |pair| {
            (step..256)
                .step_by(step)
                .take(8)
                .map(move |n| block(pair, n as u8))
        }))
}

/// None means automatic conflict handling when adding a new grant. "auto"
/// explicitly requests a stable alias even when there is no conflict.
fn choose(
    network: &Network,
    lan: Prefix,
    routes: &[Prefix],
    request: Option<&str>,
    saved: Option<Prefix>,
) -> Result<Option<Prefix>> {
    let free = |p: Prefix| !routes.iter().any(|r| p.overlaps(*r));
    match request {
        None if saved.is_some() => return Ok(saved),
        None if free(lan) => return Ok(None),
        Some("off") => {
            ensure!(free(lan), "subnet_overlap");
            return Ok(None);
        }
        Some("auto") if saved.is_some_and(free) => return Ok(saved),
        None | Some("auto" | "next") => {}
        Some(text) => {
            let alias = text
                .parse::<Prefix>()
                .map_err(|_| anyhow::anyhow!("invalid_alias"))?;
            ensure!(network.valid_alias_for(lan, alias), "invalid_alias");
            ensure!(free(alias), "subnet_overlap");
            return Ok(Some(alias));
        }
    }
    ensure!(network.routing.protocols.standard(), "routed_conflict");
    candidates(lan)
        .find(|p| Some(*p) != saved && network.valid_alias_for(lan, *p) && free(*p))
        .map(Some)
        .context("alias_unavailable")
}

/// Reserve saved views first so newly added prefixes never move another
/// alias. A change to one prefix cannot force aliases on unrelated LANs.
pub(crate) fn assign(
    network: &Network,
    mut occupied: Vec<Prefix>,
    selected: Option<Prefix>,
    request: Option<&str>,
    first: Option<Prefix>,
    previous: &Aliases,
) -> Result<(Option<Prefix>, Aliases)> {
    let base = network.subnet.context("invalid_alias")?;
    let target = selected.unwrap_or(base);
    ensure!(network.subnets().any(|net| net == target), "invalid_alias");
    let mut saved = previous.clone();
    if let Some(value) = first {
        saved.insert(base, value);
    }
    for (&net, &value) in &saved {
        if net != target || request.is_none() {
            occupied.push(value);
        }
    }
    let mut chosen = Aliases::default();
    for net in network.subnets() {
        let manual = request.filter(|_| net == target);
        let old = saved.get(&net).copied();
        if let Some(value) = choose(network, net, &occupied, manual, old)? {
            chosen.insert(net, value);
            if manual.is_some() || old.is_none() {
                occupied.push(value);
            }
        }
    }
    let first = chosen.remove(&base);
    ensure!(network.valid_aliases(first, &chosen), "invalid_alias");
    Ok((first, chosen))
}
