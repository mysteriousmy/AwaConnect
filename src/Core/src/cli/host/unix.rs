//! The service manager always runs the *agent* as the profile owner. Only
//! registration and approved firewall edits use an administrator process.
use super::*;
use std::{
    fs,
    os::unix::fs::{MetadataExt, PermissionsExt},
};

#[cfg(target_os = "macos")]
const MAC: bool = true;
#[cfg(not(target_os = "macos"))]
const MAC: bool = false;

pub(super) fn account() -> Result<String> {
    // SAFETY: geteuid takes no arguments.
    Ok(unsafe { libc::geteuid() }.to_string())
}

pub(super) fn authorize(p: &Profile) -> Result<()> {
    ensure!(account()? == "0", "permission_denied");
    let uid = p.account.parse::<u32>().context("permission_denied")?;
    ensure!(
        uid.to_string() == p.account && uid != u32::MAX,
        "permission_denied"
    );
    // A direct invocation by root has no unprivileged caller. Polkit and sudo
    // supply a separate, authenticated original UID.
    if let Some(owner) = std::env::var_os("PKEXEC_UID").or_else(|| std::env::var_os("SUDO_UID")) {
        ensure!(
            owner == p.account.as_str() || owner == "0",
            "permission_denied"
        );
    }
    Ok(())
}

pub(super) fn elevate(ticket: &str, terminal: bool) -> Result<i32> {
    if account()? == "0" {
        return Ok(apply_admin(ticket));
    }
    let exe = executable()?;
    let mut c = if io::stdin().is_terminal() && Path::new("/usr/bin/sudo").exists() {
        let mut cmd = Command::new("/usr/bin/sudo");
        cmd.arg("--");
        cmd
    } else if MAC {
        let mut cmd = Command::new("/usr/bin/osascript");
        cmd.args([
            "-e",
            r#"on run argv
set c to quoted form of item 1 of argv & " apply-system " & quoted form of item 2 of argv
try
    do shell script c with administrator privileges
    return "0"
on error msg number n
    return n as text
end try
end run"#,
            "--",
        ])
        .arg(exe)
        .arg(ticket);
        return capture(&mut cmd)?.parse().context("permission_denied");
    } else if Path::new("/usr/bin/pkexec").is_file() {
        Command::new("/usr/bin/pkexec")
    } else if terminal && Path::new("/usr/bin/doas").is_file() {
        Command::new("/usr/bin/doas")
    } else {
        bail!("permission_denied")
    };
    Ok(c.arg(exe)
        .arg("apply-system")
        .arg(ticket)
        .stdout(Stdio::null())
        .status()
        .context("permission_denied")?
        .code()
        .unwrap_or(1))
}

fn systemctl() -> Option<&'static str> {
    ["/usr/bin/systemctl", "/bin/systemctl"]
        .into_iter()
        .find(|p| Path::new(p).is_file())
}
fn home() -> Result<PathBuf> {
    std::env::var_os("HOME")
        .map(PathBuf::from)
        .filter(|p| p.is_absolute())
        .context("login_unavailable")
}
fn config() -> Result<PathBuf> {
    match std::env::var_os("XDG_CONFIG_HOME")
        .map(PathBuf::from)
        .filter(|p| p.is_absolute())
    {
        Some(p) => Ok(p),
        None => Ok(home()?.join(".config")),
    }
}
fn read(path: &Path, marker: &str, system: bool) -> Result<Option<String>> {
    match path.symlink_metadata() {
        Ok(m) => {
            ensure!(
                m.is_file() && m.nlink() == 1 && m.len() <= 32768,
                "service_conflict"
            );
            ensure!(
                !system || m.uid() == 0 && m.mode() & 0o022 == 0,
                "service_conflict"
            );
            let text = fs::read_to_string(path)?;
            ensure!(
                text.lines().take(6).any(|l| l == marker),
                "service_conflict"
            );
            Ok(Some(text))
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.into()),
    }
}

pub(super) fn write_atomic(path: &Path, text: &str, mode: u32) -> Result<()> {
    let mut tmp = tempfile::NamedTempFile::new_in(path.parent().context("unsafe_path")?)?;
    tmp.write_all(text.as_bytes())?;
    tmp.as_file()
        .set_permissions(fs::Permissions::from_mode(mode))?;
    tmp.as_file().sync_all()?;
    tmp.persist(path)?;
    Ok(())
}
fn restore(path: &Path, old: Option<&str>, mode: u32) {
    if let Some(value) = old {
        let _ = write_atomic(path, value, mode);
    } else {
        let _ = fs::remove_file(path);
    }
}

fn xml(v: &str) -> String {
    v.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}
