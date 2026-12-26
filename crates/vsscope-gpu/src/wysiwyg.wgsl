struct RenderUniforms {
    width: u32,
    height: u32,
    chroma_w: u32,
    chroma_h: u32,
    color_family: u32,     // 1=Gray, 2=RGB, 3=YUV
    bits_per_sample: u32,
    sample_type: u32,      // 0=Int, 1=Float
    subsampling_w: u32,
    subsampling_h: u32,
    matrix: i32,
    full_range: u32,
    transfer: i32,
    chroma_location: i32,  // 0=left, 1=center, 2=top_left, 3=top, 4=bottom_left, 5=bottom
    chroma_kernel: u32,    // 0=Point, 1=Bilinear, 2=Bicubic, 3=Spline36
    tone_map_mode: u32,    // 0=Passthrough, 1=BT.2390, 2=Mobius, 3=Reinhard, 4=Clip, 5=NitHeatmap
    plane_mode: u32,       // 0=Color, 1=P0, 2=P1, 3=P2, 4=Alpha, 5=SplitPlanes
    display_filter: u32,   // 0=None, 1=ShadowBoost, 2=Solar, 3=EdgeHighlight, 4=LegalRangeAlert
    dither_mode: u32,      // 0=None, 1=Ordered
    separate_fields: u32,
    alpha_mode: u32,       // 0=None, 1=Checkerboard, 2=MaskTint, 3=AlphaPlane
    raw_scale: f32,        // 255.0 for R8_UNORM, 65535.0 for R16_UNORM, 1.0 for float textures
    target_peak_nits: f32,
    source_peak_nits: f32,
    subpixel_x: f32,
    subpixel_y: f32,
    alpha_raw_scale: f32,
    alpha_max_int: f32,
    alpha_sample_type: u32,
    filter_gain: f32,
    primaries: i32,
    field_based: i32,
    has_alpha_tex: u32,
};

@group(0) @binding(0) var<uniform> u: RenderUniforms;
@group(0) @binding(1) var plane0: texture_2d<f32>;
@group(0) @binding(2) var plane1: texture_2d<f32>;
@group(0) @binding(3) var plane2: texture_2d<f32>;
@group(0) @binding(4) var out_img: texture_storage_2d<rgba8unorm, write>;
@group(0) @binding(5) var alpha_tex: texture_2d<f32>;

// 12x12 shared chroma tile covers an entire 16x16 luma workgroup for 4:2:0 4x4 Bicubic ([-2..+9]).
var<workgroup> wg_u: array<f32, 144>;
var<workgroup> wg_v: array<f32, 144>;

fn read_elem_p0(x: i32, y: i32) -> f32 {
    let cx = clamp(x, 0, i32(u.width) - 1);
    let cy = clamp(y, 0, i32(u.height) - 1);
    return textureLoad(plane0, vec2<i32>(cx, cy), 0).r * u.raw_scale;
}

fn read_elem_p1(x: i32, y: i32) -> f32 {
    let cx = clamp(x, 0, i32(u.chroma_w) - 1);
    let cy = clamp(y, 0, i32(u.chroma_h) - 1);
    return textureLoad(plane1, vec2<i32>(cx, cy), 0).r * u.raw_scale;
}

fn read_elem_p2(x: i32, y: i32) -> f32 {
    let cx = clamp(x, 0, i32(u.chroma_w) - 1);
    let cy = clamp(y, 0, i32(u.chroma_h) - 1);
    return textureLoad(plane2, vec2<i32>(cx, cy), 0).r * u.raw_scale;
}

fn sample_p0(px: f32, py: f32, ix: i32, iy: i32, has_shift: bool) -> f32 {
    if (!has_shift) {
        return read_elem_p0(ix, iy);
    }
    let x0 = i32(floor(px));
    let y0 = i32(floor(py));
    let fx = px - f32(x0);
    let fy = py - f32(y0);
    return mix(
        mix(read_elem_p0(x0, y0), read_elem_p0(x0 + 1, y0), fx),
        mix(read_elem_p0(x0, y0 + 1), read_elem_p0(x0 + 1, y0 + 1), fx),
        fy
    );
}

fn sample_p1(px: f32, py: f32, ix: i32, iy: i32, has_shift: bool) -> f32 {
    if (!has_shift) {
        return read_elem_p1(ix, iy);
    }
    let x0 = i32(floor(px));
    let y0 = i32(floor(py));
    let fx = px - f32(x0);
    let fy = py - f32(y0);
    return mix(
        mix(read_elem_p1(x0, y0), read_elem_p1(x0 + 1, y0), fx),
        mix(read_elem_p1(x0, y0 + 1), read_elem_p1(x0 + 1, y0 + 1), fx),
        fy
    );
}

fn sample_p2(px: f32, py: f32, ix: i32, iy: i32, has_shift: bool) -> f32 {
    if (!has_shift) {
        return read_elem_p2(ix, iy);
    }
    let x0 = i32(floor(px));
    let y0 = i32(floor(py));
    let fx = px - f32(x0);
    let fy = py - f32(y0);
    return mix(
        mix(read_elem_p2(x0, y0), read_elem_p2(x0 + 1, y0), fx),
        mix(read_elem_p2(x0, y0 + 1), read_elem_p2(x0 + 1, y0 + 1), fx),
        fy
    );
}

fn sample_rgb(px: f32, py: f32, ix: i32, iy: i32, has_shift: bool) -> vec3<f32> {
    if (!has_shift) {
        return vec3<f32>(read_elem_p0(ix, iy), read_elem_p1(ix, iy), read_elem_p2(ix, iy));
    }
    let x0 = i32(floor(px));
    let y0 = i32(floor(py));
    let fx = px - f32(x0);
    let fy = py - f32(y0);
    let r = mix(mix(read_elem_p0(x0, y0), read_elem_p0(x0 + 1, y0), fx),
                mix(read_elem_p0(x0, y0 + 1), read_elem_p0(x0 + 1, y0 + 1), fx), fy);
    let g = mix(mix(read_elem_p1(x0, y0), read_elem_p1(x0 + 1, y0), fx),
                mix(read_elem_p1(x0, y0 + 1), read_elem_p1(x0 + 1, y0 + 1), fx), fy);
    let b = mix(mix(read_elem_p2(x0, y0), read_elem_p2(x0 + 1, y0), fx),
                mix(read_elem_p2(x0, y0 + 1), read_elem_p2(x0 + 1, y0 + 1), fx), fy);
    return vec3<f32>(r, g, b);
}

