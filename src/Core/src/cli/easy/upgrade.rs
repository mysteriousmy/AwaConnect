use super::*;
use crate::updates;

// Use the dashboard's opt-out and persisted once-per-day budget. Short
// commands, scripts and pair-only sessions never initiate an automatic check.
pub(super) fn automatic(root: &Path, st: &Value) {
    if !interactive() || st["preferences"]["autoUpdate"] != true {
        return;
    }
    let root = root.to_owned();
    tokio::spawn(async move {
        let _ = call(&root, &Action::Updates { automatic: true }).await;
    });
}

pub(super) fn notice(st: &Value) -> Option<String> {
    let p = &st["preferences"];
    let version = p["latest"].as_str()?;
    (p["autoUpdate"] == true && updates::newer(version, env!("CARGO_PKG_VERSION")))
        .then(|| format!("Update / 新版 v{}  ·  awaconnect update", safe(version)))
}

pub(super) async fn run(
    _root: &Path,
    check: bool,
    out: Option<PathBuf>,
    target: Option<String>,
    json: bool,
) -> Result<Option<Value>> {
    let kind = target.unwrap_or_else(updates::cli_target);
    if let Some(path) = &out {
        ensure!(!path.try_exists()?, "file_exists");
    }
    let release = updates::latest().await?;
    let mut info = release.describe(&kind);
    let newer = info["newer"] == true;
    let asset = info["asset"].as_str();
    if !json {
        println!(
            "AwaConnect  v{}   ·   GitHub  v{}    {}",
            field(&info, "current")?,
            field(&info, "latest")?,
            if newer {
                "New release / 发现新版"
            } else {
                "Up to date / 暂无更新"
            }
        );
        if let Some(notes) = info["releaseNotes"].as_str() {
            for line in notes.lines().take(16) {
                println!("  {}", safe(line));
            }
        }
        if let Some(asset) = asset {
            println!(
                "{}  ·  {:.1} MiB",
                safe(asset),
                info["size"].as_u64().unwrap_or(0) as f64 / 1048576.
            );
        } else {
            println!("No matching asset / 当前平台无匹配附件，请指定 --target");
        }
    }
    let path = if out.is_some() {
        out
    } else if !check
        && !json
        && newer
        && interactive()
        && let Some(asset) = asset
    {
        match confirm("Download to the current directory? / 下载到当前目录并校验 SHA-256？")
        {
            Ok(()) => Some(PathBuf::from(asset)),
            Err(e) if crate::engine::reason(&e) == "cancelled" => None,
            Err(e) => return Err(e),
        }
    } else {
        None
    };
    if let Some(path) = path {
        ensure!(
            newer || info["latest"] == info["current"],
            "invalid_release"
        );
        let result = timeout(
            Duration::from_secs(900),
            updates::download_selected(&release, &path, &kind),
        )
        .await
        .context("update_timeout")??;
        if !json {
            println!("Saved / 已保存   {}", safe(&path.to_string_lossy()));
            println!("SHA-256  {}", field(&result, "sha256")?);
            println!("Not installed / 未安装。请另行核对发行签名后再替换。");
        }
        info["download"] = result;
    }
    present(info, json, |_| Ok(()))
}
