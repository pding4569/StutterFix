using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StutterFix
{
    // 12-21: 큰 배열(actions/decorations)을 "훑기는 여러 스레드, 짓기는 한 스레드" 로.
    //   Mono(Boehm) 에서 작은 할당·참조 쓰기는 스레드끼리 잠금을 다툰다: 할당 100만 1스레드 38ms / 5스레드 195ms.
    //   그래서 작업 스레드는 할당 없이 int 배열(테이프)에 토큰만 적고(글자열 해시·숫자 값까지), 부르는 스레드가 순서대로 사전·목록을 짓는다.
    //   결과는 원래 해석과 같다(같은 키 순서·같은 개수의 사전 크기·같은 숫자/글자 값). 엄격한 JSON 이 아닌 모양(쉼표 겹침, 모르는 낱말 등)이면
    //   그 배열 전체를 원래 길(TrySplitArray → 한 스레드 해석)로 돌린다.
    internal static partial class FastJsonParser
    {
        internal static bool Tape = true;
        internal static long TapeArrays, TapeRejected, TapeWaitTicks, TapeBuildTicks, TapeScanTicks;
        internal static string TapeWhy { get { return P.LastWhy; } }
        private static readonly object BoxTrue = true, BoxFalse = false;

        private sealed partial class P
        {
            // 테이프 태그
            private const int TObj = 1, TStr = 2, TEsc = 3, TArr = 4, TInt = 5, TFloat = 6, TSlowNum = 7, TTrue = 8, TFalse = 9, TNull = 10;
            private sealed class TapeReject : Exception { }

            // 배열 [ 안의 객체 경계 찾기도 다른 스레드에서, 찾는 대로 조각을 넘긴다 (예전: 4800만 글자를 먼저 다 훑은 뒤 시작, DD 약 0.3초)
            private bool TryTapeArray(out List<object> merged)
            {
                merged = null;
                if (!FastFloat.Ready || !FastFloat.CultureOk(System.Globalization.NumberFormatInfo.CurrentInfo)) return false;
                int goal = Math.Max(64 * 1024, s.Length / (workers * 8));
                int maxChunks = (len - pos) / goal + 4;
                var ranges = new List<(int Start, int End, int Count)>();
                var tapes = new int[maxChunks][]; var lengths = new int[maxChunks]; var ready = new bool[maxChunks];
                var free = new Stack<int[]>();
                var gate = new object();
                bool failed = false, rangesDone = false, rangesOk = false;
                int next = -1, finalCursor = 0, totalCount = 0, arrayStart = pos;   // 짓기가 느린 숫자·이스케이프 글자열에서 pos 를 옮기므로 돌릴 때 되돌린다
                var culture = System.Globalization.CultureInfo.CurrentCulture;
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    var token = stop.Token;
                    var finder = Task.Run(() =>
                    {
                        bool ok = false; int cursor = arrayStart + 1, total = 0;
                        try
                        {
                            int end = 0, count = 0;
                            SkipSpace(ref cursor);
                            int start = cursor;
                            while (cursor < len && s[cursor] == '{')
                            {
                                if ((total & 255) == 0 && token.IsCancellationRequested) break;
                                if (!FindObjectEnd(ref cursor)) break;
                                end = cursor; count++; total++;
                                SkipSpace(ref cursor);
                                if (cursor == len) break;
                                if (s[cursor] == ']') { ok = true; break; }
                                if (s[cursor++] != ',') break;
                                SkipSpace(ref cursor);
                                if (cursor == len || s[cursor] != '{') break;
                                if (end - start >= goal)
                                {
                                    lock (gate) { if (ranges.Count + 1 >= maxChunks) { ok = false; break; } ranges.Add((start, end, count)); Monitor.PulseAll(gate); }
                                    start = cursor; count = 0;
                                }
                            }
                            lock (gate)
                            {
                                if (ok && (count == 0 || ranges.Count == 0 || total > ArrayLimit)) ok = false;
                                if (ok) ranges.Add((start, end, count));
                            }
                        }
                        catch { ok = false; }
                        lock (gate) { rangesOk = ok; rangesDone = true; finalCursor = cursor; totalCount = total; Monitor.PulseAll(gate); }
                    });
                    var tasks = new Task[Math.Max(1, workers)];
                    for (int w = 0; w < tasks.Length; w++)
                        tasks[w] = Task.Run(() =>
                        {
                            var previous = System.Globalization.CultureInfo.CurrentCulture;
                            System.Globalization.CultureInfo.CurrentCulture = culture;
                            try
                            {
                                while (true)
                                {
                                    int i = Interlocked.Increment(ref next);
                                    (int Start, int End, int Count) range; int[] tape = null;
                                    lock (gate)
                                    {
                                        while (i >= ranges.Count && !rangesDone && !failed) Monitor.Wait(gate, 50);
                                        if (failed || i >= ranges.Count) return;
                                        range = ranges[i];
                                        if (free.Count > 0) tape = free.Pop();
                                    }
                                    if (token.IsCancellationRequested) return;
                                    if (tape == null) tape = new int[1 << 18];
                                    int used; long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                                    bool ok = TapeScan(range.Start, range.End, range.Count, ref tape, out used, token);
                                    Interlocked.Add(ref TapeScanTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                                    lock (gate)
                                    {
                                        if (!ok) failed = true;
                                        tapes[i] = tape; lengths[i] = used; ready[i] = true;
                                        Monitor.PulseAll(gate);
                                    }
                                    if (!ok) { stop.Cancel(); return; }
                                }
                            }
                            catch { lock (gate) { failed = true; Monitor.PulseAll(gate); } stop.Cancel(); }
                            finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
                        });
                    var result = new List<object>(Math.Max(16, (len - pos) / 300));
                    var boxes = NumCache != null ? new BoxCache() : null;
                    var strings = poolStrings ? new JsonStringPool(65536, 131072) : null;
                    try
                    {
                        for (int i = 0; ; i++)
                        {
                            int[] tape; int used; long w0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            lock (gate)
                            {
                                while (!failed && !(i < ranges.Count && ready[i]) && !(rangesDone && i >= ranges.Count)) Monitor.Wait(gate, 50);
                                if (failed) break;
                                if (i >= ranges.Count) { if (!rangesOk) failed = true; break; }
                                tape = tapes[i]; used = lengths[i]; tapes[i] = null;
                            }
                            cancellation.ThrowIfCancellationRequested();
                            long b0 = System.Diagnostics.Stopwatch.GetTimestamp(); TapeWaitTicks += b0 - w0;
                            int at = 0;
                            while (at < used) result.Add(Build(tape, ref at, strings, boxes));
                            TapeBuildTicks += System.Diagnostics.Stopwatch.GetTimestamp() - b0;
                            lock (gate) free.Push(tape);
                        }
                    }
                    catch (TapeReject) { failed = true; }
                    finally
                    {
                        if (failed) stop.Cancel();
                        try { finder.Wait(); } catch { }
                        try { Task.WaitAll(tasks); } catch { }
                        strings?.Dispose();
                    }
                    if (failed || !rangesOk || result.Count != totalCount)
                    {
                        pos = arrayStart;
                        cancellation.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref TapeRejected);
                        return false;
                    }
                    merged = result;
                    Chunks += ranges.Count;
                }
                Interlocked.Increment(ref TapeArrays);
                pos = finalCursor + 1;
                return true;
            }

            // ScanObject 와 같은 경계(문자열 안 무시, 깊이 0 의 닫는 괄호가 '}' 여야 함). 글자열 안 '\u' 는 원래 ParseString 처럼 6칸
            private bool FindObjectEnd(ref int cursor)
            {
                int depth = 0;
                for (; cursor < len; cursor++)
                {
                    char ch = s[cursor];
                    if (ch == '"')
                    {
                        cursor++;
                        while (cursor < len)
                        {
                            char d = s[cursor];
                            if (d == '"') break;
                            if (d == '\\') { cursor += cursor + 1 < len && s[cursor + 1] == 'u' ? 6 : 2; continue; }
                            cursor++;
                        }
                        if (cursor >= len) return false;
                    }
                    else if (ch == '{' || ch == '[') depth++;
                    else if (ch == '}' || ch == ']')
                    {
                        if (--depth == 0) { if (ch != '}') return false; cursor++; return true; }
                    }
                }
                return false;
            }

            // ── 작업 스레드: [st, en) 의 객체 count 개를 테이프로 (할당 없음, 테이프가 모자라면 키움) ──
            private bool TapeScan(int st, int en, int count, ref int[] tape, out int used, CancellationToken token)
            {
                used = 0;
                int c = st;
                try
                {
                    for (int k = 0; k < count; k++)
                    {
                        if ((k & 63) == 0 && token.IsCancellationRequested) return false;
                        if (c >= en || s[c] != '{') return Why("chunk obj");
                        if (!TapeValue(ref c, en, ref tape, ref used, 3)) return false;
                        TapeWs(ref c, en);
                        if (k == count - 1) break;
                        if (c >= en || s[c] != ',') return Why("chunk comma");
                        c++;
                        TapeWs(ref c, en);
                    }
                    return c == en || Why("chunk tail");
                }
                catch (IndexOutOfRangeException) { return Why("index"); }
            }

            internal static string LastWhy = "";
            private static bool Why(string why) { LastWhy = why; return false; }
            private void TapeWs(ref int c, int en) { while (c < en && IsWs(s[c])) c++; }

            private static void Room(ref int[] tape, int used, int need)
            {
                if (used + need <= tape.Length) return;
                Array.Resize(ref tape, Math.Max(tape.Length * 2, used + need));
            }

            private bool TapeValue(ref int c, int en, ref int[] tape, ref int used, int depth)
            {
                if (depth >= 256 || c >= en) return Why("depth/end");
                char ch = s[c];
                switch (ch)
                {
                    case '{':
                        {
                            Room(ref tape, used, 2);
                            tape[used++] = TObj; int countAt = used++; int pairs = 0;
                            c++;
                            while (true)
                            {
                                // 원래 해석: 멤버 사이의 ',' 는 몇 개든 건너뛴다(앞·끝·겹침·없음 모두)
                                TapeWs(ref c, en);
                                while (c < en && s[c] == ',') { c++; TapeWs(ref c, en); }
                                if (c >= en) return Why("obj end");
                                if (s[c] == '}') { c++; break; }
                                if (s[c] != '"') return Why("obj key " + s[c]);
                                if (!TapeString(ref c, en, ref tape, ref used)) return false;
                                TapeWs(ref c, en);
                                if (c >= en || s[c] != ':') return false;
                                c++; TapeWs(ref c, en);
                                if (!TapeValue(ref c, en, ref tape, ref used, depth + 1)) return false;
                                pairs++;
                            }
                            tape[countAt] = pairs;
                            return true;
                        }
                    case '[':
                        {
                            Room(ref tape, used, 2);
                            tape[used++] = TArr; int countAt = used++; int items = 0;
                            c++;
                            while (true)
                            {
                                TapeWs(ref c, en);
                                while (c < en && s[c] == ',') { c++; TapeWs(ref c, en); }
                                if (c >= en) return Why("arr end");
                                if (s[c] == ']') { c++; break; }
                                if (s[c] == ':') return Why("arr colon");
                                if (!TapeValue(ref c, en, ref tape, ref used, depth + 1)) return false;
                                items++;
                            }
                            tape[countAt] = items;
                            return true;
                        }
                    case '"': return TapeString(ref c, en, ref tape, ref used);
                    case 't': return TapeWord(ref c, en, "true", TTrue, ref tape, ref used);
                    case 'f': return TapeWord(ref c, en, "false", TFalse, ref tape, ref used);
                    case 'n': return TapeWord(ref c, en, "null", TNull, ref tape, ref used);
                }
                if (ch == '-' || (ch >= '0' && ch <= '9'))
                {
                    int w = c;
                    while (c < en && !IsBreak(s[c])) c++;
                    if (c >= en) return Why("num end");   // 원래는 끝 처리 방식이 달라질 수 있어 피한다
                    Room(ref tape, used, 3);
                    int kind, bits;
                    if (FastFloat.Raw(s, w, c - w, out kind, out bits)) { tape[used++] = kind == 0 ? TInt : TFloat; tape[used++] = bits; }
                    else { tape[used++] = TSlowNum; tape[used++] = w; }
                    return true;
                }
                return Why("value " + ch);
            }

            private bool TapeWord(ref int c, int en, string word, int tag, ref int[] tape, ref int used)
            {
                int w = c;
                while (c < en && !IsBreak(s[c])) c++;
                if (c >= en || c - w != word.Length || string.CompareOrdinal(s, w, word, 0, word.Length) != 0) return Why("word");
                Room(ref tape, used, 1);
                tape[used++] = tag;
                return true;
            }

            // 글자열: 따옴표 안에 '\' 가 없으면 [시작, 길이, 해시], 있으면 여는 따옴표 자리만 (짓는 쪽이 원래 ParseString 으로)
            private bool TapeString(ref int c, int en, ref int[] tape, ref int used)
            {
                int q = c; c++;
                int st = c; bool esc = false;
                while (c < en)
                {
                    char ch = s[c];
                    if (ch == '"') break;
                    if (ch == '\\') { esc = true; c += c + 1 < en && s[c + 1] == 'u' ? 6 : 2; continue; }   // 원래 ParseString: '\' 다음 글자, 'u' 면 4글자 더 (따옴표라도)
                    c++;
                }
                if (c >= en) return Why("str end");
                Room(ref tape, used, 4);
                if (esc) { tape[used++] = TEsc; tape[used++] = q; }
                else
                {
                    int length = c - st;
                    uint hash = 2166136261;
                    if (length <= 128) for (int i = st; i < c; i++) hash = unchecked((hash ^ s[i]) * 16777619);
                    tape[used++] = TStr; tape[used++] = st; tape[used++] = length; tape[used++] = unchecked((int)hash);
                }
                c++;
                return true;
            }

            // ── 부르는 스레드: 테이프 → 사전·목록 ──
            private object Build(int[] t, ref int i, JsonStringPool strings, BoxCache boxes)
            {
                switch (t[i++])
                {
                    case TObj:
                        {
                            int n = t[i++];
                            var table = new Dictionary<string, object>(n);
                            for (int k = 0; k < n; k++)
                            {
                                string key = BuildString(t, ref i, strings);
                                table[key] = Build(t, ref i, strings, boxes);
                            }
                            return table;
                        }
                    case TArr:
                        {
                            int n = t[i++];
                            var list = new List<object>(n);
                            for (int k = 0; k < n; k++) list.Add(Build(t, ref i, strings, boxes));
                            return list;
                        }
                    case TStr: case TEsc: i--; return BuildString(t, ref i, strings);
                    case TInt: { int v = t[i++]; return boxes != null ? boxes.Get(0, v) : (object)v; }
                    case TFloat: { int b = t[i++]; return boxes != null ? boxes.Get(1, b) : (object)BitConverter.Int32BitsToSingle(b); }
                    case TSlowNum: { pos = t[i++]; return ParseNumber(); }
                    case TTrue: return BoxTrue;
                    case TFalse: return BoxFalse;
                    case TNull: return null;
                }
                throw new TapeReject();
            }

            private string BuildString(int[] t, ref int i, JsonStringPool strings)
            {
                int tag = t[i++];
                if (tag == TStr)
                {
                    int st = t[i++], length = t[i++]; uint hash = unchecked((uint)t[i++]);
                    return strings != null ? strings.Get(s, st, length, hash) : s.Substring(st, length);
                }
                if (tag == TEsc) { pos = t[i++]; return ParseString(); }
                throw new TapeReject();
            }
        }

        // 숫자 상자 다시 쓰기: (종류, 비트) → 상자. 원래 숫자 캐시는 글자열 기준이라 "1.5"·"1.50" 은 따로였지만 값이 같은 바뀌지 않는 상자라 결과는 같다.
        private sealed class BoxCache
        {
            private const int Slots = 1 << 19, Max = Slots / 2;
            private readonly long[] keys = new long[Slots];
            private readonly object[] vals = new object[Slots];
            private int count;
            internal object Get(int kind, int bits)
            {
                long key = ((long)(kind + 1) << 32) | (uint)bits;
                int k = (int)((uint)(bits * -1640531535 ^ kind) & (Slots - 1));
                while (true)
                {
                    long have = keys[k];
                    if (have == key) return vals[k];
                    if (have == 0)
                    {
                        object v = kind == 0 ? (object)bits : (object)BitConverter.Int32BitsToSingle(bits);
                        if (count < Max) { keys[k] = key; vals[k] = v; count++; }
                        return v;
                    }
                    k = (k + 1) & (Slots - 1);
                }
            }
        }
    }
}
