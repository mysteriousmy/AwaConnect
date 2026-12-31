//! Pure, allocation-free policy shared by the agent and the adapter. An
//! authenticated transport is not a license to inject arbitrary IP frames.
use super::{Kind, Network, Plan};
use std::{
    net::{Ipv4Addr, Ipv6Addr},
    time::{Duration, Instant},
};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Scope {
    One,
    Feedback,
    Fragment,
    Group,
    Member(Ipv4Addr),
}

/// One bucket per direction and grant. Applies to ARP as well as UDP
/// discovery, never to an ordinary stream or an application mapping.
pub struct Budget {
    at: Instant,
    credit: Duration,
}
impl Budget {
    const BURST: Duration = Duration::from_millis(500);
    const COST: Duration = Duration::from_micros(15_625);
    pub fn new() -> Self {
        Self {
            at: Instant::now(),
            credit: Self::BURST,
        }
    }
    pub fn allow(&mut self) -> bool {
        let now = Instant::now();
        self.credit = (self.credit + now.duration_since(self.at)).min(Self::BURST);
        self.at = now;
        if self.credit < Self::COST {
            return false;
        }
        self.credit -= Self::COST;
        true
    }
}

#[derive(Clone)]
pub struct Filter {
    pub network: Network,
    v6: Option<(Ipv6Addr, Ipv6Addr)>,
}
fn word(b: &[u8], i: usize) -> u16 {
    u16::from_be_bytes([b[i], b[i + 1]])
}
fn ipv4(b: &[u8], i: usize) -> Ipv4Addr {
    Ipv4Addr::new(b[i], b[i + 1], b[i + 2], b[i + 3])
}

/// Deliberately narrower than the set of globally reachable IPv4 hosts.
/// No local/control, shared, documentation, test or multicast destinations.
pub(crate) const SPECIAL: &str = include_str!("exit-exclusions.txt");
pub(crate) fn internet(ip: Ipv4Addr) -> bool {
    static RESERVED: std::sync::LazyLock<Vec<(u32, u32)>> = std::sync::LazyLock::new(|| {
        SPECIAL
            .lines()
            .map(|line| {
                let (address, bits) = line.split_once('/').expect("bundled IPv4 CIDR");
                let bits = bits.parse::<u8>().expect("bundled IPv4 prefix length");
                (
                    address.parse::<Ipv4Addr>().unwrap().to_bits(),
                    u32::MAX << (32 - bits),
                )
            })
            .collect()
    });
    !RESERVED
        .iter()
        .any(|(base, mask)| ip.to_bits() & mask == *base)
}

/// One's complement, including an odd final octet. Works for a full ICMP
/// message as well as the fixed IPv4 header. A correct packet sums to zero.
pub(crate) fn checksum(bytes: &[u8]) -> u16 {
    let (words, tail) = bytes.as_chunks::<2>();
    let sum = words
        .iter()
        .map(|w| u32::from(u16::from_be_bytes(*w)))
        .sum::<u32>()
        + (u32::from(tail.first().copied().unwrap_or(0)) << 8);
    let sum = (sum >> 16) + (sum & 65535);
    !(((sum >> 16) + (sum & 65535)) as u16)
}

fn payload(proto: u8, body: &[u8], v6: bool) -> bool {
    match proto {
        1 if !v6 => body.len() >= 8 && matches!(body[0], 0 | 8) && body[1] == 0,
        58 if v6 => body.len() >= 8 && matches!(body[0], 128 | 129) && body[1] == 0,
        6 => {
            body.len() >= 20
                && (5..).contains(&(body[12] >> 4))
                && usize::from(body[12] >> 4) * 4 <= body.len()
        }
        17 => {
            body.len() >= 8
                && usize::from(word(body, 4)) == body.len()
                && (!v6 || word(body, 6) != 0)
        }
        _ => false,
    }
}

/// Limit multicast to mDNS, administratively scoped groups and specific
/// link-local discovery protocols. Never route IGMP, MLD or DHCP.
fn discovery4(dst: Ipv4Addr, broadcast: Option<Ipv4Addr>, port: u16) -> bool {
    port >= 1024
        && (dst.is_broadcast()
            || Some(dst) == broadcast
            || dst.octets()[0] == 239
            || (dst == Ipv4Addr::new(224, 0, 0, 251) && port == 5353))
}
fn discovery6(dst: Ipv6Addr, port: u16) -> bool {
    let seg = dst.segments();
    port >= 1024
        && (seg[0] == 0xff12
            || (seg[..7] == [0xff02, 0, 0, 0, 0, 0, 0]
                && matches!((seg[7], port), (0xfb, 5353) | (0xc, 1900))))
}

