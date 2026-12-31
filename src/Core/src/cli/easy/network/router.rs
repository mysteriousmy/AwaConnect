//! Fixed-purpose OpenWrt reviewer. Rebuild every argument from typed fields,
//! even when the unprivileged service itself supplied the plan.
use super::*;
use crate::cli::{Cli, Command};
use clap::Parser;
use std::fmt::Write;

pub(in crate::cli) struct RouterPlan {
    pub review: String,
    pub hash: String,
    pub worker: adapter::Args,
}

pub(in crate::cli) fn router_plan(id: &str, lan_only: bool) -> Result<RouterPlan> {
    const LIMIT: u64 = 512 * 1024;
    let mut bytes = Vec::new();
    std::io::stdin().take(LIMIT + 1).read_to_end(&mut bytes)?;
    ensure!(bytes.len() as u64 <= LIMIT, "invalid_request");
    let reply: Value = serde_json::from_slice(&bytes).context("invalid_request")?;
    ensure!(reply["ok"] == true, "invalid_network");
    prepare(&reply["data"], id, lan_only)
}

fn prepare(view: &Value, id: &str, lan_only: bool) -> Result<RouterPlan> {
    let first: Plan = serde_json::from_value(view["plan"].clone()).context("invalid_network")?;
    ensure!(first.id == id, "config_changed");
    let mut plans = vec![first];
    let links: Vec<Plan> =
        serde_json::from_value(view["links"].clone()).context("invalid_network")?;
    plans.extend(links);
    Plan::check(&plans)?;
    ensure!(
        plans
            .iter()
            .all(|p| (!lan_only || (p.gateway() && p.network.mesh))
                && (p.publish || p.network.kind != Kind::Exit)),
        "invalid_network"
    );
    ensure!(view["gatewayError"].is_null(), "gateway_unavailable");
    ensure!(rows(&view["conflicts"]).is_empty(), "subnet_overlap");
    let pid: u32 = view["args"][4]
        .as_str()
        .and_then(|v| v.parse().ok())
        .filter(|pid| *pid > 0)
        .context("invalid_network")?;
    let mut args = adapter::worker_args("/etc/awaconnect/net.sock", pid, &plans);
    let paths = read_egress(&plans, view, &mut args)?;
    ensure!(view["args"] == json!(args), "config_changed");
    let cmd = Cli::try_parse_from(std::iter::once("awaconnect".to_owned()).chain(args))
        .context("invalid_network")?;
    let Command::Adapter(worker) = cmd.action else {
        bail!("invalid_network")
    };
    let review = describe(&plans, &paths, view["egress"].as_str())?;
    Ok(RouterPlan {
        hash: model::digest(review.as_bytes()),
        review,
        worker,
    })
}

