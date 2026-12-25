struct CompareUniforms {
    out_w: u32,
    out_h: u32,
    a_w: u32,
    a_h: u32,
    b_w: u32,
    b_h: u32,
    mode: u32,        // 0=Wipe, 1=SideBySide, 2=Difference, 3=Blink
    diff_style: u32,  // 0=Absolute, 1=Signed, 2=Heatmap
    blink_show_b: u32,
    size_align: u32,  // 0=UniformFit (aspect-preserving), 1=Center1To1 (pixel-exact centered)
    split_ratio: f32,
    diff_gain: f32,   // < 0.0 => non-linear Boost (gamma 0.35), >= 0.0 => linear gain
};

@group(0) @binding(0) var<uniform> c: CompareUniforms;
@group(0) @binding(1) var tex_a: texture_2d<f32>;
@group(0) @binding(2) var tex_b: texture_2d<f32>;
@group(0) @binding(3) var out_img: texture_storage_2d<rgba8unorm, write>;

fn sample_a(x: u32, y: u32, target_w: u32, target_h: u32) -> vec3<f32> {
    if (c.a_w == target_w && c.a_h == target_h) {
        return textureLoad(tex_a, vec2<i32>(i32(x), i32(y)), 0).rgb;
    }
    if (c.size_align == 1u) {
        let ox = (i32(target_w) - i32(c.a_w)) / 2;
        let oy = (i32(target_h) - i32(c.a_h)) / 2;
        let sx = i32(x) - ox;
        let sy = i32(y) - oy;
        if (sx < 0 || sy < 0 || sx >= i32(c.a_w) || sy >= i32(c.a_h)) {
            return vec3<f32>(0.0);
        }
        return textureLoad(tex_a, vec2<i32>(sx, sy), 0).rgb;
    }
    let scale = min(f32(target_w) / f32(c.a_w), f32(target_h) / f32(c.a_h));
    let fit_w = f32(c.a_w) * scale;
    let fit_h = f32(c.a_h) * scale;
    let off_x = (f32(target_w) - fit_w) * 0.5;
    let off_y = (f32(target_h) - fit_h) * 0.5;
    let lx = (f32(x) + 0.5) - off_x;
    let ly = (f32(y) + 0.5) - off_y;
    if (lx < 0.0 || ly < 0.0 || lx > fit_w || ly > fit_h) {
        return vec3<f32>(0.0);
    }
    let fx = (lx / fit_w) * f32(c.a_w) - 0.5;
    let fy = (ly / fit_h) * f32(c.a_h) - 0.5;
    let x0 = clamp(i32(floor(fx)), 0, i32(c.a_w) - 1);
    let y0 = clamp(i32(floor(fy)), 0, i32(c.a_h) - 1);
    let x1 = min(x0 + 1, i32(c.a_w) - 1);
    let y1 = min(y0 + 1, i32(c.a_h) - 1);
    let tx = clamp(fx - f32(x0), 0.0, 1.0);
    let ty = clamp(fy - f32(y0), 0.0, 1.0);
    let p00 = textureLoad(tex_a, vec2<i32>(x0, y0), 0).rgb;
    let p10 = textureLoad(tex_a, vec2<i32>(x1, y0), 0).rgb;
    let p01 = textureLoad(tex_a, vec2<i32>(x0, y1), 0).rgb;
    let p11 = textureLoad(tex_a, vec2<i32>(x1, y1), 0).rgb;
    return mix(mix(p00, p10, tx), mix(p01, p11, tx), ty);
}

fn sample_b(x: u32, y: u32, target_w: u32, target_h: u32) -> vec3<f32> {
    if (c.b_w == target_w && c.b_h == target_h) {
        return textureLoad(tex_b, vec2<i32>(i32(x), i32(y)), 0).rgb;
    }
    if (c.size_align == 1u) {
        let ox = (i32(target_w) - i32(c.b_w)) / 2;
        let oy = (i32(target_h) - i32(c.b_h)) / 2;
        let sx = i32(x) - ox;
        let sy = i32(y) - oy;
        if (sx < 0 || sy < 0 || sx >= i32(c.b_w) || sy >= i32(c.b_h)) {
            return vec3<f32>(0.0);
        }
        return textureLoad(tex_b, vec2<i32>(sx, sy), 0).rgb;
    }
    let scale = min(f32(target_w) / f32(c.b_w), f32(target_h) / f32(c.b_h));
    let fit_w = f32(c.b_w) * scale;
    let fit_h = f32(c.b_h) * scale;
    let off_x = (f32(target_w) - fit_w) * 0.5;
    let off_y = (f32(target_h) - fit_h) * 0.5;
    let lx = (f32(x) + 0.5) - off_x;
    let ly = (f32(y) + 0.5) - off_y;
    if (lx < 0.0 || ly < 0.0 || lx > fit_w || ly > fit_h) {
        return vec3<f32>(0.0);
    }
    let fx = (lx / fit_w) * f32(c.b_w) - 0.5;
    let fy = (ly / fit_h) * f32(c.b_h) - 0.5;
    let x0 = clamp(i32(floor(fx)), 0, i32(c.b_w) - 1);
    let y0 = clamp(i32(floor(fy)), 0, i32(c.b_h) - 1);
    let x1 = min(x0 + 1, i32(c.b_w) - 1);
    let y1 = min(y0 + 1, i32(c.b_h) - 1);
    let tx = clamp(fx - f32(x0), 0.0, 1.0);
    let ty = clamp(fy - f32(y0), 0.0, 1.0);
    let p00 = textureLoad(tex_b, vec2<i32>(x0, y0), 0).rgb;
    let p10 = textureLoad(tex_b, vec2<i32>(x1, y0), 0).rgb;
    let p01 = textureLoad(tex_b, vec2<i32>(x0, y1), 0).rgb;
    let p11 = textureLoad(tex_b, vec2<i32>(x1, y1), 0).rgb;
    return mix(mix(p00, p10, tx), mix(p01, p11, tx), ty);
}

