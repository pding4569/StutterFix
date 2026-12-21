using System;
using System.Collections.Generic;
using UnityEngine;

namespace StutterFix
{
    // 맵 열기: 새 타일을 한 번에 복제 (2026-12-21)
    //   scrLevelMaker.InstantiateFloatFloors 는 타일마다 Instantiate 한 뒤 Floors 밑으로 옮긴다(HELLO 하나씩 복제 0.9초 + 옮기기 0.2초).
    //   타일 위치는 앞 타일 위치에 각도만큼 더한 것이라, 같은 식으로 미리 구해 InstantiateAsync(프리팹, 개수, 부모, 위치들, 회전들) 로 만든다.
    //   scrFloor.Awake 가 자기 위치를 적어 두므로 위치는 복제할 때 넣어야 한다. 쓸 때마다 게임이 넘긴 위치와 비트까지 같은지 보고, 다르면 남은 것을 지우고 원래대로.
    internal static class FloorBatch
    {
        internal static bool Enabled = true;
        internal static int Made, Batches, Missed;
        private const int MinRun = 16;
        internal static int Chunk = 256, Ahead = 7;   // 미리 요청해 두는 묶음 수. 1024 보다 256·128 이 열기 프레임 약 90ms 짧음(넣을 때 Awake 대기열 정렬이 묶음 크기에 n log n)
        private static readonly Queue<AsyncInstantiateOperation<GameObject>> next = new Queue<AsyncInstantiateOperation<GameObject>>(); private static int asked;
        private static scrLevelMaker maker; private static float[] angles; private static Transform parent; private static bool ready;
        private static Vector3[] at; private static GameObject[] pool; private static int poolFrom; private static string cloneName;

        internal static void Begin(scrLevelMaker lm, float[] floorAngles, bool apart)
        {
            End(); if (!Enabled || lm == null || floorAngles == null || floorAngles.Length < MinRun || !Application.isPlaying) return;
            maker = lm; angles = floorAngles; ready = true; Made = Batches = Missed = 0; bigMap = apart;
        }
        private static bool bigMap;
        internal static void End()
        {
            if (pool != null) for (int i = 0; i < pool.Length; i++) if (pool[i] != null) UnityEngine.Object.DestroyImmediate(pool[i]);
            while (next.Count > 0) { var op = next.Dequeue(); if (!op.isDone) op.Cancel(); else foreach (var g in op.Result) if (g != null) UnityEngine.Object.DestroyImmediate(g); }
            pool = null; at = null; maker = null; angles = null; parent = null; ready = false;
        }

