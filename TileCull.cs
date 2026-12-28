using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.LowLevel;

namespace StutterFix
{
    // 화면 밖 타일 끄기 (타일이 많은 맵).
    //
    // 2026-09-28 측정(9만 타일 시험 맵, 플레이어용): 5천 타일 맵 402 FPS 대 9만 타일 295 FPS. 늘어난 CPU 0.9ms 는 거의 다 유니티가
    // 카메라 4개마다 모든 타일 렌더러를 "보이나?" 검사하는 값이었다(카메라별 메인 스레드 시간 +0.84ms). 먼 타일 렌더러를 enabled=false 로
    // 하면 유니티 검사 목록에서 빠져 380 FPS (forceRenderingOff 는 목록에 남아 333 FPS 뿐).
    //
    // 방법: 타일 루트의 MeshRenderer(타일 모양, 메인 카메라만 그림)를 칸(8x8) 격자에 넣고, 매 프레임 카메라 이동이 다 끝난 뒤
    // (PostLateUpdate 맨 앞, 그리기 전) 카메라가 볼 수 있는 원(회전해도 되게) + 여유를 덮는 칸만 켠다. 칸이 바뀐 곳만 켜고 끈다.
    //   화면: 꺼 둔 타일은 그 순간 카메라 검사 범위 밖이라 원래도 안 그려진다. 켜는 것은 그리기 전이다.
    //   게임이 보는 상태: isVisible·OnBecameVisible/Invisible 은 원래도 화면 밖에서 false 라 같다(켤 때는 아직 화면 밖).
    //     게임·다른 모드가 렌더러 enabled 를 읽고 쓰는 곳(게임 시작 때 모든 어셈블리를 훑어 찾음, 약 200곳)은 꺼 둔 타일에 대해
    //     게임이 원하는 값을 따로 기억해 돌려주고, 켤 때 그 값으로 되돌린다.
    //   타일이 움직이거나 모양이 바뀌면(트랙 이동·등장·사라짐 효과, 타일 회전·리셋, 메시 다시 만들기, 타일 스크립트가 도는 것) 바로 켜고
    //     한동안 관리에서 뺀다. 1초 넘게 안 움직이면 새 크기로 다시 넣는다.
    //   곡 중에만, 타일이 MinFloors 개 이상인 맵에서만. 곡이 끝나거나 장면·타일이 다시 만들어지면 전부 원래대로 켠다.
    //   안전장치: 이 단계가 한 프레임이라도 안 돌면(다른 모드가 PlayerLoop 를 바꾸는 등) 곧바로 전부 켜고 멈춘다.
    // 개발자용 검증(tilecull-verify.txt): 메인 카메라 그리기 직전마다, 꺼 둔 타일 중 실제 카메라 화면과 겹치는 것, 꺼 둔 뒤 움직인 것을 센다.
    //   자동 시험 culltest: 지금 상태로 한 번, 전부 켠 상태로 한 번 메인 카메라를 그려 픽셀을 비교한다.
    internal static class TileCull
    {
        internal static bool Enabled = true;
        internal static int MinFloors = 3000;
        internal static bool Verify;
        internal static bool Ready;           // 렌더러 enabled 호출을 모두 바꿔 끼웠음
        internal static bool ForceOff;        // (개발자용 자동 시험 tilecull off) 비교 측정용
        private static bool active, blocked;   // blocked: 곡 도중 멈췄으면 다음 곡까지 다시 시작하지 않는다
        private const float Cell = 8f;

        // ── 타일 목록 (곡마다 새로 만든다) ──
        private static scrFloor[] fl = new scrFloor[0];
        private static Renderer[] rend = new Renderer[0];
        private static Bounds[] bnd = new Bounds[0];
        private static byte[] st = new byte[0];      // 0 관리(켜짐), 1 꺼 둠, 2 관리 밖(움직임·모양 바뀜·너무 큼), 3 대상 아님, 4 움직이기 시작했지만 아직 꺼 둠(LazyPin)
        private static bool[] want = new bool[0];    // 꺼 둔 동안 게임이 원하는 enabled
        // 타일 발광(topGlow, 자식 SpriteRenderer)도 같이 끈다. 평소 알파 0 이어도 켜져 있으면 카메라마다 컬링 목록에 들어간다
        // (HELLO 130초: 타일 14,721개 중 발광 활성 9,712개, 그중 보이는 것 64개). culled 사전에는 -(i+1) 로 넣는다.
        internal static bool CullGlow = true;
        private static Renderer[] glowR = new Renderer[0];
        private static bool[] wantGlow = new bool[0];
        private static int[] cover = new int[0];     // 이 타일을 덮는 켜진 칸 수
        private static int[] quiet = new int[0];     // 관리 밖 타일: 안 움직인 검사 횟수
        private static readonly Dictionary<long, List<int>> cells = new Dictionary<long, List<int>>();
        private static readonly Dictionary<Renderer, int> culled = new Dictionary<Renderer, int>(RefEq<Renderer>.I);
        private static readonly Dictionary<GameObject, int> byGo = new Dictionary<GameObject, int>(RefEq<GameObject>.I);
        private static readonly List<int> outList = new List<int>();
        private static readonly Dictionary<scrFloor, int> floorIndex = new Dictionary<scrFloor, int>(RefEq<scrFloor>.I);
        // 지금 렌더러를 꺼 둔(화면 밖) 타일인가 (RecolorDefer 가 엔진 호출을 미룰 수 있는지 묻는다)
        internal static bool IsCulled(scrFloor f) { int i; return active && floorIndex.TryGetValue(f, out i) && (st[i] == 1 || st[i] == 4); }
        internal static bool IsCulledAt(int i, scrFloor f) { return active && i < fl.Length && ReferenceEquals(fl[i], f) && (st[i] == 1 || st[i] == 4); }
        private static int rx0, ry0, rx1, ry1;   // 지금 켠 칸 범위 (포함)
        private static bool haveRect;
        private static int lastStep = -10, frames;
        internal static long Culls, Unculls, Pins, Violations, Moved, ReadHits;
        internal static string Counters { get { return "끔 " + Culls + " 켬 " + Unculls + " 관리에서 뺌 " + Pins + " 미룬 메시 갱신에 그대로 둠 " + DeferMeshKept + " 칠하기 넘김 " + PaintSkips + " 천천히 켬 " + LazyDrained + "(화면 근처라 바로 " + LazyNear + ", 가장 많이 밀림 " + LazyMax + ") 직접 그리기 전 먼저 함 " + EarlySteps + "(먼저 칠한 조각 " + EarlyPaints + ")" + (Verify ? " | 검증: 화면과 겹친 꺼진 타일 " + Violations + " 꺼진 채 움직인 타일 " + Moved + " 천천히 켜는 중 확인 " + VerifyLazy + " 그중 경계 상자 다름 " + BoundsBad + "(최대 " + boundsWorst.ToString("G3") + ") 겹친 것 중 천천히 켜는 중 " + ViolationsLazy : ""); } }

