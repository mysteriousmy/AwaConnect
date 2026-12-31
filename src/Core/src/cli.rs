// Old conhost can reject individual Unicode writes under chcp 65001.
// Output must not panic after an operation (e.g. a service install) succeeds.
#[cfg(windows)]
fn console(error: bool, line: bool, args: std::fmt::Arguments<'_>) {
    use std::io::{IsTerminal, Write};
    fn send(mut writer: impl Write + IsTerminal, data: &str) {
        if writer.write_all(data.as_bytes()).is_err() && writer.is_terminal() {
            let fallback = legacy_console_text(data);
            let _ = writer.write_all(fallback.as_bytes());
        }
    }
    let mut text = args.to_string();
    if line {
        text.push('\n');
    }
    if error {
        send(std::io::stderr().lock(), &text);
    } else {
        send(std::io::stdout().lock(), &text);
    }
}
// A reviewer such as "grep -q" can finish before the last line of a
// multi-route plan. A closed consumer is normal, other I/O errors are not.
#[cfg(target_os = "linux")]
fn write_response(
    mut out: impl std::io::Write,
    value: impl std::fmt::Display,
) -> std::io::Result<()> {
    match writeln!(out, "{value}") {
        Err(e) if e.kind() == std::io::ErrorKind::BrokenPipe => Ok(()),
        result => result,
    }
}

#[cfg(all(test, target_os = "linux"))]
#[test]
fn response_handles_early_pipe_close() {
    use std::os::unix::net::UnixStream;
    let (reader, writer) = UnixStream::pair().unwrap();
    drop(reader);
    write_response(writer, "route\nreview=digest").unwrap();
    let mut complete = Vec::new();
    write_response(&mut complete, "route\nreview=digest").unwrap();
    assert_eq!(complete, b"route\nreview=digest\n");
    assert_eq!(
        write_response(&mut [0u8; 0][..], "route")
            .unwrap_err()
            .kind(),
        std::io::ErrorKind::WriteZero
    );
}

#[cfg(any(windows, test))]
fn legacy_console_text(data: &str) -> String {
    if data.starts_with('{') {
        // Preserve JSON strings, including supplementary characters.
        use std::fmt::Write;
        let mut escaped = String::new();
        for unit in data.encode_utf16() {
            if unit < 128 {
                escaped.push(unit as u8 as char)
            } else {
                let _ = write!(escaped, "\\u{unit:04x}");
            }
        }
        return escaped;
    }
    let mut text = String::new();
    for ch in data.chars() {
        match ch {
            '·' | '•' => text.push('|'),
            '↑' => text.push_str("TX"),
            '↓' => text.push_str("RX"),
            c if c.is_ascii() => text.push(c),
            _ => {
                if text.ends_with(" / ") {
                    text.truncate(text.len() - 3)
                }
            }
        }
    }
    text
}
#[cfg(test)]
#[test]
fn legacy_console_preserves_json_and_confirmation() {
    let s = "{\"name\":\"设备🚀\"}";
    assert_eq!(
        serde_json::from_str::<Value>(&legacy_console_text(s)).unwrap(),
        json!({"name":"设备🚀"})
    );
    assert_eq!(
        legacy_console_text("Confirm / 确认 (yes/N) "),
        "Confirm (yes/N) "
    );
}
#[cfg(windows)]
macro_rules! println { ($($args:tt)*)=>{crate::cli::console(false,true,format_args!($($args)*))}; }
#[cfg(windows)]
macro_rules! eprintln { ($($args:tt)*)=>{crate::cli::console(true,true,format_args!($($args)*))}; }
#[cfg(windows)]
macro_rules! eprint { ($($args:tt)*)=>{crate::cli::console(true,false,format_args!($($args)*))}; }
mod easy;
#[cfg(not(any(target_os = "android", feature = "router")))]
mod host;
#[cfg(not(any(target_os = "android", feature = "router")))]
pub(crate) use host::helper_firewall;
#[cfg(all(windows, not(feature = "router")))]
pub(crate) use host::service_ready;
mod qr;
use crate::{
    api::Action,
    engine::{Engine, Options, reason},
    local,
    model::*,
    store::{self, Store},
};
use anyhow::{Context, Result, ensure};
use clap::{Parser, Subcommand};
use serde_json::{Value, json};
use std::{
    net::{IpAddr, SocketAddr},
    path::PathBuf,
    time::Duration,
};
use tokio_util::sync::CancellationToken;

