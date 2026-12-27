using System;
using System.Collections.Generic;
using HarmonyLib;

namespace StutterFix
{
    // 진행 중 목록에서 끝난 것을 뺀다. 순서는 그대로. 앞에 빈칸이 하나만 생겨도 뒤의 수천 개를 하나씩 다시 쓰던 것(칸마다 GC 쓰기 표시)을 남길 구간째 옮긴다.
    // keep: 남긴다. drop: 뺄 때 부른다(목록은 건드리지 않아야 한다).
    internal static class ListPack<T> where T : class
    {
        private const int Short = 8; private static readonly AccessTools.FieldRef<List<T>, T[]> items = AccessTools.FieldRefAccess<List<T>, T[]>("_items");
        internal static T[] Items(List<T> list) { return items(list); }
        internal static int Move(T[] a, int from, int end, int to)
        {
            int n = end - from; if (n <= 0) return to; if (from != to) { if (n < Short) for (int i = 0; i < n; i++) a[to + i] = a[from + i]; else Array.Copy(a, from, a, to, n); } return to + n;
        }
    }
}
