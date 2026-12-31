//! Human shortcuts use exactly the same authenticated local IPC and
//! optimistic config tags as the desktop. Legacy commands stay JSON-first.
mod live;
#[cfg(target_os = "linux")]
pub(super) mod luci;
mod menu;
#[cfg(not(target_os = "android"))]
pub(super) mod network;
mod open;
mod pairing;
mod upgrade;
use super::{Action, Mode, PathBuf, SocketAddr, local, qr};
use crate::{
    catalog::Preset,
    model::{self, Protocol},
};
use anyhow::{Context, Result, bail, ensure};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD as B64};
use clap::{Subcommand, ValueEnum};
use serde_json::{Value, json};
use std::{
    io::{IsTerminal, Read},
    net::{IpAddr, Ipv4Addr},
    path::Path,
    time::Duration,
};
use tokio::time::{sleep, timeout};

pub(super) const GUIDE: &str = "AwaConnect   /   快速开始

  awaconnect                               Menu              交互菜单
  awaconnect watch                         Live dashboard    实时监测
  awaconnect network up Home               Review adapter    核对并启动网卡
  awaconnect network lookup Home <IP>      Local IP          查询虚拟 IP
  awaconnect network alias Home next       Change prefix     换一个本机访问网段
  awaconnect update                        Check release     检查更新
  awaconnect start --name Desk             Start the agent   启动后台
  awaconnect ls                            Show my devices   设备与入口
  awaconnect pair                          Show pairing QR   显示配对二维码
  awaconnect accept <code>                 Compare first     核对两端的配对码
  awaconnect auth login.png                Center login      个人账号登录
  awaconnect approve Phone                 Verify new device 核对新设备
  awaconnect share moonlight --to Phone    Share an app      共享应用
  awaconnect ls Desk                       List offers       查看对方共享
  awaconnect use Desk Moonlight            Open locally      打开本机入口
  awaconnect close Moonlight               Close locally     删除本机入口
  awaconnect unshare Moonlight             Stop sharing      取消共享
  awaconnect stop                          Stop agent        停止后台

  awaconnect <command> --help    Command options / 命令选项
  awaconnect --help              All commands / 全部高级选项
  awaconnect ls --json           Script output / JSON 输出";

#[derive(Subcommand)]
pub(super) enum Shortcut {
    /// Start or reuse the local background service. No desktop is required.
    #[cfg(not(target_os = "android"))]
    #[command(visible_alias = "up")]
    Start {
        /// Only used for first initialization.
        #[arg(long)]
        name: Option<String>,
    },
    /// Interactive terminal menu. Never reads redirected input.
    Menu {},
    /// Monitor rates, peers, session health, pairing and share changes. JSON prints one snapshot per line.
    Watch {
        /// Optional exact device name or unique ID prefix.
        device: Option<String>,
        /// Seconds between samples. Rates are based on actual elapsed time.
        #[arg(long, default_value_t=1, value_parser=clap::value_parser!(u64).range(1..=60))]
        interval: u64,
        /// Stop after this many snapshots (including the baseline).
        #[arg(long, value_parser=clap::value_parser!(u64).range(1..))]
        count: Option<u64>,
    },
    /// Check the stable release and show changes. Downloads require confirmation or an explicit --out.
    Update {
        /// Only check the version. No download prompt.
        #[arg(long, conflicts_with = "out")]
        check: bool,
        /// Save a verified download to a new file. Never installs it.
        #[arg(long)]
        out: Option<PathBuf>,
        /// Package target. By default choose this platform's CLI, or the router build.
        #[arg(long)]
        target: Option<String>,
    },
    #[cfg(not(target_os = "android"))]
    /// Manage virtual networks by name. Review the exact plan before raising privileges.
    Network {
        #[command(subcommand)]
        command: network::Network,
    },
    /// Show devices, local entries, pending approvals and connection state.
    #[command(visible_alias = "devices")]
    Ls {
        /// A unique name or at least 8 characters of a device ID. Fetch its shared services.
        device: Option<String>,
    },
    /// Create a ten-minute QR invitation. Scan with another device then compare the code.
    Pair {
        /// Lifetime of the resulting pairing, in days (1, 7 or 30). The invitation lasts 10 minutes.
        #[arg(long,default_value_t=7,value_parser=days)]
        days: u8,
        /// Write a private PNG instead of printing terminal blocks.
        #[arg(long)]
        png: Option<PathBuf>,
        /// Also keep the original signed .awapair for manual exchange.
        #[arg(long)]
        out: Option<PathBuf>,
        /// Replace a still valid invitation.
        #[arg(long)]
        replace: bool,
        /// Export a signed address update for this existing peer.
        #[arg(long)]
        peer: Option<String>,
        /// Optional fixed UDP endpoints, e.g. 203.0.113.5:51820.
        #[arg(long, value_delimiter = ',')]
        fixed: Vec<SocketAddr>,
        /// Print and return immediately. Default when exporting, piping or using --json.
        #[arg(long)]
        no_wait: bool,
    },
    /// Resume an interactive pairing, including a pending incoming request.
    PairWait {},
    /// Accept a verified offer and return a reply. Without a file, finish a timed-out automatic request.
    Reply {
        file: Option<PathBuf>,
        /// Full offer fingerprint, or the pending reply fingerprint after a timeout.
        #[arg(long)]
        fingerprint: Option<String>,
        /// Save the signed reply before showing its QR.
        #[arg(long)]
        out: Option<PathBuf>,
        #[arg(long)]
        png: Option<PathBuf>,
    },
    /// Check a PNG, JPEG or text file (or - for stdin). No mutation unless explicitly requested.
    Scan {
        file: PathBuf,
        /// After verifying the invitation fingerprint, send an automatic pairing request.
        #[arg(long, group = "scan_operation")]
        send: bool,
        /// Submit without waiting in the terminal.
        #[arg(long, requires = "send")]
        no_wait: bool,
        /// Full fingerprint from the other device, not a prefix.
        #[arg(long, requires = "send")]
        fingerprint: Option<String>,
        /// Explicitly accept a verified share, trust, account approval or transfer QR.
        #[arg(long, group = "scan_operation")]
        apply: bool,
        /// Save the decoded text privately without applying it.
        #[arg(long, group = "scan_operation")]
        out: Option<PathBuf>,
    },
    /// Confirm an incoming automatic pairing only after comparing the code on both devices.
    Accept {
        /// Matching 8 hex characters, or the complete reply fingerprint.
        code: String,
    },
    /// Reject an incoming pairing or end a pending invitation or request.
    CancelPair {},
    /// Approve a personal account request after reading its 8-digit code on stdin.
    Approve { device: String },
    /// Deny a pending personal account request on a managing device.
    Deny { device: String },
    /// Withdraw an outgoing share and all its ports by exact name or unique ID prefix.
    Unshare { service: String },
    /// Remove a local entry and all its ports. Leaves the remote share intact.
    Close { service: String },
    /// Share one app with named, already trusted devices. No implicit "all".
    Share {
        /// moonlight, ssh, rdp, http, https, vnc, smb, minecraft or tcp://127.0.0.1:8080
        app: String,
        /// Comma-separated trusted device names or unique ID prefixes.
        #[arg(long, required = true, value_delimiter = ',')]
        to: Vec<String>,
        #[arg(long)]
        name: Option<String>,
        /// IP on the sharing device or its LAN. Defaults to loopback for presets.
        #[arg(long)]
        host: Option<IpAddr>,
        /// For a custom TCP/UDP target, try the same local port on the receiver, then an available port.
        #[arg(long)]
        same_port: bool,
        /// Absolute expiration (Unix seconds). Zero means no scheduled expiration.
        #[arg(long, default_value_t = 0)]
        expires: u64,
        /// Stop sharing after a duration such as 30m, 2h or 7d.
        #[arg(long="for",value_parser=duration_seconds,conflicts_with="expires",value_name="DURATION")]
        duration: Option<u64>,
        /// Opt in to center-offline access (1, 7 or 30 days). Omit for independent pairing.
        #[arg(long="offline-days",visible_alias="days",value_parser=days)]
        days: Option<u8>,
    },
    /// Fetch a trusted device's directory and connect one app locally.
    #[command(visible_alias = "open")]
    Use {
        device: String,
        /// Exact name or mapping ID. May be omitted for a single offer.
        service: Option<String>,
        /// Optional loopback port for a single service or RDP. Multi-port presets retain their ports.
        #[arg(long)]
        port: Option<u16>,
        /// Routed LANs only. "auto" always picks an alias. Or specify a matching private CIDR.
        #[arg(long)]
        alias: Option<String>,
        /// Preserve the existing entry's rule by default. New entries use auto.
        #[arg(long, value_enum)]
        mode: Option<Mode>,
        /// Explicitly enable a manually paused entry.
        #[arg(long)]
        resume: bool,
        /// Create the Moonlight listener without contacting Sunshine.
        #[arg(long)]
        no_check: bool,
    },
    /// Display a terminal QR or write a PNG for a typed item.
    Qr {
        #[arg(value_enum)]
        kind: Kind,
        /// Service name or ID for share. File for invite or pair.
        item: Option<String>,
        #[arg(long)]
        png: Option<PathBuf>,
    },
    /// Personal login with a hidden password. Use a trusted center URL or login QR file.
    Auth {
        center: String,
        account: Option<String>,
        #[arg(long)]
        name: Option<String>,
        /// Verify a pinned instance (required for unattended use unless supplied by the login card).
        #[arg(long)]
        fingerprint: Option<String>,
        #[arg(long)]
        password_stdin: bool,
    },
    /// Forward one bounded local action as JSON on stdin. Does not require the Web console.
    Request {},
}

