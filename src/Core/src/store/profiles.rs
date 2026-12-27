//! Two isolated identities share one agent lock and one native IPC address.
//! The original files are never renamed when a second network is enabled.
use super::*;
use serde::{Deserialize, Serialize};

const SELECTION: &str = "networks-v1";
const RESET: &str = "reset-v1.pending";
const DATA: [&str; 4] = [PROFILE, IDENTITY, PORT_HINT, crate::offline::FILE];

#[derive(Clone, Copy, PartialEq, Eq, Debug, Serialize, Deserialize, clap::ValueEnum)]
#[serde(rename_all = "lowercase")]
pub enum NetworkKind {
    Center,
    Independent,
}

#[derive(Clone, Copy, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Selection {
    primary: NetworkKind,
    active: NetworkKind,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct ResetIntent {
    erase_local_device: String,
    primary: Option<String>,
    alternate: Option<String>,
}

fn exists(path: &Path) -> Result<bool> {
    match path.symlink_metadata() {
        Ok(_) => {
            private_path(path, false)?;
            #[cfg(windows)]
            ensure!(
                crate::windows::single_link(&File::open(path)?),
                "insecure_permissions"
            );
            Ok(true)
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e.into()),
    }
}

fn device_name() -> String {
    if cfg!(target_os = "android") {
        "Android"
    } else if cfg!(windows) {
        "Windows"
    } else if cfg!(target_os = "macos") {
        "Mac"
    } else {
        "Linux"
    }
    .to_owned()
}

impl Store {
    // Read-only export follows the active slot, even while the agent owns
    // the writer lock. Never export routes from a dormant center identity.
    pub fn active_profile_path(root: &Path) -> Result<PathBuf> {
        ensure!(!exists(&root.join(RESET))?, "restart_pending");
        let path = root.join(SELECTION);
        if exists(&path)? {
            let selected: Selection = read_json(&path)?;
            if selected.primary != selected.active {
                return Ok(root.join(format!("alternate-{PROFILE}")));
            }
        }
        Ok(root.join(PROFILE))
    }

    pub(super) fn open_locked(root: PathBuf, lock: Arc<File>) -> Result<Self> {
        let path = root.join(SELECTION);
        let selection = if exists(&path)? {
            Some(read_json(&path)?)
        } else {
            None
        };
        Ok(Self {
            root,
            lock,
            selection,
            #[cfg(target_os = "android")]
            signing: std::sync::OnceLock::new(),
        })
    }

    pub fn reopen(&self) -> Result<Self> {
        Self::open_locked(self.root.clone(), self.lock.clone())
    }

    pub fn separated(&self) -> bool {
        self.selection.is_some()
    }

    pub fn network(&self, profile: &Profile) -> NetworkKind {
        self.selection.map(|s| s.active).unwrap_or_else(|| {
            if profile.personal.pair.is_some() || profile.personal.offer.is_some() {
                NetworkKind::Independent
            } else {
                NetworkKind::Center
            }
        })
    }

    pub(super) fn check_network(&self, profile: &Profile) -> Result<()> {
        if let Some(selection) = self.selection {
            ensure!(
                match selection.active {
                    NetworkKind::Center =>
                        profile.personal.pair.is_none() && profile.personal.offer.is_none(),
                    NetworkKind::Independent =>
                        profile.center.is_none() && profile.personal.account.is_none(),
                },
                "wrong_network"
            );
        }
        Ok(())
    }

    pub(super) fn secondary(&self) -> bool {
        self.selection.is_some_and(|s| s.primary != s.active)
    }

    pub fn path(&self, name: &str) -> PathBuf {
        if self.secondary() && DATA.contains(&name) {
            self.root.join(format!("alternate-{name}"))
        } else {
            self.root.join(name)
        }
    }

