//! Local OS integration. There is deliberately no corresponding IPC, web or
//! network operation. A user invokes these commands here or from the desktop.
use super::easy;
use crate::{api::Action, model, store};
use anyhow::{Context, Result, bail, ensure};
use clap::{Subcommand, ValueEnum};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    io::{self, IsTerminal, Write},
    path::{Path, PathBuf},
    process::{Command, Stdio},
    time::Duration,
};

#[cfg(unix)]
#[path = "host/unix.rs"]
mod platform;
#[cfg(windows)]
#[path = "host/windows.rs"]
mod platform;
#[cfg(windows)]
pub(super) use platform::service_main;
#[cfg(windows)]
pub(crate) use platform::service_ready;
mod firewall;

pub(super) const GUIDE: &str = "
  awaconnect service status               Boot service / 系统服务状态
  awaconnect service install              Start before sign-in / 开机运行后台
  awaconnect service uninstall            Remove service / 卸载系统服务
  awaconnect autostart enable             At sign-in / 登录自启后台
  awaconnect autostart enable --desktop   Open UI at sign-in / 登录打开界面
  awaconnect autostart disable            Turn off sign-in startup / 关闭登录自启
  awaconnect firewall status              Review inbound ports / 核对防火墙端口
  awaconnect firewall allow               Approve rules / 确认永久放行
  awaconnect firewall remove              Remove owned rules / 移除本应用规则";

#[derive(Subcommand)]
pub(super) enum Operation {
    /// Inspect the boot service, login item and active firewall together.
    System {},
    /// Run the same device profile before login. OS administrator approval required for changes.
    Service {
        #[arg(value_enum, default_value = "status")]
        action: ServiceAction,
        /// During installation switch a running standalone agent now, briefly interrupting connections.
        #[arg(long)]
        now: bool,
        /// Confirm the requested service change without an additional terminal question.
        #[arg(long)]
        yes: bool,
    },
    /// Manage sign-in startup for this account, independently of boot service registration.
    Autostart {
        #[arg(value_enum, default_value = "status")]
        action: LoginAction,
        /// Launch the desktop instead of just the agent.
        #[arg(long)]
        desktop: bool,
    },
    /// Check current inbound sockets and explicitly allow or remove persistent firewall rules.
    Firewall {
        #[arg(value_enum, default_value = "status")]
        action: FirewallAction,
        /// Also allow internet sources for direct traffic. Never broadens LAN entries or discovery.
        #[arg(long)]
        public: bool,
        /// Non-interactive confirmation. Supply the exact plan ID from firewall status --json.
        #[arg(long)]
        approve: Option<String>,
    },
    #[command(hide = true)]
    ApplySystem { ticket: String },
    #[cfg(windows)]
    #[command(hide = true)]
    ServiceMain {},
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum ServiceAction {
    Status,
    Install,
    Start,
    Stop,
    Uninstall,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
pub(super) enum LoginAction {
    Status,
    Enable,
    Disable,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq, ValueEnum)]
pub(super) enum FirewallAction {
    Status,
    Allow,
    Remove,
}

#[derive(Default, Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
struct Service {
    supported: bool,
    installed: bool,
    running: bool,
    conflict: bool,
    outdated: bool,
}

#[derive(Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Login {
    Off,
    Agent,
    Desktop,
    Conflict,
    Unavailable,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Profile {
    account: String,
    root: PathBuf,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Ticket {
    profile: Profile,
    task: Task,
}
#[derive(Serialize, Deserialize)]
enum Task {
    Service(ServiceAction, bool),
    Firewall(firewall::Change),
}

impl Profile {
    fn detect(root: &Path) -> Result<Self> {
        let profile = Self {
            account: platform::account()?,
            root: std::path::absolute(root)?,
        };
        profile.validate()?;
        Ok(profile)
    }
    fn validate(&self) -> Result<()> {
        ensure!(
            self.root.is_absolute()
                && !self
                    .root
                    .components()
                    .any(|c| matches!(c, std::path::Component::ParentDir)),
            "unsafe_path"
        );
        validate_path(&self.root)?;
        ensure!(
            !self.account.is_empty()
                && self.account.len() <= 196
                && self
                    .account
                    .bytes()
                    .all(|b| b.is_ascii_digit() || b == b'S' || b == b'-'),
            "unsafe_path"
        );
        Ok(())
    }
    fn tag(&self) -> String {
        let path = self.root.to_string_lossy();
        #[cfg(windows)]
        let path = path.to_lowercase();
        model::digest(format!("{}:{path}", self.account).as_bytes())[..16].to_owned()
    }
    fn service_name(&self) -> String {
        format!("awaconnect-{}", self.tag())
    }
}

fn validate_path(path: &Path) -> Result<&str> {
    let name = path.to_str().context("unsafe_path")?;
    ensure!(
        path.is_absolute() && name.len() <= 2048 && !name.chars().any(char::is_control),
        "unsafe_path"
    );
    Ok(name)
}
fn executable() -> Result<PathBuf> {
    let exe = std::env::current_exe()?;
    validate_path(&exe)?;
    ensure!(exe.is_file(), "unsafe_path");
    Ok(exe)
}
fn desktop() -> Option<PathBuf> {
    let exe = executable().ok()?;
    let base = exe.parent()?;
    // AppRun places both executables in a stable per-version directory.
    // The user can move the downloaded AppImage after enabling login.
    #[cfg(target_os = "macos")]
    if base.ends_with("Contents/Helpers") {
        return Some(base.parent()?.join("MacOS/AwaConnect")).filter(|p| p.is_file());
    }
    let folder = base.parent()?;
    let name = if cfg!(windows) {
        "AwaConnect.exe"
    } else {
        "AwaConnect"
    };
    [folder.join(name), folder.join("desktop").join(name)]
        .into_iter()
        .find(|p| p.is_file() && validate_path(p).is_ok())
}

fn command(program: &str) -> Command {
    let mut cmd = Command::new(program);
    cmd.env("LC_ALL", "C")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x08000000);
    }
    cmd
}

