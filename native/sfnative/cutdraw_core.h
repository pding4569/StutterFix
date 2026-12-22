// 필요한 칸만 그리기: 계산 부분만 (D3D 를 모른다. tools/cutcheck 에서 단독으로 검증한다)
//
// 근거: Sprites/Default 는 색을 알파로 곱해 내보내고 섞기가 One, OneMinusSrcAlpha 라, 알파가 0 인 텍셀만 읽는 픽셀은 바탕을 그대로 둔다.
//   그런 칸을 가위 사각형으로 빼도 남은 픽셀은 같은 삼각형·같은 보간이라 비트까지 같다.
// 방법: 그림마다 "칸 안의 알파가 전부 0 인지" 표를 누적합으로 갖고, 화면을 칸으로 나눠 칸이 읽을 수 있는 텍셀 범위(보수적으로 넓힘)에 0 아닌 것이 있는지 본다.
// 확신할 수 없으면 언제나 "통째로 그림"(false)으로 돌아간다.
#pragma once
#include <cstdint>
#include <cmath>
#include <vector>
#include <algorithm>
#include <cstring>
#include <smmintrin.h>

namespace cut
{
struct Rect { int l, t, r, b; };
struct Vertex { float x, y, z, w; float u, v; };   // 잘라내기 좌표(clip)와 텍스처 좌표

// 그림의 알파 표: 칸마다 "알파가 0 이 아닌 텍셀이 있음" 비트 하나. 밉맵처럼 칸이 두 배씩 커지는 단계를 갖는다.
// 크게 늘려 보이는 그림은 잔 단계로, 작게 보이는 그림은 굵은 단계로 보므로 어느 쪽이든 비트 몇 개만 읽는다.
struct Grid
{
    struct Level { int gw, gh, pitch, shift; size_t any, all; };   // shift: 칸 한 변 = 1 << shift 텍셀, all: 모든 텍셀 칸이 찬 자리(한 단계 아래 칸 기준)
    int w = 0, h = 0, count = 0; Level level[16]; std::vector<uint64_t> bits; double used = 1;
    // src: 가장 잔 단계. 한 줄 = (gw + 31) / 32 개의 32비트
    void Build(int width, int height, int shift, const uint32_t* src)
    {
        w = width; h = height; count = 0; size_t total = 0;
        for (int k = shift; count < 16; k++) { Level l; l.shift = k; l.gw = ((w - 1) >> k) + 1; l.gh = ((h - 1) >> k) + 1; l.pitch = (l.gw + 63) / 64 + 1; l.any = total; total += static_cast<size_t>(l.pitch) * l.gh; l.all = total; total += static_cast<size_t>(l.pitch) * l.gh; level[count++] = l; if (l.gw == 1 && l.gh == 1) break; }
        bits.assign(total, 0); auto& z = level[0]; uint64_t n = 0; const int words = (z.gw + 31) / 32;
        for (int y = 0; y < z.gh; y++) { uint64_t* o = &bits[z.any + static_cast<size_t>(y) * z.pitch]; const uint32_t* i = src + static_cast<size_t>(y) * words; for (int x = 0; x < words; x++) o[x >> 1] |= static_cast<uint64_t>(i[x]) << ((x & 1) * 32); for (int x = 0; x < z.pitch; x++) { uint64_t v = o[x]; bits[z.all + static_cast<size_t>(y) * z.pitch + x] = v; n += Count(v); } }
        used = static_cast<double>(n) / (static_cast<double>(z.gw) * z.gh);
        for (int k = 1; k < count; k++)
        {
            auto& f = level[k - 1]; auto& t = level[k];
            for (int y = 0; y < t.gh; y++)
            {
                const int y0 = y * 2, y1 = std::min(f.gh - 1, y0 + 1); const bool odd = (f.gw & 1) != 0;
                for (int x = 0; x < f.pitch; x++)
                {
                    uint64_t o = bits[f.any + static_cast<size_t>(y0) * f.pitch + x] | bits[f.any + static_cast<size_t>(y1) * f.pitch + x], a = bits[f.all + static_cast<size_t>(y0) * f.pitch + x] & bits[f.all + static_cast<size_t>(y1) * f.pitch + x];
                    if (odd && x == (f.gw >> 6)) a |= 1ull << (f.gw & 63);   // 그림 밖의 짝은 찬 것으로 친다
                    o = Half((o | (o >> 1)) & 0x5555555555555555ull); a = Half(a & (a >> 1) & 0x5555555555555555ull);
                    if ((x >> 1) < t.pitch) { bits[t.any + static_cast<size_t>(y) * t.pitch + (x >> 1)] |= o << ((x & 1) * 32); bits[t.all + static_cast<size_t>(y) * t.pitch + (x >> 1)] |= a << ((x & 1) * 32); }
                }
            }
        }
    }
    static uint64_t Count(uint64_t v) { v -= (v >> 1) & 0x5555555555555555ull; v = (v & 0x3333333333333333ull) + ((v >> 2) & 0x3333333333333333ull); v = (v + (v >> 4)) & 0x0f0f0f0f0f0f0f0full; return (v * 0x0101010101010101ull) >> 56; }
    static uint64_t Half(uint64_t v) { v = (v | (v >> 1)) & 0x3333333333333333ull; v = (v | (v >> 2)) & 0x0f0f0f0f0f0f0f0full; v = (v | (v >> 4)) & 0x00ff00ff00ff00ffull; v = (v | (v >> 8)) & 0x0000ffff0000ffffull; return (v | (v >> 16)) & 0xffffffffull; }
    // 폭이 span 텍셀인 범위를 칸 몇 개로 볼 단계
    int Pick(double span, double cells) const { int k = 0; while (k < count - 1 && span > cells * static_cast<double>(1 << level[k].shift)) k++; return k; }
    // 칸 범위 [c0,c1] x [r0,r1] (양끝 포함). 0 = 전부 빔, 1 = 섞임, 2 = 전부 참
    int State(const Level& l, int c0, int r0, int c1, int r1) const
    {
        const int n = c1 - c0 + 1, at = c0 >> 6, sh = c0 & 63; if (n > 60) return 1; const uint64_t mask = (1ull << n) - 1; uint64_t o = 0;
        const uint64_t* p = &bits[l.any + static_cast<size_t>(r0) * l.pitch + at];
        for (int y = r0; y <= r1; y++, p += l.pitch) o |= (p[0] >> sh) | (sh ? p[1] << (64 - sh) : 0);
        if (!(o & mask)) return 0; uint64_t a = mask; p = &bits[l.all + static_cast<size_t>(r0) * l.pitch + at];
        for (int y = r0; y <= r1 && a == mask; y++, p += l.pitch) a &= (p[0] >> sh) | (sh ? p[1] << (64 - sh) : 0);
        return a == mask ? 2 : 1;
    }
    // 텍셀 범위. 되감는 방향은 그림 한 장 안으로 옮기고 가장자리를 넘으면 두 토막으로 나눠 본다. 몇 번을 반복해도 된다
    static int Split(double a, double b, int n, bool repeat, int (&r)[2][2])
    {
        auto in = [n](double v) { return static_cast<int>(std::min<double>(n - 1, std::max(0.0, v))); };
        if (!repeat) { r[0][0] = in(a); r[0][1] = in(b); return 1; }
        if (b - a >= n) { r[0][0] = 0; r[0][1] = n - 1; return 1; }
        double k = std::floor(a / n) * n; a -= k; b -= k; if (a >= n) { a -= n; b -= n; }
        r[0][0] = in(a); if (b < n) { r[0][1] = std::max(r[0][0], in(b)); return 1; }
        r[0][1] = n - 1; r[1][0] = 0; r[1][1] = in(b - n); return 2;
    }
    int StateTexels(int k, double x0, double y0, double x1, double y1, bool ru, bool rv) const
    {
        auto& l = level[k]; int xs[2][2], ys[2][2], nx = Split(x0, x1, w, ru, xs), ny = Split(y0, y1, h, rv, ys); bool some = false, all = true;
        for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++) { int st = State(l, xs[i][0] >> l.shift, ys[j][0] >> l.shift, xs[i][1] >> l.shift, ys[j][1] >> l.shift); if (st == 1) return 1; if (st) some = true; else all = false; }
        return !some ? 0 : all ? 2 : 1;
    }
};