#[derive(Clone, Copy, ValueEnum)]
pub(super) enum Kind {
    Pair,
    Share,
    Me,
    Login,
    Approval,
    Helper,
    Invite,
}

fn days(s: &str) -> std::result::Result<u8, String> {
    match s {
        "1" => Ok(1),
        "7" => Ok(7),
        "30" => Ok(30),
        _ => Err("choose 1, 7 or 30".to_owned()),
    }
}

fn duration_seconds(input: &str) -> std::result::Result<u64, String> {
    let error = || "use a positive duration such as 30m, 2h or 7d".to_owned();
    let (number, unit) = input
        .split_at_checked(input.len().saturating_sub(1))
        .ok_or_else(error)?;
    let multiplier = match unit {
        "m" => 60,
        "h" => 3600,
        "d" => 86400,
        _ => return Err(error()),
    };
    number
        .parse::<u32>()
        .ok()
        .filter(|n| *n > 0)
        .map(|n| u64::from(n) * multiplier)
        .ok_or_else(error)
}

pub(super) fn interactive() -> bool {
    std::io::stdin().is_terminal()
        && std::io::stdout().is_terminal()
        && std::env::var_os("TERM").is_none_or(|term| term != "dumb")
}

// A redraw clears one physical row per line. Chinese Windows 7 conhost
// can use two cells for a box-drawing character, unlike a VT terminal.
#[derive(Clone, Copy)]
struct TerminalRows {
    columns: usize,
    color: bool,
    legacy: bool,
}

impl TerminalRows {
    fn new(columns: usize, color: bool) -> Self {
        Self {
            columns,
            color,
            legacy: cfg!(windows) && !color,
        }
    }

    fn rule(self, width: usize) -> String {
        format!("  {}", if self.legacy { "-" } else { "─" }.repeat(width))
    }

    fn line(self, mut text: String, code: &str) -> String {
        if self.legacy {
            let mut used = 0;
            for (i, ch) in text.char_indices() {
                used += if ch.is_ascii() { 1 } else { 2 * ch.len_utf16() };
                if used > self.columns {
                    text.truncate(i);
                    break;
                }
            }
            return text;
        }
        let line = console::truncate_str(&text, self.columns, "…");
        if self.color {
            format!("\x1b[{code}m{line}\x1b[0m")
        } else {
            line.into_owned()
        }
    }
}

fn confirm(message: &str) -> Result<()> {
    ensure!(interactive(), "confirmation_required");
    eprint!("{message} [y/N] ");
    let mut s = String::new();
    std::io::stdin().read_line(&mut s)?;
    ensure!(matches!(s.trim(), "y" | "Y" | "yes" | "YES"), "cancelled");
    Ok(())
}
fn field<'a>(data: &'a Value, name: &str) -> Result<&'a str> {
    data[name]
        .as_str()
        .filter(|v| !v.is_empty())
        .context("invalid_response")
}
fn rows(data: &Value) -> &[Value] {
    data.as_array().map_or(&[], Vec::as_slice)
}
fn safe(s: &str) -> String {
    s.chars()
        .filter(|c| !c.is_control() && !matches!(c,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'))
        .take(256)
        .collect()
}
fn short(input: &str) -> &str {
    input.get(..12).unwrap_or(input)
}
fn name(v: &Value) -> String {
    safe(v["name"].as_str().unwrap_or("?"))
}
fn choose<'a>(items: &'a Value, key: &str, query: Option<&str>) -> Result<&'a Value> {
    choose_route(items, key, query, false)
}
fn choose_route<'a>(
    items: &'a Value,
    key: &str,
    query: Option<&str>,
    local: bool,
) -> Result<&'a Value> {
    let mut matching = rows(items).iter().filter(|item| {
        let detail = if local { &item["share"] } else { *item };
        if detail["bundle"]["slot"].as_u64().unwrap_or(0) != 0 {
            return false;
        }
        let Some(q) = query else { return true };
        let id = item[key].as_str().unwrap_or("");
        detail["name"]
            .as_str()
            .is_some_and(|v| v.eq_ignore_ascii_case(q))
            || (q.len() >= 8 && id.starts_with(&q.to_ascii_lowercase()))
    });
    let first = matching.next().context("no_match")?;
    ensure!(matching.next().is_none(), "ambiguous_name");
    Ok(first)
}
fn peer(st: &Value, query: &str) -> Result<String> {
    let selected = choose(&st["devices"], "id", Some(query))?;
    ensure!(selected["trusted"] == true, "not_trusted");
    Ok(field(selected, "id")?.to_owned())
}
fn ok(data: Value) -> Value {
    json!({"ok":true,"data":data})
}
pub(super) async fn request(root: &Path, action: &Action) -> Result<Value> {
    let seconds = match action {
        Action::Discover { retry: true, .. } | Action::CheckMoonlight { .. } => 31,
        _ => 16,
    };
    timeout(Duration::from_secs(seconds), local::request(root, action))
        .await
        .context("agent_unavailable")?
}
pub(super) async fn call(root: &Path, action: &Action) -> Result<Value> {
    let mut result = request(root, action).await?;
    if result["ok"] != true {
        bail!("{}", result["error"].as_str().unwrap_or("invalid_response"))
    }
    Ok(result["data"].take())
}
pub(super) async fn status(root: &Path) -> Result<Value> {
    if !root.exists() {
        bail!("agent_unavailable")
    }
    call(root, &Action::Status {}).await
}
fn tag(st: &Value) -> Result<Option<String>> {
    Ok(Some(field(st, "configTag")?.to_owned()))
}

#[cfg(not(target_os = "android"))]
pub(super) async fn start(root: &Path, name: Option<String>) -> Result<Value> {
    if let Ok(data) = status(root).await {
        return Ok(data);
    }
    #[cfg(not(feature = "router"))]
    if super::host::registered(root).unwrap_or(false) {
        anyhow::bail!("service_stopped");
    }
    let name = name.unwrap_or_else(|| std::env::consts::OS.to_string());
    ensure!(model::name_ok(&name), "invalid_name");
    use std::process::{Command, Stdio};
    let mut command = Command::new(std::env::current_exe()?);
    command
        .arg("--data")
        .arg(root)
        .args(["run", "--init-name", &name])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        // No inherited controlling terminal. Only an async-signal-safe
        // session creation call is made in the child before exec.
        unsafe {
            command.pre_exec(|| {
                if libc::setsid() == -1 {
                    return Err(std::io::Error::last_os_error());
                }
                Ok(())
            });
        }
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        // NUL redirects stdio, but a captured parent pipe can still be an
        // inheritable handle. Let PowerShell see EOF as soon as start exits.
        command.creation_flags(0x08000000).inherit_handles(false);
    }
    let mut child = command.spawn().context("agent_unavailable")?;
    for _ in 0..120 {
        if let Ok(data) = status(root).await {
            return Ok(data);
        }
        if child.try_wait()?.is_some() {
            break;
        }
        sleep(Duration::from_millis(75)).await;
    }
    bail!("start_failed")
}

