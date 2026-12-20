#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Scripting;

namespace StutterFix
{
    // (시험) 맵 JSON 해석이 작업 스레드 수에 따라 얼마나 빨라지는지, 할당만 했을 때는 어떤지
    internal static class JsonBench
    {
        private static double Ms(long t) { return (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency; }
        private static object Copy(object o, ref long objs)
        {
            var d = o as Dictionary<string, object>;
            if (d != null) { objs++; var r = new Dictionary<string, object>(d.Count); foreach (var kv in d) r[kv.Key] = Copy(kv.Value, ref objs); return r; }
            var l = o as List<object>;
            if (l != null) { objs++; var r = new List<object>(l.Count); for (int i = 0; i < l.Count; i++) r.Add(Copy(l[i], ref objs)); return r; }
            return o;
        }
        private static bool Same(object a, object b)
        {
            if (a == null || b == null || a.GetType() != b.GetType()) return false;
            if (a is float) return BitConverter.ToInt32(BitConverter.GetBytes((float)a), 0) == BitConverter.ToInt32(BitConverter.GetBytes((float)b), 0);
            return a.Equals(b);
        }
        private static string Verify(string text)
        {
            var sb = new StringBuilder(); long words = 0, fast = 0, diff = 0; string first = null;
            int n = text.Length;
            for (int i = 0; i < n; i++)
            {
                char c = text[i];
                if (c == '"') { i++; while (i < n && text[i] != '"') { if (text[i] == '\\') i++; i++; } continue; }
                if (c == '-' || (c >= '0' && c <= '9'))
                {
                    int st = i; while (i < n && " \t\n\r{}[],:\"".IndexOf(text[i]) < 0) i++;
                    words++; var f = FastFloat.Word(text, st, i - st); i--;
                    if (f == null) continue; fast++;
                    var o = FastFloat.Original(text.Substring(st, i + 1 - st));
                    if (!Same(f, o)) { diff++; if (first == null) first = text.Substring(st, i + 1 - st) + " " + f + "/" + o; }
                }
            }
            sb.Append(" | 맵 숫자 " + words + "개 중 빠른 길 " + fast + ", 다름 " + diff + (first != null ? " 예 " + first : ""));
            // 무작위 낱말
            var rnd = new Random(12345); long fz = 0, fzFast = 0, fzDiff = 0; string fzFirst = null; var w = new StringBuilder();
            for (int k = 0; k < 3000000; k++)
            {
                w.Clear(); if (rnd.Next(3) == 0) w.Append('-');
                int a = rnd.Next(0, 12), b = rnd.Next(0, 16), z = rnd.Next(4);
                for (int j = 0; j < z && rnd.Next(2) == 0; j++) w.Append('0');
                for (int j = 0; j < a; j++) w.Append((char)('0' + (rnd.Next(5) == 0 ? 0 : rnd.Next(10))));
                if (rnd.Next(6) != 0) { w.Append('.'); for (int j = 0; j < b; j++) w.Append((char)('0' + (rnd.Next(4) == 0 ? 0 : rnd.Next(10)))); }
                var str = w.ToString(); if (str.Length == 0) continue; fz++;
                var f = FastFloat.Word(str, 0, str.Length); if (f == null) continue; fzFast++;
                var o = FastFloat.Original(str);
                if (!Same(f, o)) { fzDiff++; if (fzFirst == null) fzFirst = str + " " + f + "/" + o; }
            }
            sb.Append(" | 무작위 " + fz + "개 중 빠른 길 " + fzFast + ", 다름 " + fzDiff + (fzFirst != null ? " 예 " + fzFirst : ""));
            // 전체 결과 대조 (빠른 숫자 켬/끔, 1·5 스레드)
            FastFloat.Enabled = false; FastJsonParser.PlainScratchSet(false); var a0 = FastJsonParser.ParseParallel(text, 1, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _);
            FastFloat.Enabled = true; FastJsonParser.PlainScratchSet(true); var a1 = FastJsonParser.ParseParallel(text, 1, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _);
            sb.Append(" | 결과 대조 1스레드 " + (AutoTest.JsonBenchDiff(a0, a1, "$") ?? "같음")); a1 = null;
            var a5 = FastJsonParser.ParseParallel(text, 5, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _);
            sb.Append(", 5스레드 " + (AutoTest.JsonBenchDiff(a0, a5, "$") ?? "같음"));
            a5 = null; FastJsonParser.Tape = false; var a5o = FastJsonParser.ParseParallel(text, 5, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _); FastJsonParser.Tape = true;
            sb.Append(", 5스레드 테이프 끔 " + (AutoTest.JsonBenchDiff(a0, a5o, "$") ?? "같음") + " | 테이프 배열 " + FastJsonParser.TapeArrays + " 돌림 " + FastJsonParser.TapeRejected + " 이유 " + FastJsonParser.TapeWhy);
            sb.Append(Synthetic());
            return sb.ToString();
        }

        // 일부러 이상한 모양을 섞은 큰 JSON: 테이프(5스레드)와 한 스레드 해석 결과 대조
        private static string Synthetic()
        {
            var rnd = new Random(777); int same = 0, diff = 0, taped = 0, rejected = 0; string first = null;
            string[] keys = { "floor", "eventType", "tag", "duration", "position", "ease", "angleOffset", "eventTag", "relativeTo", "data" };
            for (int round = 0; round < 24; round++)
            {
                var b = new StringBuilder("{\"settings\": {\"version\": 15},\n\"actions\": [\n");
                int n = 6000 + rnd.Next(4000); int mode = round % 6;
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) b.Append(mode == 1 && rnd.Next(50) == 0 ? ",," : ",").Append("\n\t");
                    b.Append('{');
                    int m = 1 + rnd.Next(8);
                    for (int k = 0; k < m; k++)
                    {
                        if (k > 0) b.Append(mode == 2 && rnd.Next(40) == 0 ? " " : ", ");
                        b.Append('"').Append(keys[rnd.Next(keys.Length)]).Append("\": ");
                        Value(b, rnd, 0, mode);
                    }
                    if (mode == 3 && rnd.Next(10) == 0) b.Append(", ");
                    b.Append('}');
                }
                if (mode == 4) b.Append(',');
                b.Append("\n], \"decorations\": [] }");
                string text = b.ToString();
                long before = FastJsonParser.TapeArrays;
                object one = null, five = null; string e1 = null, e5 = null;
                try { one = FastJsonParser.ParseParallel(text, 1, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _); } catch (Exception ex) { e1 = ex.GetType().Name; }
                try { five = FastJsonParser.ParseParallel(text, 5, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _); } catch (Exception ex) { e5 = ex.GetType().Name; }
                if (FastJsonParser.TapeArrays > before) taped++;
                if (e1 != null || e5 != null) rejected++;
                string d = e1 != null || e5 != null ? (e1 == e5 ? null : "예외 " + e1 + "/" + e5) : AutoTest.JsonBenchDiff(one, five, "$");
                if (d == null) same++; else { diff++; if (first == null) first = "모양" + mode + " " + d; }
            }
            return " | 이상한 JSON 24개 대조: 같음 " + same + " 다름 " + diff + " 테이프로 " + taped + " 둘 다 거부 " + rejected + (first != null ? " 예 " + first : "");
        }

