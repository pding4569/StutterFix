using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 타일 모양 오브젝트 장식(AddObject objectType=Floor) 한 번에 그리기 (2026-12-09, 설정 ObjFloorBatch).
    // Lost Requiem 41~62초: 같은 메시·같은 셰이더(ADOFAI/FloorMesh)의 타일 장식 957개가 재질 사본마다 따로 그려져 프레임 5.2ms
    // (숨기면 2.0ms). 재질 값 중 장식마다 다른 것은 _Color _IconColor _UV2Offset _Alpha 뿐이었다(objdeco 진단).
    // 같은 메시·같은 정렬 키·같은 상수 값인 장식들을 "운반용" MeshRenderer 하나(정렬 층·순서 같음)로 그린다. 운반 메시는 타일 메시를
    // 장식 수만큼 이어 붙이고 정점 uv3.x 에 장식 칸 번호를 넣는다. 셰이더 StutterFix/FloorMeshCarrier 는 게임 원본 DXBC 를 그대로 따른
    // 계산(tools/floorinst, 실험실 957개 20조건 0바이트 차이)이고, 장식 칸의 행렬·네 값을 버퍼에서 읽는다.
    // 원래 렌더러는 forceRenderingOff. 매 프레임(첫 카메라 컬링 전) 장식마다 행렬·켜짐·정렬 키·재질 해시를 확인해 바뀐 칸만 고친다.
    // 같은 정렬 키의 다른 렌더러와의 순서: 원래 타일 장식은 (층,순서,거리) 동점에서 셰이더 ID 로 한 덩어리였다. 운반 렌더러를 거리 ±2e-4
    // 로 같은 쪽에 세운다(동점 규칙 memory unity-tie-sort-rule). 다른 렌더러가 같은 타일 셰이더를 쓰거나 양쪽에 섞이면 묶지 않는다.
    // 상수 값·정렬 키가 바뀌거나 장식이 사라지면 그 묶음을 풀어 원래대로 그린다(곡 끝까지).
    internal static class ObjFloorBatch
    {
        internal static bool Enabled;
        internal static int MinMembers = 64;
        internal static long Builds, Dissolves, SlotWrites, CrcChecks;
        internal static string LastBuild = "";

        static AssetBundle bundle; static Shader shader; static bool shaderTried;
        static bool hooked; static int lastFrame = -1; static bool triedThisSong; static object songOwner;
        static readonly List<Group> groups = new List<Group>();
        const int MaxSlots = 1023;
        static readonly int idF = Shader.PropertyToID("_Flash");
        static readonly int idC = Shader.PropertyToID("_Color"), idI = Shader.PropertyToID("_IconColor"), idU = Shader.PropertyToID("_UV2Offset"), idA = Shader.PropertyToID("_Alpha");

        sealed class Member
        {
            internal MeshRenderer R; internal GameObject Go; internal Material M; internal int Slot;
            internal Matrix4x4 L2W; internal bool Vis; internal int Crc; internal Transform T; internal bool Touched;
            internal scrObjectDecoration D; internal scrFloor Fl; internal FloorRenderer FR;
            internal Color C, IC; internal Vector4 U; internal float A, F;
        }
        sealed class Group
        {
            internal Member[] Ms; internal int Layer, SortLayer, SortOrder, Queue; internal Mesh Base; internal string Key;
            internal GameObject Go; internal MeshRenderer CR; internal Mesh Mesh; internal Material Mat; internal GraphicsBuffer MBuf, PBuf; internal float[] MData, PData;
            internal int Lo = int.MaxValue, Hi = -1; internal float Flash; internal int AuditPos; internal bool Active;
        }

        internal static void SetEnabled(bool on)
        {
            Enabled = on;
            if (on && !hooked) { Camera.onPreCull += PreCull; hooked = true; InstallTouch(); }
            if (!on) TeardownAll("off");
        }
        internal static void Shutdown()
        {
            if (hooked) { Camera.onPreCull -= PreCull; hooked = false; }
            if (touchHarmony != null) { try { touchHarmony.UnpatchAll("StutterFix.objfloorbatch"); } catch { } touchHarmony = null; }
            Enabled = false; TeardownAll("shutdown");
            if (bundle) { try { bundle.Unload(true); } catch { } bundle = null; shader = null; shaderTried = false; }
        }
        internal static void ForgetLevel() { TeardownAll("level"); triedThisSong = false; census = null; }
        internal static string State()
        {
            int members = 0; foreach (var g in groups) members += g.Ms.Length;
            return "enabled=" + Enabled + " groups=" + groups.Count + " members=" + members + " builds=" + Builds + " dissolves=" + Dissolves + " slotWrites=" + SlotWrites + " crcAudits=" + CrcChecks + " auditMiss=" + AuditMiss + " | " + LastBuild;
        }

        static Shader LoadShader()
        {
            if (shaderTried) return shader;
            shaderTried = true;
            try
            {
                using (var s = typeof(ObjFloorBatch).Assembly.GetManifestResourceStream("StutterFix.floorinst"))
                {
                    if (s == null) { Lg.I("[타일 장식 묶기] 셰이더 묶음 없음"); return null; }
                    var ms = new MemoryStream(); s.CopyTo(ms);
                    bundle = AssetBundle.LoadFromMemory(ms.ToArray());
                }
                shader = bundle ? bundle.LoadAsset<Shader>("Assets/Shaders/FloorMeshCarrier.shader") : null;
                if (shader && !shader.isSupported) shader = null;
                if (!shader) Lg.I("[타일 장식 묶기] 셰이더 불러오기 실패");
            }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 셰이더 오류: " + e.Message); shader = null; }
            return shader;
        }

        static void PreCull(Camera c)
        {
            if (!Enabled) return;
            int fc = Time.frameCount;
            if (fc == lastFrame) return;
            lastFrame = fc;
            try
            {
                var ctl = scrController.instance;
                bool playing = Hitch.Playing;
                bool paused = ctl && ctl.paused;
                if (!ReferenceEquals(songOwner, ctl)) { TeardownAll("scene"); songOwner = ctl; triedThisSong = false; }
                if (!playing && !paused) { for (int i = 0; i < groups.Count; i++) Park(groups[i]); return; }
                if (playing && !triedThisSong) { triedThisSong = true; if (groups.Count == 0) Build(); }
                for (int i = groups.Count - 1; i >= 0; i--) { if (!groups[i].Active && !Activate(groups[i], i)) continue; if (i < groups.Count) Sync(groups[i], i); }
            }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 오류로 끔: " + e.Message); TeardownAll("error"); Enabled = false; }
        }

        // ---------- 묶음 만들기 ----------
        static string ConstKey(Material m)
        {
            var sh = m.shader; var sb = new StringBuilder();
            sb.Append(sh.GetInstanceID()).Append('|').Append(m.renderQueue).Append('|').Append(string.Join(",", m.shaderKeywords)).Append('|');
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                int n = sh.GetPropertyNameId(i);
                if (n == idC || n == idI || n == idU || n == idA) continue;
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: { var v = m.GetColor(n); sb.Append(Bits(v.r)).Append(',').Append(Bits(v.g)).Append(',').Append(Bits(v.b)).Append(',').Append(Bits(v.a)); break; }
                    case ShaderPropertyType.Vector: { var v = m.GetVector(n); sb.Append(Bits(v.x)).Append(',').Append(Bits(v.y)).Append(',').Append(Bits(v.z)).Append(',').Append(Bits(v.w)); break; }
                    case ShaderPropertyType.Float: case ShaderPropertyType.Range: sb.Append(Bits(m.GetFloat(n))); break;
                    case ShaderPropertyType.Int: sb.Append(m.GetInteger(n)); break;
                    case ShaderPropertyType.Texture:
                        { var t = m.GetTexture(n); sb.Append(t ? t.GetInstanceID() : 0); var st = m.GetTextureScale(n); var so = m.GetTextureOffset(n); sb.Append('/').Append(Bits(st.x)).Append(',').Append(Bits(st.y)).Append(',').Append(Bits(so.x)).Append(',').Append(Bits(so.y)); break; }
                }
                sb.Append(';');
            }
            return sb.ToString();
        }
        static int Bits(float f) => BitConverter.SingleToInt32Bits(f);

        // 맵을 연 끝(ImagePrefetch.End)에서 부른다. 곡 시작 프레임에서 만들면 Lost 241ms 끊김이었다.
        internal static void BuildNow()
        {
            if (!Enabled) return;
            try { TeardownAll("level"); songOwner = scrController.instance; census = null; TakeCensus(); triedThisSong = false; }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 열기 끝 만들기 실패: " + e.Message); TeardownAll("error"); }
        }
        static double Ms(long a, long b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        static void Build()
        {
            if (!LoadShader()) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // 1) 타일 모양 장식의 FloorMesh 렌더러를 빠른 열쇠(메시·정렬 키·층)로 모은다
            var pre = new Dictionary<string, List<Member>>();
            int nDeco = 0, nFloor = 0, rejNoRenderer = 0, rejHidden = 0, rejShader = 0, rejMats = 0, rejMesh = 0;
            // 장식 관리자 목록에서(FindObjectsByType 는 Lost 에서 모든 오브젝트를 훑어 113ms 였다)
            var mgr = scrDecorationManager.instance;
            System.Collections.IEnumerable src = mgr != null && mgr.allDecorations != null ? (System.Collections.IEnumerable)mgr.allDecorations : UnityEngine.Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var o0 in src)
            {
                var d = o0 as scrObjectDecoration;
                if (!d) continue; nDeco++;
                if (d.objectType.ToString() != "Floor") continue; nFloor++;
                var fl = d.floor; var fr = fl ? fl.floorRenderer : null; var r = fr ? fr.renderer as MeshRenderer : null;
                if (!r) { rejNoRenderer++; continue; }
                if (r.forceRenderingOff) { rejHidden++; continue; }
                var m = r.sharedMaterial; if (!m || !m.shader || m.shader.name != "ADOFAI/FloorMesh") { rejShader++; continue; }
                if (r.sharedMaterials.Length != 1 || r.HasPropertyBlock()) { rejMats++; continue; }
                var mf = r.GetComponent<MeshFilter>(); if (!mf || !mf.sharedMesh || mf.sharedMesh.subMeshCount != 1) { rejMesh++; continue; }
                string key = mf.sharedMesh.GetInstanceID() + "|" + r.sortingLayerID + "|" + r.sortingOrder + "|" + r.gameObject.layer + "|" + m.shader.GetInstanceID();
                List<Member> l; if (!pre.TryGetValue(key, out l)) pre[key] = l = new List<Member>();
                l.Add(new Member { R = r, Go = r.gameObject, M = m, D = d, Fl = fl, FR = fr });
            }
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            // 2) 충분히 큰 것만 상수 열쇠로 다시 나눈다
            var cands = new List<List<Member>>();
            foreach (var kv in pre)
            {
                if (kv.Value.Count < MinMembers) continue;
                var sub = new Dictionary<string, List<Member>>();
                foreach (var m in kv.Value) { string k = ConstKeyFast(m.M); List<Member> l; if (!sub.TryGetValue(k, out l)) sub[k] = l = new List<Member>(); l.Add(m); }
                foreach (var l in sub.Values) if (l.Count >= MinMembers) cands.Add(l);
            }
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            var log = new StringBuilder();
            if (cands.Count > 0)
            {
                // 3) 같은 정렬 키를 쓰는 다른 렌더러: 맵 열기 끝에 센 표(Census)에서 이 묶음 후보를 뺀다
                if (census == null) TakeCensus();
                long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                foreach (var list in cands)
                {
                    if (list.Count > MaxSlots) { log.Append(" skip(n=").Append(list.Count).Append(" >1023)"); continue; }
                    var r0 = list[0].R; int floorShader = r0.sharedMaterial.shader.GetInstanceID(); int below = 0, above = 0, same = 0;
                    Dictionary<int, int> byShader;
                    if (census.TryGetValue(((long)r0.sortingLayerID << 32) ^ (uint)r0.sortingOrder, out byShader))
                        foreach (var kv2 in byShader)
                        {
                            int cnt = kv2.Value; if (kv2.Key == floorShader) cnt -= CountKey(cands, r0.sortingLayerID, r0.sortingOrder);
                            if (cnt <= 0) continue;
                            if (kv2.Key == floorShader) same += cnt; else if (kv2.Key < floorShader) below += cnt; else above += cnt;
                        }
                    // 같은 열쇠의 다른 묶음 후보(같은 셰이더)도 섞여 그려졌으므로 same
                    foreach (var other in cands) if (!ReferenceEquals(other, list) && other[0].R.sortingLayerID == r0.sortingLayerID && other[0].R.sortingOrder == r0.sortingOrder) same += other.Count;
                    float z0 = r0.bounds.center.z; bool zOk = true;
                    foreach (var m in list) if (m.R.bounds.center.z != z0) { zOk = false; break; }
                    if (!zOk || same > 0 || (below > 0 && above > 0))
                    { log.Append(" skip(n=").Append(list.Count).Append(" z=").Append(zOk).Append(" same=").Append(same).Append(" below=").Append(below).Append(" above=").Append(above).Append(')'); continue; }
                    // 동점(셰이더 같음) 안에서는 재질 인스턴스 ID 오름차순으로 그린다
                    list.Sort((a, b) => a.M.GetInstanceID().CompareTo(b.M.GetInstanceID()));
                    var g = MakeGroup(list, below > 0 ? +1 : (above > 0 ? -1 : 0), z0);
                    if (g != null) { groups.Add(g); log.Append(" group(n=").Append(list.Count).Append(" below=").Append(below).Append(" above=").Append(above).Append(')'); }
                }
                log.Append(" | 다른 렌더러 훑기 ").Append(Ms(t2, t3).ToString("F1")).Append("ms");
            }
            long t4 = System.Diagnostics.Stopwatch.GetTimestamp();
            Builds++;
            LastBuild = "build " + Ms(t0, t4).ToString("F1") + "ms deco=" + nDeco + " floor=" + nFloor + " 거절(렌더러 " + rejNoRenderer + " 숨김 " + rejHidden + " 셰이더 " + rejShader + " 재질 " + rejMats + " 메시 " + rejMesh + ") (모으기 " + Ms(t0, t1).ToString("F1") + " 상수 " + Ms(t1, t2).ToString("F1") + ") candidates=" + cands.Count + log;
            if (nFloor > 0) Lg.I("[타일 장식 묶기] " + LastBuild);
        }

        // 곡이 멈추면(편집기 등) 원래 렌더러로 그리고 운반 렌더러를 끈다. 재생이 다시 시작되면 Activate 가 확인 뒤 켠다.
        static void Park(Group g)
        {
            if (!g.Active) return;
            foreach (var m in g.Ms) if (m.R) m.R.forceRenderingOff = false;
            if (g.CR) g.CR.enabled = false;
            g.Active = false;
        }
        static bool Activate(Group g, int index)
        {
            foreach (var m in g.Ms)
            {
                if (!m.R || !m.Go) { Dissolve(index, "gone"); return false; }
                int crc = m.M.ComputeCRC();
                if (crc != m.Crc) { m.Crc = crc; if (ConstKeyFast(m.M) != g.Key || m.M.renderQueue != g.Queue) { Dissolve(index, "const"); return false; } }
                var mf = m.R.GetComponent<MeshFilter>(); if (!mf || !ReferenceEquals(mf.sharedMesh, g.Base)) { Dissolve(index, "mesh"); return false; }
                if (m.R.sortingLayerID != g.SortLayer || m.R.sortingOrder != g.SortOrder || m.Go.layer != g.Layer || !ReferenceEquals(m.R.sharedMaterial, m.M)) { Dissolve(index, "key"); return false; }
                if (Math.Abs(m.M.GetFloat(idF) - g.Flash) != 0f) { Dissolve(index, "flash"); return false; }
                m.Vis = m.R.enabled && m.Go.activeInHierarchy; m.L2W = m.R.localToWorldMatrix; m.T.hasChanged = false; m.Touched = false;
                ReadProps(m); Write(g, m);
                m.R.forceRenderingOff = true;
            }
            if (g.Hi >= g.Lo) { int a = g.Lo * 16, cnt = (g.Hi - g.Lo + 1) * 16; g.MBuf.SetData(g.MData, a, a, cnt); g.PBuf.SetData(g.PData, a, a, cnt); g.Lo = int.MaxValue; g.Hi = -1; }
            if (g.CR) g.CR.enabled = true;
            g.Active = true;
            return true;
        }

        // 맵 열기 끝(BuildNow)에서 한 번: 렌더러를 (정렬 층, 순서) -> (셰이더 ID -> 수) 표로. 묶음을 만들 때 다른 렌더러와의 순서를 판단한다.
        // 이 표 뒤에 새로 생긴 렌더러는 모른다(매 곡 시작에 다시 세지 않는 이유: Lost 모든 렌더러 훑기 95ms).
        static Dictionary<long, Dictionary<int, int>> census;
        static void TakeCensus()
        {
            census = new Dictionary<long, Dictionary<int, int>>();
            foreach (var o in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (!o) continue;
                long k = ((long)o.sortingLayerID << 32) ^ (uint)o.sortingOrder;
                var om = o.sharedMaterial; int sid = om && om.shader ? om.shader.GetInstanceID() : 0;
                Dictionary<int, int> d; if (!census.TryGetValue(k, out d)) census[k] = d = new Dictionary<int, int>();
                int c; d.TryGetValue(sid, out c); d[sid] = c + 1;
            }
        }
        static int CountKey(List<List<Member>> cands, int layer, int order) { int n = 0; foreach (var l in cands) foreach (var m in l) if (m.R.sortingLayerID == layer && m.R.sortingOrder == order) n++; return n; }
        // 문자열 없이 상수 값을 비교하기 위한 열쇠(같은 셰이더 안에서만 쓴다): 값 비트를 64비트 해시 두 개로.
        static string ConstKeyFast(Material m)
        {
            var sh = m.shader; ulong h1 = 1469598103934665603UL, h2 = 0x9E3779B97F4A7C15UL;
            void Mix(int v) { unchecked { h1 = (h1 ^ (uint)v) * 1099511628211UL; h2 = (h2 + (uint)v) * 0xBF58476D1CE4E5B9UL; h2 ^= h2 >> 31; } }
            Mix(sh.GetInstanceID()); Mix(m.renderQueue); foreach (var kw in m.shaderKeywords) Mix(kw.GetHashCode());
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                int n = sh.GetPropertyNameId(i);
                if (n == idC || n == idI || n == idU || n == idA) continue;
                Mix(n);
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: { var v = m.GetColor(n); Mix(Bits(v.r)); Mix(Bits(v.g)); Mix(Bits(v.b)); Mix(Bits(v.a)); break; }
                    case ShaderPropertyType.Vector: { var v = m.GetVector(n); Mix(Bits(v.x)); Mix(Bits(v.y)); Mix(Bits(v.z)); Mix(Bits(v.w)); break; }
                    case ShaderPropertyType.Float: case ShaderPropertyType.Range: Mix(Bits(m.GetFloat(n))); break;
                    case ShaderPropertyType.Int: Mix(m.GetInteger(n)); break;
                    case ShaderPropertyType.Texture: { var t = m.GetTexture(n); Mix(t ? t.GetInstanceID() : 0); var st = m.GetTextureScale(n); var so = m.GetTextureOffset(n); Mix(Bits(st.x)); Mix(Bits(st.y)); Mix(Bits(so.x)); Mix(Bits(so.y)); break; }
                }
            }
            return h1.ToString("X16") + h2.ToString("X16");
        }

        // side: +1 = 다른 렌더러(셰이더 ID 작음)보다 뒤에 그림 -> 더 가깝게(거리 감소), -1 = 앞에 그림 -> 더 멀게, 0 = 다른 렌더러 없음
        static Group MakeGroup(List<Member> list, int side, float z0)
        {
            var r0 = list[0].R; var mf0 = r0.GetComponent<MeshFilter>(); var b = mf0.sharedMesh;
            var bv = b.vertices; var bc = b.colors; var bu = b.uv; var bu2 = b.uv2; var bt = b.triangles;
            if (bv.Length == 0 || bc.Length != bv.Length || bu.Length != bv.Length || bu2.Length != bv.Length) return null;
            int n = list.Count, nv = bv.Length, nt = bt.Length;
            var v = new Vector3[n * nv]; var col = new Color[n * nv]; var uv = new Vector2[n * nv]; var uv2 = new Vector2[n * nv]; var uv3 = new Vector2[n * nv]; var tri = new int[n * nt];
            for (int i = 0; i < n; i++)
            {
                Array.Copy(bv, 0, v, i * nv, nv); Array.Copy(bc, 0, col, i * nv, nv); Array.Copy(bu, 0, uv, i * nv, nv); Array.Copy(bu2, 0, uv2, i * nv, nv);
                for (int k = 0; k < nv; k++) uv3[i * nv + k] = new Vector2(i, 0);
                for (int k = 0; k < nt; k++) tri[i * nt + k] = bt[k] + i * nv;
            }
            var mesh = new Mesh { name = "SF ObjFloorBatch", indexFormat = n * nv > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16, hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = v; mesh.colors = col; mesh.uv = uv; mesh.uv2 = uv2; mesh.uv3 = uv3; mesh.triangles = tri;
            // 거리 정렬은 경계 중심 z 로: 원래 장식과 같은 z, 다른 렌더러와 순서를 맞출 때만 2e-4 밀기. 가로세로는 넉넉히.
            float dz = side > 0 ? -2e-4f : (side < 0 ? 2e-4f : 0f);
            var cam = Camera.main; if (cam && cam.transform.forward.z < 0) dz = -dz;
            mesh.bounds = new Bounds(new Vector3(0, 0, z0 + dz), new Vector3(1e6f, 1e6f, 0f));
            var mat = new Material(shader) { name = "SF ObjFloorBatch", hideFlags = HideFlags.HideAndDontSave };
            mat.CopyPropertiesFromMaterial(list[0].M);
            mat.shaderKeywords = list[0].M.shaderKeywords; mat.renderQueue = list[0].M.renderQueue;
            var go = new GameObject("SF ObjFloorBatch") { layer = r0.gameObject.layer, hideFlags = HideFlags.HideAndDontSave };
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var cr = go.AddComponent<MeshRenderer>();
            cr.sharedMaterial = mat; cr.sortingLayerID = r0.sortingLayerID; cr.sortingOrder = r0.sortingOrder;
            cr.shadowCastingMode = ShadowCastingMode.Off; cr.receiveShadows = false; cr.lightProbeUsage = LightProbeUsage.Off; cr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            cr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion; cr.allowOcclusionWhenDynamic = false;
            var g = new Group { Ms = list.ToArray(), Layer = r0.gameObject.layer, SortLayer = r0.sortingLayerID, SortOrder = r0.sortingOrder, Queue = list[0].M.renderQueue, Base = b, Go = go, CR = cr, Mesh = mesh, Mat = mat,
                MBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16), PBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16),
                MData = new float[MaxSlots * 16], PData = new float[MaxSlots * 16], Key = ConstKeyFast(list[0].M) };
            mat.SetConstantBuffer("FloorMatrices", g.MBuf, 0, MaxSlots * 64);
            mat.SetConstantBuffer("FloorProps", g.PBuf, 0, MaxSlots * 64);
            g.Flash = list[0].M.GetFloat(idF);
            for (int i = 0; i < n; i++)
            {
                var m = g.Ms[i]; m.Slot = i; m.T = m.R.transform; m.Vis = m.R.enabled && m.Go.activeInHierarchy; m.L2W = m.R.localToWorldMatrix; m.T.hasChanged = false; m.Crc = m.M.ComputeCRC();
                ReadProps(m); Write(g, m);
                Register(m);
            }
            cr.enabled = false;   // 주차 상태로 시작: 재생이 시작되면 Activate
            g.MBuf.SetData(g.MData); g.PBuf.SetData(g.PData); g.Lo = int.MaxValue; g.Hi = -1;
            return g;
        }

        // 칸: 행렬 열 4개(원래 unity_ObjectToWorld 와 같은 값), _Color, _IconColor, _UV2Offset, (_Alpha,0,0,0). 꺼진 장식은 행렬 0(그리는 픽셀 없음).
        static void Write(Group g, Member m)
        {
            int o = m.Slot * 16; var d = g.MData; var p = g.PData;
            if (m.Vis)
            {
                var x = m.L2W;
                d[o] = x.m00; d[o + 1] = x.m10; d[o + 2] = x.m20; d[o + 3] = x.m30;
                d[o + 4] = x.m01; d[o + 5] = x.m11; d[o + 6] = x.m21; d[o + 7] = x.m31;
                d[o + 8] = x.m02; d[o + 9] = x.m12; d[o + 10] = x.m22; d[o + 11] = x.m32;
                d[o + 12] = x.m03; d[o + 13] = x.m13; d[o + 14] = x.m23; d[o + 15] = x.m33;
            }
            else for (int k = 0; k < 16; k++) d[o + k] = 0f;
            var c = m.C; p[o] = c.r; p[o + 1] = c.g; p[o + 2] = c.b; p[o + 3] = c.a;
            var ic = m.IC; p[o + 4] = ic.r; p[o + 5] = ic.g; p[o + 6] = ic.b; p[o + 7] = ic.a;
            var u = m.U; p[o + 8] = u.x; p[o + 9] = u.y; p[o + 10] = u.z; p[o + 11] = u.w;
            p[o + 12] = m.A; p[o + 13] = 0; p[o + 14] = 0; p[o + 15] = 0;
            if (m.Slot < g.Lo) g.Lo = m.Slot; if (m.Slot > g.Hi) g.Hi = m.Slot;
            SlotWrites++;
        }

        // ---------- 매 프레임 ----------
        static void ReadProps(Member m)
        {
            var M = m.M; m.C = M.GetColor(idC); m.IC = M.GetColor(idI); m.U = M.GetVector(idU); m.A = M.GetFloat(idA); m.F = M.GetFloat(idF);
        }
        static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
        static bool Same(Color a, Color b) => Same(a.r, b.r) && Same(a.g, b.g) && Same(a.b, b.b) && Same(a.a, b.a);
        static bool Same(Vector4 a, Vector4 b) => Same(a.x, b.x) && Same(a.y, b.y) && Same(a.z, b.z) && Same(a.w, b.w);
        // 매 프레임: 켜짐(활성), 정렬 키, 변환 바뀜 표시(hasChanged: 게임·다른 모드는 안 씀, 확인함), 장식마다 다른 값 4개 + _Flash.
        // 그 밖의 상수(스타일·아이콘·텍스처·키워드·메시·재질 교체)는 그 값을 바꾸는 게임 함수에 건 후처리(Touch)가 표시하면 상수 열쇠를 다시 비교한다.
        static void Sync(Group g, int index)
        {
            var ms = g.Ms;
            for (int i = 0; i < ms.Length; i++)
            {
                var m = ms[i]; var r = m.R;
                if (!r || !m.Go) { Dissolve(index, "gone"); return; }
                if (r.sortingOrder != g.SortOrder) { Dissolve(index, "order"); return; }
                if (m.Touched)
                {
                    m.Touched = false;
                    if (r.sortingLayerID != g.SortLayer || m.Go.layer != g.Layer || !ReferenceEquals(r.sharedMaterial, m.M) || m.M.renderQueue != g.Queue
                        || ConstKeyFast(m.M) != g.Key) { Dissolve(index, "const"); return; }
                    var mf = r.GetComponent<MeshFilter>(); if (!mf || !ReferenceEquals(mf.sharedMesh, g.Base)) { Dissolve(index, "mesh"); return; }
                }
                if (!r.forceRenderingOff) r.forceRenderingOff = true;
                bool vis = r.enabled && m.Go.activeInHierarchy;
                bool dirty = vis != m.Vis; m.Vis = vis;
                if (m.T.hasChanged) { m.T.hasChanged = false; var l = r.localToWorldMatrix; if (l != m.L2W) { m.L2W = l; dirty = true; } }
                if (vis)
                {
                    var M = m.M; var c = M.GetColor(idC); var ic = M.GetColor(idI); var u = M.GetVector(idU); float a = M.GetFloat(idA), f = M.GetFloat(idF);
                    if (!Same(f, g.Flash)) { Dissolve(index, "flash"); return; }
                    if (!Same(c, m.C) || !Same(ic, m.IC) || !Same(u, m.U) || !Same(a, m.A)) { m.C = c; m.IC = ic; m.U = u; m.A = a; dirty = true; }
                }
                else if (dirty) ReadProps(m);
                if (dirty) Write(g, m);
            }
#if DEV || AUTOTEST
            // 감사: 매 프레임 몇 개씩 재질 해시를 확인해, 위에서 놓친 상수 변경 경로가 있으면 기록한다(제품 빌드에는 없음).
            for (int k = 0; k < 8 && ms.Length > 0; k++)
            {
                var m = ms[g.AuditPos++ % ms.Length]; int crc = m.M.ComputeCRC(); CrcChecks++;
                if (m.Vis && m.R.localToWorldMatrix != m.L2W) { AuditMiss++; Lg.I("[타일 장식 묶기] 감사: hasChanged 없이 위치가 바뀜 -> 묶음 풀기"); Dissolve(index, "audit-pose"); return; }
                if (crc != m.Crc)
                {
                    m.Crc = crc;
                    if (ConstKeyFast(m.M) != g.Key) { AuditMiss++; Lg.I("[타일 장식 묶기] 감사: 후처리 없이 상수가 바뀜 -> 묶음 풀기"); Dissolve(index, "audit"); return; }
                }
            }
#endif
            if (g.Hi >= g.Lo) { int a = g.Lo * 16, cnt = (g.Hi - g.Lo + 1) * 16; g.MBuf.SetData(g.MData, a, a, cnt); g.PBuf.SetData(g.PData, a, a, cnt); g.Lo = int.MaxValue; g.Hi = -1; }
        }
        internal static long AuditMiss;

        // ---------- 상수 변경 후처리 ----------
        static readonly Dictionary<int, Member> byId = new Dictionary<int, Member>();
        static void Register(Member m)
        {
            byId[m.R.GetInstanceID()] = m; byId[m.Go.GetInstanceID()] = m;
            if (m.Fl) byId[m.Fl.GetInstanceID()] = m;
            if (m.FR) byId[m.FR.GetInstanceID()] = m;
            if (m.D) byId[m.D.GetInstanceID()] = m;
            var fmr = m.FR as FloorMeshRenderer; if (fmr && fmr.floorMesh) byId[fmr.floorMesh.GetInstanceID()] = m;
        }
        public static void Touch(UnityEngine.Object __instance)
        {
            if (groups.Count == 0 || (object)__instance == null) return;
            Member m; if (byId.TryGetValue(__instance.GetInstanceID(), out m)) m.Touched = true;
        }
        static HarmonyLib.Harmony touchHarmony;
        static void InstallTouch()
        {
            if (touchHarmony != null) return;
            touchHarmony = new HarmonyLib.Harmony("StutterFix.objfloorbatch");
            var post = new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(Touch));
            int n = 0;
            foreach (var spec in new[] {
                (typeof(scrFloor), "SetTrackStyle"), (typeof(scrFloor), "SetIconSprite"), (typeof(scrFloor), "SetIconOutlineSprite"), (typeof(scrFloor), "SetIconAngle"),
                (typeof(scrFloor), "SetIconScale"), (typeof(scrFloor), "SetIconFlipped"), (typeof(scrFloor), "UpdateCommentGlow"), (typeof(scrFloor), "UpdateMultitapTexture"),
                (typeof(scrFloor), "SetSortingOrder"), (typeof(scrFloor), "LightUp"), (typeof(scrFloor), "Start"),
                (typeof(FloorRenderer), "SetMaterial"), (typeof(FloorRenderer), "set_sortingOrder"),
                (typeof(scrObjectDecoration), "SetDepth"), (typeof(scrObjectDecoration), "SetType"), (typeof(scrObjectDecoration), "SetFloorStyle"), (typeof(scrObjectDecoration), "SetFloorIcon"),
                (typeof(scrObjectDecoration), "ReloadFloorIcon"), (typeof(scrObjectDecoration), "SetFloorIconAngle"), (typeof(scrObjectDecoration), "SetFloorIconFlipped"), (typeof(scrObjectDecoration), "SetFloorIconOutlines"),
                (typeof(scrObjectDecoration), "SetFloorAngle"), (typeof(scrObjectDecoration), "SetFloorMidspin"), (typeof(scrObjectDecoration), "SetFloorRedSwirl"), (typeof(scrObjectDecoration), "SetFloorGlowEnabled"),
                (typeof(scrObjectDecoration), "SetScale"), (typeof(FloorMesh), "UpdateMesh") })
            {
                foreach (var mi in spec.Item1.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (mi.Name != spec.Item2 || mi.IsAbstract || mi.ContainsGenericParameters) continue;
                    try { touchHarmony.Patch(mi, postfix: post); n++; } catch (Exception e) { Lg.I("[타일 장식 묶기] 후처리 실패 " + spec.Item1.Name + "." + spec.Item2 + ": " + e.Message); }
                }
            }
            Lg.I("[타일 장식 묶기] 상수 변경 후처리 " + n + "곳");
        }

        static void Dissolve(int index, string why)
        {
            var g = groups[index]; groups.RemoveAt(index);
            foreach (var m in g.Ms) { if (m.R) m.R.forceRenderingOff = false; if (m.R) byId.Remove(m.R.GetInstanceID()); }
            if (groups.Count == 0) byId.Clear();
            if (g.Go) UnityEngine.Object.Destroy(g.Go);
            if (g.Mesh) UnityEngine.Object.Destroy(g.Mesh);
            if (g.Mat) UnityEngine.Object.Destroy(g.Mat);
            g.MBuf?.Release(); g.PBuf?.Release();
            Dissolves++;
            if (why != "stop" && why != "scene" && why != "level" && why != "off") Lg.I("[타일 장식 묶기] 묶음 풀기(" + why + "): " + g.Ms.Length + "개");
        }
        static void TeardownAll(string why) { for (int i = groups.Count - 1; i >= 0; i--) Dissolve(i, why); }
    }
}
