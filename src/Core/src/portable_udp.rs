//! Compatibility transport for Winsock providers without ECN / ancillary data.
//! This changes only the OS datagram adapter. Quinn still owns all QUIC state,
//! congestion control, verification, encryption, MTU limits and retransmits.
use quinn::{
    AsyncUdpSocket, UdpPoller,
    udp::{RecvMeta, Transmit},
};
use std::{
    fmt,
    future::Future,
    io::{self, IoSliceMut},
    net::SocketAddr,
    pin::Pin,
    sync::Arc,
    task::{Context, Poll, ready},
};
use tokio::{io::ReadBuf, net::UdpSocket};

#[derive(Debug)]
pub(crate) struct PlainUdp(pub UdpSocket);

type Wait = Pin<Box<dyn Future<Output = io::Result<()>> + Send + Sync>>;
struct Writable {
    socket: Arc<PlainUdp>,
    waiter: Option<Wait>,
}
impl fmt::Debug for Writable {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("UDP write readiness")
    }
}
impl UdpPoller for Writable {
    fn poll_writable(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        if self.waiter.is_none() {
            let socket = self.socket.clone();
            self.waiter = Some(Box::pin(async move { socket.0.writable().await }));
        }
        let outcome = ready!(self.waiter.as_mut().unwrap().as_mut().poll(cx));
        self.waiter = None;
        Poll::Ready(outcome)
    }
}
impl AsyncUdpSocket for PlainUdp {
    fn create_io_poller(self: Arc<Self>) -> Pin<Box<dyn UdpPoller>> {
        Box::pin(Writable {
            socket: self,
            waiter: None,
        })
    }

    fn try_send(&self, transmit: &Transmit<'_>) -> io::Result<()> {
        // max_transmit_segments() is one. Never concatenate independent payloads.
        if transmit
            .segment_size
            .is_some_and(|size| size < transmit.contents.len())
        {
            return Err(io::Error::from(io::ErrorKind::InvalidInput));
        }
        let len = self
            .0
            .try_send_to(transmit.contents, transmit.destination)?;
        if len == transmit.contents.len() {
            Ok(())
        } else {
            Err(io::Error::from(io::ErrorKind::WriteZero))
        }
    }

    fn poll_recv(
        &self,
        cx: &mut Context<'_>,
        bufs: &mut [IoSliceMut<'_>],
        meta: &mut [RecvMeta],
    ) -> Poll<io::Result<usize>> {
        for _ in 0..16 {
            let mut data = ReadBuf::new(&mut bufs[0]);
            match ready!(self.0.poll_recv_from(cx, &mut data)) {
                Ok(source) => {
                    let len = data.filled().len();
                    if len == 0 {
                        continue;
                    }
                    meta[0] = RecvMeta {
                        addr: source,
                        len,
                        stride: len,
                        ecn: None,
                        dst_ip: None,
                    };
                    return Poll::Ready(Ok(1));
                }
                // Windows can surface ICMP port-unreachable and oversized
                // datagrams on an unconnected UDP socket shared across peers.
                Err(e)
                    if matches!(
                        e.kind(),
                        io::ErrorKind::ConnectionReset | io::ErrorKind::ConnectionRefused
                    ) || crate::pump::truncated_datagram(&e) =>
                {
                    continue;
                }
                Err(e) => return Poll::Ready(Err(e)),
            }
        }
        cx.waker().wake_by_ref();
        Poll::Pending
    }

    fn local_addr(&self) -> io::Result<SocketAddr> {
        self.0.local_addr()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn fallback_preserves_bound_port_and_datagram_boundaries() {
        let a = Arc::new(PlainUdp(UdpSocket::bind("127.0.0.1:0").await.unwrap()));
        let b = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let mut poller = a.clone().create_io_poller();
        std::future::poll_fn(|cx| poller.as_mut().poll_writable(cx))
            .await
            .unwrap();
        a.try_send(&Transmit {
            destination: b.local_addr().unwrap(),
            ecn: None,
            contents: b"hello",
            segment_size: None,
            src_ip: None,
        })
        .unwrap();
        let mut raw = [0; 32];
        let (len, addr) = b.recv_from(&mut raw).await.unwrap();
        assert_eq!(addr, a.local_addr().unwrap());
        assert_eq!(&raw[..len], b"hello");
        b.send_to(&[], addr).await.unwrap();
        for item in [b"one", b"two"] {
            b.send_to(item, addr).await.unwrap();
        }
        for item in [b"one", b"two"] {
            let mut meta = [RecvMeta::default()];
            let n = std::future::poll_fn(|cx| {
                a.poll_recv(cx, &mut [IoSliceMut::new(&mut raw)], &mut meta)
            })
            .await
            .unwrap();
            assert_eq!(n, 1);
            assert_eq!(meta[0].addr, b.local_addr().unwrap());
            assert_eq!(&raw[..meta[0].len], item);
        }
    }
}
