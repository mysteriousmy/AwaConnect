//! Protected local management. Native control and opt-in browser control run
//! on separate listeners and use non-interchangeable credentials.
use crate::{
    api::{self, Action},
    engine::{Engine, reason},
    http,
    model::{digest, id, now},
    store,
};
use anyhow::{Context, Result, bail, ensure};
use axum::body::Body;
use bytes::Bytes;
use http_body_util::{BodyExt, Full, Limited};
use hyper::{
    Request, Response, StatusCode, body::Incoming, header, server::conn::http1, service::service_fn,
};
use hyper_util::rt::{TokioIo, TokioTimer};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    convert::Infallible,
    path::{Path, PathBuf},
    sync::Arc,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use tokio::{
    net::TcpListener,
    sync::{OwnedSemaphorePermit, RwLock, Semaphore, mpsc, oneshot},
    time::timeout,
};
use tokio_util::{io::ReaderStream, sync::CancellationToken};
use zeroize::{Zeroize, Zeroizing};

const API: &str = "/v1/api";
const INPUT: usize = 16 * 1024;

#[derive(Serialize, Deserialize)]
pub struct Ipc {
    pub address: String,
    #[cfg(windows)]
    pub pipe: String,
    pub token: String,
    pub pid: u32,
}
impl Drop for Ipc {
    fn drop(&mut self) {
        self.token.zeroize();
    }
}

struct Credential {
    hash: String,
    csrf: String,
    expires: Instant,
    created: u64,
}
impl Credential {
    fn new(token: &str, csrf: String, lifetime: u64) -> Self {
        Self {
            hash: digest(token.as_bytes()),
            csrf,
            expires: Instant::now() + Duration::from_secs(lifetime),
            created: now(),
        }
    }
    fn live(&self, lifetime: u64) -> bool {
        Instant::now() < self.expires && (self.created..self.created + lifetime).contains(&now())
    }
    fn valid(&self, token: &str, lifetime: u64) -> bool {
        self.live(lifetime) && equal(&self.hash, &digest(token.as_bytes()))
    }
}
fn equal(a: &str, b: &str) -> bool {
    a.as_bytes().ct_eq(b.as_bytes()).into()
}

#[derive(Default)]
struct Browser {
    code: Option<Credential>,
    // This independent handle lets the native UI retire an already-used
    // code. It is never accepted for authentication.
    display_id: String,
    session: Option<Credential>,
    failures: u8,
}
impl Browser {
    fn issue(&mut self) -> Value {
        let code = id(16);
        let credential = Credential::new(&code, String::new(), 90);
        let expires = credential.created + 90;
        self.code = Some(credential);
        self.display_id = id(8);
        self.failures = 0;
        json!({"code":code,"expires":expires,"displayId":self.display_id})
    }
    fn login(&mut self, code: &str) -> Option<Value> {
        if !self.code.as_ref().is_some_and(|c| c.valid(code, 90)) {
            self.failures = self.failures.saturating_add(1);
            if self.failures >= 5 {
                self.code = None;
            }
            return None;
        }
        self.code = None;
        let token = id(32);
        let csrf = id(24);
        self.session = Some(Credential::new(&token, csrf.clone(), 900));
        Some(json!({"token":token,"csrf":csrf,"expires":now()+900}))
    }
    fn authenticated(&self, token: &str, csrf: &str) -> bool {
        self.session
            .as_ref()
            .is_some_and(|s| s.valid(token, 900) && equal(&s.csrf, csrf))
    }
}

struct Controller {
    node: Arc<Engine>,
    #[cfg(target_os = "android")]
    bundle: crate::android_web::Bundle,
    ipc: Ipc,
    web: RwLock<Browser>,
    console: mpsc::Sender<ConsoleChange>,
}

struct ConsoleChange {
    port: Option<u16>,
    result: oneshot::Sender<Result<Value>>,
}

struct Console {
    listener: TcpListener,
    cancel: CancellationToken,
}

