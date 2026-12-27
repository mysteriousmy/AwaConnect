//! Windows boot and login integration. SCM holds the service logon secret.
//! The agent and UI continue to share the same user-scoped DPAPI identity.
use super::*;
use std::{
    ffi::c_void,
    fs, mem,
    os::windows::fs::MetadataExt,
    ptr::{null, null_mut},
    sync::{
        OnceLock,
        atomic::{AtomicPtr, Ordering},
    },
};
use tokio_util::sync::CancellationToken;
use windows_sys::Win32::{
    Foundation::{
        CloseHandle, ERROR_CANCELLED, ERROR_FILE_NOT_FOUND, ERROR_SERVICE_DOES_NOT_EXIST,
        ERROR_SERVICE_LOGON_FAILED, ERROR_SUCCESS, GetLastError, LocalFree, WAIT_OBJECT_0,
    },
    Security::{
        Authentication::Identity::{
            GetUserNameExW, LSA_OBJECT_ATTRIBUTES, LSA_UNICODE_STRING, LsaAddAccountRights,
            LsaClose, LsaOpenPolicy, NameSamCompatible, POLICY_CREATE_ACCOUNT, POLICY_LOOKUP_NAMES,
        },
        Authorization::ConvertStringSidToSidW,
        Credentials::*,
    },
    Storage::FileSystem::{DELETE, FILE_ATTRIBUTE_REPARSE_POINT},
    System::{
        Registry::*,
        Services::*,
        SystemInformation::GetSystemDirectoryW,
        Threading::{GetExitCodeProcess, INFINITE, WaitForSingleObject},
    },
    UI::Shell::{
        CSIDL_PROGRAM_FILES, IsUserAnAdmin, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW,
        SHGetFolderPathW, ShellExecuteExW,
    },
};
use zeroize::Zeroizing;

