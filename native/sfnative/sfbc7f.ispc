// sfbc7f.ispc - StutterFix 자체 구현. sfbc7.ispc(후보 0)와 바이트까지 같은 결과를 내는 빠른 판.
// 달라진 것은 계산 방법뿐이다: (1) 정수 계산을 16비트로(레인 두 배) (2) 오차 합은 포화 덧셈, 넘칠 수 있는 블록만 32비트로 다시
// (3) 색 주축(PCA)은 모드 5·4·4 가 같으므로 한 번만 (4) 알파 오차만으로 이미 진 모드는 색을 풀지 않는다 (5) 비트는 이긴 모드만, 칸 단위로 쓴다
// (6) 알파가 변하는 블록만 모아 따로 돌린다(노는 레인 없음) (7) 16블록을 미리 뒤집어 받는다(sfbc7f.c). 이 파일은 모드 5·4 만, 모드 6 은 sfbc7m6.h. 실수 연산은 값과 순서가 같다(--opt=disable-fma).
// AVX2 전용(avx2-i16x16): 없는 CPU 는 sfbc7.ispc 를 쓴다.
typedef int16 i16;
typedef unsigned int16 u16;
typedef unsigned int32 u32;

// 16비트 곱은 부호 없는 형으로: 부호 있는 넘침은 정의되지 않아 컴파일러가 '제곱은 음수가 아니다'로 보고 비교를 바꾼다
static inline u16 sq(i16 d) { u16 x = (u16)d; return x * x; }
static inline i16 mix(i16 base, i16 w, i16 df) { u16 x = (u16)base + (u16)w * (u16)df; return ((i16)x) >> 6; }
// 뒤집어 놓은 16블록: lanes[픽셀 * 16 + 레인]
static inline void load(uniform const u32 lanes[], i16 px[16][4])
{
    #pragma unroll
    for (uniform int i = 0; i < 16; i++) { u32 v = lanes[i * 16 + programIndex]; px[i][0] = (i16)(v & 255); px[i][1] = (i16)((v >> 8) & 255); px[i][2] = (i16)((v >> 16) & 255); px[i][3] = (i16)(v >> 24); }
}
// 32비트 네 칸에 칸 단위로 쓴다(자리는 모든 레인이 같다)
static inline void put(u32 w[4], uniform int &bit, i16 v, uniform int n)
{
    uniform int i = bit >> 5, s = bit & 31; u32 x = (u32)(int)v; w[i] |= x << s; if (s + n > 32) w[i + 1] |= x >> (32 - s); bit += n;
}
static inline float clamp255(float x) { x = x < 0 ? 0 : x; return x > 255 ? 255 : x; }

// 보이는 오차 제곱합: x = px*pa - d*da 는 |x| <= 65025 이고 x^2 은 부호 없는 32비트에 들어간다. 16비트씩 나눠 더해 64비트 곱을 피한다
static inline int64 visible(const i16 px[16][4], const i16 dec[16][4])
{
    u32 lo = 0, hi = 0;
    for (uniform int i = 0; i < 16; i++)
    {
        int pa = px[i][3], da = dec[i][3];
        #pragma unroll
        for (uniform int c = 0; c < 3; c++) { int x = (int)px[i][c] * pa - (int)dec[i][c] * da; u32 s = (u32)(x * x); lo += s & 65535; hi += s >> 16; }
        int a = pa - da; u32 s = (u32)(a * a) * 65025; lo += s & 65535; hi += s >> 16;
    }
    return (int64)lo + ((int64)hi << 16);
}