async fn open_console(node: &Engine, port: u16) -> Result<Console> {
    ensure!(port == 0 || port >= 1024, "invalid_request");
    let _operation = node.operations.lock().await;
    ensure!(node.state().web.is_none(), "web_already_running");
    let listener = TcpListener::bind((std::net::Ipv4Addr::LOCALHOST, port))
        .await
        .context("port_busy")?;
    let address = listener.local_addr()?;
    let mut st = node.state();
    ensure!(
        !st.profile.services.iter().any(|b| b.target == address)
            && !st.profile.accesses.iter().any(|a| a.listen == address)
            && !st.listeners.values().any(|a| a.addr == address),
        "management_target"
    );
    st.web = Some(address);
    st.management.push(address);
    st.event("web_enabled", None);
    Ok(Console {
        listener,
        cancel: node.shutdown.child_token(),
    })
}

// A forced stop (including an Android package upgrade) can bypass Drop.
// Once we own the profile lock the previous endpoint cannot still be live.
// Clear the old discovery record even if profile or key validation fails.
pub(crate) fn clear_stale_ipc(store: &store::Store) -> Result<()> {
    let record = store.root.join(store::IPC);
    match record.symlink_metadata() {
        Ok(_) => {
            store::private_path(&record, false)?;
            std::fs::remove_file(&record)?;
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(e.into()),
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::FileTypeExt;
        for name in ["control.sock", "net.sock"] {
            let endpoint = store.root.join(name);
            match endpoint.symlink_metadata() {
                Ok(meta) => {
                    ensure!(meta.file_type().is_socket(), "unsafe_path");
                    std::fs::remove_file(endpoint)?;
                }
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(e.into()),
            }
        }
    }
    Ok(())
}

struct Guard(PathBuf);
impl Drop for Guard {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(self.0.join(store::IPC));
        #[cfg(unix)]
        for name in ["control.sock", "net.sock"] {
            let _ = std::fs::remove_file(self.0.join(name));
        }
    }
}

fn failure(code: &str, status: StatusCode) -> Response<Body> {
    json_response(json!({"ok":false,"error":code}), status)
}
fn json_response(data: Value, status: StatusCode) -> Response<Body> {
    Response::builder()
        .status(status)
        .header(header::CONTENT_TYPE, "application/json; charset=utf-8")
        .header(header::CACHE_CONTROL, "no-store")
        .header("X-Content-Type-Options", "nosniff")
        .body(Body::from(data.to_string()))
        .unwrap()
}

fn content_type(path: &Path) -> Option<&'static str> {
    Some(match path.extension()?.to_str()? {
        "html" => "text/html; charset=utf-8",
        "css" => "text/css",
        "js" | "mjs" => "text/javascript",
        "wasm" => "application/wasm",
        "bin" | "dat" | "blat" | "ttf" | "otf" => "application/octet-stream",
        "woff2" => "font/woff2",
        "woff" => "font/woff",
        "webmanifest" => "application/manifest+json",
        "svg" => "image/svg+xml",
        "png" => "image/png",
        "webp" => "image/webp",
        "ico" => "image/x-icon",
        _ => return None,
    })
}

// Only allow the published AwAUI bundle. Never serve arbitrary JSON or debug
// files, even if a mistaken web root contains other profile directories.
async fn static_file(root: &Path, uri: &str, encodings: &str) -> Result<Response<Body>> {
    let name = if uri == "/" {
        "index.html"
    } else {
        uri.strip_prefix('/').context("invalid_request")?
    };
    ensure!(
        (matches!(name, "index.html" | "main.js" | "mark.svg")
            || ["_framework/", "_content/", "fonts/"]
                .iter()
                .any(|prefix| name.starts_with(prefix)))
            && name.len() <= 512
            && name.split('/').all(|s| !s.is_empty()
                && !s.starts_with('.')
                && s.bytes()
                    .all(|c| c.is_ascii_alphanumeric() || b"_.-@+".contains(&c))),
        "invalid_request"
    );
    let kind = content_type(Path::new(name)).context("invalid_request")?;
    let mut path = root.join(name);
    let mut response = Response::builder();
    for (encoding, extension) in [("br", "br"), ("gzip", "gz")] {
        if !encodings
            .split(',')
            .any(|value| value.trim().eq_ignore_ascii_case(encoding))
        {
            continue;
        }
        let candidate = root.join(format!("{name}.{extension}"));
        if tokio::fs::try_exists(&candidate).await.unwrap_or(false) {
            path = candidate;
            response = response.header(header::CONTENT_ENCODING, encoding);
            break;
        }
    }
    let canonical = tokio::fs::canonicalize(&path).await?;
    ensure!(
        canonical == path && canonical.starts_with(root),
        "invalid_request"
    );
    let mut options = tokio::fs::OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    let file = options.open(&path).await?;
    let meta = file.metadata().await?;
    // A hard link has no symlink target and survives canonicalization.
    // Check the selected file, including precompressed representations.
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        ensure!(meta.nlink() == 1, "invalid_request");
    }
    #[cfg(windows)]
    ensure!(crate::windows::single_link(&file), "invalid_request");
    ensure!(
        meta.is_file() && meta.len() <= 96 * 1024 * 1024,
        "invalid_request"
    );
    Ok(response.header(header::CONTENT_TYPE,kind)
        .header(header::VARY,"Accept-Encoding")
        .header(header::CONTENT_LENGTH,meta.len())
        .header("Cross-Origin-Opener-Policy","same-origin")
        .header("Cross-Origin-Embedder-Policy","require-corp")
        .header("Cross-Origin-Resource-Policy","same-origin")
        .header("X-Content-Type-Options","nosniff")
        .header("X-Frame-Options","DENY")
        .header("Referrer-Policy","no-referrer")
        .header("Permissions-Policy","geolocation=(), microphone=(), camera=()")
        .header("Content-Security-Policy","default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; worker-src 'self' blob:; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; font-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'")
        .header(header::CACHE_CONTROL,"no-cache")
        .body(Body::from_stream(ReaderStream::with_capacity(file,65536)))?)
}

