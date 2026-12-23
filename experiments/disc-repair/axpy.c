// SPDX-License-Identifier: GPL-3.0-or-later
// Optional NumPy accelerator. dst[i] ^= coefficient * src[i] in GF(256).
#include <stddef.h>
#include <stdint.h>
#if defined(__x86_64__) && defined(__GNUC__)
#include <tmmintrin.h>
__attribute__((target("ssse3")))
static size_t vector_part(uint8_t *dst, const uint8_t *src, const uint8_t *row, size_t n) {
    const __m128i lo = _mm_loadu_si128((const __m128i *)row);
    uint8_t upper[16];
    for (int j=0; j<16; j++) upper[j]=row[j<<4];
    const __m128i hi = _mm_loadu_si128((const __m128i *)upper);
    const __m128i mask = _mm_set1_epi8(15);
    size_t i=0;
    for (;i+16<=n;i+=16) {
        __m128i x = _mm_loadu_si128((const __m128i *)(src+i));
        __m128i y = _mm_loadu_si128((const __m128i *)(dst+i));
        __m128i a = _mm_shuffle_epi8(lo, _mm_and_si128(x,mask));
        __m128i b = _mm_shuffle_epi8(hi, _mm_and_si128(_mm_srli_epi16(x,4),mask));
        _mm_storeu_si128((__m128i *)(dst+i), _mm_xor_si128(y,_mm_xor_si128(a,b)));
    }
    return i;
}
#endif
void madd(uint8_t *dst, const uint8_t *src, const uint8_t *row, size_t n) {
    size_t i=0;
#if defined(__x86_64__) && defined(__GNUC__)
    if (__builtin_cpu_supports("ssse3")) i=vector_part(dst,src,row,n);
#endif
    for (;i<n;i++) dst[i]^=row[src[i]];
}
