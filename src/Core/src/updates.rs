//! Public stable releases only. No installation, telemetry, credentials or
//! third-party mirrors. The control API cannot choose a URL or write a download.
use crate::{
    engine::Engine,
    http,
    model::{is_hex, now},
    store::Store,
};
use anyhow::{Context, Result, bail, ensure};
use bytes::Bytes;
use http_body_util::{BodyExt, Full};
use hyper::{Request, Response, StatusCode, body::Incoming};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{path::Path, sync::Arc, time::Duration};
use tokio::time::timeout;
use url::Url;

pub const FILE: &str = "preferences-v1";
const REPO: &str = "mysteriousmy/AwaConnect";
const MAX_BYTES: u64 = 2 * 1024 * 1024 * 1024;

#[derive(Serialize, Deserialize, Clone, Copy, Default, clap::ValueEnum, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum Hue {
    #[default]
    Mint,
    Ocean,
    Iris,
    Rose,
    Amber,
    Lime,
}

#[derive(Serialize, Deserialize, Clone)]
#[serde(default, rename_all = "camelCase", deny_unknown_fields)]
pub struct Preferences {
    pub theme: Hue,
    pub dark: bool,
    pub reduced: bool,
    pub auto_update: bool,
    pub last_attempt: u64,
    pub last_success: u64,
    pub latest: Option<String>,
    pub asset: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub release_notes: Option<String>,
}

impl Default for Preferences {
    fn default() -> Self {
        Self {
            theme: Hue::Mint,
            dark: true,
            reduced: false,
            auto_update: true,
            last_attempt: 0,
            last_success: 0,
            latest: None,
            asset: None,
            release_notes: None,
        }
    }
}
impl Preferences {
    pub fn load(store: &Store) -> Self {
        crate::store::read_json(&store.path(FILE)).unwrap_or_default()
    }
    fn due(&self, at: u64) -> bool {
        let wait = if self.last_success == self.last_attempt {
            86400
        } else {
            3600
        };
        self.auto_update
            && (self.last_attempt == 0 || self.last_attempt > at || at - self.last_attempt >= wait)
    }
    fn view(&self) -> Value {
        let newer = self
            .latest
            .as_deref()
            .is_some_and(|v| newer(v, env!("CARGO_PKG_VERSION")));
        json!({"latest":self.latest,"asset":self.asset,"releaseNotes":self.release_notes,"newer":newer,"lastSuccess":self.last_success})
    }
}

pub async fn save(node: &Arc<Engine>, edit: impl FnOnce(&mut Preferences) + Send) -> Result<Value> {
    let _op = node.operations.lock().await;
    ensure!(node.reopen.get().is_none(), "config_changed");
    let mut prefs = node.state().preferences.clone();
    edit(&mut prefs);
    let bytes = serde_json::to_vec(&prefs)?;
    let writer = node.clone();
    tokio::task::spawn_blocking(move || writer.store.atomic(FILE, &bytes))
        .await?
        .context("save_failed")?;
    let result = prefs.view();
    node.state().preferences = prefs;
    Ok(result)
}

fn version(raw: &str) -> Option<[u32; 3]> {
    let mut parts = raw.split('.');
    let mut nums = [0; 3];
    for n in &mut nums {
        let s = parts.next()?;
        if s.len() > 9
            || (s.len() > 1 && s.starts_with('0'))
            || !s.bytes().all(|b| b.is_ascii_digit())
        {
            return None;
        }
        *n = s.parse().ok()?;
    }
    parts.next().is_none().then_some(nums)
}
pub fn newer(available: &str, installed: &str) -> bool {
    let base = installed.split_once('-').map_or(installed, |x| x.0);
    match (version(available), version(base)) {
        (Some(a), Some(b)) => a > b || a == b && base != installed,
        _ => false,
    }
}

#[derive(Deserialize)]
pub(crate) struct Release {
    tag_name: String,
    body: Option<String>,
    draft: bool,
    prerelease: bool,
    assets: Vec<Asset>,
}
#[derive(Deserialize)]
struct Asset {
    name: String,
    size: u64,
    digest: Option<String>,
}

