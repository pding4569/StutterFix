/* pngwave.h - StutterFix (MIT): PNG unfilter, 8 rows at a time.
 *
 * Sub/Average/Paeth need the pixel to the left, so a row can only be undone one pixel after another and the CPU mostly waits
 * for the previous result. Here 8 rows run together, each one pixel behind the row above it ("wavefront"): at step t, lane k
 * holds pixel t-k of row k. Its left pixel is lane k of the previous step, the pixel above is lane k-1 of the previous step and
 * the one above-left is what "above" was one step earlier. So one 8 x 32-bit vector does 8 pixels in the time of one.
 * All steps are the PNG integer rules on bytes, so the result is the same bytes. RGBA (4 bytes per pixel) only. Needs AVX2. */
#include <immintrin.h>
#include <stdint.h>
#include <string.h>

/* PNG Paeth on unsigned bytes: |b-c|, |a-c|, |(b-c)+(a-c)| (the last saturates at 255, which never changes the choice:
 * it saturates only when both differences have the same sign, and then it is >= both others) */
static __forceinline __m256i pw_paeth(__m256i a, __m256i b, __m256i c)
{
    __m256i a0 = _mm256_subs_epu8(b, c), a1 = _mm256_subs_epu8(c, b);
    __m256i b0 = _mm256_subs_epu8(a, c), b1 = _mm256_subs_epu8(c, a);
    __m256i pa = _mm256_or_si256(a0, a1), pb = _mm256_or_si256(b0, b1);
    __m256i P = _mm256_adds_epu8(a0, b0), N = _mm256_adds_epu8(a1, b1);
    __m256i pc = _mm256_or_si256(_mm256_subs_epu8(P, N), _mm256_subs_epu8(N, P));
    __m256i m = _mm256_min_epu8(pb, pc);
    __m256i isB = _mm256_cmpeq_epi8(m, pb), isA = _mm256_cmpeq_epi8(_mm256_min_epu8(pa, m), pa);
    return _mm256_blendv_epi8(_mm256_blendv_epi8(c, b, isB), a, isA);
}

static __forceinline void pw_transpose(__m256i* r)
{
    __m256i t0 = _mm256_unpacklo_epi32(r[0], r[1]), t1 = _mm256_unpackhi_epi32(r[0], r[1]);
    __m256i t2 = _mm256_unpacklo_epi32(r[2], r[3]), t3 = _mm256_unpackhi_epi32(r[2], r[3]);
    __m256i t4 = _mm256_unpacklo_epi32(r[4], r[5]), t5 = _mm256_unpackhi_epi32(r[4], r[5]);
    __m256i t6 = _mm256_unpacklo_epi32(r[6], r[7]), t7 = _mm256_unpackhi_epi32(r[6], r[7]);
    __m256i u0 = _mm256_unpacklo_epi64(t0, t2), u1 = _mm256_unpackhi_epi64(t0, t2);
    __m256i u2 = _mm256_unpacklo_epi64(t1, t3), u3 = _mm256_unpackhi_epi64(t1, t3);
    __m256i u4 = _mm256_unpacklo_epi64(t4, t6), u5 = _mm256_unpackhi_epi64(t4, t6);
    __m256i u6 = _mm256_unpacklo_epi64(t5, t7), u7 = _mm256_unpackhi_epi64(t5, t7);
    r[0] = _mm256_permute2x128_si256(u0, u4, 0x20); r[1] = _mm256_permute2x128_si256(u1, u5, 0x20);
    r[2] = _mm256_permute2x128_si256(u2, u6, 0x20); r[3] = _mm256_permute2x128_si256(u3, u7, 0x20);
    r[4] = _mm256_permute2x128_si256(u0, u4, 0x31); r[5] = _mm256_permute2x128_si256(u1, u5, 0x31);
    r[6] = _mm256_permute2x128_si256(u2, u6, 0x31); r[7] = _mm256_permute2x128_si256(u3, u7, 0x31);
}

typedef struct { __m256i m1, m2, m3, m4; int allPaeth, hasNone; } PwMask;

