mod certinfo;
mod config;
mod connection;
mod displays;
mod identity;
mod registration;
mod status;
mod store;

pub mod proto {
    tonic::include_proto!("paneo.device.v1");
}

use anyhow::Result;
use tracing_subscriber::EnvFilter;

use crate::config::Config;
use crate::connection::{ConnectionEnd, DeviceConnection};
use crate::identity::Identity;
use crate::registration::Registrar;
use crate::store::Store;

/// Exit code for an incomplete/invalid configuration (EX_CONFIG). The systemd unit does
/// not restart on it (RestartPreventExitStatus=78).
const EXIT_CONFIG: i32 = 78;

#[tokio::main]
async fn main() {
    let cfg = match Config::load() {
        Ok(cfg) => cfg,
        Err(e) => {
            eprintln!("paneo-device: configuration error: {e:#}");
            std::process::exit(EXIT_CONFIG);
        }
    };

    tracing_subscriber::fmt()
        .with_env_filter(EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new(&cfg.log_level)))
        .init();

    if let Err(e) = run(cfg).await {
        tracing::error!("{e:#}");
        std::process::exit(1);
    }
}

async fn run(cfg: Config) -> Result<()> {
    // ring is used everywhere (tonic tls-ring, rcgen) to avoid the aws-lc build deps.
    #[allow(deprecated)]
    rustls::crypto::ring::default_provider()
        .install_default()
        .map_err(|_| anyhow::anyhow!("failed to install rustls crypto provider"))?;

    match &cfg.config_file {
        Some(path) => tracing::info!(config = %path.display(), version = env!("CARGO_PKG_VERSION"), "paneo device agent starting"),
        None => tracing::info!(version = env!("CARGO_PKG_VERSION"), "paneo device agent starting (no config file, using parameters/environment)"),
    }
    tracing::info!(worker = %cfg.worker_url(), grpc = %cfg.grpc_endpoint, state_dir = %cfg.state_dir.display(), "configuration");
    let store = Store::open(&cfg.state_dir)?;
    let device_name = cfg.device_name();

    // 1. Private key + CSR, fingerprint to log
    let identity = Identity::load_or_create(&store, &device_name)?;
    tracing::info!(
        device_name = %device_name,
        fingerprint = %identity.fingerprint,
        fingerprint_sha256 = %identity.fingerprint_full,
        "device fingerprint: {}  (compare this when approving the device)",
        identity.fingerprint
    );

    loop {
        // 2. Register + wait for approval (skipped if already approved and not expired)
        let creds = match store.read_credentials()? {
            Some(creds) if !certificate_expired(&creds) => {
                tracing::info!(device_id = %creds.device_id, "device already approved");
                creds
            }
            stored => {
                if let Some(old) = stored {
                    tracing::warn!(
                        device_id = %old.device_id,
                        "device certificate expired, registering again (needs a new approval)"
                    );
                    store.clear_credentials()?;
                }
                let registrar = Registrar::new(&cfg, &store, &identity)?;
                tokio::select! {
                    res = registrar.run() => res?,
                    _ = shutdown_signal() => return Ok(()),
                }
            }
        };

        // 3. mTLS gRPC connection + status + automatic certificate renewal
        let mut conn = DeviceConnection::new(&cfg, &store, &identity.key_pem, &identity.csr_pem, creds);
        let end = tokio::select! {
            res = conn.run() => res?,
            _ = shutdown_signal() => return Ok(()),
        };
        match end {
            ConnectionEnd::CertificateExpired => {
                tracing::warn!("device certificate expired before it could be renewed");
                // Next loop iteration clears the credentials and registers again.
            }
        }
    }
}

fn certificate_expired(creds: &store::Credentials) -> bool {
    match certinfo::Validity::of_pem(&creds.cert_pem) {
        Ok(v) => v.expired_at(std::time::SystemTime::now()),
        Err(e) => {
            tracing::warn!("stored certificate is invalid: {e:#}");
            true
        }
    }
}

async fn shutdown_signal() {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        let mut term = signal(SignalKind::terminate()).expect("SIGTERM handler");
        tokio::select! {
            _ = tokio::signal::ctrl_c() => {},
            _ = term.recv() => {},
        }
    }
    #[cfg(not(unix))]
    let _ = tokio::signal::ctrl_c().await;
    tracing::info!("shutting down");
}
