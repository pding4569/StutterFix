/* psnrwave.h - StutterFix (MIT): the resolution-pick steps (sample, box downscale, compare) for RGBA with AVX2.
 * First sf_upsample_psnr100:
 * Same arithmetic per pixel as the scalar loop (same order of float operations), two pixels at a time. Blocks of 8 output
 * pixels whose error is exactly 0 are skipped: all alpha 0 on both sides (nothing visible, not counted), or one single colour
 * on both sides (interpolating equal texels returns the texel). Only the order of the final double sum differs. */
#include <immintrin.h>
#include <intrin.h>
#include <math.h>
#include <stdint.h>
#include <string.h>
static __forceinline __m256 pr_px2(const uint8_t* a, const uint8_t* b)
{
    int u, v; memcpy(&u, a, 4); memcpy(&v, b, 4);
    return _mm256_cvtepi32_ps(_mm256_cvtepu8_epi32(_mm_insert_epi32(_mm_cvtsi32_si128(u), v, 1)));
}
/* one output row; x0 = pairs of source columns, fx = weights; adds to *se / *n */
static void pr_row(const uint8_t* orow, const uint8_t* r0, const uint8_t* r1, const int* x0, const float* fx, float t, int w, double* se, long long* n)
{
    const __m256i am = _mm256_set1_epi32((int)0xFF000000u); const __m256 k255 = _mm256_set1_ps(255.0f), vt = _mm256_set1_ps(t), zero = _mm256_setzero_ps();
    __m256d s0 = _mm256_setzero_pd(), s1 = s0; long long cnt = 0; int x = 0;
    for (; x + 8 <= w; x += 8)
    {
        __m256i o = _mm256_loadu_si256((const __m256i*)(orow + 4 * (size_t)x));
        int lo = x0[2 * x], hi = x0[2 * (x + 7) + 1], m = hi - lo + 1;   /* source texels this block uses */
        if (m <= 8)
        {
            __m256i first = _mm256_broadcastd_epi32(_mm256_castsi256_si128(o)), df = _mm256_xor_si256(o, first), al = o;
            uint32_t k; int same, i; memcpy(&k, orow + 4 * (size_t)x, 4); same = _mm256_testz_si256(df, df);
            if (same || _mm256_testz_si256(al, am))
            {
                uint32_t d = 0, a = 0;
                for (i = lo; i <= hi; i++) { uint32_t p, q; memcpy(&p, r0 + 4 * (size_t)i, 4); memcpy(&q, r1 + 4 * (size_t)i, 4); d |= (p ^ k) | (q ^ k); a |= p | q; }
                if (!(a >> 24) && _mm256_testz_si256(al, am)) continue;
                if (same && !d) { cnt += 8; continue; }
            }
        }
        for (int j = x; j < x + 8; j += 2)
        {
            const int* c = x0 + 2 * j; __m256 tx = _mm256_insertf128_ps(_mm256_castps128_ps256(_mm_set1_ps(fx[j])), _mm_set1_ps(fx[j + 1]), 1);
            __m256 a0 = pr_px2(r0 + 4 * (size_t)c[0], r0 + 4 * (size_t)c[2]), a1 = pr_px2(r0 + 4 * (size_t)c[1], r0 + 4 * (size_t)c[3]);
            __m256 b0 = pr_px2(r1 + 4 * (size_t)c[0], r1 + 4 * (size_t)c[2]), b1 = pr_px2(r1 + 4 * (size_t)c[1], r1 + 4 * (size_t)c[3]);
            __m256 top = _mm256_add_ps(a0, _mm256_mul_ps(_mm256_sub_ps(a1, a0), tx)), bot = _mm256_add_ps(b0, _mm256_mul_ps(_mm256_sub_ps(b1, b0), tx));
            __m256 v = _mm256_add_ps(top, _mm256_mul_ps(_mm256_sub_ps(bot, top), vt));
            __m256 q = pr_px2(orow + 4 * (size_t)j, orow + 4 * (size_t)(j + 1));
            __m256 oa = _mm256_permute_ps(q, 0xFF), ca = _mm256_permute_ps(v, 0xFF);
            __m256 d = _mm256_sub_ps(_mm256_div_ps(_mm256_mul_ps(q, oa), k255), _mm256_div_ps(_mm256_mul_ps(v, ca), k255));
            d = _mm256_blend_ps(d, _mm256_sub_ps(oa, ca), 0x88); d = _mm256_mul_ps(d, d);
            s0 = _mm256_add_pd(s0, _mm256_cvtps_pd(_mm256_castps256_ps128(d))); s1 = _mm256_add_pd(s1, _mm256_cvtps_pd(_mm256_extractf128_ps(d, 1)));
            cnt += __popcnt(_mm256_movemask_ps(_mm256_or_ps(_mm256_cmp_ps(oa, zero, _CMP_GT_OQ), _mm256_cmp_ps(ca, zero, _CMP_GT_OQ))) & 0x88);
        }
    }
    { double r[4]; _mm256_storeu_pd(r, _mm256_add_pd(s0, s1)); *se += r[0] + r[1] + r[2] + r[3]; } *n += cnt;
    _mm256_zeroupper();
    for (; x < w; x++)
    {
        const uint8_t* p00 = r0 + 4 * (size_t)x0[2 * x], * p01 = r0 + 4 * (size_t)x0[2 * x + 1], * p10 = r1 + 4 * (size_t)x0[2 * x], * p11 = r1 + 4 * (size_t)x0[2 * x + 1]; float c[4], tx = fx[x];
        for (int ch = 0; ch < 4; ch++) { float top = p00[ch] + (p01[ch] - p00[ch]) * tx, bot = p10[ch] + (p11[ch] - p10[ch]) * tx; c[ch] = top + (bot - top) * t; }
        float oa = orow[x * 4 + 3], ca = c[3];
        for (int ch = 0; ch < 3; ch++) { float d = orow[x * 4 + ch] * oa / 255.0f - c[ch] * ca / 255.0f; *se += d * d; }
        *se += (oa - ca) * (oa - ca); if (oa > 0 || ca > 0) ++*n;
    }
}
static int pr_has_avx2(void)
{
    static int have = -1; int r[4];
    if (have < 0) { __cpuid(r, 0); if (r[0] < 7) have = 0; else { int os, a2; __cpuid(r, 1); os = (r[2] & (1 << 27)) && (r[2] & (1 << 28)) && (_xgetbv(0) & 6) == 6; __cpuidex(r, 7, 0); a2 = (r[1] >> 5) & 1; have = os && a2; } }
    return have;
}

