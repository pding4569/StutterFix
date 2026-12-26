using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine.SceneManagement;

namespace StutterFix
{
    internal static class JitWarm
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static readonly Assembly Mine = typeof(JitWarm).Assembly, Game = typeof(scrFloor).Assembly;
        static readonly string[] HitTypes = { "scrPlayer", "scrHitTextMesh", "scrHitTextManager", "scrHitErrorMeter", "scrMarginTracker", "HitMarginHelper", "scrMistakesManager" };
        static readonly HashSet<MethodBase> compiled = new HashSet<MethodBase>();
        static readonly HashSet<Type> patchTypes = new HashSet<Type>();
        static readonly Dictionary<MethodBase, int> walked = new Dictionary<MethodBase, int>();
        static readonly Dictionary<Assembly, bool> expandAsm = new Dictionary<Assembly, bool>();
        static readonly Dictionary<short, OpCode> opcodes = new Dictionary<short, OpCode>();
        static readonly Dictionary<MethodBase, byte[]> scannedPatches = new Dictionary<MethodBase, byte[]>();
        static Dictionary<MethodBase, byte[]> harmonyState;
        static IEnumerator<int> startup, play;
        static int mainThread, attempts, failures;
        internal static bool PlayEnabled = true;
        static bool StartupEnabled => Main.Config?.JitWarm == true && !Resilience.Off("JitWarm");
        static bool MainThread => Environment.CurrentManagedThreadId == mainThread;

