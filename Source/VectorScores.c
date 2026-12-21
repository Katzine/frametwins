#include <emmintrin.h>

// Windows x64 guarantees SSE2. All sums fit in signed 32 bits for the scanner's fixed samples.
__declspec(dllexport) int FrameTwinsColorScore_v1(const unsigned char *left, const unsigned char *right,
        int frameBytes, int frames, int frameCap, int looseCap, int totalCap)
{
    int total = 0, looseFrames = 0;
    for (int frame = 0; frame < frames; frame++, left += frameBytes, right += frameBytes)
    {
        __m128i sums = _mm_setzero_si128();
        int i = 0;
        for (; i + 16 <= frameBytes; i += 16)
        {
            __m128i a = _mm_loadu_si128((const __m128i *)(left + i));
            __m128i b = _mm_loadu_si128((const __m128i *)(right + i));
            sums = _mm_add_epi64(sums, _mm_sad_epu8(a, b));
        }
        int error = (int)_mm_cvtsi128_si64(sums) + (int)_mm_cvtsi128_si64(_mm_srli_si128(sums, 8));
        for (; i < frameBytes; i++) error += left[i] > right[i] ? left[i] - right[i] : right[i] - left[i];
        total += error;
        if (error > frameCap || (error > looseCap && ++looseFrames > 1) || total > totalCap) return -1;
    }
    return total;
}

__declspec(dllexport) int FrameTwinsSquaredScore_v1(const signed char *left, const signed char *right,
        int offset, int length)
{
    __m128i zero = _mm_setzero_si128(), sums = zero;
    int i = offset, end = offset + length;
    for (; i + 16 <= end; i += 16)
    {
        __m128i a = _mm_loadu_si128((const __m128i *)(left + i));
        __m128i b = _mm_loadu_si128((const __m128i *)(right + i));
        __m128i signA = _mm_cmpgt_epi8(zero, a), signB = _mm_cmpgt_epi8(zero, b);
        __m128i low = _mm_sub_epi16(_mm_unpacklo_epi8(a, signA), _mm_unpacklo_epi8(b, signB));
        __m128i high = _mm_sub_epi16(_mm_unpackhi_epi8(a, signA), _mm_unpackhi_epi8(b, signB));
        sums = _mm_add_epi32(sums, _mm_add_epi32(_mm_madd_epi16(low, low), _mm_madd_epi16(high, high)));
    }
    sums = _mm_add_epi32(sums, _mm_srli_si128(sums, 8));
    int result = _mm_cvtsi128_si32(_mm_add_epi32(sums, _mm_srli_si128(sums, 4)));
    for (; i < end; i++)
    {
        int difference = left[i] - right[i];
        result += difference * difference;
    }
    return result;
}