pub(crate) fn cli_target() -> String {
    let target = target();
    if target.starts_with("openwrt-") || target.ends_with(".apk") || target.contains("-cli.") {
        return target;
    }
    if let Some((base, ext)) = target.split_once('.') {
        format!("{base}-cli.{ext}")
    } else {
        target
    }
}

fn target() -> String {
    if let Some(target) = option_env!("AWA_RELEASE_TARGET") {
        return target.to_owned();
    }
    let arch = match std::env::consts::ARCH {
        "aarch64" => "arm64",
        "x86_64" => "x64",
        other => other,
    };
    match std::env::consts::OS {
        "android" => format!("android-{arch}.apk"),
        "linux" => format!("linux-{arch}.tar.gz"),
        "windows" => format!("win-{arch}.zip"),
        "macos" => format!("osx-{arch}.zip"),
        _ => String::new(),
    }
}
// The dashboard displays text only. Never fetch links or render release
// HTML. Keep the IPC snapshot small even for long, bilingual package lists.
fn highlights(body: &str) -> Option<String> {
    fn chinese(s: &str) -> bool {
        s.chars().any(|ch| ('\u{3400}'..='\u{9fff}').contains(&ch))
    }
    let mut fenced = false;
    let mut lines = Vec::new();
    for raw in body.lines().take(160) {
        let text = raw.trim();
        if text.starts_with("```") || text.starts_with("~~~") {
            fenced = !fenced;
            continue;
        }
        if fenced || text.is_empty() || text.starts_with(['|', '<', '!', '[']) {
            continue;
        }
        if text.starts_with('#')
            && (text.contains("下载")
                || text.contains("Downloads")
                || text.contains("校验")
                || text.contains("Checksums"))
        {
            break;
        }
        let mut s = text
            .trim_start_matches(['#', ' ', '-', '+', '*', '>'])
            .to_owned();
        if let Some((_, zh)) = s.split_once(" · ")
            && text.starts_with('#')
            && chinese(zh)
        {
            s = zh.to_owned();
        }
        if s.len() > 2048 {
            continue;
        }
        while let Some(i) = s.find("](") {
            let Some(end) = s[i + 2..].find(')') else {
                break;
            };
            s.replace_range(i..=i + 2 + end, "");
        }
        s.retain(|ch|!ch.is_control() && !matches!(ch,'['|']'|'`'|'*'|'<'|'>'|'\u{061C}'|'\u{200B}'..='\u{200F}'|'\u{202A}'..='\u{202E}'|'\u{2066}'..='\u{2069}'));
        if !s.trim().is_empty() {
            lines.push(s.trim().to_owned())
        }
    }
    let has_zh = lines.iter().filter(|s| chinese(s)).count() >= 2;
    let mut out = String::new();
    for s in lines.into_iter().filter(|s| !has_zh || chinese(s)).take(6) {
        if !out.is_empty() {
            out.push('\n');
        }
        out.extend(s.chars().take(180));
        if s.chars().count() > 180 {
            out.push('…');
        }
    }
    (!out.is_empty()).then_some(out)
}

