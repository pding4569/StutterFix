using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // (개발자용) 자동 시험: 모드 폴더의 autotest.txt 를 한 줄씩 해서, 사람이 직접 누르지 않아도 맵 열기·재생·재기·끄기를 한다.
    // Claude 가 게임을 직접 켜서(steam://rungameid/977950) 여러 번 되풀이해 재려고 만들었다(첫 판 FPS, Play 시간 등).
    // 결과는 평소 로그([곡], [재시작 시간], [화면 대기], [로딩 검증] ...)에 그대로 남고, 단계마다 "[자동 시험]" 줄을 적는다.
    //
    // 명령 (한 줄에 하나, # 은 주석):
    //   open <맵 파일 경로>   에디터로 가서 맵을 연다 (다 열릴 때까지 기다림)
    //   auto on|off          자동 플레이
    //   play                 에디터 재생 (scnEditor.Play)
    //   stop                 편집으로 돌아가기 (scnEditor.SwitchToEditMode)
    //   wait <초>            기다리기
    //   log <글>             로그에 표시 남기기
    //   quit                 저장하지 않고 게임 끄기
    //   keep                 (켜 둔 게임 다시 쓰기) 이 묶음이 끝나도, 오류·시간 초과여도 게임을 끄지 않는다. 끝나면 autotest.end 에 이유를 쓴다
    //   set <설정> <값>       Settings 필드를 바꾸고 바로 반영(ApplyConfig). 묶음이 끝나면 원래 값으로 되돌린다 (재시작이 필요한 설정은 안 됨)
    //   reload               묶음을 끝내고 UMM 다시 불러오기(Ctrl+F5 와 같음: 새 DLL 적용). 마지막 단계로 쓴다
    // 파일은 켤 때 읽고 autotest.done 으로 이름을 바꾼다(다음 실행에서 되풀이하지 않게). 어디서든 3분 넘게 멈추면 그만두고 끈다.
    // 묶음을 하고 있지 않을 때는 1초마다 autotest.txt 를 다시 찾는다(켜 둔 게임에 새 묶음 넣기, sfmeasure sf_live).
    internal static class AutoTest
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "LoadLibraryW")] private static extern IntPtr ToolLoad(string path);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi, EntryPoint = "GetProcAddress")] private static extern IntPtr ToolProc(IntPtr h, string name);
        private delegate int ToolRun(int how, int frame);
        private sealed class ThrowProbe : MonoBehaviour
        {
            internal static string Label; internal static int Left, After;
            private void OnPreCull() { if (Left > 0) Deep(1, "cull"); }
            private void Update() { After++; if (Left > 0) Deep(3, "update"); }
            private void LateUpdate() { if (Left > 0) { Left--; Deep(2, "late"); } else if (After > 20) Destroy(gameObject); }
            private void OnDestroy() { throw new ArgumentException("sf-throw destroy " + Label); }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] private static void Deep(int n, string at) { if (n > 0) { Deep(n - 1, at); return; } object o = null; if (at == "late") o.ToString(); throw new InvalidOperationException("sf-throw " + at + " " + Label); }
        }
        private sealed class ThrowAwake : MonoBehaviour { private void Awake() { throw new InvalidOperationException("sf-throw awake " + ThrowProbe.Label); } }   // Awake 에서 던지면 엔진이 그 스크립트를 끈다: 따로 둔다
        private static Dictionary<string, int> objLast = new Dictionary<string, int>();
        private static List<string> steps;
        private static int idx;
        private static float stepStart, waitSec; private static double waitTarget;
        private static bool started, prevAuto, autoChanged, desiredAuto;
#if AUTOTEST
        private static long missionStepTicks;
#endif
        private static readonly System.Reflection.FieldInfo loadingField = AccessTools.Field(typeof(scnEditor), "isLoading");

        internal static bool Active { get { return steps != null; } }

        internal static bool ReloadNow;

        // 맵을 여는 동안 3초마다 힙·프로세스 메모리를 적는다 (긴 한 프레임 안에서도 다른 스레드라 적힌다). 메모리가 터지는 단계 찾기용.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct PMC { public uint cb, PageFaultCount; public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage; }
        [System.Runtime.InteropServices.DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(IntPtr h, out PMC c, uint cb);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        private static int decoOnce;
        private static volatile int memWatchGen;
        internal static volatile int MainFrame;
        internal static volatile string Phase = "";
        private static void StartMemWatch()
        {
            int gen = ++memWatchGen;
            var t = new System.Threading.Thread(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (gen == memWatchGen && sw.Elapsed.TotalSeconds < 600)
                {
                    System.Threading.Thread.Sleep(3000);
                    try
                    {
                        PMC c; GetProcessMemoryInfo(GetCurrentProcess(), out c, (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(PMC)));
                        Lg.I(string.Format("[자동 시험] 메모리 {0:F0}초: 힙 {1}MB, 프로세스 {2}MB(실제 램 {3}MB), 프레임 {4} {5}",
                            sw.Elapsed.TotalSeconds, GC.GetTotalMemory(false) >> 20, (long)c.PrivateUsage.ToUInt64() >> 20, (long)c.WorkingSetSize.ToUInt64() >> 20, MainFrame, Phase + LoadTrace.Last()));
                    }
                    catch { }
                }
            }) { IsBackground = true, Name = "SF memwatch" };
            t.Start();
        }
        private static string loadedHash;   // 불러온 DLL 내용. 같은 DLL 을 다시 불러오면 Mono 가 같은 어셈블리로 여겨 패치가 깨진다
        private static string DllHash()
        {
            try { using (var md5 = System.Security.Cryptography.MD5.Create()) return BitConverter.ToString(md5.ComputeHash(File.ReadAllBytes(Path.Combine(modDir, "StutterFix.dll")))); }
            catch { return null; }
        }
        private static string modDir;
        private static float pollAt;
        private static bool keep, reloadPending;
        private static readonly Dictionary<System.Reflection.FieldInfo, object> setOrig = new Dictionary<System.Reflection.FieldInfo, object>();
#if AUTOTEST
        internal static bool GpuReloadOriginalAuto=>autoChanged?prevAuto:RDC.auto;
        internal static void InheritGpuReloadAuto(bool original)
        {prevAuto=original;autoChanged=true;desiredAuto=RDC.auto;}
        internal static bool ReloadGpuTrace()
        {
            if(setOrig.Count!=0 || !FrameCompare.Paused || !DecoBake.GpuLiveActive || !RDC.auto || DllHash()==loadedHash)
                throw new InvalidOperationException("GPU reload fixture requires paused owned GPU, autoplay, no temporary settings, and a different DLL");
            autoChanged=false;reloadPending=true;EndBatch("GPU trace active reload");return false;
        }
