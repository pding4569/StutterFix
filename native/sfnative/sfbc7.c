// BC7 압축기 (모드 6: 블록 하나에 RGBA 끝점 2개, 7비트+p비트, 4비트 인덱스 16단계). StutterFix 자체 구현.
// 장식 이미지를 줄이지 않고 원본 해상도로 그래픽 메모리 1/4 에 올리기 위한 것(2026-12-10).
// 입력: RGBA8 (R,G,B,A) 픽셀, 위에서 아래가 아니라 저장 순서 그대로. 출력: 4x4 블록마다 16바이트.
#include <stdint.h>
#include <string.h>
#include <math.h>
#define SF_BC7_M5   // 알파가 변하는 블록은 모드 4·5 도 해 본다(ISPC 판과 같음)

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


// ---- 모드 4·5: 색(RGB)과 알파를 따로(각자 끝점·인덱스). 알파가 변하는 블록(스프라이트 가장자리)용 ----
// 모드 5: 색 7비트 끝점 2비트 인덱스, 알파 8비트 끝점 2비트 인덱스. 모드 4: 색 5비트·알파 6비트 끝점, 인덱스는 한쪽 2비트 다른 쪽 3비트(idxMode).
static const int W2[4] = { 0, 21, 43, 64 };
static const int W3[8] = { 0, 9, 18, 27, 37, 46, 55, 64 };
static int exb(int q, int bits) { return bits == 8 ? q : (q << (8 - bits)) | (q >> (2 * bits - 8)); }
static int qb(float e, int bits) { int mx = (1 << bits) - 1, lo = (int)floorf(e * mx / 255.0f), best = 0, bd = 1 << 30, t = (int)(e + 0.5f); for (int q = lo - 1; q <= lo + 2; q++) { if (q < 0 || q > mx) continue; int d = exb(q, bits) - t; d = d < 0 ? -d : d; if (d < bd) { bd = d; best = q; } } return best; }
static const int* wtab(int ib) { return ib == 2 ? W2 : W3; }
static int sep_color(const int px[16][4], const int q0[3], const int q1[3], int eb, int ib, int idx[16])
{
    const int* W = wtab(ib); int n = 1 << ib, pal[8][3], err = 0;
    for (int k = 0; k < n; k++) for (int c = 0; c < 3; c++) pal[k][c] = ((64 - W[k]) * exb(q0[c], eb) + W[k] * exb(q1[c], eb) + 32) >> 6;
    for (int i = 0; i < 16; i++)
    {
        int best = -1, bi = 0;
        for (int k = 0; k < n; k++) { int e = 0; for (int c = 0; c < 3; c++) { int d = px[i][c] - pal[k][c]; e += d * d; } if (best < 0 || e < best) { best = e; bi = k; } }
        idx[i] = bi; err += best;
    }
    return err;
}
static int sep_alpha(const int px[16][4], int a0, int a1, int eb, int ib, int idx[16])
{
    const int* W = wtab(ib); int n = 1 << ib, pal[8], err = 0;
    for (int k = 0; k < n; k++) pal[k] = ((64 - W[k]) * exb(a0, eb) + W[k] * exb(a1, eb) + 32) >> 6;
    for (int i = 0; i < 16; i++)
    {
        int best = -1, bi = 0;
        for (int k = 0; k < n; k++) { int d = px[i][3] - pal[k]; d *= d; if (best < 0 || d < best) { best = d; bi = k; } }
        idx[i] = bi; err += best;
    }
    return err;
}
// 색 끝점 맞추기(주성분 + 최소제곱 두 번): ceb 끝점 비트, cib 인덱스 비트
static int fit_color(const int px[16][4], int ceb, int cib, int q0[3], int q1[3], int ci[16])
{
    float mean[3] = { 0, 0, 0 };
    for (int i = 0; i < 16; i++) for (int c = 0; c < 3; c++) mean[c] += px[i][c];
    for (int c = 0; c < 3; c++) mean[c] *= (1.0f / 16.0f);
    float cov[3][3] = { { 0 } };
    for (int i = 0; i < 16; i++) { float d[3]; for (int c = 0; c < 3; c++) d[c] = px[i][c] - mean[c]; for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) cov[a][b] += d[a] * d[b]; }
    int mc = 0; for (int c = 1; c < 3; c++) if (cov[c][c] > cov[mc][mc]) mc = c;
    float ax[3]; for (int c = 0; c < 3; c++) ax[c] = cov[mc][c];
    for (int it = 0; it < 8; it++)
    {
        float n[3]; for (int a = 0; a < 3; a++) { n[a] = 0; for (int b = 0; b < 3; b++) n[a] += cov[a][b] * ax[b]; }
        float l = sqrtf(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]); if (l < 1e-6f) break;
        for (int a = 0; a < 3; a++) ax[a] = n[a] / l;
    }
    float l = sqrtf(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2]);
    if (l < 1e-6f) { ax[0] = ax[1] = ax[2] = 0.57735f; } else for (int a = 0; a < 3; a++) ax[a] /= l;
    float tmin = 1e30f, tmax = -1e30f;
    for (int i = 0; i < 16; i++) { float t = 0; for (int c = 0; c < 3; c++) t += (px[i][c] - mean[c]) * ax[c]; if (t < tmin) tmin = t; if (t > tmax) tmax = t; }
    for (int c = 0; c < 3; c++) { float a = mean[c] + tmin * ax[c], b = mean[c] + tmax * ax[c]; a = a < 0 ? 0 : a > 255 ? 255 : a; b = b < 0 ? 0 : b > 255 ? 255 : b; q0[c] = qb(a, ceb); q1[c] = qb(b, ceb); }
    const int* W = wtab(cib);
    int cerr = sep_color(px, q0, q1, ceb, cib, ci);
    for (int it = 0; it < 2 && cerr > 0; it++)
    {
        float aa = 0, ab = 0, bb = 0, sa[3] = { 0 }, sb[3] = { 0 };
        for (int i = 0; i < 16; i++) { float w = W[ci[i]] / 64.0f, a = 1 - w; aa += a * a; ab += a * w; bb += w * w; for (int c = 0; c < 3; c++) { sa[c] += a * px[i][c]; sb[c] += w * px[i][c]; } }
        float det = aa * bb - ab * ab; if (fabsf(det) < 1e-6f) break;
        int t0[3], t1[3], ti[16];
        for (int c = 0; c < 3; c++) { float e0 = (sa[c] * bb - sb[c] * ab) / det, e1 = (sb[c] * aa - sa[c] * ab) / det; e0 = e0 < 0 ? 0 : e0 > 255 ? 255 : e0; e1 = e1 < 0 ? 0 : e1 > 255 ? 255 : e1; t0[c] = qb(e0, ceb); t1[c] = qb(e1, ceb); }
        int e2 = sep_color(px, t0, t1, ceb, cib, ti);
        if (e2 < cerr) { cerr = e2; memcpy(q0, t0, 3 * sizeof(int)); memcpy(q1, t1, 3 * sizeof(int)); memcpy(ci, ti, 16 * sizeof(int)); } else break;
    }
    return cerr;
}
static int fit_alpha(const int px[16][4], int aeb, int aib, int* pa0, int* pa1, int ai[16])
{
    int amin = 255, amax = 0; for (int i = 0; i < 16; i++) { if (px[i][3] < amin) amin = px[i][3]; if (px[i][3] > amax) amax = px[i][3]; }
    const int* W = wtab(aib);
    int a0 = qb((float)amin, aeb), a1 = qb((float)amax, aeb);
    int aerr = sep_alpha(px, a0, a1, aeb, aib, ai);
    for (int it = 0; it < 2 && aerr > 0; it++)
    {
        float aa = 0, ab = 0, bb = 0, sa = 0, sb = 0;
        for (int i = 0; i < 16; i++) { float w = W[ai[i]] / 64.0f, a = 1 - w; aa += a * a; ab += a * w; bb += w * w; sa += a * px[i][3]; sb += w * px[i][3]; }
        float det = aa * bb - ab * ab; if (fabsf(det) < 1e-6f) break;
        float e0 = (sa * bb - sb * ab) / det, e1 = (sb * aa - sa * ab) / det;
        e0 = e0 < 0 ? 0 : e0 > 255 ? 255 : e0; e1 = e1 < 0 ? 0 : e1 > 255 ? 255 : e1;
        int t0 = qb(e0, aeb), t1 = qb(e1, aeb), ti[16]; int e2 = sep_alpha(px, t0, t1, aeb, aib, ti);
        if (e2 < aerr) { aerr = e2; a0 = t0; a1 = t1; memcpy(ai, ti, 16 * sizeof(int)); } else break;
    }
    *pa0 = a0; *pa1 = a1; return aerr;
}
// 모드 4(idxMode 0/1) 또는 5 로 압축. out 블록, dec 해독 결과, 돌려주는 값 RGBA 오차 제곱합(원래 값 기준)
static int encode_sep(const int px[16][4], int mode, int idxMode, uint8_t out[16], int dec[16][4])
{
    int ceb = mode == 5 ? 7 : 5, aeb = mode == 5 ? 8 : 6;
    int cib = mode == 5 ? 2 : (idxMode ? 3 : 2), aib = mode == 5 ? 2 : (idxMode ? 2 : 3);
    int q0[3], q1[3], ci[16], a0, a1, ai[16];
    fit_color(px, ceb, cib, q0, q1, ci);
    fit_alpha(px, aeb, aib, &a0, &a1, ai);
    // 고정 인덱스(0번 픽셀)의 최상위 비트가 0 이 되도록 색·알파 각각
    int ch = 1 << (cib - 1), ah = 1 << (aib - 1);
    if (ci[0] >= ch) { for (int c = 0; c < 3; c++) { int t = q0[c]; q0[c] = q1[c]; q1[c] = t; } for (int i = 0; i < 16; i++) ci[i] = (1 << cib) - 1 - ci[i]; }
    if (ai[0] >= ah) { int t = a0; a0 = a1; a1 = t; for (int i = 0; i < 16; i++) ai[i] = (1 << aib) - 1 - ai[i]; }
    bits128 b = { 0, 0, 0 };
    if (mode == 5) { put(&b, 1u << 5, 6); put(&b, 0, 2); }
    else { put(&b, 1u << 4, 5); put(&b, 0, 2); put(&b, (uint32_t)idxMode, 1); }
    for (int c = 0; c < 3; c++) { put(&b, (uint32_t)q0[c], ceb); put(&b, (uint32_t)q1[c], ceb); }
    put(&b, (uint32_t)a0, aeb); put(&b, (uint32_t)a1, aeb);
    // 인덱스: 모드 5 는 색 다음 알파. 모드 4 는 2비트 묶음 다음 3비트 묶음(idxMode 0: 색이 2비트, 1: 알파가 2비트)
    const int* i2 = (mode == 5 || idxMode == 0) ? ci : ai; const int* i3 = (mode == 5 || idxMode == 0) ? ai : ci;
    int b2 = 2, b3 = mode == 5 ? 2 : 3;
    put(&b, (uint32_t)i2[0], b2 - 1); for (int i = 1; i < 16; i++) put(&b, (uint32_t)i2[i], b2);
    put(&b, (uint32_t)i3[0], b3 - 1); for (int i = 1; i < 16; i++) put(&b, (uint32_t)i3[i], b3);
    memcpy(out, &b.lo, 8); memcpy(out + 8, &b.hi, 8);
    const int* CW = wtab(cib); const int* AW = wtab(aib); int err = 0;
    for (int i = 0; i < 16; i++)
    {
        for (int c = 0; c < 3; c++) dec[i][c] = ((64 - CW[ci[i]]) * exb(q0[c], ceb) + CW[ci[i]] * exb(q1[c], ceb) + 32) >> 6;
        dec[i][3] = ((64 - AW[ai[i]]) * exb(a0, aeb) + AW[ai[i]] * exb(a1, aeb) + 32) >> 6;
        for (int c = 0; c < 4; c++) { int d = px[i][c] - dec[i][c]; err += d * d; }
    }
    return err;
}