#[derive(Parser)]
#[command(
    name = "awaconnect",
    version,
    about = "AwaConnect · self-hosted private service forwarding",
    after_help = "Quick start / 快速开始\n  awaconnect start --name Desk\n  awaconnect pair --png invite.png\n  awaconnect ls\n  awaconnect accept <code>\n  awaconnect share moonlight --to Phone\n  awaconnect use Desk Moonlight\n\nUse --json for shortcuts. Advanced commands always return JSON.",
    disable_help_subcommand = true
)]
struct Cli {
    /// Private state directory. Default is per-user.
    #[arg(long, global = true)]
    data: Option<PathBuf>,
    /// Return structured JSON for the human shortcuts.
    #[arg(long, global = true)]
    json: bool,
    #[command(subcommand)]
    action: Command,
}

#[derive(Subcommand)]
enum Command {
    #[command(flatten)]
    Easy(easy::Shortcut),
    #[cfg(not(any(target_os = "android", feature = "router")))]
    #[command(flatten)]
    Host(host::Operation),
    // Limited rpcd facade. Always reads parameters from stdin after awactl
    // has dropped privileges. Do not expose the general request interface.
    #[cfg(target_os = "linux")]
    #[command(hide = true)]
    Luci { method: String },
    #[cfg(target_os = "linux")]
    #[command(hide = true)]
    RouterPlan {
        #[arg(long)]
        id: String,
        #[arg(long)]
        approve: Option<String>,
        #[arg(long, requires = "approve")]
        check_only: bool,
        #[arg(long)]
        lan_only: bool,
    },
    /// Run one foreground TUN worker with the exact arguments returned by network-plan.
    Adapter(crate::adapter::Args),
    /// Download a stable GitHub asset to a new file, verify its SHA-256 and stop.
    Download {
        #[arg(long)]
        out: PathBuf,
        /// Package, e.g. android-arm64.apk or linux-x64.pkg.tar.zst. Defaults to this platform.
        #[arg(long)]
        target: Option<String>,
    },
    /// Initialize an isolated helper profile and display its public pinned card.
    #[cfg(not(target_os = "android"))]
    HelperInit {
        #[arg(long)]
        endpoint: SocketAddr,
    },
    /// Address-only rendezvous. Give a comma-separated explicit list of allowed public device IDs.
    #[cfg(not(target_os = "android"))]
    Helper(crate::helper::server::Options),
    /// Initialize a fresh local key and profile in an empty directory.
    Init {
        #[arg(long)]
        name: String,
    },
    /// Export mappings and policy references, without keys or trust. Keep this file private.
    RoutesExport {
        #[arg(long)]
        out: PathBuf,
    },
    /// Import disabled mappings into a stopped, enrolled agent with no routes.
    RoutesImport {
        #[arg(long)]
        file: PathBuf,
        #[arg(long)]
        sha256: String,
    },
    /// Start the persistent agent. Run separately from the UI.
    Run {
        /// Initialize only if no state exists and the directory is empty.
        #[arg(long)]
        init_name: Option<String>,
        #[arg(long,value_enum,default_value_t=Mode::Auto)]
        mode: Mode,
        /// Auto uses CUBIC, with delay-based control while sending Moonlight video.
        #[arg(long,value_enum,default_value_t=Congestion::Auto)]
        congestion: Congestion,
        /// By default reuse the previous auto-assigned port if free. 0 asks
        /// the OS for fresh ports. 1024..65535 requests a fixed port.
        #[arg(long)]
        udp_port: Option<u16>,
        /// Also advertise an assigned local IP for direct connectivity.
        #[arg(long, value_delimiter = ',')]
        advertise: Vec<IpAddr>,
        /// Opt into loopback-only web management on this port.
        #[arg(long)]
        web: Option<u16>,
        /// Published AwAUI WASM wwwroot, outside the private data directory.
        #[arg(long)]
        web_root: Option<PathBuf>,
    },
    /// Inspect an invitation without sending it over the network.
    Inspect {
        #[arg(long)]
        file: PathBuf,
    },
    /// Redeem a private invite file. Compare the server's instance fingerprint first.
    Join {
        #[arg(long)]
        file: PathBuf,
        #[arg(long)]
        fingerprint: String,
        /// Override the display name sent to the controller.
        #[arg(long)]
        name: Option<String>,
    },
    /// Request a personal membership. Read the device account password on standard input.
    Login {
        #[arg(long, conflicts_with = "file", required_unless_present = "file")]
        center: Option<String>,
        #[arg(long)]
        file: Option<PathBuf>,
        #[arg(long)]
        account: String,
        #[arg(long)]
        name: Option<String>,
        #[arg(long, required = true)]
        password_stdin: bool,
    },
    /// Move an already approved device to the personal network. Read its 8-digit code from stdin.
    Transfer {
        #[arg(long, required = true)]
        code_stdin: bool,
    },
    /// Save a 10-minute independent invitation, or refresh a known peer's address hints.
    PairExport {
        #[arg(long)]
        out: PathBuf,
        #[arg(long)]
        days: Option<u8>,
        #[arg(long)]
        peer: Option<String>,
        #[arg(long, value_delimiter = ',')]
        fixed: Vec<SocketAddr>,
    },
    /// Check a signed pair document and display its transcript fingerprint.
    PairInspect {
        #[arg(long)]
        file: PathBuf,
    },
    /// Verify the fingerprint out of band. Importing an offer requires a path for the reply.
    PairImport {
        #[arg(long)]
        file: PathBuf,
        #[arg(long)]
        fingerprint: String,
        #[arg(long)]
        out: Option<PathBuf>,
        #[arg(long, value_delimiter = ',')]
        fixed: Vec<SocketAddr>,
    },
    #[command(flatten)]
    Api(Action),
}

