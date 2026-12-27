//! All resources here belong to one explicit, foreground adapter. No change
//! to a physical link, main default route, resolver or global forwarding flag.
use super::{Device, Plan, SPECIAL, fs, ip, mesh, safe_device};
use anyhow::{Context, Result, ensure};
use std::{ffi::CString, net::Ipv6Addr};

pub(super) fn inspect6(plans: &[Plan]) -> Result<()> {
    let routes = ip(&["-o", "-6", "route", "show", "table", "all"])?;
    for line in routes.lines() {
        let mut parts = line.split_whitespace();
        let first = parts.next().unwrap_or_default();
        let dest = match first {
            "local" | "unreachable" | "throw" | "blackhole" | "prohibit" | "unicast" => {
                parts.next().unwrap_or_default()
            }
            other => other,
        };
        let (address, bits) = dest.split_once('/').unwrap_or((dest, "128"));
        let (Ok(address), Ok(bits)) = (address.parse::<Ipv6Addr>(), bits.parse::<u8>()) else {
            continue;
        };
        ensure!(
            !plans.iter().any(|plan| plan.overlaps6(address, bits)),
            "subnet_overlap"
        );
    }
    Ok(())
}

fn index(name: &str) -> Result<u32> {
    let c = CString::new(name)?;
    // SAFETY: NUL-terminated name backed by a live CString.
    let i = unsafe { libc::if_nametoindex(c.as_ptr()) };
    ensure!(i != 0, "adapter_unavailable");
    Ok(i)
}

pub struct Bridge {
    name: String,
    index: u32,
}
impl Bridge {
    pub(super) fn create(plan: &Plan, tap: &str, mtu: &str) -> Result<Self> {
        let name = format!("awb{}", &plan.id[..12]);
        let mac = mesh::mac(plan.local())
            .map(|b| format!("{b:02x}"))
            .join(":");
        // Only a freshly created TAP is enslaved. No administrator-supplied
        // shell command, existing bridge or physical interface is accepted.
        ip(&[
            "link",
            "add",
            "name",
            &name,
            "address",
            &mac,
            "type",
            "bridge",
            "stp_state",
            "0",
            "mcast_snooping",
            "0",
        ])?;
        let owned = Self {
            index: index(&name)?,
            name,
        };
        let br = &owned.name;
        ip(&["link", "set", "dev", tap, "mtu", mtu, "master", br, "up"])?;
        ip(&["link", "set", "dev", br, "mtu", mtu, "up"])?;
        ip(&[
            "-4",
            "addr",
            "add",
            &format!("{}/28", plan.local()),
            "broadcast",
            "+",
            "dev",
            br,
        ])?;
        Ok(owned)
    }
}
impl Drop for Bridge {
    fn drop(&mut self) {
        if index(&self.name).is_ok_and(|i| i == self.index) {
            let _ = ip(&["link", "delete", "dev", &self.name, "type", "bridge"]);
        }
    }
}

pub(super) fn outbound() -> Result<String> {
    ensure!(
        fs::read_to_string("/proc/sys/net/ipv4/ip_forward")?.trim() == "1",
        "forwarding_disabled"
    );
    let routes = ip(&["-o", "-4", "route", "show", "table", "main", "default"])?;
    let devices = routes.split_whitespace().collect::<Vec<_>>();
    ensure!(
        routes.lines().count() == 1 && devices.first() == Some(&"default"),
        "gateway_unavailable"
    );
    let mut names = devices.windows(2).filter(|w| w[0] == "dev").map(|w| w[1]);
    let name = names.next().context("gateway_unavailable")?;
    ensure!(
        names.next().is_none()
            && safe_device(name)
            && name != "lo"
            && !name.starts_with("awa")
            && !name.starts_with("awb"),
        "gateway_unavailable"
    );
    Ok(name.into())
}

/// An exit is selected only for one explicitly named non-agent UID. Preserve
/// existing specific routes (including LANs), and keep default WAN routing
/// for other users, all forwarded traffic and the transport itself.
pub struct Policy {
    table: String,
    uid: String,
    throws: Vec<String>,
    main: bool,
    active: bool,
}
impl Policy {
    fn rule(&self, action: &str, main: bool) -> Result<()> {
        let (pref, table) = if main {
            ("32500", "main")
        } else {
            ("32501", self.table.as_str())
        };
        let mut args = vec![
            "-4", "rule", action, "pref", pref, "iif", "lo", "uidrange", &self.uid, "lookup", table,
        ];
        if main {
            args.extend(["suppress_prefixlength", "0"])
        }
        ip(&args)?;
        Ok(())
    }
}
impl Drop for Policy {
    fn drop(&mut self) {
        if self.active {
            let _ = self.rule("del", false);
        }
        if self.main {
            let _ = self.rule("del", true);
        }
        for net in &self.throws {
            let _ = ip(&["-4", "route", "del", "throw", net, "table", &self.table]);
        }
        // The kernel deletes the unicast default with the TUN even on SIGKILL.
    }
}

impl Device {
    pub(crate) fn activate_exit(&mut self, plan: &Plan, uid: u32) -> Result<()> {
        ensure!(
            plan.network.kind == super::Kind::Exit && !plan.publish && self.rules.is_some(),
            "invalid_network"
        );
        let table = (0x0a00_0000 | u32::from_str_radix(&plan.id[..6], 16)?).to_string();
        let rules = ip(&["-4", "rule", "show"])?;
        ensure!(
            !rules
                .lines()
                .any(|l| l.starts_with("32500:") || l.starts_with("32501:"))
                && !rules.split_whitespace().any(|s| s == table)
                && !ip(&["-4", "route", "show", "table", "all"])?
                    .split_whitespace()
                    .any(|s| s == table),
            "subnet_overlap"
        );
        let mut policy = Policy {
            table,
            uid: format!("{uid}-{uid}"),
            throws: vec![],
            main: false,
            active: false,
        };
        // A reply's source is a public Internet host, not the peer's virtual
        // address. On this new TUN only, let conntrack enforce the return path.
        let rp = format!("/proc/sys/net/ipv4/conf/{}/rp_filter", self.name);
        if fs::read_to_string(&rp)?.trim() == "1"
            || fs::read_to_string("/proc/sys/net/ipv4/conf/all/rp_filter")?.trim() == "1"
        {
            fs::write(&rp, "2\n")?;
        }
        for prefix in SPECIAL.lines() {
            let net = prefix.to_owned();
            ip(&["-4", "route", "add", "throw", &net, "table", &policy.table])?;
            policy.throws.push(net);
        }
        ip(&[
            "-4",
            "route",
            "add",
            "default",
            "dev",
            &self.name,
            "src",
            &plan.local().to_string(),
            "table",
            &policy.table,
        ])?;
        policy.rule("add", true)?;
        policy.main = true;
        policy.rule("add", false)?;
        policy.active = true;
        self.exit = Some(policy);
        Ok(())
    }
}