// Mitchell-Netravali Bicubic (zimg default b=1/3, c=1/3).
fn bicubic_weight(x_in: f32) -> f32 {
    let x = abs(x_in);
    let b = 1.0 / 3.0;
    let c = 1.0 / 3.0;
    if (x < 1.0) {
        return ((12.0 - 9.0 * b - 6.0 * c) * x * x * x
              + (-18.0 + 12.0 * b + 6.0 * c) * x * x
              + (6.0 - 2.0 * b)) / 6.0;
    }
    if (x < 2.0) {
        return ((-b - 6.0 * c) * x * x * x
              + (6.0 * b + 30.0 * c) * x * x
              + (-12.0 * b - 48.0 * c) * x
              + (8.0 * b + 24.0 * c)) / 6.0;
    }
    return 0.0;
}

// 6-tap Spline36 kernel matching zimg.
fn spline36_weight(x_in: f32) -> f32 {
    let x = abs(x_in);
    if (x < 1.0) {
        return ((13.0 / 11.0 * x - 453.0 / 209.0) * x - 3.0 / 209.0) * x + 1.0;
    }
    if (x < 2.0) {
        let t = x - 1.0;
        return ((-6.0 / 11.0 * t + 270.0 / 209.0) * t - 156.0 / 209.0) * t;
    }
    if (x < 3.0) {
        let t = x - 2.0;
        return ((1.0 / 11.0 * t - 45.0 / 209.0) * t + 26.0 / 209.0) * t;
    }
    return 0.0;
}

// Exact chroma sample position per H.273 / zimg _ChromaLocation convention.
fn chroma_coord(px: f32, py: f32) -> vec2<f32> {
    let sx = f32(1u << u.subsampling_w);
    let sy = f32(1u << u.subsampling_h);
    var off_x: f32 = 0.0;
    var off_y: f32 = 0.0;
    if (u.subsampling_w > 0u && (u.chroma_location == 1 || u.chroma_location == 3 || u.chroma_location == 5)) {
        off_x = 0.5 - 0.5 / sx;
    }
    if (u.subsampling_h > 0u) {
        if (u.chroma_location == 0 || u.chroma_location == 1) {
            off_y = 0.5 - 0.5 / sy;
        } else if (u.chroma_location == 4 || u.chroma_location == 5) {
            off_y = 1.0 - 1.0 / sy;
        }
    }
    return vec2<f32>(px / sx - off_x, py / sy - off_y);
}

fn sample_chroma_pair(c: vec2<f32>, has_shift: bool) -> vec2<f32> {
    if ((u.subsampling_w == 0u && u.subsampling_h == 0u && !has_shift) || u.chroma_kernel == 0u) {
        let ix = i32(round(c.x));
        let iy = i32(round(c.y));
        return vec2<f32>(read_elem_p1(ix, iy), read_elem_p2(ix, iy));
    }
    let x0 = i32(floor(c.x));
    let y0 = i32(floor(c.y));
    let fx = c.x - f32(x0);
    let fy = c.y - f32(y0);

    if (u.chroma_kernel == 1u) {
        return vec2<f32>(
            mix(mix(read_elem_p1(x0, y0), read_elem_p1(x0 + 1, y0), fx),
                mix(read_elem_p1(x0, y0 + 1), read_elem_p1(x0 + 1, y0 + 1), fx), fy),
            mix(mix(read_elem_p2(x0, y0), read_elem_p2(x0 + 1, y0), fx),
                mix(read_elem_p2(x0, y0 + 1), read_elem_p2(x0 + 1, y0 + 1), fx), fy)
        );
    }

    if (u.chroma_kernel == 3u) {
        var wx: array<f32, 6>;
        var wy: array<f32, 6>;
        var sx_sum: f32 = 0.0;
        var sy_sum: f32 = 0.0;
        for (var i: i32 = 0; i < 6; i = i + 1) {
            let d = f32(i - 2);
            wx[i] = spline36_weight(d - fx);
            wy[i] = spline36_weight(d - fy);
            sx_sum = sx_sum + wx[i];
            sy_sum = sy_sum + wy[i];
        }
        var acc_u: f32 = 0.0;
        var acc_v: f32 = 0.0;
        for (var j: i32 = 0; j < 6; j = j + 1) {
            let yy = y0 + j - 2;
            var ru: f32 = 0.0;
            var rv: f32 = 0.0;
            for (var i: i32 = 0; i < 6; i = i + 1) {
                let xx = x0 + i - 2;
                ru = ru + read_elem_p1(xx, yy) * wx[i];
                rv = rv + read_elem_p2(xx, yy) * wx[i];
            }
            acc_u = acc_u + ru * wy[j];
            acc_v = acc_v + rv * wy[j];
        }
        return vec2<f32>(acc_u, acc_v) / max(sx_sum * sy_sum, 1e-6);
    }

    let wx = vec4<f32>(
        bicubic_weight(-1.0 - fx),
        bicubic_weight( 0.0 - fx),
        bicubic_weight( 1.0 - fx),
        bicubic_weight( 2.0 - fx)
    );
    let wy = vec4<f32>(
        bicubic_weight(-1.0 - fy),
        bicubic_weight( 0.0 - fy),
        bicubic_weight( 1.0 - fy),
        bicubic_weight( 2.0 - fy)
    );
    var acc_u: f32 = 0.0;
    var acc_v: f32 = 0.0;
    for (var j: i32 = 0; j < 4; j = j + 1) {
        let yy = y0 + j - 1;
        let ru = read_elem_p1(x0 - 1, yy) * wx.x + read_elem_p1(x0, yy) * wx.y
               + read_elem_p1(x0 + 1, yy) * wx.z + read_elem_p1(x0 + 2, yy) * wx.w;
        let rv = read_elem_p2(x0 - 1, yy) * wx.x + read_elem_p2(x0, yy) * wx.y
               + read_elem_p2(x0 + 1, yy) * wx.z + read_elem_p2(x0 + 2, yy) * wx.w;
        acc_u = acc_u + ru * wy[j];
        acc_v = acc_v + rv * wy[j];
    }
    let wsum = (wx.x + wx.y + wx.z + wx.w) * (wy.x + wy.y + wy.z + wy.w);
    return vec2<f32>(acc_u, acc_v) / max(wsum, 1e-6);
}

