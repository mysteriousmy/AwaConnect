//! Standalone Linux OpenWrt test. It uses the same Rust transport as the NativeAOT probe.
use qcheck::{Result, exchange, peer};
use std::{fs, net::UdpSocket, time::Duration};

fn loopback(rt: &tokio::runtime::Runtime) -> Result<()> {
    for scenario in [0, 0, 0, 1, 2] {
        let s = UdpSocket::bind("127.0.0.1:0")?;
        let c = UdpSocket::bind("127.0.0.1:0")?;
        s.set_read_timeout(Some(Duration::from_secs(3)))?;
        c.set_read_timeout(Some(Duration::from_secs(3)))?;
        let mut b = [0; 16];
        c.send_to(b"probe", s.local_addr()?)?;
        if s.recv_from(&mut b)? != (5, c.local_addr()?) || &b[..5] != b"probe" {
            return Err("probe".into());
        }
        s.send_to(b"ack", c.local_addr()?)?;
        if c.recv_from(&mut b)? != (3, s.local_addr()?) || &b[..3] != b"ack" {
            return Err("ack".into());
        }
        let token = 0x7956af23;
        let got = rt.block_on(async {
            tokio::time::timeout(Duration::from_secs(15), exchange(s, c, token, scenario)).await
        })??;
        let expected = if scenario == 0 {
            token as i64
        } else {
            -(scenario as i64)
        };
        if expected != got {
            return Err("bad outcome".into());
        }
        println!("VERIFIED {scenario} {got}");
    }

    Ok(())
}

fn serve(rt: &tokio::runtime::Runtime) -> Result<()> {
    let s = UdpSocket::bind("10.0.2.15:41454")?;
    s.set_read_timeout(Some(Duration::from_secs(25)))?;
    println!("READY {}", s.local_addr()?);
    let mut data = [0; 32];
    let (n, remote) = s.recv_from(&mut data)?;
    if &data[..n] != b"preflight" {
        return Err("wrong probe".into());
    }
    s.send_to(b"confirmed", remote)?;
    rt.block_on(async {
        tokio::time::timeout(Duration::from_secs(17), peer(s, remote, true)).await?
    })
}

fn main() -> Result<()> {
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    if std::env::args().nth(1).as_deref() == Some("serve") {
        serve(&rt)?;
        println!("RUST_PEER_OK");
    } else {
        loopback(&rt)?;
        println!("RUST_ONLY_OK");
    }
    for line in fs::read_to_string("/proc/self/status")?
        .lines()
        .filter(|s| s.starts_with("VmHWM:") || s.starts_with("Uid:"))
    {
        println!("{line}");
    }
    Ok(())
}
