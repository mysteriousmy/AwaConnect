use super::*;

const FRESH: u64 = SAMPLE_LIFETIME;

pub(crate) struct AddressHalf {
    peer: String,
    fingerprint: String,
    network: usize,
    expires: u64,
    side: Side,
}

enum Side {
    Export(Bundle),
    Import(Remote),
}

impl AddressHalf {
    pub(crate) fn export(peer: &str, fingerprint: &str, at: u64, mut samples: Bundle) -> Self {
        samples.expires = samples.expires.min(at.saturating_add(FRESH));
        Self {
            peer: peer.to_owned(),
            fingerprint: fingerprint.to_owned(),
            network: samples.network,
            expires: samples.expires,
            side: Side::Export(samples),
        }
    }
    pub(crate) fn import(
        peer: &str,
        fingerprint: &str,
        expires: u64,
        nonce: &str,
        hints: &mut Hints,
    ) -> Option<Self> {
        // Even if the local user opted out, do not persist temporary hints.
        let remote = Remote::take(nonce, hints)?;
        Some(Self {
            peer: peer.to_owned(),
            fingerprint: fingerprint.to_owned(),
            network: connectivity::generation(),
            expires: expires.min(remote.at.saturating_add(FRESH)),
            side: Side::Import(remote),
        })
    }
    pub(super) fn expired(&self) -> bool {
        self.network != connectivity::generation() || self.expires <= now()
    }
    pub(crate) fn peer(&self) -> &str {
        &self.peer
    }
}

impl FileChecks {
    // Called only after the authenticated import or local export succeeded.
    // Keep one unfinished refresh. Never consume a pending QR confirmation.
    pub(crate) fn update(&mut self, next: AddressHalf) -> bool {
        self.prune();
        if next.expired() || self.matched.is_some() {
            return false;
        }
        let Some(other) = self.update.take().filter(|old| {
            old.peer == next.peer
                && matches!(
                    (&old.side, &next.side),
                    (Side::Export(_), Side::Import(_)) | (Side::Import(_), Side::Export(_))
                )
        }) else {
            self.update = Some(next);
            return false;
        };
        let (own, other) = if matches!(other.side, Side::Export(_)) {
            (other, next)
        } else {
            (next, other)
        };
        let (Side::Export(mut bundle), Side::Import(remote)) = (own.side, other.side) else {
            return false;
        };
        // Both ends have the same two signed fingerprints, in either order.
        // Neither a previously received packet nor an old addressed file
        // can authenticate an indication in a different refresh.
        bundle.expires = bundle.expires.min(other.expires);
        let issuer = own.fingerprint < other.fingerprint;
        let (first, second) = if issuer {
            (own.fingerprint, other.fingerprint)
        } else {
            (other.fingerprint, own.fingerprint)
        };
        let ticket = format!("update/{first}/{second}");
        let Some(mut exchange) = remote.bind(bundle, own.peer, issuer, ticket) else {
            return false;
        };
        exchange.committed = true;
        exchange.refresh = true;
        self.matched = Some(exchange);
        true
    }
}

#[cfg(test)]
mod tests {
    use super::super::tests::{SLOTS, signed, sockets};
    use super::*;

    fn mine(peer: &str, id: &str) -> AddressHalf {
        AddressHalf::export(peer, id, now(), sockets())
    }
    fn theirs(peer: &str, id: &str) -> AddressHalf {
        let mut hints = signed();
        let half = AddressHalf::import(peer, id, now() + 120, SLOTS, &mut hints).unwrap();
        assert_eq!(hints.udp.len(), 2);
        half
    }

    #[test]
    fn address_refresh_is_one_use_and_independent_of_order() {
        let mut a = FileChecks::default();
        let mut b = FileChecks::default();
        assert!(!a.update(mine("b", "left")));
        assert!(!b.update(theirs("a", "left")));
        assert!(a.update(theirs("b", "right")));
        assert!(b.update(mine("a", "right")));
        let x = a.matched.take().unwrap();
        let y = b.matched.take().unwrap();
        assert!(x.committed && y.committed && x.issuer != y.issuer);
        assert!(x.refresh && y.refresh);
        assert_eq!(x.ticket, y.ticket);
        assert!(!a.update(theirs("b", "right")));
        assert!(a.matched.is_none());
        assert!(a.update(mine("b", "new")));
        assert_ne!(a.matched.as_ref().unwrap().ticket, x.ticket);
    }

    #[test]
    fn refresh_cannot_cross_peers_networks_expiry_or_inflight_approval() {
        let mut files = FileChecks::default();
        assert!(!files.update(mine("a", "local")));
        assert!(!files.update(theirs("b", "remote")));
        let mut old = mine("b", "stale");
        old.expires = now();
        assert!(!files.update(old));
        let mut moved = mine("b", "moved");
        moved.network = moved.network.wrapping_add(1);
        assert!(!files.update(moved));
        files.issue("offer", Some(sockets()));
        files.prepare("offer", "reply", "other", SLOTS, &mut signed());
        assert!(!files.update(mine("b", "fresh")));
        let pending = files.matched.as_ref().unwrap();
        assert_eq!(pending.ticket, "reply");
        assert!(!pending.committed && !pending.refresh);
    }
}