async fn signals(shutdown: CancellationToken) {
    #[cfg(unix)]
    {
        if let Ok(mut term) =
            tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate())
        {
            tokio::select! {_=tokio::signal::ctrl_c()=>{},_=term.recv()=>{},_=shutdown.cancelled()=>return}
            shutdown.cancel();
            return;
        }
    }
    if tokio::signal::ctrl_c().await.is_ok() {
        shutdown.cancel();
    }
}

#[cfg(not(target_os = "android"))]
pub(crate) fn show_helper(
    info: &Value,
    terminal: bool,
    png: Option<&std::path::Path>,
) -> Result<()> {
    let card = info["card"].as_str().context("invalid_helper")?;
    if terminal || png.is_some() {
        qr::emit(&qr::pack(card)?, png)?;
    }
    println!(
        "Helper / 辅助节点   {}",
        info["endpoint"].as_str().unwrap_or_default()
    );
    println!(
        "Fingerprint / 节点指纹   {}",
        info["fingerprint"].as_str().unwrap_or_default()
    );
    println!("{card}");
    Ok(())
}

fn invite(path: &std::path::Path) -> Result<Invitation> {
    easy::invitation(&qr::read(path).context("invalid_invite")?)
}

async fn wait_stopped(root: &std::path::Path) -> Result<()> {
    // A stop is acknowledged before the server drops its control endpoint.
    // Both the endpoint and the profile lock must be free before a subsequent
    // start can safely assume ownership, including during an in-place upgrade.
    let ipc = root.join(store::IPC);
    let deadline = tokio::time::Instant::now() + Duration::from_secs(8);
    loop {
        if !ipc.try_exists()? && Store::lock(root.to_owned(), false).is_ok() {
            return Ok(());
        }
        ensure!(
            tokio::time::Instant::now() < deadline,
            "service_stop_failed"
        );
        tokio::time::sleep(Duration::from_millis(40)).await;
    }
}