/* ---- sf_downscale for RGBA and an exact factor k = 2 or 4 (every box is k x k). Same bytes as the general code:
 * q = floor(s / a + 0.5) with s <= 16 * 255 * 255 and a <= 16 * 255. s / a is either exactly m + 1/2 (exact in float too) or at
 * least 1 / (2a) >= 1.2e-4 away from it, and the float error is below 2.4e-5, so float division rounds the same way. ---- */
static __forceinline void pk_add(const uint8_t* p, __m256i* w, __m256i* u)   /* 4 pixels -> sums of pairs: [0+1 | 2+3] */
{
    const __m256i keep = _mm256_set1_epi64x(0x0000FFFFFFFFFFFFll), one = _mm256_set1_epi64x(0x0001000000000000ll), z = _mm256_setzero_si256();
    __m256i v = _mm256_cvtepu8_epi16(_mm_loadu_si128((const __m128i*)p));
    __m256i al = _mm256_shufflehi_epi16(_mm256_shufflelo_epi16(v, 0xFF), 0xFF);
    __m256i m = _mm256_mullo_epi16(v, _mm256_or_si256(_mm256_and_si256(al, keep), one));
    *w = _mm256_add_epi32(*w, _mm256_add_epi32(_mm256_unpacklo_epi16(m, z), _mm256_unpackhi_epi16(m, z)));
    *u = _mm256_add_epi32(*u, _mm256_add_epi32(_mm256_unpacklo_epi16(v, z), _mm256_unpackhi_epi16(v, z)));
}
static __forceinline __m256i pk_fold(__m256i a, __m256i b) { return _mm256_add_epi32(_mm256_permute2x128_si256(a, b, 0x20), _mm256_permute2x128_si256(a, b, 0x31)); }
static void pk_downscale(const uint8_t* s0, int w, int nw, int nh, int k, uint8_t* d0)
{
    const size_t st = 4 * (size_t)w; const int sh = k == 4 ? 4 : 2; const __m256i half = _mm256_set1_epi32(k * k / 2), z = _mm256_setzero_si256();
    for (int y = 0; y < nh; y++)
    {
        const uint8_t* r = s0 + (size_t)y * k * st; uint8_t* q = d0 + (size_t)y * nw * 4; int x = 0;
        for (; x < nw; x += 2)
        {
            uint8_t tmp[4 * 32]; const uint8_t* p = r + (size_t)x * k * 4; size_t ps = st; int last = x + 1 >= nw;
            if (last) { memset(tmp, 0, sizeof tmp); for (int i = 0; i < k; i++) memcpy(tmp + 32 * i, p + (size_t)i * st, 4 * (size_t)k); p = tmp; ps = 32; }
            __m256i W, U;
            if (k == 4)
            {
                __m256i o = z; for (int i = 0; i < 4; i++) o = _mm256_or_si256(o, _mm256_loadu_si256((const __m256i*)(p + i * ps)));
                if (_mm256_testz_si256(o, o)) { memset(q + 4 * (size_t)x, 0, last ? 4 : 8); continue; }
                __m256i w0 = z, u0 = z, w1 = z, u1 = z; for (int i = 0; i < 4; i++) { pk_add(p + i * ps, &w0, &u0); pk_add(p + i * ps + 16, &w1, &u1); }
                W = pk_fold(w0, w1); U = pk_fold(u0, u1);
            }
            else
            {
                __m128i o = _mm_or_si128(_mm_loadu_si128((const __m128i*)p), _mm_loadu_si128((const __m128i*)(p + ps)));
                if (_mm_testz_si128(o, o)) { memset(q + 4 * (size_t)x, 0, last ? 4 : 8); continue; }
                W = z; U = z; pk_add(p, &W, &U); pk_add(p + ps, &W, &U);
            }
            __m256i a = _mm256_shuffle_epi32(W, 0xFF), none = _mm256_cmpeq_epi32(a, z);
            __m256i c = _mm256_cvttps_epi32(_mm256_add_ps(_mm256_div_ps(_mm256_cvtepi32_ps(W), _mm256_cvtepi32_ps(_mm256_or_si256(a, _mm256_srli_epi32(none, 31)))), _mm256_set1_ps(0.5f)));
            __m256i plain = _mm256_srl_epi32(_mm256_add_epi32(U, half), _mm_cvtsi32_si128(sh));
            c = _mm256_blend_epi32(_mm256_blendv_epi8(c, plain, none), _mm256_srl_epi32(_mm256_add_epi32(a, half), _mm_cvtsi32_si128(sh)), 0x88);
            c = _mm256_packs_epi32(c, c); c = _mm256_packus_epi16(c, c);
            { int e = _mm_cvtsi128_si32(_mm256_castsi256_si128(c)); memcpy(q + 4 * (size_t)x, &e, 4); if (!last) { e = _mm_cvtsi128_si32(_mm256_extracti128_si256(c, 1)); memcpy(q + 4 * (size_t)x + 4, &e, 4); } }
        }
    }
    _mm256_zeroupper();
}

