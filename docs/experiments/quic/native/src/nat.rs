//! Two-process fixture for the isolated Linux network test.
use super::{Result, dial_config, ep, listen_config, paired};
use std::net::{SocketAddr, UdpSocket};
#[cfg(feature = "nat")]
use std::{net::Ipv4Addr, time::Duration};

pub async fn peer(s: UdpSocket, remote: SocketAddr, server: bool) -> Result<()> {
    let cfg = if server {
        Some(listen_config("server")?)
    } else {
        None
    };
    let mut e = ep(s, cfg)?;
    let c = if server {
        e.accept().await.ok_or("no incoming")?.await?
    } else {
        e.set_default_client_config(dial_config("client")?);
        e.connect(remote, "localhost")?.await?
    };
    if c.remote_address() != remote || !paired(&c, if server { "client" } else { "server" })? {
        return Err("wrong identity or remote port".into());
    }
    println!(
        "QUIC_PAIRED local={} peer={remote} max={:?}",
        e.local_addr()?,
        c.max_datagram_size()
    );
    if server {
        let mut permit = c.open_uni().await?;
        permit.write_all(b"OK").await?;
        permit.finish()?;
        let (mut tx, mut rx) = c.accept_bi().await?;
        let mut msg = [0; 5];
        rx.read_exact(&mut msg).await?;
        if &msg != b"hello" {
            return Err("wrong stream data".into());
        }
        tx.write_all(b"world").await?;
        let d = c.read_datagram().await?;
        if d.as_ref() != b"ping" {
            return Err("wrong datagram".into());
        }
        c.send_datagram(b"pong".as_slice().into())?;
        let mut done = [0; 4];
        rx.read_exact(&mut done).await?;
        if &done != b"done" {
            return Err("no pong confirmation".into());
        }
        tx.write_all(b"okay").await?;
        tx.finish()?;
        match c.closed().await {
            quinn::ConnectionError::ApplicationClosed(close) if close.error_code == 0u32.into() => {
            }
            other => return Err(format!("unexpected close {other}").into()),
        }
    } else {
        let mut permit = c.accept_uni().await?;
        if permit.read_to_end(2).await? != b"OK" {
            return Err("no permission".into());
        }
        let (mut tx, mut rx) = c.open_bi().await?;
        tx.write_all(b"hello").await?;
        let mut msg = [0; 5];
        rx.read_exact(&mut msg).await?;
        if &msg != b"world" {
            return Err("wrong stream reply".into());
        }
        c.send_datagram(b"ping".as_slice().into())?;
        if c.read_datagram().await?.as_ref() != b"pong" {
            return Err("wrong datagram reply".into());
        }
        tx.write_all(b"done").await?;
        tx.finish()?;
        if rx.read_to_end(4).await? != b"okay" {
            return Err("no confirmation".into());
        }
        c.close(0u32.into(), b"done");
        e.wait_idle().await;
    }
    #[cfg(feature = "nat")]
    println!("NAT_OK listener={server} stream=true datagram=true");
    Ok(())
}

#[cfg(feature = "nat")]
#[unsafe(no_mangle)]
/// # Safety
/// Caller dedicates a live UDP socket to this call and then disposes it.
pub unsafe extern "C" fn awa_peer(fd: isize, ip: u32, port: u16, role: u32) -> i32 {
    use std::os::fd::BorrowedFd;
    let result = std::panic::catch_unwind(|| -> Result<()> {
        let n = i32::try_from(fd)?;
        if n < 0 {
            return Err("negative descriptor".into());
        }
        let socket = unsafe { BorrowedFd::borrow_raw(n) }.try_clone_to_owned()?;
        let addr = SocketAddr::new(Ipv4Addr::from(ip).into(), port);
        tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()?
            .block_on(async {
                tokio::time::timeout(
                    Duration::from_secs(10),
                    peer(socket.into(), addr, role == 1),
                )
                .await?
            })
    });
    match result {
        Ok(Ok(())) => 0,
        Ok(Err(e)) => {
            eprintln!("NET_FAIL {e}");
            1
        }
        Err(_) => 2,
    }
}
