//! Reconnect in bounded exponential backoff. Only a fully synchronized member
//! snapshot enables new flows. Old readers cannot refresh a new generation.
use crate::{
    direct::Direct,
    engine::{Engine, reason},
    flow, http,
    model::*,
};
use anyhow::{Context, Result, bail, ensure};
use futures_util::{SinkExt, StreamExt};
use std::{
    collections::{BTreeMap, VecDeque},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::{
    sync::mpsc,
    time::{interval, sleep, timeout},
};
use tokio_tungstenite::tungstenite::Message;

// A delayed reply must match a recent challenge on this exact WebSocket.
// Keep a bounded history so the faster outage cadence does not starve links
// whose RTT is greater than the interval between two challenges.
#[derive(Default)]
struct Heartbeats(VecDeque<(String, Instant)>);

impl Heartbeats {
    fn issue(&mut self, at: Instant) -> Signal {
        let mut msg = Signal::new("ping", "");
        msg.nonce = id(8);
        if self.0.len() == 12 {
            self.0.pop_front();
        }
        self.0.push_back((msg.nonce.clone(), at));
        msg
    }

    fn acknowledge(&mut self, nonce: &str, at: Instant) -> Option<Duration> {
        let index = self.0.iter().position(|(n, _)| n == nonce)?;
        let age = at.saturating_duration_since(self.0[index].1);
        self.0.drain(..=index);
        (age < Duration::from_secs(6)).then_some(age)
    }
}

#[cfg(test)]
#[test]
fn heartbeat_rejects_stale_wrong_and_duplicate_replies() {
    let mut p = Heartbeats::default();
    let base = Instant::now();
    let first = p.issue(base);
    let second = p.issue(base + Duration::from_millis(500));
    let third = p.issue(base + Duration::from_secs(1));
    let answer = base + Duration::from_millis(1250);
    assert_eq!(p.acknowledge("other", answer), None);
    assert_eq!(
        p.acknowledge(&second.nonce, answer),
        Some(Duration::from_millis(750))
    );
    assert_eq!(p.acknowledge(&first.nonce, answer), None);
    assert_eq!(p.acknowledge(&second.nonce, answer), None);
    assert_eq!(
        p.acknowledge(&third.nonce, base + Duration::from_secs(7)),
        None
    );
    let replaced = p.issue(base);
    for _ in 0..12 {
        p.issue(base);
    }
    assert_eq!(p.acknowledge(&replaced.nonce, base), None);
}

fn renewal_due(expires: u64, time: u64) -> bool {
    expires > time && expires - time <= 30 * 86400
}

async fn manage_certificate(node: Arc<Engine>) {
    let mut next = Instant::now();
    loop {
        tokio::select! {
            _=node.shutdown.cancelled()=>return,
            _=sleep(Duration::from_secs(5))=>{}
        }
        if Instant::now() < next {
            continue;
        }
        let due = {
            let st = node.state();
            st.online()
                && st
                    .profile
                    .center
                    .as_ref()
                    .is_some_and(|m| renewal_due(m.expires, now()))
        };
        if due {
            let ok = crate::api::execute(&node, crate::api::Action::Renew {})
                .await
                .is_ok();
            if !ok {
                node.state().event("renewal_failed", None);
            }
            next = Instant::now() + Duration::from_secs(if ok { 86400 } else { 3600 });
        } else if node.state().online() {
            next = Instant::now() + Duration::from_secs(3600);
        }
    }
}

#[cfg(test)]
#[test]
fn renewal_window_ends_at_expiry() {
    assert!(!renewal_due(999, 1000));
    assert!(!renewal_due(1000, 1000));
    assert!(renewal_due(1001, 1000));
    assert!(renewal_due(1000 + 30 * 86400, 1000));
    assert!(!renewal_due(1001 + 30 * 86400, 1000));
}

pub async fn supervise(node: Arc<Engine>) {
    loop {
        if node.identity.get().is_some() {
            break;
        }
        tokio::select! {
            _=node.shutdown.cancelled()=>return,
            _=node.changed.notified()=>{},
        }
    }
    // Prevent missing a trust update between constructing Direct and
    // installing its live endpoints on the first pairing.
    let startup = node.operations.lock().await;
    let identity = node.identity.get().unwrap();
    if node.state().profile.center.is_some() {
        tokio::spawn(manage_certificate(node.clone()));
    }
    if node.opts.mode != Mode::Relay {
        match Direct::create(&identity, &node) {
            Ok(direct) => {
                let _ = node.direct.set(direct);
                node.direct.get().unwrap().start(&node);
                crate::direct::traversal::files::activate(&node);
            }
            Err(e) => node.state().event(reason(&e), None),
        }
    }
    drop(startup);
    if node.opts.mode != Mode::Relay {
        for v6 in [false, true] {
            tokio::spawn(crate::tcp::supervise(node.clone(), v6));
        }
    }
    if node.state().profile.personal.pair.is_some() {
        crate::pairing::start(&node);
        node.paired_addresses.notify_one();
        node.shutdown.cancelled().await;
        return;
    }
    {
        let [v4, v6] = crate::pairing::local_ips(&node);
        let mut st = node.state();
        let local = st
            .profile
            .center
            .as_ref()
            .and_then(|m| crate::identity::https(&m.endpoint).ok())
            .and_then(|url| {
                url.host_str()?
                    .trim_matches(['[', ']'])
                    .parse::<std::net::IpAddr>()
                    .ok()
            })
            .filter(|ip| ip.is_loopback());
        st.local = local.or(v4).or(v6);
        st.alternate = v6.filter(|ip| Some(*ip) != st.local);
    }
    let mut wait = 250u64;
    // Only transmitted over the authenticated connection. It is never a
    // credential, a resumption ticket or a substitute for a device key.
    let run = id(16);
    let mut last_local = None;
    loop {
        let connect = async {
            let (generation, endpoint, valid_until) = {
                let st = node.state();
                let center = st.profile.center.as_ref().context("not_ready")?;
                (st.generation, center.endpoint.clone(), center.expires)
            };
            let (mut ws, routes) = timeout(
                Duration::from_secs(8),
                http::control(&identity, &endpoint, &run),
            )
            .await
            .context("center_timeout")??;
            if last_local.is_some_and(|old| old != routes.local) {
                // QUIC can validate a migrated path. TCP relay sockets remain
                // tied to the obsolete source address. Release both halves on
                // the new authenticated control socket before accepting flows.
                let stranded: Vec<_> = {
                    let mut st = node.state();
                    st.event("route_changed", None);
                    st.sessions
                        .values()
                        .filter_map(|s| {
                            if *s.path.lock().unwrap() == "relay" {
                                s.stop.cancel();
                                Some(s.sid.clone())
                            } else {
                                None
                            }
                        })
                        .collect()
                };
                timeout(Duration::from_secs(2), async {
                    for sid in stranded {
                        send(&mut ws, Signal::new("close", &sid)).await?;
                    }
                    Ok::<(), anyhow::Error>(())
                })
                .await
                .context("center_timeout")??;
            }
            last_local = Some(routes.local);
            drive(&node, ws, routes, valid_until, generation).await
        };
        let mut state = tokio::select! {
            _=node.shutdown.cancelled()=>return,
            _=node.changed.notified()=>"connecting",
            outcome=connect=>match outcome {Ok(())=>"offline",Err(e)=>reason(&e)},
        };
        {
            let mut st = node.state();
            if st.phase == "online" {
                wait = 250;
            }
            // A subsequent outage does not annul an authenticated refusal.
            // An accepted control connection first enters "syncing" above.
            if st.phase == "revoked" && state != "pending" {
                state = "revoked";
            }
            if matches!(
                state,
                "revoked"
                    | "pending"
                    | "center_tls"
                    | "center_protocol"
                    | "identity_mismatch"
                    | "invalid_certificate"
                    | "forbidden"
            ) {
                st.offline.revoke();
                st.commit_offline(&node.store);
            }
            st.set_phase(state);
            st.sender = None;
            st.ping = None;
            st.observed = [None; 2];
            st.observer = None;
            st.comparison = Default::default();
            st.tcp_observer = None;
            st.tcp_paths.clear();
            // Retain the last validated local route for direct reconnection.
            // Public observations are invalidated on every controller outage.
            st.relay = false;
            for s in st.sessions.values() {
                if matches!(state, "revoked" | "pending") {
                    s.stop.cancel();
                } else {
                    s.drain(&st);
                }
            }
        }
        let delay = match state {
            "pending" => 1000,
            "revoked" => 30_000,
            "connecting" => 0,
            _ => {
                let jitter = u16::from_str_radix(&id(1), 16).unwrap() as u64;
                let delay = wait + jitter;
                wait = (wait * 2).min(12_000);
                delay
            }
        };
        tokio::select! {
            _=node.shutdown.cancelled()=>return,
            _=node.changed.notified()=>{},
            interrupted=crate::connectivity::retry_delay(state, Duration::from_millis(delay))=>{
                if interrupted {
                    wait = 250;
                    node.state().event("network_available", None);
                }
            },
        }
    }
}

async fn send(ws: &mut http::Control, signal: Signal) -> Result<()> {
    let data = serde_json::to_string(&signal)?;
    timeout(Duration::from_secs(5), ws.send(Message::Text(data.into())))
        .await
        .context("center_timeout")?
        .context("offline")
}

fn synchronize(
    node: &Engine,
    members: Vec<Member>,
    sender: &mpsc::Sender<Signal>,
    generation: u64,
) -> Result<()> {
    let mut roster = BTreeMap::new();
    ensure!(members.len() <= 64, "center_protocol");
    for m in members {
        ensure!(
            name_ok(&m.name) && is_hex(&m.id, 64) && roster.insert(m.id.clone(), m).is_none(),
            "center_protocol"
        );
    }
    let mut st = node.state();
    ensure!(st.generation == generation, "connecting");
    ensure!(
        roster.get(&st.profile.id).is_some_and(|m| m.online),
        "revoked"
    );
    for s in st.sessions.values() {
        if !roster.contains_key(&s.peer) {
            s.stop.cancel();
        }
    }
    if let Some(transport) = node.direct.get() {
        for key in st.members.keys() {
            match roster.get(key) {
                None => transport.discard(key),
                Some(member) if !member.online && !st.offline_peer(key) => {
                    transport.forget_path(key)
                }
                _ => {}
            }
        }
    }
    // The complete replacement limits history to approved identities.
    // Never match by display name or copy the timestamp to a new key.
    let at = now();
    for (key, member) in &mut roster {
        member.last_seen = if member.online {
            Some(at)
        } else {
            st.members.get(key).and_then(|old| old.last_seen)
        };
    }
    st.members = roster;
    st.retain_contacts();
    st.resync_offline(&node.store);
    st.personal_status.dirty = true;
    st.sender = Some(sender.clone());
    if st.phase != "online" {
        st.synced();
    }
    st.set_phase("online");
    Ok(())
}

// A v4-only controller cannot observe IPv6. A UDP route lookup does not
// transmit anything. Offer a single OS-selected global address, never a
// ULA, a link-local address or a synthetic address from enumerating adapters.
fn peer_alternate(routes: &http::Routes, direct: bool) -> Option<std::net::IpAddr> {
    if let Some((local, _)) = routes.alternate {
        return Some(local);
    }
    if !direct || routes.local.is_loopback() || routes.remote.is_ipv6() {
        return None;
    }
    crate::offline::guess_ip(true)
        .filter(|ip| matches!(ip, std::net::IpAddr::V6(v6) if v6.octets()[0] & 0xe0 == 0x20))
}

async fn drive(
    node: &Arc<Engine>,
    mut ws: http::Control,
    mut routes: http::Routes,
    valid_until: u64,
    previous: u64,
) -> Result<()> {
    let (tx, rx) = mpsc::channel(512);
    // Keep the pending send across select cancellation. A TCP observation
    // must never prevent the reader from processing a revoke or a new grant.
    let outgoing = futures_util::stream::unfold(rx, |mut queue| async move {
        let mut msg = queue.recv().await?;
        crate::tcp::complete(node, &mut msg).await;
        Some((msg, queue))
    });
    tokio::pin!(outgoing);
    let alternate = peer_alternate(&routes, node.direct.get().is_some());
    let generation = {
        let mut st = node.state();
        ensure!(st.generation == previous, "connecting");
        st.generation = st.generation.wrapping_add(1);
        st.local = Some(routes.local);
        st.alternate = alternate;
        st.observed = [None; 2];
        st.observer = None;
        st.comparison = Default::default();
        st.tcp_observer = crate::tcp::Observer::new(&routes);
        st.set_phase("syncing");
        st.generation
    };
    let mut tick = interval(Duration::from_secs(4));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let mut probe = interval(Duration::from_secs(15));
    probe.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let mut last = Instant::now();
    let mut pings = Heartbeats::default();
    let mut nonce = None::<String>;
    loop {
        tokio::select! {
            msg=ws.next()=>{
                let message=msg.context("offline")?.context("offline")?;
                match message {
                    Message::Text(bytes)=>{
                        let msg:Signal=serde_json::from_str(&bytes).context("center_protocol")?;
                        match msg.op.as_str() {
                            "hello" if nonce.is_none()=>{
                                ensure!(is_hex(&msg.nonce,24),"center_protocol");
                                let port=msg.stun_port.context("center_protocol")?;
                                node.state().carriers=crate::carriers::Available::new(
                                    msg.carrier=="tcp,wss,h2",
                                    msg.quic_port.filter(|p|*p>=1024).map(|p|std::net::SocketAddr::new(routes.remote.ip(),p)),
                                );
                                routes.remote.set_port(port);
                                if let Some((_,ref mut other))=routes.alternate { other.set_port(port); }
                                let observer=crate::stun::profile::NatProfile::new(node,&routes,&msg);
                                if let (Some(d), Some(server))=(node.direct.get(),observer.as_ref().and_then(|o|o.alternate())) {
                                    d.probe(server,&msg.nonce);
                                }
                                node.state().observer=observer;
                                node.state().proof_key=msg.proof;
                                node.state().relay=msg.relay.context("center_protocol")? && node.opts.mode!=Mode::Direct;
                                if let Some(d)=node.direct.get(){d.discover(&routes,&msg.nonce);}
                                nonce=Some(msg.nonce);
                            }
                            "relayConfig" if nonce.is_some()=>{
                                // The authenticated center can change its port, never
                                // redirect a client to an arbitrary third-party host.
                                let refresh = {
                                    let mut st=node.state();
                                    if st.generation!=generation || !st.carriers.extended {continue;}
                                    st.set_relay_endpoint(msg.quic_port.filter(|p|*p>=1024)
                                        .map(|p|std::net::SocketAddr::new(routes.remote.ip(),p)));
                                    st.observer.as_mut().and_then(|o| {
                                        if o.relay_changed(&msg) {o.alternate()} else {None}
                                    })
                                };
                                if let (Some(server),Some(d),Some(key))=(refresh,node.direct.get(),nonce.as_ref()) {
                                    d.discover(&routes,key);
                                    d.probe(server,key);
                                }
                            }
                            "roster" if nonce.is_some()=>{
                                synchronize(node,msg.devices.context("center_protocol")?,&tx,generation)?;
                                crate::tcp::measure(node);
                            }
                            "observed" if nonce.is_some()=>{
                                if let Some(addr)=msg.candidates.first().filter(|a|a.is_ipv4()==routes.remote.is_ipv4() || routes.alternate.is_some()){
                                    let mut st=node.state();
                                    st.observed[usize::from(addr.is_ipv6())]=Some(*addr);
                                    if addr.is_ipv4() && let Some(o)=st.observer.as_mut() {
                                        let first=o.pending().is_some();
                                        o.primary();
                                        if first {node.address_arrived.notify_waiters();}
                                    }
                                }
                            }
                            "observedAlt" if nonce.is_some()=>{
                                if let Some(addr)=msg.candidates.first() && let Some(o)=node.state().observer.as_mut() {o.secondary(*addr);}
                            }
                            "personalChanged" => node.state().personal_status.dirty=true,
                            "requestPermits" if node.state().phase=="online"=>{
                                let mut st=node.state();
                                if st.approved(&msg.peer){st.offline.due=0;}
                            },
                            "permit" if node.state().phase=="online"=>{let _=node.state().receive_permit(msg);},
                            "pong"=>{
                                if let Some(rtt)=pings.acknowledge(&msg.nonce, Instant::now()) {
                                    last=Instant::now();
                                    let mut st=node.state();
                                    ensure!(st.generation == generation, "connecting");
                                    st.ping=Some(rtt.as_micros().min(u32::MAX as u128) as u32);
                                    st.synced();
                                }
                            }
                            _ if node.state().phase=="online"=>flow::receive(node,msg),
                            _=>bail!("center_protocol"),
                        }
                    }
                    Message::Ping(_)=>{
                        timeout(Duration::from_secs(5),ws.flush()).await.context("center_timeout")?
                            .context("offline")?;
                    }
                    Message::Pong(_)=>{},
                    Message::Close(Some(frame)) if u16::from(frame.code)==4001 && frame.reason=="revoked" => {
                        // This socket is authenticated to the pinned controller.
                        // Stop authorization immediately, even if the next dial
                        // fails. The close acknowledgement is best effort only.
                        {
                            let mut st=node.state();
                            st.set_phase("revoked");
                            for s in st.sessions.values(){s.stop.cancel();}
                        }
                        let _=timeout(Duration::from_millis(120),ws.flush()).await;
                        bail!("revoked");
                    },
                    Message::Close(_)=>return Ok(()),
                    _=>bail!("center_protocol"),
                }
            }
            Some(msg)=outgoing.next()=>send(&mut ws,msg).await?,
            _=tick.tick()=>{
                ensure!(last.elapsed()<Duration::from_secs(12),"center_timeout");
                // A TCP socket can still appear healthy after a Wi-Fi change.
                // Query the kernel's route to our own center without transmitting.
                // Reconnect on a changed source, but keep a working socket when
                // local UDP route lookup is unavailable.
                if let Some((selected,_))=http::route_for(routes.remote)
                    && selected!=routes.local {
                    bail!("connecting");
                }
                // After two missed intervals new authorizations pause. Keep
                // probing while the original stream can still recover.
                if last.elapsed()>=Duration::from_secs(7) {
                    tick.reset_after(Duration::from_millis(500));
                }
                send(&mut ws, pings.issue(Instant::now())).await?;
                let state=node.state();
                if state.profile.center.as_ref().is_some_and(|m|m.expires<=now()){bail!("revoked");}
                // Reauthenticate with the renewed leaf when idle. While the
                // old connection is live, the server still caps its leases.
                if state.sessions.is_empty() && state.profile.center.as_ref().is_some_and(|m|m.expires>valid_until){
                    bail!("connecting");
                }
            }
            _=probe.tick()=>{
                crate::tcp::measure(node);
                if let (Some(d),Some(nonce))=(node.direct.get(),nonce.as_ref()) {
                    d.discover(&routes,nonce);
                    if let Some(server)=node.state().observer.as_ref().and_then(|o|o.alternate()) {
                        d.probe(server,nonce);
                    }
                    if routes.alternate.is_none() {
                        let next=peer_alternate(&routes, true);
                        let mut st=node.state();
                        if st.alternate!=next {
                            st.alternate=next;
                            st.offline.due=0;
                        }
                    }
                }
            }
        }
    }
}
