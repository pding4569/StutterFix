using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StutterFix
{
    // Read on the parse worker before publishing the DOM. Never retain the DOM
    // or read LevelEvents while the game may be modifying them.
    internal sealed class DwellHint
    {
        internal int Count;
        internal readonly List<string> Names = new List<string>();
        internal bool DisableV15;
        internal static DwellHint Read(Dictionary<string, object> dom, CancellationToken cancel)
        {
            var hint = new DwellHint();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (dom.TryGetValue("settings", out var settings) && settings is Dictionary<string, object> data)
                hint.DisableV15 = (data.TryGetValue("version", out var version) && version is int v && v < 15)
                    || (data.TryGetValue("disableV15Features", out var disable) && disable is true);
            foreach (string key in new[] { "decorations", "actions" })
            {
                if (!dom.TryGetValue(key, out var raw) || !(raw is IList entries)) continue;
                for (int i = 0; i < entries.Count; i++)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    if (!(entries[i] is Dictionary<string, object> ev)
                        || !ev.TryGetValue("eventType", out var type) || !(type is string name)
                        || (name != "AddDecoration" && name != "MoveDecorations" && name != "AddParticle")) continue;
                    ev.TryGetValue("decorationImage", out var value);
                    var img = value as string;
                    if (img != null && img.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name == "AddDecoration" && !(ev.TryGetValue("active", out var active) && active is false))
                        hint.Count++;
                    if (!string.IsNullOrEmpty(img) && seen.Add(img)) hint.Names.Add(img);
                }
            }
            return hint;
        }
    }

    internal static class DecoPool
    {
        const int MaxCount = 60000, Batch = 2048;
        // One inactive root per batch. A cancelled, partially integrated batch
        // can be destroyed without touching earlier batches or consumed objects.
        sealed class Chunk
        {
            internal GameObject Root;
            internal GameObject[] Objects;
            internal int Index;
        }
        static readonly Queue<Chunk> ready = new Queue<Chunk>();
        static GameObject prefab;
        static Chunk filling;
        static AsyncInstantiateOperation<GameObject> op;
        static int target, count, taken;
        static float worst, previousBudget;
        static bool adjusted;
        static string source = "none";
        internal static int Original;
#if AUTOTEST
        internal static bool MeasureNext;
#endif
        internal static bool ShouldReport
        {
            get
            {
#if AUTOTEST
                if (MeasureNext) return true;
#endif
                return Observe;
            }
        }
        internal static bool Enabled => Main.Config?.LoadVDecoPool == true && DecoBatch.Enabled;
        internal static bool Observe => Enabled || Main.Config?.LoadVTexPre == true;
        internal static bool Available => Enabled && count > 0;

        internal static void Selection()
        {
            worst = 0;
            taken = Original = 0;
        }

        internal static void Remember(GameObject current)
        {
            if (ReferenceEquals(prefab, current)) return;
            Unload();
            prefab = current;
        }

        internal static void Start(int requested)
        {
            if (!Enabled || requested <= 0) return;
            try
            {
                var manager = scrDecorationManager.instance;
                if (manager && manager.prefab_visualDecoration)
                {
                    Remember(manager.prefab_visualDecoration);
                    source = "manager";
                }
                else source = prefab ? "remembered" : "missing";
                if (prefab) target = Math.Min(MaxCount, requested);
                else Lg.I("[미리 하기] CLS 장식 프리팹 없음, 다음 열기에서 기억");
            }
            catch (Exception ex) { Lg.I("[미리 하기] 프리팹 확인 실패 " + ex.Message); }
        }

        static void RestoreBudget()
        {
            if (!adjusted) return;
            adjusted = false;
            if (AsyncInstantiateOperation.GetIntegrationTimeMS() == 1f)
                AsyncInstantiateOperation.SetIntegrationTimeMS(previousBudget);
        }

        static void Collect()
        {
            if (op == null || !op.isDone) return;
            filling.Objects = op.Result;
            if (filling.Objects == null || filling.Objects.Length == 0 || count + filling.Objects.Length > MaxCount)
                throw new InvalidOperationException("invalid pool result");
            count += filling.Objects.Length;
            ready.Enqueue(filling);
            filling = null;
            op = null;
            RestoreBudget();
        }

        internal static void Tick()
        {
            if (target == 0 || count >= target) return;
            try
            {
                if (!Enabled || !prefab) { Pause(); return; }
                float frame = Time.unscaledDeltaTime * 1000f;
                if (op != null) worst = Math.Max(worst, frame);
                Collect();
                if (op != null || count >= target) return;
                // Leave a frame after a hitch. Integration is asynchronous and
                // its Unity-wide budget is borrowed only while this op runs.
                if (frame > 40f) return;
                previousBudget = AsyncInstantiateOperation.GetIntegrationTimeMS();
                if (previousBudget > 1f)
                {
                    AsyncInstantiateOperation.SetIntegrationTimeMS(1f);
                    adjusted = true;
                }
                filling = new Chunk { Root = new GameObject("StutterFix.DecoPool") };
                filling.Root.SetActive(false);
                Object.DontDestroyOnLoad(filling.Root);
                op = Object.InstantiateAsync(prefab, Math.Min(Batch, target - count), filling.Root.transform);
            }
            catch (Exception ex) { Pause(); Lg.I("[미리 하기] 복제 중단 " + ex.Message); }
        }

        internal static void Pause()
        {
            target = 0;
            try
            {
                Collect();
                if (op != null) op.Cancel();
            }
            catch (Exception ex) { Lg.I("[미리 하기] 복제 정리 " + ex.Message); }
            finally
            {
                op = null;
                if (filling?.Root) Object.Destroy(filling.Root);
                filling = null;
                RestoreBudget();
            }
        }

        internal static void BeginLoad()
        {
#if AUTOTEST
            MeasureNext = false;
#endif
            Pause();
            taken = Original = 0;
        }

        internal static bool TryTake(GameObject original, Transform parent, out GameObject obj)
        {
            obj = null;
            if (!Available || !ReferenceEquals(original, prefab)) return false;
            while (ready.Count > 0)
            {
                var chunk = ready.Peek();
                obj = chunk.Objects[chunk.Index];
                chunk.Objects[chunk.Index++] = null;
                count--;
                bool last = chunk.Index == chunk.Objects.Length;
                if (last) ready.Dequeue();
                try
                {
                    if (!obj) continue;
                    try { obj.transform.SetParent(parent, false); }
                    catch (Exception ex)
                    {
                        if (obj) Object.DestroyImmediate(obj);
                        Lg.I("[미리 하기] 장식 이동 실패, 원래대로 " + ex.Message);
                        obj = null;
                        return false;
                    }
                    taken++;
                    return true;
                }
                finally { if (last && chunk.Root) Object.Destroy(chunk.Root); }
            }
            return false;
        }

        internal static string Status() => FormattableString.Invariant(
            $"prefab={source} target={target} ready={count} pending={op != null} taken={taken} original={Original} fillWorstMs={worst:F3}") + " " + ImagePrefetch.DwellStatus;

        internal static void Report()
        {
            Lg.I($"[미리 하기] 장식 보관 꺼냄 {taken} / 원래 길 {Original}, 텍스처 받음 {ImagePrefetch.DwellTaken} / 버림 {ImagePrefetch.DwellDropped}");
        }

        internal static void Unload()
        {
#if AUTOTEST
            MeasureNext = false;
#endif
            Pause();
            while (ready.Count != 0)
            {
                var chunk = ready.Dequeue();
                if (chunk.Root) Object.Destroy(chunk.Root);
            }
            count = target = 0;
            prefab = null;
        }
    }
}
