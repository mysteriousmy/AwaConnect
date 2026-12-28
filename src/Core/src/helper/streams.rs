//! A helper can witness the TCP listener's mapping on the existing
//! authenticated watch. Both devices must opt into TCP simultaneous
//! open. No UDP observation, service header or guessed address is used.
use super::*;
use crate::{connectivity, flow::Session, offline::Outbound, stun::refresh::public};
use std::time::Instant;
use tokio::sync::mpsc;

const COOLDOWN: Duration = Duration::from_secs(2);

pub(super) fn listener(node: &Engine, cfg: &Config) -> Option<u16> {
    if !cfg!(any(
        target_os = "linux",
        target_os = "android",
        target_os = "macos"
    )) || !public(cfg.card.address)
        || node.opts.mode == Mode::Relay
        || matches!(node.opts.udp_port, Some(1..))
    {
        return None;
    }
    let st = node.state();
    let p = &st.profile.personal;
    (st.tcp_ports[0] >= 1024
        && p.helper.as_ref() == Some(cfg)
        && p.tcp
        && p.punch
        && p.pair.is_some()
        && matches!(p.transport, Outbound::Auto | Outbound::Tcp))
    .then_some(st.tcp_ports[0])
}

#[derive(Default)]
pub(crate) struct Streams {
    local: Option<u16>,
    wake: Option<mpsc::Sender<(String, String)>>,
    endpoints: BTreeMap<String, SocketAddr>,
    last_in: Option<Instant>,
    last_out: Option<Instant>,
}

impl Streams {
    pub(super) fn attach(&mut self, port: u16, wake: mpsc::Sender<(String, String)>) {
        self.local = Some(port);
        self.wake = Some(wake);
    }
    pub(super) fn withdraw(&mut self, peer: &str) {
        self.endpoints.remove(peer);
    }
    pub(crate) fn listening(&self, st: &State) -> bool {
        let p = &st.profile.personal;
        self.local == Some(st.tcp_ports[0])
            && st.tcp_ports[0] >= 1024
            && st.helper.connected
            && st.helper.network == connectivity::generation()
            && p.tcp
            && p.punch
            && p.helper.is_some()
            && matches!(p.transport, Outbound::Auto | Outbound::Tcp)
    }
    pub(crate) fn endpoint(&self, st: &State, peer: &str) -> Option<SocketAddr> {
        let addr = *self.endpoints.get(peer)?;
        (self.listening(st) && st.profile.personal.paired(peer).is_some() && st.offline_peer(peer))
            .then_some(addr)
    }
    pub(crate) fn count(&self, st: &State) -> usize {
        self.endpoints
            .keys()
            .filter(|peer| self.endpoint(st, peer).is_some())
            .count()
    }
}

pub(crate) fn request(node: &Engine, s: &Session, targets: &[SocketAddr]) {
    if !s.outgoing || !s.is_offline() || s.is_notice() || !s.awaiting_direct() {
        return;
    }
    let mut st = node.state();
    if !s.usable_path(&st)
        || !st
            .helper
            .streams
            .endpoint(&st, &s.peer)
            .is_some_and(|a| targets.contains(&a))
    {
        return;
    }
    let stream = &mut st.helper.streams;
    if stream.last_out.is_none_or(|t| t.elapsed() >= COOLDOWN)
        && stream
            .wake
            .as_ref()
            .is_some_and(|tx| tx.try_send((s.peer.clone(), s.sid.clone())).is_ok())
    {
        stream.last_out = Some(Instant::now());
    }
}

pub(super) fn frame(node: &Engine, peer: &str, sid: &str) -> Option<[u8; 33]> {
    let st = node.state();
    let s = st.sessions.get(sid)?;
    st.helper.streams.endpoint(&st, peer)?;
    if s.peer != peer || !s.awaiting_direct() || !s.usable_path(&st) {
        return None;
    }
    let mut frame = [0; 33];
    frame[0] = 5;
    hex::decode_to_slice(peer, &mut frame[1..]).ok()?;
    Some(frame)
}

pub(super) fn receive(node: &Arc<Engine>, peer: String, addr: SocketAddr, connect: bool) {
    let mut st = node.state();
    if !public(addr)
        || !st.helper.streams.listening(&st)
        || st.profile.personal.paired(&peer).is_none()
        || !st.offline_peer(&peer)
        || st
            .profile
            .personal
            .helper
            .as_ref()
            .is_some_and(|h| h.card.address == addr)
    {
        return;
    }
    let streams = &mut st.helper.streams;
    if !connect {
        // A change of endpoint needs a withdrawal and a fresh registration.
        streams.endpoints.entry(peer).or_insert(addr);
        return;
    }
    if streams.endpoints.get(&peer) != Some(&addr)
        || streams.last_in.is_some_and(|t| t.elapsed() < COOLDOWN)
    {
        return;
    }
    streams.last_in = Some(Instant::now());
    drop(st);
    crate::tcp::assisted_reverse(node.clone(), peer, addr);
}