// ---- 모드 5·4: 색과 알파를 따로 ----
static inline uniform i16 WU(uniform int ib, uniform int k) { return (uniform i16)(ib == 2 ? (k * 64 + 1) / 3 : (k * 64 + 3) / 7); }
static inline i16 exb(i16 q, uniform int bits) { return bits == 8 ? q : (i16)((q << (8 - bits)) | (q >> (2 * bits - 8))); }
static inline i16 qb(float e, uniform int bits)
{
    uniform int mx = (1 << bits) - 1; int lo = (int)floor(e * mx / 255.0f), t = (int)(e + 0.5f); i16 best = 0, bd = 32767, tt = (i16)t;
    #pragma unroll
    for (uniform int o = -1; o <= 2; o++) { i16 q = (i16)(lo + o); i16 d = exb(q, bits) - tt; d = select(d < 0, (i16)-d, d); bool g = q >= 0 && q <= mx && d < bd; bd = select(g, d, bd); best = select(g, q, best); }
    return best;
}
static noinline int color_wide(const i16 px[16][4], const i16 pal[8][3], uniform int n, i16 idx[16])
{
    int err = 0;
    for (uniform int i = 0; i < 16; i++)
    {
        int best = -1; i16 bi = 0;
        for (uniform int k = 0; k < n; k++) { int e = 0; for (uniform int c = 0; c < 3; c++) { int d = (int)px[i][c] - (int)pal[k][c]; e += d * d; } if (best < 0 || e < best) { best = e; bi = (i16)k; } }
        idx[i] = bi; err += best;
    }
    return err;
}
static inline int sep_color(const i16 px[16][4], const i16 q0[3], const i16 q1[3], uniform int eb, uniform int ib, bool on, i16 idx[16])
{
    uniform int n = 1 << ib; i16 pal[8][3]; int err = 0; bool wide = false;
    #pragma unroll
    for (uniform int c = 0; c < 3; c++) { i16 a = exb(q0[c], eb), b = exb(q1[c], eb); i16 base = (i16)(a * (i16)64 + (i16)32), df = b - a; for (uniform int k = 0; k < n; k++) pal[k][c] = mix(base, WU(ib, k), df); }
    for (uniform int i = 0; i < 16; i++)
    {
        u16 best = 65535; i16 bi = 0;
        for (uniform int k = 0; k < n; k++)
        {
            i16 a = px[i][0] - pal[k][0], b = px[i][1] - pal[k][1], c = px[i][2] - pal[k][2]; u16 e = saturating_add(saturating_add(sq(a), sq(b)), sq(c));
            bool g = e < best; best = select(g, e, best); bi = select(g, (i16)k, bi);
        }
        idx[i] = bi; err += (int)best; wide = wide || best == 65535;
    }
    wide = wide && on;
    if (any(wide)) { if (wide) err = color_wide(px, pal, n, idx); }
    return err;
}
static inline int sep_alpha(const i16 px[16][4], i16 a0, i16 a1, uniform int eb, uniform int ib, i16 idx[16])
{
    uniform int n = 1 << ib; i16 pal[8]; int err = 0; i16 a = exb(a0, eb); i16 base = (i16)(a * (i16)64 + (i16)32), df = exb(a1, eb) - a;
    for (uniform int k = 0; k < n; k++) pal[k] = mix(base, WU(ib, k), df);
    for (uniform int i = 0; i < 16; i++)
    {
        u16 best = 65535; i16 bi = 0;
        for (uniform int k = 0; k < n; k++) { u16 e = sq(px[i][3] - pal[k]); bool g = e < best; best = select(g, e, best); bi = select(g, (i16)k, bi); }
        idx[i] = bi; err += (int)best;
    }
    return err;
}
static inline float wf(uniform int ib, i16 k)   // 가중치/64 (실수). 2비트 {0,21,43,64}, 3비트 {0,9,18,27,37,46,55,64}
{
    int v = ib == 2 ? ((int)k * 85 + 2) >> 2 : ((int)k * 73 + 4) >> 3; return (float)v / 64.0f;
}
struct Color { i16 q0[3], q1[3], ix[16]; };
struct Alpha { i16 a0, a1, ix[16]; };
static inline int fit_color(const i16 px[16][4], const float lo[3], const float hi[3], uniform int eb, uniform int ib, bool on, Color &r)
{
    #pragma unroll
    for (uniform int c = 0; c < 3; c++) { r.q0[c] = qb(lo[c], eb); r.q1[c] = qb(hi[c], eb); }
    int err = sep_color(px, r.q0, r.q1, eb, ib, on, r.ix); bool go = on && err > 0;
    for (uniform int it = 0; it < 2; it++)
    {
        if (!any(go)) break;
        float aa = 0, ab = 0, bb = 0, sa[3] = { 0, 0, 0 }, sb[3] = { 0, 0, 0 };
        for (uniform int i = 0; i < 16; i++)
        {
            float w = wf(ib, r.ix[i]); float a = 1 - w; aa += a * a; ab += a * w; bb += w * w;
            #pragma unroll
            for (uniform int c = 0; c < 3; c++) { float p = (float)(int)px[i][c]; sa[c] += a * p; sb[c] += w * p; }
        }
        float det = aa * bb - ab * ab; go = go && !(abs(det) < 1e-6f); i16 t0[3], t1[3], ti[16];
        #pragma unroll
        for (uniform int c = 0; c < 3; c++) { t0[c] = qb(clamp255(select(go, (sa[c] * bb - sb[c] * ab) / det, 0.0f)), eb); t1[c] = qb(clamp255(select(go, (sb[c] * aa - sa[c] * ab) / det, 0.0f)), eb); }
        int e2 = sep_color(px, t0, t1, eb, ib, go, ti); bool g = go && e2 < err; err = select(g, e2, err);
        #pragma unroll
        for (uniform int c = 0; c < 3; c++) { r.q0[c] = select(g, t0[c], r.q0[c]); r.q1[c] = select(g, t1[c], r.q1[c]); }
        for (uniform int i = 0; i < 16; i++) r.ix[i] = select(g, ti[i], r.ix[i]);
        go = g && err > 0;
    }
    return err;
}
static inline int fit_alpha(const i16 px[16][4], i16 amin, i16 amax, uniform int eb, uniform int ib, Alpha &r)
{
    r.a0 = qb((float)(int)amin, eb); r.a1 = qb((float)(int)amax, eb);
    int err = sep_alpha(px, r.a0, r.a1, eb, ib, r.ix); bool go = err > 0;
    for (uniform int it = 0; it < 2; it++)
    {
        if (!any(go)) break;
        float aa = 0, ab = 0, bb = 0, sa = 0, sb = 0;
        for (uniform int i = 0; i < 16; i++) { float w = wf(ib, r.ix[i]); float a = 1 - w, p = (float)(int)px[i][3]; aa += a * a; ab += a * w; bb += w * w; sa += a * p; sb += w * p; }
        float det = aa * bb - ab * ab; go = go && !(abs(det) < 1e-6f);
        i16 t0 = qb(clamp255(select(go, (sa * bb - sb * ab) / det, 0.0f)), eb), t1 = qb(clamp255(select(go, (sb * aa - sa * ab) / det, 0.0f)), eb), ti[16];
        int e2 = sep_alpha(px, t0, t1, eb, ib, ti); bool g = go && e2 < err; err = select(g, e2, err); r.a0 = select(g, t0, r.a0); r.a1 = select(g, t1, r.a1);
        for (uniform int i = 0; i < 16; i++) r.ix[i] = select(g, ti[i], r.ix[i]);
        go = g && err > 0;
    }
    return err;
}
static inline void pack_sep(const i16 px[16][4], uniform int mode, uniform int im, Color &c, Alpha &a, u32 out[4], int64 &se)
{
    uniform int ceb = mode == 5 ? 7 : 5, aeb = mode == 5 ? 8 : 6, cib = mode == 5 ? 2 : (im ? 3 : 2), aib = mode == 5 ? 2 : (im ? 2 : 3); i16 dec[16][4];
    bool s = c.ix[0] >= (1 << (cib - 1)), t = a.ix[0] >= (1 << (aib - 1));
    #pragma unroll
    for (uniform int k = 0; k < 3; k++) { i16 x = c.q0[k]; c.q0[k] = select(s, c.q1[k], x); c.q1[k] = select(s, x, c.q1[k]); }
    i16 x = a.a0; a.a0 = select(t, a.a1, x); a.a1 = select(t, x, a.a1);
    for (uniform int i = 0; i < 16; i++) { c.ix[i] = select(s, (i16)((i16)((1 << cib) - 1) - c.ix[i]), c.ix[i]); a.ix[i] = select(t, (i16)((i16)((1 << aib) - 1) - a.ix[i]), a.ix[i]); }
    out[0] = 0; out[1] = 0; out[2] = 0; out[3] = 0; uniform int bit = 0;
    if (mode == 5) { out[0] = 1u << 5; bit = 8; } else { out[0] = (1u << 4) | ((uniform u32)im << 7); bit = 8; }
    #pragma unroll
    for (uniform int k = 0; k < 3; k++) { put(out, bit, c.q0[k], ceb); put(out, bit, c.q1[k], ceb); }
    put(out, bit, a.a0, aeb); put(out, bit, a.a1, aeb);
    uniform bool cFirst = mode == 5 || im == 0;
    if (cFirst) { put(out, bit, c.ix[0], cib - 1); for (uniform int i = 1; i < 16; i++) put(out, bit, c.ix[i], cib); put(out, bit, a.ix[0], aib - 1); for (uniform int i = 1; i < 16; i++) put(out, bit, a.ix[i], aib); }
    else { put(out, bit, a.ix[0], aib - 1); for (uniform int i = 1; i < 16; i++) put(out, bit, a.ix[i], aib); put(out, bit, c.ix[0], cib - 1); for (uniform int i = 1; i < 16; i++) put(out, bit, c.ix[i], cib); }
    i16 cb[3], cd[3];
    #pragma unroll
    for (uniform int k = 0; k < 3; k++) { i16 p = exb(c.q0[k], ceb); cb[k] = (i16)(p * (i16)64 + (i16)32); cd[k] = exb(c.q1[k], ceb) - p; }
    i16 ap = exb(a.a0, aeb); i16 ab = (i16)(ap * (i16)64 + (i16)32), ad = exb(a.a1, aeb) - ap;
    for (uniform int i = 0; i < 16; i++)
    {
        i16 cw = cib == 2 ? (i16)((i16)(c.ix[i] * (i16)85 + (i16)2) >> 2) : (i16)((i16)(c.ix[i] * (i16)73 + (i16)4) >> 3), aw = aib == 2 ? (i16)((i16)(a.ix[i] * (i16)85 + (i16)2) >> 2) : (i16)((i16)(a.ix[i] * (i16)73 + (i16)4) >> 3);
        #pragma unroll
        for (uniform int k = 0; k < 3; k++) dec[i][k] = mix(cb[k], cw, cd[k]);
        dec[i][3] = mix(ab, aw, ad);
    }
    se = visible(px, dec);
}
static inline void color_axis(const i16 px[16][4], float lo[3], float hi[3])
{
    float mean[3], cov[3][3], ax[3], d[16][3];
    #pragma unroll
    for (uniform int c = 0; c < 3; c++) { i16 s = 0; for (uniform int i = 0; i < 16; i++) s += px[i][c]; mean[c] = (float)(int)s * (1.0f / 16.0f); }
    for (uniform int i = 0; i < 16; i++) {
        #pragma unroll
        for (uniform int c = 0; c < 3; c++) d[i][c] = (float)(int)px[i][c] - mean[c]; }
    #pragma unroll
    for (uniform int a = 0; a < 3; a++)
        #pragma unroll
        for (uniform int b = a; b < 3; b++) { float s = 0; for (uniform int i = 0; i < 16; i++) s += d[i][a] * d[i][b]; cov[a][b] = s; cov[b][a] = s; }
    bool g1 = cov[1][1] > cov[0][0]; float mv = select(g1, cov[1][1], cov[0][0]); bool g2 = cov[2][2] > mv;
    #pragma unroll
    for (uniform int c = 0; c < 3; c++) ax[c] = select(g2, cov[2][c], select(g1, cov[1][c], cov[0][c]));
    bool live = true;
    for (uniform int it = 0; it < 8; it++)
    {
        float n[3];
        #pragma unroll
        for (uniform int a = 0; a < 3; a++) n[a] = cov[a][0] * ax[0] + cov[a][1] * ax[1] + cov[a][2] * ax[2];
        float l = sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]); live = live && !(l < 1e-6f);
        #pragma unroll
        for (uniform int a = 0; a < 3; a++) ax[a] = select(live, n[a] / l, ax[a]);
    }
    float l = sqrt(ax[0] * ax[0] + ax[1] * ax[1] + ax[2] * ax[2]);
    #pragma unroll
    for (uniform int a = 0; a < 3; a++) ax[a] = select(l < 1e-6f, 0.57735f, ax[a] / l);
    float tmin = 1e30f, tmax = -1e30f;
    for (uniform int i = 0; i < 16; i++) { float t = d[i][0] * ax[0] + d[i][1] * ax[1] + d[i][2] * ax[2]; tmin = select(t < tmin, t, tmin); tmax = select(t > tmax, t, tmax); }
    #pragma unroll
    for (uniform int c = 0; c < 3; c++) { lo[c] = clamp255(mean[c] + tmin * ax[c]); hi[c] = clamp255(mean[c] + tmax * ax[c]); }
}

