use std::fs::File;
use std::io::BufWriter;
use std::path::Path;

use vsscope_proto::{CropRect, FrameColorProps};
use vsscope_vs_sys::VsFrameRef;

use crate::icc_profiles;

/// PNG color space metadata written as iCCP + cICP + sBIT chunks prior to IDAT.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PngColorTag {
    pub icc_name: &'static str,
    pub icc_zlib: &'static [u8],
    /// `[colour_primaries, transfer_characteristics, matrix_coefficients (0=RGB), full_range (1)]`
    pub cicp: [u8; 4],
    pub significant_bits: u8,
}

impl PngColorTag {
    /// Standard 8-bit sRGB tag (used for GPU tone-mapped / composite SDR exports).
    pub const fn srgb_8bit() -> Self {
        Self {
            icc_name: "vsscope-sRGB",
            icc_zlib: icc_profiles::SRGB_ZLIB,
            cicp: [1, 13, 0, 1],
            significant_bits: 8,
        }
    }

    /// Maps H.273 `_Primaries` and `_Transfer` frame properties to matching ICC + cICP + sBIT.
    pub fn from_frame_color(
        color: &FrameColorProps,
        width: u32,
        height: u32,
        is_16bit: bool,
        source_bits: u8,
    ) -> Self {
        let primaries = color.effective_primaries(width, height);
        let transfer = color.transfer.filter(|&t| t != 2).unwrap_or(1);
        let sig_bits = if is_16bit {
            source_bits.clamp(8, 16)
        } else {
            8
        };

        const BT709: i32 = 1;
        const BT2020: i32 = 9;
        const ST431_2: i32 = 11;
        const ST432_1: i32 = 12;
        const T_LINEAR: i32 = 8;
        const T_SRGB: i32 = 13;
        const T_ST2084: i32 = 16;
        const T_ARIB_B67: i32 = 18;

        let (icc_name, icc_zlib, cp, tc) = if primaries == BT2020 && transfer == T_ST2084 {
            ("vsscope-BT2100-PQ", icc_profiles::BT2100_PQ_ZLIB, 9u8, 16u8)
        } else if primaries == BT2020 && transfer == T_ARIB_B67 {
            ("vsscope-BT2100-HLG", icc_profiles::BT2100_HLG_ZLIB, 9u8, 18u8)
        } else if primaries == BT2020 {
            ("vsscope-BT2020", icc_profiles::BT2020_ZLIB, 9u8, transfer.clamp(1, 255) as u8)
        } else if primaries == ST431_2 || primaries == ST432_1 {
            ("vsscope-Display-P3", icc_profiles::DISPLAY_P3_ZLIB, primaries as u8, transfer.clamp(1, 255) as u8)
        } else if primaries == BT709 && transfer == T_LINEAR {
            ("vsscope-sRGB-Linear", icc_profiles::SRGB_LINEAR_ZLIB, 1u8, 8u8)
        } else {
            let tc = if transfer == T_SRGB { 13u8 } else { 1u8 };
            ("vsscope-sRGB", icc_profiles::SRGB_ZLIB, 1u8, tc)
        };

        Self {
            icc_name,
            icc_zlib,
            cicp: [cp, tc, 0, 1],
            significant_bits: sig_bits,
        }
    }
}

#[cfg(test)]
pub fn write_rgb24_png(
    frame: &VsFrameRef,
    path: &Path,
    crop: Option<CropRect>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    write_rgb24_png_with_label(frame, path, crop, None, Some(PngColorTag::srgb_8bit()))
}

pub fn write_rgb24_png_with_label(
    frame: &VsFrameRef,
    path: &Path,
    crop: Option<CropRect>,
    burn_label: Option<&str>,
    color_tag: Option<PngColorTag>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    let full_w = frame.width(0);
    let full_h = frame.height(0);
    let c = crop.unwrap_or_default();
    if c.left.saturating_add(c.right) >= full_w || c.top.saturating_add(c.bottom) >= full_h {
        return Err(format!("Crop {:?} exceeds frame dimensions {}x{}", c, full_w, full_h).into());
    }

    let out_w = full_w - c.left - c.right;
    let out_h = full_h - c.top - c.bottom;
    let r_plane = frame.plane_bytes(0).ok_or("Missing R plane")?;
    let g_plane = frame.plane_bytes(1).ok_or("Missing G plane")?;
    let b_plane = frame.plane_bytes(2).ok_or("Missing B plane")?;
    let r_stride = frame.stride(0);
    let g_stride = frame.stride(1);
    let b_stride = frame.stride(2);

    let mut rgb = vec![0u8; (out_w as usize) * (out_h as usize) * 3];
    for y in 0..out_h as usize {
        let sy = y + c.top as usize;
        let r_row = sy * r_stride + c.left as usize;
        let g_row = sy * g_stride + c.left as usize;
        let b_row = sy * b_stride + c.left as usize;
        let dst_row = y * (out_w as usize) * 3;
        for x in 0..out_w as usize {
            let di = dst_row + x * 3;
            rgb[di] = r_plane[r_row + x];
            rgb[di + 1] = g_plane[g_row + x];
            rgb[di + 2] = b_plane[b_row + x];
        }
    }

    if let Some(label) = burn_label
        && !label.trim().is_empty()
    {
        draw_label_banner_rgb24(&mut rgb, out_w, out_h, label.trim());
    }

    encode_rgb_to_png(&rgb, out_w, out_h, png::BitDepth::Eight, path, color_tag)
}

