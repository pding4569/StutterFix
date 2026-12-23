using System;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 글자·오브젝트·파티클 장식과, 화면에 고정된(크기·회전·자리) 이미지 장식의 매 프레임 위치 갱신(scrDecoration.UpdatePosition)을 가볍게 한다. 보통 이미지 장식은 TightLate 가 맡는다.
    // 2026-12-22 집계(HELLO 50초): 프레임당 파티클 55개 88us, 화면 고정 이미지 18개 41us, 오브젝트 16개 24us. 거의 다 카메라를 따라 정말로 바뀌므로 한 번에 드는 값을 줄이는 것이 핵심이다.
    // 원래 코드는 보이는 장식마다 매 프레임 localPosition 에 시작 자리를 쓰고, 시차 계산 뒤 position 을 다시 쓰고, 회전·크기·충돌체까지 다시 쓴다.
    // 값이 그대로여도 자리가 두 번 바뀌므로 엔진은 바뀐 것으로 치고 렌더러 갱신까지 다시 한다.
    // 여기서는 같은 식으로 마지막 값만 구하고, (1) 넣을 값이 지난번에 넣은 값과 비트까지 같고 (2) 엔진이 지금 갖고 있는 값도 그때 그대로일 때만 쓰기를 건너뛴다.
    // (2)는 엔진 메모리에서 바로 읽는다(EngineRead). 다른 코드가 중간에 자리를 바꿨으면 여기서 걸려 다시 쓴다.
    internal static unsafe class LateLean
    {
        internal static bool Enabled = true, Masks = true;
        internal static long Done, Wrote, KeptAll, Checks, Wrong; internal static bool Verify; private static string first = "";
        private static bool bad;                       // 엔진 메모리 자리가 예상과 다르면 이번 실행에서 쓰지 않는다
        internal static int ColliderEpoch = 1;         // 타일 충돌체 점을 쓰는 게임 코드(두 곳)가 불릴 때마다 올라간다
        internal struct Memo
        {
            internal bool Has; internal long p0, r0, r1, s0; internal int p1, s1;      // 지난번에 넣은 값
            internal long np0, nr0, nr1, ns0; internal int np1, ns1;                    // 그 직후 엔진이 갖고 있던 값
            internal int ColEpoch; internal object Col, Key; internal long cs0; internal int cs1; internal ParticleFix.State Particle;
        }
        private static readonly AccessTools.FieldRef<scrParallax, bool> inited = AccessTools.FieldRefAccess<scrParallax, bool>("inited");
        private static readonly AccessTools.FieldRef<scrParallax, bool> isDeco = AccessTools.FieldRefAccess<scrParallax, bool>("isDecoration");
        private static readonly AccessTools.FieldRef<scrParallax, Transform> cached = AccessTools.FieldRefAccess<scrParallax, Transform>("cachedTransform");
        private static readonly AccessTools.FieldRef<scrParallax, Vector2> start = AccessTools.FieldRefAccess<scrParallax, Vector2>("startPosition");
        private static readonly AccessTools.FieldRef<scrParallax, Vector2> end = AccessTools.FieldRefAccess<scrParallax, Vector2>("endPosition");

        internal static void Install(Harmony h)
        {
            h.Hook(AccessTools.DeclaredMethod(typeof(scrObjectDecoration), "SetScale"), prefix: new HarmonyMethod(typeof(LateLean), nameof(ColliderChanging)));
            h.Hook(AccessTools.Method(typeof(FloorMesh), "GenerateCollider"), prefix: new HarmonyMethod(typeof(LateLean), nameof(ColliderChanging)));
        }
        // TightLate 가 맵·카메라가 바뀔 때 한 번 부른다. 건너뛰게 될 함수에 다른 패치가 붙어 있으면 이 경로만 끈다
        private static bool compatible; private static string why = "";
        internal static void Prepare()
        {
            compatible = true;
            foreach (var spec in new[] { (typeof(scrDecoration), "GetVisible"), (typeof(scrDecoration), "UpdateShader"), (typeof(scrParticleDecoration), "SetScale"), (typeof(scrObjectDecoration), "GetVisible"), (typeof(scrObjectDecoration), "SetScale") })
            {
                var method = AccessTools.DeclaredMethod(spec.Item1, spec.Item2); var info = method == null ? null : Harmony.GetPatchInfo(method); if (info == null) continue;
                foreach (var id in info.Owners)
                {
                    if (id == Main.Entry.Info.Id || id == "StutterFix.objfloorbatch") continue;   // 앞은 기억(ParticleFix)과 ColliderChanging, 뒤는 Touch: 바뀌었을 때 Apply 가 직접 부른다
                    if (!Foreign.Ours(id) && !Foreign.Yield("장식 갱신", method, id)) continue;
                    string w = spec.Item1.Name + "." + spec.Item2 + " " + id; if (w != why) Lg.I("[장식 갱신] 다른 패치 때문에 원래 방식: " + w); why = w; compatible = false; return;
                }
            }
        }
        public static void ColliderChanging() { unchecked { ColliderEpoch++; } }

        // 장식을 도는 동안 바뀌지 않는 값은 한 바퀴에 한 번만 구한다(카메라를 바꾸는 코드는 이 고리 안에 없다)
        private static bool haveZoom, haveTurn, haveRect, havePoint, havePlanet; private static float zoom, turn; private static Rect rect; private static Vector2 pointAt, point, planetAt; private static scrPlanet planet; private static Camera view; private static scrController ctl;
        // 네이티브 묶음(LateBatch)이 다음 프레임부터 알아볼 것: 방금 처리한 장식의 종류와, 변환이 아닌 부분을 무엇으로 만들었는지
        internal static int LastKind; internal static Vector2 LastScale; internal static object LastKey; internal static long LastAt, LastBox;   // 4: 행성 모양(LastAt: 상자 크기를 읽는 변환의 엔진 주소, LastBox: 그 크기)
        internal static bool General { get { return Enabled && compatible && !bad && EngineRead.LocalOk; } }
        internal static long Screen(out float zoomNow, out float turnNow, out Rect rectNow, out float tile) { zoomNow = Zoom(); turnNow = Turn(); if (!haveRect) { rect = view.pixelRect; haveRect = true; } rectNow = rect; tile = ctl.tileSize; return EngineRead.Ptr(view); }
        internal static void Begin() { haveZoom = haveTurn = haveRect = havePoint = havePlanet = false; ctl = ADOBase.controller; view = ctl.camy.camobj; }
        private static float Zoom() { if (!haveZoom) { zoom = view.orthographicSize * 0.2f / (ADOBase.customLevel.levelData.camZoom / 100f); haveZoom = true; } return zoom; }
        private static float Turn() { if (!haveTurn) { turn = ctl.camy.transform.rotation.eulerAngles.z; haveTurn = true; } return turn; }
        private static Vector2 Point(Vector2 rel)
        {
            if (!haveRect) { rect = view.pixelRect; haveRect = true; }
            if (havePoint && rel.x == pointAt.x && rel.y == pointAt.y) return point;
            var v = new Vector2(rect.width * rel.x, rect.height * rel.y); point = view.ScreenToWorldPoint(new Vector2(rect.x, rect.y) + v); pointAt = rel; havePoint = true; return point;
        }
        private static Vector2 At(scrPlanet p) { if (!havePlanet || !ReferenceEquals(p, planet)) { planet = p; planetAt = p.transform.position; havePlanet = true; } return planetAt; }

        // 맡았으면 true (LogicUpdate 전체를 대신함). 조금이라도 다른 모양이면 false 이고 원래 코드가 돈다.
        // visual: TightLate 가 마스크·메시·숨김·히트박스가 아님을 이미 확인한 이미지 장식(화면 크기·회전 고정, 화면 자리 고정 때문에 그쪽 식을 못 쓰는 것)
        internal static bool Try(TightLate.Entry e, scrDecoration d, Transform parent, bool parentOK, Transform camera, Vector3 cam, bool visual, bool look = false)
        {
            if (!Enabled || !compatible || bad || e == null || !parentOK || !EngineRead.LocalOk) return false;
            var type = d.GetType(); int kind = type == typeof(scrParticleDecoration) ? 3 : type == typeof(scrObjectDecoration) ? 2 : type == typeof(scrTextDecoration) ? 1 : 0;
            if ((kind == 0) != visual || d.stickToFloor || EngineRead.Ptr(d) == 0) { e.Lean.Has = false; return false; }
            var p = d.parallax; var pivot = d.pivotTrans;
            if ((object)p == null || (object)pivot == null || !inited(p) || !isDeco(p) || !ReferenceEquals(p.decoration, d) || !ReferenceEquals(cached(p), pivot) || !ReferenceEquals(p.cameraTransform, camera)
                || !TightLate.ParentFine(e, pivot, parent) || ((!visual || look) && !d.GetVisible())) { e.Lean.Has = false; return false; }
            Apply(ref e.Lean, d, p, pivot, cam, kind); Done++; e.Near = TightLate.FrameNow;
            if (d.hitbox != 0) d.UpdateHitboxState();   // LogicUpdate 의 마지막 단계
#if DEV || AUTOTEST
            if (Verify) { pick = unchecked(pick * 1664525u + 1013904223u); if (pick >> 28 == 0) Compare(e, d, kind); }   // 장식 수와 맞물려 늘 같은 장식만 고르지 않게 무작위로 뽑는다
#endif
            return true;
        }

        private static void Apply(ref Memo m, scrDecoration d, scrParallax p, Transform pivot, Vector3 camera, int kind)
        {
            // 원래 식·원래 차례: UpdatePosition -> SetNewStartPosition -> SetTrans -> SetRotation -> SetScale
            Vector2 follow = Vector2.zero; if ((object)d.followPlanet != null && !ctl.paused && d.followPlanet != null) follow = At(d.followPlanet);
            Vector2 pos = d.pivotPosVec + follow; Vector3 pos3 = pos; start(p) = pos3; p.posCamAtStart = pos; Vector2 u;
            if (p.clampToScreen) u = Point(p.screenRelativePos);
            else { u = (Vector2)(camera - p.posCamAtStart) * new Vector2(p.multiplier_x, p.multiplier_y) + start(p); if (p.dontAlterX) u.x = pos.x; if (p.dontAlterY) u.y = pos.y; }
            LastKind = -1; LastKey = null; Vector2 camScale = LastScale = (d.lockScale ? Zoom() : 1f) * (d.scaleMultiplier * d.textureScaleMultiplier); Vector2 offset = d.parallaxOffset * camScale / d.textureScaleMultiplier; Vector2 result = u + offset; end(p) = result;
            var np = new Vector3(result.x, result.y, 0f); float angle = d.startRot + d.rotAngle; if (d.lockRotation) angle += Turn(); Vector2 scale = d.scaleVec * camScale * (Vector2)Vector3.one; var ns = new Vector3(scale.x, scale.y, 1f);
            // 회전은 각도 하나로 정해지므로(Quaternion.Euler 는 순수 함수) 각도의 비트를 기억한다
            long p0 = *(long*)&np, s0 = *(long*)&ns; int p1 = *(int*)&np.z, s1 = *(int*)&ns.z; long r0 = *(int*)&angle; float* f = EngineRead.Trs(pivot);
            bool have = m.Has && f != null, wrote = false;
            bool movePos = !(have && p0 == m.p0 && p1 == m.p1 && *(long*)f == m.np0 && *(int*)(f + 2) == m.np1), moveRot = !(have && r0 == m.r0 && *(long*)(f + 4) == m.nr0 && *(long*)(f + 6) == m.nr1);
            // 부모가 항등이므로(TightLate 가 확인) 두 가지를 함께 넣어도 따로 넣은 것과 같다(대조로 확인)
            if (movePos && moveRot) { pivot.SetPositionAndRotation(np, Quaternion.Euler(0f, 0f, angle)); wrote = true; }
            else if (movePos) { pivot.position = np; wrote = true; }
            else if (moveRot) { pivot.rotation = Quaternion.Euler(0f, 0f, angle); wrote = true; }
            if (kind == 3) { if (!ParticleFix.TryApplyScale((scrParticleDecoration)d, d.scaleVec, camScale, ref m.Particle)) ((scrParticleDecoration)d).SetScale(d.scaleVec); else { LastKind = 3; LastKey = m.Particle; } }
            else if (!(have && s0 == m.s0 && s1 == m.s1 && *(long*)(f + 8) == m.ns0 && *(int*)(f + 10) == m.ns1)) { pivot.localScale = ns; wrote = true; }
            if (wrote)
            {
                Wrote++; f = EngineRead.Trs(pivot); bool firstTime = !m.Has; m.Has = false; if (f == null) return;
                if (firstTime) { var a = pivot.localPosition; var b = pivot.localRotation; var c = pivot.localScale; if (*(long*)&a != *(long*)f || *(int*)&a.z != *(int*)(f + 2) || *(long*)&b != *(long*)(f + 4) || *(long*)&b.z != *(long*)(f + 6) || *(long*)&c != *(long*)(f + 8) || *(int*)&c.z != *(int*)(f + 10)) { bad = true; Lg.I("[장식 갱신] 엔진 변환 자리가 예상과 달라 원래 방식으로 둡니다"); return; } }
                m.p0 = p0; m.p1 = p1; m.r0 = r0; m.s0 = s0; m.s1 = s1; m.np0 = *(long*)f; m.np1 = *(int*)(f + 2); m.nr0 = *(long*)(f + 4); m.nr1 = *(long*)(f + 6); m.ns0 = *(long*)(f + 8); m.ns1 = *(int*)(f + 10); m.Has = true;
            }
            else KeptAll++;
            if (kind == 2)
            {
                var o = (scrObjectDecoration)d; Collider(ref m, o); if (wrote) ObjFloorBatch.Touch(d);
                if (o.objectType == ObjectDecorationType.Floor) { var key = ((FloorMeshRenderer)o.floor.floorRenderer).floorMesh.cacheKey; if (key == null || ReferenceEquals(m.Key, key) && m.ColEpoch == ColliderEpoch) { LastKind = 2; LastKey = key; } }
                else if (o.objectType == ObjectDecorationType.Planet && m.ColEpoch == -1) { LastAt = EngineRead.Ptr(o.planetRenderer.transform); if (LastAt != 0) { LastKind = 4; LastKey = o.planetRenderer; LastBox = m.cs0; } }
            }
        }

        // scrObjectDecoration.SetScale 의 나머지: 고르기 상자·타일 모양 충돌체
        private static void Collider(ref Memo m, scrObjectDecoration d)
        {
            d.bordersScaleMultiplier = Vector2.one;
            if (d.objectType == ObjectDecorationType.Planet)
            {
                Vector3 v = d.planetRenderer.transform.localScale; long a = *(long*)&v; if (ReferenceEquals(m.Col, d.editorCollider) && m.ColEpoch == -1 && a == m.cs0) return;
                d.editorCollider.size = v; m.Col = d.editorCollider; m.ColEpoch = -1; m.cs0 = a;   // 이 상자의 크기를 쓰는 곳은 SetScale 뿐
            }
            else if (d.objectType == ObjectDecorationType.Floor)
            {
                var mesh = ((FloorMeshRenderer)d.floor.floorRenderer).floorMesh; object key = mesh.cacheKey;
                if (key != null && !(ReferenceEquals(m.Key, key) && m.ColEpoch == ColliderEpoch && ReferenceEquals(m.Col, d.polygonCollider)) && FloorMesh.cache.TryGetValue(mesh.cacheKey, out var value))
                { d.polygonCollider.points = value.polygon; m.Key = key; m.Col = d.polygonCollider; m.ColEpoch = ColliderEpoch; }
                d.bordersScaleMultiplier.x *= ADOBase.controller.tileSize;
            }
        }

#if DEV || AUTOTEST
        private static uint pick = 1; private static long zeroSign; private static string zeroFirst = "";
        private static string Hex(Quaternion q) { int* i = (int*)&q; return i[0].ToString("x8") + " " + i[1].ToString("x8") + " " + i[2].ToString("x8") + " " + i[3].ToString("x8"); }
        private static bool Near(Quaternion a, Quaternion b) => a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w;   // 비트는 달라도 숫자는 같다(0 의 부호)
        private struct Shot { internal Vector3 P, S, Lp, Cam, Shape, Pl; internal Quaternion R, Lr; internal Vector2 Start, End, Scale, Borders, Box; internal float Angle; internal Vector2[] Points; internal Vector3 Giz; }
        private static Shot Read(scrDecoration d, int kind)
        {
            var t = d.pivotTrans; var p = d.parallax; var s = new Shot { P = t.position, R = t.rotation, S = t.localScale, Lp = t.localPosition, Lr = t.localRotation, Cam = p.posCamAtStart, Start = start(p), End = end(p), Scale = d.scaleVec, Angle = d.rotAngle };
            if (kind == 3) { var q = (scrParticleDecoration)d; s.Shape = q.particleSystem.shape.scale; s.Pl = q.particleTransform.localScale; if (q.editorCollider != null) s.Box = q.editorCollider.size; if (q.gizmoTransform != null) s.Giz = q.gizmoTransform.localScale; }
            if (kind == 2) { var o = (scrObjectDecoration)d; s.Borders = o.bordersScaleMultiplier; if (o.objectType == ObjectDecorationType.Planet) s.Box = o.editorCollider.size; if (o.objectType == ObjectDecorationType.Floor) s.Points = o.polygonCollider.points; }
            return s;
        }
        private static bool Bits<T>(T a, T b) where T : unmanaged { byte* x = (byte*)&a, y = (byte*)&b; for (int i = 0; i < sizeof(T); i++) if (x[i] != y[i]) return false; return true; }
        // 원래 UpdatePosition 을 바로 이어서 불러 결과가 비트까지 같은지 본다
        internal static void Compare(TightLate.Entry e, scrDecoration d, int kind)
        {
            var a = Read(d, kind); if (kind == 3) ParticleFix.Forget((scrParticleDecoration)d); d.UpdatePosition(); var b = Read(d, kind); Checks++; e.Lean.Has = false;
            string w = ""; if (!Bits(a.P, b.P) || !Bits(a.Lp, b.Lp)) w += " 자리 " + a.P.ToString("R") + "/" + b.P.ToString("R"); if (!Bits(a.R, b.R) || !Bits(a.Lr, b.Lr)) { if (Near(a.R, b.R) && Near(a.Lr, b.Lr)) { if (zeroSign++ == 0) zeroFirst = d.name + " 월드 " + Hex(a.R) + " / " + Hex(b.R) + " 로컬 " + Hex(a.Lr) + " / " + Hex(b.Lr) + " 각도 " + (d.startRot + d.rotAngle).ToString("R"); } else w += " 회전 " + Hex(a.R) + "/" + Hex(b.R); } if (!Bits(a.S, b.S)) w += " 크기 " + a.S.ToString("R") + "/" + b.S.ToString("R");
            if (!Bits(a.Cam, b.Cam) || !Bits(a.Start, b.Start) || !Bits(a.End, b.End)) w += " 시차"; if (!Bits(a.Scale, b.Scale) || !Bits(a.Angle, b.Angle) || !Bits(a.Borders, b.Borders)) w += " 값"; if (!Bits(a.Shape, b.Shape) || !Bits(a.Pl, b.Pl)) w += " 파티클"; if (!Bits(a.Box, b.Box) || !Bits(a.Giz, b.Giz)) w += " 상자·기즈모";
            if (a.Points != null) { bool same = b.Points != null && a.Points.Length == b.Points.Length; for (int i = 0; same && i < a.Points.Length; i++) same = Bits(a.Points[i], b.Points[i]); if (!same) w += " 충돌체 점"; }
            if (w == "") return; Wrong++; if (first == "") first = d.name + w; if (Wrong < 6) Lg.I("[장식 갱신] 다름: " + d.name + " 종류 " + kind + w);
        }
        internal static string Command(string a)
        {
            if (a == "verify") { Verify = true; Checks = Wrong = zeroSign = 0; first = zeroFirst = ""; } else if (a == "verify off") Verify = false; else if (a == "on") Enabled = true; else if (a == "off") Enabled = false; else if (a == "masks on") Masks = true; else if (a == "masks off") Masks = false; else if (a == "reset") Done = Wrote = KeptAll = 0;
            return "켬 " + Enabled + " 호환 " + compatible + " 자리 다름 " + bad + " | 맡음 " + Done + " 씀 " + Wrote + " 그대로 " + KeptAll + " | 대조 " + Checks + " 다름 " + Wrong + " " + first + " | 0 의 부호만 다름 " + zeroSign + " " + zeroFirst;
        }
#endif
    }
}
