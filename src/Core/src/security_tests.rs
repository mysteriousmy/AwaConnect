//! Exercise the complete inner TLS boundary with disposable device identities.
//! Both correct and substituted peers chain to the same issuer.
use crate::{engine::reason, http, identity, model::*, store::Store};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use rcgen::{
    BasicConstraints, CertificateParams, DnType, ExtendedKeyUsagePurpose, IsCa, Issuer, KeyPair,
    KeyUsagePurpose,
};
use tokio::io::{AsyncReadExt, AsyncWriteExt, duplex};
use tokio::time::{Duration, timeout};

pub(crate) struct TestCa {
    root: Vec<u8>,
    devices: Vec<u8>,
    signer: Issuer<'static, KeyPair>,
}
impl TestCa {
    pub(crate) fn new() -> Self {
        fn authority(name: &str) -> (Vec<u8>, Issuer<'static, KeyPair>) {
            let mut p = CertificateParams::new(vec![]).unwrap();
            p.is_ca = IsCa::Ca(BasicConstraints::Constrained(0));
            p.distinguished_name.push(DnType::CommonName, name);
            p.key_usages.push(KeyUsagePurpose::KeyCertSign);
            let key = KeyPair::generate().unwrap();
            let cert = p.self_signed(&key).unwrap();
            (cert.der().to_vec(), Issuer::new(p, key))
        }
        let (root, _) = authority("control");
        let (devices, signer) = authority("devices");
        Self {
            root,
            devices,
            signer,
        }
    }
    pub(crate) fn peer(&self) -> (String, identity::Identity) {
        let dir = tempfile::tempdir().unwrap();
        let store = Store::lock(dir.path().join("device"), true).unwrap();
        let profile = store.init("device".into()).unwrap();
        let mut params = CertificateParams::new(vec![PEER_NAME.to_owned()]).unwrap();
        params.extended_key_usages = vec![
            ExtendedKeyUsagePurpose::ServerAuth,
            ExtendedKeyUsagePurpose::ClientAuth,
        ];
        params.key_usages = vec![KeyUsagePurpose::DigitalSignature];
        let cert = params
            .signed_by(&store.key().unwrap(), &self.signer)
            .unwrap();
        let membership = Membership {
            endpoint: "https://127.0.0.1:7443".into(),
            instance: digest(&self.root),
            root: STANDARD.encode(&self.root),
            issuer: STANDARD.encode(&self.devices),
            certificate: STANDARD.encode(cert.der()),
            expires: now() + 300,
        };
        let identity = identity::Identity::build(&store, &profile.id, &membership).unwrap();
        (profile.id, identity)
    }
}

#[test]
fn preferred_ports_require_explicit_peer_protocol_support() {
    use identity::PeerProtocol;
    for (alpn, supports_ports) in [("awaconnect-data/6", false), ("awaconnect-data/7", true)] {
        let protocol = PeerProtocol::negotiated(Some(alpn.as_bytes()), false).unwrap();
        assert!(protocol.startup() && protocol.receipts() && protocol.groups());
        assert!(!protocol.multiplex());
        assert_eq!(protocol.port_hints(), supports_ports);
    }
    for (alpn, supports_ports) in [("awaconnect-tcp/2", false), ("awaconnect-tcp/3", true)] {
        assert!(PeerProtocol::negotiated(Some(alpn.as_bytes()), false).is_err());
        let protocol = PeerProtocol::negotiated(Some(alpn.as_bytes()), true).unwrap();
        assert!(protocol.multiplex() && protocol.groups());
        assert_eq!(protocol.port_hints(), supports_ports);
    }
}

#[tokio::test]
async fn substituted_authorized_device_cannot_impersonate_either_side() {
    let ca = TestCa::new();
    let (a_id, a) = ca.peer();
    let (b_id, b) = ca.peer();
    let (third_id, _) = ca.peer();
    for (x, y, expected_left) in [(&third_id, &a_id, true), (&b_id, &third_id, false)] {
        let (left, right) = duplex(16384);
        let (caller, receiver) = tokio::join!(
            http::peer_tls(&a, x, true, left),
            http::peer_tls(&b, y, false, right)
        );
        let err = if expected_left {
            caller.err()
        } else {
            receiver.err()
        }
        .expect("unexpectedly trusted a different certificate");
        assert_eq!(reason(&err), "identity_mismatch");
    }
}

#[tokio::test]
async fn same_label_and_san_from_different_instance_are_rejected() {
    let (a_id, a) = TestCa::new().peer();
    let (b_id, b) = TestCa::new().peer();
    let (left, right) = duplex(16384);
    let (client, server) = tokio::join!(
        http::peer_tls(&a, &b_id, true, left),
        http::peer_tls(&b, &a_id, false, right)
    );
    assert_eq!(reason(&client.err().unwrap()), "peer_tls");
    assert!(server.is_err());
}