/* s[k] -> filtered bytes of row k, d[k] = its output, p = the finished row above row 0; w pixels */
static void pw_wave8(uint8_t* const* d, const uint8_t* const* s, const uint8_t* p, int w, const PwMask* fm)
{
    const __m256i shift = _mm256_setr_epi32(0, 0, 1, 2, 3, 4, 5, 6), one = _mm256_set1_epi8(1);
    __m256i o = _mm256_setzero_si256(), c = o;
    for (int T = 0; T < w + 7; T += 8)
    {
        __m256i r[8]; uint32_t up[8]; const uint32_t* u; int inside = T >= 8 && T + 8 <= w;
        if (inside) { for (int k = 0; k < 8; k++) r[k] = _mm256_loadu_si256((const __m256i*)(s[k] + 4 * (size_t)(T - k))); u = (const uint32_t*)(p + 4 * (size_t)T); }
        else
        {
            for (int k = 0; k < 8; k++)
            {
                uint32_t t[8] = { 0 }; int x0 = T - k, lo = x0 < 0 ? -x0 : 0, hi = w - x0 < 8 ? w - x0 : 8;
                if (hi > lo) memcpy(t + lo, s[k] + 4 * (size_t)(x0 + lo), 4 * (size_t)(hi - lo));
                r[k] = _mm256_loadu_si256((const __m256i*)t);
            }
            memset(up, 0, sizeof up); if (T < w) memcpy(up, p + 4 * (size_t)T, 4 * (size_t)(w - T < 8 ? w - T : 8)); u = up;
        }
        __m256i any = _mm256_or_si256(_mm256_or_si256(_mm256_or_si256(r[0], r[1]), _mm256_or_si256(r[2], r[3])), _mm256_or_si256(_mm256_or_si256(r[4], r[5]), _mm256_or_si256(r[6], r[7])));
        if (inside && _mm256_testz_si256(any, any))
        {
            /* no change anywhere in the block and one colour all around it: the block is that colour */
            __m256i k0 = _mm256_broadcastd_epi32(_mm256_castsi256_si128(o));
            __m256i df = _mm256_or_si256(_mm256_or_si256(_mm256_xor_si256(o, k0), _mm256_xor_si256(c, k0)), _mm256_xor_si256(_mm256_loadu_si256((const __m256i*)u), k0));
            if (_mm256_testz_si256(df, df) && (!fm->hasNone || _mm256_testz_si256(k0, k0)))
            {
                for (int k = 0; k < 8; k++) _mm256_storeu_si256((__m256i*)(d[k] + 4 * (size_t)(T - k)), k0);
                continue;
            }
        }
        pw_transpose(r);
        if (fm->allPaeth)
            for (int j = 0; j < 8; j++)
            {
                __m256i b = _mm256_blend_epi32(_mm256_permutevar8x32_epi32(o, shift), _mm256_castsi128_si256(_mm_cvtsi32_si128((int)u[j])), 1);
                o = _mm256_add_epi8(r[j], pw_paeth(o, b, c)); c = b; r[j] = o;
            }
        else
            for (int j = 0; j < 8; j++)
            {
                __m256i b = _mm256_blend_epi32(_mm256_permutevar8x32_epi32(o, shift), _mm256_castsi128_si256(_mm_cvtsi32_si128((int)u[j])), 1);
                __m256i avg = _mm256_sub_epi8(_mm256_avg_epu8(o, b), _mm256_and_si256(_mm256_xor_si256(o, b), one));
                __m256i e = _mm256_or_si256(_mm256_or_si256(_mm256_and_si256(o, fm->m1), _mm256_and_si256(b, fm->m2)), _mm256_and_si256(avg, fm->m3));
                e = _mm256_or_si256(e, _mm256_and_si256(pw_paeth(o, b, c), fm->m4));
                o = _mm256_add_epi8(r[j], e); c = b; r[j] = o;
            }
        pw_transpose(r);
        if (inside) for (int k = 0; k < 8; k++) _mm256_storeu_si256((__m256i*)(d[k] + 4 * (size_t)(T - k)), r[k]);
        else
            for (int k = 0; k < 8; k++)
            {
                uint32_t t[8]; int x0 = T - k, lo = x0 < 0 ? -x0 : 0, hi = w - x0 < 8 ? w - x0 : 8;
                _mm256_storeu_si256((__m256i*)t, r[k]); if (hi > lo) memcpy(d[k] + 4 * (size_t)(x0 + lo), t + lo, 4 * (size_t)(hi - lo));
            }
    }
}

int sf_unfilter_to(uint8_t* d, const uint8_t* s, const uint8_t* p, int n, int bpp, int filter);

