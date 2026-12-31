//! Resolve explicit main-table routes once per review. Bind the exact split,
//! interface and next hop to the worker. A default route proves nothing.
use super::{Plan, ip, valid_lan};
use crate::{mesh::Prefix, model::digest};
use anyhow::{Context, Result, ensure};
use serde::Serialize;
use serde_json::{Value, json};
use std::{collections::BTreeMap, net::Ipv4Addr};

const MAX_PIECES: usize = 256;
pub(super) type Uplinks = BTreeMap<String, Vec<Uplink>>;

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub(super) struct Uplink {
    pub range: Option<Prefix>,
    pub origin: Option<Prefix>,
    pub dev: String,
    pub via: Option<Ipv4Addr>,
}

#[derive(Debug)]
struct Route<'a> {
    net: Prefix,
    dev: &'a str,
    direct: bool,
    next: Option<Ipv4Addr>,
    valid: bool,
}

fn parse(data: &str) -> Vec<Route<'_>> {
    data.lines()
        .filter_map(|line| {
            let row: Vec<_> = line.split_whitespace().collect();
            let value = |key: &str| row.windows(2).find(|w| w[0] == key).map(|w| w[1]);
            let first = *row.first()?;
            if matches!(first, "local" | "broadcast" | "multicast" | "default")
                || matches!(value("table"), Some("local" | "255"))
            {
                return None;
            }
            let special = matches!(
                first,
                "unreachable" | "blackhole" | "throw" | "prohibit" | "nat" | "anycast"
            );
            let dest = if special || first == "unicast" {
                *row.get(1)?
            } else {
                first
            };
            let (addr, mask) = dest.split_once('/').unwrap_or((dest, "32"));
            let net = Prefix::route(addr.parse().ok()?, mask.parse().ok()?)?;
            let dev = value("dev").unwrap_or("");
            let direct = value("scope") == Some("link") && value("via").is_none();
            let next = value("via").and_then(|v| v.parse().ok());
            let valid = value("table").is_none_or(|t| matches!(t, "main" | "254"))
                && !special
                && !row.contains(&"nexthop")
                && !row.contains(&"linkdown")
                && !row.contains(&"dead")
                && valid_lan(dev);
            Some(Route {
                net,
                dev,
                direct,
                next,
                valid,
            })
        })
        .collect()
}

