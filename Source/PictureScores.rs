//! Full-coverage comparisons for 64 by 40 RGB frames.
use std::arch::x86_64::*;

const STRIDE: usize = 64 * 3;
const SIZE: usize = STRIDE * 40;
const TILE: i32 = 4 * 4 * 3;

// Exclude four adjacent bytes from each 16-byte load. For the rightmost
// tile use the preceding four bytes so we never read beyond the last row.
#[inline(always)]
unsafe fn row12<const LAST: bool>(ptr: *const u8) -> __m128i {
    unsafe {
        if LAST {
            _mm_srli_si128::<4>(_mm_loadu_si128(ptr.sub(4).cast()))
        } else {
            _mm_slli_si128::<4>(_mm_loadu_si128(ptr.cast()))
        }
    }
}

#[inline(always)]
unsafe fn tile<const LAST: bool>(a: *const u8, b: *const u8) -> i32 {
    unsafe {
        let mut sum = _mm_setzero_si128();
        for r in 0..4 {
            let x = row12::<LAST>(a.add(STRIDE * r));
            let y = row12::<LAST>(b.add(STRIDE * r));
            sum = _mm_add_epi32(sum, _mm_sad_epu8(x, y));
        }
        _mm_cvtsi128_si32(_mm_add_epi32(sum, _mm_srli_si128::<8>(sum)))
    }
}

/// SamePicture checks every local tile as well as the global error.
///
/// # Safety
/// Both inputs must point to pinned, readable 7,680-byte pictures.
#[no_mangle]
pub unsafe extern "C" fn same_picture(a: *const u8, b: *const u8) -> i32 {
    let mut total = 0;
    for y in (0..SIZE).step_by(4 * STRIDE) {
        for x in (0..STRIDE - 12).step_by(12) {
            let error = unsafe { tile::<false>(a.add(y + x), b.add(y + x)) };
            if error > 9 * TILE {
                return 0;
            }
            total += error;
        }
        let p = y + STRIDE - 12;
        let error = unsafe { tile::<true>(a.add(p), b.add(p)) };
        if error > 9 * TILE {
            return 0;
        }
        total += error;
    }
    i32::from(total <= 4 * SIZE as i32)
}

/// Verify one frame under the fixed correction table fitted by the host.
/// Visit pixels in the same order as GradeVerification.Verify, including
/// updates to the preceding residuals before any early rejection.
///
/// # Safety
/// Pin all buffers for this call. The readable inputs are two 7,680-byte
/// pictures and 511 aligned i32 corrections. The writable outputs are an
/// exclusive 7,680-byte residual buffer and two separate aligned i64 totals.
#[no_mangle]
pub unsafe extern "C" fn grade_picture(
    a: *const u8,
    b: *const u8,
    correction: *const i32,
    prior: *mut i8,
    before: *mut i64,
    after: *mut i64,
) -> i32 {
    let a = unsafe { &*a.cast::<[u8; SIZE]>() };
    let b = unsafe { &*b.cast::<[u8; SIZE]>() };
    let prior = unsafe { &mut *prior.cast::<[i8; SIZE]>() };
    let correction = unsafe { &*correction.cast::<[i32; 511]>() };
    let (mut total, mut motion, mut original) = (0, 0, 0);
    for y in (0..SIZE).step_by(4 * STRIDE) {
        for x in (0..STRIDE).step_by(12) {
            let (mut error, mut delta) = (0, 0);
            for r in 0..4 {
                let row = y + x + STRIDE * r;
                for pixel in 0..4 {
                    let p = row + 3 * pixel;
                    let luma = (77 * a[p] as i32 + 150 * a[p + 1] as i32
                        + 29 * a[p + 2] as i32 + 128) >> 8;
                    for c in p..p + 3 {
                        let raw = a[c] as i32 - b[c] as i32;
                        let residual = raw + correction[(255 + a[c] as i32 - luma) as usize];
                        if !(-32..=32).contains(&residual) {
                            return 0;
                        }
                        original += raw.abs();
                        error += residual.abs();
                        delta += (residual - prior[c] as i32).abs();
                        prior[c] = residual as i8;
                    }
                }
            }
            if error > 7 * TILE || delta > 8 * TILE {
                return 0;
            }
            total += error;
            motion += delta;
        }
    }
    if total > 3 * SIZE as i32 || motion > 3 * SIZE as i32 {
        return 0;
    }
    unsafe {
        *before += original as i64;
        *after += total as i64;
    }
    1
}
