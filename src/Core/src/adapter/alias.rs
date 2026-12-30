//! Stateless IPv4 prefix translation at the receiving TUN boundary only.
//! The gateway and the authenticated agent always see the real LAN.
use super::{Filter, Plan, Prefix};
use std::net::Ipv4Addr;

pub(super) struct Translation {
    pub local: Filter,
    real: Prefix,
    alias: Prefix,
}

impl Translation {
    pub fn new(plan: &Plan) -> Option<Self> {
        let alias = plan.alias?;
        let real = plan.network.subnet?;
        let mut local = Filter::new(plan);
        local.network.subnet = Some(alias);
        Some(Self { local, real, alias })
    }

    /// Called after the source-side filter checked the entire frame. Classic
    /// host routes share this TUN with the LAN but retain their own virtual IP.
    pub fn translate(&self, packet: &mut [u8], to_peer: bool) -> bool {
        let (offset, from, to) = if to_peer {
            (16, self.alias, self.real)
        } else {
            (12, self.real, self.alias)
        };
        let old = Ipv4Addr::new(
            packet[offset],
            packet[offset + 1],
            packet[offset + 2],
            packet[offset + 3],
        );
        let Some(new) = from.map_host(old, to) else {
            return !self.local.network.mesh && old == self.local.network.host;
        };
        let new = new.to_bits();
        let delta = add_words(!old.to_bits()) + add_words(new);
        // RFC 1624 eq. 3. Update only the two changed address words in the
        // IPv4 header and the TCP/UDP pseudo-header. Never repair payload errors.
        match packet[9] {
            6 => adjust(packet, 20 + 16, delta, false),
            17 => adjust(packet, 20 + 6, delta, true),
            1 => {} // ICMP Echo has no pseudo-header.
            _ => return false,
        }
        adjust(packet, 10, delta, false);
        packet[offset..offset + 4].copy_from_slice(&new.to_be_bytes());
        true
    }
}

fn add_words(value: u32) -> u32 {
    (value >> 16) + (value & 0xffff)
}

fn adjust(packet: &mut [u8], offset: usize, delta: u32, udp: bool) {
    let old = u16::from_be_bytes([packet[offset], packet[offset + 1]]);
    // RFC 768: zero means UDPv4 checksum disabled. Encode computed zero as -0.
    if udp && old == 0 {
        return;
    }
    let sum = add_words(add_words(u32::from(!old) + delta));
    let next = !(sum as u16);
    let value = if udp && next == 0 { u16::MAX } else { next };
    packet[offset..offset + 2].copy_from_slice(&value.to_be_bytes());
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::mesh::Network;

    // Independent full checksum over a header or transport segment. Include
    // an odd byte count to exercise pseudo-header and final padding rules.
    fn checksum(bytes: &[u8], seed: u32) -> u16 {
        let mut sum = seed;
        for pair in bytes.chunks(2) {
            sum += u32::from(u16::from_be_bytes([
                pair[0],
                pair.get(1).copied().unwrap_or(0),
            ]));
        }
        while sum > 0xffff {
            sum = (sum & 0xffff) + (sum >> 16);
        }
        !(sum as u16)
    }

    fn transport(p: &[u8]) -> u16 {
        let seed = if p[9] == 1 {
            0
        } else {
            u32::from(!checksum(&p[12..20], 0)) + u32::from(p[9]) + (p.len() - 20) as u32
        };
        checksum(&p[20..], seed)
    }

    fn frame(protocol: u8, src: Ipv4Addr, dst: Ipv4Addr) -> [u8; 45] {
        let mut p = [0; 45];
        p[..10].copy_from_slice(&[0x45, 0, 0, 45, 0, 1, 0x40, 0, 64, protocol]);
        p[12..16].copy_from_slice(&src.octets());
        p[16..20].copy_from_slice(&dst.octets());
        let header = checksum(&p[..20], 0);
        p[10..12].copy_from_slice(&header.to_be_bytes());
        p[20..24].copy_from_slice(&[0x1f, 0x90, 0x20, 0x01]);
        p[40..].copy_from_slice(b"hello");
        let offset = match protocol {
            6 => {
                p[32] = 0x50;
                36
            }
            17 => {
                p[25] = 25;
                26
            }
            _ => {
                p[20..24].copy_from_slice(&[8, 0, 0, 0]);
                22
            }
        };
        let sum = transport(&p);
        p[offset..offset + 2].copy_from_slice(&sum.to_be_bytes());
        p
    }

    fn plan() -> Plan {
        Plan {
            id: "1".repeat(32),
            device: "a".repeat(64),
            peer: "b".repeat(64),
            publish: false,
            revision: 1,
            alias: Some("10.240.6.0/23".parse().unwrap()),
            network: Network::new(None, Some("192.168.2.0/23".parse().unwrap()), "123456").unwrap(),
        }
    }

    #[test]
    fn both_directions_preserve_host_bits_ports_and_transport_integrity() {
        let link = plan();
        let mapping = Translation::new(&link).unwrap();
        let original = Filter::new(&link);
        let client = link.local();
        let alias = Ipv4Addr::new(10, 240, 7, 0);
        let real = Ipv4Addr::new(192, 168, 3, 0);
        for proto in [1, 6, 17] {
            let mut request = frame(proto, client, alias);
            assert!(mapping.local.classify(true, &request).is_some());
            assert!(original.classify(true, &request).is_none());
            assert!(mapping.translate(&mut request, true));
            assert_eq!(request, frame(proto, client, real));
            assert!(mapping.local.classify(true, &request).is_none());
            assert!(original.classify(true, &request).is_some());
            let mut reply = frame(proto, real, client);
            assert!(mapping.translate(&mut reply, false));
            assert_eq!(reply, frame(proto, alias, client));
            let mut broken = frame(proto, client, alias);
            broken[44] ^= 1;
            assert!(mapping.translate(&mut broken, true));
            assert_ne!(transport(&broken), 0);
        }
        let gateway = frame(6, client, link.remote());
        let mut data = gateway;
        assert!(mapping.translate(&mut data, true));
        assert_eq!(gateway, data);
        for ip in [
            mapping.alias.base,
            mapping.alias.last(),
            link.network.subnet.unwrap().base,
        ] {
            assert!(
                mapping
                    .local
                    .classify(true, &frame(17, client, ip))
                    .is_none()
            );
        }
    }

    #[test]
    fn udp_disabled_and_computed_zero_are_distinct() {
        let link = plan();
        let mapping = Translation::new(&link).unwrap();
        let mut datagram = frame(17, link.local(), Ipv4Addr::new(10, 240, 7, 20));
        datagram[26..28].fill(0);
        let mut unchecked = datagram;
        assert!(mapping.translate(&mut unchecked, true));
        assert_eq!(unchecked[26..28], [0, 0]);
        let fixup = transport(&unchecked);
        datagram[28..30].copy_from_slice(&fixup.to_be_bytes());
        let before = transport(&datagram);
        assert_ne!(before, 0);
        datagram[26..28].copy_from_slice(&before.to_be_bytes());
        assert!(mapping.translate(&mut datagram, true));
        assert_eq!(datagram[26..28], [255, 255]);
        assert_eq!(transport(&datagram), 0);
    }
}
