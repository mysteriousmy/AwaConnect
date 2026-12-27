//! Bounded connection racing for one configured origin. The resolver's
//! first family wins the head start. Only TCP connections race: a TLS error
//! on the winning connection always fails the operation.
use anyhow::{Context, Result, bail};
use futures_util::{StreamExt, stream::FuturesUnordered};
use std::net::{IpAddr, SocketAddr};
use tokio::{
    net::{TcpStream, lookup_host},
    time::{Duration, Instant, sleep_until},
};

pub fn family(ip: IpAddr) -> &'static str {
    if ip.is_ipv4() { "ipv4" } else { "ipv6" }
}

fn ordered(input: impl IntoIterator<Item = SocketAddr>) -> Vec<SocketAddr> {
    let mut first = vec![];
    let mut second = vec![];
    let mut initial = None;
    for addr in input {
        let ip = addr.ip();
        if ip.is_unspecified() || ip.is_multicast() || addr.port() == 0 {
            continue;
        }
        let prefer = *initial.get_or_insert(ip.is_ipv4());
        let group = if ip.is_ipv4() == prefer {
            &mut first
        } else {
            &mut second
        };
        if group.len() < 4 && !group.contains(&addr) {
            group.push(addr);
        }
    }
    let mut addresses = Vec::with_capacity(first.len() + second.len());
    for i in 0..first.len().max(second.len()) {
        addresses.extend(first.get(i));
        addresses.extend(second.get(i));
    }
    addresses
}

pub async fn tcp(host: &str, port: u16) -> Result<(TcpStream, Option<SocketAddr>)> {
    if let Ok(ip) = host.parse::<IpAddr>() {
        return Ok((
            TcpStream::connect(SocketAddr::new(ip, port))
                .await
                .context("center_unreachable")?,
            None,
        ));
    }
    let addresses = ordered(
        lookup_host((host, port))
            .await
            .context("center_unreachable")?,
    );
    let mut pending = FuturesUnordered::new();
    let mut next = 0;
    let mut launch = Instant::now();
    loop {
        if next < addresses.len() && Instant::now() >= launch {
            pending.push(TcpStream::connect(addresses[next]));
            next += 1;
            launch = Instant::now() + Duration::from_millis(200);
        }
        tokio::select! {
            Some(result)=pending.next(), if !pending.is_empty()=>{
                if let Ok(socket) = result {
                    let peer=socket.peer_addr()?.ip();
                    let alternate=addresses.iter().copied().find(|addr|
                        addr.is_ipv4()!=peer.is_ipv4() && addr.ip().is_loopback()==peer.is_loopback());
                    return Ok((socket,alternate));
                }
                launch=launch.min(Instant::now()+Duration::from_millis(10));
            }
            _=sleep_until(launch), if next<addresses.len()=>{}
            else=>bail!("center_unreachable"),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn alternates_families_without_duplicates_or_unbounded_fanout() {
        let addresses = [
            "[::1]:443",
            "[2001:db8::1]:443",
            "127.0.0.1:443",
            "127.0.0.1:443",
            "0.0.0.0:443",
            "[ff02::1]:443",
        ]
        .map(|s| s.parse().unwrap());
        assert_eq!(
            ordered(addresses),
            [addresses[0], addresses[2], addresses[1]]
        );
        assert_eq!(
            ordered(addresses.into_iter().rev()),
            [addresses[2], addresses[1], addresses[0]]
        );
        assert_eq!(
            ordered((1..50).map(|n| SocketAddr::from(([192, 0, 2, n], 443)))).len(),
            4
        );
        assert!(ordered([]).is_empty());
    }
}
