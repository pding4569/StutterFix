using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 편집기에서 재생을 누를 때 안 바뀐 타일을 처음부터 다시 놓지 않기.
    //
    // 게임은 재생을 누르면 scrLevelMaker.ResetFloor 로 모든 타일을 처음 상태로 되돌리고(재질 복사, 위 발광 다시 만들기, 아이콘·정렬)
    // 이어서 ApplyEventsToFloors 가 이벤트를 다시 입힌다. 그런데 편집으로 돌아올 때(정지)도 똑같이 했으므로, 그 뒤 편집 화면에서
    // 아무것도 바뀌지 않았으면 재질·발광은 이미 되돌린 상태다. HELLO·Lost 에서 재생마다 약 150ms.
    //
    // 스크립트의 값(약 75개)은 지금도 전부 되돌린다: scrFloor.Reset 의 앞부분 명령을 게임 DLL 에서 읽어 그대로 만든 함수로 한다.
    // 건너뛰는 것은 (1) 재질을 기본 재질에서 다시 복사, (2) 위 발광 객체 되돌리기, (3) 곧바로 덮어써지는 그리기 순서·아이콘 쓰기뿐이다.
    // 원래대로 하는 경우: 정지(맵 열기) 뒤 이벤트를 한 번이라도 더 입혔음, 타일 각도·모양이 다름, 포탈·자유 이동·가짜 타일,
    // 발광이 지금 보임, 반짝임(복사 표시)을 준 타일, 게임 코드 모양이 다름.
    //
    // 정지 때도(2026-12-29) 재질은 모두 되돌리되, 이미 그대로인 것(발광의 이름·부모, 곧바로 덮어써지는 아이콘·각도·색)은 다시 쓰지 않는다.
    // 편집할 때(타일을 놓거나 지우기, 되돌리기 등)도 게임은 모든 타일을 다시 놓는다. 있던 타일은 정지 때와 같은 길로 되돌리고, 새로 생긴 타일과 그사이 고른 적이 있는 타일은 원래대로 한다.
    internal static class TileKeep
    {
        internal static bool Enabled = true, CleanLater = true, StopOn = true, EditOn = true; internal static long Stops, StopTiles, Edits, EditTiles;
        internal static long Kept, Full, Passes;
        internal static string Why = "";

        private static bool canEdit, installed, inPlay, quick, stopping, editing; private static string path;
        private static int stage;   // 0 모름, 1 타일을 새로 놓음, 2 그 위에 이벤트를 한 번 입힘(편집 화면), 3 더 입힘
        private static scrLevelMaker maker; private static List<scrFloor> list; private static int count; private static float[] angles; private static TileShape shape; private static bool big;
        private static readonly HashSet<scrFloor> flashed = new HashSet<scrFloor>();
        private static Action<scrFloor> resetValues;
        private static AccessTools.FieldRef<scrFloor, Sprite> lastIcon, lastOutline; private static AccessTools.FieldRef<scrFloor, float> iconRatio, lastAlpha; private static int alphaId; private static AccessTools.FieldRef<scrFloor, bool> ranStart;
        private static int iconTex, outlineTex;
        // 이번 되돌리기에서 쓰는 값
        private static Material source; private static Sprite portal; private static float portalRatio; private static Texture noIcon, noOutline; private static bool glowOn, later; private static Color glowColor; private static float alpha; private static bool marked;

        internal static void Install(Harmony h)
        {
            installed = false; stage = 0;
            try
            {
                var one = AccessTools.Method(typeof(scrLevelMaker), "ResetFloor"); var loop = AccessTools.Method(typeof(scrLevelMaker), "InstantiateFloatFloors");
                var apply = AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors", new[] { typeof(List<scrFloor>), typeof(ADOFAI.LevelData), typeof(scrLevelMaker), typeof(List<ADOFAI.LevelEvent>) });
                var play = AccessTools.Method(typeof(scnEditor), "Play", Type.EmptyTypes); var flash = AccessTools.Method(typeof(scnEditor), "FlashTile");
                var reset = AccessTools.DeclaredMethod(typeof(scrFloor), "Reset");
                if (one == null || loop == null || apply == null || play == null || flash == null || reset == null) { Lg.I("[타일 그대로] 대상 함수 없음 - 원래대로"); return; }
                string why; resetValues = ValuesOf(reset, out why);
                if (resetValues == null) { Lg.I("[타일 그대로] 게임 코드 모양이 다름(" + why + ") - 원래대로"); return; }
                lastIcon = AccessTools.FieldRefAccess<scrFloor, Sprite>("lastIconSprite"); lastOutline = AccessTools.FieldRefAccess<scrFloor, Sprite>("lastIconOutlineSprite");
                iconRatio = AccessTools.FieldRefAccess<scrFloor, float>("iconSpriteScale"); ranStart = AccessTools.FieldRefAccess<scrFloor, bool>("didRunStart");
                lastAlpha = AccessTools.FieldRefAccess<scrFloor, float>("opacityLastFrame"); alphaId = Shader.PropertyToID("_Alpha");
                iconTex = Shader.PropertyToID("_IconTex"); outlineTex = Shader.PropertyToID("_IconOutlineTex");
                var make = AccessTools.Method(typeof(scrLevelMaker), "MakeLevel"); tailSites = 0;
                if (make != null) h.Hook(make, transpiler: new HarmonyMethod(typeof(TileKeep), nameof(TailIl)), finalizer: new HarmonyMethod(typeof(TileKeep), nameof(TailEnd)));
                h.Hook(loop, prefix: new HarmonyMethod(typeof(TileKeep), nameof(Begin)), finalizer: new HarmonyMethod(typeof(TileKeep), nameof(End)));
                h.Hook(one, prefix: new HarmonyMethod(typeof(TileKeep), nameof(One)));
                h.Hook(apply, postfix: new HarmonyMethod(typeof(TileKeep), nameof(Applied)));
                h.Hook(play, prefix: new HarmonyMethod(typeof(TileKeep), nameof(PlayIn)), finalizer: new HarmonyMethod(typeof(TileKeep), nameof(PlayOut)));
                h.Hook(flash, prefix: new HarmonyMethod(typeof(TileKeep), nameof(Flashed)));
                var select = AccessTools.DeclaredMethod(typeof(scnEditor), "ShowSelectedColor", new[] { typeof(scrFloor), typeof(float) }); canEdit = select != null;
                if (canEdit) h.Hook(select, prefix: new HarmonyMethod(typeof(TileKeep), nameof(Flashed)));
                installed = true;
            }
            catch (Exception ex) { Lg.I("[타일 그대로] 설치 실패, 원래대로: " + ex.Message); }
        }
        internal static void Forget() { stage = 0; quick = tail = inPlay = false; slow.Clear(); maker = null; list = null; angles = null; path = null; source = null; portal = null; noIcon = noOutline = null; flashed.Clear(); }

        // scrFloor.Reset 에서 "아이콘 그림이 있나" 를 처음 묻기 전까지: 갈래도 지역 변수도 없는 값 되돌리기뿐이다.
        // 그 명령들을 그대로 옮긴 함수를 만든다. 모르는 명령이 하나라도 있으면 쓰지 않는다.
        private static Action<scrFloor> ValuesOf(MethodBase reset, out string why)
        {
            why = null;
            var read = Array.Find(typeof(PatchProcessor).GetMethods(), x => { var q = x.GetParameters(); return x.Name == "GetOriginalInstructions" && q.Length == 2 && !q[1].IsOut; });
            if (read == null) { why = "명령 읽기 없음"; return null; }
            var code = (List<CodeInstruction>)read.Invoke(null, new object[] { reset, null }); int end = -1;
            for (int i = 1; i < code.Count; i++)
                if (code[i].opcode == OpCodes.Ldfld && ((FieldInfo)code[i].operand).Name == "iconsprite" && code[i - 1].opcode == OpCodes.Ldarg_0) { end = i - 1; break; }
            if (end < 100) { why = "앞부분 길이 " + end; return null; }
            var dm = new DynamicMethod("StutterFix_TileValues", typeof(void), new[] { typeof(scrFloor) }, typeof(scrFloor), true); var il = dm.GetILGenerator();
            int stores = 0;
            for (int i = 0; i < end; i++)
            {
                var c = code[i]; var o = c.operand;
                if (c.opcode.FlowControl != FlowControl.Next && c.opcode.FlowControl != FlowControl.Call) { why = "갈래 " + c.opcode; return null; }
                if (o == null) il.Emit(c.opcode);
                else if (o is FieldInfo f) { il.Emit(c.opcode, f); if (c.opcode == OpCodes.Stfld) stores++; }
                else if (o is MethodInfo m) il.Emit(c.opcode, m);
                else if (o is Type t) il.Emit(c.opcode, t);
                else if (o is float r4) il.Emit(c.opcode, r4);
                else if (o is double r8) il.Emit(c.opcode, r8);
                else if (o is int i4) il.Emit(c.opcode, i4);
                else if (o is sbyte i1) il.Emit(c.opcode, i1);
                else { why = "모르는 명령 " + c.opcode + " " + o.GetType().Name; return null; }
            }
            il.Emit(OpCodes.Ret);
            if (stores < 40) { why = "값 " + stores + "개"; return null; }
            return (Action<scrFloor>)dm.CreateDelegate(typeof(Action<scrFloor>));
        }

        public static void PlayIn(scnEditor __instance)
        {
            inPlay = true;
            var sel = __instance != null ? __instance.selectedFloors : null; if (sel != null) foreach (var f in sel) if (!ReferenceEquals(f, null)) flashed.Add(f);   // 고른 타일에는 이벤트 표시 같은 자식이 붙어 있다: 원래대로
        }
        public static Exception PlayOut(Exception __exception)
        {
            inPlay = false; stage = 0; flashed.Clear();
#if AUTOTEST
            if (DumpAs != null) { Take(DumpAs + "-끝"); DumpAs = null; }
#endif
            return __exception;
        }
        public static void Flashed(scrFloor floor) { if (!ReferenceEquals(floor, null)) flashed.Add(floor); }

        public static void Begin(scrLevelMaker __instance)
        {
            quick = tail = false; Why = ""; slow.Clear(); stopping = !inPlay && ExitFix.Exiting && StopOn; editing = !stopping && !inPlay && canEdit && EditOn && Editing(); if (editing) stopping = true;
            if (!installed || !inPlay && !stopping) return;
            Why = Refuse(__instance); quick = Why == null;
            if (quick) { Why = ""; if (editing) Edits++; else if (stopping) Stops++; else Passes++; }
        }
        private static bool Editing()
        {
            var ed = scnEditor.instance; var c = ADOBase.controller; var g = ADOBase.customLevel;
            return stage >= 2 && ed != null && !ed.isLoading && !ed.playMode && c != null && c.paused && !Hitch.Playing && g != null && path != null && string.Equals(path, g.levelPath, StringComparison.Ordinal);
        }
        private static string Refuse(scrLevelMaker lm)
        {
            if (!Enabled) return "꺼짐";
            if (!stopping && stage != 2) return stage == 3 ? "편집 화면에서 이벤트를 다시 입힘" : "새로 놓은 상태가 아님";
            if (editing) { if (angles == null || !ReferenceEquals(lm, maker) || !ReferenceEquals(lm.listFloors, list) || list.Count != count || lm.floorAngles == null) return "타일 목록"; }
            else if (angles == null || !ReferenceEquals(lm, maker) || !ReferenceEquals(lm.listFloors, list) || list.Count != count || lm.floorAngles == null || lm.floorAngles.Length != angles.Length || count != angles.Length + 1) return "타일 수";
            if (ADOBase.controller == null || ADOBase.controller.tileShape != shape || Big(lm) != big) return "타일 모양";
            var a = lm.floorAngles; for (int i = 0; !editing && i < angles.Length; i++) if (a[i] != angles[i]) return "타일 각도";
            var g = scnGame.instance; var data = RDConstants.data;
            if (g == null || g.customWorldMaterial != null || data == null || scrVfx.instance == null || !ADOBase.controller.gameworld) return "장면";
            source = data.floorMeshDefault; portal = data.sprPortal;
            if (source == null || portal == null || portal.texture == null) return "기본 재질";
            portalRatio = (float)portal.texture.width * 1f / portal.pixelsPerUnit;
            alpha = source.GetFloat(alphaId); if (Persistence.markFloorWithComment != marked) return "댓글 표시 설정";
            noIcon = source.GetTexture(iconTex); noOutline = source.GetTexture(outlineTex);
            glowOn = scrVfx.instance.tileFlashStyle == TileFlashStyle.AlwaysOn; later = CleanLater && FfxReuse.CleanupLater;
            var glow = data.prefab_topGlow != null ? data.prefab_topGlow.GetComponent<SpriteRenderer>() : null; if (glow == null) return "발광 프리팹"; glowColor = glow.color;
            return null;
        }
        private static bool Big(scrLevelMaker lm) { var b = lm.GetComponent<scrLevelMaker2>(); return b != null && b.BigTiles; }

        public static Exception End(scrLevelMaker __instance, Exception __exception)
        {
            bool was = quick; quick = false; stage = 0; tail = was && __exception == null && tailSites == 3;
            if (was && editing && __exception == null) for (int i = count; i < list.Count; i++) slow.Add(list[i]);   // 새로 생긴 타일
            else if (was && stopping && __exception == null) { stage = 1; flashed.Clear(); return null; }   // 새로 놓은 것과 같다(타일 수·각도·모양도 그대로)
            if (!installed || __exception != null || was && !editing) return __exception;   // 빠른 길 뒤에는 바로 재생된다: 다음 정지 때 다시 새로 놓는다
            maker = __instance; list = __instance.listFloors; count = list == null ? 0 : list.Count;
            if (__instance.floorAngles == null || ADOBase.controller == null) return __exception;
            angles = (float[])__instance.floorAngles.Clone(); shape = ADOBase.controller.tileShape; big = Big(__instance); stage = 1; flashed.Clear(); path = ADOBase.customLevel != null ? ADOBase.customLevel.levelPath : null;
            return __exception;
        }

        // 이벤트를 다 입힌 뒤. 편집 화면에서 딱 한 번 입힌 상태만 "새로 놓은 그대로" 로 본다
        public static void Applied(List<scrFloor> floors)
        {
#if AUTOTEST
            if (inPlay && DumpAs != null) Take(DumpAs);
#endif
            if (inPlay || !installed) { stage = 0; return; }
            var ed = scnEditor.instance; var c = ADOBase.controller;
            bool edit = ed != null && c != null && c.paused && ReferenceEquals(floors, list);
            marked = Persistence.markFloorWithComment;
            stage = edit && stage == 1 ? 2 : edit && stage >= 2 ? 3 : 0;
        }

        public static bool One(scrFloor floor, Vector3 position)
        {
            if (!quick) return true; TileAhead.Near(TileAhead.Place, floor);
            var glow = floor.topGlow; var fr = floor.floorRenderer as FloorMeshRenderer;
            if ((object)fr == null || floor.isportal || floor.isFake || floor.freeroam || floor.freeroamGenerated || floor.isCustomPortal || floor.checkIsPortal
                || glow == null || glow.isVisible || floor.bottomGlow != null || floor.iconsprite != null || floor.outlineSprite != null 
                || flashed.Count != 0 && flashed.Contains(floor)) { Full++; slow.Add(floor); return true; }
#if AUTOTEST
            if (Bend && floor.seqID == 7) { Kept++; return false; }   // 일부러 틀리게: 대조가 잡아내는지
#endif
            if (!stopping && TileSheet.IsOpen) { Full++; slow.Add(floor); return true; }   // 재질을 모아 쓰는 중에는 바로 쓰지 않는다
            if (stopping && (floor.usedCustomFloorIcon || floor.seqID < 0 || floor.seqID >= scrFloor.randomOffsets.Count || !TilePrep.NoPortal(floor) || !GlowReuse.Plain(floor))) { Full++; slow.Add(floor); return true; }
            var t = floor.thisTransform; t.SetPositionAndRotation(position, Quaternion.identity); t.localScale = Vector3.one;
            if (!later) { var fx = FfxReuse.EffectsForCleanup(floor.gameObject); for (int i = 0; i < fx.Length; i++) FfxReuse.Destroy(fx[i]); }

            if (stopping)
            {
                // 곡 중에 바뀌었을 수 있는 재질은 원래처럼 모두 되돌린다. 게임은 이어서 모든 타일에 포탈 아이콘을 잠깐 넣는다
                FloorMatReset.CopyTile(fr.material, source, scrFloor.randomOffsets[floor.seqID], portal.texture, portalRatio);
                resetValues(floor); lastIcon(floor) = portal; iconRatio(floor) = portalRatio;
                GlowReuse.Fresh1(floor); var g = glow.gameObject; if (g.activeSelf != glowOn) g.SetActive(glowOn);
                TileRest.Set(floor, fr.renderer.isVisible); ranStart(floor) = false; if (editing) EditTiles++; else StopTiles++;
                return false;
            }
            var outline = lastOutline(floor);
            // 편집 화면의 LateUpdate 가 투명도를 재질에 써 두었으면 새 재질의 값으로 되돌린다(재생 뒤 첫 LateUpdate 가 다시 쓴다)
            float shown = lastAlpha(floor); if (floor.opacity != alpha || shown != float.MinValue && shown != alpha) fr.material.SetFloat(alphaId, alpha);
            resetValues(floor);
            if (floor.usedCustomFloorIcon)
            {
                var m = fr.material; m.SetTexture(iconTex, noIcon); if ((object)outline != null) m.SetTexture(outlineTex, noOutline);
                floor.UpdateIconSprite();
            }
            else
            {
                if ((object)outline != null) fr.material.SetTexture(outlineTex, noOutline);
                // 게임은 여기서 모든 타일에 포탈 아이콘을 잠깐 넣는다(다음 타일을 아직 모르므로). 재질에는 뒤이은 UpdateIconSprite 가 타일마다 다시 쓴다
                lastIcon(floor) = portal; iconRatio(floor) = portalRatio;
            }
            if (glow.color != glowColor) glow.color = glowColor;   // 정지 뒤 화면 밖으로 나간 타일의 발광에는 색이 남아 있을 수 있다
            var go = glow.gameObject; if (go.activeSelf != glowOn) go.SetActive(glowOn);
            TileRest.Set(floor, fr.renderer.isVisible); ranStart(floor) = false;   // 게임이 켜고 끄는 자리와 같은 통로(TileRest)
            Kept++;
            return false;
        }

        // MakeLevel 뒷부분: 타일마다 모양 각도·기본 색·그리기 순서를 다시 쓴다. 각도와 색은 ApplyEventsToFloors 가 또 쓰고 순서는 그대로다.
        private static bool tail; private static int tailSites; private static readonly HashSet<scrFloor> slow = new HashSet<scrFloor>();
        public static IEnumerable<CodeInstruction> TailIl(IEnumerable<CodeInstruction> ins)
        {
            var angle = AccessTools.Method(typeof(scrFloor), "UpdateAngle", new[] { typeof(bool) }); var color = AccessTools.Method(typeof(scrFloor), "SetTileColor"); var order = AccessTools.Method(typeof(scrFloor), "SetSortingOrder");
            foreach (var c in ins)
            {
                if (c.operand is MethodInfo m && (c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call))
                {
                    string to = m == angle ? nameof(TailAngle) : m == color ? nameof(TailColor) : m == order ? nameof(TailOrder) : null;
                    if (to != null) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(TileKeep), to); tailSites++; }
                }
                yield return c;
            }
        }
        public static void TailAngle(scrFloor f, bool rotate) { if (!tail || slow.Contains(f)) f.UpdateAngle(rotate); }
        public static void TailColor(scrFloor f, Color c) { if (!tail || slow.Contains(f)) f.SetTileColor(c); }
        public static void TailOrder(scrFloor f, int o) { if (!tail || stopping || slow.Contains(f)) f.SetSortingOrder(o); }
        public static Exception TailEnd(Exception __exception) { tail = false; slow.Clear(); return __exception; }

        internal static string State() { return "켬 " + Enabled + ", 설치 " + installed + ", 그대로 쓴 재생 " + Passes + "번, 타일 " + Kept + "개(원래대로 " + Full + "), 정지 " + Stops + "번 " + StopTiles + "개, 편집 " + Edits + "번 " + EditTiles + "개" + (string.IsNullOrEmpty(Why) ? "" : ", 이번 원래대로: " + Why); }

