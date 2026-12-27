//! Build proposals strictly from local listeners, without using peer-supplied
//! names, ports or addresses as system command arguments.
use super::*;
use std::net::{Ipv4Addr, SocketAddr};

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq, Debug)]
#[serde(deny_unknown_fields)]
struct Port {
    protocol: String,
    family: u8,
    port: u16,
    source: Option<Ipv4Addr>,
    destination: Option<Ipv4Addr>,
    discovery: bool,
}

impl Port {
    fn check(&self) -> Result<()> {
        ensure!(
            self.port >= 1024
                && matches!(self.family, 4 | 6)
                && matches!(self.protocol.as_str(), "udp" | "tcp"),
            "invalid_request"
        );
        if self.discovery {
            ensure!(
                self.port == 44937
                    && self.protocol == "udp"
                    && self.family == 4
                    && self.source.is_none()
                    && self.destination.is_none(),
                "invalid_request"
            )
        } else {
            match (self.source, self.destination) {
                (None, None) => (),
                (Some(from), Some(to)) => ensure!(
                    self.family == 4 && from.is_private() && to.is_private() && from != to,
                    "invalid_request"
                ),
                _ => bail!("invalid_request"),
            }
        }
        Ok(())
    }
    fn token(&self) -> String {
        let base = format!("{}{}:{}", self.protocol, self.family, self.port);
        if self.discovery {
            format!("{base}:discovery")
        } else if let (Some(source), Some(target)) = (self.source, self.destination) {
            format!("{base}:{source}:{target}")
        } else {
            base
        }
    }
}
fn ports(st: &Value) -> Vec<Port> {
    let mut ports = vec![];
    let mut push = |p: Port| {
        if p.check().is_ok() && !ports.contains(&p) && ports.len() < 128 {
            ports.push(p)
        }
    };
    let transport = st["personal"]["transport"].as_str().unwrap_or("auto");
    for (proto, list) in [
        ("udp", &st["udpPorts"]),
        ("tcp", &st["personal"]["tcpPorts"]),
    ] {
        if transport == "relay"
            || (transport == "tcp"
                && proto == "udp"
                && !matches!(
                    st["pairExchange"]["phase"].as_str(),
                    Some("listening" | "incoming")
                ))
            || (transport == "quic" && proto == "tcp")
        {
            continue;
        }
        for (i, family) in [4, 6].into_iter().enumerate() {
            if let Some(port) = list[i].as_u64().and_then(|n| u16::try_from(n).ok()) {
                push(Port {
                    protocol: proto.into(),
                    family,
                    port,
                    source: None,
                    destination: None,
                    discovery: false,
                });
            }
        }
    }
    if st["discoveryPort"] == 44937 {
        push(Port {
            protocol: "udp".into(),
            port: 44937,
            family: 4,
            source: None,
            destination: None,
            discovery: true,
        });
    }
    if let Some(entries) = st["accesses"].as_array() {
        for entry in entries {
            if entry["enabled"] != true || entry["withdrawn"] == true {
                continue;
            }
            let Some(SocketAddr::V4(addr)) = entry["bound"].as_str().and_then(|s| s.parse().ok())
            else {
                continue;
            };
            let Some(src) = entry["source"].as_str().and_then(|s| s.parse().ok()) else {
                continue;
            };
            push(Port {
                protocol: entry["share"]["protocol"].as_str().unwrap_or("").into(),
                family: 4,
                port: addr.port(),
                source: Some(src),
                destination: Some(*addr.ip()),
                discovery: false,
            });
        }
    }
    ports.sort_by_key(Port::token);
    ports
}