fn unit_arg(v: &str) -> String {
    format!(
        "\"{}\"",
        v.replace('\\', "\\\\")
            .replace('"', "\\\"")
            .replace('%', "%%")
            .replace('$', "$$")
    )
}
fn desktop_arg(v: &str) -> String {
    // The desktop-entry key is unescaped before Exec quoting is parsed.
    let mut out = String::from("\"");
    for ch in v.chars() {
        match ch {
            '%' => out.push_str("%%"),
            '\\' => out.push_str(r"\\\\"),
            '$' | '"' | '`' => {
                out.push_str(r"\\");
                out.push(ch);
            }
            _ => out.push(ch),
        }
    }
    out.push('"');
    out
}
fn command_args(p: &Profile, gui: bool) -> Result<Vec<String>> {
    let exe = if gui {
        desktop().context("desktop_missing")?
    } else {
        executable()?
    };
    let mut args = vec![validate_path(&exe)?.to_owned()];
    if !gui {
        args.push("run".into());
    }
    args.push("--data".into());
    args.push(validate_path(&p.root)?.to_owned());
    Ok(args)
}
fn marker(p: &Profile, global: bool, gui: bool) -> String {
    let role = if global {
        "boot"
    } else if gui {
        "desktop"
    } else {
        "agent"
    };
    let text = format!("AwaConnect v1 {} {role}", p.tag());
    if MAC {
        format!("<!-- {text} -->")
    } else {
        format!("# {text}")
    }
}
fn label(p: &Profile, global: bool) -> String {
    format!(
        "org.awaconnect.{}.{}",
        if global { "service" } else { "login" },
        p.tag()
    )
}

fn plist(p: &Profile, args: &[String], user: Option<&str>, gui: bool) -> String {
    let head = marker(p, user.is_some(), gui);
    let name = label(p, user.is_some());
    let account = user
        .map(|s| format!("<key>UserName</key><string>{}</string>", xml(s)))
        .unwrap_or_default();
    let params = args
        .iter()
        .map(|s| format!("<string>{}</string>", xml(s)))
        .collect::<String>();
    let retry = if gui {
        ""
    } else {
        "<key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict><key>ThrottleInterval</key><integer>10</integer>"
    };
    format!(
        r#"<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
{head}
<plist version="1.0"><dict>
<key>Label</key><string>{name}</string>
<key>ProgramArguments</key><array>{params}</array>
{account}
<key>RunAtLoad</key><true/>
{retry}
<key>Umask</key><integer>63</integer>
<key>HardResourceLimits</key><dict><key>Core</key><integer>0</integer></dict>
</dict></plist>
"#
    )
}

fn unit(p: &Profile, args: &[String], global: bool) -> String {
    let header = marker(p, global, false);
    let owner = if global {
        format!("User={}\n", p.account)
    } else {
        String::new()
    };
    let exec = args
        .iter()
        .map(|s| unit_arg(s))
        .collect::<Vec<_>>()
        .join(" ");
    let target = if global {
        "multi-user.target"
    } else {
        "default.target"
    };
    format!(
        r#"{header}
# Version {}
[Unit]
Description=AwaConnect device service
After=network.target
StartLimitIntervalSec=90
StartLimitBurst=4

[Service]
{owner}Type=simple
ExecStart={exec}
Restart=on-failure
RestartSec=5
TimeoutStopSec=15
NoNewPrivileges=yes
UMask=0077
LimitCORE=0
StandardOutput=null
Environment=DOTNET_EnableDiagnostics=0

[Install]
WantedBy={target}
"#,
        env!("CARGO_PKG_VERSION")
    )
}
fn desktop_entry(p: &Profile, args: &[String], gui: bool) -> String {
    let exec = args
        .iter()
        .map(|s| desktop_arg(s))
        .collect::<Vec<_>>()
        .join(" ");
    format!(
        "{}\n[Desktop Entry]\nType=Application\nName=AwaConnect\nExec={exec}\nTerminal=false\nX-GNOME-Autostart-enabled=true\n",
        marker(p, false, gui)
    )
}