// ---- 모드 7: 두 영역(64가지 나눔), 영역마다 RGBA 끝점 5비트 + 끝점마다 p비트, 2비트 인덱스. 경계(글자·테두리)가 있는 블록용 ----
static const uint16_t P2[64] = {
    0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
    0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
    0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
    0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22 };
static const uint8_t A2[64] = {
    15,15,15,15,15,15,15,15, 15,15,15,15,15,15,15,15, 15, 2, 8, 2, 2, 8, 8,15, 2, 8, 2, 2, 8, 8, 2, 2,
    15,15, 6, 8, 2, 8,15,15, 2, 8, 2, 2, 2,15,15, 6, 6, 2, 6, 8,15,15, 2, 2, 15,15,15,15,15, 2, 2,15 };
static int ex6(int v) { return (v << 2) | (v >> 4); }
// 영역 하나(mask 의 픽셀)의 끝점: 주성분 + 5비트·p비트 + 2비트 인덱스 + 최소제곱 두 번. 돌려주는 값은 그 픽셀들의 오차
static int m7_subset(const int px[16][4], int sel[16], int ns, int q[2][4], int pb[2], int idx[16])
{
    float mean[4] = { 0, 0, 0, 0 };
    for (int k = 0; k < ns; k++) for (int c = 0; c < 4; c++) mean[c] += px[sel[k]][c];
    for (int c = 0; c < 4; c++) mean[c] /= (float)ns;
    float cov[4][4] = { { 0 } };
    for (int k = 0; k < ns; k++) { float d[4]; for (int c = 0; c < 4; c++) d[c] = px[sel[k]][c] - mean[c]; for (int a = 0; a < 4; a++) for (int b = 0; b < 4; b++) cov[a][b] += d[a] * d[b]; }
    int mc = 0; for (int c = 1; c < 4; c++) if (cov[c][c] > cov[mc][mc]) mc = c;
    float ax[4]; for (int c = 0; c < 4; c++) ax[c] = cov[mc][c];
    for (int it = 0; it < 8; it++)
    {
        float n[4]; for (int a = 0; a < 4; a++) { n[a] = 0; for (int b = 0; b < 4; b++) n[a] += cov[a][b] * ax[b]; }
        float l = sqrtf(n[0] * n[0] + n[1] * n[1] + n[2] * n[2] + n[3] * n[3]); if (l < 1e-6f) break;
        for (int a = 0; a < 4; a++) ax[a] = n[a] / l;
    }
    float l = sqrtf(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2] + ax[3] * ax[3]);
    if (l < 1e-6f) { ax[0] = ax[1] = ax[2] = ax[3] = 0.5f; } else for (int a = 0; a < 4; a++) ax[a] /= l;
    float tmin = 1e30f, tmax = -1e30f;
    for (int k = 0; k < ns; k++) { float t = 0; for (int c = 0; c < 4; c++) t += (px[sel[k]][c] - mean[c]) * ax[c]; if (t < tmin) tmin = t; if (t > tmax) tmax = t; }
    float fe[2][4];
    for (int c = 0; c < 4; c++) { fe[0][c] = mean[c] + tmin * ax[c]; fe[1][c] = mean[c] + tmax * ax[c]; for (int e = 0; e < 2; e++) fe[e][c] = fe[e][c] < 0 ? 0 : fe[e][c] > 255 ? 255 : fe[e][c]; }
    int bestErr = -1;
    for (int it = 0; it < 3; it++)
    {
        // 끝점마다 p비트 두 가지 중 가까운 것(알파 8배)
        int tq[2][4], tp[2], ti[16];
        for (int e = 0; e < 2; e++)
        {
            float be = 1e30f;
            for (int p = 0; p < 2; p++)
            {
                int qq[4]; float er = 0;
                for (int c = 0; c < 4; c++) { int v = (int)floorf((fe[e][c] / 255.0f * 63.0f - p) * 0.5f + 0.5f); v = v < 0 ? 0 : v > 31 ? 31 : v; qq[c] = v; float d = ex6((v << 1) | p) - fe[e][c]; er += (c == 3 ? 8.0f : 1.0f) * d * d; }
                if (er < be) { be = er; tp[e] = p; for (int c = 0; c < 4; c++) tq[e][c] = qq[c]; }
            }
        }
        int pal[4][4]; for (int k = 0; k < 4; k++) for (int c = 0; c < 4; c++) pal[k][c] = ((64 - W2[k]) * ex6((tq[0][c] << 1) | tp[0]) + W2[k] * ex6((tq[1][c] << 1) | tp[1]) + 32) >> 6;
        int err = 0;
        for (int k = 0; k < ns; k++)
        {
            int i = sel[k], best = -1, bi = 0;
            for (int j = 0; j < 4; j++) { int e = 0; for (int c = 0; c < 4; c++) { int d = px[i][c] - pal[j][c]; e += d * d; } if (best < 0 || e < best) { best = e; bi = j; } }
            ti[i] = bi; err += best;
        }
        if (bestErr < 0 || err < bestErr) { bestErr = err; memcpy(q, tq, sizeof tq); pb[0] = tp[0]; pb[1] = tp[1]; for (int k = 0; k < ns; k++) idx[sel[k]] = ti[sel[k]]; } else break;
        if (err == 0 || it == 2) break;
        float aa = 0, ab = 0, bb = 0, sa[4] = { 0 }, sb[4] = { 0 };
        for (int k = 0; k < ns; k++) { int i = sel[k]; float w = W2[ti[i]] / 64.0f, a = 1 - w; aa += a * a; ab += a * w; bb += w * w; for (int c = 0; c < 4; c++) { sa[c] += a * px[i][c]; sb[c] += w * px[i][c]; } }
        float det = aa * bb - ab * ab; if (fabsf(det) < 1e-6f) break;
        for (int c = 0; c < 4; c++) { float e0 = (sa[c] * bb - sb[c] * ab) / det, e1 = (sb[c] * aa - sa[c] * ab) / det; fe[0][c] = e0 < 0 ? 0 : e0 > 255 ? 255 : e0; fe[1][c] = e1 < 0 ? 0 : e1 > 255 ? 255 : e1; }
    }
    return bestErr;
}
// 나눔 하나로 모드 7 블록을 만든다
static int encode_m7_part(const int px[16][4], int part, uint8_t out[16], int dec[16][4])
{
    int sel[2][16], ns[2] = { 0, 0 }, q[2][2][4], pb[2][2], idx[16], err = 0;
    for (int i = 0; i < 16; i++) { int s = (P2[part] >> i) & 1; sel[s][ns[s]++] = i; }
    for (int s = 0; s < 2; s++) err += m7_subset(px, sel[s], ns[s], q[s], pb[s], idx);
    int anc[2] = { 0, A2[part] };
    for (int s = 0; s < 2; s++)
        if (idx[anc[s]] >= 2)
        {
            for (int c = 0; c < 4; c++) { int t = q[s][0][c]; q[s][0][c] = q[s][1][c]; q[s][1][c] = t; }
            int t = pb[s][0]; pb[s][0] = pb[s][1]; pb[s][1] = t;
            for (int k = 0; k < ns[s]; k++) idx[sel[s][k]] = 3 - idx[sel[s][k]];
        }
    bits128 b = { 0, 0, 0 };
    put(&b, 1u << 7, 8); put(&b, (uint32_t)part, 6);
    for (int c = 0; c < 4; c++) for (int s = 0; s < 2; s++) for (int e = 0; e < 2; e++) put(&b, (uint32_t)q[s][e][c], 5);
    for (int s = 0; s < 2; s++) for (int e = 0; e < 2; e++) put(&b, (uint32_t)pb[s][e], 1);
    for (int i = 0; i < 16; i++) put(&b, (uint32_t)idx[i], (i == 0 || i == anc[1]) ? 1 : 2);
    memcpy(out, &b.lo, 8); memcpy(out + 8, &b.hi, 8);
    err = 0;
    for (int i = 0; i < 16; i++)
    {
        int s = (P2[part] >> i) & 1;
        for (int c = 0; c < 4; c++) { dec[i][c] = ((64 - W2[idx[i]]) * ex6((q[s][0][c] << 1) | pb[s][0]) + W2[idx[i]] * ex6((q[s][1][c] << 1) | pb[s][1]) + 32) >> 6; int d = px[i][c] - dec[i][c]; err += d * d; }
    }
    return err;
}
// 나눔 고르기: 64가지 각각 영역마다 주축에서 벗어난 정도(분산 합 - 가장 큰 고윳값)로 어림해 가장 작은 4가지를 실제로 만든다
static int encode_m7(const int px[16][4], uint8_t out[16], int dec[16][4])
{
    float est[64];
    for (int p = 0; p < 64; p++)
    {
        float tot = 0;
        for (int s = 0; s < 2; s++)
        {
            float mean[4] = { 0 }, cov[4][4] = { { 0 } }; int n = 0;
            for (int i = 0; i < 16; i++) if (((P2[p] >> i) & 1) == s) { n++; for (int c = 0; c < 4; c++) mean[c] += px[i][c]; }
            if (n == 0) continue;
            for (int c = 0; c < 4; c++) mean[c] /= n;
            for (int i = 0; i < 16; i++) if (((P2[p] >> i) & 1) == s) { float d[4]; for (int c = 0; c < 4; c++) d[c] = px[i][c] - mean[c]; for (int a = 0; a < 4; a++) for (int b = 0; b < 4; b++) cov[a][b] += d[a] * d[b]; }
            float ax[4] = { 1, 1, 1, 1 }, lam = 0;
            for (int it = 0; it < 4; it++) { float v[4]; for (int a = 0; a < 4; a++) { v[a] = 0; for (int b = 0; b < 4; b++) v[a] += cov[a][b] * ax[b]; } float l = sqrtf(v[0] * v[0] + v[1] * v[1] + v[2] * v[2] + v[3] * v[3]); if (l < 1e-6f) { lam = 0; break; } lam = l; for (int a = 0; a < 4; a++) ax[a] = v[a] / l; }
            tot += cov[0][0] + cov[1][1] + cov[2][2] + cov[3][3] - lam;
        }
        est[p] = tot;
    }
    int bestErr = -1;
    for (int r = 0; r < 4; r++)
    {
        int bp = 0; for (int p = 1; p < 64; p++) if (est[p] < est[bp]) bp = p;
        est[bp] = 1e30f;
        uint8_t o[16]; int d[16][4]; int e = encode_m7_part(px, bp, o, d);
        if (bestErr < 0 || e < bestErr) { bestErr = e; memcpy(out, o, 16); memcpy(dec, d, sizeof d); }
    }
    return bestErr;
}