#[derive(Default)]
struct PeerSummary<'a> {
    label: &'static str,
    path: &'a str,
    carrier: &'a str,
    streams: usize,
}

fn transport(path: &str, carrier: &str) -> &'static str {
    match (path, carrier) {
        ("direct", "quic") => "QUIC 直连 / P2P",
        ("direct", "tcp") => "TCP 直连 / P2P",
        ("direct", _) => "直连 / P2P",
        ("relay", "quic") => "QUIC 中继 / Relay",
        ("relay", "h2") => "HTTP/2 中继 / Relay",
        ("relay", "wss") => "WSS 中继 / Relay",
        ("relay", "tcp") => "TLS 中继 / Relay",
        ("relay", "helper") => "独立中继 / Helper",
        ("relay", _) => "中继 / Relay",
        ("mixed", _) => "直连和中继 / P2P + Relay",
        _ => "",
    }
}

// Keep this in sync with DescribePeer in the desktop. A pool entry can
// outlive a transport change, and the last contact may be on another path.
fn peer_summary<'a>(data: &'a Value, peer: &'a Value) -> PeerSummary<'a> {
    let idle = |label| PeerSummary {
        label,
        ..Default::default()
    };
    if data["phase"] == "pair_expired"
        || peer["pairUntil"]
            .as_u64()
            .is_some_and(|until| until <= model::now())
    {
        return idle("expired / 配对已过期");
    }
    if peer["trusted"] != true {
        return idle("verify / 待核验");
    }
    let contact = &peer["contact"];
    let use_pool = !matches!(
        data["personal"]["transport"].as_str(),
        Some("tcp" | "relay")
    );
    let mut opening = false;
    let mut interrupted = use_pool && contact["interrupted"] == true;
    let mut active = idle("connected / 已连接");
    for s in rows(&data["sessions"])
        .iter()
        .filter(|s| s["peer"] == peer["id"] && s["protocol"] != "catalog")
    {
        if s["interrupted"] == true {
            interrupted = true;
            continue;
        }
        match s["path"].as_str() {
            Some("opening") => opening = true,
            Some(path @ ("direct" | "relay")) => {
                let carrier = s["carrier"].as_str().unwrap_or("");
                if active.streams == 0 {
                    active.path = path;
                    active.carrier = carrier;
                } else {
                    if active.path != path {
                        active.path = "mixed";
                    }
                    if active.carrier != carrier {
                        active.carrier = "mixed";
                    }
                }
                active.streams += 1;
            }
            _ => {}
        }
    }
    if active.streams > 0 {
        return active;
    }
    if use_pool && contact["quicOpen"] == true && contact["at"].as_u64().unwrap_or(0) > 0 {
        return PeerSummary {
            path: "direct",
            carrier: "quic",
            ..active
        };
    }
    if !opening
        && !interrupted
        && data["phase"] == "online"
        && data["relay"] == true
        && peer["online"] == true
        && contact["path"] == "relay"
        && contact["at"].as_u64().unwrap_or(0) > 0
        && contact["relayVerified"] == true
        && contact["failure"].is_null()
        && !matches!(data["personal"]["transport"].as_str(), Some("tcp" | "quic"))
        && (matches!(data["personal"]["carrier"].as_str(), None | Some("auto"))
            || data["personal"]["carrier"] == contact["carrier"])
    {
        return PeerSummary {
            label: "verified / 中继已连通",
            path: "relay",
            carrier: contact["carrier"].as_str().unwrap_or(""),
            streams: 0,
        };
    }
    let state = if opening {
        "connecting / 正在连接"
    } else if interrupted || (use_pool && contact["failure"] == "connection_lost") {
        "interrupted / 连接中断"
    } else if contact["failure"].is_string() && contact["failure"] != "connection_lost" {
        "failed / 连接失败"
    } else if peer["online"] == true {
        "online / 在线"
    } else if contact["at"].as_u64().unwrap_or(0) > 0 {
        "disconnected / 未连接"
    } else if data["networkKind"] == "independent" {
        "paired / 已配对 · 待连接"
    } else if peer["offline"] == true {
        "direct available / 可尝试直连"
    } else {
        "offline / 离线"
    };
    idle(state)
}

fn summary(data: &Value) -> Result<()> {
    println!(
        "{}  ·  {}  ·  {}  ·  v{}",
        name(data),
        short(field(data, "id")?),
        field(data, "phase")?,
        field(data, "version")?
    );
    let exchange = &data["pairExchange"];
    if let Some(phase) = exchange["phase"].as_str() {
        println!("Pair / 配对   {}  {}", safe(phase), name(exchange));
        if let Some(hash) = exchange["fingerprint"]
            .as_str()
            .filter(|h| model::is_hex(h, 64))
        {
            println!(
                "Compare on both devices / 两端核对   {}  {}",
                hash[..4].to_uppercase(),
                hash[4..8].to_uppercase()
            );
            if phase == "incoming" {
                println!("  awaconnect accept <matching-code>   ·   awaconnect cancel-pair");
            }
        }
    }
    if let Some(code) = data["account"]["code"].as_str() {
        println!(
            "Approval / 审批   {}   ·   awaconnect qr approval",
            safe(code)
        );
    }
    for request in rows(&data["account"]["requests"]) {
        println!(
            "Pending / 待审批   {}   {}   ·   awaconnect approve {}",
            name(request),
            field(request, "id")?,
            short(field(request, "id")?)
        );
    }
    if rows(&data["devices"]).is_empty() {
        println!("  awaconnect pair   ·   awaconnect auth <center> <account>");
    }
    if data["personal"]["pair"] == true && data["multiPair"] == true {
        println!("  awaconnect pair   ·   Add another device / 添加设备");
    }
    let v4 = &data["nat"]["ipv4"];
    if let Some(status) = v4["state"].as_str().filter(|s| *s != "off") {
        let label = match status {
            "ready" => "已获得公网候选地址",
            "unpaired" => "配对后探测",
            "transport" => "当前协议已暂停探测",
            "dns" => "无法解析公网探测服务",
            "unreachable" => "探测服务未响应",
            "private" => "仅探测到内网地址",
            "unavailable" => "未监听 IPv4",
            _ => "正在探测",
        };
        println!("IPv4  ·  {} / {label}", safe(status));
    }
    if let Some(helper) = data["personal"]["helper"].as_object() {
        println!(
            "Helper / 辅助节点  ·  {}",
            if helper.get("connected") == Some(&Value::Bool(true)) {
                if helper.get("coordinated") == Some(&Value::Bool(true)) {
                    "coordinated / 按需协调"
                } else {
                    "periodic / 定期交换"
                }
            } else {
                "disconnected / 未连接"
            }
        );
    }
    for d in rows(&data["devices"]) {
        let link = peer_summary(data, d);
        println!(
            "  {}   {:<16}  {}   {}",
            short(field(d, "id")?),
            name(d),
            link.label,
            transport(link.path, link.carrier)
        );
        if let Some(kind) = v4["peers"][field(d, "id")?].as_str() {
            let label = match kind {
                "helper" => "辅助节点已提供地址",
                "verified" => "曾验证可达",
                "candidate" => "候选地址待验证",
                "checking" => "正在验证",
                _ => "无公网候选地址",
            };
            println!("    IPv4  ·  {} / {label}", safe(kind));
        }
    }
    for s in rows(&data["services"]) {
        if s["bundle"]["slot"].as_u64().unwrap_or(0) > 0 {
            continue;
        }
        println!(
            "Share / 共享   {}   {}   {}   {}",
            short(field(s, "id")?),
            name(s),
            scope(s),
            if s["enabled"] != true {
                "paused"
            } else if rows(&s["allow"]).is_empty() {
                "private"
            } else {
                "enabled"
            }
        );
    }
    for a in rows(&data["accesses"]) {
        if a["withdrawn"] == true {
            continue;
        }
        println!(
            "Local / 入口   {}   {}  {}   {}",
            short(field(a, "id")?),
            name(&a["share"]),
            scope(a),
            a["bound"].as_str().unwrap_or(if a["enabled"] != true {
                "paused"
            } else if a["share"]["network"].is_object() {
                "network-plan"
            } else {
                "not bound"
            })
        );
    }
    println!(
        "↓ {} B   ↑ {} B",
        data["totals"]["received"], data["totals"]["sent"]
    );
    Ok(())
}

