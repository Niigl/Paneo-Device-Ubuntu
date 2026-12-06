//! Private key, CSR and fingerprint of this device.

use anyhow::{Context, Result};
use rcgen::{CertificateParams, DistinguishedName, DnType, KeyPair, PKCS_ECDSA_P256_SHA256, PublicKeyData};
use sha2::{Digest, Sha256};

use crate::store::Store;

/// Number of hex characters of the SHA-256 hash that form the short
/// fingerprint shown in the log and compared by the admin on approval.
pub const FINGERPRINT_LEN: usize = 8;

pub struct Identity {
    pub key_pem: String,
    pub csr_pem: String,
    /// Full SHA-256 over the DER encoded public key (SubjectPublicKeyInfo), hex upper-case.
    pub fingerprint_full: String,
    /// First [`FINGERPRINT_LEN`] characters of `fingerprint_full`.
    pub fingerprint: String,
}

impl Identity {
    /// Loads key + CSR from the store, or generates and persists new ones.
    pub fn load_or_create(store: &Store, device_name: &str) -> Result<Self> {
        let key_pair = match store.read_key()? {
            Some(pem) => KeyPair::from_pem(&pem).context("stored private key is invalid")?,
            None => {
                tracing::info!("no private key found, generating a new ECDSA P-256 key");
                let kp = KeyPair::generate_for(&PKCS_ECDSA_P256_SHA256)?;
                store.write_key(&kp.serialize_pem())?;
                // A new key invalidates any CSR / registration made with an old one.
                store.clear_csr()?;
                store.clear_registration()?;
                kp
            }
        };

        let csr_pem = match store.read_csr()? {
            Some(csr) => csr,
            None => {
                let csr = create_csr(&key_pair, device_name)?;
                store.write_csr(&csr)?;
                csr
            }
        };

        let fingerprint_full = fingerprint_of(&key_pair);
        let fingerprint = fingerprint_full[..FINGERPRINT_LEN].to_string();

        Ok(Self {
            key_pem: key_pair.serialize_pem(),
            csr_pem,
            fingerprint_full,
            fingerprint,
        })
    }
}

fn create_csr(key_pair: &KeyPair, device_name: &str) -> Result<String> {
    let mut params = CertificateParams::new(Vec::<String>::new())?;
    let mut dn = DistinguishedName::new();
    dn.push(DnType::CommonName, device_name);
    params.distinguished_name = dn;
    let csr = params.serialize_request(key_pair)?;
    Ok(csr.pem()?)
}

/// SHA-256 over the public key (SubjectPublicKeyInfo DER) of the CSR.
/// The master can recompute the same value from the CSR it receives.
fn fingerprint_of(key_pair: &KeyPair) -> String {
    let digest = Sha256::digest(key_pair.subject_public_key_info());
    hex::encode_upper(digest)
}
