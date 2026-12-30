//! A name selects saved edges, never a program or an arbitrary route.
//! The existing adapter independently authenticates every plan after elevation.
use super::*;
use crate::{
    adapter,
    mesh::{Kind, Plan},
    store,
};
use std::process::Child;

#[derive(Subcommand)]
pub(in crate::cli) enum Network {
    /// Saved shares and local network entries, including their short IDs.
    #[command(visible_alias = "list")]
    Ls {},
    /// Translate an authorized LAN host to its local IP. Does not contact the host.
    Lookup {
        name: String,
        address: std::net::Ipv4Addr,
    },
    /// Set a private access prefix on this receiver, without starting the adapter.
    Alias {
        name: String,
        /// auto, next, off, or an unused private subnet with the same prefix length.
        #[arg(default_value = "auto")]
        prefix: String,
    },
    /// Print the complete plan and its approval digest without altering routes.
    Plan {
        name: String,
        #[arg(long)]
        exit_uid: Option<u32>,
    },
    /// Run the reviewed worker in the background, waiting for adapter readiness.
    Up {
        name: String,
        /// Only for Linux IPv4 exit clients. Never the agent or root account.
        #[arg(long)]
        exit_uid: Option<u32>,
        /// Exact digest from network plan. Required for non-interactive use.
        #[arg(long)]
        approve: Option<String>,
    },
    /// Drop the named active edges without deleting their permissions.
    Down { name: String },
}

pub(super) fn entries(st: &Value) -> Vec<Value> {
    let mut entries = Vec::new();
    for (list, publish) in [("services", true), ("accesses", false)] {
        for row in rows(&st[list]) {
            let v = if publish { row } else { &row["share"] };
            if !v["network"].is_object() || row["withdrawn"] == true {
                continue;
            }
            entries.push(json!({"id":row["id"],"name":name(v),"network":v["network"],
                "alias":row["alias"],"publish":publish,"enabled":row["enabled"],"active":rows(&st["adapters"]).contains(&row["id"])}));
        }
    }
    entries
}

fn select(entries: &[Value], q: &str) -> Result<Vec<String>> {
    let matched = entries
        .iter()
        .filter(|e| {
            name(e).eq_ignore_ascii_case(q)
                || q.len() >= 8
                    && e["id"]
                        .as_str()
                        .is_some_and(|id| id.starts_with(&q.to_ascii_lowercase()))
        })
        .collect::<Vec<_>>();
    ensure!(!matched.is_empty(), "no_match");
    // publish-mesh creates one equally named edge per member. Imports or
    // unrelated point-to-point entries with the same name stay ambiguous.
    ensure!(
        matched.len() == 1
            || matched.iter().all(|v| v["publish"] == true
                && v["network"]["mesh"] == true
                && name(v) == name(matched[0])
                && name(v).eq_ignore_ascii_case(q)),
        "ambiguous_name"
    );
    matched
        .iter()
        .map(|v| field(v, "id").map(str::to_owned))
        .collect()
}

struct Launch {
    args: Vec<String>,
    plans: Vec<Plan>,
    approval: String,
    exit_uid: Option<u32>,
}
impl Launch {
    fn read(
        root: &Path,
        st: &Value,
        id: &str,
        view: &Value,
        exit_uid: Option<u32>,
    ) -> Result<Self> {
        ensure!(
            field(view, "configTag")? == field(st, "configTag")?,
            "config_changed"
        );
        let first: Plan =
            serde_json::from_value(view["plan"].clone()).context("invalid_network")?;
        ensure!(
            first.device == field(st, "id")? && first.id == id,
            "config_changed"
        );
        let mut plans = vec![first];
        let extra: Vec<Plan> =
            serde_json::from_value(view["links"].clone()).context("invalid_network")?;
        plans.extend(extra);
        Plan::check(&plans)?;
        let ipc: local::Ipc =
            store::read_json(&root.join(store::IPC)).context("agent_unavailable")?;
        ensure!(ipc.pid > 0, "agent_unavailable");
        #[cfg(unix)]
        let socket = root
            .canonicalize()?
            .join("net.sock")
            .into_os_string()
            .into_string()
            .map_err(|_| anyhow::anyhow!("unsafe_path"))?;
        #[cfg(windows)]
        let socket = {
            let s = view["args"][2].as_str().context("invalid_network")?;
            ensure!(model::is_hex(s, 32), "invalid_network");
            s.to_owned()
        };
        let mut args = adapter::worker_args(&socket, ipc.pid, &plans);
        ensure!(view["args"] == json!(args), "config_changed");
        let needs_uid = plans[0].network.kind == Kind::Exit && !plans[0].publish;
        ensure!(
            exit_uid.is_none() || cfg!(target_os = "linux") && needs_uid,
            "invalid_request"
        );
        if let Some(uid) = exit_uid {
            ensure!(uid > 0 && uid < u32::MAX, "exit_uid_required");
            args.extend(["--exit-uid".into(), uid.to_string()]);
        }
        let approval = model::digest(&serde_json::to_vec(&(&args, &view["configTag"]))?);
        Ok(Self {
            args,
            plans,
            approval,
            exit_uid,
        })
    }

