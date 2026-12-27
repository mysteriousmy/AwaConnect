use crate::model::*;
use anyhow::{Context, Result, ensure};
use rcgen::PublicKeyData;
#[cfg(not(target_os = "android"))]
use rcgen::{KeyPair, PKCS_ECDSA_P256_SHA256};
#[cfg(not(target_os = "android"))]
use rustls::pki_types::PrivatePkcs8KeyDer;
use serde::de::DeserializeOwned;
use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::Arc,
};
use zeroize::Zeroizing;

mod profiles;
pub use profiles::NetworkKind;

// The largest valid profile contains 64 routes with 64 allowed device
// fingerprints each. Validate the same bound before persisting and loading.
pub const MAX_PROFILE_BYTES: u64 = 1024 * 1024;
pub const PROFILE: &str = if cfg!(windows) {
    "profile.dpapi"
} else {
    "profile.json"
};
pub const IPC: &str = if cfg!(windows) {
    "ipc.dpapi"
} else {
    "ipc.json"
};
const IDENTITY: &str = if cfg!(windows) {
    "identity.dpapi"
} else {
    "identity.pk8"
};
const PORT_HINT: &str = if cfg!(windows) {
    "quic-ports.dpapi"
} else {
    "quic-ports.json"
};

pub struct Store {
    pub root: PathBuf,
    lock: Arc<File>,
    selection: Option<profiles::Selection>,
    #[cfg(target_os = "android")]
    signing: std::sync::OnceLock<crate::android_key::Key>,
}

pub fn default_path() -> Result<PathBuf> {
    // Only an explicit --data may be relative to the working directory.
    // Ignore empty/relative XDG_STATE_HOME and fail if there is no valid
    // fallback. Keep this resolution identical to DesktopClient.
    fn absolute(name: &str) -> Option<PathBuf> {
        std::env::var_os(name)
            .map(PathBuf::from)
            .filter(|p| p.is_absolute())
    }
    let path = if cfg!(target_os = "windows") {
        absolute("LOCALAPPDATA").map(|p| p.join("AwaConnect"))
    } else if cfg!(target_os = "macos") {
        absolute("HOME").map(|p| p.join("Library/Application Support/AwaConnect"))
    } else {
        absolute("XDG_STATE_HOME")
            .or_else(|| absolute("HOME").map(|p| p.join(".local/state")))
            .map(|p| p.join("awaconnect"))
    };
    path.context("data_directory_required")
}

pub fn private_path(path: &Path, directory: bool) -> Result<()> {
    let meta = path.symlink_metadata()?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
        ensure!(
            meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "unsafe_path"
        );
    }
    ensure!(
        if directory {
            meta.is_dir()
        } else {
            meta.is_file()
        },
        "unsafe_path"
    );
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        ensure!(directory || meta.nlink() == 1, "insecure_permissions");
        // SAFETY: geteuid takes no arguments and cannot retain references.
        ensure!(
            meta.uid() == unsafe { libc::geteuid() } && meta.mode() & 0o077 == 0,
            "insecure_permissions"
        );
    }
    Ok(())
}

pub fn read_file(path: &Path, max: u64) -> Result<Zeroizing<Vec<u8>>> {
    let mut bytes = Zeroizing::new(Vec::new());
    let file = File::open(path)?;
    #[cfg(windows)]
    ensure!(crate::windows::single_link(&file), "insecure_permissions");
    file.take(max + 1).read_to_end(&mut bytes)?;
    ensure!(bytes.len() as u64 <= max, "file_too_large");
    Ok(bytes)
}

fn private_data(path: &Path, max: u64) -> Result<Zeroizing<Vec<u8>>> {
    private_path(path, false)?;
    #[cfg(windows)]
    {
        let envelope = read_file(path, max + 16384)?;
        let bytes = crate::windows::protect(&envelope, false)?;
        ensure!(bytes.len() as u64 <= max, "file_too_large");
        Ok(bytes)
    }
    #[cfg(unix)]
    read_file(path, max)
}

pub fn read_json<T: DeserializeOwned>(path: &Path) -> Result<T> {
    Ok(serde_json::from_slice(&private_data(
        path,
        MAX_PROFILE_BYTES,
    )?)?)
}