// Safe non-linear gamma boost avoiding pow(0.0, 0.35) UB/NaN on SPIR-V drivers.
fn boost_gamma_f(x: f32) -> f32 {
    return select(0.0, pow(max(x, 1e-7), 0.35), x > 0.0);
}

fn boost_gamma_v3(v: vec3<f32>) -> vec3<f32> {
    return vec3<f32>(boost_gamma_f(v.r), boost_gamma_f(v.g), boost_gamma_f(v.b));
}

// Google Turbo colormap polynomial approximation for difference heatmaps.
fn turbo_colormap(t_in: f32) -> vec3<f32> {
    let t = clamp(t_in, 0.0, 1.0);
    let r = clamp(0.1357 + t * (4.6154 + t * (-42.6603 + t * (132.1311 + t * (-152.9424 + t * 59.2864)))), 0.0, 1.0);
    let g = clamp(0.0914 + t * (2.1942 + t * (4.8429 + t * (-14.1850 + t * (4.2773 + t * 2.8296)))), 0.0, 1.0);
    let b = clamp(0.1067 + t * (12.6419 + t * (-60.5820 + t * (110.3628 + t * (-89.9031 + t * 27.3482)))), 0.0, 1.0);
    return vec3<f32>(r, g, b);
}

@compute @workgroup_size(16, 16, 1)
fn main(@builtin(global_invocation_id) gid: vec3<u32>) {
    if (gid.x >= c.out_w || gid.y >= c.out_h) {
        return;
    }

    var rgb = vec3<f32>(0.0);
    if (c.mode == 0u) {
        let split_px = u32(round(clamp(c.split_ratio, 0.0, 1.0) * f32(c.out_w)));
        if (gid.x < split_px) {
            rgb = sample_a(gid.x, gid.y, c.out_w, c.out_h);
        } else {
            rgb = sample_b(gid.x, gid.y, c.out_w, c.out_h);
        }
    } else if (c.mode == 1u) {
        let half_w = c.out_w >> 1u;
        if (gid.x < half_w) {
            rgb = sample_a(gid.x, gid.y, half_w, c.out_h);
        } else {
            rgb = sample_b(gid.x - half_w, gid.y, half_w, c.out_h);
        }
    } else if (c.mode == 2u) {
        let a = sample_a(gid.x, gid.y, c.out_w, c.out_h);
        let b = sample_b(gid.x, gid.y, c.out_w, c.out_h);
        let is_boost = c.diff_gain < 0.0;
        let gain = max(c.diff_gain, 1.0);
        if (c.diff_style == 0u) {
            let d = clamp(abs(b - a), vec3<f32>(0.0), vec3<f32>(1.0));
            if (is_boost) {
                rgb = boost_gamma_v3(d);
            } else {
                rgb = clamp(d * gain, vec3<f32>(0.0), vec3<f32>(1.0));
            }
        } else if (c.diff_style == 1u) {
            let d = b - a;
            if (is_boost) {
                let mag = boost_gamma_v3(clamp(abs(d), vec3<f32>(0.0), vec3<f32>(1.0)));
                rgb = clamp(vec3<f32>(0.5) + sign(d) * mag * 0.5, vec3<f32>(0.0), vec3<f32>(1.0));
            } else {
                rgb = clamp(vec3<f32>(0.5) + d * (0.5 * gain), vec3<f32>(0.0), vec3<f32>(1.0));
            }
        } else {
            let d = abs(b - a);
            let peak = clamp(max(max(d.r, d.g), d.b), 0.0, 1.0);
            var mag: f32;
            if (is_boost) {
                mag = boost_gamma_f(peak);
            } else {
                mag = peak * gain;
            }
            rgb = turbo_colormap(mag);
        }
    } else {
        if (c.blink_show_b == 0u) {
            rgb = sample_a(gid.x, gid.y, c.out_w, c.out_h);
        } else {
            rgb = sample_b(gid.x, gid.y, c.out_w, c.out_h);
        }
    }

    textureStore(out_img, vec2<i32>(i32(gid.x), i32(gid.y)), vec4<f32>(clamp(rgb, vec3<f32>(0.0), vec3<f32>(1.0)), 1.0));
}
