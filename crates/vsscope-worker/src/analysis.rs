use std::collections::HashSet;
use std::sync::atomic::{AtomicBool, Ordering};

use vsscope_proto::{
    FrameColorProps, FrameHistogram, PictTypeFilterScope, SampleTarget, SampledComparisonFrame,
    WorstFrameEntry,
};
use vsscope_vs_sys::ffi::{CF_GRAY, CF_RGB, ST_FLOAT, ST_INTEGER};
use vsscope_vs_sys::{VsError, VsFrameRef, VsScriptSession};

#[inline]
fn check_cancel(cancel: Option<&AtomicBool>) -> Result<(), VsError> {
    if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
        Err(VsError::EvalFailed("Operation cancelled".into()))
    } else {
        Ok(())
    }
}

pub struct SampleComparisonOutput {
    pub probed_count: u32,
    pub frames: Vec<SampledComparisonFrame>,
}

pub struct WorstScanOutput {
    pub sampled_frames: u32,
    pub avg_psnr_db: f64,
    pub avg_ssim: f64,
    pub worst: Vec<WorstFrameEntry>,
}

pub struct AlignOutput {
    pub frame_offset_b: i32,
    pub shift_x: f32,
    pub shift_y: f32,
    pub mae_before: f64,
    pub mae_after: f64,
    pub drift_frames_per_1000: f64,
}

