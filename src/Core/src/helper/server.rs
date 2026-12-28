//! Standalone, explicitly pinned helper. Only mutually registered, preapproved
//! device pairs can exchange their own observed UDP endpoint or opaque traffic.
use super::*;
use crate::{
    pairing::Credential,
    store::{self, Store},
};
use anyhow::bail;
use rustls::pki_types::{CertificateDer, PrivatePkcs8KeyDer};
use serde_json::{Value, json};
use std::{path::PathBuf, sync::Mutex};
use tokio::{
    net::{TcpListener, UdpSocket},
    sync::{Semaphore, mpsc, oneshot},
    time::Instant,
};
use tokio_util::sync::CancellationToken;
const FILE: &str = "assistant.json";
mod checks;
type Wire = tokio_rustls::server::TlsStream<TcpStream>;

#[derive(clap::Args)]
pub struct Options {
    /// Local TCP and UDP bind address. Use a dedicated port.
    #[arg(long)]
    listen: SocketAddr,
    #[arg(long, value_delimiter = ',', required = true)]
    allow: Vec<String>,
    /// Advertise this IP:port. Initialize an empty directory and print the public card at startup.
    #[arg(long)]
    endpoint: Option<SocketAddr>,
    /// Also print a scannable card on the terminal.
    #[arg(long, requires = "endpoint", conflicts_with = "png")]
    qr: bool,
    /// Save a scannable card in a new PNG file.
    #[arg(long, requires = "endpoint")]
    png: Option<PathBuf>,
    /// Also relay opaque end-to-end encrypted streams when both endpoints agree.
    #[arg(long)]
    relay: bool,
}

fn credential(store: &Store, create: bool) -> Result<Credential> {
    if !create || store.root.join(FILE).exists() {
        return store::read_json(&store.root.join(FILE));
    }
    store.init("Assistant".into())?;
    let c = Credential::new(store)?;
    store.atomic(FILE, &serde_json::to_vec(&c)?)?;
    Ok(c)
}

pub fn init(root: PathBuf, address: SocketAddr) -> Result<Value> {
    ensure!(direct::allowed(address, true), "invalid_endpoint");
    let store = Store::lock(root, true)?;
    public_card(address, &credential(&store, true)?)
}

