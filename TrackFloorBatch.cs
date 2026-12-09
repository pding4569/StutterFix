using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace StutterFix
{
    // ObjFloorBatch의 운반 메시/상수 버퍼/Touch/주차/보임 알림 구조를 트랙의 연속 정렬 구간에 적용한다.
    // 다른 메시도 정점을 원본 그대로 이어 붙인다. uv3=(종류별 칸, 0 타일/1 글로우).
    // 공간 범위가 확정된 정적 구간만 사용한다. 트랙 이동 효과는 시작 전에 원래 렌더러로 반환한다.
    internal static class TrackFloorBatch
    {
        internal static bool Enabled;
        internal static bool HoldPark;
        const int MaxIcons = 8;
        static readonly int idIconTex = Shader.PropertyToID("_IconTex"), idIconAngle = Shader.PropertyToID("_IconAngle"),
            idIconScale = Shader.PropertyToID("_IconScale"), idIconFlip = Shader.PropertyToID("_IconFlipped");
        static readonly int[] idIconSlots = { Shader.PropertyToID("_IconTex"), Shader.PropertyToID("_IconTex1"), Shader.PropertyToID("_IconTex2"), Shader.PropertyToID("_IconTex3"),
            Shader.PropertyToID("_IconTex4"), Shader.PropertyToID("_IconTex5"), Shader.PropertyToID("_IconTex6"), Shader.PropertyToID("_IconTex7") };
        const int MaxSlots = 1023, ChunkDraws = 512, MinDraws = 64, ActivateAt = 16, ParkBelow = 8;
        const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly int idC = Shader.PropertyToID("_Color"), idI = Shader.PropertyToID("_IconColor"),
            idU = Shader.PropertyToID("_UV2Offset"), idA = Shader.PropertyToID("_Alpha"), idF = Shader.PropertyToID("_Flash");
        static readonly List<Group> groups = new List<Group>();
        static readonly Dictionary<int, Member> byId = new Dictionary<int, Member>();
        static readonly Dictionary<int, Member> renderers = new Dictionary<int, Member>();
        static readonly Dictionary<scrFloor, bool> floorVisibility = new Dictionary<scrFloor, bool>();
#if DEV || AUTOTEST
        static readonly Dictionary<int, ulong> meshHashes = new Dictionary<int, ulong>();
#endif
        static readonly HashSet<scrFloor> notify = new HashSet<scrFloor>();
        // 글로우 GO 의 ToggleVisible(보이면 scriptToToggle 켜고, 안 보이면 끔). 묶인 글로우는 유니티 알림을 막고 흉내 낸다.
        static readonly HashSet<Member> glowNotify = new HashSet<Member>();
        static readonly Dictionary<ToggleVisible, bool> glowVisibility = new Dictionary<ToggleVisible, bool>();
        static MethodInfo tvVis, tvInvis;
        static readonly HashSet<Group> dirty = new HashSet<Group>();
        static readonly HashSet<Component> intruders = new HashSet<Component>();
        static readonly List<Renderer> intrBuf = new List<Renderer>();
        static readonly List<Camera> cameras = new List<Camera>();
        static readonly List<Plane[]> cameraPlanes = new List<Plane[]>();
        static int cameraFrame = -1;
        static Camera[] cameraBuf = new Camera[16];
        static Plane[] planes = new Plane[6];
        static Shader shader;
        static Harmony harmony;
        static bool hooked, tried, ourCall, hooksReady, hadPlayback;
        static int lastFrame = -1;
        static object owner;
        static MethodInfo becameVis, becameInvis;
        static long intrRenderers;
        sealed class IntrCache { internal Renderer[] Rs; internal long[] Keys; internal int ChildCount; }
        static readonly Dictionary<int, IntrCache> intrCache = new Dictionary<int, IntrCache>();
        static readonly Dictionary<string, long> intrTypes = new Dictionary<string, long>();
        static string IntrTypes() { var l = new List<KeyValuePair<string, long>>(intrTypes); l.Sort((a, b) => b.Value.CompareTo(a.Value)); var sb = new StringBuilder(); for (int i = 0; i < l.Count && i < 6; i++) sb.Append(l[i].Key).Append('=').Append(l[i].Value).Append(','); return sb.ToString(); }
        static long syncTicks, segChanges, segActive, segInactive, segFlush;
        static string Seg(long t) => (frames > 0 ? t * 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames : 0).ToString("F3");
        static long meshTouches, movedMembers, motionHooks, rebuilds, rebuildDrops;
        static double rebuildMsMax, rebuildMsSum;
        const int RebuildSettleFrames = 8;
        sealed class MeshData { internal Vector3[] V; internal Color[] C; internal Vector2[] U, U2; internal int[] T; }
        static readonly Dictionary<int, MeshData> meshData = new Dictionary<int, MeshData>();
        static MeshData DataOf(Mesh mesh)
        {
            MeshData d; int id = mesh.GetInstanceID();
            if (meshData.TryGetValue(id, out d)) return d;
            d = new MeshData { V = mesh.vertices, C = mesh.colors, U = mesh.uv, U2 = mesh.uv2, T = mesh.triangles };
            meshData[id] = d; return d;
        }
        static long builds, parks, activations, writes, visCalls, visBlocked, exactTests, deepHits, audits, auditMiss, frames, checkedMembers;
        static string lastBuild = "not built", lastReason = "";

        sealed class Member
        {
            internal Renderer R;
            internal ToggleVisible TV;
            internal SpriteRenderer S;
            internal scrFloor Floor;
            internal FloorRenderer FR;
            internal MeshFilter Filter;
            internal Mesh Base;
            internal Sprite Sprite;
            internal Material M;
            internal Transform T;
            internal Group G;
            internal int Slot, Order, SortLayer, Layer, ShaderId, MaterialId, Crc;
            internal Matrix4x4 Matrix;
            internal Bounds Bounds;
            internal Color C, IC, MaterialColor;
            internal Vector4 U;
            internal float Alpha;
            // 아이콘: 묶음 안 텍스처 칸(0~7), 각도·크기·뒤집기(int 비트). 상수 열쇠에서 빼고 칸별 값으로 넣는다.
            internal Texture IconTex;
            internal float IconAngle, IconScale, IconFlip;
            internal int IconSlot = -1;
            internal bool WouldVis, Draw, Props = true, FlipX, FlipY, Touched;
            internal string Key;
        }
        sealed class Group
        {
            internal Member[] Ms;
            internal readonly HashSet<Renderer> Others = new HashSet<Renderer>();
            internal GameObject Go;
            internal MeshRenderer CR;
            internal Mesh Mesh;
            internal Material Mat;
            internal GraphicsBuffer MBuf, PBuf, GMBuf, GPBuf;
            internal float[] MD = new float[MaxSlots * 16], PD = new float[MaxSlots * 16],
                GMD = new float[MaxSlots * 16], GPD = new float[MaxSlots * 12];
            internal int Lo = int.MaxValue, Hi = -1, GLo = int.MaxValue, GHi = -1;
            internal int OrderLo, OrderHi, SortLayer, Layer, LowFrames, RetryFrame, HandoffFrame = -1;
            internal float Z;
            internal string Key;
            internal Texture GlowTex;
            internal readonly Texture[] Icons = new Texture[MaxIcons];
            internal int IconCount, GlowLayer;
            internal Bounds Bounds;
            internal bool Active, Retired, HadActive, Moved, NeedsRebuild, Dead;
            internal float Flash;
            internal int LastTouchFrame;
            internal int AuditPos;
            internal string Reason = "ready";
        }

        internal static void SetEnabled(bool on)
        {
            if (Enabled == on) return;
            if (on)
            {
                try { ObjFloorBatch.EnsureTouch(); Install(); }
                catch (Exception e) { Lg.I("[트랙 묶기] 후처리 설치 실패: " + e); return; }
                if (!hooksReady) return;
                if (!hooked) { Camera.onPreCull += PreCull; SceneManager.sceneUnloaded += SceneUnloaded; hooked = true; }
                tried = false;
            }
            Enabled = on;
            if (!on) ForgetLevel();
        }
        internal static void Shutdown()
        {
            Enabled = false; ForgetLevel();
            if (hooked) { Camera.onPreCull -= PreCull; SceneManager.sceneUnloaded -= SceneUnloaded; }
            hooked = false;
            if (harmony != null) harmony.UnpatchAll(harmony.Id);
            harmony = null; hooksReady = false; shader = null;
        }
        internal static void ForgetLevel()
        {
            if (groups.Count > 0) Lg.I("[트랙 묶기] 곡/장면 정리 " + State());
            try { foreach (var g in groups) Park(g, "level"); FlushNotifications(); }
            finally
            {
                foreach (var g in groups) Dispose(g);
                groups.Clear(); byId.Clear(); renderers.Clear(); floorVisibility.Clear(); dirty.Clear(); notify.Clear(); glowNotify.Clear(); glowVisibility.Clear(); intruders.Clear(); retireWhy.Clear(); meshData.Clear(); spriteData.Clear(); intrCache.Clear();
#if DEV || AUTOTEST
                meshHashes.Clear();
#endif
            }
            tried = false; hadPlayback = false; lastFrame = -1;
        }
        static void SceneUnloaded(Scene scene) { ForgetLevel(); owner = null; }
        internal static void BuildNow()
        {
            ForgetLevel(); owner = scrController.instance;
            // 전체 렌더러 census와 메시 만들기는 맵 열기 끝에 한다. 실제 숨김은 첫 재생 프레임.
            // 맵 열기 끝에는 타일 메시가 아직 없다(FloorMesh.UpdateAllRequired 가 다음 LateUpdate 에서 만든다). 첫 재생 프레임에 만든다.
        }
        internal static string FloorScriptCensus()
        {
            var lm = scrLevelMaker.instance; if (!lm || lm.listFloors == null) return "no level";
            int en = 0, total = 0, rvis = 0, gvis = 0, ren = 0;
            foreach (var f in lm.listFloors)
            {
                if (!f) continue; total++; if (f.enabled) en++;
                var r = f.floorRenderer ? f.floorRenderer.renderer : null; if (r && r.isVisible) rvis++; if (r && r.enabled) ren++;
                if (f.topGlow && f.topGlow.isVisible) gvis++;
            }
            int all = 0, allEn = 0; foreach (var f in UnityEngine.Object.FindObjectsByType<scrFloor>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) { all++; if (f.enabled) allEn++; }
            return "allScrFloor=" + all + " allEnabled=" + allEn + " floors=" + total + " scrFloorEnabled=" + en + " rendererEnabled=" + ren + " unityVisible=" + rvis + " glowVisible=" + gvis;
        }
        internal static string State()
        {
            int active = 0, retired = 0, n = 0, glow = 0;
            foreach (var g in groups) { if (g.Active) active++; if (g.Retired) retired++; n += g.Ms.Length; foreach (var m in g.Ms) if (m.S) glow++; }
            return "enabled=" + Enabled + " holdPark=" + HoldPark + " groups=" + groups.Count + " active=" + active + " retired=" + retired
                + " draws=" + n + " glow=" + glow + " builds=" + builds + " parks=" + parks + " activations=" + activations
                + " frames=" + frames + " checked=" + checkedMembers + " writes=" + writes + " visCalls=" + visCalls + " visBlocked=" + visBlocked
                + " exact=" + exactTests + " deep=" + deepHits + " meshTouches=" + meshTouches + " syncMsAvg=" + (frames > 0 ? syncTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames : 0).ToString("F3") + " seg(changes/active/inactive/rebuild+flush)=" + Seg(segChanges) + "/" + Seg(segActive) + "/" + Seg(segInactive) + "/" + Seg(segFlush) + " calls(touch/prop/intrude/motion)=" + touchCalls + "/" + propCalls + "/" + intrudeCalls + "/" + motionHooks + " visBlockCalls=" + visBlockCalls + " intrR=" + intrRenderers + " intrTypes[" + IntrTypes() + "]" + " rebuilds=" + rebuilds + " rebuildDrops=" + rebuildDrops + " rebuildMs(avg/max)=" + (rebuilds > 0 ? rebuildMsSum / rebuilds : 0).ToString("F2") + "/" + rebuildMsMax.ToString("F2") + " moved=" + movedMembers + " motionHooks=" + motionHooks + " retired[" + RetireWhy() + "]" + " audits=" + audits + " auditMiss=" + auditMiss + " lastReason=" + lastReason + " | " + lastBuild;
        }
        internal static void DebugPark(bool hold)
        {
            HoldPark = hold;
            if (hold) foreach (var g in groups) Park(g, "debug");
        }
        internal static string DebugCheck()
        {
            int pose = 0, props = 0, constants = 0, hidden = 0;
            foreach (var g in groups)
                if (g.Active) foreach (var m in g.Ms)
                {
                    if (!m.R) continue;
                    if (!m.R.forceRenderingOff) hidden++;
                    if (m.Draw && m.R.localToWorldMatrix != m.Matrix) pose++;
                    if (!m.S && ObjFloorBatch.ConstKeyFast(m.M, true) != m.Key) constants++;
                    if (m.Draw && (m.S ? !Same(m.S.color, m.C) || m.S.flipX != m.FlipX || m.S.flipY != m.FlipY
                        : !Same(m.M.GetColor(idC), m.C) || !Same(m.M.GetColor(idI), m.IC) || !Same(m.M.GetVector(idU), m.U) || !Same(m.M.GetFloat(idA), m.Alpha))) props++;
                }
            return State() + " | mismatch pose/props/const/hidden=" + pose + "/" + props + "/" + constants + "/" + hidden;
        }
        internal static string DebugDetails()
        {
            var sb = new StringBuilder(State());
            foreach (var g in groups)
            {
                var f = Array.Find(g.Ms, m => !m.S); var s = Array.Find(g.Ms, m => m.S);
                sb.Append(" | range=").Append(g.OrderLo).Append("..").Append(g.OrderHi).Append(" active=").Append(g.Active)
                    .Append(" retired=").Append(g.Retired).Append(" why=").Append(g.Reason).Append(" others=").Append(g.Others.Count)
                    .Append(" floorShaderId=").Append(f == null ? 0 : f.ShaderId).Append(" glowShaderId=").Append(s == null ? 0 : s.ShaderId);
            }
            return sb.ToString();
        }
        internal static string DebugVisCompare()
        {
            int both = 0, unityOnly = 0, oursOnly = 0, none = 0, active = 0;
            foreach (var g in groups) foreach (var m in g.Ms)
            {
                if (!m.R || !g.HadActive) continue;
                if (g.Active) { active++; continue; }
                bool u = m.R.isVisible, o = m.WouldVis;
                if (u && o) both++; else if (u) unityOnly++; else if (o) oursOnly++; else none++;
            }
            return "park then wait 2 frames with frozen camera: both=" + both + " onlyUnity=" + unityOnly + " onlyOurs=" + oursOnly + " none=" + none + " activeSkipped=" + active;
        }

        static bool KeywordsOk(Material m) { foreach (var k in m.shaderKeywords) if (k != "_ABSOLUTEINSET_ON") return false; return true; }
        static readonly Dictionary<string, int> rejWhy = new Dictionary<string, int>();
        static Member Rej(string why) { int c; rejWhy.TryGetValue(why, out c); rejWhy[why] = c + 1; return null; }
        static Member Candidate(Renderer r, scrFloor f, bool glow)
        {
            if (!r || r.forceRenderingOff || r.GetComponentInParent<SortingGroup>()) return Rej("r1");
            var mat = r.sharedMaterial;
            if (!mat || !mat.shader || r.sharedMaterials.Length != 1 || mat.renderQueue != 3000) return Rej("r2");
            var m = new Member { R = r, Floor = f, FR = glow ? null : f.floorRenderer, M = mat, T = r.transform,
                Order = r.sortingOrder, SortLayer = r.sortingLayerID, Layer = r.gameObject.layer,
                ShaderId = mat.shader.GetInstanceID(), MaterialId = mat.GetInstanceID(), Matrix = r.localToWorldMatrix, Bounds = r.bounds };
            if (glow)
            {
                var s = r as SpriteRenderer;
                // SpriteRenderer는 Unity 내부 MPB를 쓴다. 외부 MPB가 있는 것은 보수적으로 제외한다.
                if (!s) return Rej("r3-notsprite");
                if (!s.sprite) return Rej("r3-nosprite");
                if (mat.shader.name != "Sprites/Default") return Rej("r3-shader:" + mat.shader.name);
                if (s.drawMode != SpriteDrawMode.Simple) return Rej("r3-draw" + s.drawMode);
                if (s.maskInteraction != SpriteMaskInteraction.None) return Rej("r3-mask");
                if (s.spriteSortPoint != SpriteSortPoint.Center) return Rej("r3-sortpoint");
                if (r.HasPropertyBlock() && !GlowBlockOk(r, s)) return Rej("r3-mpb");
                if (mat.shaderKeywords.Length != 0) return Rej("r3-kw:" + string.Join("+", mat.shaderKeywords));
                m.S = s; m.Sprite = s.sprite; m.MaterialColor = mat.GetColor(idC);
                // flip이 비대칭 피벗의 bounds 중심도 바꿀 수 있다. 공간 구간은 양쪽 flip을 모두 덮는다.
                var local = m.Sprite.bounds; float rad = local.center.magnitude + local.extents.magnitude;
                var x = m.Matrix;
                float scale = Mathf.Max(new Vector3(x.m00, x.m10, x.m20).magnitude,
                    Mathf.Max(new Vector3(x.m01, x.m11, x.m21).magnitude, new Vector3(x.m02, x.m12, x.m22).magnitude));
                m.Bounds = new Bounds(x.MultiplyPoint3x4(Vector3.zero), Vector3.one * (rad * scale * 2f + 0.002f));
            }
            else
            {
                // _ABSOLUTEINSET_ON 은 원본 FloorMesh 의 코드를 바꾸지 않는다(tools/floorinst: 픽셀 셰이더 두 변형 해시 같음). 묶음 안 키워드 같음은 상수 열쇠가 본다.
                if (!(r is MeshRenderer) || mat.shader.name != "ADOFAI/FloorMesh" || r.HasPropertyBlock() || !KeywordsOk(mat)) return Rej("r4");
                m.Filter = r.GetComponent<MeshFilter>(); m.Base = m.Filter ? m.Filter.sharedMesh : null;
                if (!m.Base) return Rej("r5-nomesh");
                if (!m.Base.isReadable) return Rej("r5-unreadable");
                if (m.Base.subMeshCount != 1) return Rej("r5-submesh" + m.Base.subMeshCount);
                if (m.Base.GetTopology(0) != MeshTopology.Triangles) return Rej("r5-topology");
                m.Key = ObjFloorBatch.ConstKeyFast(mat, true); // Crc 는 감사가 처음 볼 때 채운다(타일 1.5만 개 ComputeCRC 는 곡 시작 비용).
#if DEV || AUTOTEST
                if (!meshHashes.ContainsKey(m.Base.GetInstanceID())) meshHashes[m.Base.GetInstanceID()] = MeshHash(m.Base);
#endif
            }
            // 원래 보임 알림을 가진 임의 스크립트는 흉내 내지 않는다. scrFloor만 검증한 경로이다.
            r.GetComponents(behBuf);
            foreach (var b in behBuf)
                if (b && !(b is scrFloor) && !(glow && b is ToggleVisible) && HasVisCallback(b.GetType())) return Rej("r6:" + b.GetType().Name);
            if (glow) { m.TV = r.GetComponent<ToggleVisible>(); if (m.TV && (tvVis == null || tvInvis == null)) return Rej("r6-tvhook"); }
            Read(m); return m;
        }
        static readonly List<MonoBehaviour> behBuf = new List<MonoBehaviour>();
        static readonly Dictionary<Type, bool> visTypes = new Dictionary<Type, bool>();
        static bool HasVisCallback(Type t)
        {
            bool v;
            if (visTypes.TryGetValue(t, out v)) return v;
            v = false;
            for (var k = t; k != null && k != typeof(MonoBehaviour); k = k.BaseType)
                if (k.GetMethod("OnBecameVisible", Methods | BindingFlags.DeclaredOnly) != null || k.GetMethod("OnBecameInvisible", Methods | BindingFlags.DeclaredOnly) != null) { v = true; break; }
            visTypes[t] = v; return v;
        }
        static MaterialPropertyBlock glowBlock;
        static readonly int idMainTex = Shader.PropertyToID("_MainTex"), idRendererColor = Shader.PropertyToID("_RendererColor"),
            idFlip = Shader.PropertyToID("_Flip"), idAlphaTex = Shader.PropertyToID("_AlphaTex"), idExtAlpha = Shader.PropertyToID("_EnableExternalAlpha");
        // SpriteRenderer 는 유니티가 _MainTex 만 넣은 내부 블록을 늘 갖는다(HELLO 전 타일). 그 밖의 값이 있으면 제외한다.
        static bool GlowBlockOk(Renderer r, SpriteRenderer s)
        {
            if (glowBlock == null) glowBlock = new MaterialPropertyBlock();
            r.GetPropertyBlock(glowBlock);
            if (glowBlock.isEmpty) return true;
            if (glowBlock.HasProperty(idC) || glowBlock.HasProperty(idRendererColor) || glowBlock.HasProperty(idFlip)
                || glowBlock.HasProperty(idAlphaTex) || glowBlock.HasProperty(idExtAlpha)) return false;
            var t = glowBlock.GetTexture(idMainTex);
            return !t || t == s.sprite.texture;
        }
        static int Compare(Member a, Member b)
        {
            // 한 구간은 같은 bounds z, 평행한 직교 카메라만 허용한다. 거리 동점의 실제 실행 중 ID.
            return TrackFloorBatchPolicy.Compare(SortingLayer.GetLayerValueFromID(a.SortLayer), a.Order, a.ShaderId, a.MaterialId,
                SortingLayer.GetLayerValueFromID(b.SortLayer), b.Order, b.ShaderId, b.MaterialId);
        }
        static void Build()
        {
            var lm = scrLevelMaker.instance; if (!lm || lm.listFloors == null) { lastBuild = "no level"; return; }
            shader = ObjFloorBatch.LoadTrackShader();
            if (!shader || !shader.isSupported || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            { lastBuild = "FloorGlowCarrier missing/unsupported; original renderers"; Lg.I("[트랙 묶기] " + lastBuild); return; }
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var list = new List<Member>(); int total = 0, rejected = 0;
            foreach (var f in lm.listFloors)
            {
                if (!f || !f.floorRenderer) continue; total++;
                var a = Candidate(f.floorRenderer.renderer, f, false); var b = Candidate(f.topGlow, f, true);
                if (a != null) list.Add(a); else rejected++;
                if (b != null) list.Add(b); else rejected++;
            }
            list.Sort(Compare);
            long tCand = System.Diagnostics.Stopwatch.GetTimestamp();
            var census = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var made = new List<Group>(); Chunk(list, made);
            foreach (var g in made) { groups.Add(g); foreach (var m in g.Ms) Register(m); }
            // 구간의 양 끝도 포함해 본다. 경계 동점이 외부에 하나라도 있으면 그 프레임은 주차한다.
            long tGroups = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var r in census) AddIntruder(r);
            long tIntr = System.Diagnostics.Stopwatch.GetTimestamp();
            builds++;
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var why = new System.Text.StringBuilder(); foreach (var kv in rejWhy) why.Append(kv.Key).Append('=').Append(kv.Value).Append(','); rejWhy.Clear();
            lastBuild = "why=" + why + " floors=" + total + " rejectedDraws=" + rejected + " candidates=" + list.Count + " groups=" + groups.Count + " buildMs=" + ms.ToString("F1")
                + " (cand=" + Ms(t0, tCand) + " groups=" + Ms(tCand, tGroups) + " intr=" + Ms(tGroups, tIntr) + " census=" + census.Length + ")";
            Lg.I("[트랙 묶기] " + lastBuild);
        }
        // 정렬 목록을 묶음으로 나눈다: 타일 재질 열쇠가 바뀌는 곳과 ChunkDraws 에서 끊되, 같은 sortingOrder 사이에서는 끊지 않는다(앞으로 당김).
        static void Chunk(List<Member> list, List<Group> made)
        {
            int start = 0;
            while (start < list.Count)
            {
                int end = start; string key = null;
                while (end < list.Count && end - start < ChunkDraws)
                {
                    var m = list[end];
                    if (!m.S) { if (key == null) key = m.Key; else if (m.Key != key) break; }
                    end++;
                }
                while (end > start + 1 && end < list.Count && list[end].SortLayer == list[end - 1].SortLayer && list[end].Order == list[end - 1].Order) end--;
                if (end <= start) end = start + 1;
                if (end - start < MinDraws) { Rej("g-small"); start = end; continue; }
                var slice = list.GetRange(start, end - start); start = end;
                var g = MakeGroup(slice);
                if (g != null) made.Add(g);
            }
        }
        static Bounds WorldBounds(Bounds local, Matrix4x4 x)
        {
            var c = x.MultiplyPoint3x4(local.center); var e = local.extents;
            var w = new Vector3(Math.Abs(x.m00) * e.x + Math.Abs(x.m01) * e.y + Math.Abs(x.m02) * e.z,
                Math.Abs(x.m10) * e.x + Math.Abs(x.m11) * e.y + Math.Abs(x.m12) * e.z,
                Math.Abs(x.m20) * e.x + Math.Abs(x.m21) * e.y + Math.Abs(x.m22) * e.z);
            return new Bounds(c, w * 2f);
        }
        static string Ms(long a, long b) => ((b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1");
        static string DiffProps(Material a, Material b)
        {
            var sb = new StringBuilder();
            if (a.shader != b.shader) sb.Append("shader ");
            if (a.renderQueue != b.renderQueue) sb.Append("queue ");
            if (string.Join("+", a.shaderKeywords) != string.Join("+", b.shaderKeywords)) sb.Append("kw:").Append(string.Join("+", a.shaderKeywords)).Append('/').Append(string.Join("+", b.shaderKeywords)).Append(' ');
            var sh = a.shader;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                int n = sh.GetPropertyNameId(i); string nm = sh.GetPropertyName(i); bool diff = false;
                switch (sh.GetPropertyType(i))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Color: diff = a.GetColor(n) != b.GetColor(n); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Vector: diff = a.GetVector(n) != b.GetVector(n); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Float: case UnityEngine.Rendering.ShaderPropertyType.Range: diff = a.GetFloat(n) != b.GetFloat(n); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Int: diff = a.GetInteger(n) != b.GetInteger(n); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture: diff = a.GetTexture(n) != b.GetTexture(n) || a.GetTextureScale(n) != b.GetTextureScale(n) || a.GetTextureOffset(n) != b.GetTextureOffset(n); break;
                }
                if (diff) sb.Append(nm).Append(' ');
            }
            return sb.ToString().Trim();
        }
        static Group GRej(string why) { Rej("g-" + why); return null; }
        static Group MakeGroup(List<Member> list)
        {
            Member floor = list.Find(m => !m.S), glow = list.Find(m => m.S);
            if (floor == null || glow == null) return GRej("nofloor/glow");
            for (int i = 1; i < list.Count; i++) if (Compare(list[i - 1], list[i]) == 0) return GRej("tie"); // 미확정 렌더러 동점은 합치지 않는다.
            var first = list[0]; float z = first.Bounds.center.z;
            int nf = 0, ng = 0;
            foreach (var m in list)
            {
                if (m.SortLayer != first.SortLayer) return GRej("layer");
                if (m.Layer != (m.S ? glow : floor).Layer) return GRej("golayer");
                if (!Same(m.R.bounds.center.z, z)) return GRej("z" + (m.S ? "glow" : "floor"));
                if (m.S) { if (m.Sprite.texture != glow.Sprite.texture) return GRej("glowtex"); ng++; }
                else { if (m.Key != floor.Key) return GRej("key"); nf++; }
            }
            if (nf > MaxSlots || ng > MaxSlots) return null;
            var g = new Group { Ms = list.ToArray(), SortLayer = first.SortLayer, Layer = floor.Layer, GlowLayer = glow.Layer, Z = z,
                OrderLo = first.Order, OrderHi = list[list.Count - 1].Order, Key = floor.Key, GlowTex = glow.Sprite.texture, Bounds = first.Bounds };
            var v = new List<Vector3>(); var colors = new List<Color>(); var uv = new List<Vector2>(); var uv2 = new List<Vector2>(); var uv3 = new List<Vector2>(); var tri = new List<int>();
            nf = ng = 0;
            foreach (var m in list)
            {
                m.G = g; m.Slot = m.S ? ng++ : nf++; int offset = v.Count;
                if (!m.S && (m.IconSlot = IconSlotOf(g, m.IconTex)) < 0) return GRej("icons>8");
                if (m.S)
                {
                    var sd = SpriteDataOf(m.Sprite); var sv = sd.V2; var su = sd.U; var st = sd.T;
                    for (int k = 0; k < sv.Length; k++) { v.Add(new Vector3(sv[k].x, sv[k].y, 0)); colors.Add(Color.white); uv.Add(su[k]); uv2.Add(Vector2.zero); uv3.Add(new Vector2(m.Slot, 1)); }
                    foreach (int k in st) tri.Add(offset + k);
                }
                else
                {
                    var md = DataOf(m.Base); var fv = md.V; var fc = md.C; var fu = md.U; var fu2 = md.U2;
                    if (fv.Length == 0 || fc.Length != fv.Length || fu.Length != fv.Length || fu2.Length != fv.Length) return GRej("meshstreams");
                    for (int k = 0; k < fv.Length; k++) { v.Add(fv[k]); colors.Add(fc[k]); uv.Add(fu[k]); uv2.Add(fu2[k]); uv3.Add(new Vector2(m.Slot, 0)); }
                    foreach (int k in md.T) tri.Add(offset + k);
                }
                g.Bounds.Encapsulate(m.Bounds);
            }
            // 생성 도중 실패해도 한 곳에서 자원을 모두 정리한다.
            try
            {
                g.Mesh = new Mesh { name = "SF TrackFloorBatch", hideFlags = HideFlags.HideAndDontSave,
                    indexFormat = v.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                g.Mesh.SetVertices(v); g.Mesh.SetColors(colors); g.Mesh.SetUVs(0, uv); g.Mesh.SetUVs(1, uv2); g.Mesh.SetUVs(2, uv3); g.Mesh.SetTriangles(tri, 0);
                // 메시의 정점은 로컬 원본이나 셰이더가 월드 행렬을 적용한다. 컬링/거리 중심은 실제 월드 범위.
                g.Mesh.bounds = g.Bounds;
                g.Mat = new Material(shader) { name = "SF TrackFloorBatch", hideFlags = HideFlags.HideAndDontSave };
                g.Mat.CopyPropertiesFromMaterial(floor.M); g.Flash = g.Mat.GetFloat(idF); g.Mat.shaderKeywords = floor.M.shaderKeywords; g.Mat.renderQueue = 3000; g.Mat.SetTexture("_GlowTex", g.GlowTex);
                for (int i = 0; i < MaxIcons; i++) g.Mat.SetTexture(idIconSlots[i], i < g.IconCount ? g.Icons[i] : null);
                g.MBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16); g.PBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16);
                g.GMBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16); g.GPBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 3, 16);
                g.Mat.SetConstantBuffer("FloorMatrices", g.MBuf, 0, MaxSlots * 64); g.Mat.SetConstantBuffer("FloorProps", g.PBuf, 0, MaxSlots * 64);
                g.Mat.SetConstantBuffer("GlowMatrices", g.GMBuf, 0, MaxSlots * 64); g.Mat.SetConstantBuffer("GlowProps", g.GPBuf, 0, MaxSlots * 48);
                g.Go = new GameObject("SF TrackFloorBatch") { layer = g.Layer, hideFlags = HideFlags.HideAndDontSave };
                g.Go.AddComponent<MeshFilter>().sharedMesh = g.Mesh; g.CR = g.Go.AddComponent<MeshRenderer>(); g.CR.enabled = false;
                g.CR.sharedMaterial = g.Mat; g.CR.sortingLayerID = g.SortLayer; g.CR.sortingOrder = g.OrderLo;
                g.CR.shadowCastingMode = ShadowCastingMode.Off; g.CR.receiveShadows = false; g.CR.lightProbeUsage = LightProbeUsage.Off;
                g.CR.reflectionProbeUsage = ReflectionProbeUsage.Off; g.CR.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion; g.CR.allowOcclusionWhenDynamic = false;
                foreach (var m in list) { m.Draw = false; Write(m); }
                Upload(g); ObjFloorBatch.Intrude(g.CR); return g;
            }
            catch { Dispose(g); throw; }
        }

        sealed class SpriteData { internal Vector2[] V2, U; internal ushort[] T; }
        static readonly Dictionary<int, SpriteData> spriteData = new Dictionary<int, SpriteData>();
        static SpriteData SpriteDataOf(Sprite sp)
        {
            SpriteData d; int id = sp.GetInstanceID();
            if (spriteData.TryGetValue(id, out d)) return d;
            d = new SpriteData { V2 = sp.vertices, U = sp.uv, T = sp.triangles }; spriteData[id] = d; return d;
        }
        static Group rebuildNow; static bool rebuiltThisFrame;
        static void Rebuild(Group old)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Park(old, "rebuild");
            var list = new List<Member>(old.Ms.Length);
            foreach (var m in old.Ms)
            {
                if (!m.R || !m.M) { Unregister(m); rebuildDrops++; continue; }
                if (!m.S)
                {
                    m.Base = m.Filter ? m.Filter.sharedMesh : null;
                    if (!m.Base || !m.Base.isReadable || m.Base.subMeshCount != 1 || m.Base.GetTopology(0) != MeshTopology.Triangles || !KeywordsOk(m.M) || m.M.shader.name != "ADOFAI/FloorMesh")
                    { Unregister(m); rebuildDrops++; continue; }
                    m.Key = ObjFloorBatch.ConstKeyFast(m.M, true);
                    m.Bounds = WorldBounds(m.Base.bounds, m.R.localToWorldMatrix);
#if DEV || AUTOTEST
                    if (!meshHashes.ContainsKey(m.Base.GetInstanceID())) meshHashes[m.Base.GetInstanceID()] = MeshHash(m.Base);
#endif
                }
                m.Matrix = m.R.localToWorldMatrix;
                if (!Valid(m, false)) { Unregister(m); rebuildDrops++; continue; }
                m.Touched = false; m.Props = true; Read(m); m.Draw = false;
                list.Add(m);
            }
            var made = new List<Group>(); Chunk(list, made);
            int idx = groups.IndexOf(old); groups.RemoveAt(idx); groups.InsertRange(idx, made);
            var kept = new HashSet<Member>();
            foreach (var g in made)
            {
                foreach (var m in g.Ms) { kept.Add(m); Register(m); }
                foreach (var r in old.Others) if (r && r.sortingLayerID == g.SortLayer && r.sortingOrder >= g.OrderLo && r.sortingOrder <= g.OrderHi) g.Others.Add(r);
            }
            foreach (var m in list) if (!kept.Contains(m)) { Unregister(m); rebuildDrops++; }
            old.Dead = true; Dispose(old);
            rejWhy.Clear();
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            rebuilds++; rebuildMsSum += ms; if (ms > rebuildMsMax) rebuildMsMax = ms;
        }
        static void Unregister(Member m)
        {
            if (!m.R) return;
            Member o;
            if (renderers.TryGetValue(m.R.GetInstanceID(), out o) && o == m) renderers.Remove(m.R.GetInstanceID());
            if (m.S) return;
            foreach (var id in new[] { m.R.GetInstanceID(), m.R.gameObject.GetInstanceID(), m.Floor ? m.Floor.GetInstanceID() : 0, m.FR ? m.FR.GetInstanceID() : 0 })
                if (byId.TryGetValue(id, out o) && o == m) byId.Remove(id);
            var fmr = m.FR as FloorMeshRenderer; if (fmr && fmr.floorMesh && byId.TryGetValue(fmr.floorMesh.GetInstanceID(), out o) && o == m) byId.Remove(fmr.floorMesh.GetInstanceID());
        }
        static void Register(Member m)
        {
            renderers[m.R.GetInstanceID()] = m;
            if (!floorVisibility.ContainsKey(m.Floor))
                floorVisibility[m.Floor] = m.Floor.floorRenderer && m.Floor.floorRenderer.renderer && m.Floor.floorRenderer.renderer.isVisible;
            if (m.S) { if (m.TV && !glowVisibility.ContainsKey(m.TV)) glowVisibility[m.TV] = m.R.isVisible; return; }
            byId[m.R.GetInstanceID()] = m; byId[m.R.gameObject.GetInstanceID()] = m; byId[m.Floor.GetInstanceID()] = m;
            if (m.FR) byId[m.FR.GetInstanceID()] = m;
            var fmr = m.FR as FloorMeshRenderer; if (fmr && fmr.floorMesh) byId[fmr.floorMesh.GetInstanceID()] = m;
        }
        static long touchCalls, propCalls, intrudeCalls;
        internal static void Touch(UnityEngine.Object obj)
        {
            touchCalls++;
            if (!Enabled || (object)obj == null) return;
            Member m; if (byId.TryGetValue(obj.GetInstanceID(), out m))
            {
                m.Props = true; m.Touched = true; m.G.LastTouchFrame = Time.frameCount;
                // UpdateMesh 는 같은 열쇠면 캐시의 같은 메시를 다시 넣는다. 실제로 메시가 바뀌었을 때만 Valid(sharedMesh == Base)가 은퇴시킨다.
                if (obj is FloorMesh) meshTouches++;
                dirty.Add(m.G);
                // 묶음 타일 자신의 순서 바뀜은 Changes 의 Valid(order) 가 본다. 타일의 다른 자식(아이콘·외곽선)만 끼어들기로 본다.
                if (m.Floor) intruders.Add(m.Floor);
            }
            // 묶음 밖: 정렬 순서를 바꿀 수 있는 것만 끼어들기로 본다(타일 순서 setter·타일). 장식 SetDepth 는 Intrude 후처리가 따로 부른다.
            // 장식 크기·종류 바꾸기(SetScale 등)는 순서를 안 바꾼다: HELLO 에서 프레임당 약 25번 들어와 0.35ms 였다.
            else if (obj is FloorRenderer || obj is scrFloor) Intrude((Component)obj);
        }
        internal static void PropTouch(UnityEngine.Object obj)
        {
            propCalls++;
            if (!Enabled || (object)obj == null) return;
            Member m; if (byId.TryGetValue(obj.GetInstanceID(), out m)) m.Props = true;
        }
        internal static void Intrude(Component obj) { intrudeCalls++; if (Enabled && obj) intruders.Add(obj); }
        static void AddIntruder(Renderer r)
        {
            if (!r) return;
            intrRenderers++;
            Member own; renderers.TryGetValue(r.GetInstanceID(), out own);
            if (own != null && !own.G.Dead) return; // 묶음 타일 자신: 순서 바뀜은 Valid 가 본다.
            int layer = r.sortingLayerID, order = r.sortingOrder;
            // 묶음은 정렬 순서대로 놓여 있고 범위가 겹치지 않는다: 이분 탐색으로 OrderLo <= order 인 마지막 묶음.
            if (!OneLayer())
            {
                foreach (var g in groups) if (r != g.CR && layer == g.SortLayer && order >= g.OrderLo && order <= g.OrderHi) g.Others.Add(r);
                return;
            }
            int lo = 0, hi = groups.Count - 1, at = -1;
            while (lo <= hi) { int mid = (lo + hi) >> 1; if (groups[mid].OrderLo <= order) { at = mid; lo = mid + 1; } else hi = mid - 1; }
            for (int i = Math.Max(0, at - 1); i <= at + 1 && i < groups.Count; i++)
            {
                var g = groups[i];
                if (r == g.CR) continue;
                if (layer == g.SortLayer && order >= g.OrderLo && order <= g.OrderHi) g.Others.Add(r);
            }
        }
        static int oneLayerCount = -1; static bool oneLayer;
        static bool OneLayer()
        {
            if (oneLayerCount == groups.Count) return oneLayer;
            oneLayerCount = groups.Count; oneLayer = true;
            for (int i = 1; i < groups.Count; i++) if (groups[i].SortLayer != groups[0].SortLayer || groups[i].OrderLo <= groups[i - 1].OrderHi) { oneLayer = false; break; }
            return oneLayer;
        }
        static void Changes()
        {
            foreach (var c in intruders) if (c)
            {
#if DEV || AUTOTEST
                { var tn = c.GetType().Name; long n; intrTypes.TryGetValue(tn, out n); intrTypes[tn] = n + 1; }
#endif
                // 같은 장식이 매 프레임 후처리로 들어온다(HELLO scrObjectDecoration 프레임당 약 25번, 자식 렌더러 약 57개).
                // 자식 목록과 마지막으로 본 (층, 순서)를 기억해 바뀐 렌더러만 다시 본다. 자식 수가 바뀌면 다시 모은다.
                IntrCache ic; int cid = c.GetInstanceID();
                if (!intrCache.TryGetValue(cid, out ic) || ic.ChildCount != c.transform.hierarchyCount)
                {
                    intrBuf.Clear(); c.GetComponentsInChildren(true, intrBuf);
                    ic = new IntrCache { Rs = intrBuf.ToArray(), Keys = new long[intrBuf.Count], ChildCount = c.transform.hierarchyCount };
                    for (int i = 0; i < ic.Keys.Length; i++) ic.Keys[i] = long.MinValue;
                    intrCache[cid] = ic;
                }
                for (int i = 0; i < ic.Rs.Length; i++)
                {
                    var r = ic.Rs[i]; if (!r) continue;
                    long key = ((long)r.sortingLayerID << 32) ^ (uint)r.sortingOrder;
                    if (key == ic.Keys[i]) continue;
                    ic.Keys[i] = key; AddIntruder(r);
                }
            }
            intruders.Clear();
            foreach (var g in dirty)
            {
                if (g.Retired || g.Dead) continue;
                // 모양/순서/상수 변경은 화면 밖에서도 공간 범위를 깨뜨릴 수 있다. 주차 후 곡 끝까지 제외.
                foreach (var m in g.Ms)
                {
                    if (!m.Touched) continue;
                    m.Touched = false;
                    if (Valid(m, true)) continue;
                    // 트랙 스타일 바꾸기(SetTrackStyle)는 타일 메시와 재질 열쇠를 바꾼다: 그 묶음을 원래로 돌려 두고, 바뀜이 멈추면 다시 만든다.
                    var why = InvalidWhy(m);
                    if (why == "floor-mesh" || why.StartsWith("floor-key")) { if (!g.NeedsRebuild) { Park(g, "rebuild"); g.NeedsRebuild = true; } }
                    else { Retire(g, "touch:" + why); break; }
                }
            }
            dirty.Clear();
        }
        static bool Valid(Member m, bool constants)
        {
            var r = m.R;
            if (!r || !m.M || r.sharedMaterial != m.M || r.sortingOrder != m.Order || r.sortingLayerID != m.SortLayer || r.gameObject.layer != m.Layer
                || (r.HasPropertyBlock() && (!m.S || !GlowBlockOk(r, m.S))) || r.sharedMaterials.Length != 1 || m.M.renderQueue != 3000 || r.GetComponentInParent<SortingGroup>()) return false;
            if (m.S) return m.S.sprite == m.Sprite && m.Sprite.texture == m.G.GlowTex && m.S.drawMode == SpriteDrawMode.Simple
                && m.S.maskInteraction == SpriteMaskInteraction.None && m.S.spriteSortPoint == SpriteSortPoint.Center && m.M.shaderKeywords.Length == 0
                && m.M.shader && m.M.shader.name == "Sprites/Default";
            return m.Filter && m.Filter.sharedMesh == m.Base && (!constants || ObjFloorBatch.ConstKeyFast(m.M, true) == m.Key);
        }
        static string InvalidWhy(Member m)
        {
            var r = m.R; string k = m.S ? "glow-" : "floor-";
            if (!r || !m.M) return k + "gone";
            if (r.sharedMaterial != m.M) return k + "material";
            if (r.sortingOrder != m.Order) return k + "order";
            if (r.sortingLayerID != m.SortLayer) return k + "sortlayer";
            if (r.gameObject.layer != m.Layer) return k + "golayer";
            if (r.HasPropertyBlock() && (!m.S || !GlowBlockOk(r, m.S))) return k + "mpb";
            if (m.M.renderQueue != 3000) return k + "queue";
            if (m.S) return m.S.sprite != m.Sprite ? k + "sprite" : k + "spritestate";
            if (!m.Filter || m.Filter.sharedMesh != m.Base) return k + "mesh";
            if (ObjFloorBatch.ConstKeyFast(m.M, true) != m.Key) return k + "key:" + DiffPropsSnapshot(m);
            return k + "other";
        }
        static readonly Dictionary<Member, Material> keySnap = new Dictionary<Member, Material>();
        static string DiffPropsSnapshot(Member m)
        {
            // 열쇠가 바뀐 타일: 같은 열쇠의 다른 묶음 타일 재질과 비교해 바뀐 속성 이름을 남긴다.
            foreach (var o in m.G.Ms) if (!o.S && o != m && ObjFloorBatch.ConstKeyFast(o.M, true) == m.Key) return DiffProps(o.M, m.M);
            return "?";
        }
        static void Read(Member m)
        {
            if (m.S) { m.C = m.S.color; m.MaterialColor = m.M.GetColor(idC); m.FlipX = m.S.flipX; m.FlipY = m.S.flipY; }
            else
            {
                m.C = m.M.GetColor(idC); m.IC = m.M.GetColor(idI); m.U = m.M.GetVector(idU); m.Alpha = m.M.GetFloat(idA);
                // 아이콘은 SetIconSprite/Angle/Scale/Flipped 후처리(Touch -> Props)가 있을 때만 다시 읽는다.
                if (m.Props) ReadIcon(m);
            }
            m.Props = false;
        }
        static void ReadIcon(Member m)
        {
            m.IconTex = m.M.GetTexture(idIconTex); m.IconAngle = m.M.GetFloat(idIconAngle); m.IconScale = m.M.GetFloat(idIconScale);
            // 셰이더의 _IconFlipped 는 int 상수: 유니티가 float 속성을 정수로 바꿔 넣는다.
            m.IconFlip = BitConverter.Int32BitsToSingle((int)m.M.GetFloat(idIconFlip));
            if (m.G != null) m.IconSlot = IconSlotOf(m.G, m.IconTex);
        }
        static int IconSlotOf(Group g, Texture t)
        {
            for (int i = 0; i < g.IconCount; i++) if (g.Icons[i] == t) return i;
            if (g.IconCount >= MaxIcons) return -1;
            g.Icons[g.IconCount] = t; if (g.Mat) g.Mat.SetTexture(idIconSlots[g.IconCount], t);
            return g.IconCount++;
        }
        static void Write(Member m)
        {
            var g = m.G; int o = m.Slot * 16; var d = m.S ? g.GMD : g.MD;
            for (int k = 0; k < 16; k++) d[o + k] = m.Draw ? m.Matrix[k % 4, k / 4] : 0f;
            if (m.S)
            {
                o = m.Slot * 12; Put(g.GPD, o, m.C); Put(g.GPD, o + 4, m.MaterialColor);
                g.GPD[o + 8] = m.FlipX ? -1 : 1; g.GPD[o + 9] = m.FlipY ? -1 : 1;
                g.GLo = Math.Min(g.GLo, m.Slot); g.GHi = Math.Max(g.GHi, m.Slot);
            }
            else
            {
                Put(g.PD, o, m.C); Put(g.PD, o + 4, m.IC); Put(g.PD, o + 8, m.U); g.PD[o + 11] = m.IconSlot; // uv2Offset.w 는 원래 셰이더가 안 쓴다
                g.PD[o + 12] = m.Alpha; g.PD[o + 13] = m.IconAngle; g.PD[o + 14] = m.IconScale; g.PD[o + 15] = m.IconFlip;
                g.Lo = Math.Min(g.Lo, m.Slot); g.Hi = Math.Max(g.Hi, m.Slot);
            }
            writes++;
        }
        static void Put(float[] d, int o, Vector4 v) { d[o] = v.x; d[o + 1] = v.y; d[o + 2] = v.z; d[o + 3] = v.w; }
        static void Upload(Group g)
        {
            if (g.Hi >= g.Lo) { int a = g.Lo * 16, n = (g.Hi - g.Lo + 1) * 16; g.MBuf.SetData(g.MD, a, a, n); g.PBuf.SetData(g.PD, a, a, n); }
            if (g.GHi >= g.GLo) { int a = g.GLo * 16, n = (g.GHi - g.GLo + 1) * 16; g.GMBuf.SetData(g.GMD, a, a, n); a = g.GLo * 12; n = (g.GHi - g.GLo + 1) * 12; g.GPBuf.SetData(g.GPD, a, a, n); }
            g.Lo = g.GLo = int.MaxValue; g.Hi = g.GHi = -1;
        }
        static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
        static bool Same(Color a, Color b) => Same(a.r, b.r) && Same(a.g, b.g) && Same(a.b, b.b) && Same(a.a, b.a);
        static bool Same(Vector4 a, Vector4 b) => Same(a.x, b.x) && Same(a.y, b.y) && Same(a.z, b.z) && Same(a.w, b.w);
