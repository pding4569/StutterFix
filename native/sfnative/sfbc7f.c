/* sfbc7f.c - StutterFix 자체 구현. BC7 압축의 바깥 반복(sfbc7f.ispc 의 짝): 단색 블록을 AVX2 로 골라내 바로 답을 쓰고,
 * 나머지만 줄을 넘어 모아 SIMD 레인을 꽉 채워 압축한다. 결과와 돌려주는 값은 sf_bc7_encode_rows_ispc 와 같다. */
#include <stdint.h>
#include <string.h>
#include <immintrin.h>
#include <intrin.h>

#define BATCH 256
#include "sfbc7m6.h"
void sf_bc7_sep(const uint32_t* soa, const int* err, uint32_t* out, int* pick, int64_t* se);

/* 8블록 x 8픽셀을 뒤집는다: r[k] = 블록 k 의 픽셀 8개 -> o[i] = 픽셀 i 의 블록 8개 */
static __forceinline void flip8(const uint32_t* const* b, int at, uint32_t* o)
{
    __m256i r[8], t[8], u[8];
    for (int i = 0; i < 8; i++) r[i] = _mm256_loadu_si256((const __m256i*)(b[i] + at));
    for (int i = 0; i < 8; i += 2) { t[i] = _mm256_unpacklo_epi32(r[i], r[i + 1]); t[i + 1] = _mm256_unpackhi_epi32(r[i], r[i + 1]); }
    for (int i = 0; i < 8; i += 4) { u[i] = _mm256_unpacklo_epi64(t[i], t[i + 2]); u[i + 1] = _mm256_unpackhi_epi64(t[i], t[i + 2]); u[i + 2] = _mm256_unpacklo_epi64(t[i + 1], t[i + 3]); u[i + 3] = _mm256_unpackhi_epi64(t[i + 1], t[i + 3]); }
    for (int i = 0; i < 4; i++) { _mm256_store_si256((__m256i*)(o + 16 * i), _mm256_permute2x128_si256(u[i], u[i + 4], 0x20)); _mm256_store_si256((__m256i*)(o + 16 * (i + 4)), _mm256_permute2x128_si256(u[i], u[i + 4], 0x31)); }
}
static __forceinline void flip(const uint32_t* const* b, uint32_t* soa)   /* 16블록 */
{
    flip8(b, 0, soa); flip8(b + 8, 0, soa + 8); flip8(b, 8, soa + 128); flip8(b + 8, 8, soa + 136);
}
/* n(<= BATCH) 블록을 16개씩. 모자란 레인은 마지막 블록을 되풀이하고 결과는 버린다 */
static int64_t core(const uint32_t blk[][16], int n, uint32_t out[][4])
{
    __declspec(align(32)) uint32_t soa[256], o[64]; __declspec(align(32)) int err[16], pick[16]; __declspec(align(32)) int64_t se[16]; __declspec(align(32)) uint8_t o6[16][16];
    static const uint8_t order[16] = { 0, 1, 2, 3, 8, 9, 10, 11, 4, 5, 6, 7, 12, 13, 14, 15 };
    int64_t total = 0; int av[256], ae[256], na = 0; int64_t m6se[256];
    for (int i = 0; i < n; i += 16)
    {
        const uint32_t* b[16]; int m = n - i < 16 ? n - i : 16;
        for (int k = 0; k < 16; k++) { int j = order[k]; b[k] = blk[i + (j < m ? j : m - 1)]; }
        flip(b, soa); m6_16(soa, o6, err, se);
        for (int k = 0; k < m; k++) { memcpy(out[i + k], o6[k], 16); total += se[k]; if (err[k] > 0) { av[na] = i + k; m6se[na] = se[k]; ae[na++] = err[k]; } }
    }
    for (int i = 0; i < na; i += 16)
    {
        const uint32_t* b[16]; int m = na - i < 16 ? na - i : 16;
        for (int k = 0; k < 16; k++) { int j = i + (k < m ? k : m - 1); b[k] = blk[av[j]]; err[k] = ae[j]; }
        flip(b, soa); sf_bc7_sep(soa, err, o, pick, se);
        for (int k = 0; k < m; k++) if (pick[k]) { uint32_t* q = out[av[i + k]]; q[0] = o[k]; q[1] = o[16 + k]; q[2] = o[32 + k]; q[3] = o[48 + k]; total += se[k] - m6se[i + k]; }
    }
    return total;
}