#[cfg(unix)]
fn check(cmd: &mut Command) -> Result<()> {
    ensure!(
        cmd.status().context("system_command_failed")?.success(),
        "system_command_failed"
    );
    Ok(())
}
fn capture(cmd: &mut Command) -> Result<String> {
    let out = cmd
        .stdout(Stdio::piped())
        .output()
        .context("system_command_failed")?;
    ensure!(
        out.status.success() && out.stdout.len() <= 1024 * 1024,
        "system_command_failed"
    );
    Ok(String::from_utf8_lossy(&out.stdout).trim().to_string())
}

// Exit codes, not stdout or a temporary file, cross a UAC/Polkit prompt.
const ERRORS: &[&str] = &[
    "system_command_failed",
    "permission_denied",
    "not_supported",
    "service_conflict",
    "service_install_failed",
    "service_logon_failed",
    "service_start_failed",
    "service_stop_failed",
    "firewall_changed",
    "firewall_inactive",
    "firewall_failed",
    "firewall_conflict",
    "firewall_unsupported",
    "unsafe_path",
    "cancelled",
    "service_unavailable",
    "service_credentials",
    "service_updated",
];
fn apply(ticket: Ticket) -> Result<()> {
    ticket.profile.validate()?;
    platform::authorize(&ticket.profile)?;
    match ticket.task {
        Task::Service(op, now) => platform::manage(&ticket.profile, op, now),
        Task::Firewall(change) => firewall::apply(&ticket.profile, change),
    }
}

pub(super) fn apply_admin(text: &str) -> i32 {
    let result = (|| -> Result<()> {
        ensure!(text.len() <= 24576, "invalid_request");
        apply(serde_json::from_slice(&hex::decode(text)?)?)
    })();
    match result {
        Ok(()) => 0,
        Err(err) => {
            40 + ERRORS
                .iter()
                .position(|s| *s == err.to_string())
                .unwrap_or(0) as i32
        }
    }
}

