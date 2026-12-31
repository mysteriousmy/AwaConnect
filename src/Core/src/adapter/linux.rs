use super::{
    Kind, Plan,
    mesh::{self, SPECIAL},
    unix::{Device, command},
};
use anyhow::{Context, Result, ensure};
mod advanced;
pub use advanced::{Bridge, Policy};
use std::{
    fs::{self, OpenOptions},
    io::Write,
    os::fd::AsRawFd,
    process::{Command, Stdio},
};

// Only absolute paths in system directories. OpenWrt may install the
// full iproute2 tool alongside a BusyBox applet.
fn system_tool(names: &[&'static str]) -> Result<&'static str> {
    names
        .iter()
        .copied()
        .find(|p| std::path::Path::new(p).is_file())
        .context("adapter_unavailable")
}
fn ip(args: &[&str]) -> Result<String> {
    command(
        system_tool(&[
            "/usr/libexec/ip-full",
            "/sbin/ip",
            "/usr/sbin/ip",
            "/usr/bin/ip",
        ])?,
        args,
    )
}
fn nft_tool() -> Result<&'static str> {
    system_tool(&["/usr/sbin/nft", "/sbin/nft", "/usr/bin/nft"])
}
fn nft(args: &[&str]) -> Result<String> {
    command(nft_tool()?, args)
}
fn safe_device(name: &str) -> bool {
    !name.is_empty()
        && name.len() < libc::IFNAMSIZ
        && name
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || b"_.-".contains(&c))
}
mod routes;
use routes::{Uplink, Uplinks};
pub(super) use routes::{preview, suggestions};

fn valid_lan(dev: &str) -> bool {
    safe_device(dev) && dev != "lo" && !dev.starts_with("awa") && !dev.starts_with("awb")
}

fn destinations(routes: &str) -> impl Iterator<Item = super::Prefix> + '_ {
    routes.lines().filter_map(|line| {
        let mut row = line.split_whitespace();
        let first = row.next()?;
        let dest = if matches!(
            first,
            "broadcast" | "local" | "unreachable" | "blackhole" | "throw" | "prohibit" | "unicast"
        ) {
            row.next()?
        } else {
            first
        };
        let (addr, mask) = dest.split_once('/').unwrap_or((dest, "32"));
        super::Prefix::route(addr.parse().ok()?, mask.parse().ok()?)
    })
}

pub(super) fn ipv4_routes() -> Result<Vec<super::Prefix>> {
    let rows = ip(&["-o", "-4", "route", "show", "table", "all"])?;
    Ok(destinations(&rows).collect())
}

fn inspect(plans: &[Plan], routes: &str, egress: Option<&str>) -> Result<Uplinks> {
    for route in destinations(routes) {
        ensure!(
            plans
                .iter()
                .all(|plan| !plan.overlaps(route.base, route.bits)),
            "subnet_overlap"
        );
    }
    let mut lans = routes::resolve(plans, routes)?;
    if !lans.is_empty() {
        ensure!(egress == Some(&routes::pin(&lans)?), "uplink_changed");
        ensure!(
            fs::read_to_string("/proc/sys/net/ipv4/ip_forward")?.trim() == "1",
            "forwarding_disabled"
        );
    } else {
        ensure!(egress.is_none(), "uplink_changed");
    }
    for plan in plans {
        if plan.network.kind == Kind::Exit && plan.publish {
            lans.insert(
                plan.id.clone(),
                vec![Uplink {
                    dev: advanced::outbound()?,
                    via: None,
                    range: None,
                    origin: None,
                }],
            );
        }
    }
    Ok(lans)
}

fn nft_apply(script: &str) -> Result<()> {
    let mut child = Command::new(nft_tool()?)
        .args(["-f", "-"])
        .env_clear()
        .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
        .env("LC_ALL", "C")
        .stdin(Stdio::piped())
        .spawn()?;
    let input = child.stdin.take().unwrap().write_all(script.as_bytes());
    let exit = child.wait()?;
    input?;
    ensure!(exit.success(), "firewall_failed");
    Ok(())
}

