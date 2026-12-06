//! Collects basic system information for registration and status reports.

use std::time::{SystemTime, UNIX_EPOCH};

use sysinfo::System;

use crate::proto::DeviceStatus;

pub fn hostname() -> String {
    System::host_name()
        .ok()
        .or_else(|| gethostname::gethostname().into_string().ok())
        .unwrap_or_else(|| "unknown".to_string())
}

pub fn os_name() -> String {
    System::name().unwrap_or_default()
}

pub fn os_version() -> String {
    System::os_version().unwrap_or_default()
}

pub fn kernel_version() -> String {
    System::kernel_version().unwrap_or_default()
}

/// Keeps a `System` around so CPU usage can be computed between two samples.
pub struct StatusCollector {
    sys: Option<System>,
}

impl StatusCollector {
    pub fn new() -> Self {
        let sys = match System::new() {
            Ok(mut sys) => {
                sys.refresh_cpu_usage();
                sys.refresh_memory();
                Some(sys)
            }
            Err(e) => {
                tracing::warn!("cannot read system information: {e}");
                None
            }
        };
        Self { sys }
    }

    pub fn collect(&mut self) -> DeviceStatus {
        let (cpu, mem_total, mem_used) = match self.sys.as_mut() {
            Some(sys) => {
                sys.refresh_cpu_usage();
                sys.refresh_memory();
                (sys.global_cpu_usage(), sys.total_memory(), sys.used_memory())
            }
            None => (0.0, 0, 0),
        };

        let now_ms = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis() as i64)
            .unwrap_or_default();

        DeviceStatus {
            hostname: hostname(),
            os_name: os_name(),
            os_version: os_version(),
            kernel_version: kernel_version(),
            uptime_seconds: System::uptime().unwrap_or_default(),
            cpu_usage_percent: cpu,
            memory_total_bytes: mem_total,
            memory_used_bytes: mem_used,
            collected_at_unix_ms: now_ms,
            displays: crate::displays::detect(),
        }
    }
}