#if AUTOTEST
        // 검증: 이벤트를 다 입힌 직후와 재생 준비가 끝난 직후, 모든 타일의 스크립트 값·변환·재질 속성·자식 객체·효과를 찍어 두 재생끼리 비교
        internal static bool Bend; internal static string DumpAs;
        internal static string Zero()
        {
            string s = ""; foreach (int i in new[] { 0, 1, 2 }) { var f = ADOBase.lm.listFloors[i]; var fr = f.floorRenderer as FloorMeshRenderer; s += " [" + i + " seq " + f.seqID + " 재질 " + fr.material.GetVector("_UV2Offset").ToString("F4") + " 목록 " + scrFloor.randomOffsets[i].ToString("F4") + " 가짜 " + f.isFake + " 자유 " + f.freeroam + " 같은 재질 " + ReferenceEquals(fr.material, fr.renderer.sharedMaterial) + "]"; }
            return s;
        }
        private sealed class Shot { public List<long[]> H = new List<long[]>(); public List<string[]> K = new List<string[]>(); }
        private static readonly Dictionary<string, Shot> shots = new Dictionary<string, Shot>(); private static readonly Dictionary<long, string[]> names = new Dictionary<long, string[]>();
        internal static void Take(string name)
        {
            var s = new Shot(); shots[name] = s; StateDump.FxByContent = true;
            try
            {
                int n = 0; var all = new List<scrFloor>(ADOBase.lm.listFloors); foreach (var area in ADOBase.lm.listFreeroam) foreach (scrFloor g in area) all.Add(g);   // 자유 이동 격자 타일도
                int step = all.Count > 3000 ? all.Count / 1500 : 1;
                foreach (var f in all)
                {
                    StateDump.FxDeep = n++ % step == 0;
                    var it = StateDump.Tile(f); long k = it.Count; foreach (var x in it) k = unchecked(k * 1000003 + x.Key.GetHashCode());
                    if (!names.TryGetValue(k, out var ks)) { ks = new string[it.Count]; for (int i = 0; i < ks.Length; i++) ks[i] = it[i].Key; names[k] = ks; }
                    var h = new long[it.Count]; for (int i = 0; i < h.Length; i++) h[i] = it[i].H; s.H.Add(h); s.K.Add(ks);
                }
            }
            finally { StateDump.FxByContent = false; StateDump.FxDeep = true; }
            Lg.W("[타일 그대로] 찍음 " + name + ": 타일 " + s.H.Count + "개 | " + State());
        }
        internal static string Diff(string a, string b)
        {
            if (!shots.TryGetValue(a, out var x) || !shots.TryGetValue(b, out var y)) return "찍은 것 없음 " + a + " " + b;
            if (x.H.Count != y.H.Count) return "타일 수 다름";
            var by = new Dictionary<string, int>(); long items = 0; int tiles = 0; string first = "";
            var at = new Dictionary<string, string>();
            for (int i = 0; i < x.H.Count; i++)
            {
                bool bad = false; items += x.H[i].Length;
                if (!ReferenceEquals(x.K[i], y.K[i])) { bad = true; Add(by, "(항목 " + x.K[i].Length + " 대 " + y.K[i].Length + ")"); int z = 0; while (z < x.K[i].Length && z < y.K[i].Length && x.K[i][z] == y.K[i][z]) z++; Lg.I("[타일 대조 자리] " + a + "/" + b + " 이름 다름 타일 " + i + " 자리 " + z + ": " + (z < x.K[i].Length ? x.K[i][z] : "-") + " 대 " + (z < y.K[i].Length ? y.K[i][z] : "-") + " | 구성 " + Kinds(x.K[i]) + " 대 " + Kinds(y.K[i])); }
                else for (int j = 0; j < x.H[i].Length; j++) if (x.H[i][j] != y.H[i][j]) { bad = true; Add(by, x.K[i][j]); if (first == "") first = " 첫 타일 " + i; at.TryGetValue(x.K[i][j], out var w); if (w == null || w.Length < 160) at[x.K[i][j]] = w + " " + i + ":" + x.H[i][j] + "/" + y.H[i][j]; }
                if (bad) tiles++;
            }
            foreach (var kv in at) if (kv.Key.StartsWith("t0.scrFloor0.en") || kv.Key.StartsWith("t0.MeshRenderer0") || kv.Key.StartsWith("f.is") || kv.Key == "f.grade") Lg.I("[타일 대조 자리] " + a + "/" + b + " " + kv.Key + kv.Value);
            return a + " / " + b + ": 타일 " + x.H.Count + "개 항목 " + items + "개, 다른 타일 " + tiles + first + (by.Count == 0 ? "" : " | " + StateDump.Top(by, 400));
        }
        private static string Kinds(string[] k)
        {
            var o = new List<string>(); foreach (var n in k) { int p = n.IndexOf('.', 3); string h = p > 0 ? n.Substring(0, p) : n; if (o.Count == 0 || o[o.Count - 1] != h) o.Add(h); }
            string t = string.Join(",", o); return t.Length > 700 ? t.Substring(0, 700) : t;
        }
        private static void Add(Dictionary<string, int> d, string k) { d.TryGetValue(k, out int n); d[k] = n + 1; }
#endif
    }
}
