//! macOS utun sockets carry a four-byte address family in network order.
use super::{
    Plan,
    unix::{Device, command},
};
use anyhow::{Context, Result, ensure};
use std::{
    fs::File,
    mem,
    net::{Ipv4Addr, Ipv6Addr},
    os::fd::{AsRawFd, FromRawFd},
};

pub(super) fn ipv4_routes() -> Result<Vec<super::Prefix>> {
    let table = command("/usr/sbin/netstat", &["-rn", "-f", "inet"])?;
    let mut routes = Vec::new();
    for line in table.lines() {
        let Some(destination) = line.split_whitespace().next() else {
            continue;
        };
        if !destination.as_bytes()[0].is_ascii_digit() {
            continue;
        }
        let (text, bits) = destination
            .split_once('/')
            .map_or((destination, None), |(a, b)| (a, Some(b)));
        let mut address = [0u8; 4];
        let mut n = 0;
        for octet in text.split('.') {
            ensure!(n < 4, "subnet_overlap");
            address[n] = octet.parse().context("subnet_overlap")?;
            n += 1;
        }
        let bits = bits
            .map(str::parse::<u8>)
            .transpose()?
            .unwrap_or((n * 8) as u8);
        routes.extend(super::Prefix::route(Ipv4Addr::from(address), bits));
    }
    Ok(routes)
}

fn inspect(plan: &Plan) -> Result<()> {
    for route in ipv4_routes()? {
        ensure!(!plan.overlaps(route.base, route.bits), "subnet_overlap");
    }
    if plan.network.kind.dual() {
        let table = command("/usr/sbin/netstat", &["-rn", "-f", "inet6"])?;
        for dst in table.lines().filter_map(|l| l.split_whitespace().next()) {
            let (ip, bits) = dst.split_once('/').unwrap_or((dst, "128"));
            let addr = ip.split('%').next().unwrap_or_default();
            if let (Ok(addr), Ok(bits)) = (addr.parse::<Ipv6Addr>(), bits.parse::<u8>()) {
                ensure!(!plan.overlaps6(addr, bits), "subnet_overlap");
            }
        }
    }
    Ok(())
}

impl Device {
    pub fn withdraw(&mut self, p: &Plan, others: &[Plan]) -> Result<()> {
        for (address, bits) in
            super::routes(std::slice::from_ref(p)).difference(&super::routes(others))
        {
            command(
                "/sbin/route",
                &[
                    "-n",
                    "delete",
                    "-net",
                    &format!("{address}/{bits}"),
                    "-interface",
                    &self.name,
                ],
            )?;
        }
        for dst in p.routes6() {
            command(
                "/sbin/route",
                &[
                    "-n",
                    "delete",
                    "-inet6",
                    "-host",
                    &dst.to_string(),
                    "-interface",
                    &self.name,
                ],
            )?;
        }
        if p.local6().is_some() && others.iter().all(|p| p.local6().is_none()) {
            command(
                "/sbin/ifconfig",
                &[
                    &self.name,
                    "inet6",
                    &p.local6().context("invalid_network")?.to_string(),
                    "-alias",
                ],
            )?;
        }
        Ok(())
    }
}
pub fn create(plans: &[Plan]) -> Result<Device> {
    for p in plans {
        inspect(p)?;
    }
    let plan = &plans[0];
    // SAFETY: all syscall structures are C ABI types. The unique descriptor
    // is owned by File immediately. Any setup failure closes the utun socket.
    let (socket, name) = unsafe {
        let fd = libc::socket(libc::PF_SYSTEM, libc::SOCK_DGRAM, libc::SYSPROTO_CONTROL);
        ensure!(fd >= 0, "adapter_denied");
        let socket = File::from_raw_fd(fd);
        ensure!(
            libc::fcntl(socket.as_raw_fd(), libc::F_SETFD, libc::FD_CLOEXEC) == 0,
            "adapter_denied"
        );
        let mut info: libc::ctl_info = mem::zeroed();
        for (d, c) in info.ctl_name.iter_mut().zip(b"com.apple.net.utun_control") {
            *d = *c as _;
        }
        ensure!(
            libc::ioctl(fd, libc::CTLIOCGINFO, &mut info) == 0,
            "adapter_unavailable"
        );
        let mut ctl: libc::sockaddr_ctl = mem::zeroed();
        ctl.sc_len = size_of::<libc::sockaddr_ctl>() as _;
        ctl.sc_family = libc::AF_SYSTEM as _;
        ctl.ss_sysaddr = libc::AF_SYS_CONTROL as _;
        ctl.sc_id = info.ctl_id;
        ensure!(
            libc::connect(fd, std::ptr::from_ref(&ctl).cast(), ctl.sc_len as _) == 0,
            "adapter_denied"
        );
        let mut bytes = [0u8; libc::IFNAMSIZ];
        let mut len = bytes.len() as libc::socklen_t;
        ensure!(
            libc::getsockopt(
                fd,
                libc::SYSPROTO_CONTROL,
                libc::UTUN_OPT_IFNAME,
                bytes.as_mut_ptr().cast(),
                &mut len
            ) == 0,
            "adapter_unavailable"
        );
        let name = std::ffi::CStr::from_bytes_until_nul(&bytes)?
            .to_str()?
            .to_owned();
        ensure!(
            name.strip_prefix("utun")
                .is_some_and(|v| v.parse::<u32>().is_ok()),
            "invalid_network"
        );
        (socket, name)
    };
    let mut dev = Device::new(socket)?;
    dev.name = name.clone();
    let destination = if plan.network.mesh {
        plan.local()
    } else {
        plan.remote()
    };
    command(
        "/sbin/ifconfig",
        &[
            &name,
            "inet",
            &plan.local().to_string(),
            &destination.to_string(),
            "netmask",
            "255.255.255.255",
            "mtu",
            &Plan::mtu(plans).to_string(),
            "up",
        ],
    )?;
    if let Some(segment) = plan.network.segment() {
        // utun is point-to-point. Route only the approved broadcast, never
        // all multicast or broadcast traffic for the physical interfaces.
        command(
            "/sbin/route",
            &[
                "-n",
                "add",
                "-host",
                &segment.last().to_string(),
                "-interface",
                &name,
            ],
        )?;
    }
    if plan.network.mesh {
        for (address, bits) in super::routes(plans) {
            command(
                "/sbin/route",
                &[
                    "-n",
                    "add",
                    "-net",
                    &format!("{address}/{bits}"),
                    "-interface",
                    &name,
                ],
            )?;
        }
    } else if !plan.publish {
        for net in plan.local_subnets() {
            command(
                "/sbin/route",
                &["-n", "add", "-net", &net.to_string(), "-interface", &name],
            )?;
        }
    }
    if let Some(local) = plans.iter().find_map(Plan::local6) {
        command(
            "/sbin/ifconfig",
            &[
                &name,
                "inet6",
                &local.to_string(),
                "prefixlen",
                "128",
                "alias",
            ],
        )?;
        for dst in plans.iter().flat_map(Plan::routes6) {
            command(
                "/sbin/route",
                &[
                    "-n",
                    "add",
                    "-inet6",
                    "-host",
                    &dst.to_string(),
                    "-interface",
                    &name,
                ],
            )?;
        }
    }
    Ok(dev)
}
