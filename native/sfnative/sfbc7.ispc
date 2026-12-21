// sfbc7.ispc - sfbc7.c 의 BC7 모드 1·3·4·5·6·7 압축기를 SIMD 레인마다 블록 하나씩. 같은 연산을 같은 순서로 해서 결과가 C 판과 바이트까지 같게 한다
// (--opt=disable-fma). 알파가 변하는 블록은 모드 4·5 도 해 본다(12-11, GPU 해독과 같음 확인). StutterFix 자체 구현. Build: native/build-sfnative.bat
// 돌려주는 값: 보이는 오차 제곱합(알파를 곱한 RGB 차이^2 + 알파 차이^2*255^2, 255^2 배 단위). 화질 검사를 따로 하지 않도록.

typedef unsigned int8 u8;
// 16단계 가중치 {0,4,9,...,64} = (k*273+32)>>6 (k 0..15 전부 같음). 표 읽기(gather) 대신 계산해 SIMD 에서 빠르게.
static inline int Wk(int k) { return (k * 273 + 32) >> 6; }

static int assign(const int px[16][4], const int e0[4], const int e1[4], int idx[16])
{
    int err = 0;
    int ax[4]; int len2 = 0; for (uniform int c = 0; c < 4; c++) { ax[c] = e1[c] - e0[c]; len2 += ax[c] * ax[c]; }
    for (uniform int i = 0; i < 16; i++)
    {
        int guess = 0;
        if (len2 > 0)
        {
            int d = 0; for (uniform int c = 0; c < 4; c++) d += (px[i][c] - e0[c]) * ax[c];
            float t = (float)d / (float)len2; int g = (int)floor(t * 15.0f + 0.5f); guess = g < 0 ? 0 : g > 15 ? 15 : g;
        }
        int best = -1, bi = 0;
        for (uniform int o = -2; o <= 2; o++)
        {
            int k = guess + o;
            if (k < 0 || k > 15) continue;
            int wk = Wk(k); int e = 0; for (uniform int c = 0; c < 4; c++) { int dd = px[i][c] - (((64 - wk) * e0[c] + wk * e1[c] + 32) >> 6); e += dd * dd; }
            if (best < 0 || e < best) { best = e; bi = k; }
        }
        idx[i] = bi; err += best;
    }
    return err;
}

static void quant(const float e[4], int p, int q[4], int v[4])
{
    for (uniform int c = 0; c < 4; c++)
    {
        float x = (e[c] - p) * 0.5f; int qi = (int)floor(x + 0.5f); qi = qi < 0 ? 0 : qi > 127 ? 127 : qi;
        q[c] = qi; v[c] = (qi << 1) | p;
    }
}

static void quant_best(const float e[4], int q[4], int v[4], int &pbit)
{
    int bq0[4], bv0[4], bq1[4], bv1[4]; float err0 = 0, err1 = 0;
    quant(e, 0, bq0, bv0);
    for (uniform int c = 0; c < 4; c++) { float d = bv0[c] - e[c]; err0 += (c == 3 ? 8.0f : 1.0f) * d * d; }
    quant(e, 1, bq1, bv1);
    for (uniform int c = 0; c < 4; c++) { float d = bv1[c] - e[c]; err1 += (c == 3 ? 8.0f : 1.0f) * d * d; }
    bool one = err1 < err0; pbit = one ? 1 : 0;
    for (uniform int c = 0; c < 4; c++) { q[c] = one ? bq1[c] : bq0[c]; v[c] = one ? bv1[c] : bv0[c]; }
}

static int best_quant(const int px[16][4], const float fe0[4], const float fe1[4], int q0[4], int q1[4], int &p0, int &p1, int idx[16])
{
    int v0[4], v1[4];
    quant_best(fe0, q0, v0, p0); quant_best(fe1, q1, v1, p1);
    return assign(px, v0, v1, idx);
}

static inline void put(unsigned int64 &lo, unsigned int64 &hi, uniform int &bit, unsigned int32 v, uniform int n)
{
    for (uniform int i = 0; i < n; i++, bit++)
    {
        unsigned int64 x = (unsigned int64)((v >> i) & 1u);
        if (bit < 64) lo |= x << bit; else hi |= x << (bit - 64);
    }
}


