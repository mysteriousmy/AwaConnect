mod receipts;

use crate::{
    engine::{DatagramDrop, Engine},
    flow::{HEADER_LEN, Link, Session},
    model::{DATAGRAM_QUEUE, MAX_DATAGRAM, Protocol},
};
use anyhow::{Result, ensure};
use bytes::BytesMut;
use portable_atomic::Ordering::Relaxed;
use std::{
    io,
    net::SocketAddr,
    pin::Pin,
    sync::Arc,
    task::{Context, Poll},
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, ReadBuf},
    net::{TcpStream, UdpSocket},
    sync::mpsc,
};

const PREFIX: usize = 17; // SID + zero for an unfragmented packet
static QUEUED: tokio::sync::Semaphore =
    tokio::sync::Semaphore::const_new(if cfg!(target_pointer_width = "32") {
        2 * 1024 * 1024
    } else {
        16 * 1024 * 1024
    });
const INITIAL_TCP: usize = 4096;
// Local enqueue-to-handoff budgets, not deadlines for delivery on the wire.
const REALTIME_QUEUE_AGE: Duration = Duration::from_millis(100);
const RELAY_QUEUE_AGE: Duration = Duration::from_millis(750);
const VIDEO_RELAY_BATCH: usize = 12 * 1024;

// recv/recvfrom on Winsock consume the offending UDP message but report
// WSAEMSGSIZE instead of returning the truncated byte count. Never retry
// its prefix or treat the next datagram as part of the same message.
pub(crate) fn truncated_datagram(error: &io::Error) -> bool {
    const WSAEMSGSIZE: i32 = 10040;
    cfg!(windows) && error.raw_os_error() == Some(WSAEMSGSIZE)
}

pub struct PendingPacket {
    data: BytesMut,
    arrived: Instant,
    _bytes: tokio::sync::SemaphorePermit<'static>,
}

// Reserve before allocating. Leave space once for either the QUIC session
// ID or the two-byte relay length, then move the same bytes to the transport.
pub fn enqueue(tx: &mpsc::Sender<PendingPacket>, payload: &[u8]) -> Result<(), DatagramDrop> {
    if payload.len() > MAX_DATAGRAM {
        return Err(DatagramDrop::Oversized);
    }
    let permit = tx.try_reserve()?;
    let bytes = QUEUED
        .try_acquire_many((PREFIX + payload.len()) as u32)
        .map_err(|_| DatagramDrop::Capacity)?;
    let mut data = BytesMut::with_capacity(PREFIX + payload.len());
    data.resize(PREFIX, 0);
    data.extend_from_slice(payload);
    permit.send(PendingPacket {
        data,
        arrived: Instant::now(),
        _bytes: bytes,
    });
    Ok(())
}

// The grant can expire while Quinn is waiting for send-buffer space. Check
// it on every poll, including after a wakeup. A cancelled send has enqueued
// no message. Do not retry a datagram over another path.
async fn send_unreliable(
    conn: &quinn::Connection,
    count: Counter<'_>,
    packet: BytesMut,
    expires: Instant,
) -> Result<Option<DatagramDrop>> {
    let mut pending = std::pin::pin!(conn.send_datagram_wait(packet.freeze()));
    let guarded = std::future::poll_fn(|cx| {
        count.check()?;
        if Instant::now() >= expires {
            return Poll::Ready(Ok(Some(DatagramDrop::Expired)));
        }
        match pending.as_mut().poll(cx) {
            Poll::Pending => Poll::Pending,
            Poll::Ready(Ok(())) => Poll::Ready(Ok(None)),
            Poll::Ready(Err(quinn::SendDatagramError::TooLarge)) => {
                Poll::Ready(Ok(Some(DatagramDrop::Oversized)))
            }
            Poll::Ready(Err(e)) => Poll::Ready(Err(e.into())),
        }
    });
    tokio::time::timeout_at(expires.into(), guarded)
        .await
        .unwrap_or(Ok(Some(DatagramDrop::Expired)))
}

