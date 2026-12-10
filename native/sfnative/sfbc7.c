// BC7 압축기 (모드 6: 블록 하나에 RGBA 끝점 2개, 7비트+p비트, 4비트 인덱스 16단계). StutterFix 자체 구현.
// 장식 이미지를 줄이지 않고 원본 해상도로 그래픽 메모리 1/4 에 올리기 위한 것(2026-12-10).
// 입력: RGBA8 (R,G,B,A) 픽셀, 위에서 아래가 아니라 저장 순서 그대로. 출력: 4x4 블록마다 16바이트.
#include <stdint.h>
#include <string.h>
#include <math.h>

static const int W4[16] = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

typedef struct { uint64_t lo, hi; int bit; } bits128;
static void put(bits128* b, uint32_t v, int n)
{
    for (int i = 0; i < n; i++, b->bit++)
    {
        uint64_t x = (v >> i) & 1u;
        if (b->bit < 64) b->lo |= x << b->bit; else b->hi |= x << (b->bit - 64);
    }
}

// 끝점(8비트 값) 두 개와 블록 픽셀로 인덱스를 고르고 오차를 돌려준다
static int assign(const int px[16][4], const int e0[4], const int e1[4], int idx[16])
{
    int pal[16][4];
    for (int k = 0; k < 16; k++)
        for (int c = 0; c < 4; c++) pal[k][c] = ((64 - W4[k]) * e0[c] + W4[k] * e1[c] + 32) >> 6;
    int err = 0;
    int ax[4], len2 = 0; for (int c = 0; c < 4; c++) { ax[c] = e1[c] - e0[c]; len2 += ax[c] * ax[c]; }
    for (int i = 0; i < 16; i++)
    {
        // 축 위 투영으로 후보를 정하고 이웃까지 확인
        int guess = 0;
        if (len2 > 0)
        {
            int d = 0; for (int c = 0; c < 4; c++) d += (px[i][c] - e0[c]) * ax[c];
            float t = (float)d / (float)len2; int g = (int)floorf(t * 15.0f + 0.5f); guess = g < 0 ? 0 : g > 15 ? 15 : g;
        }
        int best = -1, bi = 0;
        for (int k = guess - 2; k <= guess + 2; k++)
        {
            if (k < 0 || k > 15) continue;
            int e = 0; for (int c = 0; c < 4; c++) { int dd = px[i][c] - pal[k][c]; e += dd * dd; }
            if (best < 0 || e < best) { best = e; bi = k; }
        }
        idx[i] = bi; err += best;
    }
    return err;
}

static void quant(const float e[4], int p, int q[4], int v[4])
{
    for (int c = 0; c < 4; c++)
    {
        float x = (e[c] - p) * 0.5f; int qi = (int)floorf(x + 0.5f); qi = qi < 0 ? 0 : qi > 127 ? 127 : qi;
        q[c] = qi; v[c] = (qi << 1) | p;
    }
}

// 끝점마다 p 비트를 따로 고른다(그 끝점의 양자화 오차가 작은 쪽, 알파 오차는 8배 무게: 불투명 255 를 254 로 만들지 않게).
static void quant_best(const float e[4], int q[4], int v[4], int* pbit)
{
    int bq[2][4], bv[2][4]; float err[2];
    for (int p = 0; p < 2; p++)
    {
        quant(e, p, bq[p], bv[p]); err[p] = 0;
        for (int c = 0; c < 4; c++) { float d = bv[p][c] - e[c]; err[p] += (c == 3 ? 8.0f : 1.0f) * d * d; }
    }
    int p = err[1] < err[0] ? 1 : 0; *pbit = p; memcpy(q, bq[p], sizeof bq[p]); memcpy(v, bv[p], sizeof bv[p]);
}
static int best_quant(const int px[16][4], const float fe0[4], const float fe1[4], int q0[4], int q1[4], int* p0, int* p1, int idx[16])
{
    int v0[4], v1[4];
    quant_best(fe0, q0, v0, p0); quant_best(fe1, q1, v1, p1);
    return assign(px, v0, v1, idx);
}

