using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 곡 중에 각도·폭이 움직이는 타일 모양 장식(SetObject)의 메시 다시 쓰기 (2026-12-29).
    // 게임은 모양이 바뀔 때마다 "각도0,각도1,폭,길이,곡선점수" 문자열로 표(FloorMesh.cache)를 찾고, 없으면 메시를 새로 만들어 넣는다. 움직이는 동안은 프레임마다
    // 값이 달라 매번 새 메시이고, 표에서 지우는 곳이 없다: Exit 을 한 번 플레이할 때마다 18,400개가 게임을 끌 때까지 쌓였다(FPS 가 높을수록 더).
    // 곡 중에 만들어져 몇 프레임 만에 아무도 안 쓰게 된 것(애니메이션 중간값)만 표에서 빼고, 그 메시를 다음 모양에 다시 쓴다. 표를 읽는 곳은 모두 자기의 지금 키로만 읽는다.
    internal static class ShapeReuse
    {
        internal static bool Enabled = true; internal static long Recycled, Reused;
        private sealed class Entry { public int Users, Frame; }
        private static readonly Dictionary<string, Entry> live = new Dictionary<string, Entry>(); private static readonly Stack<Mesh> free = new Stack<Mesh>();
        private static readonly List<Vector3> vertices = new List<Vector3>(); private static readonly List<Color> colors = new List<Color>(); private static readonly List<Vector2> uv0 = new List<Vector2>(), uv1 = new List<Vector2>();
        private static bool ready; private static int swaps;
        internal static void ForgetLevel() { live.Clear(); }   // 지난 맵의 물체는 사라졌다. 남은 모양은 게임처럼 표에 둔다
        internal static string State() { return (ready ? Enabled ? "켬" : "끔" : "안 씀") + ", 표에서 뺌 " + Recycled + ", 다시 씀 " + Reused + ", 지켜보는 모양 " + live.Count + ", 빈 메시 " + free.Count; }

        internal static void Install(Harmony h)
        {
            try
            {
                var make = AccessTools.Method(typeof(FloorMesh), "GenerateMesh"); var update = AccessTools.Method(typeof(FloorMesh), "UpdateMesh");
                if (make == null || update == null) { Lg.W("[타일 모양] 게임 코드 모양이 달라 쓰지 않음"); return; }
                swaps = 0; h.Hook(make, transpiler: new HarmonyMethod(typeof(ShapeReuse), nameof(Make)));
                h.Hook(update, prefix: new HarmonyMethod(typeof(ShapeReuse), nameof(Before)), postfix: new HarmonyMethod(typeof(ShapeReuse), nameof(After)));
                ready = swaps >= 5; if (!ready) Lg.W("[타일 모양] 게임 코드 모양이 달라 쓰지 않음 (" + swaps + "곳)");
            }
            catch (Exception x) { ready = false; Lg.W("[타일 모양] 쓰지 않음: " + x.Message); }
        }

        public static void Before(FloorMesh __instance, out KeyValuePair<string, int> __state) { __state = new KeyValuePair<string, int>(__instance.cacheKey, FloorMesh.cache.Count); }
        public static void After(FloorMesh __instance, KeyValuePair<string, int> __state)
        {
            bool play = ready && Enabled && Hitch.Playing; if (!play && live.Count == 0) return;
            string old = __state.Key, now = __instance.cacheKey;
            if (play && FloorMesh.cache.Count > __state.Value) live[now] = new Entry { Frame = Time.frameCount, Users = old == now ? 1 : 0 };
#if DEV || AUTOTEST
            if (play && LiveCheck && FloorMesh.cache.Count > __state.Value) CheckNew(__instance, now);
#endif
            if (old == now) return;
            if (live.TryGetValue(now, out var e)) e.Users++;
            if (old == null || !live.TryGetValue(old, out var o) || --o.Users > 0) return;
            live.Remove(old);   // 오래 쓰인 모양은 게임처럼 표에 남긴다(다시 돌아올 수 있다)
            if (Time.frameCount - o.Frame > 4 || !FloorMesh.cache.TryGetValue(old, out var mc) || !mc.mesh) return;
            FloorMesh.cache.Remove(old); Recycled++; if (free.Count < 64) free.Push(mc.mesh); else UnityEngine.Object.Destroy(mc.mesh);
        }

        public static Mesh NewMesh()
        {
            while (Enabled && free.Count > 0) { var m = free.Pop(); if (!m) continue; m.Clear(); Reused++; return m; }
            return new Mesh();
        }
        public static List<Vector3> NewVertices() { if (!Enabled) return new List<Vector3>(); vertices.Clear(); return vertices; }
        public static List<Color> NewColors() { if (!Enabled) return new List<Color>(); colors.Clear(); return colors; }
        public static List<Vector2> NewUv0() { if (!Enabled) return new List<Vector2>(); uv0.Clear(); return uv0; }
        public static List<Vector2> NewUv1() { if (!Enabled) return new List<Vector2>(); uv1.Clear(); return uv1; }
        public static void SetVertices(Mesh m, List<Vector3> v) { if (Enabled) m.SetVertices(v); else m.vertices = v.ToArray(); }
        public static void SetColors(Mesh m, List<Color> v) { if (Enabled) m.SetColors(v); else m.colors = v.ToArray(); }
        public static void SetUv0(Mesh m, List<Vector2> v) { if (Enabled) m.SetUVs(0, v); else m.uv = v.ToArray(); }
        public static void SetUv1(Mesh m, List<Vector2> v) { if (Enabled) m.SetUVs(1, v); else m.uv2 = v.ToArray(); }

        // 새 메시·목록 만들기를 다시 쓰는 것으로, "배열로 복사한 뒤 넣기"를 목록째 넣기로 바꾼다. 계산은 게임 코드 그대로다
        public static IEnumerable<CodeInstruction> Make(IEnumerable<CodeInstruction> source)
        {
            var code = new List<CodeInstruction>(source); int two = 0; MethodInfo My(string n) => AccessTools.Method(typeof(ShapeReuse), n);
            void New(CodeInstruction c, string n) { c.opcode = OpCodes.Call; c.operand = My(n); swaps++; }
            for (int i = 0; i < code.Count; i++)
            {
                var c = code[i];
                if (c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo k && k.GetParameters().Length == 0)
                {
                    if (k.DeclaringType == typeof(Mesh)) New(c, nameof(NewMesh));
                    else if (k.DeclaringType == typeof(List<Vector3>)) New(c, nameof(NewVertices));
                    else if (k.DeclaringType == typeof(List<Color>)) New(c, nameof(NewColors));
                    else if (k.DeclaringType == typeof(List<Vector2>) && i + 1 < code.Count && code[i + 1].opcode == OpCodes.Stsfld && two < 2) New(c, two++ == 0 ? nameof(NewUv0) : nameof(NewUv1));
                }
                else if (i + 1 < code.Count && c.operand is MethodInfo a && a.Name == "ToArray" && code[i + 1].operand is MethodInfo s && s.DeclaringType == typeof(Mesh))
                {
                    string n = s.Name == "set_vertices" ? nameof(SetVertices) : s.Name == "set_colors" ? nameof(SetColors) : s.Name == "set_uv" ? nameof(SetUv0) : s.Name == "set_uv2" ? nameof(SetUv1) : null;
                    if (n != null) { c.opcode = OpCodes.Nop; c.operand = null; New(code[i + 1], n); }
                }
            }
            return code;
        }

#if DEV || AUTOTEST
        // 시험: 지금 화면의 모든 모양을 원래 방식(새 메시, 배열)으로 다시 만들어 꼭짓점·색인·색·UV·범위를 비트로 견준다. bend = 한 곳을 일부러 바꿔 검사가 잡는지
        internal static string Verify(bool bend)
        {
            int n = 0, bad = 0, tracked = 0, pending = 0; string first = ""; bool on = Enabled; var seen = new HashSet<string>();
            foreach (var f in Resources.FindObjectsOfTypeAll<FloorMesh>())
            {
                string key = f.cacheKey; if (key == null || key == "sprite" || !f.gameObject.scene.IsValid() || !f.GetComponent<MeshFilter>() || !seen.Add(key) || !FloorMesh.cache.TryGetValue(key, out var mine)) continue;
                if (bend && n == 0) { var v = mine.mesh.vertices; v[0].x += 1e-4f; mine.mesh.vertices = v; }
                Enabled = false; FloorMesh.MeshCache theirs;
                try { FloorMesh.cache.Remove(key); f.UpdateMesh(); FloorMesh.cache.TryGetValue(key, out theirs); } finally { Enabled = on; FloorMesh.cache[key] = mine; f.UpdateMesh(); }
                if (theirs == null) { pending++; seen.Remove(key); continue; }   // 값은 이미 바뀌었고 이 프레임 끝에 새 모양이 될 물체: 견줄 것이 없다
                if (live.ContainsKey(key)) tracked++;
                n++; if (!Same(mine, theirs)) { bad++; if (first.Length == 0) first = key; }
                UnityEngine.Object.DestroyImmediate(theirs.mesh);
            }
            return "모양 " + n + "개(곡 중에 만든 것 " + tracked + ", 바뀌는 중이라 뺌 " + pending + ") 중 다름 " + bad + " " + first + " | 곡 중 새 모양 " + LiveSeen + "개(다시 쓴 메시 " + LiveReused + ") 중 다름 " + LiveBad + " | " + State();
        }
        // 시험: 곡 중에 새로 만든 모양마다 바로 원래 방식으로 한 번 더 만들어 비트로 견준다. LiveBend 번째마다 하나를 일부러 바꾼다
        internal static bool LiveCheck; internal static int LiveBend; internal static long LiveSeen, LiveBad, LiveReused;
        private static void CheckNew(FloorMesh f, string key)
        {
            var mine = FloorMesh.cache[key]; Enabled = false; FloorMesh.MeshCache theirs = null; if (Reused > 0) LiveReused++;
            if (LiveBend > 0 && LiveSeen % LiveBend == 0) { var v = mine.mesh.uv2; v[v.Length - 1].y += 1e-5f; mine.mesh.uv2 = v; }
            try { FloorMesh.cache.Remove(key); f.UpdateMesh(); FloorMesh.cache.TryGetValue(key, out theirs); } finally { Enabled = true; FloorMesh.cache[key] = mine; f.UpdateMesh(); }
            LiveSeen++; if (theirs == null || !Same(mine, theirs)) LiveBad++; if (theirs != null) UnityEngine.Object.DestroyImmediate(theirs.mesh);
        }
        private static bool Same(FloorMesh.MeshCache mine, FloorMesh.MeshCache theirs)
        {
            Mesh a = mine.mesh, b = theirs.mesh;
            return Same(a.vertices, b.vertices) && Same(a.triangles, b.triangles) && Same(a.colors, b.colors) && Same(a.uv, b.uv) && Same(a.uv2, b.uv2) && Same(mine.polygon, theirs.polygon) && a.bounds == b.bounds
                && a.vertexAttributeCount == b.vertexAttributeCount && a.indexFormat == b.indexFormat && a.GetVertexBufferStride(0) == b.GetVertexBufferStride(0) && a.subMeshCount == b.subMeshCount;
        }
        // 시험: 지금 있는 모든 모양을 원래 방식의 새 메시로 바꿔 끼운다(같은 화면을 다시 그려 픽셀로 견주려고)
        internal static string Fresh()
        {
            bool on = Enabled; int n = 0; var all = new List<FloorMesh>();
            foreach (var f in Resources.FindObjectsOfTypeAll<FloorMesh>()) if (f.cacheKey != null && f.cacheKey != "sprite" && f.gameObject.scene.IsValid() && f.GetComponent<MeshFilter>()) all.Add(f);
            Enabled = false; try { foreach (var f in all) FloorMesh.cache.Remove(f.cacheKey); foreach (var f in all) { f.UpdateMesh(); n++; } } finally { Enabled = on; }
            return "원래 방식의 새 메시로 바꿈: 물체 " + n + "개";
        }
        private static bool Same<T>(T[] a, T[] b) where T : struct { if (a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (!a[i].Equals(b[i])) return false; return true; }
#endif
    }
}
