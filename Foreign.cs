using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityModManagerNet;

namespace StutterFix
{
    // 다른 모드보다 이 모드 우선 (2026-12-22 사용자 결정).
    //   예전: 빠른 길이 건너뛰는 게임 함수에 다른 모드 훅이 하나라도 있으면 그 빠른 길을 통째로 껐다. Quartz 3 의 장식 변환 캐시 훅 하나 때문에
    //   TightLate(장식 위치)와 GPU 장식이 모든 판에서 꺼져 있었다(로그 "original loop retained", "다른 모드의 장식 처리와 겹침").
    //   지금: 빠른 길은 그대로 쓰고, 누가 어디를 고쳤는지 로그에 한 번만 남긴다. 그 함수에 건 다른 모드의 콜백은 빠른 길에서는 불리지 않는다.
    //   설정 PreferOurs 를 끄면 예전처럼 물러난다(다른 모드와 문제가 생겼을 때 가려 보는 용도).
    // 같은 일을 하는 다른 모드의 캐시는 옛 값으로 원래 함수를 건너뛰어 그림이 틀릴 수 있으므로, 정확히 그 훅만 메모리에서 쉬게 하고 이 모드를 끌 때 되돌린다.
    //   다른 모드의 설정 파일과 나머지 훅은 건드리지 않는다.
    internal static class Foreign
    {
        internal static bool PreferOurs = true;
        internal static long Kept;                       // 다른 모드 훅이 있었지만 계속 쓴 횟수(판정 단위)
        private static readonly HashSet<string> said = new HashSet<string>(StringComparer.Ordinal);
        internal static readonly List<string> Overrides = new List<string>();

        internal static bool Ours(string owner) => owner != null && owner.StartsWith("StutterFix", StringComparison.OrdinalIgnoreCase);

        // where 기능이 method 에 걸린 owner 의 훅 때문에 물러나야 하나
        internal static bool Yield(string where, MethodBase method, string owner)
        {
            if (!PreferOurs) return true;
            string key = where + "|" + (method == null ? "?" : method.DeclaringType?.Name + "." + method.Name) + "|" + owner;
            lock (said)
            {
                Kept++;
                if (!said.Add(key)) return false;
                Overrides.Add(key);
            }
            Lg.I("[다른 모드] 이 모드 우선: " + where + " 계속 씀 (" + owner + " 가 " + (method == null ? "?" : method.DeclaringType?.Name + "." + method.Name) + " 을 고침)");
            return false;
        }

        // method 에 다른 모드 훅이 있어 물러나야 하나. StutterFix 의 훅은 세지 않는다.
        internal static bool Blocks(string where, MethodBase method)
        {
            if (method == null) return false;
            var info = PatchInfoCache.Get(method);
            if (info == null) return false;
            // 훅 정보가 지난번과 같은 객체면 답도 같다(Owners 는 부를 때마다 목록을 새로 만든다. DD 색 효과에서 프레임당 17us)
            lock (clear)
            {
                if (!clear.TryGetValue(where, out var known)) clear[where] = known = new Dictionary<MethodBase, Patches>();
                if (PreferOurs && known.TryGetValue(method, out var last) && ReferenceEquals(last, info)) return false;
                foreach (var o in info.Owners) if (!Ours(o) && Yield(where, method, o)) return true;
                known[method] = info; return false;
            }
        }
        private static readonly Dictionary<string, Dictionary<MethodBase, Patches>> clear = new Dictionary<string, Dictionary<MethodBase, Patches>>(StringComparer.Ordinal);

        // ---- 같은 일을 하는 다른 모드 훅을 정확히 하나씩 쉬게 하기 ----
        private sealed class Rested { internal MethodBase Target; internal Patch Patch; internal bool Prefix; }
        private static readonly List<Rested> rested = new List<Rested>();
        private static MethodBase updatePosition;
        private static float next;
        private static bool failed;
        internal static int RestCount;

