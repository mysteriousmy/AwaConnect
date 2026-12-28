//! Explicit consent is tied to one LAN gateway. We can map only the two
//! authenticated peer transports, never RPC, web UI or application ports.
mod detect;
mod igd;
mod port_control;
use crate::{engine::Engine, model::*};
use anyhow::{Result, bail, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    net::{IpAddr, Ipv4Addr, SocketAddr},
    sync::Arc,
    time::Duration,
};
use tokio::time::{Instant, timeout};
const LIFETIME: u32 = 1800;

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Consent {
    pub token: String,
    pub tcp: bool,
}

#[derive(Clone, Debug, PartialEq)]
struct Router {
    local: Ipv4Addr,
    gateway: Ipv4Addr,
    token: String,
}
#[derive(Copy, Clone, PartialEq)]
enum Transport {
    Udp,
    Tcp,
}
#[derive(Clone)]
enum Driver {
    Pcp([u8; 12]),
    Pmp,
    Igd(igd::Service),
}
impl Driver {
    async fn change(
        &self,
        r: &Router,
        t: Transport,
        port: u16,
        old: Option<SocketAddr>,
        seconds: u32,
    ) -> Result<Lease> {
        match self {
            Self::Pcp(nonce) => port_control::pcp(r, t, port, *nonce, old, seconds).await,
            Self::Pmp => port_control::pmp(r, t, port, old, seconds).await,
            Self::Igd(igd) => igd.map(r, t, port, old, seconds).await,
        }
    }
    fn name(&self) -> &'static str {
        match self {
            Self::Pcp(_) => "PCP",
            Self::Pmp => "NAT-PMP",
            Self::Igd(_) => "UPnP IGD",
        }
    }
}
pub(crate) fn routable(ip: Ipv4Addr) -> bool {
    !ip.is_private()
        && !ip.is_loopback()
        && !ip.is_unspecified()
        && !ip.is_link_local()
        && !matches!(
            ip.octets(),
            [0 | 224..=255, _, _, _] | [100, 64..=127, _, _] | [198, 18 | 19, _, _]
        )
}
// Apply the same WAN policy before asking IGD for a lease and when
// checking the lease that any of the three mapping protocols returned.
fn lease_ip(kind: Transport, ip: Ipv4Addr) -> bool {
    routable(ip) || (kind == Transport::Udp && crate::direct::internal(IpAddr::V4(ip)))
}

#[cfg(test)]
#[test]
fn only_consented_udp_may_retain_a_first_hop() {
    for addr in [
        "100.64.0.9",
        "100.127.0.1",
        "192.168.1.2",
        "172.16.0.1",
        "10.0.0.2",
    ] {
        let ip = addr.parse().unwrap();
        assert!(lease_ip(Transport::Udp, ip));
        assert!(!routable(ip));
        assert!(!lease_ip(Transport::Tcp, ip));
    }
    for addr in [
        "127.0.0.1",
        "169.254.0.3",
        "224.0.0.1",
        "198.18.0.1",
        "0.0.0.0",
    ] {
        assert!(!lease_ip(Transport::Udp, addr.parse().unwrap()));
    }
}

struct Lease {
    driver: Driver,
    kind: Transport,
    port: u16,
    endpoint: SocketAddr,
    renew: Instant,
    expires: u64,
}
impl Lease {
    fn new(
        driver: Driver,
        kind: Transport,
        port: u16,
        endpoint: SocketAddr,
        lifetime: u32,
        requested: u32,
    ) -> Result<Self> {
        ensure!(requested == 0 || lifetime > 0, "gateway_denied");
        Ok(Self {
            driver,
            kind,
            port,
            endpoint,
            renew: Instant::now() + Duration::from_secs(u64::from(lifetime.min(LIFETIME) / 2)),
            expires: now() + u64::from(lifetime),
        })
    }
    async fn release(&self, r: &Router) {
        let _ = timeout(
            Duration::from_millis(1500),
            self.driver
                .change(r, self.kind, self.port, Some(self.endpoint), 0),
        )
        .await;
    }
    async fn check(self, r: &Router) -> Result<Self> {
        // A second NAT may still provide a usable binding. Keep the
        // consented UDP lease, but never advertise a private WAN as public.
        if !matches!(self.endpoint.ip(), IpAddr::V4(ip) if lease_ip(self.kind, ip)) {
            self.release(r).await;
            bail!("upstream_nat")
        }
        if !crate::direct::allowed(self.endpoint, false)
            || !(now() + 15..=now() + u64::from(LIFETIME * 4)).contains(&self.expires)
        {
            self.release(r).await;
            bail!("invalid_gateway")
        }
        Ok(self)
    }
}
async fn acquire(r: &Router, t: Transport, port: u16, old: Option<&Lease>) -> Result<Lease> {
    ensure!(port >= 1024, "gateway_denied");
    if let Some(old) = old {
        return old
            .driver
            .change(r, t, port, Some(old.endpoint), LIFETIME)
            .await?
            .check(r)
            .await;
    }
    let mut nonce = [0; 12];
    getrandom::fill(&mut nonce).map_err(|_| anyhow::anyhow!("gateway_unavailable"))?;
    for driver in [Driver::Pcp(nonce), Driver::Pmp] {
        match driver.change(r, t, port, None, LIFETIME).await {
            Ok(l) => return l.check(r).await,
            Err(e) if e.to_string() == "gateway_denied" => return Err(e),
            Err(_) => {}
        }
    }
    Driver::Igd(igd::Service::probe(r).await?)
        .change(r, t, port, None, LIFETIME)
        .await?
        .check(r)
        .await
}

