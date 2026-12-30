//! Observations from one QUIC socket. A second port on a single IP
//! tests port sensitivity only; it cannot establish address independence.
use crate::{
    connectivity,
    engine::{Engine, State},
    http::Routes,
    model::{Mode, Signal},
};
use serde_json::{Value, json};
use std::{
    net::SocketAddr,
    time::{Duration, Instant},
};

pub(crate) struct NatProfile {
    server: SocketAddr,
    alternate: Option<SocketAddr>,
    shared: bool,
    network: usize,
    first_deadline: Instant,
    primary_at: Option<Instant>,
    secondary: Option<(Instant, SocketAddr)>,
    local_port: u16,
}
impl NatProfile {
    pub(crate) fn new(node: &Engine, routes: &Routes, hello: &Signal) -> Option<Self> {
        if hello.traversal != Some(1)
            || node.opts.mode == Mode::Relay
            || node.direct.get().is_none()
        {
            return None;
        }
        let server = std::iter::once(routes.remote)
            .chain(routes.alternate.map(|(_, r)| r))
            .find(|a| a.is_ipv4() && a.port() >= 1024)?;
        let alternate = hello
            .stun_alt_port
            .filter(|&p| p >= 1024 && p != server.port())
            .map(|p| SocketAddr::new(server.ip(), p));
        Some(Self {
            server,
            alternate,
            shared: alternate.is_some_and(|a| Some(a.port()) == hello.quic_port),
            network: connectivity::generation(),
            first_deadline: Instant::now() + Duration::from_millis(500),
            primary_at: None,
            secondary: None,
            local_port: node.direct.get()?.ports()[0],
        })
    }
    pub(crate) fn alternate(&self) -> Option<SocketAddr> {
        self.alternate
    }
    pub(crate) fn allows_single(&self) -> bool {
        self.shared || self.alternate.is_none()
    }
    pub(crate) fn relay_changed(&mut self, msg: &Signal) -> bool {
        // A dedicated observer is independent of the relay lifecycle.
        if !self.allows_single() {
            return false;
        }
        let next = msg
            .stun_alt_port
            .filter(|&p| Some(p) == msg.quic_port && p >= 1024 && p != self.server.port())
            .map(|p| SocketAddr::new(self.server.ip(), p));
        if next == self.alternate {
            return false;
        }
        self.shared = next.is_some();
        self.alternate = next;
        self.secondary = None;
        true
    }
    pub(crate) fn primary(&mut self) {
        self.primary_at = Some(Instant::now());
    }
    pub(crate) fn pending(&self) -> Option<Duration> {
        if self.primary_at.is_some() || self.network != connectivity::generation() {
            return None;
        }
        self.first_deadline.checked_duration_since(Instant::now())
    }
    pub(crate) fn secondary(&mut self, addr: SocketAddr) {
        if self.alternate.is_some() && addr.is_ipv4() {
            self.secondary = Some((Instant::now(), addr));
        }
    }
    fn current(&self) -> bool {
        self.network == connectivity::generation()
            && self
                .primary_at
                .is_some_and(|t| t.elapsed() < Duration::from_secs(32))
    }
    pub(crate) fn controller(&self) -> Option<SocketAddr> {
        self.current().then_some(self.server)
    }
    fn mapping(
        primary: SocketAddr,
        same_ip: Option<SocketAddr>,
        other: Option<SocketAddr>,
    ) -> &'static str {
        if [same_ip, other]
            .into_iter()
            .flatten()
            .any(|a| a.ip() != primary.ip())
        {
            return "exitChanged";
        }
        if same_ip.is_some_and(|a| a.port() != primary.port()) {
            return "addressPort";
        }
        match (same_ip, other) {
            (Some(_), Some(a)) if a != primary => "address",
            (Some(_), Some(_)) => "independent",
            (Some(_), None) => "sameHost",
            (None, Some(a)) if a != primary => "changed",
            (None, Some(_)) => "same",
            _ => "unknown",
        }
    }
    fn recent_alternate(&self) -> Option<SocketAddr> {
        let primary_at = self.primary_at?;
        self.secondary
            .filter(|(at, _)| {
                at.elapsed().abs_diff(primary_at.elapsed()) < Duration::from_millis(2500)
            })
            .map(|p| p.1)
    }
    // A hint for scheduling only. Two ports on one host cannot establish
    // whether this mapping also survives a change of destination IP.
    pub(crate) fn port_changes(&self, st: &State) -> Option<bool> {
        let primary = st.observed[0]?;
        let other = self.recent_alternate()?;
        (self.current() && st.online() && primary.ip() == other.ip()).then_some(primary != other)
    }
    pub(crate) fn view(&self, st: &State) -> Option<Value> {
        if !self.current() || !st.online() {
            return None;
        }
        let primary = st.observed[0]?;
        let primary_at = self.primary_at?;
        let same_ip = self.recent_alternate();
        let other = st.comparison.candidate(st);
        let points = 1 + usize::from(same_ip.is_some()) + usize::from(other.is_some());
        let preserved = std::iter::once(primary)
            .chain(same_ip)
            .chain(other)
            .all(|a| a.port() == self.local_port);
        Some(
            json!({"mapping": Self::mapping(primary,same_ip,other), "points":points, "canRetry":true,
            "preserved":preserved,"age":primary_at.elapsed().as_secs()}),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn relay_changes_expire_only_the_optional_observation() {
        let server: SocketAddr = "192.0.2.2:7443".parse().unwrap();
        let mut profile = NatProfile {
            server,
            alternate: None,
            shared: false,
            network: connectivity::generation(),
            first_deadline: Instant::now(),
            primary_at: Some(Instant::now()),
            secondary: None,
            local_port: 44003,
        };
        let mut change = Signal::new("relayConfig", "");
        change.stun_alt_port = Some(7444);
        change.quic_port = Some(7445);
        assert!(!profile.relay_changed(&change));
        change.quic_port = Some(7444);
        assert!(profile.relay_changed(&change));
        assert!(profile.allows_single());
        assert_eq!(
            profile.alternate(),
            Some(SocketAddr::new(server.ip(), 7444))
        );
        profile.secondary("192.0.2.25:50000".parse().unwrap());
        assert!(!profile.relay_changed(&change));
        assert!(profile.recent_alternate().is_some());
        let disabled = Signal::new("relayConfig", "");
        assert!(profile.relay_changed(&disabled));
        assert!(profile.recent_alternate().is_none());
        profile.alternate = Some(SocketAddr::new(server.ip(), 7445));
        assert!(!profile.allows_single());
        assert!(!profile.relay_changed(&change));
        assert_eq!(profile.alternate().unwrap().port(), 7445);
    }

    #[test]
    fn one_host_does_not_establish_independence() {
        let a = SocketAddr::from(([192, 0, 2, 10], 37000));
        let b = SocketAddr::new(a.ip(), 37501);
        let c = SocketAddr::from(([192, 0, 2, 11], 37000));
        assert_eq!(NatProfile::mapping(a, None, None), "unknown");
        assert_eq!(NatProfile::mapping(a, Some(a), None), "sameHost");
        assert_eq!(NatProfile::mapping(a, Some(a), Some(a)), "independent");
        assert_eq!(NatProfile::mapping(a, None, Some(b)), "changed");
        assert_eq!(NatProfile::mapping(a, Some(a), Some(b)), "address");
        assert_eq!(NatProfile::mapping(a, Some(b), None), "addressPort");
        assert_eq!(NatProfile::mapping(a, Some(a), Some(c)), "exitChanged");
    }
}