#[tokio::test]
async fn legacy_relay_negotiates_without_video_receipts_in_either_direction() {
    let ca = TestCa::new();
    for legacy_client in [true, false] {
        let (a_id, mut a) = ca.peer();
        let (b_id, mut b) = ca.peer();
        if legacy_client {
            std::sync::Arc::make_mut(&mut a.client).alpn_protocols =
                vec![b"awaconnect-data/4".to_vec()];
        } else {
            std::sync::Arc::make_mut(&mut b.server).alpn_protocols =
                vec![b"awaconnect-data/4".to_vec()];
        }
        let (left, right) = duplex(65536);
        let (client, server) = tokio::join!(
            http::peer_tls(&a, &b_id, true, left),
            http::peer_tls(&b, &a_id, false, right)
        );
        for (_, protocol) in [client.unwrap(), server.unwrap()] {
            assert!(protocol.groups() && !protocol.receipts());
        }
    }
}

#[tokio::test]
async fn v5_relay_keeps_receipts_without_startup_in_both_directions() {
    let ca = TestCa::new();
    for legacy_client in [true, false] {
        let (a_id, mut a) = ca.peer();
        let (b_id, mut b) = ca.peer();
        let legacy = vec![b"awaconnect-data/5".to_vec(), b"awaconnect-data/4".to_vec()];
        if legacy_client {
            std::sync::Arc::make_mut(&mut a.client).alpn_protocols = legacy;
        } else {
            std::sync::Arc::make_mut(&mut b.server).alpn_protocols = legacy;
        }
        let (left, right) = duplex(65536);
        let (client, server) = tokio::join!(
            http::peer_tls(&a, &b_id, true, left),
            http::peer_tls(&b, &a_id, false, right)
        );
        for (_, protocol) in [client.unwrap(), server.unwrap()] {
            assert!(protocol.groups() && protocol.receipts() && !protocol.startup());
        }
    }
}

#[tokio::test]
async fn relay_only_handles_tls_records_and_agents_receive_exact_bytes() {
    let ca = TestCa::new();
    let (a_id, a) = ca.peer();
    let (b_id, b) = ca.peer();
    let (left, mut ingress) = duplex(16384);
    let (mut egress, right) = duplex(16384);
    let relay = tokio::spawn(async move {
        let mut dump = Vec::new();
        let mut to_b = [0; 4096];
        let mut to_a = [0; 4096];
        loop {
            tokio::select! {
                Ok(n)=ingress.read(&mut to_b)=>{
                    if n==0{break;}
                    dump.extend_from_slice(&to_b[..n]);
                    if egress.write_all(&to_b[..n]).await.is_err(){break;}
                }
                Ok(n)=egress.read(&mut to_a)=>{
                    if n==0{break;}
                    dump.extend_from_slice(&to_a[..n]);
                    if ingress.write_all(&to_a[..n]).await.is_err(){break;}
                }
            }
        }
        dump
    });
    let marker = format!("independent-transfer-{}", id(32));
    timeout(Duration::from_secs(5), async {
        let (client, server) = tokio::join!(
            http::peer_tls(&a, &b_id, true, left),
            http::peer_tls(&b, &a_id, false, right)
        );
        let ((mut client, left_protocol), (mut server, right_protocol)) =
            (client.unwrap(), server.unwrap());
        assert!(left_protocol.extended() && right_protocol.extended());
        assert!(left_protocol.receipts() && right_protocol.receipts());
        assert!(left_protocol.startup() && right_protocol.startup());
        let mut data = vec![0; marker.len()];
        client.write_all(marker.as_bytes()).await.unwrap();
        client.flush().await.unwrap();
        server.read_exact(&mut data).await.unwrap();
        assert_eq!(data, marker.as_bytes());
        server.write_all(&data).await.unwrap();
        server.flush().await.unwrap();
        data.fill(0);
        client.read_exact(&mut data).await.unwrap();
        assert_eq!(data, marker.as_bytes());
        drop((client, server));
        let outer = relay.await.unwrap();
        assert!(outer.len() > 2 * marker.len());
        assert!(!outer.windows(marker.len()).any(|b| b == marker.as_bytes()));
    })
    .await
    .unwrap();
}

#[test]
fn names_match_all_v1_bmp_units() {
    let ranges: Vec<[u16; 2]> =
        serde_json::from_str(include_str!("../../Protocol/name-v1.json")).unwrap();
    let mut allowed = [false; 65536];
    for [start, end] in ranges {
        allowed[start as usize..=end as usize].fill(true);
    }
    for (unit, &valid) in allowed.iter().enumerate() {
        if let Some(c) = char::from_u32(unit as u32) {
            assert_eq!(name_ok(&format!("a{c}b")), valid, "U+{unit:04X}");
        } else {
            assert!(!valid);
        }
    }
    assert!(name_ok(&"书".repeat(48)));
    for name in [
        "",
        " ",
        " a",
        "a ",
        "𠀀",
        "A\u{345}",
        "Ⅷ",
        "²",
        &"书".repeat(49),
    ] {
        assert!(!name_ok(name));
    }
}

