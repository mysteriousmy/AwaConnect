use super::*;

fn link(kind: Kind) -> Plan {
    Plan {
        id: "11".repeat(16),
        aliases: Default::default(),
        alias: None,
        device: "aa".repeat(32),
        peer: "bb".repeat(32),
        publish: true,
        revision: 1,
        network: Network::new(Some(Ipv4Addr::new(10, 213, 4, 1)), None, "123456")
            .unwrap()
            .with_options(kind, 1420)
            .unwrap(),
    }
}

#[test]
fn declaration_binds_profile_and_mtu_without_changing_classic() {
    let n = link(Kind::Classic).network;
    assert_eq!(
        n.declaration(),
        [10, 213, 4, 1, 10, 213, 4, 2, 0, 0, 0, 0, 0]
    );
    for kind in [
        Kind::Classic,
        Kind::Dual,
        Kind::Discovery,
        Kind::Bridge,
        Kind::Exit,
    ] {
        let other = n.clone().with_options(kind, 1280).unwrap();
        assert_eq!(&other.declaration()[12..], &[64, kind as u8, 5, 0]);
        assert_ne!(
            other.declaration(),
            n.clone().with_options(kind, 1500).unwrap().declaration()
        );
    }
    let group = Network::group("test", "a", "b", None);
    assert!(group.clone().with_options(Kind::Bridge, 1420).is_err());
    assert!(group.clone().with_options(Kind::Exit, 1420).is_err());
    assert_eq!(
        group
            .clone()
            .with_options(Kind::Discovery, 1420)
            .unwrap()
            .segment(),
        None
    );
}

#[test]
fn ipv6_binds_both_ends_and_restricts_discovery() {
    let plan = link(Kind::Discovery);
    let mut p = [0u8; 48];
    p[0] = 0x60;
    p[5..8].copy_from_slice(&[8, 17, 64]);
    p[8..24].copy_from_slice(&plan.remote6().unwrap().octets());
    p[24..40].copy_from_slice(&plan.local6().unwrap().octets());
    p[40..48].copy_from_slice(&[0x14, 0xe9, 0x14, 0xe9, 0, 8, 0, 1]);
    let f = Filter::new(&plan);
    let dual = Filter::new(&link(Kind::Dual));
    assert_eq!(dual.classify(true, &p), Some(Scope::One));
    assert_eq!(f.classify(true, &p), Some(Scope::One));
    assert_eq!(f.classify(false, &p), None);
    assert_eq!(Filter::new(&link(Kind::Classic)).classify(true, &p), None);
    for (index, value) in [(8, 0), (24, 0), (47, 0), (6, 43), (6, 44), (7, 0)] {
        let mut bad = p;
        bad[index] = value;
        assert_eq!(f.classify(true, &bad), None);
    }
    p[24..40].copy_from_slice(&"ff02::fb".parse::<Ipv6Addr>().unwrap().octets());
    assert_eq!(f.classify(true, &p), Some(Scope::Group));
    assert_eq!(dual.classify(true, &p), None);
    for (index, value) in [(39, 1), (40, 0), (43, 1)] {
        let mut bad = p;
        bad[index] = value;
        assert_eq!(f.classify(true, &bad), None);
    }
}

#[test]
fn bridge_arp_requires_fixed_ip_mac_and_opposite_station() {
    let f = Filter::new(&link(Kind::Bridge));
    let client = Ipv4Addr::new(10, 213, 4, 8);
    let guest = Ipv4Addr::new(10, 213, 4, 3);
    let mut arp = [0u8; 60];
    arp[..6].fill(255);
    arp[6..12].copy_from_slice(&mac(client));
    arp[12..22].copy_from_slice(&[8, 6, 0, 1, 8, 0, 6, 4, 0, 1]);
    arp[22..28].copy_from_slice(&mac(client));
    arp[28..32].copy_from_slice(&client.octets());
    arp[38..42].copy_from_slice(&guest.octets());
    assert_eq!(f.classify(true, &arp), Some(Scope::Group));
    assert_eq!(f.classify(false, &arp), None);
    for (index, value) in [
        (6, 1),
        (22, 1),
        (31, 9),
        (41, 9),
        (41, 17),
        (42, 1),
        (12, 0x81),
    ] {
        let mut bad = arp;
        bad[index] = value;
        assert_eq!(f.classify(true, &bad), None);
    }
    for len in 0..42 {
        assert_eq!(f.classify(true, &arp[..len]), None);
    }
}