fn present(
    data: Value,
    json: bool,
    display: impl FnOnce(&Value) -> Result<()>,
) -> Result<Option<Value>> {
    if json {
        return Ok(Some(ok(data)));
    }
    display(&data)?;
    Ok(None)
}
fn emit(
    mut data: Value,
    raw: &str,
    png: Option<&Path>,
    json: bool,
    prompt: bool,
) -> Result<Option<Value>> {
    let text = qr::pack(raw)?;
    let saved = if let Some(file) = png {
        qr::emit(&text, Some(file))?;
        true
    } else if !json && prompt && interactive() {
        qr::interactive(&text)?
    } else {
        if !json {
            qr::emit(&text, None)?;
        }
        false
    };
    if json && png.is_none() {
        data["qr"] = json!(text);
    }
    data["png"] = json!(saved);
    present(data, json, |v| {
        if saved {
            println!("PNG saved / 二维码已保存");
        }
        if let Some(hash) = v["fingerprint"].as_str() {
            if interactive() && console::Term::stdout().size().1 < 86 {
                println!("Fingerprint / 指纹\n{hash}");
            } else {
                println!("Fingerprint / 指纹   {hash}");
            }
        }
        if v["kind"] == "offer" && v["ticket"].is_null() {
            println!("Return a reply QR or file / 请对方回传应答二维码或文件");
        } else if v["kind"] == "offer" && !prompt {
            println!("After a direct request / 收到请求后执行   awaconnect pair-wait");
        } else if v["kind"] == "reply" {
            println!("Return this reply / 请将应答交给邀请设备导入");
        }
        Ok(())
    })
}

fn catalog_paths(catalog: &Value, link: Option<&PeerSummary<'_>>) -> String {
    let path = catalog["path"].as_str().unwrap_or_default();
    let carrier = catalog["carrier"].as_str().unwrap_or_default();
    let mut text = String::new();
    let business = link.filter(|s| s.streams > 0);
    if let Some(s) = business {
        text.push_str(&format!(
            "  业务连接 / Active streams ({})  ·  {}\n",
            s.streams,
            transport(s.path, s.carrier)
        ));
    }
    let route = transport(path, carrier);
    text.push_str(&format!(
        "  本次读取共享列表 / Catalog  ·  {}",
        if route.is_empty() {
            "已读取 / Read"
        } else {
            route
        }
    ));
    if business.is_some_and(|s| !route.is_empty() && (s.path != path || s.carrier != carrier)) {
        text.push_str("\n  现有连接保持原路径 / Existing streams keep their current path.");
    }
    text
}

async fn list(root: &Path, status: &Value, id: &str, mode: Mode, json: bool) -> Result<Value> {
    let retry = mode == Mode::Auto
        && (status["nat"]["profile"]["canRetry"] == true
            || (status["phase"] == "online"
                && status["mode"] == "auto"
                && status["personal"]["traversalRetries"].is_u64())
            || (status["personal"]["helper"]["connected"] == true
                && status["personal"]["helper"]["checks"] == true))
        && status["personal"]["transport"] == "auto";
    let managed = retry && status["personal"]["traversalRetries"].is_u64();
    let action = Action::Discover {
        id: id.to_owned(),
        mode,
        retry,
    };
    let mut round = 0;
    let started = std::time::Instant::now();
    let live = !json && interactive() && std::io::stderr().is_terminal();
    let catalog = timeout(Duration::from_secs(30), async {
        loop {
            round += 1;
            if !json {
                eprintln!("Connecting / 正在尝试连接  {round} · 剩余 {} s",30u64.saturating_sub(started.elapsed().as_secs()));
            }
            let fetching=call(root,&action);
            tokio::pin!(fetching);
            let response=loop {
                tokio::select!{
                    result=&mut fetching=>break result,
                    _=sleep(Duration::from_secs(1)),if live=>{
                        let pending=30u64.saturating_sub(started.elapsed().as_secs());
                        let term=console::Term::stderr();
                        let _=term.clear_last_lines(1);
                        let label=if retry{"IPv4 coordination / 正在协调打洞"}else{"Connecting / 正在建立连接"};
                        eprintln!("{label}  ·  {round}  ·  剩余 {pending} s");
                    }
                }
            };
            match response {
                Err(e)
                    if !managed
                        && matches!(
                            crate::engine::reason(&e),
                            "peer_unreachable"
                                | "direct_unreachable"
                                | "discovery_failed"
                                | "path_timeout"
                                | "tcp_unavailable"
                                | "offline"
                                | "not_ready"
                                | "relay_unreachable"
                        ) =>
                {
                    if round >= 3 && crate::engine::reason(&e) == "tcp_unavailable" {
                        return Err(e);
                    }
                    sleep(Duration::from_millis((350 * round).min(1300))).await;
                }
                result => return result,
            }
        }
    })
    .await
    .context("path_timeout")??;
    if !json {
        // A lookup can spend several seconds trying direct paths. Only the
        // post-lookup snapshot can tell us which streams are still running.
        let current = self::status(root).await.ok();
        let link = current
            .as_ref()
            .filter(|st| st["id"] == status["id"])
            .and_then(|st| {
                rows(&st["devices"])
                    .iter()
                    .find(|p| p["id"] == id)
                    .map(|p| peer_summary(st, p))
            });
        println!("{}", catalog_paths(&catalog, link.as_ref()));
    }
    Ok(catalog)
}

fn scope(row: &Value) -> String {
    let offer = row.get("share").filter(|s| s.is_object()).unwrap_or(row);
    if !offer["network"].is_object() {
        let protocol = safe(
            offer["preset"]
                .as_str()
                .or_else(|| offer["protocol"].as_str())
                .unwrap_or(""),
        );
        return match offer["preferredPort"].as_u64() {
            Some(port) => format!("{protocol} · preferred / 优先端口 {port}"),
            None if offer["samePort"] == true => {
                format!("{protocol} · prefer same port / 两端端口一致")
            }
            None => protocol,
        };
    }
    let n = &offer["network"];
    let kind = match n["kind"].as_str().unwrap_or("classic") {
        "dual" => "IPv4 + IPv6",
        "discovery" => "IPv4 + IPv6 + UDP discovery / 双栈与发现",
        "bridge" => "Isolated TAP / 隔离网桥",
        "exit" => "Public IPv4 exit / 公网出口",
        "classic" if n["subnet"].is_string() => "LAN",
        "classic" => "IPv4",
        _ => "Unknown / 未知网络",
    };
    let mut range = n["subnet"].as_str().map(safe).unwrap_or_default();
    if let Some(alias) = row["alias"].as_str() {
        range = format!("{range} → Local / 本机 {}", safe(alias));
    }
    for subnet in rows(&n["routing"]["routes"])
        .iter()
        .filter_map(Value::as_str)
    {
        range.push_str(&format!(", {}", safe(subnet)));
        if let Some(alias) = row["aliases"][subnet].as_str() {
            range.push_str(&format!(" → {}", safe(alias)));
        }
    }
    if n["routing"]["preserveSource"] == true {
        range.push_str(" · Preserve source / 保留源 IP");
        if let Some(protocols) = n["routing"]["protocols"].as_str() {
            range.push_str(&format!(" · IP {}", safe(protocols)));
        }
        if n["routing"]["allowInbound"] == true {
            range.push_str(" · LAN may initiate / 内网可发起");
        }
    }
    format!("{kind} {range} · MTU {}", n["mtu"].as_u64().unwrap_or(1420))
}
fn show_offers(v: &Value) -> Result<()> {
    if rows(&v["items"]).is_empty() {
        println!("No shares / 暂无可用服务");
    }
    for offer in rows(&v["items"]) {
        println!(
            "{}   {}   {}   v{}",
            short(field(offer, "mapping")?),
            name(offer),
            scope(offer),
            offer["revision"]
        );
    }
    Ok(())
}