impl Release {
    pub(crate) fn describe(&self, kind: &str) -> Value {
        let installed = env!("CARGO_PKG_VERSION");
        let version = &self.tag_name[1..];
        let asset = self.select(kind);
        json!({"current":installed,"latest":version,"newer":newer(version,installed),
            "releaseNotes":self.body.as_deref().and_then(highlights),"target":kind,
            "asset":asset.map(|a|&a.name),"size":asset.map(|a|a.size)})
    }
    fn parse(data: &[u8]) -> Result<Self> {
        let mut r: Self = serde_json::from_slice(data).context("invalid_release")?;
        ensure!(
            !r.draft && !r.prerelease && r.tag_name.strip_prefix('v').and_then(version).is_some(),
            "invalid_release"
        );
        let version = &r.tag_name[1..];
        let prefix = format!("AwaConnect-{version}-");
        let arch = ["x86_64", "aarch64"]
            .map(|abi| format!("awaconnect-bin-{version}-1-{abi}.pkg.tar.zst"));
        r.assets.retain(|a| {
            (a.name.starts_with(&prefix) || arch.contains(&a.name))
                && a.name.len() <= 155
                && (1..=MAX_BYTES).contains(&a.size)
                && a.name
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'-'))
                && !a.name.contains("..")
                && !a.name.ends_with(".minisig")
        });
        ensure!(!r.assets.is_empty(), "invalid_release");
        Ok(r)
    }
    fn select(&self, kind: &str) -> Option<&Asset> {
        let version = &self.tag_name[1..];
        let prefix = format!("AwaConnect-{version}-");
        let exact = format!("{prefix}{kind}");
        if let Some(item) = self.assets.iter().find(|a| a.name == exact) {
            return Some(item);
        }
        // pacman requires a different filename. Keep existing CLI scripts
        // working when a release switches to the platform-first suffixes.
        let filename = match kind {
            "linux-x64.pkg.tar.zst" => format!("awaconnect-bin-{version}-1-x86_64.pkg.tar.zst"),
            "linux-arm64.pkg.tar.zst" => format!("awaconnect-bin-{version}-1-aarch64.pkg.tar.zst"),
            "web-browser-wasm.zip" => format!("{prefix}web.zip"),
            old => {
                let (role, asset) = old.split_once('-')?;
                let (platform, extension) = asset.split_once('.')?;
                match role {
                    "desktop" => format!("{prefix}{asset}"),
                    "cli" | "server" => format!("{prefix}{platform}-{role}.{extension}"),
                    _ => return None,
                }
            }
        };
        self.assets.iter().find(|a| a.name == filename)
    }
}

fn allowed(url: &Url, api: bool) -> bool {
    url.scheme() == "https"
        && url.username().is_empty()
        && url.password().is_none()
        && url.port().is_none()
        && url.fragment().is_none()
        && if api {
            url.host_str() == Some("api.github.com")
        } else {
            matches!(
                url.host_str(),
                Some(
                    "github.com"
                        | "release-assets.githubusercontent.com"
                        | "objects.githubusercontent.com"
                )
            )
        }
}
async fn get(url: &Url, api: bool) -> Result<Response<Incoming>> {
    ensure!(allowed(url, api), "invalid_release");
    let mut cfg = rustls::ClientConfig::builder_with_provider(Arc::new(
        rustls::crypto::aws_lc_rs::default_provider(),
    ))
    .with_safe_default_protocol_versions()?
    .with_root_certificates(rustls::RootCertStore {
        roots: webpki_roots::TLS_SERVER_ROOTS.to_vec(),
    })
    .with_no_client_auth();
    cfg.alpn_protocols = vec![b"http/1.1".to_vec()];
    let (wire, _) = http::connect(url, Arc::new(cfg))
        .await
        .context("update_offline")?;
    let request = Request::get(&url[url::Position::BeforePath..])
        .header("Host", http::authority(url))
        .header("User-Agent", "AwaConnect")
        .header(
            "Accept",
            if api {
                "application/vnd.github+json"
            } else {
                "application/octet-stream"
            },
        )
        .body(Full::new(Bytes::new()))?;
    let res = http::call(wire, request).await.context("update_offline")?;
    if matches!(
        res.status(),
        StatusCode::TOO_MANY_REQUESTS | StatusCode::FORBIDDEN
    ) {
        bail!("rate_limited");
    }
    Ok(res)
}
pub(crate) async fn latest() -> Result<Release> {
    timeout(Duration::from_secs(10), async {
        let url = Url::parse(&format!(
            "https://api.github.com/repos/{REPO}/releases/latest"
        ))?;
        let res = get(&url, true).await?;
        ensure!(res.status() == StatusCode::OK, "update_offline");
        Release::parse(&http::limited(res, 512 * 1024).await?)
    })
    .await
    .context("update_timeout")?
}