fn pq_to_nits(v: vec3<f32>) -> vec3<f32> {
    let m1 = 0.1593017578125;
    let m2 = 78.84375;
    let c1 = 0.8359375;
    let c2 = 18.8515625;
    let c3 = 18.6875;
    let vp = pow(max(v, vec3<f32>(0.0)), vec3<f32>(1.0 / m2));
    let num = max(vp - c1, vec3<f32>(0.0));
    let den = max(c2 - c3 * vp, vec3<f32>(1e-6));
    return pow(num / den, vec3<f32>(1.0 / m1)) * 10000.0;
}

fn pq_to_nits_scalar(v: f32) -> f32 {
    let m1 = 0.1593017578125;
    let m2 = 78.84375;
    let c1 = 0.8359375;
    let c2 = 18.8515625;
    let c3 = 18.6875;
    let vp = pow(max(v, 0.0), 1.0 / m2);
    let num = max(vp - c1, 0.0);
    let den = max(c2 - c3 * vp, 1e-6);
    return pow(num / den, 1.0 / m1) * 10000.0;
}

fn nits_to_pq(nits: f32) -> f32 {
    let m1 = 0.1593017578125;
    let m2 = 78.84375;
    let c1 = 0.8359375;
    let c2 = 18.8515625;
    let c3 = 18.6875;
    let y = pow(clamp(nits / 10000.0, 0.0, 1.0), m1);
    return pow((c1 + c2 * y) / (1.0 + c3 * y), m2);
}

fn hlg_to_nits(v: vec3<f32>) -> vec3<f32> {
    let a = 0.17883277;
    let b = 0.28466892;
    let c = 0.55991073;
    var lin = vec3<f32>(0.0);
    for (var ch: u32 = 0u; ch < 3u; ch = ch + 1u) {
        let e = clamp(v[ch], 0.0, 1.0);
        lin[ch] = select((exp((e - c) / a) + b) / 12.0, (e * e) / 3.0, e <= 0.5);
    }
    let ys = dot(lin, vec3<f32>(0.2627, 0.6780, 0.0593));
    return lin * pow(max(ys, 1e-6), 0.2) * 1000.0;
}

// ITU-R BT.2390 EETF in PQ domain.
fn bt2390_eetf(e_pq: f32, max_lum_pq: f32, target_pq: f32) -> f32 {
    let e1 = clamp(e_pq / max(max_lum_pq, 1e-5), 0.0, 1.0);
    let max_l = clamp(target_pq / max(max_lum_pq, 1e-5), 0.01, 1.0);
    let ks = 1.5 * max_l - 0.5;
    if (e1 < ks) {
        return e1 * max_lum_pq;
    }
    let t = (e1 - ks) / max(1.0 - ks, 1e-5);
    let t2 = t * t;
    let t3 = t2 * t;
    let p = (2.0 * t3 - 3.0 * t2 + 1.0) * ks
          + (t3 - 2.0 * t2 + t) * (1.0 - ks)
          + (-2.0 * t3 + 3.0 * t2) * max_l;
    return p * max_lum_pq;
}

fn mobius_tonemap(x: f32, peak: f32) -> f32 {
    let j = 0.3;
    if (peak <= 1.001 || x <= j) {
        return min(x, 1.0);
    }
    let a = -j * j * (peak - 1.0) / (j * j - 2.0 * j + peak);
    let b = (j * j - 2.0 * j * peak + peak) / max(peak - 1.0, 1e-5);
    return (b * b + 2.0 * b * j + j * j) / max(b - a, 1e-5) * (x + a) / (x + b);
}

fn bt2020_to_bt709(rgb2020: vec3<f32>) -> vec3<f32> {
    return vec3<f32>(
         1.6604910 * rgb2020.r - 0.5876411 * rgb2020.g - 0.0728499 * rgb2020.b,
        -0.1245505 * rgb2020.r + 1.1328999 * rgb2020.g - 0.0083494 * rgb2020.b,
        -0.0181508 * rgb2020.r - 0.1005789 * rgb2020.g + 1.1187297 * rgb2020.b
    );
}

fn p3_to_bt709(rgb_p3: vec3<f32>) -> vec3<f32> {
    return vec3<f32>(
         1.2249401 * rgb_p3.r - 0.2249401 * rgb_p3.g,
        -0.0420569 * rgb_p3.r + 1.0420569 * rgb_p3.g,
        -0.0196376 * rgb_p3.r - 0.0786361 * rgb_p3.g + 1.0982737 * rgb_p3.b
    );
}

fn map_primaries_to_bt709(lin_rgb: vec3<f32>, primaries: i32) -> vec3<f32> {
    if (primaries == 9) {
        return bt2020_to_bt709(lin_rgb);
    }
    if (primaries == 11 || primaries == 12) {
        return p3_to_bt709(lin_rgb);
    }
    return lin_rgb;
}

fn linear_to_srgb(v: vec3<f32>) -> vec3<f32> {
    var out = vec3<f32>(0.0);
    for (var ch: u32 = 0u; ch < 3u; ch = ch + 1u) {
        let x = clamp(v[ch], 0.0, 1.0);
        out[ch] = select(1.055 * pow(x, 1.0 / 2.4) - 0.055, 12.92 * x, x <= 0.0031308);
    }
    return out;
}

fn nit_false_color(nits: f32) -> vec3<f32> {
    if (nits <= 10.0)   { return vec3<f32>(0.08, 0.08, 0.18); }
    if (nits <= 100.0)  { return vec3<f32>(0.15, 0.45, 0.78); }
    if (nits <= 203.0)  { return vec3<f32>(0.12, 0.75, 0.55); }
    if (nits <= 400.0)  { return vec3<f32>(0.45, 0.88, 0.22); }
    if (nits <= 1000.0) { return vec3<f32>(0.96, 0.82, 0.12); }
    if (nits <= 4000.0) { return vec3<f32>(0.96, 0.30, 0.08); }
    return vec3<f32>(1.0, 0.15, 0.85);
}