// 가로로 이웃한 칸 네 개를 한꺼번에 판정한다. 범위 계산은 SSE 로, 비트 읽기는 줄마다 8바이트 한 번으로
#pragma warning(push)
#pragma warning(disable : 4324)   // __m128 정렬 때문에 채워지는 것뿐
struct Four
{
    const Grid& g; const Grid::Level& l; const unsigned char* bits; size_t rowBytes; __m128 step, dvx, hu, hv, lu, hu2, lv, hv2, wm, hm, w, h, iw, ih; float u, v, uy, vy, ux, vx; __m128i shift; bool ru, rv;
    Four(const Grid& grid, const Grid::Level& level, double u0, double v0, double dux, double duy, double dvx0, double dvy, double eu, double ev, double umin, double umax, double vmin, double vmax, bool repeatU, bool repeatV)
        : g(grid), l(level), bits(reinterpret_cast<const unsigned char*>(&grid.bits[level.any])), rowBytes(static_cast<size_t>(level.pitch) * 8), step(_mm_mul_ps(_mm_setr_ps(0, 1, 2, 3), _mm_set1_ps(static_cast<float>(dux)))), dvx(_mm_mul_ps(_mm_setr_ps(0, 1, 2, 3), _mm_set1_ps(static_cast<float>(dvx0)))),
          hu(_mm_set1_ps(static_cast<float>(eu))), hv(_mm_set1_ps(static_cast<float>(ev))), lu(_mm_set1_ps(static_cast<float>(umin))), hu2(_mm_set1_ps(static_cast<float>(umax))), lv(_mm_set1_ps(static_cast<float>(vmin))), hv2(_mm_set1_ps(static_cast<float>(vmax))),
          wm(_mm_set1_ps(static_cast<float>(grid.w - 1))), hm(_mm_set1_ps(static_cast<float>(grid.h - 1))), w(_mm_set1_ps(static_cast<float>(grid.w))), h(_mm_set1_ps(static_cast<float>(grid.h))), iw(_mm_set1_ps(1.0f / static_cast<float>(grid.w))), ih(_mm_set1_ps(1.0f / static_cast<float>(grid.h))),
          u(static_cast<float>(u0)), v(static_cast<float>(v0)), uy(static_cast<float>(duy)), vy(static_cast<float>(dvy)), ux(static_cast<float>(dux)), vx(static_cast<float>(dvx0)), shift(_mm_cvtsi32_si128(level.shift)), ru(repeatU), rv(repeatV) {}
    // 칸 (k..k+3, y). 돌려주는 값: 그려야 하는 칸 비트. slow: 되감는 자리에 걸쳐 따로 봐야 하는 칸
    uint64_t Row(int k, int y, int& slow) const
    {
        const float fk = static_cast<float>(k), fy = static_cast<float>(y); __m128 cu = _mm_add_ps(_mm_set1_ps(u + ux * fk + uy * fy), step), cv = _mm_add_ps(_mm_set1_ps(v + vx * fk + vy * fy), dvx);
        __m128 x0 = _mm_max_ps(_mm_sub_ps(cu, hu), lu), x1 = _mm_min_ps(_mm_add_ps(cu, hu), hu2), y0 = _mm_max_ps(_mm_sub_ps(cv, hv), lv), y1 = _mm_min_ps(_mm_add_ps(cv, hv), hv2);
        int live = _mm_movemask_ps(_mm_and_ps(_mm_cmple_ps(x0, x1), _mm_cmple_ps(y0, y1))); if (!live) return 0; const __m128 zero = _mm_setzero_ps();
        if (ru) { __m128 t = _mm_mul_ps(_mm_floor_ps(_mm_mul_ps(x0, iw)), w); x0 = _mm_sub_ps(x0, t); x1 = _mm_sub_ps(x1, t); slow |= _mm_movemask_ps(_mm_or_ps(_mm_cmpgt_ps(x1, wm), _mm_cmplt_ps(x0, zero))); }
        if (rv) { __m128 t = _mm_mul_ps(_mm_floor_ps(_mm_mul_ps(y0, ih)), h); y0 = _mm_sub_ps(y0, t); y1 = _mm_sub_ps(y1, t); slow |= _mm_movemask_ps(_mm_or_ps(_mm_cmpgt_ps(y1, hm), _mm_cmplt_ps(y0, zero))); }
        slow &= live; live &= ~slow; if (!live) return 0;
        alignas(16) int c0[4], c1[4], r0[4], r1[4];
        _mm_store_si128(reinterpret_cast<__m128i*>(c0), _mm_srl_epi32(_mm_cvttps_epi32(_mm_min_ps(_mm_max_ps(x0, zero), wm)), shift)); _mm_store_si128(reinterpret_cast<__m128i*>(c1), _mm_srl_epi32(_mm_cvttps_epi32(_mm_min_ps(_mm_max_ps(x1, zero), wm)), shift));
        _mm_store_si128(reinterpret_cast<__m128i*>(r0), _mm_srl_epi32(_mm_cvttps_epi32(_mm_min_ps(_mm_max_ps(y0, zero), hm)), shift)); _mm_store_si128(reinterpret_cast<__m128i*>(r1), _mm_srl_epi32(_mm_cvttps_epi32(_mm_min_ps(_mm_max_ps(y1, zero), hm)), shift));
        uint64_t out = 0;
        for (int i = 0; i < 4; i++) if ((live >> i) & 1)
        {
            const int n = c1[i] - c0[i] + 1; if (n > 56) { slow |= 1 << i; continue; } const unsigned char* p = bits + static_cast<size_t>(r0[i]) * rowBytes + (c0[i] >> 3); uint64_t o = 0;
            for (int q = r1[i] - r0[i]; q >= 0; q--, p += rowBytes) { uint64_t t; std::memcpy(&t, p, 8); o |= t; }
            if ((o >> (c0[i] & 7)) & ((1ull << n) - 1)) out |= 1ull << i;
        }
        return out;
    }
};
#pragma warning(pop)

