using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;

namespace StutterFix
{
    // 게임에 들어 있는 Harmony(MonoMod)의 버그 막기: 패치한 함수의 점프 주소를 담는 4KB 페이지가 비면 정리 목록(pagesToClean)에 넣는데,
    // 다시 쓰였다가 또 비면 같은 페이지가 두 번 들어간다. GC 뒤 정리(DoCleanup)가 첫 번째로 해제한 자리에 새 페이지가 잡히면
    // 두 번째가 그 살아 있는 페이지를 해제해, 패치된 함수가 주소 0 으로 점프하고 게임이 꺼진다.
    // 2026-12-19 모드를 껐다 켤 때 Texture2D.Apply 에서 한 번 꺼짐. 실제 0Harmony.dll 의 할당기로 게임 없이 재현(3번 모두 40바퀴 안),
    // 정리를 막으면 2만 바퀴 0건.
    // 막는 법: 정리 예약 표시(registeredForCleanup)를 "이미 예약됨"으로 둬서 새 예약이 안 되게 한다. 빈 페이지는 할당 목록에 남아 다시 쓰인다.
    // 모드를 꺼도 되돌리지 않는다: 되돌리면 목록에 이미 두 번 든 페이지가 처리되고, 남겨 두면 빈 4KB 페이지 몇 개가 남을 뿐이다.
    internal static class HarmonyPageGuard
    {
        private const int Held = 2;   // MonoMod 은 0(없음)/1(예약됨)만 쓴다. 2 = 우리가 막아 둠
        private static object allocator;
        private static AccessTools.FieldRef<object, int> flag;
        private static bool failed;

        // 패치를 많이 걸거나 풀기 전에, 그리고 매 프레임(정수 하나 읽기) 부른다.
        // 막기 전에 이미 예약돼 있던 정리(값 1)는 한 번 돌고 0 으로 돌려놓으므로 그때 다시 막는다.
        internal static void Hold()
        {
            if (failed) return;
            if (flag == null && !Find()) return;
            ref int f = ref flag(allocator);
            if (f != Held) Interlocked.Exchange(ref f, Held);
        }

        private static bool Find()
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var triple = typeof(Harmony).Assembly.GetType("MonoMod.Core.Platforms.PlatformTriple")?.GetProperty("Current", all)?.GetValue(null, null);
                var system = triple?.GetType().GetProperty("System", all)?.GetValue(triple, null);
                var found = system?.GetType().GetProperty("MemoryAllocator", all)?.GetValue(system, null);
                FieldInfo field = null;
                for (var t = found?.GetType(); t != null && field == null; t = t.BaseType) field = t.GetField("registeredForCleanup", all | BindingFlags.DeclaredOnly);
                if (field == null || field.FieldType != typeof(int)) { failed = true; Lg.I("[Harmony 보호] 이 Harmony 판에는 해당 정리가 없어 쉼"); return false; }
                flag = AccessTools.FieldRefAccess<object, int>(field);
                allocator = found;
                Lg.I("[Harmony 보호] 점프 주소 페이지 정리 막음 (처음 값 " + flag(found) + ")");
                return true;
            }
            catch (Exception ex) { failed = true; flag = null; Lg.I("[Harmony 보호] 쉼: " + ex.Message); return false; }
        }

#if AUTOTEST
        internal static string State()
        {
            if (flag == null) return "안 걸림";
            for (var t = allocator.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField("pagesToClean", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); if (f == null) continue;
                int n = 0; var seen = new System.Collections.Generic.HashSet<object>();
                foreach (var p in (System.Collections.IEnumerable)f.GetValue(allocator)) { n++; seen.Add(p); }
                return "표시 " + flag(allocator) + ", 정리 목록 " + n + "개 중 겹침 " + (n - seen.Count) + ", " + Pages(t);
            }
            return "목록 없음";
        }

        // 잡아 둔 칸(4KB)마다 주소와 남은 자리, 그리고 패치된 함수 수
        private static string Pages(Type t)
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var pages = (Array)t.GetField("allocationList", all).GetValue(allocator); int count = (int)t.GetField("pageCount", all).GetValue(allocator);
            long used = 0; int one = 0; var sb = new System.Text.StringBuilder();
            for (int i = 0; i < count; i++)
            {
                var p = pages.GetValue(i); var pt = p.GetType(); long free = 0;
                for (var m = pt.GetField("freeList", all).GetValue(p); m != null; m = m.GetType().GetField("NextFree").GetValue(m)) free += (uint)m.GetType().GetField("Size").GetValue(m);
                long u = 4096 - free; used += u; if (u == 8) one++;
                if (i < 6 || i > count - 7) sb.Append(' ').Append(((IntPtr)pt.GetProperty("BaseAddr", all).GetValue(p, null)).ToInt64().ToString("X")).Append(':').Append(u).Append((bool)pt.GetProperty("IsExecutable", all).GetValue(p, null) ? "x" : "");
            }
            int methods = 0, patches = 0, multi = 0;
            foreach (var mb in Harmony.GetAllPatchedMethods()) { methods++; var info = PatchInfoCache.Get(mb); if (info == null) continue; int c = info.Prefixes.Count + info.Postfixes.Count + info.Transpilers.Count + info.Finalizers.Count; patches += c; if (c > 1) multi += c - 1; }
            return "칸 " + count + "개, 쓴 " + used + "바이트, 8바이트만 쓴 칸 " + one + "개, 패치된 함수 " + methods + "개·패치 " + patches + "개(같은 함수에 겹친 것 " + multi + "), 주소" + sb;
        }
#endif
    }
}
