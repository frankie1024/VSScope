use std::sync::atomic::{AtomicBool, Ordering};
use vsscope_proto::{CropRect, DirtyEdgeReport};
use vsscope_vs_sys::ffi::{CF_YUV, ST_FLOAT, ST_INTEGER};
use vsscope_vs_sys::{VsError, VsFrameRef, VsScriptSession};

use crate::autocrop;

/// Detects black borders (via autocrop) followed by dirty/darkened/brightened edge lines
/// immediately inside the active picture area across evenly spaced frames.
#[cfg(test)]
pub fn scan_dirty_edges(
    session: &VsScriptSession,
    output_index: i32,
    sample_count: u32,
    max_edge_lines: u32,
) -> Result<DirtyEdgeReport, VsError> {
    scan_dirty_edges_cancellable(session, output_index, sample_count, max_edge_lines, None)
}

pub fn scan_dirty_edges_cancellable(
    session: &VsScriptSession,
    output_index: i32,
    sample_count: u32,
    max_edge_lines: u32,
    cancel: Option<&AtomicBool>,
) -> Result<DirtyEdgeReport, VsError> {
    let outputs = session.outputs();
    let out = outputs
        .iter()
        .find(|o| o.index == output_index)
        .ok_or(VsError::OutputNotFound(output_index))?;
    if out.num_frames == 0 {
        return Ok(DirtyEdgeReport {
            crop: CropRect::default(),
            dirty_left: 0,
            dirty_right: 0,
            dirty_top: 0,
            dirty_bottom: 0,
            confidence: 0.0,
            sampled_frames: 0,
            summary: "Clip too small or empty".into(),
        });
    }

    // Decode evenly spaced frames ONCE and reuse them for both autocrop and dirty-edge voting.
    let count = sample_count.clamp(4, 24).min(out.num_frames);
    let margin = (out.num_frames / 20).min(out.num_frames.saturating_sub(1) / 2);
    let span = out.num_frames.saturating_sub(1).saturating_sub(margin * 2);
    let mut frames = Vec::with_capacity(count as usize);
    for i in 0..count {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(VsError::EvalFailed("Operation cancelled".into()));
        }
        let frame_num = if count == 1 {
            margin + span / 2
        } else {
            margin + ((span as u64 * i as u64) / (count as u64 - 1)) as u32
        };
        frames.push(session.get_frame(output_index, frame_num)?);
    }

    let (crop, _) = autocrop::detect_auto_crop_from_frames(&frames, out.subsampling_w, out.subsampling_h);
    let max_lines = max_edge_lines.clamp(1, 6) as usize;
    let mut votes = [[0u32; 6]; 4];
    let mut eligible = [0u32; 4];
    // Track U (index 0) and V (index 1) separately so a dirty edge on a single chroma plane isn't diluted.
    let mut chroma_votes = [[[0u32; 6]; 4]; 2];
    let mut chroma_eligible = [[0u32; 4]; 2];
    let sub_w = out.subsampling_w.min(2) as usize;
    let sub_h = out.subsampling_h.min(2) as usize;
    let mut sampled_frames = 0u32;

    for frame in &frames {
        let fw = frame.width(0);
        let fh = frame.height(0);
        if fw < 32 || fh < 32 {
            continue;
        }
        let active_w = fw.saturating_sub(crop.left.saturating_add(crop.right)) as usize;
        let active_h = fh.saturating_sub(crop.top.saturating_add(crop.bottom)) as usize;
        if active_w < max_lines * 4 + 16 || active_h < max_lines * 4 + 16 {
            continue;
        }
        let Some(plane) = PlaneView::from_frame(frame, 0) else {
            continue;
        };
        sampled_frames += 1;

        let x0 = crop.left as usize;
        let x1 = (fw - crop.right) as usize;
        let y0 = crop.top as usize;
        let y1 = (fh - crop.bottom) as usize;

        // 0=Left, 1=Right, 2=Top, 3=Bottom
        analyze_vertical_side(&plane, x0, y0, y1, 1, max_lines, &mut votes[0], &mut eligible[0]);
        analyze_vertical_side(&plane, x1 - 1, y0, y1, -1, max_lines, &mut votes[1], &mut eligible[1]);
        analyze_horizontal_side(&plane, y0, x0, x1, 1, max_lines, &mut votes[2], &mut eligible[2]);
        analyze_horizontal_side(&plane, y1 - 1, x0, x1, -1, max_lines, &mut votes[3], &mut eligible[3]);

        // Also inspect U/V chroma planes (0 external dependencies) for chroma bleeding/dirty lines.
        let fmt = frame.format();
        if fmt.colorFamily == CF_YUV && fmt.numPlanes >= 3 {
            let max_cx = (max_lines >> sub_w).clamp(1, 3);
            let max_cy = (max_lines >> sub_h).clamp(1, 3);
            for (ci, p) in (1..=2).enumerate() {
                let cw = frame.width(p) as usize;
                let ch = frame.height(p) as usize;
                let cx0 = (x0 >> sub_w).min(cw);
                let cx1 = (x1 >> sub_w).min(cw);
                let cy0 = (y0 >> sub_h).min(ch);
                let cy1 = (y1 >> sub_h).min(ch);
                if cx1 > cx0 + max_cx * 4 + 8
                    && cy1 > cy0 + max_cy * 4 + 8
                    && let Some(cp) = PlaneView::from_frame(frame, p)
                {
                    analyze_vertical_side(&cp, cx0, cy0, cy1, 1, max_cx, &mut chroma_votes[ci][0], &mut chroma_eligible[ci][0]);
                    analyze_vertical_side(&cp, cx1 - 1, cy0, cy1, -1, max_cx, &mut chroma_votes[ci][1], &mut chroma_eligible[ci][1]);
                    analyze_horizontal_side(&cp, cy0, cx0, cx1, 1, max_cy, &mut chroma_votes[ci][2], &mut chroma_eligible[ci][2]);
                    analyze_horizontal_side(&cp, cy1 - 1, cx0, cx1, -1, max_cy, &mut chroma_votes[ci][3], &mut chroma_eligible[ci][3]);
                }
            }
        }
    }

    if sampled_frames == 0 {
        return Ok(DirtyEdgeReport {
            crop,
            dirty_left: 0,
            dirty_right: 0,
            dirty_top: 0,
            dirty_bottom: 0,
            confidence: 0.0,
            sampled_frames: 0,
            summary: format_summary_ex(crop, 0, 0, 0, 0, false),
        });
    }

    let mut dirty = [0u32; 4];
    let mut has_chroma_dirty = false;
    let mut conf_sum = 0.0f64;
    let mut conf_n = 0u32;
    for side in 0..4 {
        let denom = eligible[side];
        if denom > 0 {
            let mut band = 0u32;
            for (d, &vote_count) in votes[side].iter().enumerate().take(max_lines) {
                let ratio = vote_count as f64 / denom as f64;
                if ratio >= 0.65 {
                    band = (d + 1) as u32;
                    conf_sum += ratio;
                    conf_n += 1;
                } else {
                    break;
                }
            }
            dirty[side] = band;
        }
        let shift = if side < 2 { sub_w } else { sub_h };
        let max_c = (max_lines >> shift).clamp(1, 3);
        let mut best_c_band = 0u32;
        let mut best_c_ratio = 0.0f64;
        for ci in 0..2 {
            let c_denom = chroma_eligible[ci][side];
            if c_denom == 0 {
                continue;
            }
            let mut c_band = 0u32;
            let mut c_ratio = 0.0f64;
            for (d, &vote_count) in chroma_votes[ci][side].iter().enumerate().take(max_c) {
                let ratio = vote_count as f64 / c_denom as f64;
                if ratio >= 0.65 {
                    c_band = (d + 1) as u32;
                    c_ratio = ratio;
                } else {
                    break;
                }
            }
            if c_band > best_c_band || (c_band == best_c_band && c_ratio > best_c_ratio) {
                best_c_band = c_band;
                best_c_ratio = c_ratio;
            }
        }
        let scaled = best_c_band << shift;
        if scaled > dirty[side] {
            dirty[side] = scaled;
            has_chroma_dirty = true;
            conf_sum += best_c_ratio;
            conf_n += 1;
        }
    }

    let confidence = if conf_n > 0 {
        (conf_sum / conf_n as f64 * 100.0).round() / 100.0
    } else {
        1.0
    };

    Ok(DirtyEdgeReport {
        crop,
        dirty_left: dirty[0],
        dirty_right: dirty[1],
        dirty_top: dirty[2],
        dirty_bottom: dirty[3],
        confidence,
        sampled_frames,
        summary: format_summary_ex(crop, dirty[0], dirty[1], dirty[2], dirty[3], has_chroma_dirty),
    })
}

