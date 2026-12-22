/* sfbc7m6.h - StutterFix 자체 구현. BC7 모드 6 을 16블록씩(AVX2). sfbc7.ispc 의 모드 6(후보 0)과 바이트까지 같은 결과.
 * 16비트 값은 레인 0..15 순서, 32비트/실수는 unpacklo/unpackhi 가 내는 두 반쪽(a: 레인 0-3,8-11 / b: 4-7,12-15)이다. packs(a,b) 로 다시 합치면 제자리라
 * 128비트 칸을 넘는 섞기가 없다.
 * 같은 결과를 더 싸게 내는 근거
 *  - 보간: ((64-w)*e0 + w*e1 + 32) >> 6 = e0 + ((w*(e1-e0) + 32) >> 6) = e0 + mulhrs(8*(e1-e0), 64*w)  (mulhrs = (x*y + 0x4000) >> 15)
 *  - 최소제곱의 합(aa, ab, bb, sa, sb)은 1/4096, 1/64 의 배수이고 2^24 안이라 실수 합이 정확하다 -> 정수로 구해 나눈다
 *  - 공분산: 평균이 1/16 의 배수라 곱은 1/256 의 배수. 합이 65536 보다 작으면 실수 합이 정확하다 -> 정수로. 넘는 레인이 있으면 원래 순서대로 실수로 더한다
 *  - 후보 k 를 0..15 로 자르면 범위 밖 후보는 가장자리와 같은 값이 되고, 같은 오차면 먼저(작은 k) 것을 고르므로 결과가 같다 */
#include <stdint.h>
#include <immintrin.h>

typedef struct { __m256 a, b; } F2;
typedef struct { __m256i a, b; } I2;
#define EACH(c) for (int c = 0; c < 4; c++)

static __forceinline F2 f2_i16(__m256i v) { __m256i s = _mm256_srai_epi16(v, 15); F2 r = { _mm256_cvtepi32_ps(_mm256_unpacklo_epi16(v, s)), _mm256_cvtepi32_ps(_mm256_unpackhi_epi16(v, s)) }; return r; }
static __forceinline __m256i m16(F2 m) { return _mm256_packs_epi32(_mm256_castps_si256(m.a), _mm256_castps_si256(m.b)); }
static __forceinline __m256i sel(__m256i m, __m256i x, __m256i y) { return _mm256_blendv_epi8(y, x, m); }

/* 가중치 표: idx(0..15) 가 든 16비트 칸 -> w (0..64) */
static __forceinline __m256i weight(__m256i k)
{
    const __m256i t = _mm256_setr_epi8(0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64, 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64);
    return _mm256_shuffle_epi8(t, _mm256_or_si256(k, _mm256_set1_epi16((short)0x8000)));   /* 위 바이트는 0 */
}

/* 끝점 하나: 실수 e[4] -> 7비트 q, 값 v = q*2+p, p */
static __forceinline void quant_end(const F2 e[4], __m256i q[4], __m256i v[4], __m256i* pbit)
{
    const __m256 half = _mm256_set1_ps(0.5f), one = _mm256_set1_ps(1.0f), w8 = _mm256_set1_ps(8.0f); const __m256i top = _mm256_set1_epi32(127);
    I2 q0[4], q1[4]; F2 less;
#define QHALF(h) { __m256 s0 = _mm256_setzero_ps(), s1 = s0; \
        for (int c = 0; c < 4; c++) { \
            __m256 x = e[c].h; __m256i i0 = _mm256_min_epi32(_mm256_cvttps_epi32(_mm256_add_ps(_mm256_mul_ps(x, half), half)), top); \
            __m256i i1 = _mm256_cvttps_epi32(_mm256_add_ps(_mm256_mul_ps(_mm256_sub_ps(x, one), half), half)); \
            __m256 f0 = _mm256_cvtepi32_ps(_mm256_add_epi32(i0, i0)), f1 = _mm256_cvtepi32_ps(i1), d0 = _mm256_sub_ps(f0, x), d1; \
            f1 = _mm256_add_ps(_mm256_add_ps(f1, f1), one); d1 = _mm256_sub_ps(f1, x); q0[c].h = i0; q1[c].h = i1; \
            if (c == 3) { s0 = _mm256_add_ps(s0, _mm256_mul_ps(_mm256_mul_ps(w8, d0), d0)); s1 = _mm256_add_ps(s1, _mm256_mul_ps(_mm256_mul_ps(w8, d1), d1)); } \
            else { s0 = _mm256_add_ps(s0, _mm256_mul_ps(d0, d0)); s1 = _mm256_add_ps(s1, _mm256_mul_ps(d1, d1)); } } \
        less.h = _mm256_cmp_ps(s1, s0, _CMP_LT_OQ); }
    QHALF(a) QHALF(b)