fn elevate(profile: &Profile, task: Task, interactive: bool) -> Result<()> {
    let payload = serde_json::to_vec(&json!({"profile":profile,"task":task}))?;
    ensure!(payload.len() <= 12288, "capacity");
    let code = platform::elevate(&hex::encode(payload), interactive)?;
    if code == 0 {
        return Ok(());
    }
    if let Some(error) = code.checked_sub(40).and_then(|i| ERRORS.get(i as usize)) {
        bail!("{error}")
    }
    bail!("permission_denied")
}

fn confirm(msg: &str) -> Result<()> {
    ensure!(io::stdin().is_terminal(), "confirmation_required");
    eprint!("{msg}\nConfirm / 确认 (yes/N) ");
    io::stderr().flush()?;
    let mut answer = String::new();
    io::stdin().read_line(&mut answer)?;
    ensure!(answer.trim().eq_ignore_ascii_case("yes"), "cancelled");
    Ok(())
}

pub(super) fn registered(root: &Path) -> Result<bool> {
    let profile = Profile::detect(root)?;
    Ok(platform::service(&profile)?.installed)
}

fn prepare(p: &Profile) -> Result<()> {
    let root = &p.root;
    if !root.join(store::PROFILE).try_exists()? {
        let lock = store::Store::lock(root.clone(), true)?;
        if !root.join(store::PROFILE).try_exists()? {
            lock.init(std::env::consts::OS.to_owned())?;
        }
    }
    store::private_path(root, true)?;
    store::private_path(&root.join(store::PROFILE), false)?;
    Ok(())
}

async fn halt(root: &Path) -> Result<()> {
    easy::call(root, &Action::Stop {}).await?;
    super::wait_stopped(root).await
}

async fn perform_service(
    profile: &Profile,
    op: ServiceAction,
    now: bool,
    yes: bool,
    json_mode: bool,
) -> Result<()> {
    use ServiceAction::*;
    ensure!(!now || op == Install, "invalid_request");
    if op == Status {
        return Ok(());
    }
    let service = platform::service(profile)?;
    ensure!(service.supported, "service_unavailable");
    ensure!(!service.conflict, "service_conflict");
    if op == Uninstall && !service.installed {
        return Ok(());
    }
    ensure!(op == Install || service.installed, "service_unavailable");
    if op == Start && service.running {
        return Ok(());
    }
    if op == Stop && !service.running {
        return Ok(());
    }
    if op == Install {
        ensure!(
            platform::login(profile, None)? != Login::Agent,
            "login_conflict"
        );
    }
    let standalone = !service.running && easy::status(&profile.root).await.is_ok();
    if !yes {
        ensure!(!json_mode, "confirmation_required");
        let explanation = match op {
            Install if cfg!(windows) => {
                "Windows will ask for your account password and may grant service logon. / Windows 将要求验证当前账号密码，并可能授予作为服务登录的权限。"
            }
            Install => {
                "The existing profile will run at boot under this account. / 开机时将以此账号运行现有设备配置。"
            }
            Start => {
                "Starting the service may reconnect this device. / 启动系统服务将接管这台设备。"
            }
            Stop | Uninstall => {
                "This can disconnect active sessions. Device data is retained. / 可能中断连接，设备数据保留。"
            }
            Status => unreachable!(),
        };
        confirm(&format!(
            "{op:?} · {}\n{explanation}",
            profile.service_name()
        ))?;
    }
    if op == Install {
        prepare(profile)?;
    }
    let handoff = standalone && (op == Start || (op == Install && now));
    if handoff {
        halt(&profile.root).await?;
    }
    // Keep the existing standalone process alive unless a switch was requested.
    let activate = !standalone || handoff;
    let result = elevate(profile, Task::Service(op, activate), !json_mode);
    if result.is_err() && handoff && !registered(&profile.root).unwrap_or(true) {
        let _ = easy::start(&profile.root, None).await;
    }
    result
}

