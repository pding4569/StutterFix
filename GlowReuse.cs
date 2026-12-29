using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 타일 초기화 때 위 발광(topGlow) 다시 쓰기.
    //
    // scrFloor.Reset 은 타일마다 topGlow 를 Destroy 하고 바로 뒤 Awake 에서 같은 프리팹을 Instantiate 한다. 편집기는 재생을 누를 때와
    // 편집으로 나갈 때마다 모든 타일을 Reset 하므로(Lost Requiem 15,001개) 만드는 데만 매번 0.13~0.18초였다(2026-12-20 표본).
    // 지우고 새로 만드는 대신, 게임이 바꾸는 값(색·스프라이트·정렬·레이어·변환·켜짐)을 프리팹 값으로 되돌려 같은 자리에 쓴다.
    // Awake·Start 의 나머지(이름, 크기, ToggleVisible 연결, 정렬 순서, 켜고 끄기)는 게임 코드가 새 객체와 똑같이 한다.
    //
    // 원래대로 지우고 새로 만드는 경우: 지금 화면에 보임(OnBecameVisible/Invisible 이 타일 스크립트를 켜고 끄므로 새 객체와 달라진다),
    // 가짜 타일, 공식 맵, 자식·컴포넌트·재질·뒤집기·마스크가 프리팹과 다름(다른 모드가 손댐).
    internal static class GlowReuse
    {
        internal static bool Enabled = true;
        internal static long Reused, Fresh;
        private static int sites;
        private static GameObject kept, prefab;
        private static Transform keptParent;
        private static SpriteRenderer pr; private static ToggleVisible pt;
        private static int pLayer, pSort, pComps; private static Material pMat; private static Sprite pSprite; private static Color pColor;
        private static Vector3 pPos, pScale; private static Quaternion pRot; private static bool pFlipX, pFlipY, pOk, pOn, pTvOn; private static SpriteDrawMode pDraw; private static SpriteMaskInteraction pMask;

        internal static void Install(Harmony h)
        {
            sites = 0;
            var reset = AccessTools.DeclaredMethod(typeof(scrFloor), "Reset"); var awake = AccessTools.DeclaredMethod(typeof(scrFloor), "Awake");
            if (reset == null || awake == null) { Lg.I("[타일 발광 다시 쓰기] 대상 함수 없음 - 원래대로"); return; }
            h.Hook(awake, transpiler: new HarmonyMethod(typeof(GlowReuse), nameof(AwakeIl)));
            int a = sites;
            h.Hook(reset, transpiler: new HarmonyMethod(typeof(GlowReuse), nameof(ResetIl)), finalizer: new HarmonyMethod(typeof(GlowReuse), nameof(ResetDone)));
            if (a != 1 || sites != 1) { Lg.I("[타일 발광 다시 쓰기] 게임 코드 모양이 다름(" + a + "/" + sites + ") - 원래대로"); Enabled = false; }
        }

        // gc.prefab_topGlow 를 읽은 뒤 첫 Instantiate 하나
        public static IEnumerable<CodeInstruction> AwakeIl(IEnumerable<CodeInstruction> ins)
        {
            var field = AccessTools.Field(typeof(RDConstants), "prefab_topGlow"); bool near = false; sites = 0;
            foreach (var c in ins)
            {
                if (field != null && c.opcode == OpCodes.Ldfld && Equals(c.operand, field)) near = true;
                else if (near && c.opcode == OpCodes.Call && c.operand is System.Reflection.MethodInfo m && m.Name == "Instantiate" && m.ReturnType == typeof(GameObject)
                    && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(Transform))
                { near = false; sites++; c.operand = AccessTools.Method(typeof(GlowReuse), nameof(Make)); }
                yield return c;
            }
        }

        // Destroy(topGlow.gameObject) 하나 -> Drop(topGlow.gameObject, this)
        public static IEnumerable<CodeInstruction> ResetIl(IEnumerable<CodeInstruction> ins)
        {
            var field = AccessTools.Field(typeof(scrFloor), "topGlow"); var list = new List<CodeInstruction>(ins); sites = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (i >= 2 && c.opcode == OpCodes.Call && c.operand is System.Reflection.MethodInfo m && m.Name == "Destroy" && m.DeclaringType == typeof(UnityEngine.Object) && m.GetParameters().Length == 1
                    && list[i - 2].opcode == OpCodes.Ldfld && Equals(list[i - 2].operand, field))
                { sites++; yield return new CodeInstruction(OpCodes.Ldarg_0); c.operand = AccessTools.Method(typeof(GlowReuse), nameof(Drop)); }
                yield return c;
            }
        }

        private static bool ReadPrefab(GameObject p)
        {
            if (ReferenceEquals(p, prefab)) return pOk;
            prefab = p; pOk = false;
            if (p == null) return false;
            pr = p.GetComponent<SpriteRenderer>(); pt = p.GetComponent<ToggleVisible>();
            if (pr == null || pt == null || p.transform.childCount != 0)
            { Lg.I("[타일 발광 다시 쓰기] 프리팹 모양이 다름(그림 " + (pr != null) + ", 켜고 끄기 " + (pt != null) + ", 자식 " + p.transform.childCount + ") - 원래대로"); return false; }
            pLayer = p.layer; pSort = pr.sortingLayerID; pComps = p.GetComponentCount(); pMat = pr.sharedMaterial; pSprite = pr.sprite; pColor = pr.color;
            pPos = p.transform.localPosition; pRot = p.transform.localRotation; pScale = p.transform.localScale;
            pFlipX = pr.flipX; pFlipY = pr.flipY; pDraw = pr.drawMode; pMask = pr.maskInteraction;
            pOn = pr.enabled; pTvOn = pt.enabled;
            return pOk = true;
        }

        public static void Drop(UnityEngine.Object glow, scrFloor f)
        {
            int why = Why(glow as GameObject, f);
            if (why == 0) { kept = (GameObject)glow; keptParent = f.transform; return; }
            Refused[why]++;
            UnityEngine.Object.Destroy(glow);
        }

        internal static readonly long[] Refused = new long[9];
        // 프리팹 값으로 되돌리면 새로 만든 것과 같아지는 발광인가
        internal static bool Plain(scrFloor f) { return Why(f.topGlow.gameObject, f) == 0; }
        // 새로 만든 발광이 Awake 까지 지난 모습(크기 1.28). 이름·부모는 그대로다
        internal static void Fresh1(scrFloor f)
        {
            var r = f.topGlow; var v = r.GetComponent<ToggleVisible>(); var t = r.transform;
            r.color = pColor; r.sprite = pSprite; r.enabled = pOn;
            v.enabled = pTvOn; v.ignoreIfDisabled = pt.ignoreIfDisabled; v.scriptToToggle = f;
            t.SetLocalPositionAndRotation(pPos, pRot); t.localScale = new Vector3(1.28f, 1.28f, pScale.z);
            if (t.GetSiblingIndex() != t.parent.childCount - 1) t.SetAsLastSibling();
            Reused++;
        }
        private static int Why(GameObject go, scrFloor f)
        {
            var r = f.topGlow;
            if (!Enabled || (object)go == null) return 1;
            if (f.isFake || scnGame.instance == null) return 2;
            if (RDConstants.data == null || !ReadPrefab(RDConstants.data.prefab_topGlow)) return 3;
            if (r.isVisible) return 4;
            if (go.layer != pLayer || r.sortingLayerID != pSort) return 5;
            if (!ReferenceEquals(r.sharedMaterial, pMat)) return 6;
            if (r.flipX != pFlipX || r.flipY != pFlipY || r.drawMode != pDraw || r.maskInteraction != pMask) return 7;
            var t = go.transform;
            return go.GetComponentCount() != pComps || t.childCount != 0 || !ReferenceEquals(t.parent, f.transform) ? 8 : 0;
        }

        public static GameObject Make(GameObject original, Transform parent)
        {
            var go = kept; kept = null;
            if ((object)go != null)
            {
                if (ReferenceEquals(parent, keptParent) && ReferenceEquals(original, prefab))
                {
                    var r = go.GetComponent<SpriteRenderer>(); var v = go.GetComponent<ToggleVisible>(); var t = go.transform;
                    r.color = pColor; r.sprite = pSprite; r.enabled = pOn;
                    v.enabled = pTvOn; v.ignoreIfDisabled = pt.ignoreIfDisabled;
                    t.SetLocalPositionAndRotation(pPos, pRot); t.localScale = pScale;
                    if (t.GetSiblingIndex() != parent.childCount - 1) t.SetAsLastSibling();
                    // 켜기: 새 객체는 프리팹의 켜짐 상태로 태어나고 바로 뒤 Start 가 SetActive 로 정한다(가짜 타일이 아니면 항상). 그래서 여기서는 건드리지 않는다.
                    Reused++;
                    return go;
                }
                UnityEngine.Object.Destroy(go);
            }
            Fresh++;
            return UnityEngine.Object.Instantiate(original, parent);
        }

        public static Exception ResetDone(Exception __exception)
        {
            if ((object)kept != null) { var go = kept; kept = null; if (go != null) UnityEngine.Object.Destroy(go); }
            return __exception;
        }
    }
}