// 돌려주는 값: 보이는 오차 제곱합(알파를 곱한 RGB 차이^2 + 알파 차이^2*255^2, 255^2 배 단위)
static long long encode_block(const int px[16][4], uint8_t out[16])
{
    // 단색 블록
    int same = 1; for (int i = 1; i < 16 && same; i++) for (int c = 0; c < 4; c++) if (px[i][c] != px[0][c]) { same = 0; break; }
    float mean[4] = { 0, 0, 0, 0 };
    for (int i = 0; i < 16; i++) for (int c = 0; c < 4; c++) mean[c] += px[i][c];
    for (int c = 0; c < 4; c++) mean[c] *= (1.0f / 16.0f);
    float fe0[4], fe1[4];
    if (same) { for (int c = 0; c < 4; c++) fe0[c] = fe1[c] = (float)px[0][c]; }
    else
    {
        // 주성분 축(공분산 거듭제곱)
        float cov[4][4] = { { 0 } };
        for (int i = 0; i < 16; i++) { float d[4]; for (int c = 0; c < 4; c++) d[c] = px[i][c] - mean[c]; for (int a = 0; a < 4; a++) for (int b = 0; b < 4; b++) cov[a][b] += d[a] * d[b]; }
        float ax[4] = { 1, 1, 1, 1 };
        // 시작 축: 가장 퍼진 채널
        int mc = 0; for (int c = 1; c < 4; c++) if (cov[c][c] > cov[mc][mc]) mc = c;
        for (int c = 0; c < 4; c++) ax[c] = cov[mc][c];
        for (int it = 0; it < 8; it++)
        {
            float n[4]; for (int a = 0; a < 4; a++) { n[a] = 0; for (int b = 0; b < 4; b++) n[a] += cov[a][b] * ax[b]; }
            float l = sqrtf(n[0] * n[0] + n[1] * n[1] + n[2] * n[2] + n[3] * n[3]); if (l < 1e-6f) break;
            for (int a = 0; a < 4; a++) ax[a] = n[a] / l;
        }
        float l = sqrtf(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2] + ax[3] * ax[3]);
        if (l < 1e-6f) { ax[0] = ax[1] = ax[2] = ax[3] = 0.5f; } else for (int a = 0; a < 4; a++) ax[a] /= l;
        float tmin = 1e30f, tmax = -1e30f;
        for (int i = 0; i < 16; i++) { float t = 0; for (int c = 0; c < 4; c++) t += (px[i][c] - mean[c]) * ax[c]; if (t < tmin) tmin = t; if (t > tmax) tmax = t; }
        for (int c = 0; c < 4; c++) { fe0[c] = mean[c] + tmin * ax[c]; fe1[c] = mean[c] + tmax * ax[c]; }
    }
    for (int c = 0; c < 4; c++) { if (fe0[c] < 0) fe0[c] = 0; if (fe0[c] > 255) fe0[c] = 255; if (fe1[c] < 0) fe1[c] = 0; if (fe1[c] > 255) fe1[c] = 255; }
    int q0[4], q1[4], p0, p1, idx[16];
    int err = best_quant(px, fe0, fe1, q0, q1, &p0, &p1, idx);
    // 정해진 인덱스로 끝점 최소제곱 다듬기(두 번)
    for (int it = 0; it < 2 && err > 0 && !same; it++)
    {
        float aa = 0, ab = 0, bb = 0, ax_[4] = { 0 }, bx[4] = { 0 };
        for (int i = 0; i < 16; i++)
        {
            float w = W4[idx[i]] / 64.0f, a = 1 - w;
            aa += a * a; ab += a * w; bb += w * w;
            for (int c = 0; c < 4; c++) { ax_[c] += a * px[i][c]; bx[c] += w * px[i][c]; }
        }
        float det = aa * bb - ab * ab; if (fabsf(det) < 1e-6f) break;
        float ne0[4], ne1[4];
        for (int c = 0; c < 4; c++)
        {
            ne0[c] = (ax_[c] * bb - bx[c] * ab) / det; ne1[c] = (bx[c] * aa - ax_[c] * ab) / det;
            if (ne0[c] < 0) ne0[c] = 0; if (ne0[c] > 255) ne0[c] = 255; if (ne1[c] < 0) ne1[c] = 0; if (ne1[c] > 255) ne1[c] = 255;
        }
        int tq0[4], tq1[4], tp0, tp1, tidx[16];
        int e2 = best_quant(px, ne0, ne1, tq0, tq1, &tp0, &tp1, tidx);
        if (e2 < err) { err = e2; memcpy(q0, tq0, sizeof q0); memcpy(q1, tq1, sizeof q1); p0 = tp0; p1 = tp1; memcpy(idx, tidx, sizeof idx); } else break;
    }
    // 고정 인덱스(0번 픽셀) 최상위 비트가 0 이 되도록: 8 이상이면 끝점을 바꾸고 인덱스 뒤집기
    if (idx[0] >= 8)
    {
        for (int c = 0; c < 4; c++) { int t = q0[c]; q0[c] = q1[c]; q1[c] = t; }
        int t = p0; p0 = p1; p1 = t;
        for (int i = 0; i < 16; i++) idx[i] = 15 - idx[i];
    }
    bits128 b = { 0, 0, 0 };
    put(&b, 1u << 6, 7);   // 모드 6
    for (int c = 0; c < 4; c++) { put(&b, (uint32_t)q0[c], 7); put(&b, (uint32_t)q1[c], 7); }
    put(&b, (uint32_t)p0, 1); put(&b, (uint32_t)p1, 1);
    put(&b, (uint32_t)idx[0], 3);
    for (int i = 1; i < 16; i++) put(&b, (uint32_t)idx[i], 4);
    memcpy(out, &b.lo, 8); memcpy(out + 8, &b.hi, 8);
    int e0[4], e1[4]; for (int c = 0; c < 4; c++) { e0[c] = (q0[c] << 1) | p0; e1[c] = (q1[c] << 1) | p1; }
    long long se = 0;
    for (int i = 0; i < 16; i++)
    {
        int k = W4[idx[i]], d[4];
        for (int c = 0; c < 4; c++) d[c] = ((64 - k) * e0[c] + k * e1[c] + 32) >> 6;
        for (int c = 0; c < 3; c++) { long long x = (long long)(px[i][c] * px[i][3] - d[c] * d[3]); se += x * x; }
        long long a = px[i][3] - d[3]; se += a * a * 65025;
    }
    return se;
}