#endif

        internal static void Init(string modPath)
        {
            if (!Edition.AutoTest) return;
            modDir = modPath;
            loadedHash = DllHash();
            ReadFile();
#if AUTOTEST
            var endMethod = AccessTools.Method(typeof(scrController), "OnLandOnPortal");
            if (endMethod != null)
                new Harmony(Main.Entry.Info.Id).Hook(endMethod,
                    prefix: new HarmonyMethod(typeof(AutoTest), nameof(MissionEndPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(AutoTest), nameof(MissionEndFinalizer)) { priority = Priority.Last });
            SceneTrace();
            // 측정 PC 에서 Steam 계정을 쓰지 않고 exe 로 바로 켤 때(같은 계정으로 다른 컴퓨터에서 게임 중): 모드 폴더에 nosteam.txt 가 있으면
            // SteamClient.Init 이 실패하게 한다. 게임 SteamController.Init 은 이 실패를 잡고 그대로 이어 간다(원래 Steam 없이 켜졌을 때와 같은 길).
            // 모드는 Steam 초기화보다 먼저 로드된다(Player.log: Loading mods → Startup: Initialize Steam SDK).
            if (System.IO.File.Exists(System.IO.Path.Combine(modPath, "nosteam.txt")))
            {
                var sc = TypeNames.Find("Steamworks.SteamClient");
                int n = 0;
                if (sc != null) foreach (var m in sc.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                    if (m.Name == "Init") { new Harmony(Main.Entry.Info.Id).Hook(m, prefix: new HarmonyMethod(typeof(AutoTest), nameof(NoSteamInit))); n++; }
                Lg.I("[자동 시험] nosteam.txt: Steam 연결 건너뜀 (SteamClient.Init " + n + "개)");
            }
#endif
        }

#if AUTOTEST
        public static bool NoSteamInit() { throw new InvalidOperationException("StutterFix 자동 시험: nosteam.txt 로 Steam 연결을 건너뜀"); }
#endif

#if AUTOTEST
        // 완주 전환 때 한 번만 측정. Main.Unload의 기존 Harmony ID 해제에 포함된다.
        public static void MissionEndPrefix(out long __state) { __state = Active ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; }
        public static Exception MissionEndFinalizer(long __state, Exception __exception)
        {
            if (__state != 0) Log(string.Format("[임무완주] OnLandOnPortal {0:F3}ms", (System.Diagnostics.Stopwatch.GetTimestamp() - __state) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
            return __exception;
        }
#endif

        private static void ReadFile()
        {
            try
            {
                string f = Path.Combine(modDir, "autotest.txt");
                if (!File.Exists(f)) return;
                idx = 0; started = false; finished = false; keep = false; reloadPending = false; stepTimeout = 180f; waitSec = 0f; ummClosed = false;
                string endf = Path.Combine(modDir, "autotest.end");
                if (File.Exists(endf)) File.Delete(endf);
                steps = new List<string>();
                foreach (var raw in File.ReadAllLines(f)) { var l = raw.Trim(); if (l.Length > 0 && !l.StartsWith("#")) steps.Add(l); }
                string done = Path.Combine(modDir, "autotest.done");
                if (File.Exists(done)) File.Delete(done);
                File.Move(f, done);
                Lg.I("[자동 시험] 시작: " + steps.Count + "단계 - " + string.Join(" / ", steps.ToArray()));
            }
            catch (Exception ex) { steps = null; Lg.I("[자동 시험] 읽기 실패: " + ex.Message); }
        }

        static int fpsMarkFrames;static long fpsMarkTicks;
        public static void WrapEmptyPrefix() { }
        private static SortedDictionary<string, int> modPatchBase; private static float modPatchNext;
        private static SortedDictionary<string, int> OwnPatches()
        {
            var r = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var m in new List<System.Reflection.MethodBase>(Harmony.GetAllPatchedMethods()))
            {
                var inf = Harmony.GetPatchInfo(m); if (inf == null) continue;
                foreach (var grp in new[] { inf.Prefixes, inf.Postfixes, inf.Transpilers, inf.Finalizers })
                    foreach (var q in grp)
                        if (q.owner != null && q.owner.StartsWith("StutterFix", StringComparison.OrdinalIgnoreCase))
                        {
                            var ty = q.PatchMethod != null ? q.PatchMethod.DeclaringType : null; while (ty != null && ty.DeclaringType != null) ty = ty.DeclaringType;
                            string k = ty != null ? ty.Name : "?"; if (k == "AutoTest") continue; int c; r.TryGetValue(k, out c); r[k] = c + 1;
                        }
            }
            return r;
        }
        private static int OwnTotal(SortedDictionary<string, int> d) { int n = 0; foreach (var v in d.Values) n += v; return n; }
        private static string OwnDiff(SortedDictionary<string, int> a, SortedDictionary<string, int> b)
        {
            var sb = new System.Text.StringBuilder(); var keys = new SortedSet<string>(a.Keys, StringComparer.Ordinal); keys.UnionWith(b.Keys);
            foreach (var k in keys) { if (k == "FrameCompare") continue; /* FrameCompare 는 시험용, BarCut 은 재생하면서 만난 필터마다 하나씩 더 붙어 시점에 따라 다르다(기본 4개) */ int x, y; a.TryGetValue(k, out x); b.TryGetValue(k, out y); if (k == "BarCut" && y >= 4) continue; if (x != y) sb.Append(k).Append('=').Append(x).Append('-').Append(y).Append(' '); }
            return sb.ToString();
        }
        private static void Log(string s) { Lg.I("[자동 시험] " + s); }

        private static float watchStart = -1, watchNext; private static int watchBad, watchChecks; private static readonly HashSet<int> watchSeen = new HashSet<int>();
        private static object spamMgr; private static scrPlanet spamPlanet; private static System.Reflection.MethodInfo spamShow;
        private static float spamStart, spamLast, spamMax; private static int spamOver, spamFrames, spamShown, spamSlowCalls;
        private static double spamCallMs, spamCallMax; private static string spamCallMaxWhat = ""; private static float spamLastShow, spamAcc;
        private static readonly System.Random spamRng = new System.Random(7);
        // scrHitTextManager 는 MonoBehaviour 가 아니라 컨트롤러·플레이어 관리자 필드에 들어 있다
        private static object FindHitTextManager()
        {
            var t = TypeNames.Find("scrHitTextManager");
            if (t == null) return null;
            foreach (var owner in new object[] { scrController.instance, UnityEngine.Object.FindObjectOfType<scrPlayerManager>() })
            {
                if (owner == null) continue;
                foreach (var f in owner.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                    if (t.IsAssignableFrom(f.FieldType)) { var v = f.GetValue(f.IsStatic ? null : owner); if (v != null) return v; }
                foreach (var pr in owner.GetType().GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
                    if (t.IsAssignableFrom(pr.PropertyType) && pr.GetIndexParameters().Length == 0) { try { var v = pr.GetValue(owner, null); if (v != null) return v; } catch { } }
            }
            return null;
        }

        // 매 프레임 (OnUpdate)
        static long heapMarkH; static float heapMarkT; static int heapMarkF, heapMarkGc;
        static long dragMain;   // 시험용: 메인 스레드를 프레임마다 이만큼(us) 일부러 늦춘다
        internal static void Tick()
        {
#if AUTOTEST
            DrawJoin.Tick();
            LateBatch.SeenTick();
            if (dragMain > 0) { long until = System.Diagnostics.Stopwatch.GetTimestamp() + dragMain * System.Diagnostics.Stopwatch.Frequency / 1000000; while (System.Diagnostics.Stopwatch.GetTimestamp() < until) { } }
            TexUseProbe.Sample();
#endif
            { var ct = CamCensus.Poll(); if (ct != null) Log(ct); }
            if (steps == null)
            {
                if (modDir == null) return;
                float t = Time.realtimeSinceStartup;
                if (t < pollAt) return;
                pollAt = t + 1f;
                ReadFile();
                if (steps == null) return;
            }
            float now = Time.realtimeSinceStartup;
            MainFrame = Time.frameCount;
            EnginePatch.LatencySampleFrame();
            if (!started) { started = true; stepStart = now;
#if AUTOTEST
                missionStepTicks = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            }
            if (!ummClosed || (idx < steps.Count && steps[idx].StartsWith("play", StringComparison.OrdinalIgnoreCase))) CloseUmm();
            if (idx >= steps.Count) { Finish("끝"); return; }
            if (now - stepStart > stepTimeout) { Finish("시간 초과 (" + steps[idx] + ")"); return; }
            string line = steps[idx];
            int sp = line.IndexOf(' ');
            string cmd = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant();
            string arg = sp < 0 ? "" : line.Substring(sp + 1).Trim();
            try
            {
                if (Step(cmd, arg, now)) {
#if AUTOTEST
                    long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
                    Log(string.Format("[임무단계] {0} {1:F3}ms", cmd, (ticks - missionStepTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
                    missionStepTicks = ticks;
#endif
                    idx++; stepStart = now; waitSec = 0f;
                }
            }
            catch (Exception ex)
            {
                string failure="단계 실패 '" + line + "': " + (ex.InnerException ?? ex).Message;
                Log(failure); Finish(failure);
            }
        }

        // UMM 창이 열려 있으면 그리는 비용 때문에 FPS 가 조금 낮게 나온다(사용자 관찰, 2026-09-27). 시작할 때와 재생마다 닫는다.
        static readonly List<SpriteRenderer> mpbTexSet = new List<SpriteRenderer>();
        internal static bool Vanilla;
        static readonly List<UnityEngine.Object> vramHeld = new List<UnityEngine.Object>();
        static readonly List<KeyValuePair<SpriteRenderer, Texture>> texSwapped = new List<KeyValuePair<SpriteRenderer, Texture>>();
        static readonly Dictionary<Texture, Texture2D> texCopies = new Dictionary<Texture, Texture2D>();
        private static bool ummClosed;
        private static void CloseUmm()
        {
            try
            {
                var ui = UnityModManagerNet.UnityModManager.UI.Instance;
                if (ui == null) return;
                if (ui.Opened) { ui.ToggleWindow(false); Log("UMM 창 닫음"); }
                ummClosed = true;
            }
            catch { ummClosed = true; }
        }

        // 판마다 재기: play/retry 뒤 2초부터 다음 명령 전까지 프레임 시간과 화면 대기(PresentWatch.Frame 에서 받음)
        private static float runStart = -1f; private static string runKind = ""; private static int runNo;
        private static double accMs, accWait; private static int accN;
        internal static void Sample(bool playing, float ms, float wait)
        {
            if (runStart < 0f || ms > 500f || Time.realtimeSinceStartup - runStart < 2f) return;
            accMs += ms; accWait += wait; accN++;
        }
        private static void EndRun()
        {
            if (runStart >= 0f && accN > 30)
                Log(string.Format("판 #{0} ({1}): 평균 {2:F0} FPS, 화면 대기 {3:F2}ms, 프레임 {4}개 -> {5}", runNo, runKind, 1000.0 / (accMs / accN), accWait / accN, accN, accWait / accN >= 0.5 ? "느림" : "빠름"));
            runStart = -1f; accMs = accWait = 0; accN = 0;
        }
        private static void BeginRun(string kind) { EndRun(); runNo++; runKind = kind; runStart = Time.realtimeSinceStartup; }

        private static float stepTimeout = 180f;   // 단계마다 최대 (timeout 명령으로 바꿈, 큰 맵 열기용)
        private static float openStartedAt;
        private static int thumbPhase; private static float thumbAt; private static byte[] thumbA; private static bool thumbSame;
        private static int panPhase, panVis, panInvis, panVisFrame, panInvisFrame; private static float panAt, panLast, panK; private static Harmony panHarmony;
        private static readonly List<float> panMs = new List<float>(); private static readonly List<KeyValuePair<float, string>> panWorst = new List<KeyValuePair<float, string>>();
        private static readonly long[] panTick0 = new long[17]; private static long panUpd0;
        private static readonly Dictionary<string, long> panTimes = new Dictionary<string, long>();
        public static void PanPre(out long __state) { __state = System.Diagnostics.Stopwatch.GetTimestamp(); }
        public static void PanPost(System.Reflection.MethodBase __originalMethod, long __state) { if (panPhase == 0) return; string k = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name; long v; panTimes.TryGetValue(k, out v); panTimes[k] = v + System.Diagnostics.Stopwatch.GetTimestamp() - __state; }
        public static void PanVis() { panVis++; panVisFrame++; }
        public static void PanInvis() { panInvis++; panInvisFrame++; }
        private static int cullPhase, cullFrames; private static float cullAt; private static readonly List<Renderer> cullList = new List<Renderer>();
        private static bool Same(byte[] a, byte[] b) { if (a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
        private static int clsPhase; private static float clsAt; private static string clsKey, clsPath;
        // 떠난 맵의 장식 재질(지금 어떤 렌더러도 쓰지 않는 것)과 지워진 옛 장식 등을 누가 붙잡는지. LeakGuard.LeaveLevel 이 장면 전환 순간에도 부른다
        internal static bool RootsOnLeave; internal static string RootsKind = "mat"; private static HashSet<Material> deadMats;
        internal static void DeadRoots(string arg)
        {
            var usedM = new HashSet<Material>(); foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>()) { var sm = r.sharedMaterials; if (sm != null) foreach (var x in sm) if (x != null) usedM.Add(x); }
            deadMats = new HashSet<Material>(); foreach (var m in Resources.FindObjectsOfTypeAll<Material>()) { if (usedM.Contains(m)) continue; string mn = m.name; if (mn.StartsWith("Hidden/BlendModes/") || mn == "Sprites/Default (Instance)") deadMats.Add(m); }
            HeapPath.Exclude = deadMats;
            Log("[deadroots] " + arg + ": 렌더러가 안 쓰는 장식 재질 " + deadMats.Count + "개");

                        Func<object, bool> isT = arg.StartsWith("ev") ? (Func<object, bool>)(o => o is ADOFAI.LevelEvent) : arg.StartsWith("mat") ? (Func<object, bool>)(o => o is Material mt0 && deadMats.Contains(mt0)) : o => (o is scrDecoration || o is scrDecorationManager || o is scnGame || o is scnEditor || o is scrFloor || o is BlendModes.BlendModeEffect) && (UnityEngine.Object)o == null || o is Material mt && deadMats != null && deadMats.Contains(mt);
                        HeapPath.SkipInto = o => (o is scrFloor || o is ffxPlusBase || o is FloorRenderer) && (UnityEngine.Object)o != null;
                        string gameAsm = typeof(scrFloor).Assembly.GetName().Name, self = typeof(AutoTest).Assembly.GetName().Name;
                        foreach (var grp in new[] { "self", "game", "mods", "scene" })
                        {
                            Func<System.Reflection.Assembly, bool> af = null; List<KeyValuePair<object, string>> roots = null;
                            if (grp == "self") af = a => a.GetName().Name == self;
                            else if (grp == "game") af = a => { var n = a.GetName().Name; return n == gameAsm || n.StartsWith("Assembly-CSharp") || n.StartsWith("DOTween"); };
                            else if (grp == "mods") af = a => { if (a.GetName().Name == self) return false; string loc = ""; try { loc = a.Location ?? ""; } catch { } return loc.IndexOf("Mods", StringComparison.OrdinalIgnoreCase) >= 0; };
                            else { roots = new List<KeyValuePair<object, string>>(); foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>()) if (mb != null && !(mb is scrFloor) && !(mb is ffxPlusBase) && !(mb is FloorRenderer)) roots.Add(new KeyValuePair<object, string>(mb, "살아 있는:" + mb.GetType().Name)); }
                            var hsw = System.Diagnostics.Stopwatch.StartNew();
                            try { Log("[deadroots " + grp + "] " + arg + ": " + HeapPath.Find(isT, "지워진 것", 9000000, 14, roots, af) + " (" + hsw.ElapsedMilliseconds + "ms)"); } catch (Exception ex) { Log("[deadroots " + grp + "] 실패 " + ex.Message); }
                        }
                        deadMats = null; HeapPath.Exclude = null; HeapPath.SkipInto = null; 
                    }
        private static int openPhase, gamePhase; private static scnGame gameOld;
#if AUTOTEST
        private static bool optSaveOff;
        public static bool NoSave() { return false; }
#endif
        // 장면이 바뀔 때마다 누가 불렀는지 남긴다 (12-24: 연 맵이 한 프레임 만에 메뉴로 돌아간 판이 한 번 있었다)
        private static void SceneTrace()
        {
            try
            {
                var h = new Harmony(Main.Entry.Info.Id); int n = 0;
                foreach (var m in typeof(scrLoader).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                    if (m.Name.StartsWith("LoadScene")) { h.Hook(m, prefix: new HarmonyMethod(typeof(AutoTest), nameof(SceneTracePrefix)) { priority = Priority.First }); n++; }
                var q = AccessTools.Method(typeof(scrController), "QuitToMainMenu"); if (q != null) { h.Hook(q, prefix: new HarmonyMethod(typeof(AutoTest), nameof(SceneTracePrefix)) { priority = Priority.First }); n++; }
                Lg.I("[장면 추적] " + n + "곳");
            }
            catch (Exception ex) { Lg.I("[장면 추적] 실패: " + ex.Message); }
        }
        private static void SceneTracePrefix(System.Reflection.MethodBase __originalMethod)
        {
            var sb = new System.Text.StringBuilder("[장면 추적] " + __originalMethod.Name + " 가려는 곳 " + GCS.sceneToLoad + ", 프레임 " + Time.frameCount + ", Esc " + Input.GetKey(KeyCode.Escape) + ", 창 앞 " + Application.isFocused + " <-");
            var st = new System.Diagnostics.StackTrace(2, false); for (int i = 0; i < st.FrameCount && i < 14; i++) { var m = st.GetFrame(i).GetMethod(); if (m != null) sb.Append(" " + (m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name + " |"); }
            Lg.I(sb.ToString());
        }
        private static bool endSeen; private static float endAt;
        private static Harmony pressHarmony; private static bool pressPending;
        public static bool PressPrefix(ref bool __result)
        {
            if (!pressPending) return true;
            pressPending = false;
#if AUTOTEST
            StartProbe.LoadBInputConsumed();
#endif
            __result = true;
            return false;
        }
        private static System.Reflection.MethodInfo pickMethod; private static int pickDone, pickHits; private static readonly List<float> pickMs = new List<float>();

        // 끝났으면 true
        private static int modWatchFrame, onUpdFrame; private static long onUpdTotal0; private static readonly long[] onUpd0 = new long[64];
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static float JitProbeAdd(float a, float b) { float c = a + b; return c - a; }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static double JitProbeMul(float a, float b) { float c = a * b * 3.3f; return c; }
        // 인라인 경계 대조: 작은 float 반환 함수가 호출자에 인라인되면 반환 때 float 로 자르는 지점이 사라지는지
        private static float JitProbeTiny(float a, float b) { return a * b + 0.3f; }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static double JitProbeOuter(float a, float b) { return (double)JitProbeTiny(a, b) * 1.0000001; }
        private static bool Step(string cmd, string arg, float now)
        {
            var ed = ADOBase.isLevelEditor ? scnEditor.instance : null;
            switch (cmd)
            {
#if AUTOTEST
                case "paneldump": return EditorPanelLazyDump.Step(arg);
                case "decoload": DecoLoadAudit.Command(arg); return true;
                case "floorload": FloorLoadAudit.Command(arg); return true;
                case "loadprof": LoadYProfile.Command(arg); return true;
                case "loadaaplay": LoadAAPlay.Command(arg); return true;
                case "setupbench": SetupBench.Command(arg); return true;
                case "blendbench": BlendBench.Command(arg); return true;
                case "setupfast": LoadWSetupFast.Check(arg); return true;
                case "hitpool": Log(HitTextPoolAudit.Command(arg.Trim())); return true;
                case "loadb":
                    if (arg == "retryready") return StartProbe.LoadBRetryReady();
                    if (arg == "" || arg == "status")
                    {
                        Log("LOADB_JIT " + JitWarm.Status);
                        var level = ADOBase.customLevel ? ADOBase.customLevel.levelPath : null;
                        Log("LOADB_GPU map_state=" + (ImagePrefetch.GpuMapState(level)?.ToString() ?? "unknown")
                            + " fit=" + ImagePrefetch.FitActive + " active=" + GpuDecoPlayer.Active);
                    }
                    else if (arg.StartsWith("audit ", StringComparison.Ordinal))
                        Log("LOADB_IMAGE_AUDIT " + ImagePrefetch.LoadBAudit(arg.Substring(6)));
                    else if (arg.StartsWith("start ", StringComparison.Ordinal))
                        Log("LOADB_START " + StartProbe.LoadBStart(arg.Substring(6)));
                    else if (arg == "coverage shadow" || arg == "coverage apply")
                    {
                        DecoBake.LoadBGpuCoverageShadow = arg == "coverage shadow";
                        Log("LOADB_GPU coverage_shadow=" + DecoBake.LoadBGpuCoverageShadow);
                    }
                    else throw new ArgumentException("loadb status|audit <on|off|status>|start <on|off|status>|coverage <shadow|apply>|retryready");
                    return true;
#endif
#if DEV || AUTOTEST
                case "pause": FrameCompare.Pause(); return true;
                case "resume": FrameCompare.Resume(); return true;
                case "framecmp": return FrameCompare.Step(arg);
                case "dr": return DirectRenderer.Step(arg);
                case "drx": return DrProbe.Step(arg);
                case "dr2": Log("[dr2] " + DirectDeco.Command(arg)); return true;
                case "coldopen": ColdOpenProbe.Step(arg); return true;
                case "tightsprite": TightSpriteProbe.Step(arg); return true;
#endif
                case "pick":
                    {
                        // (개발자용) 편집 화면 클릭 판정(scnEditor.ObjectsAtMouse)을 프레임마다 한 번씩 N번: 카메라를 타일 길을 따라 옮기고
                        // 마우스를 화면 가운데에 두어 마우스 아래에 타일이 있게 한다. 한 번에 걸린 시간 평균·최대, EditorPick 검증 결과.
                        if (ed == null) { Log("pick: 에디터 아님"); return true; }
                        var ps = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); int total = 30; if (ps.Length > 0) int.TryParse(ps[0], out total);
                        if (pickDone == 0) EditorPick.Enabled = !(ps.Length > 1 && ps[1] == "off");
                        var lfp = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
                        if (pickMethod == null) pickMethod = HarmonyLib.AccessTools.Method(typeof(scnEditor), "ObjectsAtMouse");
                        var camF = HarmonyLib.AccessTools.Field(typeof(scnEditor), "camera");
                        var cam = camF != null ? camF.GetValue(ed) as Camera : null;
                        if (lfp == null || lfp.Count == 0 || cam == null || pickMethod == null) { Log("pick: 준비 안 됨"); return true; }
                        if (pickDone == 0) { pickMs.Clear(); pickHits = 0; }
                        var fp = lfp[(int)((long)pickDone * 7919 % lfp.Count)];
                        var q = fp.transform.position; cam.transform.position = new Vector3(q.x, q.y, -10f);
                        SetCursorPos(Screen.width / 2, Screen.height / 2);
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        var r = pickMethod.Invoke(ed, null) as GameObject[];
                        pickMs.Add((float)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
                        if (r != null && r.Length > 0) pickHits++;
                        if (++pickDone < total) return false;
                        pickMs.Sort(); float s = 0; foreach (var v in pickMs) s += v;
                        Log(string.Format("클릭 판정 {0}번: 평균 {1:F2}ms, 최대 {2:F2}ms, 물체 찾음 {3}번 | EditorPick 부름 {4}, 빠른 길 {5}, 검증 {6}번 중 빠뜨림 {7}", pickDone, s / pickMs.Count, pickMs[pickMs.Count - 1], pickHits, EditorPick.Calls, EditorPick.Fast, EditorPick.Checks, EditorPick.Missed));
                        pickDone = 0; EditorPick.Enabled = true;
                        return true;
                    }
                case "waitend":
                    {
                        // 곡이 끝날 때까지 (Hitch.Playing 이 켜졌다가 꺼지면), 최대 arg 초. 곡 끝 요약([곡])이 남은 뒤 2초 더
                        if (waitSec == 0f) { float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out waitSec); if (waitSec <= 0f) waitSec = 600f; endSeen = false; endAt = 0f; stepTimeout = Math.Max(stepTimeout, waitSec + 30f); }
                        if (Hitch.Playing) endSeen = true;
                        else if (endSeen && endAt == 0f) { endAt = now; Log(string.Format("곡 끝남 ({0:F0}초)", now - stepStart)); }
                        if (endAt > 0f && now - endAt >= 2f) return true;
                        if (now - stepStart >= waitSec) { Log("곡이 끝나지 않음 (" + waitSec + "초)"); return true; }
                        return false;
                    }
                case "bgwait": if (ImagePrefetch.BgPending > 0 && now - stepStart < 170) return false; Log("[bgwait] 남은 것 " + ImagePrefetch.BgPending + ", 해상도 다시 보기: 넣음 " + ImagePrefetch.ResRefreshQueued + ", 봄 " + ImagePrefetch.ResRefreshDone + ", 더 작아짐 " + ImagePrefetch.ResRefreshSmaller); return true;
                case "spancost": return DecoBake.SpanCost(arg);
                case "drawcost": return DecoBake.DrawCost(arg);
                case "waitsongpos":
                    {
                        // waitsongpos <곡 초> [최대 대기 초=400]: 곡 시계가 그 값에 닿을 때까지 (창을 판마다 같은 곡 시각에 맞춘다)
                        if (waitSec == 0f) { var sp2 = arg.Split(' '); waitTarget = double.Parse(sp2[0], System.Globalization.CultureInfo.InvariantCulture); waitSec = sp2.Length > 1 ? float.Parse(sp2[1], System.Globalization.CultureInfo.InvariantCulture) : 400f; }
                        var c2 = scrConductor.instance;
                        if (c2 != null && (Hitch.Playing || (Vanilla && c2.hasSongStarted)) && c2.songposition_minusi >= waitTarget) return true;
                        if (now - stepStart >= waitSec) throw new Exception("곡 시계가 " + waitTarget + "초에 닿지 않음"
                            + " (현재=" + (c2 == null ? "없음" : c2.songposition_minusi.ToString("F3", System.Globalization.CultureInfo.InvariantCulture))
                            + ", playing=" + Hitch.Playing + ", GC=" + GcControl.Enabled + ", 상태=" + GcControl.LastScene + ")");
                        return false;
                    }
                case "wait":
                    if (waitSec == 0f) { float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out waitSec); if (waitSec <= 0f) waitSec = 0.01f; }
                    return now - stepStart >= waitSec;
                case "thumbtest":
                    {
                        // 썸네일 카메라를 켠 채(원래 게임) 만든 썸네일과 끈 채(ThumbCam) 만든 썸네일이 바이트까지 같은지.
                        // 포털 그림이 시간에 따라 움직일 수 있어 같은 프레임 안에서 켬/끔을 비교하고, 0.5초 뒤 한 번 더(시간 차이 대조군) 만든다.
                        if (ed == null || ed.thumbnailMaker == null) { Log("썸네일 시험: 에디터 아님"); return true; }
                        var tcam = ed.thumbnailMaker.GetComponent<Camera>();
                        if (thumbPhase == 0)
                        {
                            tcam.enabled = true;
                            thumbA = File.ReadAllBytes(ed.MakeThumbnail(new DLCManager[0]));
                            tcam.enabled = false;
                            var b = File.ReadAllBytes(ed.MakeThumbnail(new DLCManager[0]));
                            thumbSame = Same(thumbA, b);
                            thumbPhase = 1; thumbAt = now; return false;
                        }
                        if (now - thumbAt < 0.5f) return false;
                        var later = File.ReadAllBytes(ed.MakeThumbnail(new DLCManager[0]));
                        ThumbCam.Apply();
                        Log("썸네일 시험: 같은 프레임 켬/끔 " + (thumbSame ? "같음" : "다름") + " (" + thumbA.Length + "바이트) | 0.5초 뒤(대조군) " + (Same(thumbA, later) ? "같음" : "다름") + " | 지금 카메라 켜짐 " + tcam.enabled);
                        thumbPhase = 0; return true;
                    }
                case "cullexp":
                    {
                        // (실험) 타일 렌더러를 끄는 방식별 FPS: none / force(forceRenderingOff) / enabled(enabled=false). 카메라 근처 반경 안 타일은 그대로 둔다.
                        var parts = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        string mode = parts[0]; float secs = parts.Length > 1 ? float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 4f;
                        if (cullPhase == 0)
                        {
                            cullList.Clear();
                            var cpos = (Vector2)Camera.main.transform.position;
                            foreach (var fl in ADOBase.lm.listFloors)
                            {
                                if (fl == null || ((Vector2)fl.transform.position - cpos).sqrMagnitude < 60f * 60f) continue;
                                foreach (var r in fl.GetComponentsInChildren<Renderer>(false)) if (r.enabled && !r.forceRenderingOff) cullList.Add(r);
                            }
                            foreach (var r in cullList) { if (mode == "force") r.forceRenderingOff = true; else if (mode == "enabled") r.enabled = false; }
                            cullPhase = 1; cullAt = now; cullFrames = Time.frameCount; return false;
                        }
                        if (now - cullAt < secs) return false;
                        float fps = (Time.frameCount - cullFrames) / (now - cullAt);
                        foreach (var r in cullList) { if (r == null) continue; if (mode == "force") r.forceRenderingOff = false; else if (mode == "enabled") r.enabled = true; }
                        Log("컬링 실험 " + mode + ": 렌더러 " + cullList.Count + "개 뺌, " + fps.ToString("F0") + " FPS");
                        cullPhase = 0; return true;
                    }
                case "ffxreuse":
                    FfxReuse.ForceOff = arg == "off"; Log("효과 재사용 " + (FfxReuse.ForceOff ? "끔" : "켬")); return true;
#if AUTOTEST
                case "fxloop":   // fxloop | on | off | bend | unbend: 바뀐 것이 없는 다시 재생의 효과 되살리기
                    if (arg == "on" || arg == "off") FfxReuse.LoopKeep = arg == "on"; else if (arg == "bend" || arg == "unbend") FfxReuse.LoopBend = arg == "bend";
                    Log("[fxloop] " + FfxReuse.LoopState()); return true;
                case "boxlater":   // boxlater | on | off | click(지금 누른 것처럼 모두 켬)
                    if (arg == "on" || arg == "off") BoxLater.PlayOn = BoxLater.StopOn = arg == "on"; else if (arg == "click") BoxLater.Clicked();
                    Log("[클릭 상자] " + BoxLater.State() + " | 켜진 상자 " + LoadFix.BoxCount()); return true;
                case "decokeep":   // decokeep | on | off: 지난 되돌리기 그대로인 장식 건너뛰기
                    if (arg == "on" || arg == "off") ExitFix.KeepOn = arg == "on";
                    Log("[장식 그대로] " + ExitFix.KeepState()); return true;
                case "fxsplit":
                    Log("[fxsplit] " + FfxReuse.SplitCommand(arg)); return true;
#endif
                case "floordump":
                    {
                        // (개발자용 조사) 타일 구조, 렌더러 종류, 카메라 마스크, 렌더러 켜기/끄기 호출 훑기 시간
                        var fl = ADOBase.lm.listFloors;
                        var f0 = fl[Math.Min(100, fl.Count - 1)];
                        var sb = new System.Text.StringBuilder("타일 " + fl.Count + "개, 예시 #" + f0.seqID + ":");
                        foreach (var t in f0.GetComponentsInChildren<Transform>(true))
                        {
                            sb.Append("\n  ").Append(t == f0.transform ? "(루트)" : t.name).Append(" 층 ").Append(t.gameObject.layer).Append(t.gameObject.activeSelf ? "" : " 꺼짐").Append(":");
                            foreach (var c in t.GetComponents<Component>())
                            {
                                if (c == null) continue;
                                sb.Append(' ').Append(c.GetType().Name);
                                if (c is Renderer rr) sb.Append(rr.enabled ? "(켬)" : "(끔)");
                                else if (c is Behaviour bb) sb.Append(bb.enabled ? "(켬)" : "(끔)");
                            }
                        }
                        var tally = new Dictionary<string, int>();
                        foreach (var f in fl) foreach (var r in f.GetComponentsInChildren<Renderer>(false)) if (r.enabled) { string k = r.GetType().Name + "@층" + r.gameObject.layer + (r.transform == f.transform ? "(루트)" : "(" + r.name + ")"); int n; tally.TryGetValue(k, out n); tally[k] = n + 1; }
                        sb.Append("\n켜진 렌더러:");
                        foreach (var kv in tally) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
                        sb.Append("\n카메라:");
                        foreach (var cam in Camera.allCameras) sb.Append(' ').Append(cam.name).Append("=0x").Append(cam.cullingMask.ToString("X"));
                        Log(sb.ToString());
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var setE = typeof(Renderer).GetProperty("enabled").GetSetMethod(); var getE = typeof(Renderer).GetProperty("enabled").GetGetMethod();
                        int methods = 0, hits = 0; var who = new List<string>();
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            var an = asm.GetName().Name;
                            if (an.StartsWith("Unity") || an.StartsWith("System") || an == "mscorlib" || an == "netstandard" || an.StartsWith("Mono.") || an.StartsWith("0Harmony") || an.StartsWith("Harmony") || asm.IsDynamic) continue;
                            Type[] types; try { types = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException ex) { types = ex.Types; }
                            var mod = asm.ManifestModule;
                            var cache = new Dictionary<int, bool>();
                            foreach (var t in types)
                            {
                                if (t == null) continue;
                                foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                                {
                                    System.Reflection.MethodBody body; try { body = m.GetMethodBody(); } catch { continue; }
                                    if (body == null) continue;
                                    methods++;
                                    var il = body.GetILAsByteArray();
                                    for (int i = 0; i + 4 < il.Length; i++)
                                    {
                                        if (il[i] != 0x28 && il[i] != 0x6F) continue;
                                        int tok = BitConverter.ToInt32(il, i + 1);
                                        if ((tok >> 24) != 0x0A && (tok >> 24) != 0x06) continue;
                                        bool hit;
                                        if (!cache.TryGetValue(tok, out hit)) { try { var mb = mod.ResolveMethod(tok); hit = mb == setE || mb == getE; } catch { hit = false; } cache[tok] = hit; }
                                        if (hit) { hits++; if (who.Count < 400) who.Add(an + ":" + t.Name + "." + m.Name); break; }
                                    }
                                }
                            }
                        }
                        Log("렌더러 enabled 호출 함수 " + hits + "개 / 훑은 함수 " + methods + "개, " + sw.ElapsedMilliseconds + "ms: " + string.Join(", ", who.ToArray()));
                        return true;
                    }
                case "matrefs":
                    {
                        // 지금 타일들이 가리키는 머티리얼: 스크립트 필드(FloorRenderer.material) / 렌더러가 쓰는 것(sharedMaterials)
                        var byField = new HashSet<Material>(); var byRend = new HashSet<Material>(); int same = 0, n = 0, slots = 0;
                        foreach (var f in ADOBase.lm.listFloors)
                        {
                            if (f == null || f.floorRenderer == null) continue; n++;
                            var m = f.floorRenderer.material; if (m != null) byField.Add(m);
                            var sm = f.floorRenderer.renderer.sharedMaterials; slots += sm.Length; foreach (var x in sm) if (x != null) byRend.Add(x);
                            if (sm.Length > 0 && ReferenceEquals(sm[0], m)) same++;
                        }
                        var both = new HashSet<Material>(byField); both.UnionWith(byRend);
                        Log("타일 " + n + "개: 스크립트 필드 머티리얼 " + byField.Count + "개, 렌더러 머티리얼 " + byRend.Count + "개(슬롯 " + slots + "), 합 " + both.Count + "개, 둘이 같은 타일 " + same + "개, 첫 타일 id " + ADOBase.lm.listFloors[0].GetInstanceID());
                        return true;
                    }
                case "listtail":
                    {
                        // 지금 맵 이벤트 목록의 내부 배열에서 Count 뒤에 남은 것 (지난 맵 이벤트가 남아 있는지)
                        var ld2 = ADOBase.customLevel != null ? ADOBase.customLevel.levelData : null;
                        if (ld2 == null) { Log("listtail: 맵 없음"); return true; }
                        foreach (var g in Resources.FindObjectsOfTypeAll<scnGame>())
                        {
                            var gl = g.levelData;
                            Log("listtail scnGame#" + g.GetInstanceID() + " 장면 " + g.gameObject.scene.IsValid() + ", ADOBase.customLevel 와 같음 " + ReferenceEquals(g, ADOBase.customLevel) + ", levelData 이벤트 " + (gl != null ? gl.levelEvents.Count : -1) + ", 지금 levelData 와 같음 " + ReferenceEquals(gl, ld2));
                        }
                        var edc = ed != null ? HarmonyLib.Traverse.Create(ed).Field("customLevel").GetValue() as scnGame : null;
                        Log("listtail scnEditor.customLevel = ADOBase.customLevel ? " + ReferenceEquals(edc, ADOBase.customLevel) + (edc != null && edc.levelData != null ? ", 그 levelData 이벤트 " + edc.levelData.levelEvents.Count : ""));
                        var itemsF = typeof(List<ADOFAI.LevelEvent>).GetField("_items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        foreach (var pr in new[] { new KeyValuePair<string, List<ADOFAI.LevelEvent>>("levelEvents", ld2.levelEvents), new KeyValuePair<string, List<ADOFAI.LevelEvent>>("decorations", ld2.decorations) })
                        {
                            var arr = itemsF.GetValue(pr.Value) as ADOFAI.LevelEvent[];
                            int beyond = 0; if (arr != null) for (int i = pr.Value.Count; i < arr.Length; i++) if (arr[i] != null) beyond++;
                            Log("listtail " + pr.Key + ": Count " + pr.Value.Count + ", 배열 길이 " + (arr == null ? -1 : arr.Length) + ", Count 뒤에 남은 것 " + beyond);
                        }
                        return true;
                    }
                case "whoholdsev":
                    {
                        // 지금 맵에 없는 레벨 이벤트(지난 맵 것)를 붙잡는 곳: 정적 필드 + 살아 있는 모든 MonoBehaviour 에서 출발
                        var cur = new HashSet<object>();
                        var ld = ADOBase.customLevel != null ? ADOBase.customLevel.levelData : null;
                        if (ld != null)
                        {
                            foreach (var e in ld.levelEvents) cur.Add(e); foreach (var e in ld.decorations) cur.Add(e);
                            foreach (var fn in new[] { "levelSettings", "trackSettings", "backgroundSettings", "cameraSettings", "miscSettings", "eventSettings", "decorationSettings" })
                            { var v = HarmonyLib.Traverse.Create(ld).Field(fn).GetValue(); if (v != null) cur.Add(v); }
                        }
                        var roots = new List<KeyValuePair<object, string>>();
                        var byType = new Dictionary<string, int>(); int inScene = 0, noScene = 0, destroyedGo = 0;
                        foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
                        {
                            if (mb == null) continue;
                            roots.Add(new KeyValuePair<object, string>(mb, "장면:" + mb.GetType().Name));
                            string k = mb.GetType().Name; int c; byType.TryGetValue(k, out c); byType[k] = c + 1;
                            if (mb.gameObject.scene.IsValid()) inScene++; else noScene++;
                        }
                        var top = new List<KeyValuePair<string, int>>(byType); top.Sort((x, y) => y.Value.CompareTo(x.Value));
                        var tsb = new System.Text.StringBuilder();
                        for (int i = 0; i < top.Count && i < 15; i++) tsb.Append(' ').Append(top[i].Key).Append('=').Append(top[i].Value);
                        int floorsAlive = 0; foreach (var f in Resources.FindObjectsOfTypeAll<scrFloor>()) if (f != null && f.gameObject.scene.IsValid()) floorsAlive++;
                        Log("살아 있는 MonoBehaviour " + roots.Count + "개 (장면 안 " + inScene + ", 장면 밖(에셋·프리팹) " + noScene + "), 장면 안 타일 " + floorsAlive + "개, 지금 맵 타일 " + (ADOBase.lm != null && ADOBase.lm.listFloors != null ? ADOBase.lm.listFloors.Count : -1) + "개 | 종류별:" + tsb);
                        GC.Collect();
                        var hsw = System.Diagnostics.Stopwatch.StartNew();
                        Log("지금 맵(이벤트 " + cur.Count + "개)에 없는 LevelEvent 를 붙잡는 곳 (출발 " + roots.Count + "개 + 정적): " + HeapPath.Find(o => o is ADOFAI.LevelEvent && !cur.Contains(o), "옛 LevelEvent", 20000000, 40, roots, null, true) + " (" + hsw.ElapsedMilliseconds + "ms)");
                        return true;
                    }
                case "whoholds":
                    { var wt = string.IsNullOrEmpty(arg) ? typeof(scrFloor) : TypeNames.Find(arg.Trim()); if (wt == null) { Log("whoholds: 형식 없음 " + arg); return true; } GC.Collect(); var hsw = System.Diagnostics.Stopwatch.StartNew(); Log("지워진 " + wt.Name + " 을 붙잡는 곳: " + HeapPath.Find(wt, 6000000, 12) + " (" + hsw.ElapsedMilliseconds + "ms)"); return true; }
                case "deadroots": DeadRoots(arg); return true;   // 지워진 옛 장식 등에 닿는 경로를 출발점 묶음별로
                case "redeco":   // 편집기에서 장식 전부 다시 만들기(실행 취소 등과 같은 길) <횟수>: 장식 재질이 쌓이는지
                    {
                        int times = int.TryParse(arg, out var tv) ? tv : 1; long freed = LeakGuard.DecoMaterialsFreed; var rsw = System.Diagnostics.Stopwatch.StartNew();
                        int before = Resources.FindObjectsOfTypeAll<Material>().Length; for (int i = 0; i < times; i++) scnEditor.instance.UpdateDecorationObjects();
                        Log("[redeco] " + times + "번 " + rsw.ElapsedMilliseconds + "ms, 재질 " + before + " -> " + Resources.FindObjectsOfTypeAll<Material>().Length + ", 장식 재질 지움 " + (LeakGuard.DecoMaterialsFreed - freed)); return true;
                    }
                case "menu": ADOBase.controller.QuitToMainMenu(); Log("메뉴로 나가기: " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name); return true;   // 뒤에 wait
                case "scenename": Log("[scenename] " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + ", 떠난 맵 정리 " + LeakGuard.LevelsReleased + "번"); return true;
                case "statcount":   // 정적 필드의 목록·사전·배열 가운데 500개 넘는 것과, 그중 지워진 유니티 물건이 몇 개인지 (모든 어셈블리)
                    {
                        var ssb = new System.Text.StringBuilder("[statcount] " + arg + ":"); int shownS = 0;
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            if (asm.IsDynamic) continue; { string an = asm.GetName().Name, loc = ""; try { loc = asm.Location ?? ""; } catch { } if (!(an.StartsWith("StutterFix") || an.StartsWith("Assembly-CSharp") || an.StartsWith("DOTween") || loc.IndexOf("Mods", StringComparison.OrdinalIgnoreCase) >= 0)) continue; } Type[] ts; try { ts = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException ex) { ts = ex.Types; } catch { continue; }
                            foreach (var t in ts)
                            {
                                if (t == null || t.ContainsGenericParameters) continue; System.Reflection.FieldInfo[] sf; try { sf = t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly); } catch { continue; }
                                foreach (var fi in sf)
                                {
                                    if (fi.IsLiteral || !typeof(System.Collections.IEnumerable).IsAssignableFrom(fi.FieldType) || fi.FieldType == typeof(string)) continue;
                                    object v; try { v = fi.GetValue(null); } catch { continue; } if (v == null) continue;
                                    int cnt = v is System.Collections.ICollection ic ? ic.Count : -1; if (cnt < 0) { try { cnt = (int)(v.GetType().GetProperty("Count")?.GetValue(v) ?? -1); } catch { } }
                                    if (cnt < 500) continue; int dead = 0, live = 0;
                                    var el = fi.FieldType.IsArray ? fi.FieldType.GetElementType() : null;
                                    if (el == null || !el.IsPrimitive) try { foreach (var x in v is System.Collections.IDictionary d ? d.Keys : (System.Collections.IEnumerable)v) { if (x is UnityEngine.Object u) { if (u == null) dead++; else live++; } } if (v is System.Collections.IDictionary d2) foreach (var x in d2.Values) if (x is UnityEngine.Object u && u == null) dead++; } catch { }
                                    ssb.Append("\n  ").Append(dead > 0 ? "** " : "").Append(t.FullName).Append('.').Append(fi.Name).Append(" 개수 ").Append(cnt).Append(" 지워진 것 ").Append(dead).Append(" 살아 있는 것 ").Append(live); if (++shownS > 400) break;
                                }
                            }
                        }
                        Log(ssb.ToString()); return true;
                    }
                case "objcount":   // objcount <이름>: 살아 있는 엔진 물건을 종류별로(지난번과의 차이), 장면 밖 것은 이름별로. 맵을 바꿀 때 쌓이는 것을 찾는다
                    {
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        var by = new Dictionary<string, int>(); int total = 0;
                        foreach (var o in Resources.FindObjectsOfTypeAll<UnityEngine.Object>())
                        {
                            if (o == null) continue;
                            total++;
                            var go = o as GameObject; if (go == null && o is Component cc) go = cc.gameObject;
                            string where = go != null ? (go.scene.IsValid() ? (go.scene.name == "DontDestroyOnLoad" ? "유지:" : "장면:") : "프리팹:") : "에셋:";
                            string k = where + o.GetType().Name;
                            by.TryGetValue(k, out int c); by[k] = c + 1;
                            if (go == null || where != "장면:") { string nm = k + "/" + System.Text.RegularExpressions.Regex.Replace(o.name ?? "", @"\d+", "#"); if (nm.Length > 70) nm = nm.Substring(0, 70); by.TryGetValue(nm, out c); by[nm] = c + 1; }
                        }
                        var top = new List<KeyValuePair<string, int>>();
                        foreach (var kv in by) { objLast.TryGetValue(kv.Key, out int was); top.Add(new KeyValuePair<string, int>(kv.Key + (objLast.Count > 0 ? " " + kv.Value + "개 차이" : ""), objLast.Count > 0 ? kv.Value - was : kv.Value)); }
                        top.Sort((x, y) => y.Value.CompareTo(x.Value));
                        var osb = new System.Text.StringBuilder("[objcount] " + arg + ": 전체 " + total + "개, 관리 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB");
                        for (int i = 0; i < top.Count && i < 45 && top[i].Value > 0; i++) osb.Append("\n  ").Append(top[i].Key).Append(' ').Append(top[i].Value);
                        Log(osb.ToString()); if (objLast.Count == 0) objLast = by;
                        return true;
                    }
                case "whoholdsmat":
                    {
                        var cur = new HashSet<Material>();
                        foreach (var f in ADOBase.lm.listFloors) if (f != null && f.floorRenderer != null) { if (f.floorRenderer.material != null) cur.Add(f.floorRenderer.material); foreach (var x in f.floorRenderer.renderer.sharedMaterials) if (x != null) cur.Add(x); }
                        var orphan = new HashSet<object>(); int total = 0;
                        foreach (var m in Resources.FindObjectsOfTypeAll<Material>()) if (m.name == "FloorMeshDefault (Instance)" && !cur.Contains(m)) { total++; if (orphan.Count < 2000) orphan.Add(m); }
                        var hsw = System.Diagnostics.Stopwatch.StartNew();
                        Log("버려진 타일 머티리얼 " + total + "개 중 " + orphan.Count + "개를 찾음: " + HeapPath.Find(o => orphan.Contains(o), "버려진 머티리얼", 20000000, 12) + " (" + hsw.ElapsedMilliseconds + "ms)");
                        return true;
                    }
                case "orphanmat":
                    {
                        // 지금 어떤 렌더러도 쓰지 않는 머티리얼 사본((Instance))을 이름별로 센다
                        var used = new HashSet<Material>();
                        try { foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>()) { var sm = r.sharedMaterials; if (sm != null) foreach (var x in sm) if (x != null) used.Add(x); } } catch (Exception ex) { Log("[orphanmat] 렌더러 " + ex.Message); }
                        try { foreach (var g in Resources.FindObjectsOfTypeAll<UnityEngine.UI.Graphic>()) { var x = g.material; if (x != null) used.Add(x); } } catch (Exception ex) { Log("[orphanmat] UI " + ex.Message); }
                        var byName = new Dictionary<string, List<Material>>();
                        foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
                        {
                            string mn = m == null ? null : m.name;
                            if (mn == null || used.Contains(m) || !mn.EndsWith("(Instance)")) continue;
                            if (!byName.TryGetValue(mn, out var l)) byName[mn] = l = new List<Material>();
                            l.Add(m);
                        }
                        var top = new List<KeyValuePair<string, List<Material>>>(byName); top.Sort((x, y) => y.Value.Count.CompareTo(x.Value.Count));
                        var sbm = new System.Text.StringBuilder("[orphanmat] 렌더러가 안 쓰는 머티리얼 사본:");
                        for (int i = 0; i < top.Count && i < 6; i++) sbm.Append(" ").Append(top[i].Key).Append("=").Append(top[i].Value.Count);
                        Log(sbm.ToString());
                        // (HeapPath 로 붙잡는 경로를 찾으면 지워진 장식 2만 8천 개를 훑다가 게임이 죽었다: 세기만 한다)
                        return true;
                    }
                case "dotclear":
                    DG.Tweening.DOTween.ClearCachedTweens(); Log("DOTween 재활용 풀 비움"); return true;
                case "killorphans":
                    {
                        var cur = new HashSet<Material>();
                        foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>()) foreach (var x in r.sharedMaterials) if (x != null) cur.Add(x);
                        foreach (var f in ADOBase.lm.listFloors) if (f != null && f.floorRenderer != null && f.floorRenderer.material != null) cur.Add(f.floorRenderer.material);
                        int k = 0;
                        foreach (var m in Resources.FindObjectsOfTypeAll<Material>()) if (m.name == "FloorMeshDefault (Instance)" && !cur.Contains(m)) { UnityEngine.Object.Destroy(m); k++; }
                        Log("버려진 타일 머티리얼 " + k + "개 지움 (시험)");
                        return true;
                    }
                case "orphanrend":
                    {
                        // 버려진 타일 머티리얼을 아직 쓰는 렌더러가 있는지 (지금 맵 목록 밖의 렌더러)
                        var cur = new HashSet<Material>();
                        foreach (var f in ADOBase.lm.listFloors) if (f != null && f.floorRenderer != null) foreach (var x in f.floorRenderer.renderer.sharedMaterials) if (x != null) cur.Add(x);
                        var desc = new Dictionary<string, int>(); int n = 0;
                        foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                        {
                            foreach (var m in r.sharedMaterials)
                            {
                                if (m == null || cur.Contains(m) || !m.name.EndsWith("(Instance)")) continue;
                                if (!m.name.StartsWith("FloorMeshDefault")) continue;
                                n++;
                                var t = r.transform; string path = t.name; for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
                                var comps = new System.Text.StringBuilder(); foreach (var c in r.GetComponents<Component>()) comps.Append(c == null ? "null" : c.GetType().Name).Append(',');
                                string k = path.Length > 80 ? path.Substring(0, 80) : path; k = System.Text.RegularExpressions.Regex.Replace(k, @"\d+", "#") + " [" + comps + "] 켜짐=" + r.gameObject.activeInHierarchy + " 장면=" + r.gameObject.scene.name;
                                int c0; desc.TryGetValue(k, out c0); desc[k] = c0 + 1;
                                break;
                            }
                        }
                        var sbr = new System.Text.StringBuilder("버려진 타일 머티리얼을 쓰는 렌더러 " + n + "개:");
                        int shown = 0; foreach (var kv in desc) { if (shown++ >= 8) break; sbr.Append("\n  ").Append(kv.Value).Append("개: ").Append(kv.Key); }
                        Log(sbr.ToString());
                        return true;
                    }
                case "newmats":
                    {
                        // 참조 없는 머티리얼을 만들어 둔다 (에셋 정리가 이런 것을 치우는지 시험)
                        var sh = Shader.Find("Sprites/Default");
                        for (int i = 0; i < 1000; i++) { var m = new Material(sh); m.name = "SFTestMat"; }
                        var src = ADOBase.lm.listFloors[0].floorRenderer.renderer;
                        var go = new GameObject("SFTestRend"); var mr = go.AddComponent<MeshRenderer>(); mr.sharedMaterial = src.sharedMaterial;
                        for (int i = 0; i < 1000; i++) { var inst = mr.material; mr.sharedMaterial = src.sharedMaterial; }   // renderer.material 로 복제된 것 1000개
                        UnityEngine.Object.Destroy(go);
                        Log("시험 머티리얼 만듦");
                        return true;
                    }
                case "countmats":
                    {
                        int a = 0, b = 0;
                        foreach (var m in Resources.FindObjectsOfTypeAll<Material>()) { if (m.name == "SFTestMat") a++; else if (m.name.EndsWith("(Instance)") && m.name.StartsWith(ADOBase.lm.listFloors[0].floorRenderer.renderer.sharedMaterial.name.Replace(" (Instance)", ""))) b++; }
                        Log("시험 머티리얼 남음: new Material " + a + "개, 타일 머티리얼 이름의 (Instance) " + b + "개");
                        return true;
                    }
                case "whoholds2":
                    {
                        // 버려진 타일 머티리얼이나 지워진 타일/타일 렌더러에 닿는 경로를 출발점 묶음별로 (mods / game / scene)
                        var cur = new HashSet<Material>();
                        foreach (var f in ADOBase.lm.listFloors) if (f != null && f.floorRenderer != null) { if (f.floorRenderer.material != null) cur.Add(f.floorRenderer.material); foreach (var x in f.floorRenderer.renderer.sharedMaterials) if (x != null) cur.Add(x); }
                        var orphan = new HashSet<object>();
                        foreach (var m in Resources.FindObjectsOfTypeAll<Material>()) if (m.name == "FloorMeshDefault (Instance)" && !cur.Contains(m)) orphan.Add(m);
                        Func<object, bool> isT = o => orphan.Contains(o) || ((o is scrFloor || o is FloorRenderer) && (UnityEngine.Object)o == null);
                        HeapPath.SkipInto = o => (o is scrFloor || o is ffxPlusBase || o is FloorRenderer) && (UnityEngine.Object)o != null;
                        string gameAsm = typeof(scrFloor).Assembly.GetName().Name, self = typeof(AutoTest).Assembly.GetName().Name;
                        List<KeyValuePair<object, string>> roots = null;
                        Func<System.Reflection.Assembly, bool> af = null;
                        if (arg == "mods") af = a => { var n = a.GetName().Name; return n != gameAsm && n != self && !n.StartsWith("Unity") && !n.StartsWith("System") && n != "mscorlib" && !n.StartsWith("Mono.") && !n.Contains("Harmony") && !n.StartsWith("DOTween") && n != "netstandard"; };
                        else if (arg == "floors") { HeapPath.SkipInto = null; roots = new List<KeyValuePair<object, string>>(); foreach (var f in ADOBase.lm.listFloors) if (f != null) roots.Add(new KeyValuePair<object, string>(f, "새 타일")); }
                        else if (arg == "self") af = a => a.GetName().Name == self;
                        else if (arg == "game") af = a => a.GetName().Name == gameAsm || a.GetName().Name.StartsWith("DOTween") || a.GetName().Name.StartsWith("Assembly-CSharp");
                        else
                        {
                            roots = new List<KeyValuePair<object, string>>();
                            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>()) if (!(mb is scrFloor) && !(mb is ffxPlusBase) && !(mb is FloorRenderer)) roots.Add(new KeyValuePair<object, string>(mb, "장면:" + mb.GetType().Name));
                        }
                        var hsw = System.Diagnostics.Stopwatch.StartNew();
                        Log("[" + arg + "] 버려진 머티리얼 " + orphan.Count + "개: " + HeapPath.Find(isT, "버려진 것", (arg == "game" || arg == "scene") ? 9000000 : 3000000, 16, roots, af) + " (" + hsw.ElapsedMilliseconds + "ms)");
                        HeapPath.SkipInto = null;
                        return true;
                    }
                case "unpatch":
                    new Harmony(Main.Entry.Info.Id).UnpatchAll(Main.Entry.Info.Id); Log("이 모드의 게임 패치를 모두 뗌 (비교용)"); return true;
                case "orphaninfo":
                    {
                        var cur = new HashSet<Material>();
                        foreach (var f in ADOBase.lm.listFloors) if (f != null && f.floorRenderer != null) { if (f.floorRenderer.material != null) cur.Add(f.floorRenderer.material); foreach (var x in f.floorRenderer.renderer.sharedMaterials) if (x != null) cur.Add(x); }
                        var flags = new Dictionary<string, int>(); int total = 0;
                        foreach (var m in Resources.FindObjectsOfTypeAll<Material>()) if (m.name == "FloorMeshDefault (Instance)" && !cur.Contains(m)) { total++; string k = m.hideFlags.ToString(); int c; flags.TryGetValue(k, out c); flags[k] = c + 1; }
                        var sbf = new System.Text.StringBuilder(); foreach (var kv in flags) sbf.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
                        int curFlags = 0; foreach (var m in cur) if (m.hideFlags != HideFlags.None) curFlags++;
                        Log("버려진 타일 머티리얼 " + total + "개, hideFlags:" + sbf + " / 지금 타일 것 중 hideFlags 있는 것 " + curFlags + "/" + cur.Count);
                        return true;
                    }
                case "unload":
                    { var usw = System.Diagnostics.Stopwatch.StartNew(); var op = Resources.UnloadUnusedAssets(); Log("에셋 정리 요청 (" + usw.ElapsedMilliseconds + "ms)"); return true; }
                case "census":
                    LeakGuard.CensusNow(arg.Length > 0 ? arg : "자동 시험");
                    { var all = Resources.FindObjectsOfTypeAll<scrFloor>(); int act = 0; foreach (var f in all) if (f.gameObject.activeInHierarchy) act++; Log("타일 오브젝트 전체 " + all.Length + "개(켜진 것 " + act + "), 지금 맵 목록 " + (ADOBase.lm != null ? ADOBase.lm.listFloors.Count : -1) + "개, 박자 알림 목록 " + (scrConductor.instance != null ? scrConductor.instance.onBeats.Count : -1) + "개"); }
                    return true;
                case "beatfix":
                    BeatFix.Enabled = arg != "off"; Log("박자 알림 건너뛰기 " + (BeatFix.Enabled ? "켬" : "끔")); return true;
                case "tilecullmin": TileCull.MinFloors = int.Parse(arg.Trim()); Log("화면 밖 타일 최소 타일 수 " + TileCull.MinFloors); return true;
                case "imgstore":   // imgstore [trim <MB>|clear]: 이미지 저장 공간 (시험용 폴더에서만 쓴다)
                    if (arg.StartsWith("trim ")) AssetDiskCache.Trim(long.Parse(arg.Substring(5)) << 20); else if (arg == "clear") AssetDiskCache.Trim(0);
                    Log("이미지 저장 공간 " + (PersistentBlobCache.Folder(System.IO.Path.GetFullPath(AssetDiskCache.Root))?.Total() ?? -1) / 1048576 + "MB, 지우는 중 " + AssetDiskCache.Busy + ", " + AssetDiskCache.Root + " " + AssetDiskCache.Note); return true;
                case "gameshape":   // 게임 코드 확인 값(tools/gameshape 의 값과 같아야 한다)
                    { var gm = typeof(scnGame).Module; Log("[게임 버전] 판 " + gm.ModuleVersionId + " 확인한 판 " + GameShape.Known(gm) + " 강제 " + GameShape.Force + " | 상태 " + GameShape.State + " | " + GameShape.DecodeHash(gm).ToString("X16") + " " + GameShape.SplitHash(gm).ToString("X16") + " " + GameShape.MoveStartHash(gm).ToString("X16")); return true; }
                case "resetdefaults":   // "모두 권장값으로" 를 누른 뒤 새 설정과 다른 항목을 적는다
                    {
                        SettingsWindow.Instance.ResetDefaults(); var fr = new Settings(); int same = 0; var off = new List<string>(); var kept = new List<string>();
                        foreach (var f in typeof(Settings).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                        { if (Equals(f.GetValue(fr), f.GetValue(Main.Config))) same++; else (SettingsWindow.KeptOnReset(f.Name) ? kept : off).Add(f.Name + "=" + f.GetValue(Main.Config)); }
                        Log("권장값으로: 같음 " + same + ", 틀림 " + off.Count + " " + string.Join(", ", off) + " | 사용자 것이라 둠: " + string.Join(", ", kept)); return true;
                    }
                case "tilecull":
                    TileCull.ForceOff = arg == "off"; Log("화면 밖 타일 " + (TileCull.ForceOff ? "끔" : "켬")); return true;
                case "wrapempty":
                    {
                        // wrapempty <타입.메서드> ...: 빈 prefix 를 건다(측정 도구나 다른 모드가 감싸기만 해도 게임이 달라지는 함수 찾기). 로그에 지금 걸린 패치 소유자도.
                        var hw = new Harmony("StutterFix.WrapEmpty");
                        foreach (var full in arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            int dot = full.LastIndexOf('.'); var ty = TypeNames.Find(full.Substring(0, dot)); int n = 0;
                            foreach (var m in ty.GetMethods(AccessTools.allDeclared))
                                if (m.Name == full.Substring(dot + 1) && !m.IsAbstract && !m.IsGenericMethodDefinition)
                                {
                                    var inf = Harmony.GetPatchInfo(m); var own = inf == null ? "-" : string.Join(",", new List<string>(inf.Owners).ToArray());
                                    hw.Hook(m, prefix: new HarmonyMethod(typeof(AutoTest), nameof(WrapEmptyPrefix))); n++;
                                    Log("wrapempty " + full + " 이미 걸린 곳: " + own + (inf != null ? ", transpiler " + inf.Transpilers.Count : ""));
                                }
                            if (n == 0) throw new Exception("wrapempty 함수 없음 " + full);
                        }
                        return true;
                    }
#if AUTOTEST
                case "loadtrace": Log("[열기 자리] " + (arg == "on" ? "켬" : LoadTrace.Dump(Path.Combine(Main.Entry.Path, "loadtrace.txt")))); if (arg == "on") LoadTrace.Start(); return true;   // on 하고 맵을 연 뒤 dump
                case "decoonce": { var g = scnGame.instance; g.imgHolder.Unload(onlyIfUnused: false); g.UpdateDecorationObjects(); decoOnce++; if (decoOnce % 25 == 0) Log("[장식 단계만] " + decoOnce + "번"); return true; }   // 맵 열기의 장식 단계만 한 번(이미지도 처음부터)
                case "pngcheck": Log("[PNG 대조] " + arg + ImagePrefetch.PngCheck(arg)); return true;
                case "stuck": { long s0 = System.Diagnostics.Stopwatch.GetTimestamp(); string t = System.Threading.Tasks.Task.Run(() => StuckReport.Text()).Result; Log("[멈춤 기록 시험] " + ((System.Diagnostics.Stopwatch.GetTimestamp() - s0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1") + "ms" + t); if (arg.Length > 0) System.Threading.Thread.Sleep(int.Parse(arg) * 1000); return true; }   // 지금 자리 읽기, <초> 를 주면 그만큼 멈춰 감시가 적는지
                case "waitrace": Log("[기다림 시험] " + arg + ": " + WaitRace.Run(arg)); return true;   // 맵 여는 동안의 기다림만 되풀이
#endif
                case "modtoggle":
                    {
                        // modtoggle: 모드를 껐다 켠다(UMM 의 켜기/끄기와 같은 함수). 끈 동안 이 모드의 패치가 하나라도 남으면 실패.
                        // 켠 뒤의 개수는 modpatchwait 로 본다(화면 밖 타일 끄기는 뒤에서 게임 코드를 훑은 다음 건다).
                        var before = OwnPatches(); if (modPatchBase == null) modPatchBase = before; int n0 = OwnTotal(before);
                        var tog = AccessTools.Method(typeof(Main), "OnToggle");
#if AUTOTEST
                        int bad = DetourCheck.Run("끄기 전"); var flags = DetourCheck.Flags();
#endif
                        bool off = (bool)tog.Invoke(null, new object[] { Main.Entry, false }); var left = OwnPatches(); int n1 = OwnTotal(left);
#if AUTOTEST
                        bad += DetourCheck.Run("끈 직후");
                        // gc: 버려진 연결의 마무리(finalizer)까지 돌린 뒤에도 그대로인지
                        if (arg.Trim() == "gc") { GC.Collect(); GC.WaitForPendingFinalizers(); bad += DetourCheck.Run("끈 뒤 GC"); }
                        if (bad > 0) throw new Exception("modtoggle 잘못된 연결 " + bad + "개: 켜지 않고 멈춤");
#endif
                        bool on = (bool)tog.Invoke(null, new object[] { Main.Entry, true }); int n2 = OwnTotal(OwnPatches());
#if AUTOTEST
                        bad += DetourCheck.Run("켠 직후"); Log("[값 비교] 끄기 전>켠 뒤 " + DetourCheck.FlagDiff(flags, DetourCheck.Flags()));
                        if (arg.Trim() == "gc") { GC.Collect(); GC.WaitForPendingFinalizers(); bad += DetourCheck.Run("켠 뒤 GC"); }
                        if (bad > 0) throw new Exception("modtoggle 켠 뒤 잘못된 연결 " + bad + "개");
#endif
                        Log("modtoggle 패치 " + n0 + " -> 끔 " + n1 + " -> 켬 직후 " + n2 + ", 끄기 " + off + " 켜기 " + on + (n1 > 0 ? ", 남은 것 " + OwnDiff(left, new SortedDictionary<string, int>()) : ""));
                        if (!off || !on || n1 != 0) throw new Exception("modtoggle 끌 때 패치가 남음");
                        return true;
                    }
#if AUTOTEST
                case "jitbytes": Log("[jitbytes] " + DetourCheck.Dump(arg, "E:/StutterFixWork/jit")); return true;
                case "statedump": Log("[statedump] " + PatchBatch.Dump(modDir)); return true;   // 걸린 패치와 모드의 상태값 전부
                case "detourcheck": if (DetourCheck.Run(arg) > 0) throw new Exception("잘못된 연결"); return true;
#endif
                case "modpatchwait":
                    {
                        // modpatchwait [최대 초=60]: 켠 뒤 패치가 종류별로 처음과 같아질 때까지 1초마다 본다. 시간이 지나도 모자라면 빠진 종류를 적고 실패.
                        if (modPatchBase == null) throw new Exception("modtoggle 먼저");
                        if (now < modPatchNext) return false;
                        modPatchNext = now + 1f;
                        float lim; if (!float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lim)) lim = 60f;
                        var cur = OwnPatches(); string diff = OwnDiff(modPatchBase, cur);
                        if (diff.Length == 0) { Log("modpatchwait 처음과 같음: " + OwnTotal(cur) + "개, " + (now - stepStart).ToString("F0") + "초 뒤"); modPatchNext = 0f; return true; }
                        if (now - stepStart < lim) return false;
                        modPatchNext = 0f;
                        throw new Exception("modpatchwait " + OwnTotal(cur) + "/" + OwnTotal(modPatchBase) + " 다른 종류(처음 - 지금): " + diff);
                    }
                case "pausestate":
                    Log("pausestate paused=" + (scrController.instance != null && scrController.instance.paused) + " playMode=" + (ed != null && ed.playMode) + " timeScale=" + Time.timeScale + " isLoading=" + (ADOBase.customLevel != null && ADOBase.customLevel.isLoading));
                    return true;
#if AUTOTEST
                case "exitwhy": ExitFix.WhyFull = arg.Trim() != "off"; return true;
                case "floormat": { var a = arg.Trim(); if (a == "verify") FloorMatReset.Verify = true; else if (a == "noverify") FloorMatReset.Verify = false; else if (a != "") FloorMatReset.Enabled = a != "off"; Log("[floormat] " + FloorMatReset.State()); return true; }
                case "recolorfast": { var a = arg.Trim(); if (a != "") RecolorDefer.Fast = a != "off"; Log("[recolorfast] 켬 " + RecolorDefer.Fast + " 한 번에 " + RecolorDefer.FastTiles + " 원래 길 " + RecolorDefer.FastBack + " 미룬 색 " + RecolorDefer.Deferred); return true; }
                case "recolorlean": { var a = arg.Trim(); if (a == "verify") RecolorLean.Verify = true; else if (a == "noverify") RecolorLean.Verify = false; else if (a != "") RecolorLean.Enabled = a != "off"; Log("[recolorlean] " + RecolorLean.State()); return true; }
                case "allocwho": { var a = arg.Trim(); if (a == "on") AllocWho.Start(); else if (a == "off") AllocWho.Stop(); else if (a == "clear") AllocWho.Clear(); else AllocWho.Report(a); return true; }
                case "gcwho": if (arg.Trim() == "off") GcWho.Stop(); else GcWho.Start(); return true;
#endif
                case "gcidle": if (arg.Trim() != "") GcControl.IdleClean = arg.Trim() == "on"; Log("[gcidle] " + GcControl.IdleClean + " 미룸 " + GcControl.IdleDeferred + " 치움 " + GcControl.IdleCleans + " 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB"); return true;
                case "gcloadhold":
                    GcControl.LoadHold = arg.Trim() == "on"; Log("맵 열기 자동 GC 막기(시험) " + (GcControl.LoadHold ? "켬" : "끔")); return true;
                case "gcfull":
                    { var gsw = System.Diagnostics.Stopwatch.StartNew(); int c0 = GC.CollectionCount(0); GC.Collect(); Log("GC 한 번에 끝냄 " + gsw.ElapsedMilliseconds + "ms (그 전 수집 횟수 " + c0 + ", 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB, 모드 " + UnityEngine.Scripting.GarbageCollector.GCMode + ", 점진 " + UnityEngine.Scripting.GarbageCollector.isIncremental + ")"); return true; }
                case "campan":
                    {
                        // (개발자용 조사) 편집 화면에서 카메라를 매 프레임 옮기며(끌기와 같은 방식) 프레임 시간·엔진 단계·타일 보임 이벤트를 잰다
                        if (ed == null) { Log("campan: 에디터 아님"); return true; }
                        var parts = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        float secs = parts.Length > 0 ? float.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) : 5f;
                        float speed = parts.Length > 1 ? float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 20f;
                        var camF = HarmonyLib.AccessTools.Field(typeof(scnEditor), "camera");
                        var cam = camF != null ? camF.GetValue(ed) as Camera : null;
                        if (cam == null) { Log("campan: 카메라 없음"); return true; }
                        if (panPhase == 0)
                        {
                            if (panHarmony == null)
                            {
                                panHarmony = new Harmony("StutterFix.campan");
                                panHarmony.Hook(HarmonyLib.AccessTools.Method(typeof(scrFloor), "OnBecameVisible"), prefix: new HarmonyMethod(typeof(AutoTest), nameof(PanVis)));
                                panHarmony.Hook(HarmonyLib.AccessTools.Method(typeof(scrFloor), "OnBecameInvisible"), prefix: new HarmonyMethod(typeof(AutoTest), nameof(PanInvis)));
                                foreach (var pm in new[] { HarmonyLib.AccessTools.Method(TypeNames.Find("DG.Tweening.Core.DOTweenComponent"), "Update"), HarmonyLib.AccessTools.Method(TypeNames.Find("UnityModManagerNet.UnityModManager+UI"), "Update"), HarmonyLib.AccessTools.Method(typeof(scnEditor), "Update"), HarmonyLib.AccessTools.Method(typeof(scnEditor), "LateUpdate"), HarmonyLib.AccessTools.Method(typeof(scrController), "UpdateInput"), HarmonyLib.AccessTools.Method(TypeNames.Find("PlatformHelper"), "Update"), HarmonyLib.AccessTools.Method(TypeNames.Find("AsyncInputUtils"), "UpdateOffsetTime"), HarmonyLib.AccessTools.Method(typeof(scrPlayer), "Simulated_PlayerControl_Update"), HarmonyLib.AccessTools.Method(typeof(scrConductor), "Update"), HarmonyLib.AccessTools.Method(typeof(scrConductor), "PropagateOnBeat"), HarmonyLib.AccessTools.Method(typeof(scrController), "CheckForAudioOutputChange"), HarmonyLib.AccessTools.Method(typeof(AudioManager), "Play", new[] { typeof(string), typeof(double), typeof(UnityEngine.Audio.AudioMixerGroup), typeof(float), typeof(int) }), HarmonyLib.AccessTools.Method(TypeNames.Find("FloorMesh"), "UpdateAllRequired") })
                                    if (pm != null) panHarmony.Hook(pm, prefix: new HarmonyMethod(typeof(AutoTest), nameof(PanPre)), postfix: new HarmonyMethod(typeof(AutoTest), nameof(PanPost)));
                            }
                            {
                                // 켜진 스크립트 중 Update/LateUpdate 가 있는 것, 종류별 수
                                var cnt = new Dictionary<Type, int>();
                                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                                {
                                    if (mb == null || !mb.isActiveAndEnabled) continue;
                                    var tt = mb.GetType(); int c0; cnt.TryGetValue(tt, out c0); cnt[tt] = c0 + 1;
                                }
                                var tl = new List<KeyValuePair<Type, int>>();
                                foreach (var kv in cnt) { var um = kv.Key.GetMethod("Update", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) ?? kv.Key.GetMethod("LateUpdate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); if (um != null) tl.Add(kv); }
                                tl.Sort((x, y) => y.Value.CompareTo(x.Value));
                                var sbc = new System.Text.StringBuilder("켜진 Update 스크립트:");
                                sbc.Append(" | 도는 트윈 ").Append(DG.Tweening.DOTween.TotalPlayingTweens()).Append("개, 전체 ").Append(DG.Tweening.DOTween.TotalActiveTweens()).Append("개 |");
                                for (int k = 0; k < tl.Count && k < 12; k++) sbc.Append(' ').Append(tl[k].Key.Name).Append('=').Append(tl[k].Value);
                                Log(sbc.ToString());
                            }
                            SlowScan.StartPan();
                            if (Hitch.TimeProbeOn) { TimeProbe.ResetSong(); TimeProbe.Force = true; }
                            Array.Copy(Main.TickCost, panTick0, panTick0.Length); panUpd0 = Main.UpdateTicks; panTimes.Clear();
                            panPhase = 1; panAt = now; panK = 0; panVis = panInvis = 0; panMs.Clear(); panWorst.Clear(); panLast = now;
                            return false;
                        }
                        float dtMs = (now - panLast) * 1000f; panLast = now;
                        if (panMs.Count > 0 || dtMs > 0) { panMs.Add(dtMs); panWorst.Add(new KeyValuePair<float, string>(dtMs, PhaseWatch.TopOfLastFrame(3) + " | 보임 " + panVisFrame + " 안보임 " + panInvisFrame)); }
                        panVisFrame = panInvisFrame = 0;
                        var p = cam.transform.position;
                        var lfp = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
                        if (parts.Length > 2 && parts[2] == "tiles" && lfp != null && lfp.Count > 0)
                        {
                            // 타일 길을 따라 (초당 speed 타일) - 타일이 없는 빈 곳으로 가지 않게
                            panK += speed * Time.unscaledDeltaTime;
                            var fp = lfp[Mathf.Clamp((int)panK, 0, lfp.Count - 1)];
                            if (fp != null) { var q = fp.transform.position; cam.transform.position = new Vector3(q.x, q.y, -10f); }
                        }
                        else cam.transform.position = new Vector3(p.x + speed * Time.unscaledDeltaTime, p.y, -10f);
                        if (now - panAt < secs) return false;
                        panMs.Sort();
                        panWorst.Sort((a, b) => b.Key.CompareTo(a.Key));
                        float sum = 0; foreach (var v in panMs) sum += v;
                        var sb = new System.Text.StringBuilder();
                        sb.Append("카메라 옮기기 ").Append(secs).Append("초, 초당 ").Append(speed).Append(" 칸: 프레임 ").Append(panMs.Count).Append("개, 평균 ").Append((sum / Math.Max(1, panMs.Count)).ToString("F1"))
                          .Append("ms, 95% ").Append(panMs.Count > 0 ? panMs[(int)(panMs.Count * 0.95f)].ToString("F1") : "-").Append("ms, 최대 ").Append(panMs.Count > 0 ? panMs[panMs.Count - 1].ToString("F1") : "-")
                          .Append("ms | 타일 보임 ").Append(panVis).Append("번, 안보임 ").Append(panInvis).Append("번");
                        double tms = 1000.0 / System.Diagnostics.Stopwatch.Frequency; int pf = Math.Max(1, panMs.Count);
                        if (Hitch.TimeProbeOn) { TimeProbe.Force = false; TimeProbe.Report(); }
                        sb.Append("\n  함수별: ").Append(SlowScan.EndPan(pf));
                        sb.Append("\n  박자 알림: 건너뜀 ").Append(BeatFix.Skipped).Append(", 부름 ").Append(BeatFix.Called).Append(", 빠른 길 ").Append(BeatFix.Fast).Append(", 원래 반복 ").Append(BeatFix.Slow).Append(", 목록 틀림 ").Append(BeatFix.Mismatch).Append(", 다시 만들기 ").Append(BeatFix.Rebuilds).Append("번 ").Append(BeatFix.RebuildMs.ToString("F0")).Append("ms, 끝에 더하기 ").Append(BeatFix.Appends).Append("번");
                        sb.Append("\n  beatsettled: ").Append(BeatFix.NoChangeStatus);
                        sb.Append("\n  이 모드 OnUpdate 프레임당 ").Append(((Main.UpdateTicks - panUpd0) * tms / pf).ToString("F2")).Append("ms:");
                        for (int k = 0; k < panTick0.Length; k++) { double v = (Main.TickCost[k] - panTick0[k]) * tms / pf; if (v >= 0.05) sb.Append(' ').Append(Main.TickName[k]).Append(' ').Append(v.ToString("F2")); }
                        foreach (var kv in panTimes) sb.Append(" | ").Append(kv.Key).Append(' ').Append((kv.Value * tms / pf).ToString("F2")).Append("ms/프레임");
                        for (int i = 0; i < panWorst.Count && i < 5; i++) sb.Append("\n  ").Append(panWorst[i].Key.ToString("F1")).Append("ms: ").Append(panWorst[i].Value);
                        Log(sb.ToString());
                        panPhase = 0;
                        return true;
                    }
                case "tilelazy": TileCull.LazyPin = arg.Trim() != "off"; Log("[tilelazy] " + TileCull.LazyPin); return true;
                case "animpool": AnimPool.Enabled = arg.Trim() != "off"; Log("[animpool] " + AnimPool.Enabled); return true;
#if AUTOTEST
                case "scrubfix": if (arg.Trim() == "verify") ScrubFix.Verify = true; else if (arg.Trim() == "noverify") ScrubFix.Verify = false; else if (arg.Trim().StartsWith("skipdone ")) ScrubFix.SkipDone = arg.Trim() != "skipdone off"; else if (arg.Trim() == "shot") ScrubFix.Shots = true; else if (arg.Trim().StartsWith("passed ")) ScrubFix.Passed = arg.Trim() != "passed off"; else if (arg.Trim().StartsWith("plan ")) ImageOffload.PlanSkip = arg.Trim() != "plan off"; else if (arg.Trim().StartsWith("lists ")) ScrubFix.Lists = arg.Trim() != "lists off"; else if (arg.Trim() != "") ScrubFix.Enabled = arg.Trim() != "off"; Log("[scrubfix] " + ScrubFix.State()); return true;
#endif
                case "animpoolstate": Log("[animpool] " + AnimPool.Status); return true;
                case "floorpin": FloorAnim.PinTileCull = arg.Trim() != "off"; Log("[floorpin] " + FloorAnim.PinTileCull); return true;
                case "floorstate": Log(TileSig.State(arg)); return true;
                case "culltest":
                    Log("화면 밖 타일 비교: " + TileCull.RenderCompare()); return true;
                case "framescan":
                    return FrameScan.Step(arg, now);
                case "slowscan":
                    SlowScan.Enabled = arg != "off"; return true;
                case "log":
                    Log(arg); return true;
                case "allocscan":
                    // 곡 중 누가 메모리를 잡는지 15초 동안 모은다 (F9 와 같음, 개발자용)
                    if (!Edition.Dev) { Log("할당 추적은 개발자용만"); return true; }
                    AllocScan.Toggle(); Log("할당 추적 시작");
                    return true;
                case "timeout":
                    float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out stepTimeout);
                    if (stepTimeout < 10f) stepTimeout = 180f;
                    Log("단계 최대 시간 " + stepTimeout + "초");
                    return true;
                case "alttab":
                    {
                        // 옆 스레드가 <지연>초 뒤 Alt+Tab 으로 다른 창으로 갔다가 <머묾>초 뒤 Alt+Tab 으로 돌아온다(사람이 창을 오가는 것 흉내).
                        // 바로 다음 play 의 멈춤 동안 하려고. 글자 입력은 없다.
                        var parts = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        float delay = 1f, hold = 2f;
                        if (parts.Length > 0) float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out delay);
                        if (parts.Length > 1) float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hold);
                        new System.Threading.Thread(() =>
                        {
                            System.Threading.Thread.Sleep((int)(delay * 1000));
                            AltTab(); Lg.I("[자동 시험] Alt+Tab 나감 (옆 스레드)");
                            System.Threading.Thread.Sleep((int)(hold * 1000));
                            AltTab(); Lg.I("[자동 시험] Alt+Tab 돌아옴 (옆 스레드)");
                        }) { IsBackground = true, Name = "StutterFix.AutoTestAltTab" }.Start();
                        Log(string.Format("Alt+Tab 예약: {0}초 뒤 나갔다가 {1}초 뒤 돌아옴", delay, hold));
                        return true;
                    }
#if AUTOTEST
                case "gameopt":   // gameopt <이름> <값> : 게임 자체 옵션을 이 실행에서만 바꾼다. 먼저 게임의 저장을 막아서 사용자의 저장 파일은 그대로다
                {
                    var go = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (go.Length != 2 || PlayerPrefsJson.nonSyncedKeys.Contains(go[0])) throw new Exception("gameopt <이름> <값> (레지스트리에 두는 옵션은 안 됨)");
                    if (!optSaveOff)
                    {
                        new Harmony("StutterFix.autotest.gameopt").Patch(AccessTools.Method(typeof(PlayerPrefsJson), "Save"), prefix: new HarmonyMethod(typeof(AutoTest), nameof(NoSave)));
                        optSaveOff = true;
                    }
                    var gp = PlayerPrefsJson.Get(PlayerPrefsJson.FileType.General); bool gb; int gi;
                    if (bool.TryParse(go[1], out gb)) gp.SetBool(go[0], gb); else if (int.TryParse(go[1], out gi)) gp.SetInt(go[0], gi); else throw new Exception("값은 True/False 나 정수");
                    Log("게임 옵션 " + go[0] + " = " + go[1] + " (이 실행만, 저장 막음) | 경쟁 모드 " + Persistence.enableCompetitiveMode + ", 최고 판정 글자 " + Persistence.hitMarginPerfectText + ", 오차 막대 " + Persistence.hitErrorMeterSize);
                    return true;
                }
                case "hittexts": if (arg == "resend" || arg == "poke" || arg == "pokeloud") { Log("[판정 글자] " + arg + " " + HitTextFade.Resend(arg != "resend", arg == "pokeloud")); return true; } if (arg == "direct off") HitTextFade.Direct = false; else if (arg == "direct on") HitTextFade.Direct = true; else if (arg == "loud") HitTextFade.Quiet = false; else if (arg == "quiet") HitTextFade.Quiet = true; else if (arg == "old") HitTextFade.Direct = HitTextFade.Quiet = false; else if (arg == "new") HitTextFade.Direct = HitTextFade.Quiet = true; Log("[판정 글자] " + arg + " " + HitTextFade.Counts()); return true;
#endif
                case "game":
                    {
                        // 커스텀 맵 목록에서 고른 것처럼 게임 화면(scnGame)으로 연다 (scrController.LoadCustomLevel). 에디터를 거치지 않는다.
                        // 열린 뒤 곡은 "아무 키나 누르기"를 기다린다 -> press
                        if (gamePhase == 0)
                        {
                            if (!File.Exists(arg)) throw new Exception("맵 파일 없음: " + arg);
                            var ctrl = ADOBase.controller;
                            string sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                            if (ctrl == null || sc == "" || sc == "scnSplash" || sc == "scnLoading" || sc == "scnIntro" || now - stepStart < 3f) return false;   // 첫 메뉴가 뜨고 조금 뒤 (RestartAdvisor 와 같은 조건)
                            gameOld = ADOBase.customLevel;   // 이미 게임 화면이면 새 장면이 뜰 때까지 기다린다
                            ctrl.LoadCustomLevel(arg);
                            LoadTl.Start(); gamePhase = 1; openStartedAt = now; Log("게임 화면으로 맵 열기: " + arg);
                            return false;
                        }
                        LoadTl.Frame();
                        if (gamePhase == 1)
                        {
                            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "scnGame" || ADOBase.customLevel == null || ReferenceEquals(ADOBase.customLevel, gameOld) || ADOBase.customLevel.isLoading) return false;
                            gamePhase = 2; waitSec = now; gameOld = null;
                            return false;
                        }
                        if (now - waitSec < 2f) return false;
                        LoadTl.Stop();
                        gamePhase = 0; Log(string.Format("게임 화면 맵 열림 ({0:F1}초, 2초 기다림 포함)", now - openStartedAt));
                        return true;
                    }
                case "press":
                    {
                        // 키를 한 번 누른 것처럼: 다음 입력 확인(scrPlayerManager.AnyValidInputWasTriggered) 한 번만 참
                        if (pressHarmony == null)
                        {
                            pressHarmony = new Harmony(Main.Entry.Info.Id);   // 모드를 내릴 때 같이 풀린다
                            pressHarmony.Hook(AccessTools.Method(typeof(scrPlayerManager), "AnyValidInputWasTriggered"), prefix: new HarmonyMethod(typeof(AutoTest), nameof(PressPrefix)));
                        }
                        if (autoChanged) RDC.auto = desiredAuto;
#if AUTOTEST
                        StartProbe.LoadBPress();
#endif
                        pressPending = true; Log("키 누름");
                        BeginRun("게임 화면");
                        return true;
                    }
                case "retry":
                    {
                        // 에디터에서 죽은 뒤 키를 눌렀을 때와 같은 다시 하기 (scrController.ResetCustomLevel 코루틴)
                        var ctrl = ADOBase.controller;
                        if (ctrl == null) throw new Exception("scrController 없음");
                        if (ed != null && !ed.playMode) throw new Exception("재생 중이 아님");
                        if (autoChanged) RDC.auto = desiredAuto;
#if AUTOTEST
                        StartProbe.LoadBRetry();
#endif
                        ctrl.StartCoroutine(ctrl.ResetCustomLevel());
#if AUTOTEST
                        DecoBake.ObserveGpuMergeRetry();
#endif
                        Log("다시 하기");
                        BeginRun("다시 하기");
                        return true;
                    }
                case "mark":
                    {
                        // 같은 판 안에서 재기 구간을 끊는다 (킥 전/뒤 비교). 새 구간은 0.5초 뒤부터
                        EndRun(); runNo++; runKind = arg; runStart = now - 1.5f;
                        return true;
                    }
                case "kick":
                    {
                        // 느린 판(화면 대기 1.7ms)을 빠른 판으로 바꿀 수 있는지 시험하는 한 번짜리 동작
                        var parts = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        string kind = parts.Length > 0 ? parts[0] : "";
                        int n = parts.Length > 1 ? int.Parse(parts[1]) : 1;
                        if (kind == "present") { for (int i = 0; i < n; i++) WindowGhost.PresentOnce(0); }          // 보통 Present(0,0) n번 (그래픽 스레드)
                        else if (kind == "presentdns") { for (int i = 0; i < n; i++) WindowGhost.PresentOnce(0x21); }
                        else if (kind == "freeze") System.Threading.Thread.Sleep(n);                                      // 메인 스레드 n ms 멈춤
                        else throw new Exception("모르는 킥: " + kind);
                        Log("킥: " + arg);
                        return true;
                    }
                case "tune":
                    PcTune.Measure();
                    Log("PC 맞춤 추천: " + string.Join(", ", PcTune.RecommendLabels().ToArray()));
                    return true;
                case "tunesim":
                    {
                        // 약한 PC(내장 그래픽 + 느린 CPU)인 척 적용했다가 되돌려, 설정이 전과 같은지 본다 (저장 파일도)
                        Func<string> snap = () => { var sb = new System.Text.StringBuilder(); foreach (var f in typeof(Settings).GetFields()) sb.Append(f.Name).Append("=").Append(Convert.ToString(f.GetValue(Main.Config), System.Globalization.CultureInfo.InvariantCulture)).Append(";"); return sb.ToString(); };
                        string before = snap();
                        PcTune.Measure(); PcTune.Integrated = PcTune.GpuWeak = PcTune.CpuWeak = true;
                        var done = PcTune.Apply();
                        string mid = snap();
                        PcTune.Undo();
                        string after = snap();
                        Log("PC 맞춤 시험 적용: " + string.Join(", ", done.ToArray()) + " | 바뀐 값 " + (before == mid ? "없음(이상)" : "있음") + " | 되돌린 뒤 " + (before == after ? "전과 같음" : "다름: " + Diff(before, after)));
                        PcTune.HasResult = false;
                        return true;
                    }
                case "setstate":
                    {
                        // scrController.currentState 를 직접 바꾼다. 에디터 밖에서 죽은 뒤 에디터로 오면 Fail 이 남아 있는 상황을 흉내 내려고.
                        var ctrl = ADOBase.controller;
                        if (ctrl == null) throw new Exception("scrController 없음");
                        var st = (States)Enum.Parse(typeof(States), arg, true);
                        AccessTools.FieldRefAccess<scrController, States>("currentState")(ctrl) = st;
                        Log("게임 상태를 " + st + " 로 바꿈");
                        return true;
                    }
                case "jiggle":
                    {
                        // 옆 스레드가 N초 동안 50ms 마다 마우스 커서를 몇 픽셀씩 움직인다(클릭 없음). 바로 다음 play 의 멈춤 동안
                        // 사람이 마우스를 건드린 것처럼 입력이 쌓이게 하려고. 끝나면 커서를 제자리로.
                        float sec; float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sec);
                        if (sec <= 0f) sec = 5f;
                        int ms = (int)(sec * 1000);
                        new System.Threading.Thread(() =>
                        {
                            POINT p0; GetCursorPos(out p0);
                            var sw = System.Diagnostics.Stopwatch.StartNew(); int n = 0;
                            while (sw.ElapsedMilliseconds < ms) { n++; SetCursorPos(p0.x + (n % 2 == 0 ? 6 : -6), p0.y + (n % 4 < 2 ? 4 : -4)); System.Threading.Thread.Sleep(50); }
                            SetCursorPos(p0.x, p0.y);
                        }) { IsBackground = true, Name = "StutterFix.AutoTestJiggle" }.Start();
                        Log("마우스 움직이기 " + sec + "초 (클릭 없음)");
                        return true;
                    }
                case "auto":
                    {
                        bool on = arg.Equals("on", StringComparison.OrdinalIgnoreCase);
                        if (!autoChanged) { prevAuto = RDC.auto; autoChanged = true; }
                        desiredAuto = on; RDC.auto = on; Log("자동 플레이 " + (on ? "켬" : "끔") + " (재생 때마다 다시 맞춤)");
                        return true;
                    }
                case "open":
                    if (openPhase == 0)
                    {
                        if (!File.Exists(arg)) throw new Exception("맵 파일 없음: " + arg);
                        RestartAdvisor.BeginOpen(arg); openPhase = 1; openStartedAt = now; Log("맵 열기: " + arg);
                        StartMemWatch();
                        return false;
                    }
                    if (openPhase == 1)
                    {
                        if (RestartAdvisor.Opening || ed == null) return false;
                        if (loadingField != null && (bool)loadingField.GetValue(ed)) return false;
                        if (!SamePath(ADOBase.levelPath, arg)) return false;
                        openPhase = 2; waitSec = now;
                        Log(string.Format("열기만 {0:F0}ms, 편집기 들어가기 {1:F0}ms", (System.Diagnostics.Stopwatch.GetTimestamp() - RestartAdvisor.InvokedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency, RestartAdvisor.EditorMs));
                        return false;
                    }
                    if (now - waitSec < 2f) return false;   // 열린 뒤 2초 (이미지 결과 창 등 정리)
                    openPhase = 0; memWatchGen++; Log(string.Format("맵 열림 ({0:F1}초, 열기 요청부터 2초 기다림 포함)", now - openStartedAt));
                    return true;
                case "select":
                    { if (ed == null) throw new Exception("에디터가 아님"); int si = int.Parse(arg); var ssw = System.Diagnostics.Stopwatch.StartNew(); ed.SelectFloor(ADOBase.lm.listFloors[Math.Min(si, ADOBase.lm.listFloors.Count - 1)], true); Log("타일 " + si + " 선택 " + ssw.Elapsed.TotalMilliseconds.ToString("F1") + "ms"); return true; }
                case "seek":
                    {
                        // seek <곡 초> [앞 여유 초=8]: 그 시점 조금 앞 타일을 골라 재생한다 (곡 전체를 돌리지 않고 볼 구간만)
                        if (ed == null) throw new Exception("에디터가 아님");
                        var sp = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        double at = double.Parse(sp[0], System.Globalization.CultureInfo.InvariantCulture);
                        double lead = sp.Length > 1 ? double.Parse(sp[1], System.Globalization.CultureInfo.InvariantCulture) : 8;
                        if (double.IsNaN(at) || double.IsInfinity(at) || at < 0 || double.IsNaN(lead) || double.IsInfinity(lead) || lead < 0)
                            throw new Exception("seek: 곡 시각과 앞 여유는 유한한 0 이상 값이어야 함");
                        if (ed.playMode) throw new Exception("seek: stop 후 편집 상태에서 실행해야 함");
                        var fl = ADOBase.lm.listFloors; int pick = -1;
                        for (int i = 0; i < fl.Count; i++) if (fl[i] != null && fl[i].entryTime >= at - lead) { pick = i; break; }
                        // 범위 밖 요청/아직 준비되지 않은 entryTime을 맵 끝 타일로 바꾸면 즉시 완주해 원인을 숨긴다.
                        if (pick < 0 || (pick == fl.Count - 1 && at - lead > 0))
                            throw new Exception("seek: 요청 앞 여유 시각 " + (at - lead).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)
                                + "초에 재생 가능한 타일이 없음 (타일 수=" + fl.Count + ", 맵/entryTime 확인)");
                        ed.SelectFloor(fl[pick], true);
                        Log(string.Format("{0:F1}초 {1:F0}초 앞: 타일 {2} (그 타일 {3:F1}초) 선택", at, lead, pick, fl[pick].entryTime));
                        if (autoChanged) RDC.auto = desiredAuto;
                        Log("재생 (자동 플레이 " + (RDC.auto ? "켬" : "끔") + ")");
                        ed.Play();
                        BeginRun("Play");
                        return true;
                    }
#if AUTOTEST
                case "playpaused":
#endif
                case "play":
                    if (ed == null) throw new Exception("에디터가 아님");
                    if (ed.playMode) { Log("이미 재생 중"); return true; }
                    if (autoChanged) RDC.auto = desiredAuto;   // 메뉴에서 켠 값이 에디터에 들어가며 풀렸다(2026-09-27)
                    Log("재생 (자동 플레이 " + (RDC.auto ? "켬" : "끔") + ")");
                    ed.Play();
                    BeginRun("Play");
#if AUTOTEST
                    if (cmd == "playpaused") FrameCompare.Pause();
#endif
                    return true;
                case "stop":
                    if (ed == null) throw new Exception("에디터가 아님");
                    EndRun();
                    var stopSw = System.Diagnostics.Stopwatch.StartNew();
                    if (ed.playMode) ed.SwitchToEditMode();
                    Log("편집으로 돌아감 (" + stopSw.ElapsedMilliseconds + "ms)");
                    return true;
                case "quit":
                    FrameGen.Quit();
                    keep = false;
                    Finish("끝");
                    return true;
#if DEV || AUTOTEST
                case "animbench": return MicroBench.Step("animbench", arg);
                case "matbench": return MicroBench.Step("matbench", arg);
                case "instbench": return InstBench.Step(arg);
                case "meshbench": return MeshBench.Step(arg);
                case "decosim": DecoSim.Command(arg); return true;
                case "decobake": return DecoBake.Step(arg);
                case "gpudeco": return DecoBake.GpuStep(arg);
#if AUTOTEST
                case "slotcheck":
                    if (arg.Trim() == "on") DecoBake.dupCheck = true; else if (arg.Trim() == "off") DecoBake.dupCheck = false;
                    Log("[slotcheck] on=" + DecoBake.dupCheck + " dup_mismatch=" + DecoBake.DupMismatch + " shadow_mismatch=" + DecoBake.ShadowMismatch + " shadow_checks=" + DecoBake.ShadowChecks + " | " + DecoBake.SrcCheck());
                    return true;
#endif
#if AUTOTEST
                case "arrcheck": Log("[arrcheck] " + DecoBake.ArrayCheck() + " | 독립 렌더러 " + DecoBake.SpareStatus()); return true;
#endif
                case "uicensus": UiCensus.Log(arg); return true;
                case "particlescale": Log("[particlescale] " + ParticleFix.ScaleStatus()); return true;
                case "beatprobe": Log("[beatprobe] " + BeatProbe.Run()); return true;
                case "beatskip": BeatFix.DiagSkipFloors = arg == "on"; Log("[beatskip] " + BeatFix.DiagSkipFloors); return true;
                case "beatsettled":
                    if (arg != "on" && arg != "off") throw new Exception("beatsettled on|off");
                    Main.Config.BeatSkipNoChange = arg == "on";
                    BeatFix.SetSkipNoChange(Main.Config.BeatSkipNoChange);
                    Main.Config.Save(Main.Entry);
                    Log("[beatsettled] " + BeatFix.NoChangeStatus); return true;
                case "tilesim": TileSim.Command(arg); return true;
                case "tilecost": TileCost.Command(arg); return true;
                case "tilerender": return TileRender.Step(arg.Trim());
#if AUTOTEST
                case "scriptskip": return ScriptPath.Step(arg.Trim());
                case "gpuexact": return GpuExactCensus.Step(arg.Trim());
                case "engknob": return EngineKnob.Step(arg.Trim());
                case "objroom": { int room = 0; if (arg.Trim() == "off") ObjRoom.Enabled = false; else if (arg.Trim() == "on") ObjRoom.Enabled = true; else int.TryParse(arg.Trim(), out room); Log("[물체 표] 켬 " + ObjRoom.Enabled + " " + ObjRoom.Look("지금", room)); return true; }
                case "workers": { if (int.TryParse(arg.Trim(), out var many)) Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount = many; Log("[작업 스레드] " + PlayWorkers.State() + " " + Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount + "/" + Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerMaximumCount); return true; }
                case "presentpath": return PresentPath.Step(arg.Trim());
#endif
                case "fxslot": FxSlots.Command(arg); return true;
                case "filterhalfperf": FilterHalfPerf.Command(arg); return true;
                case "filterhalf": FilterHalfProbe.Command(arg); return true;
                case "waitsong": return now - stepStart > 5f && !Hitch.Playing;
                case "filtergpu": FilterGpuProbe.Command(arg); return true;
                case "filterchain": Log("[filterchain] " + FilterChainProbe.Command(arg)); return true;
                case "filterskip": Log("[filterskip] proven=" + FilterIdentity.ProvenEnabled + " skips=" + FilterIdentity.ProvenSkips + " " + FilterIdentity.Dbg()); return true;
                case "filterparams":   // filterparams <CameraFilterPack_ 뒤 이름>: 켜진 그 필터의 공개 필드·머티리얼 float/vector 값
                    {
                        var sb = new System.Text.StringBuilder(); int found = 0;
                        foreach (var cam in Camera.allCameras)
                            foreach (var mb in cam.GetComponents<MonoBehaviour>())
                            {
                                if (mb == null || !mb.enabled || mb.GetType().Name != "CameraFilterPack_" + arg.Trim()) continue;
                                found++; sb.Append(" | ").Append(cam.name).Append(':');
                                foreach (var f in mb.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                                {
                                    var v = f.GetValue(mb);
                                    if (v is float || v is int || v is bool || v is Vector2 || v is Vector4 || v is Color) sb.Append(' ').Append(f.Name).Append('=').Append(v);
                                    if (v is Material mat && mat != null)
                                        foreach (var pn in new[] { "_Radius", "_Factor", "_TimeX", "_Value", "_Value2", "_Value3", "_Distortion", "_Intensity", "_Size" })
                                            if (mat.HasProperty(pn)) sb.Append(" mat").Append(pn).Append('=').Append(mat.GetFloat(pn).ToString("R"));
                                    if (v is Material mat2 && mat2 != null && mat2.HasProperty("_ScreenResolution")) sb.Append(" mat_ScreenResolution=").Append(mat2.GetVector("_ScreenResolution"));
                                }
                            }
                        Log("[filterparams] " + arg + " found=" + found + sb + " screen=" + Screen.width + "x" + Screen.height); return true;
                    }
                case "gpuprobe": GpuProbe.Command(arg); return true;
                case "archegpu": ArcheGpuResearch.Command(arg); return true;
                case "fxoff": ArcheGpuResearch.Select(arg); return true;
                case "gpucensus": GpuCensus.Run(); return true;
                case "repeataudit": Log(RepeatRendererAudit.Run(arg.Trim())); return true;
                case "spritediscard": Log(SpriteDiscardResearch.Command(arg.Trim())); return true;
                case "spritechannels": Log(SpriteChannelResearch.Command(arg.Trim())); return true;
                case "cpuwindow": Log(CpuWindowProbe.Command(arg.Trim())); return true;
                case "leafprobe": Log(LeafProbe.Command(arg.Trim())); return true;
                case "gpuprio": Log("[gpuprio] " + GpuPriority.Command(arg)); return true;
                case "guiprobe":
                    {
                        // 진단: OnGUI 가 있는 켜진 컴포넌트 목록 / UMM 창 컴포넌트 끄기(창이 닫혀 있어도 매 프레임 IMGUI 이벤트 2번을 받는다)
                        var a0 = arg.Trim();
                        if (a0 == "list")
                        {
                            var sb = new System.Text.StringBuilder(); int n = 0;
                            foreach (var mb in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                            {
                                if (!mb || !mb.enabled) continue;
                                var t = mb.GetType();
                                if (t.GetMethod("OnGUI", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) == null) continue;
                                n++; sb.Append(t.FullName).Append("(layout=").Append(mb.useGUILayout).Append(") ");
                            }
                            Log("[guiprobe] OnGUI 컴포넌트 " + n + "개: " + sb); return true;
                        }
                        var ui = UnityModManagerNet.UnityModManager.UI.Instance;
                        if (ui) { ui.enabled = a0 != "ummoff"; Log("[guiprobe] UMM UI enabled=" + ui.enabled); } else Log("[guiprobe] UMM UI 없음");
                        return true;
                    }
#if AUTOTEST
                case "srcdebug": if (arg.Trim() == "phases") { Log("[srcdebug] phases " + DecoBake.PhReport()); return true; } if (arg.Trim() == "check") { Log("[srcdebug] check " + DecoBake.SrcCheck()); return true; } DecoBake.SrcDebug = int.Parse(arg.Trim()); Log("[srcdebug] " + DecoBake.SrcDebug + " avg_active=" + (DecoBake.SrcFrames > 0 ? (DecoBake.SrcActiveSum / (double)DecoBake.SrcFrames).ToString("F1") : "0")); DecoBake.SrcActiveSum = 0; DecoBake.SrcFrames = 0; return true;
#endif
                case "layercensus":
                    {
                        var counts = new System.Collections.Generic.Dictionary<string, int>();
                        foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                        {
                            if (!r || !r.gameObject.scene.IsValid()) continue;
                            int ly = r.gameObject.layer; if (ly != 10 && ly != 11) continue;
                            bool act = r.enabled && r.gameObject.activeInHierarchy && !r.forceRenderingOff;
                            string extra = "";
                            if (act)
                            {
                                var m = r.sharedMaterial; var sr = r as SpriteRenderer;
                                extra = " sh=" + (m && m.shader ? m.shader.name : "-") + " q=" + (m ? m.renderQueue : 0)
                                    + (m && m.HasProperty("_Color") ? " matA=" + m.GetColor("_Color").a.ToString("F2") : "")
                                    + (sr ? " sprite=" + (sr.sprite ? sr.sprite.name : "null") + " colA=" + sr.color.a.ToString("F2") : "")
                                    + " size=" + r.bounds.size.x.ToString("F0") + "x" + r.bounds.size.y.ToString("F0");
                            }
                            string key = "L" + ly + " " + r.GetType().Name + (act ? " ACTIVE" : " off") + " " + r.gameObject.name + extra;
                            counts.TryGetValue(key, out int c); counts[key] = c + 1;
                        }
                        var sb = new System.Text.StringBuilder(); foreach (var kv in counts) sb.Append(kv.Value).Append("x ").Append(kv.Key).Append(" | ");
                        foreach (var c in Camera.allCameras) sb.Append("CAM ").Append(c.name).Append(" mask=").Append(c.cullingMask).Append(" depth=").Append(c.depth).Append(" clear=").Append(c.clearFlags).Append(" | ");
                        foreach (var cv in Resources.FindObjectsOfTypeAll<Canvas>()) if (cv && cv.gameObject.scene.IsValid() && (cv.gameObject.layer == 10 || cv.gameObject.layer == 11)) sb.Append("CANVAS ").Append(cv.name).Append(" layer=").Append(cv.gameObject.layer).Append(" | ");
                        Log("[layercensus] " + sb); return true;
                    }
                case "cacheprobe": Log("[캐시 탐침] " + CacheProbe.Command(arg)); return true;
                case "hiddenhit": if (arg == "on") HiddenHit.Enabled = true; else if (arg == "off") HiddenHit.Enabled = false; Log("[판정 글자] " + HiddenHit.Enabled + " " + HiddenHit.State); return true;
                case "scriptrest": Log("[스크립트 쉬기] " + ScriptRest.Command(arg)); return true;
#if AUTOTEST
                case "samecensus": Log("[같은 값] " + SameCensus.Report(arg)); return true;
                case "gpufx": Log("[효과 한 번에] " + DecoBake.GpuFxCommand(arg)); return true;
#endif
                case "animstep": Log("[애니메이션 한 번에] " + AnimStep.Command(arg)); return true;
                case "tilerest": Log("[타일 쉬기] " + TileRest.Command(arg)); return true;
#if AUTOTEST
                case "gcstate": GcControl.Trace(arg); return true;
                case "wipe": ADOBase.loader.LoadSceneWithTransition(WipeDirection.StartsFromRight, arg.Trim()); return true;   // 화면 전환만(기다리지 않음)
                case "gcmark":   // gcmark on|off|bench
                    if (arg.StartsWith("stress")) Log("[GC 표시] 시험 " + GcMark.Stress(int.Parse(arg.Substring(6)))); else if (arg.Trim() == "broken") Log("[GC 표시] " + GcMark.Break()); else if (arg.Trim() == "bench") { foreach (int t in new[] { 1, 2, 5 }) Log("[GC 표시] " + GcMark.Bench(t)); } else { GcMark.SetEnabled(arg.Trim() == "on"); Log("[GC 표시] " + GcMark.Active + " " + GcMark.Last); } return true;
#endif
                case "frametax": Log("[고정 비용] " + FrameTax.State()); return true;
                case "rtlist":   // 큰 렌더 텍스처의 목록: 재생마다 새로 만들어지는가(같은 필터가 느려진 까닭 찾기)
                    {
                        var sb = new System.Text.StringBuilder(); long all = 0; int n = 0;
                        foreach (var rt in Resources.FindObjectsOfTypeAll<RenderTexture>()) { if (!rt || !rt.IsCreated()) continue; n++; all += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt); if (rt.width < 1200) continue; sb.Append(" | ").Append(rt.name).Append(' ').Append(rt.width).Append('x').Append(rt.height).Append(' ').Append(rt.graphicsFormat).Append(" d").Append(rt.depth).Append(" 번호 ").Append(rt.GetInstanceID()).Append(' ').Append((rt.GetNativeTexturePtr().ToInt64() & 0xFFFFFFFFFF).ToString("X")); }
                        Log("[렌더 텍스처] " + arg + " 모두 " + n + "개 " + (all >> 20) + "MB" + sb); return true;
                    }
                case "volume": { var v = arg.Trim(); if (v == "on" || v == "off") LowEnd.VolumeBlocks = v == "on"; else if (v == "check" || v == "nocheck") LowEnd.VolumeCheck = v == "check"; Log("[소리 색] " + LowEnd.VolumeText()); return true; }
                case "throwtest":   // 엔진이 부른 C# 함수 안에서 예외가 날 때: throwtest <이름표>. 프레임 3개 동안 Update·LateUpdate·OnPreCull 에서 던진다
                {
                    var g = new GameObject("sf-throw"); g.AddComponent<Camera>().enabled = false; ThrowProbe.Label = arg.Trim(); ThrowProbe.Left = 3; ThrowProbe.After = 0; g.AddComponent<ThrowProbe>(); g.AddComponent<ThrowAwake>(); g.GetComponent<Camera>().cullingMask = 0; g.GetComponent<Camera>().depth = -100; g.GetComponent<Camera>().targetTexture = RenderTexture.GetTemporary(16, 16); g.GetComponent<Camera>().enabled = true; return true;
                }
                case "throwstate": Log("[예외 시험] 던진 뒤에도 돈 프레임 " + ThrowProbe.After); return true;
                case "nativetool":   // 시험용 네이티브 도구: nativetool <DLL 경로> <how> -> 그 DLL 의 run(how, 프레임 번호)
                {
                    var w = arg.Trim().Split(' '); var h = ToolLoad(w[0]); var p = h == IntPtr.Zero ? IntPtr.Zero : ToolProc(h, "run"); if (p == IntPtr.Zero) { Log("[도구] 못 부름 " + w[0]); return true; }
                    int r = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<ToolRun>(p)(w.Length > 1 ? int.Parse(w[1]) : 0, Time.frameCount); Log("[도구] " + System.IO.Path.GetFileName(w[0]) + " " + (w.Length > 1 ? w[1] : "0") + " -> " + r + " 프레임 " + Time.frameCount); return true;
                }
                case "enginelean": { var w = arg.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); if (w.Length > 0 && int.TryParse(w[0], out var leanHow)) for (int k = 0; k < FrameTax.LeanItems; k++) if (w.Length < 2 || w[1] == k.ToString()) FrameTax.LeanMode(k, leanHow); Log("[엔진 확인] " + FrameTax.LeanText(true)); return true; }
                case "portal": if (arg.Trim() == "verify" || arg.Trim() == "bend") { PortalLean.Verify = true; PortalLean.Bend = arg.Trim() == "bend"; PortalLean.Checked = PortalLean.Wrong = 0; } else if (arg.Trim() == "verify off") PortalLean.Verify = PortalLean.Bend = false; else if (arg.Trim() == "on") PortalLean.Enabled = true; else if (arg.Trim() == "off") PortalLean.Enabled = false; Log("[포털] " + PortalLean.State() + " " + PortalLean.VerifyState()); return true;
                case "walkahead": if (int.TryParse(arg.Trim(), out var walkHow)) { FrameTax.Walk = walkHow; FrameTax.WalkMode(0); FrameTax.WalkMode(walkHow); } Log("[미리 읽기] " + FrameTax.WalkText()); return true;
                case "quickinvoke": if (int.TryParse(arg.Trim(), out var invokeHow)) FrameTax.InvokeMode(invokeHow); Log("[바로 부르기] " + FrameTax.InvokeText(true)); return true;
                case "textahead": UiRest.sf_text_ahead(arg.Trim() == "0" ? 0 : 1); Log("[글자 확인] 미리 부르기 " + (arg.Trim() == "0" ? "끔" : "켬")); return true;
                case "early": if (int.TryParse(arg.Trim(), out var earlyHow)) EarlyBounds.Mode(earlyHow); Log("[상자 앞당기기] " + EarlyBounds.Text(true)); return true;
                case "nodeahead": if (int.TryParse(arg.Trim(), out var nodeHow)) FrameTax.NodeMode(nodeHow); Log("[그릴 목록 미리] " + FrameTax.NodeText(true)); return true;
                case "spriteahead": if (int.TryParse(arg.Trim(), out var aheadHow)) FrameTax.AheadMode(aheadHow); Log("[스프라이트 미리] " + FrameTax.AheadText(true)); return true;
                case "audiorest": if (int.TryParse(arg.Trim(), out var audioGap)) { FrameTax.AudioGap = audioGap; FrameTax.AudioMode(audioGap); } Log("[소리 갱신] " + FrameTax.AudioText(true)); return true;
                case "flashskip": { var a0 = arg.Trim(); if (a0 == "on" || a0 == "off") FlashSkip.SetEnabled(a0 == "on"); Log("[flashskip] " + FlashSkip.State()); return true; }
                case "flashcolor":
                    {
                        // 시험 전용: 번쩍임 사각형(Bg·Fg, 옛 scrFlash)의 재질 색을 직접 정한다. 인자: r g b a
                        var q = arg.Trim().Split(' '); var col = new Color(float.Parse(q[0], System.Globalization.CultureInfo.InvariantCulture), float.Parse(q[1], System.Globalization.CultureInfo.InvariantCulture), float.Parse(q[2], System.Globalization.CultureInfo.InvariantCulture), float.Parse(q[3], System.Globalization.CultureInfo.InvariantCulture));
                        int cn = 0; var cam0 = scrCamera.instance;
                        if (cam0 && cam0.flashPlusRendererBg) { cam0.flashPlusRendererBg.material.color = col; cn++; }
                        if (cam0 && cam0.flashPlusRendererFg) { cam0.flashPlusRendererFg.material.color = col; cn++; }
                        foreach (var f in UnityEngine.Object.FindObjectsByType<scrFlash>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { var rr = f.GetComponent<Renderer>(); if (rr) { rr.material.color = col; cn++; } }
                        Log("[flashcolor] " + col + " renderers=" + cn); return true;
                    }
#if AUTOTEST
                case "plancheck": Log("[plancheck] " + DecoBake.PlanCheck(arg)); return true;
#endif
                case "decodetach": Log("[decodetach] " + DecoDetach.Command(arg)); return true;
                case "fillcensus": return FillCensus.Step(arg);
                case "jitprobe":
                    {
                        // JIT 최적화 묶음이 float 계산 방식을 바꾸는지: 이 명령 때 처음 컴파일되는 함수로 float 중간값 자르기 여부를 본다.
                        float big = 16777216f; float r1 = JitProbeAdd(big, 1f);
                        float x = 0.1f, y = 0.2f; double r2 = JitProbeMul(x, y);
                        double r3 = JitProbeOuter(0.1f, 0.7f);
                        Log("[jitprobe] inl=" + r3.ToString("R") + " add=" + r1.ToString("R") + " (float32=0, double중간값=1) mul=" + r2.ToString("R") + " JitInline=" + Main.Config.JitInline);
                        return true;
                    }
                case "zcull": return ZCull.Step(arg);
                case "occlude": if (arg.Trim() == "collect") { ShapeCellsCpu.CollectOpaque = true; Log("[occlude] 다음 맵 열기부터 불투명 정보 수집"); return true; } Occlude.Command(arg); return true;
                case "gpuhide": GpuHide.Command(arg); return true;
                case "runlod": Log("[runlod] " + RunLod.Command(arg)); return true;
                case "imagearrayreuse": Log("[imagearrayreuse] " + DecoBake.ImageArrayReuseCommand(arg)); return true;
                case "runprobe": Log("[runprobe] " + RunProbe.Run(float.TryParse(arg.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rpm) ? rpm : 4f)); return true;
                case "hidetex":
                    {
                        // 측정 전용: 이름에 arg 가 들어간 텍스처를 쓰는 SpriteRenderer 를 그리지 않게 한다(새로 생기는 것 포함, 매 호출 다시 적용).
                        var key = arg.Trim(); int n = 0;
                        foreach (var sr in UnityEngine.Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                            if (sr.sprite && sr.sprite.texture && sr.sprite.texture.name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) { sr.forceRenderingOff = true; n++; }
                        Log("[hidetex] " + key + " " + n); return true;
                    }
                case "decotexmin": GpuHide.DecoTexMin = int.Parse(arg.Trim()); Log("[decotexmin] " + GpuHide.DecoTexMin); return true;
                case "hidegroup": { var q = arg.Split(' '); Log("[hidegroup] " + q[0] + " " + GpuHide.Toggle(q[0], q.Length > 1 && q[1] == "on")); return true; }
                case "holdskip": HoldFix.Command(arg); return true;
                case "waitskip":
#if AUTOTEST
                    if (arg.Trim().Equals("state", StringComparison.OrdinalIgnoreCase)) { EnginePatch.WaitSkipState(); return true; }
#endif
                    EnginePatch.WaitSkip(arg != "off"); return true;
                case "screenres":
                    {
                        // 해상도 변경 재현: screenres <w> <h> [fsw|win|excl]
                        var q = arg.Split(' ');
                        var m = q.Length > 2 && q[2] == "win" ? FullScreenMode.Windowed : q.Length > 2 && q[2] == "excl" ? FullScreenMode.ExclusiveFullScreen : FullScreenMode.FullScreenWindow;
                        Log("[screenres] 요청 " + q[0] + "x" + q[1] + " " + m + " (지금 " + Screen.width + "x" + Screen.height + " " + Screen.fullScreenMode + ")");
                        Screen.SetResolution(int.Parse(q[0]), int.Parse(q[1]), m);
                        return true;
                    }
                case "maskgrow": EnginePatch.MaskGrow(arg != "off"); return true;
                case "latprobe": EnginePatch.LatencyCommand(arg); return true;
                case "turbo": EnginePatch.TurboCommand(arg); return true;
#if AUTOTEST
                case "texdensity": TexDensity.Run(arg); return true;
                case "stencilprobe": Log("[stencilprobe] " + StencilProbe.Run(arg.Trim())); return true;
                case "lodprobe": Log("[lodprobe] " + LodProbe.Run(arg.Trim())); return true;
                case "nodirect": Log("[nodirect] " + LodProbe.NoDirect(arg.Trim() != "off")); return true;
                case "screenfixed": DrawCollapsePolicy.ScreenFixed = arg.Trim() != "off"; Log("[screenfixed] " + DrawCollapsePolicy.ScreenFixed); return true;
                case "repeat": DrawCollapsePolicy.Repeat = arg.Trim() != "off"; Log("[repeat] " + DrawCollapsePolicy.Repeat); return true;
                case "sfflat": DecoBake.RequireSingleArrayDiagnostics(); Shader.SetGlobalFloat("_SfDebugFlat", arg.Trim() == "off" ? 0f : 1f); Log("[sfflat] " + arg.Trim()); return true;
                case "sfsimple": DecoBake.RequireSingleArrayDiagnostics(); Log("[sfsimple] " + LodProbe.Simple(arg.Trim() != "off")); return true;
                case "coverage": Log("[coverage] " + DecoBake.CoverageProbe()); Log("[coverage] " + DecoBake.CoverageFill()); return true;
                case "depthinst": { var a0 = arg.Trim(); DrawCollapsePolicy.DepthInstances = a0 != "off"; if (int.TryParse(a0, out int mx) && mx > 1) DrawCollapsePolicy.MaxDepthInstances = mx; Log("[depthinst] " + DrawCollapsePolicy.DepthInstances + " max=" + DrawCollapsePolicy.MaxDepthInstances); return true; }
                case "blendgrab": DrawCollapsePolicy.BlendGrab = arg.Trim() != "off"; Log("[blendgrab] " + DrawCollapsePolicy.BlendGrab); return true;
                case "ownprobe": Log("[ownprobe] " + DecoBake.OwnProbe(arg)); return true;
                case "sfnodiscard": DecoBake.RequireSingleArrayDiagnostics(); Shader.SetGlobalFloat("_SfNoDiscard", arg.Trim() == "off" ? 0f : 1f); Log("[sfnodiscard] " + arg.Trim()); return true;
                case "sfdebug": DecoBake.RequireSingleArrayDiagnostics(); Shader.SetGlobalFloat("_SfDebugMode", float.Parse(arg.Trim(), System.Globalization.CultureInfo.InvariantCulture)); Log("[sfdebug] " + arg.Trim()); return true;
                case "blendmodes": DrawCollapsePolicy.BlendModes = arg.Trim() != "off"; Log("[blendmodes] " + DrawCollapsePolicy.BlendModes); return true;
                case "oversized": DrawCollapsePolicy.AllowOversized = arg.Trim() != "off"; Log("[oversized] " + DrawCollapsePolicy.AllowOversized); return true;
                case "globaldirect": DrawCollapsePolicy.GlobalDirect = arg.Trim() != "off"; Log("[globaldirect] " + DrawCollapsePolicy.GlobalDirect); return true;
                case "fewdirect": DrawCollapsePolicy.FewDirect = arg.Trim() != "off"; Log("[fewdirect] " + DrawCollapsePolicy.FewDirect); return true;
                case "perspandirect": DrawCollapsePolicy.PerSpanDirect = arg.Trim() != "off"; Log("[perspandirect] " + DrawCollapsePolicy.PerSpanDirect); return true;
                case "renderlod":
                    {
                        var ra = arg.Trim();
                        if (ra == "state") { Log("[renderlod] " + DecoBake.LodState()); return true; }
                        if (ra.StartsWith("max ")) { DecoBake.RenderLod.MaxSpans = int.Parse(ra.Substring(4)); Log("[renderlod] max=" + DecoBake.RenderLod.MaxSpans); return true; }
                        DecoBake.RequireSingleArrayDiagnostics();
                        if (ra == "off") { DecoBake.RenderLod.Enabled = false; DecoBake.LodRelease(); }
                        else { DecoBake.RenderLod.Enabled = true; if (float.TryParse(ra, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rq) && rq > 0) DecoBake.RenderLod.Quality = rq; }
                        Log("[renderlod] " + DecoBake.LodState()); return true;
                    }
                case "tightshape":
                    { var ta = arg.Trim(); TightSprite.UnityTight = ta.StartsWith("unity"); if (TightSprite.UnityTight) ta = ta.Substring(5).Trim();
                      if (int.TryParse(ta, out var tg) && tg >= 4) { TightSprite.Grid = tg; TightSprite.ForgetLevel(); } }
                    Log("[tightshape] grid=" + TightSprite.Grid + " " + (arg.Trim() == "off" ? TightSprite.Restore() : TightSprite.Apply())); return true;
                case "clipprobe": Log("[clipprobe] " + StencilProbe.Clip(arg.Trim())); return true;
#endif
                case "pace": Lg.I("[pace] 프레임 " + DisplayPace.Frames + " 그림 " + DisplayPace.Draws); return true;
#if AUTOTEST
                case "pacecheck": DisplayPace.Check(arg == "start"); return true;
                case "waitutc": return DateTime.UtcNow.Ticks >= long.Parse(arg);
#endif
                case "rtcensus": RuntimeCensus.Run(arg); return true;
                case "rdcapture": RuntimeCensus.Capture(); return true;
                case "dormfilter": Dormancy.FilterEveryFrame = arg == "every"; return true;
                case "gpusplit": GpuSplit.Command(arg); return true;
                case "floorcolor": FloorColorProbe.Command(arg); return true;
                case "approxcheck":
                    {
                        // FloorAnim.Approx 와 Mathf.Approximately 가 같은 참/거짓인지: 경계값 + 임의 비트 + 가까운 쌍
                        var rnd = new System.Random(12345); long n = 0, diff = 0; string first = "";
                        float[] edge = { 0f, -0f, float.Epsilon, -float.Epsilon, 1e-6f, -1e-6f, 1f, -1f, 1.0000001f, 0.9999999f, 1e30f, -1e30f, float.MaxValue, float.MinValue, float.PositiveInfinity, float.NegativeInfinity, float.NaN, 45f, 360f, 0.5f, 1e-38f, 1e-45f };
                        void Cmp(float a, float b) { n++; if (FloorAnim.Approx(a, b) != Mathf.Approximately(a, b)) { diff++; if (first == "") first = a.ToString("R") + "," + b.ToString("R"); } }
                        foreach (var a in edge) foreach (var b in edge) Cmp(a, b);
                        var buf = new byte[4];
                        for (int k = 0; k < 2000000; k++)
                        {
                            rnd.NextBytes(buf); float a = BitConverter.ToSingle(buf, 0);
                            float b = (k & 3) == 0 ? BitConverter.ToSingle(BitConverter.GetBytes(BitConverter.ToInt32(buf, 0) + rnd.Next(-40, 40)), 0)
                                : (k & 3) == 1 ? a * (1f + (float)(rnd.NextDouble() - 0.5) * 4e-6f) : (k & 3) == 2 ? (float)(rnd.NextDouble() * 20 - 10) : -a;
                            if ((k & 7) == 5) a = (float)(rnd.NextDouble() * 20 - 10);
                            Cmp(a, b);
                        }
                        Log("[approxcheck] pairs=" + n + " diff=" + diff + (diff > 0 ? " first=" + first : ""));
                        return true;
                    }
#if DEV || AUTOTEST
                case "matshare": MatShare.Command(arg); return true;
                case "livedeco": return LiveDeco.Step(arg);
                case "livedeco2": return LiveDecoGate2.Step(arg);
#endif
                case "filteridentity":
                    FilterIdentityProbe.Command(arg); return true;
                case "patchhot":
                    switch (arg.Trim().ToLowerInvariant())
                    {
                        case "on": PatchHot.On(); break;
                        case "off": PatchHot.Off(); break;
                        case "state": PatchHot.State(); break;
                        default: throw new Exception("patchhot on|state|off");
                    }
                    return true;
                case "wasteprobe":
                    switch (arg.Trim().ToLowerInvariant())
                    {
                        case "on": WasteProbe.On(); break;
                        case "off": WasteProbe.Off(); break;
                        case "state": WasteProbe.State(); break;
                        case "reset": WasteProbe.Reset(); break;
                        default: throw new Exception("wasteprobe on|off|state|reset");
                    }
                    return true;
#endif
 #if DEV || AUTOTEST
                case "freefps":
                    FreeFpsProbe.Command(arg); return true;
#endif
                case "filtersame": Log("[필터 같음] " + FilterSame.Run(arg.Trim())); return true;
                case "filterhash": foreach (var fhl in FilterHash.Run(arg.Trim()).Split('\n')) Log("[필터 지문] " + fhl); return true;
                case "filterdump": Log("[필터 저장] " + FilterDump.Run(arg.Trim())); return true;
                case "filterorder": Log("[필터 순서] " + FilterOrderProbe.Run()); return true;
                case "filterstate":
                {
                    // filterstate: 지금 켜진 카메라 필터(CameraFilterPack)와 공개 숫자·참거짓 값 (세기 0 인데 켜진 필터 찾기)
                    var sbf = new System.Text.StringBuilder();
                    int on = 0;
                    foreach (var cam0 in Camera.allCameras)
                        foreach (var mb in cam0.GetComponents<MonoBehaviour>())
                        {
                            if (mb == null || !mb.enabled) continue;
                            var t = mb.GetType();
                            if (AccessTools.DeclaredMethod(t, "OnRenderImage") == null) continue;
                            on++;
                            sbf.Append(" | ").Append(cam0.name).Append(':').Append(t.Name.Replace("CameraFilterPack_", "")).Append('(');
                            foreach (var f in t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                            {
                                object v = f.GetValue(mb);
                                if (v is float fv) sbf.Append(f.Name).Append('=').Append(fv.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(' ');
                                else if (v is int iv) sbf.Append(f.Name).Append('=').Append(iv).Append(' ');
                                else if (v is bool bv) sbf.Append(f.Name).Append('=').Append(bv ? 1 : 0).Append(' ');
                            }
                            sbf.Append(')');
                        }
                    Log("[필터 상태] 곡 " + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F1") : "-") + "초, 켜진 필터 " + on + "개" + sbf);
                    return true;
                }
                case "fgstate":
                    Log("[프레임상태] " + FrameGen.Describe());
                    Log("[화면상태] " + Main.DescribeDisplay());
                    Log("[프레임저장상태] " + FrameGen.DescribeStorage());
                    Log("[프레임시각] frame=" + Time.frameCount + " ticks=" + System.Diagnostics.Stopwatch.GetTimestamp() + " hz=" + System.Diagnostics.Stopwatch.Frequency);
                    return true;
                case "shaders":
                    ScreenEffects.Inventory();return true;
                case "objdeco": Log("[objdeco] " + ObjCensus.Run()); return true;
                case "objbench": Log("[objbench] " + ObjCensus.Bench()); return true;
                case "floorinfo": Log("[floorinfo] " + ObjCensus.FloorInfo(int.Parse(arg.Trim()))); return true;
                case "objreenable": Log("[objreenable] " + ObjCensus.ReEnableReverse()); return true;
                case "gamememo": if (arg.Trim() == "on") GameMemo.Enabled = true; else if (arg.Trim() == "off") GameMemo.Enabled = false; else if (arg.Trim() == "guion") GameMemo.GuiGate = true; else if (arg.Trim() == "guioff") GameMemo.GuiGate = false; Log("[gamememo] " + GameMemo.State()); return true;
                case "ummopen": { var ui = UnityModManagerNet.UnityModManager.UI.Instance; if (ui != null) ui.ToggleWindow(arg.Trim() == "on"); Log("[ummopen] opened=" + (ui != null && ui.Opened) + " " + GameMemo.State()); return true; }
                case "natlocal": { var q = arg.Trim(); if (q == "on") MoveApply.NativeLocal = true; else if (q == "off") MoveApply.NativeLocal = false; else if (q == "verify") MoveApply.NativeVerify = true; Log("[natlocal] on=" + MoveApply.NativeLocal + " ok=" + EngineRead.LocalOk + " hits=" + EngineRead.LocalHits + " fallbacks=" + EngineRead.LocalFallbacks + " checks=" + MoveApply.NativeChecks + " mismatch=" + MoveApply.NativeMismatch); return true; }
                case "songpos": { var c = scrConductor.instance; Log("[songpos] " + (c != null ? c.songposition_minusi.ToString("R") : "none") + " frame=" + Time.frameCount); return true; }
#if AUTOTEST
                case "matprobe": Log("[matprobe] " + MatShareProbe.Command(arg)); return true;
                case "texneed": Log("[texneed] " + TexNeed.Command(arg)); return true;
                case "padcheck": Log("[padcheck] " + PadCheck.Run()); return true;
                case "texmem": Log("[texmem] " + TexMem.Run()); return true;
                case "bc7gpu": Log("[bc7gpu] " + Bc7GpuCheck.Run(arg)); return true;
                case "meshcheck": Log("[meshcheck] " + ImagePrefetch.MeshCheck()); return true;
#endif
                case "fitall": ImagePrefetch.FitAll = arg.Trim() != "off"; Log("[fitall] " + ImagePrefetch.FitAll); return true;
                case "fitside": ImagePrefetch.FitSideBc7 = arg.Trim() != "off"; Log("[fitside] 줄인 크기 BC7 " + ImagePrefetch.FitSideBc7); return true;
#if AUTOTEST
                case "spritesizes": Log("[spritesizes] " + PadCheck.DumpSizes(arg.Trim())); return true;
#endif
#if AUTOTEST
                case "walltime": Log("[시계] " + arg + " " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); return true;   // 바깥 기록과 맞추기
                case "fxat":   // fxat <곡 초> <곡 초>: 그 사이에 시작하는 효과를 시각·종류·값으로
                    {
                        var ab = arg.Split(' '); double from = double.Parse(ab[0], System.Globalization.CultureInfo.InvariantCulture), to = double.Parse(ab[1], System.Globalization.CultureInfo.InvariantCulture); int shown = 0;
                        foreach (var e in scrVfxPlus.instance.effects)
                        {
                            if (e == null || e.startTime < from || e.startTime > to) continue; if (ab.Length < 3 && ++shown > 400) break;
                            var ev = e.sourceLevelEvent; var sb = new System.Text.StringBuilder("[효과 목록] " + e.startTime.ToString("F3") + " " + e.GetType().Name + " 길이 " + e.duration.ToString("F2"));
                            var evd = ev?.GetData(); if (evd != null) foreach (var kv in evd) { bool off; if (kv.Value == null || ev.disabled != null && ev.disabled.TryGetValue(kv.Key, out off) && off) continue; string v = kv.Value.ToString(); if (v.Length > 0) sb.Append(" ").Append(kv.Key).Append("=").Append(ab.Length < 3 && v.Length > 60 ? v.Substring(0, 60) : v); }
                            if (ab.Length > 2) { if (sb.ToString().IndexOf(ab[2], StringComparison.Ordinal) < 0 || ++shown > 2000) continue; }   // 셋째 값: 이 글자가 든 효과만
                            Log(sb.ToString());
                        }
                        Log("[효과 목록] " + from + "~" + to + " " + shown + "개"); return true;
                    }
#endif
                case "fxcount":
                    {
                        // 타일 오브젝트마다 붙은 컴포넌트 수(효과 붙이기 비용이 오브젝트당 개수에 비례하므로): 상위 타일, 개수 제곱 합
                        var lm = scrLevelMaker.instance; if (lm == null) throw new Exception("타일 없음");
                        var counts = new List<KeyValuePair<int, int>>(); long sq = 0, total = 0; var comps = new List<Component>();
                        for (int i = 0; i < lm.listFloors.Count; i++) { var f = lm.listFloors[i]; if (!f) continue; f.GetComponents(comps); counts.Add(new KeyValuePair<int, int>(i, comps.Count)); sq += (long)comps.Count * comps.Count; total += comps.Count; }
                        counts.Sort((a, b) => b.Value.CompareTo(a.Value));
                        var sbc = new System.Text.StringBuilder();
                        for (int i = 0; i < Math.Min(8, counts.Count); i++) sbc.Append(" ").Append(counts[i].Key).Append(":").Append(counts[i].Value);
                        Log(string.Format("[fxcount] 타일 {0}개, 컴포넌트 합 {1}, 제곱 합 {2} (붙이기 제곱 비용 근사 {3:F2}초), 상위{4}", counts.Count, total, sq, sq * 0.045e-6 / 2, sbc));
                        // 128개 넘는 타일에 남은 컴포넌트 형식별 개수(분산 대상 넓히기 조사)
                        var byType = new Dictionary<string, int>();
                        foreach (var kv in counts)
                        {
                            if (kv.Value <= 128) break;
                            lm.listFloors[kv.Key].GetComponents(comps);
                            foreach (var c in comps) { var n = c ? c.GetType().Name : "null"; int v; byType.TryGetValue(n, out v); byType[n] = v + 1; }
                        }
                        var tl = new List<KeyValuePair<string, int>>(byType); tl.Sort((a, b) => b.Value.CompareTo(a.Value));
                        var sbt = new System.Text.StringBuilder();
                        foreach (var kv in tl) sbt.Append(" ").Append(kv.Key).Append(":").Append(kv.Value);
                        Log("[fxcount] 128개 넘는 타일의 형식별:" + sbt);
                        return true;
                    }
                case "addbench":
                    {
                        // addbench <개수> <게임 형식 이름>: 오브젝트 하나에 컴포넌트를 계속 붙일 때 1000개마다 걸린 시간(AddComponent 가 개수에 따라 느려지는지)
                        var parts = arg.Trim().Split(' '); int n = int.Parse(parts[0]); var t = TypeNames.Find(parts.Length > 1 ? parts[1] : "ffxMoveFloorPlus");
                        bool onFloor = parts.Length > 2 && parts[2] == "floor";
                        GameObject go;
                        if (onFloor) { var fl = scrLevelMaker.instance != null && scrLevelMaker.instance.listFloors.Count > 1 ? scrLevelMaker.instance.listFloors[1] : null; if (fl == null) throw new Exception("타일 없음"); go = fl.gameObject; }
                        else go = new GameObject("sf-addbench");
                        bool inactive = parts.Length > 3 && parts[3] == "inactive"; if (inactive) go.SetActive(false);
                        var added = new List<Component>(); var sb = new System.Text.StringBuilder(); var sw = System.Diagnostics.Stopwatch.StartNew();
                        try
                        {
                            for (int i = 1; i <= n; i++)
                            {
                                added.Add(go.AddComponent(t));
                                if (i % 1000 == 0 || i == n) { sb.AppendFormat(" {0}:{1:F1}us", i, sw.Elapsed.TotalMilliseconds * 1000.0 / (i % 1000 == 0 ? 1000 : i % 1000)); sw.Restart(); }
                            }
                            // 오브젝트 여러 개에 나눠 붙이기(같은 총 개수, 오브젝트당 50개)
                            var gos = new List<GameObject>(); sw.Restart();
                            for (int i = 0; i < n; i++) { if (i % 50 == 0) gos.Add(new GameObject("sf-addbench2")); gos[gos.Count - 1].AddComponent(t); }
                            sb.AppendFormat(" | 50개씩 나눠: 평균 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            foreach (var g in gos) UnityEngine.Object.Destroy(g);
                            // 12-15: 같은 50개를 가진 틀을 복제(Instantiate)하면 컴포넌트 하나 비용은?
                            var tmpl = new GameObject("sf-addbench-tmpl"); tmpl.SetActive(false); for (int i = 0; i < 50; i++) tmpl.AddComponent(t);
                            var clones = new List<GameObject>(); sw.Restart();
                            for (int i = 0; i < n; i += 50) { var cg = UnityEngine.Object.Instantiate(tmpl); cg.SetActive(true); clones.Add(cg); }
                            sb.AppendFormat(" | 50개 틀 복제(켜기 포함): 평균 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            var clones2 = new List<GameObject>(); sw.Restart();
                            for (int i = 0; i < n; i += 50) clones2.Add(UnityEngine.Object.Instantiate(tmpl));
                            sb.AppendFormat(" | 꺼진 채 복제: 평균 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            if (n >= 1000) { sw.Restart(); var ops = UnityEngine.Object.InstantiateAsync(tmpl, n / 50); ops.WaitForCompletion(); sb.AppendFormat(" | InstantiateAsync 묶음(꺼진 채): 평균 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n); foreach (var r in ops.Result) UnityEngine.Object.Destroy(r); }
                            foreach (var g in clones) UnityEngine.Object.Destroy(g); foreach (var g in clones2) UnityEngine.Object.Destroy(g); UnityEngine.Object.Destroy(tmpl);
                        }
                        finally { if (inactive) { var swA = System.Diagnostics.Stopwatch.StartNew(); go.SetActive(true); sb.AppendFormat(" | 다시 켜기 {0:F1}ms", swA.Elapsed.TotalMilliseconds); } if (onFloor) foreach (var c in added) UnityEngine.Object.Destroy(c); else UnityEngine.Object.Destroy(go); }
                        Log("[addbench] " + t.Name + (onFloor ? " 타일 오브젝트" : " 빈 오브젝트") + "에 1000개씩:" + sb);
                        return true;
                    }
                case "maskcheck":
                    {
                        // maskcheck: 다음 알파 마스크 캐시 빠른 길 직후 원래 훑기로 다시 만들어 빈 사전인지 비교. maskcheck status: 횟수.
                        if (arg == "status") { Log("[maskcheck] fast=" + MaskCacheFix.FastRuns + " slow=" + MaskCacheFix.SlowRuns + " checks=" + MaskCacheFix.CheckRuns + " diffs=" + MaskCacheFix.CheckDiffs); return MaskCacheFix.CheckDiffs == 0; }
                        MaskCacheFix.CheckNext = true; Log("[maskcheck] armed"); return true;
                    }
                case "evscale":
                    {
                        // evscale <맵 파일>: 다른 일이 없을 때 스레드 수별 해석·이벤트 만들기 시간(가장 빠른 판). 판마다 GC 를 돌린다
                        string text = System.IO.File.ReadAllText(arg.Trim(), PlayerPrefsJson.DefaultLevelEncoding); int keep = ParallelDecode.MaxLanes; var ctx = ParallelDecode.Capture(customDestination: true);
                        for (int lanes = 1; lanes <= 6; lanes++)
                        {
                            double pj = 1e9, pe = 1e9; long alloc = 0;
                            for (int r = 0; r < 3; r++)
                            {
                                GC.Collect(); System.Threading.Thread.Sleep(200); var sw = System.Diagnostics.Stopwatch.StartNew(); ParallelDecode.MaxLanes = lanes;
                                var dom = FastJsonParser.ParseParallel(text, lanes, FastJsonParser.PoolStrings, FastJsonParser.NumberCache, default, out int ch) as System.Collections.Generic.Dictionary<string, object>;
                                pj = Math.Min(pj, sw.Elapsed.TotalMilliseconds); long h0 = GC.GetTotalMemory(false); sw.Restart();
                                System.Threading.Tasks.Task.Run(() => ParallelDecode.Build(dom, ctx, default, true)).Wait(); pe = Math.Min(pe, sw.Elapsed.TotalMilliseconds); alloc = GC.GetTotalMemory(false) - h0;
                            }
                            Log(string.Format("[evscale] 스레드 {0}: 해석 {1:F0}ms, 이벤트 {2:F0}ms (할당 {3}MB) {4}", lanes, pj, pe, alloc >> 20, ParallelDecode.BuildWhy));
                        }
                        ParallelDecode.MaxLanes = keep; return true;
                    }
                case "evict":
                    {
                        // evict <맵 파일>: 이미지 캐시 폴더와 그 맵 폴더의 파일을 윈도우 파일 캐시에서 내보낸다(켜고 처음 여는 상황)
                        int a = AssetDiskCache.Store != null ? WarmFiles.Evict(AssetDiskCache.Store.Root) : -1, c = WarmFiles.Evict(System.IO.Path.GetDirectoryName(arg.Trim()));
                        Log("[evict] 캐시 " + a + "개, 맵 폴더 " + c + "개"); return true;
                    }
                case "warm": WarmFiles.Begin(System.IO.Path.GetFullPath(arg.Trim())); return true;   // 메뉴에서 맵이 보였을 때처럼 미리 읽기만 시작
                case "textcheck":
                    {
                        // textcheck <폴더>: 모든 .adofai 를 한 번에 읽기와 원래 StreamReader 로 읽어 글자 대조. 헤르츠 폴더 제외.
                        int same = 0, diff = 0, skip = 0; double a = 0, b = 0; long bytes = 0;
                        foreach (var f in System.IO.Directory.EnumerateFiles(arg.Trim(), "*.adofai", System.IO.SearchOption.AllDirectories))
                        {
                            if (f.Contains("헤르츠")) continue;
                            var enc = PlayerPrefsJson.DefaultLevelEncoding; var sw = System.Diagnostics.Stopwatch.StartNew(); string t1, t2; long len;
                            using (var fs = new System.IO.FileStream(f, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, 4096)) { len = fs.Length; t1 = FastJson.ReadWhole(fs, len, enc, default); }
                            a += sw.Elapsed.TotalMilliseconds; sw.Restart(); t2 = System.IO.File.ReadAllText(f, enc); b += sw.Elapsed.TotalMilliseconds; bytes += len;
                            if (t1 == null) skip++; else if (string.Equals(t1, t2, StringComparison.Ordinal)) same++; else { diff++; Log("[textcheck] 다름 " + f); }
                        }
                        Log(string.Format("[textcheck] 같음 {0}, 다름 {1}, 원래 길로 넘긴 것 {2} | {3}MB, 한 번에 {4:F0}ms, 원래 {5:F0}ms", same, diff, skip, bytes >> 20, a, b)); return true;
                    }
                case "textwait": FastJson.WaitForText = FastJson.WholeRead = FastJson.QuietWait = arg.Trim() != "off"; Log("[textwait] " + FastJson.WaitForText); return true;
                case "titlecheck":
                    {
                        // titlecheck <폴더>: 아래 모든 .adofai 에서 곡 이름 settings 훑기와 원래 GetCustomLevelName(기억·훑기 끔) 대조. 헤르츠 폴더 제외.
                        bool nm0 = FastJson.NameMemo, ts0 = FastJson.TitleScan; int same = 0, diff = 0, noScan = 0, origErr = 0, both = 0;
                        double msScan = 0, msOrig = 0;
                        try
                        {
                            foreach (var f in System.IO.Directory.EnumerateFiles(arg.Trim(), "*.adofai", System.IO.SearchOption.AllDirectories))
                            {
                                if (f.Contains("헤르츠")) continue;
                                string text = System.IO.File.ReadAllText(f, PlayerPrefsJson.DefaultLevelEncoding);
                                var sw = System.Diagnostics.Stopwatch.StartNew(); bool ok = FastJson.TitleFromText(text, out string s1); msScan += sw.Elapsed.TotalMilliseconds;
                                FastJson.NameMemo = false; FastJson.TitleScan = false; string s2 = null; bool err = false;
                                sw.Restart();
                                try { s2 = ADOFAI.LevelData.GetCustomLevelName(f); } catch { err = true; }
                                msOrig += sw.Elapsed.TotalMilliseconds; FastJson.NameMemo = nm0; FastJson.TitleScan = ts0;
                                if (!ok && err) both++;
                                else if (!ok) noScan++;
                                else if (err) { origErr++; Log("[titlecheck] 원래는 예외인데 훑기는 이름: " + f + " [" + s1 + "]"); }
                                else if (string.Equals(s1, s2, StringComparison.Ordinal)) same++;
                                else { diff++; Log("[titlecheck] 다름 " + f + " [" + s1 + "] [" + s2 + "]"); }
                            }
                        }
                        finally { FastJson.NameMemo = nm0; FastJson.TitleScan = ts0; }
                        Log(string.Format("[titlecheck] 같음 {0}, 다름 {1}, 훑기 못 씀(원래 길) {2}, 원래만 예외 {3}, 둘 다 실패 {4} | 훑기 합계 {5:F0}ms / 원래 {6:F0}ms", same, diff, noScan, origErr, both, msScan, msOrig));
                        return true;
                    }
                case "loadtl":
                    {
                        // 맵 열기 시간표: game 명령부터 주요 함수 시작/끝과 긴 프레임을 같은 시계(QPC)로 찍는다. 측정 전용.
                        if (arg != "" && arg != "late") throw new ArgumentException("loadtl [late]");
                        LoadTl.Install(arg == "late");
                        Log("[열기 시간표] 켬");
                        return true;
                    }
                case "decobench":
                    {
                        // decobench <개수>: 이미지 장식 프리팹 구조와 복제 비용(켜진 부모=Awake 실행 / 꺼진 부모 / 자식 뺀 틀 / 빈 SpriteRenderer)
                        int n = int.Parse(arg.Trim().Length > 0 ? arg.Trim() : "2000");
                        var mgr = scrDecorationManager.instance; var pf = mgr != null ? mgr.prefab_visualDecoration : null;
                        if (pf == null) throw new Exception("장식 관리자 없음");
                        var sb = new System.Text.StringBuilder();
                        int nt = 0, nc = 0;
                        foreach (var tr in pf.GetComponentsInChildren<Transform>(true))
                        {
                            nt++; var cs = tr.GetComponents<Component>(); nc += cs.Length;
                            sb.Append(" [").Append(tr == pf.transform ? "/" : tr.name).Append(tr.gameObject.activeSelf ? "" : "(꺼짐)").Append(":");
                            foreach (var c in cs) sb.Append(c ? c.GetType().Name : "null").Append(",");
                            sb.Append("]");
                        }
                        Log("[decobench] 프리팹 " + pf.name + " 오브젝트 " + nt + "개 컴포넌트 " + nc + "개:" + sb);
                        sb.Length = 0;
                        var on = new GameObject("sf-decobench-on"); var off = new GameObject("sf-decobench-off"); off.SetActive(false);
                        var made = new List<GameObject>(); var sw = System.Diagnostics.Stopwatch.StartNew();
                        try
                        {
                            for (int i = 0; i < n; i++) made.Add(UnityEngine.Object.Instantiate(pf, on.transform));
                            sb.AppendFormat(" 켜진 부모 하나씩 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n); sw.Restart();
                            for (int i = 0; i < n; i++) made.Add(UnityEngine.Object.Instantiate(pf, off.transform));
                            sb.AppendFormat(" | 꺼진 부모 하나씩 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n); sw.Restart();
                            var op = UnityEngine.Object.InstantiateAsync(pf, n, on.transform); op.WaitForCompletion(); made.AddRange(op.Result);
                            sb.AppendFormat(" | 켜진 부모 묶음 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n); sw.Restart();
                            var op2 = UnityEngine.Object.InstantiateAsync(pf, n, off.transform); op2.WaitForCompletion(); made.AddRange(op2.Result);
                            sb.AppendFormat(" | 꺼진 부모 묶음 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n); sw.Restart();
                            // 판정 충돌체를 꺼 둔 틀 / 판정 오브젝트를 꺼 둔 틀 (켜진 부모 묶음)
                            var t1 = UnityEngine.Object.Instantiate(pf, off.transform); made.Add(t1);
                            var v1 = t1.GetComponent<scrVisualDecoration>(); v1.damageBox.enabled = false; v1.damageCircle.enabled = false; v1.damageCapsule.enabled = false;
                            sw.Restart(); var op3 = UnityEngine.Object.InstantiateAsync(t1, n, on.transform); op3.WaitForCompletion(); made.AddRange(op3.Result);
                            sb.AppendFormat(" | 충돌체 끈 틀 켜진 부모 묶음 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            var t2 = UnityEngine.Object.Instantiate(pf, off.transform); made.Add(t2);
                            t2.GetComponent<scrVisualDecoration>().damageBox.gameObject.SetActive(false);
                            sw.Restart(); var op4 = UnityEngine.Object.InstantiateAsync(t2, n, on.transform); op4.WaitForCompletion(); made.AddRange(op4.Result);
                            sb.AppendFormat(" | 판정 오브젝트 끈 틀 켜진 부모 묶음 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            sw.Restart(); var op5 = UnityEngine.Object.InstantiateAsync(pf, n, on.transform); op5.WaitForCompletion(); made.AddRange(op5.Result);
                            sb.AppendFormat(" | 원래 틀 켜진 부모 묶음(다시) {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            // 미리 복제해 둔 것(꺼진 보관 부모)을 켜진 부모로 옮기기만 하는 비용: 옮기기 = Awake/OnEnable 실행
                            var pool = new GameObject("sf-decobench-pool"); pool.SetActive(false); UnityEngine.Object.DontDestroyOnLoad(pool);
                            var opP = UnityEngine.Object.InstantiateAsync(pf, n, pool.transform); opP.WaitForCompletion();
                            var on2 = new GameObject("sf-decobench-on2");
                            sw.Restart();
                            foreach (var g in opP.Result) g.transform.SetParent(on2.transform, false);
                            sb.AppendFormat(" | 보관에서 옮기기(켜짐) {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                            made.AddRange(opP.Result); made.Add(pool); made.Add(on2);
                            // 자식 없는 틀(비용 상한 보기만, 게임에는 안 씀)
                            var bare = UnityEngine.Object.Instantiate(pf, off.transform); made.Add(bare);
                            var kids = new List<GameObject>(); foreach (Transform c in bare.transform) kids.Add(c.gameObject);
                            var vd = bare.GetComponent<scrVisualDecoration>();
                            var keep = new HashSet<GameObject>(); if (vd != null) { if (vd.spriteRenderer) keep.Add(vd.spriteRenderer.gameObject); }
                            int removed = 0; foreach (var k in kids) if (!keep.Contains(k)) { UnityEngine.Object.DestroyImmediate(k); removed++; }
                            sw.Restart();
                            for (int i = 0; i < n; i++) made.Add(UnityEngine.Object.Instantiate(bare, off.transform));
                            sb.AppendFormat(" | 자식 {0}개 뺀 틀(꺼진 부모) {1:F1}us", removed, sw.Elapsed.TotalMilliseconds * 1000.0 / n); sw.Restart();
                            var plain = new GameObject("sf-plain"); plain.transform.SetParent(off.transform); plain.AddComponent<SpriteRenderer>(); made.Add(plain);
                            sw.Restart();
                            for (int i = 0; i < n; i++) made.Add(UnityEngine.Object.Instantiate(plain, off.transform));
                            sb.AppendFormat(" | SpriteRenderer 하나 {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n); sw.Restart();
                            for (int i = 0; i < n; i++) made.Add(new GameObject("sf-empty"));
                            sb.AppendFormat(" | new GameObject {0:F1}us", sw.Elapsed.TotalMilliseconds * 1000.0 / n);
                        }
                        finally { foreach (var g in made) if (g) UnityEngine.Object.Destroy(g); UnityEngine.Object.Destroy(on); UnityEngine.Object.Destroy(off); }
                        Log("[decobench] " + n + "개:" + sb);
                        return true;
                    }
                case "cls":
                    {
                        // 커스텀 맵 고르기 화면(scnCLS)으로 가서 목록이 찰 때까지 기다린다
                        if (clsPhase == 0)
                        {
                            string sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                            if (ADOBase.controller == null || sc == "" || sc == "scnSplash" || sc == "scnLoading" || sc == "scnIntro" || now - stepStart < 3f) return false;
                            ADOBase.loader.LoadSceneWithTransition(WipeDirection.StartsFromRight, "scnCLS"); clsPhase = 1; clsAt = now; return false;
                        }
                        var c0 = UnityEngine.Object.FindAnyObjectByType<scnCLS>();
                        if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "scnCLS" || c0 == null || c0.loadedLevels == null || c0.loadedLevels.Count == 0 || now - clsAt < 4f) return false;
                        clsPhase = 0; Log("[cls] 맵 고르기 화면, 목록 " + c0.loadedLevels.Count + "개"); return true;
                    }
                case "clsshow":
                    {
                        // clsshow big | clsshow <폴더 이름 일부>: 그 맵을 고른 것처럼 DisplayLevel
                        var c = UnityEngine.Object.FindAnyObjectByType<scnCLS>(); if (c == null) throw new Exception("scnCLS 없음");
                        var dirs = AccessTools.FieldRefAccess<scnCLS, Dictionary<string, string>>("loadedLevelDirs")(c);
                        string best = null, bestPath = null; long bestLen = -1;
                        foreach (var kv in dirs)
                        {
                            if (string.IsNullOrEmpty(kv.Value)) continue;
                            ADOFAI.GenericDataCLS g; if (!c.loadedLevels.TryGetValue(kv.Key, out g) || g == null || g.isFolder) continue;
                            if (arg.Trim() != "big" && kv.Value.IndexOf(arg.Trim(), StringComparison.OrdinalIgnoreCase) < 0) continue;
                            var r = AdoPackageInstaller.FindLevelFile(kv.Value); if (r == null || string.IsNullOrEmpty(r.Value)) continue;
                            long len = new FileInfo(r.Value).Length; if (len > bestLen) { bestLen = len; best = kv.Key; bestPath = r.Value; }
                        }
                        if (best == null) throw new Exception("맞는 맵 없음");
                        c.DisplayLevel(best); clsKey = best; clsPath = bestPath;
                        Log("[cls] 고름 " + best + " " + bestPath + " (" + (bestLen >> 20) + "MB)"); return true;
                    }
                case "clsgame":
                    {
                        // 고른 맵을 게임 화면으로 연다(게임 화면 열기 명령과 같은 기다림)
                        if (clsPath == null) throw new Exception("clsshow 먼저");
                        arg = clsPath; goto case "game";
                    }
#if AUTOTEST
                case "loadp": Log("LOADP " + FastJson.LoadPAuditCommand(arg.Trim())); return true;
                case "prefetch":
                    {
                        // prefetch <맵 경로> | prefetch status: 맵 고르기 화면에서 고른 것처럼 미리 해석 시작 / 상태
                        if (arg.Trim() == "status") { Log("[prefetch] " + FastJson.PrefetchStatus()); return true; }
                        FastJson.PrefetchFor(arg.Trim()); Log("[prefetch] 시작 요청 " + arg.Trim()); return true;
                    }
#endif
                case "evbench":
                    {
                        // evbench <파일>: 이벤트로 바꾸기(new LevelEvent) 비용. 1) 메인 스레드 한 줄로 2) ParallelDecode.Build(여러 코어)
                        string file = arg.Trim();
                        string text = System.IO.File.ReadAllText(file, PlayerPrefsJson.DefaultLevelEncoding);
                        var dom = FastJsonParser.Parse(text) as Dictionary<string, object>;
                        var list = new List<Dictionary<string, object>>();
                        foreach (var key in new[] { "actions", "decorations" })
                            if (dom != null && dom.TryGetValue(key, out var raw) && raw is System.Collections.IList il)
                                foreach (var o in il) if (o is Dictionary<string, object> d) list.Add(d);
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        long m0 = GC.GetTotalMemory(false); int fail = 0;
                        var sw1 = System.Diagnostics.Stopwatch.StartNew();
                        foreach (var d in list) { try { new ADOFAI.LevelEvent(d); } catch { fail++; } }
                        sw1.Stop(); long m1 = GC.GetTotalMemory(false);
                        string par = "context 없음";
                        var ctx = ParallelDecode.Capture();
                        if (ctx != null)
                        {
                            var dom2 = FastJsonParser.Parse(text) as Dictionary<string, object>;
                            var sw2 = System.Diagnostics.Stopwatch.StartNew();
                            var batch = ParallelDecode.Build(dom2, ctx, default, false);
                            sw2.Stop(); par = (batch?.Summary ?? ParallelDecode.BuildWhy) + " / 벽 " + sw2.ElapsedMilliseconds + "ms";
                        }
                        Log(string.Format("[evbench] {0}개 한 줄 {1}ms ({2:F2}us/개, 할당 {3}MB, 실패 {4}) | {5}", list.Count, sw1.ElapsedMilliseconds,
                            sw1.Elapsed.TotalMilliseconds * 1000 / Math.Max(1, list.Count), (m1 - m0) >> 20, fail, par));
                        return true;
                    }
                case "jsonbench":
                    {
                        // jsonbench <파일>: 맵 파일 JSON 해석 방식별 시간·할당(Mono). 원래 해석기는 4MB 이하 파일만
                        string file = arg.Trim();
                        bool forceOriginal = file.StartsWith("orig ", StringComparison.Ordinal);
                        if (forceOriginal) file = file.Substring(5).TrimStart();
                        string text = System.IO.File.ReadAllText(file, PlayerPrefsJson.DefaultLevelEncoding);
                        bool p0 = FastJsonParser.PoolStrings, n0 = FastJsonParser.NumberCache;
                        object keep = null; var sb = new System.Text.StringBuilder();
                        try
                        {
                            foreach (var v in new[] { "fast", "pool", "num", "pool+num", "pool+num" })
                            {
                                FastJsonParser.PoolStrings = v.Contains("pool"); FastJsonParser.NumberCache = v.Contains("num");
                                keep = null; GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                                long m0 = GC.GetTotalMemory(false); var sw = System.Diagnostics.Stopwatch.StartNew();
                                keep = FastJsonParser.Parse(text);
                                sw.Stop(); long m1 = GC.GetTotalMemory(false);
                                sb.AppendFormat(" | {0} {1}ms {2}MB", v, sw.ElapsedMilliseconds, (m1 - m0) >> 20);
                            }
                            FastJsonParser.PoolStrings = true; FastJsonParser.NumberCache = true; object b = FastJsonParser.Parse(text);
                            FastJsonParser.PoolStrings = false; FastJsonParser.NumberCache = false; object a = FastJsonParser.Parse(text);
                            sb.Append(" | 결과 대조 ").Append(JsonBenchDiff(a, b, "$") ?? "같음");
#if AUTOTEST
                            var serial = p0 && n0 ? b : !p0 && !n0 ? a : null;
                            int lanes = FastJson.ParseWorkers;
                            foreach (int workers in new[] { 1, 2, lanes }.Where(x => x <= lanes).Distinct())
                            {
                                var timer = System.Diagnostics.Stopwatch.StartNew();
                                var parallel = FastJsonParser.ParseParallel(text, workers, p0, n0, default, out int chunks);
                                timer.Stop();
                                if (workers == 1 && serial == null)
                                {
                                    FastJsonParser.PoolStrings = p0; FastJsonParser.NumberCache = n0;
                                    serial = FastJsonParser.Parse(text);
                                }
                                sb.AppendFormat(" | 배경 {0}코어 {1}ms 조각 {2} 대조 {3}",
                                    workers, timer.ElapsedMilliseconds, chunks, JsonBenchDiff(serial, parallel, "$") ?? "같음");
                            }
#endif
                            {
                                var sw2 = System.Diagnostics.Stopwatch.StartNew(); JsonSnapshot.Fingerprint(text); long fpMs = sw2.ElapsedMilliseconds;
                                sw2.Restart(); byte[] snap = null; try { snap = JsonSnapshot.Encode(a); } catch (Exception ex) { sb.Append(" | 스냅샷 만들기 실패(" + ex.GetType().Name + ")"); } long encMs = sw2.ElapsedMilliseconds;
                                long decMs = -1; if (snap != null) { sw2.Restart(); try { JsonSnapshot.Decode(snap); decMs = sw2.ElapsedMilliseconds; } catch (Exception ex) { sb.Append(" | 스냅샷 읽기 실패(" + ex.GetType().Name + ")"); } }
                                sb.AppendFormat(" | 지문 {0}ms, 스냅샷 만들기 {1}ms {2}MB, 읽기 {3}ms", fpMs, encMs, snap == null ? -1 : snap.Length >> 20, decMs);
                                long k0 = System.Diagnostics.Stopwatch.GetTimestamp(); try { PersistentBlobCache.Key(file, "json-v1/x"); } catch { } sb.AppendFormat(", 키 {0:F1}ms", (System.Diagnostics.Stopwatch.GetTimestamp() - k0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                            }
                            if (forceOriginal || text.Length < 4 << 20)
                            {
                                var orig = TypeNames.Find("GDMiniJSON.Json").GetNestedTypes(System.Reflection.BindingFlags.NonPublic).First(t => t.Name == "Parser").GetMethod("Parse", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null, new[] { typeof(string) }, null);
                                var sw = System.Diagnostics.Stopwatch.StartNew(); object o = orig.Invoke(null, new object[] { text }); sw.Stop();
                                sb.Append(" | 원래 ").Append(sw.ElapsedMilliseconds).Append("ms 대조 ").Append(JsonBenchDiff(o, b, "$") ?? "같음");
                            }
                        }
                        finally { FastJsonParser.PoolStrings = p0; FastJsonParser.NumberCache = n0; keep = null; }
                        {
                            // 곡 이름 기억(일시정지 메뉴): 기억한 값으로 낸 이름과 원래 함수(파일 다시 읽기)의 이름 대조
                            bool nm0 = FastJson.NameMemo; long h0 = FastJson.NameHits;
                            try
                            {
                                FastJson.NameMemo = true; FastJson.RememberName(file, FastJsonParser.Parse(text));
                                var swn = System.Diagnostics.Stopwatch.StartNew(); string r1 = ADOFAI.LevelData.GetCustomLevelName(file); long ms1 = swn.ElapsedMilliseconds;
                                bool hit = FastJson.NameHits > h0; FastJson.NameMemo = false;
                                swn.Restart(); string r2 = ADOFAI.LevelData.GetCustomLevelName(file); long ms2 = swn.ElapsedMilliseconds;
                                sb.AppendFormat(" | 곡 이름 기억 {0} {1}ms / 원래 {2}ms, {3}", hit ? "씀" : "안 씀", ms1, ms2, string.Equals(r1, r2, StringComparison.Ordinal) ? "같음" : "다름 [" + r1 + "] [" + r2 + "]");
                            }
                            catch (Exception ex) { sb.Append(" | 곡 이름 대조 실패 " + ex.GetType().Name + " " + ex.Message); }
                            finally { FastJson.NameMemo = nm0; }
                        }
                        try
                        {
                            // 곡 이름 settings 만 읽기(LoadBTitleScan) 대 원래 함수(기억·훑기 끔)
                            bool nm0 = FastJson.NameMemo, ts0 = FastJson.TitleScan;
                            try
                            {
                                var sw1 = System.Diagnostics.Stopwatch.StartNew(); bool ok = FastJson.TitleFromText(text, out string s1); long m1 = sw1.ElapsedMilliseconds;
                                FastJson.NameMemo = false; FastJson.TitleScan = false;
                                var sw2 = System.Diagnostics.Stopwatch.StartNew(); string s2 = ADOFAI.LevelData.GetCustomLevelName(file); long m2 = sw2.ElapsedMilliseconds;
                                sb.AppendFormat(" | 곡 이름 훑기 {0} {1}ms / 원래 {2}ms, {3}", ok ? "씀" : "못 씀", m1, m2, ok && string.Equals(s1, s2, StringComparison.Ordinal) ? "같음" : "다름 [" + s1 + "] [" + s2 + "]");
                            }
                            finally { FastJson.NameMemo = nm0; FastJson.TitleScan = ts0; }
                        }
                        catch (Exception ex) { sb.Append(" | 곡 이름 훑기 대조 실패 " + ex.GetType().Name); }
                        sb.Append(" | 넘겨줌 누적 " + FastJson.HandOffs + ", 이름 기억 누적 " + FastJson.NameHits);
                        Log("[jsonbench] " + System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file)) + " " + (text.Length >> 20) + "MB" + sb);
                        return true;
                    }
                case "fitgate": ImagePrefetch.FitMinPsnr = double.Parse(arg.Trim(), System.Globalization.CultureInfo.InvariantCulture); Log("[fitgate] BC7 화질 기준 " + ImagePrefetch.FitMinPsnr + "dB (시험)"); return true;
                case "bc7nocache": ImagePrefetch.Bc7CacheRead = arg.Trim() == "off"; Log("[bc7nocache] 캐시 읽기 " + ImagePrefetch.Bc7CacheRead); return true;
                case "fitmem": { var fm = arg.Trim().Split(' '); bool off = fm[0] == "off"; var ci = System.Globalization.CultureInfo.InvariantCulture; ImagePrefetch.TightPhysMB = off ? -1 : double.Parse(fm[0], ci); ImagePrefetch.TightCommitMB = off || fm.Length < 2 ? -1 : double.Parse(fm[1], ci); Log("[fitmem] 남은 메모리를 " + (off ? "실제 값" : arg.Trim() + "MB") + " 로 봄"); return true; }
                case "compresswait": ImagePrefetch.WaitAllCompress = arg.Trim() != "off"; Log("[compresswait] " + ImagePrefetch.WaitAllCompress); return true;
                case "engsmb": Log("[engsmb] " + EnginePatch.SmbFast(arg.Trim() == "on")); return true;
                case "objbatch": Log("[objbatch] " + ObjFloorBatch.State()); return true;
                case "trackbatch":
                    switch (arg.Trim().ToLowerInvariant())
                    {
                        case "on": TrackFloorBatch.SetEnabled(true); break;
                        case "off": TrackFloorBatch.SetEnabled(false); break;
                        case "park": TrackFloorBatch.DebugPark(true); break;
                        case "run": TrackFloorBatch.DebugPark(false); break;
                        case "rebuild": TrackFloorBatch.BuildNow(); break;
                        case "check": Log("[trackbatch] " + TrackFloorBatch.DebugCheck()); return true;
                        case "detail": Log("[trackbatch] " + TrackFloorBatch.DebugDetails()); return true;
                        case "viscmp": Log("[trackbatch] " + TrackFloorBatch.DebugVisCompare()); return true;
                        case "floors": Log("[trackbatch] " + TrackFloorBatch.FloorScriptCensus()); return true;
                    }
                    Log("[trackbatch] " + TrackFloorBatch.State()); return true;
                case "batchquiet": Log("[타일 장식 묶기] 거르기 " + ObjFloorBatch.QuietState()); return true;
                case "objbatchdbg": { var q = arg.Trim(); if (q == "nocull") ObjFloorBatch.NoCull = true; if (q == "nopark") ObjFloorBatch.NoPark = true; if (q == "park") ObjFloorBatch.DebugParkAll(); if (q == "unpark") ObjFloorBatch.HoldPark = false; if (q == "natverify") ObjFloorBatch.NatVerify = true; if (q == "natverifyoff") ObjFloorBatch.NatVerify = false; if (q == "natoff") ObjFloorBatch.NatOff = true; if (q == "naton") ObjFloorBatch.NatOff = false; if (q == "check") { Log("[objbatchdbg] " + ObjFloorBatch.DebugCheck()); return true; } if (q.StartsWith("at ")) { var xy = q.Substring(3).Split(' '); Log("[objbatchdbg] " + ObjFloorBatch.DebugAt(float.Parse(xy[0]), float.Parse(xy[1]))); return true; } if (q.StartsWith("solo ")) { var xy = q.Substring(5).Split(' '); Log("[objbatchdbg] " + ObjFloorBatch.DebugSolo(float.Parse(xy[0]), float.Parse(xy[1]), xy.Length > 2 ? int.Parse(xy[2]) : -1)); return true; } if (q == "blockvis") { ObjFloorBatch.BlockAllVis = true; Log("[objbatchdbg] blockvis"); return true; } if (q == "solopark") { ObjFloorBatch.DebugSoloPark(); Log("[objbatchdbg] solopark"); return true; } if (q.StartsWith("order ")) { ObjFloorBatch.OrderMode = int.Parse(q.Substring(6)); Log("[objbatchdbg] order=" + ObjFloorBatch.OrderMode); return true; } if (q == "viscmp") { Log("[objbatchdbg] " + ObjFloorBatch.DebugVisCompare()); return true; } if (q == "scriptsoff") { Log("[objbatchdbg] scriptsoff " + ObjFloorBatch.DebugScriptsOff()); return true; } if (q == "alphapoll") { ObjFloorBatch.DebugAlphaPoll(); Log("[objbatchdbg] alphapoll"); return true; } if (q == "conflicts") { Log("[objbatchdbg] " + ObjFloorBatch.DebugConflicts()); return true; } if (q == "tiecap") { Log("[objbatchdbg] " + ObjFloorBatch.TieCap()); return true; } if (q.StartsWith("tieprobe")) { var n = q.Length > 9 ? int.Parse(q.Substring(9)) : 40; Log("[objbatchdbg] " + ObjFloorBatch.TieProbe(n)); return true; } if (q == "off") ObjFloorBatch.NoCull = ObjFloorBatch.NoPark = false; Log("[objbatchdbg] nocull=" + ObjFloorBatch.NoCull + " nopark=" + ObjFloorBatch.NoPark); return true; }
                case "floorcensus": Log("[floorcensus] " + ObjCensus.Floors()); return true;
                case "floorscriptsoff": Log("[floorscriptsoff] " + ObjCensus.FloorScriptsOff()); return true;
                case "parallaxcensus": Log("[parallaxcensus] " + ObjCensus.Parallax()); return true;
#if AUTOTEST
                case "leankw": Log("[leankw] " + DecoBake.LeanKeyword(arg.Trim() != "off")); return true;
#endif
                case "fxstate":
                    Log("[화면효과상태] "+ScreenEffects.Describe());
#if DEV || AUTOTEST
                    // Explicit diagnostic only; no new per-frame work. The effect
                    // belongs to its recorded frame, not automatically to this one.
                    Log(FormattableString.Invariant($"[화면효과시각] song_s={(scrConductor.instance!=null?scrConductor.instance.songposition_minusi:double.NaN):R} unity_frame={Time.frameCount} effect_frame={ScreenEffects.LastFrame} glow={ScreenEffects.LastGlow}"));
#endif
                    return true;
#if DEV || AUTOTEST
                case "fxinput":
                    {var input=arg.Split(new[]{' '},2);if(input.Length!=2)throw new Exception("fxinput <slider key> <text>");SettingsWindow.InputFxForTest(input[0],input[1]);return true;}
                case "tileghost": if (arg == "verify") TileGhost.Verify = true; if (arg == "noverify") TileGhost.Verify = false; Log("[안 보이는 타일] " + (arg == "audit" ? TileGhost.Audit() : TileGhost.State())); return true;
                case "unseen": Log("[안 보이는데 도는 장식] " + arg.Trim() + " " + InvisibleSkip.Unseen()); return true;
                case "animcensus": Log("[애니 센서스] " + arg.Trim() + " " + DecoAnim.Census()); return true;
                case "lateseen": Log("[장식 보임] " + LateBatch.Seen(arg.Trim())); return true;
                case "dragmain": dragMain = long.Parse(arg); return true;
                case "cutdraw": Log("[필요한 칸만] " + CutDraw.Command(arg)); return true;
#if AUTOTEST
                case "drawjoin": Log("[재질 묶기] " + DrawJoin.Command(arg)); return true;
                case "grabsplit": Log("[그리기 나누기] " + GrabSplit.Command(arg)); return true;
                case "uirest": Log("[UI 쉬기] " + UiRest.Command(arg)); return true;
                case "grabcut": Log("[화면 복사] " + GrabCut.Command(arg)); return true;
#endif
                case "savecheck": Log("[설정 저장] " + SettingsStore.Check()); return true;
                case "fxpersist":
                    {
                        var stored=UnityModManagerNet.UnityModManager.ModSettings.Load<Settings>(Main.Entry);int fields=0,bad=0;
                        foreach(var field in typeof(Settings).GetFields())if(field.Name.StartsWith("Fx") && field.FieldType==typeof(float)){fields++;if(!field.GetValue(stored).Equals(field.GetValue(Main.Config)))bad++;}
                        Log("[화면효과저장] float_fields="+fields+" mismatches="+bad+" preset="+stored.FxPreset);
                        if(bad!=0 || stored.FxPreset!=4)throw new Exception("Custom effect values not persisted");return true;
                    }
                case "fxshare":
                    {
                        // 공유 코드 왕복: 내보내기 → 값 바꿈 → 가져오기로 원래 값 복구, 깨진 코드는 거부하고 아무것도 안 바꿈
                        var c=Main.Config;var fields=new System.Collections.Generic.List<System.Reflection.FieldInfo>();
                        foreach(var field in typeof(Settings).GetFields(System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Instance))
                            if(field.Name.StartsWith("Fx",StringComparison.Ordinal) && field.Name!="FxLutPath" && (field.FieldType==typeof(bool)||field.FieldType==typeof(int)||field.FieldType==typeof(float)))fields.Add(field);
                        var before=new object[fields.Count];for(int i=0;i<fields.Count;i++)before[i]=fields[i].GetValue(c);
                        string code=FxShare.Export(c);string lut=c.FxLutPath;
                        bool hdr=c.FxHdr;float amount=c.FxHdrAmount;
                        c.FxHdr=!hdr;c.FxHdrAmount=amount>.5f?.1f:1.2f;
                        string message;bool ok=FxShare.Import("받은 코드: "+code+" 끝",c,out message);
                        int mismatch=0;for(int i=0;i<fields.Count;i++)if(!before[i].Equals(fields[i].GetValue(c)))mismatch++;
                        c.FxHdr=false;
                        bool badA=FxShare.Import("SFX1:!!!!",c,out message),badB=FxShare.Import("nothing",c,out message),badC=FxShare.Import("SFX1:"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("HdrAmount=NaN;Hdr=1")),c,out message);
                        bool unchanged=!c.FxHdr;
                        bool unknown=FxShare.Import("SFX1:"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("FutureField=3;Hdr=1;LutPath=x")),c,out message);
                        bool noPath=c.FxLutPath==lut && !System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(code.Substring(5))).Contains("LutPath");
                        Log("[공유 시험] fields="+fields.Count+" roundtrip_ok="+ok+" mismatches="+mismatch+" bad_rejected="+(!badA&&!badB&&!badC)+" bad_unchanged="+unchanged+" unknown_field_ok="+unknown+" hdr_after_unknown="+c.FxHdr+" lut_path_kept="+noPath);
                        bool pass=ok&&mismatch==0&&!badA&&!badB&&!badC&&unchanged&&unknown&&c.FxHdr&&noPath;
                        for(int i=0;i<fields.Count;i++)fields[i].SetValue(c,before[i]);   // 원래 값으로
                        if(!pass)throw new Exception("공유 코드 시험 실패");
                        return true;
                    }
                case "fxpreset":
                    {
                        int preset=int.Parse(arg); if(preset<0 || preset>6 || preset==4) throw new Exception("미리 설정 0~3 또는 후보5·6 필요");
                        foreach(var field in typeof(Settings).GetFields(System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.Instance))
                            if(field.Name.StartsWith("Fx",StringComparison.Ordinal) && !setOrig.ContainsKey(field)) setOrig[field]=field.GetValue(Main.Config);
                        ScreenEffects.Preset(preset); Main.ApplyConfig();
                        Log("화면 효과 미리 설정: "+preset); return true;
                    }
                case "shotat":
                case "fxshotat":
                    {
                        // Explicit visual command only. Poll until the requested song
                        // time; the ordinary shot path captures the end of that frame.
                        var pair=arg.Split(new[]{' '},2,StringSplitOptions.RemoveEmptyEntries);
                        if(pair.Length!=2) throw new Exception("shotat <곡 초> <이름>");
                        double target=double.Parse(pair[0],System.Globalization.CultureInfo.InvariantCulture);
                        if(double.IsNaN(target) || double.IsInfinity(target) || target<0) throw new Exception("유효한 곡 시간 필요");
                        if(!Hitch.Playing || scrConductor.instance==null || scrConductor.instance.songposition_minusi<target) return false;
                        Log(FormattableString.Invariant($"[예약 캡처] target_song_s={target:R} request_song_s={scrConductor.instance.songposition_minusi:R} unity_frame={Time.frameCount}"));
                        Log(FormattableString.Invariant($"[예약 화면] window={Screen.width}x{Screen.height} display={Screen.currentResolution.width}x{Screen.currentResolution.height} hz={Screen.currentResolution.refreshRateRatio.value:R} sync={QualitySettings.vSyncCount}"));
                        if(cmd=="fxshotat") {ScreenEffects.TimedShot(pair[1],target);return true;}
                        arg=pair[1]; goto case "shot";
                    }
                case "fxcapture":
                    ScreenEffects.Capture();return true;
                case "fxfixture":
                    ScreenEffects.Fixture();return true;
                case "fxgallery":
                    ScreenEffects.Gallery(arg);return true;
                case "fxbench":
                    EffectsGpuProbe.Start(arg);return true;
                case "fxbenchreport":
                    EffectsGpuProbe.Report();return true;
#endif
#if DEV || AUTOTEST
                case "fgmonitorhold":
                    PerfOverlay.TestFreezeOutputSample(arg=="on");
                    Log("[출력 모니터 합성 시험] hold="+(arg=="on"));return true;
#endif
                case "fgmonitor":
                    Log("[출력 모니터] " + PerfOverlay.DescribeFps());
                    return true;
#if DEV || AUTOTEST
                case "profilestate":
                    Log("[맵 프로필 경로] load="+MapProfiles.LoadCalls+" loaded="+MapProfiles.LoadedCalls+" finish="+MapProfiles.FinishCalls+" miss="+MapProfiles.KeyMisses+" arg="+MapProfiles.LastArgument);
                    Log("[맵 프로필 시험] key="+MapProfiles.CurrentKey+" enabled="+MapProfiles.Enabled+" vibrance="+Main.Config.FxVibrance.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+" status="+MapProfiles.Status);return true;
                case "threadfixture":Log("[스레드 예약 시험] "+ThreadScheduling.Fixture());return true;
                case "animationaudit":AnimationAudit.Run();return true;
                case "tagprimitivestate":Log("[태그 번호 영역] enabled="+TagIndex.Enabled+" requested="+TagIndex.NativePlans+" used_ints="+TagIndex.PrimitiveUsed+" capacity_ints="+TagIndex.PrimitiveCapacity+" hits="+TagIndex.Hits+" compiled="+TagIndex.Compiled+" invalidations="+TagIndex.Invalidations);return true;
                case "tagprimitiveverify":Log("[태그 번호 원본 대조] "+TagIndex.VerifyPrimitivePlans());return true;
                case "tagprimitivelifetime":Log("[태그 번호 수명 대조] "+TagIndex.PrimitiveLifetimeFixture());return true;
                case "heatmapstate":Log("[상위 타일 완주 상태] enabled="+HitchHeatmap.Enabled+" portal_completed="+HitchHeatmap.CompletedForFixture+" summary="+HitchHeatmap.Describe().Replace("\n"," | "));return true;
                case "timerperiodstate":Log("[물리 상태] "+PhysicsPause.State);Log("[타이머 요청 소유] requested="+LowEnd.NoThrottle+" owned="+LowEnd.TimerOwnedForFixture+" nt_requested="+LowEnd.HalfMsTimer+" nt_owned="+LowEnd.NtTimerOwned+" "+TimerResolutionInfo.Read());return true;
                case "reportclipboardfixture":
                {
                    string previous=GUIUtility.systemCopyBuffer,error=LogExport.LastError;
                    bool equal=false,restored=false;int length=0;
                    try
                    {
                        string expected=LogExport.Markdown();length=expected.Length;LogExport.CopyMarkdown();
                        equal=LogExport.LastError.Length==0&&GUIUtility.systemCopyBuffer==expected;
                    }
                    finally
                    {
                        GUIUtility.systemCopyBuffer=previous;restored=GUIUtility.systemCopyBuffer==previous;
                        LogExport.LastError=error;
                    }
                    Log("[보고서 복사 API 시험] equal="+equal+" original_clipboard_restored="+restored+" report_characters="+length+" external_messages=0");return true;
                }
                case "threadstate":Log("[스레드 예약 상태] "+ThreadScheduling.Status);return true;
                case "renderthreadstate":Log("[렌더 스레드 예약 상태] "+RenderThreadScheduling.FixtureState);return true;
                case "renderthreadstopfixture":RenderThreadScheduling.Shutdown();Log("[렌더 스레드 내리기 시험] "+RenderThreadScheduling.FixtureState);return true;
                case "constantringstate":Log("[보간 상수 버퍼 링] "+FrameGen.DescribeConstantRing());return true;
#if AUTOTEST
                case "keepmove": FfxReuse.SetKeepMove(arg.Trim() != "off"); Log("[keepmove] " + arg); return true;
#endif
#if AUTOTEST
                case "coltoggle": if (arg.Trim().StartsWith("shot ")) Log("[coltoggle] " + LoadFix.ClickShot(arg.Trim().Substring(5))); else { LoadFix.SkipOnToggle = arg.Trim() != "off"; Log("[coltoggle] " + LoadFix.SkipOnToggle); } return true;
#endif
                case "fxsort": { var a = arg.Trim(); if (a == "verify") FfxSort.Verify = true; else if (a == "noverify") FfxSort.Verify = false; else if (a == "on" || a == "off") FfxSort.Enabled = a == "on"; Log("[fxsort] " + FfxSort.Enabled + " 정렬 " + FfxSort.Sorted + " 원래대로 " + FfxSort.Fallback + " 대조 " + FfxSort.Checked + " 다름 " + FfxSort.Different); return true; }
#if AUTOTEST
                case "floorevents": if (arg.Trim() == "verify") FloorEvents.Verify = true; else if (arg.Trim().Length > 0) FloorEvents.Enabled = arg.Trim() != "off"; Log("[floorevents] " + (FloorEvents.Enabled ? "켬" : "끔") + " 훑기 " + FloorEvents.Scans + "번, 대답 " + FloorEvents.Answers + "번, 대조 " + FloorEvents.Checked + "번 다름 " + FloorEvents.Wrong); return true;
#endif
                case "glowreuse": if (arg.Trim().Length > 0) GlowReuse.Enabled = arg.Trim() != "off"; Log("[glowreuse] " + (GlowReuse.Enabled ? "켬" : "끔") + " 다시 쓴 것 " + GlowReuse.Reused + "개, 새로 만든 것 " + GlowReuse.Fresh + "개, 거절(꺼짐/가짜·공식/프리팹/보임/레이어/재질/뒤집기/자식) " + string.Join("/", System.Linq.Enumerable.Skip(GlowReuse.Refused, 1))); return true;
                case "exitdrop": if (arg.Trim().Length > 0) TileCull.ExitDrop = arg.Trim() != "off"; Log("[exitdrop] " + (TileCull.ExitDrop ? "켬" : "끔") + " 버린 타일 " + RecolorDefer.Dropped + "개, 적용한 타일 " + RecolorDefer.FlushedFloors + "개"); return true;
#if AUTOTEST
                case "tileprep": Log("[재생 준비 대조] "+TilePrep.SelfTest()); return true;
                case "ffxorder": Log("[효과 순서] "+FfxReuse.OrderDump(System.IO.Path.Combine(modDir,"ffxorder-"+arg+".txt"))); return true;
                case "physinfo":
                    {
                        var by = new Dictionary<string, int>();
                        foreach (var c in UnityEngine.Object.FindObjectsByType<Collider2D>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        {
                            if (!c.enabled) continue;
                            string k = LayerMask.LayerToName(c.gameObject.layer) + "(" + c.gameObject.layer + ")/" + c.gameObject.name + "/" + c.GetType().Name + (c.attachedRigidbody != null ? "/rb:" + c.attachedRigidbody.bodyType : "") + (c.isTrigger ? "/trig" : "");
                            by.TryGetValue(k, out int n); by[k] = n + 1;
                        }
                        var sbp = new System.Text.StringBuilder();
                        sbp.Append("mode " + Physics2D.simulationMode + " layers " + Physics2D.simulationLayers.value.ToString("X") + " autosync " + Physics2D.autoSyncTransforms + " |");
                        foreach (var kv in by) if (kv.Value >= 3) sbp.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
                        Log("[물리2D] " + sbp);
                        return true;
                    }
                case "editphys": Log("[편집기 물리 쉬기] " + EditPhysRest.State); return true;
                case "physmode":
                    Physics2D.simulationMode = arg == "script" ? SimulationMode2D.Script : SimulationMode2D.FixedUpdate;
                    Log("[물리2D] mode " + Physics2D.simulationMode); return true;
                case "physray":
                    {
                        // 장식 위치마다 편집기와 같은 질의(RaycastAll, 방향 0, 거리 0, Foreground)로 맞은 장식 순번 목록을 해시
                        var mgr = scrDecorationManager.instance;
                        var list = mgr != null ? mgr.allDecorations : null;
                        if (list == null) { Log("[물리2D] 장식 없음"); return true; }
                        var idx = new Dictionary<scrDecoration, int>();
                        for (int i = 0; i < list.Count; i++) if (list[i] != null) idx[list[i]] = i;
                        ulong h = 1469598103934665603UL; int hits = 0, points = 0;
                        int step = Math.Max(1, list.Count / 3000);
                        for (int i = 0; i < list.Count; i += step)
                        {
                            if (list[i] == null) continue;
                            var pos = (Vector2)list[i].transform.position; points++;
                            foreach (var hit in Physics2D.RaycastAll(pos, Vector2.zero, 0f, 1 << 7))
                            {
                                var d = hit.collider != null ? hit.collider.GetComponentInParent<scrDecoration>() : null;
                                int k = d != null && idx.TryGetValue(d, out var v) ? v : -1;
                                h = (h ^ (ulong)(k + 2)) * 1099511628211UL; hits++;
                            }
                            h = (h ^ 0xFFFF) * 1099511628211UL;
                        }
                        Log("[물리2D] 질의 점 " + points + " 맞음 " + hits + " 해시 " + h.ToString("X16"));
                        return true;
                    }
                case "physlayers":
                    {
                        int mask = arg == "all" ? -1 : Convert.ToInt32(arg, 16);
                        Physics2D.simulationLayers = mask;
                        Log("[물리2D] simulationLayers " + Physics2D.simulationLayers.value.ToString("X"));
                        return true;
                    }
                case "prefabtree":
                    {
                        var mgr = UnityEngine.Object.FindObjectOfType<scrDecorationManager>();
                        var sbp = new System.Text.StringBuilder();
                        if (mgr != null)
                            foreach (var f in typeof(scrDecorationManager).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                            {
                                if (f.FieldType != typeof(GameObject)) continue;
                                var go = f.GetValue(mgr) as GameObject; if (go == null) continue;
                                sbp.Append("== ").Append(f.Name).Append('\n');
                                void Dump(Transform t, int depth)
                                {
                                    sbp.Append(new string(' ', depth * 2)).Append(t.name).Append(t.gameObject.activeSelf ? "" : " [꺼짐]").Append(" :");
                                    foreach (var c in t.GetComponents<Component>()) sbp.Append(' ').Append(c == null ? "null" : c.GetType().Name + (c is Behaviour bh && !bh.enabled ? "(끔)" : ""));
                                    sbp.Append('\n');
                                    for (int i = 0; i < t.childCount; i++) Dump(t.GetChild(i), depth + 1);
                                }
                                Dump(go.transform, 1);
                            }
                        System.IO.File.WriteAllText(System.IO.Path.Combine(modDir, "prefabtree.txt"), sbp.ToString());
                        Log("[프리팹 나무] " + sbp.Length + "자");
                        return true;
                    }
                case "decotree": Log("[장식 나무] " + DecoTree.Run(System.IO.Path.Combine(modDir, "decotree-" + arg + ".txt")) + " | 덜 복제 " + DecoTrim.Made + " 채움 " + DecoTrim.Filled + " 이유 " + (DecoTrim.Why ?? "-")); return true;
                case "floortree": Log("[타일 나무] " + DecoTree.Run(System.IO.Path.Combine(modDir, "floortree-" + arg + ".txt"), true)); return true;
                case "toplanet": Log("[장식 종류] " + DecoTree.ToPlanet(int.Parse(arg))); return true;
                case "openhere":   // 사용자가 편집기에서 맵을 여는 길(OpenLevelCo) 그대로: 편집기 장면을 다시 부르지 않는다
                    if (openPhase == 0)
                    {
                        if (ed == null || ed.playMode) throw new Exception("편집 상태가 아님");
                        AccessTools.FieldRefAccess<scnEditor, bool>("_unsavedChanges")(ed) = false;   // 저장할지 묻는 창을 띄우지 않게(시험으로 고친 것은 버린다)
                        long oh = System.Diagnostics.Stopwatch.GetTimestamp(); openPhase = 9; waitSec = now;
                        ed.StartCoroutine((System.Collections.IEnumerator)AccessTools.Method(typeof(scnEditor), "OpenLevelCo").Invoke(ed, new object[] { arg }));
                        Log(string.Format("[여기서 열기] 첫 부름 {0:F0}ms", (System.Diagnostics.Stopwatch.GetTimestamp() - oh) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
                        return false;
                    }
                    if (loadingField != null && (bool)loadingField.GetValue(ed)) return false;
                    if (now - waitSec < 1f || !SamePath(ADOBase.levelPath, arg)) return false;
                    openPhase = 0; return true;
                case "rebuilddeco":   // 되돌리기·장식 빼기 때처럼 장식을 모두 지우고 다시 만든다
                    { var rw = System.Diagnostics.Stopwatch.StartNew(); ed.UpdateDecorationObjects(); Log(string.Format("[장식 다시] {0:F0}ms", rw.Elapsed.TotalMilliseconds)); return true; }
                case "gcbegin":   // 점진적 GC 한 바퀴를 시작만 시킨다(편집 중 자동으로 시작된 것 흉내)
                    { var gm = UnityEngine.Scripting.GarbageCollector.GCMode; bool on = UnityEngine.Scripting.GarbageCollector.CollectIncremental(1000000); Log("[GC 시작] 방식 " + gm + " 남음 " + on + " 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB"); return true; }
                case "tilekeep":   // 재생 때 안 바뀐 타일 그대로 쓰기: on|off|state|dump <이름>(다음 재생에서 모든 타일 찍기)|diff <가> <나>
                {
                    var q = arg.Split(' ');
                    if (q[0] == "on" || q[0] == "off") TileKeep.Enabled = q[0] == "on"; else if (q[0] == "dump") TileKeep.DumpAs = q[1]; else if (q[0] == "take") TileKeep.Take(q[1]); else if (q[0] == "edit") TileKeep.EditOn = q[1] == "on"; else if (q[0] == "zero") { Log("[타일 0] " + arg + TileKeep.Zero()); return true; } else if (q[0] == "stop") TileKeep.StopOn = q[1] == "on";
                    else if (q[0] == "diff") { Log("[타일 대조] " + TileKeep.Diff(q[1], q[2])); return true; }
                    Log("[타일 그대로] " + TileKeep.State()); return true;
                }
                case "tileahead": { TileAhead.Enabled = arg.Trim() != "off"; Log("[타일 앞당겨 부르기] " + TileAhead.State()); return true; }
#if AUTOTEST
                case "decostay":   // 편집에서 장식 다시 만들지 않기: on|off|full(다음 한 번은 원래대로)|bend|unbend|sig <이름>|cmp <가> <나>|drop
                {
                    var q = arg.Trim().Split(' '); string r = null;
                    if (q[0] == "on" || q[0] == "off") ExitFix.StayOn = q[0] == "on"; else if (q[0] == "full") ExitFix.StayFull = true; else if (q[0] == "bend" || q[0] == "unbend") ExitFix.StayBend = q[0] == "bend"; else if (q[0] == "sig") r = "찍음 " + ExitFix.StaySig(q[1]); else if (q[0] == "cmp") r = "대조 " + ExitFix.StayCompare(q[1], q[2]); else if (q[0] == "colors") r = "색 " + ExitFix.StayColors(q[1]);
                    Log("[장식 남기기] " + (r ?? ExitFix.StayState())); return true;
                }
                case "undoshare": { var v = arg.Trim(); if (v == "on" || v == "off") UndoShare.Enabled = v == "on"; else if (v == "verify" || v == "verify off") UndoShare.Verify = v == "verify"; else if (v == "bend" || v == "unbend") UndoShare.Bend = v == "bend"; Log("[편집 되돌리기] " + UndoShare.State()); return true; }
                case "undo": case "redo":
                { var uw = System.Diagnostics.Stopwatch.StartNew(); int un = scnEditor.instance.undoStates.Count, rn = scnEditor.instance.redoStates.Count; scnEditor.instance.UndoOrRedo(cmd == "redo"); Log(string.Format("[되돌리기] {0} {1:F1}ms, 남은 {2}/{3} -> {4}/{5}", cmd, uw.Elapsed.TotalMilliseconds, un, rn, scnEditor.instance.undoStates.Count, scnEditor.instance.redoStates.Count)); return true; }
                case "remake": { var uw = System.Diagnostics.Stopwatch.StartNew(); scnEditor.instance.RemakePath(); Log(string.Format("[다시 놓기] {0:F1}ms {1}", uw.Elapsed.TotalMilliseconds, TileKeep.State())); return true; }
                case "levelhash": Log("[맵 내용] " + arg.Trim() + " " + UndoShare.LevelHash()); return true;
                case "tiletype": Log("[타일 치기] " + ExitFix.StayType(arg.Trim())); return true;   // tiletype <타일, 음수면 뒤에서> [각도]: 각도가 없으면 그 뒤 타일을 지운다
#endif
                case "preplean": { var v = arg.Trim(); if (v == "edit") { Log("[재생 준비 덜기] 고침: " + PrepLean.Edit()); return true; } if (v.StartsWith("rec ")) { PrepLean.Folder = modDir; PrepLean.RecordAs = v.Substring(4).Trim(); return true; } if (v == "bend" || v == "unbend") { PrepLean.Bend = v == "bend"; PrepLean.Forget(); return true; } if (v == "verify" || v == "verify off") { FfxReuse.ListVerify = v == "verify"; return true; } if (v == "on" || v == "off") { bool b = v == "on"; PrepLean.Enabled = PrepLean.AheadOn = PrepLean.IconOn = FfxReuse.TrackLean = FfxReuse.ListsOn = FfxReuse.AdvSplit = b; } Log("[재생 준비 덜기] " + PrepLean.State() + " | 등장 효과 빠르게 " + FfxReuse.TrackQuick + " 목록 기억 " + FfxReuse.ListHits + " 나눠 붙인 고급 필터 " + FfxReuse.AdvSplit); return true; }
                case "advkeep": Log("[고급 필터 남기기] " + (arg.Trim() == "bend" || arg.Trim() == "unbend" ? "망가뜨림 " + (FfxReuse.AdvBend = arg.Trim() == "bend") : FfxReuse.SetKeepAdv(arg.Trim() != "off"))); return true;
                case "advstate": Log("[고급 필터 기록] " + arg + " " + FfxReuse.AdvState()); return true;
                case "tilesheet":   // 타일 재질 쓰기 모으기: on|off|verify|verify off|bend|unbend|state
                    if (arg == "on" || arg == "off") TileSheet.Enabled = arg == "on"; else if (arg == "verify") { TileSheet.Checks(); TileSheet.Verify = true; } else if (arg == "verify off") TileSheet.Verify = false; else if (arg == "bend" || arg == "unbend") TileSheet.Bend = arg == "bend";
                    Log("[타일 재질 묶음] " + TileSheet.State() + (arg == "check" ? " | " + TileSheet.Checks() : "") + (arg == "by" ? " | 다른 자리" + TileSheet.By() : "")); return true;
                case "shapeverify": Log("[모양 대조] " + (arg == "fresh" ? ShapeReuse.Fresh() : ShapeReuse.Verify(arg == "bend"))); return true;
                case "meshcache": Log("[메시 표] " + FloorMesh.cache.Count + "개, 전체 메시 " + Resources.FindObjectsOfTypeAll<Mesh>().Length + " | " + arg); return true;
                case "ownlean": if (arg == "on" || arg == "off") Own.Lean = arg == "on"; Log("[우리 관리 일] " + Own.State() + " | 마지막 그림 " + FinalView.State() + " | 배경 " + BgCamSkip.LeanState() + ", 마지막 그림 대조 " + FinalView.Checked + " 다름 " + FinalView.Wrong + ", 배경 바로 그림 " + BgCamSkip.Drawn); return true;
                case "matcount": Log("[재질 수] " + Resources.FindObjectsOfTypeAll<Material>().Length + " | 섞기 재질 지움 " + LeakGuard.BlendMaterialsFreed + " 그림 재질 지움 " + LeakGuard.SpriteMaterialsFreed); return true;
                case "bakecount": Log("[처음 값 기록] " + (GpuDecoPlayer.RuntimeInitialized ? DecoBake.InitialCount.ToString() : "없음") + " | 그림 건너뜀 " + ImagePrefetch.LoadedSkipped + " | VRAM 게임 " + SystemMonitor.VramGameMB.ToString("F0") + "MB 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB"); return true;
                case "fpahead": Log("[지문] " + LoadFix.AheadCheck() + " | 층 " + BgCamSkip.LayerSame + "/" + BgCamSkip.LayerDiff); return true;
                case "jsonscale": Log("[JSON 시험]" + JsonBench.Run(ADOBase.levelPath, arg.Trim() == "one", arg.Trim() == "verify")); return true;
                case "texput": Log("[그림 넣기] " + TexPut.State()); return true;
                case "fonttest": Log("[글꼴 대조] " + FontFeat.TestAll(string.IsNullOrEmpty(arg) ? 3000 : int.Parse(arg))); return true;
                case "fontstate": Log("[글꼴 상태] 켬 " + FontFeat.Enabled + " 받은 글자 " + FontFeat.Served + " 글꼴 " + FontFeat.Fonts + " 읽기 " + FontFeat.LoadMs.ToString("F1") + "ms 맡긴 조회 " + FontFeat.Passed + "번 " + FontFeat.PassMs.ToString("F1") + "ms(최대 " + FontFeat.PassMax.ToString("F1") + ") 버리기 " + FontFeat.RestMs.ToString("F1") + "ms 대조 " + FontFeat.Checked + " 다름 " + FontFeat.Wrong); return true;
                case "keepedit": Log("[편집 흉내] " + FfxReuse.EditSome(int.Parse(arg))); return true;
                case "keepstate": Log("[풀어 둔 값] " + FfxReuse.KeepState()); return true;
                case "trackshift":   // 편집기에서 타일 위치 이벤트를 하나 더하기(이벤트 더하기와 같은 길): trackshift <타일> <x,y>
                {
                    var q = arg.Split(' '); var edi = scnEditor.instance; var ic = System.Globalization.CultureInfo.InvariantCulture; var xy = q[1].Split(',');
                    var e = new ADOFAI.LevelEvent(int.Parse(q[0]), ADOFAI.LevelEventType.PositionTrack); e["positionOffset"] = new UnityEngine.Vector2(float.Parse(xy[0], ic), float.Parse(xy[1], ic)); e.disabled["positionOffset"] = false;
                    ADOBase.customLevel.levelData.levelEvents.Add(e); edi.ApplyEventsToFloors();
                    AccessTools.FieldRefAccess<scnEditor, bool>("_unsavedChanges")(edi) = true;
                    Log("[타일 밀기] " + arg + " 마지막 타일 자리 " + ADOBase.lm.listFloors[ADOBase.lm.listFloors.Count - 1].transform.position.ToString("F2")); return true;
                }
                case "rewhy": Log("[다시 적은 까닭] " + DecoBake.ReWhy()); return true;
                case "decoset":   // 편집기에서 장식 설정 고치기(속성 칸을 고친 것과 같은 길): decoset <속성> <값|+x,y> <시작> <건너뛰기> <개수>
                {
                    var q = arg.Split(' '); var edi = scnEditor.instance; var evs = ADOBase.customLevel.levelData.decorations; int done = 0, from = int.Parse(q[2]), step = int.Parse(q[3]), most = int.Parse(q[4]);
                    for (int i = from; i < evs.Count && done < most; i += step)
                    {
                        var e = evs[i]; if (!e.active || !e.TryGet<object>(q[0], out var old) || old == null) continue;
                        object v; var t = old.GetType(); var ic = System.Globalization.CultureInfo.InvariantCulture;
                        if (t.IsEnum) v = Enum.Parse(t, q[1]); else if (old is UnityEngine.Vector2 o2) { bool add = q[1][0] == '+'; var xy = q[1].TrimStart('+').Split(','); v = new UnityEngine.Vector2(float.Parse(xy[0], ic), float.Parse(xy[1], ic)) + (add ? o2 : UnityEngine.Vector2.zero); }
                        else if (q[1] == "next") { v = evs[(i + step) % evs.Count].TryGet<object>(q[0], out var nx) ? nx : old; }
                        else v = Convert.ChangeType(q[1], t, ic);
                        e[q[0]] = v; edi.UpdateDecorationObject(e); done++;
                    }
                    AccessTools.FieldRefAccess<scnEditor, bool>("_unsavedChanges")(edi) = true;   // 진짜 편집은 저장 안 됨 표시를 켠다
                    Log("[장식 고치기] " + q[0] + " = " + q[1] + ": " + done + "개, 새로 적은 처음 상태 누적 " + DecoBake.ReRecorded + "개"); return true;
                }
#endif
                case "tilesig": Log("[타일 상태 기록] "+TileSig.Run(modDir,arg)); Log("[색 바꾸기 미루기] "+RecolorDefer.State); return true;
                case "matstate": Log("[재질 만들기] "+MatProbe.State); return true;
                case "psdump": Log("[파티클 목록] "+ParticleDump.Run(arg.Length>0?int.Parse(arg):8)); return true;
                case "floordiag":
                {
                    var fls = ADOBase.lm == null ? null : ADOBase.lm.listFloors;
                    if (fls == null) { Log("[타일 진단] 목록 없음"); return true; }
                    int n = 0, scriptOn = 0, rootOn = 0, glowNull = 0, glowOn = 0, glowActive = 0, glowAlpha0 = 0, glowVisible = 0;
                    foreach (var f in fls)
                    {
                        if (f == null) continue; n++;
                        if (f.enabled) scriptOn++;
                        var rr = f.floorRenderer != null ? f.floorRenderer.renderer : null;
                        if (rr != null && rr.enabled) rootOn++;
                        var g = f.topGlow;
                        if (g == null) { glowNull++; continue; }
                        if (g.enabled) glowOn++;
                        if (g.gameObject.activeInHierarchy) glowActive++;
                        if (g.enabled && g.gameObject.activeInHierarchy && g.color.a <= 0f) glowAlpha0++;
                        if (g.isVisible) glowVisible++;
                    }
                    Log("[타일 진단] 타일 " + n + " 스크립트 켜짐 " + scriptOn + " 본체 렌더러 켜짐 " + rootOn + " | 발광(topGlow) 없음 " + glowNull + " 켜짐 " + glowOn + " 활성 " + glowActive + " 켜짐인데 알파0 " + glowAlpha0 + " 보임 " + glowVisible);
                    return true;
                }
                case "decosig": Log("[장식 상태 기록] "+DecoSig.Run(modDir,arg)+" | "+LazySprite.State); return true;
                case "hiddensynergy": Log("[hiddensynergy] " + HiddenDecoSynergy.Command(arg)); return true;
                case "onupdate":
                    if (arg == "begin") { Array.Copy(Main.TickCost, onUpd0, Main.TickCost.Length); onUpdTotal0 = Main.UpdateTicks; onUpdFrame = Time.frameCount; return true; }
                    {
                        double tms = 1000.0 / System.Diagnostics.Stopwatch.Frequency; int pf = Math.Max(1, Time.frameCount - onUpdFrame);
                        var sbo = new System.Text.StringBuilder("[onupdate] frames=" + pf + " total_ms=" + ((Main.UpdateTicks - onUpdTotal0) * tms / pf).ToString("F3") + " |");
                        for (int k = 0; k < Main.TickCost.Length; k++) { double v = (Main.TickCost[k] - onUpd0[k]) * tms / pf; if (v >= 0.005) sbo.Append(' ').Append(k < Main.TickName.Length ? Main.TickName[k] : k.ToString()).Append(' ').Append(v.ToString("F3")); }
                        Log(sbo.ToString()); return true;
                    }
                case "monosyms":
                    {
                        var paths=System.Text.RegularExpressions.Regex.Matches(arg,@"(?:""(?<path>[^""]+)""|(?<path>\S+))");
                        if(paths.Count!=2)throw new Exception("monosyms <주소파일> <출력파일> (공백 경로는 큰따옴표)");
                        var ap=new[]{paths[0].Groups["path"].Value,paths[1].Groups["path"].Value};
                        if (gamePhase == 0) { gamePhase = 1; openStartedAt = now; }
                        string msg;
                        if (!MonoDump.Syms(ap[0], ap[1], now - openStartedAt, out msg)) return false;
                        gamePhase = 0; Log("[monosyms] " + msg); return true;
                    }
                case "monodump": Log("[monodump] " + MonoDump.Run(arg.Length > 0 ? arg : Path.Combine(modDir, "monodump.txt"))); return true;
                case "modwatch":
                    if (arg == "on") { ModWatch.Install(); modWatchFrame = Time.frameCount; Log("[modwatch] on"); }
                    else { Log("[modwatch] " + ModWatch.Snapshot(Time.frameCount - modWatchFrame)); modWatchFrame = Time.frameCount; }
                    return true;
                case "fuse": Log("[합치기 연구] " + (arg == "begin" ? FuseProbe.Begin() : FuseProbe.End())); return true;
                case "decobatch": Log("[장식 일괄] " + (arg.StartsWith("shadow") ? DecoBatchShadow.Command(arg) : DecoAnim.BatchCommand(arg))); return true;
                case "phasereport": PhaseWatch.ReportSong(); return true;
#if AUTOTEST
                case "slowfx": Log(EffectScan.SlowFxCommand(arg)); return true;
                case "cameraframeprobe": Log(ManagedCameraTrace.Command(arg)); return true;
#endif
#if AUTOTEST
                case "phasewindow": Log(PhaseWatch.ResearchWindow(arg)); return true;
                case "prepdigest": DecoBake.PrepDigestReport(); return true;   // GPU 장식 준비 결과 지문(고치기 전·후 DLL 비교)
                case "hashcheck": Log("[hashcheck] " + ImageOffloadHash.Check()); return true;
                case "cachelist": PersistentBlobCache.UseList = arg != "off"; Log("[cachelist] 목록 쓰기 " + PersistentBlobCache.UseList); return true;
                case "jitnames": Log("[jitnames] " + ProfSamp.Names(arg)); return true;
                case "decosamp": if (arg == "begin") { DecoAnim.SampReset(); DecoAnim.SampOn = true; Log("[decosamp] 시작"); } else { DecoAnim.SampOn = false; Log("[decosamp] " + DecoAnim.SampReport()); } return true;
                case "profsamp": { int la = arg.IndexOf(" as=", StringComparison.Ordinal); ProfSamp.Label = la < 0 ? "" : "-" + arg.Substring(la + 4).Trim(); } Log("[profsamp] " + (arg.StartsWith("begin") ? ProfSamp.Begin(arg.Substring(5)) : ProfSamp.End(arg.Contains("frames") ? modDir : null))); return true;
                case "iolog": Log("[iolog] " + JitLog.Files(arg, modDir)); return true;
                case "jitlog": Log("[jitlog] " + JitLog.Run(arg, modDir)); return true;
                case "dropscan":
                    if (arg != "begin" && arg != "end") throw new ArgumentException("dropscan begin|end");
                    Log("[dropscan] " + (arg == "begin" ? DropScan.Begin() : DropScan.End(modDir))); return true;
                case "sysmon": Log("[sysmon] " + SystemMonitor.TestCommand(arg, modDir)); return true;
                case "stylebench": Log("[stylebench] " + FloorIds.Bench()); return true;
                case "cleartest": Log("[cleartest] " + ClearCheck.Verify()); return true;
                case "shaketest": Log("[shaketest] " + ShakeFast.Verify()); return true;
                case "floatsem": Log("[floatsem] " + FloatSem.Run()); return true;
                case "hitsound": Log("[히트음 예약 묶기] " + HitSoundBatch.Command(arg)); return true;
                case "audiotap": Log("[audiotap] " + AudioTap.Command(arg)); return true;
                case "audioplaying":
                    {
                        // 재생 중인 AudioSource 목록(곡 제외) - 죽은 뒤에도 히트음이 남는지 보는 진단 (AUTOTEST 전용)
                        var sb = new System.Text.StringBuilder(); int n = 0, total = 0;
                        var song = scrConductor.instance != null ? scrConductor.instance.song : null;
                        foreach (var a in UnityEngine.Object.FindObjectsOfType<AudioSource>())
                        {
                            if (a == null || !a.isPlaying) continue; total++;
                            if (a == song) continue;
                            n++; if (n > 30) continue;
                            string path = a.gameObject.name; var t = a.transform.parent; int d = 0; while (t != null && d++ < 3) { path = t.name + "/" + path; t = t.parent; }
                            sb.Append((char)10).Append("   ").Append(path).Append(" clip=").Append(a.clip != null ? a.clip.name : "null").Append(" t=").Append(a.time.ToString("F2")).Append("/").Append(a.clip != null ? a.clip.length.ToString("F2") : "?")
                              .Append(" vol=").Append(a.volume.ToString("F2")).Append(" mixer=").Append(a.outputAudioMixerGroup != null ? a.outputAudioMixerGroup.name : "none");
                        }
                        Log("[audioplaying] 재생 중 " + total + "개(곡 제외 " + n + "개) state=" + (ADOBase.controller != null ? ADOBase.controller.state.ToString() : "?") + " songpos=" + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F2") : "?") + sb);
                        return true;
                    }
                case "decoablate":
                    { int m = 0; foreach (var k in arg.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)) m |= 1 << int.Parse(k); DecoAnim.AblateMask = m; Log("[ablate] 건너뛸 키 비트마스크 " + m + " (" + arg + ") — 측정 전용, 화면이 달라진다"); }
                    return true;
#endif
                case "cpubreak": Log("[CPU 분해] " + (arg == "on" ? CpuBreak.On() : arg == "begin" ? CpuBreak.Begin() : CpuBreak.End())); return true;
                case "rtsize": { var q = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); if (q.Length >= 2) { LowEnd.DiagRtW = int.Parse(q[0]); LowEnd.DiagRtH = int.Parse(q[1]); } else { LowEnd.DiagRtW = LowEnd.DiagRtH = 0; } Log("[rtsize] " + LowEnd.DiagRtW + "x" + LowEnd.DiagRtH + " (창 " + Screen.width + "x" + Screen.height + ")"); return true; }
                case "hitboxq": if (arg.Trim() == "verify") HitboxQuery.Verify = true; Log("[hitboxq] skipped_empty_list=" + HitboxQuery.Skipped + " skipped_inactive=" + HitboxQuery.SkippedInactive + " queried=" + HitboxQuery.Queried + " verify=" + HitboxQuery.Verify + " checks=" + HitboxQuery.VerifyChecks + " mismatch=" + HitboxQuery.VerifyMismatch + " why_nulllist=" + HitboxQuery.WhyNullList + " big=" + HitboxQuery.WhyBig + " nulldeco=" + HitboxQuery.WhyNullDeco + " active=" + HitboxQuery.WhyActive + " last=" + HitboxQuery.LastActive + " hbcount=" + Dormancy.HitboxCount + " dorm=" + Dormancy.Enabled + " listener_skipped=" + HitboxQuery.ListenerSkipped); return true;
                case "audiooff": Log("[audiooff] " + EngineCensus.AudioOff(arg)); return true;
                case "enginecensus": Log("[enginecensus] " + EngineCensus.Run()); return true;
                case "camcensus": Log("[camcensus] " + CamCensus.Run(arg)); return true;
                case "camoff": Log("[camoff] " + CamCensus.Off(arg)); return true;
                case "finalview":   // on|off|force|unforce|bend|unbend: 마지막 카메라 대신 사각형만
                    if (arg == "on") FinalView.Enabled = true; else if (arg == "off") FinalView.Enabled = false; else if (arg == "force") FinalView.Force = true; else if (arg == "unforce") FinalView.Force = false; else if (arg == "bend" || arg == "unbend") { FinalView.Bend = arg == "bend"; FinalView.Rebuild(); }
                    if (arg == "order" || arg == "orderoff") { Log("[finalview] " + FinalView.Order(arg == "order")); return true; }
                    Log("[finalview] " + FinalView.State()); return true;
                case "tagcheck": Log("[묶음 자리] 대조 " + ObjFloorBatch.TagChecks + " 묶음 " + ObjFloorBatch.TagHits + " 다름 " + ObjFloorBatch.TagWrong); return true;
                case "bgcam":
                    // bgcam on|off|state: 배경 카메라 건너뛰기 켜고 끄기(설정은 안 바꿈)
                    if (arg == "on") BgCamSkip.SetEnabled(true); else if (arg == "off") BgCamSkip.SetEnabled(false);
                    else if (arg == "wide") BgCamSkip.WideHook = true; else if (arg == "narrow") BgCamSkip.WideHook = false; else if (arg == "uniform") BgCamSkip.UniformFilters = true; else if (arg == "nouniform") BgCamSkip.UniformFilters = false;
                    if (arg == "verify") BgCamSkip.LeanVerify = true; if (BgCamSkip.LeanVerify) Log("[bgcam] " + BgCamSkip.LeanState());
                    if (arg == "count") BgCamSkip.Counting = true; Log("[bgcam] " + BgCamSkip.State()); return true;
                case "togglepause":
                    {
                        // 게임 자체 일시정지(Esc 와 같은 함수). 다시 부르면 재개(카운트다운은 게임이 한다).
                        var c = scrController.instance;
                        var r = HarmonyLib.AccessTools.Method(typeof(scrController), "TogglePauseGame").Invoke(c, null);
                        Log("[togglepause] result=" + r + " paused=" + c.paused + " song=" + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F2") : "-"));
                        return true;
                    }
                case "clock":
                    // clock <이름>: 실제 시각(ETW 기록과 맞추기용)과 곡 위치
                    Log("[clock] " + arg + " " + DateTime.Now.ToString("HH:mm:ss.fff") + " song=" + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F2") : "-") + " frame=" + Time.frameCount);
                    return true;
                case "heapmark":
                    {
                        // 곡 중에는 GC 가 멈춰 있어 힙 증가 = 할당량. 두 번 찍으면 초당 할당이 나온다.
                        long h = GC.GetTotalMemory(false); float t = Time.realtimeSinceStartup; int f = Time.frameCount;
                        string rate = heapMarkT > 0 ? " rate=" + ((h - heapMarkH) / 1048576.0 / (t - heapMarkT)).ToString("F2") + "MB/s perFrame=" + ((h - heapMarkH) / (double)Math.Max(1, f - heapMarkF)).ToString("F0") + "B gcs=" + (GC.CollectionCount(0) - heapMarkGc) : "";
                        Log("[heapmark] heap=" + (h >> 20) + "MB" + rate);
                        heapMarkH = h; heapMarkT = t; heapMarkF = f; heapMarkGc = GC.CollectionCount(0);
                        return true;
                    }
                case "meterinfo": Log("[meterinfo] " + EngineCensus.MeterInfo()); return true;
                case "meternap": if (arg == "on" || arg == "off") { HitMeterNap.Enabled = arg == "on"; if (arg == "off") HitMeterNap.WakeAll(); } else if (arg == "verify") HitMeterNap.Verify = true; else if (arg == "verify off") HitMeterNap.Verify = false; else if (arg == "bend") HitMeterNap.Bend = true; else if (arg == "unbend") HitMeterNap.Bend = false; Log("[눈금 묶음] " + HitMeterNap.State()); return true;
                case "meternoalpha": HitMeterFade.ProbeNoAlpha = arg.Trim() == "on"; Log("[meternoalpha] " + HitMeterFade.ProbeNoAlpha); return true;
                case "meteralpha": Log("[meteralpha] " + HitMeterShaderAlpha.Command(arg)); return true;
                case "alphaprobe": Log("[alphaprobe] " + HitMeterAlphaProbe.Run()); return true;
                case "overlayskip": Log("[overlayskip] skipped=" + PerfOverlay.RedrawSkipped + " cap=" + Main.Config.OverlayRedrawCap); return true;
                case "metershow": Log("[metershow] " + EngineCensus.MeterShow()); return true;
                case "hierstate": Log("[hierstate] " + HierFit.State() + " | 떼기 " + DecoDetach.State()); return true;
                case "hierfit": Log("[hierfit] " + EngineCensus.HierFit(arg != "off")); return true;
                case "hiercensus": Log("[hiercensus] " + EngineCensus.Hierarchies()); return true;
                case "floorapart": Log("[floorapart] " + BigLevel.Apart(arg.Trim())); return true;
                case "mouse": Log("[mouse] " + Mouse(ed, arg.Trim())); return true;
                case "cachewriter": if (arg == "on" || arg == "off") CacheWriter.On = arg == "on"; Log("[cachewriter] 켬 " + CacheWriter.On + ", " + CacheWriter.State()); return true;
                case "pixelpool": if (arg == "on" || arg == "off") PixelPool.On = arg == "on"; Log("[pixelpool] 켬 " + PixelPool.On + ", " + PixelPool.State()); return true;
                case "pngrows": if (arg == "on" || arg == "off") PngDecoder.Rows = arg == "on"; else if (arg.StartsWith("verify")) PngDecoder.RowsVerify = arg.EndsWith("on"); Log("[pngrows] 켬 " + PngDecoder.Rows + " 대조 " + PngDecoder.RowsVerify + " " + PngDecoder.RowsChecked + "장 다름 " + PngDecoder.RowsDiffer); return true;
                case "maskrest": Log("[쉬는 마스크] " + SpriteMaskRest.Command(arg.Trim())); return true;
#if AUTOTEST
                case "drawwho": DrawWho.Run(arg); return true;
                case "decomeshmat": Log("[메시 재질] " + DecoMeshMat.Command()); return true;
#endif
                case "barcut": Log("[띠 아래] " + BarCut.Command(arg.Trim())); return true;
                case "filterrest": Log("[쉬는 필터] " + FilterRest.Command(arg.Trim())); return true;
                case "filterfuse": Log("[필터 잇기] " + FilterFuse.Command(arg.Trim())); return true;
                case "filterlean": Log("[필터 줄이기] " + FilterLean.Command(arg.Trim())); return true;
                case "blurlean": Log("[움직임 흐림] " + BlurLean.Command(arg.Trim())); return true;
                case "matcensus": Log("[matcensus] " + EngineCensus.VisibleMaterials()); return true;
                case "behcensus": Log("[behcensus] " + EngineCensus.BehaviourCensus()); return true;
                case "canvaslist": Log("[canvaslist] " + EngineCensus.CanvasList()); return true;
                case "canvasoff": Log("[canvasoff] " + EngineCensus.CanvasOff(arg)); return true;
                case "canvasmove": Log("[canvasmove] " + EngineCensus.CanvasMove(arg)); return true;
#if AUTOTEST
                case "vramtrace": Log("[vramtrace]" + SystemMonitor.TraceDump()); return true;
#endif
                case "vram": Log(string.Format("[vram] total={0:F0}MB gameDedicated={1:F0}MB gameShared={2:F0}MB frame={3} realtime={4:F3} screen={5}x{6} song={7:F2}", SystemMonitor.VramUsedMB, SystemMonitor.VramGameMB, SystemMonitor.SharedGameMB, Time.frameCount, Time.realtimeSinceStartupAsDouble, Screen.width, Screen.height, scrConductor.instance != null ? scrConductor.instance.songposition_minusi : 0)); return true;
                case "texwarm":   // 보이는 장식 텍스처를 작은 RT 로 Blit(진단: VRAM 밖 텍스처가 다시 올라오는지). arg: blit|copy
                    {
                        var seen = new HashSet<Texture>(); var sw = System.Diagnostics.Stopwatch.StartNew();
                        var tiny = RenderTexture.GetTemporary(4, 4, 0, RenderTextureFormat.ARGB32);
                        var prev = RenderTexture.active; int n = 0; long px = 0;
                        foreach (var sr in UnityEngine.Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        {
                            if (!sr || !sr.isVisible || !sr.sprite || !sr.sprite.texture) continue;
                            var t = sr.sprite.texture; if (!seen.Add(t)) continue;
                            if (arg.Trim() == "copy") Graphics.CopyTexture(t, 0, 0, 0, 0, Math.Min(4, t.width), Math.Min(4, t.height), tiny, 0, 0, 0, 0);
                            else Graphics.Blit(t, tiny);
                            n++; px += (long)t.width * t.height;
                        }
                        RenderTexture.active = prev; RenderTexture.ReleaseTemporary(tiny);
                        Log("[texwarm] " + arg.Trim() + " textures=" + n + " Mpx=" + (px / 1000000) + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1"));
                        return true;
                    }
                case "vrampoke":   // 진단: <MB> 만큼 2048x2048 RT 를 만들어 지우고(실제 할당) 바로 놓는다
                    {
                        int mb = int.Parse(arg.Trim()); var list = new List<RenderTexture>(); var sw = System.Diagnostics.Stopwatch.StartNew();
                        var prev = RenderTexture.active;
                        for (int done = 0; done < mb; done += 16)
                        {
                            var rt = new RenderTexture(2048, 2048, 0, RenderTextureFormat.ARGB32); rt.Create();
                            RenderTexture.active = rt; GL.Clear(false, true, Color.clear); list.Add(rt);
                        }
                        RenderTexture.active = prev;
                        foreach (var rt in list) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                        Log("[vrampoke] MB=" + mb + " rts=" + list.Count + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1"));
                        return true;
                    }
                case "mpbtex":   // 진단: 보이는 장식 스프라이트에 같은 텍스처를 MPB 로 지정(묶어 그리기 빠짐). on [all]|off
                    {
                        var q = arg.Trim().Split(' ');
                        if (q[0] == "off")
                        {
                            int r0 = 0; foreach (var sr in mpbTexSet) if (sr) { sr.SetPropertyBlock(null); r0++; }
                            mpbTexSet.Clear(); Log("[mpbtex] off restored=" + r0); return true;
                        }
                        bool all = q.Length > 1 && q[1] == "all"; int n = 0, skipped = 0; var mpb = new MaterialPropertyBlock();
                        foreach (var sr in UnityEngine.Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        {
                            if (!sr || !sr.sprite || !sr.sprite.texture || (!all && !sr.isVisible) || !GpuCensus.IsDecoration(sr)) continue;
                            if (sr.HasPropertyBlock())
                            {
                                if (q[0] != "add") { skipped++; continue; }
                                sr.GetPropertyBlock(mpb);
                                bool had = mpb.HasTexture("_MainTex"); var old = had ? mpb.GetTexture("_MainTex") : null;
                                if (n < 40) Log("[mpbtex] item tex=" + sr.sprite.texture.name + " " + sr.sprite.texture.width + "x" + sr.sprite.texture.height
                                    + " mpbHasMain=" + had + (had ? " mpbMain=" + (old ? old.name + " " + old.width + "x" + old.height + " same=" + (old == sr.sprite.texture) : "null") : "")
                                    + " keys=" + (sr.sharedMaterial ? string.Join("+", sr.sharedMaterial.shaderKeywords) : "-"));
                                mpb.SetTexture("_MainTex", sr.sprite.texture); sr.SetPropertyBlock(mpb); n++;
                                continue;
                            }
                            mpb.Clear(); mpb.SetTexture("_MainTex", sr.sprite.texture); sr.SetPropertyBlock(mpb); mpbTexSet.Add(sr); n++;
                        }
                        Log("[mpbtex] on set=" + n + " skipped_has_mpb=" + skipped); return true;
                    }
                case "texswap":   // 진단: 보이는 장식 텍스처를 GPU 로 바이트 그대로 복사한 새 텍스처로 바꿔 끼움(on) / 원래로(off)
                    {
                        var mpb = new MaterialPropertyBlock();
                        if (arg.Trim() == "free")
                        {
                            int d1 = 0; foreach (var c in texCopies.Values) if (c) { UnityEngine.Object.Destroy(c); d1++; }
                            texCopies.Clear(); Log("[texswap] free destroyed=" + d1); return true;
                        }
                        if (arg.Trim() == "off" || arg.Trim() == "offkeep")
                        {
                            int r0 = 0;
                            foreach (var kv in texSwapped) if (kv.Key) { kv.Key.GetPropertyBlock(mpb); mpb.SetTexture("_MainTex", kv.Value); kv.Key.SetPropertyBlock(mpb); r0++; }
                            texSwapped.Clear();
                            if (arg.Trim() == "offkeep") { Log("[texswap] offkeep restored=" + r0 + " copies_kept=" + texCopies.Count); return true; }
                            int d0 = 0; foreach (var c in texCopies.Values) if (c) { UnityEngine.Object.Destroy(c); d0++; }
                            texCopies.Clear(); Log("[texswap] off restored=" + r0 + " destroyed=" + d0); return true;
                        }
                        int n = 0, made = 0, bad = 0; long px = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
                        foreach (var sr in UnityEngine.Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        {
                            if (!sr || !sr.isVisible || !sr.sprite || !(sr.sprite.texture is Texture2D t) || !GpuCensus.IsDecoration(sr)) continue;
                            if (!texCopies.TryGetValue(t, out var c))
                            {
                                try
                                {
                                    c = new Texture2D(t.width, t.height, t.graphicsFormat, t.mipmapCount, UnityEngine.Experimental.Rendering.TextureCreationFlags.None)
                                    { filterMode = t.filterMode, wrapModeU = t.wrapModeU, wrapModeV = t.wrapModeV, anisoLevel = t.anisoLevel, mipMapBias = t.mipMapBias, name = t.name };
                                    c.Apply(false, true);
                                    Graphics.CopyTexture(t, c); made++; px += (long)t.width * t.height;
                                }
                                catch (Exception ex) { bad++; if (bad < 4) Log("[texswap] copy fail " + t.name + " " + t.graphicsFormat + " " + ex.Message); continue; }
                                texCopies[t] = c;
                            }
                            texSwapped.Add(new KeyValuePair<SpriteRenderer, Texture>(sr, t));
                            sr.GetPropertyBlock(mpb); mpb.SetTexture("_MainTex", c); sr.SetPropertyBlock(mpb); n++;
                        }
                        Log("[texswap] on renderers=" + n + " copies=" + made + " Mpx=" + (px / 1000000) + " fail=" + bad + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1"));
                        return true;
                    }
                case "texprio":   // 진단: DXGI 축출 우선순위. visible=MAX, 나머지 장식 텍스처=MIN (arg: on|normal)
                    {
                        bool normal = arg.Trim() == "normal";
                        var vis = new HashSet<Texture>(); var all = new HashSet<Texture>();
                        foreach (var sr in UnityEngine.Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        {
                            if (!sr || !sr.sprite || !sr.sprite.texture || !GpuCensus.IsDecoration(sr)) continue;
                            all.Add(sr.sprite.texture);
                            if (sr.isVisible) vis.Add(sr.sprite.texture);
                        }
                        int hi = 0, lo = 0, fail = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); string firstErr = null;
                        foreach (var t in all)
                        {
                            uint pr = normal ? 0x78000000u : vis.Contains(t) ? 0xc8000000u : 0x28000000u;
                            int hr = DxgiPriority.Set(t.GetNativeTexturePtr(), pr);
                            if (hr != 0) { fail++; if (firstErr == null) firstErr = t.name + " hr=0x" + hr.ToString("X8"); }
                            else if (pr == 0xc8000000u) hi++; else lo++;
                        }
                        Log("[texprio] " + (normal ? "normal" : "on") + " visibleMax=" + hi + " otherSet=" + lo + " fail=" + fail + " first=" + (firstErr ?? "-") + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1"));
                        return true;
                    }
                case "vramhold":   // 진단: <MB> 만큼 Texture2D(업로드)·RT(지우기) 를 만들어 들고 있기. vramhold <MB> [tex|rt] / vramhold free
                    {
                        var q = arg.Trim().Split(' ');
                        if (q[0] == "free") { int d = 0; foreach (var o in vramHeld) if (o) { if (o is RenderTexture r1) r1.Release(); UnityEngine.Object.Destroy(o); d++; } vramHeld.Clear(); Log("[vramhold] free " + d); return true; }
                        int mb = int.Parse(q[0]); bool tex = q.Length < 2 || q[1] == "tex"; var prev = RenderTexture.active; var sw = System.Diagnostics.Stopwatch.StartNew();
                        for (int done = 0; done < mb; done += 16)
                        {
                            if (tex) { var t = new Texture2D(2048, 2048, TextureFormat.RGBA32, false); t.Apply(false, true); vramHeld.Add(t); }
                            else { var rt = new RenderTexture(2048, 2048, 0, RenderTextureFormat.ARGB32); rt.Create(); RenderTexture.active = rt; GL.Clear(false, true, Color.clear); vramHeld.Add(rt); }
                        }
                        RenderTexture.active = prev;
                        Log("[vramhold] " + (tex ? "tex" : "rt") + " MB=" + mb + " objects=" + vramHeld.Count + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1"));
                        return true;
                    }
                case "texcensus":   // 메모리에 있는 텍스처 종류별 개수·추정 크기, 이름별 상위
                    {
                        var all = Resources.FindObjectsOfTypeAll<Texture>();
                        var byType = new Dictionary<string, long[]>(); var byName = new Dictionary<string, long[]>();
                        foreach (var t in all)
                        {
                            if (!t) continue;
                            long px = (long)t.width * t.height; string ty = t.GetType().Name;
                            if (t is RenderTexture rt0) ty += rt0.useMipMap ? "(mip)" : "";
                            if (!byType.TryGetValue(ty, out var a1)) byType[ty] = a1 = new long[2];
                            a1[0]++; a1[1] += px;
                            string nm = (t.name ?? "") + " " + t.width + "x" + t.height + " " + t.GetType().Name;
                            if (!byName.TryGetValue(nm, out var a2)) byName[nm] = a2 = new long[2];
                            a2[0]++; a2[1] += px;
                        }
                        Log("[texcensus] " + string.Join(" | ", byType.OrderByDescending(kv => kv.Value[1]).Select(kv => kv.Key + " n=" + kv.Value[0] + " Mpx=" + (kv.Value[1] / 1000000)))
                            + " || top: " + string.Join(" | ", byName.OrderByDescending(kv => kv.Value[0]).Take(12).Select(kv => kv.Value[0] + "x " + kv.Key)));
                        return true;
                    }
#if AUTOTEST
                case "vanilla":   // 모드의 모든 기능·패치를 내린 기준 측정. 이 실행 끝(quit)까지 되돌리지 않는다.
                    if (Main.UninstallForBaseline()) { Vanilla = true; Log("[vanilla] mod features uninstalled"); } else throw new Exception("vanilla 거절됨: 재생 중에는 내릴 수 없다(맵을 연 뒤 재생 전에)");
                    return true;
#endif
#if AUTOTEST
                case "offload": Log(ImageOffload.Command(arg)); return true;
#if AUTOTEST
                case "loadr": Log(LoadRAudit.Command(arg)); return true;
#endif
                case "texuse":   // texuse begin | end <파일> | free <최소 창> <파일> | prio <최소 창> <파일> (스트리밍 상한 시험; free 는 그림이 달라질 수 있음)
                    {
                        var q = arg.Trim().Split(new[] { ' ' }, 2);
                        string res;
                        if (q[0] == "begin") res = TexUseProbe.Begin();
                        else if (q[0] == "end") res = TexUseProbe.End(q[1]);
                        else if (q[0] == "auto") res = TexUseProbe.Auto(q[1]);
                        else if (q[0] == "free" || q[0] == "prio")
                        {
                            var r2 = q[1].Split(new[] { ' ' }, 2); int w = int.Parse(r2[0]);
                            res = q[0] == "free" ? TexUseProbe.Free(r2[1], w) : TexUseProbe.Prio(r2[1], w);
                        }
                        else throw new Exception("texuse begin|end|free|prio|auto");
                        Log("[texuse] " + res); return true;
                    }
#endif
#if AUTOTEST
                case "texres":   // texres init | auto <초> | now : 맵 이미지·렌더 텍스처가 지금 놓인 곳(VRAM/시스템/디스크)
                    {
                        var q = arg.Trim().Split(' ');
                        string tr = q[0] == "init" ? TexUseProbe.ResidencyInit()
                            : q[0] == "auto" ? TexUseProbe.ResidencyAuto(float.Parse(q[1], System.Globalization.CultureInfo.InvariantCulture))
                            : q[0] == "now" ? TexUseProbe.ResidencyNow() : throw new Exception("texres init|auto|now");
                        Log("[texres] " + tr); return true;
                    }
#endif
                case "decofx":   // 필터(CameraFilterPack)가 켜진 장식: UpdateShader 가 매 프레임 Blit+필터를 돈다
                    {
                        var byType = new Dictionary<string, int>(); int total = 0, visible = 0, meshOn = 0; long texels = 0;
                        foreach (var vd in UnityEngine.Object.FindObjectsByType<scrVisualDecoration>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        {
                            if (!vd || vd.cfpCache == null) continue;
                            var on = vd.cfpCache.Where(c => c && c.enabled).Select(c => c.GetType().Name.Replace("CameraFilterPack_", "")).ToArray();
                            if (on.Length == 0) continue;
                            total++;
                            bool vis = vd.meshRenderer && vd.meshRenderer.enabled && vd.meshRenderer.gameObject.activeInHierarchy && vd.meshRenderer.isVisible;
                            if (vd.meshRenderer && vd.meshRenderer.gameObject.activeInHierarchy) meshOn++;
                            if (!vis) continue;
                            visible++;
                            var tex = vd.spriteRenderer && vd.spriteRenderer.sprite ? vd.spriteRenderer.sprite.texture : null;
                            if (tex) texels += (long)tex.width * tex.height;
                            string key = string.Join("+", on) + (tex ? " " + tex.width + "x" + tex.height : "");
                            byType.TryGetValue(key, out int k); byType[key] = k + 1;
                        }
                        Log("[decofx] withFilters=" + total + " meshActive=" + meshOn + " visible=" + visible + " visibleTexels=" + texels + " | "
                            + string.Join(" | ", byType.OrderByDescending(kv => kv.Value).Take(25).Select(kv => kv.Value + "x " + kv.Key)));
                        return true;
                    }
                case "camfx":   // 켜진 카메라마다 OnRenderImage 를 가진 켜진 컴포넌트(화면 필터) 목록
                    {
                        var sb = new System.Text.StringBuilder();
                        foreach (var cam in Camera.allCameras)
                        {
                            sb.Append(" | ").Append(cam.name).Append(":");
                            foreach (var mb in cam.GetComponents<MonoBehaviour>())
                            {
                                if (mb == null || !mb.enabled) continue;
                                var mi = mb.GetType().GetMethod("OnRenderImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                                if (mi != null) sb.Append(' ').Append(mb.GetType().Name);
                            }
                        }
                        Log("[camfx]" + sb); return true;
                    }
                case "floorhash":   // 모든 타일의 위치·회전·크기·불투명도 비트 해시(효과가 끝난 정지 상태 비교용)
                    {
                        var fl = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
                        if (fl == null) { Log("[floorhash] no floors"); return true; }
                        long h = 1469598103934665603L; int n = 0;
                        void Mix(float v) { h = (h ^ BitConverter.ToInt32(BitConverter.GetBytes(v), 0)) * 1099511628211L; }
                        foreach (var f in fl)
                        {
                            if (f == null) { h = (h ^ 7) * 1099511628211L; continue; }
                            var t = f.transform; var p = t.localPosition; var r = t.localRotation; var sc = t.localScale;
                            Mix(p.x); Mix(p.y); Mix(p.z); Mix(r.x); Mix(r.y); Mix(r.z); Mix(r.w); Mix(sc.x); Mix(sc.y); Mix(sc.z); Mix(f.opacity); n++;
                        }
                        Log("[floorhash] floors=" + n + " h=" + h.ToString("x16") + " flooranim_real=" + global::StutterFix.FloorAnim.Real + " fallbacks=" + global::StutterFix.FloorAnim.Fallbacks + " afterSong=" + Hitch.AfterSong);
                        return true;
                    }
                case "scriptcensus": Log("[scriptcensus] " + ScriptCensus.Command(arg)); return true;
                case "updatecost": Log("[updatecost] " + UpdateCostProbe.Command(arg)); return true;
                case "decojob": Log("[decojob] " + DecoJobShadow.Command(arg)); return true;
                case "latelean": Log("[latelean] " + LateLean.Command(arg)); return true;
                case "latecensus": Log("[latecensus] " + LateCensus.Command(arg)); return true;
                case "tightlate": Log("[tightlate] " + TightLate.Command(arg)); return true;
                case "decoengine": Log("[decoengine] " + DecoEngine.Command(arg)); return true;
                case "posfast": Log("[posfast] " + PosFast.Command(arg)); return true;
                case "colorfast": Log("[colorfast] " + ColorFast.Command(arg)); return true;
                case "groupstep": Log("[groupstep] " + DecoAnim.GroupCommand(arg)); return true;
                case "fastlane": Log("[fastlane] " + DecoAnim.FastCommand(arg)); return true;
#if AUTOTEST
                case "helpdump": Log("[helpdump] " + HelpMenuFix.Dump()); return true;
#endif
                case "helpfix": HelpMenuFix.Enabled = arg.Trim() != "off"; Log("[helpfix] " + HelpMenuFix.Enabled); return true;
                case "patchinfo":   // patchinfo <형식> <메서드> : 그 함수에 걸린 Harmony 패치(주인·종류·패치 함수)
                    {
                        var parts = arg.Trim().Split(' ');
                        var ty = TypeNames.Find(parts[0]);
                        var sb = new System.Text.StringBuilder();
                        if (ty != null) foreach (var mm in ty.GetMethods(HarmonyLib.AccessTools.all))
                        {
                            if (mm.Name != parts[1] || mm.DeclaringType != ty) continue;
                            var pi = HarmonyLib.Harmony.GetPatchInfo(mm); if (pi == null) continue;
                            foreach (var (kind, list) in new[] { ("pre", pi.Prefixes), ("post", pi.Postfixes), ("trans", pi.Transpilers), ("fin", pi.Finalizers) })
                                foreach (var pp in list) sb.Append(kind).Append(':').Append(pp.owner).Append('=').Append(pp.PatchMethod?.DeclaringType?.FullName).Append('.').Append(pp.PatchMethod?.Name).Append(" | ");
                        }
                        Log("[patchinfo] " + arg + " -> " + sb);
                        return true;
                    }
                case "decofp":   // 장식 지문: 기억 켬/끔 두 값(같아야 함)
                    {
                        long h0 = LoadFix.DecoFpHits, m0 = LoadFix.DecoFpMisses;
                        long a1 = LoadFix.DecorationFingerprint();
                        long hits = LoadFix.DecoFpHits - h0, miss = LoadFix.DecoFpMisses - m0;
                        bool was = LoadFix.DecoFpCache; LoadFix.DecoFpCache = false;
                        long a2; try { a2 = LoadFix.DecorationFingerprint(); } finally { LoadFix.DecoFpCache = was; }
                        Log("[decofp] cached=" + a1.ToString("X") + " plain=" + a2.ToString("X") + " same=" + (a1 == a2) + " hits=" + hits + " miss=" + miss);
                        return true;
                    }
                case "decoedit":   // decoedit <장식 번호> <키> <값> : 편집기에서 장식 값 하나를 바꾼다(바뀐 것을 알아채는지 시험)
                    {
                        var pa = arg.Trim().Split(' ');
                        var dl = ADOBase.customLevel != null ? ADOBase.customLevel.decorations : null;
                        int di = int.Parse(pa[0]); float fv = float.Parse(pa[2], System.Globalization.CultureInfo.InvariantCulture);
                        var ev = dl[di]; var old = ev.GetData().TryGetValue(pa[1], out var ov) ? ov : null;
                        object nv = old is int ? (object)(int)fv : old is Vector2 ? (object)new Vector2(fv, fv) : (object)fv;
                        ev[pa[1]] = nv;
                        Log("[decoedit] " + di + " " + pa[1] + ": " + (old ?? "null") + " -> " + nv);
                        return true;
                    }
                case "decoever": Log("[decoever] " + (arg.StartsWith("begin") ? DecoEver.Begin(arg.Substring(5)) : DecoEver.End())); return true;
                case "decocensus": Log("[decocensus] " + (arg.StartsWith("begin") ? DecoCensus.Begin(arg.Substring(5)) : arg.StartsWith("props") ? DecoCensus.ShaderProps() : arg.StartsWith("hide") ? DecoCensus.Hide(arg.Substring(4)) : DecoCensus.End())); return true;
                case "offscreenstat": Log("[offscreenstat] " + (arg == "begin" ? OffscreenProbe.Begin() : arg == "end" ? OffscreenProbe.End() : "offscreenstat begin|end")); return true;
                case "objcensus":
                    {
                        // 누적 추적: 유니티 객체 종류별 개수·힙·프로세스 메모리 (플레이를 반복할 때 무엇이 쌓이는지)
                        var sb = new System.Text.StringBuilder("[census]");
                        void C<T>(string n) where T : UnityEngine.Object { try { sb.Append(' ').Append(n).Append('=').Append(Resources.FindObjectsOfTypeAll<T>().Length); } catch { } }
                        C<GameObject>("GameObject"); C<Transform>("Transform"); C<scrDecoration>("deco"); C<scrFloor>("floor"); C<SpriteRenderer>("SpriteRenderer");
                        C<Renderer>("Renderer"); C<Material>("Material"); C<Texture2D>("Texture2D"); C<RenderTexture>("RT"); C<Sprite>("Sprite"); C<Mesh>("Mesh");
                        C<MonoBehaviour>("MonoBehaviour"); C<Component>("Component");
                        sb.Append(" heapMB=").Append((GC.GetTotalMemory(false) >> 20)).Append(" workingMB=").Append((System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 >> 20));
                        sb.Append(" | ").Append(TightLate.State()); Log(sb.ToString()); return true;
                    }
                case "decostruct": Log("[합치기 연구] " + FuseProbe.Struct()); return true;
                case "decogpu": Log(DecoGpu.Command(arg)); return true;
                case "decorender": return DecoRender.Step(arg, modDir);
                case "sortprobe": return SortProbe.Step(arg, modDir);
                case "dormcompact":
                    if (arg == "verify") Dormancy.CompactVerify = true; else if (arg == "verify off") Dormancy.CompactVerify = false;
                    Log("[dormcompact] 대조 " + Dormancy.CompactChecks + " 다름 " + Dormancy.CompactWrong + " | 자리만 " + Dormancy.CompactFast + " 전체 " + Dormancy.CompactFull); return true;
                case "dormstat": Log("[잠든 장식 검사] " + Dormancy.CheckStat()); return true;
                case "animstat": Log("[장식 애니메이션 상태] "+DecoAnim.Stat()+" | "+Dormancy.Stat()+" | 위치 X·Y 합침 "+DecoAnim.PairSteps+" | 회전·크기 LateUpdate 에 맡김 "+MoveApply.RotScaleDeferred+" 위치 맡김 "+MoveApply.LateSkips+" 대조 "+MoveApply.LateChecked+" 다름 "+MoveApply.LateMismatch+" 목록에 없음 "+MoveApply.LateNotInList); return true;
                case "deferstate": Log("[색 바꾸기 미루기] "+RecolorDefer.State+" | "+LazySprite.State+" | 화면 밖 타일: "+TileCull.Counters+" | 타일 이동 효과 시작 합계 "+global::StutterFix.FloorAnim.StartMs.ToString("F1")+"ms"); return true;
                case "moduleidentity":Log("[실행 모듈 식별] mvid="+typeof(Main).Module.ModuleVersionId);return true;
                case "arenastate":Log("[계산 영역 시험] requested="+NativeMotion.ArenaRequested+" active="+NativeMotion.ArenaActive+" native_allocator="+NativeMotion.NativeArenaActive+" column_alignment_or="+NativeMotion.ArenaAlignment);return true;
                case "pinarena":Log("[페이지 고정 시험] requested="+NativeMotion.PinRequested+" pinned="+NativeMotion.ArenaPinned+" working_set="+PinnedArenaOwner.WorkingSetSnapshot()+" original="+PinnedArenaOwner.OriginalSnapshot+" status="+PinnedArenaOwner.Status);return true;
                case "timercapability":
                    Log("[타이머 구성 감사] "+TimerResolutionInfo.Read());return true;
                case "audiocapability":
                {
                    int samples,buffers;AudioSettings.GetDSPBufferSize(out samples,out buffers);
                    var config=AudioSettings.GetConfiguration();
                    Log("[오디오 구성 감사] dsp_samples="+samples+" buffers="+buffers+" sample_rate="+config.sampleRate+" real_voices="+config.numRealVoices+" virtual_voices="+config.numVirtualVoices+" loaded_clips="+Resources.FindObjectsOfTypeAll<AudioClip>().Length+" audio_reset=0 phase_changed=0");return true;
                }
                case "physicsaudit":
                {
                    string Read(string name,string property)
                    {try{var type=TypeNames.Find(name);return Convert.ToString(type?.GetProperty(property,System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.Public)?.GetValue(null))??"unknown";}catch{return "unknown";}}
                    int Count(string name)
                    {
                        var type=TypeNames.Find(name);if(type==null)return -1;int n=0;
                        foreach(var obj in Resources.FindObjectsOfTypeAll(type))if(obj is Component component&&component.gameObject.activeInHierarchy)n++;
                        return n;
                    }
                    int callbacks=0;var types=new SortedDictionary<string,int>();
                    foreach(var behaviour in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
                    {
                        if(behaviour==null||!behaviour.isActiveAndEnabled)continue;
                        var type=behaviour.GetType();
                        var method=type.GetMethod("FixedUpdate",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic,null,Type.EmptyTypes,null);
                        if(method==null)continue;callbacks++;int n;types.TryGetValue(type.FullName,out n);types[type.FullName]=n+1;
                    }
                    Log("[물리 사용 감사] rigidbody2d="+Count("UnityEngine.Rigidbody2D")+" rigidbody3d="+Count("UnityEngine.Rigidbody")+" colliders2d="+Count("UnityEngine.Collider2D")+" fixed_update_behaviours="+callbacks+" fixed_delta="+Time.fixedDeltaTime.ToString("R")+" simulation2d="+Read("UnityEngine.Physics2D","simulationMode")+" simulation3d="+Read("UnityEngine.Physics","simulationMode")+" sync2d="+Read("UnityEngine.Physics2D","autoSyncTransforms")+" values_changed=0");
                    foreach(var row in types)Log("[FixedUpdate 사용] "+row.Key+"="+row.Value);return true;
                }
                case "indirectaudit":
                {
                    int decorations=0,renderers=0,masked=0,missing=0;
                    var materials=new HashSet<int>();var textures=new HashSet<int>();var orders=new HashSet<string>();
                    var scene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                    foreach(var deco in Resources.FindObjectsOfTypeAll<scrDecoration>())
                    {
                        if(deco==null||deco.gameObject.scene!=scene)continue;decorations++;
                        foreach(var renderer in deco.GetComponentsInChildren<SpriteRenderer>(true))
                        {
                            renderers++;var material=renderer.sharedMaterial;
                            if(material==null){missing++;continue;}materials.Add(material.GetInstanceID());
                            var texture=renderer.sprite!=null?renderer.sprite.texture:null;if(texture!=null)textures.Add(texture.GetInstanceID());
                            orders.Add(renderer.sortingLayerID+"/"+renderer.sortingOrder);
                            if(renderer.maskInteraction!=SpriteMaskInteraction.None)masked++;
                        }
                    }
                    Log("[간접 그리기 감사] decorations="+decorations+" sprite_renderers="+renderers+" shared_materials="+materials.Count+" textures="+textures.Count+" sorting_keys="+orders.Count+" masked="+masked+" missing_material="+missing+" instancing="+SystemInfo.supportsInstancing+" compute="+SystemInfo.supportsComputeShaders+" renderer_changed=0");return true;
                }
                case "decostructure":DecorationAudit.Run();return true;
                case "inputclockaudit":DecorationAudit.Input();return true;
                case "framewindow":DecorationAudit.Window();return true;
                case "rawclockstate":Log("[프레임 입력 대기] enabled="+FrameQueueDelay.Enabled+" status="+FrameQueueDelay.Status+" corrected="+FrameQueueDelay.Corrected+" skipped="+FrameQueueDelay.Skipped+" already_async="+FrameQueueDelay.AlreadyAsync+" last_delay_ms="+FrameQueueDelay.LastDelayMs);return true;
                case "rawanglefixture":Log("[입력 각도 대조] "+FrameQueueDelay.AngleFixture());return true;
                case "profilesave":
                    Main.Config.Save(Main.Entry);return true;
                case "optimizationstate":
                    Log("[최적화 후보] memory_enabled="+MemoryBudget.Enabled+" memory_limit="+
                        MemoryBudget.Limit(GcControl.HardLimitMB,UnityEngine.SystemInfo.systemMemorySize,GC.GetTotalMemory(false)>>20)+
                        " memory_active="+MemoryBudget.Active+" pool="+FastJsonParser.PoolStrings+
                        " cache="+(AssetDiskCache.Store!=null)+" dxt_hits="+System.Threading.Interlocked.Read(ref AssetDiskCache.DxtHits)+
                        " dxt_writes="+System.Threading.Interlocked.Read(ref AssetDiskCache.DxtWrites)+
                        " json_hits="+System.Threading.Interlocked.Read(ref AssetDiskCache.JsonHits)+
                        " json_writes="+System.Threading.Interlocked.Read(ref AssetDiskCache.JsonWrites)+
                        " upload_time="+UnityEngine.QualitySettings.asyncUploadTimeSlice+
                        " upload_buffer="+UnityEngine.QualitySettings.asyncUploadBufferSize+
                        " epsilon_skips="+MoveApply.EpsilonSkips+" native_batches="+NativeMotion.Batches+
                        " native_values="+NativeMotion.Values+" native_checks="+NativeMotion.Checks+
                        " native_mismatch="+NativeMotion.Mismatch+" native_failed="+NativeMotion.Failed+" native_rounding="+NativeMotion.Rounding+
                        " tag_hits="+TagIndex.Hits+" tag_compiled="+TagIndex.Compiled+" tag_invalidations="+TagIndex.Invalidations);
                    return true;
                case "uploadbudgettest":
                    UploadBudget.Begin();
                    Log("[업로드 엔진 시험] time="+UnityEngine.QualitySettings.asyncUploadTimeSlice+" buffer="+UnityEngine.QualitySettings.asyncUploadBufferSize);
                    UploadBudget.Restore();return true;
                case "particlesnapshot":
                    Log("[입자 컬링 상태] "+ParticleFix.CullSnapshot());return true;
                case "autoresstate":
                    Log("[자동 해상도 상태] "+LowEnd.AutoGpuState);return true;
                case "updchannel":   // updchannel <json 파일>|list|latest|<지금 버전>|alpha|normal
                {
                    var u=arg.Split('|');
                    Log("[업데이트 채널 시험] "+arg+" -> "+Updater.TestChannel(System.IO.File.ReadAllText(u[0]),u[1]=="list",u[2],u[3]=="alpha"));return true;
                }
                case "updatefixture":
                    Log("[업데이트 복구 시험] "+UpdateFixture.Run(arg));return true;
                case "modulefixture":
                    Log("[모듈 수명 시험] "+Main.LifecycleFixture());return true;
                case "propertyidfixture":
                {
                    int checkedIds=0,badIds=0;
                    foreach(var f in typeof(MaterialPropertyIds).GetFields(System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic))
                    {
                        if(f.FieldType!=typeof(int)||!f.Name.StartsWith("P_",StringComparison.Ordinal))continue;
                        checkedIds++;if((int)f.GetValue(null)!=UnityEngine.Shader.PropertyToID(f.Name.Substring(1)))badIds++;
                    }
                    Log("[재질 ID 시험] checks="+checkedIds+" mismatch="+badIds);return true;
                }
                case "motionfixture":
                {
                    if(!NativeMotion.Enabled)throw new InvalidOperationException("Native motion candidate must be enabled");
                    if(!NativeMotion.EnsureCompatible())throw new InvalidOperationException("Runtime rounding mismatch; original calculation retained");
                    int checkedValues=0,badValues=0,doubleBad=0,strictBad=0,printed=0;
                    var scratch=new float[2];
                    for(int pass=0;pass<16;pass++)
                    {
                        if(pass==8&&NativeMotion.ArenaActive)NativeMotion.ResetArena();
                        for(int i=0;i<NativeMotion.Capacity;i++)
                        {
                            NativeMotion.Start[i]=(i%997-500)*.37f;NativeMotion.Change[i]=(i%499-250)*1.11f;
                            NativeMotion.Duration[i]=(i%199+1)*.019f;NativeMotion.Position[i]=NativeMotion.Duration[i]*((i+pass)%101)/100f;
                        }
                        if(!NativeMotion.Run(NativeMotion.Capacity))throw new InvalidOperationException("Native batch unavailable; managed fallback retained");
                        for(int i=0;i<NativeMotion.Capacity;i++)
                        {
                            float e=ZeroTween.Eval(DG.Tweening.Ease.Linear,NativeMotion.Position[i],NativeMotion.Duration[i],0,0);
                            float value=NativeMotion.Start[i]+NativeMotion.Change[i]*e;
                            float dv=(float)((double)NativeMotion.Start[i]+(double)NativeMotion.Change[i]*(double)e);
                            scratch[0]=e;scratch[1]=NativeMotion.Change[i]*scratch[0];scratch[0]=NativeMotion.Start[i]+scratch[1];
                            int actual=InstantMove.Bits(NativeMotion.Output[i]);
                            checkedValues++;if(InstantMove.Bits(value)!=actual)
                            {
                                badValues++;
                                if(printed++<3)Log("[계산 반올림 표본] s="+NativeMotion.Start[i].ToString("R")+" c="+NativeMotion.Change[i].ToString("R")+" e="+e.ToString("R")+" mono="+value.ToString("R")+" r64="+dv.ToString("R")+" r32="+scratch[0].ToString("R")+" native="+NativeMotion.Output[i].ToString("R"));
                            }
                            if(InstantMove.Bits(dv)!=actual)doubleBad++;
                            if(InstantMove.Bits(scratch[0])!=actual)strictBad++;
                        }
                    }
                    if(badValues>0)NativeMotion.Failed=true;
                    Log("[네이티브 계산 시험] checks="+checkedValues+" mismatch="+badValues+" native_vs_r64="+doubleBad+" native_vs_forced_r32="+strictBad);
                    return true;
                }
                case "fpsmark":
                {
                    // fpsmark start | fpsmark end <이름>: 두 호출 사이의 실제 시간 FPS(프레임 수 / Stopwatch). 일시정지한 같은 장면에서 ABAB 로 쓴다.
                    if(arg=="start"){fpsMarkFrames=Time.frameCount;fpsMarkTicks=System.Diagnostics.Stopwatch.GetTimestamp();PerfOverlay.FpsWinStart();return true;}
                    double sec=(System.Diagnostics.Stopwatch.GetTimestamp()-fpsMarkTicks)/(double)System.Diagnostics.Stopwatch.Frequency;int fr=Time.frameCount-fpsMarkFrames;
                    Log("[FPS 구간] "+arg.Substring(4).Trim()+" : "+(fr/Math.Max(sec,1e-6)).ToString("F1",System.Globalization.CultureInfo.InvariantCulture)+" FPS ("+fr+"프레임 "+sec.ToString("F2",System.Globalization.CultureInfo.InvariantCulture)+"초) | "+PerfOverlay.FpsWinEnd());
                    return true;
                }
                case "fpscap":
                {
                    // fpscap <n | 0>: 진짜 FPS 를 n 으로 묶는다(수직동기 끔). 0 이면 풀기. 게임은 Application.targetFrameRate 만 쓴다.
                    int n = int.Parse(arg);
                    QualitySettings.vSyncCount = 0;
                    Application.targetFrameRate = n > 0 ? n : 10000;
                    Log("[FPS 제한] 목표 FPS " + Application.targetFrameRate + ", vSync " + QualitySettings.vSyncCount + " frame " + Time.frameCount);
                    return true;
                }
                case "planetinfo":
                {
                    // planetinfo: 행성 위치·크기와 렌더러별 경계 (프레임 생성이 공을 따로 옮길 때 쓸 반지름 보정용)
                    var ctl = scrController.instance;
                    var cam = scrCamera.instance != null ? scrCamera.instance.GetComponent<Camera>() : Camera.main;
                    if (ctl == null) { Log("[행성 정보] 컨트롤러 없음"); return true; }
                    Log(FormattableString.Invariant($"[행성 정보] 카메라 size={(cam != null ? cam.orthographicSize : -1):R} aspect={(cam != null ? cam.aspect : -1):R} screen={Screen.width}x{Screen.height} pos={(cam != null ? cam.transform.position.x : 0):R},{(cam != null ? cam.transform.position.y : 0):R} rotz={(cam != null ? cam.transform.eulerAngles.z : 0):R}"));
                    foreach (var p in new[] { ctl.planetRed, ctl.planetBlue })
                    {
                        if (p == null) continue;
                        Log(FormattableString.Invariant($"[행성 정보] {p.name} pos={p.transform.position.x:R},{p.transform.position.y:R} lossy={p.transform.lossyScale.x:R} angle={p.angle:R}"));
                        foreach (var r in p.GetComponentsInChildren<Renderer>(true))
                        {
                            var b = r.bounds;
                            Log(FormattableString.Invariant($"[행성 정보]   {r.GetType().Name} '{r.name}' on={r.enabled && r.gameObject.activeInHierarchy} center={b.center.x:R},{b.center.y:R} extents={b.extents.x:R},{b.extents.y:R}"));
                        }
                    }
                    return true;
                }
                case "hideplanets":
                {
                    // hideplanets: 두 행성(꼬리 포함)의 렌더러를 끈다 (움직임 진단용: 공 말고 무엇이 진짜 프레임에서만 움직이는지)
                    var ctl = scrController.instance;
                    int n = 0;
                    if (ctl != null)
                        foreach (var p in new[] { ctl.planetRed, ctl.planetBlue })
                            if (p != null) foreach (var r in p.GetComponentsInChildren<Renderer>(true)) { r.enabled = false; n++; }
                    Log("[행성 숨김] 렌더러 " + n + "개 끔");
                    return true;
                }
                case "spawn":
                {
                    // spawn <exe> <인자...>: 바깥 도구를 기다리지 않고 켠다 (프레임 생성 연구의 화면 기록기용). 저장소 tools\framegenlab\out 안의 exe 만.
                    int sp = arg.IndexOf(' ');
                    string exe = sp > 0 ? arg.Substring(0, sp) : arg, rest = sp > 0 ? arg.Substring(sp + 1) : "";
                    string full = Path.GetFullPath(exe);
                    if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || full.IndexOf(@"\tools\framegenlab\out\", StringComparison.OrdinalIgnoreCase) < 0 || !File.Exists(full))
                        throw new Exception("spawn 은 tools\\framegenlab\\out 안의 exe 만: " + full);
                    var psi = new System.Diagnostics.ProcessStartInfo(full, rest) { UseShellExecute = false, CreateNoWindow = true };
                    System.Diagnostics.Process.Start(psi);
                    Log("[spawn] " + Path.GetFileName(full) + " " + rest + " 곡 " + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F2") : "-") + "초");
                    return true;
                }
                case "pm":
                {
                    // pm <이름> <초>: 관리자 에이전트(StutterFixTrace\agent.ps1)에 PresentMon 기록을 시킨다. 바로 돌아온다(기록은 따로 돈다).
                    var q = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (q.Length < 2) throw new Exception("pm <이름> <초>");
                    string st = Path.Combine(@"C:\Users\Public\StutterFixTrace", "agent-status.txt");
                    if (!File.Exists(st) || File.ReadAllText(st).Contains("ended") || File.ReadAllText(st).Contains("quit")) throw new Exception("관리자 에이전트가 꺼져 있음 (agent.ps1)");
                    File.WriteAllText(Path.Combine(@"C:\Users\Public\StutterFixTrace", "cmd.txt"), "pm " + q[0] + " " + q[1]);
                    Log("[PresentMon] 기록 요청 " + q[0] + " " + q[1] + "초, 곡 " + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F2") : "-") + "초, 시각 " + DateTime.Now.ToString("HH:mm:ss.fff"));
                    return true;
                }
#endif
                case "ui":
                    // ui <페이지 0~9 | gpudeco | GPU 장식 | GPU decorations | dock | close>: 설정 창 열기 (모양 확인용)
                    // ui 1.2 = 플레이 페이지의 셋째 갈래, ui gpudeco.0 = GPU 장식
                    {
                        var pp = arg.Split('.');
                        string name = pp[0].Trim().ToLowerInvariant();
                        int p = name == "close" ? -2 : name == "dock" ? -1
                            : name == "gpudeco" || name == "gpu 장식" || name == "gpu decorations" ? 9 : int.Parse(pp[0]);
                        SettingsWindow.ShowForTest(p, pp.Length > 1 ? int.Parse(pp[1]) : 0);
                    }
                    Log("설정 창: " + arg);
                    return true;
                case "uiscroll":
                    SettingsWindow.ScrollForTest(float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture));
                    return true;
                case "bootnotice":
                    Log(SettingsWindow.BootNoticeCommand(arg));
                    return true;
#if AUTOTEST
                case "seqcap": return SeqCap.Step(arg);
                case "vrs": Log("[vrs] " + VrsProbe.Command(arg)); return true;
                case "layers": Log("[layers] " + LayerCensus.Write(arg)); return true;
                case "stack": Log("[stack] " + StackProbe.Command(arg)); return true;
                case "two": Log("[two] " + TwoResProbe.Command(arg)); return true;
                case "bracket": return BracketProbe.Step(arg);
                case "twoscale": Log("[두 배율 그리기] " + TwoScale.Command(arg)); return true;
#endif
                case "shot":
                {
                    // shot <이름>: 화면 캡처를 모드 폴더 shots/<이름>.png 로 (그 프레임 끝에 저장된다)
                    string dir = Path.Combine(modDir, "shots");
                    Directory.CreateDirectory(dir);
                    string f = Path.Combine(dir, (arg.Length > 0 ? arg : "shot") + ".png");
                    ScreenCapture.CaptureScreenshot(f);
                    double shotSong=scrConductor.instance!=null?scrConductor.instance.songposition_minusi:double.NaN;
                    Log("화면 캡처: " + f + " | 요청 곡 " + shotSong.ToString("F3",System.Globalization.CultureInfo.InvariantCulture)
                        + "초, 배율 " + Main.Config.FrameGenOutside + ", frame " + Time.frameCount);
                    return true;
                }
                case "decowatch":
                {
                    // decowatch <초>: 곡 중 0.5초마다, 그리기가 꺼져 있는데(forceRenderingOff) 실제 색은 보이는(알파 > 0) 이미지 장식을 찾는다
                    float dur = arg.Length > 0 ? float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture) : 60f;
                    if (watchStart < 0) { watchStart = now; watchNext = now; watchBad = 0; watchChecks = 0; watchSeen.Clear(); }
                    if (now >= watchNext)
                    {
                        watchNext = now + 0.5f; watchChecks++;
                        var mgr = scrDecorationManager.instance;
                        if (mgr != null)
                            foreach (var d in mgr.allDecorations)
                            {
                                var v = d as scrVisualDecoration;
                                if (v == null || v.spriteRenderer == null) continue;
                                var r = v.spriteRenderer;
                                if (!r.forceRenderingOff || r.color.a <= 0f || !r.enabled || !v.gameObject.activeInHierarchy) continue;
                                watchBad++;
                                int id = v.GetInstanceID();
                                if (watchSeen.Add(id) && watchSeen.Count <= 15)
                                    Log(string.Format("decowatch: 곡 {0:F1}초 그리기 꺼짐인데 보여야 함: '{1}' 알파 {2:F3} (태그 {3})", (scrConductor.instance != null ? scrConductor.instance.songposition_minusi : -1), v.sourceLevelEvent != null ? v.sourceLevelEvent["decorationImage"] : "?", r.color.a, v.sourceLevelEvent != null ? v.sourceLevelEvent["tag"] : ""));
                            }
                    }
                    if (now - watchStart < dur && Hitch.Playing) return false;
                    Log(string.Format("decowatch 끝: 검사 {0}번, 보여야 하는데 꺼진 경우 {1}번 (장식 {2}개)", watchChecks, watchBad, watchSeen.Count));
                    watchStart = -1;
                    return true;
                }
                case "gamebtn":
                {
                    // gamebtn: 에디터의 "게임 화면으로" 단추와 같은 동작 (저장 확인 없이). 열린 뒤는 game 과 같이 기다린다
                    if (gamePhase == 0)
                    {
                        if (scnEditor.instance == null) throw new Exception("에디터가 아님");
                        gameOld = ADOBase.customLevel;
                        GameScreenButton.Go();
                        gamePhase = 1; openStartedAt = now; Log("에디터에서 게임 화면으로 열기");
                        return false;
                    }
                    if (gamePhase == 1)
                    {
                        if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "scnGame" || scnEditor.instance != null || ADOBase.customLevel == null || ReferenceEquals(ADOBase.customLevel, gameOld) || ADOBase.customLevel.isLoading) return false;
                        gamePhase = 2; waitSec = now; gameOld = null;
                        return false;
                    }
                    if (now - waitSec < 2f) return false;
                    gamePhase = 0; Log(string.Format("게임 화면 맵 열림 ({0:F1}초, 2초 기다림 포함)", now - openStartedAt));
                    return true;
                }
                case "trace":
                {
                    // trace <이름> <초>: 관리자 에이전트(C:\Users\Public\StutterFixTrace\agent.ps1)에 PerfView ThreadTime 기록 시작을 알린다.
                    // 에이전트가 받았다고 적을 때까지(최대 15초) 기다린다. 끊김 줄의 "시각" 으로 기록 안의 위치를 맞춘다.
                    const string dir = @"C:\Users\Public\StutterFixTrace";
                    string st = Path.Combine(dir, "agent-status.txt");
                    var pa = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (pa.Length < 2) throw new Exception("trace <이름> <초>");
                    if (gamePhase == 0)
                    {
                        if (!Directory.Exists(dir)) throw new Exception("에이전트 폴더 없음");
                        File.WriteAllText(Path.Combine(dir, "cmd.txt"), "start " + pa[0] + " " + pa[1]);
                        gamePhase = 1; openStartedAt = now;
                        Log("기록 시작 요청: " + pa[0] + " " + pa[1] + "초, 시각 " + DateTime.Now.ToString("HH:mm:ss.fff"));
                        return false;
                    }
                    string s = "";
                    try { s = File.ReadAllText(st); } catch { }
                    if (s.Contains("started " + pa[0] + " "))
                    {
                        if (now - openStartedAt < 4f) return false;   // PerfView 가 커널 세션을 여는 시간
                        gamePhase = 0; Log("기록 시작됨 (" + s.Trim() + "), 시각 " + DateTime.Now.ToString("HH:mm:ss.fff"));
                        return true;
                    }
                    if (now - openStartedAt > 15f) { gamePhase = 0; throw new Exception("에이전트 응답 없음 (관리자 agent.ps1 이 꺼져 있음?)"); }
                    return false;
                }
                case "toeditor":
                {
                    // toeditor: 게임 화면 일시정지 메뉴의 "에디터에서 열기" 와 같게 (같은 scnGame 위에 에디터를 더한다)
                    if (gamePhase == 0)
                    {
                        if (scnEditor.instance != null) throw new Exception("이미 에디터");
                        UnityEngine.SceneManagement.SceneManager.LoadScene("scnEditor", UnityEngine.SceneManagement.LoadSceneMode.Additive);
                        gamePhase = 1; openStartedAt = now; Log("게임 화면에서 에디터 열기");
                        return false;
                    }
                    if (gamePhase == 1)
                    {
                        if (scnEditor.instance == null || scnEditor.instance.playMode || now - openStartedAt < 2f) return false;
                        gamePhase = 2; waitSec = now; gameOld = null;
                        return false;
                    }
                    if (now - waitSec < 2f) return false;
                    gamePhase = 0; Log(string.Format("에디터 열림 ({0:F1}초)", now - openStartedAt));
                    return true;
                }
                case "bigrend":
                {
                    // bigrend: 켜져 있는 렌더러 중 큰 것(경계 상자 긴 변 > 15) - 화면을 덮는 물체 찾기
                    int n = 0;
                    var cnt = new Dictionary<string, int>();
                    foreach (var r in UnityEngine.Object.FindObjectsOfType<Renderer>())
                    {
                        if (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff) continue;
                        var sz = r.bounds.size;
                        if (Mathf.Max(sz.x, sz.y) < 15f) continue;
                        var t = r.transform; string path = t.name; if (t.parent != null) path = t.parent.name + "/" + path; if (t.parent != null && t.parent.parent != null) path = t.parent.parent.name + "/" + path;
                        string col = ""; var sr = r as SpriteRenderer; if (sr != null) col = " 색 " + sr.color;
                        string key = r.GetType().Name + " " + path + " 크기 " + sz.x.ToString("F0") + "x" + sz.y.ToString("F0") + col + " 층 " + r.sortingLayerName + "/" + r.sortingOrder + " 재질 " + (r.sharedMaterial != null ? r.sharedMaterial.name : "-");
                        cnt[key] = cnt.TryGetValue(key, out var c0) ? c0 + 1 : 1; n++;
                    }
                    Log("bigrend: 큰 렌더러 " + n + "개");
                    foreach (var kv in cnt.OrderByDescending(x => x.Value).Take(15)) Log("bigrend:  " + kv.Value + "개 " + kv.Key);
                    return true;
                }
                case "uidump":
                {
                    // uidump: 에디터 재생 단추와 그 부모의 구조 (자리·크기·컴포넌트)
                    var ued = scnEditor.instance;
                    if (ued == null || ued.playPause == null) { Log("uidump: 에디터 재생 단추 없음"); return true; }
                    Action<Transform, int> udump = null;
                    udump = (t, depth) =>
                    {
                        var rt = t as RectTransform;
                        var comps = new List<string>();
                        foreach (var c in t.GetComponents<Component>()) if (c != null && !(c is Transform)) comps.Add(c.GetType().Name);
                        Log(string.Format("uidump: {0}{1} [{2}] 활성 {3} {4}", new string(' ', depth * 2), t.name, string.Join(",", comps.ToArray()), t.gameObject.activeSelf,
                            (rt != null ? string.Format("anchor {0}-{1} pivot {2} pos {3} size {4}", rt.anchorMin, rt.anchorMax, rt.pivot, rt.anchoredPosition, rt.sizeDelta) : "")
                            + (t.GetComponent<UnityEngine.UI.Image>() is UnityEngine.UI.Image im ? string.Format(" 그림 {0} 색 {1} 재질 {2}", im.sprite != null ? im.sprite.name + "/" + im.sprite.texture.width : "-", im.color, im.material != null ? im.material.name : "-") : "")));
                        if (depth < 3) foreach (Transform ch in t) udump(ch, depth + 1);
                    };
                    var p = ued.playPause.transform.parent;
                    Log("uidump: 부모 " + (p != null ? p.name : "-") + ", 형제 " + (p != null ? p.childCount : 0) + "개");
                    if (p != null) foreach (Transform ch in p) udump(ch, 0);
                    return true;
                }
                case "decostate":
                {
                    // decostate: 장식 보이기 상태 세기 (꺼진 오브젝트 / 꺼진 렌더러 / 그리기 꺼짐 / 투명)
                    var mgr = scrDecorationManager.instance;
                    if (mgr == null) { Log("decostate: 장식 관리자 없음"); return true; }
                    int total = 0, inactive = 0, rOff = 0, force = 0, clear = 0, vis = 0;
                    foreach (var d in mgr.allDecorations)
                    {
                        if (d == null) continue;
                        total++;
                        if (!d.gameObject.activeInHierarchy) { inactive++; continue; }
                        var v = d as scrVisualDecoration;
                        if (v == null || v.spriteRenderer == null) continue;
                        var r = v.spriteRenderer;
                        if (!r.enabled) rOff++; else if (r.forceRenderingOff) force++; else if (r.color.a <= 0f) clear++; else vis++;
                    }
                    Log(string.Format("decostate: 장식 {0}개, 꺼진 오브젝트 {1}, 꺼진 렌더러 {2}, 그리기 꺼짐 {3}, 투명 {4}, 보임 {5}", total, inactive, rOff, force, clear, vis));
                    // 켜져 있는 장식 중 히트박스 장식 (노이펙에서 남는 것)
                    int hb = 0; var names = new List<string>();
                    foreach (var d in mgr.allDecorations)
                    {
                        if (d == null || !d.gameObject.activeInHierarchy || !d.useHitbox) continue;
                        hb++;
                        if (names.Count < 12 && d.sourceLevelEvent != null)
                        {
                            object img = null; try { img = d.sourceLevelEvent["decorationImage"]; } catch { }
                            object tag = null; try { tag = d.sourceLevelEvent["tag"]; } catch { }
                            names.Add(string.Format("{0}({1}, {2}, 태그 {3})", img, d.hitbox, d.hitboxTriggerType, tag));
                        }
                    }
                    Log("decostate: 켜진 히트박스 장식 " + hb + "개: " + string.Join(" | ", names.ToArray()));
                    return true;
                }
                case "decoaudit":
                {
                    // decoaudit: 이미지가 지정된 장식 중 그림(스프라이트)이 비어 있는 것을 센다 (파일 없음 / 깨진 파일 / 파일은 정상인데 빠짐)
                    var mgr = scrDecorationManager.instance;
                    if (mgr == null) { Log("decoaudit: 장식 관리자 없음"); return true; }
                    string dir = System.IO.Path.GetDirectoryName(ADOBase.levelPath ?? "") ?? "";
                    int total = 0, ok = 0, noFile = 0, broken = 0, suspect = 0, noTex = 0;
                    var names = new List<string>();
                    foreach (var d in mgr.allDecorations)
                    {
                        var v = d as scrVisualDecoration;
                        if (v == null || v.sourceLevelEvent == null) continue;
                        string img = v.sourceLevelEvent["decorationImage"] as string;
                        if (string.IsNullOrEmpty(img) || img.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) continue;
                        total++;
                        var sp = v.spriteRenderer != null ? v.spriteRenderer.sprite : null;
                        if (sp != null && sp.texture != null) { ok++; continue; }
                        if (sp != null) { noTex++; if (names.Count < 12) names.Add("텍스처 없음:" + img); continue; }
                        string full = System.IO.Path.Combine(dir, img);
                        if (!System.IO.File.Exists(full)) { noFile++; continue; }
                        if (ImagePrefetch.IsBroken(full)) { broken++; continue; }
                        suspect++; if (names.Count < 12) names.Add(img);
                    }
                    Log(string.Format("decoaudit: 이미지 장식 {0}개 - 그림 있음 {1}, 파일 없음 {2}, 깨진 파일 {3}, 스프라이트는 있는데 텍스처 없음 {4}, 파일은 정상인데 빠짐 {5}{6}",
                        total, ok, noFile, broken, noTex, suspect, names.Count > 0 ? " | " + string.Join(", ", names.ToArray()) : ""));
                    return true;
                }
                case "hitspam":
                {
                    // hitspam <초> <개수>: 곡 중 판정 글자를 여러 종류로 띄운다(자동 플레이는 판정 글자를 띄우지 않는다). 개수가 정수면 프레임당, "20/s" 면 초당. 끝나면 최악 프레임을 적는다
                    var ps = arg.Split(' ');
                    float dur = ps.Length > 0 && ps[0].Length > 0 ? float.Parse(ps[0], System.Globalization.CultureInfo.InvariantCulture) : 20f;
                    string perS = ps.Length > 1 ? ps[1] : "3";
                    bool perSec = perS.EndsWith("/s");
                    float rate = float.Parse(perSec ? perS.Substring(0, perS.Length - 2) : perS, System.Globalization.CultureInfo.InvariantCulture);
                    if (spamMgr == null)
                    {
                        spamMgr = FindHitTextManager();
                        spamPlanet = UnityEngine.Object.FindObjectOfType<scrPlanet>();
                        spamStart = now; spamMax = 0; spamOver = 0; spamFrames = 0; spamLast = now; spamShown = 0; spamLastShow = now; spamAcc = 0;
                        if (spamMgr == null || spamPlanet == null) { Log("hitspam: 판정 글자 관리자/행성 없음"); spamMgr = null; return true; }
                        spamShow = AccessTools.Method(spamMgr.GetType(), "ShowHitText");
                    }
                    float dt = (now - spamLast) * 1000f; spamLast = now;
                    if (spamFrames > 0) { if (dt > spamMax) spamMax = dt; if (dt > 15f) spamOver++; }
                    spamFrames++;
                    var margins = new[] { HitMargin.TooEarly, HitMargin.VeryEarly, HitMargin.EarlyPerfect, (HitMargin)Enum.Parse(typeof(HitMargin), Enum.IsDefined(typeof(HitMargin), "Perfect") ? "Perfect" : "XPerfect"), HitMargin.LatePerfect, HitMargin.VeryLate, HitMargin.TooLate, HitMargin.Multipress, HitMargin.FailMiss, HitMargin.FailOverload, HitMargin.OverPress };
                    int per;
                    if (perSec) { spamAcc += rate * (now - spamLastShow); per = (int)spamAcc; spamAcc -= per; } else per = (int)rate;
                    spamLastShow = now;
                    for (int k = 0; k < per; k++)
                    {
                        var hm = margins[spamRng.Next(margins.Length)];
                        long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        spamShow.Invoke(spamMgr, new object[] { hm, spamPlanet, (float)(spamRng.NextDouble() * 2 - 1) }); spamShown++;
                        double cms = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        spamCallMs += cms; if (cms > spamCallMax) { spamCallMax = cms; spamCallMaxWhat = hm + " #" + spamShown; }
                        if (cms > 5) spamSlowCalls++;
                    }
                    if (now - spamStart < dur) return false;
                    Log(string.Format("hitspam {0:F0}초: 판정 글자 {1}개, 프레임 {2}개, 최악 {3:F1}ms, 15ms 넘은 프레임 {4}개 | 띄우기 호출 합계 {5:F0}ms, 가장 오래 {6:F1}ms ({7}), 5ms 넘은 호출 {8}번", dur, spamShown, spamFrames, spamMax, spamOver, spamCallMs, spamCallMax, spamCallMaxWhat, spamSlowCalls));
                    spamCallMs = 0; spamCallMax = 0; spamSlowCalls = 0;
                    spamMgr = null;
                    return true;
                }
                case "glassdump":
                    // glassdump: 유리 배경 복사본(창 자리)을 shots/glass-panel.png 로 (위아래 방향 확인용)
                    Log("유리 배경 저장: " + SettingsWindow.DumpGlass(Path.Combine(modDir, "shots")));
                    return true;
                case "glassflip":
                    SettingsWindow.GlassFlip = arg == "1";
                    Log("유리 뒤집기: " + SettingsWindow.GlassFlip);
                    return true;
                case "keep":
                    keep = true;
                    Log("묶음이 끝나도 게임을 끄지 않음");
                    return true;
                case "set":
                {
                    var sp = arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    if (sp.Length < 2) throw new Exception("set <설정> <값>");
                    var fi = typeof(Settings).GetField(sp[0], System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (fi == null) throw new Exception("설정 이름 없음: " + sp[0]);
                    object v = ParseValue(fi.FieldType, sp[1].Trim());
                    if (!setOrig.ContainsKey(fi)) setOrig[fi] = fi.GetValue(Main.Config);
                    fi.SetValue(Main.Config, v);
                    Main.ApplyConfig();
                    Log("설정 " + fi.Name + " = " + v + " (묶음 끝에 " + setOrig[fi] + " 로 되돌림)");
                    return true;
                }
                case "hier":   // hier visual|text|object|particle|floor : 프리팹의 자식·컴포넌트 목록 (모양 확인용)
                {
                    GameObject root = null; var mg = scrDecorationManager.instance;
                    switch (arg.Trim())
                    {
                        case "visual": root = mg?.prefab_visualDecoration; break;
                        case "text": root = mg?.prefab_textDecoration; break;
                        case "object": root = mg?.prefab_objectDecoration; break;
                        case "particle": root = mg?.prefab_particleDecoration; break;
                        case "floor": root = scrLevelMaker.instance?.meshFloor; break;
                    }
                    if (root == null) { Log("[hier] 없음: " + arg); return true; }
                    int comps = 0, objs = 0;
                    void walk(Transform t, string pad)
                    {
                        objs++; var cs = t.GetComponents<Component>(); comps += cs.Length;
                        var names = new System.Text.StringBuilder();
                        foreach (var c in cs) names.Append(c == null ? "null" : c.GetType().Name).Append(c is Behaviour b && !b.enabled ? "(off)" : "").Append(' ');
                        Log("[hier] " + pad + t.name + (t.gameObject.activeSelf ? "" : " [꺼짐]") + " : " + names);
                        for (int i = 0; i < t.childCount; i++) walk(t.GetChild(i), pad + "  ");
                    }
                    walk(root.transform, "");
                    Log("[hier] " + arg + " 물체 " + objs + "개, 컴포넌트 " + comps + "개");
                    return true;
                }
                case "gfield":   // gfield <형식>.<정적 필드>[.Count] : 모드 또는 게임의 정적 값을 로그에 적는다
                {
                    var path = arg.Trim(); bool count = path.EndsWith(".Count"); if (count) path = path.Substring(0, path.Length - 6);
                    int dot = path.LastIndexOf('.'); if (dot <= 0) throw new Exception("gfield <형식>.<필드>");
                    string tn = path.Substring(0, dot), fn = path.Substring(dot + 1);
                    var ty = typeof(AutoTest).Assembly.GetType("StutterFix." + tn) ?? TypeNames.Find(tn);
                    if (ty == null) throw new Exception("형식 없음: " + tn);
                    var gf = ty.GetField(fn, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (gf == null) throw new Exception("정적 필드 없음: " + path);
                    object v = gf.GetValue(null);
                    if (count && v is System.Collections.ICollection col) v = col.Count;
                    Log("정적 " + arg.Trim() + " = " + v);
                    return true;
                }
                case "sfield":   // sfield <형식>.<정적 필드> <값> : 모드 안 정적 값을 바로 바꾼다(원인 나누기용, 되돌리지 않음)
                {
                    var sp = arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    int dot = sp.Length < 2 ? -1 : sp[0].LastIndexOf('.');
                    if (dot <= 0) throw new Exception("sfield <형식>.<필드> <값>");
                    var asm = typeof(AutoTest).Assembly;
                    string tn = sp[0].Substring(0, dot), fn = sp[0].Substring(dot + 1);
                    var ty = asm.GetType(tn) ?? asm.GetType("StutterFix." + tn) ?? typeof(scrFloor).Assembly.GetType(tn);
                    if (ty == null) throw new Exception("형식 없음: " + tn);
                    var sf = ty.GetField(fn, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (sf == null) throw new Exception("정적 필드 없음: " + sp[0]);
                    object old = sf.GetValue(null);
                    sf.SetValue(null, ParseValue(sf.FieldType, sp[1].Trim()));
                    Log("정적 " + sp[0] + " = " + sf.GetValue(null) + " (전 " + old + ")");
                    return true;
                }
                case "reload":
                    if (DllHash() == loadedHash) { Log("DLL 이 그대로라 다시 불러오지 않음"); return true; }
                    reloadPending = true;
                    EndBatch("다시 불러오기");
                    return false;   // 묶음이 이미 끝났다 (idx 를 건드리지 않음)
#if AUTOTEST
                case "tilecullreloadcheck":
                    Log(TileCull.ReloadPatchAudit());
                    return true;
#endif
                case "reloadactivefixture":
                    if(setOrig.Count!=0||!Hitch.Playing||!RDC.auto||!RenderThreadScheduling.FixtureState.Contains("owned=True pending=0"))throw new InvalidOperationException("Active reload fixture requires an owned render lease, autoplay and no temporary settings");
                    if(DllHash()==loadedHash)throw new InvalidOperationException("Active reload fixture requires a new DLL");
                    Log("[활성 내리기 시험] "+RenderThreadScheduling.FixtureState);
                    // This explicit research command keeps playback alive across
                    // unload. Its run-owned process is normally quit afterwards.
                    // Ordinary reload still restores temporary autoplay normally.
                    autoChanged=false;reloadPending=true;EndBatch("활성 다시 불러오기");return false;
                default:
                    throw new Exception("모르는 명령: " + cmd);
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct POINT { public int x, y; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out WinRect r);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref WinPoint p);
        private struct WinRect { public int L, T, R, B; }
        private struct WinPoint { public int X, Y; }
        // 편집기에서 진짜 마우스로 타일을 누르거나 끈다: mouse floor <번호> [dx dy] | down | up | alt | altup | state
        private static string Mouse(scnEditor ed, string a)
        {
            if (ed == null) return "편집기가 아님"; var w = a.Split(' '); var h = GetForegroundWindow(); GetClientRect(h, out var rc);
            if (w[0] == "floor")
            {
                var f = ADOBase.lm.listFloors[int.Parse(w[1])]; var s = ed.camera.WorldToScreenPoint(f.transform.position); var pt = new WinPoint { X = Mathf.RoundToInt(s.x * rc.R / Screen.width), Y = Mathf.RoundToInt((Screen.height - s.y) * rc.B / Screen.height) };
                if (w.Length > 3) { pt.X += int.Parse(w[2]); pt.Y += int.Parse(w[3]); } ClientToScreen(h, ref pt); SetCursorPos(pt.X, pt.Y); return "타일 " + w[1] + " -> 화면 " + pt.X + "," + pt.Y + " 부모 " + (f.transform.parent ? f.transform.parent.name : "없음");
            }
            if (w[0] == "down") mouse_event(2, 0, 0, 0, UIntPtr.Zero); else if (w[0] == "up") mouse_event(4, 0, 0, 0, UIntPtr.Zero); else if (w[0] == "alt") keybd_event(0x12, 0, 0, UIntPtr.Zero); else if (w[0] == "altup") keybd_event(0x12, 0, 2, UIntPtr.Zero);
            var sel = new System.Text.StringBuilder(); foreach (var f in ed.selectedFloors) sel.Append(f.seqID).Append(' '); return a + " | 고른 타일 " + sel + "| 고른 장식 " + ed.selectedDecorations.Count + " | 카메라 " + ed.camera.transform.position.ToString("F2");
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        private static void AltTab()
        {
            const byte VK_MENU = 0x12, VK_TAB = 0x09; const uint KEYUP = 2;
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero); System.Threading.Thread.Sleep(30);
            keybd_event(VK_TAB, 0, 0, UIntPtr.Zero); System.Threading.Thread.Sleep(30);
            keybd_event(VK_TAB, 0, KEYUP, UIntPtr.Zero); System.Threading.Thread.Sleep(30);
            keybd_event(VK_MENU, 0, KEYUP, UIntPtr.Zero);
        }

        private static string Diff(string a, string b)
        {
            var x = a.Split(';'); var y = b.Split(';'); var d = new List<string>();
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++) if (x[i] != y[i]) d.Add(x[i] + " -> " + y[i]);
            return string.Join(", ", d.ToArray());
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); } catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        }

        private static bool finished;
        private static object ParseValue(Type t, string v)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (t == typeof(bool)) { string l = v.ToLowerInvariant(); return l == "true" || l == "1" || l == "on"; }
            if (t.IsEnum) return Enum.Parse(t, v, true);
            if (t == typeof(string)) return v;
            return Convert.ChangeType(v, t, inv);
        }

        private static void RestoreSets()
        {
#if DEV || AUTOTEST
            PerfOverlay.TestFreezeOutputSample(false);
#endif
            if (setOrig.Count == 0) return;
            foreach (var kv in setOrig) kv.Key.SetValue(Main.Config, kv.Value);
            setOrig.Clear();
            try { Main.ApplyConfig(); } catch (Exception ex) { Log("설정 되돌린 뒤 반영 실패: " + ex.Message); }
            Log("바꾼 설정 되돌림");
        }

        // keep 묶음의 끝: 게임은 켜 둔 채 결과 표시만 남기고 다음 autotest.txt 를 기다린다
#if DEV || AUTOTEST
        internal static void StopLiveDecoTest(string why) { Finish(why); }
#endif
        private static void EndBatch(string why)
        {
#if AUTOTEST
            DecoLoadAudit.Stop();
            FloorLoadAudit.Stop();
            LoadYProfile.Stop();
            SetupBench.Stop();
            BlendBench.Stop();
            GpuExactCensus.Stop();
            EngineKnob.Stop();
            PresentPath.Stop();
            ScriptPath.Stop();
#endif
            Occlude.Stop();
#if AUTOTEST
            DecoBake.FinishGpuMergeTest(why);
#endif
#if DEV || AUTOTEST
            HiddenDecoSynergy.Reset();
            LiveDecoGate2.Abort(why);
            LiveDeco.Stop();
            TightSpriteProbe.Stop();
            TileRender.Shutdown();
            FrameCompare.Stop();
            DirectRenderer.Stop(); DrProbe.Stop();
#endif
            if (finished) return;
            finished = true;
            EndRun();
            try { if (autoChanged) RDC.auto = prevAuto; } catch { }
            autoChanged = false;
            try { RestoreSets(); } catch (Exception ex) { Log("설정 되돌리기 실패: " + ex.Message); }
            Log("묶음 끝: " + why);
            steps = null;
            pollAt = Time.realtimeSinceStartup + 1f;
            try { File.WriteAllText(Path.Combine(modDir, "autotest.end"), why); } catch { }
            if (reloadPending)
            {
                reloadPending = false;
                ReloadNow = true;   // 다음 OnUpdate 맨 앞에서 Ctrl+F5 와 같이 (새 DLL 의 Init 이 다음 묶음을 받는다)
            }
        }

        private static void Finish(string why)
        {
#if AUTOTEST
            EngineKnob.Stop();
            PresentPath.Stop();
            ScriptPath.Stop();
#endif
            Occlude.Stop();
#if AUTOTEST
            DecoBake.FinishGpuMergeTest(why);
#endif
#if DEV || AUTOTEST
            HiddenDecoSynergy.Reset();
            LiveDecoGate2.Abort(why);
            TightSpriteProbe.Stop();
            TileRender.Shutdown();
            FrameCompare.Stop();
            DirectRenderer.Stop(); DrProbe.Stop();
            MatShare.Stop();
            LiveDeco.Stop();
#endif
#if DEV || AUTOTEST
            MicroBench.Cancel();
            InstBench.Cancel();
            MeshBench.Cancel();
            SortProbe.Cancel();
#endif
            if (keep) { EndBatch(why); return; }
            if (finished) return;
            finished = true;
            try { RestoreSets(); } catch { }
            EndRun();
            Log(why + " - 게임을 끕니다");
            steps = null;
            try { if (autoChanged) RDC.auto = prevAuto; } catch { }
            RestartAdvisor.ForceQuitNext();
            Application.Quit();
        }

        internal static string JsonBenchDiff(object a, object b, string path)
        {
            if (a == null || b == null) return a == null && b == null ? null : path + " null";
            if (a.GetType() != b.GetType()) return path + " type " + a.GetType().Name + "/" + b.GetType().Name;
            var da = a as System.Collections.Generic.Dictionary<string, object>;
            if (da != null)
            {
                var db = (System.Collections.Generic.Dictionary<string, object>)b; if (da.Count != db.Count) return path + " count";
                var ea = da.GetEnumerator(); var eb = db.GetEnumerator();
                while (ea.MoveNext()) { eb.MoveNext(); if (!string.Equals(ea.Current.Key, eb.Current.Key, StringComparison.Ordinal)) return path + " key"; var r = JsonBenchDiff(ea.Current.Value, eb.Current.Value, path + "." + ea.Current.Key); if (r != null) return r; }
                return null;
            }
            var la = a as System.Collections.Generic.List<object>;
            if (la != null) { var lb = (System.Collections.Generic.List<object>)b; if (la.Count != lb.Count) return path + " len"; for (int i = 0; i < la.Count; i++) { var r = JsonBenchDiff(la[i], lb[i], path + "[" + i + "]"); if (r != null) return r; } return null; }
            if (a is float) return BitConverter.ToInt32(BitConverter.GetBytes((float)a), 0) == BitConverter.ToInt32(BitConverter.GetBytes((float)b), 0) ? null : path + " float";
            return a.Equals(b) ? null : path + " value";
        }
    }
    // 맵 열기 시간표 (loadtl): 측정 전용, 자동 시험 빌드에만 있다.
    internal static class LoadTl
    {
        static Harmony hooks;
        static bool lateInstalled, tracingManager;
        static int remainingManagerCalls;
        static System.Reflection.MethodBase prepare, finishDecorations, play;
        static string managerWindow, measuredManagerWindow;
        static long managerStart;
        static int managerFrame, managerCall, managerDecorations, managerPartCount;
        static bool managerRefreshMask;
        static readonly (System.Reflection.MethodBase Method, long Time, bool Enter)[] managerParts
            = new (System.Reflection.MethodBase, long, bool)[128];
        static long t0;
        static int f0;
        internal static bool Active;
        internal static bool PrepPhases => Active && lateInstalled;
        static double Ms(long t) => (t - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        internal static void Start()
        {
            t0 = System.Diagnostics.Stopwatch.GetTimestamp(); f0 = Time.frameCount; Active = hooks != null; lastFrame = t0;
            remainingManagerCalls = 0; tracingManager = false;
        }
        internal static void Mark(string what) { if (Active) MarkAt(System.Diagnostics.Stopwatch.GetTimestamp(), Time.frameCount, what); }
        static void MarkAt(long time, int frame, string what)
            => Lg.I(string.Format("[열기 시간표] {0,8:F1}ms 프레임+{1} {2}", Ms(time), frame - f0, what));
        static long lastFrame;
        internal static void Frame()
        {
            if (!Active) return; long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double dt = (now - lastFrame) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; lastFrame = now;
            if (dt > 30) Mark(string.Format("긴 프레임 끝 {0:F0}ms", dt));
        }
        internal static void Stop() { Mark("열림 판정"); Active = false; remainingManagerCalls = 0; tracingManager = false; }
        internal static void Install(bool late)
        {
            if (hooks != null)
            {
                if (late) InstallLate();
                return;
            }
            hooks = new Harmony(Main.Entry.Info.Id + ".loadtl");
            var patched = new HashSet<System.Reflection.MethodBase>();
            void P(System.Reflection.MethodBase m, string name)
            {
                if (m == null) { Lg.I("[열기 시간표] 없음 " + name); return; }
                if (!patched.Add(m)) return;
                hooks.Hook(m, prefix: new HarmonyMethod(typeof(LoadTl), nameof(Pre)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(LoadTl), nameof(Fin)) { priority = Priority.Last });
            }
            P(AccessTools.Method(typeof(UnityEngine.SceneManagement.SceneManager), "LoadScene", new[] { typeof(string) }), "LoadScene");
            P(AccessTools.Method(typeof(scnGame), "Awake"), "Awake");
            P(AccessTools.Method(typeof(scnGame), "Start"), "Start");
            P(AccessTools.Method(typeof(scnGame), "LoadAndPlayLevel"), "LoadAndPlayLevel");
            P(AccessTools.Method(typeof(scnGame), "LoadLevel"), "LoadLevel");
            play = AccessTools.Method(typeof(scnGame), "Play");
            P(play, "Play");
            P(AccessTools.Method(typeof(scrController), "Awake"), "ctrl.Awake");
            P(AccessTools.Method(typeof(scrController), "Start"), "ctrl.Start");
            foreach (var n in new[] { "scrTextDecoration:MakeNewFontDictionary", "scrPlayerManager:ControllerAwake", "Persistence:GetSavedProgress", "PauseMenu:Awake", "PauseMenu:Start", "PauseMenu:OnEnable",
                "scrHitErrorMeter:Awake", "scrHitErrorMeter:UpdateLayout", "scrController:SaveDataSetup", "scrController:Awake_Rewind", "scrUIController:Awake", "scrUIController:Start",
                "scrConductor:Awake", "scrConductor:Start", "scrCamera:Awake", "scrCamera:Start", "scrLevelMaker:Awake", "scrDecorationManager:Awake", "scrVfxPlus:Awake", "scrVfxPlus:Start" })
            {
                var sp = n.Split(':'); var ty = TypeNames.Find(sp[0]);
                if (ty == null) { Lg.I("[열기 시간표] 형식 없음 " + sp[0]); continue; }
                foreach (var m in AccessTools.GetDeclaredMethods(ty)) if (m.Name == sp[1] && !m.IsAbstract && !m.ContainsGenericParameters) P(m, n);
            }
            prepare = AccessTools.DeclaredMethod(typeof(scnGame), "PrepVfx",
                new[] { typeof(List<scrFloor>), typeof(int), typeof(List<ADOFAI.LevelEvent>), typeof(bool) });
            P(prepare, "PrepVfx");
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += SceneLoaded;
            // 큰 단계에 붙은 패치(다른 모드 포함) 하나하나의 시간
            foreach (var big in new System.Reflection.MethodBase[] { play, AccessTools.Method(typeof(scnGame), "LoadAndPlayLevel"),
                prepare })
            {
                if (big == null) continue; var info = Harmony.GetPatchInfo(big); if (info == null) continue;
                foreach (var pt in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers))
                {
                    if (pt.owner == hooks.Id) continue;
                    try { P(pt.PatchMethod, pt.owner + ":" + pt.PatchMethod.Name); } catch (Exception ex) { Lg.I("[열기 시간표] 패치 감싸기 실패 " + pt.PatchMethod.Name + " " + ex.Message); }
                }
            }
            Application.onBeforeRender += BeforeRender;
            Camera.onPreRender += CameraPreRender;
            Camera.onPostRender += CameraPostRender;
            var manager = AccessTools.DeclaredMethod(typeof(scrDecorationManager), "LateUpdate");
            var owners = Harmony.GetPatchInfo(manager)?.Owners.ToArray() ?? Array.Empty<string>();
            hooks.Hook(manager,
                prefix: new HarmonyMethod(typeof(LoadTl), nameof(PreManager)) { priority = Priority.First, before = owners },
                finalizer: new HarmonyMethod(typeof(LoadTl), nameof(FinManager)) { priority = Priority.Last, after = owners });
            foreach (var n2 in new[] { "scrVfxPlus:ScrubToTime", "scrVfxPlus:Reset", "scrController:Update", "scrController:LateUpdate", "scnGame:LateUpdate", "scrConductor:Update", "scrCamera:LateUpdate", "scrCamera:Update" })
            {
                var sp = n2.Split(':'); var ty = TypeNames.Find(sp[0]); if (ty == null) continue;
                var m = AccessTools.DeclaredMethod(ty, sp[1]); if (m != null) hooks.Hook(m, prefix: new HarmonyMethod(typeof(LoadTl), nameof(PreLate)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(LoadTl), nameof(FinLate)) { priority = Priority.Last });
            }
            if (late) InstallLate();
        }
        static void InstallLate()
        {
            if (lateInstalled) return;
            lateInstalled = true;
            finishDecorations = AccessTools.DeclaredMethod(typeof(scrDecorationManager), "FinishUpdateDecorations");
            hooks.Hook(finishDecorations, finalizer: new HarmonyMethod(typeof(LoadTl), nameof(Fin)) { priority = Priority.Last });
            var manager = AccessTools.DeclaredMethod(typeof(scrDecorationManager), "LateUpdate");
            var info = Harmony.GetPatchInfo(manager);
            var methods = new HashSet<System.Reflection.MethodBase>();
            void Add(System.Reflection.MethodBase method, string owner)
            {
                if (method == null || !methods.Add(method)) return;
                try
                {
                    hooks.Hook(method, prefix: new HarmonyMethod(typeof(LoadTl), nameof(PreManagerPart)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(LoadTl), nameof(FinManagerPart)) { priority = Priority.Last });
                    if (owner != null) Lg.I("[열기 시간표] LateUpdate " + owner + " " + method.DeclaringType.Name + "." + method.Name);
                }
                catch (Exception ex) { Lg.I("[열기 시간표] LateUpdate 계측 실패 " + method.Name + " " + ex.Message); }
            }
            foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers))
                if (patch.owner != hooks.Id) Add(patch.PatchMethod, patch.owner);
            foreach (var name in new[] { "UpdateBordersSizes", "UpdateHitboxSizes", "UpdateDecorationTilingLateUpdate", "UpdateAlphaMaskCacheLateUpdate" })
                Add(AccessTools.DeclaredMethod(typeof(scrDecorationManager), name), null);
            Add(AccessTools.DeclaredMethod(typeof(SpriteAlphaMaskUtils), "RefreshMaskCache"), null);
            Add(AccessTools.DeclaredMethod(typeof(scrCamera), "CheckUpdateFrameRateScreen"), null);
            Add(AccessTools.DeclaredMethod(typeof(TightLate), "List"), null);
            Add(AccessTools.DeclaredMethod(typeof(TightLate), "Compatible"), null);
            Add(AccessTools.DeclaredMethod(typeof(Dormancy), "List"), null);
            Add(AccessTools.DeclaredMethod(typeof(LazySprite), "TilingPrefix"), null);
            Add(AccessTools.DeclaredMethod(typeof(DecoBake), "GpuLiveFrame"), null);
        }
        internal static void Uninstall()
        {
            Active = false; lateInstalled = false; remainingManagerCalls = 0; tracingManager = false;
            prepare = finishDecorations = play = null; managerWindow = measuredManagerWindow = null;
            Array.Clear(managerParts, 0, managerParts.Length);
            if (hooks == null) return;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= SceneLoaded;
            Application.onBeforeRender -= BeforeRender;
            Camera.onPreRender -= CameraPreRender;
            Camera.onPostRender -= CameraPostRender;
            hooks.UnpatchAll(hooks.Id);
            hooks = null;
        }
        static bool InFrameWindow => Active && Time.frameCount - f0 >= 56 && Time.frameCount - f0 <= 64;
        static void SceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode) => Mark("sceneLoaded " + scene.name + " " + mode);
        static void BeforeRender() { if (InFrameWindow) Mark("onBeforeRender"); }
        static void CameraPreRender(Camera camera) { if (InFrameWindow && camera != null) Mark("카메라 그리기 시작 " + camera.name); }
        static void CameraPostRender(Camera camera) { if (InFrameWindow && camera != null) Mark("카메라 그리기 끝 " + camera.name); }
        static void PreLate(System.Reflection.MethodBase __originalMethod) { if (InFrameWindow) Pre(__originalMethod); }
        static Exception FinLate(System.Reflection.MethodBase __originalMethod, Exception __exception) { if (InFrameWindow) Fin(__originalMethod, __exception); return __exception; }
        static void Pre(System.Reflection.MethodBase __originalMethod) { if (Active) Mark("> " + __originalMethod.DeclaringType.Name + "." + __originalMethod.Name); }
        static Exception Fin(System.Reflection.MethodBase __originalMethod, Exception __exception)
        {
            if (!Active) return __exception;
            Mark("< " + __originalMethod.DeclaringType.Name + "." + __originalMethod.Name);
            if (lateInstalled && __exception == null
                && (Equals(prepare, __originalMethod) || Equals(finishDecorations, __originalMethod) || Equals(play, __originalMethod)))
            {
                managerWindow = __originalMethod.Name;
                remainingManagerCalls = 3;
            }
            return __exception;
        }
        static void PreManager(scrDecorationManager __instance, out bool __state)
        {
            __state = Active && remainingManagerCalls > 0 && !tracingManager;
            if (__state)
            {
                tracingManager = true;
                measuredManagerWindow = managerWindow;
                managerCall = 4 - remainingManagerCalls--;
                managerFrame = Time.frameCount;
                managerDecorations = __instance.allDecorations?.Count ?? 0;
                managerRefreshMask = SpriteAlphaMaskUtils.doRefreshMaskCache;
                managerPartCount = 0;
                managerStart = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            else if (InFrameWindow && !tracingManager) Mark("> scrDecorationManager.LateUpdate");
        }
        static Exception FinManager(bool __state, bool __runOriginal, Exception __exception)
        {
            if (__state)
            {
                long end = System.Diagnostics.Stopwatch.GetTimestamp();
                tracingManager = false;
                // Print after taking the end timestamp so log I/O is outside the measured callback.
                MarkAt(managerStart, managerFrame, $"> scrDecorationManager.LateUpdate after={measuredManagerWindow} call={managerCall} decorations={managerDecorations} refreshMask={managerRefreshMask}");
                for (int i = 0; i < Math.Min(managerPartCount, managerParts.Length); i++)
                {
                    var part = managerParts[i];
                    MarkAt(part.Time, managerFrame, (part.Enter ? "> " : "< ") + part.Method.DeclaringType.Name + "." + part.Method.Name);
                }
                if (managerPartCount > managerParts.Length) MarkAt(end, managerFrame, "LateUpdate samples truncated");
                MarkAt(end, managerFrame, "< scrDecorationManager.LateUpdate original=" + __runOriginal);
            }
            else if (InFrameWindow && !tracingManager) Mark("< scrDecorationManager.LateUpdate");
            return __exception;
        }
        static void ManagerPart(System.Reflection.MethodBase method, bool enter)
        {
            if (!tracingManager) return;
            int i = managerPartCount++;
            if (i < managerParts.Length) managerParts[i] = (method, System.Diagnostics.Stopwatch.GetTimestamp(), enter);
        }
        static void PreManagerPart(System.Reflection.MethodBase __originalMethod) => ManagerPart(__originalMethod, true);
        static Exception FinManagerPart(System.Reflection.MethodBase __originalMethod, Exception __exception)
        { ManagerPart(__originalMethod, false); return __exception; }
    }
    // addbench 용 빈 컴포넌트(Awake 없음): AddComponent 자체 비용만
    internal sealed class AddBenchProbe : MonoBehaviour { }
}
