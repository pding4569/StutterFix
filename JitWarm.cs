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
            if (apply != null) harmony.Patch(apply, postfix: new HarmonyMethod(typeof(JitWarm), nameof(PlayPostfix)) { priority = Priority.Last });
            var wait = AccessTools.Method(typeof(scrController), "WaitForStartCo", new[] { typeof(int), typeof(bool) });
            if (wait != null) harmony.Patch(wait, prefix: new HarmonyMethod(typeof(JitWarm), nameof(BeforeWaitForStart)));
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
                || loader && loader.transitionPanel && loader.transitionPanel.isActiveAndEnabled) return;
            long from = Stopwatch.GetTimestamp();
            long limit = from + Math.Max(1L, (long)(Math.Min(8f, Main.Config.JitWarmBudgetMs) * Stopwatch.Frequency / 1000f));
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

        internal static void PlayPostfix()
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
            idleAttempts = fallbackAttempts = 0; maxSliceMs = fallbackMs = 0;
#endif
        }

#if AUTOTEST
        static int idleAttempts, fallbackAttempts;
        static double maxSliceMs, fallbackMs;
        static double LoadBMilliseconds(long from) => (Stopwatch.GetTimestamp() - from) * 1000.0 / Stopwatch.Frequency;
        internal static string Status => FormattableString.Invariant($"idle={idleAttempts} fallback={fallbackAttempts} failed={failures} max_slice_ms={maxSliceMs:F3} fallback_ms={fallbackMs:F3} startup_done={startupFinished} play_snapshot_done={idlePlayFinished} patch_delta={harmonyState != null} resolve_fast={HarmonyResolve.Fast} resolve_slow={HarmonyResolve.Slow}");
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
        }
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
