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
            variable_crop: false,
            variable_crop_delta: 0,
            variable_crop_frames: Vec::new(),
            interlace_detected: false,
            interlace_recommendation: None,
            combing_score: 0.0,
            combing_frames: Vec::new(),
            aliasing_detected: false,
            aliasing_score: 0,
            aliasing_frames: Vec::new(),
        });
    }

    // Decode evenly spaced frames ONCE and reuse them for autocrop, variable-border, dirty-edge, combing, and staircase scans.
    let count = sample_count.clamp(4, 36).min(out.num_frames);
    let margin = (out.num_frames / 20).min(out.num_frames.saturating_sub(1) / 2);
    let span = out.num_frames.saturating_sub(1).saturating_sub(margin * 2);
    let mut frames: Vec<(u32, VsFrameRef)> = Vec::with_capacity(count as usize);
    for i in 0..count {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(VsError::EvalFailed("Operation cancelled".into()));
        }
        let frame_num = if count == 1 {
            margin + span / 2
        } else {
            margin + ((span as u64 * i as u64) / (count as u64 - 1)) as u32
        };
        frames.push((frame_num, session.get_frame(output_index, frame_num)?));
    }

    let crop_batch = autocrop::detect_auto_crop_and_variance_from_frames(&frames, out.subsampling_w, out.subsampling_h);
    let crop = crop_batch.crop;
    let max_lines = max_edge_lines.clamp(1, 6) as usize;
    let mut votes = [[0u32; 6]; 4];
    let mut eligible = [0u32; 4];
    // Track U (index 0) and V (index 1) separately so a dirty edge on a single chroma plane isn't diluted.
    let mut chroma_votes = [[[0u32; 6]; 4]; 2];
    let mut chroma_eligible = [[0u32; 4]; 2];
    let sub_w = out.subsampling_w.min(2) as usize;
    let sub_h = out.subsampling_h.min(2) as usize;
    let mut sampled_frames = 0u32;
    let mut field_tagged_frames = 0u32;
    let mut combed_hits: Vec<(f64, u32)> = Vec::new();
    let mut max_comb_pct = 0.0f64;
    let mut alias_hits: Vec<(u32, u32)> = Vec::new();
    let mut total_alias_tiles = 0u32;

    for (frame_num, frame) in &frames {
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

        // 0=Left, 1=Right, 2=Top, 3=Bottom (skip dirty-edge voting when aspect ratio varies across frames)
        if !crop_batch.variable_crop {
            analyze_vertical_side(&plane, x0, y0, y1, 1, max_lines, &mut votes[0], &mut eligible[0]);
            analyze_vertical_side(&plane, x1 - 1, y0, y1, -1, max_lines, &mut votes[1], &mut eligible[1]);
            analyze_horizontal_side(&plane, y0, x0, x1, 1, max_lines, &mut votes[2], &mut eligible[2]);
            analyze_horizontal_side(&plane, y1 - 1, x0, x1, -1, max_lines, &mut votes[3], &mut eligible[3]);
        }

        // Interlace / combing detection via _FieldBased tag + spatial alternating-scanline comb metric
        let field_based = frame.color_props().field_based.unwrap_or(0);
        if field_based > 0 {
            field_tagged_frames += 1;
        }
        let comb_pct = measure_frame_combing(&plane, x0, y0, x1, y1);
        if comb_pct > max_comb_pct {
            max_comb_pct = comb_pct;
        }
        let frame_combed = comb_pct >= 0.45;
        if frame_combed {
            combed_hits.push((comb_pct, *frame_num));
        }

        // Diagonal staircase / aliasing detection (only on non-interlaced frames)
        if field_based == 0 && !frame_combed {
            let tiles = count_staircase_tiles(&plane, x0, y0, x1, y1);
            if tiles >= 2 {
                total_alias_tiles = total_alias_tiles.saturating_add(tiles);
                alias_hits.push((tiles, *frame_num));
            }
        }

        // Also inspect U/V chroma planes (0 external dependencies) for chroma bleeding/dirty lines.
        let fmt = frame.format();
        if !crop_batch.variable_crop && fmt.colorFamily == CF_YUV && fmt.numPlanes >= 3 {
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
        let has_crop = crop.left > 0 || crop.right > 0 || crop.top > 0 || crop.bottom > 0;
        let summary = if has_crop {
            format!(
                "Crop L={} R={} T={} B={} · Active region too small for edge/combing/aliasing analysis",
                crop.left, crop.right, crop.top, crop.bottom
            )
        } else {
            "Clip too small to analyze".into()
        };
        return Ok(DirtyEdgeReport {
            crop,
            dirty_left: 0,
            dirty_right: 0,
            dirty_top: 0,
            dirty_bottom: 0,
            confidence: 0.0,
            sampled_frames: 0,
            summary,
            variable_crop: false,
            variable_crop_delta: 0,
            variable_crop_frames: Vec::new(),
            interlace_detected: false,
            interlace_recommendation: None,
            combing_score: 0.0,
            combing_frames: Vec::new(),
            aliasing_detected: false,
            aliasing_score: 0,
            aliasing_frames: Vec::new(),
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

    let interlace_detected = (field_tagged_frames * 2 >= sampled_frames && sampled_frames > 0)
        || combed_hits.len() >= 2
        || (combed_hits.len() == 1 && max_comb_pct >= 1.2);
    let fps = if out.fps_num > 0 && out.fps_den > 0 {
        out.fps_num as f64 / out.fps_den as f64
    } else {
        0.0
    };
    let interlace_recommendation = if interlace_detected {
        let is_ntsc_30 = (28.5..=30.5).contains(&fps);
        let mostly_progressive = combed_hits.len() * 10 <= (sampled_frames as usize) * 7;
        if is_ntsc_30 && mostly_progressive {
            Some("vivtc".to_string())
        } else {
            Some("bwdif".to_string())
        }
    } else {
        None
    };
    combed_hits.sort_by(|a, b| b.0.total_cmp(&a.0));
    let combing_frames: Vec<u32> = combed_hits.iter().take(5).map(|&(_, f)| f).collect();

    let aliasing_detected = !interlace_detected && (alias_hits.len() >= 2 || total_alias_tiles >= 6);
    alias_hits.sort_by_key(|a| std::cmp::Reverse(a.0));
    let aliasing_frames: Vec<u32> = alias_hits.iter().take(5).map(|&(_, f)| f).collect();

    Ok(DirtyEdgeReport {
        crop,
        dirty_left: dirty[0],
        dirty_right: dirty[1],
        dirty_top: dirty[2],
        dirty_bottom: dirty[3],
        confidence,
        sampled_frames,
        summary: format_summary_ex(
            crop,
            dirty[0],
            dirty[1],
            dirty[2],
            dirty[3],
            has_chroma_dirty,
            crop_batch.variable_crop,
            crop_batch.variable_crop_delta,
            interlace_detected,
            interlace_recommendation.as_deref(),
            aliasing_detected,
        ),
        variable_crop: crop_batch.variable_crop,
        variable_crop_delta: crop_batch.variable_crop_delta,
        variable_crop_frames: crop_batch.variable_crop_frames,
        interlace_detected,
        interlace_recommendation,
        combing_score: (max_comb_pct * 100.0).round() / 100.0,
        combing_frames,
        aliasing_detected,
        aliasing_score: total_alias_tiles,
        aliasing_frames,
    })
}

#[allow(clippy::too_many_arguments)]
fn format_summary_ex(
    crop: CropRect,
    dl: u32,
    dr: u32,
    dt: u32,
    db: u32,
    chroma: bool,
    variable_crop: bool,
    variable_delta: u32,
    interlace: bool,
    interlace_rec: Option<&str>,
    aliasing: bool,
) -> String {
    let mut parts = Vec::new();
    let has_crop = crop.left > 0 || crop.right > 0 || crop.top > 0 || crop.bottom > 0;
    let has_dirty = dl > 0 || dr > 0 || dt > 0 || db > 0;
    let tag = if chroma { " (incl. U/V)" } else { "" };
    if has_crop {
        parts.push(format!("Crop L={} R={} T={} B={}", crop.left, crop.right, crop.top, crop.bottom));
    }
    if variable_crop {
        parts.push(format!("Variable borders (Δ≥{variable_delta}px)"));
    }
    if has_dirty {
        parts.push(format!("Dirty edges{tag} L={dl} R={dr} T={dt} B={db}"));
    }
    if interlace {
        let rec = match interlace_rec {
            Some("vivtc") => "Recommended: IVTC (vivtc)",
            _ => "Recommended: Deinterlace (BWDIF/QTGMC)",
        };
        parts.push(format!("Combing/Interlaced ({rec})"));
    }
    if aliasing {
        parts.push("Aliasing detected (Recommended: AA)".into());
    }
    if parts.is_empty() {
        "No black bars, dirty edges, combing, or aliasing detected".into()
    } else {
        parts.join(" · ")
    }
}

/// Measures alternating-scanline combing percentage (0..100) inside the active luma region.
fn measure_frame_combing(p: &PlaneView<'_>, x0: usize, y0: usize, x1: usize, y1: usize) -> f64 {
    if x1 <= x0 + 8 || y1 <= y0 + 8 {
        return 0.0;
    }
    let mut combed = 0u64;
    let mut total = 0u64;
    let mut y = y0 + 2;
    while y + 2 < y1 {
        let mut x = x0 + 2;
        while x + 2 < x1 {
            let prev = p.read_255(x, y - 1);
            let cur = p.read_255(x, y);
            let next = p.read_255(x, y + 1);
            let d_up = cur - prev;
            let d_dn = cur - next;
            if d_up * d_dn > 0.0 {
                let comb = d_up.abs().min(d_dn.abs());
                let skip = (next - prev).abs();
                if comb >= 18.0 && comb > skip * 1.4 + 6.0 {
                    combed += 1;
                }
            }
            total += 1;
            x += 2;
        }
        y += 2;
    }
    if total == 0 {
        0.0
    } else {
        (combed as f64 * 100.0) / total as f64
    }
}

/// Detects diagonal stair-stepping/aliasing across 24×24 luma tiles in horizontal and vertical orientations.
fn count_staircase_tiles(p: &PlaneView<'_>, x0: usize, y0: usize, x1: usize, y1: usize) -> u32 {
    const SIZE: usize = 24;
    let active_w = x1.saturating_sub(x0);
    let active_h = y1.saturating_sub(y0);
    if active_w < SIZE || active_h < SIZE {
        return 0;
    }
    let n_rows = (active_h / SIZE).clamp(1, 18);
    let n_cols = (active_w / SIZE).clamp(1, 30);
    let mut count = 0u32;
    let mut tile = [[0.0f64; SIZE]; SIZE];

    for ri in 0..n_rows {
        let ty = y0 + if n_rows == 1 { 0 } else { (active_h - SIZE) * ri / (n_rows - 1) };
        for ci in 0..n_cols {
            let tx = x0 + if n_cols == 1 { 0 } else { (active_w - SIZE) * ci / (n_cols - 1) };
            for (dy, row) in tile.iter_mut().enumerate() {
                for (dx, slot) in row.iter_mut().enumerate() {
                    *slot = p.read_255(tx + dx, ty + dy) / 255.0;
                }
            }
            if is_staircase_tile(&tile, false) {
                count += 1;
            }
            if is_staircase_tile(&tile, true) {
                count += 1;
            }
        }
    }
    count
}

fn is_staircase_tile(tile: &[[f64; 24]; 24], transpose: bool) -> bool {
    const ROWS: usize = 18; // indices 3..21
    let mut peaks = [0usize; ROWS];
    let mut peak_vals = [0.0f64; ROWS];
    let mut adj_vals = [0.0f64; ROWS];

    for r in 0..ROWS {
        let idx = r + 3;
        let mut best_col = 0usize;
        let mut best_abs = -1.0f64;
        let mut best_grad = 0.0f64;
        let mut grads = [0.0f64; 23];
        for (c, g_slot) in grads.iter_mut().enumerate() {
            let a = if transpose { tile[c][idx] } else { tile[idx][c] };
            let b = if transpose { tile[c + 1][idx] } else { tile[idx][c + 1] };
            let g = b - a;
            *g_slot = g;
            let ag = g.abs();
            if ag > best_abs {
                best_abs = ag;
                best_col = c;
                best_grad = g;
            }
        }
        peaks[r] = best_col;
        peak_vals[r] = best_grad;
        let left_adj = grads[best_col.saturating_sub(1)].abs();
        let right_adj = grads[(best_col + 1).min(22)].abs();
        adj_vals[r] = left_adj + right_adj;
    }

    let mut sorted_pv = peak_vals;
    sorted_pv.sort_by(|a, b| a.total_cmp(b));
    let median_pv = 0.5 * (sorted_pv[ROWS / 2 - 1] + sorted_pv[ROWS / 2]);
    let sign = if median_pv > 0.0 {
        1.0
    } else if median_pv < 0.0 {
        -1.0
    } else {
        return false;
    };

    let mut sharp_count = 0usize;
    for r in 0..ROWS {
        if peak_vals[r] * sign > 0.12 && adj_vals[r] < peak_vals[r].abs() * 0.38 {
            sharp_count += 1;
        }
    }
    if sharp_count < 15 {
        return false;
    }

    let diff_end = peaks[ROWS - 1] as isize - peaks[0] as isize;
    let travel = diff_end.unsigned_abs();
    if !(4..=13).contains(&travel) {
        return false;
    }
    let dir = if diff_end > 0 { 1isize } else { -1isize };
    let mut zero_or_one = 0usize;
    let mut ones = 0usize;
    let mut max_step = isize::MIN;
    for r in 0..(ROWS - 1) {
        let step = (peaks[r + 1] as isize - peaks[r] as isize) * dir;
        if step > max_step {
            max_step = step;
        }
        if step == 0 || step == 1 {
            zero_or_one += 1;
        }
        if step == 1 {
            ones += 1;
        }
    }
    zero_or_one >= 16 && max_step <= 2 && (ones as f64) >= (travel as f64) * 0.65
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

#[cfg(test)]
mod tests {
    use super::*;

    fn gray8_plane(bytes: &[u8], stride: usize) -> PlaneView<'_> {
        PlaneView {
            bytes,
            stride,
            sample_type: ST_INTEGER,
            bps: 1,
            scale: 1.0,
            is_float_chroma: false,
        }
    }

    #[test]
    fn combing_detector_separates_interlaced_from_progressive() {
        let (w, h) = (64usize, 64usize);
        let mut progressive = vec![0u8; w * h];
        let mut combed = vec![0u8; w * h];
        for y in 0..h {
            for x in 0..w {
                progressive[y * w + x] = ((x + y) * 2).min(255) as u8;
                combed[y * w + x] = if y % 2 == 0 { 220 } else { 30 };
            }
        }
        let p_score = measure_frame_combing(&gray8_plane(&progressive, w), 0, 0, w, h);
        let c_score = measure_frame_combing(&gray8_plane(&combed, w), 0, 0, w, h);
        assert!(p_score < 0.1, "expected near-zero combing on progressive, got {p_score}");
        assert!(c_score > 50.0, "expected high combing on alternating scanlines, got {c_score}");
    }

    #[test]
    fn staircase_detector_identifies_jagged_diagonal_edge() {
        let mut tile = [[0.0f64; 24]; 24];
        for (r, row) in tile.iter_mut().enumerate() {
            // Sharp 1-pixel staircase stepping right every 2 rows
            let edge = 5 + r / 2;
            for (c, slot) in row.iter_mut().enumerate() {
                *slot = if c > edge { 0.85 } else { 0.10 };
            }
        }
        assert!(is_staircase_tile(&tile, false));

        let mut flat = [[0.5f64; 24]; 24];
        for (r, row) in flat.iter_mut().enumerate() {
            for (c, slot) in row.iter_mut().enumerate() {
                *slot = (r + c) as f64 / 48.0;
            }
        }
        assert!(!is_staircase_tile(&flat, false));
    }
}
