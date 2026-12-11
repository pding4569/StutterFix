// 형태 칸(ShapeCellsCpu.Compute)의 픽셀 훑기를 네이티브로. 결과는 C# 판과 같다(같은 칸 계산, 건너뛰기는 결과를 바꾸지 않는 최적화).
// 투명(알파 0) 구간은 16픽셀씩(SSE2 비트 마스크로 첫 알파>0 픽셀까지) 한 번에 건너뛴다. StutterFix 자체 구현.
#include <stdint.h>
#include <string.h>
#include <stdlib.h>
#include <emmintrin.h>
#include <intrin.h>

// px: 4바이트 픽셀 w*h, ao: 알파 바이트 위치(0 또는 3), FG: 촘촘한 격자 한 변, margin: 여백 텍셀, fine: FG*FG 비트(호출한 쪽이 0으로 채움)
// 돌려주는 값: 0 성공, -1 메모리 부족
int sf_shape_scan(const uint8_t* px, int w, int h, int ao, int FG, int margin, uint64_t* fine)
{
    if (w <= 0 || h <= 0 || w > 65536 || FG <= 0 || FG > 4096) return -1;   // 칸 계산이 int 안에 들도록
    size_t fgw = ((size_t)FG + 7) / 8;   // 줄 칸 표시(바이트)를 8칸씩 64비트로 OR
    uint8_t* rowCells = (uint8_t*)calloc(fgw, 8);
    uint8_t* acc = (uint8_t*)calloc((size_t)FG * fgw, 8);   // 촘촘한 줄마다 칸 표시(바이트) 누적
    // 칸 번호·칸 시작을 표로(픽셀마다 나눗셈 대신): cellOf[x] = x*FG/w, startOf[c] = c*w/FG
    int* cellOf = (int*)malloc(sizeof(int) * (size_t)w); int* startOf = (int*)malloc(sizeof(int) * ((size_t)FG + 2));
    if (!rowCells || !acc || !cellOf || !startOf) { free(rowCells); free(acc); free(cellOf); free(startOf); return -1; }
    for (int x = 0; x < w; x++) cellOf[x] = x * FG / w;
    for (int c = 0; c <= FG + 1; c++) startOf[c] = (int)((long long)c * w / FG);
    const __m128i am4 = _mm_set1_epi32(ao == 3 ? (int)0xFF000000u : 0xFF);
    for (int y = 0; y < h; y++)
    {
        memset(rowCells, 0, fgw * 8); int any = 0;
        const uint8_t* row = px + (size_t)y * w * 4;
        int x = 0;
        while (x < w)
        {
            if (x + 16 <= w)
            {
                // 16픽셀의 알파가 0 인지 비트로(1 = 0): 모두 0 이면 건너뛰고, 아니면 첫 알파>0 픽셀로 바로 간다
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
            for (int c = c0; c <= c1; c++) rowCells[c] = 1;
            any = 1;
            int cellEnd = startOf[c1 + 1];
            int skip = cellEnd - margin - 1; if (skip > x) x = skip;
            x++;
        }
        if (!any) continue;
        int ylo = y - margin < 0 ? 0 : y - margin, yhi = y + margin > h - 1 ? h - 1 : y + margin;
        int r0 = (int)((long long)ylo * FG / h), r1 = (int)((long long)yhi * FG / h);
        const uint64_t* rc = (const uint64_t*)rowCells;
        for (int r = r0; r <= r1; r++) { uint64_t* ar = (uint64_t*)(acc + (size_t)r * fgw * 8); for (size_t i = 0; i < fgw; i++) ar[i] |= rc[i]; }
    }
    for (int r = 0; r < FG; r++) { const uint8_t* ar = acc + (size_t)r * fgw * 8; for (int c = 0; c < FG; c++) if (ar[c]) { int b = r * FG + c; fine[b >> 6] |= 1ull << (b & 63); } }
    free(rowCells); free(acc); free(cellOf); free(startOf);
    return 0;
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