// 블록 줄 [y0, y1) 를 압축. 너비·높이는 4의 배수가 아니어도 된다(가장자리는 마지막 픽셀을 반복).
// src: RGBA8 w*h, dst: ((w+3)/4)*((h+3)/4)*16 바이트 중 해당 줄들
void sf_bc7_encode_rows(const uint8_t* src, int w, int h, int by0, int by1, uint8_t* dst)
{
    int bw = (w + 3) / 4;
    for (int by = by0; by < by1; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            int px[16][4];
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                {
                    int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w) sx = w - 1; if (sy >= h) sy = h - 1;
                    const uint8_t* p = src + ((size_t)sy * w + sx) * 4;
                    for (int c = 0; c < 4; c++) px[y * 4 + x][c] = p[c];
                }
            encode_block(px, dst + ((size_t)by * bw + bx) * 16);
        }
}

static uint32_t getbits(uint64_t lo, uint64_t hi, int* pos, int n)
{
    uint32_t v = 0;
    for (int i = 0; i < n; i++, (*pos)++) { uint64_t x = *pos < 64 ? (lo >> *pos) & 1 : (hi >> (*pos - 64)) & 1; v |= (uint32_t)x << i; }
    return v;
}

// 시험용 해독(BC7 모드 6 만)
void sf_bc7_decode_mode6(const uint8_t* src, int w, int h, uint8_t* dst)
{
    int bw = (w + 3) / 4, bh = (h + 3) / 4;
    for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            const uint8_t* blk = src + ((size_t)by * bw + bx) * 16; uint64_t lo, hi; memcpy(&lo, blk, 8); memcpy(&hi, blk + 8, 8);
            int pos = 7;
            int q[2][4], pb[2], e[2][4], idx[16];
            for (int c = 0; c < 4; c++) { q[0][c] = (int)getbits(lo, hi, &pos, 7); q[1][c] = (int)getbits(lo, hi, &pos, 7); }
            pb[0] = (int)getbits(lo, hi, &pos, 1); pb[1] = (int)getbits(lo, hi, &pos, 1);
            idx[0] = (int)getbits(lo, hi, &pos, 3); for (int i = 1; i < 16; i++) idx[i] = (int)getbits(lo, hi, &pos, 4);
            for (int k = 0; k < 2; k++) for (int c = 0; c < 4; c++) e[k][c] = (q[k][c] << 1) | pb[k];
            for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
            {
                int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w || sy >= h) continue;
                int k = idx[y * 4 + x]; uint8_t* o = dst + ((size_t)sy * w + sx) * 4;
                for (int c = 0; c < 4; c++) o[c] = (uint8_t)(((64 - W4[k]) * e[0][c] + W4[k] * e[1][c] + 32) >> 6);
            }
        }
}