impl Filter {
    pub fn new(plan: &Plan) -> Self {
        let v6 = plan
            .local6()
            .zip(plan.remote6())
            .map(|(a, b)| if plan.publish { (a, b) } else { (b, a) });
        Self {
            network: plan.network.clone(),
            v6,
        }
    }
    #[cfg(test)]
    pub(super) fn classic(network: Network) -> Self {
        Self { network, v6: None }
    }

    pub fn classify(&self, from_client: bool, frame: &[u8]) -> Option<Scope> {
        if self.network.kind == Kind::Bridge {
            return self.ethernet(from_client, frame);
        }
        if frame.len() > usize::from(self.network.mtu) {
            return None;
        }
        match frame.first()? >> 4 {
            4 => self.v4(from_client, frame),
            6 => self.v6(from_client, frame),
            _ => None,
        }
    }
    /// Only used with an assembled datagram, never directly on the wire.
    pub fn assembled(&self, from_client: bool, p: &[u8]) -> bool {
        self.network.subnet.is_some()
            && p.len() <= u16::MAX as usize
            && self.v4(from_client, p) == Some(Scope::One)
            && self
                .network
                .lan_host(ipv4(p, if from_client { 16 } else { 12 }))
    }

    // ICMP errors are linked to client-initiated packets in the return-flow
    // table at the receiving TUN. First check the entire envelope and quote.
    fn feedback(&self, p: &[u8]) -> bool {
        let n = &self.network;
        if n.subnet.is_none()
            || p.len() < 56
            || ipv4(p, 16) != n.client
            || !matches!((p[20], p[21]), (3, 0..=15) | (11, 0..=1))
            || checksum(&p[20..]) != 0
        {
            return false;
        }
        let src = ipv4(p, 12);
        if src == n.client
            || src.is_loopback()
            || src.is_link_local()
            || !(1..=223).contains(&src.octets()[0])
        {
            return false;
        }
        let quote = &p[28..];
        let original = usize::from(word(quote, 2));
        if quote[0] != 0x45
            || original < 28
            || word(quote, 6) & 0x9fff != 0
            || checksum(&quote[..20]) != 0
            || ipv4(quote, 12) != n.client
            || !n.lan_host(ipv4(quote, 16))
            || !n.routing.protocols.permits(quote[9])
        {
            return false;
        }
        if (p[20], p[21]) == (3, 4) {
            let mtu = usize::from(word(p, 26));
            if mtu != 0 && !(68..original).contains(&mtu) {
                return false;
            }
        }
        match quote[9] {
            1 => quote[20] == 8 && quote[21] == 0,
            6 => original >= 40,
            17 => usize::from(word(quote, 24)) == original - 20,
            _ => true,
        }
    }