pub async fn check(node: &Arc<Engine>, automatic: bool) -> Result<Value> {
    let _reader = node.update_lock.try_lock().context("control_busy")?;
    let time = now();
    let previous = node.state().preferences.clone();
    if automatic && !previous.due(time) {
        return Ok(previous.view());
    }
    if !automatic
        && previous.last_attempt > 0
        && (previous.last_attempt..previous.last_attempt.saturating_add(10)).contains(&time)
    {
        ensure!(
            previous.last_attempt == previous.last_success,
            "update_offline"
        );
        return Ok(previous.view());
    }
    let result = latest().await;
    // Merge only release fields. The user may have selected another theme
    // while waiting on DNS. Never hold the operation lock across network I/O.
    let view = save(node, |prefs| {
        prefs.last_attempt = time;
        if let Ok(release) = &result {
            prefs.last_success = time;
            prefs.latest = Some(release.tag_name[1..].to_owned());
            prefs.release_notes = release.body.as_deref().and_then(highlights);
            prefs.asset = release.select(&target()).map(|a| a.name.clone());
        }
    })
    .await?;
    result?;
    Ok(view)
}

// CLI only. Validate GitHub's HTTPS metadata, the exact byte count and the
// SHA-256 digest before publishing the local file. Do not execute a package.
pub async fn download(out: &Path, package: Option<String>) -> Result<Value> {
    ensure!(!out.try_exists()?, "file_exists");
    download_selected(&latest().await?, out, &package.unwrap_or_else(target)).await
}

