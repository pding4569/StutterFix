using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;

namespace StutterFix
{
    // 타일을 차례로 도는 반복이 다음 16개 타일의 것을 만나기 전에 메모리로 불러 둔다 (2026-12-29).
    // 재생·정지 때 타일 전부(HELLO 14,720개)를 열 번 넘게 도는데, 타일 하나가 스크립트 → 엔진 쪽 오브젝트 → 그리기 → 재질 → 발광으로 이어져 있고
    // 전부 합치면 CPU 캐시보다 훨씬 커서 함수마다 메모리를 한 번씩 기다린다(값 하나 읽는 함수가 0.15~0.3us).
    // 16개를 나란히 한 단계씩 따라가면 그 기다림이 겹친다. 읽기만 하고 아무 값도 쓰지 않는다.
    internal static unsafe class TileAhead
    {
        internal static bool Enabled = true; internal static long Blocks;
        internal const int Place = 0, Paint = 1, Clean = 2, Prep = 3;
        private static int state; private static readonly int[][] ways = new int[4][]; private static readonly int[] last = { -1, -1, -1, -1 };
        private static AccessTools.FieldRef<List<scrFloor>, scrFloor[]> items;
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_walk(long* objects, int n, int* nodes, int count);

        private static int At(Type t, string name)
        {
            for (var b = t; b != null; b = b.BaseType) { var f = b.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); if (f != null) return UnsafeUtility.GetFieldOffset(f); }
            throw new MissingFieldException(t.Name + "." + name);
        }
        private static int End(Type t) { int e = 0; foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) e = Math.Max(e, UnsafeUtility.GetFieldOffset(f)); return e + 8; }
        // 한 단계: 앞 단계 번호(-1 이면 타일), 그 안의 자리, 부를 줄 수(-1 이면 처음부터 Line0 까지 모두), 줄 자리 넷
        private static int Node(List<int> way, int from, int offset, params int[] lines) { way.Add(from); way.Add(offset); way.Add(lines.Length); for (int i = 0; i < 4; i++) way.Add(i < lines.Length ? lines[i] : 0); return way.Count / 7 - 1; }
        private static int Whole(List<int> way, int size) { way.Add(-1); way.Add(0); way.Add(-1); way.Add(size); way.Add(0); way.Add(0); way.Add(0); return way.Count / 7 - 1; }
        private static bool Ready()
        {
            if (state != 0) return state > 0; state = -1; if (!SfNative.WalkReady || !EngineRead.Ok) return false;
            try
            {
                var fl = typeof(scrFloor); int size = End(fl), ptr = 0x10, go = 0x20, parts = 0x20;
                int self = At(fl, "thisTransform"), draw = At(fl, "floorRenderer"), rend = At(typeof(FloorRenderer), "renderer"), mat = At(typeof(FloorRenderer), "material"), glow = At(fl, "topGlow"), track = At(fl, "changeTrack"), plus = At(fl, "plusEffects");
                Func<int, List<int>> make = kind =>
                {
                    var w = new List<int>(); int f = Whole(w, size);
                    if (kind != Paint)
                    {
                        int n = Node(w, f, ptr, 0); int g = Node(w, n, go, 0, 0x40); Node(w, g, parts, 0);
                        int t = Node(w, f, self, ptr); if (kind != Clean) Node(w, t, ptr, 0x20);
                    }
                    if (kind == Clean) Node(w, f, plus, ptr);
                    if (kind == Prep) { int c = Node(w, f, track, 0, 0x40); Node(w, c, ptr, 0x20); Node(w, f, plus, ptr); }
                    if (kind != Clean)
                    {
                        int d = Node(w, f, draw, 0, 0x40); int m = Node(w, d, mat, ptr); Node(w, m, ptr, 0, 0xC0);
                        if (kind == Place) { int r = Node(w, d, rend, ptr); Node(w, r, ptr, 0, 0x140, 0x1B4); }
                    }
                    if (kind == Place || kind == Paint) { int o = Node(w, f, glow, ptr); int s = Node(w, o, ptr, 0, 0x140, 0x1B4, 0x1E8); if (kind == Place) Node(w, s, go, 0, 0x40); }
                    return w;
                };
                for (int k = 0; k < 4; k++) ways[k] = make(k).ToArray();
                items = AccessTools.FieldRefAccess<List<scrFloor>, scrFloor[]>("_items"); state = 1;
            }
            catch (Exception e) { Lg.I("[타일 앞당겨 부르기] 안 씀: " + e.Message); }
            return state > 0;
        }
        // i 번째 타일을 다루려는 참이다. 16개마다 한 번, 다음 16개를 부른다
        internal static void Near(int way, int i) { int b = i >> 4; if (b == last[way]) return; last[way] = b; if (Enabled) Go(way, b + 1); }
        internal static void Near(int way, scrFloor f) { Near(way, f.seqID); }
        private static void Go(int way, int block)
        {
            if (!Ready()) return; var lm = ADOBase.lm; var l = (object)lm == null ? null : lm.listFloors; if (l == null) return;
            int from = block << 4, n = Math.Min(16, l.Count - from); if (n <= 0) return; Blocks++;
            fixed (int* w = ways[way]) sf_walk((long*)(TileRest.Address(items(l)) + 0x20) + from, n, w, ways[way].Length / 7);
        }
        internal static string State() { return "켬 " + Enabled + " 준비 " + state + " 부른 묶음 " + Blocks; }
    }
}
