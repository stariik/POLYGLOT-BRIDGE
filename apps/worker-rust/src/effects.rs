//! The four image effects, implemented from scratch on raw RGBA buffers.
//! No image crates — the pixel math is the point.
//!
//! Tiles may include an overlap margin (blur: 6 px, edge: 1 px) so kernels
//! see real neighbours; the scheduler crops the margin away on reassembly,
//! which is why none of these functions needs to know where a tile sits in
//! the full image — except halftone, whose cell grid must stay globally
//! aligned, which the scheduler guarantees by cutting tiles on multiples of
//! the cell size.

pub const EFFECT_BLUR: u8 = 1;
pub const EFFECT_EDGE: u8 = 2;
pub const EFFECT_PIXELSORT: u8 = 3;
pub const EFFECT_HALFTONE: u8 = 4;

pub const BLUR_RADIUS: usize = 6;
pub const HALFTONE_CELL: usize = 8;

pub fn apply(effect: u8, w: usize, h: usize, rgba: &[u8]) -> Result<Vec<u8>, String> {
    if rgba.len() != w * h * 4 {
        return Err(format!("buffer is {} bytes, expected {}x{}x4={}", rgba.len(), w, h, w * h * 4));
    }
    match effect {
        EFFECT_BLUR => Ok(blur(w, h, rgba)),
        EFFECT_EDGE => Ok(edge(w, h, rgba)),
        EFFECT_PIXELSORT => Ok(pixel_sort(w, h, rgba)),
        EFFECT_HALFTONE => Ok(halftone(w, h, rgba)),
        e => Err(format!("unknown effect {e}")),
    }
}

#[inline]
fn luma(px: &[u8]) -> u32 {
    // integer Rec.601: (77 R + 150 G + 29 B) >> 8, stays in 0..=255
    (77 * px[0] as u32 + 150 * px[1] as u32 + 29 * px[2] as u32) >> 8
}

/// Separable box blur, radius 6. Two passes with a sliding-window sum makes
/// it O(pixels) instead of O(pixels × kernel²); edges clamp.
fn blur(w: usize, h: usize, src: &[u8]) -> Vec<u8> {
    let r = BLUR_RADIUS as isize;
    let mut tmp = vec![0u8; src.len()];
    let mut out = vec![0u8; src.len()];

    // horizontal pass: for each row, keep a running sum per channel
    for y in 0..h {
        let row = y * w * 4;
        let mut sum = [0u32; 4];
        let clamp = |x: isize| (x.clamp(0, w as isize - 1) as usize) * 4 + row;
        for x in -r..=r {
            let p = clamp(x);
            for c in 0..4 {
                sum[c] += src[p + c] as u32;
            }
        }
        let win = (2 * r + 1) as u32;
        for x in 0..w {
            let d = row + x * 4;
            for c in 0..4 {
                tmp[d + c] = (sum[c] / win) as u8;
            }
            let (add, sub) = (clamp(x as isize + r + 1), clamp(x as isize - r));
            for c in 0..4 {
                sum[c] += src[add + c] as u32;
                sum[c] -= src[sub + c] as u32;
            }
        }
    }
    // vertical pass over tmp
    for x in 0..w {
        let mut sum = [0u32; 4];
        let clamp = |y: isize| (y.clamp(0, h as isize - 1) as usize) * w * 4 + x * 4;
        for y in -r..=r {
            let p = clamp(y);
            for c in 0..4 {
                sum[c] += tmp[p + c] as u32;
            }
        }
        let win = (2 * r + 1) as u32;
        for y in 0..h {
            let d = y * w * 4 + x * 4;
            for c in 0..4 {
                out[d + c] = (sum[c] / win) as u8;
            }
            let (add, sub) = (clamp(y as isize + r + 1), clamp(y as isize - r));
            for c in 0..4 {
                sum[c] += tmp[add + c] as u32;
                sum[c] -= tmp[sub + c] as u32;
            }
        }
    }
    out
}

/// Sobel operator on luminance; output is the gradient magnitude as
/// grayscale, alpha forced opaque. 1 px clamp at the borders.
fn edge(w: usize, h: usize, src: &[u8]) -> Vec<u8> {
    let mut out = vec![0u8; src.len()];
    let lum = |x: isize, y: isize| -> i32 {
        let x = x.clamp(0, w as isize - 1) as usize;
        let y = y.clamp(0, h as isize - 1) as usize;
        luma(&src[(y * w + x) * 4..]) as i32
    };
    for y in 0..h as isize {
        for x in 0..w as isize {
            let gx = -lum(x - 1, y - 1) - 2 * lum(x - 1, y) - lum(x - 1, y + 1)
                + lum(x + 1, y - 1) + 2 * lum(x + 1, y) + lum(x + 1, y + 1);
            let gy = -lum(x - 1, y - 1) - 2 * lum(x, y - 1) - lum(x + 1, y - 1)
                + lum(x - 1, y + 1) + 2 * lum(x, y + 1) + lum(x + 1, y + 1);
            // |g| ≈ |gx|+|gy| (cheap, monotone) scaled into 0..=255
            let m = ((gx.abs() + gy.abs()) / 6).min(255) as u8;
            let d = ((y as usize) * w + x as usize) * 4;
            out[d] = m;
            out[d + 1] = m;
            out[d + 2] = m;
            out[d + 3] = 255;
        }
    }
    out
}

