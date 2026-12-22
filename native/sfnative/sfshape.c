// 형태 칸(ShapeCellsCpu.Compute)의 픽셀 훑기를 네이티브로. 결과는 C# 판과 같다(같은 칸 계산, 건너뛰기는 결과를 바꾸지 않는 최적화).
// 투명(알파 0) 구간은 16픽셀씩(SSE2 비트 마스크로 첫 알파>0 픽셀까지) 한 번에 건너뛴다. StutterFix 자체 구현.
#include <stdint.h>
#include <string.h>
#include <stdlib.h>
#include <emmintrin.h>
#include <intrin.h>

// 줄 단위로 나눠 부를 수 있는 판(2026-12-21): 그림을 푸는 작업 스레드가 필터를 되돌린 직후(줄이 아직 캐시에 있을 때) 몇 줄씩 넘긴다.
// 결과는 한 번에 훑는 것과 같다(칸 표시는 OR 이라 줄 순서와 무관). 한 줄이 표시할 촘촘한 줄(r0..r1)에서 이미 모두 표시된 칸은 훑지 않는다
// (OR 해도 바뀌지 않으므로 결과가 같다). 불투명한 큰 그림은 줄 대부분을 통째로 건너뛴다.
typedef struct
{
    int w, h, ao, FG, margin; size_t fgw;
    uint8_t* rowCells; uint8_t* acc; uint8_t* done; int* cellOf; int* startOf; int* xs; int* xe;
} sf_shape_ctx;

void* sf_shape_begin(int w, int h, int ao, int FG, int margin)
{
    if (w <= 0 || h <= 0 || w > 65536 || h > 65536 || FG <= 0 || FG > 4096 || margin < 0 || (ao != 0 && ao != 3)) return 0;
    sf_shape_ctx* c = (sf_shape_ctx*)calloc(1, sizeof(sf_shape_ctx)); if (!c) return 0;
    c->w = w; c->h = h; c->ao = ao; c->FG = FG; c->margin = margin; c->fgw = ((size_t)FG + 7) / 8;
    c->rowCells = (uint8_t*)calloc(c->fgw, 8); c->acc = (uint8_t*)calloc((size_t)FG * c->fgw, 8); c->done = (uint8_t*)calloc(c->fgw, 8);
    c->cellOf = (int*)malloc(sizeof(int) * (size_t)w); c->startOf = (int*)malloc(sizeof(int) * ((size_t)FG + 2));
    c->xs = (int*)malloc(sizeof(int) * (size_t)FG); c->xe = (int*)malloc(sizeof(int) * (size_t)FG);
    if (!c->rowCells || !c->acc || !c->done || !c->cellOf || !c->startOf || !c->xs || !c->xe)
    { free(c->rowCells); free(c->acc); free(c->done); free(c->cellOf); free(c->startOf); free(c->xs); free(c->xe); free(c); return 0; }
    for (int x = 0; x < w; x++) c->cellOf[x] = (int)((long long)x * FG / w);
    for (int k = 0; k <= FG + 1; k++) c->startOf[k] = (int)((long long)k * w / FG);
    // 칸 k 를 표시하는 픽셀 x 의 범위: floor(max(0,x-m)*FG/w) <= k <= floor(min(w-1,x+m)*FG/w)
    //  <=> S(k)-m <= x <= L(k)+m (그리고 S(k) <= w-1), S(k) = ceil(k*w/FG), L(k) = ceil((k+1)*w/FG) - 1
    for (int k = 0; k < FG; k++)
    {
        long long S = ((long long)k * w + FG - 1) / FG, L = ((long long)(k + 1) * w + FG - 1) / FG - 1;
        long long a = S - margin, b = L + margin; if (a < 0) a = 0; if (b > w - 1) b = w - 1;
        if (S > w - 1) { a = w; b = -1; }   // 픽셀이 하나도 표시할 수 없는 칸(끝쪽에만 생긴다)
        c->xs[k] = (int)a; c->xe[k] = (int)b;
    }
    return c;
}

