#if AUTOTEST
using System;
using System.Collections.Generic;
using HarmonyLib;

namespace StutterFix
{
    // (자동 시험) 편집기 재생·나가기 중 GC 가 돈 구간 찾기: 큰 함수의 시작과 끝에서 수집 횟수를 비교한다. 바뀌었으면 어느 구간이었는지 적는다.
    internal static class GcWho
    {
        private static Harmony h; private static int last; private static string lastAt = "";
        internal static void Start()
        {
            if (h != null) return;
            h = new Harmony("stutterfix.gcwho"); last = GC.CollectionCount(0); int n = 0;
            var list = new List<KeyValuePair<Type, string>>
            {
                new KeyValuePair<Type, string>(typeof(scnEditor), "Play"), new KeyValuePair<Type, string>(typeof(scnEditor), "SwitchToEditMode"),
                new KeyValuePair<Type, string>(typeof(scnGame), "ApplyEventsToFloors"), new KeyValuePair<Type, string>(typeof(scnGame), "ApplyCoreEventsToFloors"),
                new KeyValuePair<Type, string>(typeof(scnGame), "PrepVfx"), new KeyValuePair<Type, string>(typeof(scnGame), "ResetScene"), new KeyValuePair<Type, string>(typeof(scnGame), "Play"),
                new KeyValuePair<Type, string>(typeof(scnGame), "FinishCustomLevelLoading"), new KeyValuePair<Type, string>(typeof(scrVfxPlus), "ScrubToTime"),
                new KeyValuePair<Type, string>(typeof(scrConductor), "StartMusic"), new KeyValuePair<Type, string>(typeof(scrConductor), "Update"), new KeyValuePair<Type, string>(typeof(scrController), "Update"),
                new KeyValuePair<Type, string>(typeof(GcControl), "Resume"), new KeyValuePair<Type, string>(typeof(GcControl), "StartHold"), new KeyValuePair<Type, string>(typeof(GcControl), "Pause"), new KeyValuePair<Type, string>(typeof(GcControl), "Tick"),
                new KeyValuePair<Type, string>(typeof(GC), "Collect")
            };
            foreach (var kv in list)
                foreach (var m in AccessTools.GetDeclaredMethods(kv.Key))
                {
                    if (m.Name != kv.Value || m.IsAbstract || m.IsGenericMethod || m.GetMethodBody() == null) continue;
                    try { h.Patch(m, new HarmonyMethod(typeof(GcWho), nameof(Pre)) { priority = Priority.First }, null, null, new HarmonyMethod(typeof(GcWho), nameof(Fin)) { priority = Priority.Last }); n++; }
                    catch (Exception e) { Lg.I("[gcwho] " + kv.Value + " 실패 " + e.Message); }
                }
            Lg.I("[gcwho] 걸음 " + n);
        }
        internal static void Stop() { if (h != null) { h.UnpatchAll(h.Id); h = null; } }
        public static void Pre(System.Reflection.MethodBase __originalMethod) { At("> ", __originalMethod); }
        public static Exception Fin(Exception __exception, System.Reflection.MethodBase __originalMethod) { At("< ", __originalMethod); return __exception; }
        private static void At(string side, System.Reflection.MethodBase m)
        {
            int c = GC.CollectionCount(0);
            if (c != last) { Lg.I("[gcwho] 수집 " + (c - last) + "번: " + lastAt + "  ~  " + side + m.DeclaringType.Name + "." + m.Name + " | 모드 " + UnityEngine.Scripting.GarbageCollector.GCMode + " 프레임 " + UnityEngine.Time.frameCount + " 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB"); last = c; }
            lastAt = side + m.DeclaringType.Name + "." + m.Name;
        }
    }
}
#endif