fn show_lan(v: &Value) -> Result<()> {
    let lan = field(v, "subnet")?;
    let alias = v["alias"].as_str();
    if let Some(remote) = lan.strip_suffix("/32") {
        let local = alias
            .unwrap_or(lan)
            .strip_suffix("/32")
            .context("invalid_alias")?;
        println!(
            "LAN {}  →  Use this IP / 本机访问 IP   {}",
            safe(remote),
            safe(local)
        );
    } else if let Some(prefix) = alias {
        println!(
            "LAN {}  →  Use locally / 本机访问网段 {}",
            safe(lan),
            safe(prefix)
        );
        println!(
            "Look up an IP / 查询虚拟 IP   awaconnect network lookup {} <IP>",
            short(field(v, "id")?)
        );
    } else {
        println!("Use original LAN / 使用原内网地址   {}", safe(lan));
    }
    Ok(())
}

fn connected(v: &Value) -> Result<()> {
    if v["subnet"].is_string() {
        show_lan(v)?;
    }
    for subnet in rows(&v["network"]["routing"]["routes"])
        .iter()
        .filter_map(Value::as_str)
    {
        println!(
            "LAN {} → Use locally / 本机访问网段 {}",
            safe(subnet),
            safe(v["aliases"][subnet].as_str().unwrap_or(subnet))
        );
    }
    if v["adapter"] == true && cfg!(feature = "router") {
        println!(
            "Router admin review / 管理员核对网卡   awa-network show {}",
            field(v, "id")?
        );
    } else if v["adapter"] == true {
        println!(
            "Review & start / 核对并启动   awaconnect network up {}",
            short(field(v, "id")?)
        );
    } else {
        if v["reused"] == true {
            println!("Reused / 已复用本机入口");
        } else {
            println!("Ready / 本机入口已就绪");
        }
        for addr in rows(&v["addresses"]) {
            if let Some(addr) = addr.as_str() {
                println!("  {}", safe(addr));
            }
        }
    }
    Ok(())
}

fn login_info(text: &str) -> Result<(String, Option<String>)> {
    if let Some(login) = text.strip_prefix("awalogin1.") {
        let (account, card) = login.split_once('.').context("invalid_qr")?;
        let name =
            String::from_utf8(B64.decode(account).context("invalid_qr")?).context("invalid_qr")?;
        ensure!(
            (3..=48).contains(&name.len())
                && name.as_bytes()[0].is_ascii_alphanumeric()
                && name
                    .bytes()
                    .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'.' | b'_')),
            "invalid_qr"
        );
        return Ok((format!("awacenter1.{card}"), Some(name)));
    }
    Ok((text.to_owned(), None))
}

pub(super) fn invitation(text: &str) -> Result<model::Invitation> {
    if let Some(body) = text.strip_prefix("awainvite1.") {
        serde_json::from_slice(&B64.decode(body).context("invalid_invite")?)
            .context("invalid_invite")
    } else {
        serde_json::from_str(text).context("invalid_invite")
    }
}

async fn scan(
    root: &Path,
    file: PathBuf,
    delivery: Option<bool>,
    fingerprint: Option<String>,
    apply: bool,
    out: Option<PathBuf>,
    json: bool,
) -> Result<Option<Value>> {
    scan_text(
        root,
        qr::read(&file)?,
        delivery,
        fingerprint,
        apply,
        out,
        json,
    )
    .await
}
async fn scan_text(
    root: &Path,
    raw: String,
    delivery: Option<bool>,
    fingerprint: Option<String>,
    apply: bool,
    out: Option<PathBuf>,
    json: bool,
) -> Result<Option<Value>> {
    let send = delivery.is_some();
    if let Some(path) = out {
        // Explicit conversion to a private file, not an IPC operation.
        let body = if let Some(code) = raw.strip_prefix("awainvite1.") {
            invitation(&raw)?.fingerprint()?;
            B64.decode(code).context("invalid_invite")?
        } else {
            qr::pack(&raw)?;
            raw.into_bytes()
        };
        qr::write_once(&path, &body)?;
        return present(json!({"saved":true}), json, |_| {
            println!("Saved / 已保存");
            Ok(())
        });
    }
    let data = if raw.starts_with("awapair1.") {
        ensure!(!apply, "invalid_request");
        let mut view = crate::pairing::inspect(&raw)?;
        // Without a running agent, preview using the local routes. Otherwise
        // honor the profile's explicit advertised interfaces just like the UI.
        if view["kind"] == "offer"
            && root.exists()
            && let Ok(local) = call(
                root,
                &Action::PairInspect {
                    document: raw.clone(),
                },
            )
            .await
        {
            view = local;
        }
        if send {
            let hash = pairing::verify_offer(&view, fingerprint, json || delivery == Some(false))?;
            let answer = call(
                root,
                &Action::PairSend {
                    document: raw,
                    fingerprint: hash,
                    fixed: vec![],
                },
            )
            .await?;
            let ticket = answer["ticket"].as_str().map(str::to_owned);
            let result = present(answer, json, |reply| {
                let hash = field(reply, "fingerprint")?;
                ensure!(model::is_hex(hash, 64), "invalid_response");
                println!(
                    "Compare on both devices / 两端核对   {}  {}",
                    hash[..4].to_uppercase(),
                    hash[4..8].to_uppercase()
                );
                Ok(())
            })?;
            if !json
                && delivery == Some(true)
                && interactive()
                && let Some(ticket) = ticket
            {
                return pairing::wait(root, &ticket).await;
            }
            return Ok(result);
        }
        view
    } else if raw.starts_with("awa1.") || raw.starts_with("awa2.") {
        ensure!(!send, "invalid_request");
        let preview = call(root, &Action::Preview { code: raw.clone() }).await?;
        if apply {
            let st = status(root).await?;
            let data = call(
                root,
                &Action::Connect {
                    code: raw,
                    alias: None,
                    mode: Mode::Auto,
                    bind: None,
                    port: None,
                    source: None,
                    if_match: tag(&st)?,
                },
            )
            .await?;
            return present(data, json, connected);
        }
        preview
    } else if raw.starts_with("awacenter1.") || raw.starts_with("awalogin1.") {
        ensure!(!send && !apply, "invalid_request");
        let (card, account) = login_info(&raw)?;
        let mut result = crate::personal::inspect(&card).await?;
        result["account"] = json!(account);
        result
    } else if raw.starts_with("awainvite1.") || raw.starts_with('{') {
        ensure!(!send && !apply, "invalid_request");
        let inv = invitation(&raw)?;
        let fp = inv.fingerprint()?;
        crate::identity::https(&inv.endpoint)?;
        json!({"kind":"invitation","endpoint":inv.endpoint,"instance":fp,"expires":inv.expires})
    } else if raw.starts_with("awahelp1.") {
        ensure!(!send && !apply, "invalid_request");
        call(root, &Action::HelperPreview { card: raw }).await?
    } else {
        ensure!(!send, "invalid_request");
        let st = status(root).await?;
        let parts = raw.split('.').collect::<Vec<_>>();
        ensure!(
            matches!(parts.len(), 3 | 4)
                && model::is_hex(parts[1], 64)
                && model::is_hex(parts[2], 64),
            "invalid_qr"
        );
        ensure!(st["center"]["instance"] == parts[1], "instance_mismatch");
        let device = parts[2];
        let action = match parts[..] {
            ["awaverify1", _, _] => Action::Trust {
                if_match: tag(&st)?,
                id: device.to_owned(),
            },
            [kind, _, _, code] if code.len() == 8 && code.bytes().all(|b| b.is_ascii_digit()) => {
                match kind {
                    "awaapprove1" => {
                        ensure!(
                            rows(&st["account"]["requests"])
                                .iter()
                                .any(|r| r["id"] == device),
                            "no_match"
                        );
                        Action::Review {
                            id: device.to_owned(),
                            code: code.to_owned(),
                            approve: true,
                        }
                    }
                    "awatransfer1" if st["id"] == device => Action::Transfer {
                        code: code.to_owned(),
                        if_match: tag(&st)?,
                    },
                    _ => bail!("invalid_qr"),
                }
            }
            _ => bail!("invalid_qr"),
        };
        if apply {
            call(root, &action).await?;
        }
        json!({"kind":parts[0],"device":device,"instance":parts[1],"applied":apply})
    };
    present(data, json, |v| {
        for key in [
            "kind",
            "name",
            "fingerprint",
            "instance",
            "account",
            "title",
            "endpoint",
            "address",
            "peer",
            "device",
            "protocol",
            "expires",
            "applied",
        ] {
            if let Some(item) = v.get(key).filter(|x| !x.is_null()) {
                println!("{key:<14} {}", safe(&item.to_string()));
            }
        }
        if v["kind"] == "offer" {
            if v["preferReply"] == true {
                println!(
                    "No common public IPv6 / 未检测到双方都有公网 IPv6。核对指纹后请回传应答二维码或文件。"
                );
                println!("  awaconnect reply <file> --fingerprint <fingerprint> --png reply.png");
                println!(
                    "Same LAN or reachable endpoint only / 同一局域网或有可达入口时也可尝试直发"
                );
            }
            println!(
                "Verify first / 核对后执行   awaconnect scan <file> --send --fingerprint <fingerprint>"
            );
        } else if matches!(v["kind"].as_str(), Some("reply" | "answer" | "addresses")) {
            println!(
                "Verify first / 核对后执行   awaconnect pair-import --file <file> --fingerprint <fingerprint>"
            );
        }
        Ok(())
    })
}