    fn review(&self, st: &Value) {
        println!(
            "  Adapter / 网卡  {}  ·  MTU {}  ·  Links {}",
            self.plans[0].local(),
            Plan::mtu(&self.plans),
            self.plans.len()
        );
        for p in &self.plans {
            let label = rows(&st["devices"])
                .iter()
                .find(|v| v["id"] == p.peer)
                .map(name)
                .unwrap_or_default();
            let n = &p.network;
            let mut details = vec![n.kind.name().to_string()];
            if let Some(subnet) = n.subnet {
                details.push(format!("LAN {subnet}"));
                if let Some(alias) = p.alias {
                    details.push(format!("Use local alias / 访问网段 {alias}"));
                }
            }
            if let Some(peer6) = p.remote6() {
                details.push(peer6.to_string());
            }
            if let Some(m) = &n.members {
                details.push(
                    if m.direct() {
                        "成员互访 + 直连"
                    } else {
                        "成员互访"
                    }
                    .into(),
                );
            }
            println!(
                "  {}  {}  {} [{}]   {}   {}",
                short(&p.id),
                if p.publish { "共享" } else { "接入" },
                label,
                short(&p.peer),
                if p.host_route() {
                    p.remote().to_string()
                } else {
                    "—".into()
                },
                details.join(" · ")
            );
            match n.kind {
                Kind::Exit if p.publish => {
                    println!("  ! Forward public IPv4 / 通过本机转发对端的公网 IPv4")
                }
                Kind::Exit => println!(
                    "  ! Public IPv4 exit / 该用户的公网 IPv4 将经对端转发  UID {}",
                    self.exit_uid
                        .map(|v| v.to_string())
                        .unwrap_or_else(|| "—".into())
                ),
                Kind::Bridge => println!("  ! Isolated TAP / 将创建隔离的二层网桥"),
                _ => {}
            }
        }
    }
}

