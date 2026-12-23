use vsscope_proto::CropRect;
use vsscope_vs_sys::ffi::{CF_RGB, ST_FLOAT, ST_INTEGER};
use vsscope_vs_sys::{VsError, VsFrameRef, VsScriptSession};

/// Conservative black-border auto-crop across evenly sampled frames directly on raw Plane 0.
pub fn detect_auto_crop(
    session: &VsScriptSession,
    output_index: i32,
    sample_count: u32,
) -> Result<(CropRect, u32), VsError> {
    let out = session
        .outputs()
        .into_iter()
        .find(|o| o.index == output_index)
        .ok_or(VsError::OutputNotFound(output_index))?;

    if out.num_frames == 0 || out.width < 16 || out.height < 16 {
        return Ok((CropRect::default(), 0));
    }

    let count = sample_count.clamp(1, 24).min(out.num_frames);
    let margin = (out.num_frames / 20).min(out.num_frames.saturating_sub(1) / 2);
    let span = out.num_frames.saturating_sub(1).saturating_sub(margin * 2);

    let mut min_left = out.width;
    let mut min_right = out.width;
    let mut min_top = out.height;
    let mut min_bottom = out.height;
    let mut sampled = 0u32;

    for i in 0..count {
        let frame_num = if count == 1 {
            margin + span / 2
        } else {
            margin + ((span as u64 * i as u64) / (count as u64 - 1)) as u32
        };
        let frame = session.get_frame(output_index, frame_num)?;
        let c = detect_frame_black_borders(&frame);
        min_left = min_left.min(c.left);
        min_right = min_right.min(c.right);
        min_top = min_top.min(c.top);
        min_bottom = min_bottom.min(c.bottom);
        sampled += 1;

        if min_left == 0 && min_right == 0 && min_top == 0 && min_bottom == 0 {
            break;
        }
    }

    if sampled == 0 || min_left + min_right >= out.width || min_top + min_bottom >= out.height {
        return Ok((CropRect::default(), sampled));
    }

    let mod_x = 1u32 << out.subsampling_w.min(3);
    let mod_y = 1u32 << out.subsampling_h.min(3);
    let crop = CropRect {
        left: (min_left / mod_x) * mod_x,
        right: (min_right / mod_x) * mod_x,
        top: (min_top / mod_y) * mod_y,
        bottom: (min_bottom / mod_y) * mod_y,
    };
    Ok((crop, sampled))
}

fn detect_frame_black_borders(frame: &VsFrameRef) -> CropRect {
    let fmt = frame.format();
    let w = frame.width(0) as usize;
    let h = frame.height(0) as usize;
    let color = frame.color_props();
    let is_rgb = fmt.colorFamily == CF_RGB;
    let full_range = color.effective_full_range(is_rgb);
    let num_planes = if is_rgb { fmt.numPlanes.clamp(1, 3) as usize } else { 1 };
    let mut planes = Vec::with_capacity(num_planes);
    for p in 0..num_planes {
        let Some(b) = frame.plane_bytes(p) else {
            return CropRect::default();
        };
        planes.push((b, frame.stride(p)));
    }

    // Threshold ~14/255 above black level to tolerate slight compression noise in letterbox bars.
    let threshold = if fmt.sampleType == ST_FLOAT {
        0.055f64
    } else {
        let shift = (fmt.bitsPerSample.max(8) - 8) as u32;
        let base_black = if full_range { 0.0 } else { 16.0 };
        (base_black + 14.0) * (1u64 << shift) as f64
    };

    let read_plane_px = |bytes: &[u8], stride: usize, x: usize, y: usize| -> f64 {
        let off = y * stride + x * fmt.bytesPerSample as usize;
        match (fmt.sampleType, fmt.bytesPerSample) {
            (ST_INTEGER, 1) => bytes.get(off).copied().unwrap_or(0) as f64,
            (ST_INTEGER, 2) if off + 2 <= bytes.len() => {
                u16::from_le_bytes([bytes[off], bytes[off + 1]]) as f64
            }
            (ST_FLOAT, 2) if off + 2 <= bytes.len() => {
                f16_to_f64(u16::from_le_bytes([bytes[off], bytes[off + 1]]))
            }
            (ST_FLOAT, 4) if off + 4 <= bytes.len() => {
                f32::from_le_bytes([bytes[off], bytes[off + 1], bytes[off + 2], bytes[off + 3]]) as f64
            }
            _ => threshold + 1.0,
        }
    };

    let pixel_is_bright = |x: usize, y: usize| -> bool {
        planes
            .iter()
            .any(|(b, s)| read_plane_px(b, *s, x, y) > threshold)
    };

    let x_step = (w / 128).max(1);
    let y_step = (h / 128).max(1);
    let row_is_black = |y: usize| -> bool {
        let mut bright = 0usize;
        let mut total = 0usize;
        let mut x = 0;
        while x < w {
            if pixel_is_bright(x, y) {
                bright += 1;
            }
            total += 1;
            x += x_step;
        }
        bright * 100 <= total
    };
    let col_is_black = |x: usize, y_start: usize, y_end: usize| -> bool {
        let mut bright = 0usize;
        let mut total = 0usize;
        let mut y = y_start;
        while y < y_end {
            if pixel_is_bright(x, y) {
                bright += 1;
            }
            total += 1;
            y += y_step;
        }
        bright * 100 <= total
    };

    let mut top = 0usize;
    while top < h / 2 && row_is_black(top) {
        top += 1;
    }
    let mut bottom = 0usize;
    while bottom < h / 2 && row_is_black(h - 1 - bottom) {
        bottom += 1;
    }
    if top >= h / 2 && bottom >= h / 2 {
        return CropRect::default();
    }

    let y_start = top;
    let y_end = h.saturating_sub(bottom).max(y_start + 1);

    let mut left = 0usize;
    while left < w / 2 && col_is_black(left, y_start, y_end) {
        left += 1;
    }
    let mut right = 0usize;
    while right < w / 2 && col_is_black(w - 1 - right, y_start, y_end) {
        right += 1;
    }
    if left >= w / 2 && right >= w / 2 {
        return CropRect::default();
    }

    CropRect {
        left: left as u32,
        right: right as u32,
        top: top as u32,
        bottom: bottom as u32,
    }
}

fn f16_to_f64(bits: u16) -> f64 {
    let sign = if (bits & 0x8000) != 0 { -1.0 } else { 1.0 };
    let exp = ((bits >> 10) & 0x1F) as i32;
    let frac = (bits & 0x03FF) as f64;
    match exp {
        0 => sign * frac * (2.0f64).powi(-24),
        31 => if frac == 0.0 { sign * f64::INFINITY } else { f64::NAN },
        _ => sign * (1.0 + frac / 1024.0) * (2.0f64).powi(exp - 15),
    }
}
