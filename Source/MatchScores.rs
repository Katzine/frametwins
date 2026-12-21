//! Duplicate Video Finder matching kernels. Build for baseline x86-64.
//! The caller probes matcher_version before it binds the AVX2 exports.
#![deny(unsafe_op_in_unsafe_fn)]

#[path = "PictureScores.rs"]
mod pictures;

use std::arch::x86_64::*;

const WIDTH: usize = 12;
const HEIGHT: usize = 8;
const FRAME: usize = WIDTH * HEIGHT * 3;
const HISTORY: usize = 4 * FRAME;

/// Returns zero when AVX2 or the required OS register state is unavailable.
#[no_mangle]
pub extern "C" fn matcher_version() -> i32 {
    if is_x86_feature_detected!("avx2") { 13301 } else { 0 }
}

#[inline]
#[target_feature(enable = "avx2")]
fn sum_lanes(x: __m256i) -> i32 {
    // All eight lanes carry integer counts. A byte SAD stores its results
    // in the low half of each 64-bit lane, with zero in the high half.
    let lanes: [i32; 8] = unsafe { std::mem::transmute(x) };
    lanes.iter().sum()
}

/// Full sum of absolute byte differences. Above the supplied cutoff callers
/// only test for rejection or clamp the score. At and below it the exact
/// score is required. Nine packed sums avoid branching after each RGB pixel.
///
/// # Safety
/// Requires AVX2 and two pinned, readable 288-byte RGB frames.
#[no_mangle]
#[target_feature(enable = "avx2")]
pub unsafe extern "C" fn difference(a: *const u8, b: *const u8, _cutoff: i32) -> i32 {
    let mut score = _mm256_setzero_si256();
    for p in (0..FRAME).step_by(32) {
        let x = unsafe { _mm256_loadu_si256(a.add(p).cast()) };
        let y = unsafe { _mm256_loadu_si256(b.add(p).cast()) };
        score = _mm256_add_epi64(score, _mm256_sad_epu8(x, y));
    }
    sum_lanes(score)
}

/// Sums of absolute changes in the two timelines and of their disagreement.
///
/// # Safety
/// Requires AVX2. Each input points to a complete 288-byte frame in a pinned
/// timeline with at least four preceding frames. Output must hold three i32s.
#[no_mangle]
#[target_feature(enable = "avx2")]
pub unsafe extern "C" fn motion(a: *const u8, b: *const u8, out: *mut i32) {
    let zero = _mm256_setzero_si256();
    let (mut ma, mut mb, mut mismatch) = (zero, zero, zero);
    for p in (0..FRAME).step_by(32) {
        let (x, old_x, y, old_y) = unsafe {
            (
                _mm256_loadu_si256(a.add(p).cast()),
                _mm256_loadu_si256(a.sub(HISTORY).add(p).cast()),
                _mm256_loadu_si256(b.add(p).cast()),
                _mm256_loadu_si256(b.sub(HISTORY).add(p).cast()),
            )
        };
        ma = _mm256_add_epi64(ma, _mm256_sad_epu8(x, old_x));
        mb = _mm256_add_epi64(mb, _mm256_sad_epu8(y, old_y));

        // Preserve the signs of the individual changes until after subtracting.
        // Each 16-bit lane accumulates at most 9 * 2 * 510 = 9,180.
        let x_lo = _mm256_sub_epi16(_mm256_unpacklo_epi8(x, zero), _mm256_unpacklo_epi8(old_x, zero));
        let x_hi = _mm256_sub_epi16(_mm256_unpackhi_epi8(x, zero), _mm256_unpackhi_epi8(old_x, zero));
        let y_lo = _mm256_sub_epi16(_mm256_unpacklo_epi8(y, zero), _mm256_unpacklo_epi8(old_y, zero));
        let y_hi = _mm256_sub_epi16(_mm256_unpackhi_epi8(y, zero), _mm256_unpackhi_epi8(old_y, zero));
        let lo = _mm256_abs_epi16(_mm256_sub_epi16(x_lo, y_lo));
        let hi = _mm256_abs_epi16(_mm256_sub_epi16(x_hi, y_hi));
        mismatch = _mm256_add_epi16(mismatch, _mm256_add_epi16(lo, hi));
    }
    let disagreement = sum_lanes(_mm256_madd_epi16(mismatch, _mm256_set1_epi16(1)));
    unsafe {
        out.cast::<[i32; 3]>().write_unaligned([sum_lanes(ma), sum_lanes(mb), disagreement]);
    }
}

// Each load includes five complete pixels plus one unused byte. The second
// extra byte is in the right border column, still inside the same row.
#[inline]
#[target_feature(enable = "avx2")]
unsafe fn channel(p: *const u8, mask: __m256i) -> __m256i {
    let left = unsafe { _mm_loadu_si128(p.cast()) };
    let right = unsafe { _mm_loadu_si128(p.add(15).cast()) };
    _mm256_shuffle_epi8(_mm256_set_m128i(right, left), mask)
}

/// SameGradedLayout over the interior 10 by 6 pixels of the two RGB frames.
///
/// # Safety
/// Requires AVX2 and two pinned, readable 288-byte frames.
#[no_mangle]
#[target_feature(enable = "avx2")]
pub unsafe extern "C" fn layout(a: *const u8, b: *const u8) -> i32 {
    const N: i32 = ((WIDTH - 2) * (HEIGHT - 2)) as i32;
    let mut textured = 0;
    for c in 0..3i8 {
        // Select five bytes per lane, widening each into a zero-extended word.
        let mask = _mm256_broadcastsi128_si256(_mm_setr_epi8(
            c, -1, c + 3, -1, c + 6, -1, c + 9, -1, c + 12, -1, -1, -1, -1, -1, -1, -1,
        ));
        let zero = _mm256_setzero_si256();
        let (mut sa, mut sb, mut aa, mut bb, mut ab) = (zero, zero, zero, zero, zero);
        for y in 1..HEIGHT - 1 {
            let p = (y * WIDTH + 1) * 3;
            let x = unsafe { channel(a.add(p), mask) };
            let z = unsafe { channel(b.add(p), mask) };
            sa = _mm256_add_epi16(sa, x);
            sb = _mm256_add_epi16(sb, z);
            aa = _mm256_add_epi32(aa, _mm256_madd_epi16(x, x));
            bb = _mm256_add_epi32(bb, _mm256_madd_epi16(z, z));
            ab = _mm256_add_epi32(ab, _mm256_madd_epi16(x, z));
        }
        let ones = _mm256_set1_epi16(1);
        let sa = sum_lanes(_mm256_madd_epi16(sa, ones));
        let sb = sum_lanes(_mm256_madd_epi16(sb, ones));
        let var_a = N * sum_lanes(aa) - sa * sa;
        let var_b = N * sum_lanes(bb) - sb * sb;
        if var_a.min(var_b) < N * N * 25 {
            continue;
        }
        // Preserve the managed expression's exact integer sums and f64 order.
        let cov = (N * sum_lanes(ab) - sa * sb) as f64;
        if cov <= 0.0 || cov * cov < 0.955 * (var_a as f64) * (var_b as f64) {
            return 0;
        }
        textured += 1;
    }
    i32::from(textured >= 2)
}
