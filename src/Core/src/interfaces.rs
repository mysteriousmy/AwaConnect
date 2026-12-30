//! Local hints for independent pairing. A route lookup alone may select a
//! VPN's synthetic address. Enumerate only live links, never probe neighbors.
use crate::{direct, offline::guess_ip};
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};

fn usable(ip: IpAddr) -> bool {
    direct::allowed(SocketAddr::new(ip, 1024), false)
        && match ip {
            IpAddr::V4(v) => !matches!(v.octets(), [198, 18 | 19, ..]),
            IpAddr::V6(v) => v.is_unique_local() || v.octets()[0] & 0xe0 == 0x20,
        }
}

#[cfg(unix)]
fn local_link(name: &[u8]) -> bool {
    // A TAP and its isolated bridge both look like regular Ethernet.
    // Never advertise these overlay addresses as routes to the peer itself.
    if (name.starts_with(b"awa") || name.starts_with(b"awb"))
        && name.len() == 15
        && name[3..].iter().all(u8::is_ascii_hexdigit)
    {
        return false;
    }
    // Keep ordinary bridges, including Linux br0 and OpenWrt br-lan.
    ![
        b"docker".as_slice(),
        b"veth",
        b"virbr",
        b"awdl",
        b"llw",
        b"utun",
    ]
    .iter()
    .any(|prefix| name.starts_with(prefix))
        && !name
            .strip_prefix(b"br-")
            .is_some_and(|id| id.len() == 12 && id.iter().all(u8::is_ascii_hexdigit))
}

// Android's VpnService checks LinkProperties again at activation, including
// routes that are not directly attached to any visible interface.
#[cfg(target_os = "android")]
pub(crate) fn ipv4_routes() -> anyhow::Result<Vec<crate::mesh::Prefix>> {
    let mut routes = Vec::new();
    let mut head = std::ptr::null_mut();
    // SAFETY: getifaddrs owns the addresses until freeifaddrs below. Check
    // the pointers and their families before accessing the IPv4 union arms.
    unsafe {
        if libc::getifaddrs(&mut head) != 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        let mut cursor = head;
        while let Some(item) = cursor.as_ref() {
            cursor = item.ifa_next;
            if item.ifa_flags & libc::IFF_UP as u32 == 0
                || item.ifa_addr.is_null()
                || item.ifa_netmask.is_null()
                || (*item.ifa_addr).sa_family as i32 != libc::AF_INET
                || (*item.ifa_netmask).sa_family as i32 != libc::AF_INET
            {
                continue;
            }
            let ip = (*item.ifa_addr.cast::<libc::sockaddr_in>()).sin_addr.s_addr;
            let mask = (*item.ifa_netmask.cast::<libc::sockaddr_in>())
                .sin_addr
                .s_addr;
            routes.extend(crate::mesh::Prefix::route(
                Ipv4Addr::from(ip.to_ne_bytes()),
                u32::from_be(mask).leading_ones() as u8,
            ));
        }
        libc::freeifaddrs(head);
    }
    Ok(routes)
}

#[cfg(unix)]
fn assigned() -> Vec<IpAddr> {
    let mut result = Vec::new();
    let mut head = std::ptr::null_mut();
    // SAFETY: getifaddrs owns the names and addresses until freeifaddrs.
    // Check both pointers and the family before reading either sockaddr.
    unsafe {
        if libc::getifaddrs(&mut head) != 0 {
            return result;
        }
        let mut cursor = head;
        while let Some(item) = cursor.as_ref() {
            cursor = item.ifa_next;
            let flags = item.ifa_flags as libc::c_int;
            let required = libc::IFF_UP | libc::IFF_RUNNING | libc::IFF_MULTICAST;
            if flags & required != required
                || flags & (libc::IFF_LOOPBACK | libc::IFF_POINTOPOINT) != 0
                || item.ifa_addr.is_null()
                || item.ifa_name.is_null()
                || !local_link(std::ffi::CStr::from_ptr(item.ifa_name).to_bytes())
            {
                continue;
            }
            let addr = item.ifa_addr;
            match (*addr).sa_family as i32 {
                libc::AF_INET => {
                    let v = (*addr.cast::<libc::sockaddr_in>()).sin_addr.s_addr;
                    result.push(Ipv4Addr::from(v.to_ne_bytes()).into());
                }
                libc::AF_INET6 => {
                    let v = (*addr.cast::<libc::sockaddr_in6>()).sin6_addr.s6_addr;
                    result.push(Ipv6Addr::from(v).into());
                }
                _ => {}
            }
        }
        libc::freeifaddrs(head);
    }
    result
}