fn header_value<'a>(req: &'a Request<Incoming>, name: &str) -> &'a str {
    let mut all = req.headers().get_all(name).iter();
    let first = all.next().and_then(|h| h.to_str().ok()).unwrap_or("");
    if all.next().is_some() { "" } else { first }
}

impl Controller {
    fn web_root(&self) -> Option<&Path> {
        let root = self.node.opts.web_root.as_deref();
        #[cfg(target_os = "android")]
        let root = root.or_else(|| self.bundle.root());
        root
    }

    async fn dispatch(
        self: &Arc<Self>,
        req: Request<Incoming>,
        browser: bool,
        slot: Arc<OwnedSemaphorePermit>,
    ) -> Response<Body> {
        let uri = req.uri().path();
        let host = if browser {
            let Some(address) = self.node.state().web else {
                return failure("web_disabled", StatusCode::FORBIDDEN);
            };
            address.to_string()
        } else {
            self.ipc.address.clone()
        };
        if header_value(&req, "host") != host
            || req.uri().authority().is_some()
            || req.uri().query().is_some()
                && (req.method() != hyper::Method::GET || uri.starts_with("/v1/"))
        {
            return failure("bad_origin", StatusCode::FORBIDDEN);
        }
        if browser && req.method() == hyper::Method::GET && !uri.starts_with("/v1/") {
            if let Some(root) = self.web_root()
                && let Ok(response) =
                    static_file(root, uri, header_value(&req, "accept-encoding")).await
            {
                return response;
            }
            return failure("not_found", StatusCode::NOT_FOUND);
        }
        let login = browser && uri == "/v1/login";
        if req.method() != hyper::Method::POST || (!login && uri != API) {
            return failure("not_found", StatusCode::NOT_FOUND);
        }
        let origin = if browser {
            header_value(&req, "origin") == format!("http://{host}")
        } else {
            !req.headers().contains_key("origin")
        };
        if !origin
            || header_value(&req, "x-awa-request") != "1"
            || !header_value(&req, "content-type")
                .split(';')
                .next()
                .is_some_and(|t| t.eq_ignore_ascii_case("application/json"))
        {
            return failure("bad_origin", StatusCode::FORBIDDEN);
        }
        let token = header_value(&req, "authorization")
            .strip_prefix("Bearer ")
            .unwrap_or("");
        let csrf = header_value(&req, "x-awa-csrf");
        if !login
            && !(if browser {
                self.web.read().await.authenticated(token, csrf)
            } else {
                equal(&self.ipc.token, token)
            })
        {
            return failure("auth_required", StatusCode::UNAUTHORIZED);
        }
        let token = Zeroizing::new(token.to_owned());
        let csrf = Zeroizing::new(csrf.to_owned());
        let Ok(Ok(body)) = timeout(
            Duration::from_secs(4),
            Limited::new(req.into_body(), INPUT).collect(),
        )
        .await
        else {
            return failure("invalid_request", StatusCode::BAD_REQUEST);
        };
        let body = body.to_bytes();
        if login {
            #[derive(Deserialize)]
            #[serde(deny_unknown_fields)]
            struct Login {
                code: String,
            }
            let input = serde_json::from_slice::<Login>(&body)
                .map(|l| l.code)
                .unwrap_or_default();
            if let Some(auth) = self.web.write().await.login(input.trim()) {
                self.node.state().event("web_login", None);
                return json_response(json!({"ok":true,"data":auth}), StatusCode::OK);
            }
            return failure("auth_required", StatusCode::UNAUTHORIZED);
        }
        let Ok(action) = serde_json::from_slice::<Action>(&body) else {
            return failure("invalid_request", StatusCode::BAD_REQUEST);
        };
        let result = if matches!(
            action,
            Action::Discover { .. } | Action::CheckMoonlight { .. }
        ) {
            // Read-only queries follow their caller's lifetime.
            // Dropping the future cancels only this query, never user traffic.
            let _slot = slot;
            self.execute(action, browser, &token, &csrf).await
        } else {
            // Completing a durable change outlives a disconnected HTTP caller.
            // Keep its connection slot until the operation actually returns.
            let client = self.clone();
            tokio::spawn(async move {
                let _slot = slot;
                client.execute(action, browser, &token, &csrf).await
            })
            .await
            .unwrap_or_else(|_| Err(anyhow::anyhow!("interrupted")))
        };
        match result {
            Ok(data) => json_response(json!({"ok":true,"data":data}), StatusCode::OK),
            Err(e) if reason(&e) == "auth_required" => {
                failure("auth_required", StatusCode::UNAUTHORIZED)
            }
            Err(e) => {
                let code = reason(&e);
                self.node.state().event(code, None);
                failure(code, StatusCode::UNPROCESSABLE_ENTITY)
            }
        }
    }