fn ordered_dither_4x4(x: u32, y: u32) -> f32 {
    let idx = ((y & 3u) << 2u) | (x & 3u);
    var m: f32 = 0.0;
    switch (idx) {
        case 0u:  { m =  0.0; } case 1u:  { m =  8.0; } case 2u:  { m =  2.0; } case 3u:  { m = 10.0; }
        case 4u:  { m = 12.0; } case 5u:  { m =  4.0; } case 6u:  { m = 14.0; } case 7u:  { m =  6.0; }
        case 8u:  { m =  3.0; } case 9u:  { m = 11.0; } case 10u: { m =  1.0; } case 11u: { m =  9.0; }
        case 12u: { m = 15.0; } case 13u: { m =  7.0; } case 14u: { m = 13.0; } default:  { m =  5.0; }
    }
    return ((m + 0.5) / 16.0 - 0.5) / 255.0;
}

fn sample_chroma_bicubic_tile(c: vec2<f32>, tile_ox: i32, tile_oy: i32) -> vec2<f32> {
    let x0 = i32(floor(c.x));
    let y0 = i32(floor(c.y));
    let fx = c.x - f32(x0);
    let fy = c.y - f32(y0);
    let lx = x0 - tile_ox;
    let ly = y0 - tile_oy;
    let wx = vec4<f32>(
        bicubic_weight(-1.0 - fx),
        bicubic_weight( 0.0 - fx),
        bicubic_weight( 1.0 - fx),
        bicubic_weight( 2.0 - fx)
    );
    let wy = vec4<f32>(
        bicubic_weight(-1.0 - fy),
        bicubic_weight( 0.0 - fy),
        bicubic_weight( 1.0 - fy),
        bicubic_weight( 2.0 - fy)
    );
    var acc_u: f32 = 0.0;
    var acc_v: f32 = 0.0;
    for (var j: i32 = 0; j < 4; j = j + 1) {
        let row = u32((ly + j - 1) * 12 + (lx - 1));
        let ru = wg_u[row] * wx.x + wg_u[row + 1u] * wx.y + wg_u[row + 2u] * wx.z + wg_u[row + 3u] * wx.w;
        let rv = wg_v[row] * wx.x + wg_v[row + 1u] * wx.y + wg_v[row + 2u] * wx.z + wg_v[row + 3u] * wx.w;
        acc_u = acc_u + ru * wy[j];
        acc_v = acc_v + rv * wy[j];
    }
    let wsum = (wx.x + wx.y + wx.z + wx.w) * (wy.x + wy.y + wy.z + wy.w);
    return vec2<f32>(acc_u, acc_v) / max(wsum, 1e-6);
}