pub fn write_rgb48_png_with_label(
    frame: &VsFrameRef,
    path: &Path,
    crop: Option<CropRect>,
    burn_label: Option<&str>,
    color_tag: Option<PngColorTag>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    let full_w = frame.width(0);
    let full_h = frame.height(0);
    let c = crop.unwrap_or_default();
    if c.left.saturating_add(c.right) >= full_w || c.top.saturating_add(c.bottom) >= full_h {
        return Err(format!("Crop {:?} exceeds frame dimensions {}x{}", c, full_w, full_h).into());
    }

    let out_w = full_w - c.left - c.right;
    let out_h = full_h - c.top - c.bottom;
    let r_plane = frame.plane_bytes(0).ok_or("Missing R plane")?;
    let g_plane = frame.plane_bytes(1).ok_or("Missing G plane")?;
    let b_plane = frame.plane_bytes(2).ok_or("Missing B plane")?;
    let r_stride = frame.stride(0);
    let g_stride = frame.stride(1);
    let b_stride = frame.stride(2);

    let mut rgb16 = vec![0u16; (out_w as usize) * (out_h as usize) * 3];
    for y in 0..out_h as usize {
        let sy = y + c.top as usize;
        let r_row = sy * r_stride + (c.left as usize) * 2;
        let g_row = sy * g_stride + (c.left as usize) * 2;
        let b_row = sy * b_stride + (c.left as usize) * 2;
        let dst_row = y * (out_w as usize) * 3;
        for x in 0..out_w as usize {
            let so = x * 2;
            let di = dst_row + x * 3;
            rgb16[di] = u16::from_le_bytes([r_plane[r_row + so], r_plane[r_row + so + 1]]);
            rgb16[di + 1] = u16::from_le_bytes([g_plane[g_row + so], g_plane[g_row + so + 1]]);
            rgb16[di + 2] = u16::from_le_bytes([b_plane[b_row + so], b_plane[b_row + so + 1]]);
        }
    }

    if let Some(label) = burn_label
        && !label.trim().is_empty()
    {
        draw_label_banner_rgb48(&mut rgb16, out_w, out_h, label.trim());
    }

    let mut bytes = Vec::with_capacity(rgb16.len() * 2);
    for sample in rgb16 {
        bytes.extend_from_slice(&sample.to_be_bytes());
    }

    encode_rgb_to_png(&bytes, out_w, out_h, png::BitDepth::Sixteen, path, color_tag)
}

pub fn write_rgba8_png(
    rgba: &[u8],
    width: u32,
    height: u32,
    path: &Path,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    write_rgba8_png_cropped(rgba, width, height, path, None, None)
}

pub fn write_rgba8_png_cropped(
    rgba: &[u8],
    width: u32,
    height: u32,
    path: &Path,
    crop: Option<CropRect>,
    burn_label: Option<&str>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    write_rgba8_png_with_tag(
        rgba,
        width,
        height,
        path,
        crop,
        burn_label,
        Some(PngColorTag::srgb_8bit()),
    )
}

pub fn write_rgba8_png_with_tag(
    rgba: &[u8],
    width: u32,
    height: u32,
    path: &Path,
    crop: Option<CropRect>,
    burn_label: Option<&str>,
    color_tag: Option<PngColorTag>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    let expected = (width as usize) * (height as usize) * 4;
    if width == 0 || height == 0 || rgba.len() < expected {
        return Err(format!(
            "Invalid RGBA buffer ({} bytes) for {}x{}",
            rgba.len(),
            width,
            height
        )
        .into());
    }
    let c = crop.unwrap_or_default();
    if c.left.saturating_add(c.right) >= width || c.top.saturating_add(c.bottom) >= height {
        return Err(format!("Crop {:?} exceeds frame dimensions {}x{}", c, width, height).into());
    }

    let out_w = width - c.left - c.right;
    let out_h = height - c.top - c.bottom;
    let mut rgb = Vec::with_capacity((out_w as usize) * (out_h as usize) * 3);
    for y in 0..out_h as usize {
        let sy = y + c.top as usize;
        let row_start = (sy * width as usize + c.left as usize) * 4;
        let row_end = row_start + (out_w as usize) * 4;
        for px in rgba[row_start..row_end].as_chunks::<4>().0 {
            rgb.push(px[0]);
            rgb.push(px[1]);
            rgb.push(px[2]);
        }
    }

    if let Some(label) = burn_label
        && !label.trim().is_empty()
    {
        draw_label_banner_rgb24(&mut rgb, out_w, out_h, label.trim());
    }

    encode_rgb_to_png(&rgb, out_w, out_h, png::BitDepth::Eight, path, color_tag)
}