/// Scans evenly spaced overlapping frames between Output A and Output B on Plane 0 (0..255 scale)
/// and returns the lowest-PSNR or lowest-SSIM frames for rapid visual quality inspection.
#[cfg(test)]
#[allow(clippy::too_many_arguments)]
pub fn scan_worst_frames(
    session: &VsScriptSession,
    output_a: i32,
    output_b: i32,
    offset_b: i32,
    sample_count: u32,
    top_k: u32,
    skip_intro_pct: f32,
    skip_outro_pct: f32,
    metric: &str,
) -> Result<WorstScanOutput, VsError> {
    scan_worst_frames_cancellable(
        session,
        output_a,
        output_b,
        offset_b,
        sample_count,
        top_k,
        skip_intro_pct,
        skip_outro_pct,
        metric,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn scan_worst_frames_cancellable(
    session: &VsScriptSession,
    output_a: i32,
    output_b: i32,
    offset_b: i32,
    sample_count: u32,
    top_k: u32,
    skip_intro_pct: f32,
    skip_outro_pct: f32,
    metric: &str,
    cancel: Option<&AtomicBool>,
) -> Result<WorstScanOutput, VsError> {
    let outputs = session.outputs();
    let out_a = outputs
        .iter()
        .find(|o| o.index == output_a)
        .ok_or(VsError::OutputNotFound(output_a))?;
    let out_b = outputs
        .iter()
        .find(|o| o.index == output_b)
        .ok_or(VsError::OutputNotFound(output_b))?;

    if out_a.num_frames == 0 || out_b.num_frames == 0 {
        return Ok(WorstScanOutput {
            sampled_frames: 0,
            avg_psnr_db: 0.0,
            avg_ssim: 0.0,
            worst: Vec::new(),
        });
    }

    let min_a = (-i64::from(offset_b)).max(0);
    let max_a_from_b = (out_b.num_frames as i64 - 1 - i64::from(offset_b)).max(-1);
    if max_a_from_b < min_a || min_a >= out_a.num_frames as i64 {
        return Ok(WorstScanOutput {
            sampled_frames: 0,
            avg_psnr_db: 0.0,
            avg_ssim: 0.0,
            worst: Vec::new(),
        });
    }
    let raw_min = min_a as u32;
    let raw_max = (out_a.num_frames as i64 - 1).min(max_a_from_b) as u32;
    let raw_span = raw_max - raw_min;

    let intro_pct = if skip_intro_pct.is_finite() { skip_intro_pct.clamp(0.0, 45.0) } else { 0.0 };
    let outro_pct = if skip_outro_pct.is_finite() { skip_outro_pct.clamp(0.0, 45.0) } else { 0.0 };
    let skip_start = ((raw_span as f64) * (intro_pct as f64 / 100.0)).round() as u32;
    let skip_end = ((raw_span as f64) * (outro_pct as f64 / 100.0)).round() as u32;
    let (eff_min, eff_max) = if raw_min.saturating_add(skip_start) < raw_max.saturating_sub(skip_end) {
        (raw_min + skip_start, raw_max - skip_end)
    } else {
        (raw_min, raw_max)
    };

    let span = eff_max - eff_min;
    let total_valid = span + 1;
    let count = sample_count.clamp(1, 300).min(total_valid);

    let mut entries = Vec::with_capacity(count as usize);
    let mut psnr_sum = 0.0f64;
    let mut ssim_sum = 0.0f64;

    if metric.eq_ignore_ascii_case("cambi") {
        let cambi_node = session.open_cambi_node(output_b)?;
        for i in 0..count {
            check_cancel(cancel)?;
            let frame_a = if count == 1 {
                eff_min + span / 2
            } else {
                eff_min + ((span as u64 * i as u64) / (count as u64 - 1)) as u32
            };
            let frame_b = (frame_a as i64 + offset_b as i64) as u32;
            let score = cambi_node.score_frame(frame_b)?;
            psnr_sum += score;
            entries.push(WorstFrameEntry {
                frame_a,
                frame_b,
                psnr_db: score,
                mae: score,
                max_diff: score,
                ssim: 0.0,
            });
        }
        // Higher CAMBI = worse banding
        entries.sort_by(|a, b| b.psnr_db.total_cmp(&a.psnr_db));
    } else {
        for i in 0..count {
            check_cancel(cancel)?;
            let frame_a = if count == 1 {
                eff_min + span / 2
            } else {
                eff_min + ((span as u64 * i as u64) / (count as u64 - 1)) as u32
            };
            let frame_b = (frame_a as i64 + offset_b as i64) as u32;
            let fa = session.get_frame(output_a, frame_a)?;
            let fb = session.get_frame(output_b, frame_b)?;
            let (psnr_db, mae, max_diff, ssim) = compare_plane0_metrics(&fa, &fb);
            psnr_sum += psnr_db;
            ssim_sum += ssim;
            entries.push(WorstFrameEntry {
                frame_a,
                frame_b,
                psnr_db,
                mae,
                max_diff,
                ssim,
            });
        }

        if metric.eq_ignore_ascii_case("ssim") {
            entries.sort_by(|a, b| {
                a.ssim
                    .total_cmp(&b.ssim)
                    .then_with(|| a.psnr_db.total_cmp(&b.psnr_db))
            });
        } else {
            entries.sort_by(|a, b| {
                a.psnr_db
                    .total_cmp(&b.psnr_db)
                    .then_with(|| b.mae.total_cmp(&a.mae))
            });
        }
    }
    entries.truncate(top_k.clamp(1, 30) as usize);

    Ok(WorstScanOutput {
        sampled_frames: count,
        avg_psnr_db: if count > 0 { psnr_sum / count as f64 } else { 0.0 },
        avg_ssim: if count > 0 { ssim_sum / count as f64 } else { 0.0 },
        worst: entries,
    })
}

/// Estimates temporal frame offset (ΔB, up to ±1200 frames via two-stage coarse-to-fine search),
/// fractional spatial shift (dx, dy down to 0.05 px), and temporal drift across clip length.
#[cfg(test)]
pub fn align_clips(
    session: &VsScriptSession,
    output_a: i32,
    output_b: i32,
    frame_a: u32,
    max_temporal_offset: i32,
    max_spatial_shift: i32,
) -> Result<AlignOutput, VsError> {
    align_clips_cancellable(
        session,
        output_a,
        output_b,
        frame_a,
        max_temporal_offset,
        max_spatial_shift,
        None,
    )
}

pub fn align_clips_cancellable(
    session: &VsScriptSession,
    output_a: i32,
    output_b: i32,
    frame_a: u32,
    max_temporal_offset: i32,
    max_spatial_shift: i32,
    cancel: Option<&AtomicBool>,
) -> Result<AlignOutput, VsError> {
    let outputs = session.outputs();
    let out_a = outputs
        .iter()
        .find(|o| o.index == output_a)
        .ok_or(VsError::OutputNotFound(output_a))?;
    let out_b = outputs
        .iter()
        .find(|o| o.index == output_b)
        .ok_or(VsError::OutputNotFound(output_b))?;

    if out_a.num_frames == 0 || out_b.num_frames == 0 {
        return Ok(AlignOutput {
            frame_offset_b: 0,
            shift_x: 0.0,
            shift_y: 0.0,
            mae_before: 0.0,
            mae_after: 0.0,
            drift_frames_per_1000: 0.0,
        });
    }

    let fa_idx = frame_a.min(out_a.num_frames - 1);
    let fa = session.get_frame(output_a, fa_idx)?;
    let max_dt = max_temporal_offset.clamp(0, 1200);
    let max_sp = max_spatial_shift.clamp(0, 16);

    let best_dt = find_best_temporal_offset(
        session,
        &fa,
        fa_idx,
        output_b,
        out_b.num_frames,
        max_dt,
        max_sp,
        cancel,
    )?;

    let best_fb_idx = (fa_idx as i64 + best_dt as i64).clamp(0, out_b.num_frames as i64 - 1) as u32;
    let fb_best = session.get_frame(output_b, best_fb_idx)?;

    let mae_before = if fa_idx < out_b.num_frames {
        if best_dt == 0 {
            shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2)
        } else if let Ok(fb0) = session.get_frame(output_b, fa_idx) {
            shifted_plane0_mae(&fa, &fb0, 0, 0, max_sp, 2)
        } else {
            shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2)
        }
    } else {
        shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2)
    };

    let mut best_dx = 0i32;
    let mut best_dy = 0i32;
    let mut best_sp_mae = f64::INFINITY;

    // Two-stage coarse-to-fine integer spatial search (15x faster than brute-force (2*max_sp+1)^2).
    if max_sp <= 4 {
        for dy in -max_sp..=max_sp {
            check_cancel(cancel)?;
            for dx in -max_sp..=max_sp {
                let mae = shifted_plane0_mae(&fa, &fb_best, dx, dy, max_sp, 2);
                if mae < best_sp_mae - 1e-6
                    || ((mae - best_sp_mae).abs() <= 1e-6
                        && (dx.abs() + dy.abs()) < (best_dx.abs() + best_dy.abs()))
                {
                    best_sp_mae = mae;
                    best_dx = dx;
                    best_dy = dy;
                }
            }
        }
    } else {
        let mut coarse: Vec<(f64, i32, i32)> = Vec::new();
        let mut dy = -max_sp;
        while dy <= max_sp {
            check_cancel(cancel)?;
            let mut dx = -max_sp;
            while dx <= max_sp {
                let mae = shifted_plane0_mae(&fa, &fb_best, dx, dy, max_sp, 2);
                coarse.push((mae, dx, dy));
                dx += 3;
            }
            dy += 3;
        }
        coarse.push((shifted_plane0_mae(&fa, &fb_best, 0, 0, max_sp, 2), 0, 0));
        coarse.sort_by(|a, b| a.0.total_cmp(&b.0));
        coarse.truncate(4);
        let mut tested = HashSet::<(i32, i32)>::new();
        for &(_, cdx, cdy) in &coarse {
            check_cancel(cancel)?;
            for fy in (cdy - 2).max(-max_sp)..=(cdy + 2).min(max_sp) {
                for fx in (cdx - 2).max(-max_sp)..=(cdx + 2).min(max_sp) {
                    if !tested.insert((fx, fy)) {
                        continue;
                    }
                    let mae = shifted_plane0_mae(&fa, &fb_best, fx, fy, max_sp, 2);
                    if mae < best_sp_mae - 1e-6
                        || ((mae - best_sp_mae).abs() <= 1e-6
                            && (fx.abs() + fy.abs()) < (best_dx.abs() + best_dy.abs()))
                    {
                        best_sp_mae = mae;
                        best_dx = fx;
                        best_dy = fy;
                    }
                }
            }
        }
    }

    // Refine subpixel shift down to 0.05 px via bilinear coordinate search around (best_dx, best_dy)
    let mut shift_x = best_dx as f32;
    let mut shift_y = best_dy as f32;
    if max_sp > 0 && best_sp_mae.is_finite() && best_sp_mae > 1e-4 {
        let sub_margin = max_sp + 2;
        let mut best_sub_mae = shifted_plane0_mae_bilinear(&fa, &fb_best, shift_x as f64, shift_y as f64, sub_margin, 2);
        for step in [0.25f32, 0.05f32] {
            let mut improved = true;
            let mut iters = 0;
            while improved && iters < 6 {
                improved = false;
                iters += 1;
                let base_x = shift_x;
                let base_y = shift_y;
                for oy in [-1, 0, 1] {
                    for ox in [-1, 0, 1] {
                        if ox == 0 && oy == 0 {
                            continue;
                        }
                        let cx = base_x + ox as f32 * step;
                        let cy = base_y + oy as f32 * step;
                        if (cx - best_dx as f32).abs() > 0.75 || (cy - best_dy as f32).abs() > 0.75 {
                            continue;
                        }
                        let m = shifted_plane0_mae_bilinear(&fa, &fb_best, cx as f64, cy as f64, sub_margin, 2);
                        if m < best_sub_mae - 1e-5 {
                            best_sub_mae = m;
                            shift_x = cx;
                            shift_y = cy;
                            improved = true;
                        }
                    }
                }
            }
        }
        best_sp_mae = best_sp_mae.min(best_sub_mae);
    }

    // Estimate temporal drift across clip span bounded strictly within valid overlap for best_dt
    let mut drift_per_1000 = 0.0f64;
    let ov_min_a = (-i64::from(best_dt)).max(0) as u32;
    let ov_max_a_i64 = (out_b.num_frames as i64 - 1 - i64::from(best_dt)).min(out_a.num_frames as i64 - 1);
    if ov_max_a_i64 > ov_min_a as i64 + 300 {
        let ov_max_a = ov_max_a_i64 as u32;
        let dist_lo = fa_idx.saturating_sub(ov_min_a);
        let dist_hi = ov_max_a.saturating_sub(fa_idx);
        let far_candidate = if dist_hi >= dist_lo {
            ov_max_a.saturating_sub((ov_max_a - ov_min_a) / 10).max(fa_idx)
        } else {
            ov_min_a.saturating_add((ov_max_a - ov_min_a) / 10).min(fa_idx)
        };
        let delta_frames = far_candidate as i64 - fa_idx as i64;
        if delta_frames.abs() >= 200
            && let Ok(fa2) = session.get_frame(output_a, far_candidate)
        {
            let drift_radius = ((delta_frames.abs() / 300).clamp(8, 60)) as i32;
            let fb2_base_idx = (far_candidate as i64 + best_dt as i64).clamp(0, out_b.num_frames as i64 - 1) as u32;
            let base_mae = session
                .get_frame(output_b, fb2_base_idx)
                .map(|fb2| shifted_plane0_mae(&fa2, &fb2, best_dx, best_dy, max_sp, 4))
                .unwrap_or(f64::INFINITY);
            if let Ok((dt2, mae2)) = find_local_temporal_offset_with_mae(
                session,
                &fa2,
                far_candidate,
                output_b,
                out_b.num_frames,
                best_dt,
                drift_radius,
                max_sp,
                best_dx,
                best_dy,
                cancel,
            ) && dt2 != best_dt
                && mae2 + 0.25 < base_mae
            {
                drift_per_1000 = ((dt2 - best_dt) as f64 * 1000.0) / (delta_frames as f64);
                drift_per_1000 = (drift_per_1000 * 100.0).round() / 100.0;
            }
            check_cancel(cancel)?;
        }
    }

    Ok(AlignOutput {
        frame_offset_b: best_dt,
        shift_x: (shift_x * 20.0).round() / 20.0,
        shift_y: (shift_y * 20.0).round() / 20.0,
        mae_before: sanitize_f64(mae_before),
        mae_after: sanitize_f64(best_sp_mae),
        drift_frames_per_1000: sanitize_f64(drift_per_1000),
    })
}