    // Recheck after reading the complete body. Logout takes an exclusive lock,
    // so no request can commit under an old credential after logout returns.
    async fn execute(
        &self,
        action: Action,
        browser: bool,
        token: &str,
        csrf: &str,
    ) -> Result<Value> {
        ensure!(self.node.reopen.get().is_none(), "restart_pending");
        match action {
            Action::SwitchNetwork {
                network,
                fingerprint,
                if_match,
            } if !browser => {
                self.change_network(Some(network), fingerprint, if_match)
                    .await
            }
            Action::Reset {
                fingerprint,
                if_match,
            } if !browser => self.change_network(None, fingerprint, if_match).await,
            Action::Status {} if !browser => {
                let mut status = self.node.status();
                let auth = self.web.read().await;
                if auth.code.as_ref().is_some_and(|c| c.live(90)) {
                    status["webCodeId"] = json!(&auth.display_id);
                }
                Ok(status)
            }
            Action::WebCode {} if !browser => {
                let mut auth = self.web.write().await;
                ensure!(self.node.state().web.is_some(), "web_disabled");
                Ok(auth.issue())
            }
            Action::WebEnable { .. } | Action::WebDisable {} if !browser => {
                let port = match action {
                    Action::WebEnable { port } => {
                        #[cfg(target_os = "android")]
                        if self.web_root().is_none() {
                            ensure!(port == 0 || port >= 1024, "invalid_request");
                            self.bundle
                                .ensure(&self.node.store.root)
                                .await
                                .context("web_root_unsafe")?;
                        }
                        ensure!(self.web_root().is_some(), "web_root_unsafe");
                        Some(port)
                    }
                    _ => None,
                };
                let (result, rx) = oneshot::channel();
                self.console
                    .try_send(ConsoleChange { port, result })
                    .map_err(|_| anyhow::anyhow!("control_busy"))?;
                rx.await.context("interrupted")?
            }
            Action::Stop {} if !browser => {
                let stop = self.node.shutdown.clone();
                tokio::spawn(async move {
                    // Give the local HTTP response a chance to drain.
                    tokio::time::sleep(Duration::from_millis(150)).await;
                    stop.cancel();
                });
                Ok(json!({}))
            }
            Action::WebLock {} if !browser => {
                *self.web.write().await = Browser::default();
                Ok(json!({}))
            }
            Action::Logout {} if browser => {
                let mut auth = self.web.write().await;
                ensure!(auth.authenticated(token, csrf), "auth_required");
                auth.session = None;
                Ok(json!({}))
            }
            Action::Relocate { .. } if browser => Err(anyhow::anyhow!("web_disabled")),
            Action::WebCode {}
            | Action::Reset { .. }
            | Action::SwitchNetwork { .. }
            | Action::WebLock {}
            | Action::Logout {}
            | Action::WebEnable { .. }
            | Action::WebDisable {}
            | Action::Stop {} => Err(anyhow::anyhow!("web_disabled")),
            action if browser => {
                let auth = self.web.read().await;
                ensure!(auth.authenticated(token, csrf), "auth_required");
                api::execute(&self.node, action).await
            }
            action => api::execute(&self.node, action).await,
        }
    }

