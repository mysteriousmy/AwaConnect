//! Authenticated, local-link address refresh. Multicast contains no names,
//! addresses, stable ids or service lists. The unicast signature only grants
//! a short-lived hint; the peer is still authenticated on the data channel.
use crate::{direct, engine::Engine, model::*, offline::Hints, pairing};
use anyhow::{Context, Result, ensure};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use rcgen::PublicKeyData;
use socket2::{Domain, Socket, Type};
use std::{
    collections::BTreeMap,
    net::{IpAddr, Ipv4Addr, SocketAddr},
    sync::Arc,
    time::Duration,
};
use tokio::{net::UdpSocket, time::interval};

const GROUP: Ipv4Addr = Ipv4Addr::new(239, 255, 43, 15);
const PORT: u16 = 44937;
const SIZE: usize = 384;
const PERIOD: u64 = 6;

fn open(local: Ipv4Addr) -> Result<(UdpSocket, UdpSocket)> {
    fn socket(ip: Ipv4Addr, port: u16) -> Result<Socket> {
        let s = Socket::new(Domain::IPV4, Type::DGRAM, None)?;
        s.set_nonblocking(true)?;
        if port != 0 {
            s.set_reuse_address(true)?;
        }
        s.bind(&SocketAddr::from((ip, port)).into())?;
        Ok(s)
    }
    let listener = socket(Ipv4Addr::UNSPECIFIED, PORT)?;
    listener.join_multicast_v4(&GROUP, &local)?;
    let query = socket(local, 0)?;
    query.set_multicast_if_v4(&local)?;
    query.set_multicast_ttl_v4(1)?;
    Ok((
        UdpSocket::from_std(listener.into())?,
        UdpSocket::from_std(query.into())?,
    ))
}
fn tag(net: &str, client: &str, host: &str, nonce: &str) -> String {
    digest(format!("awa-lan1/{net}/{client}/{host}/{nonce}").as_bytes())[..32].into()
}
fn local_peer(local: Ipv4Addr, from: SocketAddr) -> bool {
    let IpAddr::V4(ip) = from.ip() else {
        return false;
    };
    ip.is_private() && ip != local && direct::allowed(from, false)
}
fn answer(node: &Engine, local: Ipv4Addr, key: &str, request: &[u8]) -> Result<String> {
    ensure!(
        request.len() == SIZE && request[69..].iter().all(|b| *b == 0),
        "invalid_request"
    );
    let query = std::str::from_utf8(&request[..69])?;
    let mut fields = query.split('.');
    let (Some("AL1"), Some(nonce), Some(check), None) =
        (fields.next(), fields.next(), fields.next(), fields.next())
    else {
        anyhow::bail!("invalid_request")
    };
    ensure!(is_hex(nonce, 32) && is_hex(check, 32), "invalid_request");
    let (udp, tcp) = {
        let st = node.state();
        let net = st.profile.network_id().context("not_ready")?;
        ensure!(
            st.profile.personal.lan
                && st
                    .profile
                    .trusted
                    .keys()
                    .any(|k| st.offline_peer(k) && tag(net, k, &st.profile.id, nonce) == check),
            "forbidden"
        );
        (
            node.direct.get().context("not_ready")?.ports()[0],
            if st.profile.personal.tcp {
                st.tcp_ports[0]
            } else {
                0
            },
        )
    };
    let body = format!("AL2.{nonce}.{check}.{udp}.{tcp}.{key}");
    let signature = pairing::sign(&node.store, format!("{body}|{local}").as_bytes())?;
    let msg = format!("{body}.{signature}");
    ensure!(msg.len() <= SIZE, "capacity");
    Ok(msg)
}
fn accept(
    node: &Engine,
    waiting: &mut BTreeMap<String, (String, String, u64)>,
    from: SocketAddr,
    packet: &[u8],
) -> Result<()> {
    let (body, sig) = std::str::from_utf8(packet)?
        .rsplit_once('.')
        .context("invalid_request")?;
    let fields = body.split('.').collect::<Vec<_>>();
    let ["AL2", nonce, check, udp, tcp, key] = fields.as_slice() else {
        anyhow::bail!("invalid_request")
    };
    let (peer, expected, expires) = waiting.get(*nonce).context("invalid_request")?;
    ensure!(check == expected && *expires > now(), "expired");
    pairing::verify(peer, key, format!("{body}|{}", from.ip()).as_bytes(), sig)?;
    let parse = |value: &str| -> Result<Vec<SocketAddr>> {
        if value == "0" {
            return Ok(vec![]);
        }
        let addr = SocketAddr::new(from.ip(), value.parse()?);
        ensure!(direct::allowed(addr, false), "invalid_request");
        Ok(vec![addr])
    };
    let mut hint = Hints::new(parse(udp)?, parse(tcp)?);
    hint.expires = now() + 3 * PERIOD;
    let mut st = node.state();
    ensure!(
        st.profile.personal.lan && st.offline_peer(peer),
        "forbidden"
    );
    if !st.nearby.get(peer).is_some_and(|h| h.expires > now()) {
        st.event("lan_found", None);
    }
    st.nearby.insert(peer.clone(), hint);
    waiting.remove(*nonce);
    Ok(())
}
fn enabled(node: &Engine) -> Option<Ipv4Addr> {
    let st = node.state();
    if !st.profile.personal.lan || !st.profile.trusted.keys().any(|p| st.offline_peer(p)) {
        return None;
    }
    drop(st);
    crate::interfaces::lan()
}
async fn listen(node: &Engine, local: Ipv4Addr) -> Result<()> {
    let (listener, socket) = open(local)?;
    node.state().discovery_port = PORT;
    let key = STANDARD.encode(node.store.key()?.subject_public_key_info());
    let mut waiting = BTreeMap::new();
    let mut tick = interval(Duration::from_secs(2));
    let (mut buf, mut reply) = ([0u8; SIZE + 1], [0u8; SIZE + 1]);
    let mut budget = 64u8;
    let mut next = 0;
    let mut index = 0;
    loop {
        tokio::select! {
            _=node.shutdown.cancelled()=>return Ok(()),
            _=tick.tick()=>{
                if enabled(node)!=Some(local){return Ok(())}
                budget=64;
                if now()<next{continue}
                next=now()+PERIOD;
                waiting.clear();
                let queries={
                    let mut st=node.state();
                    st.nearby.retain(|_,h|h.expires>now());
                    let net=st.profile.network_id().context("not_ready")?;
                    let peers:Vec<_>=st.profile.trusted.keys().filter(|p|st.offline_peer(p)).collect();
                    let mut messages=Vec::new();
                    for _ in 0..peers.len().min(12){
                        let peer=peers[index%peers.len()];
                        index=index.wrapping_add(1);
                        let nonce=id(16);
                        let check=tag(net,&st.profile.id,peer,&nonce);
                        let mut msg=[0;SIZE];
                        msg[..69].copy_from_slice(format!("AL1.{nonce}.{check}").as_bytes());
                        waiting.insert(nonce,(peer.clone(),check,next));
                        messages.push(msg);
                    }
                    messages
                };
                for q in queries{let _=socket.send_to(&q,(GROUP,PORT)).await;}
            },
            event=listener.recv_from(&mut buf),if budget>0=>{
                let (n,from)=event?;
                budget-=1;
                if local_peer(local,from)&&let Ok(msg)=answer(node,local,&key,&buf[..n]){
                    let _=socket.send_to(msg.as_bytes(),from).await;
                }
            },
            event=socket.recv_from(&mut reply),if budget>0=>{
                let (n,from)=event?;
                budget-=1;
                if n<=SIZE && local_peer(local,from){
                    let _=accept(node,&mut waiting,from,&reply[..n]);
                }
            }
        }
    }
}
pub async fn run(node: Arc<Engine>) {
    if node.opts.mode == Mode::Relay {
        return;
    }
    let mut poll = interval(Duration::from_secs(2));
    loop {
        tokio::select! {_=node.shutdown.cancelled()=>break,_=poll.tick()=>{}}
        if let Some(ip) = enabled(&node) {
            if listen(&node, ip).await.is_err() {
                node.state().event("lan_unavailable", None);
            }
            let mut state = node.state();
            state.discovery_port = 0;
            state.nearby.clear();
            poll.reset();
        }
    }
}