fn w(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
fn decode(buf: &[u16]) -> Result<String> {
    Ok(String::from_utf16(
        &buf[..buf
            .iter()
            .position(|&v| v == 0)
            .context("invalid_response")?],
    )?)
}
pub(super) fn account() -> Result<String> {
    Ok(crate::windows::user_sid()?)
}
pub(super) fn authorize(p: &Profile) -> Result<()> {
    // Reject over-the-shoulder elevation as a different account. The SID
    // controls the registration name, logon, IPC and per-user data key.
    ensure!(
        unsafe { IsUserAnAdmin() } != 0 && account()? == p.account,
        "permission_denied"
    );
    quoted(&p.root)?;
    Ok(())
}
fn quoted(path: &Path) -> Result<String> {
    let raw = validate_path(path)?;
    ensure!(
        !raw.contains('"') && !raw.ends_with(['\\', '/']) && !raw.starts_with(r"\\"),
        "unsafe_path"
    );
    Ok(format!("\"{raw}\""))
}
pub(super) fn ps() -> Result<Command> {
    let mut buf = [0u16; 512];
    // SAFETY: the system directory is obtained from Windows, never from PATH.
    let n = unsafe { GetSystemDirectoryW(buf.as_mut_ptr(), buf.len() as u32) } as usize;
    ensure!(n > 0 && n < buf.len(), "not_supported");
    let dir = PathBuf::from(decode(&buf)?);
    let file = dir.join(r"WindowsPowerShell\v1.0\powershell.exe");
    let mut cmd = command(validate_path(&file)?);
    cmd.current_dir(&dir).env_remove("PSModulePath").args([
        "-NoLogo",
        "-NoProfile",
        "-NonInteractive",
        "-Command",
    ]);
    Ok(cmd)
}
pub(super) fn elevate(ticket: &str, _terminal: bool) -> Result<i32> {
    // SAFETY: all buffers live through the synchronous launch. The sole user
    // argument is an encoded, length-bounded ticket, never a shell command.
    unsafe {
        if IsUserAnAdmin() != 0 {
            return Ok(apply_admin(ticket));
        }
        let path = w(validate_path(&executable()?)?);
        let args = w(&format!("apply-system {ticket}"));
        let verb = w("runas");
        let mut start = SHELLEXECUTEINFOW {
            cbSize: mem::size_of::<SHELLEXECUTEINFOW>() as u32,
            fMask: SEE_MASK_NOCLOSEPROCESS,
            lpFile: path.as_ptr(),
            lpVerb: verb.as_ptr(),
            lpParameters: args.as_ptr(),
            nShow: 0,
            ..Default::default()
        };
        ensure!(
            ShellExecuteExW(&mut start) != 0 && !start.hProcess.is_null(),
            "permission_denied"
        );
        let mut result = 1;
        let ok = WaitForSingleObject(start.hProcess, INFINITE) == WAIT_OBJECT_0
            && GetExitCodeProcess(start.hProcess, &mut result) != 0;
        CloseHandle(start.hProcess);
        ensure!(ok, "system_command_failed");
        Ok(result as i32)
    }
}

const RUN: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
fn reg(key: HKEY, path: &str, name: &str) -> Result<Option<String>> {
    let mut buf = vec![0u16; 8192];
    let mut size = (buf.len() * 2) as u32;
    // SAFETY: only read a bounded REG_SZ value, never expand an environment reference.
    let result = unsafe {
        RegGetValueW(
            key,
            w(path).as_ptr(),
            w(name).as_ptr(),
            RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ | RRF_NOEXPAND,
            null_mut(),
            buf.as_mut_ptr().cast(),
            &mut size,
        )
    };
    if result == ERROR_FILE_NOT_FOUND {
        return Ok(None);
    }
    ensure!(result == ERROR_SUCCESS, "service_conflict");
    Ok(Some(decode(&buf)?))
}
fn login_entry(p: &Profile, gui: bool) -> Result<String> {
    let exe = if gui {
        desktop().context("desktop_missing")?
    } else {
        executable()?
    };
    let entry = format!(
        "{}{} --data {}",
        quoted(&exe)?,
        if gui { "" } else { " run" },
        quoted(&p.root)?
    );
    ensure!(entry.encode_utf16().count() < 260, "unsafe_path");
    Ok(entry)
}
fn login_status(p: &Profile) -> Result<Login> {
    let Some(entry) = reg(HKEY_CURRENT_USER, RUN, &p.service_name())? else {
        return Ok(Login::Off);
    };
    if login_entry(p, false).is_ok_and(|s| s == entry) {
        return Ok(Login::Agent);
    }
    if login_entry(p, true).is_ok_and(|s| s == entry) {
        return Ok(Login::Desktop);
    }
    Ok(Login::Conflict)
}
pub(super) fn login(p: &Profile, change: Option<Login>) -> Result<Login> {
    let current = login_status(p).unwrap_or(Login::Unavailable);
    let Some(next) = change else {
        return Ok(current);
    };
    ensure!(
        !matches!(current, Login::Conflict | Login::Unavailable),
        "login_conflict"
    );
    let key = w(RUN);
    let name = w(&p.service_name());
    // SAFETY: all strings are nul terminated. No machine-wide Run value is written.
    unsafe {
        if next == Login::Off {
            if current != Login::Off {
                ensure!(
                    RegDeleteKeyValueW(HKEY_CURRENT_USER, key.as_ptr(), name.as_ptr()) == 0,
                    "login_unavailable"
                );
            }
        } else {
            let data = w(&login_entry(p, next == Login::Desktop)?);
            ensure!(
                RegSetKeyValueW(
                    HKEY_CURRENT_USER,
                    key.as_ptr(),
                    name.as_ptr(),
                    REG_SZ,
                    data.as_ptr().cast(),
                    (data.len() * 2) as u32
                ) == 0,
                "login_unavailable"
            );
        }
    }
    login_status(p)
}

fn sam() -> Result<String> {
    let mut name = [0u16; 512];
    let mut size = name.len() as u32;
    // SAFETY: Windows receives a bounded buffer for the token's account name.
    ensure!(
        unsafe { GetUserNameExW(NameSamCompatible, name.as_mut_ptr(), &mut size) },
        "service_credentials"
    );
    decode(&name)
}
fn logon_secret(user: &str) -> Result<Zeroizing<Vec<u16>>> {
    let title = w("AwaConnect");
    let message = w(
        "Use the current Windows account password for this boot service.\n输入当前 Windows 账号密码以注册系统服务。",
    );
    let info = CREDUI_INFOW {
        cbSize: mem::size_of::<CREDUI_INFOW>() as u32,
        pszCaptionText: title.as_ptr(),
        pszMessageText: message.as_ptr(),
        ..Default::default()
    };
    let mut name = w(user);
    name.resize(514, 0);
    let mut password = Zeroizing::new(vec![0u16; 256]);
    let mut save = 0;
    // SAFETY: private output buffers stay live and are never converted to
    // Strings or logged. Only SCM may retain service logon information.
    let code = unsafe {
        CredUIPromptForCredentialsW(
            &info,
            title.as_ptr(),
            null(),
            0,
            name.as_mut_ptr(),
            name.len() as u32,
            password.as_mut_ptr(),
            password.len() as u32,
            &mut save,
            CREDUI_FLAGS_DO_NOT_PERSIST
                | CREDUI_FLAGS_GENERIC_CREDENTIALS
                | CREDUI_FLAGS_ALWAYS_SHOW_UI
                | CREDUI_FLAGS_EXCLUDE_CERTIFICATES
                | CREDUI_FLAGS_KEEP_USERNAME,
        )
    };
    ensure!(code != ERROR_CANCELLED, "cancelled");
    ensure!(
        code == ERROR_SUCCESS && decode(&name)? == user && password[0] != 0,
        "service_credentials"
    );
    Ok(password)
}
fn permit_logon(p: &Profile) -> Result<()> {
    let mut attr = LSA_OBJECT_ATTRIBUTES::default();
    let mut policy = 0isize;
    let mut sid = null_mut();
    let mut name = w("SeServiceLogonRight");
    let right = LSA_UNICODE_STRING {
        Length: ((name.len() - 1) * 2) as u16,
        MaximumLength: (name.len() * 2) as u16,
        Buffer: name.as_mut_ptr(),
    };
    // SAFETY: p.account has just been verified against our own token. The
    // right is account-wide, not removed on uninstall as other services may
    // also need it. No group membership or other privileges are modified.
    unsafe {
        ensure!(
            LsaOpenPolicy(
                null(),
                &mut attr,
                (POLICY_CREATE_ACCOUNT | POLICY_LOOKUP_NAMES) as u32,
                &mut policy
            ) == 0,
            "service_logon_failed"
        );
        let allowed = ConvertStringSidToSidW(w(&p.account).as_ptr(), &mut sid) != 0
            && LsaAddAccountRights(policy, sid, &right, 1) == 0;
        if !sid.is_null() {
            LocalFree(sid);
        }
        LsaClose(policy);
        ensure!(allowed, "service_logon_failed");
    }
    Ok(())
}

pub(super) fn service_executable(p: &Profile) -> Result<PathBuf> {
    let mut folder = [0u16; 260];
    // SAFETY: SHGetFolderPathW requires a MAX_PATH-sized buffer.
    ensure!(
        unsafe {
            SHGetFolderPathW(
                null_mut(),
                CSIDL_PROGRAM_FILES as i32,
                null_mut(),
                0,
                folder.as_mut_ptr(),
            )
        } == 0,
        "service_unavailable"
    );
    Ok(PathBuf::from(decode(&folder)?)
        .join(format!("AwaConnect.Service.{}", p.tag()))
        .join("awaconnect.exe"))
}
fn service_cmd(p: &Profile) -> Result<String> {
    Ok(format!(
        "{} --data {} service-main",
        quoted(&service_executable(p)?)?,
        quoted(&p.root)?
    ))
}
struct Sc(SC_HANDLE);
impl Drop for Sc {
    fn drop(&mut self) {
        // SAFETY: each Sc wraps a single owned non-null service handle.
        unsafe {
            CloseServiceHandle(self.0);
        }
    }
}
impl Sc {
    fn manager(create: bool) -> Result<Self> {
        let access = SC_MANAGER_CONNECT | if create { SC_MANAGER_CREATE_SERVICE } else { 0 };
        let sc = unsafe { OpenSCManagerW(null(), null(), access) };
        ensure!(!sc.is_null(), "permission_denied");
        Ok(Self(sc))
    }
    fn open(&self, p: &Profile, desired: u32) -> Result<Option<Self>> {
        let sc = unsafe { OpenServiceW(self.0, w(&p.service_name()).as_ptr(), desired) };
        if sc.is_null() {
            ensure!(
                unsafe { GetLastError() } == ERROR_SERVICE_DOES_NOT_EXIST,
                "service_conflict"
            );
            Ok(None)
        } else {
            Ok(Some(Self(sc)))
        }
    }
    fn state(&self) -> Result<u32> {
        let mut status = SERVICE_STATUS::default();
        ensure!(
            unsafe { QueryServiceStatus(self.0, &mut status) } != 0,
            "service_unavailable"
        );
        Ok(status.dwCurrentState)
    }
    fn start(&self) -> Result<()> {
        if self.state()? == SERVICE_RUNNING {
            return Ok(());
        }
        if unsafe { StartServiceW(self.0, 0, null()) } == 0 {
            ensure!(
                unsafe { GetLastError() } != ERROR_SERVICE_LOGON_FAILED,
                "service_logon_failed"
            );
            bail!("service_start_failed");
        }
        for _ in 0..180 {
            match self.state()? {
                SERVICE_RUNNING => return Ok(()),
                SERVICE_STOPPED => break,
                _ => std::thread::sleep(Duration::from_millis(100)),
            }
        }
        bail!("service_start_failed")
    }
    fn stop(&self) -> Result<()> {
        let current = self.state()?;
        if current == SERVICE_STOPPED {
            return Ok(());
        }
        if current != SERVICE_STOP_PENDING {
            let mut result = SERVICE_STATUS::default();
            ensure!(
                unsafe { ControlService(self.0, SERVICE_CONTROL_STOP, &mut result) } != 0,
                "service_stop_failed"
            );
        }
        for _ in 0..150 {
            if self.state()? == SERVICE_STOPPED {
                return Ok(());
            }
            std::thread::sleep(Duration::from_millis(100));
        }
        bail!("service_stop_failed")
    }
    fn remove(&self) -> Result<()> {
        ensure!(unsafe { DeleteService(self.0) } != 0, "service_stop_failed");
        Ok(())
    }
}

fn display(p: &Profile) -> String {
    format!("AwaConnect · {} ({})", p.tag(), env!("CARGO_PKG_VERSION"))
}
fn owned(p: &Profile) -> Result<bool> {
    let key = format!(r"SYSTEM\CurrentControlSet\Services\{}", p.service_name());
    let image = reg(HKEY_LOCAL_MACHINE, &key, "ImagePath")?;
    let owner = reg(HKEY_LOCAL_MACHINE, &key, "ObjectName")?.unwrap_or_default();
    let sam = sam()?;
    let same = owner.eq_ignore_ascii_case(&sam)
        || sam
            .split_once('\\')
            .is_some_and(|(_, user)| owner.eq_ignore_ascii_case(&format!(r".\{user}")));
    Ok(same && image.as_deref() == Some(service_cmd(p)?.as_str()))
}
pub(super) fn service(p: &Profile) -> Result<Service> {
    let mut status = Service {
        supported: true,
        ..Default::default()
    };
    let Ok(manager) = Sc::manager(false) else {
        return Ok(Service::default());
    };
    match manager.open(p, SERVICE_QUERY_STATUS) {
        Ok(None) => (),
        Ok(Some(sc)) if owned(p).unwrap_or(false) => {
            status.installed = true;
            status.running = matches!(sc.state()?, SERVICE_RUNNING | SERVICE_START_PENDING);
            let key = format!(r"SYSTEM\CurrentControlSet\Services\{}", p.service_name());
            status.outdated = reg(HKEY_LOCAL_MACHINE, &key, "DisplayName")?.as_deref()
                != Some(display(p).as_str())
                || !service_executable(p)?.is_file();
        }
        _ => status.conflict = true,
    }
    Ok(status)
}

fn directory(p: &Path) -> Result<()> {
    let md = p.symlink_metadata().context("unsafe_path")?;
    ensure!(
        md.is_dir() && md.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
        "unsafe_path"
    );
    Ok(())
}
// Stage into a fresh private child of Program Files. Never place a service
// executable in a login user's writable installation directory.
fn stage_service(p: &Profile) -> Result<tempfile::TempDir> {
    let file = service_executable(p)?;
    let root = file
        .parent()
        .and_then(Path::parent)
        .context("unsafe_path")?;
    directory(root)?;
    let stage = tempfile::Builder::new()
        .prefix("AwaConnect.stage.")
        .tempdir_in(root)?;
    let exe = executable()?;
    copy_file(&exe, &stage.path().join("awaconnect.exe"))?;
    let base = exe.parent().context("unsafe_path")?;
    for src in [base.join("wwwroot"), base.join("../web/wwwroot")] {
        if src.join("index.html").is_file() {
            copy_web(&src, &stage.path().join("wwwroot"), 0)?;
            break;
        }
    }
    Ok(stage)
}
fn copy_file(src: &Path, dst: &Path) -> Result<()> {
    let meta = src.symlink_metadata()?;
    ensure!(
        meta.is_file()
            && meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0
            && meta.len() <= 256 * 1024 * 1024,
        "unsafe_path"
    );
    let mut from = fs::File::open(src)?;
    ensure!(crate::windows::single_link(&from), "unsafe_path");
    let mut to = fs::File::create_new(dst)?;
    io::copy(&mut from, &mut to)?;
    to.sync_all()?;
    Ok(())
}
fn copy_web(src: &Path, dst: &Path, depth: u8) -> Result<()> {
    ensure!(depth < 12, "unsafe_path");
    directory(src)?;
    fs::create_dir(dst)?;
    for entry in fs::read_dir(src)? {
        let entry = entry?;
        let to = dst.join(entry.file_name());
        if entry.file_type()?.is_dir() {
            copy_web(&entry.path(), &to, depth + 1)?;
        } else {
            copy_file(&entry.path(), &to)?;
        }
    }
    Ok(())
}

const ADMIN_ACCESS: u32 =
    SERVICE_QUERY_STATUS | SERVICE_START | SERVICE_STOP | SERVICE_CHANGE_CONFIG | DELETE;
fn register(
    p: &Profile,
    manager: &Sc,
    previous: Option<Sc>,
    user: &str,
    password: &[u16],
) -> Result<Sc> {
    let path = w(&service_cmd(p)?);
    let user = w(user);
    let title = w(&display(p));
    // SAFETY: SCM copies the password during the call. No secret is put in
    // the command line, environment, registry values, or program files.
    let sc = unsafe {
        if let Some(sc) = previous {
            ensure!(
                ChangeServiceConfigW(
                    sc.0,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_AUTO_START,
                    SERVICE_ERROR_NORMAL,
                    path.as_ptr(),
                    null(),
                    null_mut(),
                    null(),
                    user.as_ptr(),
                    password.as_ptr(),
                    title.as_ptr()
                ) != 0,
                "service_install_failed"
            );
            sc
        } else {
            let sc = CreateServiceW(
                manager.0,
                w(&p.service_name()).as_ptr(),
                title.as_ptr(),
                ADMIN_ACCESS,
                SERVICE_WIN32_OWN_PROCESS,
                SERVICE_AUTO_START,
                SERVICE_ERROR_NORMAL,
                path.as_ptr(),
                null(),
                null_mut(),
                null(),
                user.as_ptr(),
                password.as_ptr(),
            );
            ensure!(!sc.is_null(), "service_install_failed");
            Sc(sc)
        }
    };
    let mut actions = [
        SC_ACTION {
            Type: SC_ACTION_RESTART,
            Delay: 5000,
        },
        SC_ACTION {
            Type: SC_ACTION_RESTART,
            Delay: 15000,
        },
        SC_ACTION {
            Type: SC_ACTION_NONE,
            Delay: 0,
        },
    ];
    let recovery = SERVICE_FAILURE_ACTIONSW {
        dwResetPeriod: 900,
        cActions: actions.len() as u32,
        lpsaActions: actions.as_mut_ptr(),
        ..Default::default()
    };
    // This optional recovery policy is bounded. A normal stop never restarts the service.
    unsafe {
        ChangeServiceConfig2W(
            sc.0,
            SERVICE_CONFIG_FAILURE_ACTIONS,
            std::ptr::from_ref(&recovery).cast(),
        );
    }
    Ok(sc)
}
pub(super) fn manage(p: &Profile, op: ServiceAction, activate: bool) -> Result<()> {
    use ServiceAction::*;
    let manager = Sc::manager(op == Install)?;
    let previous = manager.open(p, ADMIN_ACCESS)?;
    let file = service_executable(p)?;
    let folder = file.parent().context("unsafe_path")?;
    let upgrade = previous.is_some();
    if upgrade {
        ensure!(owned(p)?, "service_conflict");
        if folder.try_exists()? {
            directory(folder)?
        }
    }
    if op != Install {
        let sc = previous.context("service_unavailable")?;
        return match op {
            Start => sc.start(),
            Stop => sc.stop(),
            Uninstall => {
                sc.stop()?;
                sc.remove()?;
                drop(sc);
                if folder.try_exists()? {
                    // Remove only the application-owned files, leaving any
                    // unrelated additions alone.
                    if file.try_exists()? {
                        fs::remove_file(&file)?;
                    }
                    let web = folder.join("wwwroot");
                    if web.try_exists()? {
                        directory(&web)?;
                        fs::remove_dir_all(web)?;
                    }
                    let _ = fs::remove_dir(folder);
                }
                Ok(())
            }
            _ => bail!("invalid_request"),
        };
    }
    ensure!(upgrade || !folder.try_exists()?, "service_conflict");
    let stage = stage_service(p)?;
    let backup = tempfile::Builder::new()
        .prefix("AwaConnect.previous.")
        .tempdir_in(folder.parent().context("unsafe_path")?)?;
    let previous_path = backup.path().join("service");
    let user = sam()?;
    let password = logon_secret(&user)?;
    permit_logon(p)?;
    let running = previous
        .as_ref()
        .is_some_and(|sc| sc.state().is_ok_and(|state| state == SERVICE_RUNNING));
    let result = (|| -> Result<()> {
        if let Some(sc) = &previous {
            sc.stop()?;
            if folder.try_exists()? {
                fs::rename(folder, &previous_path)?;
            }
        }
        fs::rename(stage.path(), folder)?;
        let sc = register(p, &manager, previous, &user, &password)?;
        drop(password);
        if activate && let Err(err) = sc.start() {
            if !upgrade {
                let _ = sc.remove();
            }
            return Err(err);
        }
        Ok(())
    })();
    if result.is_err() {
        if !stage.path().exists() {
            let _ = fs::rename(folder, stage.path());
        }
        if previous_path.exists() && fs::rename(&previous_path, folder).is_err() {
            // Do not delete the last recoverable binary on a filesystem failure.
            let _ = backup.keep();
        }
        if running && let Ok(Some(sc)) = manager.open(p, ADMIN_ACCESS) {
            let _ = sc.start();
        }
    }
    result
}

struct Boot {
    data: String,
    name: Vec<u16>,
    cancel: CancellationToken,
    handle: AtomicPtr<c_void>,
}
static BOOT: OnceLock<Boot> = OnceLock::new();
impl Boot {
    fn notify(&self, state: u32, code: u32) {
        let handle = self.handle.load(Ordering::Acquire);
        if handle.is_null() {
            return;
        }
        let pending = matches!(state, SERVICE_START_PENDING | SERVICE_STOP_PENDING);
        let status = SERVICE_STATUS {
            dwServiceType: SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState: state,
            dwControlsAccepted: if state == SERVICE_RUNNING {
                SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN
            } else {
                0
            },
            dwWin32ExitCode: code,
            dwCheckPoint: u32::from(pending),
            dwWaitHint: if pending { 18000 } else { 0 },
            ..Default::default()
        };
        // SAFETY: the SCM handle remains valid through the final stopped notification.
        unsafe {
            SetServiceStatus(handle, &status);
        }
    }
}
pub(crate) fn service_ready() {
    if let Some(boot) = BOOT.get()
        && !boot.cancel.is_cancelled()
    {
        boot.notify(SERVICE_RUNNING, 0);
    }
}
unsafe extern "system" fn control(
    event: u32,
    _kind: u32,
    _event: *mut c_void,
    _ctx: *mut c_void,
) -> u32 {
    if let Some(boot) = BOOT.get()
        && matches!(event, SERVICE_CONTROL_STOP | SERVICE_CONTROL_SHUTDOWN)
        && !boot.cancel.is_cancelled()
    {
        boot.notify(SERVICE_STOP_PENDING, 0);
        boot.cancel.cancel();
    }
    0
}
unsafe extern "system" fn entry(_argc: u32, _argv: *mut *mut u16) {
    let Some(boot) = BOOT.get() else { return };
    // SAFETY: the dispatcher owns the callbacks and the static strings outlive them.
    let handle =
        unsafe { RegisterServiceCtrlHandlerExW(boot.name.as_ptr(), Some(control), null()) };
    if handle.is_null() {
        return;
    }
    boot.handle.store(handle, Ordering::Release);
    boot.notify(SERVICE_START_PENDING, 0);
    let code = std::panic::catch_unwind(|| {
        crate::cli::run(
            [
                "awaconnect".into(),
                "--data".into(),
                boot.data.clone(),
                "run".into(),
            ],
            Some(&crate::RunContext(boot.cancel.clone())),
        )
    })
    .unwrap_or(1);
    boot.notify(SERVICE_STOPPED, code as u32);
    boot.handle.store(null_mut(), Ordering::Release);
}
pub(in crate::cli) fn service_main(data: Option<PathBuf>) -> i32 {
    let Ok(p) = data
        .as_deref()
        .context("unsafe_path")
        .and_then(Profile::detect)
    else {
        return 2;
    };
    let mut name = w(&p.service_name());
    if BOOT
        .set(Boot {
            data: p.root.to_string_lossy().into_owned(),
            name: name.clone(),
            cancel: CancellationToken::new(),
            handle: AtomicPtr::new(null_mut()),
        })
        .is_err()
    {
        return 2;
    }
    let table = [
        SERVICE_TABLE_ENTRYW {
            lpServiceName: name.as_mut_ptr(),
            lpServiceProc: Some(entry),
        },
        SERVICE_TABLE_ENTRYW::default(),
    ];
    // SAFETY: the final null entry terminates the table. The call blocks for the service lifetime.
    if unsafe { StartServiceCtrlDispatcherW(table.as_ptr()) } == 0 {
        1
    } else {
        0
    }
}