        // 새 타일 하나. 못 쓰면 null
        internal static GameObject Take(GameObject original, Vector3 position, Quaternion rotation)
        {
            if (!ready) return null;
            try
            {
                int k = maker.listFloors.Count; if (k == 0) return null;   // 첫 타일은 원래대로
                if (at == null) Plan();
                if (k >= at.Length || !Same(at[k], position) || rotation != Quaternion.identity) { Missed++; End(); return null; }
                if (pool == null || k - poolFrom >= pool.Length)
                {
                    int n = at.Length - k; if (n < 2 && next.Count == 0) return null;
                    if (!bigMap && parent == null) { var g = GameObject.Find("Floors"); if (g == null || g.transform.position != Vector3.zero || g.transform.rotation != Quaternion.identity || g.transform.lossyScale != Vector3.one) { End(); return null; } parent = g.transform; }
                    cloneName = original.name + "(Clone)"; pool = null; if (next.Count == 0) asked = k;
                    // 앞으로 쓸 묶음을 미리 요청한다. 복제는 작업 스레드가, 넣기(순서)는 여기서 차례로
                    while (next.Count <= Ahead && asked < at.Length)
                    {
                        int c = Math.Min(Chunk, at.Length - asked); var r = UnityEngine.Object.InstantiateAsync(TrimTemplate(original), c, parent, new ReadOnlySpan<Vector3>(at, asked, c), new ReadOnlySpan<Quaternion>(new[] { Quaternion.identity }));
                        r.allowSceneActivation = false; next.Enqueue(r); asked += c;
                    }
                    var op = next.Dequeue(); op.allowSceneActivation = true; op.WaitForCompletion(); pool = op.Result; poolFrom = k; Batches++;
                }
                var got = pool[k - poolFrom]; if (got == null) { End(); return null; }
                pool[k - poolFrom] = null; got.name = cloneName; Made++; return got;   // 한 번에 복제하면 이름이 "X (Clone)" 이라 원래 이름으로
            }
            catch (Exception e) { Lg.I("[타일 한 번에 복제] 원래대로: " + e.Message); try { End(); } catch { ready = false; pool = null; } return null; }
        }
        // 게임 화면(편집기 아님)에서는 타일의 편집기 번호 표시(꺼진 Canvas + 글자 + 그림자 + 외곽선, 타일 컴포넌트의 절반)를 뺀 견본에서 복제한다.
        // 번호 표시는 scnEditor 와 scrFloor 의 편집기 조건·null 확인 안에서만 쓰인다. 복제한 것을 넣을 때 유니티가 Awake 대기열을
        // 실행 순서로 정렬하는데(SortBehaviourItemByExecutionOrderAndReverseInstanceID), 그 정렬과 넣기가 HELLO 타일 넣기 엔진 시간의 대부분이었다.
        // 견본은 꺼진 보관 물체 밑에 두어 Awake 가 불리지 않는다(프리팹처럼). 다른 컴포넌트가 번호 표시 안을 가리키면 쓰지 않는다.
        internal static bool TrimNum = true; internal static int Trimmed; internal static string TrimWhy;
        private static GameObject trimHolder, trimTemplate, trimSource;
        private static GameObject TrimTemplate(GameObject prefab)
        {
            if (!TrimNum || ADOBase.isLevelEditor || prefab == null) return prefab;
            if (ReferenceEquals(trimSource, prefab)) return trimTemplate != null ? trimTemplate : prefab;
            DropTrim(); trimSource = prefab;
            try
            {
                var pf = prefab.GetComponent<scrFloor>();
                if (pf == null || pf.editorNumText == null) { TrimWhy = "번호 표시 없음"; return prefab; }
                trimHolder = new GameObject("StutterFix.FloorTrim") { hideFlags = HideFlags.HideAndDontSave }; trimHolder.SetActive(false); UnityEngine.Object.DontDestroyOnLoad(trimHolder);
                var t = UnityEngine.Object.Instantiate(prefab, trimHolder.transform); t.name = prefab.name;
                var tf = t.GetComponent<scrFloor>(); var num = tf.editorNumText != null ? tf.editorNumText.transform : null;
                if (num == null || num == t.transform || !num.IsChildOf(t.transform)) { TrimWhy = "번호 표시가 타일 아래가 아님"; DropTrim(); trimSource = prefab; return prefab; }
                string why = RefInto(t, num, tf);
                if (why != null) { TrimWhy = why; Lg.I("[타일 한 번에 복제] 번호 표시 빼기 안 함: " + why); DropTrim(); trimSource = prefab; return prefab; }
                UnityEngine.Object.DestroyImmediate(num.gameObject); tf.editorNumText = null; Trimmed++; TrimWhy = null;
                return trimTemplate = t;
            }
            catch (Exception e) { TrimWhy = e.Message; Lg.I("[타일 한 번에 복제] 번호 표시 빼기 실패: " + e.Message); DropTrim(); trimSource = prefab; return prefab; }
        }
        internal static void DropTrim()
        {
            if (trimHolder != null) UnityEngine.Object.DestroyImmediate(trimHolder);
            trimHolder = trimTemplate = null; trimSource = null;
        }
        // 번호 표시 밖의 스크립트가 그 안의 물체·컴포넌트를 가리키는 필드가 있는지 (scrFloor.editorNumText 하나만 허용)
        private static string RefInto(GameObject root, Transform num, scrFloor owner)
        {
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null || mb.transform.IsChildOf(num)) continue;
                for (var ty = mb.GetType(); ty != null && ty != typeof(MonoBehaviour); ty = ty.BaseType)
                    foreach (var f in ty.GetFields(F))
                    {
                        if (ReferenceEquals(mb, owner) && f.Name == "editorNumText") continue;
                        object v; try { v = f.GetValue(mb); } catch { continue; }
                        if (Into(v, num)) return mb.GetType().Name + "." + f.Name;
                        if (v is System.Collections.IEnumerable e && !(v is string)) foreach (var x in e) if (Into(x, num)) return mb.GetType().Name + "." + f.Name + "[]";
                    }
            }
            return null;
        }
        private static bool Into(object v, Transform num)
        {
            if (v is Component c) return c != null && c.transform.IsChildOf(num);
            if (v is GameObject g) return g != null && g.transform.IsChildOf(num);
            return false;
        }

        private static bool Same(Vector3 a, Vector3 b) { return a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z); }

        // 게임의 반복문과 같은 순서·같은 형변환으로 위치를 더해 간다
        private static void Plan()
        {
            at = new Vector3[angles.Length + 1]; double radius = scrController.instance.tileSize, entry = 4.71238899230957; var zero = Vector3.zero;
            for (int j = 0; j < angles.Length; j++)
            {
                float a = angles[j]; double exit = a != 999f ? (double)((0f - a + 90f) * (MathF.PI / 180f)) : (double)(float)entry;
                zero += scrMisc.getVectorFromAngle(exit, radius); at[j + 1] = zero; entry = (exit + 3.1415927410125732) % 6.2831854820251465;
            }
        }
    }
}
