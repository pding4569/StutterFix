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
