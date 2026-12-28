//! Optional second observation on an already published UDP listener.
//! There is no UDP response. Only the authenticated controller knows
//! whether the 12-byte transaction is a live primary observation ticket.
use quinn::{
    AsyncUdpSocket, UdpPoller,
    udp::{RecvMeta, Transmit},
};
use std::{
    io::{self, IoSliceMut},
    net::{IpAddr, SocketAddr},
    pin::Pin,
    sync::Arc,
    task::{Context, Poll, ready},
    time::{Duration, Instant},
};
use tokio::sync::mpsc;

pub(super) type Observe = extern "C" fn(usize, u32, u16, *const u8);
const PREFIX: [u8; 8] = [0, 1, 0, 0, 0x21, 0x12, 0xa4, 0x42];
const LIMIT: usize = 256;

#[derive(Debug)]
struct Sample {
    ip: u32,
    port: u16,
    nonce: [u8; 12],
}

#[derive(Debug)]
pub(super) struct Shared {
    transport: Arc<dyn AsyncUdpSocket>,
    tx: mpsc::Sender<Sample>,
}

impl Shared {
    pub(super) fn new(transport: Arc<dyn AsyncUdpSocket>, observe: Observe, ctx: usize) -> Self {
        let (tx, mut rx) = mpsc::channel::<Sample>(128);
        // Keep the broker lock and managed allocations off the Quinn
        // task. A full queue drops optional samples, never relay data.
        tokio::spawn(async move {
            let mut since = Instant::now();
            let mut count = 0;
            while let Some(sample) = rx.recv().await {
                if since.elapsed() >= Duration::from_secs(1) {
                    since = Instant::now();
                    count = 0;
                }
                if count >= LIMIT {
                    continue;
                }
                count += 1;
                let _ = tokio::task::spawn_blocking(move || {
                    observe(ctx, sample.ip, sample.port, sample.nonce.as_ptr());
                })
                .await;
            }
        });
        Self { transport, tx }
    }
}

fn extract(tx: &mpsc::Sender<Sample>, addr: SocketAddr, packet: &[u8]) -> bool {
    if packet.len() != 20 || !packet.starts_with(&PREFIX) {
        return false;
    }
    if let IpAddr::V4(ip) = addr.ip().to_canonical()
        && addr.port() >= 1024
    {
        let mut nonce = [0; 12];
        nonce.copy_from_slice(&packet[8..]);
        let _ = tx.try_send(Sample {
            ip: u32::from_be_bytes(ip.octets()),
            port: addr.port(),
            nonce,
        });
    }
    true
}

impl AsyncUdpSocket for Shared {
    fn create_io_poller(self: Arc<Self>) -> Pin<Box<dyn UdpPoller>> {
        self.transport.clone().create_io_poller()
    }
    fn try_send(&self, t: &Transmit<'_>) -> io::Result<()> {
        self.transport.try_send(t)
    }
    fn local_addr(&self) -> io::Result<SocketAddr> {
        self.transport.local_addr()
    }
    fn max_transmit_segments(&self) -> usize {
        self.transport.max_transmit_segments()
    }
    fn max_receive_segments(&self) -> usize {
        self.transport.max_receive_segments()
    }
    fn may_fragment(&self) -> bool {
        self.transport.may_fragment()
    }
    fn poll_recv(
        &self,
        cx: &mut Context<'_>,
        bufs: &mut [IoSliceMut<'_>],
        meta: &mut [RecvMeta],
    ) -> Poll<io::Result<usize>> {
        let n = ready!(self.transport.poll_recv(cx, bufs, meta))?;
        for (m, buf) in meta.iter_mut().zip(bufs).take(n) {
            if m.len == 20 || m.stride == 20 {
                m.len = filter(&self.tx, m.addr, &mut buf[..m.len], m.stride);
            }
        }
        Poll::Ready(Ok(n))
    }
}

// Preserve any unrelated datagrams when the OS coalesces a receive.
fn filter(tx: &mpsc::Sender<Sample>, addr: SocketAddr, buf: &mut [u8], stride: usize) -> usize {
    let mut kept = 0;
    for offset in (0..buf.len()).step_by(stride.max(1)) {
        let end = (offset + stride.max(1)).min(buf.len());
        if !extract(tx, addr, &buf[offset..end]) {
            if kept != offset {
                buf.copy_within(offset..end, kept);
            }
            kept += end - offset;
        }
    }
    kept
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn observations_are_exact_bounded_and_do_not_consume_other_traffic() {
        let (tx, mut rx) = mpsc::channel(1);
        let peer = "[::ffff:192.0.2.1]:40001".parse().unwrap();
        let mut data = [0x40u8; 75];
        data[..8].copy_from_slice(&PREFIX);
        data[8..20].fill(7);
        data[40..48].copy_from_slice(&PREFIX);
        data[60..].fill(9);
        assert_eq!(filter(&tx, peer, &mut data, 20), 35);
        assert_eq!(&data[..20], &[0x40; 20]);
        assert_eq!(&data[20..35], &[9; 15]);
        let sample = rx.try_recv().unwrap();
        assert_eq!(sample.ip.to_be_bytes(), [192, 0, 2, 1]);
        assert_eq!(sample.port, 40001);
        assert_eq!(sample.nonce, [7; 12]);
        assert!(rx.try_recv().is_err());
        let mut request = [0; 20];
        request[..8].copy_from_slice(&PREFIX);
        assert!(!extract(&tx, peer, &request[..19]));
        assert!(extract(&tx, "[::1]:42001".parse().unwrap(), &request));
        assert!(extract(&tx, "192.0.2.1:53".parse().unwrap(), &request));
        assert!(rx.try_recv().is_err());
    }
}