pub enum Port {
    Tcp(TcpStream),
    Ip(Box<crate::mesh::PacketPort>),
    Catalog(Option<crate::catalog::Response>),
    Source {
        socket: Arc<UdpSocket>,
        source: SocketAddr,
        recv: mpsc::Receiver<PendingPacket>,
    },
    Target(Arc<UdpSocket>),
}

impl Port {
    pub async fn target(protocol: Protocol, addr: SocketAddr) -> io::Result<Self> {
        match protocol {
            Protocol::Catalog => Ok(Self::Catalog(None)),
            Protocol::Ip => Err(io::ErrorKind::InvalidInput.into()),
            Protocol::Tcp => {
                let stream = TcpStream::connect(addr).await?;
                stream.set_nodelay(true)?;
                Ok(Self::Tcp(stream))
            }
            Protocol::Udp => {
                let socket = UdpSocket::bind(if addr.is_ipv4() {
                    "0.0.0.0:0"
                } else {
                    "[::]:0"
                })
                .await?;
                socket.connect(addr).await?;
                Ok(Self::Target(Arc::new(socket)))
            }
        }
    }
}

#[derive(Clone, Copy)]
struct Counter<'a> {
    node: &'a Engine,
    session: &'a Session,
}
impl Counter<'_> {
    #[inline]
    fn check(self) -> io::Result<()> {
        if self.session.valid() {
            Ok(())
        } else {
            Err(io::ErrorKind::PermissionDenied.into())
        }
    }
    fn dropped(self, reason: DatagramDrop) {
        if self.session.video && !self.session.outgoing {
            self.session.video_drops.fetch_add(1, Relaxed);
        }
        self.node.totals.udp_drops.record(reason);
    }
    fn add(self, tx: bool, n: usize) {
        let s = self.session;
        let t = &self.node.totals;
        let (session, total) = if tx {
            (&s.sent, &t.sent)
        } else {
            if let Some(attempt) = &s.attempt {
                attempt.replied();
            }
            (&s.received, &t.received)
        };
        session.fetch_add(n as u64, Relaxed);
        total.fetch_add(n as u64, Relaxed);
        s.activity.store(s.start.elapsed().as_secs(), Relaxed);
    }
}

// Meter only application payload. copy_bidirectional handles backpressure and
// independently propagates a FIN in each direction while draining the other.
// Guard both ends of the copy. In particular a local write that was pending
// under backpressure may wake after expiry with data already in its buffer.
struct Guarded<'a, T, const METER: bool> {
    wire: T,
    count: Counter<'a>,
}
impl<T: AsyncRead + Unpin, const METER: bool> AsyncRead for Guarded<'_, T, METER> {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        self.count.check()?;
        let before = buf.filled().len();
        let result = Pin::new(&mut self.wire).poll_read(cx, buf);
        let n = buf.filled().len() - before;
        if METER && n > 0 {
            self.count.add(false, n);
        }
        result
    }
}
impl<T: AsyncWrite + Unpin, const METER: bool> AsyncWrite for Guarded<'_, T, METER> {
    fn poll_write(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<io::Result<usize>> {
        self.count.check()?;
        let result = Pin::new(&mut self.wire).poll_write(cx, buf);
        if METER
            && let Poll::Ready(Ok(n)) = result
            && n > 0
        {
            self.count.add(true, n);
        }
        result
    }
    fn poll_flush(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        self.count.check()?;
        Pin::new(&mut self.wire).poll_flush(cx)
    }
    fn poll_shutdown(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.wire).poll_shutdown(cx)
    }
}