#undef QHALF
    { __m256i m = m16(less), p = _mm256_srli_epi16(m, 15); *pbit = p;
      EACH(c) { __m256i z = sel(m, _mm256_packs_epi32(q1[c].a, q1[c].b), _mm256_packs_epi32(q0[c].a, q0[c].b)); q[c] = z; v[c] = _mm256_or_si256(_mm256_add_epi16(z, z), p); } }
}

/* 픽셀마다 가장 가까운 인덱스(어림 +-2). 오차 합은 32비트 두 반쪽. 돌려주는 값: 16비트로 넘친 픽셀이 있는 레인 */
static __forceinline __m256i assign16(const __m256i px[16][4], const __m256i e0[4], const __m256i e1[4], __m256i idx[16], I2* err)
{
    const __m256i zero = _mm256_setzero_si256(), k15 = _mm256_set1_epi16(15), ones = _mm256_set1_epi16(-1); const __m256 f15 = _mm256_set1_ps(15.0f), half = _mm256_set1_ps(0.5f);
    __m256i ax[4], a8[4], l01, h01, l23, h23, ea = zero, eb = zero, over = zero; F2 len;
    EACH(c) { ax[c] = _mm256_sub_epi16(e1[c], e0[c]); a8[c] = _mm256_slli_epi16(ax[c], 3); }
    l01 = _mm256_unpacklo_epi16(ax[0], ax[1]); h01 = _mm256_unpackhi_epi16(ax[0], ax[1]); l23 = _mm256_unpacklo_epi16(ax[2], ax[3]); h23 = _mm256_unpackhi_epi16(ax[2], ax[3]);
    len.a = _mm256_cvtepi32_ps(_mm256_add_epi32(_mm256_madd_epi16(l01, l01), _mm256_madd_epi16(l23, l23)));
    len.b = _mm256_cvtepi32_ps(_mm256_add_epi32(_mm256_madd_epi16(h01, h01), _mm256_madd_epi16(h23, h23)));
    for (int i = 0; i < 16; i++)
    {
        __m256i t0 = _mm256_sub_epi16(px[i][0], e0[0]), t1 = _mm256_sub_epi16(px[i][1], e0[1]), t2 = _mm256_sub_epi16(px[i][2], e0[2]), t3 = _mm256_sub_epi16(px[i][3], e0[3]);
        __m256i da = _mm256_add_epi32(_mm256_madd_epi16(_mm256_unpacklo_epi16(t0, t1), l01), _mm256_madd_epi16(_mm256_unpacklo_epi16(t2, t3), l23));
        __m256i db = _mm256_add_epi32(_mm256_madd_epi16(_mm256_unpackhi_epi16(t0, t1), h01), _mm256_madd_epi16(_mm256_unpackhi_epi16(t2, t3), h23));
        /* floor 대신 버림: 음수와 0/0(길이 0)은 아래에서 0 으로 잘려 같은 값이 된다 */
        __m256i ga = _mm256_cvttps_epi32(_mm256_add_ps(_mm256_mul_ps(_mm256_div_ps(_mm256_cvtepi32_ps(da), len.a), f15), half));
        __m256i gb = _mm256_cvttps_epi32(_mm256_add_ps(_mm256_mul_ps(_mm256_div_ps(_mm256_cvtepi32_ps(db), len.b), f15), half));
        __m256i g = _mm256_min_epi16(_mm256_max_epi16(_mm256_packs_epi32(ga, gb), zero), k15), k[5], e[5], best, bi;
        k[0] = _mm256_max_epi16(_mm256_add_epi16(g, _mm256_set1_epi16(-2)), zero); k[1] = _mm256_max_epi16(_mm256_add_epi16(g, ones), zero); k[2] = g;
        k[3] = _mm256_min_epi16(_mm256_sub_epi16(g, ones), k15); k[4] = _mm256_min_epi16(_mm256_add_epi16(g, _mm256_set1_epi16(2)), k15);
#define CAND(o) { __m256i w = _mm256_slli_epi16(weight(k[o]), 6); \
            __m256i a = _mm256_sub_epi16(t0, _mm256_mulhrs_epi16(a8[0], w)), b = _mm256_sub_epi16(t1, _mm256_mulhrs_epi16(a8[1], w)), c = _mm256_sub_epi16(t2, _mm256_mulhrs_epi16(a8[2], w)), d = _mm256_sub_epi16(t3, _mm256_mulhrs_epi16(a8[3], w)); \
            e[o] = _mm256_adds_epu16(_mm256_adds_epu16(_mm256_mullo_epi16(a, a), _mm256_mullo_epi16(b, b)), _mm256_adds_epu16(_mm256_mullo_epi16(c, c), _mm256_mullo_epi16(d, d))); }
        CAND(0) CAND(1) CAND(2) CAND(3) CAND(4)
#undef CAND
        best = _mm256_min_epu16(_mm256_min_epu16(_mm256_min_epu16(e[0], e[1]), _mm256_min_epu16(e[2], e[3])), e[4]);
        bi = k[4]; bi = sel(_mm256_cmpeq_epi16(e[3], best), k[3], bi); bi = sel(_mm256_cmpeq_epi16(e[2], best), k[2], bi); bi = sel(_mm256_cmpeq_epi16(e[1], best), k[1], bi); bi = sel(_mm256_cmpeq_epi16(e[0], best), k[0], bi);
        idx[i] = bi; over = _mm256_max_epu16(over, best);
        ea = _mm256_add_epi32(ea, _mm256_unpacklo_epi16(best, zero)); eb = _mm256_add_epi32(eb, _mm256_unpackhi_epi16(best, zero));
    }
    err->a = ea; err->b = eb; return _mm256_cmpeq_epi16(over, ones);
}
/* 넘친 레인만 32비트로 다시(드물다) */
static __declspec(noinline) void assign_wide16(const __m256i px[16][4], const __m256i e0[4], const __m256i e1[4], unsigned lanes, __m256i idx[16], I2* err)
{
    const int16_t* p = (const int16_t*)px, * a = (const int16_t*)e0, * b = (const int16_t*)e1; int16_t* o = (int16_t*)idx; int32_t* r = (int32_t*)err;
    static const uint8_t slot[16] = { 0, 1, 2, 3, 8, 9, 10, 11, 4, 5, 6, 7, 12, 13, 14, 15 };   /* 레인 -> 두 반쪽을 이은 배열의 자리 */
    for (int l = 0; l < 16; l++)
    {
        int len2 = 0, total = 0; if (!(lanes >> (2 * l) & 1)) continue;
        EACH(c) { int x = b[16 * c + l] - a[16 * c + l]; len2 += x * x; }
        for (int i = 0; i < 16; i++)
        {
            int d = 0, g = 0, best = -1, bi = 0; EACH(c) d += (p[64 * i + 16 * c + l] - a[16 * c + l]) * (b[16 * c + l] - a[16 * c + l]);
            if (len2 > 0) { __m128 t = _mm_div_ss(_mm_cvt_si2ss(_mm_setzero_ps(), d), _mm_cvt_si2ss(_mm_setzero_ps(), len2)); t = _mm_add_ss(_mm_mul_ss(t, _mm_set_ss(15.0f)), _mm_set_ss(0.5f)); g = _mm_cvtt_ss2si(t); g = g < 0 ? 0 : g > 15 ? 15 : g; }
            for (int k = g - 2; k <= g + 2; k++)
            {
                int w, e = 0; if (k < 0 || k > 15) continue; w = (k * 273 + 32) >> 6;
                EACH(c) { int v = ((64 - w) * a[16 * c + l] + w * b[16 * c + l] + 32) >> 6, x = p[64 * i + 16 * c + l] - v; e += x * x; }
                if (best < 0 || e < best) { best = e; bi = k; }
            }
            o[16 * i + l] = (int16_t)bi; total += best;
        }
        r[slot[l]] = total;
    }
}