async fn dispatch(cli: Cli, shutdown: Option<CancellationToken>) -> Result<Option<Value>> {
    if let Command::Inspect { file } = cli.action {
        let invite = invite(&file)?;
        let fp = invite.fingerprint()?;
        crate::identity::https(&invite.endpoint)?;
        return Ok(Some(
            json!({"ok":true,"data":{"endpoint":invite.endpoint,"instance":fp,"expires":invite.expires}}),
        ));
    }
    #[cfg(target_os = "linux")]
    if let Command::RouterPlan {
        id,
        approve,
        check_only,
        lan_only,
    } = cli.action
    {
        let plan = easy::network::router_plan(&id, lan_only)?;
        let Some(pin) = approve else {
            if cli.json {
                return Ok(Some(
                    json!({"ok":true,"data":{"review":plan.review,"hash":plan.hash}}),
                ));
            }
            write_response(
                std::io::stdout().lock(),
                format_args!("{}review={}", plan.review, plan.hash),
            )?;
            return Ok(None);
        };
        ensure!(plan.hash == pin, "config_changed");
        if check_only {
            return Ok(None);
        }
        let stop = shutdown.unwrap_or_default();
        tokio::spawn(signals(stop.clone()));
        crate::adapter::run(plan.worker, stop).await?;
        return Ok(None);
    }
    if let Command::Adapter(args) = cli.action {
        let native = shutdown.is_some();
        let stop = shutdown.unwrap_or_default();
        if !native {
            tokio::spawn(signals(stop.clone()));
        }
        crate::adapter::run(args, stop).await?;
        return Ok(None);
    }
    let root = match cli.data {
        Some(path) => path,
        None => store::default_path()?,
    };
    let mut dest = None;
    let read_pair = |file: PathBuf| qr::read(&file);
    let action = match cli.action {
        Command::Download { out, target } => {
            let data = tokio::time::timeout(
                Duration::from_secs(900),
                crate::updates::download(&out, target),
            )
            .await
            .context("update_timeout")??;
            return Ok(Some(json!({"ok":true,"data":data})));
        }
        Command::Easy(cmd) => {
            #[cfg(not(any(target_os = "android", feature = "router")))]
            let review = !cli.json
                && matches!(
                    cmd,
                    easy::Shortcut::Start { .. }
                        | easy::Shortcut::Auth { .. }
                        | easy::Shortcut::Scan { send: true, .. }
                        | easy::Shortcut::Scan { apply: true, .. }
                        | easy::Shortcut::Pair { .. }
                        | easy::Shortcut::PairWait {}
                        | easy::Shortcut::Reply { .. }
                        | easy::Shortcut::Accept { .. }
                        | easy::Shortcut::Share { .. }
                        | easy::Shortcut::Use { .. }
                );
            let running = easy::run(&root, cmd, cli.json);
            let result = if let Some(stop) = shutdown {
                tokio::select! {
                    value=running=>value?,
                    _=stop.cancelled()=>return Ok(None)
                }
            } else {
                running.await?
            };
            #[cfg(not(any(target_os = "android", feature = "router")))]
            if review {
                host::after_change(&root, false).await;
            }
            return Ok(result);
        }
        #[cfg(not(any(target_os = "android", feature = "router")))]
        Command::Host(op) => return host::execute(&root, op, cli.json).await,
        #[cfg(target_os = "linux")]
        Command::Luci { method } => {
            let reply = easy::luci::invoke(&root, &method)
                .await
                .unwrap_or_else(|e| json!({"ok": false, "error":reason(&e)}));
            return Ok(Some(reply));
        }
        Command::Transfer { code_stdin } => {
            use std::io::Read;
            ensure!(code_stdin, "invalid_request");
            let mut raw = zeroize::Zeroizing::new(String::new());
            std::io::stdin().take(16).read_to_string(&mut raw)?;
            Action::Transfer {
                code: raw.trim().replace(' ', ""),
                if_match: None,
            }
        }
        Command::Login {
            center,
            file,
            account,
            name,
            password_stdin,
        } => {
            use std::io::Read;
            ensure!(password_stdin, "invalid_request");
            let center = if let Some(file) = file {
                read_pair(file)?
            } else {
                center.context("invalid_endpoint")?
            };
            let mut raw = zeroize::Zeroizing::new(String::new());
            std::io::stdin().take(514).read_to_string(&mut raw)?;
            let password = raw.trim_end_matches(['\r', '\n']).to_string();
            Action::Login {
                center,
                account,
                name,
                password,
            }
        }
        Command::PairInspect { file } => {
            return Ok(Some(
                json!({"ok":true,"data":crate::pairing::inspect(&read_pair(file)?)?}),
            ));
        }
        Command::PairExport {
            out,
            peer,
            days,
            fixed,
        } => {
            dest = Some(out);
            Action::PairExport {
                days,
                peer,
                fixed,
                auto_reply: false,
            }
        }
        Command::PairImport {
            file,
            fingerprint,
            out,
            fixed,
        } => {
            let document = read_pair(file)?;
            let offer = crate::pairing::inspect(&document)?["kind"] == "offer";
            ensure!(offer == out.is_some(), "invalid_request");
            dest = out;
            Action::PairImport {
                document,
                fingerprint,
                fixed,
            }
        }
        Command::RoutesExport { out } => {
            let data = crate::routes::export(&root, &out)?;
            return Ok(Some(json!({"ok":true, "data":data})));
        }
        Command::RoutesImport { file, sha256 } => {
            let store = Store::lock(root, false)?;
            let data = crate::routes::import(&store, &file, &sha256)?;
            return Ok(Some(json!({"ok":true, "data":data})));
        }
        #[cfg(not(target_os = "android"))]
        Command::HelperInit { endpoint } => {
            return Ok(Some(
                json!({"ok":true,"data":crate::helper::server::init(root,endpoint)?}),
            ));
        }
        #[cfg(not(target_os = "android"))]
        Command::Helper(options) => {
            let native = shutdown.is_some();
            let stop = shutdown.unwrap_or_default();
            if !native {
                tokio::spawn(signals(stop.clone()));
            }
            crate::helper::server::serve(root, options, stop).await?;
            return Ok(None);
        }
        Command::Init { name } => {
            let store = Store::lock(root, true)?;
            let profile = store.init(name)?;
            return Ok(Some(
                json!({"ok":true,"data":{"name":profile.name,"id":profile.id}}),
            ));
        }
        Command::Run { .. } => unreachable!(),
        Command::Join {
            file,
            fingerprint,
            name,
        } => Action::Join {
            invite: invite(&file)?,
            fingerprint,
            name,
        },
        Command::Api(cmd) => cmd,
        #[cfg(target_os = "linux")]
        Command::RouterPlan { .. } => unreachable!(),
        Command::Inspect { .. } | Command::Adapter(_) => unreachable!(),
    };
    let mut file = if let Some(path) = dest.as_ref() {
        ensure!(!path.try_exists()?, "file_exists");
        let parent = path
            .parent()
            .filter(|d| !d.as_os_str().is_empty())
            .unwrap_or(std::path::Path::new("."));
        Some(tempfile::NamedTempFile::new_in(parent).context("save_failed")?)
    } else {
        None
    };
    let mut reply = easy::request(&root, &action).await?;
    if reply["ok"] == true && matches!(action, Action::Stop {}) {
        wait_stopped(&root).await?;
    }
    // IPC acknowledges before the old listener is torn down. Shell users
    // should be able to issue their next command as soon as this one returns.
    if reply["ok"] == true && reply["data"]["pending"] == true {
        let (previous, target) = match &action {
            Action::SwitchNetwork {
                fingerprint,
                network,
                ..
            } => (fingerprint, Some(network)),
            Action::Reset { fingerprint, .. } => (fingerprint, None),
            _ => return Ok(Some(reply)),
        };
        reply = tokio::time::timeout(Duration::from_secs(15), async {
            loop {
                tokio::time::sleep(Duration::from_millis(100)).await;
                let Ok(status) = local::request(&root, &Action::Status {}).await else {
                    continue;
                };
                let state = &status["data"];
                if status["ok"] != true || state["id"].as_str().is_none_or(|id| id == previous) {
                    continue;
                }
                let applied = match target {
                    Some(kind) => state["networkKind"] == json!(kind),
                    None => state["networkSeparated"] == false && state["phase"] == "unpaired",
                };
                ensure!(applied, "config_changed");
                break Ok::<_, anyhow::Error>(json!({"ok":true, "data":{
                    "pending":false, "id":state["id"], "networkKind":state["networkKind"],
                    "phase":state["phase"]
                }}));
            }
        })
        .await
        .context("restart_pending")??;
    }
    if reply["ok"] == true
        && let (Some(out), Some(mut file)) = (dest, file.take())
    {
        use std::io::Write;
        let doc = reply["data"]
            .as_object_mut()
            .context("invalid_pair")?
            .remove("document")
            .context("invalid_pair")?;
        file.write_all(doc.as_str().context("invalid_pair")?.as_bytes())?;
        file.as_file().sync_all()?;
        file.persist_noclobber(out).context("save_failed")?;
    }
    #[cfg(not(any(target_os = "android", feature = "router")))]
    if !cli.json
        && reply["ok"] == true
        && matches!(
            &action,
            Action::Paths { .. }
                | Action::PairExport { .. }
                | Action::Connect { .. }
                | Action::Attach { .. }
                | Action::Enable { .. }
                | Action::Login { .. }
                | Action::Join { .. }
                | Action::PairImport { .. }
                | Action::PairFinish { .. }
                | Action::SwitchNetwork { .. }
        )
    {
        host::after_change(
            &root,
            matches!(
                &action,
                Action::Paths { .. } | Action::Login { .. } | Action::Join { .. }
            ),
        )
        .await;
    }
    Ok(Some(reply))
}

