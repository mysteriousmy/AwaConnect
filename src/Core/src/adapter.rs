//! One explicitly reviewed interface. Every edge has a separate authenticated
//! local IPC stream. Losing an edge must not stop unrelated peers.
use crate::{
    engine::Engine,
    mesh::{self, MTU, Network, Plan, Prefix},
    model::*,
};
use anyhow::{Context, Result, bail, ensure};
use serde_json::{Value, json};
use std::{net::Ipv4Addr, sync::Arc, time::Duration};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    time::timeout,
};
use tokio_util::sync::CancellationToken;
#[cfg(target_os = "linux")]
mod linux;
#[cfg(target_os = "macos")]
mod macos;
#[cfg(unix)]
mod unix;
#[cfg(windows)]
mod win;

#[derive(clap::Args)]
pub struct Args {
    #[arg(long)]
    socket: String,
    #[arg(long)]
    pid: u32,
    #[arg(long)]
    id: String,
    #[arg(long)]
    device: String,
    #[arg(long)]
    peer: String,
    #[arg(long)]
    revision: u32,
    #[arg(long)]
    host: Ipv4Addr,
    #[arg(long)]
    client: Option<Ipv4Addr>,
    #[arg(long)]
    link: Vec<String>,
    #[arg(long)]
    subnet: Option<Prefix>,
    #[arg(long)]
    publish: bool,
    #[cfg(target_os = "android")]
    #[arg(long)]
    fd: i32,
}
pub fn preview(node: &Engine, id: &str) -> Result<Value> {
    let st = node.state();
    let plan = Plan::read(&st.profile, id)?;
    let socket = st.adapter_socket.as_ref().context("adapter_unavailable")?;
    let mut args = vec![
        "adapter".to_string(),
        "--socket".into(),
        socket.clone(),
        "--pid".into(),
        std::process::id().to_string(),
        "--id".into(),
        plan.id.clone(),
        "--device".into(),
        plan.device.clone(),
        "--peer".into(),
        plan.peer.clone(),
        "--revision".into(),
        plan.revision.to_string(),
        "--host".into(),
        plan.network.host.to_string(),
    ];
    if plan.publish {
        args.push("--publish".into());
    }
    if let Some(prefix) = plan.network.subnet {
        args.push("--subnet".into());
        args.push(prefix.to_string());
    }
    let plans = Plan::group(&st.profile, &plan)?;
    if plan.network.mesh {
        args.extend(["--client".into(), plan.network.client.to_string()]);
        for edge in &plans[1..] {
            args.extend(["--link".into(), describe_link(edge)]);
        }
    }
    let running: Vec<_> = plans
        .iter()
        .filter(|p| st.adapters.contains_key(&p.id))
        .map(|p| &p.id)
        .collect();
    Ok(
        json!({"plan":plan,"configTag":st.config_tag,"links":&plans[1..],"running":running,"args":args,"mtu":MTU,"local":plan.local(),"remote":plan.remote(),"active":st.adapters.contains_key(id)}),
    )
}

