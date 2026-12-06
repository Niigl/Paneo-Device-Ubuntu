//! Validity of the device certificate: when to renew, whether it already expired.

use std::time::{Duration, SystemTime, UNIX_EPOCH};

use anyhow::{Context, Result, anyhow};
use x509_parser::pem::parse_x509_pem;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Validity {
    pub not_before: SystemTime,
    pub not_after: SystemTime,
}

impl Validity {
    pub fn of_pem(cert_pem: &str) -> Result<Self> {
        let (_, pem) = parse_x509_pem(cert_pem.as_bytes()).map_err(|e| anyhow!("invalid certificate PEM: {e}"))?;
        let cert = pem.parse_x509().context("invalid certificate")?;
        let v = cert.validity();
        Ok(Self {
            not_before: to_system_time(v.not_before.timestamp()),
            not_after: to_system_time(v.not_after.timestamp()),
        })
    }

    pub fn expired_at(&self, now: SystemTime) -> bool {
        now >= self.not_after
    }

    /// Renew once two thirds of the lifetime have passed (same rule as worker and master).
    pub fn renewal_due_at(&self) -> SystemTime {
        let lifetime = self.not_after.duration_since(self.not_before).unwrap_or_default();
        self.not_before + lifetime.mul_f64(2.0 / 3.0)
    }

    pub fn renewal_due(&self, now: SystemTime) -> bool {
        now >= self.renewal_due_at()
    }
}

fn to_system_time(unix: i64) -> SystemTime {
    if unix >= 0 {
        UNIX_EPOCH + Duration::from_secs(unix as u64)
    } else {
        UNIX_EPOCH
    }
}

/// RFC 3339-ish timestamp for log output.
pub fn fmt_time(t: SystemTime) -> String {
    let secs = t.duration_since(UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or_default();
    x509_parser::time::ASN1Time::from_timestamp(secs)
        .map(|t| t.to_string())
        .unwrap_or_else(|_| secs.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn validity(days_before: u64, days_after: u64) -> Validity {
        let now = SystemTime::now();
        Validity {
            not_before: now - Duration::from_secs(days_before * 86400),
            not_after: now + Duration::from_secs(days_after * 86400),
        }
    }

    #[test]
    fn renewal_after_two_thirds() {
        let now = SystemTime::now();
        assert!(!validity(100, 265).renewal_due(now)); // 100 of 365 days passed
        assert!(validity(250, 115).renewal_due(now)); // 250 of 365 days passed
        assert!(!validity(250, 115).expired_at(now));
        assert!(validity(400, 0).expired_at(now + Duration::from_secs(1)));
    }

    #[test]
    fn parses_generated_certificate() {
        let key = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let mut params = rcgen::CertificateParams::new(vec!["device-1".into()]).unwrap();
        params.not_before = rcgen::date_time_ymd(2026, 1, 1);
        params.not_after = rcgen::date_time_ymd(2027, 1, 1);
        let cert = params.self_signed(&key).unwrap();

        let v = Validity::of_pem(&cert.pem()).unwrap();
        assert_eq!(v.not_before, UNIX_EPOCH + Duration::from_secs(1_767_225_600));
        assert_eq!(v.not_after, UNIX_EPOCH + Duration::from_secs(1_798_761_600));
        assert!(v.renewal_due_at() > v.not_before && v.renewal_due_at() < v.not_after);
    }
}
