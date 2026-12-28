//! Opt-in behavior sampling. Never feed an observation into trust, routing,
//! or a port prediction. The test socket is distinct from the QUIC endpoint.
use super::{Binding, binding, request};
use crate::{
    connectivity, direct,
    engine::{Engine, State as Runtime},
    model::Mode,
};
use serde_json::{Value, json};
use std::{
    collections::BTreeMap,
    net::{IpAddr, Ipv4Addr, SocketAddr},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::net::UdpSocket;
use tokio_util::sync::CancellationToken;

const TTL: Duration = Duration::from_secs(30 * 60);

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
#[repr(u8)]
enum Behavior {
    Unknown,
    Independent,
    Address,
    Port,
    Untranslated,
}
impl Behavior {
    fn name(self) -> &'static str {
        match self {
            Self::Unknown => "unknown",
            Self::Independent => "independent",
            Self::Address => "address",
            Self::Port => "addressPort",
            Self::Untranslated => "untranslated",
        }
    }
}

#[derive(Clone, Copy, Debug)]
struct Sample {
    mapping: Behavior,
    filtering: Behavior,
    reason: &'static str,
}
impl Sample {
    fn unknown(reason: &'static str) -> Self {
        Self {
            mapping: Behavior::Unknown,
            filtering: Behavior::Unknown,
            reason,
        }
    }
    fn view(self, at: Instant) -> Value {
        json!({"mapping":self.mapping.name(),"filtering":self.filtering.name(),"reason":self.reason,"age":at.elapsed().as_secs()})
    }
    // Only categories cross the authenticated catalog channel. No STUN
    // address, source port, local address or precise observation timestamp.
    fn wire(self) -> u8 {
        self.mapping as u8 | (self.filtering as u8) << 3
    }
    fn peer(raw: u8) -> Option<Self> {
        use Behavior::*;
        let choices = [Unknown, Independent, Address, Port, Untranslated];
        if raw == 0 || raw >> 3 > 3 {
            return None;
        }
        Some(Self {
            mapping: *choices.get(usize::from(raw & 7))?,
            filtering: choices[(raw >> 3) as usize],
            reason: "peer",
        })
    }
}
#[derive(Default)]
pub struct State {
    server: Option<SocketAddr>,
    network: usize,
    last: Option<Instant>,
    running: Option<CancellationToken>,
    sample: Option<(Instant, Sample)>,
    peers: BTreeMap<String, (Instant, Sample)>,
}
fn active(st: &Runtime, mode: Mode) -> Option<SocketAddr> {
    let pref = &st.profile.personal;
    pref.stun
        .filter(|s| s.is_ipv4() && pref.nat_check && pref.transport.quic() && mode != Mode::Relay)
}
impl State {
    pub fn forget(&mut self, id: &str) {
        self.peers.remove(id);
    }
    fn current(&self, st: &Runtime, mode: Mode) -> bool {
        self.network == connectivity::generation() && self.server == active(st, mode)
    }
    pub fn view(&self, st: &Runtime, mode: Mode) -> Value {
        let pref = &st.profile.personal;
        let current = self.current(st, mode);
        let sample = self.sample.filter(|(t, _)| current && t.elapsed() < TTL);
        let reason = if !pref.transport.quic() || mode == Mode::Relay {
            "transport"
        } else if !pref.nat_check {
            "disabled"
        } else if pref.stun.is_none() {
            "unset"
        } else if pref.stun.is_some_and(|a| a.is_ipv6()) {
            "ipv6"
        } else if current && self.running.is_some() {
            "checking"
        } else {
            sample.map_or("pending", |(_, s)| s.reason)
        };
        let peers: BTreeMap<_, _> = self
            .peers
            .iter()
            .filter(|(id, (t, _))| {
                current && t.elapsed() < TTL && st.profile.trusted.contains_key(*id)
            })
            .map(|(id, (at, s))| (id, s.view(*at)))
            .collect();
        json!({"enabled":pref.nat_check,"state":reason,"sample":sample.map(|(at,s)|s.view(at)),"peers":peers,
            "observed":st.observed[0].is_some(),"mapped":st.mapped[0].is_some(),
            "ipv4":super::refresh::view(st,mode), "comparison":st.comparison.view(st),
            "profile":st.observer.as_ref().and_then(|o|o.view(st)),
            "traversal":st.last_traversal.as_ref().and_then(|t|t.view(st))})
    }
    pub fn local(&self, st: &Runtime, mode: Mode) -> u8 {
        self.sample
            .filter(|(t, _)| self.current(st, mode) && self.server.is_some() && t.elapsed() < TTL)
            .map_or(0, |(_, s)| s.wire())
    }
    pub fn received(&mut self, id: &str, b: u8) {
        if let Some(s) = Sample::peer(b) {
            self.peers.insert(id.to_owned(), (Instant::now(), s));
        } else {
            self.forget(id);
        }
    }
}
pub fn schedule(node: &Arc<Engine>, refresh: bool) {
    let mut state = node.state();
    let server = active(&state, node.opts.mode);
    let network = connectivity::generation();
    let st = &mut state.nat;
    if st.network != network || st.server != server {
        if let Some(old) = st.running.take() {
            old.cancel();
        }
        *st = State {
            server,
            network,
            ..State::default()
        };
    }
    let Some(server) = server else { return };
    let wait = if refresh {
        Duration::from_secs(10)
    } else {
        TTL
    };
    if st.running.is_some() || st.last.is_some_and(|t| t.elapsed() < wait) {
        return;
    }
    let started = Instant::now();
    st.last = Some(started);
    let stop = node.shutdown.child_token();
    st.running = Some(stop.clone());
    let node = node.clone();
    tokio::spawn(async move {
        let result = tokio::select! {
            _=stop.cancelled()=>return,
            result=probe(server)=>result.unwrap_or_else(||Sample::unknown("unreachable")),
        };
        let mut st = node.state();
        if st.nat.last == Some(started) {
            st.nat.running = None;
            if st.nat.current(&st, node.opts.mode) {
                st.nat.sample = Some((Instant::now(), result));
            }
        }
    });
}

