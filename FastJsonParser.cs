using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StutterFix
{
    // 게임의 JSON 해석기(Json.Deserialize)와 같은 결과를 내는 빠른 해석기. 설명과 규칙은 FastJson.cs. 유니티·Harmony 를 쓰지 않는다(검증 도구가 같은 파일을 쓴다).
    internal static partial class FastJsonParser
    {
        internal static Action Progress;   // 긴 해석 중 가끔 부른다(모드: 윈도우 멈춘 창 판정 막기, WindowGhost). 검증 도구에서는 null
        // 원래 해석기는 배열 값 자리에 ':' 가 오면 그 글자를 읽지 않고 null 을 계속 넣어 끝나지 않는다(원래 게임도 같음, 여기도 같게 둠).
        // 검증 도구는 한도를 두어 그런 입력을 알아본다. 게임에서는 int.MaxValue(원래와 같이 메모리가 찰 때까지).
        internal static int ArrayLimit = int.MaxValue;
        internal const string HangMessage = "FastJsonParser: array limit";
        internal static bool PoolStrings;
        internal static bool NumberCache;   // 같은 숫자 글자열의 TryParse·상자 다시 쓰기 (2026-12-14)

        // Json.Deserialize(json) 와 같다 (json 은 null 아님)
        internal static void PlainScratchSet(bool on) { P.PlainScratch = on; }
        internal static bool PlainScratchGet() { return P.PlainScratch; }
        internal static object ParseNumberTextForTest(string w) { return P.ParseNumberText(w); }

        internal static object Parse(string json)
        {
            var parser = new P(json, 0, json.Length, PoolStrings, NumberCache);
            try { return parser.ParseValue(); }
            finally { parser.Pool?.Dispose(); }
        }

        internal static object ParseParallel(string json, int workers, bool pool, bool numbers,
            CancellationToken cancellation, out int chunks)
        {
            var parser = new P(json, 0, json.Length, pool, numbers, cancellation, background: true, workers: workers);
            try { return parser.ParseRoot(); }
            finally { chunks = parser.Chunks; parser.Pool?.Dispose(); }
        }

        private static readonly char[] Boundaries = { '"', '{', '}', '[', ']' };
        private static readonly char[] StringBoundaries = { '"', '\\' };
        private sealed class SplitRejected : Exception { }

        private sealed partial class P
        {
            private readonly string s; private readonly int len; private int pos;
            private readonly bool poolStrings, numberCache, background;
            private readonly CancellationToken cancellation;
            private readonly int workers;
            internal int Chunks;
            internal readonly JsonStringPool Pool;
            internal readonly JsonNumberPool NumCache;
            internal P(string json, int start, int end, bool pool, bool numbers,
                CancellationToken cancellation = default, bool background = false, int workers = 1)
            {
                s = json; pos = start; len = end;
                if (start == 0 && len > 0 && s[0] == (char)0xFEFF) pos = 1;
                this.cancellation = cancellation;
                this.background = background;
                this.workers = workers;
                poolStrings = pool;
                numberCache = numbers;
                if (pool) { try { Pool = new JsonStringPool(); } catch { Pool = null; } }
                if (numbers) NumCache = new JsonNumberPool();
            }

            // StringReader.Peek / Read 와 같은 값. 글자로 바꿀 때 끝(-1)이면 Convert.ToChar(-1) 과 같은 예외.
            private char PeekChar { get { if (pos >= len) return Convert.ToChar(-1); return s[pos]; } }
            private char NextChar { get { if (pos >= len) return Convert.ToChar(-1); return s[pos++]; } }
            private bool AtEnd { get { return pos >= len; } }
            private void Read() { if (pos < len) pos++; }

            // 공백 " \t\n\r" + U+FEFF, 낱말 끝 " \t\n\r{}[],:\"" (게임 해석기의 문자열 상수와 같음. 원래 MiniJSON 에 U+FEFF 를 더한 것)
            private static bool IsWs(char c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == (char)0xFEFF; }
            private static bool IsBreak(char c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '{' || c == '}' || c == '[' || c == ']' || c == ',' || c == ':' || c == '"'; }

            private void EatWhitespace() { while (IsWs(PeekChar)) { Read(); if (AtEnd) break; } }

            private string NextWord()
            {
                int start = pos;
                while (!IsBreak(PeekChar)) { pos++; if (AtEnd) break; }
                return s.Substring(start, pos - start);
            }

            // 0 없음, 1 {, 2 }, 3 [, 4 ], 5 :, 6 ',', 7 문자열, 8 숫자, 9 true, 10 false, 11 null
            private int NextToken()
            {
                EatWhitespace();
                if (AtEnd) return 0;
                char c = PeekChar;
                switch (c)
                {
                    case '{': return 1;
                    case '}': Read(); return 2;
                    case '[': return 3;
                    case ']': Read(); return 4;
                    case ',': Read(); return 6;
                    case '"': return 7;
                    case ':': return 5;
                    case '-': case '0': case '1': case '2': case '3': case '4': case '5': case '6': case '7': case '8': case '9': return 8;
                }
                string w = NextWord();
                if (w == "false") return 10;
                if (w == "true") return 9;
                if (w == "null") return 11;
                return 0;
            }

            internal object ParseValue() { return ParseByToken(NextToken()); }
            internal object ParseRoot()
            {
                int token = NextToken();
                return token == 1 && workers > 1 ? ParseObject(0, root: true) : ParseByToken(token);
            }

            private object ParseByToken(int t, int depth = 0)
            {
                switch (t)
                {
                    case 7: return ParseString();
                    case 8: return ParseNumber();
                    case 1: return ParseObject(depth);
                    case 3: return ParseArray(depth);
                    case 9: return true;
                    case 10: return false;
                    default: return null;
                }
            }

            private void CheckDepth(int depth)
            {
                if (!background) return;
                cancellation.ThrowIfCancellationRequested();
                // A speculative job may see a malformed map that the user
                // never opens. Avoid unrecoverable recursion before fallback.
                if (depth >= 256) throw new SplitRejected();
            }

            // 12-15: 사전·목록을 다 모은 뒤 정확한 크기로 한 번에 만든다(넣는 순서·같은 키 덮어쓰기·열거 순서 같음, 늘리기 할당만 없음).
            internal static bool ExactSize = true;
            private List<KeyValuePair<string, object>>[] kvStack = new List<KeyValuePair<string, object>>[0];
            private List<object>[] arrStack = new List<object>[0];
            private List<KeyValuePair<string, object>> KvScratch(int depth)
            {
                if (depth >= kvStack.Length) Array.Resize(ref kvStack, Math.Max(depth + 1, kvStack.Length * 2 + 4));
                var l = kvStack[depth]; if (l == null) kvStack[depth] = l = new List<KeyValuePair<string, object>>(16); else l.Clear();
                return l;
            }
            private List<object> ArrScratch(int depth)
            {
                if (depth >= arrStack.Length) Array.Resize(ref arrStack, Math.Max(depth + 1, arrStack.Length * 2 + 4));
                var l = arrStack[depth]; if (l == null) arrStack[depth] = l = new List<object>(16); else l.Clear();
                return l;
            }
            private Dictionary<string, object> ParseObject(int depth, bool root = false)
            {
                if (ExactSize && !root) return ParseObjectExact(depth);
                CheckDepth(depth);
                var table = new Dictionary<string, object>();
                Read();   // '{'
                while (true)
                {
                    int t = NextToken();
                    if (t == 0) return null;
                    if (t == 2) return table;
                    if (t == 6) continue;
                    var pg = background ? null : Progress; if (pg != null) pg();
                    string name = ParseString();
                    if (NextToken() != 5) return null;
                    Read();   // ':'
                    int valueToken = NextToken();
                    if (root && valueToken == 3 && len - pos >= 256 * 1024
                        && (name == "actions" || name == "decorations") && ((Tape && TryTapeArray(out var split)) || TrySplitArray(out split)))
                        table[name] = split;
                    else
                        table[name] = ParseByToken(valueToken, depth + 1);
                }
            }

            // 12-21: 이름·값을 깊이별 배열 두 개에 모은다(List<KeyValuePair> 는 구조체 복사·참조 쓰기가 두 번씩이었다). 다 쓴 칸은 비우지 않는다(해석기와 함께 버려짐).
            internal static bool PlainScratch = true;
            private string[][] keyStack = new string[0][];
            private object[][] valStack = new object[0][];
            private Dictionary<string, object> ParseObjectExact(int depth)
            {
                if (PlainScratch) return ParseObjectPlain(depth);
                CheckDepth(depth);
                var kv = KvScratch(depth);
                Read();   // '{'
                while (true)
                {
                    int t = NextToken();
                    if (t == 0) return null;
                    if (t == 2) break;
                    if (t == 6) continue;
                    var pg = background ? null : Progress; if (pg != null) pg();
                    string name = ParseString();
                    if (NextToken() != 5) return null;
                    Read();   // ':'
                    int valueToken = NextToken();
                    var value = ParseByToken(valueToken, depth + 1);
                    kv = kvStack[depth];   // 안쪽 해석이 배열을 키웠을 수 있음(같은 깊이 목록은 그대로)
                    kv.Add(new KeyValuePair<string, object>(name, value));
                }
                var table = new Dictionary<string, object>(kv.Count);
                for (int i = 0; i < kv.Count; i++) table[kv[i].Key] = kv[i].Value;
                kv.Clear();
                return table;
            }

            private Dictionary<string, object> ParseObjectPlain(int depth)
            {
                CheckDepth(depth);
                if (depth >= keyStack.Length)
                {
                    int size = Math.Max(depth + 1, keyStack.Length * 2 + 4);
                    Array.Resize(ref keyStack, size); Array.Resize(ref valStack, size);
                }
                var keys = keyStack[depth]; var vals = valStack[depth];
                if (keys == null) { keyStack[depth] = keys = new string[16]; valStack[depth] = vals = new object[16]; }
                int n = 0;
                Read();   // '{'
                while (true)
                {
                    int t = NextToken();
                    if (t == 0) return null;
                    if (t == 2) break;
                    if (t == 6) continue;
                    var pg = background ? null : Progress; if (pg != null) pg();
                    string name = ParseString();
                    if (NextToken() != 5) return null;
                    Read();   // ':'
                    int valueToken = NextToken();
                    var value = ParseByToken(valueToken, depth + 1);
                    if (n == keys.Length)
                    {
                        Array.Resize(ref keys, n * 2); Array.Resize(ref vals, n * 2);
                        keyStack[depth] = keys; valStack[depth] = vals;
                    }
                    keys[n] = name; vals[n] = value; n++;
                }
                var table = new Dictionary<string, object>(n);
                for (int i = 0; i < n; i++) table[keys[i]] = vals[i];
                return table;
            }

            private List<object> ParseArrayExact(int depth)
            {
                CheckDepth(depth);
                var items = ArrScratch(depth);
                Read();   // '['
                while (true)
                {
                    int t = NextToken();
                    if (t == 0) return null;
                    if (t == 4) break;
                    if (t == 6) continue;
                    if (background && t == 5) throw new SplitRejected();
                    if (background && (items.Count & 255) == 0) cancellation.ThrowIfCancellationRequested();
                    var pg = background ? null : Progress; if (pg != null) pg();
                    var value = ParseByToken(t, depth + 1);
                    items = arrStack[depth];
                    items.Add(value);
                    if (items.Count > ArrayLimit) throw new InvalidOperationException(HangMessage);
                }
                var array = new List<object>(items.Count);
                array.AddRange(items);
                items.Clear();
                return array;
            }

            private List<object> ParseArray(int depth)
            {
                if (ExactSize) return ParseArrayExact(depth);
                CheckDepth(depth);
                var array = new List<object>();
                Read();   // '['
                while (true)
                {
                    int t = NextToken();
                    if (t == 0) return null;
                    if (t == 4) return array;
                    if (t == 6) continue;
                    if (background && t == 5) throw new SplitRejected();
                    if (background && (array.Count & 255) == 0) cancellation.ThrowIfCancellationRequested();
                    var pg = background ? null : Progress; if (pg != null) pg();
                    array.Add(ParseByToken(t, depth + 1));
                    if (array.Count > ArrayLimit) throw new InvalidOperationException(HangMessage);   // 검증 도구용 (기본은 한도 없음)
                }
            }

            // Only split arrays of complete chart objects. Leave MiniJSON's permissive
            // input and exception behavior to the original parser if either pass rejects.
            private bool TrySplitArray(out List<object> merged)
            {
                merged = null;
                int cursor = pos + 1, end = 0, count = 0, total = 0;
                int goal = Math.Max(64 * 1024, s.Length / (workers * 8));
                var ranges = new List<(int Start, int End, int Count)>();
                SkipSpace(ref cursor);
                int start = cursor;
                while (cursor < len && s[cursor] == '{')
                {
                    if ((total & 255) == 0) cancellation.ThrowIfCancellationRequested();
                    if (!ScanObject(ref cursor)) return false;
                    end = cursor;
                    count++; total++;
                    SkipSpace(ref cursor);
                    if (cursor == len) return false;
                    if (s[cursor] == ']') break;
                    if (s[cursor++] != ',') return false;
                    SkipSpace(ref cursor);
                    if (cursor == len || s[cursor] != '{') return false;
                    if (end - start >= goal)
                    {
                        ranges.Add((start, end, count));
                        start = cursor; count = 0;
                    }
                }
                if (count == 0 || cursor == len || s[cursor] != ']' || ranges.Count == 0 || total > ArrayLimit) return false;
                ranges.Add((start, end, count));

                var parsed = new List<object>[ranges.Count];
                var culture = CultureInfo.CurrentCulture;
                try
                {
                    Parallel.For(0, ranges.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellation },
                        i =>
                        {
                            var previous = CultureInfo.CurrentCulture;
                            var range = ranges[i];
                            var shard = new P(s, range.Start, range.End, poolStrings, numberCache, cancellation, background: true);
                            try
                            {
                                CultureInfo.CurrentCulture = culture;
                                parsed[i] = shard.ParseChunk(range.Count);
                            }
                            finally
                            {
                                CultureInfo.CurrentCulture = previous;
                                shard.Pool?.Dispose();
                            }
                        });
                }
                catch (AggregateException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    return false;
                }

                merged = new List<object>(total);
                foreach (var part in parsed) merged.AddRange(part);
                Chunks += ranges.Count;
                pos = cursor + 1;
                return true;
            }

            private List<object> ParseChunk(int count)
            {
                var values = new List<object>(count);
                for (int i = 0; i < count; i++)
                {
                    if (pos >= len || s[pos] != '{') throw new SplitRejected();
                    var value = ParseObject(2);
                    if (value == null) throw new SplitRejected();
                    values.Add(value);
                    if (i == count - 1) break;
                    SkipSpace(ref pos);
                    if (pos >= len || s[pos++] != ',') throw new SplitRejected();
                    SkipSpace(ref pos);
                }
                if (pos != len) throw new SplitRejected();
                return values;
            }

            private void SkipSpace(ref int cursor)
            {
                while (cursor < len && IsWs(s[cursor])) cursor++;
            }

            private bool ScanObject(ref int cursor)
            {
                int depth = 1;
                while (++cursor < len)
                {
                    cursor = s.IndexOfAny(Boundaries, cursor, len - cursor);
                    if (cursor < 0) return false;
                    switch (s[cursor])
                    {
                        case '"':
                            do
                            {
                                cursor++;
                                if (cursor >= len) return false;
                                cursor = s.IndexOfAny(StringBoundaries, cursor, len - cursor);
                                if (cursor < 0) return false;
                                if (s[cursor] == '"') break;
                                cursor++;
                            } while (true);
                            break;
                        case '{': case '[': depth++; break;
                        case '}': case ']':
                            if (--depth == 0)
                            {
                                if (s[cursor] != '}') return false;
                                cursor++;
                                return true;
                            }
                            break;
                    }
                }
                return false;
            }

            private string ParseString()
            {
                Read();   // 여는 따옴표 자리(무슨 글자든 하나 건너뜀)
                // 이스케이프가 없으면 한 번에 잘라 낸다
                int start = pos, i = pos;
                while (i < len) { char c = s[i]; if (c == '"' || c == '\\') break; i++; }
                if (i >= len) { pos = len; return s.Substring(start, len - start); }   // 닫는 따옴표 없이 끝: 끝까지
                if (s[i] == '"') { pos = i + 1; return Pool!=null?Pool.Get(s,start,i-start):s.Substring(start,i-start); }
                var sb = new StringBuilder(s, start, i - start, Math.Max(16, (i - start) * 2));
                pos = i;
                while (true)
                {
                    if (AtEnd) break;
                    char c = NextChar;
                    if (c == '"') break;
                    if (c != '\\') { sb.Append(c); continue; }
                    if (AtEnd) break;
                    c = NextChar;
                    switch (c)
                    {
                        case '"': case '\\': case '/': sb.Append(c); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            {
                                var hex = new StringBuilder();
                                for (int k = 0; k < 4; k++) hex.Append(NextChar);
                                sb.Append((char)(ushort)Convert.ToInt32(hex.ToString(), 16));
                                break;
                            }
                    }
                }
                string decoded=sb.ToString();
                return Pool!=null?Pool.Get(decoded,0,decoded.Length):decoded;
            }

            private object ParseNumber()
            {
                if (NumCache != null)
                {
                    // 같은 낱말은 같은 TryParse 결과: 처음 본 글자열만 원래 함수로 바꾸고 상자에 담은 값을 다시 쓴다(값이 바뀌지 않는 상자)
                    int start = pos;
                    while (!IsBreak(PeekChar)) { pos++; if (AtEnd) break; }
                    object hit = NumCache.Get(s, start, pos - start);
                    if (hit != null) return hit;
                    object v = NumberAt(start, pos - start);
                    NumCache.Put(s, start, pos - start, v);
                    return v;
                }
                return ParseNumberText(NextWord());
            }

            // 12-21: 캐시에 없는 숫자를 글자열을 만들지 않고 게임 mscorlib 과 같은 계산으로(FastFloat). 못 하는 모양이면 원래대로.
            private int numFmt;
            private object NumberAt(int start, int n)
            {
                if (numFmt == 0) numFmt = FastFloat.Ready && FastFloat.CultureOk(NumberFormatInfo.CurrentInfo) ? 1 : -1;
                if (numFmt > 0) { object v = FastFloat.Word(s, start, n); if (v != null) return v; }
                return ParseNumberText(s.Substring(start, n));
            }

            internal static object ParseNumberText(string number)
            {
                if (number.IndexOf('.') == -1)
                {
                    int parsedInt;
                    int.TryParse(number, out parsedInt);
                    return parsedInt;
                }
                float parsedFloat;
                float.TryParse(number, out parsedFloat);
                return parsedFloat;
            }
        }
    }

    // 게임 mscorlib(Mono, 옛 .NET 방식)의 int.TryParse / float.TryParse(글자, 현재 문화권) 와 비트까지 같은 결과를 글자열 없이 낸다.
    //   float: System.Number.ParseNumber(숫자 50자리 버퍼, 앞 0 빼기, 끝 0 자르기, scale) -> NumberToDouble(앞 18자리, 2의 거듭제곱 표 곱하기) -> (float).
    //   표는 그 mscorlib 의 정적 배열을 그대로 읽는다. 표나 함수 모양이 다르면 쓰지 않는다. '-'·숫자·'.' 만 있는 24자 이하 낱말만, 나머지는 null(원래 길).
    internal static class FastFloat
    {
        internal static bool Enabled = true;
        internal static long Fast, Fallback;
        private static ulong[] v10, v16; private static int[] e10, e16;
        private static readonly bool ok = Init();
        internal static bool Ready { get { return ok && Enabled; } }
        internal static object Original(string w) { return FastJsonParser.ParseNumberTextForTest(w); }

        private static bool Init()
        {
            try
            {
                var t = typeof(object).Assembly.GetType("System.Number");
                if (t == null || t.GetMethod("NumberBufferToDouble", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static) == null
                    || t.GetMethod("NumberToSingle", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static) != null) return false;
                Func<string, Array> get = n => (Array)t.GetField(n, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
                Array a = get("s_rgval64Power10"), b = get("s_rgexp64Power10"), c = get("s_rgval64Power10By16"), d = get("s_rgexp64Power10By16");
                if (a.Length < 30 || b.Length < 15 || c.Length < 42 || d.Length < 21) return false;
                v10 = new ulong[a.Length]; for (int i = 0; i < a.Length; i++) v10[i] = Convert.ToUInt64(a.GetValue(i));
                v16 = new ulong[c.Length]; for (int i = 0; i < c.Length; i++) v16[i] = Convert.ToUInt64(c.GetValue(i));
                e10 = new int[b.Length]; for (int i = 0; i < b.Length; i++) e10[i] = Convert.ToInt32(b.GetValue(i));
                e16 = new int[d.Length]; for (int i = 0; i < d.Length; i++) e16[i] = Convert.ToInt32(d.GetValue(i));
                return v10[0] == 0xA000000000000000UL && e10[0] == 4;
            }
            catch { return false; }
        }

        internal static bool CultureOk(NumberFormatInfo f)
        {
            if (f == null || f.NumberDecimalSeparator != "." || f.NegativeSign != "-" || f.PositiveSign != "+") return false;
            foreach (char c in f.NumberGroupSeparator) if (c == '.' || c == '-' || c == '+' || (c >= '0' && c <= '9')) return false;
            return f.NumberGroupSeparator.Length > 0;
        }

        private static ulong Mul64Lossy(ulong a, ulong b, ref int pexp)
        {
            ulong num = (ulong)(uint)(a >> 32) * (uint)(b >> 32) + (((ulong)(uint)(a >> 32) * (uint)b) >> 32) + (((ulong)(uint)a * (uint)(b >> 32)) >> 32);
            if ((num & 0x8000000000000000UL) == 0) { num <<= 1; pexp--; }
            return num;
        }

        // 낱말 -> 상자에 담은 int/float, 이 길로 못 하면 null
        internal static object Word(string s, int st, int len)
        {
            int kind, bits;
            if (!Raw(s, st, len, out kind, out bits)) return null;
            return kind == 0 ? (object)bits : (object)BitConverter.Int32BitsToSingle(bits);
        }

        // kind 0 = int (bits 가 값), 1 = float (bits 가 float 비트). 할당 없음
        internal static bool Raw(string s, int st, int len, out int kind, out int bits)
        {
            kind = 0; bits = 0;
            if (len <= 0 || len > 24) { Fallback++; return false; }
            int i = st, end = st + len; bool neg = false;
            if (s[i] == '-') { neg = true; i++; }
            bool point = false, nonZero = false, any = false;
            int stored = 0, last = 0, scale = 0;
            ulong hi = 0, lo = 0; int hiN = 0, loN = 0;   // 앞 9자리, 다음 9자리 (NumberToDouble 이 쓰는 18자리)
            for (; i < end; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    any = true;
                    if (c != '0' || nonZero)
                    {
                        if (stored < 50)
                        {
                            if (stored < 9) { hi = hi * 10 + (uint)(c - '0'); hiN++; }
                            else if (stored < 18) { lo = lo * 10 + (uint)(c - '0'); loN++; }
                            stored++;
                            if (c != '0') last = stored;
                        }
                        if (!point) scale++;
                        nonZero = true;
                    }
                    else if (point) scale--;
                }
                else if (c == '.' && !point) point = true;
                else { Fallback++; return false; }
            }
            if (!any) { Fallback++; return false; }
            if (!point)
            {
                // int.TryParse(Integer): 9자리까지만 (넘침 없음)
                if (len - (neg ? 1 : 0) > 9) { Fallback++; return false; }
                int v = 0; for (int k = neg ? st + 1 : st; k < end; k++) v = v * 10 + (s[k] - '0');
                Fast++; kind = 0; bits = neg ? -v : v; return true;
            }
            if (!nonZero) { scale = 0; }
            Fast++;
            if (last == 0) { kind = 1; return true; }   // NumberToDouble 0.0 -> NumberBufferToDouble 0.0 (부호 없음)
            // 끝 0 자르기: 저장한 앞 18자리 중 last 뒤의 것은 0 이므로 자리 수만 맞춘다
            int total = last, remaining = total;
            int c1 = Math.Min(remaining, 9); remaining -= c1;
            ulong val = hi; for (int k = c1; k < hiN; k++) val /= 10;   // 앞 블록이 last 보다 길면(끝 0) 줄인다
            if (remaining > 0)
            {
                int c2 = Math.Min(remaining, 9); remaining -= c2;
                ulong l2 = lo; for (int k = c2; k < loN; k++) l2 /= 10;
                uint mult = (uint)(v10[c2 - 1] >> (64 - e10[c2 - 1]));
                val = (ulong)(uint)val * mult + l2;
            }
            int sc = scale - (total - remaining), abs = sc < 0 ? -sc : sc;
            if (abs >= 352) { Fast--; Fallback++; return false; }
            int pexp = 64;
            if ((val & 0xFFFFFFFF00000000UL) == 0) { val <<= 32; pexp -= 32; }
            if ((val & 0xFFFF000000000000UL) == 0) { val <<= 16; pexp -= 16; }
            if ((val & 0xFF00000000000000UL) == 0) { val <<= 8; pexp -= 8; }
            if ((val & 0xF000000000000000UL) == 0) { val <<= 4; pexp -= 4; }
            if ((val & 0xC000000000000000UL) == 0) { val <<= 2; pexp -= 2; }
            if ((val & 0x8000000000000000UL) == 0) { val <<= 1; pexp--; }
            int idx = abs & 0xF;
            if (idx != 0)
            {
                int me = e10[idx - 1];
                pexp += sc < 0 ? -me + 1 : me;
                val = Mul64Lossy(val, v10[idx + (sc < 0 ? 15 : 0) - 1], ref pexp);
            }
            idx = abs >> 4;
            if (idx != 0)
            {
                int me = e16[idx - 1];
                pexp += sc < 0 ? -me + 1 : me;
                val = Mul64Lossy(val, v16[idx + (sc < 0 ? 21 : 0) - 1], ref pexp);
            }
            if (((int)val & 0x400) != 0)
            {
                ulong r = val + 1023 + (ulong)(((int)val >> 11) & 1);
                if (r < val) { r = (r >> 1) | 0x8000000000000000UL; pexp++; }
                val = r;
            }
            pexp += 1022;
            val = pexp <= 0 ? ((pexp == -52 && val >= 9223372036854775896UL) ? 1UL : (pexp > -52 ? val >> (-pexp + 11 + 1) : 0UL))
                : (pexp < 2047 ? ((ulong)((long)pexp << 52) + ((val >> 11) & 0xFFFFFFFFFFFFFUL)) : 9218868437227405312UL);
            if (neg) val |= 0x8000000000000000UL;
            double d = BitConverter.Int64BitsToDouble((long)val);
            if (double.IsInfinity(d) || double.IsNaN(d)) { kind = 1; return true; }
            if (d == 0.0) d = 0.0;
            float f = (float)d;
            if (float.IsInfinity(f)) { kind = 1; return true; }
            kind = 1; bits = BitConverter.SingleToInt32Bits(f); return true;
        }
    }

    // 숫자 낱말 -> 상자에 담은 int/float. 열린 주소 해시, 글자열 길이 24 이하, 4만 개까지.
    internal sealed class JsonNumberPool
    {
        private const int Slots=1<<16, Max=40000, MaxLen=24;
        private readonly int[] slot=new int[Slots];
        private readonly int[] off=new int[Max]; private string src;
        private readonly object[] val=new object[Max];
        private int count; private readonly byte[] lens=new byte[Max];
        private static uint Hash(string s,int st,int len){uint h=2166136261;for(int i=0;i<len;i++)h=unchecked((h^s[st+i])*16777619);return h;}
        internal object Get(string s,int st,int len)
        {
            if(len>MaxLen||len==0)return null;
            int k=(int)(Hash(s,st,len)&(Slots-1));
            for(int probe=0;probe<32;probe++,k=(k+1)&(Slots-1))
            {
                int n=slot[k];if(n==0)return null;
                int o=off[n-1];
                if(lens[n-1]==len&&(ReferenceEquals(s,src)?string.CompareOrdinal(s,st,src,o,len)==0:false))return val[n-1];
            }
            return null;
        }
        internal void Put(string s,int st,int len,object v)
        {
            if(len>MaxLen||len==0||count>=Max)return;
            int k=(int)(Hash(s,st,len)&(Slots-1));
            for(int probe=0;probe<32;probe++,k=(k+1)&(Slots-1))
                if(slot[k]==0){if(src==null)src=s;else if(!ReferenceEquals(src,s))return;off[count]=st;lens[count]=(byte)len;val[count]=v;slot[k]=++count;return;}
        }
    }
}