// The host and file lock live across profile changes. Each generation gets
// a fresh runtime, IPC token, listeners, TLS identity and traffic counters.
fn serve(
    cli: Cli,
    shutdown: Option<CancellationToken>,
    builder: &mut tokio::runtime::Builder,
) -> Result<Option<Value>> {
    let root = match cli.data {
        Some(path) => path,
        None => store::default_path()?,
    };
    let Command::Run {
        init_name,
        mode,
        congestion,
        udp_port,
        web,
        web_root,
        advertise,
    } = cli.action
    else {
        unreachable!()
    };
    ensure!(!matches!(udp_port, Some(1..=1023)), "invalid_request");
    ensure!(advertise.len() <= 4, "invalid_request");
    for ip in &advertise {
        ensure!(
            !ip.is_unspecified()
                && !ip.is_multicast()
                && std::net::UdpSocket::bind(SocketAddr::new(*ip, 0)).is_ok(),
            "invalid_request"
        );
    }
    ensure!(root.is_dir() || init_name.is_some(), "not_initialized");
    let mut store = Store::lock(root, init_name.is_some())?;
    let web = web.map(|port| SocketAddr::from(([127, 0, 0, 1], port)));
    let web_root = web_root
        .or_else(|| {
            let exe = std::env::current_exe().ok()?;
            let base = exe.parent()?;
            #[cfg(target_os = "macos")]
            if base.ends_with("Contents/Helpers") {
                let path = base.parent()?.join("Resources/wwwroot");
                return path.join("index.html").is_file().then_some(path);
            }
            [base.join("wwwroot"), base.join("../web/wwwroot")]
                .into_iter()
                .find(|path| path.join("index.html").is_file())
        })
        .map(|folder| local::safe_root(&store.root, &folder))
        .transpose()?;
    let mut options = Options {
        mode,
        congestion,
        udp_port,
        web,
        web_root,
        advertise,
    };
    let native = shutdown.is_some();
    let parent = shutdown.unwrap_or_default();
    loop {
        let profile = if let Some(fresh) = store.finish_reset()? {
            local::clear_stale_ipc(&store)?;
            options.web = None;
            fresh
        } else if store.path(store::PROFILE).try_exists()? {
            local::clear_stale_ipc(&store)?;
            store.load()?
        } else {
            store.init(init_name.clone().context("not_initialized")?)?
        };
        if parent.is_cancelled() {
            return Ok(None);
        }
        let runtime = builder.build()?;
        let node = Engine::new(store, profile, options.clone(), parent.child_token())?;
        let result = runtime.block_on(async {
            if !native {
                tokio::spawn(signals(parent.clone()));
            }
            let result = local::run(node.clone()).await;
            node.shutdown.cancel();
            result
        });
        // No detached listener, adapter or blocking file writer from the
        // previous network can outlive this point.
        drop(runtime);
        result?;
        if node.reopen.get().is_none() {
            return Ok(None);
        }
        store = node.store.reopen()?;
        options.web = None;
    }
}

