//! Resolve the optional APK console only for an authenticated local enable.
//! The callback supplies a digest, never an arbitrary directory or URL.
use anyhow::{Context, Result, ensure};
use std::{
    path::{Path, PathBuf},
    sync::OnceLock,
};
use tokio::sync::OnceCell;

pub type Callback = unsafe extern "C" fn(*mut u8, usize) -> i32;
static PREPARE: OnceLock<Callback> = OnceLock::new();

/// # Safety
/// This process-lifetime callback must be thread safe, never unwind or
/// retain its output, and write only within the supplied buffer.
#[cfg_attr(target_os = "android", unsafe(no_mangle))]
pub unsafe extern "C" fn awa_android_web_v1(callback: Option<Callback>) -> i32 {
    let Some(callback) = callback else { return 1 };
    let active = PREPARE.get_or_init(|| callback);
    i32::from(!std::ptr::fn_addr_eq(*active, callback))
}

pub fn available() -> bool {
    PREPARE.get().is_some()
}

#[derive(Default)]
pub struct Bundle(OnceCell<PathBuf>);

impl Bundle {
    pub fn root(&self) -> Option<&Path> {
        self.0.get().map(PathBuf::as_path)
    }

    pub async fn ensure(&self, data: &Path) -> Result<()> {
        self.0
            .get_or_try_init(|| async {
                let prepare = *PREPARE.get().context("web_root_unsafe")?;
                let data = data.to_owned();
                tokio::task::spawn_blocking(move || {
                    let mut digest = [0u8; 32];
                    // SAFETY: the callback is registered for the process lifetime.
                    // Only the stack buffer is borrowed for the duration of the call.
                    let result = unsafe { prepare(digest.as_mut_ptr(), digest.len()) };
                    ensure!(result == 0, "web_root_unsafe");
                    let root = data.canonicalize()?;
                    let web = root
                        .parent()
                        .context("web_root_unsafe")?
                        .join("web")
                        .join(hex::encode_upper(digest));
                    ensure!(
                        crate::local::safe_root(&root, &web)? == web,
                        "web_root_unsafe"
                    );
                    Ok::<_, anyhow::Error>(web)
                })
                .await?
            })
            .await?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        fs,
        sync::atomic::{AtomicU32, Ordering},
    };

    static CALLS: AtomicU32 = AtomicU32::new(0);
    unsafe extern "C" fn extract(out: *mut u8, len: usize) -> i32 {
        if len != 32 || out.is_null() || CALLS.fetch_add(1, Ordering::Relaxed) == 0 {
            return 1;
        }
        unsafe { out.write_bytes(0xac, len) };
        0
    }

    #[tokio::test]
    async fn extraction_is_lazy_shared_and_retryable() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().canonicalize().unwrap();
        let state = root.join("state");
        let web = root.join("web").join("AC".repeat(32));
        fs::create_dir(&state).unwrap();
        let bundle = Bundle::default();
        assert!(!available());
        assert!(bundle.ensure(&state).await.is_err());
        for _ in 0..2 {
            assert_eq!(unsafe { awa_android_web_v1(Some(extract)) }, 0);
        }
        assert!(available());
        assert_eq!(CALLS.load(Ordering::Relaxed), 0);
        assert!(bundle.ensure(&state).await.is_err());
        assert!(bundle.ensure(&state).await.is_err()); // no index
        assert!(bundle.root().is_none());
        fs::create_dir_all(&web).unwrap();
        fs::write(web.join("index.html"), b"ready").unwrap();
        let (a, b) = tokio::join!(bundle.ensure(&state), bundle.ensure(&state));
        a.unwrap();
        b.unwrap();
        assert_eq!(bundle.root(), Some(web.as_path()));
        assert_eq!(CALLS.load(Ordering::Relaxed), 3);
    }
}