fn encode_rgb_to_png(
    data: &[u8],
    width: u32,
    height: u32,
    depth: png::BitDepth,
    path: &Path,
    color_tag: Option<PngColorTag>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    if let Some(parent) = path.parent()
        && !parent.as_os_str().is_empty()
    {
        std::fs::create_dir_all(parent)?;
    }
    let file = File::create(path)?;
    let writer = BufWriter::new(file);
    let mut encoder = png::Encoder::new(writer, width, height);
    encoder.set_color(png::ColorType::Rgb);
    encoder.set_depth(depth);
    encoder.set_compression(png::Compression::Fast);
    encoder.set_filter(png::FilterType::Up);
    let mut png_writer = encoder.write_header()?;
    if let Some(tag) = color_tag {
        let mut iccp = Vec::with_capacity(tag.icc_name.len() + 2 + tag.icc_zlib.len());
        iccp.extend_from_slice(tag.icc_name.as_bytes());
        iccp.push(0); // NUL terminator
        iccp.push(0); // Compression method 0 (deflate)
        iccp.extend_from_slice(tag.icc_zlib);
        png_writer.write_chunk(png::chunk::ChunkType(*b"iCCP"), &iccp)?;
        png_writer.write_chunk(png::chunk::ChunkType(*b"cICP"), &tag.cicp)?;
        png_writer.write_chunk(png::chunk::ChunkType(*b"sBIT"), &[tag.significant_bits; 3])?;
    }
    png_writer.write_image_data(data)?;
    png_writer.finish()?;
    Ok((width, height))
}

/// 16-bit RGB48 counterpart of `draw_label_banner_rgb24`.
pub fn draw_label_banner_rgb48(rgb: &mut [u16], width: u32, height: u32, text: &str) {
    if width < 32 || height < 20 {
        return;
    }
    let scale = if width >= 2400 {
        3usize
    } else if width >= 960 {
        2usize
    } else {
        1usize
    };
    let ascii: Vec<u8> = text
        .chars()
        .take(96)
        .map(|c| {
            if c.is_ascii() && (32..=126).contains(&(c as u32)) {
                c as u8
            } else if c == '·' || c == '•' {
                b'|'
            } else {
                b'?'
            }
        })
        .collect();
    if ascii.is_empty() {
        return;
    }

    let glyph_step = 6 * scale;
    let pad_x = 6 * scale;
    let pad_y = 4 * scale;
    let margin = 8 * scale.min(2);
    let box_w = (ascii.len() * glyph_step + pad_x * 2).min((width as usize).saturating_sub(margin));
    let box_h = (7 * scale + pad_y * 2).min((height as usize).saturating_sub(margin));
    if box_w < 8 || box_h < 8 {
        return;
    }

    for y in margin..(margin + box_h).min(height as usize) {
        let row = y * width as usize * 3;
        for x in margin..(margin + box_w).min(width as usize) {
            let idx = row + x * 3;
            rgb[idx] = ((rgb[idx] as u32 * 56 + (16 * 257) * 199) / 255) as u16;
            rgb[idx + 1] = ((rgb[idx + 1] as u32 * 56 + (20 * 257) * 199) / 255) as u16;
            rgb[idx + 2] = ((rgb[idx + 2] as u32 * 56 + (26 * 257) * 199) / 255) as u16;
        }
    }

    let text_x0 = margin + pad_x;
    let text_y0 = margin + pad_y;
    for (ci, &ch) in ascii.iter().enumerate() {
        let gx = text_x0 + ci * glyph_step;
        if gx + 5 * scale >= margin + box_w {
            break;
        }
        let rows = glyph_5x7(ch);
        for (ry, &bits) in rows.iter().enumerate() {
            for rx in 0..5usize {
                if (bits & (1 << (4 - rx))) != 0 {
                    for sy in 0..scale {
                        let py = text_y0 + ry * scale + sy;
                        if py >= height as usize {
                            continue;
                        }
                        let row_off = py * width as usize * 3;
                        for sx in 0..scale {
                            let px = gx + rx * scale + sx;
                            if px < width as usize {
                                let idx = row_off + px * 3;
                                rgb[idx] = 248 * 257;
                                rgb[idx + 1] = 250 * 257;
                                rgb[idx + 2] = 252 * 257;
                            }
                        }
                    }
                }
            }
        }
    }
}