/// A fresh listener scoped to the process and the private profile. There is
/// never a TCP port, no shared token and no command execution from a socket.
pub fn serve(node: &Arc<Engine>) -> Result<()> {
    #[cfg(unix)]
    let (listener, path) = {
        let root = node.store.root.canonicalize()?;
        let path = root.join("net.sock");
        let listener = tokio::net::UnixListener::bind(&path)?;
        (
            listener,
            path.to_str().context("invalid_data_directory")?.to_owned(),
        )
    };
    #[cfg(windows)]
    let (mut listener, path) = crate::windows::Listener::bind()?;
    node.state().adapter_socket = Some(path);
    let node = node.clone();
    let budget = Arc::new(tokio::sync::Semaphore::new(MAX_ROUTES + 4));
    tokio::spawn(async move {
        loop {
            let pair = tokio::select! {
                _=node.shutdown.cancelled()=>break,
                pair=listener.accept()=>pair,
            };
            let Ok((io, _)) = pair else {
                tokio::time::sleep(Duration::from_millis(100)).await;
                continue;
            };
            #[cfg(unix)]
            {
                // SAFETY: effective UID is a read-only process property.
                let uid = unsafe { libc::geteuid() };
                if !io.peer_cred().is_ok_and(|c| c.uid() == uid || c.uid() == 0) {
                    continue;
                }
            }
            let Ok(permit) = budget.clone().try_acquire_owned() else {
                continue;
            };
            let node = node.clone();
            tokio::spawn(async move {
                let _permit = permit;
                let _ = handshake(&node, io).await;
            });
        }
    });
    Ok(())
}
async fn handshake(node: &Arc<Engine>, mut io: impl AsyncRead + AsyncWrite + Unpin) -> Result<()> {
    let plan = timeout(Duration::from_secs(8), async {
        let n = io.read_u16().await? as usize;
        ensure!((1..=1024).contains(&n), "invalid_request");
        let mut data = vec![0; n];
        io.read_exact(&mut data).await?;
        let plan: Plan = serde_json::from_slice(&data)?;
        {
            let st = node.state();
            ensure!(Plan::read(&st.profile, &plan.id)? == plan, "config_changed");
            ensure!(!st.adapters.contains_key(&plan.id), "adapter_busy");
        }
        io.write_u8(0).await?;
        ensure!(io.read_u8().await? == 1, "adapter_denied");
        Ok::<_, anyhow::Error>(plan)
    })
    .await??;
    mesh::register(node, plan, io).await
}

fn describe_link(edge: &Plan) -> String {
    format!(
        "{}:{}:{}:{}:{}:{}:{}",
        edge.id,
        edge.peer,
        edge.revision,
        if edge.publish { "P" } else { "C" },
        edge.network.host,
        edge.network.client,
        edge.network
            .subnet
            .map(|s| s.to_string())
            .unwrap_or_else(|| "-".into())
    )
}

fn parse_link(input: &str, device: &str) -> Result<Plan> {
    let parts: Vec<_> = input.split(':').collect();
    let [id, peer, rev, role, host, client, subnet] = parts.as_slice() else {
        bail!("invalid_network")
    };
    let plan = Plan {
        id: id.to_string(),
        peer: peer.to_string(),
        device: device.into(),
        revision: rev.parse()?,
        publish: *role == "P",
        network: Network {
            mesh: true,
            host: host.parse()?,
            client: client.parse()?,
            subnet: if *subnet == "-" {
                None
            } else {
                Some(subnet.parse().map_err(anyhow::Error::msg)?)
            },
        },
    };
    ensure!(describe_link(&plan) == input, "invalid_network");
    Ok(plan)
}

#[cfg(unix)]
type LocalPipe = tokio::net::UnixStream;
#[cfg(windows)]
type LocalPipe = tokio::net::windows::named_pipe::NamedPipeClient;

async fn attach(socket: &str, pid: u32, plan: &Plan) -> Result<LocalPipe> {
    #[cfg(unix)]
    let mut io = {
        let io = LocalPipe::connect(socket)
            .await
            .context("agent_unavailable")?;
        ensure!(
            io.peer_cred()?.pid().and_then(|id| u32::try_from(id).ok()) == Some(pid),
            "agent_unavailable"
        );
        io
    };
    #[cfg(windows)]
    let mut io = crate::windows::connect(socket, pid).await?;
    let bytes = serde_json::to_vec(plan)?;
    io.write_u16(bytes.len() as u16).await?;
    io.write_all(&bytes).await?;
    ensure!(
        timeout(Duration::from_secs(2), io.read_u8())
            .await
            .ok()
            .and_then(Result::ok)
            == Some(0),
        "config_changed"
    );
    Ok(io)
}

// Keep a pending read per IPC pipe. A cancelled select must never lose part of
// a length prefix. Recycle the same buffers on the hot path.
type Frame = Box<[u8; MTU + 4]>;
type Input = tokio::io::ReadHalf<LocalPipe>;
async fn read_frame(
    index: usize,
    mut input: Input,
    mut frame: Frame,
) -> (usize, Input, Frame, Result<usize>) {
    let result = async {
        let n = input.read_u16().await? as usize;
        ensure!((20..=MTU).contains(&n), "invalid_network");
        input.read_exact(&mut frame[4..4 + n]).await?;
        Ok(n)
    }
    .await;
    (index, input, frame, result)
}

