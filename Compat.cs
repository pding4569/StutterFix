using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityModManagerNet;

namespace StutterFix
{
    // 다른 모드와 겹치는 기능 알아채기.
    // Quartz(최적화 모듈)가 켜져 있으면 그 설정 파일(Mods/Quartz/UserData/Optimizer.json)을 읽어, 같은 일을 하는 기능끼리 겹치는지 본다.
    //   - 같은 함수를 두 모드가 고치면 순서에 따라 한쪽이 헛돌거나 두 번 일하므로, 겹치는 우리 기능은 쉬게 하고(Quartz 가 계속 하게) 화면에 알린다.
    //   - 메모리 정리(부드러운 GC)는 우리 쪽이 재시작 때 쌓인 양을 보고 정리를 건너뛰므로 둘 다 켜져 있어도 두 번 치우지는 않는다. 대신 Quartz 쪽은
    //     실패·재시작마다 치우므로 끄는 것을 권한다(화면에 안내만 하고 다른 모드 설정 파일은 건드리지 않는다).
    // 그리고 모드가 고친 게임 함수 중 다른 모드도 고치는 것을 로그에 한 번 남긴다(겹침 문제를 로그로 찾을 수 있게).
    internal static class Compat
    {
        internal static bool Quartz, QuartzOptimizer;
        internal static bool QSmoothGC, QCollectOnLoad, QPriority, QSkipIdleParticles, QPauseOffscreenParticles, QSkipNoOpFilters, QLeakGuard, QLossyTexture, QFastBloom, QCacheScreenScale, QRenderAllHitSounds;
        // Quartz 2.x 는 "quartz.module.optimizer", 3.0 알파부터 "quartz.feature.optimizer" 로 Harmony 소유자 이름이 바뀌었다.
        // 옛 이름만 찾으면 3.0 의 히트음 렌더러를 멈추지 못해, 두 모드가 같은 히트음을 모두 예약해 두 번 겹쳐 났다(2026-11-23).
        private static readonly string[] QuartzHitOwners = { "quartz.module.optimizer", "quartz.feature.optimizer" };
        private static bool IsQuartzHitOwner(string owner) => Array.IndexOf(QuartzHitOwners, owner) >= 0;
        private static readonly List<Patch> suspendedHitPostfixes = new List<Patch>();
        internal static bool HitSoundGuardReady = true;
        internal static string HitSoundGuardState = "inactive";

