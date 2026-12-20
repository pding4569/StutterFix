#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // (자동 시험) 재생·나가기 한 바퀴에 쓰레기를 만드는 함수 찾기. 모드가 GC 를 막아 둔 동안은 힙 증가량 = 할당량이므로,
    // 함수에 들어갈 때와 나올 때의 힙 차이를 가장 안쪽 함수에 더한다. 힙이 줄면(GC) 그 구간은 버린다. 시간은 믿지 말 것(감싼 비용 포함).
    internal static class AllocWho
    {
        private static Harmony h; private static long last; private static int lost;
        private static readonly Dictionary<string, long[]> sum = new Dictionary<string, long[]>();
        private static readonly Dictionary<MethodBase, string> names = new Dictionary<MethodBase, string>();
        private static readonly Stack<string> stack = new Stack<string>();
        private static long outside; private static int mainId;
        internal static void Start()
        {
            if (h != null) return;
            h = new Harmony("stutterfix.allocwho"); mainId = System.Threading.Thread.CurrentThread.ManagedThreadId; int n = 0, bad = 0;
            var types = new List<Type> { typeof(scnEditor), typeof(scnGame), typeof(scrLevelMaker), typeof(scrController), typeof(scrConductor), typeof(scrVfxPlus), typeof(scrDecorationManager), typeof(scrUIController), typeof(ffxChangeTrack), typeof(scrPlanet), typeof(AudioManager) };
            foreach (var t in types.ToArray()) types.AddRange(t.GetNestedTypes(AccessTools.all));
            // 이 모드에서 재생·나가기 때 크게 도는 것
            types.AddRange(new[] { typeof(FfxReuse), typeof(FfxSort), typeof(ExitFix), typeof(LoadFix), typeof(GlowReuse), typeof(TileCull), typeof(ObjFloorBatch), typeof(ScrubFix), typeof(MoveDecoPreDecode), typeof(EffectBudget), typeof(MeshWarm), typeof(SoundWarm), typeof(FloorAnim), typeof(DecoAnim) });
            types.AddRange(new[] { typeof(scrFloor), typeof(FloorMesh), typeof(RecolorDefer), typeof(RecolorSplit), typeof(TextureManager) });
            foreach (var t in types)
                foreach (var m in AccessTools.GetDeclaredMethods(t))
                {
                    if (m.IsAbstract || m.IsGenericMethod || t.ContainsGenericParameters || m.IsSpecialName || m.Name.StartsWith("<") && t.IsNested == false) continue;
                    if (t == typeof(scnEditor) && m.Name == "ResetScene") continue;   // 어떤 패치든 걸면 편집기 나가기가 깨진다
                    if (m.Name.EndsWith("Transpiler") || m.Name == "Install") continue;
                    var body = m.GetMethodBody(); if (body == null || body.GetILAsByteArray().Length < 60) continue;
                    try { h.Patch(m, new HarmonyMethod(typeof(AllocWho), t == typeof(ScrubFix) && (m.Name == "RunEffect" || m.Name == "HasTweens" || m.Name == "TweensOf") ? nameof(PreFx) : nameof(Pre)) { priority = Priority.First }, null, null, new HarmonyMethod(typeof(AllocWho), nameof(Fin)) { priority = Priority.Last }); n++; }
                    catch { bad++; }
                }
            Lg.I("[allocwho] 걸음 " + n + " 못 검 " + bad); Clear();
        }
        internal static void Stop() { if (h != null) { h.UnpatchAll(h.Id); h = null; } }
        internal static void Clear() { sum.Clear(); stack.Clear(); outside = 0; lost = 0; last = GC.GetTotalMemory(false); }
        private static void Step()
        {
            long now = GC.GetTotalMemory(false), d = now - last; last = now;
            if (d < 0) { lost++; return; }
            if (d == 0) return;
            if (stack.Count == 0) { outside += d; return; }
            var m = stack.Peek(); if (!sum.TryGetValue(m, out var a)) sum[m] = a = new long[2]; a[0] += d;
        }
        public static void PreFx(MethodBase __originalMethod, ffxPlusBase e) { Enter(__originalMethod, " " + (ReferenceEquals(e, null) ? "null" : e.GetType().Name)); }
        public static void Pre(MethodBase __originalMethod) { Enter(__originalMethod, null); }
        private static void Enter(MethodBase __originalMethod, string extra)
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != mainId) return;
            Step(); if (!names.TryGetValue(__originalMethod, out var k)) names[__originalMethod] = k = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name; if (extra != null) k += extra;
            stack.Push(k);
            if (!sum.TryGetValue(k, out var a)) sum[k] = a = new long[2]; a[1]++; last = GC.GetTotalMemory(false);
        }
        public static Exception Fin(Exception __exception, MethodBase __originalMethod)
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != mainId) return __exception;
            Step(); if (stack.Count > 0) stack.Pop(); return __exception;
        }
        internal static void Report(string name)
        {
            Step(); long total = outside; foreach (var a in sum.Values) total += a[0];
            var l = new List<KeyValuePair<string, long[]>>(sum); l.Sort((x, y) => y.Value[0].CompareTo(x.Value[0]));
            Lg.I(string.Format("[allocwho] {0}: 합계 {1:F1}MB, 감싼 함수 밖 {2:F1}MB, GC 로 버린 구간 {3}", name, total / 1048576.0, outside / 1048576.0, lost));
            for (int i = 0; i < l.Count && i < 25 && l[i].Value[0] > 500000; i++) Lg.I(string.Format("[allocwho]   {0,7:F1}MB {1,8}번 {2}{3}", l[i].Value[0] / 1048576.0, l[i].Value[1], l[i].Key, ""));
            Clear();
        }
    }
}
#endif