pub(super) async fn execute(root: &Path, op: Operation, json_mode: bool) -> Result<Option<Value>> {
    let profile = Profile::detect(root)?;
    let mut detail = json!({});
    let mut show_service = false;
    let mut show_login = false;
    let mut show_firewall = false;
    let mut public = false;
    match op {
        Operation::System {} => {
            show_service = true;
            show_login = true;
            show_firewall = true;
        }
        Operation::Service { action, now, yes } => {
            perform_service(&profile, action, now, yes, json_mode).await?;
            show_service = true;
        }
        Operation::Autostart {
            action,
            desktop: open,
        } => {
            ensure!(!open || action == LoginAction::Enable, "invalid_request");
            match action {
                LoginAction::Enable => {
                    if open {
                        ensure!(desktop().is_some(), "desktop_missing")
                    } else {
                        ensure!(!platform::service(&profile)?.installed, "service_installed")
                    }
                    prepare(&profile)?;
                    platform::login(
                        &profile,
                        Some(if open { Login::Desktop } else { Login::Agent }),
                    )?;
                }
                LoginAction::Disable => {
                    platform::login(&profile, Some(Login::Off))?;
                }
                LoginAction::Status => {}
            }
            show_login = true;
        }
        Operation::Firewall {
            action,
            public: scope,
            approve,
        } => {
            public = scope;
            if action != FirewallAction::Status {
                let status = easy::status(root).await.ok();
                let view = firewall::inspect(&profile, status.as_ref(), public)?;
                let request = firewall::review(&view, action, approve, json_mode)?;
                elevate(&profile, Task::Firewall(request), !json_mode)?;
            }
            show_firewall = true;
        }
        _ => bail!("invalid_request"),
    }
    if show_service {
        let s = platform::service(&profile)?;
        detail["service"] = json!(s);
        detail["service"]["name"] = json!(profile.service_name());
        if !json_mode {
            let status = if s.conflict {
                "Name conflict / 名称冲突"
            } else if !s.supported {
                "Unsupported / 系统服务不可用"
            } else if s.running {
                "Running / 运行中"
            } else if s.installed {
                "Installed · stopped / 已安装，未运行"
            } else {
                "Not installed / 未安装"
            };
            println!("{}   {status}", profile.service_name());
            if s.outdated {
                println!(
                    "Install again to update the service path or version. / 请重新安装服务以更新路径或版本。"
                );
            }
        }
    }
    if show_login {
        let state = platform::login(&profile, None)?;
        detail["login"] = json!(state);
        detail["desktopAvailable"] = json!(desktop().is_some());
        if !json_mode {
            println!(
                "Sign in / 登录自启   {}",
                match state {
                    Login::Agent => "Agent / 后台",
                    Login::Desktop => "Desktop / 桌面",
                    Login::Off => "Off / 关闭",
                    Login::Unavailable => "Unavailable / 不可用",
                    Login::Conflict => "Conflict / 冲突",
                }
            )
        }
    }
    if show_firewall {
        let status = easy::status(root).await.ok();
        let view = firewall::inspect(&profile, status.as_ref(), public)?;
        if !json_mode {
            firewall::describe(&view);
        }
        detail["firewall"] = json!(view);
    }
    Ok(json_mode.then(|| json!({"ok":true,"data":detail})))
}

fn interactive() -> bool {
    io::stdin().is_terminal() && io::stderr().is_terminal() && io::stdout().is_terminal()
}
fn suggest(root: &Path, value: &Value, public: bool) {
    if let Err(err) = Profile::detect(root).and_then(|p| firewall::offer(&p, value, public)) {
        let code = crate::engine::reason(&err);
        if !matches!(code, "no_listeners" | "cancelled") {
            eprintln!("{code} · {}  awaconnect firewall status", easy::hint(code));
        }
    }
}

pub(super) async fn after_change(root: &Path, delayed: bool) {
    if !interactive() {
        return;
    }
    if delayed {
        tokio::time::sleep(Duration::from_millis(600)).await;
    }
    if let Ok(st) = easy::status(root).await {
        suggest(root, &st, false);
    }
}
pub(crate) fn helper_firewall(root: &Path, listen: std::net::SocketAddr) {
    if !interactive() || listen.ip().is_loopback() {
        return;
    }
    let mut ports = [0u16; 2];
    ports[usize::from(listen.is_ipv6())] = listen.port();
    suggest(
        root,
        &json!({"udpPorts":ports,"personal":{"tcpPorts":ports}}),
        true,
    );
}
