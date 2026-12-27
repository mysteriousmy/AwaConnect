//! The Android service owns a single process-lifetime Keystore callback.
//! No Java objects or per-service GC handles cross the ABI. A regular run
//! transfers only a public key and messages to sign. Import is one-way.
use anyhow::{Context, Result, ensure};
use aws_lc_rs::signature::{ECDSA_P256_SHA256_ASN1, UnparsedPublicKey};
use rcgen::{KeyPair, PKCS_ECDSA_P256_SHA256, PublicKeyData};
use rustls::{
    SignatureAlgorithm, SignatureScheme,
    pki_types::{PrivatePkcs8KeyDer, SubjectPublicKeyInfoDer},
    sign::{Signer, SigningKey},
};
use std::sync::OnceLock;

const LOAD: u32 = 1;
const CREATE: u32 = 2;
const IMPORT: u32 = 3;
const SIGN: u32 = 4;
const DELETE: u32 = 5;
const ALTERNATE: u32 = 0x100;
const SPKI: usize = 91;
const POINT: usize = 65;
const MAX_SIGNATURE: usize = 72;
const SCHEME: SignatureScheme = SignatureScheme::ECDSA_NISTP256_SHA256;

pub type Callback = unsafe extern "C" fn(
    command: u32,
    input: *const u8,
    input_len: usize,
    certificate: *const u8,
    certificate_len: usize,
    output: *mut u8,
    output_len: usize,
) -> usize;
static KEYSTORE: OnceLock<Callback> = OnceLock::new();

/// Register once in the :agent process. Re-creating the Android Service
/// reuses the same static NativeAOT entry point.
///
/// # Safety
/// The callback must remain valid for the process lifetime, be thread safe,
/// never unwind or keep the borrowed buffers, and respect all buffer sizes.
#[cfg_attr(target_os = "android", unsafe(no_mangle))]
pub unsafe extern "C" fn awa_android_keys_v1(callback: Option<Callback>) -> i32 {
    let Some(callback) = callback else { return 1 };
    let current = KEYSTORE.get_or_init(|| callback);
    i32::from(!std::ptr::fn_addr_eq(*current, callback))
}

#[derive(Clone)]
pub struct Key {
    spki: [u8; SPKI],
    callback: Callback,
    slot: u32,
}
impl std::fmt::Debug for Key {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("AndroidKeyStore(P-256)")
    }
}

impl Key {
    pub fn open(expected: Option<&str>, legacy: Option<&[u8]>, secondary: bool) -> Result<Self> {
        let callback = *KEYSTORE.get().context("keystore_unavailable")?;
        Self::obtain(callback, expected, legacy, secondary)
    }

    fn obtain(
        callback: Callback,
        expected: Option<&str>,
        legacy: Option<&[u8]>,
        secondary: bool,
    ) -> Result<Self> {
        let slot = if secondary { ALTERNATE } else { 0 };
        let mut spki = [0; SPKI];
        let (op, cert) = match (expected, legacy) {
            (Some(id), Some(pkcs8)) => {
                // Do not import a key that never belonged to this profile.
                let pair = KeyPair::from_pkcs8_der_and_sign_algo(
                    &PrivatePkcs8KeyDer::from(pkcs8),
                    &PKCS_ECDSA_P256_SHA256,
                )
                .context("identity_changed")?;
                ensure!(
                    crate::model::digest(&pair.subject_public_key_info()) == id,
                    "identity_changed"
                );
                // KeyStore.PrivateKeyEntry requires a matching certificate,
                // even if the old device has never been enrolled. This local
                // certificate is never trusted or sent as a peer certificate.
                let cert =
                    rcgen::CertificateParams::new(Vec::<String>::new())?.self_signed(&pair)?;
                (IMPORT, cert.der().to_vec())
            }
            (Some(_), None) => (LOAD, Vec::new()),
            (None, None) => (CREATE, Vec::new()),
            (None, Some(_)) => anyhow::bail!("identity_changed"),
        };
        let pkcs8 = legacy.unwrap_or_default();
        // SAFETY: borrowed slices remain live and the output is distinct.
        let size = unsafe {
            callback(
                op | slot,
                pkcs8.as_ptr(),
                pkcs8.len(),
                cert.as_ptr(),
                cert.len(),
                spki.as_mut_ptr(),
                spki.len(),
            )
        };
        ensure!(size == SPKI, "keystore_unavailable");
        let key = Self {
            spki,
            callback,
            slot,
        };
        ensure!(
            key.der_bytes()[0] == 4
                && key.subject_public_key_info() == spki
                && expected.is_none_or(|id| crate::model::digest(&spki) == id),
            "identity_changed"
        );
        // A certificate alone isn't proof that its private key is usable.
        // Verify a fresh signature before committing a new profile or
        // removing the legacy file, including after interrupted imports.
        let mut challenge = [0; 32];
        getrandom::fill(&mut challenge).map_err(|_| anyhow::anyhow!("keystore_unavailable"))?;
        let signature = key
            .sign_message(&challenge)
            .context("keystore_unavailable")?;
        UnparsedPublicKey::new(&ECDSA_P256_SHA256_ASN1, key.der_bytes())
            .verify(&challenge, &signature)
            .map_err(|_| anyhow::anyhow!("identity_changed"))?;
        Ok(key)
    }