/* lanes: 뒤집은 픽셀(픽셀마다 u32 16개, 순서는 블록 0-3, 8-11, 4-7, 12-15 라서 packus 뒤에 레인 = 블록 번호가 된다).
 * out: 블록마다 16바이트, errv: 알파가 변하고 오차가 남으면 그 오차(아니면 0), se: 보이는 오차 */
static void m6_16(const uint32_t* lanes, uint8_t out[16][16], int errv[16], int64_t se[16])
{
    const __m256i zero = _mm256_setzero_si256(), low = _mm256_set1_epi32(255); const __m256 fz = _mm256_setzero_ps(), f255 = _mm256_set1_ps(255.0f);
    __m256i px[16][4], sum[4], pl[8][4], ph[8][4], av = zero; F2 mean[4], d[16][4], cov[4][4], ax[4], fe0[4], fe1[4];
    for (int i = 0; i < 16; i++)
    {
        __m256i x = _mm256_load_si256((const __m256i*)(lanes + 16 * i)), y = _mm256_load_si256((const __m256i*)(lanes + 16 * i + 8));
        px[i][0] = _mm256_packs_epi32(_mm256_and_si256(x, low), _mm256_and_si256(y, low));
        px[i][1] = _mm256_packs_epi32(_mm256_and_si256(_mm256_srli_epi32(x, 8), low), _mm256_and_si256(_mm256_srli_epi32(y, 8), low));
        px[i][2] = _mm256_packs_epi32(_mm256_and_si256(_mm256_srli_epi32(x, 16), low), _mm256_and_si256(_mm256_srli_epi32(y, 16), low));
        px[i][3] = _mm256_packs_epi32(_mm256_srli_epi32(x, 24), _mm256_srli_epi32(y, 24));
        av = _mm256_or_si256(av, _mm256_xor_si256(px[i][3], px[0][3]));
    }
    EACH(c)
    {
        __m256i s = px[0][c]; for (int i = 1; i < 16; i++) s = _mm256_add_epi16(s, px[i][c]); sum[c] = s;
        for (int j = 0; j < 8; j++) { pl[j][c] = _mm256_unpacklo_epi16(px[2 * j][c], px[2 * j + 1][c]); ph[j][c] = _mm256_unpackhi_epi16(px[2 * j][c], px[2 * j + 1][c]); }
        F2 m = f2_i16(s); const __m256 r = _mm256_set1_ps(1.0f / 16.0f); m.a = _mm256_mul_ps(m.a, r); m.b = _mm256_mul_ps(m.b, r); mean[c] = m;
        for (int i = 0; i < 16; i++) { F2 p = { _mm256_cvtepi32_ps(_mm256_unpacklo_epi16(px[i][c], zero)), _mm256_cvtepi32_ps(_mm256_unpackhi_epi16(px[i][c], zero)) }; d[i][c].a = _mm256_sub_ps(p.a, m.a); d[i][c].b = _mm256_sub_ps(p.b, m.b); }
    }
    {
        /* 16 * 공분산 = 16*합(ab) - 합(a)*합(b) */
        const __m256 r = _mm256_set1_ps(1.0f / 16.0f); const __m256i lim = _mm256_set1_epi32((1 << 20) - 1); __m256i big = zero;
        for (int a = 0; a < 4; a++) for (int b = a; b < 4; b++)
        {
            __m256i u = zero, v = zero, sl = _mm256_mullo_epi16(sum[a], sum[b]), sh = _mm256_mulhi_epi16(sum[a], sum[b]);
            for (int j = 0; j < 8; j++) { u = _mm256_add_epi32(u, _mm256_madd_epi16(pl[j][a], pl[j][b])); v = _mm256_add_epi32(v, _mm256_madd_epi16(ph[j][a], ph[j][b])); }
            u = _mm256_sub_epi32(_mm256_slli_epi32(u, 4), _mm256_unpacklo_epi16(sl, sh)); v = _mm256_sub_epi32(_mm256_slli_epi32(v, 4), _mm256_unpackhi_epi16(sl, sh));
            if (a == b) big = _mm256_or_si256(big, _mm256_or_si256(_mm256_cmpgt_epi32(u, lim), _mm256_cmpgt_epi32(v, lim)));
            cov[a][b].a = _mm256_mul_ps(_mm256_cvtepi32_ps(u), r); cov[a][b].b = _mm256_mul_ps(_mm256_cvtepi32_ps(v), r);
        }
        if (!_mm256_testz_si256(big, big))
            for (int a = 0; a < 4; a++) for (int b = a; b < 4; b++)
            {
                __m256 u = _mm256_mul_ps(d[0][a].a, d[0][b].a), v = _mm256_mul_ps(d[0][a].b, d[0][b].b);
                for (int i = 1; i < 16; i++) { u = _mm256_add_ps(u, _mm256_mul_ps(d[i][a].a, d[i][b].a)); v = _mm256_add_ps(v, _mm256_mul_ps(d[i][a].b, d[i][b].b)); }
                cov[a][b].a = u; cov[a][b].b = v;
            }
        for (int a = 1; a < 4; a++) for (int b = 0; b < a; b++) cov[a][b] = cov[b][a];
    }
#define AXIS(h) { \
        const __m256 tiny = _mm256_set1_ps(1e-6f); __m256 mv = cov[0][0].h, x0 = cov[0][0].h, x1 = cov[0][1].h, x2 = cov[0][2].h, x3 = cov[0][3].h, live = _mm256_castsi256_ps(_mm256_set1_epi32(-1)), l, dead, lo, hi; \
        for (int c = 1; c < 4; c++) { __m256 g = _mm256_cmp_ps(cov[c][c].h, mv, _CMP_GT_OQ); mv = _mm256_blendv_ps(mv, cov[c][c].h, g); x0 = _mm256_blendv_ps(x0, cov[c][0].h, g); x1 = _mm256_blendv_ps(x1, cov[c][1].h, g); x2 = _mm256_blendv_ps(x2, cov[c][2].h, g); x3 = _mm256_blendv_ps(x3, cov[c][3].h, g); } \
        for (int it = 0; it < 8; it++) { \
            __m256 n[4]; for (int a = 0; a < 4; a++) n[a] = _mm256_add_ps(_mm256_add_ps(_mm256_add_ps(_mm256_mul_ps(cov[a][0].h, x0), _mm256_mul_ps(cov[a][1].h, x1)), _mm256_mul_ps(cov[a][2].h, x2)), _mm256_mul_ps(cov[a][3].h, x3)); \
            l = _mm256_sqrt_ps(_mm256_add_ps(_mm256_add_ps(_mm256_add_ps(_mm256_mul_ps(n[0], n[0]), _mm256_mul_ps(n[1], n[1])), _mm256_mul_ps(n[2], n[2])), _mm256_mul_ps(n[3], n[3]))); \
            live = _mm256_andnot_ps(_mm256_cmp_ps(l, tiny, _CMP_LT_OQ), live); \
            x0 = _mm256_blendv_ps(x0, _mm256_div_ps(n[0], l), live); x1 = _mm256_blendv_ps(x1, _mm256_div_ps(n[1], l), live); x2 = _mm256_blendv_ps(x2, _mm256_div_ps(n[2], l), live); x3 = _mm256_blendv_ps(x3, _mm256_div_ps(n[3], l), live); } \
        l = _mm256_sqrt_ps(_mm256_add_ps(_mm256_add_ps(_mm256_add_ps(_mm256_mul_ps(x0, x0), _mm256_mul_ps(x1, x1)), _mm256_mul_ps(x2, x2)), _mm256_mul_ps(x3, x3))); dead = _mm256_cmp_ps(l, tiny, _CMP_LT_OQ); \
        x0 = _mm256_blendv_ps(_mm256_div_ps(x0, l), _mm256_set1_ps(0.5f), dead); x1 = _mm256_blendv_ps(_mm256_div_ps(x1, l), _mm256_set1_ps(0.5f), dead); x2 = _mm256_blendv_ps(_mm256_div_ps(x2, l), _mm256_set1_ps(0.5f), dead); x3 = _mm256_blendv_ps(_mm256_div_ps(x3, l), _mm256_set1_ps(0.5f), dead); \
        lo = _mm256_set1_ps(1e30f); hi = _mm256_set1_ps(-1e30f); \
        for (int i = 0; i < 16; i++) { __m256 t = _mm256_add_ps(_mm256_add_ps(_mm256_add_ps(_mm256_mul_ps(d[i][0].h, x0), _mm256_mul_ps(d[i][1].h, x1)), _mm256_mul_ps(d[i][2].h, x2)), _mm256_mul_ps(d[i][3].h, x3)); lo = _mm256_min_ps(t, lo); hi = _mm256_max_ps(t, hi); } \
        ax[0].h = x0; ax[1].h = x1; ax[2].h = x2; ax[3].h = x3; \
        for (int c = 0; c < 4; c++) { fe0[c].h = _mm256_min_ps(_mm256_max_ps(_mm256_add_ps(mean[c].h, _mm256_mul_ps(lo, ax[c].h)), fz), f255); fe1[c].h = _mm256_min_ps(_mm256_max_ps(_mm256_add_ps(mean[c].h, _mm256_mul_ps(hi, ax[c].h)), fz), f255); } }
    AXIS(a) AXIS(b)