// [x0, x1] 픽셀을 훑으며 알파>0 픽셀이 표시하는 칸을 rowCells 에 표시(예전 한 번에 훑기와 같은 건너뛰기). any 를 돌려준다.
static int scan_span(sf_shape_ctx* c, const uint8_t* row, int x0, int x1)
{
    const int w = c->w, margin = c->margin, ao = c->ao; const int* cellOf = c->cellOf; const int* startOf = c->startOf; uint8_t* rowCells = c->rowCells;
    const __m128i am4 = _mm_set1_epi32(ao == 3 ? (int)0xFF000000u : 0xFF);
    int any = 0, x = x0, end = x1 + 1;
    while (x < end)
    {
        if (x + 16 <= end)
        {
            const __m128i* q = (const __m128i*)(row + (size_t)x * 4); __m128i z = _mm_setzero_si128();
            unsigned m0 = (unsigned)_mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(_mm_and_si128(_mm_loadu_si128(q), am4), z)));
            unsigned m1 = (unsigned)_mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(_mm_and_si128(_mm_loadu_si128(q + 1), am4), z)));
            unsigned m2 = (unsigned)_mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(_mm_and_si128(_mm_loadu_si128(q + 2), am4), z)));
            unsigned m3 = (unsigned)_mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(_mm_and_si128(_mm_loadu_si128(q + 3), am4), z)));
            unsigned nz = ~(m0 | (m1 << 4) | (m2 << 8) | (m3 << 12)) & 0xFFFFu;
            if (nz == 0) { x += 16; continue; }
            unsigned long first; _BitScanForward(&first, nz); x += (int)first;
        }
        if (row[(size_t)x * 4 + ao] == 0) { x++; continue; }
        int lo = x - margin < 0 ? 0 : x - margin, hi = x + margin > w - 1 ? w - 1 : x + margin;
        int c0 = cellOf[lo], c1 = cellOf[hi];
        for (int k = c0; k <= c1; k++) rowCells[k] = 1;
        any = 1;
        int cellEnd = startOf[c1 + 1];
        int skip = cellEnd - margin - 1; if (skip > x) x = skip;
        x++;
    }
    return any;
}

// 메모리 줄 [y0, y1) 을 훑는다. px = 그림 첫 줄 주소(줄 간격 w*4).
void sf_shape_rows(void* ctx, const uint8_t* px, int y0, int y1)
{
    sf_shape_ctx* c = (sf_shape_ctx*)ctx; if (!c || !px) return;
    const int w = c->w, h = c->h, FG = c->FG, margin = c->margin; const size_t fgw = c->fgw;
    if (y0 < 0) y0 = 0; if (y1 > h) y1 = h;
    const uint64_t full = 0x0101010101010101ull;
    const uint64_t lastMask = (FG & 7) ? (~0ull >> (64 - 8 * (FG & 7))) : ~0ull;   // 마지막 단어에서 FG 밖의 바이트는 보지 않는다
    for (int y = y0; y < y1; y++)
    {
        int ylo = y - margin < 0 ? 0 : y - margin, yhi = y + margin > h - 1 ? h - 1 : y + margin;
        int r0 = (int)((long long)ylo * FG / h), r1 = (int)((long long)yhi * FG / h);
        // 이 줄이 표시할 모든 촘촘한 줄에서 이미 표시된 칸(done)
        uint64_t* dn = (uint64_t*)c->done; int alldone = 1, nonedone = 1;
        for (size_t i = 0; i < fgw; i++)
        {
            uint64_t v = full;
            for (int r = r0; r <= r1; r++) v &= ((const uint64_t*)(c->acc + (size_t)r * fgw * 8))[i];
            dn[i] = v;
            uint64_t m = i + 1 == fgw ? lastMask : ~0ull;
            if ((v & m) != (full & m)) alldone = 0;
            if ((v & m) != 0) nonedone = 0;
        }
        if (alldone) continue;
        memset(c->rowCells, 0, fgw * 8);
        const uint8_t* row = px + (size_t)y * w * 4;
        int any = 0;
        if (nonedone) any = scan_span(c, row, 0, w - 1);
        else
        {
            const uint8_t* d = c->done; int k = 0;
            while (k < FG)
            {
                if (d[k]) { k++; continue; }
                int ks = k; while (k < FG && !d[k]) k++;   // 표시 안 된 칸 묶음 [ks, k)
                // 빈 칸(끝쪽)은 범위에서 뺀다. 나머지 칸의 범위는 k 와 함께 늘어나므로 처음·마지막 칸으로 묶음 범위가 정해진다
                int ke = k - 1; while (ke >= ks && c->xs[ke] > c->xe[ke]) ke--;
                if (ke >= ks) any |= scan_span(c, row, c->xs[ks], c->xe[ke]);
            }
        }
        if (!any) continue;
        const uint64_t* rc = (const uint64_t*)c->rowCells;
        for (int r = r0; r <= r1; r++) { uint64_t* ar = (uint64_t*)(c->acc + (size_t)r * fgw * 8); for (size_t i = 0; i < fgw; i++) ar[i] |= rc[i]; }
    }
}

