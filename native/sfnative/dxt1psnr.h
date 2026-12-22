/* dxt1psnr.h - StutterFix 자체 구현. BC1 결과의 화질을 32픽셀(블록 8개)씩 AVX2 로 잰다.
 * 원본이 모두 불투명(알파 255)이면 원래 식의 항 o*255/255 - d*(255 또는 0)/255 가 정수라 실수 합과 정수 합이 같다(합 < 2^53).
 * 알파가 255 가 아닌 픽셀이 하나라도 있거나 크기가 4의 배수가 아니면 -1 을 돌려주고 부르는 쪽이 원래 식으로 다시 잰다. */
#include <immintrin.h>

static __forceinline __m256i d1_color(__m256i c)   /* 565 -> RGBA, 32비트 칸마다 하나 */
{
    __m256i r = _mm256_or_si256(_mm256_and_si256(_mm256_srli_epi32(c, 8), _mm256_set1_epi32(0xF8)), _mm256_and_si256(_mm256_srli_epi32(c, 13), _mm256_set1_epi32(7)));
    __m256i g = _mm256_or_si256(_mm256_and_si256(_mm256_srli_epi32(c, 3), _mm256_set1_epi32(0xFC)), _mm256_and_si256(_mm256_srli_epi32(c, 9), _mm256_set1_epi32(3)));
    __m256i b = _mm256_or_si256(_mm256_and_si256(_mm256_slli_epi32(c, 3), _mm256_set1_epi32(0xF8)), _mm256_and_si256(_mm256_srli_epi32(c, 2), _mm256_set1_epi32(7)));
    return _mm256_or_si256(_mm256_or_si256(r, _mm256_slli_epi32(g, 8)), _mm256_or_si256(_mm256_slli_epi32(b, 16), _mm256_set1_epi32((int)0xFF000000)));
}
/* 블록 8개(64바이트)와 픽셀 네 줄(줄 간격 step). 줄마다 32픽셀. acc: 32비트 합 8개, all: 원본 픽셀을 모두 AND */
static __forceinline void d1_group(const uint8_t* blk, const uint8_t* px, size_t step, int layout, __m256i* acc, __m256i* all)
{
    const __m256i zero = _mm256_setzero_si256(), low = _mm256_set1_epi32(0xFFFF), third = _mm256_set1_epi16((short)0xAAAB);
    __m256i a = _mm256_loadu_si256((const __m256i*)blk), b = _mm256_loadu_si256((const __m256i*)(blk + 32));
    __m256i C = _mm256_permute4x64_epi64(_mm256_castps_si256(_mm256_shuffle_ps(_mm256_castsi256_ps(a), _mm256_castsi256_ps(b), 0x88)), 0xD8);
    __m256i B = _mm256_permute4x64_epi64(_mm256_castps_si256(_mm256_shuffle_ps(_mm256_castsi256_ps(a), _mm256_castsi256_ps(b), 0xDD)), 0xD8);
    __m256i c0 = _mm256_and_si256(C, low), c1 = _mm256_srli_epi32(C, 16), four = _mm256_cmpgt_epi32(c0, c1), p0 = d1_color(c0), p1 = d1_color(c1), p2, p3, P[4], IB[4];
    {
        __m256i x0 = _mm256_unpacklo_epi8(p0, zero), x1 = _mm256_unpackhi_epi8(p0, zero), y0 = _mm256_unpacklo_epi8(p1, zero), y1 = _mm256_unpackhi_epi8(p1, zero), s0 = _mm256_add_epi16(x0, y0), s1 = _mm256_add_epi16(x1, y1);
#define D1_THIRD(v) _mm256_srli_epi16(_mm256_mulhi_epu16(v, third), 1)
        __m256i two = _mm256_packus_epi16(D1_THIRD(_mm256_add_epi16(s0, x0)), D1_THIRD(_mm256_add_epi16(s1, x1))), one = _mm256_packus_epi16(D1_THIRD(_mm256_add_epi16(s0, y0)), D1_THIRD(_mm256_add_epi16(s1, y1)));
#undef D1_THIRD
        __m256i half = _mm256_packus_epi16(_mm256_srli_epi16(s0, 1), _mm256_srli_epi16(s1, 1));
        p2 = _mm256_blendv_epi8(half, two, four); p3 = _mm256_and_si256(one, four);
    }
    {
        __m256i t0 = _mm256_unpacklo_epi32(p0, p1), t1 = _mm256_unpacklo_epi32(p2, p3), t2 = _mm256_unpackhi_epi32(p0, p1), t3 = _mm256_unpackhi_epi32(p2, p3);
        __m256i u0 = _mm256_unpacklo_epi64(t0, t1), u1 = _mm256_unpackhi_epi64(t0, t1), u2 = _mm256_unpacklo_epi64(t2, t3), u3 = _mm256_unpackhi_epi64(t2, t3);
        P[0] = _mm256_permute2x128_si256(u0, u1, 0x20); P[1] = _mm256_permute2x128_si256(u2, u3, 0x20); P[2] = _mm256_permute2x128_si256(u0, u1, 0x31); P[3] = _mm256_permute2x128_si256(u2, u3, 0x31);
        for (int k = 0; k < 4; k++) IB[k] = _mm256_permutevar8x32_epi32(B, _mm256_setr_epi32(2 * k, 2 * k, 2 * k, 2 * k, 2 * k + 1, 2 * k + 1, 2 * k + 1, 2 * k + 1));
    }
    const __m256i s2 = _mm256_setr_epi32(0, 2, 4, 6, 0, 2, 4, 6);
    for (int y = 0; y < 4; y++, px += step)
        for (int k = 0; k < 4; k++)
        {
            __m256i d = _mm256_castps_si256(_mm256_permutevar_ps(_mm256_castsi256_ps(P[k]), _mm256_srlv_epi32(IB[k], _mm256_add_epi32(s2, _mm256_set1_epi32(8 * y))))), o, e, l, h;
            if (layout == 2)
            {
                const __m128i sh = _mm_setr_epi8(0, 1, 2, -1, 3, 4, 5, -1, 6, 7, 8, -1, 9, 10, 11, -1); const uint8_t* q = px + 24 * k;
                o = _mm256_or_si256(_mm256_set_m128i(_mm_shuffle_epi8(_mm_loadu_si128((const __m128i*)(q + 12)), sh), _mm_shuffle_epi8(_mm_loadu_si128((const __m128i*)q), sh)), _mm256_set1_epi32((int)0xFF000000));
            }
            else
            {
                o = _mm256_loadu_si256((const __m256i*)(px + 32 * k));
                if (layout == 1) o = _mm256_or_si256(_mm256_srli_epi32(o, 8), _mm256_slli_epi32(o, 24));
            }
            *all = _mm256_and_si256(*all, o); e = _mm256_or_si256(_mm256_subs_epu8(o, d), _mm256_subs_epu8(d, o));
            l = _mm256_unpacklo_epi8(e, zero); h = _mm256_unpackhi_epi8(e, zero); *acc = _mm256_add_epi32(*acc, _mm256_add_epi32(_mm256_madd_epi16(l, l), _mm256_madd_epi16(h, h)));
        }
}
/* 오차 제곱합. 이 길을 쓸 수 없으면 -1 */
static long long d1_sum(const uint8_t* src, int w, int h, int layout, const uint8_t* blocks)
{
    if (w % 4 || h % 4 || w > 65536) return -1;
    const int bpp = layout == 2 ? 3 : 4, bw = w / 4, bh = h / 4; const size_t step = (size_t)w * bpp; long long total = 0; __m256i all = _mm256_set1_epi32(-1);
    for (int by = 0; by < bh; by++)
    {
        const uint8_t* row = src + (size_t)by * 4 * step, * blk = blocks + (size_t)by * bw * 8; __m256i acc = _mm256_setzero_si256(); int bx = 0, groups = 0;
#define D1_FLUSH() { __declspec(align(32)) uint32_t t[8]; _mm256_store_si256((__m256i*)t, acc); for (int k = 0; k < 8; k++) total += t[k]; acc = _mm256_setzero_si256(); groups = 0; }
        for (; bx + 8 <= bw; bx += 8)
        {
            if (layout == 2 && by == bh - 1 && bx + 8 == bw) break;   /* RGB24 는 16바이트씩 읽어 그림 끝을 4바이트 넘는다 */
            d1_group(blk + 8 * bx, row + (size_t)bx * 4 * bpp, step, layout, &acc, &all); if (++groups == 512) D1_FLUSH()
        }
        if (bx < bw)
        {
            /* 남은 블록: 모자란 칸은 검정 블록(0)과 불투명 검정 픽셀이라 오차 0 */
            uint8_t tb[64] = { 0 }, tp[4 * 128 + 16]; int m = bw - bx; memcpy(tb, blk + 8 * bx, 8 * m);
            for (int y = 0; y < 4; y++) { uint8_t* q = tp + y * 32 * bpp; memset(q, 0, 32 * bpp); if (layout != 2) for (int x = 4 * m; x < 32; x++) q[4 * x + (layout == 1 ? 0 : 3)] = 255; memcpy(q, row + y * step + (size_t)bx * 4 * bpp, (size_t)m * 4 * bpp); }
            d1_group(tb, tp, 32 * bpp, layout, &acc, &all);
        }
        D1_FLUSH()
#undef D1_FLUSH
    }
    return ((unsigned)_mm256_movemask_epi8(_mm256_cmpeq_epi8(all, _mm256_set1_epi32(-1))) & 0x88888888u) == 0x88888888u ? total : -1;
}
