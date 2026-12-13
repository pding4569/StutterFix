using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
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
    internal static class FastJson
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
                var ld=AccessTools.TypeByName("ADOFAI.LevelData")??AccessTools.TypeByName("LevelData");
                if(ld!=null)foreach(var load in ld.GetMethods(AccessTools.all))
                    if(load.DeclaringType==ld&&load.Name=="LoadLevel"&&!load.IsAbstract&&!load.ContainsGenericParameters)
                        h.Patch(load,prefix:new HarmonyMethod(typeof(FastJson),nameof(SourcePrefix)),finalizer:new HarmonyMethod(typeof(FastJson),nameof(SourceFinalizer)));
                var gn=ld==null?null:ld.GetMethod("GetCustomLevelName",BindingFlags.Public|BindingFlags.Static,null,new[]{typeof(string)},null);
                var dl=AccessTools.Method(typeof(scnCLS),"DisplayLevel",new[]{typeof(string)});
                if(dl!=null)h.Patch(dl,postfix:new HarmonyMethod(typeof(FastJson),nameof(DisplayLevelPostfix)));
                if(gn!=null&&gn.ReturnType==typeof(string))h.Patch(gn,prefix:new HarmonyMethod(typeof(FastJson),nameof(NamePrefix)),finalizer:new HarmonyMethod(typeof(FastJson),nameof(NameFinalizer)));
                Lg.I("[맵 파일 읽기] 빠른 JSON 해석기 설치 (" + json.FullName + ")");
            }
            catch (Exception ex) { Lg.I("[맵 파일 읽기] 빠른 해석기 설치 실패: " + ex.Message); }
        }

        private static MethodInfo origParse;
        private static bool devChecked;
        [ThreadStatic] private static string sourcePath;
        public static void SourcePrefix(object[] __args,out string __state)
        {
            __state=sourcePath;sourcePath=null;rememberedThisLoad=false;
            if(!(Snapshot&&AssetDiskCache.Store!=null)&&!NameMemo)return;
            try{foreach(var arg in __args)if(arg is string path&&path.Length<32768&&System.IO.File.Exists(path)){sourcePath=path;break;}}catch{}
        }
        public static Exception SourceFinalizer(string __state,Exception __exception){sourcePath=__state;return __exception;}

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
            {
                // 맵 고르기 화면에서 미리 해석한 같은 글자열이면 그 결과(아직 아무도 쓰지 않음)를 쓴다. 해석 중이면 끝날 때까지 기다린다.
                object pd;
                if(TakePrefetched(__0,out pd))
                {
                    __result=pd;PrefetchHits++;
                    if(inNameLookup&&sourcePath==null&&__0.Length>=HandMin){handText=__0;handDom=__result;}   // 이름 조회는 읽기만: 맵 읽기에 넘긴다
                    if(NameMemo&&sourcePath!=null&&!rememberedThisLoad){rememberedThisLoad=true;RememberName(sourcePath,__result);}
                    LastMs=(System.Diagnostics.Stopwatch.GetTimestamp()-t0)*1000.0/System.Diagnostics.Stopwatch.Frequency;Parses++;return false;
                }
            }
            if(sourcePath!=null&&handText!=null)
            {
                // 이름 조회가 방금 해석한 같은 글자열: 그 결과를 넘긴다(이름 조회는 읽기만 했다). 한 번만.
                string ht=handText;object hd=handDom;handText=null;handDom=null;
                if(ht.Length==__0.Length&&string.Equals(ht,__0,StringComparison.Ordinal))
                {
                    __result=hd;HandOffs++;
                    if(NameMemo&&!rememberedThisLoad){rememberedThisLoad=true;RememberName(sourcePath,__result);}
                    LastMs=(System.Diagnostics.Stopwatch.GetTimestamp()-t0)*1000.0/System.Diagnostics.Stopwatch.Frequency;Parses++;return false;
                }
            }
            __result = Parse(__0);   // 예외도 원래처럼 부른 쪽으로 간다
            if(inNameLookup&&sourcePath==null&&__0.Length>=HandMin){handText=__0;handDom=__result;}else if(handText!=null&&sourcePath==null){handText=null;handDom=null;}
            if(NameMemo&&sourcePath!=null&&!rememberedThisLoad){rememberedThisLoad=true;RememberName(sourcePath,__result);}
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
        private static string handText; private static object handDom; internal static int HandMin = 1 << 20;
        internal static void ForgetHandOff() { handText = null; handDom = null; }

        // ── 맵 고르기 화면에서 미리 해석 ──
        // scnCLS.DisplayLevel 로 맵이 0.5초 넘게 선택돼 있으면 작업 스레드가 게임과 같은 방식(File.ReadAllText + PlayerPrefsJson.DefaultLevelEncoding)으로
        // 읽고 같은 해석기로 해석해 둔다. 맵을 열 때 Json.Deserialize 글자열이 완전히 같으면 그 결과를 한 번만 쓴다(이름 조회 -> 맵 읽기로 이어짐).
        internal static bool Prefetch = true; internal static long PrefetchHits, PrefetchRuns, PrefetchWaitMs; internal static int PrefetchMin = 1 << 20;
        private static readonly object pfGate = new object();
        private static string pfWantPath; private static float pfWantAt; private static string pfRunPath; private static bool pfBusy;
        private static string pfText; private static object pfDom; private static float pfDoneAt;
        private static AccessTools.FieldRef<scnCLS, Dictionary<string, string>> clsDirs;
        private static scnCLS pfCls; private static string pfKey;
        // 고를 때마다는 열쇠만 적는다(목록을 빠르게 넘길 때 비용 0). 경로 찾기는 0.5초 머문 뒤 PrefetchTick 에서 한 번.
        public static void DisplayLevelPostfix(scnCLS __instance, string levelKey)
        {
            if (!Prefetch || levelKey == null) return;
            pfCls = __instance; pfKey = levelKey; pfWantAt = UnityEngine.Time.realtimeSinceStartup;
        }
        private static string ResolveClsPath(scnCLS cls, string key)
        {
            try
            {
                if (cls == null || key == null) return null;
                if (clsDirs == null) clsDirs = AccessTools.FieldRefAccess<scnCLS, Dictionary<string, string>>("loadedLevelDirs");
                ADOFAI.GenericDataCLS g; if (cls.loadedLevels == null || !cls.loadedLevels.TryGetValue(key, out g) || g == null || g.isFolder) return null;
                string dir; if (!clsDirs(cls).TryGetValue(key, out dir) || string.IsNullOrEmpty(dir)) return null;
                var r = AdoPackageInstaller.FindLevelFile(dir); if (r == null || string.IsNullOrEmpty(r.Value)) return null;
                var fi = new System.IO.FileInfo(r.Value); if (!fi.Exists || fi.Length < PrefetchMin) return null;
                return fi.FullName;
            }
            catch { return null; }
        }
        // 메인 스레드 매 프레임(가벼움): 선택이 0.5초 머물면 시작, 오래 안 쓴 결과는 버린다
        internal static void PrefetchTick()
        {
            if (!Prefetch) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            lock (pfGate)
            {
                if (!pfBusy && pfDom != null && now - pfDoneAt > 180f) { pfText = null; pfDom = null; }
                if (pfKey != null && now - pfWantAt >= 1.0f) { var cls = pfCls; var key = pfKey; pfKey = null; pfCls = null; string cpath = cls ? ResolveClsPath(cls, key) : null; if (cpath != null) pfWantPath = cpath; }
                if (pfWantPath == null || pfBusy) return;
                if (pfWantPath == pfRunPath && (pfDom != null || pfText != null)) { pfWantPath = null; return; }
                pfRunPath = pfWantPath; pfWantPath = null; pfBusy = true; pfText = null; pfDom = null;
            }
            string path = pfRunPath; var enc = PlayerPrefsJson.DefaultLevelEncoding;
            var th = new System.Threading.Thread(() =>
            {
                string text = null; object dom = null;
                try { text = System.IO.File.ReadAllText(path, enc); lock (pfGate) pfText = text; dom = FastJsonParser.Parse(text); }
                catch { text = null; dom = null; }
                lock (pfGate) { if (pfRunPath == path) { pfText = dom != null ? text : null; pfDom = dom; pfDoneAt = UnityEngine.Time.realtimeSinceStartup; } pfBusy = false; System.Threading.Monitor.PulseAll(pfGate); }
                System.Threading.Interlocked.Increment(ref PrefetchRuns);
            }) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal, Name = "SF 맵 미리 해석" };
            th.Start();
        }
        private static bool TakePrefetched(string text, out object dom)
        {
            dom = null;
            if (!Prefetch) return false;
            lock (pfGate)
            {
                if (pfText == null || pfText.Length != text.Length) return false;
                if (!string.Equals(pfText, text, StringComparison.Ordinal)) return false;
                long w0 = System.Diagnostics.Stopwatch.GetTimestamp();
                while (pfBusy && pfDom == null) System.Threading.Monitor.Wait(pfGate, 100);
                PrefetchWaitMs += (System.Diagnostics.Stopwatch.GetTimestamp() - w0) * 1000 / System.Diagnostics.Stopwatch.Frequency;
                if (pfDom == null || pfText == null) return false;
                dom = pfDom; pfDom = null; pfText = null; pfRunPath = null;   // 한 번만
                return true;
            }
        }
        internal static void PrefetchFor(string path) { var fi = new System.IO.FileInfo(path); pfWantPath = fi.FullName; pfWantAt = UnityEngine.Time.realtimeSinceStartup - 1f; }   // 자동 시험: 맵 고르기에서 고른 것처럼
        internal static string PrefetchStatus() { lock (pfGate) return "runs=" + PrefetchRuns + " hits=" + PrefetchHits + " wait_ms=" + PrefetchWaitMs + " busy=" + pfBusy + " ready=" + (pfDom != null); }
        internal static void ForgetPrefetch() { lock (pfGate) { pfText = null; pfDom = null; pfWantPath = null; pfRunPath = null; pfKey = null; pfCls = null; } }
        [ThreadStatic] private static bool rememberedThisLoad;
        private static string memoPath; private static long memoLen, memoTicks; private static object memoSong, memoArtist;
        internal static void RememberName(string path, object dom)
        {
            memoPath = null;
            try
            {
                var d = dom as Dictionary<string, object>; object so; if (d == null || !d.TryGetValue("settings", out so)) return;
                var st = so as Dictionary<string, object>; object song, artist; if (st == null || !st.TryGetValue("song", out song) || !st.TryGetValue("artist", out artist)) return;
                var fi = new System.IO.FileInfo(path); if (!fi.Exists) return;
                memoLen = fi.Length; memoTicks = fi.LastWriteTimeUtc.Ticks; memoSong = song; memoArtist = artist; memoPath = fi.FullName;
            }
            catch { memoPath = null; }
        }
        [ThreadStatic] private static bool inNameLookup;
        public static Exception NameFinalizer(Exception __exception) { inNameLookup = false; return __exception; }
        public static bool NamePrefix(string __0, ref string __result)
        {
            inNameLookup = NameMemo;   // 원래 함수로 갈 때: 그 안의 해석 결과를 곧 이어질 맵 해석에 넘긴다
            if (!NameMemo || memoPath == null || __0 == null) return true;
            try
            {
                var fi = new System.IO.FileInfo(__0);
                if (!fi.Exists || !string.Equals(fi.FullName, memoPath, StringComparison.OrdinalIgnoreCase) || fi.Length != memoLen || fi.LastWriteTimeUtc.Ticks != memoTicks) return true;
                // 원래 LevelData.GetCustomLevelName 의 계산 그대로
                string text; string text2 = memoSong as string; string text3 = memoArtist as string;
                if (string.IsNullOrEmpty(text2)) text = "";
                else if (string.IsNullOrEmpty(text3)) text = text2;
                else
                {
                    string text4 = text3.Trim();
                    if (text4.EndsWith(")")) { int num = text4.IndexOf("("); if (num > 0) text4 = text4.Substring(0, num).Trim(); }
                    text = text4 + " - " + text2;
                }
                __result = RDUtils.RemoveRichTags(text); NameHits++; inNameLookup = false;
                return false;
            }
            catch { return true; }
        }

        internal static object Parse(string json) { return FastJsonParser.Parse(json); }
    }
}