fn public_card(address: SocketAddr, c: &Credential) -> Result<Value> {
    let card = Card {
        address,
        root: c.issuer.clone(),
    };
    let text = card.encode()?;
    Ok(json!({"card":text,"fingerprint":card.fingerprint(),"endpoint":address}))
}
struct Device {
    checks: checks::Participation,
    rotating: bool,
    expanded: bool,
    tcp: bool,
    last_tcp: Option<Instant>,
    run: String,
    observed: Option<(SocketAddr, Instant)>,
    coordinated: bool,
    homes: BTreeMap<String, String>,
    last_wake: Option<Instant>,
    reverse: Option<(String, String, Instant)>,
    addr: SocketAddr,
    challenge: String,
    updated: Instant,
    network: String,
    peers: BTreeSet<String>,
    relay: bool,
    send: mpsc::Sender<Event>,
}
struct Pending {
    from: String,
    to: String,
    send: oneshot::Sender<Wire>,
}
#[derive(Default)]
struct Book {
    checks: checks::Batches,
    devices: BTreeMap<String, Device>,
    waiting: BTreeMap<String, Pending>,
}
impl Book {
    fn mutual(&self, a: &str, b: &str, relay: bool) -> bool {
        let (Some(left), Some(right)) = (self.devices.get(a), self.devices.get(b)) else {
            return false;
        };
        // Each independently paired edge pins the other device's home.
        // Both statements are signed and must agree in both directions.
        left.homes.get(b).unwrap_or(&left.network) == &right.network
            && right.homes.get(a).unwrap_or(&right.network) == &left.network
            && left.peers.contains(b)
            && right.peers.contains(a)
            && (!relay || left.relay && right.relay)
            && left.updated.elapsed() < Duration::from_secs(32)
            && right.updated.elapsed() < Duration::from_secs(32)
    }
    // A reconnect can change any of the signed permissions. Remove only
    // this helper's observations. An established end-to-end connection
    // never takes its authorization from a rendezvous server.
    fn withdraw(&mut self, me: &str) {
        if !self.devices.contains_key(me) {
            return;
        }
        for (other, device) in &self.devices {
            if device.coordinated && self.mutual(me, other, false) {
                let _ = device.send.try_send(Event::Withdraw { peer: me.into() });
            }
        }
        self.checks.withdraw(me);
        for device in self.devices.values_mut() {
            device.checks.forget(me);
        }
        self.devices.remove(me);
        self.waiting.retain(|_, w| w.to != me && w.from != me);
    }
    // This is the actual TCP four-tuple of each current TLS watch.
    // The request carries only a target identity. A client can never
    // supply an IP, port, service name, mapping or destination range.
    fn offer_stream(&mut self, me: &str, peer: &str, connect: bool) {
        if !self.mutual(me, peer, false)
            || ![me, peer].iter().all(|&k| {
                let d = &self.devices[k];
                d.tcp && crate::stun::refresh::public(d.addr)
            })
        {
            return;
        }
        if connect {
            let d = self.devices.get_mut(peer).unwrap();
            if d.last_tcp
                .is_some_and(|t| t.elapsed() < Duration::from_secs(2))
            {
                return;
            }
            d.last_tcp = Some(Instant::now());
        }
        let _ = self.devices[peer].send.try_send(Event::TcpPeer {
            peer: me.into(),
            address: self.devices[me].addr,
            connect,
        });
    }
    fn refresh(&mut self, device: &str) {
        let relay = self
            .devices
            .keys()
            .filter(|other| self.mutual(device, other, true))
            .cloned()
            .collect();
        if let Some(d) = self.devices.get_mut(device) {
            d.challenge = id(12);
            let _ = d.send.try_send(Event::Probe {
                nonce: d.challenge.clone(),
                relay,
            });
        }
    }
    fn observed(&mut self, nonce: &str, addr: SocketAddr) {
        if self.checks.contains(nonce) {
            self.observe_check(nonce, addr);
            return;
        }
        let Some((me, origin)) = self.devices.iter_mut().find(|(_, d)| {
            d.challenge == nonce
                && d.addr.ip() == addr.ip()
                && d.updated.elapsed() < Duration::from_secs(24)
        }) else {
            return;
        };
        let me = me.clone();
        origin.challenge.clear();
        origin.observed = Some((addr, Instant::now()));
        if origin.coordinated {
            let _ = origin.send.try_send(Event::Observed { udp: addr });
        }
        let return_path = origin.send.clone();
        let pending = origin
            .reverse
            .clone()
            .filter(|(_, _, at)| at.elapsed() < Duration::from_secs(3));
        let mut delivered = false;
        for (other, d) in &self.devices {
            if self.mutual(&me, other, false) {
                // Only the intended v2 peer receives the correlation id,
                // together with our own fresh observation of the requester.
                let reverse = pending
                    .as_ref()
                    .filter(|(to, _, _)| d.coordinated && to == other)
                    .map(|(_, sid, _)| sid.clone());
                let requested = reverse.is_some();
                let sent = d.send.try_send(Event::Hint {
                    peer: me.clone(),
                    udp: addr,
                    reverse,
                });
                delivered |= requested && sent.is_ok();
                if let Some((udp, _)) = d
                    .observed
                    .filter(|(_, at)| at.elapsed() < Duration::from_secs(22))
                {
                    let _ = return_path.try_send(Event::Hint {
                        peer: other.clone(),
                        udp,
                        reverse: None,
                    });
                }
            }
        }
        if delivered && let Some(device) = self.devices.get_mut(&me) {
            device.reverse = None;
        }
    }
}

