#include <map>
#include <cstring>
// 필요한 칸만 그리기(cutdraw_core.h)의 단독 검증: 무작위 그림·무작위 사각형에서
//  1) 가위 사각형 밖으로 빠진 픽셀이 읽는 텍셀(겹선형 2x2, 밉이 있으면 그 범위)의 알파가 전부 0 인지  2) 사각형끼리 겹치지 않는지  3) 걸린 시간
#define NOMINMAX
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <random>
#include <vector>
#include "../../native/sfnative/cutdraw_core.h"
static double Now() { LARGE_INTEGER n, f; QueryPerformanceCounter(&n); QueryPerformanceFrequency(&f); return double(n.QuadPart) / double(f.QuadPart); }
// 재생 파일(기록한 사각형 + 실제 그림의 알파 표)로 시간만 잰다: cutcheck replay <파일> [칸] [합치기] [최대]
// 실제 입력 전수 확인: 뺀 픽셀마다 겹선형으로 읽는 텍셀 네 개가 정말 빈 칸(가장 잔 단계)에 있는지 본다
static int Verify(int argc, char** argv)
{
    FILE* f = nullptr; if (fopen_s(&f, argv[2], "rb") || !f) return 2; int n = 0; if (fread(&n, 4, 1, f) != 1) return 2; cut::Plan p; p.cell = argc > 3 ? atoi(argv[3]) : 96; p.merge = 24000; p.most = 32; const int W = 2560, H = 1600;
    std::map<int, cut::Grid> grids; long long looked = 0, bad = 0; std::vector<uint8_t> in(size_t(W) * H); int shown = 0;
    for (int i = 0; i < n; i++)
    {
        int h[8]; float v[24]; if (fread(h, 32, 1, f) != 1 || fread(v, 96, 1, f) != 1) return 2; auto& g = grids[h[7]]; if (!g.count) { std::vector<uint32_t> any(size_t(h[3]) * h[4]); if (fread(any.data(), 4, any.size(), f) != any.size()) return 2; g.Build(h[0], h[1], h[2], any.data()); }
        cut::Vertex q[4]; for (int k = 0; k < 4; k++) q[k] = { v[k * 6], v[k * 6 + 1], v[k * 6 + 2], v[k * 6 + 3], v[k * 6 + 4], v[k * 6 + 5] };
        if (!p.Quad(q, 0, 0, W, H, g, h[5] != 0, h[6] != 0)) continue; std::fill(in.begin(), in.end(), uint8_t(0)); for (auto& o : p.out) for (int y = o.t; y < o.b; y++) memset(&in[size_t(y) * W + o.l], 1, size_t(o.r - o.l));
        double sx[4], sy[4], u[4], w[4]; for (int k = 0; k < 4; k++) { sx[k] = (q[k].x / double(q[k].w) * 0.5 + 0.5) * W; sy[k] = (0.5 - q[k].y / double(q[k].w) * 0.5) * H; u[k] = q[k].u * double(g.w); w[k] = q[k].v * double(g.h); }
        double ax = sx[1] - sx[0], ay = sy[1] - sy[0], bx = sx[2] - sx[0], by = sy[2] - sy[0], det = ax * by - ay * bx, ux = ((u[1] - u[0]) * by - (u[2] - u[0]) * ay) / det, uy = ((u[2] - u[0]) * ax - (u[1] - u[0]) * bx) / det, vx = ((w[1] - w[0]) * by - (w[2] - w[0]) * ay) / det, vy = ((w[2] - w[0]) * ax - (w[1] - w[0]) * bx) / det;
        double u0 = *std::min_element(u, u + 4), u1 = *std::max_element(u, u + 4), v0 = *std::min_element(w, w + 4), v1 = *std::max_element(w, w + 4); auto& l = g.level[0]; long long here = 0; int fx = -1, fy = -1;
        auto at = [&](int x, int m, bool rep) { return rep ? ((x % m) + m) % m : std::min(m - 1, std::max(0, x)); };
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
        {
            if (in[size_t(y) * W + x]) continue; double dx = x + 0.5 - sx[0], dy = y + 0.5 - sy[0], uu = u[0] + ux * dx + uy * dy, vv = w[0] + vx * dx + vy * dy; if (uu < u0 || uu > u1 || vv < v0 || vv > v1) continue; looked++;
            int tx = int(std::floor(uu - 0.5)), ty = int(std::floor(vv - 0.5)); bool hit = false; for (int b = 0; b < 2; b++) for (int a = 0; a < 2; a++) { int cx = at(tx + a, g.w, h[5] != 0) >> l.shift, cy = at(ty + b, g.h, h[6] != 0) >> l.shift; hit |= ((g.bits[l.any + size_t(cy) * l.pitch + (cx >> 6)] >> (cx & 63)) & 1) != 0; }
            if (hit) { here++; fx = x; fy = y; }
        }
        bad += here; if (here && shown++ < 12) printf("사각형 %d: %dx%d 잘못 %lld (예 %d,%d) ux %.3f uy %.3f vx %.3f vy %.3f 반복 %d%d\n", i, h[0], h[1], here, fx, fy, ux, uy, vx, vy, h[5], h[6]);
    }
    fclose(f); printf("%s: 사각형 %d, 뺀 픽셀 %lld 확인, 빈 칸이 아닌 것 %lld\n", argv[2], n, looked, bad); return bad ? 1 : 0;
}
// 작게 줄여 그린 점무늬: 한 픽셀이 텍셀 여러 개를 건너뛰므로 위치가 조금만 어긋나도 다른 텍셀을 읽는다. noerr 를 주면 오차 여유를 빼고 돌린다(검사기가 잡아내는지 확인용)
static int Shrunk(unsigned seed, int count, bool noerr)
{
    std::mt19937 r(seed); auto U = [&](double a, double b) { return std::uniform_real_distribution<double>(a, b)(r); }; auto I = [&](int a, int b) { return std::uniform_int_distribution<int>(a, b)(r); };
    const int W = 2560, H = 1600; long long wrong = 0, removed = 0; int quads = 0, badQuads = 0, reused = 0, guessed = 0;
    for (int n = 0; n < count; n++)
    {
        const int w = I(600, 4000), h = I(600, 4000), sft = I(1, 2), gw = ((w - 1) >> sft) + 1, gh = ((h - 1) >> sft) + 1, wd = (gw + 31) / 32; std::vector<uint8_t> a(size_t(w) * h, 0); std::vector<uint32_t> any(size_t(wd) * gh, 0);
        // 가장자리가 곧은 덩어리: 칸 경계가 알파 경계에 딱 걸리는 일이 많다
        for (int k = I(2, 30); k--;) { int x = I(0, w - 1), y = I(0, h - 1), ww = I(1, w / 3), hh = I(1, h / 3); for (int yy = y; yy < std::min(h, y + hh); yy++) memset(&a[size_t(yy) * w + x], 1, size_t(std::min(w, x + ww) - x)); }
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (a[size_t(y) * w + x]) any[size_t(y >> sft) * wd + (x >> sft) / 32] |= 1u << ((x >> sft) & 31);
        cut::Grid g; g.Build(w, h, sft, any.data());
        for (int m = 0; m < 40; m++)
        {
            const double scale = std::exp(U(std::log(0.08), std::log(1.2))), th = I(0, 1) ? U(0, 6.2832) : I(0, 3) * 1.57079632679, ox = U(0, W), oy = U(0, H), err = U(0.02, 0.5); cut::Vertex q[4]; double px[4], py[4], jx = I(0, 1) ? err : -err, jy = I(0, 1) ? err : -err;
            auto place = [&](double cx, double cy, double sc, double a0) { for (int i = 0; i < 4; i++) { double lx = ((i >> 1) - 0.5) * w * sc, ly = ((i & 1) - 0.5) * h * sc; px[i] = cx + lx * std::cos(a0) - ly * std::sin(a0); py[i] = cy + lx * std::sin(a0) + ly * std::cos(a0); q[i] = { float(px[i] / W * 2 - 1), float(1 - py[i] / H * 2), 0, 1, float(i >> 1), float(i & 1) }; px[i] += jx; py[i] += jy; } };
            place(ox, oy, scale, th);
            cut::Plan p; p.cell = 32 * I(1, 4); p.merge = 0; p.most = 64; p.err = noerr ? 0 : err; const bool again = I(0, 1) == 1; p.margin = again ? U(0.5, 24) : 0; cut::Affine map; if (!cut::Plan::Map(q, 0, 0, W, H, g, map) || !p.Build(map, g, false, false)) continue; quads++;
            if (again && I(0, 1))   // 두 프레임의 움직임을 이어 짐작한 계획
            {
                const double sizeT = scale * std::max(w, h), mx = U(-60, 60), my = U(-60, 60), tr = U(-60, 60) / sizeT, gs = 1 + U(-40, 40) / sizeT, d = p.margin * U(0, 1); cut::Affine second, third; cut::Sheet kept;
                place(ox + mx, oy + my, scale * gs, th + tr); if (!cut::Plan::Map(q, 0, 0, W, H, g, second) || !cut::Ahead(second, map, third) || !p.Build(third, g, false, false)) continue; p.Keep(kept, third, false, false);
                place(ox + 2 * mx + U(-d, d), oy + 2 * my + U(-d, d), scale * (2 * gs - 1) + U(-d, d) * scale / sizeT, th + 2 * tr + U(-d, d) / sizeT); if (!cut::Plan::Map(q, 0, 0, W, H, g, map) || !kept.Fits(map, p.err, false, false)) continue; guessed++; p.out = kept.out;
            }
            else if (again) { cut::Sheet kept; p.Keep(kept, map, false, false); const double d = p.margin; place(ox + U(-d, d), oy + U(-d, d), scale * (1 + U(-d, d) / (scale * std::max(w, h))), th + U(-d, d) / (scale * std::max(w, h))); if (!cut::Plan::Map(q, 0, 0, W, H, g, map) || !kept.Fits(map, p.err, false, false)) continue; reused++; p.out = kept.out; } long long here = 0;
            const int x0 = std::max(0, int(*std::min_element(px, px + 4)) - 1), x1 = std::min(W, int(*std::max_element(px, px + 4)) + 2), y0 = std::max(0, int(*std::min_element(py, py + 4)) - 1), y1 = std::min(H, int(*std::max_element(py, py + 4)) + 2); if (x1 <= x0 || y1 <= y0) continue;
            std::vector<uint8_t> in(size_t(x1 - x0) * (y1 - y0), 0); for (auto& o : p.out) for (int y = std::max(y0, o.t); y < std::min(y1, o.b); y++) for (int x = std::max(x0, o.l); x < std::min(x1, o.r); x++) in[size_t(y - y0) * (x1 - x0) + (x - x0)] = 1;
            const double ax = px[2] - px[0], ay = py[2] - py[0], bx = px[1] - px[0], by = py[1] - py[0], det = ax * by - ay * bx;
            for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++)
            {
                if (in[size_t(y - y0) * (x1 - x0) + (x - x0)]) continue; double dx = x + 0.5 - px[0], dy = y + 0.5 - py[0], uu = (dx * by - dy * bx) / det, vv = (dy * ax - dx * ay) / det; if (uu < 0 || vv < 0 || uu > 1 || vv > 1) continue; removed++;
                int tx = int(std::floor(uu * w - 0.5)), ty = int(std::floor(vv * h - 0.5)); for (int k = 0; k < 4; k++) { int cx = std::min(w - 1, std::max(0, tx + (k & 1))), cy = std::min(h - 1, std::max(0, ty + (k >> 1))); if (a[size_t(cy) * w + cx]) { here++; break; } }
            }
            wrong += here; if (here) badQuads++;
        }
    }
    printf("줄인 그림 seed %u%s: 사각형 %d, 뺀 픽셀 %lld, 잘못 뺀 픽셀 %lld (사각형 %d개), 움직인 뒤 다시 쓴 것 %d, 짐작해 둔 것 %d\n", seed, noerr ? " (여유 없이)" : "", quads, removed, wrong, badQuads, reused, guessed); return wrong ? 1 : 0;
}
static int Replay(int argc, char** argv)
{
    FILE* f = nullptr; if (fopen_s(&f, argv[2], "rb") || !f) return 2; int n = 0; if (fread(&n, 4, 1, f) != 1) return 2; cut::Plan p; p.cell = argc > 3 ? atoi(argv[3]) : 64; p.merge = argc > 4 ? atoi(argv[4]) : 24000; p.most = argc > 5 ? atoi(argv[5]) : 32; if (argc > 6) p.fine = atof(argv[6]);
    double build = 0, total = 0, worst = 0, area = 0, all = 0; size_t rects = 0; int no = 0;
    for (int i = 0; i < n; i++)
    {
        int h[8]; float v[24]; if (fread(h, 32, 1, f) != 1 || fread(v, 96, 1, f) != 1) return 2; static std::map<int, cut::Grid> grids; auto& g = grids[h[7]]; if (!g.count) { std::vector<uint32_t> any(size_t(h[3]) * h[4]); if (fread(any.data(), 4, any.size(), f) != any.size()) return 2; double tb = Now(); g.Build(h[0], h[1], h[2], any.data()); build = std::max(build, (Now() - tb) * 1e6); }
        cut::Vertex q[4]; for (int k = 0; k < 4; k++) q[k] = { v[k * 6], v[k * 6 + 1], v[k * 6 + 2], v[k * 6 + 3], v[k * 6 + 4], v[k * 6 + 5] };
        bool ok = false; double t = Now(); for (int z = 0; z < 500; z++) ok = p.Quad(q, 0, 0, 2560, 1600, g, h[5] != 0, h[6] != 0); double us = (Now() - t) * 1e6 / 500; total += us; worst = std::max(worst, us); if (!ok) { no++; continue; } rects += p.out.size(); area += double(p.area); all += double(p.whole);
        if (argc > 7) printf("%d: %dx%d %.2fus 가위 %zu 면적 %.2f/%.2f화면\n", i, h[0], h[1], us, p.out.size(), p.area / 4096000.0, p.whole / 4096000.0);
    }
    fclose(f); printf("사각형 %d (통째 %d), 평균 %.2fus 최대 %.2f, 합 %.0fus, 가위 %zu, 면적 %.1f -> %.1f 화면, 표 만들기 최대 %.0fus\n", n, no, total / n, worst, total, rects, all / 4096000, area / 4096000, build); return 0;
}
// 덮기만 따로: 아무 비트 무늬와 극단 설정에서도 끝나는지, 켜진 칸을 정확히 한 번씩 덮는지 (예전에 한도가 넘쳐 끝나지 않은 적이 있다)
static int Stress(unsigned seed, int count)
{
    std::mt19937_64 r(seed); int64_t bad = 0, whole = 0; double worst = 0; static const int mosts[] = { 4, 16, 32, 64 }; static const int merges[] = { 0, 24000, 72000, 2000000000 };
    for (int n = 0; n < count; n++)
    {
        cut::Plan p; p.cell = 32 << (n % 3); p.most = mosts[r() % 4]; p.merge = merges[r() % 4]; int cols = 1 + int(r() % 64), h = 1 + int(r() % 64); uint64_t rows[68] = {}, full = cols >= 64 ? ~0ull : (1ull << cols) - 1; int kind = int(r() % 5);
        for (int y = 0; y < h; y++) rows[y] = full & (kind == 0 ? 0x5555555555555555ull << (y & 1) : kind == 1 ? r() : kind == 2 ? r() & r() & r() : kind == 3 ? ~0ull : (y & 1 ? 0 : 0x5555555555555555ull));
        double t = Now(); bool ok = p.Cover(rows, cols, h); worst = std::max(worst, (Now() - t) * 1e6); if (!ok) { whole++; continue; }
        if (int(p.out.size()) > p.most) bad++; uint64_t seen[68] = {};
        for (auto& q : p.out) for (int y = q.t; y < q.b; y++) for (int x = q.l; x < q.r; x++) { uint64_t m = 1ull << x; if (x >= cols || y >= h || (seen[y] & m)) bad++; seen[y] |= m; }
        for (int y = 0; y < h; y++) if (rows[y] & ~seen[y]) bad++;
    }
    printf("덮기 %d번: 틀림 %lld, 통째로 %lld, 최대 %.0fus\n", count, bad, whole, worst); return bad ? 1 : 0;
}