#[derive(Serialize, Deserialize, Clone)]
#[serde(deny_unknown_fields)]
pub(super) struct Change {
    manager: String,
    zone: String,
    public: bool,
    remove: bool,
    ports: Vec<Port>,
}
impl Change {
    fn tokens(&self) -> Vec<String> {
        self.ports.iter().map(Port::token).collect()
    }
    fn key(&self, p: &Profile) -> Result<String> {
        let mut input = p.tag().into_bytes();
        input.extend(serde_json::to_vec(self)?);
        Ok(model::digest(&input)[..24].to_owned())
    }
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct View {
    manager: String,
    zone: String,
    active: bool,
    owned: bool,
    matches: bool,
    covers: bool,
    public: bool,
    ports: Vec<Port>,
    allow_id: String,
    remove_id: String,
}
impl View {
    fn proposal(&self, remove: bool) -> Change {
        Change {
            manager: self.manager.clone(),
            zone: self.zone.clone(),
            public: !remove && self.public,
            remove,
            ports: if remove {
                Vec::new()
            } else {
                self.ports.clone()
            },
        }
    }
}

fn make_view(p: &Profile, ports: Vec<Port>, public: bool, output: &str) -> Result<View> {
    // One line, five controlled fields. Never print error output from an OS tool.
    let fields = output.trim().split('|').collect::<Vec<_>>();
    ensure!(
        fields.len() == 5
            && matches!(
                fields[0],
                "off"
                    | "unknown"
                    | "unsupported"
                    | "ufw"
                    | "firewalld"
                    | "nftables"
                    | "windows"
                    | "mac"
            )
            && fields[1].len() <= 48
            && fields[1]
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || b"._-".contains(&c)),
        "invalid_response"
    );
    let mut view = View {
        manager: fields[0].into(),
        zone: fields[1].into(),
        active: fields[2] == "1",
        owned: fields[3] == "1",
        matches: fields[4] == "1",
        covers: matches!(fields[4], "1" | "2"),
        public,
        ports,
        allow_id: String::new(),
        remove_id: String::new(),
    };
    view.allow_id = view.proposal(false).key(p)?;
    view.remove_id = view.proposal(true).key(p)?;
    Ok(view)
}
pub(super) fn inspect(p: &Profile, st: Option<&Value>, public: bool) -> Result<View> {
    let ports = st.map(ports).unwrap_or_default();
    let tokens = ports.iter().map(Port::token).collect::<Vec<_>>();
    let output = backend(p, "probe", "", "", public, &tokens)
        .unwrap_or_else(|_| "unknown||0|0|0".to_string());
    make_view(p, ports, public, &output)
}
pub(super) fn describe(view: &View) {
    println!(
        "Firewall / 防火墙  {}  {}   {}   {}",
        view.manager,
        view.zone,
        if view.active {
            "Active / 运行中"
        } else if view.manager == "off" {
            "Off / 已关闭"
        } else {
            "Check OS / 请在系统核对"
        },
        if view.owned {
            "Saved / 已保存规则"
        } else {
            ""
        }
    );
    if view.manager == "mac" {
        println!(
            "Application firewall: allow the agent, all app ports. / macOS 按应用授权，涵盖后台的所有端口。"
        );
    } else {
        println!(
            "{}",
            if view.public {
                "Direct traffic from all networks / 允许公网直连"
            } else {
                "Private networks / 仅限私有网络"
            }
        );
    }
    for port in &view.ports {
        println!("  {}", port.token());
    }
    if view.ports.is_empty() {
        println!("No eligible listeners / 当前没有需放行的监听");
    } else if view.active && !view.covers {
        println!("Review: awaconnect firewall allow   /   核对后再永久放行")
    }
}

pub(super) fn review(
    view: &View,
    action: FirewallAction,
    approval: Option<String>,
    json: bool,
) -> Result<Change> {
    let remove = action == FirewallAction::Remove;
    ensure!(remove || action == FirewallAction::Allow, "invalid_request");
    ensure!(
        !matches!(view.manager.as_str(), "unknown" | "unsupported"),
        "firewall_unsupported"
    );
    if remove {
        ensure!(view.owned, "firewall_conflict");
    } else {
        ensure!(view.active, "firewall_inactive");
        ensure!(!view.ports.is_empty(), "no_listeners");
    }
    if let Some(id) = approval {
        ensure!(
            id == *if remove {
                &view.remove_id
            } else {
                &view.allow_id
            },
            "firewall_changed"
        )
    } else {
        ensure!(!json, "confirmation_required");
        describe(view);
        confirm(if remove {
            "Remove only the saved AwaConnect rules? / 仅移除本应用保存的规则？"
        } else {
            "Permanently allow the entries above and replace our prior rules? / 永久放行以上项目并替换本应用原有规则？"
        })?;
    }
    Ok(view.proposal(remove))
}

pub(super) fn apply(p: &Profile, change: Change) -> Result<()> {
    ensure!(
        change.ports.len() <= 128 && (change.remove || !change.ports.is_empty()),
        "invalid_request"
    );
    for port in &change.ports {
        port.check()?;
    }
    let tokens = change.tokens();
    let view = make_view(
        p,
        change.ports.clone(),
        change.public,
        &backend(p, "probe", "", "", change.public, &tokens)?,
    )?;
    ensure!(
        view.manager == change.manager && view.zone == change.zone,
        "firewall_changed"
    );
    ensure!(
        if change.remove {
            view.owned
        } else {
            view.active
        },
        "firewall_inactive"
    );
    let result = backend(
        p,
        if change.remove { "remove" } else { "allow" },
        &view.manager,
        &view.zone,
        change.public,
        &tokens,
    )?;
    ensure!(result == "ok", "firewall_failed");
    Ok(())
}

