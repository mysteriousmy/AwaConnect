//! One explicitly reviewed interface. Every edge has a separate authenticated
//! local IPC stream. Losing an edge must not stop unrelated peers.
use crate::{
    engine::Engine,
    mesh::{self, Budget, Filter, Kind, MAX_FRAME, Network, Plan, Prefix, Scope},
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
mod alias;
#[cfg(target_os = "linux")]
mod linux;
#[cfg(target_os = "macos")]
mod macos;
#[cfg(unix)]
mod unix;
#[cfg(windows)]
mod win;

#[cfg(target_os = "android")]
#[derive(Clone, Copy)]
pub(crate) struct Vpn {
    pub open: extern "C" fn(usize) -> i32,
    pub cookie: usize,
}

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
    members: Option<String>,
    #[arg(long)]
    subnet: Option<Prefix>,
    /// Receiver-only private subnet of the same prefix length.
    #[arg(long)]
    alias: Option<Prefix>,
    #[arg(long, value_enum, default_value = "classic")]
    kind: Kind,
    #[arg(long,default_value_t=mesh::default_mtu())]
    mtu: u16,
    #[cfg(target_os = "linux")]
    /// Only for a Linux exit client. Route public IPv4 for this local UID only.
    #[arg(long)]
    exit_uid: Option<u32>,
    #[arg(long)]
    publish: bool,
    #[cfg(target_os = "android")]
    #[arg(long)]
    fd: Option<i32>,
    #[cfg(target_os = "android")]
    #[arg(skip)]
    pub(crate) vpn: Option<Vpn>,
}
// Read-only hints for choosing and reviewing a local alias. The elevated
// worker rechecks the actual system routes immediately before installing.
pub(crate) async fn local_routes() -> Vec<Prefix> {
    #[cfg(target_os = "android")]
    use crate::interfaces::ipv4_routes;
    #[cfg(target_os = "linux")]
    use linux::ipv4_routes;
    #[cfg(target_os = "macos")]
    use macos::ipv4_routes;
    #[cfg(windows)]
    use win::ipv4_routes;
    tokio::task::spawn_blocking(ipv4_routes)
        .await
        .ok()
        .and_then(Result::ok)
        .unwrap_or_default()
}

pub async fn preview(node: &Engine, id: &str) -> Result<Value> {
    let (mut view, check) = review(node, id)?;
    #[cfg(windows)]
    if !win::supports_secure_loader() {
        view["requiresWindowsUpdate"] = json!(true);
    }
    if !check.is_empty() {
        let routes = local_routes().await;
        view["conflicts"] = json!(
            check
                .iter()
                .filter(|(_, net)| routes.iter().any(|r| net.overlaps(*r)))
                .map(|(id, _)| id)
                .collect::<Vec<_>>()
        );
    }
    Ok(view)
}

fn review(node: &Engine, id: &str) -> Result<(Value, Vec<(String, Prefix)>)> {
    let st = node.state();
    let plan = Plan::read(&st.profile, id)?;
    let socket = st.adapter_socket.as_ref().context("adapter_unavailable")?;
    let plans = Plan::group(&st.profile, &plan)?;
    let args = worker_args(socket, std::process::id(), &plans);
    let running: Vec<_> = plans
        .iter()
        .filter(|p| {
            st.adapters
                .get(&p.id)
                .is_some_and(|adapter| adapter.ready())
        })
        .map(|p| &p.id)
        .collect();
    let check = plans
        .iter()
        .filter(|p| !p.publish && !st.adapters.contains_key(&p.id))
        .filter_map(|p| p.local_subnet().map(|net| (p.id.clone(), net)))
        .collect();
    Ok((
        json!({"plan":plan,"configTag":st.config_tag,"links":&plans[1..],"running":running,"args":args,"mtu":Plan::mtu(&plans),"local":plan.local(),"remote":plan.remote(),"local6":plans.iter().find_map(Plan::local6),"remote6":plan.remote6(),"requiresExitUid": cfg!(target_os="linux") && plan.network.kind==Kind::Exit && !plan.publish,"active":st.adapters.get(id).is_some_and(|adapter| adapter.ready())}),
        check,
    ))
}