        private static void Value(StringBuilder b, Random rnd, int depth, int mode)
        {
            int k = rnd.Next(depth > 3 ? 7 : 10);
            switch (k)
            {
                case 0: b.Append(rnd.Next(-5000, 5000)); break;
                case 1: b.Append((rnd.NextDouble() * 2000 - 1000).ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
                case 2:
                    {
                        b.Append('"');
                        int len = rnd.Next(12);
                        for (int i = 0; i < len; i++)
                        {
                            int c = rnd.Next(30);
                            if (mode == 5 && c == 0) b.Append("\\u00").Append("4142\"x"[rnd.Next(6)]).Append("1");   // 망가진 \u (따옴표 섞일 수 있음)
                            else if (c == 1) b.Append("\\\"");
                            else if (c == 2) b.Append("\\n");
                            else if (c == 3) b.Append("\\u0041");
                            else if (c == 4) b.Append("\\\\");
                            else if (c == 5) b.Append("{[]},:");
                            else b.Append((char)('a' + rnd.Next(26)));
                        }
                        b.Append('"'); break;
                    }
                case 3: b.Append(rnd.Next(3) == 0 ? "true" : rnd.Next(2) == 0 ? "false" : "null"); break;
                case 4: b.Append(rnd.Next(2) == 0 ? "1e5" : "-0.000"); break;
                case 5: b.Append("12345678901234567890.5"); break;
                case 6: b.Append(rnd.Next(1000)).Append('.').Append(rnd.Next(100000)); break;
                case 7: case 8:
                    {
                        b.Append('['); int n = rnd.Next(4);
                        for (int i = 0; i < n; i++) { if (i > 0) b.Append(", "); Value(b, rnd, depth + 1, mode); }
                        if (mode == 3 && n > 0 && rnd.Next(4) == 0) b.Append(',');
                        b.Append(']'); break;
                    }
                default:
                    {
                        b.Append('{'); int n = rnd.Next(3);
                        for (int i = 0; i < n; i++) { if (i > 0) b.Append(", "); b.Append("\"k").Append(rnd.Next(5)).Append("\": "); Value(b, rnd, depth + 1, mode); }
                        b.Append('}'); break;
                    }
            }
        }

        internal static string Run(string path, bool one = false, bool verify = false)
        {
            var sb = new StringBuilder();
            var text = System.IO.File.ReadAllText(path, PlayerPrefsJson.DefaultLevelEncoding);
            var mode = GarbageCollector.GCMode;
            sb.Append(" 풀 " + FastJsonParser.PoolStrings + " 숫자캐시 " + FastJsonParser.NumberCache + " 빠른숫자 " + FastFloat.Ready + " 문화권 " + FastFloat.CultureOk(System.Globalization.NumberFormatInfo.CurrentInfo));
            if (verify) return sb.Append(Verify(text)).ToString();
            try
            {
                foreach (int w0 in one ? new[] { 1, 1, 1 } : new[] { 1, 5, -5, 5, -5 })
                {
                    int w = Math.Abs(w0); FastJsonParser.Tape = w0 > 0; 
                    GarbageCollector.GCMode = GarbageCollector.Mode.Enabled; GC.Collect(); GC.WaitForPendingFinalizers(); GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                    FastJsonParser.TapeWaitTicks = FastJsonParser.TapeBuildTicks = FastJsonParser.TapeScanTicks = 0;
                    long h0 = GC.GetTotalMemory(false), t = Stopwatch.GetTimestamp();
                    var dom = FastJsonParser.ParseParallel(text, w, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out int chunks);
                    double f = 1000.0 / Stopwatch.Frequency; string tw = FastJsonParser.Tape ? string.Format(" [기다림 {0:F0} 짓기 {1:F0} 훑기 합 {2:F0}]", FastJsonParser.TapeWaitTicks * f, FastJsonParser.TapeBuildTicks * f, FastJsonParser.TapeScanTicks * f) : "";
                    FastJsonParser.TapeWaitTicks = FastJsonParser.TapeBuildTicks = FastJsonParser.TapeScanTicks = 0;
                    sb.Append(tw);
                    sb.Append(string.Format(" | 해석" + (FastJsonParser.Tape ? "" : "(테이프 끔)") + " {0}스레드 {1:F0}ms({2}조각, 힙 +{3}MB)", w, Ms(t), chunks, (GC.GetTotalMemory(false) - h0) >> 20));
                    dom = null;
                }
                if (one) return sb.ToString();
                // 같은 결과를 이미 만든 글자열·상자로 다시 짓기만 (할당·참조 쓰기만의 하한)
                {
                    var src = FastJsonParser.ParseParallel(text, 5, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, CancellationToken.None, out _);
                    for (int r = 0; r < 2; r++)
                    {
                        GarbageCollector.GCMode = GarbageCollector.Mode.Enabled; GC.Collect(); GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                        long objs = 0; long t = Stopwatch.GetTimestamp(); var copy = Copy(src, ref objs);
                        sb.Append(string.Format(" | 다시 짓기만 {0:F0}ms(사전·목록 {1}개)", Ms(t), objs)); copy = null;
                    }
                    src = null;
                }
                // 글자 훑기만(할당 없음): 토큰 수와 숫자 값 합
                for (int r = 0; r < 2; r++)
                {
                    long t = Stopwatch.GetTimestamp(); long tokens = 0; double sum = 0; int n = text.Length;
                    for (int i = 0; i < n; i++)
                    {
                        char c = text[i];
                        if (c == '"') { tokens++; i++; while (i < n && text[i] != '"') { if (text[i] == '\\') i++; i++; } }
                        else if (c == '-' || (c >= '0' && c <= '9')) { tokens++; double v = 0; while (i < n && ((text[i] >= '0' && text[i] <= '9') || text[i] == '.' || text[i] == '-' || text[i] == 'e' || text[i] == 'E' || text[i] == '+')) { if (text[i] >= '0' && text[i] <= '9') v = v * 10 + (text[i] - '0'); i++; } i--; sum += v; }
                        else if (c == '{' || c == '[' || c == ':' || c == ',') tokens++;
                    }
                    sb.Append(string.Format(" | 훑기만 {0:F0}ms(토큰 {1}, {2:F0})", Ms(t), tokens, sum % 1000));
                }
                // 할당만: 사전 20만 개(6칸, 상자 숫자) 를 1/5 스레드로
                foreach (int w in new[] { 1, 5, 1, 5 })
                {
                    GarbageCollector.GCMode = GarbageCollector.Mode.Enabled; GC.Collect(); GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                    const int N = 200000; var keep = new object[N]; long t = Stopwatch.GetTimestamp();
                    Parallel.For(0, w, new ParallelOptions { MaxDegreeOfParallelism = w }, k =>
                    {
                        for (int i = k; i < N; i += w)
                        {
                            var d = new Dictionary<string, object>(6);
                            d["floor"] = (double)i; d["eventType"] = "MoveDecorations"; d["duration"] = 1.0; d["x"] = new List<object> { 1.0, 2.0 }; d["ease"] = "Linear"; d["angleOffset"] = (double)k;
                            keep[i] = d;
                        }
                    });
                    sb.Append(string.Format(" | 할당만 {0}스레드 {1:F0}ms", w, Ms(t)));
                }
                // 참조 쓰기만(할당 없음) / 할당만(쓰기 없음)
                var shared = new object[1 << 20]; var box = (object)1;
                foreach (int w in new[] { 1, 2, 5, 1, 2, 5 })
                {
                    const int N = 4000000; long t = Stopwatch.GetTimestamp();
                    Parallel.For(0, w, new ParallelOptions { MaxDegreeOfParallelism = w }, k =>
                    {
                        var arr = new object[1 << 16];
                        for (int i = 0; i < N / w; i++) arr[i & 0xFFFF] = box;
                    });
                    double store = Ms(t); t = Stopwatch.GetTimestamp(); long sink = 0;
                    Parallel.For(0, w, new ParallelOptions { MaxDegreeOfParallelism = w }, k =>
                    {
                        long local = 0;
                        for (int i = 0; i < 1000000 / w; i++) { var o = new int[2]; local += o.Length; }
                        Interlocked.Add(ref sink, local);
                    });
                    sb.Append(string.Format(" | {0}스레드: 참조 쓰기 400만 {1:F0}ms, 작은 할당 100만 {2:F0}ms", w, store, Ms(t)));
                }
            }
            finally { FastJsonParser.Tape = true; GarbageCollector.GCMode = mode; GC.Collect(); }
            return sb.ToString();
        }
    }
}
#endif
