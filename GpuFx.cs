#if DEV || AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using LiveChannel = StutterFix.GpuDecoGpu.LiveChannel;
using Anchor = StutterFix.GpuDecoGpu.Anchor;

namespace StutterFix
{
    // 장식 이동 효과가 시작할 때 GPU 가 그리는 장식들의 칸(채널·앵커·변경 표시)을 네이티브가 한 번에 쓴다 (gpufx.cpp).
    // 원래: 장식마다 사전에서 번호를 찾고 여러 배열을 오가며 하나씩 쓴다. 시간 대부분이 메모리를 기다리는 시간이다
    // (Arche 219.6초: 효과 하나가 장식 14,269개 11.4ms, 바로 다음 효과가 8,691개 6.9ms -> 25ms, 16ms 프레임).
    // 값·순서·변경 표시는 ApplyGpuLiveEffectToTarget 과 같다. 맡지 않는 것: 이미지·보이기·깊이를 바꾸는 효과, 크기·시차 배율, 지금 자리 기준 이동,
    // 화면 기준으로 되돌리기. 효과의 첫 장식은 언제나 원래 길로 간다(효과 읽기와 준비, 예외 처리가 거기 있다).
    internal static unsafe partial class DecoBake
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_fx_map(long* decos, int n);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_fx_set(FxCall* f);
        [StructLayout(LayoutKind.Sequential)]
        internal struct FxSlice { internal int* Item; internal LiveChannel* Channels; internal Anchor* Anchors; internal byte* Dirty; internal int* First, End; internal byte* Alpha; internal int* Pending; internal int Blocks, Alphas, Count, Min, Max, Track; }
        [StructLayout(LayoutKind.Sequential)]
        private struct FxCall
        {
            internal long* Items; internal byte* Fallback; internal LiveChannel* Master; internal Anchor* Anchor; internal int* Source, Old, Found; internal long* Order, Engine; internal byte* Observed; internal FxSlice* Slice; internal long Next;
            internal int From, To, Start, Channels, Slices, Fallbacks, Masters, Slot, Moved, Stamps, Orders; internal float Duration, Over, Period; internal uint Ease;
            internal fixed int C[16]; internal fixed float Raw[16]; internal fixed int Stamp[16], StampOrder[16];
        }
        internal static bool GpuFx = true, GpuFxSkip = true; internal static string GpuFxWhy = "";
        internal static long GpuFxCalls, GpuFxTargets, GpuFxMoved;
        private static int[][] fxMapOf; private static int[][] fxItem = Array.Empty<int[]>(), fxPending = Array.Empty<int[]>(); private static FxSlice[] fxSlices = new FxSlice[4]; private static int[] fxOld = Array.Empty<int>(), fxFound = Array.Empty<int>();
        private static int fxStart = -1; private static AccessTools.FieldRef<List<scrDecoration>, scrDecoration[]> fxItems;
        private static void* Data(Array a) { return a == null || a.Length == 0 ? null : (void*)(TileRest.Address(a) + 0x20); }   // Mono 의 GC 는 객체를 옮기지 않는다

        // 맡은 장식이 정해진 뒤(곡 준비) 한 번. 준비가 바뀌면 배열 자체가 새로 생기므로 그것으로 알아본다.
        internal static void GpuFxPrepare()
        {
            if (!GpuFx || ReferenceEquals(fxMapOf, gpuLiveMasterToSliceItem)) return; fxMapOf = null;
            try
            {
                if (!SfNative.Ready || !SfNative.FxReady) { GpuFxWhy = "네이티브 없음"; return; }
                if (sizeof(FxSlice) != 88 || sizeof(FxCall) != 416 || sizeof(LiveChannel) != 16 || sizeof(Anchor) != 48) throw new InvalidOperationException("자료 크기");
                if (fxStart < 0)
                {
                    var at = AccessTools.Field(typeof(scrDecoration), "startPos"); if (at == null || at.FieldType != typeof(Vector2)) throw new MissingFieldException("startPos");
                    fxItems = AccessTools.FieldRefAccess<List<scrDecoration>, scrDecoration[]>("_items"); fxStart = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(at);
                }
                int n = gpuLiveMasterToSliceItem.Length; if (n == 0 || gpuLiveMasterByDeco.Count != n) return;
                var who = new scrDecoration[n]; foreach (var kv in gpuLiveMasterByDeco) who[kv.Value] = kv.Key;
                int code = sf_fx_map((long*)Data(who), n); if (code != 0) throw new InvalidOperationException("표 " + code);
                int slices = gpuLiveSlices.Count; fxItem = new int[slices][]; fxPending = new int[slices][]; if (fxSlices.Length < slices) fxSlices = new FxSlice[slices];
                for (int s = 0; s < slices; s++) { var of = fxItem[s] = new int[n]; for (int m = 0; m < n; m++) of[m] = gpuLiveMasterToSliceItem[m][s]; fxPending[s] = new int[gpuLiveSlices[s].Channels.Length / 16]; }
                if (fxFound.Length < n) { fxFound = new int[n]; fxOld = new int[n * 6]; }
                fxMapOf = gpuLiveMasterToSliceItem;
            }
            catch (Exception ex) { GpuFxWhy = ex.Message; GpuFx = false; Lg.I("[GPU 장식] 효과 한 번에 쓰기: 원래 방식으로 둡니다: " + ex.Message); }
        }