pub async fn inspect() -> Option<Value> {
    let router = tokio::task::spawn_blocking(detect::detect).await.ok()??;
    Some(json!({"ip":router.gateway,"token":router.token,"local":router.local}))
}

#[derive(Clone, Copy, Default, Serialize)]
pub struct Status {
    pub method: Option<&'static str>,
    pub expires: u64,
    pub error: Option<&'static str>,
    #[serde(rename = "firstHop")]
    pub first_hop: bool,
}
fn notify(node: &Engine, i: usize, l: Option<&Lease>, error: Option<&'static str>) {
    let mut st = node.state();
    let endpoint = l
        .map(|v| v.endpoint)
        .filter(|a| matches!(a.ip(),IpAddr::V4(ip) if routable(ip)));
    let first_hop = l.is_some() && endpoint.is_none();
    let status = Status {
        first_hop,
        method: l.map(|v| v.driver.name()),
        expires: l.map_or(0, |v| v.expires),
        error,
    };
    if st.gateway[i].error != error
        || st.mapped[i] != endpoint
        || st.gateway[i].first_hop != first_hop
    {
        if first_hop {
            st.event("gateway_first_hop", None);
        } else if error.is_some() || endpoint.is_some() {
            st.event(error.unwrap_or("gateway_mapped"), None);
        }
        st.offline.due = 0;
    }
    st.gateway[i] = status;
    st.mapped[i] = endpoint;
}
fn desired(node: &Engine, i: usize) -> Option<(String, u16)> {
    let st = node.state();
    let allowed = st.profile.personal.gateway.as_ref()?;
    if node.opts.mode == Mode::Relay
        || st.phase == "revoked"
        || st.phase == "pair_expired"
        || !st
            .profile
            .trusted
            .keys()
            .any(|peer| st.offline_peer(peer) || st.online() && st.members.contains_key(peer))
    {
        return None;
    }
    let port = if i == 0 {
        if !st.profile.personal.transport.quic() {
            return None;
        }
        node.direct.get()?.ports()[0]
    } else {
        if !allowed.tcp || !st.profile.personal.tcp {
            return None;
        }
        st.tcp_ports[0]
    };
    (port >= 1024).then(|| (allowed.token.clone(), port))
}
pub async fn run(node: Arc<Engine>, i: usize) {
    let kind = if i == 0 {
        Transport::Udp
    } else {
        Transport::Tcp
    };
    let mut current: Option<(Router, Lease)> = None;
    let mut retry = Instant::now();
    let mut previous = None;
    loop {
        let request = desired(&node, i);
        let stopping = node.shutdown.is_cancelled();
        let router = if request.is_some() || current.is_some() {
            tokio::task::spawn_blocking(detect::detect)
                .await
                .ok()
                .flatten()
        } else {
            None
        };
        if let Some((ref owner, ref lease)) = current
            && (stopping
                || router.as_ref() != Some(owner)
                || request
                    .as_ref()
                    .is_none_or(|(token, p)| token != &owner.token || *p != lease.port))
        {
            if router.as_ref() == Some(owner) {
                lease.release(owner).await;
            }
            current = None;
            notify(&node, i, None, None);
        }
        if stopping {
            break;
        }
        if previous != request {
            retry = Instant::now();
            previous = request.clone();
            notify(&node, i, None, None);
        }
        if let Some((token, port)) = request {
            if let Some(r) = router.filter(|v| v.token == token) {
                if Instant::now() >= retry
                    && current
                        .as_ref()
                        .is_none_or(|(_, l)| Instant::now() >= l.renew)
                {
                    let work = acquire(&r, kind, port, current.as_ref().map(|(_, l)| l));
                    let result = tokio::select! {
                        _=node.shutdown.cancelled()=>continue,
                        result=timeout(Duration::from_secs(12),work)=>result.unwrap_or_else(|_|Err(anyhow::anyhow!("gateway_unavailable")))
                    };
                    match result {
                        Ok(l) => {
                            if desired(&node, i) != previous {
                                l.release(&r).await;
                                continue;
                            }
                            notify(&node, i, Some(&l), None);
                            current = Some((r, l));
                        }
                        Err(e) => {
                            let reason = match e.to_string().as_str() {
                                "upstream_nat" => "upstream_nat",
                                "mapping_conflict" => "mapping_conflict",
                                "gateway_denied" => "gateway_denied",
                                _ => "gateway_unavailable",
                            };
                            if let Some((r, l)) = current.take() {
                                l.release(&r).await;
                            }
                            notify(&node, i, None, Some(reason));
                            retry = Instant::now() + Duration::from_secs(120);
                        }
                    }
                }
            } else {
                notify(&node, i, None, Some("gateway_changed"));
            }
        }
        let interval = if previous.is_some() { 5 } else { 2 };
        tokio::select! {_=node.shutdown.cancelled()=>{},_=tokio::time::sleep(Duration::from_secs(interval))=>{}}
    }
}