// ---- 모드 4·5 (sfbc7.c 의 encode_sep 와 같은 연산·같은 순서): 색과 알파를 따로. 알파가 변하는 블록용 ----
static inline int W2k(int k) { return (k * 64 + 1) / 3; }   // {0,21,43,64}
static inline int W3k(int k) { return (k * 64 + 3) / 7; }   // {0,9,18,27,37,46,55,64}
static inline int Wib(uniform int ib, int k) { return ib == 2 ? W2k(k) : W3k(k); }
static inline int exb(int q, uniform int bits) { return bits == 8 ? q : (q << (8 - bits)) | (q >> (2 * bits - 8)); }
static int qb(float e, uniform int bits)
{
    uniform int mx = (1 << bits) - 1; int lo = (int)floor(e * mx / 255.0f), best = 0, bd = 1 << 30, t = (int)(e + 0.5f);
    for (uniform int o = -1; o <= 2; o++) { int q = lo + o; if (q < 0 || q > mx) continue; int d = exb(q, bits) - t; d = d < 0 ? -d : d; if (d < bd) { bd = d; best = q; } }
    return best;
}
static int sep_color(const int px[16][4], const int q0[3], const int q1[3], uniform int eb, uniform int ib, int idx[16])
{
    uniform int n = 1 << ib; int pal[8][3]; int err = 0;
    for (uniform int k = 0; k < n; k++) for (uniform int c = 0; c < 3; c++) { uniform int wk = ib == 2 ? (k * 64 + 1) / 3 : (k * 64 + 3) / 7; pal[k][c] = ((64 - wk) * exb(q0[c], eb) + wk * exb(q1[c], eb) + 32) >> 6; }
    for (uniform int i = 0; i < 16; i++)
    {
        int best = -1, bi = 0;
        for (uniform int k = 0; k < n; k++) { int e = 0; for (uniform int c = 0; c < 3; c++) { int d = px[i][c] - pal[k][c]; e += d * d; } if (best < 0 || e < best) { best = e; bi = k; } }
        idx[i] = bi; err += best;
    }
    return err;
}
static int sep_alpha(const int px[16][4], int a0, int a1, uniform int eb, uniform int ib, int idx[16])
{
    uniform int n = 1 << ib; int pal[8]; int err = 0;
    for (uniform int k = 0; k < n; k++) { uniform int wk = ib == 2 ? (k * 64 + 1) / 3 : (k * 64 + 3) / 7; pal[k] = ((64 - wk) * exb(a0, eb) + wk * exb(a1, eb) + 32) >> 6; }
    for (uniform int i = 0; i < 16; i++)
    {
        int best = -1, bi = 0;
        for (uniform int k = 0; k < n; k++) { int d = px[i][3] - pal[k]; d *= d; if (best < 0 || d < best) { best = d; bi = k; } }
        idx[i] = bi; err += best;
    }
    return err;
}
static int fit_color(const int px[16][4], uniform int ceb, uniform int cib, int q0[3], int q1[3], int ci[16])
{
    float mean[3] = { 0, 0, 0 };
    for (uniform int i = 0; i < 16; i++) for (uniform int c = 0; c < 3; c++) mean[c] += px[i][c];
    for (uniform int c = 0; c < 3; c++) mean[c] *= (1.0f / 16.0f);
    float cov[3][3];
    for (uniform int a = 0; a < 3; a++) for (uniform int b = 0; b < 3; b++) cov[a][b] = 0;
    for (uniform int i = 0; i < 16; i++) { float d[3]; for (uniform int c = 0; c < 3; c++) d[c] = px[i][c] - mean[c]; for (uniform int a = 0; a < 3; a++) for (uniform int b = 0; b < 3; b++) cov[a][b] += d[a] * d[b]; }
    int mc = 0; for (uniform int c = 1; c < 3; c++) if (cov[c][c] > cov[mc][mc]) mc = c;
    float ax[3]; for (uniform int c = 0; c < 3; c++) ax[c] = cov[mc][c];
    bool live = true;
    for (uniform int it = 0; it < 8; it++)
    {
        if (!live) continue;
        float n[3]; for (uniform int a = 0; a < 3; a++) { n[a] = 0; for (uniform int b = 0; b < 3; b++) n[a] += cov[a][b] * ax[b]; }
        float l = sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]); if (l < 1e-6f) { live = false; continue; }
        for (uniform int a = 0; a < 3; a++) ax[a] = n[a] / l;
    }
    float l = sqrt(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2]);
    if (l < 1e-6f) { ax[0] = ax[1] = ax[2] = 0.57735f; } else for (uniform int a = 0; a < 3; a++) ax[a] /= l;
    float tmin = 1e30f, tmax = -1e30f;
    for (uniform int i = 0; i < 16; i++) { float t = 0; for (uniform int c = 0; c < 3; c++) t += (px[i][c] - mean[c]) * ax[c]; if (t < tmin) tmin = t; if (t > tmax) tmax = t; }
    for (uniform int c = 0; c < 3; c++) { float a = mean[c] + tmin * ax[c], b = mean[c] + tmax * ax[c]; a = a < 0 ? 0 : a > 255 ? 255 : a; b = b < 0 ? 0 : b > 255 ? 255 : b; q0[c] = qb(a, ceb); q1[c] = qb(b, ceb); }
    int cerr = sep_color(px, q0, q1, ceb, cib, ci);
    bool go = cerr > 0;
    for (uniform int it = 0; it < 2; it++)
    {
        if (!go) continue;
        float aa = 0, ab = 0, bb = 0, sa[3] = { 0, 0, 0 }, sb[3] = { 0, 0, 0 };
        for (uniform int i = 0; i < 16; i++) { float w = Wib(cib, ci[i]) / 64.0f; float a = 1 - w; aa += a * a; ab += a * w; bb += w * w; for (uniform int c = 0; c < 3; c++) { sa[c] += a * px[i][c]; sb[c] += w * px[i][c]; } }
        float det = aa * bb - ab * ab; if (abs(det) < 1e-6f) { go = false; continue; }
        int t0[3], t1[3], ti[16];
        for (uniform int c = 0; c < 3; c++) { float e0 = (sa[c] * bb - sb[c] * ab) / det, e1 = (sb[c] * aa - sa[c] * ab) / det; e0 = e0 < 0 ? 0 : e0 > 255 ? 255 : e0; e1 = e1 < 0 ? 0 : e1 > 255 ? 255 : e1; t0[c] = qb(e0, ceb); t1[c] = qb(e1, ceb); }
        int e2 = sep_color(px, t0, t1, ceb, cib, ti);
        if (e2 < cerr) { cerr = e2; for (uniform int c = 0; c < 3; c++) { q0[c] = t0[c]; q1[c] = t1[c]; } for (uniform int i = 0; i < 16; i++) ci[i] = ti[i]; if (!(cerr > 0)) go = false; }
        else go = false;
    }
    return cerr;
}
static int fit_alpha(const int px[16][4], uniform int aeb, uniform int aib, int &pa0, int &pa1, int ai[16])
{
    int amin = 255, amax = 0; for (uniform int i = 0; i < 16; i++) { if (px[i][3] < amin) amin = px[i][3]; if (px[i][3] > amax) amax = px[i][3]; }
    int a0 = qb((float)amin, aeb), a1 = qb((float)amax, aeb);
    int aerr = sep_alpha(px, a0, a1, aeb, aib, ai);
    bool go = aerr > 0;
    for (uniform int it = 0; it < 2; it++)
    {
        if (!go) continue;
        float aa = 0, ab = 0, bb = 0, sa = 0, sb = 0;
        for (uniform int i = 0; i < 16; i++) { float w = Wib(aib, ai[i]) / 64.0f; float a = 1 - w; aa += a * a; ab += a * w; bb += w * w; sa += a * px[i][3]; sb += w * px[i][3]; }
        float det = aa * bb - ab * ab; if (abs(det) < 1e-6f) { go = false; continue; }
        float e0 = (sa * bb - sb * ab) / det, e1 = (sb * aa - sa * ab) / det;
        e0 = e0 < 0 ? 0 : e0 > 255 ? 255 : e0; e1 = e1 < 0 ? 0 : e1 > 255 ? 255 : e1;
        int t0 = qb(e0, aeb), t1 = qb(e1, aeb); int ti[16]; int e2 = sep_alpha(px, t0, t1, aeb, aib, ti);
        if (e2 < aerr) { aerr = e2; a0 = t0; a1 = t1; for (uniform int i = 0; i < 16; i++) ai[i] = ti[i]; if (!(aerr > 0)) go = false; }
        else go = false;
    }
    pa0 = a0; pa1 = a1; return aerr;
}
static int encode_sep(const int px[16][4], uniform int mode, uniform int idxMode, unsigned int64 &olo, unsigned int64 &ohi, int dec[16][4])
{
    uniform int ceb = mode == 5 ? 7 : 5, aeb = mode == 5 ? 8 : 6;
    uniform int cib = mode == 5 ? 2 : (idxMode ? 3 : 2), aib = mode == 5 ? 2 : (idxMode ? 2 : 3);
    int q0[3], q1[3], ci[16], a0, a1, ai[16];
    fit_color(px, ceb, cib, q0, q1, ci);
    fit_alpha(px, aeb, aib, a0, a1, ai);
    uniform int ch = 1 << (cib - 1), ah = 1 << (aib - 1);
    if (ci[0] >= ch) { for (uniform int c = 0; c < 3; c++) { int t = q0[c]; q0[c] = q1[c]; q1[c] = t; } for (uniform int i = 0; i < 16; i++) ci[i] = (1 << cib) - 1 - ci[i]; }
    if (ai[0] >= ah) { int t = a0; a0 = a1; a1 = t; for (uniform int i = 0; i < 16; i++) ai[i] = (1 << aib) - 1 - ai[i]; }
    unsigned int64 lo = 0, hi = 0; uniform int bit = 0;
    if (mode == 5) { put(lo, hi, bit, 1u << 5, 6); put(lo, hi, bit, 0, 2); }
    else { put(lo, hi, bit, 1u << 4, 5); put(lo, hi, bit, 0, 2); put(lo, hi, bit, (unsigned int32)idxMode, 1); }
    for (uniform int c = 0; c < 3; c++) { put(lo, hi, bit, (unsigned int32)q0[c], ceb); put(lo, hi, bit, (unsigned int32)q1[c], ceb); }
    put(lo, hi, bit, (unsigned int32)a0, aeb); put(lo, hi, bit, (unsigned int32)a1, aeb);
    uniform bool cFirst = mode == 5 || idxMode == 0; uniform int b3 = mode == 5 ? 2 : 3;
    if (cFirst) { put(lo, hi, bit, (unsigned int32)ci[0], 1); for (uniform int i = 1; i < 16; i++) put(lo, hi, bit, (unsigned int32)ci[i], 2); put(lo, hi, bit, (unsigned int32)ai[0], b3 - 1); for (uniform int i = 1; i < 16; i++) put(lo, hi, bit, (unsigned int32)ai[i], b3); }
    else { put(lo, hi, bit, (unsigned int32)ai[0], 1); for (uniform int i = 1; i < 16; i++) put(lo, hi, bit, (unsigned int32)ai[i], 2); put(lo, hi, bit, (unsigned int32)ci[0], b3 - 1); for (uniform int i = 1; i < 16; i++) put(lo, hi, bit, (unsigned int32)ci[i], b3); }
    olo = lo; ohi = hi;
    int err = 0;
    for (uniform int i = 0; i < 16; i++)
    {
        int cw = Wib(cib, ci[i]), aw = Wib(aib, ai[i]);
        for (uniform int c = 0; c < 3; c++) dec[i][c] = ((64 - cw) * exb(q0[c], ceb) + cw * exb(q1[c], ceb) + 32) >> 6;
        dec[i][3] = ((64 - aw) * exb(a0, aeb) + aw * exb(a1, aeb) + 32) >> 6;
        for (uniform int c = 0; c < 4; c++) { int d = px[i][c] - dec[i][c]; err += d * d; }
    }
    return err;
}