// Keep the selected release pinned between displaying the prompt and saving the bytes.
pub(crate) async fn download_selected(release: &Release, out: &Path, kind: &str) -> Result<Value> {
    use aws_lc_rs::digest::{Context as Hash, SHA256};
    use tokio::io::AsyncWriteExt;
    ensure!(!out.try_exists()?, "file_exists");
    let asset = release.select(kind).context("asset_unavailable")?;
    let digest = asset
        .digest
        .as_deref()
        .and_then(|d| d.strip_prefix("sha256:"))
        .filter(|s| is_hex(s, 64))
        .context("invalid_release")?;
    let url = Url::parse(&format!(
        "https://github.com/{REPO}/releases/download/{}/{}",
        release.tag_name, asset.name
    ))?;
    let mut res = get(&url, false).await?;
    if res.status().is_redirection() {
        let location = res
            .headers()
            .get("location")
            .context("invalid_release")?
            .to_str()
            .context("invalid_release")?;
        res = get(&Url::parse(location).context("invalid_release")?, false).await?;
    }
    ensure!(res.status() == StatusCode::OK, "update_offline");
    let dir = out
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let temp = tempfile::NamedTempFile::new_in(dir).context("save_failed")?;
    let mut writer =
        tokio::io::BufWriter::with_capacity(128 * 1024, tokio::fs::File::from_std(temp.reopen()?));
    let mut total = 0u64;
    let mut hash = Hash::new(&SHA256);
    while let Some(chunk) = res.body_mut().frame().await {
        let frame = chunk.context("update_offline")?;
        if let Some(data) = frame.data_ref() {
            total += data.len() as u64;
            ensure!(total <= asset.size, "invalid_release");
            hash.update(data);
            writer.write_all(data).await.context("save_failed")?;
        }
    }
    ensure!(
        total == asset.size && hex::encode(hash.finish().as_ref()) == digest,
        "invalid_release"
    );
    writer.flush().await.context("save_failed")?;
    writer.get_ref().sync_all().await.context("save_failed")?;
    drop(writer);
    temp.persist_noclobber(out).context("save_failed")?;
    Ok(json!({"version":&release.tag_name[1..],"asset":asset.name,"size":total,"sha256":digest}))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn release_text_excludes_command_blocks_and_download_links() {
        let text = "## Notes · 新版变化\n- First change\n- **支持**两台手机\n- [操作说明](https://example.invalid)\n```sh\n保持隐藏\n```\n### Downloads · 下载\n下载表";
        assert_eq!(
            highlights(text).as_deref(),
            Some("新版变化\n支持两台手机\n操作说明")
        );
        assert_eq!(highlights("\n```\nignored\n```"), None);
        assert_eq!(
            highlights("- Small update\n- New option").as_deref(),
            Some("Small update\nNew option")
        );
        assert!(highlights(&"可见".repeat(400)).is_none());
        assert_eq!(highlights("a\u{202e}b\u{2069}").as_deref(), Some("ab"));
    }
    #[test]
    fn check_interval_is_persistent_and_bounded() {
        let mut p = Preferences {
            last_attempt: 200,
            last_success: 200,
            ..Default::default()
        };
        assert!(!p.due(201) && p.due(86600) && p.due(199));
        p.last_success = 150;
        assert!(!p.due(3799) && p.due(3800));
        p.auto_update = false;
        assert!(!p.due(999999));
    }
    #[test]
    fn arch_package_and_cli_names_are_tied_to_the_exact_release() {
        let doc = json!({"tag_name":"v0.1.1","draft":false,"prerelease":false,
            "assets":[
                {"name":"awaconnect-bin-0.1.1-1-x86_64.pkg.tar.zst","size":10},
                {"name":"awaconnect-bin-0.1.1-1-aarch64.pkg.tar.zst","size":11},
                {"name":"awaconnect-bin-0.1.0-1-x86_64.pkg.tar.zst","size":12},
                {"name":"awaconnect-bin-0.1.1-1-aarch64.pkg.tar.zst.minisig","size":13},
                {"name":"AwaConnect-0.1.1-linux-x64-cli.tar.gz","size":14},
                {"name":"AwaConnect-0.1.1-win-arm64.zip","size":15},
                {"name":"AwaConnect-0.1.1-linux-arm64-server.tar.gz","size":16}]});
        let stable = Release::parse(&serde_json::to_vec(&doc).unwrap()).unwrap();
        assert_eq!(stable.assets.len(), 5);
        for (kind, expected) in [
            ("linux-x64.pkg.tar.zst", 10),
            ("linux-arm64.pkg.tar.zst", 11),
            ("linux-x64-cli.tar.gz", 14),
            ("cli-linux-x64.tar.gz", 14),
            ("desktop-win-arm64.zip", 15),
            ("server-linux-arm64.tar.gz", 16),
        ] {
            assert_eq!(stable.select(kind).unwrap().size, expected);
        }
        assert!(stable.select("linux-x86.pkg.tar.zst").is_none());
        assert!(stable.select("linux-arm64.pkg.tar.zst.minisig").is_none());
    }

    #[test]
    fn accept_stable_versions_and_own_assets_only() {
        let mut doc = json!({"tag_name":"v0.1.0","draft":false,"prerelease":false,
            "assets":[{"name":"AwaConnect-0.1.0-linux-x64.tar.gz","size":1},{"name":"AwaConnect-0.1.0-../x","size":3}]});
        assert_eq!(
            Release::parse(&serde_json::to_vec(&doc).unwrap())
                .unwrap()
                .assets
                .len(),
            1
        );
        let stable = Release::parse(&serde_json::to_vec(&doc).unwrap()).unwrap();
        assert!(stable.select("linux-x64.tar.gz").is_some());
        assert!(stable.select("linux-x64-lean.tar.gz").is_none());
        assert!(newer("0.1.0", "0.1.0-alpha.3") && !newer("0.1.0", "0.1.0"));
        for bad in ["v1", "v01.2.3", "1.2.3", "v1.2.3-rc.1", "v1.2.3/../x"] {
            doc["tag_name"] = json!(bad);
            assert!(Release::parse(&serde_json::to_vec(&doc).unwrap()).is_err());
        }
        assert!(!allowed(
            &Url::parse("https://github.com.bad.invalid/").unwrap(),
            false
        ));
        assert!(!allowed(
            &Url::parse("https://github.com@attacker.invalid/").unwrap(),
            false
        ));
        assert!(!allowed(&Url::parse("http://github.com/").unwrap(), false));
    }
}