pub fn run(args: impl IntoIterator<Item = String>, context: Option<&crate::RunContext>) -> i32 {
    let shutdown = context.map(|ctx| ctx.0.clone());
    if shutdown
        .as_ref()
        .is_some_and(CancellationToken::is_cancelled)
    {
        return 0;
    }
    let mut args = args.into_iter().collect::<Vec<_>>();
    if args.len() == 2 && matches!(args[1].as_str(), "-h" | "help") {
        println!("{}", easy::GUIDE);
        #[cfg(not(any(target_os = "android", feature = "router")))]
        println!("{}", host::GUIDE);
        return 0;
    }
    // Keep scripts and redirected invocations noninteractive. A profile
    // selected with only --data should still get the same terminal menu.
    let mut i = 1;
    let mut machine = false;
    while i < args.len() {
        match args[i].as_str() {
            "--data" if i + 1 < args.len() => i += 2,
            "--json" => {
                machine = true;
                i += 1;
            }
            flag if flag.starts_with("--data=") => i += 1,
            _ => break,
        }
    }
    if i == args.len() {
        args.push(
            if !machine && easy::interactive() {
                "menu"
            } else {
                "ls"
            }
            .into(),
        );
    }
    let cli = match Cli::try_parse_from(args) {
        Ok(c) => c,
        Err(e) if e.exit_code() == 0 => {
            let _ = e.print();
            return 0;
        }
        Err(_) => {
            eprintln!(
                "{}",
                json!({"ok":false,"error":"invalid_request","help":"awaconnect --help"})
            );
            return 2;
        }
    };
    #[cfg(target_os = "android")]
    let cli = {
        let mut cli = cli;
        if let Command::Adapter(args) = &mut cli.action {
            args.vpn = context.and_then(|ctx| ctx.1.get().copied());
        }
        cli
    };
    #[cfg(not(any(target_os = "android", feature = "router")))]
    if let Command::Host(host::Operation::ApplySystem { ref ticket }) = cli.action {
        return host::apply_admin(ticket);
    }
    #[cfg(all(windows, not(feature = "router")))]
    if let Command::Host(host::Operation::ServiceMain {}) = cli.action {
        return host::service_main(cli.data);
    }

    let human = matches!(cli.action,Command::Easy(ref cmd) if !matches!(cmd,easy::Shortcut::Request{}))
        && !cli.json;
    #[cfg(not(any(target_os = "android", feature = "router")))]
    let human = human || (!cli.json && matches!(cli.action, Command::Host(_)));
    let threads = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(2)
        .clamp(
            1,
            if cfg!(target_pointer_width = "32") {
                2
            } else {
                4
            },
        );
    let mut builder = if matches!(cli.action, Command::Run { .. }) {
        let mut b = tokio::runtime::Builder::new_multi_thread();
        b.worker_threads(threads);
        b
    } else {
        tokio::runtime::Builder::new_current_thread()
    };
    builder
        .enable_all()
        .thread_name("awa-io")
        .max_blocking_threads(8);
    let result = if matches!(cli.action, Command::Run { .. }) {
        serve(cli, shutdown, &mut builder)
    } else {
        let Ok(runtime) = builder.build() else {
            return 1;
        };
        runtime.block_on(dispatch(cli, shutdown))
    };
    match result {
        Ok(Some(reply)) => {
            #[cfg(target_os = "linux")]
            if write_response(std::io::stdout().lock(), &reply).is_err() {
                return 1;
            }
            #[cfg(not(target_os = "linux"))]
            println!("{reply}");
            if reply["ok"] == true { 0 } else { 1 }
        }
        Ok(None) => 0,
        Err(err) => {
            let code = reason(&err);
            if human {
                eprintln!("{code} · {}", easy::hint(code));
            } else {
                eprintln!("{}", json!({"ok":false,"error":code}));
            }
            // The Android UI cannot query IPC if its identity failed to load.
            // Pass only a coarse failure category to the local service.
            #[cfg(target_os = "android")]
            if matches!(code, "keystore_unavailable" | "identity_changed") {
                return 3;
            }
            1
        }
    }
}

#[test]
fn every_command_parses() {
    use clap::CommandFactory;
    Cli::command().debug_assert();
}