// 화면 -> 텍스처 좌표(일차식). u(p) = u0 + ux * (px - x0) + uy * (py - y0), 단위는 텍셀. sx, sy = 네 정점의 화면 자리, tu, tv = 그 텍스처 좌표
struct Affine
{
    double x0, y0, u0, v0, ux, uy, vx, vy, umin, umax, vmin, vmax, fx0, fx1, fy0, fy1, reach, sx[4], sy[4], tu[4], tv[4]; int left, top, width, height;
    double U(double x, double y) const { return u0 + ux * (x - x0) + uy * (y - y0); }
    double V(double x, double y) const { return v0 + vx * (x - x0) + vy * (y - y0); }
    // 그려질 수 있는 화면 자리(정점을 감싸는 상자에 여유를 더해 화면과 겹친 것). 비면 false
    bool Seen(double pad, double& l, double& t, double& r, double& b) const { l = std::max<double>(left, fx0 - pad); t = std::max<double>(top, fy0 - pad); r = std::min<double>(left + width, fx1 + pad); b = std::min<double>(top + height, fy1 + pad); return l < r && t < b; }
};
// 정점 자리와 텍스처 좌표로 일차식을 만든다. 텍스처 축에 나란한 사각형이 아니면 false
inline bool Solve(Affine& m)
{
    for (int i = 0; i < 4; i++) if (!(std::fabs(m.sx[i]) <= 1e6) || !(std::fabs(m.sy[i]) <= 1e6)) return false;
    // 세 정점으로 화면 -> 텍스처 좌표(평면)를 만들고 넷째가 그 위에 있는지
    const double ax = m.sx[1] - m.sx[0], ay = m.sy[1] - m.sy[0], bx = m.sx[2] - m.sx[0], by = m.sy[2] - m.sy[0], det = ax * by - ay * bx; if (std::fabs(det) < 1e-3) return false;
    const double du1 = m.tu[1] - m.tu[0], du2 = m.tu[2] - m.tu[0], dv1 = m.tv[1] - m.tv[0], dv2 = m.tv[2] - m.tv[0];
    m.x0 = m.sx[0]; m.y0 = m.sy[0]; m.ux = (du1 * by - du2 * ay) / det; m.uy = (du2 * ax - du1 * bx) / det; m.vx = (dv1 * by - dv2 * ay) / det; m.vy = (dv2 * ax - dv1 * bx) / det; m.u0 = m.tu[0]; m.v0 = m.tv[0];
    const double bend = std::max(std::fabs(m.U(m.sx[3], m.sy[3]) - m.tu[3]), std::fabs(m.V(m.sx[3], m.sy[3]) - m.tv[3])); if (!(bend <= 0.25)) return false;   // 넷째 정점이 어긋난 만큼은 읽는 범위에 더한다
    m.umin = std::min({ m.tu[0], m.tu[1], m.tu[2], m.tu[3] }); m.umax = std::max({ m.tu[0], m.tu[1], m.tu[2], m.tu[3] }); m.vmin = std::min({ m.tv[0], m.tv[1], m.tv[2], m.tv[3] }); m.vmax = std::max({ m.tv[0], m.tv[1], m.tv[2], m.tv[3] });
    // 네 정점이 텍스처 좌표의 축에 나란한 사각형의 모서리일 때만(그래야 "좌표 범위 밖 = 그림 밖"이 성립한다)
    for (int i = 0; i < 4; i++) if (std::min(std::fabs(m.tu[i] - m.umin), std::fabs(m.tu[i] - m.umax)) > 0.01 || std::min(std::fabs(m.tv[i] - m.vmin), std::fabs(m.tv[i] - m.vmax)) > 0.01) return false;
    const double farthest = std::max({ std::fabs(m.umin), std::fabs(m.umax), std::fabs(m.vmin), std::fabs(m.vmax) }); if (farthest > 4e6) return false;   // 좌표가 너무 크면 float 로 텍셀을 가릴 수 없다
    m.reach = 1.01 + bend + farthest * 1e-6;   // 한 픽셀이 읽을 수 있는 범위: 겹선형 1텍셀. 반복 무늬로 좌표가 커지면 float 오차도 커진다
    m.fx0 = std::min({ m.sx[0], m.sx[1], m.sx[2], m.sx[3] }); m.fx1 = std::max({ m.sx[0], m.sx[1], m.sx[2], m.sx[3] }); m.fy0 = std::min({ m.sy[0], m.sy[1], m.sy[2], m.sy[3] }); m.fy1 = std::max({ m.sy[0], m.sy[1], m.sy[2], m.sy[3] });
    return true;
}
// 세워 둔 계획 하나. 새 자리의 텍스처 좌표와 계획 때 좌표의 차이도 일차식이라, 새로 그려질 상자의 네 모서리에서 여유 안이면 그려질 모든 픽셀에서 여유 안이다
struct Sheet
{
    bool set = false; double slackU = 0, slackV = 0; Affine map; bool ru = false, rv = false; std::vector<Rect> out; int64_t area = 0, whole = 0; uint32_t version = 0;
    bool Fits(const Affine& m, double err, bool u, bool v) const
    {
        if (!set || u != ru || v != rv || m.left != map.left || m.top != map.top || m.width != map.width || m.height != map.height || m.umin != map.umin || m.umax != map.umax || m.vmin != map.vmin || m.vmax != map.vmax) return false;
        const double needU = (std::fabs(m.ux) + std::fabs(m.uy)) * (0.01 + err) + 0.01, needV = (std::fabs(m.vx) + std::fabs(m.vy)) * (0.01 + err) + 0.01;
        double x[2], y[2]; if (!m.Seen(1 + err, x[0], y[0], x[1], y[1])) return false;
        for (int i = 0; i < 4; i++) if (std::fabs(m.U(x[i & 1], y[i >> 1]) - map.U(x[i & 1], y[i >> 1])) + needU > slackU || std::fabs(m.V(x[i & 1], y[i >> 1]) - map.V(x[i & 1], y[i >> 1])) + needV > slackV) return false;
        return true;
    }
};
// a 가 그려질 상자 안에서 두 좌표식이 화면 픽셀로 얼마나 다른지(가장 큰 모서리)
inline double Apart(const Affine& a, const Affine& b)
{
    double x[2], y[2], d = 0; if (!a.Seen(1, x[0], y[0], x[1], y[1])) return 1e9; const double p = std::max(1e-12, std::fabs(a.ux) + std::fabs(a.uy)), q = std::max(1e-12, std::fabs(a.vx) + std::fabs(a.vy));
    for (int i = 0; i < 4; i++) d = std::max(d, std::max(std::fabs(a.U(x[i & 1], y[i >> 1]) - b.U(x[i & 1], y[i >> 1])) / p, std::fabs(a.V(x[i & 1], y[i >> 1]) - b.V(x[i & 1], y[i >> 1])) / q)); return d;
}
// 지난 두 프레임의 정점 움직임을 한 번 더 이어 본 자리. 어디까지나 짐작이고, 쓸 때 실제 자리로 Fits 를 확인한다
inline bool Ahead(const Affine& now, const Affine& before, Affine& m)
{
    m = now; for (int i = 0; i < 4; i++) { if (now.tu[i] != before.tu[i] || now.tv[i] != before.tv[i]) return false; m.sx[i] = 2 * now.sx[i] - before.sx[i]; m.sy[i] = 2 * now.sy[i] - before.sy[i]; } return Solve(m);
}