// Keep the pre-0.2.3 pin format for unaffected links. A LAN gateway must be
// approved once more to cover the route split, interfaces and next hops.
fn describe(plans: &[Plan], paths: &Uplinks, pin: Option<&str>) -> Result<String> {
    let mut text = String::new();
    for (i, p) in plans.iter().enumerate() {
        let n = &p.network;
        let subnet = n.subnet.map(|s| s.to_string()).unwrap_or_default();
        if i == 0 {
            writeln!(
                text,
                "id={}\ndevice={}\npeer={}\nrevision={}\npublish={}\nhost={}\nsubnet={subnet}",
                p.id, p.device, p.peer, p.revision, p.publish, n.host
            )?;
        } else {
            writeln!(
                text,
                "link={} peer={} revision={} role={} host={} client={} subnet={}",
                p.id,
                p.peer,
                p.revision,
                if p.publish { "P" } else { "C" },
                n.host,
                n.client,
                if subnet.is_empty() { "-" } else { &subnet }
            )?;
        }
        if let Some(alias) = p.alias {
            writeln!(text, "alias={alias}")?;
        }
        if n.extended() {
            writeln!(text, "kind={} mtu={}", n.kind.name(), n.mtu)?;
        }
        if n.kind == Kind::Exit {
            writeln!(
                text,
                "Public IPv4 egress through this router. NAT and forwarding for the selected peer."
            )?;
        }
        if n.kind == Kind::Bridge {
            writeln!(text, "Isolated TAP and bridge on a /28. No physical ports.")?;
        }
        if i == 0 && n.mesh {
            writeln!(text, "client={}", n.client)?;
        }
        if let Some(m) = &n.members {
            writeln!(text, "members={}", m.wire())?;
        }
        let r = &n.routing;
        if !r.empty() || p.gateway() {
            writeln!(
                text,
                "source={} protocols={} lanInitiated={}",
                if r.preserve_source { "native" } else { "SNAT" },
                r.protocols,
                r.allow_inbound
            )?;
            if r.preserve_source {
                writeln!(text, "returnRoute={}/32", n.client)?;
            }
            for cidr in &r.routes {
                write!(text, "route={cidr}")?;
                if let Some(alias) = p.aliases.get(cidr) {
                    write!(text, " alias={alias}")?;
                }
                text.push('\n');
            }
        }
        for hop in paths.get(&p.id).into_iter().flatten() {
            writeln!(
                text,
                "{} dev {} via {} ({})",
                hop.range,
                hop.dev,
                hop.via
                    .map(|v| v.to_string())
                    .unwrap_or_else(|| "direct".into()),
                hop.origin
            )?;
        }
    }
    if let Some(pin) = pin {
        writeln!(text, "egress={pin}")?;
    }
    Ok(text)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn review_hash_covers_policy_uplinks_and_all_edges_but_survives_restarts() {
        let id = "1".repeat(32);
        let mut first:Plan=serde_json::from_value(json!({"id":id,"device":"a".repeat(64),"peer":"b".repeat(64),
            "revision":1,"publish":true,"network":{"host":"10.90.2.1","client":"10.90.3.2","mesh":true,
            "subnet":"172.24.10.0/24","routing":{"routes":["172.24.30.25/32"],"preserveSource":true,"protocols":"1,6,17,47"}}})).unwrap();
        let pin = "9e111333da216f4b072c2f45fa632cbecd193d9fcc7513589ca73d4115e44a2e";
        let mut args = adapter::worker_args("/etc/awaconnect/net.sock", 5, &[first.clone()]);
        args.extend(["--egress".into(), pin.into()]);
        let mut view = json!({"plan":first,"links":[],"args":args,"egress":pin,
        "uplinks":{id.clone():[
            {"range":"172.24.10.0/24","origin":"172.24.10.0/24","dev":"br-lan","via":null},
            {"range":"172.24.30.25/32","origin":"172.24.30.0/24","dev":"br-lan","via":"172.24.10.2"}
        ]}});
        let approved = prepare(&view, &id, true).unwrap();
        assert!(approved.review.contains("returnRoute=10.90.3.2/32"));
        view["args"][4] = json!("500");
        assert_eq!(prepare(&view, &id, true).unwrap().hash, approved.hash);
        let mut other = view.clone();
        other["args"][2] = json!("/tmp/other");
        assert!(prepare(&other, &id, true).is_err());
        other = view.clone();
        other["uplinks"][&id][1]["via"] = json!("172.24.10.3");
        assert!(prepare(&other, &id, true).is_err());
        other = view.clone();
        other["plan"]["network"]["routing"]["allowInbound"] = json!(true);
        assert!(prepare(&other, &id, true).is_err());
        first.network.routing = Default::default();
        first.network.subnet = None;
        let args = adapter::worker_args("/etc/awaconnect/net.sock", 55, &[first.clone()]);
        let legacy = json!({"plan":first,"links":[],"args":args});
        assert!(prepare(&legacy, &id, true).is_err());
        assert_eq!(
            prepare(&legacy, &id, false).unwrap().review,
            format!(
                "id={id}\ndevice={}\npeer={}\nrevision=1\npublish=true\nhost=10.90.2.1\nsubnet=\nclient=10.90.3.2\n",
                "a".repeat(64),
                "b".repeat(64)
            )
        );
    }
}
