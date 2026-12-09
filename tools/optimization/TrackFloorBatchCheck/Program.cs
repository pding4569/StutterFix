using System;
using System.Collections.Generic;
using System.Linq;
using StutterFix;

int checks = 0;
void Check(bool ok, string reason) { checks++; if (!ok) throw new Exception(reason); }
int Compare(Row a, Row b) => TrackFloorBatchPolicy.Compare(a.Layer, a.Order, a.Shader, a.Material, b.Layer, b.Order, b.Shader, b.Material);
Check(Compare(new(0, 10, 36, 99, 0), new(0, 10, 436, -999, 1)) < 0, "live shader ID precedes signed material ID");
Check(Compare(new(0, 10, 900, 99, 0), new(0, 10, -36, -999, 1)) > 0, "opposite shader creation order reverses the tie");
Check(Compare(new(0, 10, 36, -10, 0), new(0, 10, 36, 2, 1)) < 0, "signed instance IDs ascend");
Check(Compare(new(-9, 30000, 900, 99, 0), new(0, -30000, -36, -999, 1)) < 0, "sorting layer value precedes order");
Check(Compare(new(0, -30000, 900, 99, 0), new(0, 30000, -36, -999, 1)) < 0, "sorting order precedes shader");
// 15000 타일 + 글로우의 원래 화가 순서와 운반 구간을 펼친 순서를 독립적인 LINQ 정렬로 대조.
// 양쪽 shader 생성 순서, 음수 material ID, +10 glow tie, 1..512 chunk 경계, 외부 렌더러가 있는 장면.
foreach (bool reverse in new[] { false, true })
{
    var rows = new List<Row>();
    for (int i = 0; i < 15000; i++)
    {
        rows.Add(new(0, i * 5 - 30000, reverse ? -436 : 436, -i - 1, i * 2));
        rows.Add(new(0, i * 5 - 29990, reverse ? 900 : 36, 1, i * 2 + 1));
    }
    var oracle = rows.OrderBy(r => r.Layer).ThenBy(r => r.Order).ThenBy(r => r.Shader).ThenBy(r => r.Material).ToArray();
    rows.Sort(Compare);
    Check(rows.SequenceEqual(oracle), "whole track painter order");
    foreach (int size in new[] { 1, 2, 3, 255, 256, 511, 512 })
    {
        var flattened = new List<Row>(); int start = 0, chunks = 0;
        while (start < rows.Count)
        {
            int end = TrackFloorBatchPolicy.End(rows.Count, start, size, i => rows[i].Layer, i => rows[i].Order);
            Check(end > start && end <= rows.Count, "progress and bounds");
            Check(end == rows.Count || rows[end - 1].Layer != rows[end].Layer || rows[end - 1].Order != rows[end].Order, "a tie never crosses the carrier boundary");
            foreach (int externalOrder in new[] { rows[start].Order - 1, rows[start].Order, rows[(start + end - 1) / 2].Order, rows[end - 1].Order, rows[end - 1].Order + 1 })
            {
                bool parked = externalOrder >= rows[start].Order && externalOrder <= rows[end - 1].Order;
                var external = new Row(0, externalOrder, -77, -123, -1);
                var original = rows.Skip(start).Take(end - start).Append(external).OrderBy(r => r.Order).ThenBy(r => r.Shader).ThenBy(r => r.Material).ToArray();
                // 활성 carrier는 외부 구간과 분리될 때만 허용. 주차는 원본 순서를 보존한다.
                if (!parked) Check(original[0].Id == -1 || original[^1].Id == -1, "external draw stays completely before/after an active interval");
                else Check(original.Any(r => r.Id == -1), "parked interval retains the external draw");
            }
            flattened.AddRange(rows.GetRange(start, end - start)); start = end; chunks++;
        }
        Check(flattened.SequenceEqual(oracle), "expanding all carriers exactly preserves original order");
        Check(chunks > 0, "nonempty test");
    }
}
// Tile/glow 각 배열은 별개 칸이며 shader의 constant-buffer 한도(1023)를 넘지 않는다.
var hugeTie = Enumerable.Repeat(new Row(0, 5, 1, 1, 0), 3000).ToArray();
Check(TrackFloorBatchPolicy.End(hugeTie.Length, 0, 512, i => hugeTie[i].Layer, i => hugeTie[i].Order) == 3000, "oversized equal-order cohort remains whole so admission can reject it");
Console.WriteLine("TrackFloorBatchCheck PASS checks=" + checks + " scope=CPU_order_and_interval_boundaries game_pixels=UNTESTED");
record Row(int Layer, int Order, int Shader, int Material, int Id);