// 픽셀 하나 읽기: layout 0 = RGBA32 (R,G,B,A), 1 = ARGB32 (A,R,G,B), 2 = RGB24 (R,G,B, 알파 255)
static void load_px(const uint8_t* src, int w, int layout, int sx, int sy, int o[4])
{
    int bpp = layout == 2 ? 3 : 4; const uint8_t* p = src + ((size_t)sy * w + sx) * bpp;
    if (layout == 1) { o[0] = p[1]; o[1] = p[2]; o[2] = p[3]; o[3] = p[0]; }
    else if (layout == 2) { o[0] = p[0]; o[1] = p[1]; o[2] = p[2]; o[3] = 255; }
    else { o[0] = p[0]; o[1] = p[1]; o[2] = p[2]; o[3] = p[3]; }
}

long long sf_bc7_encode_rows_ispc(const uint8_t* src, int w, int h, int layout, uint8_t* dst, int by0, int by1);
// 제품 경로: ISPC 판(SIMD 레인마다 블록 하나, C 판과 같은 결과). 돌려주는 값은 그 줄들의 보이는 오차 제곱합(255^2 배)
void sf_bc7_encode_rows2(const uint8_t* src, int w, int h, int layout, uint8_t* dst, int by0, int by1) { sf_bc7_encode_rows_ispc(src, w, h, layout, dst, by0, by1); }
long long sf_bc7_encode_rows3(const uint8_t* src, int w, int h, int layout, uint8_t* dst, int by0, int by1) { return sf_bc7_encode_rows_ispc(src, w, h, layout, dst, by0, by1); }
// 대조용 C 판 (형식을 고를 수 있는 판, 블록 줄 [by0, by1) 을 압축)
long long sf_bc7_encode_rows2_c(const uint8_t* src, int w, int h, int layout, uint8_t* dst, int by0, int by1)
{
    int bw = (w + 3) / 4; long long se = 0;
    for (int by = by0; by < by1; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            int px[16][4];
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                {
                    int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w) sx = w - 1; if (sy >= h) sy = h - 1;
                    load_px(src, w, layout, sx, sy, px[y * 4 + x]);
                }
            se += encode_block(px, dst + ((size_t)by * bw + bx) * 16);
        }
    return se;
}