// 돌려주는 값: 보이는 오차 제곱합(알파를 곱한 RGB 차이^2 + 알파 차이^2*255^2, 255^2 배 단위)
static long long encode_block_q(const int px[16][4], uint8_t out[16], int hq)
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
    int dec[16][4], err6 = 0;
    for (int i = 0; i < 16; i++) { int k = W4[idx[i]]; for (int c = 0; c < 4; c++) { dec[i][c] = ((64 - k) * e0[c] + k * e1[c] + 32) >> 6; int d = px[i][c] - dec[i][c]; err6 += d * d; } }
#ifdef SF_BC7_M5
    // 알파가 변하는 블록은 모드 5 도 해 보고 원래 값 오차가 작은 쪽
    int avar = 0; for (int i = 1; i < 16; i++) if (px[i][3] != px[0][3]) { avar = 1; break; }
    if (avar && err6 > 0)
    {
        static const int tries[3][2] = { { 5, 0 }, { 4, 0 }, { 4, 1 } };
        int bestErr = err6;
        for (int t = 0; t < 3; t++)
        {
            uint8_t o5[16]; int d5[16][4]; int e = encode_sep(px, tries[t][0], tries[t][1], o5, d5);
            if (e < bestErr) { bestErr = e; memcpy(out, o5, 16); memcpy(dec, d5, sizeof dec); }
        }
    }
