using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StutterFix
{
    // 게임의 JSON 해석기(Json.Deserialize)와 같은 결과를 내는 빠른 해석기. 설명과 규칙은 FastJson.cs. 유니티·Harmony 를 쓰지 않는다(검증 도구가 같은 파일을 쓴다).
    internal static class FastJsonParser
    {
        internal static Action Progress;   // 긴 해석 중 가끔 부른다(모드: 윈도우 멈춘 창 판정 막기, WindowGhost). 검증 도구에서는 null
        // 원래 해석기는 배열 값 자리에 ':' 가 오면 그 글자를 읽지 않고 null 을 계속 넣어 끝나지 않는다(원래 게임도 같음, 여기도 같게 둠).
        // 검증 도구는 한도를 두어 그런 입력을 알아본다. 게임에서는 int.MaxValue(원래와 같이 메모리가 찰 때까지).
        internal static int ArrayLimit = int.MaxValue;
        internal const string HangMessage = "FastJsonParser: array limit";
        internal static bool PoolStrings;
        internal static bool NumberCache;   // 같은 숫자 글자열의 TryParse·상자 다시 쓰기 (2026-12-14)

        // Json.Deserialize(json) 와 같다 (json 은 null 아님)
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

        private sealed class P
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
                        && (name == "actions" || name == "decorations") && TrySplitArray(out var split))
                        table[name] = split;
                    else
                        table[name] = ParseByToken(valueToken, depth + 1);
                }
            }

            private Dictionary<string, object> ParseObjectExact(int depth)
            {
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
                    string w = s.Substring(start, pos - start);
                    object v = ParseNumberText(w);
                    NumCache.Put(s, start, pos - start, v);
                    return v;
                }
                return ParseNumberText(NextWord());
            }

            private static object ParseNumberText(string number)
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

    // 숫자 낱말 -> 상자에 담은 int/float. 열린 주소 해시, 글자열 길이 24 이하, 4만 개까지.
    internal sealed class JsonNumberPool
    {
        private const int Slots=1<<16, Max=40000, MaxLen=24;
        private readonly int[] slot=new int[Slots];
        private readonly string[] text=new string[Max];
        private readonly object[] val=new object[Max];
        private int count;
        private static uint Hash(string s,int st,int len){uint h=2166136261;for(int i=0;i<len;i++)h=unchecked((h^s[st+i])*16777619);return h;}
        internal object Get(string s,int st,int len)
        {
            if(len>MaxLen||len==0)return null;
            int k=(int)(Hash(s,st,len)&(Slots-1));
            for(int probe=0;probe<32;probe++,k=(k+1)&(Slots-1))
            {
                int n=slot[k];if(n==0)return null;
                string t=text[n-1];
                if(t.Length==len&&string.CompareOrdinal(s,st,t,0,len)==0)return val[n-1];
            }
            return null;
        }
        internal void Put(string s,int st,int len,object v)
        {
            if(len>MaxLen||len==0||count>=Max)return;
            int k=(int)(Hash(s,st,len)&(Slots-1));
            for(int probe=0;probe<32;probe++,k=(k+1)&(Slots-1))
                if(slot[k]==0){text[count]=s.Substring(st,len);val[count]=v;slot[k]=++count;return;}
        }
    }
}