/// Each worker owns one randomly named device and an equally narrow NAT
/// table. Both name AND kernel ifindex must match for any forwarding rule.
pub struct Rules {
    name: String,
    label: String,
    fw4: bool,
    lans: Uplinks,
}

impl Rules {
    fn for_plan(name: &str, id: &str) -> Self {
        Self {
            name: format!("awac_{name}"),
            label: format!("awaconnect-{id}"),
            fw4: false,
            lans: Default::default(),
        }
    }
    fn remove(&self) -> Result<()> {
        let match_label = format!("comment \"{}\"", self.label);
        if self.fw4
            && let Ok(chain) = nft(&["-a", "list", "chain", "inet", "fw4", "forward"])
        {
            for line in chain.lines().filter(|l| l.contains(&match_label)) {
                if let Some((_, handle)) = line.rsplit_once("# handle ")
                    && let Ok(value) = handle.trim().parse::<u64>()
                {
                    let _ = nft(&[
                        "delete",
                        "rule",
                        "inet",
                        "fw4",
                        "forward",
                        "handle",
                        &value.to_string(),
                    ]);
                }
            }
        }
        if let Ok(body) = nft(&["list", "table", "ip", &self.name]) {
            ensure!(body.contains(&match_label), "firewall_failed");
            nft(&["delete", "table", "ip", &self.name])?;
        }
        Ok(())
    }
    fn install(plans: &[Plan], name: &str, lans: Uplinks) -> Result<Self> {
        let mut rules = Self::for_plan(name, &plans[0].id);
        rules.fw4 = nft(&["list", "chain", "inet", "fw4", "forward"]).is_ok();
        rules.lans = lans;
        rules.remove()?;
        rules.replace(plans, name, false)?;
        Ok(rules)
    }
    // Delete and replace in a single nft transaction, including fw4 exceptions.
    fn replace(&self, plans: &[Plan], name: &str, previous: bool) -> Result<()> {
        let interface = std::ffi::CString::new(name)?;
        // SAFETY: the interface name is a valid NUL-terminated string.
        let index = unsafe { libc::if_nametoindex(interface.as_ptr()) };
        ensure!(index != 0, "adapter_unavailable");
        let table = &self.name;
        let label = &self.label;
        let mut script = String::new();
        if previous {
            ensure!(
                nft(&["list", "table", "ip", table])?.contains(&format!("comment \"{label}\"")),
                "firewall_failed"
            );
            if self.fw4 {
                let chain = nft(&["-a", "list", "chain", "inet", "fw4", "forward"])?;
                for line in chain
                    .lines()
                    .filter(|l| l.contains(&format!("comment \"{label}\"")))
                {
                    let (_, handle) = line.rsplit_once("# handle ").context("firewall_failed")?;
                    let handle = handle.trim().parse::<u64>()?;
                    script.push_str(&format!("delete rule inet fw4 forward handle {handle}\n"));
                }
            }
            script.push_str(&format!("delete table ip {table}\n"));
        }
        script.push_str(&format!(
            r#"create table ip {table}
add chain ip {table} guard {{ type filter hook forward priority -5; policy accept; }}
add chain ip {table} source {{ type nat hook postrouting priority 99; policy accept; }}
add chain ip {table} verify {{ type filter hook postrouting priority 310; policy accept; }}
add chain ip {table} local {{ type filter hook input priority -5; policy accept; }}
"#
        ));
        for p in plans {
            let exit = p.network.kind == Kind::Exit;
            if exit {
                let ingress = format!("meta iif {index} iifname \"{name}\"");
                if !p.publish {
                    // Replies only. A guest never accepts a new connection from
                    // the remote exit, even when the host firewall is permissive.
                    // Use an explicit positive state match. Comparing a
                    // single state to a combined bitmask rejects valid replies.
                    script.push_str(&format!(
                        "add rule ip {table} local {ingress} ct direction reply ct state established accept\n\
                         add rule ip {table} local {ingress} drop\n"
                    ));
                    continue;
                }
                script.push_str(&format!("add rule ip {table} local {ingress} drop\n"));
            }
            if !p.publish || (!exit && p.network.subnet.is_none()) {
                continue;
            }
            let client = p.network.client;
            let enter = format!("meta iif {index} iifname \"{name}\"");
            let leave = format!("meta oif {index} oifname \"{name}\"");
            script.push_str(&format!(
                "add rule ip {table} guard {enter} ip saddr {client} ct status dnat drop\n"
            ));
            if p.network.routing.preserve_source {
                // A stale conntrack mapping or another NAT chain must not
                // silently change the source after we approve native routing.
                script.push_str(&format!(
                    "add rule ip {table} verify {enter} ct original ip saddr {client} ip saddr != {client} counter drop\n"
                ));
            }
            for uplink in self.lans.get(&p.id).context("gateway_unavailable")? {
                let net = if let Some(prefix) = uplink.range {
                    prefix.to_string()
                } else {
                    ensure!(exit, "invalid_network");
                    let reserved = SPECIAL.lines().collect::<Vec<_>>().join(", ");
                    format!("!= {{ {reserved} }}")
                };
                let lan = &uplink.dev;
                let next = match (uplink.via, uplink.origin) {
                    (Some(via), _) => format!(" rt ip nexthop {via}"),
                    (None, Some(origin)) => format!(" rt ip nexthop {origin}"),
                    _ => String::new(),
                };
                let forward =
                    format!("{enter} oifname \"{lan}\" ip saddr {client} ip daddr {net}{next}");
                let back = format!("{leave} iifname \"{lan}\" ip daddr {client}");
                let state = if p.network.routing.allow_inbound {
                    ""
                } else if exit {
                    " ct state established,related"
                } else {
                    " ct direction reply ct state established"
                };
                let reverse = format!("{back} ip saddr {net}{state}");
                if let Some(origin) = uplink.origin.filter(|x| x.bits < 31) {
                    for edge in [origin.base, origin.last()] {
                        if uplink.range.is_some_and(|r| r.contains(edge)) {
                            script.push_str(&format!(
                                "add rule ip {table} guard {enter} ip saddr {client} ip daddr {edge} drop\n\
                                 add rule ip {table} guard {back} ip saddr {edge} drop\n"
                            ));
                        }
                    }
                }
                let mut accept = vec![forward.clone(), reverse];
                if !exit {
                    // A path-MTU error can originate at an intermediate router.
                    // Match the original granted flow, not a new router address.
                    accept.push(format!(
                        "{back} ct state related ip protocol icmp icmp type {{ destination-unreachable, time-exceeded }} ct original ip saddr {client} ct original ip daddr {net}"
                    ));
                }
                for rule in &accept {
                    script.push_str(&format!("add rule ip {table} guard {rule} accept\n"));
                    if self.fw4 {
                        script.push_str(&format!(
                            "insert rule inet fw4 forward {rule} accept comment \"{label}\"\n"
                        ));
                    }
                }
                if !p.network.routing.preserve_source {
                    script.push_str(&format!(
                        "add rule ip {table} source {forward} masquerade\n"
                    ));
                }
                if p.network.mesh {
                    script.push_str(&format!(
                        "add rule ip {table} local {enter} ip saddr {client} ip daddr {net} drop\n"
                    ));
                }
            }
        }
        script.push_str(&format!(
            r#"add rule ip {table} guard meta iif {index} iifname "{name}" drop comment "{label}"
add rule ip {table} guard meta oif {index} oifname "{name}" drop
"#
        ));
        nft_apply(&script).context("firewall_failed")
    }
}
impl Drop for Rules {
    fn drop(&mut self) {
        let _ = self.remove();
    }
}