impl Store {
    pub fn lock(root: PathBuf, create: bool) -> Result<Self> {
        if create {
            let mut dir = fs::DirBuilder::new();
            #[cfg(unix)]
            {
                use std::os::unix::fs::DirBuilderExt;
                dir.mode(0o700);
            }
            dir.recursive(true).create(&root)?;
        }
        private_path(&root, true)?;
        let mut options = File::options();
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600).custom_flags(libc::O_NOFOLLOW);
        }
        let path = root.join("agent.lock");
        if path.try_exists()? {
            private_path(&path, false)?;
        }
        let file = options
            .create(true)
            .truncate(false)
            .write(true)
            .open(&path)?;
        private_path(&path, false)?;
        #[cfg(windows)]
        ensure!(crate::windows::single_link(&file), "insecure_permissions");
        file.try_lock().context("agent_already_running")?;
        Self::open_locked(root, Arc::new(file))
    }

    pub fn init(&self, name: String) -> Result<Profile> {
        ensure!(name_ok(&name), "invalid_name");
        ensure!(
            fs::read_dir(&self.root)?.all(|f| f.is_ok_and(|f| f.file_name() == "agent.lock")),
            "directory_not_empty"
        );
        self.create_identity(name)
    }

    fn create_identity(&self, name: String) -> Result<Profile> {
        ensure!(name_ok(&name), "invalid_name");
        #[cfg(not(target_os = "android"))]
        let key = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256)?;
        #[cfg(target_os = "android")]
        let key = self.prepare_mobile(None)?;
        let profile = Profile {
            version: VERSION,
            name,
            id: digest(&key.subject_public_key_info()),
            center: None,
            personal: Default::default(),
            trusted: BTreeMap::new(),
            services: Vec::new(),
            accesses: Vec::new(),
        };
        #[cfg(not(target_os = "android"))]
        self.atomic(IDENTITY, &Zeroizing::new(key.serialize_der()))?;
        self.save(&profile)?;
        Ok(profile)
    }

    pub fn load(&self) -> Result<Profile> {
        let mut p: Profile = read_json(&self.path(PROFILE)).context("profile_unavailable")?;
        if let Some(book) = &mut p.personal.pair {
            // Old "untrust" removed the pin but left a stale pair behind.
            book.peers.retain(|id, _| p.trusted.contains_key(id));
        }
        p.validate()?;
        self.check_network(&p)?;
        #[cfg(target_os = "android")]
        self.prepare_mobile(Some(&p.id))?;
        ensure!(
            digest(&self.key()?.subject_public_key_info()) == p.id,
            "identity_changed"
        );
        Ok(p)
    }

    #[cfg(target_os = "android")]
    fn prepare_mobile(&self, expected: Option<&str>) -> Result<crate::android_key::Key> {
        if let Some(key) = self.signing.get() {
            return Ok(key.clone());
        }
        let path = self.path(IDENTITY);
        let legacy = if path.try_exists()? {
            Some(private_data(&path, 4096)?)
        } else {
            None
        };
        let key = crate::android_key::Key::open(
            expected,
            legacy.as_ref().map(|v| v.as_slice()),
            self.secondary(),
        )?;
        if legacy.is_some() {
            drop(legacy);
            fs::remove_file(path)?;
            File::open(&self.root)?.sync_all()?;
        }
        self.signing
            .set(key.clone())
            .map_err(|_| anyhow::anyhow!("identity_changed"))?;
        Ok(key)
    }

    #[cfg(target_os = "android")]
    pub fn key(&self) -> Result<crate::android_key::Key> {
        self.signing.get().cloned().context("keystore_unavailable")
    }

    #[cfg(not(target_os = "android"))]
    pub fn key(&self) -> Result<KeyPair> {
        let der = private_data(&self.path(IDENTITY), 4096)?;
        Ok(KeyPair::from_pkcs8_der_and_sign_algo(
            &PrivatePkcs8KeyDer::from(der.as_slice()),
            &PKCS_ECDSA_P256_SHA256,
        )?)
    }

    pub fn save(&self, profile: &Profile) -> Result<()> {
        profile.validate()?;
        self.check_network(profile)?;
        let bytes = serde_json::to_vec_pretty(profile)?;
        ensure!(bytes.len() as u64 <= MAX_PROFILE_BYTES, "file_too_large");
        self.atomic(PROFILE, &bytes).context("save_failed")
    }

    // A best-effort local hint shared by restarts, separate from the
    // versioned profile. Never back up a NAT binding or a peer address.
    pub fn previous_ports(&self) -> [u16; 2] {
        private_data(&self.path(PORT_HINT), 32)
            .ok()
            .and_then(|raw| serde_json::from_slice(&raw).ok())
            .unwrap_or_default()
    }

    pub fn remember_ports(&self, ports: [u16; 2]) -> Result<()> {
        let path = self.path(PORT_HINT);
        if path.symlink_metadata().is_ok() {
            private_path(&path, false)?;
        }
        self.atomic(PORT_HINT, &serde_json::to_vec(&ports)?)
    }

    pub fn atomic(&self, name: &str, bytes: &[u8]) -> Result<()> {
        #[cfg(windows)]
        let protected = crate::windows::protect(bytes, true)?;
        #[cfg(windows)]
        let bytes = &protected[..];
        let mut file = tempfile::NamedTempFile::new_in(&self.root)?;
        file.write_all(bytes)?;
        file.as_file().sync_all()?;
        file.persist(self.path(name)).map_err(|e| e.error)?;
        #[cfg(unix)]
        File::open(&self.root)?.sync_all()?;
        Ok(())
    }
}