// Reconstruct the worker command from typed, validated plans at both ends.
// Never execute a command string received through IPC.
pub(crate) fn worker_args(socket: &str, pid: u32, plans: &[Plan]) -> Vec<String> {
    let plan = &plans[0];
    let mut args = vec![
        "adapter".to_string(),
        "--socket".into(),
        socket.to_owned(),
        "--pid".into(),
        pid.to_string(),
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
    if let Some(prefix) = plan.alias {
        args.extend(["--alias".into(), prefix.to_string()]);
    }
    if plan.network.extended() {
        args.extend([
            "--kind".into(),
            plan.network.kind.name().into(),
            "--mtu".into(),
            plan.network.mtu.to_string(),
        ]);
    }
    if plan.network.mesh {
        args.extend(["--client".into(), plan.network.client.to_string()]);
        if let Some(m) = &plan.network.members {
            args.extend(["--members".into(), m.wire().into()]);
        }
        for edge in &plans[1..] {
            args.extend(["--link".into(), describe_link(edge)]);
        }
    }
    args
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
        ensure!((1..=2048).contains(&n), "invalid_request");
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
    let mut spec = format!(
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
    );
    if let Some(prefix) = edge.alias {
        spec.push('@');
        spec.push_str(&prefix.to_string());
    }
    if edge.network.extended() {
        spec.push_str(&format!(
            ":{}:{}",
            edge.network.kind.name(),
            edge.network.mtu
        ));
    }
    if let Some(m) = &edge.network.members {
        spec.push(':');
        spec.push_str(m.wire());
    }
    spec
}

fn parse_link(input: &str, device: &str) -> Result<Plan> {
    let parts: Vec<_> = input.split(':').collect();
    let [id, peer, rev, role, host, client, subnet, options @ ..] = parts.as_slice() else {
        bail!("invalid_network")
    };
    let (kind, mtu) = match options {
        [] => (Kind::Classic, mesh::default_mtu()),
        [kind, mtu] | [kind, mtu, _] => (
            <Kind as clap::ValueEnum>::from_str(kind, false).map_err(anyhow::Error::msg)?,
            mtu.parse()?,
        ),
        _ => bail!("invalid_network"),
    };
    let (subnet, alias) = match subnet.split_once('@') {
        Some((scope, alias)) => (scope, Some(alias.parse().map_err(anyhow::Error::msg)?)),
        None => (*subnet, None),
    };
    let plan = Plan {
        alias,
        id: id.to_string(),
        peer: peer.to_string(),
        device: device.into(),
        revision: rev.parse()?,
        publish: *role == "P",
        network: Network {
            mesh: true,
            members: options
                .get(2)
                .map(|v| v.to_string().try_into().map_err(anyhow::Error::msg))
                .transpose()?,
            kind,
            mtu,
            host: host.parse()?,
            client: client.parse()?,
            subnet: if subnet == "-" {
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
type Frame = Box<[u8; MAX_FRAME + 4]>;
type Input = tokio::io::ReadHalf<LocalPipe>;
async fn read_frame(
    index: usize,
    mut input: Input,
    mut frame: Frame,
) -> (usize, Input, Frame, Result<usize>) {
    let result = async {
        let n = input.read_u16().await? as usize;
        ensure!((20..=MAX_FRAME).contains(&n), "invalid_network");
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
        out.extend(p.member_routes().map(|(ip, _)| (ip, 32)));
        if let Some(net) = p.local_subnet().filter(|_| !p.publish) {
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
            members: args
                .members
                .map(|s| s.try_into().map_err(anyhow::Error::msg))
                .transpose()?,
            host: args.host,
            client,
            subnet: args.subnet,
            mesh: true,
            kind: args.kind,
            mtu: args.mtu,
        }
    } else {
        ensure!(args.members.is_none(), "invalid_network");
        Network::new(Some(args.host), args.subnet, &args.id)?.with_options(args.kind, args.mtu)?
    };
    let mut plans = vec![Plan {
        network: network.clone(),
        alias: args.alias,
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
    let exit_client = network.kind == Kind::Exit && !args.publish;
    ensure!(
        cfg!(target_os = "linux")
            || network.kind != Kind::Bridge
                && (network.kind != Kind::Exit || cfg!(target_os = "android") && exit_client),
        "gateway_unavailable"
    );
    #[cfg(target_os = "linux")]
    ensure!(exit_client == args.exit_uid.is_some(), "exit_uid_required");
    let mut pipes = Vec::new();
    for p in &plans {
        ensure!(
            !p.publish || p.network.subnet.is_none() || cfg!(target_os = "linux"),
            "gateway_unavailable"
        );
        let pipe = attach(&args.socket, args.pid, p).await?;
        #[cfg(target_os = "linux")]
        if let Some(uid) = args.exit_uid {
            ensure!(
                uid > 0 && uid != u32::MAX && uid != pipe.peer_cred()?.uid(),
                "exit_uid_required"
            );
        }
        pipes.push(pipe);
    }
    // All immutable descriptions have been approved before any route is touched.
    #[cfg(target_os = "linux")]
    let mut dev = linux::create(&plans)?;
    #[cfg(target_os = "macos")]
    let mut dev = macos::create(&plans)?;
    #[cfg(windows)]
    let mut dev = win::create(&plans)?;
    #[cfg(target_os = "android")]
    let establish = || {
        ensure!(!stop.is_cancelled(), "adapter_denied");
        let descriptor = match (args.fd, args.vpn) {
            (Some(fd), None) if !exit_client => fd,
            (None, Some(vpn)) => (vpn.open)(vpn.cookie),
            _ => bail!("adapter_denied"),
        };
        unix::android(descriptor)
    };
    #[cfg(target_os = "android")]
    let mut deferred = if exit_client {
        None
    } else {
        Some(establish()?)
    };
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
        if exit_client {
            tokio::select! {
                _=stop.cancelled()=>return Ok(()),
                ready=timeout(Duration::from_secs(30),io.read_u16())=>{
                    ensure!(matches!(ready,Ok(Ok(0))),"gateway_unavailable");
                }
            }
            #[cfg(target_os = "linux")]
            dev.activate_exit(&plans[0], args.exit_uid.context("exit_uid_required")?)?;
            #[cfg(target_os = "android")]
            {
                deferred = Some(establish()?);
            }
            io.write_u16(0).await?;
        }
        let (input, output) = tokio::io::split(io);
        reads.push(read_frame(i, input, Box::new([0; MAX_FRAME + 4])));
        writes.push(Some(output));
    }
    #[cfg(target_os = "android")]
    let dev = deferred.context("adapter_denied")?;
    let filters: Vec<_> = plans.iter().map(Filter::new).collect();
    let translations: Vec<_> = plans.iter().map(alias::Translation::new).collect();
    let mut incoming: Vec<_> = plans.iter().map(|_| Budget::new()).collect();
    let mut groups = Budget::new();
    let mut replies = exit_client.then(mesh::Replies::default);
    let mut packet = [0u8; MAX_FRAME + 5];
    let mut framed = [0u8; MAX_FRAME + 2];
    while !reads.is_empty() {
        tokio::select! {
            _=stop.cancelled()=>break,
            Some((i,input,mut frame,n))=reads.next()=>{
                if let Ok(n)=n {
                    let p=&plans[i];
                    let scope=filters[i].classify(p.publish,&frame[4..4+n]).context("invalid_network")?;
                    if !(p.publish && matches!(scope,Scope::Member(_))) && (scope!=Scope::Group || incoming[i].allow()) &&
                        replies.as_mut().is_none_or(|flows|flows.returning(&frame[4..4+n])) {
                        if let Some(mapping)=&translations[i] {
                            ensure!(mapping.translate(&mut frame[4..4+n],false),"invalid_network");
                        }
                        dev.write(&mut frame[..4+n]).await?;
                    }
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
                let mut copied=false;
                for (i,slot) in writes.iter_mut().enumerate(){
                    let Some(pipe)=slot else {continue};
                    let local=translations[i].as_ref().map_or(&filters[i], |m| &m.local);
                    let Some(scope)=local.classify(!plans[i].publish,data) else {continue};
                    if plans[i].publish && matches!(scope, Scope::Member(_)){continue;}
                    if !copied {
                        if replies.as_mut().is_some_and(|flows|!flows.forward(data)){break}
                        if scope==Scope::Group && !groups.allow(){ break }
                        framed[..2].copy_from_slice(&(data.len() as u16).to_be_bytes());
                        framed[2..2+data.len()].copy_from_slice(data);
                        if let Some(mapping)=&translations[i] {
                            ensure!(mapping.translate(&mut framed[2..2+data.len()],true),"invalid_network");
                        }
                        copied=true;
                    }
                    // Never reuse a pipe after a partial length-prefixed write.
                    // A failed edge closes its IPC and only its routes are withdrawn.
                    let delay=if scope==Scope::Group {Duration::from_millis(30)}else{Duration::from_secs(1)};
                    if !matches!(timeout(delay,pipe.write_all(&framed[..2+data.len()])).await,Ok(Ok(()))){
                        let _=pipe.shutdown().await;
                        *slot=None;
                    }
                    if scope!=Scope::Group {break}
                }
            }
        }
    }
    Ok(())
}