#define SFU uniform
#define SF_SQRT sqrt
#define SF_FLOOR floor
#define SF_ABS abs
#define SF_I64 int64
#include "sfbc7_partition.h"
extern uniform int sf_bc7_partition_gate;

// Partition anchor positions differ between SIMD lanes, so the index bit cursor varies too.
static void put_part(unsigned int64 &lo, unsigned int64 &hi, int &bit, int v, uniform int n)
{
    for(uniform int i=0;i<n;i++,bit++) {
        unsigned int64 x=(unsigned int64)((v>>i)&1);
        if(bit<64)lo|=x<<bit;else hi|=x<<(bit-64);
    }
}
static void pack_partition(uniform int mode,int part,const int q[2][2][4],const int pb[2][2],const int idx[16],unsigned int64 &lo,unsigned int64 &hi)
{
    uniform int nc=mode==7?4:3,eb=mode==1?6:mode==3?7:5,ib=mode==1?3:2;
    int bit=0;lo=0;hi=0;put_part(lo,hi,bit,1<<mode,mode+1);put_part(lo,hi,bit,part,6);
    for(uniform int c=0;c<nc;c++)for(uniform int s=0;s<2;s++)for(uniform int e=0;e<2;e++)put_part(lo,hi,bit,q[s][e][c],eb);
    for(uniform int s=0;s<2;s++){put_part(lo,hi,bit,pb[s][0],1);if(mode!=1)put_part(lo,hi,bit,pb[s][1],1);}
    for(uniform int i=0;i<16;i++) {
        put_part(lo,hi,bit,idx[i],ib-1);
        if(i!=0 && i!=A2[part])put_part(lo,hi,bit,idx[i]>>(ib-1),1);
    }
}