        private sealed class RefEq<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly RefEq<T> I = new RefEq<T>();
            public bool Equals(T a, T b) { return ReferenceEquals(a, b); }
            public int GetHashCode(T o) { return RuntimeHelpers.GetHashCode(o); }
        }

        // ── 렌더러 enabled 바꿔 끼우기 ──
        public static void SetEnabled(Renderer r, bool v)
        {
            int i;
            if (culled.Count > 0 && culled.TryGetValue(r, out i)) { if (i >= 0) want[i] = v; else wantGlow[-i - 1] = v; ReadHits++; return; }
            r.enabled = v;
        }
        public static bool GetEnabled(Renderer r)
        {
            int i;
            if (culled.Count > 0 && culled.TryGetValue(r, out i)) { ReadHits++; return i >= 0 ? want[i] : wantGlow[-i - 1]; }
            return r.enabled;
        }

        private static readonly MethodInfo setE = typeof(Renderer).GetProperty("enabled").GetSetMethod();
        private static readonly MethodInfo getE = typeof(Renderer).GetProperty("enabled").GetGetMethod();
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo mi)
                {
                    if (mi == setE) { ins.opcode = OpCodes.Call; ins.operand = typeof(TileCull).GetMethod(nameof(SetEnabled)); }
                    else if (mi == getE) { ins.opcode = OpCodes.Call; ins.operand = typeof(TileCull).GetMethod(nameof(GetEnabled)); }
                }
                yield return ins;
            }
        }

        // 모든 어셈블리(유니티·시스템·하모니·UMM·이 모드 제외)에서 Renderer.enabled 를 부르는 함수 찾기: 백그라운드, 결과는 파일에 캐시
        private static Harmony harmony;
        private static volatile List<MethodBase> found;
        private static int patchAt, patchFail, patchFrames;
        private static long patchMs, patchWorst;
        private static string cachePath;
        internal static void Install(Harmony h, string modDir)
        {
            harmony = h;
            gen++; shut = false; Ready = false; found = null; patchAt = 0; patchFail = 0; loopLost = false; blocked = needReset = false; pauseDepth = 0;
            cachePath = Path.Combine(modDir, "tilecull-scan.txt");
            var patchMover = new HarmonyMethod(typeof(TileCull), nameof(PinSelf));
            // 타일을 움직이거나 모양을 바꾸는 곳
            foreach (var n in new[] { "TweenRotation", "SetRotation", "ResetToLevelStart" })
            {
                var m = AccessTools.Method(typeof(scrFloor), n);
                if (m != null) h.Hook(m, prefix: patchMover);
            }
            // 타일 스크립트(Update/LateUpdate)는 위치·회전·크기·메시를 바꾸지 않는다(IL 확인: 색·투명도·아이콘·발광만).
            // 예전에는 스크립트가 돌면 관리에서 뺐는데(켜진 타일마다 매 프레임 2번 gameObject 읽기), 지금은 미뤄 둔 색 바꾸기만 먼저 적용한다.
            var script = new HarmonyMethod(typeof(TileCull), nameof(ScriptPrefix));
            foreach (var n in new[] { "LateUpdate", "Update" })
            {
                var m = AccessTools.Method(typeof(scrFloor), n);
                if (m != null) h.Hook(m, prefix: script);
            }
            var fm = TypeNames.Find("FloorMesh");
            if (fm != null) foreach (var n in new[] { "GenerateMesh", "UpdateMesh" }) { var m = AccessTools.Method(fm, n); if (m != null) h.Hook(m, prefix: new HarmonyMethod(typeof(TileCull), nameof(PinComp))); }
            foreach (var tn in new[] { "ffxFloorAppearPlus", "ffxFloorDisappearPlus" })
            {
                var t = TypeNames.Find(tn);
                if (t == null) continue;
                foreach (var n in new[] { "StartEffect", "ScrubToTime", "FloorSetup" }) { var m = AccessTools.DeclaredMethod(t, n); if (m != null) h.Hook(m, prefix: new HarmonyMethod(typeof(TileCull), nameof(PinFx))); }
            }
            foreach (var m in typeof(ffxMoveFloorPlus).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (m.Name.Contains("TweenFloor")) h.Hook(m, prefix: new HarmonyMethod(typeof(TileCull), nameof(PinArg)));
            var manual = AccessTools.Method(typeof(scrCamera), "UpdateCustomFrameRateScreen");
            if (manual != null) h.Hook(manual, prefix: new HarmonyMethod(typeof(TileCull), nameof(BeforeManualRender)));
            // 타일이 다시 만들어지거나 장면이 초기화되면 전부 켜고 멈춘다
            // 타일 다시 만들기·장면 초기화: 하는 동안만 전부 켜 두고, 끝나면 새 상태로 다시 시작
            var pause = new HarmonyMethod(typeof(TileCull), nameof(PauseHook));
            var resume = new HarmonyMethod(typeof(TileCull), nameof(ResumeHook));
            h.Hook(AccessTools.Method(typeof(scrLevelMaker), "MakeLevel"), prefix: pause, finalizer: resume);
            h.Hook(AccessTools.Method(typeof(scnGame), "ResetScene"), prefix: pause, finalizer: resume);
            var sw = AccessTools.Method(typeof(scnEditor), "SwitchToEditMode");
            if (sw != null) h.Hook(sw, prefix: new HarmonyMethod(typeof(TileCull), nameof(ExitHook)), finalizer: new HarmonyMethod(typeof(TileCull), nameof(ExitDone)));
            new System.Threading.Thread(Scan) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
        }

        private static bool Skip(string an)
        {
            return an.StartsWith("Unity") || an.StartsWith("System") || an == "mscorlib" || an == "netstandard" || an.StartsWith("Mono.") || an.Contains("Harmony")
                // UMM reload renames the next assembly StutterFix1, StutterFix2,
                // ... . Rewriting our own SetEnabled would call itself forever.
                || an == "UnityModManager" || OwnAssembly(an) || an.StartsWith("Microsoft.") || an.StartsWith("DOTween") || an.StartsWith("Newtonsoft");
        }
        private static bool OwnAssembly(string name) => name != null && name.StartsWith("StutterFix", StringComparison.Ordinal);

#if AUTOTEST
        // Explicit reload check only; never scans Harmony patches per frame.
        internal static string ReloadPatchAudit()
        {
            int external=0,own=0;
            foreach(var original in Harmony.GetAllPatchedMethods())
            {
                var info=Harmony.GetPatchInfo(original);
                if(info==null)continue;
                foreach(var patch in info.Transpilers)
                    if(patch.PatchMethod?.DeclaringType?.FullName==typeof(TileCull).FullName)
                    {
                        if(OwnAssembly(original.DeclaringType?.Assembly.GetName().Name))own++;
                        else external++;
                    }
            }
            if(own!=0 || external==0)throw new InvalidOperationException("TileCull self-patch/nonempty external patch contract: "+own+"/"+external);
            return "[TileCull reload] own_transpilers="+own+" external_transpilers="+external
                +" current_module="+typeof(TileCull).Assembly.GetName().Name+" mvid="+typeof(TileCull).Assembly.ManifestModule.ModuleVersionId;
        }
#endif

        // 게임을 켠 채 모드를 다시 불러왔나(Ctrl+F5): 옛 StutterFix 어셈블리가 이미 올라와 있다. 정적 값이 새것이라 gen 으로는 모른다.
        private static readonly bool Reloaded = Array.FindAll(AppDomain.CurrentDomain.GetAssemblies(), x => x.GetName().Name == typeof(TileCull).Assembly.GetName().Name).Length > 1;
        private static int gen;   // 설치 세대: 해제 뒤 끝난 옛 훑기 결과를 쓰지 않게
        private static void Scan()
        {
            int g = gen;
            try
            {
                if (g == 1 && !Reloaded) System.Threading.Thread.Sleep(8000);   // 모드들이 다 올라온 뒤 (다시 켤 때는 이미 다 올라와 있다)
                var asms = new List<Assembly>();
                var key = new System.Text.StringBuilder();
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.IsDynamic || Skip(a.GetName().Name)) continue;
                    asms.Add(a);
                    key.Append(a.GetName().Name).Append(':').Append(a.ManifestModule.ModuleVersionId).Append(';');
                }
                var list = new List<MethodBase>();
                // 캐시: 같은 어셈블리 묶음이면 지난번 결과
                try
                {
                    if (File.Exists(cachePath))
                    {
                        var lines = File.ReadAllLines(cachePath);
                        if (lines.Length > 0 && lines[0] == key.ToString())
                        {
                            var byName = new Dictionary<string, Assembly>();
                            foreach (var a in asms) byName[a.GetName().Name] = a;
                            for (int i = 1; i < lines.Length; i++)
                            {
                                var p = lines[i].Split('|');
                                Assembly a;
                                if (p.Length == 2 && byName.TryGetValue(p[0], out a)) list.Add(a.ManifestModule.ResolveMethod(int.Parse(p[1])));
                            }
                            if (g == gen) found = list;
                            return;
                        }
                    }
                }
                catch { list.Clear(); }
                var sw = Stopwatch.StartNew();
                var sb = new System.Text.StringBuilder(key.ToString());
                foreach (var asm in asms)
                {
                    Type[] types;
                    try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                    var mod = asm.ManifestModule;
                    var cache = new Dictionary<int, bool>();
                    foreach (var t in types)
                    {
                        if (t == null) continue;
                        MethodBase[] ms;
                        try
                        {
                            var l = new List<MethodBase>();
                            l.AddRange(t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
                            l.AddRange(t.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
                            ms = l.ToArray();
                        }
                        catch { continue; }
                        foreach (var m in ms)
                        {
                            MethodBody body;
                            try { body = m.GetMethodBody(); } catch { continue; }
                            if (body == null) continue;
                            var il = body.GetILAsByteArray();
                            for (int i = 0; i + 4 < il.Length; i++)
                            {
                                if (il[i] != 0x28 && il[i] != 0x6F) continue;
                                int tok = BitConverter.ToInt32(il, i + 1);
                                int kind = tok >> 24;
                                if (kind != 0x0A && kind != 0x06) continue;
                                bool hit;
                                if (!cache.TryGetValue(tok, out hit)) { try { var mb = mod.ResolveMethod(tok); hit = mb == setE || mb == getE; } catch { hit = false; } cache[tok] = hit; }
                                if (hit) { list.Add(m); sb.Append('\n').Append(asm.GetName().Name).Append('|').Append(m.MetadataToken); break; }
                            }
                        }
                    }
                }
                try { File.WriteAllText(cachePath, sb.ToString()); } catch { }
                scanMs = sw.ElapsedMilliseconds;
                if (g == gen) found = list;
            }
            catch (Exception ex) { scanError = ex.Message; found = new List<MethodBase>(); patchFail = 1; }
        }
        private static long scanMs = -1;
        private static string scanError = "";

        // OnUpdate 에서: 찾은 함수를 곡 밖에서 조금씩 바꿔 끼운다 (한 프레임 8개), 그리고 안전장치
        internal static void Tick()
        {
            if (shut) return;
            if (active && lastStep < Time.frameCount - 1) { StopAll(); Lg.I("[화면 밖 타일] 단계가 한 프레임 안 돌아 전부 켜고 멈춤"); loopLost = true; }
            // 곡 중에는 걸지 않는다. 단 모드를 막 다시 켠 때는 건다: 이미 켜느라 멈춘 참이고, 게임 화면의 다시 하기는 곡이 바로 이어져
            // 곡 밖인 프레임이 없어서 곡에서 나갈 때까지 안 걸렸다(2026-12-20, HELLO 패치 520/718).
            if (Ready || found == null || (Hitch.Playing && gen == 1)) return;
            var list = found;
            var psw = Stopwatch.StartNew();
            // 맵을 불러오는 중에만 한다(한 번에 0.7초쯤, 큰 함수 하나가 90ms): 메뉴·편집 화면에서 끊기지 않게
            if (!PerfOverlay.InLoading && gen == 1 && !Reloaded) return;   // 다시 켠 직후에는 바로 한다: 지금 열려 있는 맵에서도 돌아오게
            PatchTurbo.On();   // 함수 약 200개를 다시 만드는 동안만
            try
            {
            for (; patchAt < list.Count && psw.ElapsedMilliseconds < 1000; patchAt++)
            {
                var m = list[patchAt];
                if (m == null || m.ContainsGenericParameters || (m.DeclaringType != null && m.DeclaringType.ContainsGenericParameters)) continue;
                // Also reject stale/cached own entries at the final patch boundary.
                if (OwnAssembly(m.DeclaringType?.Assembly.GetName().Name)) continue;
                try { harmony.Hook(m, transpiler: new HarmonyMethod(typeof(TileCull), nameof(Transpiler))); }
                catch (Exception ex) { patchFail++; if (Edition.Dev) Lg.I("[화면 밖 타일] 바꿔 끼우기 실패 " + m.DeclaringType + "." + m.Name + ": " + ex.Message); }
            }
            }
            finally { PatchTurbo.Off(); }
            patchMs += psw.ElapsedMilliseconds; patchFrames++; if (psw.ElapsedMilliseconds > patchWorst) patchWorst = psw.ElapsedMilliseconds;
            if (patchAt >= list.Count)
            {
                Ready = patchFail == 0;
                needReset = Hitch.Playing;   // 곡 중에 걸었으면 이미 움직이던 타일을 모른다: 타일이 처음 상태로 돌아간 뒤에 시작
                InstallLoop();
                Lg.I("[화면 밖 타일] 렌더러 켜기/끄기 부르는 함수 " + list.Count + "개 바꿔 끼움, 세대 " + gen + (scanMs >= 0 ? " (훑기 " + scanMs + "ms)" : " (지난 결과)")
                    + ", " + patchFrames + "프레임에 나눠 " + patchMs + "ms, 한 프레임 최대 " + patchWorst + "ms"
                    + (patchFail > 0 ? " - 실패 " + patchFail + "개라 쓰지 않음 " + scanError : ""));
                found = null;
            }
        }
        private static bool loopLost, needReset;

        // ── PlayerLoop: PostLateUpdate 맨 앞 ──
        private struct TileCullStep { }
        private static void InstallLoop()
        {
            var root = PlayerLoop.GetCurrentPlayerLoop();
            var subs = root.subSystemList;
            for (int i = 0; i < subs.Length; i++)
            {
                if (subs[i].type != typeof(UnityEngine.PlayerLoop.PostLateUpdate)) continue;
                var list = new List<PlayerLoopSystem>(subs[i].subSystemList ?? new PlayerLoopSystem[0]);
                if (list.Exists(s => s.type == typeof(TileCullStep))) return;
                list.Insert(0, new PlayerLoopSystem { type = typeof(TileCullStep), updateDelegate = Step });
                subs[i].subSystemList = list.ToArray();
                root.subSystemList = subs;
                PlayerLoop.SetPlayerLoop(root);
                return;
            }
        }

        // ── 매 프레임 ──
        internal static bool PaintAfter = true;
        internal static long PaintSkips;
        private static int paintSkips;
        // 이 프레임의 나눠 칠하기를 Step 이 맡는가 (모드 OnUpdate 가 묻는다). Step 이 멈추거나 안 돌면 OnUpdate 가 예전처럼 칠한다.
        internal static bool PaintsThisFrame { get { return PaintAfter && active && Hitch.Playing && lastStep >= Time.frameCount - 1; } }

        // 게임의 "프레임 속도 바꾸기" 효과(scrCamera.UpdateCustomFrameRateScreen)는 LateUpdate 에서 메인 카메라를 직접 그려 그 그림을 계속 보여 준다.
        // 이 단계(PostLateUpdate)보다 앞이라, 카메라가 확 멀어진 프레임에는 새로 보일 타일이 꺼진 채 그려졌다(HELLO 172.045초 44개, 2026-12-20 검증). 그리기 바로 전에 한 번 먼저 한다.
        // 그 그림은 다음 직접 그리기까지 화면에 남으므로, 나눠 칠하던 색도 남기지 않고 먼저 다 칠한다(반쯤 칠한 타일이 여러 프레임 보이지 않게).
        internal static long EarlySteps, EarlyPaints;
        private static bool early, earlyPainted;
        public static void BeforeManualRender()
        {
            try
            {
                earlyPainted = RecolorSplit.Pending > 0;
                if (earlyPainted) { EarlyPaints += RecolorSplit.Pending; RecolorSplit.FlushAll(); }
                if (active) { early = true; EarlySteps++; Step(); }
                else if (earlyPainted) RecolorDefer.AfterStep(true, true);
            }
            catch (Exception ex) { Lg.I("[화면 밖 타일] 직접 그리기 전 처리 실패: " + ex.Message); }
            finally { early = false; earlyPainted = false; }
        }

        // 편집기 재생 준비가 막 끝났다: 타일 등록과 첫 숨기기(HELLO 32ms, 7777 21ms, DD 13ms)를 이미 멈춰 있는 이 프레임의 끝에서 한다.
        // 예전에는 재생이 시작된 첫 프레임에 해서, 화면이 움직이기 시작한 뒤에 한 번 더 멈췄다.
        internal static bool Early = true; private static int readyFrame = -1; internal static bool ReadyNow { get { return readyFrame == Time.frameCount; } }
        internal static void PlayReady() { var e = scnEditor.instance; if (Early && e != null && e.playMode) readyFrame = Time.frameCount; }

        private static void Step()
        {
            lastStep = Time.frameCount;
            if (ReadyNow && !early) try { GpuDecoPlayer.EditorReady(); } catch (Exception ex) { Lg.I("[GPU 장식] 재생 준비 프레임에 켜기 실패: " + ex.Message); }
            try
            {
                if (!Hitch.Playing) blocked = needReset = false;
                // 곡이 끝나도(완주·실패) 바로 전부 켜지 않는다: 큰 맵에서 수만 개 렌더러를 한 프레임에 켜면 곡 끝 순간 끊겼다(2.4.4).
                // 이미 돌던 것은 카메라를 따라 계속 돌리고, 다시 켜기는 멈추는 순간(타일 다시 만들기·장면 초기화·편집으로 나가기·장면 바뀜)에 한다.
                bool want = !shut && !blocked && !needReset && pauseDepth == 0 && Enabled && !ForceOff && Ready && !loopLost && (Hitch.Playing || active || readyFrame == Time.frameCount) && ADOBase.customLevel != null && ADOBase.lm != null && ADOBase.lm.listFloors != null
                    && ADOBase.lm.listFloors.Count >= MinFloors && ADOBase.controller != null && ADOBase.controller.camy != null
                    && (!active || Hitch.Playing || (ReferenceEquals(ADOBase.lm.listFloors, builtList) && builtList.Count == fl.Length));   // 곡 뒤에 계속 돌 때: 같은 타일 목록일 때만 (장면이 바뀌면 멈춤)
                if (!want) { if (active) { StopReason("조건", Hitch.Playing + "/" + (ADOBase.lm != null && ADOBase.lm.listFloors != null ? ADOBase.lm.listFloors.Count : -1) + "/" + ReferenceEquals(ADOBase.lm?.listFloors, builtList) + "/" + pauseDepth + "/" + blocked); StopAll(); } return; }
                if (!active) Build();
                var cam = ADOBase.controller.camy.camobj;
                if (cam == null) { StopReason("카메라 없음", ""); StopAll(); return; }
                Vector2 c = cam.transform.position;
                // 맵이 줌을 음수로 두면(화면 뒤집기) orthographicSize 가 음수다. 보이는 범위는 절댓값과 같다.
                // 음수 그대로 쓰면 칸이 0개가 되어 곡 중에 전부 켜고 멈췄다가 다시 만들었다(7777 100.5초 29ms, 2026-11-23).
                float h = cam.orthographic ? Mathf.Abs(cam.orthographicSize) : 50f;
                float r = h * Mathf.Sqrt(1f + cam.aspect * cam.aspect);
                r = r * 1.25f + 3f;   // 여유: 흔들림·그리기 직전 작은 움직임
                int x0 = Mathf.FloorToInt((c.x - r) / Cell), x1 = Mathf.FloorToInt((c.x + r) / Cell);
                int y0 = Mathf.FloorToInt((c.y - r) / Cell), y1 = Mathf.FloorToInt((c.y + r) / Cell);
                long cellWidth=(long)x1-x0+1,cellHeight=(long)y1-y0+1;
                if (cellWidth<=0 || cellHeight<=0 || cellWidth>200000 || cellHeight>200000 || cellWidth*cellHeight>200000) { StopReason("너무 멀리 줌아웃", cellWidth + "x" + cellHeight + " size=" + h.ToString("F1")); StopAll(); return; }   // 너무 멀리 줌아웃: 하지 않음
                long move0 = Stopwatch.GetTimestamp();
#if AUTOTEST
                long u0 = Unculls, c0 = Culls, f0 = RecolorDefer.FlushedFloors; double m0 = RecolorDefer.FlushMs; int ox0 = rx0, oy0 = ry0, ox1 = rx1, oy1 = ry1, wait0 = RecolorDefer.Count;
#endif
                if (Verify) { stepC = c; stepR = r; stepFrame = Time.frameCount; }
                if (lazy.Count > 0) LazyStep(c, r);
                Move(x0, y0, x1, y1);
                double probeMs = (Stopwatch.GetTimestamp() - move0) * 1000.0 / Stopwatch.Frequency;
#if AUTOTEST
                if (probeMs > 2) Lg.I(string.Format("[화면 밖 타일] 옮기기 {0:F1}ms 칸 {1},{2}~{3},{4} -> {5},{6}~{7},{8} 켬 {9} 끔 {10} 밀린 색 적용 {11}개 {12:F1}ms (밀려 있던 것 {13}) 조각 {14} | 곡 {15:F2}초", probeMs, ox0, oy0, ox1, oy1, x0, y0, x1, y1, Unculls - u0, Culls - c0, RecolorDefer.FlushedFloors - f0, RecolorDefer.FlushMs - m0, wait0, RecolorSplit.Pending, scrConductor.instance.songposition_minusi));
#endif
                // 타일 색 나눠 칠하기: 카메라가 확 멀어져 타일을 많이 켠 프레임에는 그만큼 덜 칠하고, 무거웠으면 다음 프레임으로 넘긴다(두 번까지만).
                bool busy = false, painted = false;
                if (!early && PaintAfter && RecolorSplit.Pending > 0 && !RecolorSplit.OnlyNew)
                {
                    busy = probeMs >= RecolorSplit.FrameMs * 0.5 && paintSkips < 2;
                    if (busy) { paintSkips++; PaintSkips++; }
                    else { paintSkips = 0; painted = true; RecolorSplit.Tick(Math.Max(0.5, RecolorSplit.FrameMs - probeMs)); }
                }
                RecolorDefer.AfterStep(busy || early, painted || earlyPainted);
                if (!early && ++frames % 30 == 0) Requalify();
            }
            catch (Exception ex) { StopAll(); Lg.I("[화면 밖 타일] 오류로 멈춤: " + ex.Message); loopLost = true; }
        }

        private static int stopLogs;
        private static void StopReason(string why, string detail)
        {
            if (stopLogs++ < 12) Lg.I("[화면 밖 타일] 곡 중 멈춤: " + why + " " + detail + " | 곡 " + (scrConductor.instance != null ? scrConductor.instance.songposition_minusi.ToString("F2") : "?") + "초");
        }
        private static long Key(int x, int y) { return ((long)x << 32) ^ (uint)y; }

        private static List<scrFloor> builtList;
        private static void Build()
        {
            var sw = Stopwatch.StartNew();
            var list = ADOBase.lm.listFloors;
            int n = list.Count;
            builtList = list;
            fl = list.ToArray(); rend = new Renderer[n]; glowR = new Renderer[n]; wantGlow = new bool[n]; bnd = new Bounds[n]; st = new byte[n]; want = new bool[n]; cover = new int[n]; quiet = new int[n];
            cells.Clear(); culled.Clear(); byGo.Clear(); floorIndex.Clear(); lazy.Clear(); lazyAdded = 0; haveRect = false;
            for (int i = 0; i < n; i++)
            {
                var f = fl[i];
                st[i] = 3;
                if (f == null) continue;
                byGo[f.gameObject] = i;
                floorIndex[f] = i;
                var fr = f.floorRenderer;
                var r = fr != null ? fr.renderer : null;
                if (r == null || !(r is MeshRenderer) || r.gameObject != f.gameObject) continue;
                rend[i] = r;
                if (CullGlow && f.topGlow != null && !f.isFake && f.topGlow.transform.parent == f.transform) glowR[i] = f.topGlow;
                Register(i);
            }
            active = true;
            Lg.I("[화면 밖 타일] 곡 시작: 타일 " + n + "개 등록 " + sw.ElapsedMilliseconds + "ms");
        }

        // 관리에 넣기: 지금 크기로 칸에 등록 (켜진 상태에서)
        private static void Register(int i)
        {
            var r = rend[i];
            bnd[i] = r.bounds;
            var b = bnd[i];
            int x0 = Mathf.FloorToInt(b.min.x / Cell), x1 = Mathf.FloorToInt(b.max.x / Cell);
            int y0 = Mathf.FloorToInt(b.min.y / Cell), y1 = Mathf.FloorToInt(b.max.y / Cell);
            if ((x1 - x0 + 1) * (y1 - y0 + 1) > 64 || float.IsNaN(b.center.x) || float.IsInfinity(b.extents.x)) { st[i] = 2; quiet[i] = int.MinValue; return; }   // 너무 큼: 관리 안 함
            st[i] = 0;
            cover[i] = 0;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                {
                    List<int> l;
                    long k = Key(x, y);
                    if (!cells.TryGetValue(k, out l)) { l = new List<int>(); cells[k] = l; }
                    l.Add(i);
                    if (haveRect && x >= rx0 && x <= rx1 && y >= ry0 && y <= ry1) cover[i]++;
                }
            if (haveRect && cover[i] == 0) Cull(i);
        }

        private static void Unregister(int i)
        {
            var b = bnd[i];
            int x0 = Mathf.FloorToInt(b.min.x / Cell), x1 = Mathf.FloorToInt(b.max.x / Cell);
            int y0 = Mathf.FloorToInt(b.min.y / Cell), y1 = Mathf.FloorToInt(b.max.y / Cell);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                {
                    List<int> l;
                    if (cells.TryGetValue(Key(x, y), out l)) l.Remove(i);
                }
        }

        private static void Cull(int i)
        {
            if (st[i] != 0) return;
            var r = rend[i];
            if (r == null || !r.enabled) return;   // 게임이 이미 꺼 둔 것은 건드리지 않는다
            want[i] = true;
            culled[r] = i;
            r.enabled = false;
            var g = glowR[i];
            if (!ReferenceEquals(g, null) && g != null && g.enabled) { wantGlow[i] = true; culled[g] = -(i + 1); g.enabled = false; }
            st[i] = 1;
            if (Verify) fl[i].transform.hasChanged = false;
            Culls++;
        }
        private static void Uncull(int i)
        {
            if (st[i] != 1) return;
            var r = rend[i];
            RecolorDefer.FlushFloor(fl[i]);   // 미뤄 둔 색·스타일을 렌더러를 켜기 전에 적용
            culled.Remove(r);
            st[i] = 0;
            if (r != null && want[i]) r.enabled = true;
            var g = glowR[i];
            if (!ReferenceEquals(g, null) && culled.Remove(g) && g != null && wantGlow[i]) g.enabled = true;
            Unculls++;
        }

        // 켤 칸 범위를 옮긴다: 빠지는 칸의 타일은 덮는 칸이 0 이 되면 끄고, 새로 드는 칸의 타일은 켠다
        private static void Move(int x0, int y0, int x1, int y1)
        {
            if (haveRect && x0 == rx0 && y0 == ry0 && x1 == rx1 && y1 == ry1) return;
            // 먼저 새로 드는 칸 (켜기)
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                {
                    if (haveRect && x >= rx0 && x <= rx1 && y >= ry0 && y <= ry1) continue;
                    List<int> l;
                    if (!cells.TryGetValue(Key(x, y), out l)) continue;
                    foreach (var i in l) { if (st[i] > 1) continue; if (cover[i]++ == 0) Uncull(i); }
                }
            // 빠지는 칸 (끄기)
            if (haveRect)
            {
                for (int x = rx0; x <= rx1; x++)
                    for (int y = ry0; y <= ry1; y++)
                    {
                        if (x >= x0 && x <= x1 && y >= y0 && y <= y1) continue;
                        List<int> l;
                        if (!cells.TryGetValue(Key(x, y), out l)) continue;
                        foreach (var i in l) { if (st[i] > 1) continue; if (--cover[i] == 0) Cull(i); }
                    }
            }
            else
            {
                // 처음: 어느 칸에도 안 덮인 타일은 끈다
                for (int i = 0; i < st.Length; i++) if (st[i] == 0 && cover[i] == 0) Cull(i);
            }
            rx0 = x0; ry0 = y0; rx1 = x1; ry1 = y1; haveRect = true;
        }

        // ── 움직임·모양 바뀜: 켜고 관리에서 뺀다 ──
        private static void Pin(int i)
        {
            if (st[i] == 3) return;
            if (st[i] == 2) { quiet[i] = Math.Min(quiet[i], 0); return; }
            if (st[i] == 4) return;
            if (st[i] == 1 && LazyPin) {
                st[i] = 4; lazy.Add(i); if (lazy.Count > LazyMax) LazyMax = lazy.Count;
                lazyAdded++; EffectBudget.Charge(LazyChargeMs);
                return;
            }
            PinNow(i);
        }
        private static void PinNow(int i)
        {
            if (st[i] == 4) st[i] = 1;
            if (st[i] == 1) Uncull(i);
            Unregister(i);
            st[i] = 2; quiet[i] = 0; cover[i] = 0;
            fl[i].transform.hasChanged = false;
            Pins++;
        }
        // 화면 밖에 꺼 둔 타일이 움직이기 시작하면 예전에는 그 자리에서 켰다. 타일 수천 개를 옮기는 효과가 시작되는 프레임에 켜기만 5~8ms 였다
        // (DD 199.7·202.8초 표본: 효과 14.5ms 중 5.1ms, 11.9ms 중 7.7ms). 이제 꺼 둔 채 표시만 하고, 그리기 전 이 단계에서
        //   - 남은 타일 모두의 지금 경계 상자를 읽어 카메라 원(여유 포함)에 걸치면 바로 켜고(그려질 수 있는 타일은 그 프레임에 켜진다)
        //   - 나머지는 프레임마다 LazyMs 만큼만 켠다. 다 켜고 나면 예전과 같은 상태(관리 밖, 켜짐)다.
        // 꺼 둔 동안 게임이 읽고 쓰는 enabled 는 다른 꺼 둔 타일과 같이 따로 기억한 값으로 처리한다.
        internal static bool LazyPin = true; internal static double LazyMs = 0.7;
        // 미룬 타일은 같은 프레임 뒤쪽(LazyStep)에서 하나 약 0.7us 씩 다시 확인한다. 이 몫을 효과 예산에서 미리 빼지 않으면, 효과가 싸진 만큼
        // 다음 프레임 몫까지 당겨 하고 그 위에 확인 비용이 얹혀 첫 프레임만 길어졌다(DD 240.0초 14~15 -> 18ms).
        private const double LazyChargeMs = 0.0007; private const int LazyBurst = 500;
        private static int lazyAdded;
        internal static long LazyDrained, LazyNear, LazyMax;
        private static readonly List<int> lazy = new List<int>();
        private static void LazyStep(Vector2 c, float r)
        {
            float ax = c.x - r, bx = c.x + r, ay = c.y - r, by = c.y + r; int keep = 0;
            for (int k = 0; k < lazy.Count; k++)
            {
                int i = lazy[k]; var rr = rend[i];
                if (rr != null)
                {
                    var b = rr.bounds; Vector3 m = b.center, e = b.extents;
                    if (m.x - e.x > bx || m.x + e.x < ax || m.y - e.y > by || m.y + e.y < ay) { lazy[keep++] = i; continue; }   // 값이 이상하면(NaN) 근처로 본다
                }
                PinNow(i); LazyNear++;
            }
            if (keep < lazy.Count) lazy.RemoveRange(keep, lazy.Count - keep);
            bool burst = lazyAdded > LazyBurst; lazyAdded = 0;
            if (burst) return;   // 방금 많이 들어온 프레임은 이미 무겁다: 켜기는 다음 프레임부터
            long end = Stopwatch.GetTimestamp() + (long)(LazyMs / 1000.0 * Stopwatch.Frequency);
            int n = lazy.Count;
            while (n > 0)
            {
                PinNow(lazy[--n]); LazyDrained++;
                if ((n & 15) == 0 && Stopwatch.GetTimestamp() >= end) break;
            }
            if (n < lazy.Count) lazy.RemoveRange(n, lazy.Count - n);
        }
        private static void PinGo(GameObject go)
        {
            int i;
            if (active && !ReferenceEquals(go, null) && byGo.TryGetValue(go, out i)) Pin(i);
        }
        public static void PinSelf(scrFloor __instance) { if (active) PinGo(__instance.gameObject); }
        internal static bool PinOnScript;   // (개발자용 비교) 예전처럼 스크립트가 돌면 관리에서 뺀다
        internal static long DeferMeshKept;
        public static void ScriptPrefix(scrFloor __instance)
        {
            if (!active) return;
            if (PinOnScript) { PinGo(__instance.gameObject); return; }
            if (RecolorDefer.Count > 0) RecolorDefer.FlushFloor(__instance);   // 스크립트가 색을 읽거나 덮기 전에 미룬 것을 먼저
        }
        public static void PinComp(Component __instance)
        {
            if (!active) return;
            // 미뤄 둔 색 바꾸기를 화면 밖 타일에 미리 적용하며 생긴 메시 갱신은 그 타일을 켜지 않는다(화면 밖 그대로).
            // 스타일 메시 모양(길이·폭)만 조금 바뀌고, 켜는 칸 범위는 화면보다 25%+3 넓어 바뀐 크기를 덮는다.
            if (RecolorDefer.InMeshUpdate && !PinOnScript && !ReferenceEquals(__instance, null))
            {
                int i;
                if (byGo.TryGetValue(__instance.gameObject, out i) && (st[i] == 1 || st[i] == 4)) { DeferMeshKept++; return; }
            }
            PinGo(__instance.gameObject);
        }
        // 타일 자신은 floorIndex 로 바로 찾는다(gameObject 엔진 호출을 줄인다. Build 가 byGo[f.gameObject] 와 같은 번호를 넣는다).
        public static void PinArg(scrFloor target)
        {
            TrackFloorBatch.MotionFloor(target);
            if (!active || target == null) return;
            int i;
            if (floorIndex.TryGetValue(target, out i)) { Pin(i); return; }
            PinGo(target.gameObject);
        }
        public static void PinFx(ffxPlusBase __instance)
        {
            if (!active) return;
            if (__instance.floor != null) { PinGo(__instance.floor.gameObject); if (__instance.floor.prevfloor != null) PinGo(__instance.floor.prevfloor.gameObject); }
            // 등장 효과의 prevFloor 는 직접 읽는다 (2.4.4 는 부를 때마다 리플렉션으로 필드를 찾아 효과 몰림 비용이 늘었다; 사라짐 효과에는 이 필드가 없다)
            var ap = __instance as ffxFloorAppearPlus;
            if (!ReferenceEquals(ap, null) && ap.prevFloor != null) PinGo(ap.prevFloor.gameObject);
        }

        // 관리 밖 타일: 30프레임마다 봐서 두 번(약 1초 이상) 연속 안 움직였으면 새 크기로 다시 관리
        private static void Requalify()
        {
            for (int i = 0; i < st.Length; i++)
            {
                if (st[i] != 2 || quiet[i] == int.MinValue) continue;
                var f = fl[i];
                if (f == null || rend[i] == null) { st[i] = 3; continue; }
                if (f.transform.hasChanged) { f.transform.hasChanged = false; quiet[i] = 0; continue; }
                if (++quiet[i] < 3) continue;
                if (!rend[i].enabled) continue;   // 게임이 꺼 둔 상태면 다음에
                Register(i);
            }
        }

        // 타일 다시 만들기·장면 초기화·편집으로 나가기 앞: 전부 켜고, 이 곡에서는 다시 시작하지 않는다
        internal static void SongBegin() { blocked = false; }
        private static int pauseDepth;
        public static void PauseHook(System.Reflection.MethodBase __originalMethod) { if (active && Hitch.Playing) StopReason("다시 만들기 " + __originalMethod?.Name, ""); pauseDepth++;
            // 편집으로 나가며 타일을 다시 만든다: 미뤄 둔 색은 곧 전부 덮어쓰이므로 버린다(ExitHook 설명)
            if (exiting && __originalMethod?.Name == "MakeLevel") RecolorDefer.DropAll();
            StopAll();
        }
        public static void ResumeHook() { if (pauseDepth > 0) pauseDepth--; if (pauseDepth == 0) needReset = false; }
        // 편집으로 나가기: 화면 밖이라 미뤄 둔 타일 색(색 바꾸기 효과)은 적용하지 않고 들고 있다가 타일을 다시 만들 때 버린다.
        // SwitchToEditMode -> ResetScene(true) -> RemakePath -> MakeLevel(ResetFloor: 재질을 기본 재질에서 통째로 다시 복사, 타일 값·움직임 목록 초기화)
        //   -> ApplyEventsToFloors(모든 타일에 SetColor·UpdateAngle·SetTrackStyle(initial))  이 미뤄 둔 것이 쓰는 값을 전부 다시 쓴다(게임 코드 확인).
        // 다시 만들지 않고 끝나면(다른 모드가 막음·오류) 나가기가 끝날 때 예전처럼 적용한다.
        internal static bool ExitDrop = true;
        private static bool exiting;
        public static void ExitHook() { if (Hitch.Playing) blocked = true; exiting = ExitDrop && RecolorDefer.Count > 0; StopAll(exiting); }
        public static Exception ExitDone(Exception __exception) { if (exiting) { exiting = false; RecolorDefer.FlushAll(); } return __exception; }

        // 전부 원래대로
        public static void StopAll() { StopAll(false); }
        private static void StopAll(bool keepColors)
        {
            if (!active) return;
            if (!keepColors) RecolorDefer.FlushAll();
            active = false;
            foreach (var kv in culled) { var r = kv.Key; int v = kv.Value; if (r != null && (v >= 0 ? want[v] : wantGlow[-v - 1])) r.enabled = true; }
            culled.Clear(); cells.Clear(); byGo.Clear(); floorIndex.Clear(); lazy.Clear(); lazyAdded = 0; haveRect = false;
            fl = new scrFloor[0]; rend = new Renderer[0]; glowR = new Renderer[0]; builtList = null;
            if (Verify || Edition.Dev) Lg.I("[화면 밖 타일] 멈춤: 끔 " + Culls + "번, 켬 " + Unculls + "번, 움직여 뺌 " + Pins + "번, 게임의 enabled 읽기/쓰기 대신 " + ReadHits + "번"
                + (Verify ? " | 검증: 화면과 겹친 꺼진 타일 " + Violations + "번, 꺼진 채 움직인 타일 " + Moved + "번, 천천히 켜는 중인 타일 확인 " + VerifyLazy + "번 | " + Counters : ""));
            Culls = Unculls = Pins = ReadHits = Violations = Moved = 0;
        }

        // 모드 끄기·다시 불러오기 (Harmony 를 풀기 전에): 전부 켜고, PlayerLoop 단계·검증 이벤트를 떼고, 끝나지 않은 훑기 결과는 버린다
        private static bool shut;
        internal static void Shutdown()
        {
            shut = true; gen++;
            StopAll();
            found = null; Ready = false;
            if (Verify) { Camera.onPreCull -= VerifyPreCull; }
            var root = PlayerLoop.GetCurrentPlayerLoop();
            var subs = root.subSystemList;
            if (subs == null) return;
            for (int i = 0; i < subs.Length; i++)
            {
                var l = subs[i].subSystemList;
                if (l == null || !Array.Exists(l, x => x.type == typeof(TileCullStep))) continue;
                subs[i].subSystemList = Array.FindAll(l, x => x.type != typeof(TileCullStep));
                root.subSystemList = subs;
                PlayerLoop.SetPlayerLoop(root);
                return;
            }
        }

        // ── (개발자용) 검증: 메인 카메라 그리기 직전 ──
        private static long ViolationsLazy; private static int violationLogs, stepFrame; private static Vector2 stepC; private static float stepR;
        private static long VerifyLazy, BoundsBad; private static float boundsWorst;
        // 꺼 둔 렌더러의 bounds 가 지금 위치와 맞는지 메시 크기와 변환 행렬로 따로 계산해 본다(LazyStep 과 검증이 같은 값만 믿지 않게). 계산한 쪽을 돌려준다.
        private static Bounds MeshBounds(int i, Bounds engine)
        {
            var mf = fl[i].GetComponent<MeshFilter>(); var mesh = mf != null ? mf.sharedMesh : null; if (mesh == null) return engine;
            var mb = mesh.bounds; var m = rend[i].transform.localToWorldMatrix; Vector3 c = m.MultiplyPoint3x4(mb.center), e = mb.extents;
            var x = new Vector3(Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z, Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z, Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
            float d = Mathf.Max(Mathf.Max(Mathf.Abs(c.x - engine.center.x), Mathf.Abs(c.y - engine.center.y)), Mathf.Max(Mathf.Abs(x.x - engine.extents.x), Mathf.Abs(x.y - engine.extents.y)));
            if (d > 0.01f) BoundsBad++; if (d > boundsWorst) boundsWorst = d;
            return new Bounds(c, x * 2f);
        }
        internal static void VerifyInstall() { Camera.onPreCull += VerifyPreCull; }
        private static void VerifyPreCull(Camera cam)
        {
            if (!active || !Verify || ADOBase.controller == null || ADOBase.controller.camy == null || cam != ADOBase.controller.camy.camobj) return;
            // 실제 화면 사각형(회전 포함)을 감싸는 상자
            float h = cam.orthographicSize, w = h * cam.aspect;
            var t = cam.transform;
            Vector3 c = t.position, ax = t.right * w, ay = t.up * h;
            float ex = Mathf.Abs(ax.x) + Mathf.Abs(ay.x), ey = Mathf.Abs(ax.y) + Mathf.Abs(ay.y);
            foreach (var kv in culled)
            {
                int i = kv.Value;
                if (i < 0) continue;
                var b = st[i] == 4 ? rend[i].bounds : bnd[i];   // 움직이기 시작한 타일은 지금 크기로
                if (st[i] == 4) { VerifyLazy++; b = MeshBounds(i, b); }
                if (b.max.x >= c.x - ex && b.min.x <= c.x + ex && b.max.y >= c.y - ey && b.min.y <= c.y + ey)
                {
                    Violations++; if (st[i] == 4) ViolationsLazy++;
                    if (violationLogs++ < 40) Lg.I(string.Format("[화면 밖 타일 검증] 겹침: 타일 {0} 상태 {1} 곡 {2:F3}초 프레임 {3}(단계 {4}) 타일 {5:F2},{6:F2} 크기 {7:F2}x{8:F2} | 그릴 때 카메라 {9:F2},{10:F2} 반폭 {11:F2}x{12:F2} | 단계 때 카메라 {13:F2},{14:F2} 반지름 {15:F2} | 켠 칸 {16},{17}~{18},{19} 덮음 {20}",
                        i, st[i], scrConductor.instance != null ? scrConductor.instance.songposition_minusi : -1, Time.frameCount, stepFrame, b.center.x, b.center.y, b.extents.x, b.extents.y, c.x, c.y, ex, ey, stepC.x, stepC.y, stepR, rx0, ry0, rx1, ry1, cover[i]));
                }
                if (st[i] != 4 && fl[i] != null && fl[i].transform.hasChanged) { Moved++; fl[i].transform.hasChanged = false; }
            }
        }

        // (개발자용 자동 시험 culltest) 지금 상태와 전부 켠 상태로 메인 카메라를 그려 비교
        private static int Diff(Color32[] a, Color32[] b)
        {
            int d = 0;
            for (int i = 0; i < a.Length; i++) if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b || a[i].a != b[i].a) d++;
            return d;
        }

        internal static string RenderCompare()
        {
            if (!active) return "꺼져 있음";
            var cam = ADOBase.controller.camy.camobj;
            var old = cam.targetTexture;
            int W = old != null ? old.width : Screen.width, H = old != null ? old.height : Screen.height;
            var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32);
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            // 카메라의 화면 필터(모션 블러 등)는 지난 그리기를 기억해 같은 장면도 두 번 그리면 달라진다: 비교하는 동안 끈다.
            // 대조군: 같은 상태로 두 번 그린 것도 비교한다(0 이어야 이 비교를 믿을 수 있다).
            int oldMask = int.MinValue;
            int fl0Layer = 9;
            foreach (var kv in culled) { if (kv.Value < 0) continue; fl0Layer = kv.Key.gameObject.layer; break; }
            var fx = new List<Behaviour>();
            foreach (var bh in cam.GetComponents<Behaviour>()) if (!(bh is Camera) && bh.enabled) { bh.enabled = false; fx.Add(bh); }
            try
            {
                cam.targetTexture = rt;
                oldMask = cam.cullingMask; cam.cullingMask = 1 << fl0Layer;   // 타일 층만 (다른 것은 그릴 때마다 조금씩 움직여 비교가 흐려진다)
                RenderTexture.active = rt;
                Color32[] a, a2, b;
                cam.Render(); tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); a = tex.GetPixels32();
                cam.Render(); tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); a2 = tex.GetPixels32();
                var saved = new List<Renderer>();
                foreach (var kv in culled) if (kv.Value >= 0 ? want[kv.Value] : wantGlow[-kv.Value - 1]) { kv.Key.enabled = true; saved.Add(kv.Key); }
                cam.Render(); tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); b = tex.GetPixels32();
                foreach (var r in saved) r.enabled = false;
                return "꺼 둔 타일 " + culled.Count + "개, " + W + "x" + H + " 픽셀 중 다른 것 " + Diff(a2, b) + "개 (대조군: 같은 상태 첫 번째와 두 번째 " + Diff(a, a2) + "개, 끈 필터 " + fx.Count + "개)";
            }
            finally
            {
                foreach (var bh in fx) bh.enabled = true;
                RenderTexture.active = null;
                cam.targetTexture = old;
                if (oldMask != int.MinValue) cam.cullingMask = oldMask;
                rt.Release(); UnityEngine.Object.Destroy(rt); UnityEngine.Object.Destroy(tex);
            }
        }
    }
}