#[cfg(target_os = "linux")]
fn backend(
    p: &Profile,
    op: &str,
    manager: &str,
    zone: &str,
    public: bool,
    ports: &[String],
) -> Result<String> {
    let script = include_str!("../../../../../scripts/deploy/linux/firewall.sh");
    let mut cmd = command("/bin/sh");
    cmd.env_clear()
        .args([
            "-c",
            script,
            "AwaConnect",
            op,
            &p.tag(),
            manager,
            zone,
            if public { "public" } else { "lan" },
        ])
        .args(ports);
    capture(&mut cmd).context("firewall_failed")
}

// Called only at an interactive terminal after a local action opens sockets.
// Declining or failing to change the OS firewall never cancels the operation.
pub(super) fn offer(p: &Profile, st: &Value, public: bool) -> Result<()> {
    ensure!(!ports(st).is_empty(), "no_listeners");
    let view = inspect(p, Some(st), public)?;
    if !view.active || view.covers {
        return Ok(());
    }
    if matches!(view.manager.as_str(), "unknown" | "unsupported") {
        eprintln!("Review incoming traffic in the system firewall / 请在系统防火墙核对入站规则。");
        return Ok(());
    }
    let request = review(&view, FirewallAction::Allow, None, false)?;
    elevate(p, Task::Firewall(request), true)?;
    eprintln!("Saved / 已永久保存。移除规则请运行 awaconnect firewall remove");
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    fn example() -> Value {
        json!({
        "web":{"port":12345}, "services":[{"target":"192.168.1.27:8181"}],
        "personal":{"transport":"auto","tcpPorts":[50500,50501]}, "discoveryPort":44937,
        "udpPorts":[50500,50501],
        "accesses":[
            {"enabled":true,"bound":"127.0.0.1:3322","share":{"protocol":"tcp"}},
            {"enabled":true,"bound":"192.168.1.6:8081","source":"192.168.1.9","share":{"protocol":"tcp"}},
            {"enabled":true,"withdrawn":true,"bound":"192.168.1.6:8082","source":"192.168.1.9","share":{"protocol":"udp"}},
            {"enabled":true,"bound":"192.168.1.6:8083","source":"203.0.113.45","share":{"protocol":"tcp"}},
            {"enabled":true,"bound":null,"source":"192.168.1.9","listen":"192.168.1.6:80","share":{"protocol":"tcp"}}
        ]})
    }
    #[test]
    fn only_active_inbound_paths_can_request_a_rule() {
        let mut s = example();
        let list = |s: &Value| ports(s).iter().map(Port::token).collect::<Vec<_>>();
        assert_eq!(
            list(&s),
            [
                "tcp4:50500",
                "tcp4:8081:192.168.1.9:192.168.1.6",
                "tcp6:50501",
                "udp4:44937:discovery",
                "udp4:50500",
                "udp6:50501"
            ]
        );
        s["personal"]["transport"] = json!("tcp");
        assert_eq!(list(&s).len(), 4);
        s["pairExchange"] = json!({"phase":"listening"});
        assert_eq!(list(&s).len(), 6);
        s["personal"]["transport"] = json!("relay");
        assert_eq!(list(&s).len(), 2);
        assert!(
            ports(&json!({"udpPorts":[22,0],"services":[{"target":"192.168.1.27:8181"}]}))
                .is_empty()
        );
    }
    #[test]
    fn approval_pins_account_profile_manager_zone_scope_and_listeners() {
        let profile = Profile {
            account: "1000".into(),
            root: "devices/a".into(),
        };
        let st = example();
        let view = make_view(&profile, ports(&st), false, "firewalld|home|1|1|1").unwrap();
        assert!(review(&view, FirewallAction::Allow, None, true).is_err());
        for (scope, manager) in [
            (true, "firewalld|home|1|1|0"),
            (false, "firewalld|other|1|1|0"),
            (false, "ufw||1|1|1"),
        ] {
            let other = make_view(&profile, ports(&st), scope, manager).unwrap();
            assert!(
                review(
                    &other,
                    FirewallAction::Allow,
                    Some(view.allow_id.clone()),
                    true
                )
                .is_err()
            );
        }
        let mut changed = st;
        changed["udpPorts"] = json!([50500, 51550]);
        let other = make_view(&profile, ports(&changed), false, "firewalld|home|1|1|0").unwrap();
        assert_ne!(view.allow_id, other.allow_id);
        assert_eq!(view.remove_id, other.remove_id);
        assert_ne!(view.remove_id, view.allow_id);
    }
}

