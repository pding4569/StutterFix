using System;

namespace StutterFix
{
    // Unity와 독립적으로 확인하는 원래 투명 그리기 순서와 구간 경계.
    internal static class TrackFloorBatchPolicy
    {
        internal static int Compare(int layerA, int orderA, int shaderA, int materialA, int layerB, int orderB, int shaderB, int materialB)
        {
            int c = layerA.CompareTo(layerB);
            if (c == 0) c = orderA.CompareTo(orderB);
            if (c == 0) c = shaderA.CompareTo(shaderB);
            if (c == 0) c = materialA.CompareTo(materialB);
            return c;
        }
        internal static int End(int count, int start, int maxDraws, Func<int, int> layer, Func<int, int> order)
        {
            int end = Math.Min(start + maxDraws, count);
            while (end < count && layer(end) == layer(end - 1) && order(end) == order(end - 1)) end++;
            return end;
        }
    }
}
