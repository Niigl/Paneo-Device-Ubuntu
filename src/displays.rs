//! Detects connected displays via the kernel DRM subsystem (`/sys/class/drm`).
//!
//! Works without X11/Wayland: every connector (`card0-HDMI-A-1`, ...) exposes
//! `status` ("connected"/"disconnected"), `modes` (supported modes, preferred first)
//! and `edid` (raw EDID of the monitor), from which name and physical size are read.

use std::fs;
use std::path::Path;

use crate::proto::ConnectedDisplay;

const DRM_DIR: &str = "/sys/class/drm";

/// Returns all currently connected displays, sorted by connector. Empty if none are
/// connected or DRM is not available (e.g. containers, WSL).
pub fn detect() -> Vec<ConnectedDisplay> {
    detect_in(Path::new(DRM_DIR))
}

fn detect_in(drm_dir: &Path) -> Vec<ConnectedDisplay> {
    let Ok(entries) = fs::read_dir(drm_dir) else {
        return Vec::new();
    };

    let mut displays: Vec<ConnectedDisplay> = entries
        .flatten()
        .filter_map(|entry| {
            let dir_name = entry.file_name().to_string_lossy().into_owned();
            // Connectors look like "card0-HDMI-A-1"; "card0" / "renderD128" are devices.
            let (_, connector) = dir_name.split_once('-')?;
            let path = entry.path();

            let status = fs::read_to_string(path.join("status")).ok()?;
            if status.trim() != "connected" {
                return None;
            }

            let edid = fs::read(path.join("edid")).ok().and_then(|b| Edid::parse(&b));
            let preferred_mode = fs::read_to_string(path.join("modes"))
                .ok()
                .and_then(|m| m.lines().next().and_then(parse_mode));

            Some(build_display(connector, edid, preferred_mode))
        })
        .collect();

    displays.sort_by(|a, b| a.connector.cmp(&b.connector));
    displays
}

fn build_display(connector: &str, edid: Option<Edid>, preferred_mode: Option<(u32, u32)>) -> ConnectedDisplay {
    let edid = edid.unwrap_or_default();
    let (width_px, height_px) = preferred_mode.or(edid.native_resolution).unwrap_or((0, 0));
    let (width_mm, height_mm) = edid.size_mm.unwrap_or((0, 0));

    ConnectedDisplay {
        connector: connector.to_string(),
        name: edid.name.unwrap_or_default(),
        manufacturer: edid.manufacturer.unwrap_or_default(),
        width_px,
        height_px,
        width_mm,
        height_mm,
        diagonal_inches: diagonal_inches(width_mm, height_mm),
    }
}

/// "1920x1080" (optionally followed by "i" for interlaced) -> (1920, 1080)
fn parse_mode(line: &str) -> Option<(u32, u32)> {
    let (w, h) = line.trim().split_once('x')?;
    let h: String = h.chars().take_while(|c| c.is_ascii_digit()).collect();
    Some((w.parse().ok()?, h.parse().ok()?))
}

fn diagonal_inches(width_mm: u32, height_mm: u32) -> f32 {
    if width_mm == 0 || height_mm == 0 {
        return 0.0;
    }
    let d = ((width_mm as f64).powi(2) + (height_mm as f64).powi(2)).sqrt() / 25.4;
    ((d * 10.0).round() / 10.0) as f32
}

#[derive(Debug, Default, PartialEq)]
struct Edid {
    manufacturer: Option<String>,
    name: Option<String>,
    size_mm: Option<(u32, u32)>,
    native_resolution: Option<(u32, u32)>,
}

impl Edid {
    const HEADER: [u8; 8] = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