#[cfg(windows)]
fn assigned() -> Vec<IpAddr> {
    use windows_sys::Win32::{
        NetworkManagement::IpHelper::*,
        Networking::WinSock::{AF_INET, AF_INET6, AF_UNSPEC, IpDadStatePreferred},
    };
    let mut result = Vec::new();
    // SAFETY: Windows owns the table until FreeMibTable. Read each union
    // member only after checking the address family.
    unsafe {
        let mut table = std::ptr::null_mut();
        if GetUnicastIpAddressTable(AF_UNSPEC, &mut table) != 0 || table.is_null() {
            return result;
        }
        let entries = std::slice::from_raw_parts(
            std::ptr::addr_of!((*table).Table).cast::<MIB_UNICASTIPADDRESS_ROW>(),
            (*table).NumEntries as usize,
        );
        for row in entries {
            if row.SkipAsSource || row.DadState != IpDadStatePreferred {
                continue;
            }
            match row.Address.si_family {
                AF_INET if row.OnLinkPrefixLength < 32 => {
                    // Discovery uses a /30 on Wintun, so the ordinary /32
                    // exclusion alone cannot distinguish it from a real link.
                    if row.OnLinkPrefixLength == 30 {
                        let mut alias = [0u16;
                            windows_sys::Win32::NetworkManagement::Ndis::IF_MAX_STRING_SIZE
                                as usize
                                + 1];
                        if ConvertInterfaceLuidToAlias(
                            &row.InterfaceLuid,
                            alias.as_mut_ptr(),
                            alias.len(),
                        ) == 0
                            && alias
                                .iter()
                                .copied()
                                .take(11)
                                .eq("AwaConnect-".encode_utf16())
                        {
                            continue;
                        }
                    }
                    let v = row.Address.Ipv4.sin_addr.S_un.S_addr;
                    result.push(Ipv4Addr::from(v.to_ne_bytes()).into());
                }
                AF_INET6 if row.OnLinkPrefixLength < 128 => {
                    result.push(Ipv6Addr::from(row.Address.Ipv6.sin6_addr.u.Byte).into());
                }
                _ => {}
            }
        }
        FreeMibTable(table.cast());
    }
    result
}

fn select(mut links: Vec<IpAddr>, routes: [Option<IpAddr>; 2]) -> Vec<IpAddr> {
    links.retain(|&ip| usable(ip));
    // Keep the OS preference among actual links. Bound the number of
    // disclosed addresses even on multi-homed machines with many aliases.
    links.sort_by_key(|ip| (!routes.contains(&Some(*ip)), !ip.is_ipv4()));
    let mut hints = Vec::new();
    let mut count = [0; 2];
    for ip in links {
        let family = usize::from(ip.is_ipv6());
        if count[family] < 2 && !hints.contains(&ip) {
            count[family] += 1;
            hints.push(ip);
        }
    }
    // Restricted platforms and mobile data may have no enumerable links.
    for ip in routes.into_iter().flatten() {
        if count[usize::from(ip.is_ipv6())] == 0 && usable(ip) {
            hints.push(ip);
        }
    }
    hints
}

pub fn pairing() -> Vec<IpAddr> {
    select(assigned(), [guess_ip(false), guess_ip(true)])
}

pub fn lan() -> Option<Ipv4Addr> {
    select(assigned(), [guess_ip(false), None])
        .into_iter()
        .find_map(|ip| match ip {
            IpAddr::V4(v) if v.is_private() => Some(v),
            _ => None,
        })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tunnel_route_does_not_replace_local_links() {
        let lan = "192.168.50.8".parse().unwrap();
        let v6 = "2001:db8::8".parse().unwrap();
        let proxy = "198.18.0.1".parse().unwrap();
        let routes = [Some(proxy), Some("fd00::1".parse().unwrap())];
        let links = vec![proxy, v6, lan, lan, "fe80::1".parse().unwrap()];
        assert_eq!(select(links, routes), [lan, v6]);
        assert!(select(vec![], [Some(proxy), None]).is_empty());
        assert_eq!(select(vec![], [Some(lan), None]), [lan]);
    }

    #[test]
    fn prefer_assigned_route_and_limit_aliases() {
        let links: Vec<IpAddr> = (1..=6).map(|i| Ipv4Addr::new(10, 0, 0, i).into()).collect();
        let preferred = links[5];
        assert_eq!(
            select(links.clone(), [Some(preferred), None]),
            [preferred, links[0]]
        );
        assert_eq!(select(links.clone(), [None; 2]), links[..2]);
    }

    #[cfg(unix)]
    #[test]
    fn distinguish_lan_from_container_bridges() {
        assert!(local_link(b"br0") && local_link(b"br-lan") && local_link(b"wlan0"));
        assert!(!local_link(b"br-012345abcdef") && !local_link(b"docker0"));
        assert!(!local_link(b"awa012345abcdef") && !local_link(b"awb012345abcdef"));
        assert!(local_link(b"awb0") && local_link(b"away"));
    }
}