async fn auth(
    root: &Path,
    center: String,
    account: Option<String>,
    name: Option<String>,
    fingerprint: Option<String>,
    password_stdin: bool,
    json: bool,
) -> Result<Option<Value>> {
    let from_file = Path::new(&center).is_file();
    let text = if from_file {
        qr::read(Path::new(&center))?
    } else {
        center
    };
    let (location, suggested) = login_info(&text)?;
    let account = account.or(suggested).context("invalid_account")?;
    ensure!(
        !from_file || location.starts_with("awacenter1.") || location.starts_with('{'),
        "invalid_qr"
    );
    let view = crate::personal::inspect(&location).await?;
    let actual = field(&view, "instance")?;
    if let Some(expected) = fingerprint {
        ensure!(actual == expected, "instance_mismatch");
    } else if !password_stdin && std::io::stdin().is_terminal() {
        eprintln!(
            "{}   {}\n{}\nTrust this center? / 请核对中心指纹，确认后输入 yes",
            safe(field(&view, "endpoint")?),
            safe(&account),
            actual
        );
        let mut answer = String::new();
        std::io::stdin().read_line(&mut answer)?;
        ensure!(answer.trim() == "yes", "forbidden");
    } else {
        ensure!(location.starts_with("awacenter1."), "fingerprint_required");
    }
    let password = if password_stdin {
        let mut bytes = zeroize::Zeroizing::new(String::new());
        std::io::stdin().take(514).read_to_string(&mut bytes)?;
        ensure!(bytes.len() < 514, "invalid_request");
        bytes.trim_end_matches(['\r', '\n']).to_owned()
    } else {
        ensure!(std::io::stdin().is_terminal(), "password_stdin_required");
        rpassword::prompt_password("Password / 密码  ").context("invalid_request")?
    };
    let reply = call(
        root,
        &Action::Login {
            center: field(&view, "center")?.to_owned(),
            account,
            name,
            password,
        },
    )
    .await?;
    present(reply, json, |v| {
        println!("Login requested / 已提交登录申请   awaconnect ls");
        if let Some(code) = v["code"].as_str() {
            println!("Approval / 审批   {}", safe(code));
        }
        Ok(())
    })
}

