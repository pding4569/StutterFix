using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // 맵 파일(.adofai) 읽기를 빠르게: 게임의 JSON 해석기(Assembly-CSharp-firstpass 의 Json.Deserialize, MiniJSON 변형)와
    // 똑같은 결과를 내는 해석기로 바꾼다.
    //
    // 원래 해석기는 StringReader 로 한 글자씩 Peek/Read(가상 호출)하고, 글자마다 Convert.ToChar 와 문자열 IndexOf 를 부르고,
    // 모든 문자열·숫자를 StringBuilder 에 한 글자씩 붙인다. Arche(42MB) 맵 파일 읽기가 6.4초였다.
    // 여기서는 문자열을 위치 번호로 직접 읽는다. 규칙은 IL 그대로 옮겼다(2026-09-26 확인):
    //   공백 = ' ' '\t' '\n' '\r' U+FEFF, 낱말 끝 = ' ' '\t' '\n' '\r' { } [ ] , : "
    //   토큰: '{' '[' '"' ':' 숫자·'-' 는 읽지 않고, '}' ']' ',' 는 하나 읽고. 그 밖은 낱말을 읽어 true/false/null, 아니면 없음(0)
    //   객체: 키는 무조건 ParseString(첫 글자 건너뜀), ':' 가 아니면 null, 같은 키는 덮어씀. 배열: ',' 는 넘김, 없음이면 null
    //   문자열: 따옴표나 끝까지. 이스케이프 \" \\ \/ \b \f \n \r \t \uXXXX, 그 밖(\s 등)은 버림. 끝에서 \ 뒤가 없으면 거기까지
    //   숫자: 낱말에 '.' 이 없으면 int.TryParse, 있으면 float.TryParse (실패하면 0), 상자에 담은 Int32 / Single
    //   파일 끝에서 글자를 보려 하면 원래처럼 Convert.ToChar(-1) 이 OverflowException 을 던진다(잘린 파일 등). 맨 앞 BOM 하나는 건너뜀.
    // 검증: 맵 폴더의 .adofai 전부와 잘라 낸 조각들을 원래 해석기와 결과(형식, 값, 키 순서, 예외 종류)까지 비교.
    internal static partial class FastJson
    {
        internal static bool Enabled = true;
        internal static bool Snapshot;   // JSON 결과 디스크 캐시(기본 끔, 12-14: 해석보다 느림)
        internal static int MinLength = 16 * 1024;   // 작은 JSON(설정 등)은 원래대로
        internal static long Parses; internal static double LastMs;

        internal static void Install(Harmony h)
        {
            try
            {
                Type json = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "Assembly-CSharp-firstpass") continue;
                    Type[] types; try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                    json = types.FirstOrDefault(t => t.Name == "Json" && t.GetMethod("Deserialize", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null) != null);
                }
                var m = json == null ? null : json.GetMethod("Deserialize", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                if (m == null || m.ReturnType != typeof(object)) { Lg.I("[맵 파일 읽기] 빠른 해석기: 게임 코드 모양이 달라 끔"); return; }
                // 개발자용 대조: 원래 해석기 본체(Json 안의 Parser.Parse, 패치하지 않은 것)
                var parser = json.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(t => t.Name == "Parser");
                origParse = parser == null ? null : parser.GetMethod("Parse", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
                h.Patch(m, prefix: new HarmonyMethod(typeof(FastJson), nameof(Prefix)));
                var load = AccessTools.Method(typeof(ADOFAI.LevelData), "LoadLevel",
                    new[] { typeof(string), typeof(ADOFAI.LoadResult).MakeByRefType() });
                if (load != null)
                    h.Patch(load, prefix: new HarmonyMethod(typeof(FastJson), nameof(SourcePrefix)),
                        finalizer: new HarmonyMethod(typeof(FastJson), nameof(SourceFinalizer)));
                var name = AccessTools.Method(typeof(ADOFAI.LevelData), "GetCustomLevelName", new[] { typeof(string) });
                if (name != null)
                    h.Patch(name, prefix: new HarmonyMethod(typeof(FastJson), nameof(NamePrefix)),
                        finalizer: new HarmonyMethod(typeof(FastJson), nameof(NameFinalizer)));
                InstallPrefetch(h);
                Lg.I("[맵 파일 읽기] 빠른 JSON 해석기 설치 (" + json.FullName + ")");
            }
            catch (Exception ex) { Lg.I("[맵 파일 읽기] 빠른 해석기 설치 실패: " + ex.Message); }
        }

        private static MethodInfo origParse;
        private static bool devChecked;
        [ThreadStatic] private static string sourcePath;
        [ThreadStatic] private static string namePath;

        public static void SourcePrefix(string __0, out (string Path, bool Remembered) __state)
        {
            __state = (sourcePath, rememberedThisLoad);
            sourcePath = null;
            rememberedThisLoad = false;
            adoptedDom = null;
            adoptedRequest = null;
            if (ADOBase.isInternalLevel || ADOBase.isBundleLevel)
            {
                ForgetRequest();
                ForgetHandOff();
                return;
            }
            sourcePath = __0;
            if (pending != null && !SamePath(pending.Path, sourcePath)) ForgetRequest();
#if AUTOTEST
            BeginLoadPAudit(__0);
#endif
        }

        public static Exception SourceFinalizer((string Path, bool Remembered) __state, bool __result, Exception __exception)
        {
            if (sourcePath != null)
            {
#if AUTOTEST
                EndLoadPAudit(__result, __exception);
#endif
                FinishPrefetch(sourcePath);
                ForgetHandOff();
            }
            sourcePath = __state.Path;
            rememberedThisLoad = __state.Remembered;
            return __exception;
        }

        public static bool Prefix(string __0, ref object __result)
        {
            if (!Enabled || __0 == null || __0.Length < MinLength) return true;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            string key=null;var cache=Snapshot?AssetDiskCache.Store:null;
            if(cache!=null&&sourcePath!=null)
            {
                try
                {
                    key=PersistentBlobCache.Key(sourcePath,"json-v1/"+JsonSnapshot.Fingerprint(__0));
                    byte[] snapshot;
                    if(cache.TryRead(key,out snapshot))
                    {
                        __result=JsonSnapshot.Decode(snapshot);
                        System.Threading.Interlocked.Increment(ref AssetDiskCache.JsonHits);
                        LastMs=(System.Diagnostics.Stopwatch.GetTimestamp()-t0)*1000.0/System.Diagnostics.Stopwatch.Frequency;
                        Parses++;return false;
                    }
                }
                catch{}
            }
            string path = sourcePath ?? namePath;
            if (TakePrefetched(path, __0, sourcePath != null, out var prefetched))
            {
                __result = prefetched;
                if (sourcePath != null) ForgetHandOff();
                RememberLoadedName(__result);
                LastMs = Elapsed(t0);
                Parses++;
                return false;
            }
            if (sourcePath != null && handText != null)
            {
                string ht = handText, hp = handPath;
                object hd = handDom;
                ForgetHandOff();
                if (SamePath(hp, sourcePath) && string.Equals(ht, __0, StringComparison.Ordinal))
                {
                    __result = hd;
                    HandOffs++;
                    RememberLoadedName(__result);
                    LastMs = Elapsed(t0);
                    Parses++;
                    return false;
                }
            }
#if AUTOTEST
            long mainParseStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            __result = Parse(__0);   // 예외도 원래처럼 부른 쪽으로 간다
#if AUTOTEST
            RecordMainParse(mainParseStart);
#endif
            if (NameMemo && namePath != null && sourcePath == null && __0.Length >= HandMin)
            {
                handPath = namePath;
                handText = __0;
                handDom = __result;
            }
            RememberLoadedName(__result);
            if(key!=null)try
            {
                if(key==PersistentBlobCache.Key(sourcePath,"json-v1/"+JsonSnapshot.Fingerprint(__0))&&cache.Write(key,JsonSnapshot.Encode(__result)))System.Threading.Interlocked.Increment(ref AssetDiskCache.JsonWrites);
            }catch{}
            LastMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Parses++;
            if (Edition.Dev && !devChecked && origParse != null && __0.Length >= 1000000) { devChecked = true; DevCompare(__0, __result); }   // 맵 파일(1MB 넘는 것)로
            return false;
        }

        // 개발자용: 이번 실행의 첫 큰 파일을 원래 해석기로도 읽어 결과 전체(형식, 값, 키 순서)를 비교
        private static void DevCompare(string text, object fast)
        {
            try
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                object orig = origParse.Invoke(null, new object[] { text });
                double origMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                string diff = Diff(orig, fast, "$");
                Lg.I(string.Format("[맵 파일 읽기] 원래 해석기와 대조({0}만 글자): {1} | 빠른 해석기 {2:F0}ms, 원래 {3:F0}ms",
                    text.Length / 10000, diff == null ? "결과 전부 같음" : "다름 " + diff, LastMs, origMs));
            }
            catch (Exception ex) { Lg.I("[맵 파일 읽기] 원래 해석기와 대조 실패: " + (ex.InnerException ?? ex).Message); }
        }

        private static string Diff(object a, object b, string path)
        {
            if (a == null || b == null) return a == null && b == null ? null : path + " null 한쪽만";
            if (a.GetType() != b.GetType()) return path + " 형식 " + a.GetType().Name + " / " + b.GetType().Name;
            var da = a as System.Collections.IDictionary;
            if (da != null)
            {
                var db = (System.Collections.IDictionary)b;
                if (da.Count != db.Count) return path + " 키 수";
                var ea = da.GetEnumerator(); var eb = db.GetEnumerator();
                while (ea.MoveNext() && eb.MoveNext())
                {
                    if (!Equals(ea.Key, eb.Key)) return path + " 키 순서 " + ea.Key + " / " + eb.Key;
                    var r = Diff(ea.Value, eb.Value, path + "." + ea.Key); if (r != null) return r;
                }
                return null;
            }
            var la = a as System.Collections.IList;
            if (la != null)
            {
                var lb = (System.Collections.IList)b;
                if (la.Count != lb.Count) return path + " 길이";
                for (int i = 0; i < la.Count; i++) { var r = Diff(la[i], lb[i], path + "[" + i + "]"); if (r != null) return r; }
                return null;
            }
            if (a is float) return BitConverter.ToInt32(BitConverter.GetBytes((float)a), 0) == BitConverter.ToInt32(BitConverter.GetBytes((float)b), 0) ? null : path + " 실수";
            if (a is string) return string.Equals((string)a, (string)b, StringComparison.Ordinal) ? null : path + " 문자열";
            return a.Equals(b) ? null : path + " 값";
        }

        // 일시정지 메뉴(PauseMenu.GenerateButtons)가 곡 이름을 얻으려고 LevelData.GetCustomLevelName(path) 로 맵 파일 전체를 다시 읽고 해석한다
        // (12-14 Arche 맵 열기 표본 5.1% = 약 1.4초). 맵을 열 때 같은 파일을 해석한 직후(Decode 전) settings 의 song·artist 값을 기억해 두고,
        // 같은 파일(전체 경로·크기·수정 시각)이면 원래 함수와 같은 계산으로 돌려준다. 키가 없거나 다른 파일이면 원래 함수.
        internal static bool NameMemo = true; internal static long NameHits, HandOffs;
        private static string handPath, handText;
        private static object handDom;
        internal static int HandMin = 1 << 20;
        internal static void ForgetHandOff() { handPath = null; handText = null; handDom = null; }

        private static void RememberLoadedName(object dom)
        {
            if (!NameMemo || sourcePath == null || rememberedThisLoad) return;
            rememberedThisLoad = true;
            RememberName(sourcePath, dom);
        }

        [ThreadStatic] private static bool rememberedThisLoad;
        private static string memoPath; private static long memoLen, memoTicks; private static string memoSong, memoArtist;
        private static LevelFileStamp memoReadStamp;
        internal static void RememberName(string path, object dom)
        {
            memoPath = null;
            try
            {
                var d = dom as Dictionary<string, object>; object so; if (d == null || !d.TryGetValue("settings", out so)) return;
                var st = so as Dictionary<string, object>; object song, artist; if (st == null || !st.TryGetValue("song", out song) || !st.TryGetValue("artist", out artist)) return;
                var fi = new System.IO.FileInfo(path); if (!fi.Exists) return;
                memoReadStamp = adoptedRequest?.Stamp ?? default;
                memoLen = fi.Length; memoTicks = fi.LastWriteTimeUtc.Ticks; memoSong = song as string; memoArtist = artist as string; memoPath = fi.FullName;
            }
            catch { memoPath = null; }
        }

        public static Exception NameFinalizer(string __state, Exception __exception)
        {
#if AUTOTEST
            EndTitleAudit(__exception);
#endif
            namePath = __state;
            return __exception;
        }
        public static bool NamePrefix(string __0, ref string __result, out string __state)
        {
            __state = namePath;
            namePath = NameMemo || Prefetch ? __0 : null;
#if AUTOTEST
            BeginTitleAudit(__0);
#endif
            if (!NameMemo || memoPath == null || __0 == null) return !(TitleScan && __0 != null && TryTitleScan(__0, ref __result));
            try
            {
                var fi = new System.IO.FileInfo(__0);
                if (!fi.Exists || !string.Equals(fi.FullName, memoPath, StringComparison.Ordinal) || fi.Length != memoLen || fi.LastWriteTimeUtc.Ticks != memoTicks) return !(TitleScan && TryTitleScan(__0, ref __result));
                if (memoReadStamp.Valid && !memoReadStamp.Matches(LevelFileStamp.ReadPath(fi.FullName, checkVolume: false))) return !(TitleScan && TryTitleScan(__0, ref __result));
                // 원래 LevelData.GetCustomLevelName 의 계산 그대로
                string text; string text2 = memoSong; string text3 = memoArtist;
                if (string.IsNullOrEmpty(text2)) text = "";
                else if (string.IsNullOrEmpty(text3)) text = text2;
                else
                {
                    string text4 = text3.Trim();
                    if (text4.EndsWith(")")) { int num = text4.IndexOf("("); if (num > 0) text4 = text4.Substring(0, num).Trim(); }
                    text = text4 + " - " + text2;
                }
                __result = RDUtils.RemoveRichTags(text); NameHits++;
                return false;
            }
            catch { return true; }
        }

        // 12-16 LoadBTitleScan: 일시정지 메뉴(PauseMenu.GenerateButtons)가 곡 이름 하나 때문에 맵 파일 전체를 해석하던 것(Arche 약 0.8초,
        // 미리 해석이 있으면 그 해석이 끝날 때까지 기다림)을, 맨 위 "settings" 값만 같은 해석기로 읽어 같은 계산을 한다.
        // 맨 위 구조는 글자열·괄호만 건너뛰며 훑는다. 키에 \ 가 있거나 모양이 다르면 원래 길로.
        internal static bool TitleScan = true, TitleEarly = true, TitleVerify; internal static long TitleScanHits, TitleEarlyHits;
        internal static bool TryTitleScan(string path, ref string result)
        {
            try
            {
                string text = ReadLevelText(path, null);
                if (text == null) return false;
                // 미리 읽기가 같은 글자(같은 파일 확인 뒤 돌려준 바로 그 문자열)로 미리 계산해 두었으면 그것을 쓴다(장면 불러오기 프레임 Arche 약 0.1초)
                var req = pending;
                if (TitleEarly && req != null && ReferenceEquals(req.Text, text) && req.Title is System.Threading.Tasks.Task<string> early)
                {
                    string got = early.Result;
                    if (got != null)
                    {
#if AUTOTEST
                        if (TitleVerify) { bool okm = TitleFromText(text, out string main); Lg.I("[맵 미리 읽기] 곡 이름 미리 계산 대조: " + (okm && main == got ? "같음" : "다름 (" + main + " / " + got + ")")); }
#endif
                        result = got; TitleScanHits++; TitleEarlyHits++; return true;
                    }
                }
                if (!TitleFromText(text, out string name)) return false;
                result = name; TitleScanHits++;
                return true;
            }
            catch { return false; }
        }
        internal static bool TitleFromText(string text, out string name)
        {
            name = null;
            int n = text.Length, i = 0;
            while (i < n && char.IsWhiteSpace(text[i])) i++;
            if (i >= n || text[i] != '{') return false;
            i++;
            int setStart = -1, setEnd = -1;
            while (true)
            {
                while (i < n && (char.IsWhiteSpace(text[i]) || text[i] == ',')) i++;
                if (i >= n) return false;
                if (text[i] == '}') break;
                if (text[i] != '"') return false;
                int ks = ++i;
                while (i < n && text[i] != '"') { if (text[i] == '\\') return false; i++; }
                if (i >= n) return false;
                bool isSettings = i - ks == 8 && string.CompareOrdinal(text, ks, "settings", 0, 8) == 0;
                i++;
                while (i < n && char.IsWhiteSpace(text[i])) i++;
                if (i >= n || text[i] != ':') return false;
                i++;
                while (i < n && char.IsWhiteSpace(text[i])) i++;
                int vs = i;
                if (!SkipValue(text, ref i)) return false;
                if (isSettings) { setStart = vs; setEnd = i; }
            }
            if (setStart < 0) return false;
            var obj = FastJsonParser.Parse(text.Substring(setStart, setEnd - setStart)) as Dictionary<string, object>;
            if (obj == null || !obj.ContainsKey("song") || !obj.ContainsKey("artist")) return false;
            // 원래 LevelData.GetCustomLevelName 의 계산 그대로
            string text2 = obj["song"] as string; string text3 = obj["artist"] as string; string t;
            if (string.IsNullOrEmpty(text2)) t = "";
            else if (string.IsNullOrEmpty(text3)) t = text2;
            else
            {
                string text4 = text3.Trim();
                if (text4.EndsWith(")")) { int num = text4.IndexOf("("); if (num > 0) text4 = text4.Substring(0, num).Trim(); }
                t = text4 + " - " + text2;
            }
            name = RDUtils.RemoveRichTags(t);
            return true;
        }
        static bool SkipValue(string s, ref int i)
        {
            int n = s.Length, depth = 0;
            while (i < n)
            {
                char c = s[i];
                if (c == '"')
                {
                    i++;
                    while (i < n && s[i] != '"') { if (s[i] == '\\') i++; i++; }
                    if (i >= n) return false;
                    i++;
                    if (depth == 0) return true;
                    continue;
                }
                if (c == '{' || c == '[') { depth++; i++; continue; }
                if (c == '}' || c == ']')
                {
                    if (depth == 0) return true;   // 원시 값 뒤 바로 닫힘
                    depth--; i++;
                    if (depth == 0) return true;
                    continue;
                }
                if (depth == 0 && c == ',') return true;
                i++;
            }
            return false;
        }

        internal static object Parse(string json) { return FastJsonParser.Parse(json); }
    }
}