typedef struct { uint32_t blk[BATCH][16], out[BATCH][4]; uint8_t* to[BATCH]; int n; int64_t se; } Pend;

static void flush(Pend* p)
{
    if (!p->n) return;
    p->se += core(p->blk, p->n, p->out);
    for (int i = 0; i < p->n; i++) memcpy(p->to[i], p->out[i], 16);
    p->n = 0;
}
/* 단색 블록의 모드 6 답: 두 끝점이 같고 인덱스는 모두 0. p 비트는 채널 오차(알파는 8배)가 작은 쪽, 같으면 0 */
static int64_t solid(uint32_t c, uint8_t* o)
{
    int v[4], q[4], d[4], w0 = 0, w1 = 0, p; uint64_t lo = 1u << 6, hi = 0; int bit = 7; int64_t se = 0;
    for (int i = 0; i < 4; i++) { v[i] = (c >> (8 * i)) & 255; if (v[i] & 1) w0 += i == 3 ? 8 : 1; else w1 += i == 3 ? 8 : 1; }
    p = w1 < w0;
    for (int i = 0; i < 4; i++) { q[i] = p ? v[i] >> 1 : (v[i] + 1) >> 1; if (q[i] > 127) q[i] = 127; d[i] = (q[i] << 1) | p; }
    for (int i = 0; i < 4; i++) for (int e = 0; e < 2; e++, bit += 7) { if (bit < 64) { lo |= (uint64_t)q[i] << bit; if (bit > 57) hi |= (uint64_t)q[i] >> (64 - bit); } else hi |= (uint64_t)q[i] << (bit - 64); }
    lo |= (uint64_t)p << 63; hi |= (uint64_t)p;   /* 끝점 8 x 7비트 뒤: 비트 63, 64 */
    memcpy(o, &lo, 8); memcpy(o + 8, &hi, 8);
    for (int i = 0; i < 3; i++) { int64_t x = v[i] * v[3] - d[i] * d[3]; se += x * x; }
    { int64_t a = v[3] - d[3]; se += a * a * 65025; }
    return se * 16;
}
static uint32_t px_at(const uint8_t* src, int w, int layout, int x, int y)
{
    const uint8_t* p = src + ((size_t)y * w + x) * (layout == 2 ? 3 : 4); uint32_t v;
    if (layout == 2) return p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | 0xFF000000u;
    memcpy(&v, p, 4); return layout == 1 ? (v >> 8) | (v << 24) : v;
}
static __forceinline __m128i row4(const uint8_t* p, int layout)
{
    if (layout == 0) return _mm_loadu_si128((const __m128i*)p);
    if (layout == 1) return _mm_shuffle_epi8(_mm_loadu_si128((const __m128i*)p), _mm_setr_epi8(1, 2, 3, 0, 5, 6, 7, 4, 9, 10, 11, 8, 13, 14, 15, 12));
    { int t; memcpy(&t, p + 8, 4); __m128i v = _mm_insert_epi32(_mm_loadl_epi64((const __m128i*)p), t, 2);   /* 12바이트만 읽는다 */
      return _mm_or_si128(_mm_shuffle_epi8(v, _mm_setr_epi8(0, 1, 2, -1, 3, 4, 5, -1, 6, 7, 8, -1, 9, 10, 11, -1)), _mm_set1_epi32((int)0xFF000000u)); }
}
/* 이 판을 쓸 수 있는 CPU 인가(AVX2 와 운영체제의 YMM 저장) */
int sf_bc7_fast_ready(void)
{
    static int have = -1; int r[4];
    if (have < 0) { int ok = 0; __cpuid(r, 0); if (r[0] >= 7) { __cpuid(r, 1); ok = (r[2] & (1 << 27)) && (r[2] & (1 << 28)) && (_xgetbv(0) & 6) == 6; __cpuidex(r, 7, 0); ok = ok && ((r[1] >> 5) & 1); } have = ok; }
    return have;
}
int64_t sf_bc7_encode_rows_fast(const uint8_t* src, int w, int h, int layout, uint8_t* dst, int by0, int by1)
{
    Pend p; int bw = (w + 3) / 4, bpp = layout == 2 ? 3 : 4; int64_t se = 0; size_t st = (size_t)w * bpp;
    uint32_t last = 0; int have = 0; int64_t lastSe = 0; __m128i lastOut = _mm_setzero_si128();
    p.n = 0; p.se = 0;
    for (int by = by0; by < by1; by++)
    {
        uint8_t* o = dst + (size_t)by * bw * 16; int full = by * 4 + 4 <= h ? w / 4 : 0; const uint8_t* r = src + (size_t)by * 4 * st;
        for (int bx = 0; bx < bw; bx++, o += 16)
        {
            __m128i a, b, c, d, k, x; uint32_t v;
            if (bx < full)
            {
                if (bpp == 4 && have)   /* 8블록(32픽셀 x 4줄)이 모두 지난 단색과 같은 색: 투명 바탕의 긴 구간 */
                {
                    __m256i q = _mm256_set1_epi32((int)(layout == 1 ? (last << 8) | (last >> 24) : last)), y = _mm256_broadcastsi128_si256(lastOut);
                    while (bx + 8 <= full)
                    {
                        const uint8_t* s = r + (size_t)bx * 16; __m256i z = _mm256_setzero_si256();
                        for (int i = 0; i < 4; i++) { const __m256i* m = (const __m256i*)(s + i * st); z = _mm256_or_si256(z, _mm256_or_si256(_mm256_or_si256(_mm256_xor_si256(_mm256_loadu_si256(m), q), _mm256_xor_si256(_mm256_loadu_si256(m + 1), q)), _mm256_or_si256(_mm256_xor_si256(_mm256_loadu_si256(m + 2), q), _mm256_xor_si256(_mm256_loadu_si256(m + 3), q)))); if (i == 0 && !_mm256_testz_si256(z, z)) break; }
                        if (!_mm256_testz_si256(z, z)) break;
                        for (int i = 0; i < 4; i++) _mm256_storeu_si256((__m256i*)(o + 32 * i), y);
                        se += lastSe * 8; bx += 8; o += 128;
                    }
                    if (bx >= full) { bx--; o -= 16; continue; }
                }
                { const uint8_t* s = r + (size_t)bx * 4 * bpp; a = row4(s, layout); b = row4(s + st, layout); c = row4(s + 2 * st, layout); d = row4(s + 3 * st, layout); }
            }
            else
            {
                uint32_t e[16];
                for (int y = 0; y < 4; y++) for (int i = 0; i < 4; i++) { int sx = bx * 4 + i, sy = by * 4 + y; if (sx >= w) sx = w - 1; if (sy >= h) sy = h - 1; e[y * 4 + i] = px_at(src, w, layout, sx, sy); }
                a = _mm_loadu_si128((__m128i*)e); b = _mm_loadu_si128((__m128i*)(e + 4)); c = _mm_loadu_si128((__m128i*)(e + 8)); d = _mm_loadu_si128((__m128i*)(e + 12));
            }
            k = _mm_shuffle_epi32(a, 0); x = _mm_or_si128(_mm_or_si128(_mm_xor_si128(a, k), _mm_xor_si128(b, k)), _mm_or_si128(_mm_xor_si128(c, k), _mm_xor_si128(d, k)));
            if (_mm_testz_si128(x, x))
            {
                v = (uint32_t)_mm_cvtsi128_si32(a);
                if (!have || v != last) { uint8_t t[16]; lastSe = solid(v, t); lastOut = _mm_loadu_si128((__m128i*)t); last = v; have = 1; }
                _mm_storeu_si128((__m128i*)o, lastOut); se += lastSe; continue;
            }
            { uint32_t* q = p.blk[p.n]; _mm_storeu_si128((__m128i*)q, a); _mm_storeu_si128((__m128i*)(q + 4), b); _mm_storeu_si128((__m128i*)(q + 8), c); _mm_storeu_si128((__m128i*)(q + 12), d); }
            p.to[p.n++] = o; if (p.n == BATCH) flush(&p);
        }
    }
    flush(&p); _mm256_zeroupper();
    return se + p.se;
}