    async fn change_network(
        &self,
        target: Option<store::NetworkKind>,
        fingerprint: String,
        if_match: String,
    ) -> Result<Value> {
        // Drain browser writes first, in the same lock order as Web actions.
        let mut auth = self.web.write().await;
        let _operation = self.node.operations.lock().await;
        let current = {
            let st = self.node.state();
            ensure!(
                self.node.reopen.get().is_none()
                    && !self.node.shutdown.is_cancelled()
                    && fingerprint == st.profile.id
                    && if_match == st.config_tag,
                "config_changed"
            );
            st.profile.clone()
        };
        let node = self.node.clone();
        tokio::task::spawn_blocking(move || -> Result<()> {
            match target {
                Some(network) => node.store.switch(&current, network)?,
                None => node.store.request_reset(&current.id)?,
            }
            node.reopen
                .set(())
                .map_err(|_| anyhow::anyhow!("config_changed"))
        })
        .await
        .context("interrupted")??;
        *auth = Browser::default();
        let stop = self.node.shutdown.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(150)).await;
            stop.cancel();
        });
        Ok(json!({"pending":true}))
    }

    fn serve(
        self: &Arc<Self>,
        io: impl http::Duplex + 'static,
        console: Option<&Console>,
        budget: &Arc<Semaphore>,
    ) {
        let Ok(permit) = budget.clone().try_acquire_owned() else {
            return;
        };
        let client = self.clone();
        let shutdown = console
            .map(|web| web.cancel.clone())
            .unwrap_or_else(|| self.node.shutdown.clone());
        let web = console.is_some();
        tokio::spawn(async move {
            let slot = Arc::new(permit);
            let service = service_fn(move |req| {
                let c = client.clone();
                let slot = slot.clone();
                async move { Ok::<_, Infallible>(c.dispatch(req, web, slot).await) }
            });
            let work = http1::Builder::new()
                .max_buf_size(32768)
                .timer(TokioTimer::new())
                .header_read_timeout(Duration::from_secs(5))
                .serve_connection(TokioIo::new(io), service);
            tokio::select! {
                _=shutdown.cancelled()=>{},
                _=timeout(Duration::from_secs(120),work)=>{},
            }
        });
    }
}