// 알파가 변하는 16블록: 모드 5, 4, 4(인덱스 바꿈)가 err 보다 나으면 pick 이 1~3 이고 out/se 를 채운다
export void sf_bc7_sep(uniform const u32 lanes[], uniform const int err[], uniform u32 out[], uniform int pick_[], uniform int64 se[])
{
    i16 px[16][4]; load(lanes, px); int best = err[programIndex]; i16 pick = 0;
    i16 amin = px[0][3], amax = px[0][3]; for (uniform int i = 1; i < 16; i++) { amin = min(amin, px[i][3]); amax = max(amax, px[i][3]); }
    float lo[3], hi[3]; color_axis(px, lo, hi);
    Alpha a5, a4, a4i; Color c5, c4, c4i;
    int e = fit_alpha(px, amin, amax, 8, 2, a5); bool on = e < best;
    if (any(on)) { e += fit_color(px, lo, hi, 7, 2, on, c5); bool g = on && e < best; best = g ? e : best; pick = g ? (i16)1 : pick; }
    e = fit_alpha(px, amin, amax, 6, 3, a4); on = e < best;
    if (any(on)) { e += fit_color(px, lo, hi, 5, 2, on, c4); bool g = on && e < best; best = g ? e : best; pick = g ? (i16)2 : pick; }
    e = fit_alpha(px, amin, amax, 6, 2, a4i); on = e < best;
    if (any(on)) { e += fit_color(px, lo, hi, 5, 3, on, c4i); bool g = on && e < best; best = g ? e : best; pick = g ? (i16)3 : pick; }
    pick_[programIndex] = pick;
    for (uniform int m = 1; m <= 3; m++)
    {
        bool mine = pick == m; if (!any(mine)) continue; u32 o[4]; int64 s;
        if (m == 1) pack_sep(px, 5, 0, c5, a5, o, s); else if (m == 2) pack_sep(px, 4, 0, c4, a4, o, s); else pack_sep(px, 4, 1, c4i, a4i, o, s);
        if (mine) { se[programIndex] = s;
            #pragma unroll
            for (uniform int k = 0; k < 4; k++) out[k * 16 + programIndex] = o[k]; }
    }
}