pub(super) async fn run(root: &Path, cmd: Shortcut, json: bool) -> Result<Option<Value>> {
    match cmd {
        #[cfg(not(target_os = "android"))]
        Shortcut::Start { name } => return present(start(root, name).await?, json, summary),
        Shortcut::Watch {
            device,
            interval,
            count,
        } => return live::watch(root, device, interval, count, json).await,
        Shortcut::Menu {} => {
            ensure!(!json && interactive(), "confirmation_required");
            menu::run(root).await?;
            return Ok(None);
        }
        Shortcut::Update { check, out, target } => {
            return upgrade::run(root, check, out, target, json).await;
        }
        #[cfg(not(target_os = "android"))]
        Shortcut::Network { command } => return network::run(root, command, json).await,
        Shortcut::PairWait {} => {
            ensure!(!json && interactive(), "confirmation_required");
            let st = status(root).await?;
            return pairing::wait(
                root,
                st["pairExchange"]["ticket"].as_str().context("not_ready")?,
            )
            .await;
        }
        Shortcut::Reply {
            file,
            fingerprint,
            out,
            png,
        } => return pairing::reply(root, file, fingerprint, out, png, json).await,
        Shortcut::Request {} => {
            let mut raw = zeroize::Zeroizing::new(Vec::new());
            std::io::stdin().take(65537).read_to_end(&mut raw)?;
            ensure!(raw.len() <= 65536, "invalid_request");
            let action = serde_json::from_slice(&raw).context("invalid_request")?;
            return Ok(Some(request(root, &action).await?));
        }
        Shortcut::Auth {
            center,
            account,
            name,
            fingerprint,
            password_stdin,
        } => {
            return auth(
                root,
                center,
                account,
                name,
                fingerprint,
                password_stdin,
                json,
            )
            .await;
        }
        Shortcut::Scan {
            file,
            send,
            no_wait,
            fingerprint,
            apply,
            out,
        } => {
            return scan(
                root,
                file,
                send.then_some(!no_wait),
                fingerprint,
                apply,
                out,
                json,
            )
            .await;
        }
        Shortcut::Qr { kind, item, png } => {
            let raw = match kind {
                Kind::Pair => {
                    let doc = qr::read(Path::new(&item.context("invalid_request")?))?;
                    crate::pairing::inspect(&doc)?;
                    doc
                }
                Kind::Invite => {
                    let doc = qr::read(Path::new(&item.context("invalid_request")?))?;
                    invitation(&doc)?.fingerprint()?;
                    if doc.starts_with("awainvite1.") {
                        doc
                    } else {
                        format!("awainvite1.{}", B64.encode(doc))
                    }
                }
                Kind::Share => {
                    let st = status(root).await?;
                    let s = choose(&st["services"], "id", item.as_deref())?;
                    let result = call(
                        root,
                        &Action::Export {
                            id: field(s, "id")?.to_owned(),
                        },
                    )
                    .await?;
                    field(&result, "code")?.to_owned()
                }
                Kind::Me | Kind::Approval => {
                    let st = status(root).await?;
                    let net = field(&st["center"], "instance").context("not_ready")?;
                    let id = field(&st, "id")?;
                    if matches!(kind, Kind::Me) {
                        format!("awaverify1.{net}.{id}")
                    } else {
                        let code = field(&st["account"], "code").context("not_ready")?;
                        format!("awaapprove1.{net}.{id}.{code}")
                    }
                }
                Kind::Login | Kind::Helper => {
                    let action = if matches!(kind, Kind::Login) {
                        Action::LoginCard {}
                    } else {
                        Action::HelperCard {}
                    };
                    field(&call(root, &action).await?, "card")?.to_owned()
                }
            };
            return emit(json!({}), &raw, png.as_deref(), json, true);
        }
        _ => {}
    }
    let st = status(root).await?;
    let action = match cmd {
        Shortcut::Approve { ref device } | Shortcut::Deny { ref device } => {
            let approve = matches!(cmd, Shortcut::Approve { .. });
            let pending = choose(&st["account"]["requests"], "id", Some(device))?;
            let id = field(pending, "id")?.to_owned();
            let code = if approve {
                let input = if std::io::stdin().is_terminal() {
                    eprintln!("{}   {}", name(pending), id);
                    rpassword::prompt_password("8 digits on new device / 新设备上的 8 位审批码  ")
                        .context("invalid_request")?
                } else {
                    let mut input = String::new();
                    std::io::stdin().take(20).read_to_string(&mut input)?;
                    ensure!(input.len() < 20, "invalid_code");
                    input
                };
                let code = input.trim().replace(' ', "");
                ensure!(
                    code.len() == 8 && code.bytes().all(|b| b.is_ascii_digit()),
                    "invalid_code"
                );
                code
            } else {
                String::new()
            };
            Action::Review { id, code, approve }
        }
        Shortcut::Unshare { ref service } | Shortcut::Close { ref service } => {
            let local = matches!(cmd, Shortcut::Close { .. });
            let routes = &st[if local { "accesses" } else { "services" }];
            let selected = choose_route(routes, "id", Some(service), local)?;
            Action::Remove {
                id: field(selected, "id")?.to_owned(),
            }
        }
        Shortcut::Ls { device: None } => return present(st, json, summary),
        Shortcut::Ls { device: Some(q) } => {
            return present(
                list(root, &st, &peer(&st, &q)?, Mode::Auto, json).await?,
                json,
                show_offers,
            );
        }
        Shortcut::Share {
            app,
            to,
            name,
            host,
            same_port,
            expires,
            duration,
            days,
        } => {
            let expires = duration.map_or(expires, |seconds| model::now() + seconds);
            let allow = to
                .iter()
                .map(|q| peer(&st, q))
                .collect::<Result<Vec<_>>>()?;
            let if_match = tag(&st)?;
            if let Some((proto, target)) = app.split_once("://") {
                ensure!(host.is_none(), "invalid_request");
                let protocol = match proto {
                    "tcp" => Protocol::Tcp,
                    "udp" => Protocol::Udp,
                    _ => bail!("invalid_target"),
                };
                let target: SocketAddr = target.parse().context("invalid_target")?;
                let name = name
                    .unwrap_or_else(|| format!("{} {}", proto.to_ascii_uppercase(), target.port()));
                Action::Publish {
                    protocol,
                    target,
                    same_port,
                    name,
                    days,
                    expires,
                    allow,
                    if_match,
                }
            } else {
                ensure!(!same_port, "invalid_preset");
                let preset =
                    Preset::from_str(&app, true).map_err(|_| anyhow::anyhow!("invalid_preset"))?;
                Action::Preset {
                    preset,
                    name: name.unwrap_or(app),
                    days,
                    expires,
                    allow,
                    if_match,
                    host: host.unwrap_or_else(|| Ipv4Addr::LOCALHOST.into()),
                }
            }
        }
        Shortcut::Use {
            device,
            service,
            mode,
            port,
            alias,
            resume,
            no_check,
        } => {
            let id = peer(&st, &device)?;
            let settings = open::Options {
                mode,
                port,
                alias,
                resume,
                no_check,
                json,
            };
            let discovery =
                mode.unwrap_or_else(|| open::discovery_mode(&st, &id, service.as_deref()));
            let catalog = list(root, &st, &id, discovery, json).await?;
            let selected = choose(&catalog["items"], "mapping", service.as_deref());
            if selected.is_err() && !json {
                show_offers(&catalog)?;
            }
            return open::connect(root, &st, &id, selected?, settings).await;
        }
        Shortcut::Pair {
            days,
            png,
            out,
            replace,
            peer: query,
            fixed,
            no_wait,
        } => {
            ensure!(png.is_none() || png != out, "invalid_request");
            for path in [&png, &out].into_iter().flatten() {
                ensure!(!path.try_exists()?, "file_exists");
            }
            let target = query.map(|q| peer(&st, &q)).transpose()?;
            ensure!(
                replace || target.is_some() || st["personal"]["inviting"] != true,
                "active_invite"
            );
            let mut data = call(
                root,
                &Action::PairExport {
                    auto_reply: target.is_none(),
                    days: target.is_none().then_some(days),
                    peer: target,
                    fixed,
                },
            )
            .await?;
            let raw = field(&data, "document")?.to_owned();
            let wait = !no_wait && !json && png.is_none() && out.is_none() && interactive();
            if let Some(path) = out {
                qr::write_once(&path, raw.as_bytes())?;
            }
            data.as_object_mut()
                .context("invalid_response")?
                .remove("document");
            let ticket = data["ticket"].as_str().map(str::to_owned);
            let result = emit(data, &raw, png.as_deref(), json, wait)?;
            if wait && let Some(ticket) = ticket {
                return pairing::wait(root, &ticket).await;
            }
            return Ok(result);
        }
        Shortcut::Accept { code } => pairing::accept(&st["pairExchange"], &code)?,
        Shortcut::CancelPair {} => {
            let exchange = &st["pairExchange"];
            Action::PairCancel {
                ticket: field(exchange, "ticket").context("not_ready")?.to_owned(),
                reject: matches!(exchange["phase"].as_str(), Some("incoming" | "listening")),
            }
        }
        _ => unreachable!(),
    };
    let result = call(root, &action).await?;
    present(result, json, |reply| {
        match action {
            Action::PairFinish { .. } => println!("Paired / 配对成功   awaconnect ls"),
            Action::PairCancel { .. } => println!("Cancelled / 已取消配对请求"),
            Action::Review { approve: true, .. } => println!("Approved / 已批准设备"),
            Action::Review { approve: false, .. } => println!("Denied / 已拒绝设备"),
            Action::Remove { .. } => println!("Removed / 已移除   awaconnect ls"),
            _ => println!(
                "Shared / 已共享   {}   {} port(s)",
                field(reply, "id")?,
                reply["count"].as_u64().unwrap_or(1)
            ),
        }
        Ok(())
    })
}