pub async fn forward(node: &Engine, session: &Session, port: Port, link: Link) -> Result<()> {
    let count = Counter { node, session };
    match port {
        Port::Catalog(response) => crate::catalog::transfer(node, session, response, link).await,
        Port::Ip(ip) => {
            let hub = link
                .quic
                .as_ref()
                .filter(|_| session.outgoing && ip.send.prefer_direct())
                .cloned();
            let regular = datagrams(count, None, None, Some(ip.recv), Some(ip.send), link);
            if let Some(conn) = hub {
                tokio::select! {
                    result=regular=>result,
                    never=crate::mesh::peering::watch(node,session,&conn)=>match never{}
                }
            } else {
                regular.await
            }
        }
        Port::Tcp(tcp) => {
            let mut local = Guarded::<_, false> { wire: tcp, count };
            let mut wire = Guarded::<_, true> {
                wire: link.wire,
                count,
            };
            let size = if cfg!(target_pointer_width = "32") {
                16 * 1024
            } else {
                64 * 1024
            };
            tokio::io::copy_bidirectional_with_sizes(&mut local, &mut wire, size, size).await?;
            if link.quic.is_none() {
                // Retain the outer socket until the other side has consumed its
                // FIN as well. The controller sends end after both finish events.
                let _ = node.state().signal(
                    session.generation,
                    crate::model::Signal::new("finish", &session.sid),
                );
                let _ =
                    tokio::time::timeout(Duration::from_secs(3), session.stop.cancelled()).await;
                drop(wire);
            }
            Ok(())
        }
        Port::Source {
            socket,
            source,
            recv,
        } => datagrams(count, Some(socket), Some(source), Some(recv), None, link).await,
        Port::Target(socket) => datagrams(count, Some(socket), None, None, None, link).await,
    }
}

// Only called on an authorized, mutually authenticated channel. Never await
// application input: protocols with server-first banners must make progress.
// The far end consumes exactly HEADER_LEN, validates its own grant and local
// mapping, and opens the fixed target before it can pump any following bytes.
// This is still the same ordered stream, never 0-RTT or a retryable payload.
pub async fn begin(
    node: &Engine,
    session: &Session,
    port: &Port,
    link: &mut Link,
) -> io::Result<()> {
    let count = Counter { node, session };
    count.check()?;
    if matches!(port, Port::Ip(ip) if (ip.extended() && !link.supports_networks()) || (ip.routed() && !link.negotiated().routed()))
    {
        return Err(io::Error::from(io::ErrorKind::Unsupported));
    }
    let sample = matches!(port, Port::Source { .. }) && measure_video(session, link);
    let mut wire = Guarded::<_, false> {
        wire: &mut link.wire,
        count,
    };
    if let Port::Tcp(tcp) = port {
        let mut first = zeroize::Zeroizing::new(vec![0u8; HEADER_LEN + INITIAL_TCP]);
        first[..HEADER_LEN].copy_from_slice(&session.header());
        let n = match tcp.try_read(&mut first[HEADER_LEN..]) {
            Ok(n) => n,
            Err(e) if e.kind() == io::ErrorKind::WouldBlock => 0,
            Err(e) => return Err(e),
        };
        wire.write_all(&first[..HEADER_LEN + n]).await?;
        if n > 0 {
            count.add(true, n);
        }
    } else if sample {
        // The receiving app has already sent its first UDP packet. Ask
        // for a sample in the same TLS write as the authenticated request.
        let mut header = [0; HEADER_LEN + 2];
        header[..HEADER_LEN].copy_from_slice(&session.header());
        header[HEADER_LEN..].copy_from_slice(&receipts::SAMPLE.to_be_bytes());
        wire.write_all(&header).await?;
    } else {
        wire.write_all(&session.header()).await?;
        if let Port::Ip(ip) = port {
            wire.write_all(&ip.declaration()).await?;
        }
    }
    wire.flush().await
}