static int64 encode_block(const int px[16][4], u8 * uniform dst, int off, uniform int candidates)
{
    bool same = true;
    for (uniform int i = 1; i < 16; i++) for (uniform int c = 0; c < 4; c++) if (px[i][c] != px[0][c]) same = false;
    float mean[4] = { 0, 0, 0, 0 };
    for (uniform int i = 0; i < 16; i++) for (uniform int c = 0; c < 4; c++) mean[c] += px[i][c];
    for (uniform int c = 0; c < 4; c++) mean[c] *= (1.0f / 16.0f);
    float fe0[4], fe1[4];
    if (same) { for (uniform int c = 0; c < 4; c++) { fe0[c] = (float)px[0][c]; fe1[c] = (float)px[0][c]; } }
    else
    {
        float cov[4][4];
        for (uniform int a = 0; a < 4; a++) for (uniform int b = 0; b < 4; b++) cov[a][b] = 0;
        for (uniform int i = 0; i < 16; i++) { float d[4]; for (uniform int c = 0; c < 4; c++) d[c] = px[i][c] - mean[c]; for (uniform int a = 0; a < 4; a++) for (uniform int b = 0; b < 4; b++) cov[a][b] += d[a] * d[b]; }
        float ax[4];
        int mc = 0; for (uniform int c = 1; c < 4; c++) if (cov[c][c] > cov[mc][mc]) mc = c;
        for (uniform int c = 0; c < 4; c++) ax[c] = cov[mc][c];
        bool live = true;
        for (uniform int it = 0; it < 8; it++)
        {
            if (!live) continue;
            float n[4]; for (uniform int a = 0; a < 4; a++) { n[a] = 0; for (uniform int b = 0; b < 4; b++) n[a] += cov[a][b] * ax[b]; }
            float l = sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2] + n[3] * n[3]);
            if (l < 1e-6f) { live = false; continue; }
            for (uniform int a = 0; a < 4; a++) ax[a] = n[a] / l;
        }
        float l = sqrt(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2] + ax[3] * ax[3]);
        if (l < 1e-6f) { ax[0] = ax[1] = ax[2] = ax[3] = 0.5f; } else for (uniform int a = 0; a < 4; a++) ax[a] /= l;
        float tmin = 1e30f, tmax = -1e30f;
        for (uniform int i = 0; i < 16; i++) { float t = 0; for (uniform int c = 0; c < 4; c++) t += (px[i][c] - mean[c]) * ax[c]; if (t < tmin) tmin = t; if (t > tmax) tmax = t; }
        for (uniform int c = 0; c < 4; c++) { fe0[c] = mean[c] + tmin * ax[c]; fe1[c] = mean[c] + tmax * ax[c]; }
    }
    for (uniform int c = 0; c < 4; c++) { if (fe0[c] < 0) fe0[c] = 0; if (fe0[c] > 255) fe0[c] = 255; if (fe1[c] < 0) fe1[c] = 0; if (fe1[c] > 255) fe1[c] = 255; }
    int q0[4], q1[4], p0, p1, idx[16];
    int err = best_quant(px, fe0, fe1, q0, q1, p0, p1, idx);
    bool refine = err > 0 && !same;
    for (uniform int it = 0; it < 2; it++)
    {
        if (!refine) continue;
        float aa = 0, ab = 0, bb = 0, ax_[4] = { 0, 0, 0, 0 }, bx[4] = { 0, 0, 0, 0 };
        for (uniform int i = 0; i < 16; i++)
        {
            float w = Wk(idx[i]) / 64.0f; float a = 1 - w;
            aa += a * a; ab += a * w; bb += w * w;
            for (uniform int c = 0; c < 4; c++) { ax_[c] += a * px[i][c]; bx[c] += w * px[i][c]; }
        }
        float det = aa * bb - ab * ab; if (abs(det) < 1e-6f) { refine = false; continue; }
        float ne0[4], ne1[4];
        for (uniform int c = 0; c < 4; c++)
        {
            ne0[c] = (ax_[c] * bb - bx[c] * ab) / det; ne1[c] = (bx[c] * aa - ax_[c] * ab) / det;
            if (ne0[c] < 0) ne0[c] = 0; if (ne0[c] > 255) ne0[c] = 255; if (ne1[c] < 0) ne1[c] = 0; if (ne1[c] > 255) ne1[c] = 255;
        }
        int tq0[4], tq1[4], tp0, tp1, tidx[16];
        int e2 = best_quant(px, ne0, ne1, tq0, tq1, tp0, tp1, tidx);
        if (e2 < err)
        {
            bool sameIdx = true; for (uniform int i = 0; i < 16; i++) if (tidx[i] != idx[i]) sameIdx = false;
            err = e2; for (uniform int c = 0; c < 4; c++) { q0[c] = tq0[c]; q1[c] = tq1[c]; } p0 = tp0; p1 = tp1; for (uniform int i = 0; i < 16; i++) idx[i] = tidx[i];
            if (!(err > 0)) refine = false;
            if (sameIdx) refine = false;   // 같은 인덱스로 최소제곱을 다시 풀면 같은 끝점 -> 같은 결과라 다음 회차는 받아들여지지 않는다
        }
        else refine = false;
    }
    if (idx[0] >= 8)
    {
        for (uniform int c = 0; c < 4; c++) { int t = q0[c]; q0[c] = q1[c]; q1[c] = t; }
        int t = p0; p0 = p1; p1 = t;
        for (uniform int i = 0; i < 16; i++) idx[i] = 15 - idx[i];
    }
    unsigned int64 lo = 0, hi = 0; uniform int bit = 0;
    put(lo, hi, bit, 1u << 6, 7);
    for (uniform int c = 0; c < 4; c++) { put(lo, hi, bit, (unsigned int32)q0[c], 7); put(lo, hi, bit, (unsigned int32)q1[c], 7); }
    put(lo, hi, bit, (unsigned int32)p0, 1); put(lo, hi, bit, (unsigned int32)p1, 1);
    put(lo, hi, bit, (unsigned int32)idx[0], 3);
    for (uniform int i = 1; i < 16; i++) put(lo, hi, bit, (unsigned int32)idx[i], 4);
    int e0[4], e1[4]; for (uniform int c = 0; c < 4; c++) { e0[c] = (q0[c] << 1) | p0; e1[c] = (q1[c] << 1) | p1; }
    int dec[16][4]; int err6 = 0;
    for (uniform int i = 0; i < 16; i++) { int k = Wk(idx[i]); for (uniform int c = 0; c < 4; c++) { dec[i][c] = ((64 - k) * e0[c] + k * e1[c] + 32) >> 6; int d = px[i][c] - dec[i][c]; err6 += d * d; } }
    // 알파가 변하는 블록은 모드 5, 4(idxMode 0, 1) 도 해 보고 원래 값 오차가 작은 쪽 (sfbc7.c 와 같은 순서)
    bool avar = false; for (uniform int i = 1; i < 16; i++) if (px[i][3] != px[0][3]) avar = true;
    if (avar && err6 > 0)
    {
        int bestErr = err6;
        for (uniform int t = 0; t < 3; t++)
        {
            unsigned int64 l5, h5; int d5[16][4];
            int e = encode_sep(px, t == 0 ? 5 : 4, t == 2 ? 1 : 0, l5, h5, d5);
            if (e < bestErr) { bestErr = e; lo = l5; hi = h5; for (uniform int i = 0; i < 16; i++) for (uniform int c = 0; c < 4; c++) dec[i][c] = d5[i][c]; }
        }
    }
    int cur=0,opaque=1;
    for(uniform int i=0;i<16;i++){if(px[i][3]!=255)opaque=0;for(uniform int c=0;c<4;c++){int d=px[i][c]-dec[i][c];cur+=d*d;}}
    if(candidates>0 && cur>sf_bc7_partition_gate) {
        // Uniform mode parameters keep the channel/index loops compact in each SIMD branch.
        for(uniform int kind=0;kind<2;kind++) if((opaque!=0)==(kind==0)) {
            int ranked[8];part_rank(px,kind==0?3:4,ranked,candidates);
            int64 visible=part_visible_error(px,dec);
            for(uniform int r=0;r<candidates;r++) if(cur>0)for(uniform int m=0;m<(kind==0?2:1);m++) {
                uniform int mode=kind==0?(m==0?1:3):7;
                int q[2][2][4],pb[2][2],ix[16],d[16][4];
                int e=part_fit(px,mode,ranked[r],q,pb,ix,d);
                if(e<cur) {
                    int64 ve=part_visible_error(px,d);
                    if(ve<=visible){cur=e;pack_partition(mode,ranked[r],q,pb,ix,lo,hi);for(uniform int i=0;i<16;i++)for(uniform int c=0;c<4;c++)dec[i][c]=d[i][c];}
                }
            }
        }
    }
    ((uniform unsigned int64 * uniform)dst)[off >> 3] = lo; ((uniform unsigned int64 * uniform)dst)[(off >> 3) + 1] = hi;
    int64 se = 0;
    for (uniform int i = 0; i < 16; i++)
    {
        int d[4]; for (uniform int c = 0; c < 4; c++) d[c] = dec[i][c];
        for (uniform int c = 0; c < 3; c++) { int64 x = (int64)(px[i][c] * px[i][3] - d[c] * d[3]); se += x * x; }
        int64 a = px[i][3] - d[3]; se += a * a * 65025;
    }
    return se;
}