pub(super) async fn run(root: &Path, cmd: Network, json: bool) -> Result<Option<Value>> {
    let st = status(root).await?;
    let entries = entries(&st);
    let (query, uid, up, approval) = match cmd {
        Network::Ls {} => {
            return present(json!({"networks":entries}), json, |v| {
                if rows(&v["networks"]).is_empty() {
                    println!("No networks / 请先共享或添加虚拟网络");
                }
                for e in rows(&v["networks"]) {
                    println!(
                        "  {}  {}  {}  {}  {}",
                        short(field(e, "id")?),
                        name(e),
                        if e["publish"] == true {
                            "shared / 共享"
                        } else {
                            "local / 接入"
                        },
                        if e["active"] == true {
                            "up / 运行中"
                        } else if e["enabled"] == false {
                            "paused / 已停用"
                        } else {
                            "down / 未启动"
                        },
                        scope(e)
                    );
                }
                Ok(())
            });
        }
        Network::Lookup { name, address } => {
            let ids = select(&entries, &name)?;
            ensure!(ids.len() == 1, "ambiguous_name");
            let entry = entries
                .iter()
                .find(|e| e["id"] == ids[0])
                .context("no_match")?;
            ensure!(entry["publish"] == false, "invalid_alias");
            let lan: crate::mesh::Prefix =
                serde_json::from_value(entry["network"]["subnet"].clone())
                    .context("invalid_subnet")?;
            let prefix: Option<crate::mesh::Prefix> =
                serde_json::from_value(entry["alias"].clone()).context("invalid_alias")?;
            let local = lan
                .map_host(address, prefix.unwrap_or(lan))
                .context("invalid_subnet")?;
            let active = entry["active"] == true;
            let data = json!({"id":ids[0],"address":address,"local":local,"active":active});
            return present(data, json, |_| {
                println!("Use this IP / 本机访问 IP   {local}");
                if !active {
                    println!("Adapter down / 网卡尚未启动");
                }
                Ok(())
            });
        }
        Network::Alias { name, prefix } => {
            let ids = select(&entries, &name)?;
            ensure!(ids.len() == 1, "ambiguous_name");
            let data = call(
                root,
                &Action::NetworkAlias {
                    id: ids[0].clone(),
                    alias: prefix,
                    if_match: tag(&st)?,
                },
            )
            .await?;
            return present(data, json, |v| {
                let lan = field(v, "subnet")?;
                if let Some(alias) = v["alias"].as_str() {
                    println!(
                        "LAN {}  →  Use locally / 本机访问网段 {}",
                        safe(lan),
                        safe(alias)
                    );
                } else {
                    println!("Use original LAN / 使用原内网地址   {}", safe(lan));
                }
                println!(
                    "Review & start / 核对并启动   awaconnect network up {}",
                    short(&ids[0])
                );
                Ok(())
            });
        }
        Network::Down { name } => {
            let ids = select(&entries, &name)?;
            let mut closed = 0;
            for id in &ids {
                if rows(&st["adapters"]).iter().any(|v| v == id) {
                    call(root, &Action::NetworkDown { id: id.clone() }).await?;
                    closed += 1;
                }
            }
            return present(json!({"ids":ids,"closed":closed}), json, |_| {
                println!("Disconnected / 已断开 {closed} 条连接，保留配置");
                Ok(())
            });
        }
        Network::Plan { name, exit_uid } => (name, exit_uid, false, None),
        Network::Up {
            name,
            exit_uid,
            approve,
        } => (name, exit_uid, true, approve),
    };
    let ids = select(&entries, &query)?;
    let id = ids
        .iter()
        .find(|id| {
            entries
                .iter()
                .any(|v| v["id"] == **id && v["enabled"] == true)
        })
        .context("mapping_paused")?
        .clone();
    let action = Action::NetworkPlan { id: id.clone() };
    let mut view = call(root, &action).await?;
    if view["requiresWindowsUpdate"] == true {
        ensure!(!up, "windows_update_required");
        if !json {
            eprintln!("{}", hint("windows_update_required"));
        }
    }
    let launch = Launch::read(root, &st, &id, &view, uid)?;
    view["approval"] = json!(launch.approval);
    view["exitUid"] = json!(uid);
    if !json {
        launch.review(&st);
        for p in &launch.plans {
            if rows(&view["conflicts"]).contains(&json!(p.id)) {
                eprintln!(
                    "Route conflict / 网段重叠，请先换用虚拟网段   awaconnect network alias {} auto",
                    short(&p.id)
                );
            }
        }
    }
    if !up {
        return present(view, json, |v| {
            println!("  Approval / 核准摘要  {}", field(v, "approval")?);
            Ok(())
        });
    }
    ensure!(rows(&view["conflicts"]).is_empty(), "subnet_overlap");
    if view["active"] == true
        && launch
            .plans
            .iter()
            .all(|p| rows(&view["running"]).contains(&json!(p.id)))
    {
        return present(json!({"active":true,"reused":true,"id":id}), json, |_| {
            println!("Already up / 网卡已启动");
            Ok(())
        });
    }
    ensure!(rows(&view["running"]).is_empty(), "adapter_busy");
    if cfg!(feature = "router") && Path::new("/usr/sbin/awa-network").is_file() {
        if !json {
            eprintln!("OpenWrt · Review as root / 在路由器管理终端执行   awa-network show {id}");
        }
        bail!("permission_denied");
    }
    ensure!(
        view["requiresExitUid"] != true || uid.is_some(),
        "exit_uid_required"
    );
    if let Some(token) = approval {
        ensure!(token == launch.approval, "config_changed");
    } else {
        ensure!(!json, "confirmation_required");
        confirm("Activate all reviewed routes? / 确认启动以上网卡和路由？")?;
    }
    let fresh = call(root, &action).await?;
    ensure!(
        fresh["args"] == view["args"]
            && fresh["configTag"] == view["configTag"]
            && rows(&fresh["running"]).is_empty(),
        "config_changed"
    );
    let mut child = launch_worker(&launch.args)?;
    // Do not retry an elevation prompt. A launcher returning 0 isn't enough:
    // wait for the real authenticated IPC links to acknowledge readiness.
    for _ in 0..200 {
        sleep(Duration::from_millis(180)).await;
        if let Some(c) = &mut child
            && let Some(exit) = c.try_wait()?
        {
            ensure!(exit.success(), "adapter_denied");
            child = None;
        }
        let now = status(root).await?;
        ensure!(now["id"] == st["id"], "config_changed");
        if launch
            .plans
            .iter()
            .all(|p| rows(&now["adapters"]).iter().any(|v| v == p.id.as_str()))
        {
            if let Some(mut c) = child {
                std::thread::spawn(move || {
                    let _ = c.wait();
                });
            }
            return present(
                json!({"active":true,"id":id,"local":view["local"],"local6":view["local6"],"links":launch.plans.len()}),
                json,
                |_| {
                    println!("Adapter ready / 网卡已启动  {}", launch.plans[0].local());
                    Ok(())
                },
            );
        }
    }
    bail!("adapter_unavailable")
}

