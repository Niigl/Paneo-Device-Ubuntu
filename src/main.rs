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
use clap::Parser;
use tracing_subscriber::EnvFilter;

use crate::config::Config;
use crate::connection::DeviceConnection;
use crate::identity::Identity;
use crate::registration::Registrar;
use crate::store::Store;

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt()
        .with_env_filter(EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info")))
        .init();

    if let Err(e) = run().await {
        tracing::error!("{e:#}");
        std::process::exit(1);
    }
}

async fn run() -> Result<()> {
    // ring is used everywhere (tonic tls-ring, rcgen) to avoid the aws-lc build deps.
    #[allow(deprecated)]
    rustls::crypto::ring::default_provider()
        .install_default()
        .map_err(|_| anyhow::anyhow!("failed to install rustls crypto provider"))?;

    let cfg = Config::parse();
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

    // 2. Register + wait for approval (skipped if already approved)
    let creds = match store.read_credentials()? {
        Some(creds) => {
            tracing::info!(device_id = %creds.device_id, "device already approved");
            creds
        }
        None => {
            let registrar = Registrar::new(&cfg, &store, &identity)?;
            tokio::select! {
                res = registrar.run() => res?,
                _ = shutdown_signal() => return Ok(()),
            }
        }
    };

    // 3. mTLS gRPC connection + status
    let conn = DeviceConnection::new(&cfg, &creds, &identity.key_pem);
    tokio::select! {
        res = conn.run() => res,
        _ = shutdown_signal() => Ok(()),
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
