#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // (자동 시험) GPU 장식 준비 결과의 지문. 준비 코드를 고치기 전·후 DLL 에서 같은 맵을 열고 줄을 비교한다(prepdigest). 실행마다 바뀌는 객체 번호는 넣지 않는다.
    internal static partial class DecoBake
    {
        private struct Fnv
        {
            internal ulong H; internal long N;
            internal void B(byte[] v) { if (H == 0) H = 14695981039346656037UL; foreach (byte b in v) H = (H ^ b) * 1099511628211UL; N += v.Length; }
            internal void I(long v) => B(BitConverter.GetBytes(v));
            internal void F(float v) => B(BitConverter.GetBytes(v));
            internal void D(double v) => B(BitConverter.GetBytes(v));
            internal void S(string v) { I(v == null ? -1 : v.Length); if (v != null) B(Encoding.UTF8.GetBytes(v)); }
            internal void Fs(float[] v) { I(v == null ? -1 : v.Length); if (v != null) foreach (float x in v) F(x); }
            internal void Is(int[] v) { I(v == null ? -1 : v.Length); if (v != null) foreach (int x in v) I(x); }
            public override string ToString() => H.ToString("x16") + "/" + N;
        }
        internal static void PrepDigestReport()
        {
            var o = new SortedDictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var h = new Fnv();
                if (baselineDecorations != null) foreach (var d in baselineDecorations) { h.Fs(d.Initial); h.F(d.OriginalX); h.F(d.OriginalY); h.F(d.GlobalX); h.F(d.GlobalY); h.F(d.ScaleUnitsX); h.F(d.ScaleUnitsY); foreach (var r in d.Reasons) h.S(r); }
                o["수집.장식"] = h.ToString(); h = new Fnv();
                if (baselineEvents != null) foreach (var e in baselineEvents)
                { h.D(e.T0); h.D(e.StartTime); h.D(e.StartEffectOffset); h.F(e.AngleOffset); h.F(e.Duration); h.F(e.Over); h.F(e.Period); h.I(e.Ease); h.I((e.RelativePosition ? 1 : 0) | (e.ResetGlobalOrigin ? 2 : 0)); h.Is(e.Targets); h.Fs(e.Values); foreach (var r in e.Reasons) h.S(r); }
                o["수집.이벤트"] = h.ToString(); h = new Fnv(); h.Is(baselineVisualFlags); if (baselineImageSelectors != null) foreach (var s in baselineImageSelectors) h.S(s); o["수집.그림"] = h.ToString();
                h = new Fnv(); foreach (var kv in g1DepthSets.Select(k => (Array.IndexOf(baselineObjects ?? new scrDecoration[0], k.Key), k.Value)).OrderBy(k => k.Item1)) { h.I(kv.Item1); h.Is(kv.Value.OrderBy(x => x).ToArray()); }
                foreach (var kv in g1EventDepths.Select(k => (Array.IndexOf(baselineObjects ?? new scrDecoration[0], k.Key), k.Value)).OrderBy(k => k.Item1)) { h.I(kv.Item1); h.Is(kv.Value.OrderBy(x => x).ToArray()); } o["수집.깊이"] = h.ToString();
                h = new Fnv(); if (table != null) { foreach (var t in table.Tracks) { h.I(t.Length); foreach (var s in t) { h.D(s.T0); h.F(s.Duration); h.F(s.Start); h.F(s.End); h.F(s.Target); h.F(s.Over); h.F(s.Period); h.I(s.Ease); h.I((s.Replacement ? 1 : 0) | (s.IsScale ? 2 : 0)); } } foreach (bool b in table.Replaced) h.I(b ? 1 : 0); foreach (var d in table.Decorations) foreach (var r in d.Reasons) h.S(r); }
                o["표"] = h.ToString();
                h = new Fnv(); foreach (var kv in gpuTrimBounds.Select(k => k.Value).OrderBy(v => v.x).ThenBy(v => v.y).ThenBy(v => v.z).ThenBy(v => v.w)) { h.F(kv.x); h.F(kv.y); h.F(kv.z); h.F(kv.w); } o["여백"] = gpuTrimBounds.Count + "장 " + h;
                if (gpuLiveSlices.Count > 0)
                {
                    var sl = gpuLiveSlices[0]; h = new Fnv(); h.Is(sl.MasterItems);
                    foreach (var i in sl.Data.Items)
                    {
                        h.I(i.Index); h.I(i.Layer); h.I(i.Order); h.I(i.Flags); h.S(i.Placement); h.Fs(i.Initial); h.Fs(i.Constants); h.Fs(i.Shape); h.Fs(i.OffsetBasis); h.Fs(i.Corners); h.Fs(i.UV); h.Is(i.Triangles);
                        h.F(i.RepeatX); h.F(i.RepeatY); h.I(i.BlendMode); h.I((i.WrapU ? 1 : 0) | (i.WrapV ? 2 : 0)); foreach (var t in i.Tracks) h.I(t.Length);
                        foreach (var a in i.Anchors) { h.I(a.Valid ? 1 : 0); h.I(a.Clock); h.F(a.Segment.Start); h.F(a.Segment.End); h.F(a.Segment.Target); h.F(a.Segment.Duration); h.I(a.Segment.Ease); h.I(a.Segment.IsScale ? 1 : 0); }
                    }
                    o["항목"] = sl.Data.Items.Length + "개 " + h;
                    foreach (var f in typeof(GpuDecoGpu).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                        if (typeof(ComputeBuffer).IsAssignableFrom(f.FieldType) && f.GetValue(sl.Gpu) is ComputeBuffer cb) o["GPU." + f.Name] = Buf(cb);
                    if (sl.Gpu.Mesh) { var idx = sl.Gpu.Mesh.GetIndexBuffer(); if (idx != null) { var raw = new byte[idx.count * idx.stride]; idx.GetData(raw); h = new Fnv(); h.B(raw); o["GPU.색인"] = h.ToString(); idx.Dispose(); } }
                }
                foreach (var f in typeof(DecoBake).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                {
                    if (!(f.Name.StartsWith("gpuCollapse", StringComparison.Ordinal) || f.Name.StartsWith("gpuMaster", StringComparison.Ordinal) || f.Name.StartsWith("gpuShape", StringComparison.Ordinal) || f.Name.StartsWith("gpuImage", StringComparison.Ordinal))) continue;
                    object v = f.GetValue(null); if (v == null) continue; h = new Fnv();
                    if (v is ComputeBuffer cb) { o["통합." + f.Name] = Buf(cb); continue; }
                    if (v is bool[] bs) { foreach (bool b in bs) h.I(b ? 1 : 0); }
                    else if (v is int[] ns) h.Is(ns); else if (v is uint[] us) { foreach (uint u in us) h.I(u); } else if (v is float[] fs) h.Fs(fs);
                    else if (v is Vector4[] vs) { foreach (var x in vs) { h.F(x.x); h.F(x.y); h.F(x.z); h.F(x.w); } }
                    else if (v is int || v is bool || v is float || v is long) { o["통합." + f.Name] = v.ToString(); continue; }
                    else if (v is System.Collections.ICollection c) { o["통합." + f.Name] = c.Count + "개"; continue; }
                    else continue;
                    o["통합." + f.Name] = h.ToString();
                }
                // 장벽(통합이 넘지 못하는 다른 렌더러)의 종류별 수: 개수가 다르면 무엇이 더 들어갔는지 바로 보이게
                var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
                foreach (var row in gpuCollapseBarriers) { string k = row.R ? row.R.GetType().Name + ":" + row.R.name + "@" + (row.M ? row.M.shader.name + "/" + row.M.renderQueue : "-") : "없어짐"; kinds.TryGetValue(k, out int c); kinds[k] = c + 1; }
                foreach (var k in kinds) o["장벽." + k.Key] = k.Value.ToString();
            }
            catch (Exception ex) { o["실패"] = ex.ToString(); }
            foreach (var kv in o) Lg.I("[지문] " + kv.Key + " = " + kv.Value);
        }
        private static string Buf(ComputeBuffer cb)
        {
            try { var raw = new byte[cb.count * cb.stride]; cb.GetData(raw); var h = new Fnv(); h.B(raw); return h.ToString(); } catch (Exception ex) { return "읽기 실패 " + ex.GetType().Name; }
        }
    }
}
#endif