#[cfg(unix)]
fn launch_worker(args: &[String]) -> Result<Option<Child>> {
    use std::{
        os::unix::process::CommandExt,
        process::{Command, Stdio},
    };
    let exe = std::env::current_exe()?;
    // SAFETY: geteuid has no preconditions.
    let root = unsafe { libc::geteuid() } == 0;
    let mut cmd = if root {
        Command::new(&exe)
    } else if Path::new("/usr/bin/sudo").is_file() {
        // The administrator sees the exact adapter arguments. Never pass a
        // shell, executable path from IPC, or the entire client profile.
        let mut c = Command::new("/usr/bin/sudo");
        if !std::io::stdin().is_terminal() {
            c.arg("-n");
        }
        c.args(["-b", "--"]).arg(exe);
        c
    } else if Path::new("/usr/bin/pkexec").is_file() && interactive() {
        let mut c = Command::new("/usr/bin/pkexec");
        c.arg(exe);
        c
    } else {
        bail!("permission_denied")
    };
    // Neither the long-lived worker nor sudo -b should keep a calling
    // script's output pipes open once the CLI has returned.
    cmd.args(args).stdout(Stdio::null());
    if !std::io::stderr().is_terminal() {
        cmd.stderr(Stdio::null());
    }
    if root {
        cmd.stdin(Stdio::null()).stderr(Stdio::null());
        // SAFETY: setsid is async-signal-safe, no allocation on success.
        unsafe {
            cmd.pre_exec(|| {
                if libc::setsid() == -1 {
                    Err(std::io::Error::last_os_error())
                } else {
                    Ok(())
                }
            });
        }
    }
    Ok(Some(cmd.spawn().context("permission_denied")?))
}

#[cfg(windows)]
fn launch_worker(args: &[String]) -> Result<Option<Child>> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::{
        Foundation::CloseHandle,
        UI::Shell::{SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, ShellExecuteExW},
    };
    // On Windows all arguments are strictly single ASCII words, including
    // the random 32-hex pipe name. Reject anything needing quoting.
    ensure!(
        args.iter().all(|arg| !arg.is_empty()
            && arg
                .bytes()
                .all(|b| b.is_ascii_graphic() && !matches!(b, b'"' | b'\\'))),
        "invalid_network"
    );
    let path = std::env::current_exe()?
        .as_os_str()
        .encode_wide()
        .chain([0])
        .collect::<Vec<_>>();
    let verb = "runas".encode_utf16().chain([0]).collect::<Vec<_>>();
    let params = args.join(" ").encode_utf16().chain([0]).collect::<Vec<_>>();
    let mut start = SHELLEXECUTEINFOW {
        cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_NOCLOSEPROCESS,
        lpFile: path.as_ptr(),
        lpParameters: params.as_ptr(),
        lpVerb: verb.as_ptr(),
        nShow: 0,
        ..Default::default()
    };
    // SAFETY: the input buffers remain alive during the synchronous UAC
    // prompt. The returned process handle is owned by this caller.
    unsafe {
        ensure!(
            ShellExecuteExW(&mut start) != 0 && !start.hProcess.is_null(),
            "permission_denied"
        );
        CloseHandle(start.hProcess);
    }
    Ok(None)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn refuses_ambiguous_names_but_accepts_a_published_mesh() {
        let a = json!({"name":"Home","id":"0123456789a","network":{"mesh":true},"publish":true});
        let mut b = a.clone();
        b["id"] = json!("abcdef12345");
        assert_eq!(select(&[a.clone(), b.clone()], "Home").unwrap().len(), 2);
        b["publish"] = json!(false);
        assert!(select(&[a.clone(), b.clone()], "Home").is_err());
        assert_eq!(select(&[a, b], "abcdef12").unwrap().len(), 1);
    }
}
