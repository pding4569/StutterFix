using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // Harmony.GetPatchInfo 는 부를 때마다 공유 상태의 바이트 배열을 BinaryFormatter 로 다시 푼다(할당 많음).
    // BeatFix 가 박자마다 다른 모드의 패치 여부를 물어 PLUM 곡 22초 표본의 0.2~0.4%(약 50~90ms)가 이 풀기였다(2026-12-07).
    // 공유 상태(HarmonySharedState.state: 메서드 -> 바이트 배열)는 패치가 바뀔 때만 새 배열로 바뀌므로(UpdatePatchInfo 가 Serialize 로 새로 만듦)
    // 배열이 같은 객체면 결과도 같다. 그때는 지난번 결과를 돌려준다. 상태를 못 읽으면 원래 함수를 그대로 부른다.
    internal static class PatchInfoCache
    {
        private static readonly object gate = new object();
        private static bool tried;
        private static Dictionary<MethodBase, byte[]> state;
        private static readonly Dictionary<MethodBase, KeyValuePair<byte[], Patches>> cache = new Dictionary<MethodBase, KeyValuePair<byte[], Patches>>();
        internal static long Hits, Misses;
#if AUTOTEST
        internal static readonly List<string> InPlay = new List<string>();   // 곡 중에 처음 물은 것(준비 때로 옮길 후보)
#endif

        internal static Patches Get(MethodBase method)
        {
            if (method == null) return null;
            var st = State();
            if (st == null) return Harmony.GetPatchInfo(method);
            byte[] bytes;
            lock (st) st.TryGetValue(method, out bytes);   // Harmony 도 같은 객체로 잠근다
            if (bytes == null) return null;
            lock (gate)
            {
                KeyValuePair<byte[], Patches> e;
                if (cache.TryGetValue(method, out e) && ReferenceEquals(e.Key, bytes)) { Hits++; return e.Value; }
            }
#if AUTOTEST
            if (Hitch.Playing) lock (gate) InPlay.Add((method.DeclaringType != null ? method.DeclaringType.Name + "." : "") + method.Name);
#endif
            var info = Harmony.GetPatchInfo(method);
            lock (gate) { cache[method] = new KeyValuePair<byte[], Patches>(bytes, info); Misses++; }
            return info;
        }

        private static Dictionary<MethodBase, byte[]> State()
        {
            if (tried) return state;
            tried = true;
            try
            {
                var t = AccessTools.TypeByName("HarmonyLib.HarmonySharedState");
                var f = t != null ? AccessTools.Field(t, "state") : null;
                state = f != null ? f.GetValue(null) as Dictionary<MethodBase, byte[]> : null;
            }
            catch { state = null; }
            return state;
        }

        internal static void Clear() { lock (gate) cache.Clear(); }
    }
}