        internal static void Install(Harmony harmony)
        {
            var apply = AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors",
                new[] { typeof(List<scrFloor>), typeof(ADOFAI.LevelData), typeof(scrLevelMaker), typeof(List<ADOFAI.LevelEvent>) });
            if (apply != null) harmony.Hook(apply, postfix: new HarmonyMethod(typeof(JitWarm), nameof(PlayPostfix)) { priority = Priority.Last });
            var wait = AccessTools.Method(typeof(scrController), "WaitForStartCo", new[] { typeof(int), typeof(bool) });
            if (wait != null) harmony.Hook(wait, prefix: new HarmonyMethod(typeof(JitWarm), nameof(BeforeWaitForStart)));
        }

        internal static void Initialize()
        {
            mainThread = Environment.CurrentManagedThreadId;
            try
            {
                var type = typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState");
                if (type?.GetField("actualVersion", AccessTools.all)?.GetValue(null) is int version && version == 102)
                    harmonyState = type.GetField("state", AccessTools.all)?.GetValue(null) as Dictionary<MethodBase, byte[]>;
            }
            catch { harmonyState = null; }
            if (StartupEnabled && !(Main.Config.JitWarmBudgetMs > 0))
            {
                Drain(ref startup, StartupWork());
                startupFinished = true;
            }
        }

        internal static void Tick()
        {
            if (!MainThread || idleFailed || !(Main.Config.JitWarmBudgetMs > 0) || !(StartupEnabled && !startupFinished || PlayEnabled && !idlePlayFinished)) return;
            string scene = SceneManager.GetActiveScene().name;
            if (scene != "scnLevelSelect" && scene != "scnCLS" && scene != "scnLevelSelectTaro"
                && scene != "scnTaroMenu0" && scene != "scnTaroMenu1" && scene != "scnTaroMenu2" && scene != "scnTaroMenu3" && scene != "scnVegaMenu") return;
            var game = ADOBase.customLevel;
            var loader = scrLoader.instance;
            if (game && game.isLoading || SceneManager.sceneCount != 1 || UnityEngine.AudioListener.pause
                || loader && loader.transitionPanel && Wiping(loader.transitionPanel)) return;
            Slice(Math.Min(8f, Main.Config.JitWarmBudgetMs));
        }

        // 화면을 닫거나 여는 중인가. 게임(scrLoader.WipeFromBlack)은 다 연 뒤에도 검은 판을 끄지 않고 크기만 0 으로 둔다.
        // 켜져 있는지만 보던 때는 화면을 한 번 바꾼 뒤(목록 화면) 미리 컴파일이 영영 멈춰, 남은 0.25~0.35초가 맵에 들어갈 때 몰렸다.
        internal static bool PanelByScale = true;
        static bool Wiping(UnityEngine.UI.Graphic panel)
        {
            if (!panel.isActiveAndEnabled) return false;
            if (!PanelByScale) return true;
            var size = panel.rectTransform.localScale;
            return size.x > 0.0001f && size.y > 0.0001f;
        }

        // 맵 파일을 푸는 작업 스레드를 기다리는 동안 메인 스레드는 잠만 잤다(DD·Arche 0.65~0.71초). 게임을 켜자마자 맵에 들어가면
        // 재생 직전에 몰아서 할 컴파일(0.26~0.35초)이 남아 있으므로 그동안 한다. 남은 것이 없으면 false(부른 쪽이 원래대로 기다린다)
        internal static bool WhileWaiting = true;
        internal static bool WaitStep(float ms)
        {
            if (!WhileWaiting || !MainThread || finishing || idleFailed || !(Main.Config?.JitWarmBudgetMs > 0)
                || !(StartupEnabled && !startupFinished || PlayEnabled && !idlePlayFinished)) return false;
#if AUTOTEST
            int before = attempts; long from = Stopwatch.GetTimestamp();
#endif
            Slice(ms);
#if AUTOTEST
            waitAttempts += attempts - before; waitMs += LoadBMilliseconds(from);
#endif
            return true;
        }

        static void Slice(float ms)
        {
            long from = Stopwatch.GetTimestamp();
            long limit = from + Math.Max(1L, (long)(ms * Stopwatch.Frequency / 1000f));
#if AUTOTEST
            int before = attempts;
#endif
            try
            {
                do
                {
                    if (StartupEnabled && !startupFinished)
                    {
                        if (startup == null) startup = StartupWork();
                        if (!Step(ref startup)) startupFinished = true;
                    }
                    else if (PlayEnabled && !idlePlayFinished)
                    {
                        if (play == null) play = PlayWork();
                        if (!Step(ref play)) idlePlayFinished = true;
                    }
                    else break;
                } while (Stopwatch.GetTimestamp() < limit);
            }
            catch (Exception e) { Abandon(ref startup); Abandon(ref play); idleFailed = true; Lg.I("[JIT] " + e.Message); }
#if AUTOTEST
            idleAttempts += attempts - before;
            maxSliceMs = Math.Max(maxSliceMs, LoadBMilliseconds(from));
#endif
        }

        static bool startupFinished, idlePlayFinished, idleFailed;
        static void BeforeWaitForStart()
        {
            if (StartupEnabled && !startupFinished || PlayEnabled && !idlePlayFinished) PlayPostfix();
        }

        internal static void PlayPostfix() { Compiled(); if (MainThread) FirstUse.Warm(); }
        static void Compiled()
        {
            if (!MainThread || finishing || !(StartupEnabled && !startupFinished || PlayEnabled)) return;
            finishing = true;
#if AUTOTEST
            long from = Stopwatch.GetTimestamp();
            int before = attempts;
#endif
            try
            {
                if (StartupEnabled && !startupFinished)
                {
                    Drain(ref startup, StartupWork());
                    startupFinished = true;
                }
                if (!PlayEnabled) return;
                bool hadPendingSnapshot = play != null;
                Drain(ref play, PlayWork());
                // A menu snapshot may have been captured before another mod applied its patches.
                if (hadPendingSnapshot) Drain(ref play, PlayWork());
                idlePlayFinished = true;
            }
            catch (Exception e) { Abandon(ref startup); Abandon(ref play); Lg.I("[JIT] " + e.Message); }
            finally
            {
                finishing = false;
#if AUTOTEST
                fallbackAttempts += attempts - before;
                fallbackMs += LoadBMilliseconds(from);
                Lg.I("LOADB_JIT " + Status);
#endif
            }
        }

        static bool finishing;
        static bool Step(ref IEnumerator<int> work)
        {
            if (work.MoveNext()) return true;
            Abandon(ref work);
            return false;
        }
        static void Drain(ref IEnumerator<int> work, IEnumerator<int> pending)
        {
            if (work == null) work = pending;
            else pending.Dispose();
            while (Step(ref work)) { }
        }
        static void Abandon(ref IEnumerator<int> work) { work?.Dispose(); work = null; }
        internal static void Shutdown()
        {
            Abandon(ref startup);
            Abandon(ref play);
            compiled.Clear(); patchTypes.Clear(); walked.Clear(); expandAsm.Clear(); opcodes.Clear();
            scannedPatches.Clear(); harmonyState = null;
            HarmonyResolve.Reset();
            startupFinished = idlePlayFinished = finishing = idleFailed = false;
            mainThread = attempts = failures = 0;
#if AUTOTEST
            idleAttempts = fallbackAttempts = waitAttempts = 0; maxSliceMs = fallbackMs = waitMs = 0;
#endif
        }

