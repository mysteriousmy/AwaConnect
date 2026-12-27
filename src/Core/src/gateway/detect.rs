use super::{Ipv4Addr, Router, SocketAddr};
use crate::model::digest;
use std::net::{IpAddr, UdpSocket};

#[cfg(any(target_os = "linux", target_os = "android", target_os = "macos"))]
fn mac(text: &str) -> Option<[u8; 6]> {
    text.split(':')
        .map(|s| u8::from_str_radix(s, 16).ok())
        .collect::<Option<Vec<_>>>()?
        .try_into()
        .ok()
}
#[cfg(any(target_os = "linux", target_os = "android"))]
fn route() -> Option<(Ipv4Addr, [u8; 6])> {
    let routes = std::fs::read_to_string("/proc/net/route").ok()?;
    let (_, iface, gateway) = routes
        .lines()
        .filter_map(|l| {
            let cols: Vec<_> = l.split_whitespace().collect();
            if cols.len() < 8
                || cols[1] != "00000000"
                || cols[7] != "00000000"
                || u32::from_str_radix(cols[3], 16).ok()? & 3 != 3
            {
                return None;
            }
            let gw = Ipv4Addr::from(u32::from_str_radix(cols[2], 16).ok()?.to_ne_bytes());
            Some((cols[6].parse::<u32>().ok()?, cols[0], gw))
        })
        .min_by_key(|r| r.0)?;
    let arp = std::fs::read_to_string("/proc/net/arp").ok()?;
    arp.lines().find_map(|l| {
        let cols: Vec<_> = l.split_whitespace().collect();
        if cols.len() < 6
            || cols[5] != iface
            || cols[0].parse::<Ipv4Addr>().ok()? != gateway
            || u32::from_str_radix(cols[2].trim_start_matches("0x"), 16).ok()? & 2 == 0
        {
            return None;
        }
        Some((gateway, mac(cols[3])?))
    })
}
#[cfg(target_os = "macos")]
fn route() -> Option<(Ipv4Addr, [u8; 6])> {
    let out = std::process::Command::new("/sbin/route")
        .env_clear()
        .args(["-n", "get", "default"])
        .output()
        .ok()?;
    let ip = std::str::from_utf8(&out.stdout)
        .ok()?
        .lines()
        .find_map(|l| {
            l.trim()
                .strip_prefix("gateway:")?
                .trim()
                .parse::<Ipv4Addr>()
                .ok()
        })?;
    let arp = std::process::Command::new("/usr/sbin/arp")
        .env_clear()
        .args(["-n", &ip.to_string()])
        .output()
        .ok()?;
    let address = std::str::from_utf8(&arp.stdout)
        .ok()?
        .split_whitespace()
        .nth(3)?;
    Some((ip, mac(address)?))
}
// UPX eagerly resolves imports before the program can select a feature.
// Some Windows-compatible runtimes have the route table but no neighbor API.
// In that case disable gateway consent only, leaving the agent usable.
#[cfg(windows)]
fn neighbor_mac(
    row: &mut windows_sys::Win32::NetworkManagement::IpHelper::MIB_IPNET_ROW2,
) -> Option<[u8; 6]> {
    use windows_sys::Win32::{
        Foundation::FreeLibrary,
        NetworkManagement::IpHelper::{GetIpNetEntry2, MIB_IPNET_ROW2},
        System::LibraryLoader::{GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW},
    };
    type Lookup = unsafe extern "system" fn(*mut MIB_IPNET_ROW2) -> u32;
    const _: Lookup = GetIpNetEntry2;

    // SAFETY: match the windows-sys ABI above. Load only the system module,
    // keep it live for the call and never retain its address or row pointer.
    unsafe {
        let lib = LoadLibraryExW(
            windows_sys::core::w!("iphlpapi.dll"),
            std::ptr::null_mut(),
            LOAD_LIBRARY_SEARCH_SYSTEM32,
        );
        if lib.is_null() {
            return None;
        }
        let result = GetProcAddress(lib, c"GetIpNetEntry2".as_ptr().cast()).map(|ptr| {
            let lookup = std::mem::transmute::<unsafe extern "system" fn() -> isize, Lookup>(ptr);
            lookup(row)
        });
        FreeLibrary(lib);
        if result != Some(0) || row.PhysicalAddressLength != 6 {
            return None;
        }
        row.PhysicalAddress[..6].try_into().ok()
    }
}

#[cfg(windows)]
fn route() -> Option<(Ipv4Addr, [u8; 6])> {
    use windows_sys::Win32::{NetworkManagement::IpHelper::*, Networking::WinSock::AF_INET};
    // SAFETY: the table of IPv4 routes is owned by Windows until FreeMibTable.
    // No pointers to it are retained. GetIpNetEntry2 reads only the local cache.
    unsafe {
        let mut table = std::ptr::null_mut();
        if GetIpForwardTable2(AF_INET, &mut table) != 0 || table.is_null() {
            return None;
        }
        let routes = std::slice::from_raw_parts(
            std::ptr::addr_of!((*table).Table).cast::<MIB_IPFORWARD_ROW2>(),
            (*table).NumEntries as usize,
        );
        let result = routes
            .iter()
            .filter(|r| r.DestinationPrefix.PrefixLength == 0)
            .min_by_key(|r| r.Metric)
            .and_then(|r| {
                let gateway = Ipv4Addr::from(r.NextHop.Ipv4.sin_addr.S_un.S_addr.to_ne_bytes());
                let mut entry = MIB_IPNET_ROW2 {
                    InterfaceLuid: r.InterfaceLuid,
                    Address: r.NextHop,
                    ..Default::default()
                };
                Some((gateway, neighbor_mac(&mut entry)?))
            });
        FreeMibTable(table.cast());
        result
    }
}
pub fn detect() -> Option<Router> {
    let (gateway, mac) = route()?;
    if !gateway.is_private() || mac == [0; 6] || mac[0] & 1 != 0 {
        return None;
    }
    let s = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)).ok()?;
    s.connect(SocketAddr::from((gateway, 5351))).ok()?;
    let IpAddr::V4(local) = s.local_addr().ok()?.ip() else {
        return None;
    };
    if !local.is_private() || local == gateway {
        return None;
    }
    let token = digest(format!("awa-gateway1|{gateway}|{}", hex::encode(mac)).as_bytes());
    Some(Router {
        gateway,
        local,
        token,
    })
}