// A queued prefix may still be in flight when the target rejects the dial.
// Dropping the relay immediately can cancel its copy before the refusal is
// delivered. Keep the receive half alive until the initiator finishes, but
// never accept an unbounded stream or forward any of these bytes.
pub async fn refuse(link: &mut Link) {
    let _ = tokio::time::timeout(Duration::from_secs(2), async {
        link.wire.write_u8(1).await?;
        link.wire.shutdown().await?;
        let mut pending = zeroize::Zeroizing::new(vec![0u8; INITIAL_TCP + 1]);
        let mut used = 0;
        while used < pending.len() {
            let n = link.wire.read(&mut pending[used..]).await?;
            if n == 0 {
                break;
            }
            used += n;
        }
        Ok::<_, io::Error>(())
    })
    .await;
}

fn measure_video(session: &Session, link: &Link) -> bool {
    session.video && !link.direct && link.carrier == "h2" && link.negotiated().startup()
}

async fn datagrams(
    count: Counter<'_>,
    socket: Option<Arc<UdpSocket>>,
    source: Option<SocketAddr>,
    local: Option<mpsc::Receiver<PendingPacket>>,
    adapter: Option<crate::mesh::Writer>,
    link: Link,
) -> Result<()> {
    let mut key = [0; 16];
    let node = count.node;
    hex::decode_to_slice(&count.session.sid, &mut key)?;
    // QUIC has a separate ordered stream for the lifetime of each UDP
    // association. Carry only a per-route counter there, never media bytes.
    // Older peers continue to see precisely the original empty stream.
    let reports = link.quic.is_some() && count.session.video && link.negotiated().groups();
    let acknowledged =
        !link.direct && count.session.protocol == Protocol::Udp && link.negotiated().receipts();
    let samples = acknowledged && link.negotiated().startup();
    let measure = measure_video(count.session, &link);
    let request = (measure && !count.session.outgoing).then(tokio::sync::Notify::new);
    let progress = receipts::Progress::default();
    let wire = Guarded::<_, false> {
        wire: link.wire,
        count,
    };
    let (control, relay) = if link.quic.is_some() {
        (Some(wire), None)
    } else {
        (None, Some(tokio::io::split(wire)))
    };
    let (mut reader, mut writer) = relay.unzip();
    let watchdog = async {
        let Some(mut channel) = control else {
            return std::future::pending::<Result<()>>().await;
        };
        if reports && count.session.outgoing {
            // Read outside the per-datagram select. A partial counter cannot
            // be cancelled and mistaken for a new one by an arriving packet.
            let mut previous = None;
            while let Ok(value) = channel.read_u64().await {
                ensure!(
                    value <= i64::MAX as u64 && previous.is_none_or(|p| value > p),
                    "peer_protocol"
                );
                count.session.video_drops.store(value, Relaxed);
                previous = Some(value);
                tokio::time::sleep(Duration::from_millis(250)).await;
            }
        } else if reports {
            let (mut closed, mut output) = tokio::io::split(channel);
            let publish = async {
                let mut previous = None;
                loop {
                    let current = count.session.video_drops.load(Relaxed);
                    if previous != Some(current) {
                        output.write_u64(current).await?;
                        output.flush().await?;
                        previous = Some(current);
                    }
                    tokio::time::sleep(Duration::from_secs(1)).await;
                }
            };
            tokio::select! {
                result=closed.read_u8()=>ensure!(result.is_err(),"peer_protocol"),
                result=publish=>return result,
            }
        } else {
            ensure!(channel.read_u8().await.is_err(), "peer_protocol");
        }
        Ok(())
    };
    let quic = link.quic.as_ref();
    let mut remote = if quic.is_some() {
        Some(count.session.data_channel()?)
    } else {
        None
    };
    // A single intra frame can arrive from Sunshine as hundreds of local
    // datagrams within a millisecond. Reserve no payload memory up front.
    // Other ports (notably input and audio) retain their own short queues.
    let sending_video = count.session.video && !count.session.outgoing;
    let video = sending_video && quic.is_some();
    let relay_video = sending_video && !link.direct;
    let mut streaming = None;
    let (target, mut local) = match local {
        Some(rx) => (None, rx),
        None => {
            let (tx, rx) = mpsc::channel(if video || relay_video {
                512
            } else {
                DATAGRAM_QUEUE
            });
            (Some(tx), rx)
        }
    };
    let target_rx = async {
        let Some(target) = target else {
            return std::future::pending::<Result<()>>().await;
        };
        let socket = socket
            .as_ref()
            .ok_or_else(|| io::Error::from(io::ErrorKind::NotConnected))?;
        if video || relay_video {
            let s = socket2::SockRef::from(&**socket);
            let window = if cfg!(target_pointer_width = "32") {
                512 * 1024
            } else {
                1024 * 1024
            };
            if s.recv_buffer_size().is_ok_and(|n| n < window) {
                let _ = s.set_recv_buffer_size(window);
            }
        }
        let mut buf = vec![0u8; MAX_DATAGRAM + 1];
        loop {
            let received = socket.recv(&mut buf).await;
            count.check()?;
            let enqueued = match received {
                Ok(n) => enqueue(&target, &buf[..n]),
                Err(e) if truncated_datagram(&e) => Err(DatagramDrop::Oversized),
                Err(e) => return Err(e.into()),
            };
            if let Err(reason) = enqueued {
                count.dropped(reason);
            }
        }
    };
    let send = async {
        if relay_video {
            let output = writer
                .as_mut()
                .ok_or_else(|| io::Error::from(io::ErrorKind::NotConnected))?;
            return relay_frames(
                count,
                &mut local,
                output,
                acknowledged.then_some(&progress),
                request.as_ref(),
            )
            .await;
        }
        let mut first = true;
        let mut sequence = 0u32;
        let mut bursts = crate::streaming::Burst::default();
        let mut replied = 0;
        loop {
            let packet = if acknowledged && count.session.outgoing {
                tokio::select! {
                    position = progress.changed(replied) => {
                        let output = writer.as_mut().ok_or_else(|| io::Error::from(io::ErrorKind::NotConnected))?;
                        output.write_all(&receipts::reply(position)).await?;
                        output.flush().await?;
                        replied = position;
                        continue;
                    }
                    packet = local.recv() => packet,
                }
            } else {
                local.recv().await
            };
            let Some(PendingPacket {
                mut data,
                arrived,
                _bytes,
            }) = packet
            else {
                break;
            };
            count.check()?;
            let size = data.len() - PREFIX;
            // One datagram may have triggered setup. Give it a fresh budget
            // even if the handshake took longer. Empty datagrams count too.
            let start = if first { Instant::now() } else { arrived };
            first = false;
            if let Some(conn) = quic {
                if video && size >= 512 {
                    let lease = streaming.get_or_insert_with(|| crate::streaming::activate(conn));
                    if let Some(lease) = lease {
                        lease.mark(arrived);
                        let elapsed = arrived.saturating_duration_since(count.session.start);
                        count.session.streaming_until.store(
                            (elapsed + crate::streaming::IDLE).as_millis() as u64,
                            Relaxed,
                        );
                    }
                }
                if video && !bursts.admit(arrived, size) {
                    count.dropped(DatagramDrop::Capacity);
                    continue;
                }
                let deadline = start + REALTIME_QUEUE_AGE;
                let capacity = conn
                    .max_datagram_size()
                    .unwrap_or_default()
                    .min(16 + crate::fragments::MAX_WIRE);
                let drop = if data.len() <= capacity {
                    data[..16].copy_from_slice(&key);
                    send_unreliable(conn, count, data, deadline).await?
                } else if size > crate::fragments::CHUNK
                    && capacity >= 16 + crate::fragments::HEADER + crate::fragments::CHUNK
                {
                    sequence = sequence.wrapping_add(1);
                    let mut fail = None;
                    for index in 0..size.div_ceil(crate::fragments::CHUNK) {
                        let part = crate::fragments::encode(&key, sequence, &data[PREFIX..], index);
                        fail = send_unreliable(conn, count, part, deadline).await?;
                        if fail.is_some() {
                            break;
                        }
                    }
                    fail
                } else {
                    Some(DatagramDrop::Oversized)
                };
                if let Some(reason) = drop {
                    if video && reason == DatagramDrop::Expired {
                        bursts.stalled();
                    }
                    count.dropped(reason);
                    continue;
                }
            } else {
                if start.elapsed() >= RELAY_QUEUE_AGE {
                    node.totals.udp_drops.record(DatagramDrop::Expired);
                    continue;
                }
                // Never drop part of a length-prefixed frame once started.
                data[PREFIX - 2..PREFIX].copy_from_slice(&(size as u16).to_be_bytes());
                let write = writer
                    .as_mut()
                    .ok_or_else(|| io::Error::from(io::ErrorKind::NotConnected))?;
                write.write_all(&data[PREFIX - 2..]).await?;
                write.flush().await?;
            }
            count.add(true, size);
        }
        Ok::<_, anyhow::Error>(())
    };
    let receive = async {
        let mut buf = vec![0u8; if remote.is_none() { MAX_DATAGRAM } else { 0 }];
        let mut pieces = crate::fragments::Reassembly::default();
        let mut position = 0u64;
        let mut requested_sample = false;
        let mut allow_report = false;
        loop {
            let packet;
            let mut requested = false;
            let payload = if let Some(rx) = &mut remote {
                let expiry = pieces.deadline();
                tokio::select! {
                    _=async { if let Some(t)=expiry { tokio::time::sleep_until(t.into()).await; } },if expiry.is_some()=>{
                        for _ in 0..pieces.expire(Instant::now()){
                            node.totals.udp_drops.record(DatagramDrop::Expired);
                        }
                        continue;
                    }
                    data=rx.recv()=>{
                        let Some(bytes)=data else{return Ok::<_,anyhow::Error>(())};
                        packet=match pieces.receive(bytes,Instant::now()){
                            Ok(Some(packet))=>packet,
                            Ok(None)=>continue,
                            Err(())=>{node.totals.udp_drops.record(DatagramDrop::Closed);continue;}
                        };
                        &packet[..]
                    }
                }
            } else {
                let read = reader
                    .as_mut()
                    .ok_or_else(|| io::Error::from(io::ErrorKind::NotConnected))?;
                let mut header = read.read_u16().await?;
                if acknowledged && std::mem::take(&mut allow_report) && header == receipts::DROPS {
                    let value = read.read_u64().await?;
                    let previous = count.session.video_drops.load(Relaxed);
                    ensure!(
                        value <= i64::MAX as u64 && (previous == u64::MAX || value > previous),
                        "peer_protocol"
                    );
                    count.session.video_drops.store(value, Relaxed);
                    continue;
                }
                if acknowledged && header == receipts::RECEIPT {
                    ensure!(relay_video, "peer_protocol");
                    progress.acknowledge(read.read_u64().await?, Instant::now())?;
                    continue;
                }
                if samples && header == receipts::SAMPLE {
                    ensure!(
                        count.session.video && position == 0 && !requested_sample,
                        "peer_protocol"
                    );
                    if !count.session.outgoing {
                        requested_sample = true;
                        if let Some(request) = &request {
                            request.notify_one();
                        }
                        continue;
                    }
                    ensure!(measure, "peer_protocol");
                    // Read in bounded chunks using the existing packet buffer.
                    let mut remaining = receipts::SAMPLE_SIZE - 2;
                    while remaining > 0 {
                        let take = remaining.min(buf.len());
                        read.read_exact(&mut buf[..take]).await?;
                        remaining -= take;
                    }
                    position = receipts::SAMPLE_SIZE as u64;
                    progress.record(position)?;
                    continue;
                }
                if acknowledged && header & receipts::REQUEST != 0 {
                    ensure!(count.session.outgoing, "peer_protocol");
                    requested = true;
                    header &= !receipts::REQUEST;
                }
                let n = header as usize;
                ensure!(n <= MAX_DATAGRAM, "peer_protocol");
                read.read_exact(&mut buf[..n]).await?;
                position += (2 + n) as u64;
                &buf[..n]
            };
            if let Some(w) = &adapter {
                count.check()?;
                match w.submit(node, count.session, payload) {
                    Ok(()) => count.add(false, payload.len()),
                    Err(reason) => node.totals.udp_drops.record(reason),
                }
                continue;
            }
            let socket = socket
                .as_ref()
                .ok_or_else(|| io::Error::from(io::ErrorKind::NotConnected))?;
            std::future::poll_fn(|cx| {
                count.check()?;
                if let Some(dest) = source {
                    socket.poll_send_to(cx, payload, dest)
                } else {
                    socket.poll_send(cx, payload)
                }
            })
            .await?;
            count.add(false, payload.len());
            if requested {
                progress.record(position)?;
                allow_report = true;
            }
        }
    };
    tokio::select! {
        result = watchdog => result,
        result = target_rx => result,
        result = send => result,
        result = receive => result,
    }
}

