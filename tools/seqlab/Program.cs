// 시간 복원 상한 분석. 입력: 게임에서 뜬 연속 프레임(원본 해상도 RGBA8, camRT).
// 낮은 해상도 표본은 원본 프레임의 해당 픽셀을 그대로 뽑는다(점 표본 = 흔들기 렌더에 가장 유리한 가정).
// "정답 선택" 방식은 원본을 보고 고르는 속임수이며, 어떤 실제 복원기도 넘을 수 없는 상한을 재려는 것이다.
using System.Globalization;
using System.IO.Compression;

if (args.Length > 0 && args[0] == "selftest") { foreach (var d in args.Skip(1)) Lab.SelfTest(d); return; }
var dirs = args.Length > 0 ? args : Directory.GetDirectories(@"E:\StutterFixWork\seqcap");
foreach (var dir in dirs) Lab.Run(dir);

static class Lab
{
    static int W, H;
    static int B = int.TryParse(Environment.GetEnvironmentVariable("SEQ_BLOCK"), out var b) ? b : 16;

    public static void Run(string dir)
    {
        var head = File.ReadLines(Path.Combine(dir, "meta.txt")).First().Split(' ');
        W = int.Parse(head[1]); H = int.Parse(head[2]);
        var times = File.ReadLines(Path.Combine(dir, "meta.txt")).Where(l => l.StartsWith("frame "))
            .Select(l => double.Parse(l.Split(' ')[3], CultureInfo.InvariantCulture)).ToArray();
        var allCams = File.ReadLines(Path.Combine(dir, "meta.txt")).Where(l => l.StartsWith("frame ")).Select(l =>
        {
            var part = l.Split('|').Select(q => q.Trim().Split(' ')).First(q => q[0] == "Camera");
            double F(int i) => double.Parse(part[i], CultureInfo.InvariantCulture);
            return (F(1), F(2), F(3), F(4));
        }).ToArray();
        var all = new byte[times.Length][];
        for (int i = 0; i < all.Length; i++) all[i] = File.ReadAllBytes(Path.Combine(dir, i.ToString("D3") + ".rgba"));
        Console.WriteLine($"=== {Path.GetFileName(dir.TrimEnd('/', '\\'))}  {W}x{H}  frames {all.Length}  step {1000 * (times[^1] - times[0]) / (times.Length - 1):F2}ms");
        foreach (int stride in new[] { 1, 3 })
        {
            var seq = Enumerable.Range(0, all.Length).Where(i => i % stride == 0).Select(i => all[i]).Take(24).ToArray();
            cams = Enumerable.Range(0, all.Length).Where(i => i % stride == 0).Select(i => allCams[i]).Take(24).ToArray();
            Analyze(dir, seq, stride);
        }
        WritePng(Path.Combine(dir, "gt.png"), all[all.Length - 1]);
    }

    // 정답을 아는 변환(이동·확대·회전)으로 앞 프레임을 만들어 움직임 추정이 찾아내는지 잰다.
    public static void SelfTest(string dir)
    {
        var head = File.ReadLines(Path.Combine(dir, "meta.txt")).First().Split(' ');
        W = int.Parse(head[1]); H = int.Parse(head[2]);
        var cur = File.ReadAllBytes(Path.Combine(dir, "030.rgba"));
        foreach (var (name, tx, ty, zoom, deg) in new[] { ("이동 7.3,3.6px", 7.3f, 3.6f, 1f, 0f), ("확대 1%", 0f, 0f, 1.01f, 0f),
            ("회전 0.6도", 0f, 0f, 1f, 0.6f), ("합침", 11.5f, -6.25f, 1.008f, 0.4f) })
        {
            // prev(q) = cur(T^-1 q) 이면 cur(p) = prev(T p)
            var prev = new byte[cur.Length];
            double rad = deg * Math.PI / 180; float cs = (float)Math.Cos(rad) * zoom, sn = (float)Math.Sin(rad) * zoom;
            float cx = W / 2f, cy = H / 2f, det = cs * cs + sn * sn;
            Parallel.For(0, H, y =>
            {
                var o = new float[3];
                for (int x = 0; x < W; x++)
                {
                    float qx = x - cx - tx, qy = y - cy - ty;
                    SampleBytes(cur, (cs * qx + sn * qy) / det + cx, (-sn * qx + cs * qy) / det + cy, o);
                    for (int c = 0; c < 3; c++) prev[(y * W + x) * 4 + c] = (byte)(o[c] + 0.5f);
                }
            });
            var mv = Motion(Luma(cur), Luma(prev));
            int bw = (W + B - 1) / B;
            double seW = 0, seT = 0, err = 0; long n = 0;
            var a = new float[3];
            for (int y = 64; y < H - 64; y += 3) for (int x = 64; x < W - 64; x += 3)
            {
                int q = 2 * ((y / B) * bw + x / B);
                float px = cs * (x - cx) - sn * (y - cy) + cx + tx, py = sn * (x - cx) + cs * (y - cy) + cy + ty;
                var g = new float[] { cur[(y * W + x) * 4], cur[(y * W + x) * 4 + 1], cur[(y * W + x) * 4 + 2] };
                SampleBytes(prev, x + mv[q], y + mv[q + 1], a); seW += Se(a, g);
                SampleBytes(prev, px, py, a); seT += Se(a, g);
                err += Math.Sqrt((x + mv[q] - px) * (x + mv[q] - px) + (y + mv[q + 1] - py) * (y + mv[q + 1] - py)); n++;
            }
            Console.WriteLine($"{Path.GetFileName(dir)} 블록 {B} {name}: 추정 움직임 PSNR {10 * Math.Log10(65025.0 / Math.Max(1e-9, seW / (3 * n))):F1} / 정답 움직임 PSNR {10 * Math.Log10(65025.0 / Math.Max(1e-9, seT / (3 * n))):F1} / 평균 위치 오차 {err / n:F2}px");
        }
    }

