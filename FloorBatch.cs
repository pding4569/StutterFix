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
        internal static int Chunk = 1024, Ahead = 7;   // 미리 요청해 두는 묶음 수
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
                        int c = Math.Min(Chunk, at.Length - asked); var r = UnityEngine.Object.InstantiateAsync(original, c, parent, new ReadOnlySpan<Vector3>(at, asked, c), new ReadOnlySpan<Quaternion>(new[] { Quaternion.identity }));
                        r.allowSceneActivation = false; next.Enqueue(r); asked += c;
                    }
                    var op = next.Dequeue(); op.allowSceneActivation = true; op.WaitForCompletion(); pool = op.Result; poolFrom = k; Batches++;
                }
                var got = pool[k - poolFrom]; if (got == null) { End(); return null; }
                pool[k - poolFrom] = null; got.name = cloneName; Made++; return got;   // 한 번에 복제하면 이름이 "X (Clone)" 이라 원래 이름으로
            }
            catch (Exception e) { Lg.I("[타일 한 번에 복제] 원래대로: " + e.Message); try { End(); } catch { ready = false; pool = null; } return null; }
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