#if AUTOTEST
        static int idleAttempts, fallbackAttempts, waitAttempts; static double waitMs;
        static double maxSliceMs, fallbackMs;
        static double LoadBMilliseconds(long from) => (Stopwatch.GetTimestamp() - from) * 1000.0 / Stopwatch.Frequency;
        internal static string Status => FormattableString.Invariant($"idle={idleAttempts} wait={waitAttempts} wait_ms={waitMs:F1} fallback={fallbackAttempts} failed={failures} max_slice_ms={maxSliceMs:F3} fallback_ms={fallbackMs:F3} startup_done={startupFinished} play_snapshot_done={idlePlayFinished} patch_delta={harmonyState != null} resolve_fast={HarmonyResolve.Fast} resolve_slow={HarmonyResolve.Slow}");
#endif

        static Type[] Types(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types; }
        }
        static MethodInfo[] Methods(Type t)
        {
            try { return t.GetMethods(All); }
            catch { return Array.Empty<MethodInfo>(); }
        }
        static MethodBody Body(MethodBase m)
        {
            if (m.IsAbstract || m.ContainsGenericParameters || (m.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0) return null;
            try { return m.GetMethodBody(); }
            catch { return null; }
        }
        static void Compile(MethodBase m)
        {
            if (!compiled.Add(m)) return;
            attempts++;
            // Mono's PrepareMethod did not compile these methods. GetFunctionPointer may also run a static constructor.
            try { m.MethodHandle.GetFunctionPointer(); }
            catch { failures++; }
        }
        static IEnumerator<int> StartupWork()
        {
            foreach (var assembly in new[] { Mine, Game })
            {
                var types = Types(assembly);
                yield return 0;
                foreach (var t in types)
                {
                    if (t == null || t.ContainsGenericParameters || !(assembly == Mine ? WantMod(t) : WantGame(t))) continue;
                    var methods = Methods(t);
                    yield return 0;
                    foreach (var m in methods)
                    {
                        if (Body(m) != null) Compile(m);
                        yield return 0;
                    }
                }
            }
            var listed = ListWork(); while (listed.MoveNext()) yield return 0;
        }
        // ---- 곡 중에 실제로 컴파일되던 함수 목록 (jitlist.txt, 2026-12-23) ----
        // 위의 넓은 훑기는 System·UnityEngine·DOTween 안쪽 제네릭(Dictionary<HitMargin,int> 등)을 놓친다. 첫 타일을 밟는 프레임 13~19ms 의 절반이 그 컴파일이었다.
        // 목록은 시험용 기록(tools/jitlog, Mono 프로파일러)으로 12개 맵 곡 전체에서 모은 것이다. 찾지 못하는 이름은 건너뛴다(게임이 바뀌어도 해가 없다).
        internal static bool UseList = true; internal static int ListFound, ListMissing;
        static string Params(MethodBase m) { var p = m.GetParameters(); var s = new string[p.Length]; for (int i = 0; i < s.Length; i++) s[i] = p[i].ParameterType.ToString(); return string.Join(",", s); }
        static MethodBase FindListed(MemberInfo[] all, string args, string signature)
        {
            Type[] with = null;
            if (args.Length > 0) { var names = args.Split(';'); with = new Type[names.Length]; for (int i = 0; i < with.Length; i++) if ((with[i] = Type.GetType(names[i])) == null) return null; }
            MethodBase found = null;
            foreach (var x in all)
            {
                if (!(x is MethodBase m) || m.IsGenericMethodDefinition != (with != null)) continue;
                if (with != null) { if (m.GetGenericArguments().Length != with.Length) continue; m = ((MethodInfo)m).MakeGenericMethod(with); }
                if (signature.Length > 0 && Params(m) != (signature == "-" ? "" : signature)) continue;   // "-" = 매개변수 없음
                if (found != null) return null; found = m;
            }
            return found;
        }
        static IEnumerator<int> ListWork()
        {
            var stream = Mine.GetManifestResourceStream("StutterFix.jitlist.txt"); if (stream == null || !UseList) yield break;
            using (var reader = new System.IO.StreamReader(stream))
            {
                Type type = null; string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length < 2) continue;
                    if (line[0] == 'T') { try { type = Type.GetType(line.Substring(2)); } catch { type = null; } yield return 0; continue; }
                    MethodBase m = null;
                    if (type != null) try { var p = line.Split('\t'); m = FindListed(type.GetMember(p[1], MemberTypes.Method | MemberTypes.Constructor, All), p[2], p[3]); } catch { }
                    if (m == null) ListMissing++; else { ListFound++; Compile(m); }
                    yield return 0;
                }
            }
        }
        // 이 맵이 쓰는 필터의 함수들(Start·Update·OnRenderImage…): 필터가 처음 켜지는 프레임에 컴파일하지 않게
        internal static bool UseFilters = true; internal static int FilterTypes, FilterMethods;
        internal static void WarmType(Type t)
        {
            if (!MainThread || !StartupEnabled || !UseFilters || t == null || t.ContainsGenericParameters) return; int before = attempts;
            for (; t != null && t != typeof(UnityEngine.MonoBehaviour) && t.Assembly != typeof(UnityEngine.Object).Assembly; t = t.BaseType) foreach (var m in Methods(t)) if (Body(m) != null) Compile(m);
            if (attempts > before) { FilterTypes++; FilterMethods += attempts - before; }
        }
