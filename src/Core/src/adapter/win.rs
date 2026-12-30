//! Wintun 0.14.1 via its public ABI only. The driver is loaded exclusively
//! by the elevated, local adapter process. No permanent IP configuration.
use super::Plan;
use anyhow::{Context, Result, ensure};
use std::{
    ffi::c_void,
    io::Read,
    net::{Ipv4Addr, Ipv6Addr},
    os::windows::{ffi::OsStrExt, fs::OpenOptionsExt},
    ptr,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    thread,
};
use windows_sys::Win32::{
    Foundation::{
        ERROR_BUFFER_OVERFLOW, ERROR_NO_MORE_ITEMS, FreeLibrary, GetLastError, HANDLE, HMODULE,
        WAIT_OBJECT_0, WAIT_TIMEOUT,
    },
    NetworkManagement::{IpHelper::*, Ndis::NET_LUID_LH},
    Networking::WinSock::{
        AF_INET, AF_INET6, IpDadStatePreferred, SOCKADDR_IN, SOCKADDR_IN6, SOCKADDR_INET,
    },
    System::{
        LibraryLoader::{
            GetModuleHandleW, GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
        },
        Threading::WaitForSingleObject,
    },
};
type Create = unsafe extern "system" fn(*const u16, *const u16, *const c_void) -> HANDLE;
type Close = unsafe extern "system" fn(HANDLE);
type Luid = unsafe extern "system" fn(HANDLE, *mut NET_LUID_LH);
type Start = unsafe extern "system" fn(HANDLE, u32) -> HANDLE;
type Event = unsafe extern "system" fn(HANDLE) -> HANDLE;
type Receive = unsafe extern "system" fn(HANDLE, *mut u32) -> *const u8;
type Release = unsafe extern "system" fn(HANDLE, *const u8);
type Allocate = unsafe extern "system" fn(HANDLE, u32) -> *mut u8;
type SendPacket = unsafe extern "system" fn(HANDLE, *mut u8);
struct Module(HMODULE);
impl Drop for Module {
    fn drop(&mut self) {
        // SAFETY: All function pointers and active handles are released first.
        unsafe {
            FreeLibrary(self.0);
        }
    }
}
// Wintun delay-loads dependencies itself, outside the executable's Win7
// compatibility shims. Check the native loader capability before loading it.
// See LoadLibraryExW, "Searching for DLLs and Dependencies".
pub(super) fn supports_secure_loader() -> bool {
    // SAFETY: kernel32 is already loaded for the lifetime of the process.
    // The handle is borrowed and the export is only tested for presence.
    unsafe {
        let kernel = GetModuleHandleW(windows_sys::core::w!("kernel32.dll"));
        !kernel.is_null() && GetProcAddress(kernel, c"AddDllDirectory".as_ptr().cast()).is_some()
    }
}