// Only the preset's video sender takes this path. Preserve legacy framing
// with older peers. Consume packets already queued together,
// never wait for a batch, and never cancel partway through a framed write.
async fn relay_frames(
    count: Counter<'_>,
    local: &mut mpsc::Receiver<PendingPacket>,
    output: &mut (impl AsyncWrite + Unpin),
    progress: Option<&receipts::Progress>,
    request: Option<&tokio::sync::Notify>,
) -> Result<()> {
    let mut window = receipts::Window::new();
    let mut batch = Vec::with_capacity(MAX_DATAGRAM + 2 + 10);
    let mut pending = None;
    let mut bursts = crate::streaming::RelayBurst::default();
    if let Some(request) = request {
        tokio::select! {
            biased;
            packet = local.recv() => pending = packet,
            _ = request.notified() => {
                count.check()?;
                let now = Instant::now();
                if local.is_empty() && receipts::take_sample(now) {
                    window.sample(now);
                    batch.resize(receipts::SAMPLE_CHUNK, 0);
                    batch[..2].copy_from_slice(&receipts::SAMPLE.to_be_bytes());
                    output.write_all(&batch).await?;
                    batch[..2].fill(0);
                    for _ in 1..receipts::SAMPLE_SIZE / batch.len() {
                        output.write_all(&batch).await?;
                    }
                    output.flush().await?;
                }
            }
        }
    }
    loop {
        let Some(packet) = (match pending.take() {
            Some(packet) => Some(packet),
            None => local.recv().await,
        }) else {
            return Ok(());
        };
        if let Some(progress) = progress {
            window.ready(progress).await?;
            if window.congested {
                bursts.stalled();
            }
        }
        count.check()?;
        let (payload, last) = relay_batch(
            packet,
            local,
            &mut pending,
            &mut batch,
            &mut bursts,
            |reason| count.dropped(reason),
        );
        if !batch.is_empty() {
            if progress.is_some() {
                window.mark(&mut batch, last, &count.session.video_drops);
            }
            output.write_all(&batch).await?;
            output.flush().await?;
            count.add(true, payload);
        }
    }
}