// 결과를 fine(FG*FG 비트, 호출한 쪽이 0으로 채움)에 쓰고 풀어 준다. fine 이 NULL 이면 풀기만.
void sf_shape_end(void* ctx, uint64_t* fine)
{
    sf_shape_ctx* c = (sf_shape_ctx*)ctx; if (!c) return;
    if (fine) for (int r = 0; r < c->FG; r++) { const uint8_t* ar = c->acc + (size_t)r * c->fgw * 8; for (int k = 0; k < c->FG; k++) if (ar[k]) { int b = r * c->FG + k; fine[b >> 6] |= 1ull << (b & 63); } }
    free(c->rowCells); free(c->acc); free(c->done); free(c->cellOf); free(c->startOf); free(c->xs); free(c->xe); free(c);
}

// px: 4바이트 픽셀 w*h, ao: 알파 바이트 위치(0 또는 3), FG: 촘촘한 격자 한 변, margin: 여백 텍셀, fine: FG*FG 비트(호출한 쪽이 0으로 채움)
// 돌려주는 값: 0 성공, -1 메모리 부족
int sf_shape_scan(const uint8_t* px, int w, int h, int ao, int FG, int margin, uint64_t* fine)
{
    void* c = sf_shape_begin(w, h, ao, FG, margin); if (!c) return -1;
    sf_shape_rows(c, px, 0, h); sf_shape_end(c, fine); return 0;
}

// 가장 작은 알파(0~255). 255 가 아닌 픽셀을 만나면 바로 그 값을 돌려준다(불투명 확인용: VRAM 맞춤 압축의 BC1 후보). ao: 알파 바이트 위치(0 또는 3)
int sf_alpha_min(const uint8_t* px, int w, int h, int ao)
{
    size_t n = (size_t)w * h, i = 0;
    const __m128i am4 = _mm_set1_epi32(ao == 3 ? (int)0xFF000000u : 0xFF);
    for (; i + 4 <= n; i += 4)
    {
        __m128i v = _mm_and_si128(_mm_loadu_si128((const __m128i*)(px + i * 4)), am4);
        if (_mm_movemask_epi8(_mm_cmpeq_epi32(v, am4)) != 0xFFFF) break;
    }
    int m = 255;
    for (; i < n; i++) { int a = px[i * 4 + ao]; if (a < m) { m = a; if (m < 255) return m; } }
    return m;
}