#[cfg(not(target_os = "android"))]
pub fn routes(plans: &[Plan]) -> std::collections::BTreeSet<(Ipv4Addr, u8)> {
    let mut out = std::collections::BTreeSet::new();
    for p in plans {
        if p.host_route() {
            out.insert((p.remote(), 32));
        }
        if let Some(net) = p.network.subnet.filter(|_| !p.publish) {
            out.insert((net.base, net.bits));
        }
    }
    out
}

pub async fn run(args: Args, stop: CancellationToken) -> Result<()> {
    use futures_util::{StreamExt, stream::FuturesUnordered};
    ensure!(
        is_hex(&args.id, 32) && args.pid != 0 && args.link.len() < MAX_ROUTES,
        "invalid_network"
    );
    let network = if let Some(client) = args.client {
        Network {
            host: args.host,
            client,
            subnet: args.subnet,
            mesh: true,
        }
    } else {
        Network::new(Some(args.host), args.subnet, &args.id)?
    };
    let mut plans = vec![Plan {
        network,
        id: args.id,
        device: args.device.clone(),
        peer: args.peer,
        revision: args.revision,
        publish: args.publish,
    }];
    for arg in &args.link {
        plans.push(parse_link(arg, &args.device)?);
    }
    Plan::check(&plans)?;
    let mut pipes = Vec::new();
    for p in &plans {
        ensure!(
            !p.publish || p.network.subnet.is_none() || cfg!(target_os = "linux"),
            "gateway_unavailable"
        );
        pipes.push(attach(&args.socket, args.pid, p).await?);
    }
    // All immutable descriptions have been approved before any route is touched.
    #[cfg(target_os = "linux")]
    let mut dev = linux::create(&plans)?;
    #[cfg(target_os = "macos")]
    let mut dev = macos::create(&plans)?;
    #[cfg(windows)]
    let mut dev = win::create(&plans)?;
    #[cfg(target_os = "android")]
    let dev = unix::android(args.fd)?;
    let mut reads = FuturesUnordered::new();
    let mut writes = Vec::new();
    for (i, mut io) in pipes.into_iter().enumerate() {
        io.write_u8(1).await?;
        ensure!(
            timeout(Duration::from_secs(2), io.read_u8())
                .await
                .ok()
                .and_then(Result::ok)
                == Some(0),
            "adapter_denied"
        );
        let (input, output) = tokio::io::split(io);
        reads.push(read_frame(i, input, Box::new([0; MTU + 4])));
        writes.push(Some(output));
    }
    let mut packet = [0u8; MTU + 5];
    let mut framed = [0u8; MTU + 2];
    while !reads.is_empty() {
        tokio::select! {
            _=stop.cancelled()=>break,
            Some((i,input,mut frame,n))=reads.next()=>{
                if let Ok(n)=n {
                    let p=&plans[i];
                    ensure!(p.network.packet(p.publish,&frame[4..4+n]),"invalid_network");
                    dev.write(&mut frame[..4+n]).await?;
                    reads.push(read_frame(i,input,frame));
                }else{
                    writes[i]=None;
                    if reads.is_empty(){break}
                    #[cfg(not(target_os="android"))]
                    {
                        let remaining:Vec<_>=plans.iter().zip(&writes).filter_map(|(p,w)|w.is_some().then_some(p.clone())).collect();
                        dev.withdraw(&plans[i],&remaining)?;
                    }
                }
            },
            packet=dev.read(&mut packet)=>{
                let data=packet?;
                if let Some((_,Some(pipe)))=plans.iter().zip(&mut writes)
                    .find(|(p,w)|w.is_some()&&p.network.packet(!p.publish,data)){
                    framed[..2].copy_from_slice(&(data.len() as u16).to_be_bytes());
                    framed[2..2+data.len()].copy_from_slice(data);
                    // The reader observes an EOF on revocation and removes only this route.
                    let _=timeout(Duration::from_secs(1),pipe.write_all(&framed[..2+data.len()])).await.context("adapter_unavailable")?;
                }
            }
        }
    }
    Ok(())
}