#undef AXIS
    __m256i q0[4], q1[4], v0[4], v1[4], p0, p1, idx[16], w; I2 err; unsigned m;
    quant_end(fe0, q0, v0, &p0); quant_end(fe1, q1, v1, &p1); w = assign16(px, v0, v1, idx, &err);
    if ((m = (unsigned)_mm256_movemask_epi8(w)) != 0) assign_wide16(px, v0, v1, m, idx, &err);
    __m256i live = _mm256_xor_si256(_mm256_packs_epi32(_mm256_cmpeq_epi32(err.a, zero), _mm256_cmpeq_epi32(err.b, zero)), _mm256_set1_epi16(-1));
    for (int it = 0; it < 2 && !_mm256_testz_si256(live, live); it++)
    {
        const __m256 r12 = _mm256_set1_ps(1.0f / 4096.0f), r6 = _mm256_set1_ps(1.0f / 64.0f); __m256i sw = zero, wl[8], wh[8], ba = zero, bb_ = zero; F2 fa, fb, fc, det, ok, n0[4], n1[4];
        for (int j = 0; j < 8; j++) { __m256i x = weight(idx[2 * j]), y = weight(idx[2 * j + 1]); sw = _mm256_add_epi16(sw, _mm256_add_epi16(x, y)); wl[j] = _mm256_unpacklo_epi16(x, y); wh[j] = _mm256_unpackhi_epi16(x, y); ba = _mm256_add_epi32(ba, _mm256_madd_epi16(wl[j], wl[j])); bb_ = _mm256_add_epi32(bb_, _mm256_madd_epi16(wh[j], wh[j])); }
        __m256i sl = _mm256_unpacklo_epi16(sw, zero), sh = _mm256_unpackhi_epi16(sw, zero);
#define SUMS(h, B, S) { __m256i s64 = _mm256_slli_epi32(S, 6); fb.h = _mm256_mul_ps(_mm256_cvtepi32_ps(B), r12); fc.h = _mm256_mul_ps(_mm256_cvtepi32_ps(_mm256_sub_epi32(s64, B)), r12); \
            fa.h = _mm256_mul_ps(_mm256_cvtepi32_ps(_mm256_add_epi32(_mm256_sub_epi32(_mm256_set1_epi32(65536), _mm256_add_epi32(s64, s64)), B)), r12); \
            det.h = _mm256_sub_ps(_mm256_mul_ps(fa.h, fb.h), _mm256_mul_ps(fc.h, fc.h)); ok.h = _mm256_cmp_ps(_mm256_andnot_ps(_mm256_set1_ps(-0.0f), det.h), _mm256_set1_ps(1e-6f), _CMP_NLT_UQ); }
        SUMS(a, ba, sl) SUMS(b, bb_, sh)
