//! Application datagrams are independent. Never concatenate partial messages,
//! acknowledge fragments, or share reassembly state across granted sessions.
use crate::model::MAX_DATAGRAM;
use bytes::{Bytes, BytesMut};
use std::{
    collections::VecDeque,
    time::{Duration, Instant},
};

// Bound incomplete messages across all peers, in addition to per-flow limits.
static INCOMPLETE: tokio::sync::Semaphore =
    tokio::sync::Semaphore::const_new(if cfg!(target_pointer_width = "32") {
        2 * 1024 * 1024
    } else {
        16 * 1024 * 1024
    });
pub const CHUNK: usize = 1100;
pub const HEADER: usize = 7; // index+1, sequence, complete size
pub const MAX_WIRE: usize = 2048;
const TTL: Duration = Duration::from_millis(250);
const SLOTS: usize = if cfg!(target_pointer_width = "32") {
    8
} else {
    24
};
const _: () = assert!(MAX_DATAGRAM.div_ceil(CHUNK) < 32);

pub fn encode(sid: &[u8; 16], seq: u32, message: &[u8], index: usize) -> BytesMut {
    let begin = index * CHUNK;
    let end = (begin + CHUNK).min(message.len());
    let mut piece = BytesMut::with_capacity(16 + HEADER + end - begin);
    piece.extend_from_slice(sid);
    piece.extend_from_slice(&[index as u8 + 1]);
    piece.extend_from_slice(&seq.to_be_bytes());
    piece.extend_from_slice(&(message.len() as u16).to_be_bytes());
    piece.extend_from_slice(&message[begin..end]);
    piece
}

struct Parts {
    at: Instant,
    seq: u32,
    bits: u32,
    buffer: BytesMut,
    _bytes: tokio::sync::SemaphorePermit<'static>,
}

#[derive(Default)]
pub struct Reassembly {
    open: VecDeque<Parts>,
}

impl Reassembly {
    pub fn deadline(&self) -> Option<Instant> {
        self.open.front().map(|p| p.at + TTL)
    }
    pub fn expire(&mut self, now: Instant) -> usize {
        let before = self.open.len();
        while self.deadline().is_some_and(|end| now >= end) {
            self.open.pop_front();
        }
        before - self.open.len()
    }
    pub fn receive(&mut self, packet: Bytes, now: Instant) -> Result<Option<Bytes>, ()> {
        if packet.first() == Some(&0) && packet.len() <= MAX_WIRE {
            return Ok(Some(packet.slice(1..)));
        }
        if packet.len() <= HEADER || packet[0] == 0 {
            return Err(());
        }
        let offset = usize::from(packet[0] - 1);
        let seq = u32::from_be_bytes(packet[1..5].try_into().unwrap());
        let length = u16::from_be_bytes([packet[5], packet[6]]) as usize;
        let begin = offset * CHUNK;
        if !(CHUNK + 1..=MAX_DATAGRAM).contains(&length)
            || begin >= length
            || packet.len() != HEADER + (length - begin).min(CHUNK)
        {
            return Err(());
        }
        self.expire(now);
        let index = match self.open.iter().position(|p| p.seq == seq) {
            Some(i) => i,
            None => {
                if self.open.len() >= SLOTS {
                    self.open.pop_front();
                }
                let bytes = INCOMPLETE.try_acquire_many(length as u32).map_err(|_| ())?;
                self.open.push_back(Parts {
                    _bytes: bytes,
                    at: now,
                    seq,
                    bits: 0,
                    buffer: BytesMut::zeroed(length),
                });
                self.open.len() - 1
            }
        };
        let p = &mut self.open[index];
        if p.buffer.len() != length || p.bits & (1 << offset) != 0 {
            return Err(());
        }
        p.bits |= 1 << offset;
        p.buffer[begin..begin + packet.len() - HEADER].copy_from_slice(&packet[HEADER..]);
        if p.bits == (1 << length.div_ceil(CHUNK)) - 1 {
            return Ok(Some(self.open.remove(index).unwrap().buffer.freeze()));
        }
        Ok(None)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reorder_duplicate_expire_and_bound_allocations() {
        let data: Vec<_> = (0..MAX_DATAGRAM).map(|n| n as u8).collect();
        let packet = |seq, i| encode(&[7; 16], seq, &data, i).freeze().slice(16..);
        let mut rx = Reassembly::default();
        let now = Instant::now();
        for i in (1..data.len().div_ceil(CHUNK)).rev() {
            assert_eq!(rx.receive(packet(1, i), now), Ok(None));
            assert!(rx.receive(packet(1, i), now).is_err());
        }
        assert_eq!(&rx.receive(packet(1, 0), now).unwrap().unwrap()[..], &data);
        for i in 2..80 {
            rx.receive(packet(i, 0), now).unwrap();
        }
        assert_eq!(rx.open.len(), SLOTS);
        rx.receive(packet(79, 1), now + TTL).unwrap();
        assert_eq!(rx.open.len(), 1);
        assert_eq!(rx.open[0].bits, 2);
        assert_eq!(rx.expire(now + TTL + TTL), 1);
        assert_eq!(rx.deadline(), None);
        for bytes in [
            vec![],
            vec![1],
            vec![255; HEADER + 1],
            vec![0; MAX_WIRE + 1],
        ] {
            assert!(rx.receive(Bytes::from(bytes), now + TTL).is_err());
        }
        assert_eq!(
            rx.receive(Bytes::from_static(&[0]), now + TTL),
            Ok(Some(Bytes::new()))
        );
    }
}
