using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 맵 열기: 타일 모양 장식(AddObject, Floor)을 행성·말풍선 속 없이 복제 (2026-12-21)
    //   prefab_objectDecoration 은 오브젝트 85개(파티클 시스템 30개, 행성 3벌: 행성 하나 + 말풍선 안 둘)라 하나에 1.3ms 다(Lost 1,622개, 2.3초).
    //   타일이면 SetType 이 행성과 말풍선을 곧바로 끄고 다시 쓰지 않는다. 그 둘의 속을 비운 견본에서 복제한다(장식 Awake 가 쓰는 PlanetRenderer 는 남긴다).
    //   편집기에서 종류를 바꾸면 SetType 앞에서 원래 프리팹의 행성·말풍선으로 갈아 끼운다.
    //   행성·말풍선 안과 밖을 잇는 참조가 아는 것(planetObject·planetRenderer·bubbleObject·bubble, 되돌아오는 objectDecoration) 말고 또 있으면 쓰지 않는다.
    internal static class DecoTrim
    {
        internal static bool Enabled = true;
        internal static int Made, Filled; internal static string Why;
        private static GameObject holder, template, source;
        private static readonly HashSet<scrObjectDecoration> trimmed = new HashSet<scrObjectDecoration>(FfxReuse.RefEq<scrObjectDecoration>.I);
        private static bool installed;

        internal static void Install(Harmony h)
        {
            installed = false; Drop(); var set = AccessTools.Method(typeof(scrObjectDecoration), "SetType", new[] { typeof(ObjectDecorationType) }); if (set == null) throw new MissingMethodException("SetType");
            h.Hook(set, prefix: new HarmonyMethod(typeof(DecoTrim), nameof(SetTypePrefix)) { priority = Priority.First }); installed = true;
            Lg.I("[장식 덜 복제] 타일 모양 장식은 행성 부분 없이 만듦");
        }
        internal static void Drop() { if (holder != null) UnityEngine.Object.Destroy(holder); holder = template = source = null; trimmed.RemoveWhere(d => d == null); }

        internal static void LeaveLevel() { if (trimmed.Count > 0) trimmed.RemoveWhere(d => d == null); }   // 견본은 그대로 둔다

        internal static bool Wants(LevelEvent ev) { return Enabled && installed && ev["objectType"] is ObjectDecorationType t && t == ObjectDecorationType.Floor; }

        // 속을 비운 견본. 만들 수 없으면 null
        internal static GameObject Template(GameObject prefab)
        {
            if (!Enabled || !installed || prefab == null) return null;
            if (template != null && ReferenceEquals(source, prefab)) return template;
            Drop(); source = prefab;
            try
            {
                var d = prefab.GetComponent<scrObjectDecoration>(); Why = Check(prefab, d); if (Why != null) { Lg.I("[장식 덜 복제] 프리팹 모양이 달라 안 씀: " + Why); return null; }
                holder = new GameObject("StutterFix.DecoTrim") { hideFlags = HideFlags.HideAndDontSave }; holder.SetActive(false); UnityEngine.Object.DontDestroyOnLoad(holder);
                var t = UnityEngine.Object.Instantiate(prefab, holder.transform); var o = t.GetComponent<scrObjectDecoration>();
                Empty(o.planetRenderer.transform, null); Empty(o.planetObject.transform, o.planetRenderer.transform); Empty(o.bubbleObject.transform, null);
                o.planetObject.SetActive(false); o.bubbleObject.SetActive(false);   // 속이 빈 쪽의 Awake 는 부르지 않는다. 타일은 SetType 이 어차피 끈다
                return template = t;
            }
            catch (Exception e) { Why = e.Message; Lg.I("[장식 덜 복제] 견본을 만들지 못함: " + e.Message); if (holder != null) UnityEngine.Object.Destroy(holder); holder = template = null; return null; }
        }
        private static void Empty(Transform t, Transform keep) { for (int i = t.childCount - 1; i >= 0; i--) if (t.GetChild(i) != keep) UnityEngine.Object.DestroyImmediate(t.GetChild(i).gameObject); }
        internal static void Mark(GameObject clone) { var d = clone.GetComponent<scrObjectDecoration>(); if (d != null) { trimmed.Add(d); Made++; } }

        public static void SetTypePrefix(scrObjectDecoration __instance, ObjectDecorationType __0)
        {
            if (trimmed.Count == 0 || __0 == ObjectDecorationType.Floor || !trimmed.Contains(__instance)) return;
            Fill(__instance);
        }
        // 모드를 끌 때: SetType 앞에서 채워 줄 코드가 없어지므로 지금 모두 채운다
        internal static void FillAll()
        {
            installed = false; foreach (var d in new List<scrObjectDecoration>(trimmed)) if (d != null) try { Fill(d); } catch (Exception e) { Lg.I("[장식 덜 복제] 채우기 실패: " + e.Message); }
            trimmed.Clear(); Drop();
        }
        internal static bool IsTrimmed(scrObjectDecoration d) { return trimmed.Contains(d); }
        private static void Fill(scrObjectDecoration d)
        {
            trimmed.Remove(d); var prefab = scrDecorationManager.instance.prefab_objectDecoration; var temp = new GameObject("StutterFix.DecoTrimFill"); temp.SetActive(false);
            try
            {
                var full = UnityEngine.Object.Instantiate(prefab, temp.transform).GetComponent<scrObjectDecoration>();
                Swap(d.planetObject, full.planetObject); Swap(d.bubbleObject, full.bubbleObject);
                d.planetObject = full.planetObject; d.planetRenderer = full.planetRenderer; d.planetRenderer.objectDecoration = d; d.bubbleObject = full.bubbleObject; d.bubble = full.bubble; Filled++;
            }
            finally { UnityEngine.Object.DestroyImmediate(temp); }
        }

        private static void Swap(GameObject old, GameObject got)
        {
            int at = old.transform.GetSiblingIndex(); got.transform.SetParent(old.transform.parent, false); got.transform.SetSiblingIndex(at); UnityEngine.Object.DestroyImmediate(old);
        }

        // 행성·말풍선 안과 밖을 잇는 참조를 모두 본다
        private static string Check(GameObject prefab, scrObjectDecoration d)
        {
            if (d == null || d.planetObject == null || d.planetRenderer == null || d.bubbleObject == null || d.bubble == null) return "필드 없음";
            if (d.planetObject.transform.parent != prefab.transform || d.planetRenderer.transform.parent != d.planetObject.transform) return "행성 자리";
            if (d.bubbleObject.transform.parent != prefab.transform || d.bubble.gameObject != d.bubbleObject) return "말풍선 자리";
            return Check(prefab, d, d.planetObject.transform) ?? Check(prefab, d, d.bubbleObject.transform);
        }
        private static string Check(GameObject prefab, scrObjectDecoration d, Transform root)
        {
            foreach (var c in prefab.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (c == null) continue; bool inside = c.transform.IsChildOf(root);
                for (var t = c.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (f.FieldType.IsPrimitive || f.FieldType == typeof(string)) continue; object v = f.GetValue(c);
                        if (v is UnityEngine.Object o) { if (Cross(o, prefab.transform, root, inside) && !Known(c, f, d)) return c.GetType().Name + "." + f.Name; }
                        else if (v is IEnumerable list && !(v is string)) foreach (var x in list) if (x is UnityEngine.Object p && Cross(p, prefab.transform, root, inside)) return c.GetType().Name + "." + f.Name + "[]";
                    }
            }
            return null;
        }
        private static bool Known(MonoBehaviour c, FieldInfo f, scrObjectDecoration d) { return ReferenceEquals(c, d) && (f.Name == "planetObject" || f.Name == "planetRenderer" || f.Name == "bubbleObject" || f.Name == "bubble") || ReferenceEquals(c, d.planetRenderer) && f.Name == "objectDecoration"; }
        private static bool Cross(UnityEngine.Object o, Transform prefab, Transform root, bool inside)
        {
            if (o == null) return false; var t = o is GameObject g ? g.transform : (o as Component) != null ? ((Component)o).transform : null;
            return t != null && t.IsChildOf(prefab) && t.IsChildOf(root) != inside;
        }
    }
}
