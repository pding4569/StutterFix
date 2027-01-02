using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 고급 필터 효과(ffxSetFilterAdvancedPlus)도 되돌려 쓴다 (2026-12-29).
    // OnDestroy 가 있어서 재생마다 새로 붙이고 정지마다 지웠다(HELLO 1,932개, Lost 2,468개: 재생에 33~41ms). 붙이기 자체보다 값 풀기(이벤트 사전 훑기, 카메라에서 필터 찾기,
    // 사전 네 개 새로 만들기)가 더 든다.
    //   정지: 게임이 지울 자리에서 OnDestroy 의 일(카메라에 붙인 필터 지우기, 필터 기록 지우기)을 똑같이 하고 효과만 남긴다.
    //   재생: 이벤트가 그대로면 풀어 둔 값은 그대로 두고, 필터를 카메라에 붙이거나 찾는 Setup 만 게임 함수로 다시 한다. 같은 카메라·같은 필터의 세 번째부터는
    //         Setup 이 하는 일이 "이미 붙은 필터를 찾아 적기"뿐이라(필터 기록 넣기는 이미 들어 있어 바뀌지 않고, 처음 값 저장은 두 번째부터 늘 거짓) 찾아 둔 것을 적는다.
    internal static partial class FfxReuse
    {
        internal static bool KeepAdv = true, AdvQuickOn = true, AdvSplit = true;   // AdvSplit: 효과가 많은 타일에 나눠 붙인 것도
        internal static long AdvLeft, AdvQuick, AdvFull;
        private struct AdvSeen { internal GameObject Target; internal Component Found; internal int Times; }
        private static readonly Dictionary<string, AdvSeen> advFore = new Dictionary<string, AdvSeen>(StringComparer.Ordinal), advBack = new Dictionary<string, AdvSeen>(StringComparer.Ordinal);
        private static Action<ffxSetFilterAdvancedPlus> advEnd; private static readonly List<GameObject> advNone = new List<GameObject>(0);
        private static AccessTools.FieldRef<object, List<GameObject>> advTargets, advAdded; private static AccessTools.FieldRef<object, Dictionary<GameObject, Component>> advComps;
        private static AccessTools.FieldRef<object, Dictionary<GameObject, MonoBehaviour>> advMonos; private static AccessTools.FieldRef<object, bool> advSave;
        private static bool advQuick;   // 이번 재생에서 풀어 둔 값을 그대로 써도 되나

        // Build 에서: 이 종류의 OnDestroy 는 우리가 대신 부르므로 남길 수 있다
        private static bool Leaves(Type t, MethodInfo m, Info inf)
        {
            if (!KeepAdv || t != typeof(ffxSetFilterAdvancedPlus) || m.Name != "OnDestroy" || m.DeclaringType != t || !GameShape.AdvFilter) return false;
            Type o = typeof(object); Func<string, FieldInfo> f = n => t.GetField(n, BindingFlags.Instance | BindingFlags.NonPublic);
            if (f("targetObjects")?.FieldType != typeof(List<GameObject>) || f("isAddedComponent")?.FieldType != typeof(List<GameObject>) || f("filterComponents")?.FieldType != typeof(Dictionary<GameObject, Component>)
                || f("filterMonoBehaviours")?.FieldType != typeof(Dictionary<GameObject, MonoBehaviour>) || f("saveOriginalValue")?.FieldType != typeof(bool)) return false;
            advTargets = RawField.Ref<List<GameObject>>(f("targetObjects")); advAdded = RawField.Ref<List<GameObject>>(f("isAddedComponent")); advComps = RawField.Ref<Dictionary<GameObject, Component>>(f("filterComponents"));
            advMonos = RawField.Ref<Dictionary<GameObject, MonoBehaviour>>(f("filterMonoBehaviours")); advSave = RawField.Ref<bool>(f("saveOriginalValue"));
            advEnd = (Action<ffxSetFilterAdvancedPlus>)Delegate.CreateDelegate(typeof(Action<ffxSetFilterAdvancedPlus>), m);
            return inf.Leave = true;
        }
        // 게임이 지울 자리에서. 나중에 정말 지워질 때 OnDestroy 가 한 번 더 불려도 할 일이 없게 대상을 비운다
        private static void AdvLeave(ffxPlusBase e)
        {
            var a = (ffxSetFilterAdvancedPlus)e; AdvLeft++;
#if AUTOTEST
            if (AdvBend) { advTargets(a) = advNone; return; }
#endif
            try { advEnd(a); } catch (Exception ex) { Debug.LogException(ex); }   // 유니티가 부를 때처럼 적고 이어 간다
            advTargets(a) = advNone;
        }
        private static void AdvBegin()
        {
            advFore.Clear(); advBack.Clear(); advQuick = false; if (!KeepAdv || !AdvQuickOn || advEnd == null) return;
            foreach (var name in new[] { "Setup", "Decode", "Awake" })
            {
                var m = AccessTools.DeclaredMethod(typeof(ffxSetFilterAdvancedPlus), name); var p = m == null ? null : Harmony.GetPatchInfo(m); if (m == null) return;
                if (p != null) foreach (var o in p.Owners) if (!Foreign.Ours(o) && Foreign.Yield("효과 되살리기", m, o)) return;
            }
            advQuick = true;
        }
        // 되돌리기 + Awake + Decode 를 한 것과 같은 상태로
        private static void AdvAgain(ffxSetFilterAdvancedPlus e)
        {
            e.triggered = false; e.runManually = false; e.startEffectOffset = 0.0; if (e.conditionalInfo == null || e.conditionalInfo.Length != 8) e.conditionalInfo = new bool[8];
            var seen = e.plane == FilterPlane.Foreground ? advFore : e.plane == FilterPlane.Background ? advBack : null;
            var added = advAdded(e); var comps = advComps(e); var monos = advMonos(e); if (added.Count != 0) added.Clear(); comps.Clear(); monos.Clear(); advSave(e) = false;
            if (seen != null && seen.TryGetValue(e.filterName, out var s) && s.Times >= 2 && s.Found != null && s.Target != null)
            {
                advTargets(e) = new List<GameObject>(1) { s.Target }; comps[s.Target] = s.Found; monos[s.Target] = (MonoBehaviour)s.Found; AdvQuick++;
                return;
            }
            e.Setup(); AdvFull++;
            var t = advTargets(e); if (seen == null || t == null || t.Count != 1 || !comps.TryGetValue(t[0], out var c)) return;
            seen.TryGetValue(e.filterName, out var was); seen[e.filterName] = new AdvSeen { Target = t[0], Found = c, Times = ReferenceEquals(was.Target, t[0]) && ReferenceEquals(was.Found, c) ? was.Times + 1 : 1 };
        }
#if AUTOTEST
        internal static bool AdvBend;   // (시험) 일부러 틀리게: 정지할 때 OnDestroy 의 일을 빼먹는다
        internal static string SetKeepAdv(bool on) { var i = GetInfo(typeof(ffxSetFilterAdvancedPlus)); if (i.Leave) i.ok = on; return "남길 수 있음 " + i.Leave + " 켬 " + i.ok + " " + i.why; }
        // 시험: 필터 기록(정적 사전들)과 카메라에 붙은 필터를 글자로. 원래 방식과 견준다
        internal static string AdvState()
        {
            var o = new List<string>();
            foreach (var f in typeof(ffxSetFilterAdvancedPlus).GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            {
                if (!(f.GetValue(null) is System.Collections.IDictionary d) || f.Name == "planeToCamera") continue;
                foreach (System.Collections.DictionaryEntry kv in d)
                {
                    var g = kv.Key as GameObject; var names = new List<string>();
                    if (kv.Value is HashSet<string> h) names.AddRange(h);
                    else if (kv.Value is System.Collections.IDictionary v) foreach (System.Collections.DictionaryEntry x in v) names.Add(x.Key + ":" + (x.Value is System.Collections.IDictionary y ? y.Count : 0));
                    names.Sort(StringComparer.Ordinal); o.Add(f.Name + "/" + (g == null ? "없음" : g.name) + "=" + string.Join(",", names));
                }
            }
            foreach (var c in new[] { scrCamera.instance.camobj, scrCamera.instance.BGcam }) if (c != null) { var l = new List<string>(); foreach (var m in c.GetComponents<MonoBehaviour>()) l.Add(m.GetType().Name + (m.enabled ? "+" : "-")); o.Add(c.name + ": " + string.Join(" ", l)); }
            o.Sort(StringComparer.Ordinal); string s = string.Join("\n", o); uint n = 2166136261; foreach (char ch in s) n = (n ^ ch) * 16777619;
            return n.ToString("X8") + " 줄 " + o.Count + " 글자 " + s.Length + " | 남김 " + AdvLeft + " 빠르게 " + AdvQuick + " Setup " + AdvFull;
        }
#endif
    }
}