fn format_summary_ex(crop: CropRect, dl: u32, dr: u32, dt: u32, db: u32, chroma: bool) -> String {
    let has_crop = crop.left > 0 || crop.right > 0 || crop.top > 0 || crop.bottom > 0;
    let has_dirty = dl > 0 || dr > 0 || dt > 0 || db > 0;
    let tag = if chroma { " (incl. U/V)" } else { "" };
    match (has_crop, has_dirty) {
        (false, false) => "No black bars or dirty edges detected".into(),
        (true, false) => format!(
            "Crop L={} R={} T={} B={} · edges clean",
            crop.left, crop.right, crop.top, crop.bottom
        ),
        (false, true) => format!("Dirty edges{tag} L={dl} R={dr} T={dt} B={db}"),
        (true, true) => format!(
            "Crop L={} R={} T={} B={} + Dirty{tag} L={dl} R={dr} T={dt} B={db}",
            crop.left, crop.right, crop.top, crop.bottom
        ),
    }
}

#[allow(clippy::too_many_arguments)]
fn analyze_vertical_side(
    p: &PlaneView<'_>,
    edge_x: usize,
    y0: usize,
    y1: usize,
    dir: isize,
    max_lines: usize,
    votes: &mut [u32; 6],
    eligible: &mut u32,
) {
    let margin = ((y1 - y0) / 10).max(2);
    let sy0 = y0 + margin;
    let sy1 = y1.saturating_sub(margin);
    if sy1 <= sy0 + 8 {
        return;
    }
    let step = ((sy1 - sy0) / 128).max(1);
    let ref_x1 = (edge_x as isize + dir * max_lines as isize) as usize;
    let ref_x2 = (edge_x as isize + dir * (max_lines as isize + 1)) as usize;

    let mut flat_ys = Vec::new();
    let mut y = sy0;
    while y < sy1 {
        let r1 = p.read_255(ref_x1, y);
        let r2 = p.read_255(ref_x2, y);
        if (r1 - r2).abs() <= 10.0 {
            flat_ys.push((y, 0.5 * (r1 + r2)));
        }
        y += step;
    }
    if flat_ys.len() < 8 {
        return;
    }
    *eligible += 1;

    for (d, vote_slot) in votes.iter_mut().enumerate().take(max_lines) {
        let x = (edge_x as isize + dir * d as isize) as usize;
        let mut dark_hits = 0usize;
        let mut bright_hits = 0usize;
        for &(yy, ref_val) in &flat_ys {
            let delta = p.read_255(x, yy) - ref_val;
            if delta < -6.0 {
                dark_hits += 1;
            } else if delta > 6.0 {
                bright_hits += 1;
            }
        }
        let thresh = (flat_ys.len() * 65) / 100;
        if dark_hits >= thresh || bright_hits >= thresh {
            *vote_slot += 1;
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn analyze_horizontal_side(
    p: &PlaneView<'_>,
    edge_y: usize,
    x0: usize,
    x1: usize,
    dir: isize,
    max_lines: usize,
    votes: &mut [u32; 6],
    eligible: &mut u32,
) {
    let margin = ((x1 - x0) / 10).max(2);
    let sx0 = x0 + margin;
    let sx1 = x1.saturating_sub(margin);
    if sx1 <= sx0 + 8 {
        return;
    }
    let step = ((sx1 - sx0) / 128).max(1);
    let ref_y1 = (edge_y as isize + dir * max_lines as isize) as usize;
    let ref_y2 = (edge_y as isize + dir * (max_lines as isize + 1)) as usize;

    let mut flat_xs = Vec::new();
    let mut x = sx0;
    while x < sx1 {
        let r1 = p.read_255(x, ref_y1);
        let r2 = p.read_255(x, ref_y2);
        if (r1 - r2).abs() <= 10.0 {
            flat_xs.push((x, 0.5 * (r1 + r2)));
        }
        x += step;
    }
    if flat_xs.len() < 8 {
        return;
    }
    *eligible += 1;

    for (d, vote_slot) in votes.iter_mut().enumerate().take(max_lines) {
        let y = (edge_y as isize + dir * d as isize) as usize;
        let mut dark_hits = 0usize;
        let mut bright_hits = 0usize;
        for &(xx, ref_val) in &flat_xs {
            let delta = p.read_255(xx, y) - ref_val;
            if delta < -6.0 {
                dark_hits += 1;
            } else if delta > 6.0 {
                bright_hits += 1;
            }
        }
        let thresh = (flat_xs.len() * 65) / 100;
        if dark_hits >= thresh || bright_hits >= thresh {
            *vote_slot += 1;
        }
    }
}

struct PlaneView<'a> {
    bytes: &'a [u8],
    stride: usize,
    sample_type: i32,
    bps: usize,
    scale: f64,
    is_float_chroma: bool,
}

impl<'a> PlaneView<'a> {
    fn from_frame(frame: &'a VsFrameRef, plane: usize) -> Option<Self> {
        let fmt = frame.format();
        let bytes = frame.plane_bytes(plane)?;
        let scale = if fmt.sampleType == ST_FLOAT {
            255.0
        } else {
            255.0 / ((1u64 << fmt.bitsPerSample.clamp(8, 16)) - 1) as f64
        };
        Some(Self {
            bytes,
            stride: frame.stride(plane),
            sample_type: fmt.sampleType,
            bps: fmt.bytesPerSample as usize,
            scale,
            is_float_chroma: plane > 0 && fmt.colorFamily == CF_YUV && fmt.sampleType == ST_FLOAT,
        })
    }

    #[inline]
    fn read_255(&self, x: usize, y: usize) -> f64 {
        let off = y * self.stride + x * self.bps;
        let raw = match (self.sample_type, self.bps) {
            (ST_INTEGER, 1) => self.bytes.get(off).copied().unwrap_or(0) as f64,
            (ST_INTEGER, 2) if off + 2 <= self.bytes.len() => {
                u16::from_le_bytes([self.bytes[off], self.bytes[off + 1]]) as f64
            }
            (ST_FLOAT, 2) if off + 2 <= self.bytes.len() => {
                let v = vsscope_vs_sys::f16_to_f64(u16::from_le_bytes([self.bytes[off], self.bytes[off + 1]]));
                if v.is_finite() {
                    let norm = if self.is_float_chroma { v + 0.5 } else { v };
                    norm.clamp(0.0, 1.0)
                } else {
                    0.0
                }
            }
            (ST_FLOAT, 4) if off + 4 <= self.bytes.len() => {
                let v = f32::from_le_bytes([
                    self.bytes[off],
                    self.bytes[off + 1],
                    self.bytes[off + 2],
                    self.bytes[off + 3],
                ]) as f64;
                if v.is_finite() {
                    let norm = if self.is_float_chroma { v + 0.5 } else { v };
                    norm.clamp(0.0, 1.0)
                } else {
                    0.0
                }
            }
            _ => 0.0,
        };
        raw * self.scale
    }
}
