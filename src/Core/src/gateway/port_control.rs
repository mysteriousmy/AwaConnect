//! PCP MAP (RFC 6887) and NAT-PMP (RFC 6886). One ephemeral, connected
//! socket per transaction. Responses cannot choose an internal IP or port.
use super::{Driver, Lease, Router, Transport};
use anyhow::{Result, bail, ensure};
use std::{
    net::{Ipv4Addr, Ipv6Addr, SocketAddr},
    time::Duration,
};
use tokio::{net::UdpSocket, time::timeout};

async fn exchange(router: &Router, input: &[u8]) -> Result<Vec<u8>> {
    let s = UdpSocket::bind((router.local, 0)).await?;
    s.connect((router.gateway, 5351)).await?;
    let mut response = [0u8; 1024];
    for wait in [300, 600] {
        s.send(input).await?;
        if let Ok(result) = timeout(Duration::from_millis(wait), s.recv(&mut response)).await {
            let n = result?;
            ensure!(n < response.len(), "invalid_response");
            return Ok(response[..n].to_vec());
        }
    }
    bail!("gateway_unavailable")
}
fn short(p: &[u8]) -> u16 {
    u16::from_be_bytes([p[0], p[1]])
}
fn long(p: &[u8]) -> u32 {
    u32::from_be_bytes([p[0], p[1], p[2], p[3]])
}

pub async fn pcp(
    r: &Router,
    kind: Transport,
    port: u16,
    nonce: [u8; 12],
    old: Option<SocketAddr>,
    seconds: u32,
) -> Result<Lease> {
    let mut req = [0u8; 60];
    req[..2].copy_from_slice(&[2, 1]);
    req[4..8].copy_from_slice(&seconds.to_be_bytes());
    req[8..24].copy_from_slice(&r.local.to_ipv6_mapped().octets());
    req[24..36].copy_from_slice(&nonce);
    req[36] = if kind == Transport::Udp { 17 } else { 6 };
    req[40..42].copy_from_slice(&port.to_be_bytes());
    if let Some(previous) = old {
        req[42..44].copy_from_slice(&previous.port().to_be_bytes());
        if let std::net::IpAddr::V4(ip) = previous.ip() {
            req[44..60].copy_from_slice(&ip.to_ipv6_mapped().octets());
        }
    }
    let out = exchange(r, &req).await?;
    ensure!(
        out.len() >= 24 && out[0..2] == [2, 129],
        "gateway_unavailable"
    );
    if out[3] == 2 {
        bail!("gateway_denied")
    }
    ensure!(
        out[3] == 0 && out.len() >= 60 && out[24..42] == req[24..42],
        "invalid_response"
    );
    let ip = Ipv6Addr::from(<[u8; 16]>::try_from(&out[44..60])?)
        .to_ipv4_mapped()
        .ok_or_else(|| anyhow::anyhow!("invalid_response"))?;
    Lease::new(
        Driver::Pcp(nonce),
        kind,
        port,
        SocketAddr::from((ip, short(&out[42..]))),
        long(&out[4..]),
        seconds,
    )
}

pub async fn pmp(
    r: &Router,
    kind: Transport,
    port: u16,
    old: Option<SocketAddr>,
    seconds: u32,
) -> Result<Lease> {
    let ip = if seconds == 0 {
        old.ok_or_else(|| anyhow::anyhow!("invalid_request"))?.ip()
    } else {
        let addr = exchange(r, &[0, 0]).await?;
        ensure!(
            addr.len() == 12 && addr[..4] == [0, 128, 0, 0],
            "gateway_unavailable"
        );
        Ipv4Addr::from(<[u8; 4]>::try_from(&addr[8..])?).into()
    };
    let mut req = [0u8; 12];
    req[1] = if kind == Transport::Udp { 1 } else { 2 };
    req[4..6].copy_from_slice(&port.to_be_bytes());
    if seconds != 0
        && let Some(a) = old
    {
        req[6..8].copy_from_slice(&a.port().to_be_bytes());
    }
    req[8..].copy_from_slice(&seconds.to_be_bytes());
    let out = exchange(r, &req).await?;
    ensure!(
        out.len() == 16 && out[..2] == [0, req[1] | 128],
        "gateway_unavailable"
    );
    if short(&out[2..]) == 2 {
        bail!("gateway_denied")
    }
    ensure!(
        short(&out[2..]) == 0 && short(&out[8..]) == port,
        "invalid_response"
    );
    Lease::new(
        Driver::Pmp,
        kind,
        port,
        SocketAddr::new(ip, short(&out[10..])),
        long(&out[12..]),
        seconds,
    )
}