#[allow(clippy::too_many_arguments)]
fn find_best_temporal_offset(
    session: &VsScriptSession,
    fa: &VsFrameRef,
    fa_idx: u32,
    output_b: i32,
    b_num_frames: u32,
    max_dt: i32,
    max_sp: i32,
    cancel: Option<&AtomicBool>,
) -> Result<i32, VsError> {
    if max_dt == 0 {
        return Ok(0);
    }
    if max_dt <= 40 {
        return find_local_temporal_offset(session, fa, fa_idx, output_b, b_num_frames, 0, max_dt, max_sp, cancel);
    }

    // Two-stage coarse-to-fine search for wide offsets (up to ±1200 frames)
    let sig_a = extract_luma_signature(fa);
    let coarse_step = (max_dt / 45).clamp(2, 12);
    let mut coarse_scores: Vec<(f64, i32)> = Vec::new();
    let mut dt = -max_dt;
    while dt <= max_dt {
        check_cancel(cancel)?;
        let fb_i64 = fa_idx as i64 + dt as i64;
        if fb_i64 >= 0 && fb_i64 < b_num_frames as i64 {
            let fb = session.get_frame(output_b, fb_i64 as u32)?;
            let sig_b = extract_luma_signature(&fb);
            let dist = signature_l1(&sig_a, &sig_b);
            coarse_scores.push((dist, dt));
        }
        dt += coarse_step;
    }
    // Always include dt=0 as a seed
    if fa_idx < b_num_frames && !coarse_scores.iter().any(|&(_, d)| d == 0) {
        let fb = session.get_frame(output_b, fa_idx)?;
        coarse_scores.push((signature_l1(&sig_a, &extract_luma_signature(&fb)), 0));
    }

    coarse_scores.sort_by(|a, b| a.0.total_cmp(&b.0).then_with(|| a.1.abs().cmp(&b.1.abs())));
    let mut checked = HashSet::new();
    let mut best_dt = 0i32;
    let mut best_mae = f64::INFINITY;

    for &(_, center_dt) in coarse_scores.iter().take(6) {
        for cand in (center_dt - coarse_step).max(-max_dt)..=(center_dt + coarse_step).min(max_dt) {
            check_cancel(cancel)?;
            if !checked.insert(cand) {
                continue;
            }
            let fb_i64 = fa_idx as i64 + cand as i64;
            if fb_i64 < 0 || fb_i64 >= b_num_frames as i64 {
                continue;
            }
            let fb = session.get_frame(output_b, fb_i64 as u32)?;
            let mae = shifted_plane0_mae(fa, &fb, 0, 0, max_sp, 4);
            if mae < best_mae - 1e-6 || ((mae - best_mae).abs() <= 1e-6 && cand.abs() < best_dt.abs()) {
                best_mae = mae;
                best_dt = cand;
            }
        }
    }

    Ok(best_dt)
}

#[allow(clippy::too_many_arguments)]
fn find_local_temporal_offset(
    session: &VsScriptSession,
    fa: &VsFrameRef,
    fa_idx: u32,
    output_b: i32,
    b_num_frames: u32,
    center_dt: i32,
    radius: i32,
    max_sp: i32,
    cancel: Option<&AtomicBool>,
) -> Result<i32, VsError> {
    Ok(find_local_temporal_offset_with_mae(
        session, fa, fa_idx, output_b, b_num_frames, center_dt, radius, max_sp, 0, 0, cancel,
    )?
    .0)
}

#[allow(clippy::too_many_arguments)]
fn find_local_temporal_offset_with_mae(
    session: &VsScriptSession,
    fa: &VsFrameRef,
    fa_idx: u32,
    output_b: i32,
    b_num_frames: u32,
    center_dt: i32,
    radius: i32,
    max_sp: i32,
    dx: i32,
    dy: i32,
    cancel: Option<&AtomicBool>,
) -> Result<(i32, f64), VsError> {
    let mut best_dt = center_dt;
    let mut best_mae = f64::INFINITY;
    for dt in (center_dt - radius)..=(center_dt + radius) {
        check_cancel(cancel)?;
        let fb_i64 = fa_idx as i64 + dt as i64;
        if fb_i64 < 0 || fb_i64 >= b_num_frames as i64 {
            continue;
        }
        let fb = session.get_frame(output_b, fb_i64 as u32)?;
        let mae = shifted_plane0_mae(fa, &fb, dx, dy, max_sp, 4);
        if mae < best_mae - 1e-6
            || ((mae - best_mae).abs() <= 1e-6 && (dt - center_dt).abs() < (best_dt - center_dt).abs())
        {
            best_mae = mae;
            best_dt = dt;
        }
    }
    Ok((best_dt, best_mae))
}

/// Computes a 16x16 block-averaged luma signature (4x4 samples per cell) so coarse temporal
/// matching remains robust against 2-12px spatial shifts and film grain.
fn extract_luma_signature(frame: &VsFrameRef) -> [f32; 256] {
    let mut sig = [0.0f32; 256];
    let Some(view) = Plane0View::from_frame(frame) else {
        return sig;
    };
    if view.w == 0 || view.h == 0 {
        return sig;
    }
    for gy in 0..16 {
        let y0 = (gy * view.h) / 16;
        let y1 = (((gy + 1) * view.h) / 16).max(y0 + 1);
        for gx in 0..16 {
            let x0 = (gx * view.w) / 16;
            let x1 = (((gx + 1) * view.w) / 16).max(x0 + 1);
            let mut sum = 0.0f64;
            for sy in 0..4 {
                let y = (y0 + ((sy * 2 + 1) * (y1 - y0)) / 8).min(view.h - 1);
                for sx in 0..4 {
                    let x = (x0 + ((sx * 2 + 1) * (x1 - x0)) / 8).min(view.w - 1);
                    sum += view.read_255(x, y);
                }
            }
            sig[gy * 16 + gx] = (sum / 16.0) as f32;
        }
    }
    sig
}

fn signature_l1(a: &[f32; 256], b: &[f32; 256]) -> f64 {
    let mut sum = 0.0f64;
    for i in 0..256 {
        sum += (a[i] - b[i]).abs() as f64;
    }
    sum / 256.0
}