@compute @workgroup_size(16, 16, 1)
fn main(
    @builtin(global_invocation_id) gid: vec3<u32>,
    @builtin(local_invocation_index) lidx: u32,
    @builtin(workgroup_id) wgid: vec3<u32>,
) {
    let has_shift = abs(u.subpixel_x) >= 1e-4 || abs(u.subpixel_y) >= 1e-4;
    let use_tile = u.color_family == 3u
        && u.subsampling_w == 1u
        && u.subsampling_h == 1u
        && u.chroma_kernel == 2u
        && u.separate_fields == 0u
        && !has_shift
        && (u.plane_mode == 0u || u.plane_mode == 2u || u.plane_mode == 3u)
        && u.display_filter != 4u;

    let tile_ox = i32(wgid.x * 8u) - 2;
    let tile_oy = i32(wgid.y * 8u) - 2;
    if (use_tile) {
        if (lidx < 144u) {
            let tx = i32(lidx % 12u) + tile_ox;
            let ty = i32(lidx / 12u) + tile_oy;
            wg_u[lidx] = read_elem_p1(tx, ty);
            wg_v[lidx] = read_elem_p2(tx, ty);
        }
        workgroupBarrier();
    }

    if (gid.x >= u.width || gid.y >= u.height) {
        return;
    }

    var src_y_int = i32(gid.y);
    if (u.separate_fields != 0u) {
        let is_bff = u.field_based == 1;
        let first_h = select(i32((u.height + 1u) >> 1u), i32(u.height >> 1u), is_bff);
        let in_first = src_y_int < first_h;
        let first_parity = select(0, 1, is_bff);
        let second_parity = 1 - first_parity;
        src_y_int = select(
            (src_y_int - first_h) * 2 + second_parity,
            src_y_int * 2 + first_parity,
            in_first
        );
        src_y_int = clamp(src_y_int, 0, i32(u.height) - 1);
    }

    let px = f32(gid.x) + u.subpixel_x;
    let py = f32(src_y_int) + u.subpixel_y;
    let shift = i32(u.bits_per_sample) - 8;
    let scale_bits = f32(1u << u32(clamp(shift, 0, 16)));
    let max_int = f32((1u << min(u.bits_per_sample, 16u)) - 1u);

    var rgb = vec3<f32>(0.0);
    var split_allow_tonemap = false;
    var is_split_divider = false;

    if (u.plane_mode == 5u) {
        // Split Planes: 2x2 grid (P0 | P1 / P2 | Color or Alpha) for 3-plane formats,
        // or 1x2 horizontal split (Y | Alpha) for Gray + Alpha.
        let mid_x = u.width >> 1u;
        let mid_y = u.height >> 1u;
        if (u.color_family == 1u) {
            if (u.has_alpha_tex != 0u) {
                if (gid.x == mid_x) {
                    rgb = vec3<f32>(0.34, 0.37, 0.42);
                    is_split_divider = true;
                } else {
                    let is_right = gid.x > mid_x;
                    let lx = select(gid.x, gid.x - mid_x - 1u, is_right);
                    let qw = select(mid_x, max(u.width - mid_x - 1u, 1u), is_right);
                    let sx = clamp((f32(lx) + 0.5) * f32(u.width) / max(f32(qw), 1.0) - 0.5 + u.subpixel_x, 0.0, f32(u.width - 1u));
                    if (!is_right) {
                        let raw_val = sample_p0(sx, py, i32(round(sx)), src_y_int, true);
                        let v = select(raw_val / max_int, clamp(raw_val, 0.0, 1.0), u.sample_type == 1u);
                        rgb = vec3<f32>(v, v, v);
                    } else {
                        let adim = textureDimensions(alpha_tex);
                        let ax = clamp(i32(round(sx) * f32(adim.x) / max(f32(u.width), 1.0)), 0, i32(adim.x) - 1);
                        let ay = clamp(i32(u32(src_y_int) * adim.y / max(u.height, 1u)), 0, i32(adim.y) - 1);
                        let a_raw = textureLoad(alpha_tex, vec2<i32>(ax, ay), 0).r * u.alpha_raw_scale;
                        let a_norm = clamp(select(a_raw / max(u.alpha_max_int, 1.0), a_raw, u.alpha_sample_type == 1u), 0.0, 1.0);
                        rgb = vec3<f32>(a_norm, a_norm, a_norm);
                    }
                }
            } else {
                let raw_val = sample_p0(px, py, i32(gid.x), src_y_int, has_shift);
                let v = select(raw_val / max_int, clamp(raw_val, 0.0, 1.0), u.sample_type == 1u);
                rgb = vec3<f32>(v, v, v);
            }
        } else if (gid.x == mid_x || gid.y == mid_y) {
            rgb = vec3<f32>(0.34, 0.37, 0.42);
            is_split_divider = true;
        } else {
            let is_right = gid.x > mid_x;
            let is_bottom = gid.y > mid_y;
            let lx = select(gid.x, gid.x - mid_x - 1u, is_right);
            let ly = select(gid.y, gid.y - mid_y - 1u, is_bottom);
            let qw = select(mid_x, max(u.width - mid_x - 1u, 1u), is_right);
            let qh = select(mid_y, max(u.height - mid_y - 1u, 1u), is_bottom);
            let sx = clamp((f32(lx) + 0.5) * f32(u.width) / max(f32(qw), 1.0) - 0.5 + u.subpixel_x, 0.0, f32(u.width - 1u));
            var sy = clamp((f32(ly) + 0.5) * f32(u.height) / max(f32(qh), 1.0) - 0.5 + u.subpixel_y, 0.0, f32(u.height - 1u));
            if (u.separate_fields != 0u) {
                let is_bff = u.field_based == 1;
                let first_h = select(i32((u.height + 1u) >> 1u), i32(u.height >> 1u), is_bff);
                let sy_i = i32(round(sy));
                let in_first = sy_i < first_h;
                let first_parity = select(0, 1, is_bff);
                let second_parity = 1 - first_parity;
                let mapped_y = select(
                    (sy_i - first_h) * 2 + second_parity,
                    sy_i * 2 + first_parity,
                    in_first
                );
                sy = f32(clamp(mapped_y, 0, i32(u.height) - 1)) + u.subpixel_y;
            }
            let isx = i32(round(sx));
            let isy = i32(round(sy));

            if (!is_right && !is_bottom) {
                // Q0 (Top-Left): Plane 0 (Y / R)
                let raw_val = sample_p0(sx, sy, isx, isy, true);
                let v = select(raw_val / max_int, clamp(raw_val, 0.0, 1.0), u.sample_type == 1u);
                rgb = vec3<f32>(v, v, v);
            } else if (is_right && !is_bottom) {
                // Q1 (Top-Right): Plane 1 (U / G)
                var raw_val: f32 = 0.0;
                if (u.color_family == 2u) {
                    raw_val = sample_p1(sx, sy, isx, isy, true);
                } else {
                    raw_val = sample_chroma_pair(chroma_coord(sx, sy), true).x;
                }
                let is_fc = u.sample_type == 1u && u.color_family == 3u;
                let fv = clamp(select(raw_val, raw_val + 0.5, is_fc), 0.0, 1.0);
                let v = select(raw_val / max_int, fv, u.sample_type == 1u);
                rgb = vec3<f32>(v, v, v);
            } else if (!is_right && is_bottom) {
                // Q2 (Bottom-Left): Plane 2 (V / B)
                var raw_val: f32 = 0.0;
                if (u.color_family == 2u) {
                    raw_val = sample_p2(sx, sy, isx, isy, true);
                } else {
                    raw_val = sample_chroma_pair(chroma_coord(sx, sy), true).y;
                }
                let is_fc = u.sample_type == 1u && u.color_family == 3u;
                let fv = clamp(select(raw_val, raw_val + 0.5, is_fc), 0.0, 1.0);
                let v = select(raw_val / max_int, fv, u.sample_type == 1u);
                rgb = vec3<f32>(v, v, v);
            } else if (u.has_alpha_tex != 0u) {
                // Q3 (Bottom-Right): Alpha when clip has alpha
                let adim = textureDimensions(alpha_tex);
                let ax = clamp(i32(sx * f32(adim.x) / max(f32(u.width), 1.0)), 0, i32(adim.x) - 1);
                let ay = clamp(i32(sy * f32(adim.y) / max(f32(u.height), 1.0)), 0, i32(adim.y) - 1);
                let a_raw = textureLoad(alpha_tex, vec2<i32>(ax, ay), 0).r * u.alpha_raw_scale;
                let a_norm = clamp(select(a_raw / max(u.alpha_max_int, 1.0), a_raw, u.alpha_sample_type == 1u), 0.0, 1.0);
                rgb = vec3<f32>(a_norm, a_norm, a_norm);
            } else {
                // Q3 (Bottom-Right): Color composite reference
                split_allow_tonemap = true;
                if (u.color_family == 2u) {
                    let raw_rgb = sample_rgb(sx, sy, isx, isy, true);
                    if (u.sample_type == 1u) {
                        rgb = raw_rgb;
                    } else if (u.full_range != 0u) {
                        rgb = raw_rgb / max_int;
                    } else {
                        rgb = (raw_rgb - vec3<f32>(16.0 * scale_bits)) / (219.0 * scale_bits);
                    }
                } else {
                    let raw_y = sample_p0(sx, sy, isx, isy, true);
                    let uv = sample_chroma_pair(chroma_coord(sx, sy), true);
                    var yn: f32 = 0.0;
                    var cb: f32 = 0.0;
                    var cr: f32 = 0.0;
                    if (u.sample_type == 1u) {
                        yn = raw_y;
                        cb = uv.x;
                        cr = uv.y;
                    } else if (u.full_range != 0u) {
                        yn = raw_y / max_int;
                        cb = (uv.x - 128.0 * scale_bits) / max_int;
                        cr = (uv.y - 128.0 * scale_bits) / max_int;
                    } else {
                        yn = (raw_y - 16.0 * scale_bits) / (219.0 * scale_bits);
                        cb = (uv.x - 128.0 * scale_bits) / (224.0 * scale_bits);
                        cr = (uv.y - 128.0 * scale_bits) / (224.0 * scale_bits);
                    }
                    if (u.matrix == 8) {
                        let tmp = yn - cb;
                        rgb = vec3<f32>(tmp + cr, yn + cb, tmp - cr);
                    } else {
                        var kr: f32 = 0.2126;
                        var kb: f32 = 0.0722;
                        if (u.matrix == 9 || u.matrix == 10) {
                            kr = 0.2627;
                            kb = 0.0593;
                        } else if (u.matrix == 4) {
                            kr = 0.3000;
                            kb = 0.1100;
                        } else if (u.matrix == 5 || u.matrix == 6) {
                            kr = 0.2990;
                            kb = 0.1140;
                        } else if (u.matrix == 7) {
                            kr = 0.2120;
                            kb = 0.0870;
                        }
                        let kg = 1.0 - kr - kb;
                        rgb = vec3<f32>(
                            yn + 2.0 * (1.0 - kr) * cr,
                            yn - (2.0 * kb * (1.0 - kb) / kg) * cb - (2.0 * kr * (1.0 - kr) / kg) * cr,
                            yn + 2.0 * (1.0 - kb) * cb
                        );
                    }
                }
            }
        }
    } else if (u.plane_mode >= 1u && u.plane_mode <= 4u) {
        var raw_val: f32 = 0.0;
        if (u.plane_mode == 1u || u.plane_mode == 4u) {
            raw_val = sample_p0(px, py, i32(gid.x), src_y_int, has_shift);
        } else {
            let cc = chroma_coord(px, py);
            var uv: vec2<f32>;
            if (use_tile) {
                uv = sample_chroma_bicubic_tile(cc, tile_ox, tile_oy);
            } else {
                uv = sample_chroma_pair(cc, has_shift);
            }
            raw_val = select(uv.x, uv.y, u.plane_mode == 3u);
        }
        let is_float_chroma = u.sample_type == 1u && u.color_family == 3u && (u.plane_mode == 2u || u.plane_mode == 3u);
        let float_v = clamp(select(raw_val, raw_val + 0.5, is_float_chroma), 0.0, 1.0);
        let v = select(raw_val / max_int, float_v, u.sample_type == 1u);
        rgb = vec3<f32>(v, v, v);
    } else if (u.display_filter == 4u) {
        let low_y = 16.0 * scale_bits;
        let high_y = 235.0 * scale_bits;
        let low_c = 16.0 * scale_bits;
        let high_c = 240.0 * scale_bits;
        if (u.color_family == 2u) {
            let raw_rgb = sample_rgb(px, py, i32(gid.x), src_y_int, false);
            if (u.sample_type == 1u) {
                let luma = dot(clamp(raw_rgb, vec3<f32>(0.0), vec3<f32>(1.0)), vec3<f32>(0.2126, 0.7152, 0.0722));
                let g = clamp(luma * 158.0 + 26.0, 26.0, 184.0) / 255.0;
                let any_low = raw_rgb.r < -0.0001 || raw_rgb.g < -0.0001 || raw_rgb.b < -0.0001;
                let any_high = raw_rgb.r > 1.0001 || raw_rgb.g > 1.0001 || raw_rgb.b > 1.0001;
                rgb = select(
                    select(vec3<f32>(g, g, g), vec3<f32>(1.0, 41.0 / 255.0, 41.0 / 255.0), any_high),
                    vec3<f32>(0.0, 184.0 / 255.0, 1.0),
                    any_low
                );
            } else if (u.full_range != 0u) {
                let norm_rgb = clamp(raw_rgb / max_int, vec3<f32>(0.0), vec3<f32>(1.0));
                let luma = dot(norm_rgb, vec3<f32>(0.2126, 0.7152, 0.0722));
                let g = clamp(luma * 158.0 + 26.0, 26.0, 184.0) / 255.0;
                let any_high = raw_rgb.r > max_int + 0.5 || raw_rgb.g > max_int + 0.5 || raw_rgb.b > max_int + 0.5;
                rgb = select(vec3<f32>(g, g, g), vec3<f32>(1.0, 41.0 / 255.0, 41.0 / 255.0), any_high);
            } else {
                let norm_rgb = clamp((raw_rgb - vec3<f32>(low_y)) / max(high_y - low_y, 1.0), vec3<f32>(0.0), vec3<f32>(1.0));
                let luma = dot(norm_rgb, vec3<f32>(0.2126, 0.7152, 0.0722));
                let g = clamp(luma * 158.0 + 26.0, 26.0, 184.0) / 255.0;
                let any_low = raw_rgb.r < low_y || raw_rgb.g < low_y || raw_rgb.b < low_y;
                let any_high = raw_rgb.r > high_y || raw_rgb.g > high_y || raw_rgb.b > high_y;
                rgb = select(
                    select(vec3<f32>(g, g, g), vec3<f32>(1.0, 41.0 / 255.0, 41.0 / 255.0), any_high),
                    vec3<f32>(0.0, 184.0 / 255.0, 1.0),
                    any_low
                );
            }
        } else {
            let raw_y = read_elem_p0(i32(gid.x), src_y_int);
            var chroma_low = false;
            var chroma_high = false;
            if (u.color_family == 3u) {
                let cc = chroma_coord(f32(gid.x), f32(src_y_int));
                let cx = i32(round(cc.x));
                let cy = i32(round(cc.y));
                let uv = vec2<f32>(read_elem_p1(cx, cy), read_elem_p2(cx, cy));
                if (u.sample_type == 1u) {
                    chroma_low = uv.x < -0.5001 || uv.y < -0.5001;
                    chroma_high = uv.x > 0.5001 || uv.y > 0.5001;
                } else {
                    chroma_low = uv.x < low_c || uv.y < low_c;
                    chroma_high = uv.x > high_c || uv.y > high_c;
                }
            }
            if (u.sample_type == 1u) {
                let g = clamp(raw_y * 158.0 + 26.0, 26.0, 184.0) / 255.0;
                rgb = select(
                    select(vec3<f32>(g, g, g), vec3<f32>(1.0, 41.0 / 255.0, 41.0 / 255.0), raw_y > 1.0001 || chroma_high),
                    vec3<f32>(0.0, 184.0 / 255.0, 1.0),
                    raw_y < -0.0001 || chroma_low
                );
            } else {
                let g = clamp((raw_y - low_y) / max(high_y - low_y, 1.0) * 158.0 + 26.0, 26.0, 184.0) / 255.0;
                rgb = select(
                    select(vec3<f32>(g, g, g), vec3<f32>(1.0, 41.0 / 255.0, 41.0 / 255.0), raw_y > high_y || chroma_high),
                    vec3<f32>(0.0, 184.0 / 255.0, 1.0),
                    raw_y < low_y || chroma_low
                );
            }
        }
    } else if (u.color_family == 2u) {
        let raw_rgb = sample_rgb(px, py, i32(gid.x), src_y_int, has_shift);
        if (u.sample_type == 1u) {
            rgb = raw_rgb;
        } else if (u.full_range != 0u) {
            rgb = raw_rgb / max_int;
        } else {
            rgb = (raw_rgb - vec3<f32>(16.0 * scale_bits)) / (219.0 * scale_bits);
        }
    } else if (u.color_family == 1u) {
        let raw_y = sample_p0(px, py, i32(gid.x), src_y_int, has_shift);
        let y_norm = select(
            select((raw_y - 16.0 * scale_bits) / (219.0 * scale_bits), raw_y / max_int, u.full_range != 0u),
            raw_y,
            u.sample_type == 1u
        );
        rgb = vec3<f32>(y_norm, y_norm, y_norm);
    } else {
        let raw_y = sample_p0(px, py, i32(gid.x), src_y_int, has_shift);
        let cc = chroma_coord(px, py);
        var uv: vec2<f32>;
        if (use_tile) {
            uv = sample_chroma_bicubic_tile(cc, tile_ox, tile_oy);
        } else {
            uv = sample_chroma_pair(cc, has_shift);
        }

        var yn: f32 = 0.0;
        var cb: f32 = 0.0;
        var cr: f32 = 0.0;
        if (u.sample_type == 1u) {
            yn = raw_y;
            cb = uv.x;
            cr = uv.y;
        } else if (u.full_range != 0u) {
            yn = raw_y / max_int;
            cb = (uv.x - 128.0 * scale_bits) / max_int;
            cr = (uv.y - 128.0 * scale_bits) / max_int;
        } else {
            yn = (raw_y - 16.0 * scale_bits) / (219.0 * scale_bits);
            cb = (uv.x - 128.0 * scale_bits) / (224.0 * scale_bits);
            cr = (uv.y - 128.0 * scale_bits) / (224.0 * scale_bits);
        }

        if (u.matrix == 8) {
            // YCgCo (H.273 matrix 8)
            let tmp = yn - cb;
            rgb = vec3<f32>(tmp + cr, yn + cb, tmp - cr);
        } else {
            // Exact ITU-T H.273 matrix coefficients matching zimg.
            var kr: f32 = 0.2126;
            var kb: f32 = 0.0722;
            if (u.matrix == 9 || u.matrix == 10) {
                kr = 0.2627;
                kb = 0.0593;
            } else if (u.matrix == 4) {
                kr = 0.3000;
                kb = 0.1100;
            } else if (u.matrix == 5 || u.matrix == 6) {
                kr = 0.2990;
                kb = 0.1140;
            } else if (u.matrix == 7) {
                kr = 0.2120;
                kb = 0.0870;
            }
            let kg = 1.0 - kr - kb;
            rgb = vec3<f32>(
                yn + 2.0 * (1.0 - kr) * cr,
                yn - (2.0 * kb * (1.0 - kb) / kg) * cb - (2.0 * kr * (1.0 - kr) / kg) * cr,
                yn + 2.0 * (1.0 - kb) * cb
            );
        }
    }

    if (u.tone_map_mode != 0u && ((u.plane_mode == 0u && u.display_filter != 4u) || split_allow_tonemap) && (u.transfer == 16 || u.transfer == 18)) {
        let is_hlg = u.transfer == 18;
        var nits_rgb: vec3<f32>;
        if (is_hlg) {
            nits_rgb = hlg_to_nits(rgb);
        } else {
            nits_rgb = pq_to_nits(rgb);
        }
        let peak_dst = clamp(u.target_peak_nits, 50.0, 1000.0);
        let peak_src = select(
            max(select(1000.0, u.source_peak_nits, u.source_peak_nits > 1.0), peak_dst),
            1000.0,
            is_hlg
        );

        if (u.tone_map_mode == 5u) {
            let luma_w = select(vec3<f32>(0.2126, 0.7152, 0.0722), vec3<f32>(0.2627, 0.6780, 0.0593), u.primaries == 9);
            rgb = nit_false_color(dot(nits_rgb, luma_w));
        } else {
            let max_c = max(max(nits_rgb.r, nits_rgb.g), max(nits_rgb.b, 1e-5));
            var mapped_rgb = nits_rgb;
            if (u.tone_map_mode == 1u) {
                let mapped_pq = bt2390_eetf(nits_to_pq(max_c), nits_to_pq(peak_src), nits_to_pq(peak_dst));
                mapped_rgb = nits_rgb * (pq_to_nits_scalar(mapped_pq) / max_c);
            } else if (u.tone_map_mode == 2u) {
                let mapped_norm = mobius_tonemap(max_c / peak_dst, peak_src / peak_dst);
                mapped_rgb = nits_rgb * ((mapped_norm * peak_dst) / max_c);
            } else if (u.tone_map_mode == 3u) {
                // Extended Reinhard normalized to white point (peak_src / peak_dst).
                let scaled = max_c / peak_dst;
                let w_peak = max(peak_src / peak_dst, 1.001);
                let num = scaled * (1.0 + scaled / (w_peak * w_peak));
                let mapped_norm = num / (1.0 + scaled);
                mapped_rgb = nits_rgb * ((mapped_norm * peak_dst) / max_c);
            } else {
                mapped_rgb = min(nits_rgb, vec3<f32>(peak_dst));
            }
            rgb = linear_to_srgb(map_primaries_to_bt709(mapped_rgb / peak_dst, u.primaries));
        }
    }

    if (!is_split_divider && u.display_filter == 1u) {
        let c = clamp(rgb, vec3<f32>(0.0), vec3<f32>(1.0));
        let gain = clamp(u.filter_gain, 1.0, 8.0);
        rgb = clamp(
            pow(c, vec3<f32>(0.36)) * (0.75 + 0.25 * gain) + max(c * gain - c, vec3<f32>(0.0)) * 0.35,
            vec3<f32>(0.0),
            vec3<f32>(1.0)
        );
    } else if (!is_split_divider && u.display_filter == 2u) {
        let s = clamp(rgb, vec3<f32>(0.0), vec3<f32>(1.0)) * 255.0;
        let phase_corr = (5.5 * 3.14159265 - 128.0 / 5.0) * 0.5;
        let offs = vec3<f32>(0.0, -5.0, 5.0);
        var sol = vec3<f32>(0.0);
        for (var ch: u32 = 0u; ch < 3u; ch = ch + 1u) {
            let sh = s[ch] + offs[ch];
            let norm = sh / 128.0;
            let ph = sh / 5.0 + phase_corr * norm * norm * (3.0 - norm);
            sol[ch] = clamp(127.5 - 127.9999 * cos(ph), 0.0, 255.0) / 255.0;
        }
        rgb = sol;
    } else if (!is_split_divider && u.display_filter == 3u && u.plane_mode != 5u) {
        let ix = i32(gid.x);
        let y_step = select(1, 2, u.separate_fields != 0u);
        let inv = select(1.0 / max_int, 1.0, u.sample_type == 1u);
        var tl: f32; var tc: f32; var tr: f32;
        var ml: f32; var mr: f32;
        var bl: f32; var bc: f32; var br: f32;
        if (u.color_family == 2u) {
            let w709 = vec3<f32>(0.2126, 0.7152, 0.0722);
            tl = dot(vec3<f32>(read_elem_p0(ix - 1, src_y_int - y_step), read_elem_p1(ix - 1, src_y_int - y_step), read_elem_p2(ix - 1, src_y_int - y_step)), w709) * inv;
            tc = dot(vec3<f32>(read_elem_p0(ix,     src_y_int - y_step), read_elem_p1(ix,     src_y_int - y_step), read_elem_p2(ix,     src_y_int - y_step)), w709) * inv;
            tr = dot(vec3<f32>(read_elem_p0(ix + 1, src_y_int - y_step), read_elem_p1(ix + 1, src_y_int - y_step), read_elem_p2(ix + 1, src_y_int - y_step)), w709) * inv;
            ml = dot(vec3<f32>(read_elem_p0(ix - 1, src_y_int),          read_elem_p1(ix - 1, src_y_int),          read_elem_p2(ix - 1, src_y_int)),          w709) * inv;
            mr = dot(vec3<f32>(read_elem_p0(ix + 1, src_y_int),          read_elem_p1(ix + 1, src_y_int),          read_elem_p2(ix + 1, src_y_int)),          w709) * inv;
            bl = dot(vec3<f32>(read_elem_p0(ix - 1, src_y_int + y_step), read_elem_p1(ix - 1, src_y_int + y_step), read_elem_p2(ix - 1, src_y_int + y_step)), w709) * inv;
            bc = dot(vec3<f32>(read_elem_p0(ix,     src_y_int + y_step), read_elem_p1(ix,     src_y_int + y_step), read_elem_p2(ix,     src_y_int + y_step)), w709) * inv;
            br = dot(vec3<f32>(read_elem_p0(ix + 1, src_y_int + y_step), read_elem_p1(ix + 1, src_y_int + y_step), read_elem_p2(ix + 1, src_y_int + y_step)), w709) * inv;
        } else {
            tl = read_elem_p0(ix - 1, src_y_int - y_step) * inv;
            tc = read_elem_p0(ix,     src_y_int - y_step) * inv;
            tr = read_elem_p0(ix + 1, src_y_int - y_step) * inv;
            ml = read_elem_p0(ix - 1, src_y_int)          * inv;
            mr = read_elem_p0(ix + 1, src_y_int)          * inv;
            bl = read_elem_p0(ix - 1, src_y_int + y_step) * inv;
            bc = read_elem_p0(ix,     src_y_int + y_step) * inv;
            br = read_elem_p0(ix + 1, src_y_int + y_step) * inv;
        }
        let gx = -tl - 2.0 * ml - bl + tr + 2.0 * mr + br;
        let gy = -tl - 2.0 * tc - tr + bl + 2.0 * bc + br;
        let gain = clamp(u.filter_gain, 1.0, 8.0);
        let edge = clamp(sqrt(gx * gx + gy * gy) * 2.5 * gain, 0.0, 1.0);
        rgb = mix(rgb * 0.45, vec3<f32>(0.25, 0.95, 1.0), edge);
    }

    if (u.alpha_mode != 0u && u.plane_mode != 5u) {
        let adim = textureDimensions(alpha_tex);
        let ax = clamp(i32(gid.x * adim.x / max(u.width, 1u)), 0, i32(adim.x) - 1);
        let ay = clamp(i32(u32(src_y_int) * adim.y / max(u.height, 1u)), 0, i32(adim.y) - 1);
        let a_raw = textureLoad(alpha_tex, vec2<i32>(ax, ay), 0).r * u.alpha_raw_scale;
        let a_norm = clamp(select(a_raw / max(u.alpha_max_int, 1.0), a_raw, u.alpha_sample_type == 1u), 0.0, 1.0);
        if (u.alpha_mode == 1u) {
            let checker = select(0.22, 0.36, (((gid.x >> 3u) + (gid.y >> 3u)) & 1u) == 0u);
            rgb = mix(vec3<f32>(checker, checker, checker), clamp(rgb, vec3<f32>(0.0), vec3<f32>(1.0)), a_norm);
        } else if (u.alpha_mode == 2u) {
            rgb = mix(clamp(rgb, vec3<f32>(0.0), vec3<f32>(1.0)), vec3<f32>(0.95, 0.25, 0.72), a_norm * 0.55);
        } else if (u.alpha_mode == 3u) {
            rgb = vec3<f32>(a_norm, a_norm, a_norm);
        }
    }

    let is_exact_rgb8_passthrough = u.color_family == 2u
        && u.sample_type == 0u
        && u.bits_per_sample == 8u
        && u.full_range != 0u
        && !has_shift
        && u.tone_map_mode == 0u
        && u.display_filter == 0u
        && u.alpha_mode == 0u;
    if (u.dither_mode == 1u && !is_exact_rgb8_passthrough) {
        rgb = rgb + vec3<f32>(ordered_dither_4x4(gid.x, gid.y));
    }

    let clamped = clamp(rgb, vec3<f32>(0.0), vec3<f32>(1.0));
    textureStore(out_img, vec2<i32>(i32(gid.x), i32(gid.y)), vec4<f32>(clamped, 1.0));
}