impl Device {
    pub fn withdraw(&mut self, p: &Plan, others: &[Plan]) -> Result<()> {
        if p.publish
            && p.network.subnet.is_some()
            && let Some(rules) = self.rules.as_ref()
        {
            rules.replace(others, &self.name, true)?;
        }
        for (address, bits) in
            super::routes(std::slice::from_ref(p)).difference(&super::routes(others))
        {
            ip(&[
                "-4",
                "route",
                "del",
                &format!("{address}/{bits}"),
                "dev",
                &self.name,
            ])?;
        }
        for address in p.routes6() {
            ip(&[
                "-6",
                "route",
                "del",
                &format!("{address}/128"),
                "dev",
                &self.name,
            ])?;
        }
        if p.local6().is_some() && !others.iter().any(|other| other.network.kind.dual()) {
            ip(&[
                "-6",
                "addr",
                "del",
                &format!("{}/128", p.local6().context("invalid_network")?),
                "dev",
                &self.name,
            ])?;
        }
        Ok(())
    }
}

pub fn create(plans: &[Plan], egress: Option<&str>) -> Result<Device> {
    let plan = &plans[0];
    let routes = ip(&["-o", "-4", "route", "show", "table", "all"])?;
    let lans = inspect(plans, &routes, egress)?;
    let local6 = plans.iter().find_map(Plan::local6);
    if local6.is_some() {
        advanced::inspect6(plans)?;
    }
    let bridge = plan.network.kind == Kind::Bridge;
    let name = format!("awa{}", &plan.id[..12]);
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .open("/dev/net/tun")
        .context("adapter_unavailable")?;
    // SAFETY: Linux ifreq is a C structure. The entire name array is initially
    // zero, and only the flags field of its union is consumed by TUNSETIFF.
    unsafe {
        let mut request: libc::ifreq = std::mem::zeroed();
        for (d, b) in request.ifr_name.iter_mut().zip(name.bytes()) {
            *d = b as _;
        }
        let kind = if bridge { libc::IFF_TAP } else { libc::IFF_TUN };
        request.ifr_ifru.ifru_flags = (kind | libc::IFF_NO_PI | libc::IFF_TUN_EXCL) as _;
        ensure!(
            libc::ioctl(file.as_raw_fd(), libc::TUNSETIFF, &mut request) == 0,
            "adapter_denied"
        );
    }
    let mut dev = Device::new(file)?;
    dev.name = name.clone();
    let mtu = Plan::mtu(plans).to_string();
    if bridge {
        dev.bridge = Some(Bridge::create(plan, &name, &mtu)?);
        return Ok(dev);
    }
    if !lans.is_empty() || plan.network.kind == Kind::Exit {
        dev.rules = Some(Rules::install(plans, &name, lans)?);
    }
    if let Some(segment) = plan.network.segment() {
        // Give games the actual netmask and let the kernel install its
        // broadcast route. Removing the TUN also removes that route.
        ip(&[
            "-4",
            "addr",
            "add",
            &format!("{}/{}", plan.local(), segment.bits),
            "broadcast",
            "+",
            "dev",
            &name,
        ])?;
    } else {
        ip(&[
            "-4",
            "addr",
            "add",
            &format!("{}/32", plan.local()),
            "dev",
            &name,
        ])?;
    }
    if plans.iter().any(|p| p.network.kind == Kind::Discovery) {
        ip(&["link", "set", "dev", &name, "multicast", "on"])?;
    }
    ip(&["link", "set", "dev", &name, "mtu", &mtu, "up"])?;
    if let Some(local) = local6 {
        ip(&[
            "-6",
            "addr",
            "add",
            &format!("{local}/128"),
            "dev",
            &name,
            "nodad",
        ])?;
        for dst in plans.iter().flat_map(Plan::routes6) {
            ip(&[
                "-6",
                "route",
                "add",
                &format!("{dst}/128"),
                "dev",
                &name,
                "src",
                &local.to_string(),
            ])?;
        }
    }
    let add = |prefix: &str| {
        ip(&[
            "-4",
            "route",
            "add",
            prefix,
            "dev",
            &name,
            "src",
            &plan.local().to_string(),
        ])
    };
    for (address, bits) in super::routes(plans) {
        add(&format!("{address}/{bits}"))?;
    }
    Ok(dev)
}