#include <math.h>
#include "psnrwave.h"
// 줄인 그림(s, sw x sh)을 GPU 처럼 쌍선형으로 원래 크기(w x h)로 늘렸을 때 원본(o)과의 화질(PSNR dB*100, 보이는 오차 = 알파를 곱한 RGB + 알파).
// 오차는 보이는 픽셀(원본이나 결과의 알파>0) 수로 나눈다. bpp 4 = RGBA, 3 = RGB. rowStep 줄마다 하나만 본다(어림, 1 이면 전부). 이미지마다 해상도를 고르는 VRAM 맞춤 압축용(원래 흐린 그림은 줄여도 같다).
int sf_upsample_psnr100(const uint8_t* o, int w, int h, int bpp, const uint8_t* s, int sw, int sh, int rowStep)
{
    if (w <= 0 || h <= 0 || sw <= 0 || sh <= 0 || (bpp != 3 && bpp != 4)) return 0;
    if (rowStep < 1) rowStep = 1;
    int* x0 = (int*)malloc(sizeof(int) * (size_t)w * 2); float* fx = (float*)malloc(sizeof(float) * (size_t)w);
    if (!x0 || !fx) { free(x0); free(fx); return 0; }
    for (int x = 0; x < w; x++)
    {
        float u = (x + 0.5f) * sw / (float)w - 0.5f; int a = (int)floorf(u); float t = u - a;
        int b = a + 1; if (a < 0) { a = 0; t = 0; } if (b > sw - 1) b = sw - 1; if (a > sw - 1) a = sw - 1;
        x0[2 * x] = a; x0[2 * x + 1] = b; fx[x] = t;
    }
    double se = 0; long long n = 0;
    for (int y = 0; y < h; y += rowStep)
    {
        float v = (y + 0.5f) * sh / (float)h - 0.5f; int a = (int)floorf(v); float t = v - a;
        int b = a + 1; if (a < 0) { a = 0; t = 0; } if (b > sh - 1) b = sh - 1; if (a > sh - 1) a = sh - 1;
        const uint8_t* r0 = s + (size_t)a * sw * bpp; const uint8_t* r1 = s + (size_t)b * sw * bpp; const uint8_t* orow = o + (size_t)y * w * bpp;
        if (bpp == 4 && pr_has_avx2()) { pr_row(orow, r0, r1, x0, fx, t, w, &se, &n); continue; }   // 같은 계산을 두 픽셀씩, 오차가 0 인 칸은 건너뛴다
        for (int x = 0; x < w; x++)
        {
            const uint8_t* p00 = r0 + (size_t)x0[2 * x] * bpp; const uint8_t* p01 = r0 + (size_t)x0[2 * x + 1] * bpp;
            const uint8_t* p10 = r1 + (size_t)x0[2 * x] * bpp; const uint8_t* p11 = r1 + (size_t)x0[2 * x + 1] * bpp;
            float tx = fx[x], c[4];
            for (int ch = 0; ch < bpp; ch++)
            {
                float top = p00[ch] + (p01[ch] - p00[ch]) * tx, bot = p10[ch] + (p11[ch] - p10[ch]) * tx;
                c[ch] = top + (bot - top) * t;
            }
            float oa = bpp == 4 ? orow[x * 4 + 3] : 255.0f, ca = bpp == 4 ? c[3] : 255.0f;
            for (int ch = 0; ch < 3; ch++) { float d = orow[x * bpp + ch] * oa / 255.0f - c[ch] * ca / 255.0f; se += d * d; }
            se += (oa - ca) * (oa - ca);
            if (oa > 0 || ca > 0) n++;   // 보이는 픽셀만 센다(투명 바탕이 화질 값을 부풀리지 않게)
        }
    }
    free(x0); free(fx);
    if (n == 0) return 9900;
    double mse = se / ((double)n * 4); if (mse <= 0) return 9900;
    return (int)(10.0 * log10(255.0 * 255.0 / mse) * 100.0);
}

// 알파>0 픽셀 수(보이는 픽셀 기준 화질 값의 분모). ao: 알파 바이트 위치(0 또는 3)
long long sf_alpha_count(const uint8_t* px, int w, int h, int ao)
{
    size_t n = (size_t)w * h, i = 0; long long c = 0;
    const __m128i am4 = _mm_set1_epi32(ao == 3 ? (int)0xFF000000u : 0xFF), z = _mm_setzero_si128();
    for (; i + 4 <= n; i += 4)
    {
        int zm = _mm_movemask_ps(_mm_castsi128_ps(_mm_cmpeq_epi32(_mm_and_si128(_mm_loadu_si128((const __m128i*)(px + i * 4)), am4), z)));
        c += 4 - __popcnt((unsigned)zm);
    }
    for (; i < n; i++) if (px[i * 4 + ao]) c++;
    return c;
}