// Use the routed source address rather than a wildcard for the no-NAT test.
async fn socket(server: SocketAddr) -> Option<UdpSocket> {
    let route = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0)).await.ok()?;
    route.connect(server).await.ok()?;
    UdpSocket::bind((route.local_addr().ok()?.ip(), 0))
        .await
        .ok()
}

enum Answer {
    Reply(Binding),
    Silent,
    Unsupported,
}
async fn ask(sock: &UdpSocket, dest: SocketAddr, flags: u8, from: SocketAddr) -> Answer {
    let req = request();
    let mut bytes = [0; 28];
    bytes[..20].copy_from_slice(&req);
    let len = if flags == 0 {
        20
    } else {
        bytes[3] = 8;
        bytes[20..].copy_from_slice(&[0, 3, 0, 4, 0, 0, 0, flags]);
        28
    };
    for ms in [350, 700] {
        if sock.send_to(&bytes[..len], dest).await.is_err() {
            return Answer::Unsupported;
        }
        let wait = async {
            let mut buf = [0; 1500];
            loop {
                let Ok((n, src)) = sock.recv_from(&mut buf).await else {
                    return Answer::Unsupported;
                };
                if (src != from && src != dest) || n < 20 || buf[4..20] != req[4..20] {
                    continue;
                }
                let Some(b) = binding(&req, &buf[..n]) else {
                    return Answer::Unsupported;
                };
                if src != from || b.origin.is_some_and(|o| o != src) || !b.mapped.is_ipv4() {
                    return Answer::Unsupported;
                }
                return Answer::Reply(b);
            }
        };
        if let Ok(answer) = tokio::time::timeout(Duration::from_millis(ms), wait).await {
            return answer;
        }
    }
    Answer::Silent
}
fn alternate(primary: SocketAddr, other: SocketAddr) -> bool {
    let (IpAddr::V4(a), IpAddr::V4(b)) = (primary.ip(), other.ip()) else {
        return false;
    };
    let public = crate::mesh::internet(a) && crate::mesh::internet(b);
    a != b && primary.port() != other.port() && public && direct::allowed(other, false)
}
async fn probe(a: SocketAddr) -> Option<Sample> {
    use Answer::*;
    use Behavior::*;
    let sock = socket(a).await?;
    let Reply(first) = ask(&sock, a, 0, a).await else {
        return None;
    };
    let Some(other) = first.other.filter(|addr| alternate(a, *addr)) else {
        return Some(Sample::unknown("single"));
    };
    if first.origin != Some(a) {
        return Some(Sample::unknown("unsupported"));
    }
    let b = SocketAddr::new(other.ip(), a.port());
    let c = SocketAddr::new(a.ip(), other.port());
    let Reply(second) = ask(&sock, b, 0, b).await else {
        return Some(Sample::unknown("alternate"));
    };
    let mapping = if first.mapped == second.mapped {
        if first.mapped == sock.local_addr().ok()? {
            Untranslated
        } else {
            Independent
        }
    } else {
        match ask(&sock, other, 0, other).await {
            Reply(third) if third.mapped == second.mapped => Address,
            Reply(third) if third.mapped != first.mapped => Port,
            _ => Unknown,
        }
    };
    // A fresh mapping has only contacted the primary. Test changed sources
    // before the ordinary reachability controls can open their filters.
    let filter = socket(a).await?;
    let filtering = match ask(&filter, a, 0, a).await {
        Reply(base) if base.origin == Some(a) && base.other == Some(other) => {
            match ask(&filter, a, 6, other).await {
                Reply(_) => Independent,
                Unsupported => Unknown,
                Silent => match ask(&filter, a, 2, c).await {
                    Reply(_) => Address,
                    Unsupported => Unknown,
                    Silent => {
                        if matches!(ask(&filter, a, 0, a).await, Reply(_))
                            && matches!(ask(&filter, other, 0, other).await, Reply(_))
                            && matches!(ask(&filter, c, 0, c).await, Reply(_))
                        {
                            Port
                        } else {
                            Unknown
                        }
                    }
                },
            }
        }
        _ => Unknown,
    };
    Some(Sample {
        mapping,
        filtering,
        reason: if filtering == Port {
            "inferred"
        } else if mapping == Unknown || filtering == Unknown {
            "partial"
        } else {
            "ok"
        },
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_cross_origin_public_alternates() {
        let primary = "11.22.33.44:3478".parse().unwrap();
        for addr in [
            "127.0.0.1:4455",
            "192.168.0.7:3479",
            "100.64.5.4:3479",
            "10.0.0.1:3479",
            "11.22.33.44:3479",
            "11.22.33.45:3478",
            "11.22.33.45:443",
            "169.254.1.1:3479",
            "224.0.0.1:3479",
            "[::1]:3479",
        ] {
            assert!(!alternate(primary, addr.parse().unwrap()), "{addr}");
        }
        assert!(alternate(primary, "11.22.33.45:3479".parse().unwrap()));
    }
    #[test]
    fn wire_contains_only_categories() {
        for raw in 0..=u8::MAX {
            let sample = Sample::peer(raw);
            assert_eq!(sample.is_some(), raw != 0 && raw & 7 <= 4 && raw >> 3 <= 3);
            if let Some(s) = sample {
                assert_eq!(s.wire(), raw);
            }
        }
    }
}