#undef SUMS
        live = _mm256_and_si256(live, m16(ok));
        EACH(c)
        {
            __m256i u = zero, v = zero; for (int j = 0; j < 8; j++) { u = _mm256_add_epi32(u, _mm256_madd_epi16(wl[j], pl[j][c])); v = _mm256_add_epi32(v, _mm256_madd_epi16(wh[j], ph[j][c])); }
#define ENDS(h, B, S) { __m256 sb = _mm256_mul_ps(_mm256_cvtepi32_ps(B), r6), sa = _mm256_mul_ps(_mm256_cvtepi32_ps(_mm256_sub_epi32(_mm256_slli_epi32(S, 6), B)), r6); \
            n0[c].h = _mm256_min_ps(_mm256_max_ps(_mm256_div_ps(_mm256_sub_ps(_mm256_mul_ps(sa, fb.h), _mm256_mul_ps(sb, fc.h)), det.h), fz), f255); \
            n1[c].h = _mm256_min_ps(_mm256_max_ps(_mm256_div_ps(_mm256_sub_ps(_mm256_mul_ps(sb, fa.h), _mm256_mul_ps(sa, fc.h)), det.h), fz), f255); }
            ENDS(a, u, _mm256_unpacklo_epi16(sum[c], zero)) ENDS(b, v, _mm256_unpackhi_epi16(sum[c], zero))