/// Glitch-art pixel sort: per row, find maximal runs of "mid-brightness"
/// pixels and sort each run by luminance. Bright highlights and deep shadows
/// act as run breakers, which is what gives the effect its streaky look.
fn pixel_sort(w: usize, h: usize, src: &[u8]) -> Vec<u8> {
    const LO: u32 = 40;
    const HI: u32 = 220;
    let mut out = src.to_vec();
    let mut px: Vec<[u8; 4]> = Vec::with_capacity(w);
    for y in 0..h {
        let row = y * w * 4;
        let mut x = 0;
        while x < w {
            let l = luma(&out[row + x * 4..]);
            if l < LO || l > HI {
                x += 1;
                continue;
            }
            let start = x;
            while x < w {
                let l = luma(&out[row + x * 4..]);
                if l < LO || l > HI {
                    break;
                }
                x += 1;
            }
            px.clear();
            for i in start..x {
                px.push(out[row + i * 4..row + i * 4 + 4].try_into().unwrap());
            }
            px.sort_by_key(|p| luma(p));
            for (i, p) in px.iter().enumerate() {
                out[row + (start + i) * 4..row + (start + i) * 4 + 4].copy_from_slice(p);
            }
        }
    }
    out
}

/// Classic halftone re-imagined in the project palette: near-black paper,
/// amber dots sized by the brightness of each 8×8 cell. The scheduler cuts
/// tiles on 8 px boundaries so the dot grid lines up across tiles.
fn halftone(w: usize, h: usize, src: &[u8]) -> Vec<u8> {
    const PAPER: [u8; 4] = [0x14, 0x12, 0x10, 0xFF];
    const INK: [u8; 4] = [0xFF, 0xB3, 0x47, 0xFF];
    let c = HALFTONE_CELL;
    let mut out = vec![0u8; src.len()];
    for chunk in out.chunks_exact_mut(4) {
        chunk.copy_from_slice(&PAPER);
    }
    for cy in (0..h).step_by(c) {
        for cx in (0..w).step_by(c) {
            let (mut sum, mut n) = (0u32, 0u32);
            for y in cy..(cy + c).min(h) {
                for x in cx..(cx + c).min(w) {
                    sum += luma(&src[(y * w + x) * 4..]);
                    n += 1;
                }
            }
            let avg = sum / n.max(1);
            // dot area ∝ brightness → radius ∝ sqrt(brightness)
            let max_r = c as f32 * 0.5 * 1.15; // slight overshoot lets highlights bloom into neighbours
            let radius = max_r * (avg as f32 / 255.0).sqrt();
            if radius < 0.5 {
                continue;
            }
            let (ox, oy) = (cx as f32 + c as f32 / 2.0, cy as f32 + c as f32 / 2.0);
            let r2 = radius * radius;
            let y0 = (oy - radius).floor().max(0.0) as usize;
            let y1 = ((oy + radius).ceil() as usize).min(h);
            let x0 = (ox - radius).floor().max(0.0) as usize;
            let x1 = ((ox + radius).ceil() as usize).min(w);
            for y in y0..y1 {
                for x in x0..x1 {
                    let (dx, dy) = (x as f32 + 0.5 - ox, y as f32 + 0.5 - oy);
                    if dx * dx + dy * dy <= r2 {
                        out[(y * w + x) * 4..(y * w + x) * 4 + 4].copy_from_slice(&INK);
                    }
                }
            }
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn solid(w: usize, h: usize, px: [u8; 4]) -> Vec<u8> {
        px.repeat(w * h)
    }

    #[test]
    fn blur_preserves_solid_color() {
        let img = solid(32, 16, [120, 80, 40, 255]);
        assert_eq!(blur(32, 16, &img), img); // integer box blur of a constant is exact
    }

    #[test]
    fn edge_of_flat_image_is_black() {
        let out = edge(16, 16, &solid(16, 16, [200, 200, 200, 255]));
        assert!(out.chunks_exact(4).all(|p| p[0] == 0 && p[3] == 255));
    }

    #[test]
    fn edge_finds_a_vertical_boundary() {
        let mut img = solid(16, 16, [0, 0, 0, 255]);
        for y in 0..16 {
            for x in 8..16 {
                img[(y * 16 + x) * 4..(y * 16 + x) * 4 + 3].copy_from_slice(&[255, 255, 255]);
            }
        }
        let out = edge(16, 16, &img);
        let mid = (8 * 16 + 8) * 4; // on the boundary
        let far = (8 * 16 + 2) * 4; // well inside the flat region
        assert!(out[mid] > 100, "boundary should light up, got {}", out[mid]);
        assert_eq!(out[far], 0);
    }

    #[test]
    fn pixelsort_orders_a_row_by_luminance() {
        // one row, luminance 100/60/80 — all inside the sortable band
        let mut img = vec![];
        for g in [100u8, 60, 80] {
            img.extend_from_slice(&[g, g, g, 255]);
        }
        let out = pixel_sort(3, 1, &img);
        let lums: Vec<u32> = out.chunks_exact(4).map(|p| luma(p)).collect();
        assert!(lums.windows(2).all(|w| w[0] <= w[1]), "not sorted: {lums:?}");
    }

    #[test]
    fn halftone_dark_cell_is_paper_bright_cell_gets_ink() {
        let dark = halftone(8, 8, &solid(8, 8, [0, 0, 0, 255]));
        assert!(dark.chunks_exact(4).all(|p| p[0] == 0x14));
        let bright = halftone(8, 8, &solid(8, 8, [255, 255, 255, 255]));
        let center = (4 * 8 + 4) * 4;
        assert_eq!(&bright[center..center + 3], &[0xFF, 0xB3, 0x47]);
    }

    #[test]
    fn apply_rejects_bad_sizes() {
        assert!(apply(EFFECT_BLUR, 4, 4, &[0u8; 3]).is_err());
        assert!(apply(99, 1, 1, &[0u8; 4]).is_err());
    }
}