fn service_file(p: &Profile) -> PathBuf {
    if MAC {
        Path::new("/Library/LaunchDaemons").join(format!("{}.plist", label(p, true)))
    } else {
        Path::new("/etc/systemd/system").join(format!("{}.service", p.service_name()))
    }
}
fn service_text(p: &Profile) -> Result<String> {
    let args = command_args(p, false)?;
    if MAC {
        let user = capture(command("/usr/bin/id").args(["-nu", &p.account]))?;
        ensure!(
            !user.is_empty() && !user.contains(['\n', '\r']),
            "service_unavailable"
        );
        Ok(plist(p, &args, Some(&user), false))
    } else {
        Ok(unit(p, &args, true))
    }
}
fn running(p: &Profile) -> bool {
    let status = if MAC {
        command("/bin/launchctl")
            .args(["print", &format!("system/{}", label(p, true))])
            .stdout(Stdio::piped())
            .output()
            .map(|o| {
                o.status.success() && String::from_utf8_lossy(&o.stdout).contains("state = running")
            })
    } else if let Some(cmd) = systemctl() {
        command(cmd)
            .args(["is-active", "--quiet", &p.service_name()])
            .status()
            .map(|s| s.success())
    } else {
        return false;
    };
    status.unwrap_or(false)
}
pub(super) fn service(p: &Profile) -> Result<Service> {
    let mut s = Service {
        supported: if MAC {
            Path::new("/bin/launchctl").is_file()
        } else {
            systemctl().is_some() && Path::new("/run/systemd/system").is_dir()
        },
        ..Default::default()
    };
    match read(&service_file(p), &marker(p, true, false), true) {
        Ok(Some(content)) => {
            s.installed = true;
            s.running = running(p);
            s.outdated = content != service_text(p)?;
        }
        Err(_) => s.conflict = true,
        _ => {}
    }
    Ok(s)
}

fn launch(p: &Profile, path: &Path, op: ServiceAction, activate: bool) -> Result<()> {
    use ServiceAction::*;
    let file = validate_path(path)?;
    let job = format!("system/{}", label(p, true));
    let loaded = command("/bin/launchctl")
        .args(["print", &job])
        .status()?
        .success();
    let run = |args: &[&str]| check(command("/bin/launchctl").args(args));
    if matches!(op, Stop | Uninstall | Install) && loaded {
        run(&["bootout", &job]).context("service_stop_failed")?;
    }
    if op == Install && activate || op == Start {
        if op == Start && loaded {
            run(&["kickstart", &job])
        } else {
            run(&["bootstrap", "system", file])
        }
        .context("service_start_failed")?;
    }
    Ok(())
}

fn systemd(p: &Profile, op: ServiceAction, activate: bool) -> Result<()> {
    use ServiceAction::*;
    let id = format!("{}.service", p.service_name());
    let bin = systemctl().context("service_unavailable")?;
    let ctl = |args: &[&str]| check(command(bin).args(args));
    match op {
        Install => {
            ctl(&["daemon-reload"])?;
            ctl(&["enable", &id])?;
            if activate {
                ctl(&["restart", &id]).context("service_start_failed")?;
            }
        }
        Start => ctl(&["start", &id]).context("service_start_failed")?,
        Stop => ctl(&["stop", &id]).context("service_stop_failed")?,
        Uninstall => ctl(&["disable", "--now", &id])?,
        Status => bail!("invalid_request"),
    }
    Ok(())
}

pub(super) fn manage(p: &Profile, op: ServiceAction, activate: bool) -> Result<()> {
    use ServiceAction::*;
    let path = service_file(p);
    let old = read(&path, &marker(p, true, false), true)?;
    ensure!(op == Install || old.is_some(), "service_unavailable");
    if op == Install {
        // Never write to the account's profile as the administrator. Check
        // owner by metadata and leave initialization to the caller.
        let uid = p.account.parse::<u32>()?;
        for file in [&p.root, &p.root.join(store::PROFILE)] {
            let meta = file.symlink_metadata()?;
            ensure!(
                meta.uid() == uid && !meta.is_symlink() && meta.mode() & 0o077 == 0,
                "unsafe_path"
            );
        }
        let parent = path.parent().context("unsafe_path")?;
        let md = parent.symlink_metadata()?;
        ensure!(
            md.is_dir() && md.uid() == 0 && md.mode() & 0o022 == 0,
            "unsafe_path"
        );
        write_atomic(&path, &service_text(p)?, 0o644).context("service_install_failed")?;
    }
    let result = if MAC {
        launch(p, &path, op, activate)
    } else {
        systemd(p, op, activate)
    };
    if op == Install && result.is_err() {
        if old.is_none() && !MAC {
            let _ = systemd(p, Uninstall, false);
        }
        restore(&path, old.as_deref(), 0o644);
        if let Some(bin) = systemctl() {
            let _ = command(bin).arg("daemon-reload").status();
        }
        if old.is_some() && activate {
            if MAC {
                let _ = launch(p, &path, Start, true);
            } else {
                let _ = systemd(p, Start, true);
            }
        }
    }
    result?;
    if op == Uninstall {
        fs::remove_file(&path)?;
        if !MAC {
            check(command(systemctl().context("service_unavailable")?).arg("daemon-reload"))?;
        }
    }
    Ok(())
}