// 해상도 고르기 어림(빠른 거르기): 32x32 타일을 step 픽셀 간격으로 골라, 타일 안에서만 k 배로 줄이고(알파 가중 평균) GPU 처럼 쌍선형으로 늘린 오차.
// 보이는 픽셀 기준 PSNR*100, 표본이 없으면 -1. 통과할 것 같은 그림만 실제로 줄여 sf_upsample_psnr100 으로 확인한다(대부분은 떨어져서 전체를 줄일 필요가 없다).
int sf_res_probe100(const uint8_t* px, int w, int h, int bpp, int k, int step)
{
    enum { T = 32 };
    if ((bpp != 3 && bpp != 4) || (k != 2 && k != 4) || step < T || w < T || h < T) return -1;
    int nb = T / k; float blk[16][16][4];
    double se = 0; long long n = 0;
    for (int ty = (h % step) / 2 / k * k; ty + T <= h; ty += step)
        for (int tx = (w % step) / 2 / k * k; tx + T <= w; tx += step)
        {
            if (bpp == 4 && pr_has_avx2()) { pk_tile(px + ((size_t)ty * w + tx) * 4, 4 * (size_t)w, k, &se, &n); continue; }
            for (int by = 0; by < nb; by++) for (int bx = 0; bx < nb; bx++)
            {
                float sa = 0, sc[3] = { 0, 0, 0 }, pc[3] = { 0, 0, 0 };
                for (int y = 0; y < k; y++) for (int x = 0; x < k; x++)
                {
                    const uint8_t* p = px + ((size_t)(ty + by * k + y) * w + tx + bx * k + x) * bpp; float a = bpp == 4 ? p[3] : 255.0f;
                    sa += a; for (int c = 0; c < 3; c++) { sc[c] += p[c] * a; pc[c] += p[c]; }
                }
                for (int c = 0; c < 3; c++) blk[by][bx][c] = sa > 0 ? sc[c] / sa : pc[c] / (k * k);
                blk[by][bx][3] = sa / (k * k);
            }
            for (int y = 0; y < T; y++)
            {
                float v = (y + 0.5f) / k - 0.5f; int a0 = (int)floorf(v); float fy = v - a0; int a1 = a0 + 1;
                if (a0 < 0) { a0 = 0; fy = 0; } if (a1 > nb - 1) a1 = nb - 1; if (a0 > nb - 1) a0 = nb - 1;
                for (int x = 0; x < T; x++)
                {
                    float u = (x + 0.5f) / k - 0.5f; int b0 = (int)floorf(u); float fx = u - b0; int b1 = b0 + 1;
                    if (b0 < 0) { b0 = 0; fx = 0; } if (b1 > nb - 1) b1 = nb - 1; if (b0 > nb - 1) b0 = nb - 1;
                    float c[4];
                    for (int ch = 0; ch < 4; ch++) { float t0 = blk[a0][b0][ch] + (blk[a0][b1][ch] - blk[a0][b0][ch]) * fx, t1 = blk[a1][b0][ch] + (blk[a1][b1][ch] - blk[a1][b0][ch]) * fx; c[ch] = t0 + (t1 - t0) * fy; }
                    const uint8_t* p = px + ((size_t)(ty + y) * w + tx + x) * bpp; float oa = bpp == 4 ? p[3] : 255.0f;
                    if (!(oa > 0 || c[3] > 0)) continue;
                    for (int ch = 0; ch < 3; ch++) { float d = p[ch] * oa / 255.0f - c[ch] * c[3] / 255.0f; se += d * d; }
                    se += (oa - c[3]) * (oa - c[3]); n++;
                }
            }
        }
    if (n == 0) return -1;
    double mse = se / ((double)n * 4); if (mse <= 0) return 9900;
    return (int)(10.0 * log10(255.0 * 255.0 / mse) * 100.0);
}
