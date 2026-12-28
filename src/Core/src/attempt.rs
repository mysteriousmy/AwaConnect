//! Passive timing for the latest local use of a listener. No network probes,
//! raw IDs of sessions or peers, addresses, byte buffers, or persistence.
use crate::model::now;
use serde_json::{Value, json};
use std::{sync::OnceLock, time::Instant};

pub struct Attempt {
    pub stop: tokio_util::sync::CancellationToken,
    at: u64,
    start: Instant,
    granted: OnceLock<u64>,
    channel: OnceLock<(&'static str, u64, &'static str)>,
    ready: OnceLock<u64>,
    reply: OnceLock<u64>,
    ended: OnceLock<Option<&'static str>>,
}

#[cfg(test)]
#[test]
fn only_retry_unopened_catalog_transports() {
    let attempt = Attempt::new();
    attempt.finish(Some("direct_unreachable"));
    assert_eq!(attempt.discovery_error(), "direct_unreachable");
    let opened = Attempt::new();
    opened.encrypted(true, "quic");
    opened.finish(Some("path_timeout"));
    assert_eq!(opened.discovery_error(), "discovery_failed");
    for error in ["identity_mismatch", "peer_tls", "revoked", "forbidden"] {
        let denied = Attempt::new();
        denied.finish(Some(error));
        assert_eq!(denied.discovery_error(), error);
    }
}

impl Attempt {
    pub fn new() -> Self {
        Self {
            stop: tokio_util::sync::CancellationToken::new(),
            at: now(),
            start: Instant::now(),
            granted: OnceLock::new(),
            channel: OnceLock::new(),
            ready: OnceLock::new(),
            reply: OnceLock::new(),
            ended: OnceLock::new(),
        }
    }

    fn elapsed(&self) -> u64 {
        self.start.elapsed().as_micros() as u64
    }

    pub fn granted(&self) {
        self.granted.get_or_init(|| self.elapsed());
    }

    pub fn grant_us(&self) -> Option<u64> {
        self.granted.get().copied()
    }

    pub fn encrypted(&self, direct: bool, carrier: &'static str) {
        self.channel.get_or_init(|| {
            (
                if direct { "direct" } else { "relay" },
                self.elapsed(),
                carrier,
            )
        });
    }

    pub fn ready(&self) {
        self.ready.get_or_init(|| self.elapsed());
    }

    // Called on the payload path. The clock is read once, including for
    // a valid zero-length UDP reply. An empty TCP read never calls this.
    #[inline]
    pub fn replied(&self) {
        self.reply.get_or_init(|| self.elapsed());
    }

    pub fn finish(&self, error: Option<&'static str>) {
        let _ = self.ended.set(error);
    }

    // Only a failed transport before the encrypted catalog request may
    // trigger another round. Parsing, policy and identity errors are final.
    pub fn discovery_error(&self) -> &'static str {
        match self.ended.get().copied().flatten() {
            Some(
                e @ ("direct_unreachable" | "peer_unreachable" | "relay_unreachable"
                | "path_timeout" | "retry_traversal" | "app_fallback"),
            ) if self.channel.get().is_none() => e,
            Some(
                e @ ("forbidden" | "peer_tls" | "identity_mismatch" | "peer_protocol" | "expired"
                | "revoked" | "tcp_unavailable" | "relay_disabled" | "relay_unavailable"
                | "helper_unavailable" | "path_conflict"),
            ) => e,
            _ => "discovery_failed",
        }
    }

    pub fn view(&self, route: &str) -> Value {
        // Read in reverse order. A reply must never be displayed ahead of
        // channel setup, even if another worker just marked that reply.
        let ended = self.ended.get();
        let reply = self.reply.get();
        let ready = self.ready.get();
        let channel = self.channel.get();
        json!({
            "route": route, "at": self.at, "grantUs": self.granted.get(),
            "path": channel.map(|v| v.0), "channelUs": channel.map(|v| v.1),
            "carrier": channel.map(|v| v.2),
            "targetUs": ready, "replyUs": reply,
            "finished": ended.is_some(), "error": ended.copied().flatten()
        })
    }
}
