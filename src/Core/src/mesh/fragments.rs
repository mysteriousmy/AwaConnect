//! Inner IPv4 fragments, independent of the QUIC datagram framing. One table
//! per authenticated session. Never hand incomplete or overlapping data to a
//! host kernel. There is no timer, allocation or table lookup for normal IP.
use super::packet::checksum;
use std::time::{Duration, Instant};

const MAX_SETS: usize = 8;
const MAX_BYTES: usize = 192 * 1024;
const MAX_PARTS: usize = 64;
const LIFE: Duration = Duration::from_secs(5);

type Key = ([u8; 8], u8, [u8; 2]);

#[derive(Default)]
pub(super) struct Fragments {
    pending: Vec<Set>,
}

struct Set {
    key: Key,
    deadline: Instant,
    head: Option<[u8; 20]>,
    parts: Vec<(usize, Box<[u8]>)>,
    total: Option<usize>,
    bytes: usize,
    invalid: bool,
}
impl Set {
    fn reject(&mut self) {
        // Keep a tombstone until the original deadline. A trailing fragment
        // cannot restart an invalidated datagram by reusing its ID.
        self.invalid = true;
        self.parts.clear();
        self.bytes = 0;
    }
}

impl Fragments {
    pub(super) fn accept(&mut self, p: &[u8]) -> Option<Vec<u8>> {
        self.at(p, Instant::now())
    }
    // The packet filter has checked addresses, protocol, offset, alignment,
    // checksum, MTU, and the 16-bit length bound on start + p.len().
    fn at(&mut self, p: &[u8], now: Instant) -> Option<Vec<u8>> {
        let key = (p[12..20].try_into().ok()?, p[9], [p[4], p[5]]);
        let field = u16::from_be_bytes([p[6], p[7]]);
        let start = usize::from(field & 0x1fff) * 8;
        let last = field & 0x2000 == 0;
        let data = &p[20..];
        let end = start + data.len();
        self.pending.retain(|s| s.deadline > now);
        if self.pending.iter().map(|s| s.bytes).sum::<usize>() + data.len() > MAX_BYTES {
            return None;
        }
        let index = match self.pending.iter().position(|s| s.key == key) {
            Some(i) => i,
            None if self.pending.len() >= MAX_SETS => return None,
            None => {
                self.pending.push(Set {
                    key,
                    deadline: now + LIFE,
                    head: None,
                    parts: vec![],
                    total: None,
                    bytes: 0,
                    invalid: false,
                });
                self.pending.len() - 1
            }
        };
        let set = &mut self.pending[index];
        if set.invalid {
            return None;
        }
        if set.parts.len() >= MAX_PARTS
            || set.total.is_some_and(|n| last || end >= n)
            || set.parts.iter().any(|(offset, part)| {
                let prev_end = offset + part.len();
                (last && prev_end > end) || (start < prev_end && *offset < end)
            })
        {
            set.reject();
            return None;
        }
        if start == 0 {
            set.head = Some(p[..20].try_into().ok()?);
        }
        if last {
            set.total = Some(end);
        }
        set.parts.push((start, data.into()));
        set.bytes += data.len();
        if set.total != Some(set.bytes) {
            return None;
        }
        let set = self.pending.swap_remove(index);
        let len = set.bytes + 20;
        let mut message = vec![0; len];
        message[..20].copy_from_slice(&set.head?);
        message[2..4].copy_from_slice(&u16::try_from(len).ok()?.to_be_bytes());
        message[6..8].fill(0);
        message[10..12].fill(0);
        let sum = checksum(&message[..20]);
        message[10..12].copy_from_slice(&sum.to_be_bytes());
        for (offset, part) in set.parts {
            message[20 + offset..20 + offset + part.len()].copy_from_slice(&part);
        }
        Some(message)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn part(id: u8, start: u16, more: bool, len: usize) -> Vec<u8> {
        let mut p = vec![id; len + 20];
        p[6..8].copy_from_slice(&(start | if more { 0x2000 } else { 0 }).to_be_bytes());
        p
    }
    #[test]
    fn reverse_order_overlap_duplicate_gap_and_timeout() {
        let t = Instant::now();
        let a = part(3, 0, true, 24);
        let b = part(3, 3, false, 13);
        let mut f = Fragments::default();
        assert!(f.at(&b, t).is_none());
        let output = f.at(&a, t).unwrap();
        assert_eq!(output.len(), 57);
        assert_eq!(checksum(&output[..20]), 0);
        assert_eq!(&output[6..8], &[0, 0]);
        for bad in [&a, &part(3, 2, false, 13), &part(3, 1, true, 8)] {
            let mut f = Fragments::default();
            assert!(f.at(&a, t).is_none());
            assert!(f.at(bad, t).is_none());
            assert!(f.at(&b, t).is_none());
            assert!(f.at(&b, t + LIFE).is_none());
            assert!(f.at(&a, t + LIFE).is_some());
        }
        assert!(f.at(&a, t).is_none());
        assert!(f.at(&part(3, 4, false, 8), t).is_none());
        assert!(f.at(&b, t + LIFE).is_none());
        assert_eq!(f.pending.len(), 1);
    }
    #[test]
    fn flood_is_bounded_per_session() {
        let mut f = Fragments::default();
        let now = Instant::now();
        for id in 1..255 {
            for offset in 0..40 {
                f.at(&part(id, offset * 160, true, 1280), now);
            }
        }
        assert!(f.pending.len() <= MAX_SETS);
        assert!(f.pending.iter().map(|s| s.bytes).sum::<usize>() <= MAX_BYTES);
        f.at(&part(10, 0, true, 8), now + LIFE);
        assert_eq!(f.pending.len(), 1);
    }
}