struct Plan
{
    int cell = 64;              // 화면 칸(px)
    int64_t merge = 24000;      // 사각형 하나를 더 부르는 비용을 픽셀로 친 값
    double err = 0;             // 정점 위치 오차 한계(픽셀). GPU 는 32비트 소수로 변환하므로 세계 좌표가 크면 0.1 픽셀을 넘는다
    double fine = 3;            // 범위 하나를 표의 칸 몇 개로 볼지(클수록 정밀하고 느리다)
    double margin = 0;          // 다음 프레임들에서 다시 쓰려고 더 두는 여유(픽셀)
    double slackU = 0, slackV = 0;
    int most = 32;              // 그리기 하나에 허용하는 사각형 수. 넘으면 merge 를 키워 다시 합친다
    std::vector<Rect> out; int64_t area = 0, whole = 0;

    static int64_t Area(const Rect& r) { return static_cast<int64_t>(r.r - r.l) * (r.b - r.t); }

    // 화면 vw x vh 에서 사각형(정점 4개) 하나를 그릴 때 필요한 가위 사각형. false = 통째로 그려야 함
    bool Quad(const Vertex* q, int left, int top, int vw, int vh, const Grid& g, bool repeatU = false, bool repeatV = false) { Affine m; return Map(q, left, top, vw, vh, g, m) && Build(m, g, repeatU, repeatV); }
    static bool Map(const Vertex* q, int left, int top, int vw, int vh, const Grid& g, Affine& m)
    {
        if (vw <= 0 || vh <= 0 || g.bits.empty()) return false; m.left = left; m.top = top; m.width = vw; m.height = vh;
        for (int i = 0; i < 4; i++)
        {
            if (!(q[i].w > 1e-6f) || !std::isfinite(q[i].x) || !std::isfinite(q[i].y) || !std::isfinite(q[i].u) || !std::isfinite(q[i].v)) return false;
            if (std::fabs(q[i].w - q[0].w) > 1e-5f * std::fabs(q[0].w)) return false;   // 원근이 있으면 텍스처 좌표가 화면에서 직선이 아니다
            m.sx[i] = left + (q[i].x / static_cast<double>(q[i].w) * 0.5 + 0.5) * vw; m.sy[i] = top + (0.5 - q[i].y / static_cast<double>(q[i].w) * 0.5) * vh; m.tu[i] = q[i].u * static_cast<double>(g.w); m.tv[i] = q[i].v * static_cast<double>(g.h);
        }
        return Solve(m);
    }
    bool Build(const Affine& m, const Grid& g, bool repeatU, bool repeatV)
    {
        out.clear(); area = whole = 0; const int vx = m.left, vy = m.top, vw = m.width, vh = m.height; const double u0 = m.u0, v0 = m.v0, ux = m.ux, uy = m.uy, vxx = m.vx, vyy = m.vy, umin = m.umin, umax = m.umax, vmin = m.vmin, vmax = m.vmax, reach = m.reach, fx0 = m.fx0, fx1 = m.fx1, fy0 = m.fy0, fy1 = m.fy1;
        slackU = (std::fabs(ux) + std::fabs(uy)) * (0.01 + err + margin) + 0.01; slackV = (std::fabs(vxx) + std::fabs(vyy)) * (0.01 + err + margin) + 0.01;   // 정점 1/256 px 맞춤과 위치 오차, 다시 쓸 여유
        // 텍스처 좌표로 slack 만큼 커진 사각형이 화면에서 차지할 수 있는 만큼 칸 범위를 넓힌다
        const double jac = std::max(1e-12, std::fabs(ux * vyy - uy * vxx)), px = 1 + err + (margin > 0 ? (std::fabs(vyy) * slackU + std::fabs(uy) * slackV) / jac : 0), py = 1 + err + (margin > 0 ? (std::fabs(vxx) * slackU + std::fabs(ux) * slackV) / jac : 0);
        if (px > 4096 || py > 4096) return false;
        int cx0 = std::max(0, static_cast<int>(std::floor((fx0 - px - vx) / cell))), cy0 = std::max(0, static_cast<int>(std::floor((fy0 - py - vy) / cell)));
        int cx1 = std::min((vw - 1) / cell, static_cast<int>(std::floor((fx1 + px - vx) / cell))), cy1 = std::min((vh - 1) / cell, static_cast<int>(std::floor((fy1 + py - vy) / cell)));
        if (cx1 < cx0 || cy1 < cy0) return true;   // 화면 밖: 아무것도 안 그린다
        int cols = cx1 - cx0 + 1; if (cols > 64) return false;
        // 칸 하나 안의 픽셀 중심들이 읽는 텍스처 범위의 절반 폭
        double half = (cell - 1) * 0.5, eu = (std::fabs(ux) + std::fabs(uy)) * half + reach + slackU, ev = (std::fabs(vxx) + std::fabs(vyy)) * half + reach + slackV;
        // 큰 칸(4x4) 하나로 먼저 보고, 비었으면 안의 열여섯 칸을 한꺼번에 건너뛴다. 대부분이 빈 자리라 여기서 거의 끝난다
        auto test = [&](int lv, double kx, double ky, double hu, double hv)
        {
            double dx = vx + (cx0 + kx) * cell - m.x0, dy = vy + (cy0 + ky) * cell - m.y0;
            double u = u0 + ux * dx + uy * dy, v = v0 + vxx * dx + vyy * dy;
            double x0 = u - 0.5 - hu, x1 = u - 0.5 + hu, y0 = v - 0.5 - hv, y1 = v - 0.5 + hv;   // 텍셀 중심은 +0.5: 좌표 u 는 텍셀 u-0.5 근처를 읽는다
            if (x1 < umin - 0.5 - reach - slackU || x0 > umax - 0.5 + reach + slackU || y1 < vmin - 0.5 - reach - slackV || y0 > vmax - 0.5 + reach + slackV) return 0;   // 사각형 밖
            x0 = std::max(x0, umin - 0.5 - reach - slackU); x1 = std::min(x1, umax - 0.5 + reach + slackU); y0 = std::max(y0, vmin - 0.5 - reach - slackV); y1 = std::min(y1, vmax - 0.5 + reach + slackV);
            return g.StateTexels(lv, x0, y0, x1, y1, repeatU, repeatV);
        };
        const double bigHalf = (cell * 4 - 1) * 0.5, bu = (std::fabs(ux) + std::fabs(uy)) * bigHalf + reach + slackU, bv = (std::fabs(vxx) + std::fabs(vyy)) * bigHalf + reach + slackV;
        const int height = cy1 - cy0 + 1; if (height > 64) return false;
        const int lvBig = g.Pick(2 * std::max(bu, bv), fine), lvFine = g.Pick(2 * std::max(eu, ev), fine);
        const Four f4(g, g.level[lvFine], u0 + ux * (vx + (cx0 + 0.5) * cell - m.x0) + uy * (vy + (cy0 + 0.5) * cell - m.y0) - 0.5, v0 + vxx * (vx + (cx0 + 0.5) * cell - m.x0) + vyy * (vy + (cy0 + 0.5) * cell - m.y0) - 0.5, ux * cell, uy * cell, vxx * cell, vyy * cell, eu, ev, umin - 0.5 - reach - slackU, umax - 0.5 + reach + slackU, vmin - 0.5 - reach - slackV, vmax - 0.5 + reach + slackV, repeatU, repeatV);
        uint64_t rows[68] = {}; const uint64_t full = cols == 64 ? ~0ull : (1ull << cols) - 1;
        for (int y = 0; y < height; y += 4) for (int k = 0; k < cols; k += 4)
        {
            int st = test(lvBig, k + 2.0, y + 2.0, bu, bv); if (!st) continue;
            if (st == 2) { const uint64_t on = (15ull << k) & full; for (int j = 0; j < 4; j++) rows[y + j] |= on; continue; }
            for (int j = 0; j < 4 && y + j < height; j++)
            {
                int slow = 0; uint64_t on = f4.Row(k, y + j, slow);
                for (int i = 0; slow; i++, slow >>= 1) if ((slow & 1) && test(lvFine, k + i + 0.5, y + j + 0.5, eu, ev)) on |= 1ull << i;
                rows[y + j] |= (on << k) & full;
            }
        }
        for (int y = 0; y < height; y++) { const uint64_t on = rows[y]; rows[y] = (on | ((on << 1) & (on >> 1)) | ((on << 1) & (on >> 2)) | ((on << 2) & (on >> 1))) & full; }   // 한두 칸 틈은 메운다
        if (!Cover(rows, cols, height)) return false; for (auto& o : out) o = { vx + (cx0 + o.l) * cell, vy + (cy0 + o.t) * cell, vx + std::min(vw, (cx0 + o.r) * cell), vy + std::min(vh, (cy0 + o.b) * cell) };
        whole = static_cast<int64_t>(std::max(0.0, std::min<double>(vx + vw, fx1) - std::max<double>(vx, fx0))) * static_cast<int64_t>(std::max(0.0, std::min<double>(vy + vh, fy1) - std::max<double>(vy, fy0)));
        for (auto& r : out) area += Area(r);
        return true;
    }