fn module() -> Result<Module> {
    ensure!(supports_secure_loader(), "windows_update_required");
    #[cfg(target_arch = "aarch64")]
    let expected = "f7ba89005544be9d85231a9e0d5f23b2d15b3311667e2dad0debd344918a3f80";
    #[cfg(target_arch = "x86_64")]
    let expected = "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce";
    let dll = std::env::current_exe()?
        .with_file_name("wintun.dll")
        .canonicalize()
        .context("driver_missing")?;
    let file = std::fs::OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(&dll)
        .context("driver_missing")?;
    let mut bytes = Vec::new();
    (&file).take(512 * 1024).read_to_end(&mut bytes)?;
    ensure!(crate::model::digest(&bytes) == expected, "driver_missing");
    let path: Vec<u16> = dll.as_os_str().encode_wide().chain(Some(0)).collect();
    // SAFETY: pinned DLL at an absolute path is exclusively held against
    // replacement. Dependency lookup is restricted to the system directory.
    let module =
        unsafe { LoadLibraryExW(path.as_ptr(), ptr::null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32) };
    ensure!(!module.is_null(), "driver_missing");
    Ok(Module(module))
}
fn sockaddr(ip: Ipv4Addr) -> SOCKADDR_INET {
    let mut v4 = SOCKADDR_IN {
        sin_family: AF_INET,
        ..Default::default()
    };
    v4.sin_addr.S_un.S_addr = u32::from_ne_bytes(ip.octets());
    SOCKADDR_INET { Ipv4: v4 }
}
fn sockaddr6(ip: Ipv6Addr) -> SOCKADDR_INET {
    let mut v6 = SOCKADDR_IN6 {
        sin6_family: AF_INET6,
        ..Default::default()
    };
    v6.sin6_addr.u.Byte = ip.octets();
    SOCKADDR_INET { Ipv6: v6 }
}
fn inspect(plan: &Plan) -> Result<()> {
    inspect_family(plan, AF_INET)?;
    if plan.network.kind.dual() {
        inspect_family(plan, AF_INET6)?;
    }
    Ok(())
}
pub(super) fn ipv4_routes() -> Result<Vec<super::Prefix>> {
    let mut routes = Vec::new();
    inspect_family_with(AF_INET, |base, bits| {
        if let std::net::IpAddr::V4(v4) = base {
            routes.extend(super::Prefix::route(v4, bits));
        }
        false
    })?;
    Ok(routes)
}
fn inspect_family(plan: &Plan, family: u16) -> Result<()> {
    inspect_family_with(family, |base, bits| match base {
        std::net::IpAddr::V4(v4) => plan.overlaps(v4, bits),
        std::net::IpAddr::V6(v6) => plan.overlaps6(v6, bits),
    })
}
fn inspect_family_with(
    family: u16,
    mut overlaps: impl FnMut(std::net::IpAddr, u8) -> bool,
) -> Result<()> {
    let mut table = ptr::null_mut();
    // SAFETY: the requested family selects the union arm. Windows owns NumEntries
    // consecutive rows until FreeMibTable.
    unsafe {
        ensure!(
            GetIpForwardTable2(family, &mut table) == 0 && !table.is_null(),
            "adapter_denied"
        );
        let rows = std::slice::from_raw_parts(
            ptr::addr_of!((*table).Table).cast::<MIB_IPFORWARD_ROW2>(),
            (*table).NumEntries as usize,
        );
        let conflict = rows.iter().any(|row| {
            let p = row.DestinationPrefix;
            if family == AF_INET6 {
                return overlaps(
                    Ipv6Addr::from(p.Prefix.Ipv6.sin6_addr.u.Byte).into(),
                    p.PrefixLength,
                );
            }
            overlaps(
                Ipv4Addr::from(p.Prefix.Ipv4.sin_addr.S_un.S_addr.to_ne_bytes()).into(),
                p.PrefixLength,
            )
        });
        FreeMibTable(table.cast());
        ensure!(!conflict, "subnet_overlap");
    }
    Ok(())
}
fn configure(luid: NET_LUID_LH, plans: &[Plan], remove: Option<&Plan>) -> Result<()> {
    // UPX resolves imports eagerly. Some Windows compatibility layers lack
    // these adapter-only exports. Ordinary forwarding must still start.
    // SAFETY: each ABI is checked against windows-sys. The system module
    // outlives the calls, which only modify our newly created interface.
    unsafe {
        let handle = LoadLibraryExW(
            windows_sys::core::w!("iphlpapi.dll"),
            ptr::null_mut(),
            LOAD_LIBRARY_SEARCH_SYSTEM32,
        );
        ensure!(!handle.is_null(), "adapter_unavailable");
        let library = Module(handle);
        macro_rules! ip_helper {
            ($name:ident, $arg:ty, $result:ty) => {{
                type Api = unsafe extern "system" fn($arg) -> $result;
                const _: Api = $name;
                let name = concat!(stringify!($name), "\0");
                let proc =
                    GetProcAddress(library.0, name.as_ptr()).context("adapter_unavailable")?;
                std::mem::transmute::<unsafe extern "system" fn() -> isize, Api>(proc)
            }};
        }
        // Resolve the entire set before making the first change.
        let set_interface = ip_helper!(SetIpInterfaceEntry, *mut MIB_IPINTERFACE_ROW, u32);
        let init_address = ip_helper!(
            InitializeUnicastIpAddressEntry,
            *mut MIB_UNICASTIPADDRESS_ROW,
            ()
        );
        let add_address = ip_helper!(
            CreateUnicastIpAddressEntry,
            *const MIB_UNICASTIPADDRESS_ROW,
            u32
        );
        let init_route = ip_helper!(InitializeIpForwardEntry, *mut MIB_IPFORWARD_ROW2, ());
        let add_route = ip_helper!(CreateIpForwardEntry2, *const MIB_IPFORWARD_ROW2, u32);
        if let Some(p) = remove {
            let del_route = ip_helper!(DeleteIpForwardEntry2, *const MIB_IPFORWARD_ROW2, u32);
            for (host, bits) in
                super::routes(std::slice::from_ref(p)).difference(&super::routes(plans))
            {
                let mut entry = MIB_IPFORWARD_ROW2::default();
                init_route(&mut entry);
                entry.InterfaceLuid = luid;
                entry.DestinationPrefix.Prefix = sockaddr(*host);
                entry.DestinationPrefix.PrefixLength = *bits;
                entry.NextHop = sockaddr(Ipv4Addr::UNSPECIFIED);
                ensure!(del_route(&entry) == 0, "adapter_denied");
            }
            for dst in p.routes6() {
                let mut entry = MIB_IPFORWARD_ROW2::default();
                init_route(&mut entry);
                entry.InterfaceLuid = luid;
                entry.DestinationPrefix.Prefix = sockaddr6(dst);
                entry.DestinationPrefix.PrefixLength = 128;
                entry.NextHop = sockaddr6(Ipv6Addr::UNSPECIFIED);
                ensure!(del_route(&entry) == 0, "adapter_denied");
            }
            if p.local6().is_some() && plans.iter().all(|p| p.local6().is_none()) {
                let del_addr = ip_helper!(
                    DeleteUnicastIpAddressEntry,
                    *const MIB_UNICASTIPADDRESS_ROW,
                    u32
                );
                let mut address = MIB_UNICASTIPADDRESS_ROW::default();
                init_address(&mut address);
                address.InterfaceLuid = luid;
                address.Address = sockaddr6(p.local6().context("invalid_network")?);
                ensure!(del_addr(&address) == 0, "adapter_denied");
            }
            return Ok(());
        }
        let configure_address = |family, addr, bits| -> Result<()> {
            let mut detail = MIB_IPINTERFACE_ROW {
                Family: family,
                InterfaceLuid: luid,
                ..Default::default()
            };
            ensure!(GetIpInterfaceEntry(&mut detail) == 0, "adapter_denied");
            detail.NlMtu = u32::from(Plan::mtu(plans));
            detail.SitePrefixLength = 0;
            detail.ForwardingEnabled = false;
            detail.DadTransmits = 0;
            ensure!(set_interface(&mut detail) == 0, "adapter_denied");
            let mut address = MIB_UNICASTIPADDRESS_ROW::default();
            init_address(&mut address);
            address.InterfaceLuid = luid;
            address.OnLinkPrefixLength = bits;
            address.DadState = IpDadStatePreferred;
            address.Address = addr;
            ensure!(add_address(&address) == 0, "adapter_denied");
            Ok(())
        };
        let prefix = plans[0].network.segment().map_or(32, |s| s.bits);
        configure_address(AF_INET, sockaddr(plans[0].local()), prefix)?;
        let route = |host, bits, gateway| -> Result<()> {
            let mut entry = MIB_IPFORWARD_ROW2::default();
            init_route(&mut entry);
            entry.InterfaceLuid = luid;
            entry.DestinationPrefix.Prefix = host;
            entry.DestinationPrefix.PrefixLength = bits;
            entry.NextHop = gateway;
            entry.Metric = 5;
            ensure!(add_route(&entry) == 0, "subnet_overlap");
            Ok(())
        };
        for (host, bits) in super::routes(plans) {
            route(sockaddr(host), bits, sockaddr(Ipv4Addr::UNSPECIFIED))?;
        }
        if let Some(local) = plans.iter().find_map(Plan::local6) {
            configure_address(AF_INET6, sockaddr6(local), 128)?;
            for dst in plans.iter().flat_map(Plan::routes6) {
                route(sockaddr6(dst), 128, sockaddr6(Ipv6Addr::UNSPECIFIED))?;
            }
        }
    }
    Ok(())
}
struct Handles {
    adapter: HANDLE,
    session: HANDLE,
    close: Close,
    end: Close,
    _module: Module,
}
impl Drop for Handles {
    fn drop(&mut self) {
        // SAFETY: worker joins before this runs. Closing this created adapter
        // also removes the interface-specific temporary IP addresses/routes.
        unsafe {
            if !self.session.is_null() {
                (self.end)(self.session);
            }
            (self.close)(self.adapter);
        }
    }
}
pub struct Device {
    luid: NET_LUID_LH,
    handles: Handles,
    allocate: Allocate,
    send: SendPacket,
    stop: Arc<AtomicBool>,
    reader: Option<thread::JoinHandle<()>>,
    queue: tokio::sync::Mutex<tokio::sync::mpsc::Receiver<Vec<u8>>>,
}
impl Drop for Device {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(worker) = self.reader.take() {
            let _ = worker.join();
        }
    }
}
pub fn create(plans: &[Plan]) -> Result<Device> {
    for p in plans {
        inspect(p)?;
    }
    let plan = &plans[0];
    let module = module()?;
    macro_rules! symbol {
        ($name:literal,$ty:ty) => {{
            let ptr = GetProcAddress(module.0, concat!($name, "\0").as_ptr())
                .context("driver_missing")?;
            std::mem::transmute::<unsafe extern "system" fn() -> isize, $ty>(ptr)
        }};
    }
    // SAFETY: all entry points use the Windows system calling convention
    // and the 0.14.1 header corresponding to the hash-checked architecture.
    unsafe {
        let create = symbol!("WintunCreateAdapter", Create);
        let close = symbol!("WintunCloseAdapter", Close);
        let end = symbol!("WintunEndSession", Close);
        let get_luid = symbol!("WintunGetAdapterLUID", Luid);
        let start = symbol!("WintunStartSession", Start);
        let event = symbol!("WintunGetReadWaitEvent", Event);
        let receive = symbol!("WintunReceivePacket", Receive);
        let release = symbol!("WintunReleaseReceivePacket", Release);
        let allocate = symbol!("WintunAllocateSendPacket", Allocate);
        let send = symbol!("WintunSendPacket", SendPacket);
        let name: Vec<u16> = format!("AwaConnect-{}\0", &plan.id[..10])
            .encode_utf16()
            .collect();
        let kind: Vec<u16> = "AwaConnect\0".encode_utf16().collect();
        let adapter = create(name.as_ptr(), kind.as_ptr(), ptr::null());
        ensure!(!adapter.is_null(), "adapter_denied");
        let mut handles = Handles {
            adapter,
            session: ptr::null_mut(),
            close,
            end,
            _module: module,
        };
        let mtu = u32::from(Plan::mtu(plans));
        let mut luid = NET_LUID_LH::default();
        get_luid(adapter, &mut luid);
        handles.session = start(adapter, 0x200000);
        ensure!(!handles.session.is_null(), "adapter_denied");
        configure(luid, plans, None)?;
        let (tx, rx) = tokio::sync::mpsc::channel(64);
        let stop = Arc::new(AtomicBool::new(false));
        let close = stop.clone();
        let session = handles.session as usize;
        // The ring API is thread-safe. No borrowed ring memory crosses
        // threads. The synchronous wait is bounded even during shutdown.
        let reader = thread::Builder::new()
            .name("awa-tun".into())
            .spawn(move || {
                let session = session as HANDLE;
                let wait = event(session);
                while !close.load(Ordering::Acquire) {
                    let mut n = 0;
                    let data = receive(session, &mut n);
                    if data.is_null() {
                        if GetLastError() != ERROR_NO_MORE_ITEMS
                            || !matches!(
                                WaitForSingleObject(wait, 100),
                                WAIT_OBJECT_0 | WAIT_TIMEOUT
                            )
                        {
                            break;
                        }
                        continue;
                    }
                    if n <= mtu
                        && let Ok(slot) = tx.try_reserve()
                    {
                        slot.send(std::slice::from_raw_parts(data, n as usize).to_vec());
                    }
                    release(session, data);
                }
            })?;
        Ok(Device {
            luid,
            handles,
            allocate,
            send,
            stop,
            reader: Some(reader),
            queue: tokio::sync::Mutex::new(rx),
        })
    }
}
impl Device {
    pub fn withdraw(&mut self, p: &Plan, others: &[Plan]) -> Result<()> {
        configure(self.luid, others, Some(p))
    }
    pub async fn read<'a>(&self, buf: &'a mut [u8]) -> Result<&'a [u8]> {
        let data = self
            .queue
            .lock()
            .await
            .recv()
            .await
            .context("adapter_unavailable")?;
        buf[..data.len()].copy_from_slice(&data);
        Ok(&buf[..data.len()])
    }
    pub async fn write(&self, frame: &mut [u8]) -> Result<()> {
        let body = &frame[4..];
        // SAFETY: copy at most the size just allocated. Send consumes the
        // packet and is never called again with this pointer.
        unsafe {
            let out = (self.allocate)(self.handles.session, body.len() as u32);
            if out.is_null() {
                ensure!(
                    GetLastError() == ERROR_BUFFER_OVERFLOW,
                    "adapter_unavailable"
                );
                return Ok(());
            }
            ptr::copy_nonoverlapping(body.as_ptr(), out, body.len());
            (self.send)(self.handles.session, out);
        }
        Ok(())
    }
}