#[test]
fn exit_requires_public_destination_and_matching_outbound_flow() {
    for addr in [
        "127.0.0.1",
        "192.168.1.1",
        "100.127.255.255",
        "169.254.1.2",
        "198.18.0.3",
        "224.0.0.251",
        "255.255.255.255",
    ] {
        assert!(!internet(addr.parse().unwrap()));
    }
    let public = Ipv4Addr::new(1, 1, 1, 1);
    assert!(internet(public));
    // Replies runs after the frame filter. Only its tuple and flags matter here.
    let mut replies = Replies::default();
    let mut send = [0u8; 40];
    send[9] = 17;
    send[16..20].copy_from_slice(&public.octets());
    send[20..24].copy_from_slice(&[0x81, 0x02, 0, 53]);
    let mut recv = [0u8; 40];
    recv[9] = 17;
    recv[12..16].copy_from_slice(&public.octets());
    recv[20..24].copy_from_slice(&[0, 53, 0x81, 0x02]);
    assert!(!replies.returning(&recv));
    assert!(replies.forward(&send));
    assert!(replies.returning(&recv));
    for index in [12, 20, 22] {
        let mut bad = recv;
        bad[index] ^= 1;
        assert!(!replies.returning(&bad));
    }
    recv[9] = 6;
    recv[33] = 0x12;
    assert!(!replies.returning(&recv));
    send[9] = 6;
    assert!(replies.forward(&send));
    assert!(replies.returning(&recv));
    recv[33] = 2;
    assert!(!replies.returning(&recv));
    recv[33] = 4;
    assert!(replies.returning(&recv));
    assert!(!replies.returning(&recv));
}

fn sum_at(bytes: &mut [u8], offset: usize) {
    bytes[offset..offset + 2].fill(0);
    let value = checksum(bytes);
    bytes[offset..offset + 2].copy_from_slice(&value.to_be_bytes());
}

#[test]
fn mtu_feedback_requires_a_valid_quote_and_an_actual_recent_outbound_flow() {
    let mut plan = link(Kind::Classic);
    plan.network.subnet = Some("172.24.10.0/24".parse().unwrap());
    let filter = Filter::new(&plan);
    let mut outer = [0u8; 56];
    outer[0] = 0x45;
    outer[3] = 56;
    outer[8] = 48;
    outer[9] = 1;
    outer[12..16].copy_from_slice(&[172, 24, 11, 1]);
    outer[16..20].copy_from_slice(&plan.network.client.octets());
    outer[20] = 3;
    outer[21] = 4;
    outer[26..28].copy_from_slice(&1280u16.to_be_bytes());
    let inner = &mut outer[28..];
    inner[0] = 0x45;
    inner[2..4].copy_from_slice(&1340u16.to_be_bytes());
    inner[6] = 0x40;
    inner[8] = 63;
    inner[9] = 17;
    inner[12..16].copy_from_slice(&plan.network.client.octets());
    inner[16..20].copy_from_slice(&[172, 24, 10, 18]);
    inner[20..26].copy_from_slice(&[0x31, 2, 0x80, 1, 5, 0x28]);
    let seal = |p: &mut [u8]| {
        sum_at(&mut p[..20], 10);
        sum_at(&mut p[28..48], 10);
        sum_at(&mut p[20..], 2);
    };
    seal(&mut outer);
    assert_eq!(filter.classify(false, &outer), Some(Scope::Feedback));
    assert_eq!(filter.classify(true, &outer), None);
    let mut replies = Replies::default();
    assert!(!replies.related(&outer));
    assert!(replies.forward(&outer[28..]));
    assert!(replies.related(&outer));
    let mut other = outer;
    other[49] ^= 1;
    seal(&mut other);
    assert_eq!(filter.classify(false, &other), Some(Scope::Feedback));
    assert!(!replies.related(&other));
    for (index, value) in [
        (20, 5),
        (21, 16),
        (26, 8),
        (28, 0x46),
        (37, 47),
        (40, 127),
        (46, 15),
        (47, 255),
        (53, 0),
    ] {
        let mut wrong = outer;
        wrong[index] = value;
        seal(&mut wrong);
        assert_eq!(filter.classify(false, &wrong), None, "byte {index}");
    }
    for i in [10, 22, 38, 48] {
        let mut corrupt = outer;
        corrupt[i] ^= 1;
        assert_eq!(filter.classify(false, &corrupt), None);
    }
    for n in 0..56 {
        assert_eq!(filter.classify(false, &outer[..n]), None);
    }
}