    fn v4(&self, from_client: bool, p: &[u8]) -> Option<Scope> {
        if p.len() < 20
            || p[0] != 0x45
            || usize::from(word(p, 2)) != p.len()
            || word(p, 6) & 0x8000 != 0
            || p[8] == 0
        {
            return None;
        }
        let n = &self.network;
        let src = ipv4(p, 12);
        let dst = ipv4(p, 16);
        let (client, server) = if from_client { (src, dst) } else { (dst, src) };
        let body = &p[20..];
        let lan = client == n.client && n.lan_host(server);
        let fragment = word(p, 6) & 0x3fff != 0;
        if fragment && !lan {
            return None;
        }
        if !from_client && !fragment && p[9] == 1 && matches!(body.first(), Some(3 | 11)) {
            return (checksum(&p[..20]) == 0 && self.feedback(p)).then_some(Scope::Feedback);
        }
        let broadcast = n.segment().map(|s| s.last());
        let scope = if matches!(n.kind, Kind::Discovery | Kind::Bridge)
            && p[9] == 17
            && body.len() >= 8
            && discovery4(dst, broadcast, word(body, 2))
        {
            let allowed = if n.kind == Kind::Bridge {
                self.station(src, from_client)
            } else {
                src == if from_client { n.client } else { n.host }
                    || !from_client
                        && src != n.client
                        && n.members.as_ref().is_some_and(|m| m.contains(n.host, src))
            };
            if !allowed || word(body, 0) < 1024 {
                return None;
            }
            Scope::Group
        } else if client == n.client
            && server != client
            && n.members
                .as_ref()
                .is_some_and(|m| m.contains(n.host, server))
        {
            Scope::Member(server)
        } else {
            let authorized = match n.kind {
                Kind::Bridge => self.station(client, true) && self.station(server, false),
                Kind::Exit => client == n.client && internet(server),
                _ => {
                    client == n.client
                        && ((server == n.host && (!n.mesh || n.subnet.is_none())) || lan)
                }
            };
            if !authorized {
                return None;
            }
            Scope::One
        };
        if checksum(&p[..20]) != 0 || lan && !n.routing.protocols.permits(p[9]) {
            return None;
        }
        if fragment {
            let flags = word(p, 6);
            let start = usize::from(flags & 0x1fff) * 8;
            if flags & 0x4000 != 0
                || body.is_empty()
                || start + p.len() > u16::MAX as usize
                || flags & 0x2000 != 0 && !body.len().is_multiple_of(8)
            {
                return None;
            }
            if start == 0
                && match p[9] {
                    1 => !payload(1, body, false),
                    17 => usize::from(word(body, 4)) <= body.len(),
                    _ => false,
                }
            {
                return None;
            }
            return Some(Scope::Fragment);
        }
        if !payload(p[9], body, false) && (!lan || matches!(p[9], 1 | 6 | 17) || body.is_empty()) {
            return None;
        }
        Some(scope)
    }
    fn v6(&self, from_client: bool, p: &[u8]) -> Option<Scope> {
        let (host, client) = self.v6?;
        // A direct upper-layer header is mandatory. In particular no extension
        // headers, IPv6 fragmentation, routing headers, NDP or router adverts.
        if p.len() < 40 || usize::from(word(p, 4)) != p.len() - 40 || p[7] == 0 {
            return None;
        }
        let (src, unicast) = if from_client {
            (client, host)
        } else {
            (host, client)
        };
        let other = |part: &[u8]| {
            let ip = Ipv6Addr::from(<[u8; 16]>::try_from(part).ok()?);
            self.network
                .members
                .as_ref()?
                .v6_owner(self.network.host, ip)
                .filter(|ip| *ip != self.network.client)
        };
        let member_source = (!from_client).then(|| other(&p[8..24])).flatten();
        if p[8..24] != src.octets() && member_source.is_none() || !payload(p[6], &p[40..], true) {
            return None;
        }
        if p[24..40] == unicast.octets() {
            return Some(member_source.map_or(Scope::One, Scope::Member));
        }
        if from_client && let Some(ip) = other(&p[24..40]) {
            return Some(Scope::Member(ip));
        }
        if p[6] != 17 || self.network.kind != Kind::Discovery || word(p, 40) < 1024 {
            return None;
        }
        let dest = Ipv6Addr::from(<[u8; 16]>::try_from(&p[24..40]).ok()?);
        discovery6(dest, word(p, 42)).then_some(Scope::Group)
    }