#if DEV || AUTOTEST
        static ulong MeshHash(Mesh mesh)
        {
            ulong h = 1469598103934665603UL;
            void Mix(int v) { unchecked { h = (h ^ (uint)v) * 1099511628211UL; } }
            void F(float v) { Mix(BitConverter.SingleToInt32Bits(v)); }
            foreach (var v in mesh.vertices) { F(v.x); F(v.y); F(v.z); }
            foreach (var c in mesh.colors) { F(c.r); F(c.g); F(c.b); F(c.a); }
            foreach (var u in mesh.uv) { F(u.x); F(u.y); }
            foreach (var u in mesh.uv2) { F(u.x); F(u.y); }
            foreach (int i in mesh.triangles) Mix(i);
            return h;
        }
#endif

        static bool CameraFor(Group g, out Camera cam)
        {
            cam = null;
            int both = (1 << g.Layer) | (1 << g.GlowLayer);
            foreach (var c in cameras)
            {
                int hit = c.cullingMask & both;
                if (hit == 0) continue;
                if (hit != both || cam) return false; // 타일 층과 글로우 층을 그리는 카메라가 정확히 같은 하나여야 한다.
                cam = c;
            }
            if (!cam || !cam.orthographic || cam.stereoEnabled) return false;
            var f = cam.transform.forward;
            // 사용자 정렬 축/원근/비스듬한 카메라: 거리가 xy에도 의존하므로 원래 경로.
            return Math.Abs(f.x) < 1e-6f && Math.Abs(f.y) < 1e-6f
                && cam.transparencySortMode != TransparencySortMode.CustomAxis && cam.transparencySortMode != TransparencySortMode.Perspective
                && GraphicsSettings.transparencySortMode != TransparencySortMode.CustomAxis && GraphicsSettings.transparencySortMode != TransparencySortMode.Perspective;
        }
        static bool Visible(Renderer r, Camera cam)
        {
            return r && r.enabled && r.gameObject.activeInHierarchy && (cam.cullingMask & (1 << r.gameObject.layer)) != 0 && GeometryUtility.TestPlanesAABB(planes, r.bounds);
        }
        static void PrepareCameras()
        {
            if (cameraFrame == Time.frameCount) return;
            cameraFrame = Time.frameCount;
            if (cameraBuf.Length < Camera.allCamerasCount) cameraBuf = new Camera[Camera.allCamerasCount];
            int nc = Camera.GetAllCameras(cameraBuf); cameras.Clear(); cameraPlanes.Clear();
            for (int k = 0; k < nc; k++)
            {
                var c = cameraBuf[k]; if (!c || !c.isActiveAndEnabled) continue;
                cameras.Add(c); cameraPlanes.Add(GeometryUtility.CalculateFrustumPlanes(c));
            }
        }
        static bool OriginalVisibleNow(Renderer r)
        {
            if (!r || !r.enabled || !r.gameObject.activeInHierarchy) return false;
            PrepareCameras(); var b = r.bounds;
            for (int i = 0; i < cameras.Count; i++)
                if ((cameras[i].cullingMask & (1 << r.gameObject.layer)) != 0 && GeometryUtility.TestPlanesAABB(cameraPlanes[i], b)) return true;
            return false;
        }
        static bool WouldBeVisible(Member m, Camera cam)
        {
            if (!m.R.enabled || !m.R.gameObject.activeInHierarchy) return false;
            // 원래 AABB를 감싸는 원: 깊숙이 안/멀리 밖은 엔진 호출 없이, 가장자리만 정확히.
            var b = m.Bounds; float radius = b.extents.magnitude; bool deep = true;
            foreach (var p in planes)
            {
                float d = Vector3.Dot(p.normal, b.center) + p.distance;
                if (d < -radius - 0.001f) return false;
                if (d < radius + 0.001f) deep = false;
            }
            if (deep) { deepHits++; return true; }
            exactTests++; return GeometryUtility.TestPlanesAABB(planes, m.S ? m.R.bounds : b);
        }
        static bool NonZero(Renderer r)
        {
            if (!r || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff) return false;
            var s = r as SpriteRenderer;
            if (!s) return true;
            if (!s.sprite) return false;
            // 알 수 없는 셰이더/MPB는 0이라고 추측하지 않는다. 음수/HDR/NaN도 0 취급하지 않는다.
            var mat = s.sharedMaterial;
            if (!mat || !mat.shader || mat.shader.name != "Sprites/Default" || (s.HasPropertyBlock() && !GlowBlockOk(s, s)) || mat.shaderKeywords.Length != 0) return true;
            return s.color.a != 0f && (!mat.HasProperty(idC) || mat.GetColor(idC).a != 0f);
        }
        static bool Intruded(Group g, Camera cam)
        {
            foreach (var r in g.Others)
                if (r && r.sortingLayerID == g.SortLayer && r.sortingOrder >= g.OrderLo && r.sortingOrder <= g.OrderHi
                    && NonZero(r) && Visible(r, cam)) return true;
            return false;
        }
        static void PreCull(Camera ignored)
        {
            if (!Enabled || lastFrame == Time.frameCount) return;
            lastFrame = Time.frameCount;
            try
            {
                var ctl = scrController.instance;
                if (!ReferenceEquals(owner, ctl)) { ForgetLevel(); owner = ctl; }
                bool playing = Hitch.Playing, paused = ctl && ctl.paused;
                if (!playing && !paused)
                {
                    if (hadPlayback) { Lg.I("[트랙 묶기] 곡 끝 " + State()); hadPlayback = false; }
                    foreach (var g in groups) Park(g, "stopped"); FlushNotifications(); return;
                }
                hadPlayback |= playing;
                if (playing && !tried) { tried = true; Build(); }
                frames++; long syncT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                Changes(); rebuiltThisFrame = false; rebuildNow = null;
                long segT = System.Diagnostics.Stopwatch.GetTimestamp(); segChanges += segT - syncT0;
                PrepareCameras();
                // 모든 그룹의 WouldVis부터 확정하고 알림을 부른다. 타일/글로우가 서로 다른 구간에 있어도 읽기가 일관된다.
                foreach (var g in groups)
                {
                    if (g.Retired) continue;
                    if (!g.Active && Time.frameCount < g.RetryFrame) continue;
                    g.RetryFrame = Time.frameCount + 15;
                    Camera cam;
                    if (HoldPark || !CameraFor(g, out cam)) { Park(g, "camera/debug"); continue; }
                    GeometryUtility.CalculateFrustumPlanes(cam, planes);
                    if (!GeometryUtility.TestPlanesAABB(planes, g.Bounds)) { Park(g, "offscreen"); continue; }
                    if (g.NeedsRebuild)
                    {
                        // 바뀜이 몇 프레임 멈춘 뒤, 한 프레임에 하나만 다시 만든다(원래 렌더러가 그리는 동안은 화면 같음).
                        if (rebuiltThisFrame || Time.frameCount - g.LastTouchFrame < RebuildSettleFrames) { g.RetryFrame = Time.frameCount + 1; continue; }
                        rebuiltThisFrame = true; rebuildNow = g; continue;
                    }
                    if (Intruded(g, cam)) { Park(g, "intruder"); continue; }
                    int count = 0; bool invalid = false; long gT0 = System.Diagnostics.Stopwatch.GetTimestamp(); bool wasActive = g.Active;
                    foreach (var m in g.Ms)
                    {
                        checkedMembers++;
                        if (!m.R) { Retire(g, "state:gone"); invalid = true; break; }
                        // 구조 상태(재질·순서·층·스프라이트·메시)는 후처리(Touch)와 감사가 본다. 매 프레임은 가볍게: 켜짐, 위치 바뀜, 화면 안 값.
                        if (!g.Active && !Valid(m, false)) { var why = InvalidWhy(m); if (why == "floor-mesh") { Park(g, "rebuild"); g.NeedsRebuild = true; } else Retire(g, "state:" + why); invalid = true; break; }
                        bool moved = false;
                        if (!g.Active || m.T.hasChanged)
                        {
                        m.T.hasChanged = false;
                        var matrix = m.R.localToWorldMatrix;
                        if (matrix != m.Matrix)
                        {
                            // 타일 이동(ffxMoveFloorPlus 등): 정렬 거리(z)만 같으면 칸 행렬과 범위만 바꾼다. 순서는 sortingOrder 라 그대로.
                            if (!Same(matrix.m23, m.Matrix.m23)) { Retire(g, "motion-z"); invalid = true; break; }
                            m.Matrix = matrix; moved = true; movedMembers++;
                            if (!m.S) m.Bounds = WorldBounds(m.Base.bounds, matrix);
                            else m.Bounds = new Bounds(matrix.MultiplyPoint3x4(Vector3.zero), m.Bounds.size);
                            g.Moved = true;
                        }
                        }
                        bool would = WouldBeVisible(m, cam);
                        if (would) count++;
                        if (!g.Active) m.WouldVis = m.R.isVisible;
                        bool changed = m.WouldVis != would; m.WouldVis = would;
                        if (changed && g.Active) Note(m);
                        bool draw = would;
                        bool write = m.Draw != draw || (moved && draw); m.Draw = draw;
                        if (draw)
                        {
                            // 매 프레임 읽기는 최소로: 글로우는 색(스크립트가 매 프레임 바꾼다), 타일은 _Alpha(scrFloor.LateUpdate 가 매 프레임 쓴다)·_Flash.
                            // 타일 색·아이콘 색(set_color/SetIconColor 후처리)·아이콘(SetIcon* 후처리)은 Props 가 켜졌을 때만. 뒤집기·재질 색은 감사가 본다.
                            if (m.Props || moved)
                            {
                                bool props = m.Props; Read(m); write = true;
                                if (props && !m.S && m.IconSlot < 0) { Retire(g, "icons>8"); invalid = true; break; }
                            }
                            else if (m.S) { var c = m.S.color; if (!Same(c, m.C)) { m.C = c; write = true; } }
                            else { float a = m.M.GetFloat(idA); if (!Same(a, m.Alpha)) { m.Alpha = a; write = true; } }
                            if (!m.S && !Same(m.M.GetFloat(idF), g.Flash)) { Retire(g, "flash"); invalid = true; break; }
                        }
                        if (write) Write(m);
                    }
                    long gT1 = System.Diagnostics.Stopwatch.GetTimestamp(); if (wasActive) segActive += gT1 - gT0; else segInactive += gT1 - gT0;
                    if (invalid) continue;
                    if (g.Moved)
                    {
                        // 움직인 칸이 있으면 묶음 범위(컬링/화면 밖 판정)를 다시 감싼다. 중심 z 는 모두 같아 정렬 거리는 그대로.
                        g.Moved = false; var b = g.Ms[0].Bounds;
                        foreach (var m in g.Ms) b.Encapsulate(m.Bounds);
                        b.center = new Vector3(b.center.x, b.center.y, g.Bounds.center.z); b.extents = new Vector3(b.extents.x, b.extents.y, Math.Max(b.extents.z, g.Bounds.extents.z));
                        g.Bounds = b; g.Mesh.bounds = b;
                    }
                    if (!g.Active)
                    {
                        if (count < ActivateAt) { g.Reason = "few-visible"; continue; }
                        g.Active = true;
                        g.HadActive = true;
                        foreach (var m in g.Ms) { m.R.forceRenderingOff = true; Note(m); }
                        g.CR.enabled = true; activations++;
                    }
                    if (count < ParkBelow) { if (++g.LowFrames > 30) { Park(g, "few-visible"); continue; } } else g.LowFrames = 0;
#if DEV || AUTOTEST
                    for (int k = 0; k < 4 && g.Ms.Length > 0; k++)
                    {
                        var m = g.Ms[g.AuditPos++ % g.Ms.Length]; if (!m.Draw) continue; audits++;
                        if (!Valid(m, false)) { auditMiss++; Retire(g, "audit-state"); break; }
                        if (!m.S)
                        {
                            int crc = m.M.ComputeCRC();
                            if (crc != m.Crc && ObjFloorBatch.ConstKeyFast(m.M, true) != m.Key) { auditMiss++; Retire(g, "audit-constant"); break; }
                            m.Crc = crc;
                            if (!m.Props && (m.M.GetTexture(idIconTex) != m.IconTex || m.M.GetFloat(idIconAngle) != m.IconAngle || m.M.GetFloat(idIconScale) != m.IconScale
                                || BitConverter.Int32BitsToSingle((int)m.M.GetFloat(idIconFlip)) != m.IconFlip)) { auditMiss++; Retire(g, "audit-icon"); break; }
                            if (MeshHash(m.Base) != meshHashes[m.Base.GetInstanceID()]) { auditMiss++; Retire(g, "audit-mesh"); break; }
                        }
                    }
#endif
                    if (g.Active) { Upload(g); g.Reason = "active"; }
                }
                long fT0 = System.Diagnostics.Stopwatch.GetTimestamp();
                if (rebuildNow != null) Rebuild(rebuildNow);
                segFlush -= fT0;
                syncTicks += System.Diagnostics.Stopwatch.GetTimestamp() - syncT0;
                FlushNotifications(); segFlush += System.Diagnostics.Stopwatch.GetTimestamp();
            }
            catch (Exception e) { Fail(e); }
        }
        public static bool IsVisible(Renderer r)
        {
            Member m;
            return r && renderers.TryGetValue(r.GetInstanceID(), out m) && (m.G.Active || m.G.HandoffFrame == Time.frameCount) ? m.WouldVis : r && r.isVisible;
        }
        static long visBlockCalls;
        internal static bool BlockVis(scrFloor f)
        {
            visBlockCalls++;
            if (ourCall || !Enabled || !f) return true;
            var r = f.floorRenderer ? f.floorRenderer.renderer : null; Member m;
            if (r && renderers.TryGetValue(r.GetInstanceID(), out m) && (m.G.Active || m.G.HandoffFrame == Time.frameCount)) { visBlocked++; return false; }
            if (floorVisibility.ContainsKey(f)) floorVisibility[f] = r && r.isVisible;
            return true;
        }
        static void Notify(scrFloor f)
        {
            if (!f) return;
            // scrFloor는 타일 GO에 있다. glow GO에 별도 알림 스크립트가 있으면 Candidate에서 제외한다.
            // 타일의 전이만 원래 함수를 부르고, OnBecameInvisible 내부의 glow 읽기는 IsVisible이 담당한다.
            bool vis = IsVisible(f.floorRenderer ? f.floorRenderer.renderer : null);
            bool previous;
            if (floorVisibility.TryGetValue(f, out previous) && previous == vis) return;
            floorVisibility[f] = vis;
            ourCall = true;
            try { (vis ? becameVis : becameInvis).Invoke(f, null); visCalls++; }
            finally { ourCall = false; }
        }
        static void Note(Member m) { notify.Add(m.Floor); if (m.TV) glowNotify.Add(m); }
        static void NotifyGlow(Member m)
        {
            if (!m.TV) return;
            bool vis = IsVisible(m.R), previous;
            if (glowVisibility.TryGetValue(m.TV, out previous) && previous == vis) return;
            glowVisibility[m.TV] = vis;
            ourCall = true;
            try { (vis ? tvVis : tvInvis).Invoke(m.TV, null); visCalls++; }
            finally { ourCall = false; }
        }
        public static bool BlockToggle(ToggleVisible __instance)
        {
            if (ourCall || !Enabled || !__instance) return true;
            var r = __instance.GetComponent<Renderer>(); Member m;
            if (r && renderers.TryGetValue(r.GetInstanceID(), out m) && (m.G.Active || m.G.HandoffFrame == Time.frameCount)) { visBlocked++; return false; }
            if (glowVisibility.ContainsKey(__instance)) glowVisibility[__instance] = r && r.isVisible;
            return true;
        }
        static void FlushNotifications()
        {
            foreach (var m in glowNotify) NotifyGlow(m);
            glowNotify.Clear();
            foreach (var f in notify) Notify(f);
            notify.Clear();
        }
        public static IEnumerable<CodeInstruction> VisibilityReads(IEnumerable<CodeInstruction> instructions)
        {
            var get = AccessTools.PropertyGetter(typeof(Renderer), "isVisible"); var replacement = AccessTools.Method(typeof(TrackFloorBatch), nameof(IsVisible));
            foreach (var c in instructions) { if (c.Calls(get)) { c.opcode = OpCodes.Call; c.operand = replacement; } yield return c; }
        }
        // 이동/등장/사라짐/부모 이동 효과는 공간 색인의 유효성을 깨뜨리므로 쓰기 전에 모두 원래로.
        // 원래 게임 및 FloorAnim이 계속 같은 transform/opacity를 갱신한다. 다음 곡에서 새로 만든다.
        public static void MotionFloor(scrFloor target)
        {
            if (!Enabled || !target) return;
            // 이동은 매 프레임 행렬 비교(z 같으면 칸 행렬만 갱신)가 맡는다. 여기서는 세기만 한다.
            motionHooks++;
        }
        public static void MotionSelf(scrFloor __instance) { MotionFloor(__instance); }
        public static void MotionFx(ffxPlusBase __instance)
        {
            MotionFloor(__instance.floor);
            if (__instance.floor) MotionFloor(__instance.floor.prevfloor);
            var ap = __instance as ffxFloorAppearPlus; if (ap != null) MotionFloor(ap.prevFloor);
        }
        public static void Reset() { if (Enabled) ForgetLevel(); }
        static void Install()
        {
            if (hooksReady) return;
            harmony = new Harmony("StutterFix.trackfloorbatch");
            try
            {
                becameVis = AccessTools.Method(typeof(scrFloor), "OnBecameVisible"); becameInvis = AccessTools.Method(typeof(scrFloor), "OnBecameInvisible");
                if (becameVis == null || becameInvis == null) throw new MissingMethodException("scrFloor visibility");
                foreach (var mi in new[] { becameVis, becameInvis })
                {
                    var info = Harmony.GetPatchInfo(mi); bool found = false;
                    if (info != null) foreach (var patch in info.Prefixes) if (patch.PatchMethod.DeclaringType == typeof(ObjFloorBatch) && patch.PatchMethod.Name == nameof(ObjFloorBatch.BlockVis)) found = true;
                    if (!found) throw new InvalidOperationException("required shared BlockVis not installed: " + mi.Name);
                }
                tvVis = AccessTools.Method(typeof(ToggleVisible), "OnBecameVisible"); tvInvis = AccessTools.Method(typeof(ToggleVisible), "OnBecameInvisible");
                if (tvVis != null && tvInvis != null)
                {
                    var block = new HarmonyMethod(typeof(TrackFloorBatch), nameof(BlockToggle)) { priority = Priority.First };
                    harmony.Patch(tvVis, prefix: block); harmony.Patch(tvInvis, prefix: block);
                }
                // ObjFloorBatch에 설치한 공유 BlockVis/Touch 외에 isVisible 읽기만 이 운반기 소유로 바꾼다.
                foreach (var name in new[] { "Start", "OnBecameInvisible" })
                    harmony.Patch(AccessTools.Method(typeof(scrFloor), name), transpiler: new HarmonyMethod(typeof(TrackFloorBatch), nameof(VisibilityReads)));
                var motion = new HarmonyMethod(typeof(TrackFloorBatch), nameof(MotionFloor)) { priority = Priority.First };
                int moveHooks = 0;
                foreach (var t in typeof(ffxMoveFloorPlus).Assembly.GetTypes())
                {
                    var declaring = t;
                    while (declaring != null && declaring != typeof(ffxMoveFloorPlus)) declaring = declaring.DeclaringType;
                    if (declaring == null) continue;
                    foreach (var mi in t.GetMethods(Methods | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (!mi.Name.Contains("TweenFloor")) continue;
                        bool target = false;
                        foreach (var p in mi.GetParameters()) if (p.Name == "target" && p.ParameterType == typeof(scrFloor)) target = true;
                        if (target) { harmony.Patch(mi, prefix: motion); moveHooks++; }
                    }
                }
                if (moveHooks == 0) throw new MissingMethodException("ffxMoveFloorPlus nested TweenFloor(target)");
                var fx = new HarmonyMethod(typeof(TrackFloorBatch), nameof(MotionFx)) { priority = Priority.First };
                foreach (var type in new[] { typeof(ffxFloorAppearPlus), typeof(ffxFloorDisappearPlus) })
                    foreach (var mi in type.GetMethods(Methods | BindingFlags.DeclaredOnly))
                        if (mi.Name == "StartEffect" || mi.Name == "ScrubToTime" || mi.Name == "FloorSetup") harmony.Patch(mi, prefix: fx);
                var self = new HarmonyMethod(typeof(TrackFloorBatch), nameof(MotionSelf)) { priority = Priority.First };
                foreach (var name in new[] { "TweenRotation", "SetRotation", "ResetToLevelStart" })
                { var mi = AccessTools.Method(typeof(scrFloor), name); if (mi != null) harmony.Patch(mi, prefix: self); }
                var reset = new HarmonyMethod(typeof(TrackFloorBatch), nameof(Reset)) { priority = Priority.First };
                foreach (var pair in new[] { (typeof(scrLevelMaker), "MakeLevel"), (typeof(scnGame), "ResetScene"), (typeof(scnEditor), "SwitchToEditMode") })
                { var mi = AccessTools.Method(pair.Item1, pair.Item2); if (mi != null) harmony.Patch(mi, prefix: reset); }
                hooksReady = true;
            }
            catch { harmony.UnpatchAll(harmony.Id); harmony = null; throw; }
        }
        static void Park(Group g, string why)
        {
            g.Reason = why;
            if (!g.Active) return;
            if (g.CR) g.CR.enabled = false;
            // 논리 보임을 원래 콜백으로 전달하고 그 뒤 Unity 소유로 반환한다.
            g.HandoffFrame = Time.frameCount;
            foreach (var m in g.Ms)
            {
                m.WouldVis = OriginalVisibleNow(m.R);
                if (m.R) m.R.forceRenderingOff = false;
                Note(m);
            }
            g.Active = false; g.LowFrames = 0; parks++; lastReason = why;
            g.RetryFrame = Time.frameCount + 15;
        }
        static readonly Dictionary<string, int> retireWhy = new Dictionary<string, int>();
        static void Retire(Group g, string why) { if (g.Retired) return; Park(g, why); g.Retired = true; lastReason = why; int c; retireWhy.TryGetValue(why, out c); retireWhy[why] = c + 1; }
        static string RetireWhy() { var sb = new StringBuilder(); foreach (var kv in retireWhy) sb.Append(kv.Key).Append('=').Append(kv.Value).Append(','); return sb.ToString(); }
        static void Dispose(Group g)
        {
            Park(g, "dispose");
            if (g.CR) g.CR.enabled = false;
            if (g.Go) UnityEngine.Object.Destroy(g.Go); if (g.Mesh) UnityEngine.Object.Destroy(g.Mesh); if (g.Mat) UnityEngine.Object.Destroy(g.Mat);
            g.MBuf?.Release(); g.PBuf?.Release(); g.GMBuf?.Release(); g.GPBuf?.Release();
        }
        static void Fail(Exception e) { Lg.I("[트랙 묶기] 오류로 원래 렌더러: " + e); Enabled = false; ForgetLevel(); }
    }
}