        // Suspend just the exact Quartz hit-sound postfix, retaining its registration
        // metadata. Never unpatch the optimizer owner wholesale. Return true when a
        // wrapper was changed: an already-running wrapper can still call its old postfix.
        internal static bool EnsureHitSoundGuard()
        {
            if (!HitSoundBatch.Enabled) return false;
            try
            {
                var target = AccessTools.Method(typeof(scrConductor), "PlayHitTimes");
                var info = Harmony.GetPatchInfo(target);
                var found = new List<Patch>();
                if (info != null) foreach (var p in info.Postfixes)
                {
                    if (!IsQuartzHitOwner(p.owner)) continue;
                    var method = p.PatchMethod;
                    if (method.Name != "Postfix" || method.DeclaringType == null ||
                        method.DeclaringType.Name != "PlayHitTimesPatch" ||
                        method.DeclaringType.DeclaringType?.Name != "HitSoundRendererPatches")
                        throw new NotSupportedException("unrecognized Quartz PlayHitTimes postfix");
                    foreach (var other in info.Postfixes)
                        if (other.PatchMethod == method && other.owner != p.owner)
                            throw new NotSupportedException("Quartz postfix also registered by another owner");
                    found.Add(p);
                }
                if (found.Count > 1) throw new NotSupportedException("multiple Quartz hit postfixes");
                foreach (var patch in found)
                {
                    suspendedHitPostfixes.Clear(); // A module reload replaces the previous registration.
                    suspendedHitPostfixes.Add(patch);
                    new Harmony(patch.owner).Unpatch(target, patch.PatchMethod);
                }
                HitSoundGuardReady = true;
                HitSoundGuardState = suspendedHitPostfixes.Count == 0 ? "no Quartz hit postfix" : "suspended exact Quartz postfix";
                return found.Count != 0;
            }
            catch (Exception ex) { HitSoundGuardReady = false; HitSoundGuardState = ex.Message; return false; }
        }
        internal static void ReleaseHitSoundGuard()
        {
            var target = AccessTools.Method(typeof(scrConductor), "PlayHitTimes");
            var mod = UnityModManager.FindMod("Quartz");
            if (mod != null && mod.Active)
                foreach (var patch in suspendedHitPostfixes)
                {
                    if (!Harmony.HasAnyPatches(patch.owner)) continue;
                    bool present = false;
                    var info = Harmony.GetPatchInfo(target);
                    if (info != null) foreach (var p in info.Postfixes)
                        if (p.owner == patch.owner && p.PatchMethod == patch.PatchMethod) present = true;
                    if (!present) new Harmony(patch.owner).Patch(target, postfix: new HarmonyMethod(patch.PatchMethod) {
                        priority = patch.priority, before = patch.before, after = patch.after, debug = patch.debug });
                }
            suspendedHitPostfixes.Clear();
            HitSoundGuardReady = true;
            HitSoundGuardState = "inactive";
        }
        // Quartz 3.0.0-alpha-5 (2026-11-30 자동 업데이트): 최적화의 '장식 병렬 불러오기'(ParallelDecorationLoading, 기본 켬)가 맵을 열기 전에
        // 장식 이미지를 UnityWebRequest 로 원본 크기·밉맵 전체로 먼저 불러와 게임의 이미지 칸에 넣는다. 그러면 이 모드의 이미지 미리 풀기가
        // 0장이 되어 큰 이미지 줄이기·깨진 이미지 건너뛰기·다 쓴 이미지 맡기기가 모두 빠진다.
        // PLUM MEGAMIX(긴 변 2048): 맵 열기 29.8 -> 54.3초, 535 -> 502 FPS, 끊김 1 -> 92번, 게임 메모리 21.7GB 까지.
        // 이 모드의 이미지 미리 풀기가 켜져 있을 때만 Quartz 의 ShouldPreload 를 false 로 돌린다(그 설정 파일과 다른 기능은 그대로).
        internal const string QuartzPreloadId = "StutterFix.QuartzPreload";
        private static readonly HashSet<MethodBase> preloadGuarded = new HashSet<MethodBase>();
        private static volatile bool assemblyLoaded;
        private static bool assemblyHook;
        internal static int QuartzPreloadsYielded;
        internal static bool QuartzPreloadGuarded => preloadGuarded.Count > 0;
        internal static void InstallQuartzPreloadGuard()
        {
            if (!assemblyHook) { AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad; assemblyHook = true; }
            assemblyLoaded = true;
            PumpQuartzPreloadGuard();
        }
        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args) { assemblyLoaded = true; }
        // 매 프레임 불리지만 새 어셈블리가 들어온 다음 한 번만 찾는다 (Quartz 는 런타임 DLL 을 따로, 업데이트 뒤 다시 불러온다).
        internal static void PumpQuartzPreloadGuard()
        {
            if (!assemblyLoaded) return;
            assemblyLoaded = false;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t;
                    try { t = asm.GetType("Quartz.Features.Optimizer.DecorationPreloader", false); } catch { continue; }
                    try
                    {
                        var xb = asm.GetType("Quartz.Features.Interop.XPerfectBridge", false);
                        var getter = xb?.GetProperty("Installed", BindingFlags.Static | BindingFlags.Public)?.GetGetMethod();
                        if (getter != null && getter.ReturnType == typeof(bool)) xperfectInstalled = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
                    }
                    catch { }
                    try { HiddenHit.Found(asm); } catch (Exception ex) { Lg.I("[판정 글자] 준비 실패: " + ex.Message); }
                    if (t == null) continue;
                    var m = AccessTools.Method(t, "ShouldPreload", new[] { typeof(string) });
                    if (m == null || m.ReturnType != typeof(bool) || preloadGuarded.Contains(m)) continue;
                    new Harmony(QuartzPreloadId).Patch(m, prefix: new HarmonyMethod(typeof(Compat), nameof(ShouldPreloadPrefix)));
                    preloadGuarded.Add(m);
                    Lg.I("[다른 모드] Quartz 장식 이미지 미리 불러오기: 이 모드의 이미지 미리 풀기가 켜져 있으면 이 모드가 맡음 (" + asm.GetName().Name + ")");
                }
            }
            catch (Exception ex) { Lg.I("[다른 모드] Quartz 장식 미리 불러오기 확인 실패: " + ex.Message); }
        }
        private static bool ShouldPreloadPrefix(ref bool __result)
        {
            if (!ImagePrefetch.Enabled) return true;
            __result = false; QuartzPreloadsYielded++;
            return false;
        }
        // Quartz 판정 글자(HideJudgements)는 XPerfectBridge 를 묻는다. XPerfect 모드가 없으면 '설치 안 됨' 으로 남아, 어셈블리가 새로
        // 로드될 때마다 모든 어셈블리 이름(GetName, CodeBase)을 다시 훑는다. 그 첫 훑기가 곡의 첫 판정 글자 프레임에서 일어났다
        // (PLUM MEGAMIX 곡 1.5초 89~115ms 프레임 중 약 36ms). 곡 밖에서 1초에 한 번 읽기 전용 Installed 를 불러 미리 훑게 한다.
        private static Func<bool> xperfectInstalled;
        private static float nextXPerfect;
        internal static void WarmQuartzXPerfect()
        {
            if (!Hitch.Calm) return;   // 골인·결과 연출 중에는 하지 않는다 (Harmony 조회 약 2ms)
            HiddenHit.Recheck();
            if (xperfectInstalled == null || UnityEngine.Time.realtimeSinceStartup < nextXPerfect) return;
            nextXPerfect = UnityEngine.Time.realtimeSinceStartup + 1f;
            try { xperfectInstalled(); } catch { xperfectInstalled = null; }
        }
        internal static void UninstallQuartzPreloadGuard()   // 패치 자체는 Main.Unload 의 HarmonyIds 로 풀린다
        {
            xperfectInstalled = null; HiddenHit.Release();
            if (assemblyHook) { AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad; assemblyHook = false; }
            preloadGuarded.Clear();
        }

        private static float nextRead = -100f;
        private static DateTime optTime;

        // PACL2: "메모리 최적화" 기능 + "이미지 손실 압축 허용" 이 켜져 있으면 이미지를 올릴 때마다 메인 스레드에서 압축한다
        // (MemoryOptimizerPatches.Texture2DApplyPrefix -> Texture2D.Compress(false), IL 확인). 이때 이미지 미리 풀기에서 미리 압축해 둔다.
        internal static bool Pacl2, Pacl2Lossy;
        private static DateTime pacl2Time;
        private static void RefreshPacl2()
        {
            try
            {
                var m = UnityModManager.FindMod("PACL2");
                Pacl2 = m != null && m.Active;
                if (!Pacl2) { Pacl2Lossy = false; pacl2Time = default(DateTime); return; }
                string f = Path.Combine(m.Path, "Settings.json");
                if (!File.Exists(f)) { Pacl2Lossy = false; return; }
                var t = File.GetLastWriteTimeUtc(f);
                if (t == pacl2Time) return;
                pacl2Time = t;
                string j = File.ReadAllText(f);
                bool feature = Regex.IsMatch(j, "\"MemoryOptimizer\"\\s*:\\s*\\{\\s*\"Enabled\"\\s*:\\s*true");
                Pacl2Lossy = feature && Flag(j, "AllowLossyCompression");
                Lg.I("[다른 모드] PACL2 메모리 최적화 " + (feature ? "켜짐" : "꺼짐") + ", 이미지 손실 압축 " + (Pacl2Lossy ? "켜짐 (이미지 미리 풀기에서 여러 코어로 미리 압축)" : "꺼짐"));
            }
            catch (Exception ex) { Lg.I("[다른 모드] PACL2 설정 읽기 실패: " + ex.Message); }
        }

        // 2초마다만 파일을 다시 본다 (설정 창에서 매 프레임 불려도 싸게)
        internal static void Refresh()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < nextRead) return;
            nextRead = now + 2f;
            RefreshPacl2();
            try
            {
                var m = UnityModManager.FindMod("Quartz");
                Quartz = m != null && m.Active;
                if (!Quartz) { QuartzOptimizer = false; SetAll(false); return; }
                string ud = Path.Combine(m.Path, "UserData");
                string installed = Path.Combine(Path.Combine(ud, "Module"), "installed.json");
                QuartzOptimizer = !File.Exists(installed) || Regex.IsMatch(File.ReadAllText(installed), "\"optimizer\"\\s*:\\s*\\{\\s*\"enabled\"\\s*:\\s*true");
                string opt = Path.Combine(ud, "Optimizer.json");
                if (!QuartzOptimizer || !File.Exists(opt)) { SetAll(false); return; }
                var t = File.GetLastWriteTimeUtc(opt);
                if (t == optTime) return;
                optTime = t;
                string j = File.ReadAllText(opt);
                QSmoothGC = Flag(j, "SmoothGC"); QCollectOnLoad = Flag(j, "CollectOnLevelLoad"); QPriority = Flag(j, "BoostProcessPriority");
                QSkipIdleParticles = Flag(j, "SkipIdleParticles"); QPauseOffscreenParticles = Flag(j, "PauseOffscreenParticles");
                QSkipNoOpFilters = Flag(j, "SkipNoOpScreenFilters"); QLeakGuard = Flag(j, "LeakGuard"); QLossyTexture = Flag(j, "LossyTextureCompression");
                QFastBloom = Flag(j, "FastBloom"); QCacheScreenScale = Flag(j, "CacheScreenScale");
                QRenderAllHitSounds = Flag(j, "RenderAllHitSounds");
                Lg.I("[다른 모드] Quartz 최적화: " + Describe());
            }
            catch (Exception ex) { Lg.I("[다른 모드] Quartz 설정 읽기 실패: " + ex.Message); }
        }

        private static void SetAll(bool v)
        {
            QSmoothGC = QCollectOnLoad = QPriority = QSkipIdleParticles = QPauseOffscreenParticles = QSkipNoOpFilters = QLeakGuard = QLossyTexture = QFastBloom = QCacheScreenScale = QRenderAllHitSounds = v;
            optTime = default(DateTime);
        }
        private static bool Flag(string json, string key) { return Regex.IsMatch(json, "\"" + key + "\"\\s*:\\s*true"); }

        internal static string Describe()
        {
            if (!Quartz) return "없음";
            if (!QuartzOptimizer) return "최적화 모듈 꺼짐";
            var on = new List<string>();
            if (QSmoothGC) on.Add("부드러운 GC"); if (QCollectOnLoad) on.Add("로드 시 힙 정리"); if (QPriority) on.Add("우선순위");
            if (QSkipIdleParticles) on.Add("변화 없는 파티클"); if (QPauseOffscreenParticles) on.Add("화면 밖 파티클"); if (QSkipNoOpFilters) on.Add("효과 없는 필터");
            if (QLeakGuard) on.Add("메모리 누수"); if (QLossyTexture) on.Add("텍스처 압축"); if (QFastBloom) on.Add("빠른 블룸"); if (QCacheScreenScale) on.Add("화면 크기 재조정");
            if (QRenderAllHitSounds) on.Add("히트음 예약 묶기");
            return on.Count > 0 ? string.Join(", ", on.ToArray()) : "켜진 것 없음";
        }

        // 설정 창에 보일 겹침 안내 (한 줄씩)
        internal static List<string> Notes()
        {
            Refresh();
            var n = new List<string>();
            var c = Main.Config;
            if (Pacl2Lossy)
                n.Add(c.ImagePrefetch
                    ? SettingsWindow.T("PACL2 '이미지 손실 압축': PACL2 는 이미지를 한 장씩 메인 스레드에서 압축해 맵 불러오기가 느려집니다(Arche 11.5초). 이 모드가 이미지 미리 풀기에서 여러 코어로 미리 압축해 대신 넣습니다.",
                        "PACL2 'lossy image compression': PACL2 compresses images one at a time on the main thread, slowing level loads (Arche 11.5 s). This mod pre-compresses them on several cores during parallel image loading and hands the result over.")
                    : SettingsWindow.T("PACL2 '이미지 손실 압축': 맵 불러오기가 느려집니다. '맵 불러오기' 페이지의 '이미지 빠르게 불러오기' 를 켜면 여러 코어로 미리 압축합니다.",
                        "PACL2 'lossy image compression' slows level loads. Turn on 'Parallel image loading' to pre-compress on several cores."));
            if (Quartz && QuartzOptimizer && QLossyTexture)
                n.Add(SettingsWindow.T("Quartz '손실 텍스처 압축': 이미지를 한 장씩 메인 스레드에서 불러와 압축하고 이 모드의 이미지 미리 풀기도 건너뜁니다. 끄고 저사양 페이지의 '이미지 압축해서 불러오기' 를 쓰는 것을 권합니다.",
                    "Quartz 'Lossy texture compression' loads and compresses images one at a time on the main thread and bypasses this mod's parallel loading. Turn it off and use 'Compress images on load' on the Low-end page instead."));
            if (!Quartz || !QuartzOptimizer) return n;
            if (QuartzPreloadGuarded && c.ImagePrefetch)
                n.Add(SettingsWindow.T("장식 이미지 불러오기: Quartz '장식 병렬 불러오기' 대신 이 모드의 이미지 미리 풀기가 맡습니다(큰 이미지 줄이기·깨진 이미지 건너뛰기를 위해).",
                    "Decoration image loading: this mod's parallel image loading handles it instead of Quartz 'Parallel decoration loading' (for large-image downscaling and broken-image handling)."));
            if (QSmoothGC && c.GcPause)
                n.Add(SettingsWindow.T("메모리 정리: Quartz '부드러운 GC' 와 같은 일을 합니다. 둘 다 켜 두어도 문제는 없지만, Quartz 쪽은 실패·재시작마다 정리해서 재시작이 느려질 수 있습니다. Quartz 쪽을 끄는 것을 권합니다 (이 모드는 쌓인 양이 적으면 건너뜁니다).",
                    "Memory cleanup: same job as Quartz 'Smooth GC'. Both on is safe, but Quartz cleans on every fail/restart, which can slow restarts. Turning Quartz's off is recommended (this mod skips when little has built up)."));
            if (QPriority && c.LowPriority)
                n.Add(SettingsWindow.T("게임 우선순위: Quartz '프로세스 우선순위 높이기' 와 겹칩니다. 이 모드 쪽(높음)이 적용되고, 끄면 Quartz 설정으로 돌아갑니다.",
                    "Game priority: overlaps Quartz 'Boost process priority'. This mod's (High) applies; turning it off returns to Quartz's."));
            if (QSkipIdleParticles)
                n.Add(SettingsWindow.T("변화 없는 파티클 갱신 건너뛰기: Quartz 가 이미 하고 있어 이 모드 쪽은 쉽니다.", "Idle particle updates: Quartz already does this, so this mod's version is idle."));
            if (QPauseOffscreenParticles && c.LowPauseParticles)
                n.Add(SettingsWindow.T("화면 밖 파티클 멈추기: Quartz 가 이미 하고 있어 이 모드 쪽은 쉽니다.", "Pause off-screen particles: Quartz already does this, so this mod's version is idle."));
            return n;
        }

        // 모드가 고친 게임 함수 중 다른 모드도 고친 것 (게임이 켜지고 조금 뒤 한 번 로그에 남긴다)
        internal static string SharedSummary = "";          // 모드별 곳 수 (예: "Quartz 12곳, PACL2 3곳")
        internal static List<string> SharedDetail = new List<string>();
        // Harmony 주인 이름을 모드 이름으로 줄인다 (quartz.module.optimizer -> Quartz, "JAPatch: PACL2.Features..." -> PACL2)
        private static string ModName(string owner)
        {
            string o = owner;
            if (o.StartsWith("JAPatch: ", StringComparison.Ordinal)) o = o.Substring(9);
            int dot = o.IndexOf('.');
            string head = dot > 0 ? o.Substring(0, dot) : o;
            if (head.Equals("quartz", StringComparison.OrdinalIgnoreCase)) return "Quartz";
            if (head.Equals("adofai_tweaks", StringComparison.OrdinalIgnoreCase)) return "AdofaiTweaks";
            return head;
        }
        private static bool logged;
        // 한 번에 다 하면 패치 정보 역직렬화로 42ms 멈췄다(scam 곡 끝 205.7초, 2026-11-24 dropscan). 프레임마다 조금씩 한다.
        private static List<MethodBase> sharedTodo;
        private static int sharedPos;
        private static readonly List<string> sharedFound = new List<string>();
        private static readonly SortedDictionary<string, int> sharedMods = new SortedDictionary<string, int>();
        internal static void LogSharedPatches()
        {
            if (logged) return;
            try
            {
                if (sharedTodo == null) { sharedTodo = new List<MethodBase>(Harmony.GetAllPatchedMethods()); sharedPos = 0; return; }
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), limit = System.Diagnostics.Stopwatch.Frequency / 2000;   // 프레임당 0.5ms
                while (sharedPos < sharedTodo.Count)
                {
                    var m = sharedTodo[sharedPos++];
                    var info = Harmony.GetPatchInfo(m);
                    if (info != null)
                    {
                        bool mine = false; var others = new HashSet<string>();
                        foreach (var o in info.Owners) { if (o.StartsWith("StutterFix", StringComparison.OrdinalIgnoreCase)) mine = true; else others.Add(o); }
                        if (mine && others.Count > 0)
                        {
                            sharedFound.Add((m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name + " (" + string.Join(", ", new List<string>(others).ToArray()) + ")");
                            foreach (var o in others) { string k = ModName(o); int c; sharedMods.TryGetValue(k, out c); sharedMods[k] = c + 1; }
                        }
                    }
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - t0 > limit) return;
                }
                logged = true; sharedTodo = null;
                var parts = new List<string>(); foreach (var kv in sharedMods) parts.Add(kv.Key + " " + kv.Value + "곳");
                SharedSummary = string.Join(", ", parts.ToArray());
                SharedDetail = new List<string>(sharedFound);
                Lg.I("[다른 모드] 같은 게임 함수를 고치는 곳 " + sharedFound.Count + "개" + (sharedFound.Count > 0 ? ": " + string.Join(" | ", sharedFound.ToArray()) : ""));
            }
            catch (Exception ex) { logged = true; sharedTodo = null; Lg.I("[다른 모드] 겹침 확인 실패: " + ex.Message); }
        }
    }
}