        // targets[from] 부터 이어서 처리한 개수. 0 이면 원래 길로.
        internal static int GpuFxRun(ffxMoveDecorationsPlus fx, List<scrDecoration> targets, int from, int keys)
        {
            if (!GpuFx || !gpuLiveActive || !gpuCurrentFxParsed || !ReferenceEquals(fx, gpuCurrentFx) || !gpuEffectCache || !gpuEffectBatch || GpuRecoveryTesting || DecoEngine.Enabled
                || targets.Count - from < 8 || fx.visibleUsed || fx.depthUsed && DrawCollapsePolicy.DepthInstances || !ReferenceEquals(fxMapOf, gpuLiveMasterToSliceItem) || gpuLiveSlices.Count != fxItem.Length) return 0;
#if AUTOTEST
            if (gpuEffectCheck || dupCheck) return 0;
#endif
            var e = gpuCurrentEvent; if (e.ResetGlobalOrigin || gpuEffectChannelCount == 0) return 0; var src = e.Duration > 0f ? gpuCurrentAnimSource : null;
            FxCall f = default; f.Channels = gpuEffectChannelCount;
            for (int i = 0; i < gpuEffectChannelCount; i++) { int c = gpuEffectChannels[i]; if (c == 5 || c == 6 || c == 12 || c == 13 || c < 2 && e.RelativePosition) return 0; f.C[i] = c; f.Raw[i] = e.Values[c]; }
            int left = targets.Count - from; if (fxFound.Length < left) fxFound = new int[left * 2]; if (fxOld.Length < left * f.Channels) fxOld = new int[left * f.Channels * 2];
            f.Items = (long*)Data(fxItems(targets)); f.Fallback = (byte*)Data(gpuLiveCpuFallback); f.Fallbacks = gpuLiveCpuFallback.Length; f.Masters = fxMapOf.Length; f.From = from; f.To = targets.Count; f.Start = fxStart; f.Slot = -1;
            f.Old = (int*)Data(fxOld); f.Found = (int*)Data(fxFound); f.Slices = fxItem.Length;
            if (src != null)
            {
                f.Slot = src.Slot; f.Duration = src.Dur; f.Over = src.Over; f.Period = src.Period; f.Ease = (uint)src.Ease;
                foreach (int c in gpuRecFirstChannels)
                {
                    if (float.IsNaN(e.Values[c])) continue; int n = c == 7 ? 4 : c == 12 ? 2 : 1;
                    for (int k = c; k < c + n; k++) { f.Stamp[f.Stamps] = k; f.StampOrder[f.Stamps++] = f.Orders; } f.Orders++;
                }
            }
            f.Next = DecoAnim.GpuCreationOrder;
#if AUTOTEST
            if (GpuFxVerify && (left >= 256 || (++fxSeen & 15) == 0)) return FxVerify(fx, targets, f, keys);
#endif
            int done; f.Master = (LiveChannel*)Data(gpuMasterChannels); f.Anchor = (Anchor*)Data(gpuMasterAnchors); f.Source = (int*)Data(gpuMasterSlotSource); f.Order = (long*)Data(gpuMasterRecOrder); f.Engine = (long*)Data(gpuMasterEngineOrder); f.Observed = (byte*)Data(gpuMasterOrderObserved);
            for (int s = 0; s < fxItem.Length; s++) { gpuLiveSlices[s].FxView(ref fxSlices[s]); if (fxSlices[s].Track != 0 && GpuFxSkip && gpuLiveSlices[s].FxCanSkip) fxSlices[s].Track = 2; fxSlices[s].Item = (int*)Data(fxItem[s]); fxSlices[s].Pending = (int*)Data(fxPending[s]); }
            fixed (FxSlice* v = fxSlices) { f.Slice = v; done = sf_fx_set(&f); }
            if (done <= 0) return 0;
            for (int s = 0; s < fxItem.Length; s++) gpuLiveSlices[s].FxDone(fxSlices[s], fxPending[s]);
            GpuFxCalls++; GpuFxTargets += done; GpuFxMoved += f.Moved;
            // 원본 시계가 가진 칸 목록: 원래와 같은 순서로 빼고 넣는다
            if (src != null)
            {
                DecoAnim.GpuCreationOrder = f.Next;
                for (int t = 0, k = 0; t < done; t++) for (int i = 0; i < f.Channels; i++, k++) { int slot = fxFound[t] * 16 + f.C[i], old = fxOld[k]; if (old >= 0) gpuSourcePool[old].MasterSlots.Remove(slot); src.MasterSlots.Add(slot); }
            }
            else if (f.Moved > 0)
                for (int t = 0, k = 0; t < done; t++) for (int i = 0; i < f.Channels; i++, k++) { int old = fxOld[k]; if (old >= 0) gpuSourcePool[old].MasterSlots.Remove(fxFound[t] * 16 + f.C[i]); }
#if AUTOTEST
            gpuLiveSkippedRecs += (long)keys * done; if (GpuFxSettle) FxSettle(ref f, done);
#endif
            return done;
        }

#if AUTOTEST
        // 대조: 네이티브는 배열의 복제본에 쓰고, 진짜 배열은 원래 C# 길로 쓴 뒤 배열 전체를 비트로 비교한다.
        // 건너뛴 장식: 보임 상태를 다시 적용해도 달라질 것이 없는가
        internal static bool GpuFxSettle; private static long fxSettled, fxUnsettled; private static string fxUnsettledWhy = "";
        private static void FxSettle(ref FxCall f, int done)
        {
            bool alpha = false; for (int i = 0; i < f.Channels; i++) alpha |= f.C[i] == 10 || f.C[i] == 11; if (!alpha) return;
            for (int t = 0; t < done; t++) for (int s = 0; s < fxItem.Length; s++)
            {
                int item = fxItem[s][fxFound[t]]; if (item < 0 || gpuLiveSlices[s].FxPending(item)) continue; fxSettled++; string why = gpuLiveSlices[s].FxUnsettled(item);
                if (why != null) { fxUnsettled++; if (fxUnsettledWhy.Length < 200) fxUnsettledWhy += " [" + why + " " + item + "]"; }
            }
        }
        internal static bool GpuFxVerify; private static long fxSeen, fxBig, fxChecks, fxCheckTargets, fxCheckMoved, fxBad; private static string fxFirst = "";
        private static LiveChannel[] vMaster; private static Anchor[] vAnchor; private static int[] vSource, vBefore; private static long[] vOrder, vEngine; private static bool[] vSeen; private static GpuLiveSlice[] vSlices; private static int[][] vOf;
        private static void Copy<T>(T[] from, ref T[] to) { if (to == null || to.Length != from.Length) to = new T[from.Length]; Array.Copy(from, to, from.Length); }
        private static int FxVerify(ffxMoveDecorationsPlus fx, List<scrDecoration> targets, FxCall f, int keys)
        {
            Copy(gpuMasterChannels, ref vMaster); Copy(gpuMasterAnchors, ref vAnchor); Copy(gpuMasterSlotSource, ref vSource); Copy(gpuMasterSlotSource, ref vBefore); Copy(gpuMasterRecOrder, ref vOrder); Copy(gpuMasterEngineOrder, ref vEngine); Copy(gpuMasterOrderObserved, ref vSeen);
            if (!ReferenceEquals(vOf, fxMapOf)) { vOf = fxMapOf; vSlices = new GpuLiveSlice[fxItem.Length]; for (int s = 0; s < vSlices.Length; s++) vSlices[s] = gpuLiveSlices[s].EffectWholeClone(); } else for (int s = 0; s < vSlices.Length; s++) vSlices[s].EffectWholeLoad(gpuLiveSlices[s]);
            var master = vMaster; var anchor = vAnchor; var source = vSource; var before = vBefore; var order = vOrder; var engine = vEngine; var seen = vSeen; var slices = vSlices;
            f.Master = (LiveChannel*)Data(master); f.Anchor = (Anchor*)Data(anchor); f.Source = (int*)Data(source); f.Order = (long*)Data(order); f.Engine = (long*)Data(engine); f.Observed = (byte*)Data(seen); int done;
            for (int s = 0; s < slices.Length; s++) { slices[s].FxView(ref fxSlices[s]); if (gpuLiveSlices[s].FxNoAnchors) fxSlices[s].Anchors = null; fxSlices[s].Item = (int*)Data(fxItem[s]); fxSlices[s].Pending = (int*)Data(fxPending[s]); }
            fixed (FxSlice* v = fxSlices) { f.Slice = v; done = sf_fx_set(&f); }
            for (int s = 0; s < slices.Length; s++) slices[s].FxDone(fxSlices[s], fxPending[s]);
            int took = 0; for (; took < done; took++) if (!GpuLiveSkip(fx, targets[f.From + took], keys)) break;
            string bad = took != done ? "개수 " + took + "/" + done : !EffectBits(master, gpuMasterChannels) ? "채널" : !EffectBits(anchor, gpuMasterAnchors) ? "앵커" : !EffectBits(source, gpuMasterSlotSource) ? "원본" : !EffectBits(order, gpuMasterRecOrder) ? "순서"
                : !EffectBits(engine, gpuMasterEngineOrder) ? "엔진 순서" : !EffectBits(seen, gpuMasterOrderObserved) ? "본 표시" : f.Slot >= 0 && DecoAnim.GpuCreationOrder != f.Next ? "순서 번호" : null;
            for (int s = 0; s < slices.Length && bad == null; s++) if (!gpuLiveSlices[s].EffectWholeEquals(slices[s])) bad = "구간 " + s;
            var twice = new HashSet<int>(); for (int t = 0, k = 0; t < done && bad == null; t++) for (int i = 0; i < f.Channels; i++, k++) { int slot = fxFound[t] * 16 + f.C[i]; if (twice.Add(slot) && fxOld[k] != before[slot]) { bad = "이전 원본"; break; } }
            if (done < targets.Count - f.From && bad == null) { var d = targets[f.From + done]; if (gpuLiveMasterByDeco.TryGetValue(d, out int x) && !GpuCpuFallback(x)) bad = "일찍 멈춤"; }
            fxChecks++; if (took > fxBig) fxBig = took; fxCheckTargets += took; fxCheckMoved += f.Moved; if (bad != null) { fxBad++; if (fxFirst.Length < 300) fxFirst += " [" + bad + " 칸 " + f.Channels + " 길이 " + f.Duration + "]"; }
            return took;
        }
        // 원본마다 목록의 칸 수와 칸이 가리키는 원본이 맞는가
        private static string FxLists()
        {
            if (!gpuLiveActive) return "꺼짐"; var n = new Dictionary<int, int>(); foreach (int s in gpuMasterSlotSource) if (s >= 0) { n.TryGetValue(s, out int k); n[s] = k + 1; } int bad = 0;
            foreach (var kv in n) { var l = gpuSourcePool[kv.Key].MasterSlots; if (l.Count != kv.Value) bad++; for (int i = 0; i < l.Count; i++) if (gpuMasterSlotSource[l[i]] != kv.Key) bad++; }
            return "원본 " + n.Count + " 어긋남 " + bad;
        }
        internal static string GpuFxCommand(string arg)
        {
            arg = (arg ?? "").Trim();
            if (arg.StartsWith("img"))
            {
                if (arg == "img on" || arg == "img off") GpuImageLean = arg == "img on"; else if (arg == "img verify") { GpuImageVerify = true; GpuImageQuick = GpuImageChecks = GpuImageBad = 0; } else if (arg == "img verify off") GpuImageVerify = false;
                return "이미지 " + (GpuImageLean ? "켬" : "끔") + " 다시 미룸 " + GpuImageQuick + " 대조 " + GpuImageChecks + " 다름 " + GpuImageBad + " 나눔 " + string.Join(",", GpuImageWhy);
            }
            if (arg == "on") { GpuFx = true; GpuFxPrepare(); } else if (arg == "off") GpuFx = false; else if (arg == "verify") GpuFxVerify = true; else if (arg == "verify off") GpuFxVerify = false; else if (arg == "settle") GpuFxSettle = true; else if (arg == "settle off") GpuFxSettle = false; else if (arg == "skip off") GpuFxSkip = false; else if (arg == "skip on") GpuFxSkip = true;
            else if (arg == "reset") { GpuFxCalls = GpuFxTargets = GpuFxMoved = fxChecks = fxCheckTargets = fxCheckMoved = fxBad = fxBig = fxSettled = fxUnsettled = 0; fxUnsettledWhy = ""; fxFirst = ""; } else if (arg != "") throw new ArgumentException("gpufx [on|off|verify|verify off|settle|settle off|skip on|skip off|reset]");
            return (GpuFx ? "켬" : "끔") + " 준비 " + ReferenceEquals(fxMapOf, gpuLiveMasterToSliceItem) + " 장식 " + gpuLiveMasterToSliceItem.Length + " " + GpuFxWhy + ", 묶음 " + GpuFxCalls + " 장식 " + GpuFxTargets + " 옮긴 칸 " + GpuFxMoved
                + ", 대조 " + fxChecks + "번 장식 " + fxCheckTargets + "개(가장 큰 효과 " + fxBig + ") 옮긴 칸 " + fxCheckMoved + " 다름 " + fxBad + fxFirst + ", 건너뜀 " + fxSettled + " 어긋남 " + fxUnsettled + fxUnsettledWhy + ", 목록 " + FxLists();
        }
#endif
    }
}
#endif