    fn sign_message(&self, message: &[u8]) -> Option<Vec<u8>> {
        let mut der = [0; MAX_SIGNATURE];
        // SAFETY: the static NativeAOT callback is registered under the
        // above contract and may use these buffers for this call only.
        let n = unsafe {
            (self.callback)(
                SIGN | self.slot,
                message.as_ptr(),
                message.len(),
                std::ptr::null(),
                0,
                der.as_mut_ptr(),
                der.len(),
            )
        };
        (8..=der.len()).contains(&n).then(|| der[..n].to_vec())
    }
}

pub fn clear() -> Result<()> {
    let callback = *KEYSTORE.get().context("keystore_unavailable")?;
    for slot in [0, ALTERNATE] {
        let mut removed = 0u8;
        // SAFETY: DELETE takes no input. The callback can only write one
        // acknowledgement byte, and the service runtime has fully stopped.
        let n = unsafe {
            callback(
                DELETE | slot,
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &mut removed,
                1,
            )
        };
        ensure!(n == 1 && removed == 1, "keystore_unavailable");
    }
    Ok(())
}

impl PublicKeyData for Key {
    fn der_bytes(&self) -> &[u8] {
        &self.spki[SPKI - POINT..]
    }
    fn algorithm(&self) -> &'static rcgen::SignatureAlgorithm {
        &PKCS_ECDSA_P256_SHA256
    }
}
impl rcgen::SigningKey for Key {
    fn sign(&self, msg: &[u8]) -> std::result::Result<Vec<u8>, rcgen::Error> {
        self.sign_message(msg).ok_or(rcgen::Error::RemoteKeyError)
    }
}
impl SigningKey for Key {
    fn choose_scheme(&self, offered: &[SignatureScheme]) -> Option<Box<dyn Signer>> {
        offered
            .contains(&SCHEME)
            .then(|| Box::new(self.clone()) as Box<dyn Signer>)
    }
    fn public_key(&self) -> Option<SubjectPublicKeyInfoDer<'_>> {
        Some(SubjectPublicKeyInfoDer::from(self.spki.as_slice()))
    }
    fn algorithm(&self) -> SignatureAlgorithm {
        SignatureAlgorithm::ECDSA
    }
}
impl Signer for Key {
    fn sign(&self, message: &[u8]) -> std::result::Result<Vec<u8>, rustls::Error> {
        self.sign_message(message)
            .ok_or_else(|| rustls::Error::General("keystore_unavailable".into()))
    }
    fn scheme(&self) -> SignatureScheme {
        SCHEME
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::digest;
    use std::cell::Cell;

    thread_local! {
        static PAIR: KeyPair = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        static OTHER: KeyPair = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        static LAST: Cell<u32> = const { Cell::new(0) };
        static REMOVED: Cell<u8> = const { Cell::new(0) };
    }

    unsafe extern "C" fn fake(
        op: u32,
        input: *const u8,
        length: usize,
        cert: *const u8,
        cert_size: usize,
        out: *mut u8,
        capacity: usize,
    ) -> usize {
        LAST.set(op);
        let alternate = op & ALTERNATE != 0;
        let pair = if alternate { &OTHER } else { &PAIR };
        let result = pair.with(|k| match op & !ALTERNATE {
            DELETE if length == 0 && cert_size == 0 => {
                REMOVED.set(REMOVED.get() | if alternate { 2 } else { 1 });
                Some(vec![1])
            }
            SIGN => {
                // SAFETY: all test calls come through Key::sign_message.
                let msg = unsafe { std::slice::from_raw_parts(input, length) };
                rcgen::SigningKey::sign(k, msg).ok()
            }
            CREATE | LOAD if length == 0 && cert_size == 0 => Some(k.subject_public_key_info()),
            IMPORT if length > 0 && cert_size > 0 => {
                // SAFETY: Key::obtain supplies the matching certificate.
                let raw = unsafe { std::slice::from_raw_parts(cert, cert_size) };
                let leaf = rustls::pki_types::CertificateDer::from(raw);
                (crate::identity::leaf_id(&leaf).ok()? == digest(&k.subject_public_key_info()))
                    .then(|| k.subject_public_key_info())
            }
            _ => None,
        });
        let Some(data) = result else { return 0 };
        if data.len() > capacity {
            return 0;
        }
        // SAFETY: the caller reserves capacity bytes and data is independent.
        unsafe { std::ptr::copy_nonoverlapping(data.as_ptr(), out, data.len()) };
        data.len()
    }

    #[test]
    fn callback_keeps_a_single_canonical_key_for_enrollment_and_tls() {
        // SAFETY: static, bounded, synchronous test callback.
        unsafe {
            assert_ne!(awa_android_keys_v1(None), 0);
            assert_eq!(awa_android_keys_v1(Some(fake)), 0);
            assert_eq!(awa_android_keys_v1(Some(fake)), 0);
        }
        let key = Key::open(None, None, false).unwrap();
        let der = key.subject_public_key_info();
        let fingerprint = digest(&der);
        assert_eq!(key.public_key().unwrap().as_ref(), &der);
        assert!(key.choose_scheme(&[SignatureScheme::ED25519]).is_none());
        let csr = rcgen::CertificateParams::new(Vec::<String>::new())
            .unwrap()
            .serialize_request(&key)
            .unwrap();
        assert!(csr.der().windows(der.len()).any(|v| v == der));
        let signer = key
            .choose_scheme(&[SignatureScheme::ED25519, SCHEME])
            .unwrap();
        assert_eq!(signer.scheme(), SCHEME);
        let signed = signer.sign(b"test message").unwrap();
        UnparsedPublicKey::new(&ECDSA_P256_SHA256_ASN1, key.der_bytes())
            .verify(b"test message", &signed)
            .unwrap();
        let reopened = Key::open(Some(&fingerprint), None, false).unwrap();
        assert_eq!(reopened.subject_public_key_info(), der);
        let pkcs8 = PAIR.with(|k| zeroize::Zeroizing::new(k.serialize_der()));
        let imported = Key::open(Some(&fingerprint), Some(&pkcs8), false).unwrap();
        assert_eq!(imported.subject_public_key_info(), der);
        let other = Key::open(None, None, true).unwrap();
        assert_ne!(other.subject_public_key_info(), der);
        assert!(Key::open(Some(&fingerprint), None, true).is_err());
        clear().unwrap();
        assert_eq!(REMOVED.get(), 3);
    }

    #[test]
    fn mismatched_legacy_keys_never_reach_the_keystore() {
        let legacy = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256).unwrap();
        let bytes = zeroize::Zeroizing::new(legacy.serialize_der());
        LAST.set(0);
        assert!(Key::obtain(fake, Some(&"0".repeat(64)), Some(&bytes), false).is_err());
        assert!(Key::obtain(fake, None, Some(&bytes), false).is_err());
        assert_eq!(LAST.get(), 0);
        let id = digest(&legacy.subject_public_key_info());
        assert!(Key::obtain(fake, Some(&id), Some(&bytes), false).is_err());
        assert_eq!(LAST.get(), IMPORT);
        assert!(Key::obtain(fake, Some(&id), None, false).is_err());
        assert_eq!(LAST.get(), LOAD);
    }

    #[test]
    fn missing_keys_invalid_proofs_and_invalid_spki_fail_closed() {
        unsafe extern "C" fn broken(
            op: u32,
            _: *const u8,
            _: usize,
            _: *const u8,
            _: usize,
            out: *mut u8,
            capacity: usize,
        ) -> usize {
            match op {
                LOAD => 0,
                CREATE | IMPORT if capacity == SPKI => {
                    let mut der = PAIR.with(|k| k.subject_public_key_info());
                    if op == IMPORT {
                        der[0] ^= 1;
                    }
                    // SAFETY: this is the fixed SPKI output range.
                    unsafe { std::ptr::copy_nonoverlapping(der.as_ptr(), out, SPKI) };
                    SPKI
                }
                _ => capacity + 1,
            }
        }
        let (der, bytes) = PAIR.with(|k| {
            (
                k.subject_public_key_info(),
                zeroize::Zeroizing::new(k.serialize_der()),
            )
        });
        let id = digest(&der);
        assert!(Key::obtain(broken, Some(&id), None, false).is_err());
        assert!(Key::obtain(broken, None, None, false).is_err());
        assert!(Key::obtain(broken, Some(&id), Some(&bytes), false).is_err());
    }
}