struct Server {
    book: Mutex<Book>,
    allowed: BTreeSet<String>,
    relay: bool,
    tls: tokio_rustls::TlsAcceptor,
}
impl Server {
    async fn register(
        self: &Arc<Self>,
        mut io: Wire,
        request: Request,
        addr: SocketAddr,
    ) -> Result<()> {
        let expanded = io.get_ref().1.alpn_protocol() == Some(V6);
        let rotating = expanded || io.get_ref().1.alpn_protocol() == Some(V5);
        let checks = rotating || matches!(io.get_ref().1.alpn_protocol(), Some(V3 | V4));
        let coordinated = checks || io.get_ref().1.alpn_protocol() == Some(V2);
        let (send, mut rx) = mpsc::channel(160);
        let run = id(16);
        let me = request.device;
        {
            let mut book = self.book.lock().unwrap();
            book.withdraw(&me);
            book.devices.insert(
                me.clone(),
                Device {
                    checks: Default::default(),
                    rotating,
                    expanded,
                    tcp: request.tcp,
                    last_tcp: None,
                    run: run.clone(),
                    addr,
                    network: request.network,
                    peers: request.targets,
                    updated: Instant::now(),
                    send,
                    observed: None,
                    coordinated,
                    homes: request.homes,
                    last_wake: None,
                    reverse: None,
                    challenge: String::new(),
                    relay: request.relay && self.relay,
                },
            );
            book.refresh(&me);
            let active: Vec<_> = book
                .devices
                .keys()
                .filter(|k| book.mutual(k, &me, false))
                .cloned()
                .collect();
            for k in active {
                book.refresh(&k);
                book.offer_stream(&me, &k, false);
                book.offer_stream(&k, &me, false);
            }
        }
        let live = async {
            let (mut input, mut output) = tokio::io::split(&mut io);
            let send = async {
                while let Some(msg) = rx.recv().await {
                    timeout(Duration::from_secs(5), write(&mut output, &msg)).await??;
                }
                Ok::<(), anyhow::Error>(())
            };
            let mut last = None;
            let mut previous_check = None::<Instant>;
            let mut previous_tcp = None::<Instant>;
            let receive = async {
                loop {
                    let action = timeout(Duration::from_secs(32), input.read_u8()).await??;
                    if request.tcp && action == 5 {
                        ensure!(
                            previous_tcp.is_none_or(|t| t.elapsed() >= Duration::from_secs(1)),
                            "rate_limited"
                        );
                        previous_tcp = Some(Instant::now());
                        let mut body = [0; 32];
                        timeout(Duration::from_secs(3), input.read_exact(&mut body)).await??;
                        let mut book = self.book.lock().unwrap();
                        ensure!(
                            book.devices.get(&me).is_some_and(|d| d.run == run),
                            "not_ready"
                        );
                        book.offer_stream(&me, &hex::encode(body), true);
                        continue;
                    }
                    if checks && matches!(action, 3 | 4) {
                        ensure!(
                            previous_check
                                .is_none_or(|at| at.elapsed() >= Duration::from_millis(600)),
                            "rate_limited"
                        );
                        previous_check = Some(Instant::now());
                        let mut body = [0; 49];
                        timeout(Duration::from_secs(3), input.read_exact(&mut body)).await??;
                        self.check_ready(&me, &run, action - 2, body)?;
                        continue;
                    }
                    let target = match action {
                        1 => None,
                        2 if coordinated => {
                            let mut body = [0; 48];
                            timeout(Duration::from_secs(3), input.read_exact(&mut body)).await??;
                            Some((hex::encode(&body[..32]), hex::encode(&body[32..])))
                        }
                        _ => bail!("helper_protocol"),
                    };
                    let mut book = self.book.lock().unwrap();
                    let d = book.devices.get_mut(&me).context("not_ready")?;
                    ensure!(
                        d.run == run
                            && last.is_none_or(|t: Instant| t.elapsed()
                                >= Duration::from_millis(if coordinated { 500 } else { 3000 })),
                        "rate_limited"
                    );
                    d.updated = Instant::now();
                    last = Some(d.updated);
                    if let Some((other, sid)) = &target {
                        ensure!(d.peers.contains(other), "forbidden");
                        d.reverse = Some((other.clone(), sid.clone(), d.updated));
                    }
                    book.refresh(&me);
                    // Wake just the requested, mutually authorized peer. A
                    // requester can't supply an endpoint or trigger relay.
                    if let Some((other, _)) = target
                        && book.mutual(&me, &other, false)
                        && let Some(d) = book.devices.get_mut(&other)
                        && d.last_wake
                            .is_none_or(|t| t.elapsed() >= Duration::from_secs(1))
                    {
                        d.last_wake = Some(Instant::now());
                        book.refresh(&other);
                    }
                }
            };
            tokio::select! {r=send=>r,r=receive=>r}
        }
        .await;
        let mut book = self.book.lock().unwrap();
        if book.devices.get(&me).is_some_and(|d| d.run == run) {
            book.withdraw(&me);
        }
        live
    }
    async fn connect(&self, mut io: Wire, request: Request, addr: SocketAddr) -> Result<()> {
        let (sid, calling) = match request.action {
            Action::Dial(sid) => (sid, true),
            Action::Answer(sid) => (sid, false),
            Action::Watch => unreachable!(),
        };
        ensure!(
            is_hex(&sid, 32) && request.targets.len() == 1 && self.relay,
            "relay_disabled"
        );
        let from = request.device;
        let to = request.targets.first().context("not_ready")?.to_string();
        let rx = {
            let mut book = self.book.lock().unwrap();
            ensure!(
                book.mutual(&from, &to, true)
                    && book
                        .devices
                        .get(&from)
                        .is_some_and(|d| d.network == request.network && d.addr.ip() == addr.ip()),
                "forbidden"
            );
            if !calling {
                ensure!(
                    book.waiting
                        .get(&sid)
                        .is_some_and(|w| w.from == to && w.to == from),
                    "forbidden"
                );
                let w = book.waiting.remove(&sid).context("not_ready")?;
                let _ = w.send.send(io);
                return Ok(());
            }
            ensure!(
                !book.waiting.contains_key(&sid) && book.waiting.len() < 64,
                "capacity"
            );
            let (send, rx) = oneshot::channel();
            book.devices
                .get(&to)
                .context("not_ready")?
                .send
                .try_send(Event::Call {
                    source: from.clone(),
                    sid: sid.clone(),
                })
                .map_err(|_| anyhow::anyhow!("capacity"))?;
            book.waiting.insert(
                sid.clone(),
                Pending {
                    from: from.clone(),
                    to: to.clone(),
                    send,
                },
            );
            rx
        };
        let answer = timeout(Duration::from_secs(5), rx).await;
        let mut other = match answer {
            Ok(Ok(peer)) => peer,
            _ => {
                self.book.lock().unwrap().waiting.remove(&sid);
                bail!("helper_unavailable")
            }
        };
        ensure!(
            self.book.lock().unwrap().mutual(&from, &to, true),
            "forbidden"
        );
        io.write_u8(1).await?;
        other.write_u8(1).await?;
        io.flush().await?;
        other.flush().await?;
        // A cap on both concurrent sockets and bytes per direction. The helper
        // never connects to a supplied address, inspects ports or decrypts data.
        let (a, b) = tokio::io::split(io);
        let (c, d) = tokio::io::split(other);
        async fn copy(
            r: impl AsyncReadExt + Unpin,
            mut w: impl AsyncWriteExt + Unpin,
        ) -> Result<()> {
            let mut reader = r.take(64 * 1024 * 1024 * 1024);
            let mut data = [0; 16384];
            loop {
                let n = timeout(Duration::from_secs(180), reader.read(&mut data)).await??;
                if n == 0 {
                    break;
                }
                timeout(Duration::from_secs(30), w.write_all(&data[..n])).await??;
                w.flush().await?;
            }
            Ok(())
        }
        tokio::select! {r=copy(a,d)=>r,r=copy(c,b)=>r}
    }
    async fn handle(self: &Arc<Self>, socket: TcpStream, addr: SocketAddr) -> Result<()> {
        let (io, request) = timeout(Duration::from_secs(6), async {
            socket.set_nodelay(true)?;
            let mut io = self.tls.accept(socket).await?;
            let protocol = io.get_ref().1.alpn_protocol();
            ensure!(
                matches!(protocol, Some(ALPN | V2 | V3 | V4 | V5 | V6)),
                "helper_protocol"
            );
            let coordinated = matches!(protocol, Some(V2 | V3 | V4 | V5 | V6));
            let tcp = matches!(protocol, Some(V4 | V5 | V6));
            let mut challenge = [0; 32];
            getrandom::fill(&mut challenge).map_err(|_| anyhow::anyhow!("not_ready"))?;
            io.write_all(&challenge).await?;
            io.flush().await?;
            let signed: Signed = read(&mut io).await?;
            let req = signed.request;
            ensure!(
                self.allowed.contains(&req.device)
                    && (!req.tcp || tcp && matches!(req.action, Action::Watch))
                    && is_hex(&req.network, 64)
                    && !req.targets.contains(&req.device)
                    && (1..=64).contains(&req.targets.len())
                    && req.targets.iter().all(|p| is_hex(p, 64))
                    && (req.homes.is_empty() || coordinated && req.homes.iter().all(|(peer,home)|
                        req.targets.contains(peer) && is_hex(home,64))),
                "forbidden"
            );
            pairing::verify(
                &req.device,
                &signed.key,
                &signed_data(&challenge, &req)?,
                &signed.signature,
            )?;
            Ok::<_, anyhow::Error>((io, req))
        })
        .await??;
        if matches!(request.action, Action::Watch) {
            self.register(io, request, addr).await
        } else {
            self.connect(io, request, addr).await
        }
    }
}

