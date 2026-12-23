use std::fs::File;
use std::io::BufWriter;
use std::path::Path;

use vsscope_proto::CropRect;
use vsscope_vs_sys::VsFrameRef;

pub fn write_rgb24_png(
    frame: &VsFrameRef,
    path: &Path,
    crop: Option<CropRect>,
) -> Result<(u32, u32), Box<dyn std::error::Error>> {
    let full_w = frame.width(0);
    let full_h = frame.height(0);
    let c = crop.unwrap_or_default();
    if c.left + c.right >= full_w || c.top + c.bottom >= full_h {
        return Err(format!("Crop {:?} exceeds frame dimensions {}x{}", c, full_w, full_h).into());
    }

    let out_w = full_w - c.left - c.right;
    let out_h = full_h - c.top - c.bottom;
    let r_plane = frame.plane_bytes(0).ok_or("Missing R plane")?;
    let g_plane = frame.plane_bytes(1).ok_or("Missing G plane")?;
    let b_plane = frame.plane_bytes(2).ok_or("Missing B plane")?;
    let stride = frame.stride(0);

    let mut rgb = vec![0u8; (out_w as usize) * (out_h as usize) * 3];
    for y in 0..out_h as usize {
        let src_row = (y + c.top as usize) * stride + c.left as usize;
        let dst_row = y * (out_w as usize) * 3;
        for x in 0..out_w as usize {
            let si = src_row + x;
            let di = dst_row + x * 3;
            rgb[di] = r_plane[si];
            rgb[di + 1] = g_plane[si];
            rgb[di + 2] = b_plane[si];
        }
    }

    if let Some(parent) = path.parent()
        && !parent.as_os_str().is_empty()
    {
        std::fs::create_dir_all(parent)?;
    }

    let file = File::create(path)?;
    let writer = BufWriter::new(file);
    let mut encoder = png::Encoder::new(writer, out_w, out_h);
    encoder.set_color(png::ColorType::Rgb);
    encoder.set_depth(png::BitDepth::Eight);
    encoder.set_compression(png::Compression::Fast);
    encoder.set_filter(png::FilterType::Sub);
    let mut png_writer = encoder.write_header()?;
    png_writer.write_image_data(&rgb)?;
    Ok((out_w, out_h))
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
