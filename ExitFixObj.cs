using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 타일 모양 장식(scrObjectDecoration, Floor)도 판 중에 안 바뀌었으면 가볍게 (2026-12-20).
    // Lost 는 타일 장식 1,628개가 재생·나가기마다 원래 Setup(하나 약 90us: 색·스타일·아이콘 세 번·충돌체 켜기 두 번·충돌체 점 넣기 두 번)을 거쳤다.
    // 판단은 그림 장식(ExitFix)과 같다: Setup 이 정하는 필드가 찍어 둔 값과 같고, 흔적이 안 남는 설정 함수가 그 뒤로 불린 적 없다(Touch).
    // 한 가지 색(Single)이고 움직이는 아이콘이 아닌 것만(나머지는 매 프레임 색·그림이 바뀐다). 곡 속도·bpm 에서 나오는 값이 있어 그것도 같아야 한다.
    internal static partial class ExitFix
    {
        internal static bool WideObject = true;
        internal static long ObjectLight;

        private struct ObjBase
        {
            public scrObjectDecoration D; public bool Ok;
            public Vector2 PivotPos, PivotOff, ParOff, Scale, StartPos;
            public float Rot, StartRot, ScaleMul, Opa, MulX, MulY, FloorOpa, AnimDur, Speed, IconAngle, Angle0, Angle1;
            public Color Col, Color1, Color2, Shown, Glow, GlowShown;
            public bool RendEn, ForceHide, LockRot, LockScale, GlowOn, RedSwirl, Gray, Outline;
            public DecPlacementType Place; public scrFloor Floor; public int FloorNum, Curv, Order; public LevelEvent Source;
            public HashSet<string> Tags; public int TagsCount; public string DecoTag; public string[] RemoveTags;
            public FloorIcon Icon; public Material Mat; public string Mesh;
        }
        private static ObjBase[] objs = new ObjBase[0];
        private static float basePitch, baseBpm;
        private static AccessTools.FieldRef<scrFloor, float> opacityLast;

        private static void InstallObject(Harmony h, HarmonyMethod touch)
        {
            try
            {
                foreach (var m in typeof(scrObjectDecoration).GetMethods(AccessTools.all))
                    if (m.DeclaringType == typeof(scrObjectDecoration) && !m.IsAbstract && m.ReturnType == typeof(void) && (m.Name.StartsWith("SetFloor", StringComparison.Ordinal) || m.Name == "SetType" || m.Name == "SetDepth") && m.Name != "SetFloorOpacity" && m.Name != "SetFloorGlowColor")
                        h.Hook(m, prefix: touch);   // SetFloorOpacity·SetFloorGlowColor 는 색 다시 넣기(ApplyColor)마다 불리고 값이 필드에 남는다
                InstallPoints(h);
                opacityLast = AccessTools.FieldRefAccess<scrFloor, float>("opacityLastFrame");
            }
            catch (Exception ex) { WideObject = false; Lg.I("[나가기] 타일 장식 가볍게 설치 실패: " + ex.Message); }
        }

        // 편집용 충돌체의 점은 타일 모양 표(FloorMesh.cache)의 배열을 그대로 넣는다. 크기를 정할 때마다 같은 배열을 다시 넣던 것을 건너뛴다
        internal static bool SamePoints = true; internal static long PointsSkipped, PointsSet;
        private sealed class Held { public Vector2[] P; }
        private static ConditionalWeakTable<object, Held> lastPoints = new ConditionalWeakTable<object, Held>();
        public static void SetPoints(PolygonCollider2D c, Vector2[] p)
        {
            if (SamePoints && (object)c != null && p != null)
            {
                Held held;
                if (!lastPoints.TryGetValue(c, out held)) { held = new Held(); lastPoints.Add(c, held); }
                else if (ReferenceEquals(held.P, p)) { PointsSkipped++; return; }
                held.P = null; c.points = p; held.P = p; PointsSet++; return;
            }
            c.points = p; Held old; if ((object)c != null && lastPoints.TryGetValue(c, out old)) old.P = null;
        }
        private static void InstallPoints(Harmony h)
        {
            var tr = new HarmonyMethod(typeof(ExitFix), nameof(PointsIl));
            h.Hook(AccessTools.Method(typeof(scrObjectDecoration), "SetScale"), transpiler: tr);
            h.Hook(AccessTools.Method(typeof(FloorMesh), "GenerateCollider"), transpiler: tr);
        }
        public static IEnumerable<CodeInstruction> PointsIl(IEnumerable<CodeInstruction> il)
        {
            var set = AccessTools.PropertySetter(typeof(PolygonCollider2D), "points"); var mine = AccessTools.Method(typeof(ExitFix), nameof(SetPoints));
            foreach (var c in il)
            {
                if ((c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call) && Equals(c.operand, set)) { c.opcode = OpCodes.Call; c.operand = mine; }
                yield return c;
            }
        }

        private static void ForgetObjects() { Array.Clear(objs, 0, objs.Length); lastPoints = new ConditionalWeakTable<object, Held>(); }

        private static void CaptureObjects(List<scrDecoration> all)
        {
            if (objs.Length < all.Count) objs = new ObjBase[all.Count + 256]; else Array.Clear(objs, 0, objs.Length);
            basePitch = ADOBase.conductor.song.pitch; baseBpm = ADOBase.conductor.bpm;
            for (int i = 0; i < all.Count; i++)
            {
                var o = all[i] as scrObjectDecoration;
                if ((object)o == null || o == null) continue;
                ref ObjBase b = ref objs[i];
                try
                {
                    var ev = o.sourceLevelEvent; var f = o.floor;
                    if (ev == null || ev.eventType != LevelEventType.AddObject || o.decType != DecorationType.Object || o.objectType != ObjectDecorationType.Floor || o.hitbox != HitboxType.None
                        || o.stickToFloor || o.syncFloorDepth || (object)o.followPlanet != null || o.tags == null || (object)o.parallax == null || f == null || f.topGlow == null || HasComponents(ev)
                        || f.specialColorType != TrackColorType.Single || Animated(f.floorIcon) || f.freeroamArea != null) continue;
                    var r = f.floorRenderer as FloorMeshRenderer; if (r == null || r.floorMesh == null || r.material == null) continue;
                    b.D = o; b.Source = ev;
                    b.PivotPos = o.pivotPosVec; b.PivotOff = o.pivotOffsetVec; b.ParOff = o.parallaxOffset; b.Scale = o.scaleVec; b.StartPos = o.startPos;
                    b.Rot = o.rotAngle; b.StartRot = o.startRot; b.ScaleMul = o.scaleMultiplier; b.Opa = o.opacity; b.MulX = o.parallax.multiplier_x; b.MulY = o.parallax.multiplier_y;
                    b.Col = o.color; b.RendEn = rendEnRef(o); b.ForceHide = o.forceHide; b.LockRot = o.lockRotation; b.LockScale = o.lockScale; b.Place = o.placementType;
                    b.Floor = o.parentFloor; b.FloorNum = o.parentFloorNum; b.Tags = o.tags; b.TagsCount = o.tags.Count; b.DecoTag = o.decorationTag;
                    b.RemoveTags = o.tags.Count == 1 && o.tags.Contains("NO TAG") ? NoTagArr : EmptyArr;
                    b.FloorOpa = f.opacity; b.AnimDur = f.specialAnimDuration; b.Speed = f.speed; b.IconAngle = o.floorIconAngle; b.Color1 = f.specialColor1; b.Color2 = f.specialColor2; b.Shown = r.color;
                    b.Glow = o.floorGlowColor; b.GlowShown = f.topGlow.color; b.GlowOn = f.topGlow.gameObject.activeSelf; b.RedSwirl = f.redSwirl; b.Gray = f.graySetSpeedIcon; b.Outline = f.outline;
                    b.Icon = f.floorIcon; b.Order = r.sortingOrder; b.Mat = r.material; b.Angle0 = r.floorMesh._angle0; b.Angle1 = r.floorMesh._angle1; b.Curv = r.floorMesh._curvaturePoints;
                    b.Ok = true;
                }
                catch { b.Ok = false; }
            }
        }
        // 열 때 찍은 기준의 타일 장식 (2026-12-21): 첫 재생(열 때 기준)에서도 타일 모양 오브젝트 장식을 가볍게. 이전에는 첫 재생에서 모두 원래 Setup 이었다
        // (Lost 1,538개). 열 때 찍는 순간에는 타일 장식의 보이는 색(렌더러 색)이 아직 흰색이고 뒤이어 실제 색이 들어가므로(Lost 896개),
        // 편집 화면이 조용할 때 한 번, 다른 값이 모두 기준과 같은 장식만 보이는 색 기준을 지금 값으로 다시 찍는다. 가볍게 하는 길은 어차피 applyColor 로
        // 색을 다시 쓴다(두 번째 재생부터의 길과 같음). 결과는 exit-verify 로 원래 Setup 과 비교한다.
        internal static bool FirstObjects = true; internal static long OpenShownRefreshed;
        private static bool openShownDone; private static float openAt;
        internal static void OpenShownTick()
        {
            if (openShownDone || !FirstObjects || !Enabled || !haveBase || !baseFromOpen || !ADOBase.isLevelEditor) return;
            var ed = scnEditor.instance; if (ed == null || ed.playMode || Time.unscaledTime - openAt < 0.5f || Time.unscaledDeltaTime > 0.1f) return;
            openShownDone = true;
            int n = 0;
            for (int i = 0; i < objs.Length; i++)
            {
                ref ObjBase b = ref objs[i];
                if (!b.Ok || (object)b.D == null || b.D == null) continue;
                try
                {
                    var f = b.D.floor; var r = f != null ? f.floorRenderer as FloorMeshRenderer : null; if (r == null) continue;
                    var save = b.Shown; b.Shown = r.color;
                    if (!SameObject(b.D, ref b)) { b.Shown = save; continue; }
                    if (!Eq(save, b.Shown)) n++;
                }
                catch { b.Ok = false; }
            }
            OpenShownRefreshed += n;
            if (Edition.Dev || n > 0) Lg.I("[나가기] 열 때 기준의 타일 장식 보이는 색 다시 찍음 " + n + "개");
        }

        private static bool Animated(FloorIcon i) { return i == FloorIcon.AnimatedRabbit || i == FloorIcon.AnimatedSnail || i == FloorIcon.AnimatedDoubleRabbit || i == FloorIcon.AnimatedDoubleSnail; }
        private static bool Eq(Color a, Color b) { return Eq(a.r, b.r) && Eq(a.g, b.g) && Eq(a.b, b.b) && Eq(a.a, b.a); }

        private static bool SameObject(scrObjectDecoration o, ref ObjBase b)
        {
            var f = o.floor; if (f == null || f.topGlow == null) return false;
            var r = f.floorRenderer as FloorMeshRenderer; if (r == null || r.floorMesh == null || !ReferenceEquals(r.material, b.Mat) || b.Mat == null) return false;
            return Eq(o.startPos, b.StartPos) && Eq(o.startRot, b.StartRot) && Eq(o.scaleMultiplier, b.ScaleMul) && Eq(o.parallax.multiplier_x, b.MulX) && Eq(o.parallax.multiplier_y, b.MulY)
                && o.forceHide == b.ForceHide && o.lockRotation == b.LockRot && o.lockScale == b.LockScale && o.placementType == b.Place
                && ReferenceEquals(o.parentFloor, b.Floor) && o.parentFloorNum == b.FloorNum && ReferenceEquals(o.tags, b.Tags) && o.tags.Count == b.TagsCount && ReferenceEquals(o.decorationTag, b.DecoTag)
                && o.objectType == ObjectDecorationType.Floor && o.hitbox == HitboxType.None && !o.stickToFloor && !o.syncFloorDepth && (object)o.followPlanet == null
                && f.specialColorType == TrackColorType.Single && Eq(f.specialAnimDuration, b.AnimDur) && Eq(f.speed, b.Speed) && Eq(o.floorIconAngle, b.IconAngle)
                && Eq(f.specialColor1, b.Color1) && Eq(f.specialColor2, b.Color2) && Eq(r.color, b.Shown) && Eq(o.floorGlowColor, b.Glow) && f.topGlow.gameObject.activeSelf == b.GlowOn
                && f.redSwirl == b.RedSwirl && f.graySetSpeedIcon == b.Gray && f.outline == b.Outline && f.floorIcon == b.Icon && r.sortingOrder == b.Order
                && Eq(r.floorMesh._angle0, b.Angle0) && Eq(r.floorMesh._angle1, b.Angle1) && r.floorMesh._curvaturePoints == b.Curv;
        }
        private static bool SoftSame(scrObjectDecoration o, ref ObjBase b)
        {
            var f = o.floor;
            return Eq(o.pivotPosVec, b.PivotPos) && Eq(o.pivotOffsetVec, b.PivotOff) && Eq(o.parallaxOffset, b.ParOff) && Eq(o.scaleVec, b.Scale) && Eq(o.rotAngle, b.Rot)
                && Eq(o.opacity, b.Opa) && Eq(f.opacity, b.FloorOpa) && Eq(o.color, b.Col) && rendEnRef(o) == b.RendEn && Eq(f.topGlow.color, b.GlowShown);
        }

        private static bool LightObject(scrObjectDecoration o, ref ObjBase b, List<scrFloor> floors, Dictionary<string, List<scrDecoration>> tagged, bool editor)
        {
            var ev = o.sourceLevelEvent;
            if (!WideObject || !ReferenceEquals(ev, b.Source) || !Eq(ADOBase.conductor.song.pitch, basePitch) || !Eq(ADOBase.conductor.bpm, baseBpm) || !SameObject(o, ref b)) return false;
            bool soft = !SoftSame(o, ref b);
            if (soft && (!Restore || !Eq(b.Rot, 0f))) return false;
            int fn = Math.Clamp(ev.floor, 0, floors.Count - 1);
            if (fn != o.parentFloorNum || fn < 0 || fn >= floors.Count || !ReferenceEquals(floors[fn], o.parentFloor)) return false;
            // 여기부터 Setup 과 같은 순서
            o.SetPlacementType(o.placementType);
            foreach (string tag in o.tags)
            {
                List<scrDecoration> l;
                if (!tagged.TryGetValue(tag, out l)) { l = new List<scrDecoration>(); tagged[tag] = l; }
                l.Add(o);
            }
            if (!stayRun) for (int k = 0; k < b.RemoveTags.Length; k++) tagged[b.RemoveTags[k]].RemoveAll(o.Equals);
            if (soft) { o.scaleVec = b.Scale; o.parallaxOffset = b.ParOff; o.SetPosition(o.startPos, b.PivotOff); o.SetScale(b.Scale); o.SetColor(b.Col); o.SetOpacity(b.Opa); Restored++; }
            else o.SetPosition(o.startPos, o.pivotOffsetVec);
            opacityLast(o.floor) = float.MinValue;   // Setup 의 아이콘 설정이 남기는 표시: 다음 LateUpdate 가 투명도·아이콘 색·빛 색을 다시 쓴다
            if (!soft) applyColor(o);
            o.SetVisible(ev.visible && !o.forceHide);
            if (soft) o.SetRotation(0f);
            SpriteAlphaMaskUtils.doRefreshMaskCache = true;
            o.cfpCache = CfpCache(o);
            if (editor && !BoxLater.Hold) LightCollider(o);
            ObjectLight++;
            return true;
        }
        private static void LightCollider(scrObjectDecoration o)
        {
            // SetCollider(true) 의 끝 상태가 이미 그대로면 껐다 켜지 않는다(LoadFix.ToggleOn 과 같은 판단)
            var e = editColl(o); var p = polyColl(o); var a = activeColl(o);
            if (e != null && p != null && ReferenceEquals(a, p) && !e.enabled && p.enabled && e.gameObject.activeSelf) return;
            o.SetCollider(true);
        }
    }
}