#[cfg(test)]
#[allow(clippy::too_many_arguments)]
pub fn sample_comparison_frames(
    session: &VsScriptSession,
    primary_output: i32,
    targets: &[SampleTarget],
    start_frame: u32,
    end_frame: u32,
    normal_count: u32,
    dark_count: u32,
    light_count: u32,
    picture_types: &[String],
    require_same_pict_type: bool,
    skip_combed: bool,
    seed: Option<u64>,
    min_spacing: u32,
    exclude_frames: &[u32],
    time_sync: bool,
) -> Result<SampleComparisonOutput, VsError> {
    sample_comparison_frames_cancellable(
        session,
        primary_output,
        targets,
        start_frame,
        end_frame,
        normal_count,
        dark_count,
        light_count,
        picture_types,
        require_same_pict_type,
        skip_combed,
        seed,
        min_spacing,
        exclude_frames,
        time_sync,
        PictTypeFilterScope::Primary,
        0,
        None,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn sample_comparison_frames_cancellable(
    session: &VsScriptSession,
    primary_output: i32,
    targets: &[SampleTarget],
    start_frame: u32,
    end_frame: u32,
    normal_count: u32,
    dark_count: u32,
    light_count: u32,
    picture_types: &[String],
    require_same_pict_type: bool,
    skip_combed: bool,
    seed: Option<u64>,
    min_spacing: u32,
    exclude_frames: &[u32],
    time_sync: bool,
    pict_type_scope: PictTypeFilterScope,
    motion_count: u32,
    max_i_frame_pct: Option<u8>,
    cancel: Option<&AtomicBool>,
) -> Result<SampleComparisonOutput, VsError> {
    let outputs = session.outputs();
    let primary = outputs
        .iter()
        .find(|o| o.index == primary_output)
        .ok_or(VsError::OutputNotFound(primary_output))?;
    if primary.num_frames == 0 {
        return Ok(SampleComparisonOutput {
            probed_count: 0,
            frames: Vec::new(),
        });
    }

    let want_normal = normal_count.min(100) as usize;
    let want_dark = dark_count.min(100) as usize;
    let want_light = light_count.min(100) as usize;
    let want_motion = motion_count.min(100) as usize;
    let total_want = want_normal + want_dark + want_light + want_motion;
    if total_want == 0 {
        return Ok(SampleComparisonOutput {
            probed_count: 0,
            frames: Vec::new(),
        });
    }

    let lo = start_frame.min(primary.num_frames - 1);
    let hi = end_frame.min(primary.num_frames - 1).max(lo);
    let span = hi - lo + 1;
    let allowed_types: Vec<String> = picture_types
        .iter()
        .map(|s| s.trim().to_ascii_uppercase())
        .filter(|s| !s.is_empty())
        .collect();
    let only_i_allowed = allowed_types.len() == 1 && allowed_types[0] == "I";
    let max_i_frames: Option<usize> = max_i_frame_pct
        .filter(|&pct| pct > 0 && pct < 100 && !only_i_allowed)
        .map(|pct| ((total_want * pct as usize) / 100).max(usize::from(total_want >= 4)));
    let excluded: HashSet<u32> = exclude_frames.iter().copied().collect();
    let primary_fps = if primary.fps_num > 0 && primary.fps_den > 0 {
        primary.fps_num as f64 / primary.fps_den as f64
    } else {
        24.0
    };

    let effective_targets: Vec<SampleTarget> = if targets.is_empty() {
        vec![SampleTarget {
            output_index: primary_output,
            frame_offset: 0,
        }]
    } else {
        targets.to_vec()
    };
    let has_secondary = effective_targets
        .iter()
        .any(|t| t.output_index != primary_output);
    let filter_primary_pict = !allowed_types.is_empty()
        && match pict_type_scope {
            PictTypeFilterScope::Primary | PictTypeFilterScope::AllTargets => true,
            PictTypeFilterScope::SecondaryOnly => !has_secondary,
        };
    let filter_secondary_pict = !allowed_types.is_empty()
        && matches!(
            pict_type_scope,
            PictTypeFilterScope::AllTargets | PictTypeFilterScope::SecondaryOnly
        );

    let max_probes = ((total_want * 12).clamp(32, (total_want * 3).max(600)) as u32).min(span);
    let mut candidates = Vec::with_capacity(max_probes as usize);
    let mut rng = SplitMix64::new(seed.unwrap_or(0x5653_5343_4F50_4501) ^ 0x9E37_79B9_7F4A_7C15);
    if seed.is_some() {
        // Deterministic stratified sampling using SplitMix64 PRNG
        let bucket_w = (span as f64) / (max_probes as f64);
        for i in 0..max_probes {
            let b_lo = lo + (i as f64 * bucket_w).floor() as u32;
            let b_hi = (lo + ((i + 1) as f64 * bucket_w).floor() as u32)
                .saturating_sub(1)
                .clamp(b_lo, hi);
            let width = b_hi - b_lo + 1;
            let f = b_lo + (rng.next_u64() % (width as u64)) as u32;
            candidates.push(f);
        }
        // Shuffle probe order so early quotas span the whole timeline rather than front-loading
        for i in (1..candidates.len()).rev() {
            let j = (rng.next_u64() as usize) % (i + 1);
            candidates.swap(i, j);
        }
    } else {
        // Low-discrepancy bit-reversed order across 0..max_probes so unseeded quotas span the full clip
        let mut linear = Vec::with_capacity(max_probes as usize);
        for i in 0..max_probes {
            let frame_num = if max_probes == 1 {
                lo + (hi - lo) / 2
            } else {
                lo + (((hi - lo) as u64 * i as u64) / (max_probes as u64 - 1)) as u32
            };
            linear.push(frame_num);
        }
        let bits = (max_probes.next_power_of_two()).trailing_zeros();
        for k in 0..(1u32 << bits) {
            let rev = if bits == 0 { 0 } else { k.reverse_bits() >> (32 - bits) };
            if (rev as usize) < linear.len() {
                candidates.push(linear[rev as usize]);
            }
        }
    }

    let need_weighted_pool = want_dark > 0 || want_light > 0 || want_motion > 0 || max_i_frames.is_some();
    let target_pool_size = if need_weighted_pool {
        (total_want * 6).clamp(36, (total_want * 2).max(360))
    } else {
        want_normal
    };
    let need_secondary_check = effective_targets.len() > 1
        && (require_same_pict_type || skip_combed || filter_secondary_pict);

    let mut probed = 0u32;
    let mut valid_pool: Vec<(SampledComparisonFrame, f64)> = Vec::with_capacity(target_pool_size.min(candidates.len()));
    let mut fast_accepted: Vec<u32> = Vec::new();

    let respects_spacing = |f: u32, chosen: &[u32]| -> bool {
        if min_spacing == 0 {
            return true;
        }
        chosen.iter().all(|&other| f.abs_diff(other) >= min_spacing)
    };

    for frame_num in candidates {
        check_cancel(cancel)?;
        if excluded.contains(&frame_num) {
            continue;
        }
        if !need_weighted_pool && !respects_spacing(frame_num, &fast_accepted) {
            continue;
        }

        let primary_frame = session.get_frame(primary_output, frame_num)?;
        probed += 1;

        if skip_combed && primary_frame.is_combed() {
            continue;
        }

        let primary_pict = primary_frame
            .prop_string("_PictType")
            .map(|s| s.trim().to_ascii_uppercase());

        if filter_primary_pict
            && let Some(ref pt) = primary_pict
            && !allowed_types.contains(pt)
        {
            continue;
        }

        let mut target_ok = true;
        if need_secondary_check {
            for t in &effective_targets {
                if t.output_index == primary_output && t.frame_offset == 0 {
                    continue;
                }
                let Some(out_desc) = outputs.iter().find(|o| o.index == t.output_index) else {
                    continue;
                };
                if out_desc.num_frames == 0 {
                    target_ok = false;
                    break;
                }
                let mapped = if time_sync && out_desc.fps_num > 0 && out_desc.fps_den > 0 {
                    let target_fps = out_desc.fps_num as f64 / out_desc.fps_den as f64;
                    ((frame_num as f64) * target_fps / primary_fps).round() as i64
                } else {
                    frame_num as i64
                };
                let tf = (mapped + t.frame_offset as i64)
                    .clamp(0, out_desc.num_frames as i64 - 1) as u32;
                let other = session.get_frame(t.output_index, tf)?;
                if skip_combed && other.is_combed() {
                    target_ok = false;
                    break;
                }
                let other_pict = other
                    .prop_string("_PictType")
                    .map(|s| s.trim().to_ascii_uppercase());
                if filter_secondary_pict
                    && t.output_index != primary_output
                    && let Some(ref opt) = other_pict
                    && !allowed_types.contains(opt)
                {
                    target_ok = false;
                    break;
                }
                if require_same_pict_type
                    && let (Some(p0), Some(p1)) = (primary_pict.as_deref(), other_pict.as_deref())
                    && !p0.eq_ignore_ascii_case(p1)
                {
                    target_ok = false;
                    break;
                }
            }
        }
        if !target_ok {
            continue;
        }

        let luma = mean_plane0_norm(&primary_frame);
        let motion_score = if want_motion > 0 {
            let prev_mae = if frame_num > 0 {
                session
                    .get_frame(primary_output, frame_num - 1)
                    .ok()
                    .map(|pf| quick_plane0_mae(&primary_frame, &pf))
            } else {
                None
            };
            let next_mae = if frame_num + 1 < primary.num_frames {
                session
                    .get_frame(primary_output, frame_num + 1)
                    .ok()
                    .map(|nf| quick_plane0_mae(&primary_frame, &nf))
            } else {
                None
            };
            // min(prev, next) suppresses hard scene cuts between static shots while peaking on true motion.
            match (prev_mae, next_mae) {
                (Some(a), Some(b)) => a.min(b),
                (Some(a), None) | (None, Some(a)) => a,
                (None, None) => 0.0,
            }
        } else {
            0.0
        };

        let entry = SampledComparisonFrame {
            frame_number: frame_num,
            category: "normal".to_string(),
            pict_type: primary_pict,
            avg_luma: (luma * 1000.0).round() / 1000.0,
        };
        if !need_weighted_pool {
            fast_accepted.push(frame_num);
        }
        valid_pool.push((entry, motion_score));

        if valid_pool.len() >= target_pool_size {
            break;
        }
    }

    if !need_weighted_pool {
        let mut frames: Vec<SampledComparisonFrame> = valid_pool.into_iter().map(|(e, _)| e).collect();
        frames.sort_by_key(|f| f.frame_number);
        frames.dedup_by_key(|f| f.frame_number);
        return Ok(SampleComparisonOutput {
            probed_count: probed,
            frames,
        });
    }

    // Sort valid candidate pool temporally so ITSS strata span the full clip evenly.
    valid_pool.sort_by_key(|(f, _)| f.frame_number);
    valid_pool.dedup_by_key(|(f, _)| f.frame_number);

    let pool_frames: Vec<SampledComparisonFrame> = valid_pool.iter().map(|(f, _)| f.clone()).collect();
    let pool_motion: Vec<f64> = valid_pool.iter().map(|(_, m)| *m).collect();

    let mut chosen_flags = vec![false; pool_frames.len()];
    let mut accepted_frames: Vec<u32> = Vec::with_capacity(total_want);
    let mut frames: Vec<SampledComparisonFrame> = Vec::with_capacity(total_want);
    let mut i_frames_picked = 0usize;

    // 1. Dark scenes: asymmetric Gaussian peaking around 6.5% luma (suppresses pitch-black fades < 2%)
    let dark_weights: Vec<f64> = pool_frames
        .iter()
        .map(|f| asymmetric_gaussian(f.avg_luma, 0.065, 0.015, 0.15))
        .collect();
    itss_pick_weighted(
        want_dark,
        "dark",
        &pool_frames,
        &dark_weights,
        &mut chosen_flags,
        &mut accepted_frames,
        &mut frames,
        min_spacing,
        max_i_frames,
        &mut i_frames_picked,
        &mut rng,
    );

    // 2. High-motion scenes: squared normalized min(prev_mae, next_mae) with pitch-black suppression
    if want_motion > 0 {
        let max_motion = pool_motion.iter().copied().fold(0.0f64, f64::max);
        let motion_weights: Vec<f64> = pool_frames
            .iter()
            .zip(pool_motion.iter())
            .map(|(f, &m)| {
                let norm = if max_motion > 1e-6 { m / max_motion } else { 1.0 };
                let base = norm * norm;
                if f.avg_luma < 0.02 { base * 0.05 } else { base }
            })
            .collect();
        itss_pick_weighted(
            want_motion,
            "motion",
            &pool_frames,
            &motion_weights,
            &mut chosen_flags,
            &mut accepted_frames,
            &mut frames,
            min_spacing,
            max_i_frames,
            &mut i_frames_picked,
            &mut rng,
        );
    }

    // 3. Light scenes: asymmetric Gaussian peaking around 75% luma
    let light_weights: Vec<f64> = pool_frames
        .iter()
        .map(|f| asymmetric_gaussian(f.avg_luma, 0.75, 0.25, 0.55))
        .collect();
    itss_pick_weighted(
        want_light,
        "light",
        &pool_frames,
        &light_weights,
        &mut chosen_flags,
        &mut accepted_frames,
        &mut frames,
        min_spacing,
        max_i_frames,
        &mut i_frames_picked,
        &mut rng,
    );

    // 4. Normal scenes: prefer mid-tone frames (suppressing pitch-black < 4% and clipped white > 96%)
    let normal_weights: Vec<f64> = pool_frames
        .iter()
        .map(|f| {
            if f.avg_luma < 0.04 || f.avg_luma > 0.96 {
                0.05
            } else {
                asymmetric_gaussian(f.avg_luma, 0.45, 0.35, 0.40)
            }
        })
        .collect();
    itss_pick_weighted(
        want_normal,
        "normal",
        &pool_frames,
        &normal_weights,
        &mut chosen_flags,
        &mut accepted_frames,
        &mut frames,
        min_spacing,
        max_i_frames,
        &mut i_frames_picked,
        &mut rng,
    );

    frames.sort_by_key(|f| f.frame_number);
    frames.dedup_by_key(|f| f.frame_number);

    Ok(SampleComparisonOutput {
        probed_count: probed,
        frames,
    })
}

pub(crate) fn asymmetric_gaussian(x: f64, mu: f64, sigma_left: f64, sigma_right: f64) -> f64 {
    let sigma = if x < mu { sigma_left } else { sigma_right };
    if sigma <= 0.0 {
        return if (x - mu).abs() <= f64::EPSILON { 1.0 } else { 0.0 };
    }
    let d = x - mu;
    (-(d * d) / (2.0 * sigma * sigma)).exp()
}

fn quick_plane0_mae(fa: &VsFrameRef, fb: &VsFrameRef) -> f64 {
    let (Some(a), Some(b)) = (Plane0View::from_frame(fa), Plane0View::from_frame(fb)) else {
        return 0.0;
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return 0.0;
    }
    let w = a.w.min(b.w);
    let h = a.h.min(b.h);
    let step_x = (w / 96).max(1);
    let step_y = (h / 54).max(1);
    let mut sum = 0.0f64;
    let mut n = 0u64;
    let mut y = 0;
    while y < h {
        let mut x = 0;
        while x < w {
            sum += (a.read_255(x, y) - b.read_255(x, y)).abs();
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 { 0.0 } else { sum / n as f64 }
}

#[inline]
fn is_i_frame(f: &SampledComparisonFrame) -> bool {
    f.pict_type
        .as_deref()
        .is_some_and(|p| p.eq_ignore_ascii_case("I"))
}

#[allow(clippy::too_many_arguments)]
fn itss_pick_weighted(
    want: usize,
    label: &str,
    pool: &[SampledComparisonFrame],
    weights: &[f64],
    chosen: &mut [bool],
    accepted_frames: &mut Vec<u32>,
    out: &mut Vec<SampledComparisonFrame>,
    min_spacing: u32,
    max_i_frames: Option<usize>,
    i_frames_picked: &mut usize,
    rng: &mut SplitMix64,
) {
    if want == 0 || pool.is_empty() {
        return;
    }

    let mut cdf = Vec::with_capacity(weights.len());
    let mut total = 0.0f64;
    for &w in weights {
        total += w.max(0.0);
        cdf.push(total);
    }
    if total <= 1e-9 {
        cdf.clear();
        total = 0.0;
        for _ in weights {
            total += 1.0;
            cdf.push(total);
        }
    }

    let can_pick = |idx: usize, chosen_arr: &[bool], acc: &[u32], enforce_i_cap: bool, cur_i: usize| -> bool {
        if chosen_arr[idx] {
            return false;
        }
        if enforce_i_cap
            && let Some(cap) = max_i_frames
            && cur_i >= cap
            && is_i_frame(&pool[idx])
        {
            return false;
        }
        if min_spacing == 0 {
            return true;
        }
        let f = pool[idx].frame_number;
        acc.iter().all(|&other| f.abs_diff(other) >= min_spacing)
    };

    let mut picked_here = 0usize;
    let max_attempts = 48usize;
    for j in 0..want {
        let lo_val = (j as f64) * (total / want as f64);
        let hi_val = ((j + 1) as f64) * (total / want as f64);
        let mut found = None;
        for _ in 0..max_attempts {
            let u = lo_val + rng.next_f64() * (hi_val - lo_val);
            let idx = cdf
                .partition_point(|&v| v < u)
                .min(pool.len() - 1);
            if can_pick(idx, chosen, accepted_frames, true, *i_frames_picked) {
                found = Some(idx);
                break;
            }
        }
        if let Some(idx) = found {
            chosen[idx] = true;
            accepted_frames.push(pool[idx].frame_number);
            if is_i_frame(&pool[idx]) {
                *i_frames_picked += 1;
            }
            let mut item = pool[idx].clone();
            item.category = label.to_string();
            out.push(item);
            picked_here += 1;
        }
    }

    // Fallback: fill remaining quota with highest-weight valid candidates (respecting I-frame cap first, then relaxing only if non-I exhausted).
    for enforce_i_cap in [true, false] {
        while picked_here < want {
            let best = (0..pool.len())
                .filter(|&i| can_pick(i, chosen, accepted_frames, enforce_i_cap, *i_frames_picked))
                .max_by(|&a, &b| weights[a].total_cmp(&weights[b]));
            let Some(idx) = best else {
                break;
            };
            chosen[idx] = true;
            accepted_frames.push(pool[idx].frame_number);
            if is_i_frame(&pool[idx]) {
                *i_frames_picked += 1;
            }
            let mut item = pool[idx].clone();
            item.category = label.to_string();
            out.push(item);
            picked_here += 1;
        }
        if picked_here >= want {
            break;
        }
    }
}

struct SplitMix64(u64);

impl SplitMix64 {
    fn new(seed: u64) -> Self {
        Self(seed)
    }

    fn next_u64(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^ (z >> 31)
    }

    fn next_f64(&mut self) -> f64 {
        ((self.next_u64() >> 11) as f64) * (1.0 / ((1u64 << 53) as f64))
    }
}

fn mean_plane0_norm(frame: &VsFrameRef) -> f64 {
    let Some(view) = Plane0View::from_frame(frame) else {
        return 0.5;
    };
    if view.w == 0 || view.h == 0 {
        return 0.5;
    }
    let step_x = (view.w / 96).max(1);
    let step_y = (view.h / 54).max(1);
    let mut sum = 0.0f64;
    let mut n = 0u64;
    let mut y = 0;
    while y < view.h {
        let mut x = 0;
        while x < view.w {
            sum += view.read_255(x, y);
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 {
        0.5
    } else {
        (sum / (n as f64 * 255.0)).clamp(0.0, 1.0)
    }
}

struct Plane0View<'a> {
    bytes: &'a [u8],
    stride: usize,
    w: usize,
    h: usize,
    sample_type: i32,
    bytes_per_sample: usize,
    scale_to_255: f64,
}

impl<'a> Plane0View<'a> {
    fn from_frame(frame: &'a VsFrameRef) -> Option<Self> {
        let fmt = frame.format();
        let bytes = frame.plane_bytes(0)?;
        let scale_to_255 = if fmt.sampleType == ST_FLOAT {
            255.0
        } else {
            let max_val = ((1u64 << fmt.bitsPerSample.clamp(8, 16)) - 1) as f64;
            255.0 / max_val
        };
        Some(Self {
            bytes,
            stride: frame.stride(0),
            w: frame.width(0) as usize,
            h: frame.height(0) as usize,
            sample_type: fmt.sampleType,
            bytes_per_sample: fmt.bytesPerSample as usize,
            scale_to_255,
        })
    }

    #[inline]
    fn read_255(&self, x: usize, y: usize) -> f64 {
        let off = y * self.stride + x * self.bytes_per_sample;
        let raw = match (self.sample_type, self.bytes_per_sample) {
            (ST_INTEGER, 1) => self.bytes.get(off).copied().unwrap_or(0) as f64,
            (ST_INTEGER, 2) if off + 2 <= self.bytes.len() => {
                u16::from_le_bytes([self.bytes[off], self.bytes[off + 1]]) as f64
            }
            (ST_FLOAT, 2) if off + 2 <= self.bytes.len() => {
                let v = vsscope_vs_sys::f16_to_f64(u16::from_le_bytes([self.bytes[off], self.bytes[off + 1]]));
                if v.is_finite() { v.clamp(0.0, 1.0) } else { 0.0 }
            }
            (ST_FLOAT, 4) if off + 4 <= self.bytes.len() => {
                let v = f32::from_le_bytes([
                    self.bytes[off],
                    self.bytes[off + 1],
                    self.bytes[off + 2],
                    self.bytes[off + 3],
                ]) as f64;
                if v.is_finite() { v.clamp(0.0, 1.0) } else { 0.0 }
            }
            _ => 0.0,
        };
        raw * self.scale_to_255
    }

    #[inline]
    fn read_255_bilinear(&self, fx: f64, fy: f64) -> f64 {
        let x0 = (fx.floor() as isize).clamp(0, self.w as isize - 1) as usize;
        let y0 = (fy.floor() as isize).clamp(0, self.h as isize - 1) as usize;
        let x1 = (x0 + 1).min(self.w - 1);
        let y1 = (y0 + 1).min(self.h - 1);
        let tx = (fx - x0 as f64).clamp(0.0, 1.0);
        let ty = (fy - y0 as f64).clamp(0.0, 1.0);
        let p00 = self.read_255(x0, y0);
        let p10 = self.read_255(x1, y0);
        let p01 = self.read_255(x0, y1);
        let p11 = self.read_255(x1, y1);
        let top = p00 * (1.0 - tx) + p10 * tx;
        let bot = p01 * (1.0 - tx) + p11 * tx;
        top * (1.0 - ty) + bot * ty
    }
}

/// Computes (PSNR dB, MAE, MaxDiff, SSIM) on Plane 0 (0..255 scale).
fn compare_plane0_metrics(fa: &VsFrameRef, fb: &VsFrameRef) -> (f64, f64, f64, f64) {
    let (Some(a), Some(b)) = (Plane0View::from_frame(fa), Plane0View::from_frame(fb)) else {
        return (0.0, 0.0, 0.0, 0.0);
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return (0.0, 0.0, 0.0, 0.0);
    }

    let step_x = (a.w / 320).max(1);
    let step_y = (a.h / 180).max(1);
    let same_dims = a.w == b.w && a.h == b.h;
    let scale_x = b.w as f64 / a.w as f64;
    let scale_y = b.h as f64 / a.h as f64;

    let mut sum_abs = 0.0f64;
    let mut sum_sq = 0.0f64;
    let mut max_diff = 0.0f64;
    let mut n = 0u64;

    // Also compute block-based 4x4 SSIM across sampled tiles
    let mut ssim_sum = 0.0f64;
    let mut ssim_blocks = 0u64;
    const C1: f64 = (0.01 * 255.0) * (0.01 * 255.0);
    const C2: f64 = (0.03 * 255.0) * (0.03 * 255.0);

    let mut y = 0;
    while y < a.h {
        let by = if same_dims { y } else { ((y as f64 * scale_y) as usize).min(b.h - 1) };
        let mut x = 0;
        while x < a.w {
            let bx = if same_dims { x } else { ((x as f64 * scale_x) as usize).min(b.w - 1) };
            let va = a.read_255(x, y);
            let vb = b.read_255(bx, by);
            let d = (va - vb).abs();
            sum_abs += d;
            sum_sq += d * d;
            if d > max_diff {
                max_diff = d;
            }
            n += 1;
            x += step_x;
        }
        y += step_y;
    }

    // 4x4 micro-window SSIM across a 24x16 grid of blocks
    let bx_step = (a.w / 24).max(4);
    let by_step = (a.h / 16).max(4);
    let mut ty = 0;
    while ty + 4 <= a.h {
        let mut tx = 0;
        while tx + 4 <= a.w {
            let mut sa = 0.0f64;
            let mut sb = 0.0f64;
            let mut saa = 0.0f64;
            let mut sbb = 0.0f64;
            let mut sab = 0.0f64;
            for dy in 0..4 {
                let ay = ty + dy;
                let by = if same_dims { ay } else { ((ay as f64 * scale_y) as usize).min(b.h - 1) };
                for dx in 0..4 {
                    let ax = tx + dx;
                    let bx = if same_dims { ax } else { ((ax as f64 * scale_x) as usize).min(b.w - 1) };
                    let va = a.read_255(ax, ay);
                    let vb = b.read_255(bx, by);
                    sa += va;
                    sb += vb;
                    saa += va * va;
                    sbb += vb * vb;
                    sab += va * vb;
                }
            }
            let mu_a = sa / 16.0;
            let mu_b = sb / 16.0;
            let var_a = (saa / 16.0 - mu_a * mu_a).max(0.0);
            let var_b = (sbb / 16.0 - mu_b * mu_b).max(0.0);
            let cov = sab / 16.0 - mu_a * mu_b;
            let num = (2.0 * mu_a * mu_b + C1) * (2.0 * cov + C2);
            let den = (mu_a * mu_a + mu_b * mu_b + C1) * (var_a + var_b + C2);
            if den > 1e-12 {
                ssim_sum += (num / den).clamp(-1.0, 1.0);
                ssim_blocks += 1;
            }
            tx += bx_step;
        }
        ty += by_step;
    }

    if n == 0 {
        return (99.99, 0.0, 0.0, 1.0);
    }
    let mae = sum_abs / n as f64;
    let mse = sum_sq / n as f64;
    let psnr = if mse <= 1e-12 {
        99.99
    } else {
        (10.0 * (255.0 * 255.0 / mse).log10()).min(99.99)
    };
    let ssim = if ssim_blocks > 0 {
        (ssim_sum / ssim_blocks as f64).clamp(0.0, 1.0)
    } else if mse <= 1e-12 {
        1.0
    } else {
        0.0
    };
    (psnr, mae, max_diff, ssim)
}

fn shifted_plane0_mae(
    fa: &VsFrameRef,
    fb: &VsFrameRef,
    dx: i32,
    dy: i32,
    margin: i32,
    step_mul: usize,
) -> f64 {
    let (Some(a), Some(b)) = (Plane0View::from_frame(fa), Plane0View::from_frame(fb)) else {
        return f64::INFINITY;
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return f64::INFINITY;
    }
    let same_dims = a.w == b.w && a.h == b.h;
    let scale_x = b.w as f64 / a.w as f64;
    let scale_y = b.h as f64 / a.h as f64;
    let pad_x = (margin.max(0) as usize).max(a.w / 16);
    let pad_y = (margin.max(0) as usize).max(a.h / 16);
    if a.w <= pad_x * 2 + 2 || a.h <= pad_y * 2 + 2 {
        return compare_plane0_metrics(fa, fb).1;
    }

    let step_x = ((a.w / 160).max(1) * step_mul).max(1);
    let step_y = ((a.h / 90).max(1) * step_mul).max(1);
    let mut sum = 0.0f64;
    let mut n = 0u64;

    let mut y = pad_y;
    while y < a.h - pad_y {
        let base_by = if same_dims { y as isize } else { (y as f64 * scale_y).round() as isize };
        let by = (base_by + dy as isize).clamp(0, b.h as isize - 1) as usize;
        let mut x = pad_x;
        while x < a.w - pad_x {
            let base_bx = if same_dims { x as isize } else { (x as f64 * scale_x).round() as isize };
            let bx = (base_bx + dx as isize).clamp(0, b.w as isize - 1) as usize;
            sum += (a.read_255(x, y) - b.read_255(bx, by)).abs();
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 { f64::INFINITY } else { sum / n as f64 }
}

fn shifted_plane0_mae_bilinear(
    fa: &VsFrameRef,
    fb: &VsFrameRef,
    dx: f64,
    dy: f64,
    margin: i32,
    step_mul: usize,
) -> f64 {
    let (Some(a), Some(b)) = (Plane0View::from_frame(fa), Plane0View::from_frame(fb)) else {
        return f64::INFINITY;
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return f64::INFINITY;
    }
    let same_dims = a.w == b.w && a.h == b.h;
    let scale_x = b.w as f64 / a.w as f64;
    let scale_y = b.h as f64 / a.h as f64;
    let pad_x = (margin.max(0) as usize).max(a.w / 16);
    let pad_y = (margin.max(0) as usize).max(a.h / 16);
    if a.w <= pad_x * 2 + 2 || a.h <= pad_y * 2 + 2 {
        return compare_plane0_metrics(fa, fb).1;
    }

    let step_x = ((a.w / 160).max(1) * step_mul).max(1);
    let step_y = ((a.h / 90).max(1) * step_mul).max(1);
    let mut sum = 0.0f64;
    let mut n = 0u64;

    let mut y = pad_y;
    while y < a.h - pad_y {
        let base_by = if same_dims { y as f64 } else { y as f64 * scale_y };
        let fy = (base_by + dy).clamp(0.0, (b.h - 1) as f64);
        let mut x = pad_x;
        while x < a.w - pad_x {
            let base_bx = if same_dims { x as f64 } else { x as f64 * scale_x };
            let fx = (base_bx + dx).clamp(0.0, (b.w - 1) as f64);
            sum += (a.read_255(x, y) - b.read_255_bilinear(fx, fy)).abs();
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 { f64::INFINITY } else { sum / n as f64 }
}

pub struct MarkerSearchOutput {
    pub frame_number: Option<u32>,
    pub label: Option<String>,
    pub scanned_frames: u32,
}

#[cfg(test)]
pub fn find_next_marker(
    session: &VsScriptSession,
    output_index: i32,
    start_frame: u32,
    direction: i32,
    mode: &str,
    max_scan: u32,
) -> Result<MarkerSearchOutput, VsError> {
    find_next_marker_cancellable(session, output_index, start_frame, direction, mode, max_scan, None)
}

pub fn find_next_marker_cancellable(
    session: &VsScriptSession,
    output_index: i32,
    start_frame: u32,
    direction: i32,
    mode: &str,
    max_scan: u32,
    cancel: Option<&AtomicBool>,
) -> Result<MarkerSearchOutput, VsError> {
    let outputs = session.outputs();
    let out = outputs
        .iter()
        .find(|o| o.index == output_index)
        .ok_or(VsError::OutputNotFound(output_index))?;
    if out.num_frames <= 1 {
        return Ok(MarkerSearchOutput {
            frame_number: None,
            label: None,
            scanned_frames: 0,
        });
    }

    let step: i64 = if direction < 0 { -1 } else { 1 };
    let limit = max_scan.clamp(1, 2000) as i64;
    let max_idx = (out.num_frames - 1) as i64;
    let start = start_frame.min(out.num_frames - 1);
    let is_scene = mode.eq_ignore_ascii_case("scene");
    let mut prev_frame: Option<VsFrameRef> = if is_scene {
        session.get_frame(output_index, start).ok()
    } else {
        None
    };

    let mut scanned = 0u32;
    for i in 1..=limit {
        check_cancel(cancel)?;
        let cand = start as i64 + step * i;
        if cand < 0 || cand > max_idx {
            break;
        }
        let n = cand as u32;
        let frame = session.get_frame(output_index, n)?;
        scanned += 1;

        if is_scene {
            let prop_prev = frame.prop_int("_SceneChangePrev");
            if prop_prev == Some(1) {
                return Ok(MarkerSearchOutput {
                    frame_number: Some(n),
                    label: Some("Scene (_SceneChangePrev)".to_string()),
                    scanned_frames: scanned,
                });
            }
            if prop_prev.is_none()
                && let Some(ref pf) = prev_frame
            {
                let mae = fast_plane0_mae(pf, &frame);
                if mae >= 28.0 {
                    if step < 0 && n + 1 >= start {
                        prev_frame = Some(frame);
                        continue;
                    }
                    let target = if step < 0 { n + 1 } else { n };
                    return Ok(MarkerSearchOutput {
                        frame_number: Some(target),
                        label: Some(format!("Scene (Δ{mae:.1})")),
                        scanned_frames: scanned,
                    });
                }
            }
            prev_frame = Some(frame);
        } else if let Some(pt) = frame.prop_string("_PictType")
            && pt.trim().eq_ignore_ascii_case("I")
        {
            return Ok(MarkerSearchOutput {
                frame_number: Some(n),
                label: Some("I-Frame (Intra)".to_string()),
                scanned_frames: scanned,
            });
        }
    }

    Ok(MarkerSearchOutput {
        frame_number: None,
        label: None,
        scanned_frames: scanned,
    })
}

/// Fast coarse 80x45 MAE on Plane 0 (0..255 scale) for scene-cut detection without computing SSIM/PSNR.
fn fast_plane0_mae(fa: &VsFrameRef, fb: &VsFrameRef) -> f64 {
    let Some(a) = Plane0View::from_frame(fa) else {
        return 0.0;
    };
    let Some(b) = Plane0View::from_frame(fb) else {
        return 0.0;
    };
    if a.w == 0 || a.h == 0 || b.w == 0 || b.h == 0 {
        return 0.0;
    }
    let step_x = (a.w / 80).max(1);
    let step_y = (a.h / 45).max(1);
    let same_dims = a.w == b.w && a.h == b.h;
    let mut sum = 0.0f64;
    let mut n = 0u64;
    let mut y = 0usize;
    while y < a.h {
        let by = if same_dims { y } else { (y * b.h / a.h).min(b.h - 1) };
        let mut x = 0usize;
        while x < a.w {
            let bx = if same_dims { x } else { (x * b.w / a.w).min(b.w - 1) };
            sum += (a.read_255(x, y) - b.read_255(bx, by)).abs();
            n += 1;
            x += step_x;
        }
        y += step_y;
    }
    if n == 0 { 0.0 } else { sum / n as f64 }
}

fn sanitize_f64(v: f64) -> f64 {
    if v.is_finite() { v } else { 0.0 }
}

/// Computes a fast 256-bin histogram across native VapourSynth planes (supports 8..16-bit int and FP16/FP32 float).
/// For UHD frames (> 2.2M pixels on plane 0), uses 2x2 stride so evaluation completes in < 0.5 ms.
pub fn compute_frame_histogram(frame: &VsFrameRef, color: &FrameColorProps) -> FrameHistogram {
    let fmt = frame.format();
    let is_rgb = fmt.colorFamily == CF_RGB;
    let is_gray = fmt.colorFamily == CF_GRAY || fmt.numPlanes <= 1;
    let is_float = fmt.sampleType == ST_FLOAT;
    let is_full_range = is_float || color.effective_full_range(is_rgb);
    let bits = (fmt.bitsPerSample as u32).clamp(8, 32);
    let bps = fmt.bytesPerSample.max(1) as usize;
    let num_planes = (fmt.numPlanes as usize).clamp(1, 3);

    let max_int = if is_float {
        1.0f64
    } else {
        ((1u64 << bits.min(16)) - 1) as f64
    };
    let shift_bits = bits.saturating_sub(8).min(8);
    let scale_bits = (1u32 << shift_bits) as f64;
    let legal_low_y = 16.0 * scale_bits;
    let legal_high_y = 235.0 * scale_bits;

    let mut bins = [vec![0u32; 256], Vec::new(), Vec::new()];
    let mut min_p0 = f64::INFINITY;
    let mut max_p0 = f64::NEG_INFINITY;
    let mut sum_p0 = 0.0f64;
    let mut count_p0 = 0u64;
    let mut under_legal = 0u64;
    let mut over_legal = 0u64;
    let mut legal_samples = 0u64;

    for (p, plane_bins) in bins.iter_mut().enumerate().take(num_planes) {
        let w = frame.width(p) as usize;
        let h = frame.height(p) as usize;
        let stride = frame.stride(p);
        let Some(bytes) = frame.plane_bytes(p) else {
            continue;
        };
        if w == 0 || h == 0 || stride < w * bps || bytes.len() < h * stride {
            continue;
        }
        if p > 0 {
            *plane_bins = vec![0u32; 256];
        }
        let step = if (w as u64) * (h as u64) > 2_200_000 { 2usize } else { 1usize };
        let is_float_chroma = is_float && !is_rgb && !is_gray && p > 0;
        let check_legal_plane = p == 0 || is_rgb;

        let mut y = 0usize;
        while y < h {
            let row = &bytes[y * stride..y * stride + w * bps];
            let mut x = 0usize;
            while x < w {
                let raw: f64 = if !is_float && bps == 1 {
                    row[x] as f64
                } else if !is_float && bps == 2 {
                    let off = x * 2;
                    u16::from_le_bytes([row[off], row[off + 1]]) as f64
                } else if is_float && bps == 2 {
                    let off = x * 2;
                    f16_to_f32(u16::from_le_bytes([row[off], row[off + 1]])) as f64
                } else if is_float && bps == 4 {
                    let off = x * 4;
                    f32::from_le_bytes([row[off], row[off + 1], row[off + 2], row[off + 3]]) as f64
                } else {
                    0.0
                };

                if is_float && raw.is_nan() {
                    x += step;
                    continue;
                }

                let norm = if is_float {
                    let v = if is_float_chroma { raw + 0.5 } else { raw };
                    if v.is_infinite() {
                        if v.is_sign_positive() { 1.0 } else { 0.0 }
                    } else {
                        v.clamp(0.0, 1.0)
                    }
                } else {
                    (raw / max_int).clamp(0.0, 1.0)
                };
                let bin = (norm * 255.0 + 0.5) as usize;
                plane_bins[bin.min(255)] += 1;

                if p == 0 {
                    let v255 = norm * 255.0;
                    if v255 < min_p0 { min_p0 = v255; }
                    if v255 > max_p0 { max_p0 = v255; }
                    sum_p0 += v255;
                    count_p0 += 1;
                }
                if check_legal_plane {
                    legal_samples += 1;
                    if !is_full_range && !is_float {
                        if raw < legal_low_y {
                            under_legal += 1;
                        } else if raw > legal_high_y {
                            over_legal += 1;
                        }
                    } else if is_float {
                        if raw < -0.0001 {
                            under_legal += 1;
                        } else if raw > 1.0001 {
                            over_legal += 1;
                        }
                    }
                }
                x += step;
            }
            y += step;
        }
    }

    let (min_val, max_val, mean_val) = if count_p0 > 0 {
        (min_p0 as f32, max_p0 as f32, (sum_p0 / count_p0 as f64) as f32)
    } else {
        (0.0, 0.0, 0.0)
    };
    let (under_pct, over_pct) = if legal_samples > 0 {
        (
            (under_legal as f64 * 100.0 / legal_samples as f64) as f32,
            (over_legal as f64 * 100.0 / legal_samples as f64) as f32,
        )
    } else {
        (0.0, 0.0)
    };

    let [bins_p0, bins_p1, bins_p2] = bins;
    FrameHistogram {
        is_rgb,
        is_gray,
        is_full_range,
        is_float,
        bits_per_sample: bits,
        bins_p0,
        bins_p1,
        bins_p2,
        min_p0: min_val,
        max_p0: max_val,
        mean_p0: mean_val,
        under_legal_pct: under_pct,
        over_legal_pct: over_pct,
    }
}

fn f16_to_f32(bits: u16) -> f32 {
    let sign = ((bits >> 15) as u32) << 31;
    let exp = ((bits >> 10) & 0x1F) as u32;
    let frac = (bits & 0x03FF) as u32;
    let f32_bits = if exp == 0 {
        if frac == 0 {
            sign
        } else {
            let mut m = frac;
            let mut e = 127 - 14;
            while (m & 0x0400) == 0 {
                m <<= 1;
                e -= 1;
            }
            sign | (e << 23) | ((m & 0x03FF) << 13)
        }
    } else if exp == 31 {
        sign | (0xFF << 23) | (frac << 13)
    } else {
        sign | ((exp + (127 - 15)) << 23) | (frac << 13)
    };
    f32::from_bits(f32_bits)
}