    // Prepare and verify the target before committing the selection. In
    // particular, a missing identity is never regenerated for an existing slot.
    pub fn switch(&self, current: &Profile, target: NetworkKind) -> Result<()> {
        let active = self.network(current);
        ensure!(active != target, "config_changed");
        let selection = Selection {
            primary: self.selection.map_or(active, |s| s.primary),
            active: target,
        };
        let mut other = self.reopen()?;
        other.selection = Some(selection);
        let profile = if exists(&other.path(PROFILE))? {
            other.load()?
        } else {
            ensure!(!self.separated(), "profile_unavailable");
            for file in DATA {
                ensure!(!exists(&other.path(file))?, "profile_unavailable");
            }
            other.create_identity(device_name())?
        };
        ensure!(profile.id != current.id, "identity_changed");
        if let Some(center) = &profile.center {
            crate::identity::Identity::build(&other, &profile.id, center)?;
        } else if let Some(pair) = &profile.personal.pair {
            crate::identity::Identity::standalone(&other, &profile.id, pair)?;
        }
        self.atomic(SELECTION, &serde_json::to_vec(&selection)?)
            .context("save_failed")
    }

    fn reset_files(&self) -> Result<Vec<PathBuf>> {
        private_path(&self.root, true)?;
        let mut files = Vec::new();
        for name in DATA {
            for path in [
                self.root.join(name),
                self.root.join(format!("alternate-{name}")),
            ] {
                if exists(&path)? {
                    files.push(path);
                }
            }
        }
        let preferences = self.root.join(crate::updates::FILE);
        if exists(&preferences)? {
            files.push(preferences);
        }
        let selector = self.root.join(SELECTION);
        if exists(&selector)? {
            files.push(selector);
        }
        Ok(files)
    }

    pub fn request_reset(&self, device: &str) -> Result<()> {
        self.reset_files()?;
        ensure!(!exists(&self.root.join(RESET))?, "config_changed");
        let intent = self.reset_intent(device)?;
        let active = if self.secondary() {
            &intent.alternate
        } else {
            &intent.primary
        };
        ensure!(active.as_deref() == Some(device), "config_changed");
        self.atomic(RESET, &serde_json::to_vec(&intent)?)
            .context("save_failed")
    }

    fn reset_intent(&self, device: &str) -> Result<ResetIntent> {
        fn identity(path: PathBuf) -> Result<Option<String>> {
            if !exists(&path)? {
                return Ok(None);
            }
            let p: Profile = read_json(&path)?;
            ensure!(is_hex(&p.id, 64), "invalid_profile");
            Ok(Some(p.id))
        }
        Ok(ResetIntent {
            erase_local_device: device.to_owned(),
            primary: identity(self.root.join(PROFILE))?,
            alternate: identity(self.root.join(format!("alternate-{PROFILE}")))?,
        })
    }

    // A crash during erasure must not bring old permissions back. Only a
    // local service startup holding agent.lock can consume this intent.
    pub fn finish_reset(&mut self) -> Result<Option<Profile>> {
        let marker = self.root.join(RESET);
        if !exists(&marker)? {
            return Ok(None);
        }
        let intent: ResetIntent = read_json(&marker)?;
        let id = &intent.erase_local_device;
        ensure!(
            is_hex(id, 64)
                && (intent.primary.as_ref() == Some(id) || intent.alternate.as_ref() == Some(id)),
            "invalid_profile"
        );
        let current = self.reset_intent(id)?;
        // Missing files can be from an interrupted reset. A different
        // identity means a restore or a completed reset, never erase it.
        ensure!(
            current.alternate.is_none() || current.alternate == intent.alternate,
            "config_changed"
        );
        if current.primary.is_some() && current.primary != intent.primary {
            ensure!(
                !self.separated() && current.alternate.is_none(),
                "config_changed"
            );
            let previous = self.load()?;
            ensure!(
                previous.center.is_none()
                    && previous.personal.pair.is_none()
                    && previous.trusted.is_empty()
                    && previous.services.is_empty()
                    && previous.accesses.is_empty(),
                "config_changed"
            );
            fs::remove_file(marker)?;
            return Ok(Some(previous));
        }
        let files = self.reset_files()?;
        #[cfg(target_os = "android")]
        {
            crate::android_key::clear()?;
            self.signing.take();
        }
        for path in files {
            fs::remove_file(path).context("save_failed")?;
        }
        self.selection = None;
        let fresh = self.create_identity(device_name())?;
        ensure!(fresh.id != intent.erase_local_device, "identity_changed");
        fs::remove_file(marker).context("save_failed")?;
        #[cfg(unix)]
        File::open(&self.root)?.sync_all()?;
        Ok(Some(fresh))
    }
}