        // Quartz IdleDecoTransformPatches.UpdatePositionPatch: 입력이 지난번 원래 함수 때와 같으면 UpdatePosition 을 건너뛰는 캐시.
        //   TightLate 가 그 사이 위치를 썼으면 옛 입력과 우연히 같아도 다시 써야 하므로 둘을 같이 쓸 수 없다. TightLate 가 같은 일(같은 값 다시 계산)을 더 싸게 한다.
        private static bool Overlaps(Patch p)
        {
            var t = p.PatchMethod?.DeclaringType;
            return t != null && t.Name == "UpdatePositionPatch" && t.DeclaringType?.FullName == "Quartz.Features.Optimizer.IdleDecoTransformPatches";
        }

        // 곡 밖에서만 부른다(다시 감싸기 비용). 훅이 새로 걸렸을 때만 실제로 한다.
        internal static void Tick()
        {
            if (Hitch.Playing || UnityEngine.Time.realtimeSinceStartup < next) return;
            next = UnityEngine.Time.realtimeSinceStartup + 1f;
            RestOverlaps();
        }
        internal static void RestOverlaps()
        {
            if (!PreferOurs || failed) return;
            try
            {
                if (updatePosition == null) updatePosition = AccessTools.Method(typeof(scrDecoration), nameof(scrDecoration.UpdatePosition));
                var info = PatchInfoCache.Get(updatePosition);
                if (info == null) return;
                List<Rested> found = null;
                foreach (var p in info.Prefixes) if (!Ours(p.owner) && Overlaps(p)) (found ?? (found = new List<Rested>())).Add(new Rested { Target = updatePosition, Patch = p, Prefix = true });
                foreach (var p in info.Postfixes) if (!Ours(p.owner) && Overlaps(p)) (found ?? (found = new List<Rested>())).Add(new Rested { Target = updatePosition, Patch = p });
                if (found == null) return;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                foreach (var r in found)
                {
                    new Harmony(r.Patch.owner).Unpatch(r.Target, r.Patch.PatchMethod);
                    rested.RemoveAll(x => x.Target == r.Target && x.Prefix == r.Prefix && x.Patch.owner == r.Patch.owner);   // 모듈을 다시 불러오면 새 것으로
                    rested.Add(r); RestCount++;
                }
                Lg.I("[다른 모드] 이 모드 우선: Quartz 장식 변환 캐시 훅 " + found.Count + "개를 쉬게 함(이 모드의 장식 위치 빠른 길이 같은 일을 함, 이 모드를 끄면 되돌림) "
                    + ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1") + "ms");
            }
            catch (Exception ex) { failed = true; Lg.I("[다른 모드] 겹친 훅 쉬게 하기 실패: " + ex.Message); }
        }
        internal static void Set(bool prefer)
        {
            if (PreferOurs == prefer) return;
            PreferOurs = prefer;
            if (prefer) { failed = false; next = 0f; } else Restore();
            TightLate.Invalidate();
        }
        internal static void Restore()
        {
            foreach (var r in rested)
            {
                try
                {
                    if (!Harmony.HasAnyPatches(r.Patch.owner)) continue;   // 그 모드(기능)가 이미 꺼졌다
                    bool present = false; var info = Harmony.GetPatchInfo(r.Target);
                    if (info != null) foreach (var p in r.Prefix ? info.Prefixes : info.Postfixes) if (p.owner == r.Patch.owner && p.PatchMethod == r.Patch.PatchMethod) present = true;
                    if (present) continue;
                    var hm = new HarmonyMethod(r.Patch.PatchMethod) { priority = r.Patch.priority, before = r.Patch.before, after = r.Patch.after, debug = r.Patch.debug };
                    if (r.Prefix) new Harmony(r.Patch.owner).Hook(r.Target, prefix: hm); else new Harmony(r.Patch.owner).Hook(r.Target, postfix: hm);
                }
                catch (Exception ex) { Lg.I("[다른 모드] 쉬게 한 훅 되돌리기 실패: " + ex.Message); }
            }
            rested.Clear();
        }
        internal static void Uninstall() { Restore(); lock (said) { said.Clear(); Overrides.Clear(); } next = 0f; failed = false; }
    }
}