int main(int argc, char** argv)
{
    if (argc > 3 && !strcmp(argv[1], "shrunk")) return Shrunk(atoi(argv[2]), atoi(argv[3]), argc > 4);
    if (argc > 2 && !strcmp(argv[1], "verify")) return Verify(argc, argv);
    if (argc > 1 && !strcmp(argv[1], "stress")) return Stress(argc > 2 ? atoi(argv[2]) : 1, argc > 3 ? atoi(argv[3]) : 20000); if (argc > 2 && !strcmp(argv[1], "replay")) return Replay(argc, argv);
    unsigned seed = argc > 1 ? atoi(argv[1]) : 1; int rounds = argc > 2 ? atoi(argv[2]) : 300; std::mt19937 r(seed); auto U = [&](double a, double b) { return std::uniform_real_distribution<double>(a, b)(r); }; auto I = [&](int a, int b) { return std::uniform_int_distribution<int>(a, b)(r); };
    const int W = 1280, H = 800; long long wrong = 0, overlap = 0, pixels = 0, skipped = 0, needed = 0, kept = 0; int whole = 0; double us = 0, hot = 0, hotMax = 0; int hotRects = 0; int calls = 0; size_t rects = 0; int bad = -1;
    for (int k = 0; k < rounds; k++)
    {
        int w = I(16, 1500), h = I(16, 1500); std::vector<uint8_t> a(static_cast<size_t>(w) * h, 0); int kind = I(0, 5); if (kind == 5) { int n = I(20, 3000); for (int i = 0; i < n; i++) { int x = I(0, w - 1), y = I(0, h - 1), z = I(1, 6); for (int yy = y; yy < std::min(h, y + z); yy++) for (int xx = x; xx < std::min(w, x + z); xx++) a[yy * w + xx] = 50; } }
        if (kind == 0) for (int i = I(1, 6); i--;) { int x = I(0, w - 1), y = I(0, h - 1), ww = I(1, std::max(1, w / 4)), hh = I(1, std::max(1, h / 4)); for (int yy = y; yy < std::min(h, y + hh); yy++) for (int xx = x; xx < std::min(w, x + ww); xx++) a[yy * w + xx] = 255; }
        else if (kind == 1) for (int i = I(1, 40); i--;) a[I(0, h - 1) * w + I(0, w - 1)] = 1;
        else if (kind == 2) { int t = I(1, 4); for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (x < t || y < t || x >= w - t || y >= h - t) a[y * w + x] = 9; }
        else if (kind == 3) { int cx = I(0, w - 1), cy = I(0, h - 1); double rr = U(5, 400), t = U(1, 6); for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (std::fabs(std::hypot(x - cx, y - cy) - rr) < t) a[y * w + x] = 77; }
        cut::Grid g; int sft = I(1, 3), gw = ((w - 1) >> sft) + 1, gh = ((h - 1) >> sft) + 1, wd = (gw + 31) / 32; std::vector<uint32_t> any(size_t(wd) * gh, 0); for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (a[y * w + x]) any[size_t(y >> sft) * wd + (x >> sft) / 32] |= 1u << ((x >> sft) & 31); g.Build(w, h, sft, any.data());
        double scale = std::exp(U(std::log(0.1), std::log(8.0))), sy = scale * (I(0, 2) ? 1 : U(0.3, 3)), th = I(0, 2) ? U(0, 6.2832) : I(0, 3) * 1.57079632679, ox = U(-200, W + 200), oy = U(-200, H + 200); if (I(0, 1)) sy = -sy;
        double u0 = I(0, 3) ? 0 : U(0, 0.4), u1 = I(0, 3) ? 1 : U(0.6, 1), v0 = I(0, 3) ? 0 : U(0, 0.4), v1 = I(0, 3) ? 1 : U(0.6, 1); if (I(0, 2) == 0) { u0 = U(-3, 2); u1 = u0 + U(0.3, 6); v0 = U(-3, 2); v1 = v0 + U(0.3, 6); scale /= 3; sy /= 3; } double wq = I(0, 1) ? 1 : U(0.5, 20); cut::Vertex q[4]; int order[4][2] = { {0,0},{0,1},{1,0},{1,1} };
        for (int i = 0; i < 4; i++) { double lx = (order[i][0] - 0.5) * (u1 - u0) * w * scale, ly = (order[i][1] - 0.5) * (v1 - v0) * h * sy, px = ox + lx * std::cos(th) - ly * std::sin(th), py = oy + lx * std::sin(th) + ly * std::cos(th); q[i] = { float((px / W * 2 - 1) * wq), float((1 - py / H * 2) * wq), 0, float(wq), float(order[i][0] ? u1 : u0), float(order[i][1] ? v1 : v0) }; }
        cut::Plan p; p.cell = I(0, 1) ? 64 : 32; p.merge = I(0, 3) ? 24000 : 0; const double err = k % 3 ? U(0.02, 0.5) : 0; p.err = argc > 3 ? 0 : err; double t0 = Now(); bool ru = I(0, 2) == 0, rv = I(0, 2) == 0; bool ok = p.Quad(q, 0, 0, W, H, g, ru, rv); us += (Now() - t0) * 1e6; calls++; { double t1 = Now(); for (int z = 0; z < 200; z++) p.Quad(q, 0, 0, 2560, 1600, g, ru, rv); double k = (Now() - t1) * 1e6 / 200; hot += k; if (k > hotMax) { hotMax = k; hotRects = (int)p.out.size(); } p.Quad(q, 0, 0, W, H, g, ru, rv); } if (!ok) { whole++; continue; } rects += p.out.size();
        std::vector<uint8_t> in(W * H, 0); for (auto& c : p.out) for (int y = std::max(0, c.t); y < std::min(H, c.b); y++) for (int x = std::max(0, c.l); x < std::min(W, c.r); x++) if (in[y * W + x]++) overlap++;
        double px[4], py[4]; for (int i = 0; i < 4; i++) { px[i] = (q[i].x / double(q[i].w) * 0.5 + 0.5) * W; py[i] = (0.5 - q[i].y / double(q[i].w) * 0.5) * H; } { double jx = I(0, 1) ? err : -err, jy = I(0, 1) ? err : -err; for (int i = 0; i < 4; i++) { px[i] += jx; py[i] += jy; } }   // 실제 GPU 위치는 계산과 err 만큼 다를 수 있다
        double ax = px[2] - px[0], ay = py[2] - py[0], bx = px[1] - px[0], by = py[1] - py[0], det = ax * by - ay * bx;
        double fx = std::hypot((u1 - u0) * w * by / det, (v1 - v0) * h * ay / det), fy = std::hypot((u1 - u0) * w * bx / det, (v1 - v0) * h * ax / det), foot = std::max(fx, fy); int spread = 0; if (false) spread = 1 << std::min(0, int(std::ceil(std::log2(foot))));
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
        {
            double dx = x + 0.5 - px[0], dy = y + 0.5 - py[0], s = (dx * by - dy * bx) / det, t = (dy * ax - dx * ay) / det; const double e = 1e-4; if (s < -e || t < -e || s > 1 + e || t > 1 + e) continue; pixels++;
            double tu = (u0 + (u1 - u0) * s) * w - 0.5, tv = (v0 + (v1 - v0) * t) * h - 0.5; int iu = int(std::floor(tu)), iv = int(std::floor(tv)); bool any2 = false;
            for (int yy = iv - spread; yy <= iv + 1 + spread && !any2; yy++) for (int xx = iu - spread; xx <= iu + 1 + spread; xx++) if (a[(rv ? ((yy % h) + h) % h : std::min(h - 1, std::max(0, yy))) * w + (ru ? ((xx % w) + w) % w : std::min(w - 1, std::max(0, xx)))]) { any2 = true; break; }
            needed += any2; if (in[y * W + x]) kept++; else { skipped++; if (any2) { wrong++; if (bad < 0) bad = k; } }
        }
    }
    printf("seed %u: 사각형 %d (통째 %d), 픽셀 %lld, 뺀 픽셀 %lld (%.1f%%), 실제 필요 %.1f%%, 남긴 %.1f%%, 잘못 뺀 픽셀 %lld (처음 %d), 겹침 %lld, 평균 %.1fus(데운 뒤 %.2f, 최대 %.2f 가위 %d), 사각형당 가위 %.1f\n", seed, calls, whole, pixels, skipped, 100.0 * skipped / std::max(1ll, pixels), 100.0 * needed / std::max(1ll, pixels), 100.0 * kept / std::max(1ll, pixels), wrong, bad, overlap, us / calls, hot / calls, hotMax, hotRects, double(rects) / std::max(1, calls - whole));
    return wrong || overlap ? 1 : 0;
}