    // The ephemeral bridge never joins a host LAN. The /28 is divided into
    // two disjoint sets of fixed IP/MAC pairs for the endpoints and guests.
    fn station(&self, ip: Ipv4Addr, client: bool) -> bool {
        if (ip.to_bits() ^ self.network.host.to_bits()) >= 16 {
            return false;
        }
        let station = ip.to_bits() & 15;
        if client {
            matches!(station, 2 | 8..=14)
        } else {
            matches!(station, 1 | 3..=7)
        }
    }
    fn ethernet(&self, from_client: bool, frame: &[u8]) -> Option<Scope> {
        if frame.len() < 14 || frame.len() > usize::from(self.network.mtu) + 14 {
            return None;
        }
        let src = &frame[6..12];
        let dst = &frame[..6];
        let p = &frame[14..];
        match word(frame, 12) {
            0x0806 if (28..=46).contains(&p.len()) && p[28..].iter().all(|b| *b == 0) => {
                if p[..6] != [0, 1, 8, 0, 6, 4] || &p[8..14] != src {
                    return None;
                }
                let ip = ipv4(p, 14);
                let target = ipv4(p, 24);
                if src != mac(ip)
                    || !self.station(ip, from_client)
                    || !self.station(target, !from_client)
                {
                    return None;
                }
                match word(p, 6) {
                    1 if (dst == [255; 6] || dst == mac(target))
                        && (p[18..24] == [0; 6] || p[18..24] == mac(target)) =>
                    {
                        Some(Scope::Group)
                    }
                    2 if dst == mac(target) && &p[18..24] == dst => Some(Scope::Group),
                    _ => None,
                }
            }
            0x0800 if p.len() >= 20 => {
                let len = usize::from(word(p, 2));
                if len > p.len()
                    || (p.len() != len && (p.len() > 46 || p[len..].iter().any(|b| *b != 0)))
                {
                    return None;
                }
                let scope = self.v4(from_client, &p[..len])?;
                if src != mac(ipv4(p, 12)) {
                    return None;
                }
                let ip = ipv4(p, 16);
                let expected = match scope {
                    Scope::One => mac(ip),
                    Scope::Member(_) | Scope::Feedback | Scope::Fragment => return None,
                    Scope::Group if ip.is_multicast() => {
                        let [_, b, c, d] = ip.octets();
                        [1, 0, 0x5e, b & 127, c, d]
                    }
                    Scope::Group => [255; 6],
                };
                (dst == expected).then_some(scope)
            }
            _ => None,
        }
    }
}
pub fn mac(ip: Ipv4Addr) -> [u8; 6] {
    let [a, b, c, d] = ip.octets();
    [2, 0xac, a, b, c, d]
}

/// The exit and ordinary LAN access are outbound grants. A receiving
/// VpnService has no firewall hook, so match replies at the TUN too.
type Flow = (Ipv4Addr, u8, u16, u16);

#[derive(Default)]
pub struct Replies {
    allowed: std::collections::HashMap<Flow, Instant>,
    sweep: Option<Instant>,
}
impl Replies {
    // Called only after the IPv4 and transport length checks above.
    fn key(p: &[u8], outgoing: bool) -> Option<Flow> {
        let peer = ipv4(p, if outgoing { 16 } else { 12 });
        let (local, remote) = match p[9] {
            1 if p[20] == if outgoing { 8 } else { 0 } => (word(p, 24), word(p, 26)),
            6 if !outgoing && p[33] & 0x12 == 2 => return None,
            132 if p.len() < 24 => return None,
            6 | 17 | 132 if outgoing => (word(p, 20), word(p, 22)),
            6 | 17 | 132 => (word(p, 22), word(p, 20)),
            1 => return None,
            // The native protocol grant has no universal port concept. Bind
            // replies to the exact remote IP and protocol, in addition to
            // the publishing gateway's conntrack and direction checks.
            _ => (0, 0),
        };
        Some((peer, p[9], local, remote))
    }

    pub fn forward(&mut self, p: &[u8]) -> bool {
        let Some(key) = Self::key(p, true) else {
            return false;
        };
        let now = Instant::now();
        let expiry = now
            + Duration::from_secs(match key.1 {
                6 => 600,
                17 => 120,
                _ => 10,
            });
        if let Some(until) = self.allowed.get_mut(&key) {
            *until = expiry;
            return true;
        }
        if self.allowed.len() >= 4096 {
            if self.sweep.is_none_or(|when| now >= when) {
                self.allowed.retain(|_, until| *until > now);
                self.sweep = Some(now + Duration::from_secs(1));
            }
            if self.allowed.len() >= 4096 {
                return false;
            }
        }
        self.allowed.insert(key, expiry);
        true
    }
    pub fn related(&self, p: &[u8]) -> bool {
        Self::key(&p[28..], true)
            .and_then(|key| self.allowed.get(&key))
            .is_some_and(|until| *until > Instant::now())
    }

    pub fn returning(&mut self, p: &[u8]) -> bool {
        let Some(key) = Self::key(p, false) else {
            return false;
        };
        let Some(until) = self.allowed.get_mut(&key) else {
            return false;
        };
        let now = Instant::now();
        if *until <= now {
            return false;
        }
        if key.1 == 1 || (key.1 == 6 && p[33] & 0x04 != 0) {
            self.allowed.remove(&key);
        }
        true
    }
}

#[cfg(test)]
mod tests;