#undef ENDS
        }
        __m256i tq0[4], tq1[4], tv0[4], tv1[4], tp0, tp1, ti[16], take, moved = zero; I2 e2;
        quant_end(n0, tq0, tv0, &tp0); quant_end(n1, tq1, tv1, &tp1); w = _mm256_and_si256(assign16(px, tv0, tv1, ti, &e2), live);
        if ((m = (unsigned)_mm256_movemask_epi8(w)) != 0) assign_wide16(px, tv0, tv1, m, ti, &e2);
        take = _mm256_and_si256(live, _mm256_packs_epi32(_mm256_cmpgt_epi32(err.a, e2.a), _mm256_cmpgt_epi32(err.b, e2.b)));
        for (int i = 0; i < 16; i++) { moved = _mm256_or_si256(moved, _mm256_xor_si256(ti[i], idx[i])); idx[i] = sel(take, ti[i], idx[i]); }
        EACH(c) { q0[c] = sel(take, tq0[c], q0[c]); q1[c] = sel(take, tq1[c], q1[c]); v0[c] = sel(take, tv0[c], v0[c]); v1[c] = sel(take, tv1[c], v1[c]); }
        p0 = sel(take, tp0, p0); p1 = sel(take, tp1, p1);
        err.a = sel(_mm256_unpacklo_epi16(take, take), e2.a, err.a); err.b = sel(_mm256_unpackhi_epi16(take, take), e2.b, err.b);
        live = _mm256_andnot_si256(_mm256_cmpeq_epi16(moved, zero), _mm256_andnot_si256(_mm256_packs_epi32(_mm256_cmpeq_epi32(err.a, zero), _mm256_cmpeq_epi32(err.b, zero)), take));
    }
    {
        /* 보이는 오차: x = px*pa - d*da (|x| <= 65025), x^2 을 64비트로 더한다. 알파는 x = (pa - da)*255. 끝점을 바꾸기 전후의 값은 같다 */
        __m256i a8[4], s[4] = { zero, zero, zero, zero }; const __m256i k255 = _mm256_set1_epi32(255); EACH(c) a8[c] = _mm256_slli_epi16(_mm256_sub_epi16(v1[c], v0[c]), 3);
#define SQ(x, k) { __m256i y = x, z = _mm256_srli_epi64(y, 32); s[k] = _mm256_add_epi64(s[k], _mm256_mul_epi32(y, y)); s[k + 1] = _mm256_add_epi64(s[k + 1], _mm256_mul_epi32(z, z)); }
        for (int i = 0; i < 16; i++)
        {
            __m256i w6 = _mm256_slli_epi16(weight(idx[i]), 6), pa = px[i][3], da = _mm256_add_epi16(v0[3], _mm256_mulhrs_epi16(a8[3], w6)), na = _mm256_sub_epi16(zero, da), ml = _mm256_unpacklo_epi16(pa, na), mh = _mm256_unpackhi_epi16(pa, na), df = _mm256_sub_epi16(pa, da);
            for (int c = 0; c < 3; c++) { __m256i v = _mm256_add_epi16(v0[c], _mm256_mulhrs_epi16(a8[c], w6)); SQ(_mm256_madd_epi16(_mm256_unpacklo_epi16(px[i][c], v), ml), 0) SQ(_mm256_madd_epi16(_mm256_unpackhi_epi16(px[i][c], v), mh), 2) }
            SQ(_mm256_madd_epi16(_mm256_unpacklo_epi16(df, zero), k255), 0) SQ(_mm256_madd_epi16(_mm256_unpackhi_epi16(df, zero), k255), 2)
        }
#undef SQ
        { __declspec(align(32)) int64_t t[4][4]; for (int k = 0; k < 4; k++) _mm256_store_si256((__m256i*)t[k], s[k]);
          for (int g = 0; g < 2; g++) for (int k = 0; k < 2; k++) { se[8 * k + 4 * g] = t[2 * g][2 * k]; se[8 * k + 4 * g + 1] = t[2 * g + 1][2 * k]; se[8 * k + 4 * g + 2] = t[2 * g][2 * k + 1]; se[8 * k + 4 * g + 3] = t[2 * g + 1][2 * k + 1]; } }
    }
    {
        __m256i flat = _mm256_cmpeq_epi16(av, zero), x = _mm256_andnot_si256(_mm256_unpacklo_epi16(flat, flat), err.a), y = _mm256_andnot_si256(_mm256_unpackhi_epi16(flat, flat), err.b);
        _mm256_storeu_si256((__m256i*)errv, _mm256_permute2x128_si256(x, y, 0x20)); _mm256_storeu_si256((__m256i*)(errv + 8), _mm256_permute2x128_si256(x, y, 0x31));
    }
    {
        __m256i sw = _mm256_cmpgt_epi16(idx[0], _mm256_set1_epi16(7)), flipk = _mm256_and_si256(sw, _mm256_set1_epi16(15)), t, W[8];
        EACH(c) { t = q0[c]; q0[c] = sel(sw, q1[c], t); q1[c] = sel(sw, t, q1[c]); }
        t = p0; p0 = sel(sw, p1, t); p1 = sel(sw, t, p1); for (int i = 0; i < 16; i++) idx[i] = _mm256_xor_si256(idx[i], flipk);   /* 15 - k = k ^ 15 */
#define L(x, n) _mm256_slli_epi16(x, n)
#define R(x, n) _mm256_srli_epi16(x, n)
#define OR3(x, y, z) _mm256_or_si256(_mm256_or_si256(x, y), z)
        W[0] = OR3(_mm256_set1_epi16(64), L(q0[0], 7), L(q1[0], 14)); W[1] = OR3(R(q1[0], 2), L(q0[1], 5), L(q1[1], 12)); W[2] = OR3(R(q1[1], 4), L(q0[2], 3), L(q1[2], 10));
        W[3] = _mm256_or_si256(OR3(R(q1[2], 6), L(q0[3], 1), L(q1[3], 8)), L(p0, 15)); W[4] = _mm256_or_si256(OR3(p1, L(idx[0], 1), L(idx[1], 4)), _mm256_or_si256(L(idx[2], 8), L(idx[3], 12)));
        for (int j = 1; j < 4; j++) W[4 + j] = _mm256_or_si256(OR3(idx[4 * j], L(idx[4 * j + 1], 4), L(idx[4 * j + 2], 8)), L(idx[4 * j + 3], 12));
#undef L
#undef R
#undef OR3
        /* 8줄 x 16칸 -> 블록마다 8칸 */
        __m256i a[8], b[8]; for (int i = 0; i < 8; i += 2) { a[i] = _mm256_unpacklo_epi16(W[i], W[i + 1]); a[i + 1] = _mm256_unpackhi_epi16(W[i], W[i + 1]); }
        for (int i = 0; i < 8; i += 4) for (int k = 0; k < 2; k++) { b[i + 2 * k] = _mm256_unpacklo_epi32(a[i + k], a[i + 2 + k]); b[i + 2 * k + 1] = _mm256_unpackhi_epi32(a[i + k], a[i + 2 + k]); }
        for (int k = 0; k < 4; k++) { __m256i u = _mm256_unpacklo_epi64(b[k], b[k + 4]), v = _mm256_unpackhi_epi64(b[k], b[k + 4]);
            _mm_storeu_si128((__m128i*)out[2 * k], _mm256_castsi256_si128(u)); _mm_storeu_si128((__m128i*)out[2 * k + 1], _mm256_castsi256_si128(v)); _mm_storeu_si128((__m128i*)out[2 * k + 8], _mm256_extracti128_si256(u, 1)); _mm_storeu_si128((__m128i*)out[2 * k + 9], _mm256_extracti128_si256(v, 1)); }
    }
}