#endif
    // 높은 화질(hq): 남은 오차가 있으면 모드 7(두 영역)도 해 본다. 화질 미달 이미지를 다시 압축할 때만
    if (hq && !same)
    {
        int cur = 0; for (int i = 0; i < 16; i++) for (int c = 0; c < 4; c++) { int d = px[i][c] - dec[i][c]; cur += d * d; }
        if (cur > 0)
        {
            uint8_t o7[16]; int d7[16][4]; int e7 = encode_m7(px, o7, d7);
            if (e7 < cur) { memcpy(out, o7, 16); memcpy(dec, d7, sizeof dec); }
        }
    }
    long long se = 0;
    for (int i = 0; i < 16; i++)
    {
        int d[4]; for (int c = 0; c < 4; c++) d[c] = dec[i][c];
        for (int c = 0; c < 3; c++) { long long x = (long long)(px[i][c] * px[i][3] - d[c] * d[3]); se += x * x; }
        long long a = px[i][3] - d[3]; se += a * a * 65025;
    }
    return se;
}

static long long encode_block(const int px[16][4], uint8_t out[16]) { return encode_block_q(px, out, 0); }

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

// 시험용 해독: BC7 모드 4·5·6 (다른 모드 블록은 분홍). 결과 RGBA8
void sf_bc7_decode(const uint8_t* src, int w, int h, uint8_t* dst)
{
    int bw = (w + 3) / 4, bh = (h + 3) / 4;
    for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            const uint8_t* blk = src + ((size_t)by * bw + bx) * 16; uint64_t lo, hi; memcpy(&lo, blk, 8); memcpy(&hi, blk + 8, 8);
            int px[16][4];
            if (lo & 64)
            {
                int pos = 7, q[2][4], pb[2], e[2][4], idx[16];
                for (int c = 0; c < 4; c++) { q[0][c] = (int)getbits(lo, hi, &pos, 7); q[1][c] = (int)getbits(lo, hi, &pos, 7); }
                pb[0] = (int)getbits(lo, hi, &pos, 1); pb[1] = (int)getbits(lo, hi, &pos, 1);
                idx[0] = (int)getbits(lo, hi, &pos, 3); for (int i = 1; i < 16; i++) idx[i] = (int)getbits(lo, hi, &pos, 4);
                for (int k = 0; k < 2; k++) for (int c = 0; c < 4; c++) e[k][c] = (q[k][c] << 1) | pb[k];
                for (int i = 0; i < 16; i++) for (int c = 0; c < 4; c++) px[i][c] = ((64 - W4[idx[i]]) * e[0][c] + W4[idx[i]] * e[1][c] + 32) >> 6;
            }
            else if (lo & 48)
            {
                int m5 = (lo & 32) != 0, pos = m5 ? 6 : 5, rot = (int)getbits(lo, hi, &pos, 2), im = m5 ? 0 : (int)getbits(lo, hi, &pos, 1);
                int ceb = m5 ? 7 : 5, aeb = m5 ? 8 : 6, q[2][3], a[2], i2[16], i3[16];
                for (int c = 0; c < 3; c++) { q[0][c] = (int)getbits(lo, hi, &pos, ceb); q[1][c] = (int)getbits(lo, hi, &pos, ceb); }
                a[0] = (int)getbits(lo, hi, &pos, aeb); a[1] = (int)getbits(lo, hi, &pos, aeb);
                int b3 = m5 ? 2 : 3;
                i2[0] = (int)getbits(lo, hi, &pos, 1); for (int i = 1; i < 16; i++) i2[i] = (int)getbits(lo, hi, &pos, 2);
                i3[0] = (int)getbits(lo, hi, &pos, b3 - 1); for (int i = 1; i < 16; i++) i3[i] = (int)getbits(lo, hi, &pos, b3);
                const int* ci = im ? i3 : i2; const int* ai = im ? i2 : i3; int cib = im ? 3 : 2, aib = m5 ? 2 : (im ? 2 : 3);
                const int* CW = wtab(cib); const int* AW = wtab(aib);
                for (int i = 0; i < 16; i++)
                {
                    for (int c = 0; c < 3; c++) px[i][c] = ((64 - CW[ci[i]]) * exb(q[0][c], ceb) + CW[ci[i]] * exb(q[1][c], ceb) + 32) >> 6;
                    px[i][3] = ((64 - AW[ai[i]]) * exb(a[0], aeb) + AW[ai[i]] * exb(a[1], aeb) + 32) >> 6;
                    if (rot) { int t = px[i][3]; px[i][3] = px[i][rot - 1]; px[i][rot - 1] = t; }
                }
            }
            else if (lo & 128)
            {
                int pos = 8, part = (int)getbits(lo, hi, &pos, 6), q[2][2][4], pb[2][2], idx[16];
                for (int c = 0; c < 4; c++) for (int s = 0; s < 2; s++) for (int e = 0; e < 2; e++) q[s][e][c] = (int)getbits(lo, hi, &pos, 5);
                for (int s = 0; s < 2; s++) for (int e = 0; e < 2; e++) pb[s][e] = (int)getbits(lo, hi, &pos, 1);
                for (int i = 0; i < 16; i++) idx[i] = (int)getbits(lo, hi, &pos, (i == 0 || i == A2[part]) ? 1 : 2);
                for (int i = 0; i < 16; i++) { int s = (P2[part] >> i) & 1; for (int c = 0; c < 4; c++) px[i][c] = ((64 - W2[idx[i]]) * ex6((q[s][0][c] << 1) | pb[s][0]) + W2[idx[i]] * ex6((q[s][1][c] << 1) | pb[s][1]) + 32) >> 6; }
            }
            else for (int i = 0; i < 16; i++) { px[i][0] = 255; px[i][1] = 0; px[i][2] = 255; px[i][3] = 255; }
            for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
            {
                int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w || sy >= h) continue;
                uint8_t* o = dst + ((size_t)sy * w + sx) * 4; for (int c = 0; c < 4; c++) o[c] = (uint8_t)px[y * 4 + x][c];
            }
        }
}

// 높은 화질 다시 압축(화질 미달 이미지용): 모드 4·5·6 에 모드 7(두 영역)까지. 느리다(C). 돌려주는 값은 보이는 오차 제곱합
long long sf_bc7_encode_rows_hq(const uint8_t* src, int w, int h, int layout, uint8_t* dst, int by0, int by1)
{
    int bw = (w + 3) / 4; long long se = 0;
    for (int by = by0; by < by1; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            int px[16][4];
            for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) { int sx = bx * 4 + x, sy = by * 4 + y; if (sx >= w) sx = w - 1; if (sy >= h) sy = h - 1; load_px(src, w, layout, sx, sy, px[y * 4 + x]); }
            se += encode_block_q(px, dst + ((size_t)by * bw + bx) * 16, 1);
        }
    return se;
}