#if AUTOTEST
        static string TypeName(Type t) { return System.Text.RegularExpressions.Regex.Replace(t.AssemblyQualifiedName ?? throw new Exception("이름 없는 형식 " + t), @", Version=[^,\]]+, Culture=[^,\]]+, PublicKeyToken=[^,\]]+", ""); }
        // 목록의 한 줄로: 형식 \t 이름 \t 제네릭 인자 \t 매개변수(이름이 겹칠 때만). 다시 찾아 같은 함수인지까지 본다
        internal static string Spell(MethodBase m)
        {
            var t = m.DeclaringType ?? throw new Exception("형식 없음 " + m.Name); string type = TypeName(t), args = "";
            if (m.IsGenericMethod) args = string.Join(";", Array.ConvertAll(m.GetGenericArguments(), TypeName));
            var back = Type.GetType(type) ?? throw new Exception("형식을 다시 못 찾음 " + type); var all = back.GetMember(m.Name, MemberTypes.Method | MemberTypes.Constructor, All);
            string sig = ""; var f = FindListed(all, args, sig); if (f == null) { sig = Params(m); if (sig == "") sig = "-"; f = FindListed(all, args, sig); }
            if (f == null || f.MethodHandle.Value != m.MethodHandle.Value) throw new Exception("다시 못 찾음 " + type + " " + m.Name + " " + sig);
            return type + "\t" + m.Name + "\t" + args + "\t" + sig;
        }