    // 켜진 칸을 서로 겹치지 않는 사각형으로 덮는다. 줄마다 한 번만 훑으며, 바로 위에서 이어지는 사각형에 붙였을 때
    // 헛칠하는 칸이 limit 이하면 붙인다. 다른 사각형과 겹치면 붙이지 않는다(두 번 칠하면 화면이 달라진다)
    struct Piece { int l, r, t, b, used; };
    static uint64_t Bits(int l, int r) { return (r - l >= 64 ? ~0ull : (1ull << (r - l)) - 1) << l; }
    static int Low(uint64_t m) { int n = 0; if (!(m & 0xffffffff)) { n += 32; m >>= 32; } if (!(m & 0xffff)) { n += 16; m >>= 16; } if (!(m & 0xff)) { n += 8; m >>= 8; } if (!(m & 15)) { n += 4; m >>= 4; } if (!(m & 3)) { n += 2; m >>= 2; } return n + !(m & 1); }
    void Keep(Sheet& k, const Affine& m, bool repeatU, bool repeatV) { k.set = true; k.map = m; k.slackU = slackU; k.slackV = slackV; k.ru = repeatU; k.rv = repeatV; k.out = out; k.area = area; k.whole = whole; }
    bool Cover(const uint64_t* rows, int cols, int height)
    {
        int limit = static_cast<int>(merge / (static_cast<int64_t>(cell) * cell));
        for (int round = 0;; round++, limit = limit > 0 ? limit * 3 : 2)
        {
            pieces.clear(); uint64_t taken[64] = {}; size_t open = 0; bool over = false;   // pieces[open..]: 바로 윗줄에서 끝난 것이 섞여 있는 구간
            for (int y = 0; y < height && !over; y++)
            {
                uint64_t left = rows[y]; size_t end = pieces.size();
                while (left)
                {
                    int l = Low(left), r = l; while (r < cols && ((left >> r) & 1)) r++;
                    int best = -1, bestWaste = limit + 1, bl = 0, br = 0;
                    for (size_t i = open; i < end; i++)
                    {
                        auto& p = pieces[i]; if (p.b != y || l > p.r || r < p.l) continue;
                        int ul = std::min(l, p.l), ur = std::max(r, p.r), waste = (ur - ul) * (y + 1 - p.t) - p.used - (r - l); if (waste >= bestWaste) continue;
                        uint64_t want = Bits(ul, ur), have = Bits(p.l, p.r); bool clash = (want & taken[y]) != 0; if (want != have) for (int k = p.t; k < y && !clash; k++) clash = (want & ~have & taken[k]) != 0;
                        if (!clash) { best = static_cast<int>(i); bestWaste = waste; bl = ul; br = ur; }
                    }
                    if (best < 0) { pieces.push_back({ l, r, y, y + 1, r - l }); taken[y] |= Bits(l, r); left &= ~Bits(l, r); if (static_cast<int>(pieces.size()) > most) { over = true; break; } continue; }
                    auto& p = pieces[best]; uint64_t m = Bits(bl, br); for (int k = p.t; k <= y; k++) taken[k] |= m;
                    for (uint64_t q = left & m; q; q &= q - 1) p.used++;
                    p.l = bl; p.r = br; p.b = y + 1; left &= ~m;
                }
                while (open < pieces.size() && pieces[open].b != y + 1) open++;
            }
            if (!over) break; if (round == 1 || limit > cols * height) { Bands(rows, height); return true; }
        }
        out.clear(); for (auto& p : pieces) out.push_back({ p.l, p.t, p.r, p.b }); return true;
    }
    // 무늬가 너무 잘아 사각형이 most 개를 넘을 때: 줄을 most 개 이하의 띠로 묶고 띠마다 왼쪽 끝부터 오른쪽 끝까지. 항상 성공하고 겹치지 않는다
    static int High(uint64_t m) { int n = 0; if (m >> 32) { n += 32; m >>= 32; } if (m >> 16) { n += 16; m >>= 16; } if (m >> 8) { n += 8; m >>= 8; } if (m >> 4) { n += 4; m >>= 4; } if (m >> 2) { n += 2; m >>= 2; } return n + static_cast<int>(m >> 1); }
    void Bands(const uint64_t* rows, int height)
    {
        out.clear(); const int step = (height + most - 1) / most;
        for (int y = 0; y < height; y += step) { const int e = std::min(height, y + step); uint64_t m = 0; int t = e, b = y; for (int k = y; k < e; k++) if (rows[k]) { m |= rows[k]; t = std::min(t, k); b = k + 1; } if (m) out.push_back({ Low(m), t, High(m) + 1, b }); }
    }
    std::vector<Piece> pieces;
};
}