// 압축 결과의 화질(PSNR dB*100, 보이는 오차 = 알파를 곱한 RGB + 알파). 차이가 없으면 9900.
int sf_bc7_psnr100(const uint8_t* src, int w, int h, int layout, const uint8_t* blocks)
{
    int bw = (w + 3) / 4, bh = (h + 3) / 4; double se = 0;
    for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            const uint8_t* blk = blocks + ((size_t)by * bw + bx) * 16; uint64_t lo, hi; memcpy(&lo, blk, 8); memcpy(&hi, blk + 8, 8);
            int pos = 7, q[2][4], pb[2], e[2][4], idx[16];
            for (int c = 0; c < 4; c++) { q[0][c] = (int)getbits(lo, hi, &pos, 7); q[1][c] = (int)getbits(lo, hi, &pos, 7); }
            pb[0] = (int)getbits(lo, hi, &pos, 1); pb[1] = (int)getbits(lo, hi, &pos, 1);
            idx[0] = (int)getbits(lo, hi, &pos, 3); for (int i = 1; i < 16; i++) idx[i] = (int)getbits(lo, hi, &pos, 4);
            for (int k = 0; k < 2; k++) for (int c = 0; c < 4; c++) e[k][c] = (q[k][c] << 1) | pb[k];
            for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
            {
                int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w || sy >= h) continue;
                int k = idx[y * 4 + x], o[4], d[4];
                load_px(src, w, layout, sx, sy, o);
                for (int c = 0; c < 4; c++) d[c] = ((64 - W4[k]) * e[0][c] + W4[k] * e[1][c] + 32) >> 6;
                for (int c = 0; c < 3; c++) { double a = o[c] * o[3] / 255.0, b = d[c] * d[3] / 255.0; se += (a - b) * (a - b); }
                se += (double)(o[3] - d[3]) * (o[3] - d[3]);
            }
        }
    double mse = se / ((double)w * h * 4); if (mse <= 0) return 9900;
    double p = 10.0 * log10(255.0 * 255.0 / mse); return (int)(p * 100.0);
}

// BC1(DXT1) 결과의 화질(PSNR dB*100, sf_bc7_psnr100 과 같은 보이는 오차). D3D 해독 규칙(c0>c1 이면 4색, 아니면 3색+투명). 차이가 없으면 9900.
int sf_dxt1_psnr100(const uint8_t* src, int w, int h, int layout, const uint8_t* blocks)
{
    int bw = (w + 3) / 4, bh = (h + 3) / 4; double se = 0;
    for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            const uint8_t* blk = blocks + ((size_t)by * bw + bx) * 8;
            int c[2] = { blk[0] | (blk[1] << 8), blk[2] | (blk[3] << 8) }, pal[4][4];
            for (int k = 0; k < 2; k++) { int r = (c[k] >> 11) & 31, g = (c[k] >> 5) & 63, b = c[k] & 31; pal[k][0] = (r << 3) | (r >> 2); pal[k][1] = (g << 2) | (g >> 4); pal[k][2] = (b << 3) | (b >> 2); pal[k][3] = 255; }
            for (int ch = 0; ch < 3; ch++)
            {
                if (c[0] > c[1]) { pal[2][ch] = (2 * pal[0][ch] + pal[1][ch]) / 3; pal[3][ch] = (pal[0][ch] + 2 * pal[1][ch]) / 3; }
                else { pal[2][ch] = (pal[0][ch] + pal[1][ch]) / 2; pal[3][ch] = 0; }
            }
            pal[2][3] = 255; pal[3][3] = c[0] > c[1] ? 255 : 0;
            uint32_t bits = (uint32_t)blk[4] | ((uint32_t)blk[5] << 8) | ((uint32_t)blk[6] << 16) | ((uint32_t)blk[7] << 24);
            for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
            {
                int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w || sy >= h) continue;
                int k = (bits >> (2 * (y * 4 + x))) & 3, o[4]; const int* d = pal[k];
                load_px(src, w, layout, sx, sy, o);
                for (int ch = 0; ch < 3; ch++) { double a = o[ch] * o[3] / 255.0, b = d[ch] * d[3] / 255.0; se += (a - b) * (a - b); }
                se += (double)(o[3] - d[3]) * (o[3] - d[3]);
            }
        }
    double mse = se / ((double)w * h * 4); if (mse <= 0) return 9900;
    double p = 10.0 * log10(255.0 * 255.0 / mse); return (int)(p * 100.0);
}