// Drain only already-available frames. If the next datagram is too large
// for this batch, retain it including its original enqueue time and permit.
fn relay_batch(
    mut packet: PendingPacket,
    local: &mut mpsc::Receiver<PendingPacket>,
    pending: &mut Option<PendingPacket>,
    batch: &mut Vec<u8>,
    bursts: &mut crate::streaming::RelayBurst,
    mut dropped: impl FnMut(DatagramDrop),
) -> (usize, usize) {
    batch.clear();
    let mut payload = 0;
    let mut last = 0;
    for index in 0..16 {
        let size = packet.data.len() - PREFIX;
        if !batch.is_empty() && batch.len() + size + 2 > VIDEO_RELAY_BATCH {
            *pending = Some(packet);
            break;
        }
        // A reliable carrier may already have a full flight in its
        // own queue. Detect backpressure before the first expiry, so
        // repeated refresh bursts cannot pile up behind that flight.
        let age = packet.arrived.elapsed();
        if age >= Duration::from_millis(30) {
            bursts.stalled();
        }
        if age >= REALTIME_QUEUE_AGE {
            dropped(DatagramDrop::Expired);
        } else if !bursts.admit(packet.arrived, size) {
            dropped(DatagramDrop::Capacity);
        } else {
            last = batch.len();
            batch.extend_from_slice(&(size as u16).to_be_bytes());
            batch.extend_from_slice(&packet.data[PREFIX..]);
            payload += size;
        }
        if index == 15 || batch.len() >= VIDEO_RELAY_BATCH {
            break;
        }
        let Ok(next) = local.try_recv() else { break };
        packet = next;
    }
    (payload, last)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn relay_batches_preserve_datagram_boundaries_and_expire_only_old_data() {
        let (tx, mut rx) = mpsc::channel(24);
        enqueue(&tx, b"expired").unwrap();
        let mut old = rx.try_recv().unwrap();
        old.arrived -= REALTIME_QUEUE_AGE;
        enqueue(&tx, &[]).unwrap();
        for i in 0..16 {
            enqueue(&tx, &[i]).unwrap();
        }
        enqueue(&tx, &[42; MAX_DATAGRAM]).unwrap();
        enqueue(&tx, b"last").unwrap();
        let mut pending = None;
        let mut batch = Vec::new();
        let mut bursts = crate::streaming::RelayBurst::default();
        let mut expired = 0;
        let mut data = vec![];
        let mut sizes = vec![];
        let mut next = Some(old);
        while let Some(packet) = next
            .take()
            .or_else(|| pending.take())
            .or_else(|| rx.try_recv().ok())
        {
            let (payload, last) = relay_batch(
                packet,
                &mut rx,
                &mut pending,
                &mut batch,
                &mut bursts,
                |drop| {
                    assert_eq!(drop, DatagramDrop::Expired);
                    expired += 1;
                },
            );
            sizes.push(payload);
            let start = data.len();
            let mut offset = 0;
            while offset < batch.len() {
                let len =
                    u16::from_be_bytes(batch[offset..offset + 2].try_into().unwrap()) as usize;
                if offset + 2 + len == batch.len() {
                    assert_eq!(offset, last);
                }
                offset += 2;
                data.push(batch[offset..offset + len].to_vec());
                offset += len;
            }
            assert!(data.len() - start <= 16);
        }
        assert_eq!(expired, 1);
        assert_eq!(sizes, [14, 2, MAX_DATAGRAM, 4]);
        assert_eq!(data.len(), 19);
        assert!(data[0].is_empty());
        for i in 0..16 {
            assert_eq!(data[i + 1], [i as u8]);
        }
        assert_eq!(data[17], vec![42; MAX_DATAGRAM]);
        assert_eq!(data[18], b"last");
    }

    #[test]
    fn datagram_size_queue_boundary_and_header_space() {
        let (tx, mut rx) = mpsc::channel(2);
        let original = [0x97; MAX_DATAGRAM];
        assert_eq!(
            enqueue(&tx, &[0x33; MAX_DATAGRAM + 1]),
            Err(DatagramDrop::Oversized)
        );
        enqueue(&tx, &[]).unwrap();
        enqueue(&tx, &original).unwrap();
        assert_eq!(enqueue(&tx, b"overflow"), Err(DatagramDrop::Capacity));
        assert_eq!(rx.try_recv().unwrap().data.as_ref(), &[0; PREFIX]);
        let mut packet = rx.try_recv().unwrap().data;
        packet[..PREFIX].fill(0xff);
        assert_eq!(&packet[PREFIX..], &original);
        assert!(rx.try_recv().is_err());
        drop(rx);
        assert_eq!(enqueue(&tx, &original), Err(DatagramDrop::Closed));
    }
}