static inline void load_block(uniform const u8 src[], uniform int w, uniform int h, uniform int layout, uniform int bpp, int bx, uniform int by, int px[16][4])
{
    for (uniform int y = 0; y < 4; y++)
        for (uniform int x = 0; x < 4; x++)
        {
            int sx = bx * 4 + x; uniform int sy = by * 4 + y; if (sx >= w) sx = w - 1; if (sy >= h) sy = h - 1;
            if (layout != 2) { unsigned int32 v = ((uniform unsigned int32 * uniform)src)[sy * w + sx]; px[y * 4 + x][0] = v & 255; px[y * 4 + x][1] = (v >> 8) & 255; px[y * 4 + x][2] = (v >> 16) & 255; px[y * 4 + x][3] = v >> 24; if (layout == 1) { int a = px[y * 4 + x][0]; px[y * 4 + x][0] = px[y * 4 + x][1]; px[y * 4 + x][1] = px[y * 4 + x][2]; px[y * 4 + x][2] = px[y * 4 + x][3]; px[y * 4 + x][3] = a; } continue; }
            int o = (sy * w + sx) * bpp;
            if (layout == 1) { px[y * 4 + x][0] = src[o + 1]; px[y * 4 + x][1] = src[o + 2]; px[y * 4 + x][2] = src[o + 3]; px[y * 4 + x][3] = src[o]; }
            else if (layout == 2) { px[y * 4 + x][0] = src[o]; px[y * 4 + x][1] = src[o + 1]; px[y * 4 + x][2] = src[o + 2]; px[y * 4 + x][3] = 255; }
            else { px[y * 4 + x][0] = src[o]; px[y * 4 + x][1] = src[o + 1]; px[y * 4 + x][2] = src[o + 2]; px[y * 4 + x][3] = src[o + 3]; }
        }
}