    fn parse(b: &[u8]) -> Option<Self> {
        if b.len() < 128 || b[..8] != Self::HEADER {
            return None;
        }

        let mut edid = Edid::default();

        // Manufacturer ID: 3 letters with 5 bits each, big endian.
        let id = u16::from_be_bytes([b[8], b[9]]);
        let letters: String = [(id >> 10) & 0x1F, (id >> 5) & 0x1F, id & 0x1F]
            .iter()
            .map(|&c| (b'@' + c as u8) as char)
            .collect();
        if letters.chars().all(|c| c.is_ascii_uppercase()) {
            edid.manufacturer = Some(letters);
        }

        // Basic screen size in cm (bytes 21/22); refined by the detailed timing below.
        if b[21] > 0 && b[22] > 0 {
            edid.size_mm = Some((b[21] as u32 * 10, b[22] as u32 * 10));
        }

        // Four 18-byte descriptors at 54, 72, 90, 108.
        let mut first_timing = true;
        for d in b[54..126].chunks_exact(18) {
            let pixel_clock = u16::from_le_bytes([d[0], d[1]]);
            if pixel_clock != 0 {
                // Detailed timing descriptor; the first one is the preferred/native mode.
                if first_timing {
                    first_timing = false;
                    let h_active = d[2] as u32 | ((d[4] as u32 & 0xF0) << 4);
                    let v_active = d[5] as u32 | ((d[7] as u32 & 0xF0) << 4);
                    if h_active > 0 && v_active > 0 {
                        edid.native_resolution = Some((h_active, v_active));
                    }
                    let w_mm = d[12] as u32 | ((d[14] as u32 & 0xF0) << 4);
                    let h_mm = d[13] as u32 | ((d[14] as u32 & 0x0F) << 8);
                    if w_mm > 0 && h_mm > 0 {
                        edid.size_mm = Some((w_mm, h_mm));
                    }
                }
            } else if d[3] == 0xFC {
                // Display product name, terminated by 0x0A and padded with spaces.
                let text: String = d[5..18]
                    .iter()
                    .take_while(|&&c| c != 0x0A)
                    .map(|&c| c as char)
                    .collect();
                let text = text.trim().to_string();
                if !text.is_empty() {
                    edid.name = Some(text);
                }
            }
        }

        Some(edid)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Minimal EDID: DEL, 60x34 cm, DTD 3840x2160 @ 597x336 mm, name "DELL U2720Q".
    fn sample_edid() -> Vec<u8> {
        let mut b = vec![0u8; 128];
        b[..8].copy_from_slice(&Edid::HEADER);
        // "DEL": D=4, E=5, L=12 -> 0b0_00100_00101_01100
        let id: u16 = (4 << 10) | (5 << 5) | 12;
        b[8..10].copy_from_slice(&id.to_be_bytes());
        b[21] = 60;
        b[22] = 34;

        // Descriptor 1: detailed timing
        let d = &mut b[54..72];
        d[0] = 0x08;
        d[1] = 0xE8; // pixel clock != 0
        d[2] = (3840 & 0xFF) as u8;
        d[4] = (((3840 >> 8) & 0x0F) << 4) as u8;
        d[5] = (2160 & 0xFF) as u8;
        d[7] = (((2160 >> 8) & 0x0F) << 4) as u8;
        d[12] = (597 & 0xFF) as u8;
        d[13] = (336 & 0xFF) as u8;
        d[14] = ((((597 >> 8) & 0x0F) << 4) | ((336 >> 8) & 0x0F)) as u8;

        // Descriptor 2: monitor name
        let d = &mut b[72..90];
        d[3] = 0xFC;
        let name = b"DELL U2720Q\n ";
        d[5..18].copy_from_slice(name);
        b
    }

    #[test]
    fn parses_edid() {
        let edid = Edid::parse(&sample_edid()).unwrap();
        assert_eq!(edid.manufacturer.as_deref(), Some("DEL"));
        assert_eq!(edid.name.as_deref(), Some("DELL U2720Q"));
        assert_eq!(edid.size_mm, Some((597, 336)));
        assert_eq!(edid.native_resolution, Some((3840, 2160)));
    }

    #[test]
    fn rejects_invalid_edid() {
        assert!(Edid::parse(&[0u8; 128]).is_none());
        assert!(Edid::parse(&[]).is_none());
    }

    #[test]
    fn computes_diagonal() {
        assert_eq!(diagonal_inches(597, 336), 27.0);
        assert_eq!(diagonal_inches(0, 336), 0.0);
    }

    #[test]
    fn parses_modes() {
        assert_eq!(parse_mode("1920x1080"), Some((1920, 1080)));
        assert_eq!(parse_mode("1920x1080i"), Some((1920, 1080)));
        assert_eq!(parse_mode("garbage"), None);
    }

    #[test]
    fn detects_from_sysfs_layout() {
        let dir = std::env::temp_dir().join(format!("paneo-drm-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let hdmi = dir.join("card0-HDMI-A-1");
        let dp = dir.join("card0-DP-1");
        fs::create_dir_all(&hdmi).unwrap();
        fs::create_dir_all(&dp).unwrap();
        fs::create_dir_all(dir.join("card0")).unwrap();
        fs::write(hdmi.join("status"), "connected\n").unwrap();
        fs::write(hdmi.join("modes"), "2560x1440\n1920x1080\n").unwrap();
        fs::write(hdmi.join("edid"), sample_edid()).unwrap();
        fs::write(dp.join("status"), "disconnected\n").unwrap();

        let displays = detect_in(&dir);
        fs::remove_dir_all(&dir).unwrap();

        assert_eq!(displays.len(), 1);
        let d = &displays[0];
        assert_eq!(d.connector, "HDMI-A-1");
        assert_eq!(d.name, "DELL U2720Q");
        assert_eq!((d.width_px, d.height_px), (2560, 1440)); // preferred mode wins over EDID
        assert_eq!((d.width_mm, d.height_mm), (597, 336));
        assert_eq!(d.diagonal_inches, 27.0);
    }
}