/* ---- one 32 x 32 sample tile of sf_res_probe100 (RGBA). A tile with alpha 0 everywhere adds nothing; a tile of one colour has
 * error 0 (the box average of equal pixels is that pixel). Otherwise the scalar arithmetic, two pixels at a time. ---- */
static void pk_tile(const uint8_t* px, size_t st, int k, double* se, long long* n)
{
    enum { T = 32 }; int nb = T / k, i, x, y; __declspec(align(32)) float blk[16][16][4]; int b0[T], b1[T]; float fx[T];
    const __m256i am = _mm256_set1_epi32((int)0xFF000000u); const __m256 k255 = _mm256_set1_ps(255.0f), zero = _mm256_setzero_ps();
    {
        __m256i first = _mm256_set1_epi32(*(const int*)px), df = _mm256_setzero_si256(), al = df;
        for (y = 0; y < T; y++) { const uint8_t* p = px + y * st; for (i = 0; i < 128; i += 32) { __m256i v = _mm256_loadu_si256((const __m256i*)(p + i)); df = _mm256_or_si256(df, _mm256_xor_si256(v, first)); al = _mm256_or_si256(al, v); }
            if ((y & 3) == 3 && !_mm256_testz_si256(df, df) && !_mm256_testz_si256(al, am)) break; }
        if (y == T) { if (_mm256_testz_si256(al, am)) return; if (_mm256_testz_si256(df, df)) { *n += T * T; return; } }
    }
    for (int by = 0; by < nb; by++) for (int bx = 0; bx < nb; bx++)
    {
        unsigned sa = 0, sc[3] = { 0, 0, 0 }, pc[3] = { 0, 0, 0 };
        for (y = 0; y < k; y++) { const uint8_t* p = px + (by * k + y) * st + bx * k * 4; for (x = 0; x < k; x++, p += 4) { unsigned a = p[3]; sa += a; sc[0] += p[0] * a; sc[1] += p[1] * a; sc[2] += p[2] * a; pc[0] += p[0]; pc[1] += p[1]; pc[2] += p[2]; } }
        for (int c = 0; c < 3; c++) blk[by][bx][c] = sa ? (float)sc[c] / (float)sa : (float)pc[c] / (k * k);
        blk[by][bx][3] = (float)sa / (k * k);
    }
    for (x = 0; x < T; x++) { float u = (x + 0.5f) / k - 0.5f; int a = (int)floorf(u); float f = u - a; int b = a + 1; if (a < 0) { a = 0; f = 0; } if (b > nb - 1) b = nb - 1; if (a > nb - 1) a = nb - 1; b0[x] = a; b1[x] = b; fx[x] = f; }
    __m256d s0 = _mm256_setzero_pd(), s1 = s0; long long cnt = 0;
    for (y = 0; y < T; y++)
    {
        const uint8_t* p = px + y * st; __m256 fy = _mm256_set1_ps(fx[y]);
        for (x = 0; x < T; x += 2)
        {
#define PK2(r, a, b) _mm256_insertf128_ps(_mm256_castps128_ps256(_mm_load_ps(blk[r][a])), _mm_load_ps(blk[r][b]), 1)
            __m256 tx = _mm256_insertf128_ps(_mm256_castps128_ps256(_mm_set1_ps(fx[x])), _mm_set1_ps(fx[x + 1]), 1);
            __m256 l0 = PK2(b0[y], b0[x], b0[x + 1]), l1 = PK2(b0[y], b1[x], b1[x + 1]), m0 = PK2(b1[y], b0[x], b0[x + 1]), m1 = PK2(b1[y], b1[x], b1[x + 1]);
#undef PK2
            __m256 t0 = _mm256_add_ps(l0, _mm256_mul_ps(_mm256_sub_ps(l1, l0), tx)), t1 = _mm256_add_ps(m0, _mm256_mul_ps(_mm256_sub_ps(m1, m0), tx));
            __m256 v = _mm256_add_ps(t0, _mm256_mul_ps(_mm256_sub_ps(t1, t0), fy)), q = pr_px2(p + 4 * x, p + 4 * x + 4);
            __m256 oa = _mm256_permute_ps(q, 0xFF), ca = _mm256_permute_ps(v, 0xFF), d = _mm256_sub_ps(_mm256_div_ps(_mm256_mul_ps(q, oa), k255), _mm256_div_ps(_mm256_mul_ps(v, ca), k255));
            d = _mm256_blend_ps(d, _mm256_sub_ps(oa, ca), 0x88); d = _mm256_mul_ps(d, d);
            s0 = _mm256_add_pd(s0, _mm256_cvtps_pd(_mm256_castps256_ps128(d))); s1 = _mm256_add_pd(s1, _mm256_cvtps_pd(_mm256_extractf128_ps(d, 1)));
            cnt += __popcnt(_mm256_movemask_ps(_mm256_or_ps(_mm256_cmp_ps(oa, zero, _CMP_GT_OQ), _mm256_cmp_ps(ca, zero, _CMP_GT_OQ))) & 0x88);
        }
    }
    { double r[4]; _mm256_storeu_pd(r, _mm256_add_pd(s0, s1)); *se += r[0] + r[1] + r[2] + r[3]; } *n += cnt;
}