// 한 줄을 512 블록씩: 단색 블록(이미지 대부분이 투명 바탕)과 나머지를 나눠 따로 SIMD 로 돌린다(섞이면 단색 레인도 비싼 계산을 같이 탄다).
// 바로 앞 단색 블록과 같은 색이면 압축하지 않고 결과를 복사한다(같은 입력 -> 같은 출력이라 결과는 그대로).
#define BATCH 512
export uniform int64 sf_bc7_encode_rows_ispc_ex(uniform const u8 src[], uniform int w, uniform int h, uniform int layout, uniform u8 dst[], uniform int by0, uniform int by1, uniform int candidates)
{
    uniform int bw = (w + 3) / 4;
    uniform int bpp = layout == 2 ? 3 : 4;
    uniform int64 total = 0;
    uniform int flag[BATCH], listA[BATCH], listR[BATCH], repOf[BATCH]; uniform unsigned int32 colr[BATCH]; uniform int64 seR[BATCH];
    for (uniform int by = by0; by < by1; by++)
    {
        for (uniform int b0 = 0; b0 < bw; b0 += BATCH)
        {
            uniform int n = min(BATCH, bw - b0);
            foreach (j = 0 ... n)
            {
                int px[16][4]; load_block(src, w, h, layout, bpp, b0 + j, by, px);
                bool same = true;
                for (uniform int i = 1; i < 16; i++) for (uniform int c = 0; c < 4; c++) if (px[i][c] != px[0][c]) same = false;
                flag[j] = same ? 1 : 0;
                colr[j] = (unsigned int32)px[0][0] | ((unsigned int32)px[0][1] << 8) | ((unsigned int32)px[0][2] << 16) | ((unsigned int32)px[0][3] << 24);
            }
            uniform int nA = 0, nR = 0;
            for (uniform int j = 0; j < n; j++)
            {
                if (flag[j] == 0) { listA[nA++] = j; }
                else if (j > 0 && flag[j - 1] != 0 && colr[j - 1] == colr[j]) repOf[j] = repOf[j - 1];
                else { repOf[j] = nR; listR[nR++] = j; }
            }
            int64 acc = 0;
            foreach (k = 0 ... nA)
            {
                int j = listA[k]; int px[16][4]; load_block(src, w, h, layout, bpp, b0 + j, by, px);
                acc += encode_block(px, dst, (by * bw + b0 + j) * 16, candidates);
            }
            foreach (k = 0 ... nR)
            {
                int j = listR[k]; int px[16][4]; load_block(src, w, h, layout, bpp, b0 + j, by, px);
                seR[k] = encode_block(px, dst, (by * bw + b0 + j) * 16, candidates);
            }
            total += reduce_add(acc);
            for (uniform int j = 0; j < n; j++)
            {
                if (flag[j] == 0) continue;
                uniform int r = repOf[j]; total += seR[r];
                uniform int rj = listR[r];
                if (rj != j)
                {
                    uniform unsigned int64 * uniform d64 = (uniform unsigned int64 * uniform)dst;
                    uniform int o = ((by * bw + b0 + j) * 16) >> 3, ro = ((by * bw + b0 + rj) * 16) >> 3;
                    d64[o] = d64[ro]; d64[o + 1] = d64[ro + 1];
                }
            }
        }
    }
    return total;
}
export uniform int64 sf_bc7_encode_rows_ispc(uniform const u8 src[],uniform int w,uniform int h,uniform int layout,uniform u8 dst[],uniform int by0,uniform int by1)
{
    return sf_bc7_encode_rows_ispc_ex(src,w,h,layout,dst,by0,by1,0);   // 첫 압축은 예전 압축기 그대로(캐시와 바이트까지 같음). 2영역 모드는 _ex 로 다시 할 때만
}