fn login_path(p: &Profile, gui: bool) -> Result<(PathBuf, bool)> {
    if MAC {
        return Ok((
            home()?
                .join("Library/LaunchAgents")
                .join(format!("{}.plist", label(p, false))),
            false,
        ));
    }
    let user = !gui && systemctl().is_some() && Path::new("/run/systemd/system").is_dir();
    let config = config()?;
    let dir = if user { "systemd/user" } else { "autostart" };
    let ext = if user { "service" } else { "desktop" };
    Ok((
        config
            .join(dir)
            .join(format!("{}-login.{ext}", p.service_name())),
        user,
    ))
}
fn current_login(p: &Profile) -> Result<Login> {
    let mut found = Login::Off;
    for gui in [false, true] {
        let (path, _) = login_path(p, gui)?;
        if !path.try_exists()? && !path.is_symlink() {
            continue;
        }
        if read(&path, &marker(p, false, gui), false).is_ok_and(|v| v.is_some()) {
            if found != Login::Off {
                return Ok(Login::Conflict);
            }
            found = if gui { Login::Desktop } else { Login::Agent };
        } else if login_path(p, !gui)?.0 != path
            || read(&path, &marker(p, false, !gui), false).is_err()
        {
            return Ok(Login::Conflict);
        }
    }
    Ok(found)
}

fn set_login_file(p: &Profile, kind: Login, on: bool) -> Result<()> {
    let gui = kind == Login::Desktop;
    let (path, user) = login_path(p, gui)?;
    let old = read(&path, &marker(p, false, gui), false)?;
    if on {
        let args = command_args(p, gui)?;
        let text = if MAC {
            plist(p, &args, None, gui)
        } else if user {
            unit(p, &args, false)
        } else {
            desktop_entry(p, &args, gui)
        };
        fs::create_dir_all(path.parent().context("unsafe_path")?)?;
        write_atomic(&path, &text, if MAC { 0o644 } else { 0o600 })?;
    }
    if user {
        let bin = systemctl().context("login_unavailable")?;
        let name = path.file_name().context("unsafe_path")?;
        // Enabling a user unit writes a link for the next login. It must
        // neither take over an existing session nor depend on an active bus.
        if check(
            command(bin)
                .args([
                    "--user",
                    "--no-reload",
                    if on { "enable" } else { "disable" },
                ])
                .arg(name),
        )
        .is_err()
        {
            if on {
                restore(&path, old.as_deref(), 0o600)
            }
            bail!("login_unavailable");
        }
        let _ = command(bin).args(["--user", "daemon-reload"]).status();
    }
    if !on && old.is_some() {
        fs::remove_file(path)?;
    }
    Ok(())
}
pub(super) fn login(p: &Profile, change: Option<Login>) -> Result<Login> {
    let current = match current_login(p) {
        Ok(v) => v,
        Err(_) if change.is_none() => return Ok(Login::Unavailable),
        Err(e) => return Err(e),
    };
    let Some(next) = change else {
        return Ok(current);
    };
    ensure!(current != Login::Conflict, "login_conflict");
    if current != next && current != Login::Off {
        set_login_file(p, current, false)?;
    }
    if next != Login::Off
        && let Err(e) = set_login_file(p, next, true)
    {
        if current != Login::Off && current != next {
            let _ = set_login_file(p, current, true);
        }
        return Err(e);
    }
    current_login(p)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> Profile {
        Profile {
            account: "1000".into(),
            root: PathBuf::from("/home/xyz/a b%u$X & <more>"),
        }
    }
    #[test]
    fn keep_path_metacharacters_literal() {
        let p = fixture();
        let args = vec![
            "/opt/app launch".into(),
            "run".into(),
            "--data".into(),
            validate_path(&p.root).unwrap().into(),
        ];
        let service = unit(&p, &args, true);
        assert!(service.contains("User=1000\nType=simple"));
        assert!(service.contains("a b%%u$$X & <more>"));
        assert!(service.contains("WantedBy=multi-user.target"));
        assert!(!unit(&p, &args, false).contains("User="));
        let agent = plist(&p, &args, Some("alice"), false);
        assert!(agent.contains("<key>UserName</key><string>alice</string>"));
        assert!(agent.contains("a b%u$X &amp; &lt;more&gt;"));
        assert!(desktop_entry(&p, &args, true).contains(r"a b%%u\\$X"));
        assert!(validate_path(Path::new("/tmp/safe\nExecStart=/tmp/bad")).is_err());
    }
    #[test]
    fn never_overwrite_unrelated_registrations() {
        let tmp = tempfile::tempdir().unwrap();
        let dest = tmp.path().join("login");
        let other = tmp.path().join("other");
        fs::write(&other, "unrelated").unwrap();
        assert!(read(&other, "test", false).is_err());
        std::os::unix::fs::symlink(&other, &dest).unwrap();
        assert!(read(&dest, "unrelated", false).is_err());
    }
}