#[test]
fn shared_codes_match_client_vectors() {
    #[derive(serde::Deserialize)]
    struct Vector {
        case: String,
        valid: bool,
        code: String,
    }
    let vectors: Vec<Vector> =
        serde_json::from_str(include_str!("../../Protocol/share-v1.json")).unwrap();
    for v in vectors {
        let decoded = Share::decode(&v.code);
        assert_eq!(decoded.is_ok(), v.valid, "{}", v.case);
        if let Ok(share) = decoded {
            assert_eq!(share.encode().unwrap(), v.code);
        }
    }
}

#[test]
fn policies_and_parsers_fail_closed() {
    for bad in [
        "http://localhost",
        "https://a:b@example.invalid",
        "https://example.invalid/?bad",
        "https://example.invalid:0",
    ] {
        assert!(identity::https(bad).is_err());
    }
    for addr in [
        "0.0.0.0:1000",
        "127.0.0.1:0",
        "224.0.0.2:8181",
        "169.254.169.254:80",
        "[::ffff:127.0.0.1]:80",
        "[::1%1]:80",
        "[fe80::1]:22",
        "[::]:22",
        "203.0.113.11:22",
    ] {
        assert!(!local_target(addr.parse().unwrap()), "{addr}");
    }
    assert!(!loopback_listener("[::1%1]:80".parse().unwrap()));
    assert!(loopback_listener("[::1]:0".parse().unwrap()));
    for action in [
        r#"{"op":"status","unknown":1}"#,
        r#"{"op":"logout","token":"ignored"}"#,
        r#"{"op":"trust","id":"a","id":"b"}"#,
    ] {
        assert!(serde_json::from_str::<crate::api::Action>(action).is_err());
    }
    assert_eq!(Mode::Relay.combine(Mode::Direct), None);
    assert_eq!(Mode::Direct.combine(Mode::Relay), None);
    assert_eq!(Mode::Auto.combine(Mode::Relay), Some(Mode::Relay));
    assert!(Share::decode("awa1.AA").is_err());
    assert!(Share::decode(&"a".repeat(2049)).is_err());
}

#[test]
fn native_service_cancellation_is_sticky_and_per_run() {
    use crate::{awa_create_v1, awa_free_v1, awa_run_v1, awa_stop_v1};
    let temp = tempfile::tempdir().unwrap();
    let first = temp.path().join("first");
    let second = temp.path().join("second");
    let old = awa_create_v1();
    let current = awa_create_v1();
    let start = |ctx, path: &std::path::Path| {
        let args = serde_json::to_vec(&[
            "run",
            "--data",
            path.to_str().unwrap(),
            "--init-name",
            "service",
        ])
        .unwrap();
        // SAFETY: the two handles below outlive this test call and its scoped thread.
        unsafe { awa_run_v1(ctx, args.as_ptr(), args.len()) }
    };
    // SAFETY: no release until both invocations have returned.
    unsafe {
        awa_stop_v1(old);
        assert_eq!(start(old, &first), 0);
        assert!(!first.exists());
        let running = &*current;
        std::thread::scope(|scope| {
            let worker = scope.spawn(|| start(running, &second));
            let ipc = second.join(crate::store::IPC);
            let limit = std::time::Instant::now() + Duration::from_secs(4);
            while !ipc.exists() && !worker.is_finished() && std::time::Instant::now() < limit {
                std::thread::sleep(Duration::from_millis(5));
            }
            let started = ipc.exists();
            awa_stop_v1(old);
            let unaffected = !running.0.is_cancelled();
            awa_stop_v1(current);
            awa_stop_v1(current);
            assert_eq!(worker.join().unwrap(), 0);
            assert!(started);
            assert!(unaffected);
            assert!(!ipc.exists());
        });
        awa_free_v1(old);
        awa_free_v1(current);
    }
}

#[test]
fn v1_control_accepts_only_unambiguous_frames() {
    for json in [
        r#"{"op":"accept","op":"deny"}"#,
        r#"{"op":"open","revision":"2"}"#,
        r#"{"op":"open","target":"127.0.0.1:9000"}"#,
        r#"{"op":null}"#,
        r#"{"Op":"accept"}"#,
        r#"{"op":"ready","candidates":["127.1:6000"]}"#,
    ] {
        assert!(serde_json::from_str::<Signal>(json).is_err());
    }
}
