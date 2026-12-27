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
type Wire = tokio_rustls::server::TlsStream<TcpStream>;

pub fn init(root: PathBuf, address: SocketAddr) -> Result<Value> {
    ensure!(direct::allowed(address, true), "invalid_endpoint");
    let store = Store::lock(root, true)?;
    let credential: Credential = if store.root.join(FILE).exists() {
        store::read_json(&store.root.join(FILE))?
    } else {
        store.init("Assistant".into())?;
        let c = Credential::new(&store)?;
        store.atomic(FILE, &serde_json::to_vec(&c)?)?;
        c
    };
    let card = Card {
        address,
        root: credential.issuer,
    };
    let text = card.encode()?;
    Ok(json!({"card":text,"fingerprint":card.fingerprint(),"endpoint":address}))
}
struct Device {
    run: String,
    observed: Option<SocketAddr>,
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
    devices: BTreeMap<String, Device>,
    waiting: BTreeMap<String, Pending>,
}
impl Book {
    fn mutual(&self, a: &str, b: &str, relay: bool) -> bool {
        let (Some(left), Some(right)) = (self.devices.get(a), self.devices.get(b)) else {
            return false;
        };
        left.network == right.network
            && left.peers.contains(b)
            && right.peers.contains(a)
            && (!relay || left.relay && right.relay)
            && left.updated.elapsed() < Duration::from_secs(32)
            && right.updated.elapsed() < Duration::from_secs(32)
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
        let Some((me, origin)) = self.devices.iter_mut().find(|(_, d)| {
            d.challenge == nonce
                && d.addr.ip() == addr.ip()
                && d.updated.elapsed() < Duration::from_secs(24)
        }) else {
            return;
        };
        let me = me.clone();
        origin.challenge.clear();
        origin.observed = Some(addr);
        let return_path = origin.send.clone();
        for (other, d) in &self.devices {
            if self.mutual(&me, other, false) {
                let _ = d.send.try_send(Event::Hint {
                    peer: me.clone(),
                    udp: addr,
                });
                if let Some(udp) = d.observed {
                    let _ = return_path.try_send(Event::Hint {
                        peer: other.clone(),
                        udp,
                    });
                }
            }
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
    async fn register(&self, mut io: Wire, request: Request, addr: SocketAddr) -> Result<()> {
        let (send, mut rx) = mpsc::channel(160);
        let run = id(16);
        let me = request.device;
        {
            let mut book = self.book.lock().unwrap();
            book.devices.insert(
                me.clone(),
                Device {
                    run: run.clone(),
                    addr,
                    network: request.network,
                    peers: request.targets,
                    updated: Instant::now(),
                    send,
                    observed: None,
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
            let receive = async {
                loop {
                    ensure!(
                        timeout(Duration::from_secs(32), input.read_u8()).await?? == 1,
                        "helper_protocol"
                    );
                    let mut book = self.book.lock().unwrap();
                    let d = book.devices.get_mut(&me).context("not_ready")?;
                    ensure!(
                        d.run == run
                            && last.is_none_or(|t: Instant| t.elapsed() >= Duration::from_secs(3)),
                        "rate_limited"
                    );
                    d.updated = Instant::now();
                    last = Some(d.updated);
                    book.refresh(&me);
                }
            };
            tokio::select! {r=send=>r,r=receive=>r}
        }
        .await;
        let mut book = self.book.lock().unwrap();
        if book.devices.get(&me).is_some_and(|d| d.run == run) {
            book.devices.remove(&me);
            book.waiting.retain(|_, w| w.to != me && w.from != me);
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
    async fn handle(&self, socket: TcpStream, addr: SocketAddr) -> Result<()> {
        let (io, request) = timeout(Duration::from_secs(6), async {
            socket.set_nodelay(true)?;
            let mut io = self.tls.accept(socket).await?;
            ensure!(
                io.get_ref().1.alpn_protocol() == Some(ALPN),
                "helper_protocol"
            );
            let mut challenge = [0; 32];
            getrandom::fill(&mut challenge).map_err(|_| anyhow::anyhow!("not_ready"))?;
            io.write_all(&challenge).await?;
            io.flush().await?;
            let signed: Signed = read(&mut io).await?;
            let req = signed.request;
            ensure!(
                self.allowed.contains(&req.device)
                    && is_hex(&req.network, 64)
                    && !req.targets.contains(&req.device)
                    && (1..=64).contains(&req.targets.len())
                    && req.targets.iter().all(|p| is_hex(p, 64)),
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

pub async fn serve(
    root: PathBuf,
    listen: SocketAddr,
    allow: Vec<String>,
    relay: bool,
    stop: CancellationToken,
) -> Result<()> {
    let allowed: BTreeSet<_> = allow.into_iter().collect();
    ensure!(
        listen.port() >= 1024
            && (2..=64).contains(&allowed.len())
            && allowed.iter().all(|p| is_hex(p, 64)),
        "invalid_request"
    );
    let store = Store::lock(root, false)?;
    let c: Credential = store::read_json(&store.root.join(FILE))?;
    let mut tls = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::aws_lc_rs::default_provider(),
    ))
    .with_protocol_versions(&[&rustls::version::TLS13])?
    .with_no_client_auth()
    .with_single_cert(
        vec![CertificateDer::from(STANDARD.decode(c.certificate)?)],
        PrivatePkcs8KeyDer::from(store.key()?.serialize_der()).into(),
    )?;
    tls.alpn_protocols = vec![ALPN.into()];
    tls.send_tls13_tickets = 0;
    let state = Arc::new(Server {
        allowed,
        relay,
        tls: tokio_rustls::TlsAcceptor::from(Arc::new(tls)),
        book: Mutex::new(Book::default()),
    });
    let listener = TcpListener::bind(listen).await?;
    let udp = UdpSocket::bind(listen).await?;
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