/// Burns a crisp, readable top-left FrameInfo / _PictType pill directly onto RGB24 pixels
/// without requiring any external VapourSynth text plugin.
pub fn draw_label_banner_rgb24(rgb: &mut [u8], width: u32, height: u32, text: &str) {
    if width < 32 || height < 20 {
        return;
    }
    let scale = if width >= 2400 {
        3usize
    } else if width >= 960 {
        2usize
    } else {
        1usize
    };
    let ascii: Vec<u8> = text
        .chars()
        .take(96)
        .map(|c| {
            if c.is_ascii() && (32..=126).contains(&(c as u32)) {
                c as u8
            } else if c == '·' || c == '•' {
                b'|'
            } else {
                b'?'
            }
        })
        .collect();
    if ascii.is_empty() {
        return;
    }

    let glyph_step = 6 * scale;
    let pad_x = 6 * scale;
    let pad_y = 4 * scale;
    let margin = 8 * scale.min(2);
    let box_w = (ascii.len() * glyph_step + pad_x * 2).min((width as usize).saturating_sub(margin));
    let box_h = (7 * scale + pad_y * 2).min((height as usize).saturating_sub(margin));
    if box_w < 8 || box_h < 8 {
        return;
    }

    // Semi-transparent dark pill background (alpha ~0.78)
    for y in margin..(margin + box_h).min(height as usize) {
        let row = y * width as usize * 3;
        for x in margin..(margin + box_w).min(width as usize) {
            let idx = row + x * 3;
            rgb[idx] = ((rgb[idx] as u32 * 56 + 16 * 199) / 255) as u8;
            rgb[idx + 1] = ((rgb[idx + 1] as u32 * 56 + 20 * 199) / 255) as u8;
            rgb[idx + 2] = ((rgb[idx + 2] as u32 * 56 + 26 * 199) / 255) as u8;
        }
    }

    let text_x0 = margin + pad_x;
    let text_y0 = margin + pad_y;
    for (ci, &ch) in ascii.iter().enumerate() {
        let gx = text_x0 + ci * glyph_step;
        if gx + 5 * scale >= margin + box_w {
            break;
        }
        let rows = glyph_5x7(ch);
        for (ry, &bits) in rows.iter().enumerate() {
            for rx in 0..5usize {
                if (bits & (1 << (4 - rx))) != 0 {
                    for sy in 0..scale {
                        let py = text_y0 + ry * scale + sy;
                        if py >= height as usize {
                            continue;
                        }
                        let row_off = py * width as usize * 3;
                        for sx in 0..scale {
                            let px = gx + rx * scale + sx;
                            if px < width as usize {
                                let idx = row_off + px * 3;
                                rgb[idx] = 248;
                                rgb[idx + 1] = 250;
                                rgb[idx + 2] = 252;
                            }
                        }
                    }
                }
            }
        }
    }
}

fn glyph_5x7(ch: u8) -> [u8; 7] {
    match ch.to_ascii_uppercase() {
        b'0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
        b'1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
        b'2' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F],
        b'3' => [0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E],
        b'4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
        b'5' => [0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E],
        b'6' => [0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E],
        b'7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
        b'8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
        b'9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C],
        b'A' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        b'B' => [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
        b'C' => [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
        b'D' => [0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C],
        b'E' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
        b'F' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
        b'G' => [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F],
        b'H' => [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
        b'I' => [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
        b'J' => [0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C],
        b'K' => [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
        b'L' => [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
        b'M' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
        b'N' => [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
        b'O' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        b'P' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
        b'Q' => [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
        b'R' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
        b'S' => [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
        b'T' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        b'U' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
        b'V' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04],
        b'W' => [0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11],
        b'X' => [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
        b'Y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
        b'Z' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
        b'#' => [0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A],
        b':' => [0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00],
        b'.' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
        b',' => [0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08],
        b'-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
        b'+' => [0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00],
        b'/' => [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
        b'|' => [0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
        b'_' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F],
        b'[' => [0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E],
        b']' => [0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E],
        b'(' => [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
        b')' => [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
        b'=' => [0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00],
        b' ' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
        _ => [0x0E, 0x11, 0x02, 0x04, 0x04, 0x00, 0x04],
    }
}

pub fn encode_base64(bytes: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let n = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((n >> 18) & 63) as usize] as char);
        out.push(TABLE[((n >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 { TABLE[((n >> 6) & 63) as usize] as char } else { '=' });
        out.push(if chunk.len() > 2 { TABLE[(n & 63) as usize] as char } else { '=' });
    }
    out
}