pub async fn run(node: Arc<Engine>) -> Result<()> {
    let root = &node.store.root;
    #[cfg(unix)]
    let (native, address) = {
        let path = root.join("control.sock");
        let listener = tokio::net::UnixListener::bind(path).context("invalid_data_directory")?;
        (listener, "localhost".to_owned())
    };
    #[cfg(windows)]
    let (mut native, pipe) = crate::windows::Listener::bind().context("ipc_unavailable")?;
    #[cfg(windows)]
    let address = "localhost".to_owned();
    let _cleanup = Guard(root.clone());
    let mut web = if let Some(address) = node.opts.web {
        ensure!(address.ip().is_loopback(), "loopback_only");
        Some(open_console(&node, address.port()).await?)
    } else {
        None
    };
    let (console, mut commands) = mpsc::channel(4);
    let controller = Arc::new(Controller {
        node: node.clone(),
        #[cfg(target_os = "android")]
        bundle: Default::default(),
        ipc: Ipc {
            address,
            #[cfg(windows)]
            pipe,
            token: id(32),
            pid: std::process::id(),
        },
        web: RwLock::new(Browser::default()),
        console,
    });
    if crate::adapter::serve(&node).is_err() {
        node.state().event("adapter_unavailable", None);
    }
    api::restore(&node).await;
    node.store.atomic(
        store::IPC,
        &Zeroizing::new(serde_json::to_vec(&controller.ipc)?),
    )?;
    #[cfg(all(windows, not(feature = "router")))]
    crate::cli::service_ready();
    let helper = tokio::spawn(crate::helper::run(node.clone()));
    let mapping = tokio::spawn(crate::gateway::run(node.clone(), 0));
    let tcp_mapping = tokio::spawn(crate::gateway::run(node.clone(), 1));
    let lan = tokio::spawn(crate::lan::run(node.clone()));
    let cache = tokio::spawn(crate::offline::run(node.clone()));
    let personal = tokio::spawn(crate::personal::run(node.clone()));
    let control = tokio::spawn(crate::control::supervise(node.clone()));
    let native_budget = Arc::new(Semaphore::new(24));
    let web_budget = Arc::new(Semaphore::new(32));
    loop {
        tokio::select! {
            _=node.shutdown.cancelled()=>break,
            pair=native.accept()=>match pair{
                Ok((io,_))=>{
                    #[cfg(unix)] {
                        // SAFETY: geteuid is a read-only query.
                        let expected = unsafe {libc::geteuid()};
                        if !io.peer_cred().is_ok_and(|cred|cred.uid()==expected){continue;}
                    }
                    controller.serve(io,None,&native_budget)
                }
                Err(_)=>tokio::time::sleep(Duration::from_millis(100)).await,
            },
            pair=async{web.as_ref().unwrap().listener.accept().await},if web.is_some()=>match pair{
                Ok((io,_))=>controller.serve(io,web.as_ref(),&web_budget),
                Err(_)=>tokio::time::sleep(Duration::from_millis(100)).await,
            },
            Some(command)=commands.recv()=>{
                let result=if let Some(port)=command.port {
                    open_console(&node,port).await.map(|active|{
                        web=Some(active);
                        json!({"address":node.state().web})
                    })
                } else {
                    let mut auth=controller.web.write().await;
                    if let Some(previous)=web.take(){previous.cancel.cancel();}
                    *auth=Browser::default();
                    let mut st=node.state();
                    if let Some(address)=st.web.take(){
                        st.management.retain(|a|*a!=address);
                        st.event("web_stopped",None);
                    }
                    Ok(json!({}))
                };
                let _=command.result.send(result);
            }
        }
    }
    let _ = control.await;
    let _ = personal.await;
    let _ = helper.await;
    let _ = mapping.await;
    let _ = tcp_mapping.await;
    let _ = lan.await;
    let _ = cache.await;
    Ok(())
}

pub async fn request(root: &Path, action: &Action) -> Result<Value> {
    store::private_path(root, true)?;
    let ipc: Ipc = store::read_json(&root.join(store::IPC)).context("agent_unavailable")?;
    ensure!(
        ipc.address == "localhost" && crate::model::is_hex(&ipc.token, 64),
        "agent_unavailable"
    );
    #[cfg(unix)]
    let io = tokio::net::UnixStream::connect(root.join("control.sock"))
        .await
        .context("agent_unavailable")?;
    #[cfg(unix)]
    {
        let cred = io.peer_cred().context("agent_unavailable")?;
        // SAFETY: geteuid takes no arguments and returns our effective UID.
        let uid = unsafe { libc::geteuid() };
        ensure!(
            cred.uid() == uid
                && cred.pid().and_then(|pid| u32::try_from(pid).ok()) == Some(ipc.pid),
            "agent_unavailable"
        );
    }
    #[cfg(windows)]
    let io = crate::windows::connect(&ipc.pipe, ipc.pid).await?;
    let req = Request::post(API)
        .header("Host", &ipc.address)
        .header("Authorization", format!("Bearer {}", ipc.token))
        .header("X-Awa-Request", "1")
        .header("Content-Type", "application/json")
        .body(Full::new(Bytes::from(serde_json::to_vec(action)?)))?;
    let response = http::call(io, req).await.context("agent_unavailable")?;
    let value: Value = serde_json::from_slice(&http::limited(response, 2 * 1024 * 1024).await?)?;
    if value.get("ok").is_some() {
        Ok(value)
    } else {
        bail!("invalid_response")
    }
}

pub fn safe_root(root: &Path, folder: &Path) -> Result<PathBuf> {
    let web = folder.canonicalize().context("web_root_unsafe")?;
    let data = root.canonicalize()?;
    ensure!(
        !web.starts_with(&data) && !data.starts_with(&web) && web.join("index.html").is_file(),
        "web_root_unsafe"
    );
    Ok(web)
}
