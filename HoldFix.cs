using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // scrHoldRenderer.Update 는 입력이 그대로여도 매 프레임 재질 값을 이름으로 다시 쓴다.
    // 그 함수가 읽는 값을 먼저 비교해 지난번과 모두 같으면 건너뛴다. 끝 표시(showHoldTiming)와 hit·unfilling 중에는 건드리지 않는다.
    // 다른 곳이 UpdateColor 를 직접 부르면 기록을 무효로 한다. verify 는 건너뛸 자리에서 원본을 돌려 재질 값이 안 바뀌는지 본다.
    // 2026-12-28: 값이 달라진 긴 타일도 게임 함수는 재질 값 9개를 이름으로 찾아 전부 다시 쓴다(하나 약 6us, Windflower 235초 56us). Lean 이 같은 식으로 값을 구해
    // 지난번에 쓴 것과 비트가 다른 값만 번호로 쓴다. 켠 뒤 처음 몇 번은 이어서 게임 함수를 불러 남은 값이 그대로인지 보고, 하나라도 다르면 끈다.
    internal static unsafe class HoldFix
    {
        internal sealed class Rec
        {
            internal bool Valid;
            internal scrFloor Head, Tail;
            internal Transform StartT, HeadT, TailT, HeadRT, TailRT;
            internal Vector3 StartP, HeadP, TailP;
            internal float TileSize, StartR, TailR, HeadW, TailW, HeadO, TailO, HoldO, Alp, Fill, EndO;
            internal double Exit;
            internal Color Touch;
            // 마지막으로 쓴 값(Lean 만). Mesh·Paint: 그 묶음을 우리가 마지막으로 썼는가
            internal Material M; internal bool Mesh, Paint, Filled;
            internal float WStart, WEnd, WHead, WTail, WDone, WFrom, WTo; internal Vector3 WPos, WGoal, BoxA, BoxB, BoxC; internal Color WFill;
        }

        private static readonly AccessTools.FieldRef<scrHoldRenderer, scrFloor> headRef = AccessTools.FieldRefAccess<scrHoldRenderer, scrFloor>("headFloor");
        private static readonly AccessTools.FieldRef<scrHoldRenderer, scrFloor> tailRef = AccessTools.FieldRefAccess<scrHoldRenderer, scrFloor>("tailFloor");
        private static readonly AccessTools.FieldRef<scrHoldRenderer, float> alpRef = AccessTools.FieldRefAccess<scrHoldRenderer, float>("extendAlp");
        private static readonly Dictionary<scrHoldRenderer, Rec> recs = new Dictionary<scrHoldRenderer, Rec>();
        private static readonly string[] FloatNames = { "_StartTileSize", "_EndTileSize", "_StartWidth", "_EndWidth", "_Completion", "_StartAlpha", "_EndAlpha" };
        private static bool verify, inside;
        private static readonly float[] before = new float[FloatNames.Length];
        private static Vector4 beforeStart, beforeEnd;
        private static Color beforeFill;
        internal static long Calls, Skips, Checked, Mismatch;

        internal static bool Enabled;

        internal static void Install(Harmony h)
        {
            h.Hook(AccessTools.Method(typeof(scrHoldRenderer), "Update"),
                prefix: new HarmonyMethod(typeof(HoldFix), nameof(UpdatePrefix)) { priority = Priority.First }, postfix: new HarmonyMethod(typeof(HoldFix), nameof(UpdatePostfix)));
            h.Hook(AccessTools.Method(typeof(scrHoldRenderer), "UpdateColor", new[] { typeof(Color), typeof(float) }),
                postfix: new HarmonyMethod(typeof(HoldFix), nameof(ColorPostfix)));
            h.Hook(AccessTools.Method(typeof(scrHoldRenderer), "UpdateMesh"), postfix: new HarmonyMethod(typeof(HoldFix), nameof(MeshPostfix)));
            h.Hook(AccessTools.Method(typeof(scrLevelMaker), "DrawHolds"), postfix: new HarmonyMethod(typeof(HoldFix), nameof(ClearPostfix)));
        }

        private static readonly int idStart = Shader.PropertyToID("_StartTileSize"), idEnd = Shader.PropertyToID("_EndTileSize"), idPos = Shader.PropertyToID("_StartPosition"), idGoal = Shader.PropertyToID("_EndPosition"),
            idHead = Shader.PropertyToID("_StartWidth"), idTail = Shader.PropertyToID("_EndWidth"), idFill = Shader.PropertyToID("_FillColor"), idDone = Shader.PropertyToID("_Completion"), idFrom = Shader.PropertyToID("_StartAlpha"), idTo = Shader.PropertyToID("_EndAlpha");
        private static readonly Rec now = new Rec(); internal static long Leans, Proofs, Unlike; private static int toProve = 32; private static bool raw, off; private static System.Action<scrHoldRenderer> original;
#if DEV || AUTOTEST
        internal static bool LeanOn = true, Bend, LeanVerify;
#else
        internal const bool LeanOn = true, LeanVerify = false;
#endif
        private static bool Differs(float a, float b) { return *(int*)&a != *(int*)&b; }
        private static bool Differs(in Vector3 a, in Vector3 b) { return Differs(a.x, b.x) || Differs(a.y, b.y) || Differs(a.z, b.z); }
        private static void Put(Material m, int id, ref float last, float v, bool all) { if (all || Differs(last, v)) { m.SetFloat(id, v); last = v; } }

        // scrHoldRenderer.Update 와 같은 일(끝 표시·hit·unfilling 이 아닐 때). n: 이번 프레임 값(Same 이 구한 것)
        private static bool Lean(scrHoldRenderer h, Rec r, Rec n)
        {
            var mesh = h.m_mesh; if (mesh == null) return false; if (r.M == null) { r.M = h.m_meshRenderer.material; r.Mesh = r.Paint = r.Filled = false; if (r.M == null) return false; }
            var m = r.M; bool all = !r.Mesh; tailRef(h) = n.Tail; alpRef(h) = n.Alp;
            Vector3 vector = n.TileSize * n.TailR * new Vector3(Mathf.Sin((float)n.Exit), Mathf.Cos((float)n.Exit), 0f); Vector3 goal = n.TailP + vector * -1f;
            Put(m, idStart, ref r.WStart, n.TileSize * n.StartR, all); Put(m, idEnd, ref r.WEnd, n.TileSize * n.TailR, all);
            if (all || Differs(r.WPos, n.StartP)) { m.SetVector(idPos, n.StartP); r.WPos = n.StartP; } if (all || Differs(r.WGoal, goal)) { m.SetVector(idGoal, goal); r.WGoal = goal; }
            Put(m, idHead, ref r.WHead, n.HeadW, all); Put(m, idTail, ref r.WTail, n.TailW, all);
            if (all || Differs(r.BoxA, n.HeadP) || Differs(r.BoxB, n.StartP) || Differs(r.BoxC, n.TailP))
            {
                var b = new Bounds((n.HeadP + n.TailP) / 2f, Vector3.one); b.Encapsulate(n.HeadP); b.Encapsulate(n.StartP); b.Encapsulate(n.TailP); b.size += Vector3.one * 5f;
                h.meshBounds = b; mesh.bounds = b; r.BoxA = n.HeadP; r.BoxB = n.StartP; r.BoxC = n.TailP;
            }
            r.Mesh = true;
            var look = h.m_meshRenderer; if ((n.HeadO <= 0f || n.HeadO == 0f || n.HeadW <= 0f) && (n.TailO <= 0f || n.TailO == 0f || n.TailW <= 0f)) { if (look.enabled) look.enabled = false; return true; }
            if (!look.enabled) look.enabled = true; all = !r.Paint; float done = n.Fill;
#if DEV || AUTOTEST
            if (Bend) done += 0.001f;
#endif
            if (n.Touch != Color.clear && (!r.Filled || Differs(r.WFill.r, n.Touch.r) || Differs(r.WFill.g, n.Touch.g) || Differs(r.WFill.b, n.Touch.b) || Differs(r.WFill.a, n.Touch.a))) { m.SetColor(idFill, n.Touch); r.WFill = n.Touch; r.Filled = true; }
            Put(m, idDone, ref r.WDone, done, all); Put(m, idFrom, ref r.WFrom, n.HeadO * n.HoldO * n.Alp, all); Put(m, idTo, ref r.WTo, n.EndO * n.HoldO * n.Alp, all);
            r.Paint = true; return true;
        }

        private static readonly float[] mine = new float[FloatNames.Length], theirs = new float[FloatNames.Length];
        // 우리가 쓴 뒤 게임 함수를 이어서 불러 달라지는 것이 있는지
        private static void Prove(scrHoldRenderer h, Rec r)
        {
            if (toProve > 0) toProve--; else if (!LeanVerify) return;
            Capture(h, mine, out var s0, out var e0, out var f0); bool on0 = h.m_meshRenderer.enabled; var b0 = h.m_mesh.bounds; var t0 = tailRef(h); float a0 = alpRef(h);
            if (original == null) original = (System.Action<scrHoldRenderer>)System.Delegate.CreateDelegate(typeof(System.Action<scrHoldRenderer>), AccessTools.DeclaredMethod(typeof(scrHoldRenderer), "Update"));
            raw = true; try { original(h); } finally { raw = false; } Proofs++;
            Capture(h, theirs, out var s1, out var e1, out var f1); var b1 = h.m_mesh.bounds;
            bool same = s0.Equals(s1) && e0.Equals(e1) && f0.Equals(f1) && on0 == h.m_meshRenderer.enabled && b0.Equals(b1) && ReferenceEquals(t0, tailRef(h)) && !Differs(a0, alpRef(h)); for (int i = 0; i < mine.Length; i++) if (Differs(mine[i], theirs[i])) same = false;
            if (same) return; Unlike++; r.Mesh = r.Paint = r.Filled = false;
            if (Unlike < 6) Lg.I("[긴 타일 값만 쓰기] 다름: " + string.Join(" ", System.Array.ConvertAll(mine, x => x.ToString("R"))) + s0.ToString("R") + e0.ToString("R") + f0.ToString("R") + on0 + b0.ToString("R") + " -> " + string.Join(" ", System.Array.ConvertAll(theirs, x => x.ToString("R"))) + s1.ToString("R") + e1.ToString("R") + f1.ToString("R") + b1.ToString("R"));
            if (!LeanVerify) { off = true; Lg.I("[긴 타일 값만 쓰기] 쓰지 않음: 게임과 값이 다름"); }
        }
        internal static string LeanState() { return "값만 쓰기 " + Leans + " 대조 " + Proofs + " 다름 " + Unlike + (off ? " 쓰지 않음" : ""); }

        private static bool givesWay;
        public static void ClearPostfix()
        {
            givesWay = false; foreach (var name in new[] { "Update", "UpdateMesh", "UpdateColor" }) foreach (var one in typeof(scrHoldRenderer).GetMethods()) if (one.Name == name && Foreign.Blocks("긴 타일 값만 쓰기", one)) givesWay = true;
            recs.Clear(); ScriptRest.DropHolds();
        }
        internal static Rec Of(scrHoldRenderer h) { if (!recs.TryGetValue(h, out var r)) recs[h] = r = new Rec(); return r; }
        internal static bool Checking { get { return verify; } }
        internal static bool Raw { set { raw = value; } }

        // 시험용: 건너뛸 자리에서 원본을 돌려 재질 값이 안 바뀌는지 본다
        internal static void Command(string arg)
        {
#if DEV || AUTOTEST
            if (arg == "lean on") LeanOn = true; else if (arg == "lean off") LeanOn = false; else if (arg == "lean verify") { LeanVerify = true; Proofs = Unlike = 0; } else if (arg == "lean verify off") LeanVerify = false;
            if (arg.StartsWith("lean")) { Lg.I("[긴 타일 값만 쓰기] 켬 " + LeanOn + " " + LeanState()); return; }
#endif
            if (arg == "report") { Lg.I("[holdskip] 호출 " + Calls + " 건너뜀 " + Skips + " 대조 " + Checked + " 다름 " + Mismatch + " 홀드 " + recs.Count); return; }
            verify = arg == "verify";
        }

        // 게임의 Update 앞부분과 같은 규칙으로 이번 프레임 값을 구해 기록과 비교한다.
        private static bool Same(scrHoldRenderer h, Rec r, bool store)
        {
            if (!store) now.Valid = false;
            scrFloor start = h.startFloor, head = headRef(h), tail = tailRef(h);
            float alp = alpRef(h);
            if (start.extendAnim == 0f) { tail = start; alp = 0f; }
            else if (start.nextfloor != null && start.nextfloor.extendAnim > 0f) { tail = start.nextfloor; alp = tail.extendAnim; }
            if (head == null || tail == null) return false;
            bool same = r.Valid && ReferenceEquals(head, r.Head) && ReferenceEquals(tail, r.Tail);
            if (!same || store)
            {
                r.Head = head; r.Tail = tail;
                r.StartT = start.transform; r.HeadT = head.transform; r.TailT = tail.transform;
                r.HeadRT = head.floorRenderer.transform; r.TailRT = tail.floorRenderer.transform;
                same = false;
            }
            var sp = r.StartT.position;
            var hp = ReferenceEquals(r.HeadT, r.StartT) ? sp : r.HeadT.position;
            var tp = ReferenceEquals(r.TailT, r.StartT) ? sp : (ReferenceEquals(r.TailT, r.HeadT) ? hp : r.TailT.position);
            float hw = r.HeadRT.localScale.x;
            float tw = ReferenceEquals(r.TailRT, r.HeadRT) ? hw : r.TailRT.localScale.x;
            float ts = scrController.instance.tileSize;
            float endO = tail.freeroam ? tail.freeroamFloors[0].opacity : tail.opacity;
            same = same && sp == r.StartP && hp == r.HeadP && tp == r.TailP && hw == r.HeadW && tw == r.TailW
                && ts == r.TileSize && start.radiusScale == r.StartR && tail.radiusScale == r.TailR && start.exitangle == r.Exit
                && head.opacity == r.HeadO && tail.opacity == r.TailO && start.holdOpacity == r.HoldO && alp == r.Alp
                && endO == r.EndO && start.holdCompletionEased == r.Fill && h.touchColor == r.Touch;
            if (!store) { now.Head = head; now.Tail = tail; }
            r = store ? r : now;
            {
                r.StartP = sp; r.HeadP = hp; r.TailP = tp; r.HeadW = hw; r.TailW = tw; r.TileSize = ts;
                r.StartR = start.radiusScale; r.TailR = tail.radiusScale; r.Exit = start.exitangle;
                r.HeadO = head.opacity; r.TailO = tail.opacity; r.HoldO = start.holdOpacity; r.Alp = alp;
                r.EndO = endO; r.Fill = start.holdCompletionEased; r.Touch = h.touchColor;
                r.Valid = true;
            }
            return same;
        }

        public static bool UpdatePrefix(scrHoldRenderer __instance, out int __state)
        {
            __state = 0; if (raw) return true;   // 0: 건드리지 않음, 1: 끝난 뒤 기록, 2: 대조
            if (ReferenceEquals(__instance, ScriptRest.Leader)) ScriptRest.HoldPass();   // 나머지 긴 타일을 원래 차례에 한 번에
            if (!Enabled) return true;
            Calls++;
            var h = __instance;
            if (h.startFloor == null || h.startFloor.showHoldTiming || h.hit || h.unfilling || h.m_meshRenderer == null) return true;
            if (!recs.TryGetValue(h, out var r)) recs[h] = r = new Rec();
            inside = true;
            if (!Same(h, r, false))
            {
                if (LeanOn && !off && !verify && !givesWay && now.Valid && Lean(h, r, now)) { Leans++; Keep(r); if (toProve > 0 || LeanVerify) Prove(h, r); inside = false; return false; }
                r.Mesh = r.Paint = r.Filled = false; __state = 1; return true;
            }
            if (!verify) { Skips++; inside = false; return false; }
            Capture(h, before, out beforeStart, out beforeEnd, out beforeFill);
            __state = 2;
            return true;
        }

        public static void UpdatePostfix(scrHoldRenderer __instance, int __state)
        {
            inside = false;
            if (__state == 0) return;
            var h = __instance;
            if (!recs.TryGetValue(h, out var r)) return;
            if (__state == 2)
            {
                var after = new float[FloatNames.Length];
                Capture(h, after, out var s, out var e, out var f);
                Checked++;
                bool bad = s != beforeStart || e != beforeEnd || f != beforeFill;
                for (int i = 0; i < after.Length && !bad; i++) bad = after[i] != before[i];
                if (bad) Mismatch++;
            }
            Same(h, r, true);
        }

        // 이번 프레임 값을 기억으로
        private static void Keep(Rec r)
        {
            r.StartP = now.StartP; r.HeadP = now.HeadP; r.TailP = now.TailP; r.HeadW = now.HeadW; r.TailW = now.TailW; r.TileSize = now.TileSize; r.StartR = now.StartR; r.TailR = now.TailR; r.Exit = now.Exit;
            r.HeadO = now.HeadO; r.TailO = now.TailO; r.HoldO = now.HoldO; r.Alp = now.Alp; r.EndO = now.EndO; r.Fill = now.Fill; r.Touch = now.Touch; r.Valid = true;
        }
        public static void MeshPostfix(scrHoldRenderer __instance) { if (!inside && !raw && recs.TryGetValue(__instance, out var r)) r.Valid = r.Mesh = false; }
        public static void ColorPostfix(scrHoldRenderer __instance)
        {
            if (inside || raw) return;
            if (recs.TryGetValue(__instance, out var r)) r.Valid = r.Paint = r.Filled = false;
        }

        internal static string Shot(scrHoldRenderer h) { var f = new float[FloatNames.Length]; Capture(h, f, out var s, out var e, out var c); return string.Join(" ", System.Array.ConvertAll(f, x => x.ToString("R"))) + s.ToString("R") + e.ToString("R") + c.ToString("R"); }
        private static void Capture(scrHoldRenderer h, float[] floats, out Vector4 start, out Vector4 end, out Color fill)
        {
            var m = h.m_meshRenderer.sharedMaterial;
            for (int i = 0; i < floats.Length; i++) floats[i] = m.GetFloat(FloatNames[i]);
            start = m.GetVector("_StartPosition"); end = m.GetVector("_EndPosition"); fill = m.GetColor("_FillColor");
        }
    }
}