// Split only on actual route boundaries. For example a /23 covered by two
// routed /24s creates two rules, each with its own directed-broadcast guard.
fn cover(grant: Prefix, range: Prefix, table: &[Route<'_>], out: &mut Vec<Uplink>) -> Result<()> {
    ensure!(out.len() < MAX_PIECES, "too_many_subnets");
    let mut split = false;
    let mut best = 0;
    for r in table.iter().filter(|r| r.net.overlaps(range)) {
        ensure!(r.valid, "subnet_overlap");
        if r.net.bits > range.bits {
            split = true;
        } else {
            best = best.max(r.net.bits);
        }
    }
    if split {
        let bits = range.bits + 1;
        for base in [
            range.base.to_bits(),
            range.base.to_bits() | (1u32 << (32 - bits)),
        ] {
            cover(
                grant,
                Prefix {
                    base: base.into(),
                    bits,
                },
                table,
                out,
            )?;
        }
        return Ok(());
    }
    let mut choices = table
        .iter()
        .filter(|r| r.net.bits == best && r.net.contains(range.base));
    let r = choices.next().context("gateway_unavailable")?;
    ensure!(
        choices.all(|c| (c.dev, c.direct, c.next) == (r.dev, r.direct, r.next)),
        "gateway_ambiguous"
    );
    if !r.direct {
        let via = r.next.context("gateway_unavailable")?;
        ensure!(
            r.net.base.is_private()
                && r.net.last().is_private()
                && via.is_private()
                && !grant.contains(via)
                && table.iter().any(|link| link.valid
                    && link.direct
                    && link.dev == r.dev
                    && link.net.usable(via)),
            "gateway_unavailable"
        );
    }
    if range.bits == 32 {
        ensure!(r.net.usable(range.base), "gateway_unavailable");
    }
    out.push(Uplink {
        range: Some(range),
        origin: Some(r.net),
        dev: r.dev.into(),
        via: r.next,
    });
    Ok(())
}

pub(super) fn resolve(plans: &[Plan], data: &str) -> Result<Uplinks> {
    let table = parse(data);
    let mut result = Uplinks::new();
    let mut total = 0;
    for p in plans.iter().filter(|p| p.gateway()) {
        let mut paths = Vec::new();
        for prefix in p.network.subnets() {
            cover(prefix, prefix, &table, &mut paths)?;
        }
        total += paths.len();
        ensure!(total <= MAX_PIECES, "too_many_subnets");
        result.insert(p.id.clone(), paths);
    }
    Ok(result)
}

pub(super) fn pin(lans: &Uplinks) -> Result<String> {
    Ok(digest(&serde_json::to_vec(lans)?))
}

pub(in crate::adapter) fn preview(plans: &[Plan]) -> Result<(String, Value)> {
    let data = ip(&["-o", "-4", "route", "show", "table", "all"])?;
    let lans = resolve(plans, &data)?;
    Ok((pin(&lans)?, json!(lans)))
}

pub(in crate::adapter) fn suggestions() -> Result<Value> {
    let data = ip(&["-o", "-4", "route", "show", "table", "all"])?;
    let table = parse(&data);
    let mut choices = BTreeMap::new();
    for r in &table {
        // Never import VPNs, a default or a catch-all private supernet
        // automatically. An explicit CIDR can still be entered manually.
        if !r.valid
            || r.net.bits < 16
            || !r.net.base.is_private()
            || !r.net.last().is_private()
            || ["tun", "tap", "wg", "docker", "veth", "tailscale", "zt"]
                .iter()
                .any(|p| r.dev.starts_with(p))
        {
            continue;
        }
        let mut parts = Vec::new();
        if cover(r.net, r.net, &table, &mut parts).is_ok() && parts.len() == 1 {
            choices.insert(r.net, parts.pop().unwrap());
        }
        if choices.len() >= MAX_PIECES {
            break;
        }
    }
    Ok(json!({"routes": choices.into_values().collect::<Vec<_>>() }))
}

#[cfg(test)]
mod tests {
    use super::*;
    fn resolve_one(prefix: &str, table: &str) -> Result<Vec<Uplink>> {
        let net = prefix.parse().unwrap();
        let mut out = vec![];
        cover(net, net, &parse(table), &mut out)?;
        Ok(out)
    }

    const ROUTES: &str = "default via 172.18.0.1 dev edge
172.18.0.0/24 dev eth0 proto kernel scope link src 172.18.0.2
172.19.2.0/24 via 172.18.0.1 dev eth0
172.19.3.0/24 via 172.18.0.3 dev eth0";
    #[test]
    fn whole_grant_requires_all_routes_and_binds_each_hop() {
        let paths = resolve_one("172.19.2.0/23", ROUTES).unwrap();
        assert_eq!(paths.len(), 2);
        assert_eq!(paths[1].via.unwrap().octets(), [172, 18, 0, 3]);
        assert!(resolve_one("172.19.0.0/22", ROUTES).is_err());
        assert!(resolve_one("172.19.2.255/32", ROUTES).is_err());
        assert!(resolve_one("172.19.2.31/32", ROUTES).is_ok());
        for extra in [
            "172.19.2.0/24 via 172.18.0.3 dev eth0",
            "blackhole 172.19.3.64/26",
            "172.19.3.128/25 dev bad scope link table 124",
            "172.19.2.128/25 via 172.16.1.5 dev eth0",
            "172.19.3.128/25 dev awa0 scope link",
            "172.19.3.128/25 dev down scope link linkdown",
        ] {
            assert!(
                resolve_one("172.19.2.0/23", &format!("{ROUTES}\n{extra}")).is_err(),
                "{extra}"
            );
        }
    }

    #[test]
    fn more_specific_routes_do_not_expand_the_grant() {
        let paths = resolve_one(
            "172.19.2.0/24",
            &format!("{ROUTES}\n172.19.2.64/26 via 172.18.0.3 dev eth0"),
        )
        .unwrap();
        assert_eq!(paths.len(), 3);
        assert_eq!(paths[0].origin.unwrap().bits, 24);
        assert_eq!(paths[1].origin.unwrap().bits, 26);
        assert_eq!(paths[2].range.unwrap().bits, 25);
    }
}