/* one row, with zero blocks skipped */
static int pw_row(uint8_t* d, const uint8_t* s, const uint8_t* p, int w, int f)
{
    int n = 4 * w, i = 0;
    if (f == 0) { memcpy(d, s, (size_t)n); return 1; }
    if (f == 2)
    {
        for (; i + 32 <= n; i += 32) _mm256_storeu_si256((__m256i*)(d + i), _mm256_add_epi8(_mm256_loadu_si256((const __m256i*)(s + i)), _mm256_loadu_si256((const __m256i*)(p + i))));
        for (; i < n; i++) d[i] = (uint8_t)(s[i] + p[i]);
        return 1;
    }
    if (f != 1 && f != 3 && f != 4) return 0;
    __m128i a = _mm_setzero_si128(), c = a, one = _mm_set1_epi8(1);
    for (; i < n; )
    {
        if (i + 32 <= n)
        {
            __m256i v = _mm256_loadu_si256((const __m256i*)(s + i));
            if (_mm256_testz_si256(v, v))
            {
                __m256i k = _mm256_broadcastd_epi32(a);
                if (f == 1) { _mm256_storeu_si256((__m256i*)(d + i), k); i += 32; continue; }
                __m256i df = _mm256_xor_si256(_mm256_loadu_si256((const __m256i*)(p + i)), k);
                __m128i dc = _mm_xor_si128(c, a);
                if (_mm256_testz_si256(df, df) && (f == 3 || _mm_cvtsi128_si32(dc) == 0)) { _mm256_storeu_si256((__m256i*)(d + i), k); c = a; i += 32; continue; }
            }
        }
        int e = i + 32 <= n ? i + 32 : n;
        for (; i < e; i += 4)
        {
            int si, pi; memcpy(&si, s + i, 4); memcpy(&pi, p + i, 4);
            __m128i x = _mm_cvtsi32_si128(si), b = _mm_cvtsi32_si128(pi), q;
            if (f == 1) q = a;
            else if (f == 3) q = _mm_sub_epi8(_mm_avg_epu8(a, b), _mm_and_si128(_mm_xor_si128(a, b), one));
            else
            {
                __m128i a0 = _mm_subs_epu8(b, c), a1 = _mm_subs_epu8(c, b), b0 = _mm_subs_epu8(a, c), b1 = _mm_subs_epu8(c, a);
                __m128i pa = _mm_or_si128(a0, a1), pb = _mm_or_si128(b0, b1), P = _mm_adds_epu8(a0, b0), N = _mm_adds_epu8(a1, b1);
                __m128i pc = _mm_or_si128(_mm_subs_epu8(P, N), _mm_subs_epu8(N, P)), m = _mm_min_epu8(pb, pc);
                q = _mm_blendv_epi8(_mm_blendv_epi8(c, b, _mm_cmpeq_epi8(m, pb)), a, _mm_cmpeq_epi8(_mm_min_epu8(pa, m), pa));
            }
            a = _mm_add_epi8(x, q); c = b; si = _mm_cvtsi128_si32(a); memcpy(d + i, &si, 4);
        }
    }
    return 1;
}

/* rows y0..y0+cnt-1: src = filter byte + bytes per row, stride 1+4w; out = first output row, going down by outStep per row */
static int pw_rows(const uint8_t* src, int cnt, int w, uint8_t* out, ptrdiff_t outStep, const uint8_t* above)
{
    size_t st = 1 + 4 * (size_t)w; int r = 0;
    while (r < cnt)
    {
        int slow = 0;
        if (cnt - r >= 8 && w >= 16)
        {
            for (int k = 0; k < 8; k++) { int f = src[(r + k) * st]; if (f > 4) return 0; slow += f == 1 || f >= 3; }
            if (slow >= 3)
            {
                uint8_t* d[8]; const uint8_t* s[8]; int32_t m[4][8]; PwMask fm; memset(m, 0, sizeof m); fm.allPaeth = 1; fm.hasNone = 0;
                for (int k = 0; k < 8; k++)
                {
                    const uint8_t* q = src + (r + k) * st; int f = q[0]; s[k] = q + 1; d[k] = out + (ptrdiff_t)(r + k) * outStep;
                    if (f) m[f - 1][k] = -1; else fm.hasNone = 1; if (f != 4) fm.allPaeth = 0;
                }
                fm.m1 = _mm256_loadu_si256((const __m256i*)m[0]); fm.m2 = _mm256_loadu_si256((const __m256i*)m[1]); fm.m3 = _mm256_loadu_si256((const __m256i*)m[2]); fm.m4 = _mm256_loadu_si256((const __m256i*)m[3]);
                pw_wave8(d, s, r ? out + (ptrdiff_t)(r - 1) * outStep : above, w, &fm); r += 8; continue;
            }
        }
        int e = cnt - r >= 8 ? r + 8 : cnt;
        for (; r < e; r++) { const uint8_t* q = src + r * st; if (!pw_row(out + (ptrdiff_t)r * outStep, q + 1, r ? out + (ptrdiff_t)(r - 1) * outStep : above, w, q[0])) return 0; }
    }
    return 1;
}