    sealed class Acc
    {
        public double Se; public long N;
        public void Add(double se, long n) { lock (this) { Se += se; N += n; } }
        public double Psnr => N == 0 ? 0 : Se == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / (Se / N));
    }

    static void Analyze(string dir, byte[][] seq, int stride)
    {
        var luma = seq.Select(Luma).ToArray();
        var names = new[] { "prevCam", "prevWarp", "prevBest", "half_T1", "half_spatial", "half_hist", "half_clamp", "half_oracle", "half_check",
                            "cb_spatial", "cb_hist", "cb_clamp", "cb_oracle", "cb_check" };
        var acc = names.ToDictionary(n => n, n => new Acc());
        long camOk = 0, px = 0, same0 = 0, same2 = 0, same8 = 0, best2 = 0, best8 = 0, zero2 = 0;
        double motionSum = 0; long motionN = 0;
        // 복원 누적 화면 (RGB float)
        var hist = new Dictionary<string, float[]>();
        var jit = new (int x, int y)[] { (0, 0), (1, 1), (1, 0), (0, 1) };
        int warm = Math.Min(8, seq.Length / 2);

        for (int t = 0; t < seq.Length; t++)
        {
            var gt = seq[t];
            int bw = (W + B - 1) / B, bh = (H + B - 1) / B;
            float[] camMv = null;
            if (t > 0)
            {
                camMv = new float[bw * bh * 2];
                for (int by = 0; by < bh; by++) for (int bx = 0; bx < bw; bx++)
                    CamMotion(t, t - 1, bx * B + B / 2f - 0.5f, by * B + B / 2f - 0.5f, out camMv[2 * (by * bw + bx)], out camMv[2 * (by * bw + bx) + 1]);
            }
            float[] mv = t > 0 ? Motion(luma[t], luma[t - 1], camMv) : null;
            bool score = t >= warm;
            if (score)
            {
                for (int i = 0; i < bw * bh; i++) { motionSum += Math.Sqrt(mv[2 * i] * mv[2 * i] + mv[2 * i + 1] * mv[2 * i + 1]); motionN++; }
            }
            var j = jit[t & 3];
            var next = new Dictionary<string, float[]>();
            foreach (var n in new[] { "half_hist", "half_clamp", "half_oracle", "half_check", "cb_hist", "cb_clamp", "cb_oracle", "cb_check" }) next[n] = new float[W * H * 3];
            int ti = t;
            var low = Box(gt);
            float[] hh = null, hc = null, ho = null, ch = null, cc = null, co = null;
            if (t > 0) { hh = hist["half_hist"]; hc = hist["half_clamp"]; ho = hist["half_oracle"]; ch = hist["cb_hist"]; cc = hist["cb_clamp"]; co = hist["cb_oracle"]; }
            var nhh = next["half_hist"]; var nhc = next["half_clamp"]; var nho = next["half_oracle"];
            var nch = next["cb_hist"]; var ncc = next["cb_clamp"]; var nco = next["cb_oracle"];
            float[] hk = t > 0 ? hist["half_check"] : null, ck = t > 0 ? hist["cb_check"] : null;
            var nhk = next["half_check"]; var nck = next["cb_check"];

            Parallel.For(0, H, () => new double[24], (y, _, s) =>
            {
                var cand = new float[10 * 3];
                var sp = new float[3]; var cs = new float[3]; var lo = new float[3]; var hi = new float[3]; var g = new float[3];
                var t1 = new float[3]; var c2 = new float[3]; var z = new float[3]; var tmp = new float[12];
                for (int x = 0; x < W; x++)
                {
                    int p = y * W + x, p4 = p * 4;
                    g[0] = gt[p4]; g[1] = gt[p4 + 1]; g[2] = gt[p4 + 2];
                    int bx = x / B, by = y / B;
                    int nc = 0; float ox = 0, oy = 0;
                    if (ti > 0)
                    {
                        ox = mv[2 * (by * bw + bx)]; oy = mv[2 * (by * bw + bx) + 1];
                    }
                    // 앞 원본 프레임 재사용 통계 (복원과 무관한 "새 정보" 비율)
                    if (ti > 0)
                    {
                        var prev = seq[ti - 1];
                        SampleBytes(prev, x + ox, y + oy, cs);
                        float d = Max3(cs, g);
                        float bestD = d, bestSe = Se(cs, g);
                        for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                        {
                            int qx = Math.Clamp(bx + dx, 0, bw - 1), qy = Math.Clamp(by + dy, 0, bh - 1);
                            int q = 2 * (qy * bw + qx);
                            SampleBytes(prev, x + mv[q], y + mv[q + 1], c2);
                            bestD = Math.Min(bestD, Max3(c2, g)); bestSe = Math.Min(bestSe, Se(c2, g));
                        }
                        z[0] = prev[p4]; z[1] = prev[p4 + 1]; z[2] = prev[p4 + 2];
                        float zd = Max3(z, g); bestD = Math.Min(bestD, zd); bestSe = Math.Min(bestSe, Se(z, g));
                        CamMotion(ti, ti - 1, x, y, out float kx, out float ky);
                        SampleBytes(prev, x + kx, y + ky, c2);
                        if (score) { s[18] += Se(c2, g); if (Max3(c2, g) <= 2) s[19]++; }
                        if (score)
                        {
                            s[8]++; if (zd < 0.5f) s[9]++; if (d <= 2) s[10]++; if (d <= 8) s[11]++;
                            if (bestD <= 2) s[12]++; if (bestD <= 8) s[13]++; if (zd <= 2) s[14]++;
                            s[0] += Se(cs, g); s[1] += bestSe;
                        }
                    }
                    // T1: 낮은 해상도 한 장 늘리기 (지금의 자동 해상도와 같은 종류)
                    Bilinear(low, W / 2, H / 2, (x + 0.5f) / 2 - 0.5f, (y + 0.5f) / 2 - 0.5f, t1);
                    if (score) s[2] += Se(t1, g);

                    // --- 절반 해상도(픽셀 1/4) + 흔들기 ---
                    bool sampled = (x & 1) == j.x && (y & 1) == j.y;
                    HalfSpatial(gt, x, y, j.x, j.y, sp, lo, hi);
                    if (score) s[3] += Se(sampled ? g : sp, g);
                    Recon(hh, hc, ho, nhh, nhc, nho, sampled, p, x, y, ox, oy, bx, by, bw, bh, mv, g, sp, lo, hi, tmp, ti, score, s, 4);

                    // --- 바둑판(픽셀 절반, 해상도 유지) ---
                    // 실제로 가능한 판정: 이번에 그린 주변 표본 4개 자리로 지난 결과를 옮겨 대 보고, 맞는 만큼만 쓴다
                    Check(hk, nhk, gt, sampled, p, x, y, ox, oy, g, sp, tmp, ti, score, s, 20, false, j.x, j.y);
                    bool cbS = ((x + y + ti) & 1) == 0;
                    CbSpatial(gt, x, y, sp, lo, hi);
                    if (score) s[7] += Se(cbS ? g : sp, g);
                    Check(ck, nck, gt, cbS, p, x, y, ox, oy, g, sp, tmp, ti, score, s, 21, true, 0, 0);
                    Recon(ch, cc, co, nch, ncc, nco, cbS, p, x, y, ox, oy, bx, by, bw, bh, mv, g, sp, lo, hi, tmp, ti, score, s, 15);
                }
                return s;
            }, s =>
            {
                if (!score) return;
                long n = 0;
                lock (acc)
                {
                    px += (long)s[8]; same0 += (long)s[9]; same2 += (long)s[10]; same8 += (long)s[11];
                    best2 += (long)s[12]; best8 += (long)s[13]; zero2 += (long)s[14];
                    acc["prevCam"].Se += s[18]; camOk += (long)s[19];
                    acc["prevWarp"].Se += s[0]; acc["prevBest"].Se += s[1];
                    acc["half_T1"].Se += s[2]; acc["half_spatial"].Se += s[3];
                    acc["half_hist"].Se += s[4]; acc["half_clamp"].Se += s[5]; acc["half_oracle"].Se += s[6];
                    acc["cb_spatial"].Se += s[7]; acc["half_check"].Se += s[20]; acc["cb_check"].Se += s[21];
                    acc["cb_hist"].Se += s[15]; acc["cb_clamp"].Se += s[16]; acc["cb_oracle"].Se += s[17];
                }
            });
            hist = next;
            if (score) foreach (var n in names) acc[n].N += (long)W * H * 3;
        }
        Console.WriteLine($"-- stride {stride}: 평균 움직임 {motionSum / Math.Max(1, motionN):F2}px/프레임");
        Console.WriteLine($"   앞 프레임 재사용: 그대로(같은 자리) 완전히 같음 {100.0 * same0 / px:F1}% / 차이<=2 {100.0 * zero2 / px:F1}%");
        Console.WriteLine($"   움직임 보정 후 차이<=2 {100.0 * same2 / px:F1}% <=8 {100.0 * same8 / px:F1}% | 가장 좋은 후보를 정답 보고 고르면 <=2 {100.0 * best2 / px:F1}% <=8 {100.0 * best8 / px:F1}%");
        Console.WriteLine($"   카메라 움직임만 보정 후 차이<=2 {100.0 * camOk / px:F1}%");
        Console.WriteLine("   PSNR(dB): " + string.Join("  ", names.Select(n => $"{n} {acc[n].Psnr:F1}")));
    }

    static void Recon(float[] hh, float[] hc, float[] ho, float[] outH, float[] outC, float[] outO, bool sampled, int p, int x, int y,
        float ox, float oy, int bx, int by, int bw, int bh, float[] mv, float[] g, float[] sp, float[] lo, float[] hi, float[] tmp,
        int t, bool score, double[] s, int slot)
    {
        int q3 = p * 3;
        if (sampled)
        {
            for (int c = 0; c < 3; c++) outH[q3 + c] = outC[q3 + c] = outO[q3 + c] = g[c];
            return;
        }
        if (t == 0)
        {
            for (int c = 0; c < 3; c++) outH[q3 + c] = outC[q3 + c] = outO[q3 + c] = sp[c];
            return;
        }
        Span<float> a = tmp.AsSpan(0, 3), b = tmp.AsSpan(3, 3), h = tmp.AsSpan(6, 3), best = tmp.AsSpan(9, 3);
        Catmull(hh, x + ox, y + oy, a);
        Catmull(hc, x + ox, y + oy, b);
        for (int c = 0; c < 3; c++) b[c] = Math.Clamp(b[c], lo[c], hi[c]);
        sp.CopyTo(best);
        float bse = Se(sp, g);
        for (int k = -2; k < 9; k++)
        {
            float mx = 0, my = 0;
            if (k == -2) CamMotion(t, t - 1, x, y, out mx, out my);
            if (k >= 0)
            {
                int qx = Math.Clamp(bx + k % 3 - 1, 0, bw - 1), qy = Math.Clamp(by + k / 3 - 1, 0, bh - 1);
                mx = mv[2 * (qy * bw + qx)]; my = mv[2 * (qy * bw + qx) + 1];
                if (k != 4 && mx == ox && my == oy) continue;
            }
            Catmull(ho, x + mx, y + my, h);
            float e = Se(h, g);
            if (e < bse) { bse = e; h.CopyTo(best); }
        }
        for (int c = 0; c < 3; c++) { outH[q3 + c] = a[c]; outC[q3 + c] = b[c]; outO[q3 + c] = best[c]; }
        if (score) { s[slot] += Se(a, g); s[slot + 1] += Se(b, g); s[slot + 2] += bse; }
    }

    static void Check(float[] h, float[] o, byte[] gt, bool sampled, int p, int x, int y, float ox, float oy, float[] g, float[] sp,
        float[] tmp, int t, bool score, double[] s, int slot, bool cb, int jx, int jy)
    {
        int q3 = p * 3;
        if (sampled) { for (int c = 0; c < 3; c++) o[q3 + c] = g[c]; return; }
        if (t == 0) { for (int c = 0; c < 3; c++) o[q3 + c] = sp[c]; return; }
        Span<float> a = tmp.AsSpan(0, 3), n = tmp.AsSpan(3, 3);
        int x0 = (int)Math.Floor((x - jx) / 2.0) * 2 + jx, y0 = (int)Math.Floor((y - jy) / 2.0) * 2 + jy;
        float err = 0;
        for (int k = 0; k < 4; k++)
        {
            int sx, sy;
            if (cb) { sx = x + (k == 0 ? -1 : k == 1 ? 1 : 0); sy = y + (k == 2 ? -1 : k == 3 ? 1 : 0); }
            else { sx = x0 + 2 * (k & 1); sy = y0 + 2 * (k >> 1); }
            sx = Math.Clamp(sx, 0, W - 1); sy = Math.Clamp(sy, 0, H - 1);
            Catmull(h, sx + ox, sy + oy, n);
            int q = (sy * W + sx) * 4;
            err += (Math.Abs(n[0] - gt[q]) + Math.Abs(n[1] - gt[q + 1]) + Math.Abs(n[2] - gt[q + 2])) / 3;
        }
        err /= 4;
        float w = Math.Clamp(1 - (err - 1) / 5, 0, 1);
        Catmull(h, x + ox, y + oy, a);
        for (int c = 0; c < 3; c++) { n[c] = a[c] * w + sp[c] * (1 - w); o[q3 + c] = n[c]; }
        if (score) s[slot] += Se(n, g);
    }

    static float Max3(float[] a, float[] b) => Math.Max(Math.Abs(a[0] - b[0]), Math.Max(Math.Abs(a[1] - b[1]), Math.Abs(a[2] - b[2])));
    static float Se(ReadOnlySpan<float> a, ReadOnlySpan<float> b) { float x = a[0] - b[0], y = a[1] - b[1], z = a[2] - b[2]; return x * x + y * y + z * z; }

    static void SampleBytes(byte[] img, float fx, float fy, float[] o)
    {
        fx = Math.Clamp(fx, 0, W - 1); fy = Math.Clamp(fy, 0, H - 1);
        int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0 + 1, W - 1), y1 = Math.Min(y0 + 1, H - 1);
        float ax = fx - x0, ay = fy - y0;
        for (int c = 0; c < 3; c++)
        {
            float a = img[(y0 * W + x0) * 4 + c], b = img[(y0 * W + x1) * 4 + c], d = img[(y1 * W + x0) * 4 + c], e = img[(y1 * W + x1) * 4 + c];
            o[c] = (a + (b - a) * ax) * (1 - ay) + (d + (e - d) * ax) * ay;
        }
    }

    static void Catmull(float[] img, float fx, float fy, Span<float> o)
    {
        fx = Math.Clamp(fx, 0, W - 1); fy = Math.Clamp(fy, 0, H - 1);
        int x1 = (int)fx, y1 = (int)fy; float tx = fx - x1, ty = fy - y1;
        if (tx == 0 && ty == 0) { int q = (y1 * W + x1) * 3; o[0] = img[q]; o[1] = img[q + 1]; o[2] = img[q + 2]; return; }
        Span<float> wx = stackalloc float[4], wy = stackalloc float[4];
        Weights(tx, wx); Weights(ty, wy);
        o[0] = o[1] = o[2] = 0;
        for (int j = 0; j < 4; j++)
        {
            int yy = Math.Clamp(y1 + j - 1, 0, H - 1);
            for (int i = 0; i < 4; i++)
            {
                int xx = Math.Clamp(x1 + i - 1, 0, W - 1);
                float w = wx[i] * wy[j]; int q = (yy * W + xx) * 3;
                o[0] += img[q] * w; o[1] += img[q + 1] * w; o[2] += img[q + 2] * w;
            }
        }
        for (int c = 0; c < 3; c++) o[c] = Math.Clamp(o[c], 0, 255);
    }

    static void Weights(float t, Span<float> w)
    {
        float t2 = t * t, t3 = t2 * t;
        w[0] = -0.5f * t3 + t2 - 0.5f * t; w[1] = 1.5f * t3 - 2.5f * t2 + 1;
        w[2] = -1.5f * t3 + 2 * t2 + 0.5f * t; w[3] = 0.5f * t3 - 0.5f * t2;
    }

    static void HalfSpatial(byte[] gt, int x, int y, int jx, int jy, float[] o, float[] lo, float[] hi)
    {
        float lx = (x - jx) / 2f, ly = (y - jy) / 2f;
        int x0 = (int)Math.Floor(lx), y0 = (int)Math.Floor(ly);
        float ax = lx - x0, ay = ly - y0;
        int xa = Math.Clamp(x0 * 2 + jx, jx, W - 2 + jx), xb = Math.Clamp((x0 + 1) * 2 + jx, jx, W - 2 + jx);
        int ya = Math.Clamp(y0 * 2 + jy, jy, H - 2 + jy), yb = Math.Clamp((y0 + 1) * 2 + jy, jy, H - 2 + jy);
        for (int c = 0; c < 3; c++)
        {
            float a = gt[(ya * W + xa) * 4 + c], b = gt[(ya * W + xb) * 4 + c], d = gt[(yb * W + xa) * 4 + c], e = gt[(yb * W + xb) * 4 + c];
            o[c] = (a + (b - a) * ax) * (1 - ay) + (d + (e - d) * ax) * ay;
            // 이웃 범위 자르기: 주변 3x3 낮은 해상도 표본
            float mn = 255, mx = 0;
            int cx = (x - jx + 1) / 2, cy = (y - jy + 1) / 2;
            for (int v = -1; v <= 1; v++) for (int u = -1; u <= 1; u++)
            {
                int sx = Math.Clamp((cx + u) * 2 + jx, jx, W - 2 + jx), sy = Math.Clamp((cy + v) * 2 + jy, jy, H - 2 + jy);
                float val = gt[(sy * W + sx) * 4 + c]; mn = Math.Min(mn, val); mx = Math.Max(mx, val);
            }
            lo[c] = mn; hi[c] = mx;
        }
    }

    static void CbSpatial(byte[] gt, int x, int y, float[] o, float[] lo, float[] hi)
    {
        int l = y * W + Math.Max(x - 1, x == 0 ? 1 : 0), r = y * W + (x + 1 < W ? x + 1 : x - 1);
        int u = (y > 0 ? y - 1 : 1) * W + x, d = (y + 1 < H ? y + 1 : y - 1) * W + x;
        for (int c = 0; c < 3; c++)
        {
            float a = gt[l * 4 + c], b = gt[r * 4 + c], e = gt[u * 4 + c], f = gt[d * 4 + c];
            // 변화가 작은 방향으로 평균 (가장자리 보존)
            o[c] = Math.Abs(a - b) < Math.Abs(e - f) ? (a + b) / 2 : (e + f) / 2;
            lo[c] = Math.Min(Math.Min(a, b), Math.Min(e, f)); hi[c] = Math.Max(Math.Max(a, b), Math.Max(e, f));
        }
    }

    // meta 의 Camera: x y 회전(도) orthoSize. 화면 행은 아래에서 위(월드 +y).
    static (double x, double y, double rot, double size)[] cams;

    static void CamMotion(int cur, int prev, float x, float y, out float mx, out float my)
    {
        var a = cams[cur]; var b = cams[prev];
        double dx = x - (W / 2.0 - 0.5), dy = y - (H / 2.0 - 0.5);
        double k = 2 * a.size / H, r = a.rot * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        double wx = a.x + (c * dx - s * dy) * k, wy = a.y + (s * dx + c * dy) * k;
        double kp = 2 * b.size / H, rp = b.rot * Math.PI / 180, cp = Math.Cos(rp), sp = Math.Sin(rp);
        double ex = wx - b.x, ey = wy - b.y;
        mx = (float)((cp * ex + sp * ey) / kp - dx); my = (float)((-sp * ex + cp * ey) / kp - dy);
    }

    static float[] Box(byte[] gt)
    {
        int w = W / 2, h = H / 2; var o = new float[w * h * 3];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++) for (int c = 0; c < 3; c++)
                o[(y * w + x) * 3 + c] = (gt[(2 * y * W + 2 * x) * 4 + c] + gt[(2 * y * W + 2 * x + 1) * 4 + c]
                    + gt[((2 * y + 1) * W + 2 * x) * 4 + c] + gt[((2 * y + 1) * W + 2 * x + 1) * 4 + c]) / 4f;
        });
        return o;
    }

    static void Bilinear(float[] img, int w, int h, float fx, float fy, float[] o)
    {
        fx = Math.Clamp(fx, 0, w - 1); fy = Math.Clamp(fy, 0, h - 1);
        int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float ax = fx - x0, ay = fy - y0;
        for (int c = 0; c < 3; c++)
        {
            float a = img[(y0 * w + x0) * 3 + c], b = img[(y0 * w + x1) * 3 + c], d = img[(y1 * w + x0) * 3 + c], e = img[(y1 * w + x1) * 3 + c];
            o[c] = (a + (b - a) * ax) * (1 - ay) + (d + (e - d) * ax) * ay;
        }
    }

    static byte[] Luma(byte[] img)
    {
        var o = new byte[W * H];
        for (int i = 0; i < W * H; i++) o[i] = (byte)((img[i * 4] * 54 + img[i * 4 + 1] * 183 + img[i * 4 + 2] * 19) >> 8);
        return o;
    }

    static byte[] Down(byte[] a, int w, int h)
    {
        var o = new byte[(w / 2) * (h / 2)];
        for (int y = 0; y < h / 2; y++) for (int x = 0; x < w / 2; x++)
            o[y * (w / 2) + x] = (byte)((a[2 * y * w + 2 * x] + a[2 * y * w + 2 * x + 1] + a[(2 * y + 1) * w + 2 * x] + a[(2 * y + 1) * w + 2 * x + 1] + 2) / 4);
        return o;
    }

    // 블록마다 cur(x) ~= prev(x + mv) 가 되는 mv. 3단 피라미드 + 1/4 픽셀.
    static float[] Motion(byte[] cur, byte[] prev, float[] camMv = null)
    {
        var c1 = Down(cur, W, H); var p1 = Down(prev, W, H);
        var c2 = Down(c1, W / 2, H / 2); var p2 = Down(p1, W / 2, H / 2);
        int bw = (W + B - 1) / B, bh = (H + B - 1) / B;
        var mv = new float[bw * bh * 2];
        Parallel.For(0, bh, by =>
        {
            for (int bx = 0; bx < bw; bx++)
            {
                int vx = 0, vy = 0;
                // 1/4 단계: +-16 (원본 +-64px). 블록이 4x4 뿐이라 8x8 창을 쓴다.
                Search(c2, p2, W / 4, H / 4, bx * (B / 4) - (16 - B / 4) / 2, by * (B / 4) - (16 - B / 4) / 2, 16, ref vx, ref vy, 12);
                vx *= 2; vy *= 2;
                Search(c1, p1, W / 2, H / 2, bx * (B / 2) - (8 - B / 2) / 2, by * (B / 2) - (8 - B / 2) / 2, 8, ref vx, ref vy, 2);
                vx *= 2; vy *= 2;
                // 원본 단계: 피라미드 결과 주변과 0 주변
                int ax = vx, ay = vy; double sa = Search(cur, prev, W, H, bx * B, by * B, B, ref ax, ref ay, 2);
                int zx = 0, zy = 0; double sz = Search(cur, prev, W, H, bx * B, by * B, B, ref zx, ref zy, 2);
                float fx = sz <= sa ? zx : ax, fy = sz <= sa ? zy : ay; double best = Math.Min(sa, sz);
                foreach (float step in new[] { 0.5f, 0.25f })
                {
                    float cx = fx, cy = fy;
                    for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++)
                    {
                        if (i == 0 && j == 0) continue;
                        double s = SadSub(cur, prev, bx * B, by * B, cx + i * step, cy + j * step);
                        if (s < best) { best = s; fx = cx + i * step; fy = cy + j * step; }
                    }
                }
                mv[2 * (by * bw + bx)] = fx; mv[2 * (by * bw + bx) + 1] = fy;
            }
        });
        // 이웃 블록·카메라 움직임을 후보로 받아들이고 다시 다듬는다
        for (int iter = 0; iter < 2; iter++)
        {
            var src = (float[])mv.Clone();
            Parallel.For(0, bh, by =>
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    int i0 = 2 * (by * bw + bx);
                    float fx = src[i0], fy = src[i0 + 1];
                    double best = SadSub(cur, prev, bx * B, by * B, fx, fy);
                    void Try(float x, float y)
                    {
                        if (x == fx && y == fy) return;
                        double v = SadSub(cur, prev, bx * B, by * B, x, y);
                        if (v < best) { best = v; fx = x; fy = y; }
                    }
                    for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++)
                    {
                        if ((i == 0 && j == 0) || bx + i < 0 || bx + i >= bw || by + j < 0 || by + j >= bh) continue;
                        int q = 2 * ((by + j) * bw + bx + i);
                        Try(src[q], src[q + 1]);
                    }
                    if (camMv != null) Try(camMv[i0], camMv[i0 + 1]);
                    foreach (float step in new[] { 2f, 1f, 0.5f, 0.25f })
                    {
                        float cx = fx, cy = fy;
                        for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++)
                            if (i != 0 || j != 0) Try(cx + i * step, cy + j * step);
                    }
                    mv[i0] = fx; mv[i0 + 1] = fy;
                }
            });
        }
        return mv;
    }

    static double Search(byte[] cur, byte[] prev, int w, int h, int x0, int y0, int size, ref int vx, ref int vy, int r)
    {
        long best = long.MaxValue; int bx = vx, by = vy; int cx = vx, cy = vy;
        for (int dy = -r; dy <= r; dy++) for (int dx = -r; dx <= r; dx++)
        {
            int mx = cx + dx, my = cy + dy;
            long s = 0;
            for (int y = 0; y < size && s < best; y++)
            {
                int yy = Math.Clamp(y0 + y, 0, h - 1), py = Math.Clamp(y0 + y + my, 0, h - 1);
                for (int x = 0; x < size; x++)
                {
                    int xx = Math.Clamp(x0 + x, 0, w - 1), px = Math.Clamp(x0 + x + mx, 0, w - 1);
                    s += Math.Abs(cur[yy * w + xx] - prev[py * w + px]);
                }
            }
            // 같은 점수면 짧은 움직임
            if (s < best || (s == best && Math.Abs(mx) + Math.Abs(my) < Math.Abs(bx) + Math.Abs(by))) { best = s; bx = mx; by = my; }
        }
        vx = bx; vy = by; return best;
    }

    static double SadSub(byte[] cur, byte[] prev, int x0, int y0, float mx, float my)
    {
        double s = 0;
        for (int y = 0; y < B; y++)
        {
            int yy = Math.Min(y0 + y, H - 1); float py = Math.Clamp(y0 + y + my, 0, H - 1);
            int ya = (int)py, yb = Math.Min(ya + 1, H - 1); float ay = py - ya;
            for (int x = 0; x < B; x++)
            {
                int xx = Math.Min(x0 + x, W - 1); float px = Math.Clamp(x0 + x + mx, 0, W - 1);
                int xa = (int)px, xb = Math.Min(xa + 1, W - 1); float ax = px - xa;
                float v = (prev[ya * W + xa] * (1 - ax) + prev[ya * W + xb] * ax) * (1 - ay) + (prev[yb * W + xa] * (1 - ax) + prev[yb * W + xb] * ax) * ay;
                s += Math.Abs(cur[yy * W + xx] - v);
            }
        }
        return s;
    }

    static void WritePng(string path, byte[] rgbaBottomUp)
    {
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, true))
            for (int y = H - 1; y >= 0; y--)
            {
                z.WriteByte(0);
                var row = new byte[W * 3];
                for (int x = 0; x < W; x++) { row[3 * x] = rgbaBottomUp[(y * W + x) * 4]; row[3 * x + 1] = rgbaBottomUp[(y * W + x) * 4 + 1]; row[3 * x + 2] = rgbaBottomUp[(y * W + x) * 4 + 2]; }
                z.Write(row);
            }
        using var f = File.Create(path);
        f.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        Be(ihdr, 0, W); Be(ihdr, 4, H); ihdr[8] = 8; ihdr[9] = 2;
        Chunk(f, "IHDR", ihdr); Chunk(f, "IDAT", raw.ToArray()); Chunk(f, "IEND", Array.Empty<byte>());
    }
    static void Be(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; Be(len, 0, data.Length); s.Write(len);
        var body = new byte[4 + data.Length];
        for (int i = 0; i < 4; i++) body[i] = (byte)type[i];
        data.CopyTo(body, 4); s.Write(body);
        uint c = 0xffffffff;
        foreach (var by in body) { c ^= by; for (int k = 0; k < 8; k++) c = (c >> 1) ^ (0xedb88320u & (uint)-(int)(c & 1)); }
        var crc = new byte[4]; Be(crc, 0, (int)~c); s.Write(crc);
    }
}