pub(super) fn hint(code: &str) -> &'static str {
    match code {
        "pair_cancelled" => "Pairing stopped / 配对已取消或已被另一请求替换",
        "mapping_paused" => "Paused locally / 该入口已手动停用，确认后可加 --resume 恢复",
        "config_changed" => "Profile changed / 设置已变化，请重新核对设备和共享",
        "adapter_unavailable" => "Adapter unavailable / 请检查当前系统网卡支持和设备服务状态",
        "adapter_denied" => "Adapter could not start / 请检查管理员权限和网卡驱动",
        "windows_update_required" => {
            "Install Windows updates and restart before using Wintun / 系统缺少安全加载 Wintun 所需的更新，请更新 Windows 并重启。应用映射仍可用"
        }
        "gateway_unavailable" => "Check LAN routes / 请核对网关到每个内网的明确路由和下一跳",
        "gateway_ambiguous" | "uplink_changed" => {
            "Review next hops / 出口变化或有多条不同的下一跳，请重新核对"
        }
        "invalid_routing" | "invalid_protocols" => {
            "Check LAN policy / 自定义协议和内网主动访问需要保留源 IP"
        }
        "too_many_subnets" => {
            "Too many LAN routes / 每条授权最多 64 个网段，网卡最多 256 条出口规则"
        }
        "subnet_overlap" => "Overlapping routes / 请检查授权范围及本地网段冲突",
        "routed_conflict" => "Native routing only / 扩展协议不支持地址别名，请避开网段冲突",
        "adapter_busy" => "Review active links / 部分链路正在运行，请先用 network ls 核对",
        "invalid_subnet" => "Check the LAN address / 请使用授权网段内有效的内网 IP",
        "invalid_alias" => {
            "Use a private prefix of the same size / 请选择与原网段等长的其他私有网段"
        }
        "alias_unavailable" => "No free prefix found / 请手动指定空闲的私有网段",
        "not_ready" => "Not ready / 请运行 awaconnect ls 核对当前操作和设备状态",
        "exit_uid_required" => "Specify --exit-uid / 请选择与设备服务不同的非 root 用户 UID",
        "asset_unavailable" => "No matching package / 请使用 --target 指定对应平台的发行包",
        "update_offline" | "update_timeout" => {
            "Update unavailable / 暂时无法访问 GitHub，请稍后重试"
        }
        "invalid_release" => "Release verification failed / 更新校验失败，未执行安装",
        "file_exists" => "File exists / 请勿覆盖已有文件",
        "pair_mismatch" => "Pairing mismatch / 请核对当前邀请及完整指纹",
        "pair_expired" => "Invitation expired / 邀请已过期，请重新生成",
        "service_stopped" => {
            "Start the installed service / 请用 awaconnect service start 启动已安装的服务"
        }
        "service_unavailable" => "Check the boot service / 请用 awaconnect service status 检查服务",
        "service_installed" => {
            "A boot service is installed / 已设置系统服务，可用 --desktop 在登录后打开界面"
        }
        "service_conflict" | "firewall_conflict" => {
            "Existing registration differs / 请核对已有设置，未覆盖其他规则"
        }
        "login_conflict" => "Check awaconnect autostart status / 请先核对并关闭已有登录启动项",
        "login_unavailable" => {
            "Check login directory or user service manager / 请检查登录目录和用户服务管理器"
        }
        "desktop_missing" => "Install the desktop package first / 需要包含桌面界面的完整安装包",
        "service_credentials" | "service_logon_failed" => {
            "Use the Windows account password / 请使用当前 Windows 账户密码并确认允许作为服务登录"
        }
        "service_start_failed" | "service_install_failed" | "service_stop_failed" => {
            "Check the system service log / 请检查系统服务日志"
        }
        "firewall_changed" => "Review the new ports first / 端口或防火墙已变更，请重新核对",
        "firewall_inactive" => "Firewall not active / 防火墙未启用",
        "firewall_failed" | "firewall_unsupported" => {
            "Review system rules manually / 请在系统防火墙中核对规则"
        }
        "no_listeners" => "No inbound listeners / 当前没有需放行的监听",
        "permission_denied" => "Administrator approval required / 请在本机授权管理员操作",
        "confirmation_required" => "Run in an interactive terminal / 请在交互式终端中确认",
        "cancelled" => "Cancelled / 已取消",
        "agent_unavailable" | "not_initialized" => {
            "Start the local service / 先运行 awaconnect start"
        }
        "start_failed" => "Inspect the foreground service / 请运行 awaconnect run 查看启动原因",
        "no_match" => "No matching item / 请运行 awaconnect ls 核对设备或服务名称",
        "ambiguous_name" => "More than one match / 请指定唯一名称或至少 8 位 ID 前缀",
        "active_invite" => "An invitation is active / 旧邀请仍有效，使用 pair --replace 可替换",
        "invalid_qr" | "qr_too_large" => {
            "Use one clear PNG, JPEG or the original file / 请使用清晰的单二维码 PNG、JPEG 或原文件"
        }
        "invalid_target" | "invalid_preset" => "Try / 示例   awaconnect share moonlight --to Phone",
        "not_trusted" => "Verify the full device fingerprint first / 请先核对完整设备指纹并授信",
        "tcp_unavailable" => "Enable TCP at both ends / 请检查两端 TCP 直连及地址交换",
        "fingerprint_required" => {
            "Compare the entire fingerprint / 请先核对完整指纹，再提供 --fingerprint"
        }
        "password_stdin_required" => "Use --password-stdin / 请通过标准输入提供密码",
        _ => "awaconnect --help",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_console_redraw_keeps_each_item_on_a_single_row() {
        let rows = TerminalRows {
            columns: 12,
            color: false,
            legacy: true,
        };
        assert_eq!(rows.line(rows.rule(10), "2"), "  ----------");
        assert_eq!(rows.line("设备 · 连接🙂".to_owned(), "1"), "设备 · 连接");
        assert_eq!(rows.line("     3   配对".to_owned(), "1"), "     3   配");
        assert_eq!(
            TerminalRows {
                legacy: false,
                ..rows
            }
            .rule(3),
            "  ───"
        );
    }

    #[test]
    fn cached_quic_does_not_invent_a_tcp_or_relay_session() {
        let peer =
            json!({"id":"p","trusted":true,"contact":{"at":10,"carrier":"tcp","quicOpen":true}});
        for pin in ["tcp", "relay"] {
            let data = json!({"personal":{"transport":pin}});
            let link = peer_summary(&data, &peer);
            assert_eq!(
                (link.label, link.path, link.carrier),
                ("disconnected / 未连接", "", "")
            );
        }
        let link = peer_summary(&Value::Null, &peer);
        assert_eq!(
            (link.label, link.path, link.carrier),
            ("connected / 已连接", "direct", "quic")
        );
        assert_eq!(link.streams, 0);
    }

    #[test]
    fn opening_is_not_connected_and_live_sessions_win_over_old_failures() {
        let peer = json!({"id":"p","trusted":true,"contact":{"failure":"connection_lost"}});
        let mut data = json!({"sessions":[{"peer":"p","path":"opening"},
            {"peer":"other","path":"direct","carrier":"quic"}]});
        let link = peer_summary(&data, &peer);
        assert_eq!((link.label, link.carrier), ("connecting / 正在连接", ""));
        data["sessions"][0] = json!({"peer":"p","path":"direct","carrier":"tcp"});
        let link = peer_summary(&data, &peer);
        assert_eq!((link.label, link.carrier), ("connected / 已连接", "tcp"));
        data["sessions"][1]["peer"] = json!("p");
        let link = peer_summary(&data, &peer);
        assert_eq!((link.label, link.carrier), ("connected / 已连接", "mixed"));
        data["sessions"][0]["interrupted"] = json!(true);
        let link = peer_summary(&data, &peer);
        assert_eq!((link.label, link.carrier), ("connected / 已连接", "quic"));
        data["sessions"][1]["interrupted"] = json!(true);
        let link = peer_summary(&data, &peer);
        assert_eq!((link.label, link.carrier), ("interrupted / 连接中断", ""));
    }

    #[test]
    fn catalog_and_application_transports_are_independent() {
        let peer = json!({"id":"pc","trusted":true,"contact":{"at":1,"quicOpen":true}});
        let catalog = json!({"peer":"pc","protocol":"catalog","path":"direct","carrier":"quic"});
        let mut st = json!({"sessions":[catalog,{"peer":"pc","path":"relay","carrier":"h2"}]});
        let link = peer_summary(&st, &peer);
        let message = catalog_paths(&catalog, Some(&link));
        assert_eq!(link.streams, 1);
        assert!(message.lines().next().unwrap().contains("HTTP/2 中继"));
        assert!(message.lines().nth(1).unwrap().contains("QUIC 直连"));
        assert!(message.contains("保持原路径"));
        st["sessions"][1]["carrier"] = json!("quic");
        let link = peer_summary(&st, &peer);
        assert_eq!(transport(link.path, link.carrier), "QUIC 中继 / Relay");
        assert!(catalog_paths(&catalog, Some(&link)).contains("保持原路径"));
        st["sessions"][1]["interrupted"] = json!(true);
        let link = peer_summary(&st, &peer);
        assert_eq!(link.streams, 0);
        assert!(!catalog_paths(&catalog, Some(&link)).contains("业务连接"));
    }

    #[test]
    fn local_scope_keeps_the_receivers_prefix_and_preferred_port() {
        let entry =
            json!({"share":{"network":{"subnet":"192.168.1.0/24"}},"alias":"10.230.1.0/24"});
        assert!(scope(&entry).contains("10.230.1.0/24"));
        assert!(scope(&entry).contains("192.168.1.0/24"));
        assert!(!scope(&entry["share"]).contains("10.230.1.0/24"));
        assert!(scope(&json!({"share":{"protocol":"tcp","preferredPort":8000}})).contains("8000"));
        assert!(scope(&json!({"samePort":true,"protocol":"udp"})).contains("两端端口一致"));
    }

    #[test]
    fn short_expiration_never_silently_becomes_permanent() {
        assert_eq!(duration_seconds("30m"), Ok(1800));
        assert_eq!(duration_seconds("2h"), Ok(7200));
        assert_eq!(duration_seconds("7d"), Ok(604800));
        for invalid in ["", "0", "2", "9x", "0d", "-1h", "9999999999999d", "3天"] {
            assert!(duration_seconds(invalid).is_err());
        }
    }
    #[test]
    fn reject_ambiguous_names_and_prefixes() {
        let v = json!([{"name":"one","id":"abcdef0011"},{"name":"one","id":"abcdef0022"}]);
        assert!(choose(&v, "id", None).is_err());
        assert!(choose(&v, "id", Some("One")).is_err());
        assert!(choose(&v, "id", Some("abcdef00")).is_err());
        assert_eq!(
            choose(&v, "id", Some("abcdef001")).unwrap()["id"],
            "abcdef0011"
        );
    }
}
