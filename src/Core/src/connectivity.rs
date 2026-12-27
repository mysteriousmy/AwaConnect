//! A network change can wake an offline client sooner. It grants nothing,
//! does not tear down working transports and never queues future retries.
use std::time::{Duration, Instant};
use tokio::time::sleep;

// One Agent per application process. Android signals a new default network,
// Windows and macOS signal address changes. No per-run pointer crosses threads.
#[cfg(any(not(target_os = "linux"), test))]
static NETWORK_AVAILABLE: tokio::sync::Notify = tokio::sync::Notify::const_new();

// Invalidate negative path evidence across handovers, even when the new
// network happens to give us the same local IP. Never store a network ID.
static NETWORK: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);

pub fn generation() -> usize {
    NETWORK.load(std::sync::atomic::Ordering::Relaxed)
}

// A default route change is only a hint. A short handover can finish before
// we show a warning, and a LAN may still work without an Internet route.
pub const HANDOVER: Duration = Duration::from_millis(350);

#[cfg(target_os = "android")]
static LOST: std::sync::Mutex<Option<Instant>> = std::sync::Mutex::new(None);

#[cfg(target_os = "android")]
#[unsafe(no_mangle)]
pub extern "C" fn awa_network_lost_v1() {
    *LOST.lock().unwrap() = Some(Instant::now());
}

pub fn loss() -> Option<Instant> {
    #[cfg(target_os = "android")]
    {
        *LOST.lock().unwrap()
    }
    #[cfg(not(target_os = "android"))]
    {
        None
    }
}

#[cfg(any(not(target_os = "linux"), test))]
#[unsafe(no_mangle)]
pub extern "C" fn awa_network_available_v1() {
    #[cfg(target_os = "android")]
    {
        *LOST.lock().unwrap() = None;
    }
    #[cfg(not(target_os = "linux"))]
    NETWORK.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    NETWORK_AVAILABLE.notify_waiters();
}

#[cfg(target_os = "linux")]
async fn linux_change() -> std::io::Result<()> {
    use socket2::{Domain, Protocol, SockAddr, SockAddrStorage, Socket, Type};
    use tokio::io::unix::AsyncFd;

    // Used during a long network backoff and by independent discovery on
    // Linux/OpenWrt. No interface enumeration or privileged commands.
    let socket = Socket::new(
        Domain::from(libc::AF_NETLINK),
        Type::DGRAM,
        Some(Protocol::from(libc::NETLINK_ROUTE)),
    )?;
    socket.set_nonblocking(true)?;
    let mut storage = SockAddrStorage::zeroed();
    // SAFETY: sockaddr_nl is the platform address for AF_NETLINK. The
    // remaining fields are zero (kernel-assigned port ID and padding).
    let address = unsafe {
        let addr = storage.view_as::<libc::sockaddr_nl>();
        addr.nl_family = libc::AF_NETLINK as _;
        addr.nl_groups = (libc::RTMGRP_IPV4_IFADDR
            | libc::RTMGRP_IPV6_IFADDR
            | libc::RTMGRP_IPV4_ROUTE
            | libc::RTMGRP_IPV6_ROUTE) as u32;
        SockAddr::new(storage, size_of::<libc::sockaddr_nl>() as _)
    };
    socket.bind(&address)?;
    // SAFETY: ownership moves to AsyncFd. Only recv is performed on the
    // same nonblocking socket, which stays open until AsyncFd is dropped.
    let fd = unsafe { AsyncFd::register_with_interest(socket, tokio::io::Interest::READABLE)? };
    // Consume a single notification and close the socket. We do not need
    // the message contents, including any local addresses or route data.
    fd.async_io(tokio::io::Interest::READABLE, |s| {
        s.recv(&mut [std::mem::MaybeUninit::uninit()])
    })
    .await?;
    Ok(())
}

async fn changed() {
    #[cfg(target_os = "linux")]
    {
        // A restricted namespace may deny netlink. Do not let that turn
        // the exponential backoff into a busy retry loop.
        if linux_change().await.is_err() {
            std::future::pending::<()>().await;
        }
        // An assigned IP may precede the new default route.
        sleep(Duration::from_millis(80)).await;
    }
    #[cfg(not(target_os = "linux"))]
    NETWORK_AVAILABLE.notified().await;
}

// Only polled while a paired device uses automatic discovery. Collapse
// bursts of route changes, then invalidate old observations once. A denied
// netlink socket leaves the normal bounded refresh timer in charge.
#[cfg(target_os = "linux")]
pub async fn watch_routes() {
    changed().await;
    sleep(HANDOVER).await;
    NETWORK.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
}

pub async fn retry_delay(state: &str, delay: Duration) -> bool {
    wait(state, delay, changed()).await
}

async fn wait(state: &str, delay: Duration, hint: impl Future<Output = ()>) -> bool {
    if delay >= Duration::from_millis(500)
        && matches!(state, "offline" | "center_unreachable" | "center_timeout")
    {
        return tokio::select! {
            _ = hint => true,
            _ = sleep(delay) => false,
        };
    }
    sleep(delay).await;
    false
}

#[cfg(test)]
#[tokio::test]
async fn connectivity_hint_only_shortens_an_active_network_backoff() {
    use futures_util::poll;
    let retry_delay = |state, delay| wait(state, delay, NETWORK_AVAILABLE.notified());
    let long = Duration::from_secs(12);
    awa_network_available_v1();
    for state in ["pending", "revoked", "center_tls", "identity_changed"] {
        let mut backoff = std::pin::pin!(retry_delay(state, long));
        assert!(poll!(&mut backoff).is_pending());
        awa_network_available_v1();
        assert!(poll!(&mut backoff).is_pending());
    }
    let mut short = std::pin::pin!(retry_delay("offline", Duration::from_millis(250)));
    assert!(poll!(&mut short).is_pending());
    for state in ["offline", "center_unreachable", "center_timeout"] {
        let mut backoff = std::pin::pin!(retry_delay(state, long));
        assert!(poll!(&mut backoff).is_pending());
        awa_network_available_v1();
        assert_eq!(poll!(&mut backoff), std::task::Poll::Ready(true));
        assert!(poll!(&mut short).is_pending());
    }
    assert!(!retry_delay("offline", Duration::ZERO).await);
}