#endif
        static bool WantMod(Type t)
        {
            while (t.DeclaringType != null) t = t.DeclaringType;
            if (t == typeof(FrameGenRuntime)) return false;
            // GPU 장식이 켜져 있으면(기본) 그 코드도 미리 컴파일한다: 빠져 있어서 곡에서 처음 켜질 때 한 프레임에 약 40ms 를 썼다
            if (Main.Config != null && Main.Config.GpuDeco != 0) return true;
            return t != typeof(DecoBake)
                && !t.Name.StartsWith("GpuDeco", StringComparison.Ordinal)
                && !t.Name.StartsWith("DrawCollapse", StringComparison.Ordinal)
                && !t.Name.StartsWith("LiveDeco", StringComparison.Ordinal);
        }
        static bool WantGame(Type t)
        {
            string n = t.Name;
            var parent = t.DeclaringType;
            return typeof(ffxPlusBase).IsAssignableFrom(t) || n.StartsWith("ffx", StringComparison.Ordinal)
                || n.StartsWith("scrDecoration", StringComparison.Ordinal) || n.EndsWith("Decoration", StringComparison.Ordinal)
                || n == "scrFloor" || n == "scrPlanet" || n == "scrConductor" || n == "scrController" || n == "scrVfxPlus"
                || n == "scnGame" || n == "FloorMesh" || n == "FloorRenderer" || n == "scrHitTextMesh" || n == "scrHitTextManager" || n == "scrCamera" || n == "DetailedResults"
                || PlayEnabled && Array.IndexOf(HitTypes, n) >= 0
                || parent != null && (typeof(ffxPlusBase).IsAssignableFrom(parent) || parent.Name == "scrFloor" || parent.Name == "scrPlanet" || parent.Name == "scrController");
        }

        static List<(MethodBase Target, byte[] Version)> PatchChanges()
        {
            var changes = new List<(MethodBase, byte[])>();
            if (harmonyState == null)
            {
                foreach (var target in Harmony.GetAllPatchedMethods()) changes.Add((target, null));
                return changes;
            }
            // Harmony 102 replaces the serialized PatchInfo byte[] under this lock.
            // Copy changed identities only, then use the public API outside the lock.
            lock (harmonyState)
                foreach (var p in harmonyState)
                    if (!scannedPatches.TryGetValue(p.Key, out var prior) || !ReferenceEquals(prior, p.Value))
                        changes.Add((p.Key, p.Value));
            return changes;
        }
        static IEnumerator<int> PlayWork()
        {
            var queue = new Queue<(MethodBase Method, int Depth)>();
            var queued = new Dictionary<MethodBase, int>();
            void Add(MethodBase m, int depth)
            {
                if (m == null || walked.TryGetValue(m, out int prior) && prior <= depth) return;
                if (queued.TryGetValue(m, out prior) && prior <= depth) return;
                // A new root can shorten a previously visited path.
                queued[m] = depth;
                queue.Enqueue((m, depth));
            }
            foreach (string name in HitTypes)
            {
                var t = Game.GetType(name);
                if (t != null) foreach (var m in Methods(t)) Add(m, 0);
                yield return 0;
            }
            foreach (var patch in PatchChanges())
            {
                Patches info;
                try { info = Harmony.GetPatchInfo(patch.Target); }
                catch { failures++; continue; }
                yield return 0;
                if (info == null) continue;
                bool resolved = true;
                foreach (var list in new[] { info.Prefixes, info.Postfixes, info.Finalizers })
                    foreach (var p in list)
                    {
                        MethodInfo method;
                        try { method = HarmonyResolve.Method(p); }
                        catch { failures++; resolved = false; continue; }
                        Add(method, 0);
                        for (var t = method?.DeclaringType; t != null; t = t.DeclaringType)
                        {
                            if (t.Assembly == Mine || t.ContainsGenericParameters || !patchTypes.Add(t)) continue;
                            var methods = Methods(t);
                            yield return 0;
                            foreach (var m in methods)
                            {
                                if (Body(m) != null) Compile(m);
                                yield return 0;
                            }
                        }
                    }
                if (resolved && patch.Version != null) scannedPatches[patch.Target] = patch.Version;
            }
            if (opcodes.Count == 0)
                foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (field.GetValue(null) is OpCode op) opcodes[op.Value] = op;
            int expanded = 0;
            while (queue.Count > 0)
            {
                var entry = queue.Dequeue();
                var m = entry.Method;
                if (queued[m] != entry.Depth) { yield return 0; continue; }
                if (Body(m) is MethodBody body)
                {
                    Compile(m);
                    yield return 0;
                    if (entry.Depth < 3 && expanded++ < 20000 && Expand(m))
                        foreach (var callee in Calls(m, body))
                        {
                            Add(callee, entry.Depth + 1);
                            yield return 0;
                        }
                }
                walked[m] = entry.Depth;
            }
        }

        static IEnumerable<MethodBase> Calls(MethodBase m, MethodBody body)
        {
            byte[] il;
            try { il = body.GetILAsByteArray(); }
            catch { yield break; }
            if (il == null) yield break;
            Type[] ta, ma;
            try
            {
                ta = m.DeclaringType?.IsGenericType == true ? m.DeclaringType.GetGenericArguments() : null;
                ma = m.IsGenericMethod ? m.GetGenericArguments() : null;
            }
            catch { yield break; }
            for (int i = 0; i < il.Length;)
            {
                short v = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                if (!opcodes.TryGetValue(v, out var op)) yield break;
                i += op.Size;
                int operand = op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch when i + 4 <= il.Length => 4 + 4 * BitConverter.ToInt32(il, i),
                    _ => 4
                };
                if (operand < 0 || operand > il.Length - i) yield break;
                if (op.OperandType == OperandType.InlineMethod)
                {
                    MethodBase callee = null;
                    try { callee = m.Module.ResolveMethod(BitConverter.ToInt32(il, i), ta, ma); }
                    catch { }
                    yield return callee;
                }
                i += operand;
            }
        }

        static bool Expand(MethodBase m)
        {
            var asm = m.DeclaringType?.Assembly;
            if (asm == null) return false;
            if (expandAsm.TryGetValue(asm, out bool result)) return result;
            var name = asm.GetName().Name;
            return expandAsm[asm] = !(name == "mscorlib" || name == "netstandard" || name.StartsWith("System", StringComparison.Ordinal)
                || name.StartsWith("UnityEngine", StringComparison.Ordinal) || name.StartsWith("Unity.", StringComparison.Ordinal)
                || name.StartsWith("Mono.", StringComparison.Ordinal) || name == "0Harmony" || name.StartsWith("MonoMod", StringComparison.Ordinal));
        }
    }
}