pub async fn serve(root: PathBuf, options: Options, stop: CancellationToken) -> Result<()> {
    let Options {
        listen,
        allow,
        relay,
        endpoint,
        qr,
        png,
    } = options;
    let allowed: BTreeSet<_> = allow.into_iter().collect();
    ensure!(
        listen.port() >= 1024
            && (2..=64).contains(&allowed.len())
            && allowed.iter().all(|p| is_hex(p, 64)),
        "invalid_request"
    );
    if let Some(addr) = endpoint {
        ensure!(
            direct::allowed(addr, true) && addr.is_ipv4() == listen.is_ipv4(),
            "invalid_endpoint"
        );
    }
    let store = Store::lock(root, endpoint.is_some())?;
    let c = credential(&store, endpoint.is_some())?;
    let info = endpoint.map(|a| public_card(a, &c)).transpose()?;
    let mut tls = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::aws_lc_rs::default_provider(),
    ))
    .with_protocol_versions(&[&rustls::version::TLS13])?
    .with_no_client_auth()
    .with_single_cert(
        vec![CertificateDer::from(STANDARD.decode(c.certificate)?)],
        PrivatePkcs8KeyDer::from(store.key()?.serialize_der()).into(),
    )?;
    tls.alpn_protocols = vec![
        V6.into(),
        V5.into(),
        V4.into(),
        V3.into(),
        V2.into(),
        ALPN.into(),
    ];
    tls.send_tls13_tickets = 0;
    let state = Arc::new(Server {
        allowed,
        relay,
        tls: tokio_rustls::TlsAcceptor::from(Arc::new(tls)),
        book: Mutex::new(Book::default()),
    });
    let listener = TcpListener::bind(listen).await?;
    let udp = UdpSocket::bind(listen).await?;
    if let Some(info) = info {
        crate::cli::show_helper(&info, qr, png.as_deref())?;
    }
    #[cfg(not(any(target_os = "android", feature = "router")))]
    crate::cli::helper_firewall(&store.root, listen);
    let budget = Arc::new(Semaphore::new(192));
    let mut packet = [0; 21];
    loop {
        tokio::select! {
            _=stop.cancelled()=>return Ok(()),
            accepted=listener.accept()=>{
                let (socket,addr)=accepted?;
                if let Ok(slot)=budget.clone().try_acquire_owned(){
                    let server=state.clone();
                    tokio::spawn(async move{
                        let _slot=slot;
                        let _=server.handle(socket,addr).await;
                    });
                }
            },
            received=udp.recv_from(&mut packet)=>{
                let (n,addr)=received?;
                if n==20 && packet[..8]==[0,1,0,0,0x21,0x12,0xa4,0x42] && direct::allowed(addr,listen.ip().is_loopback()){
                    state.book.lock().unwrap().observed(&hex::encode(&packet[8..20]),addr);
                }
            }
        }
    }
}