#[cfg(windows)]
fn backend(
    p: &Profile,
    op: &str,
    manager: &str,
    _zone: &str,
    public: bool,
    ports: &[String],
) -> Result<String> {
    ensure!(op == "probe" || manager == "windows", "firewall_changed");
    let exe = executable()?;
    let svc = platform::service_executable(p)?;
    let mut cmd = platform::ps()?;
    cmd.env("AWA_FIREWALL_OP", op)
        .env("AWA_FIREWALL_EXE", validate_path(&exe)?)
        .env(
            "AWA_FIREWALL_SERVICE",
            if svc.is_file() && platform::service(p)?.installed {
                validate_path(&svc)?
            } else {
                ""
            },
        )
        .env("AWA_FIREWALL_TAG", p.tag())
        .env("AWA_FIREWALL_SCOPE", if public { "public" } else { "lan" })
        .env("AWA_FIREWALL_PORTS", ports.join(" "))
        .arg(include_str!(
            "../../../../../scripts/deploy/windows/Firewall.ps1"
        ));
    capture(&mut cmd).context("firewall_failed")
}

#[cfg(target_os = "macos")]
fn backend(
    p: &Profile,
    op: &str,
    manager: &str,
    _zone: &str,
    _public: bool,
    _ports: &[String],
) -> Result<String> {
    // Apple's application firewall grants an entire executable. Never
    // substitute packet filter edits or silently change a global setting.
    const TOOL: &str = "/usr/libexec/ApplicationFirewall/socketfilterfw";
    let exe = executable()?;
    let path = validate_path(&exe)?;
    let mark =
        Path::new("/Library/Preferences").join(format!("org.awaconnect.firewall.{}", p.tag()));
    let state = capture(command(TOOL).arg("--getglobalstate"))?;
    let state = state.to_ascii_lowercase();
    let active = state.contains("state = 1") || state.contains("state=1");
    let off = state.contains("state = 0") || state.contains("state=0");
    let apps = capture(command(TOOL).arg("--listapps"))?;
    let listed = apps.lines().any(|l| {
        l.trim()
            .strip_suffix(path)
            .is_some_and(|s| s.is_empty() || s.trim_end().ends_with(':') || s.ends_with('\t'))
    });
    let owned = if mark.try_exists()? {
        use std::os::unix::fs::MetadataExt;
        let md = mark.symlink_metadata()?;
        ensure!(
            md.is_file()
                && md.uid() == 0
                && md.mode() & 0o022 == 0
                && md.len() <= 4096
                && std::fs::read_to_string(&mark)? == path,
            "firewall_conflict"
        );
        true
    } else {
        false
    };
    if op == "probe" {
        if (!active && !off) || (listed && !owned) {
            // A user- or administrator-owned entry must stay untouched.
            return Ok(format!(
                "unsupported||{}|{}|0",
                u8::from(!off),
                u8::from(owned)
            ));
        }
        let allowed = listed
            && capture(command(TOOL).args(["--getappblocked", path]))
                .is_ok_and(|result| result.to_ascii_lowercase().contains("allow"));
        return Ok(format!(
            "mac||{}|{}|{}",
            u8::from(active),
            u8::from(owned),
            u8::from(allowed)
        ));
    }
    ensure!(manager == "mac", "firewall_changed");
    if op == "remove" {
        ensure!(owned, "firewall_conflict");
        if listed {
            check(command(TOOL).args(["--remove", path]))?;
        }
        std::fs::remove_file(mark)?;
    } else {
        ensure!(active && (!listed || owned), "firewall_conflict");
        if !listed {
            check(command(TOOL).args(["--add", path]))?;
        }
        let result = check(command(TOOL).args(["--unblockapp", path]))
            .and_then(|()| platform::write_atomic(&mark, path, 0o644));
        if result.is_err() && !listed {
            let _ = command(TOOL).args(["--remove", path]).status();
        }
        result?;
    }
    Ok("ok".to_owned())
}
