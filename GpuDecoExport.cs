#if DEV || AUTOTEST || GPUDECO
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using DG.Tweening;
using Vertex = StutterFix.GpuDecoGpu.Vertex;
using LiveChannel = StutterFix.GpuDecoGpu.LiveChannel;
using Anchor = StutterFix.GpuDecoGpu.Anchor;
using GpuSegment = StutterFix.GpuDecoGpu.Segment;

namespace StutterFix
{
    internal static partial class DecoBake
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
#if DEV || AUTOTEST
        static bool gpuExportOwnedLow;
        static int gpuExports;
#endif
        static Stopwatch gpuPrepareWatch;
        static bool gpuCapture=false;
        static int gpuCaptureEpoch=0;
        static ffxMoveDecorationsPlus gpuSource;
        static string gpuBundlePath=null;
        static readonly float[] gpuFrameIntervals = new float[256];
        static readonly float[] gpuProgressSteps = new float[256];
        static int gpuFrameCount, gpuFrameCursor;
        static double gpuFrameSum, gpuProgressSum;
#if AUTOTEST
        static GpuDecoData gpuLastSnapshot;
        static int gpuSnapshotGeneration = -1;
        static bool gpuLastG0;
        static GpuDecoPixelGate gpuPixelGate = new GpuDecoPixelGate();
#endif
        sealed class GpuLiveRow
        {
            internal Renderer R;
            internal Material M;
            internal int Item = -1;
            internal int AuxiliaryOwner = -1;
            internal SceneRenderOrder.Key Key;
            internal string Signature;
        }
        // Request B: Shared per-effect source clock (one per active MoveDecorations invocation).
        sealed class GpuLiveSource
        {
            internal int Slot;
            internal long Token=0;
            internal int SourceId;
            internal int StartFrame { get { return gpuSrcStart[Slot]; } set { gpuSrcStart[Slot] = value; } }
            internal double StartSong;
            internal float Dur { get { return gpuSrcDur[Slot]; } set { gpuSrcDur[Slot] = value; } }
#if CLOCK_ARRAYS
            // The same float words are read by CPU recovery and uploaded to the GPU.
            internal ref float Pos => ref gpuSourceProgress[Slot];
            internal ref float CurrentE => ref gpuSourceE[Slot];
#else
            internal float Pos;
            internal float CurrentE;
#endif
            // 소스 진행 루프(AdvanceGpuLiveSources)가 객체를 건드리지 않고 슬롯별 배열만 읽게 하려고, 루프가 읽는 값은 배열에 둔다.
            // 객체당 약 100ns(캐시 미스)가 들던 것이 Arche 활성 소스 약 2,150개에서 프레임당 0.2ms 였다.
            internal Ease Ease { get { return (Ease)gpuSrcEase[Slot]; } set { gpuSrcEase[Slot] = (int)value; } }
            internal float Over { get { return gpuSrcOver[Slot]; } set { gpuSrcOver[Slot] = value; } }
            internal float Period { get { return gpuSrcPeriod[Slot]; } set { gpuSrcPeriod[Slot] = value; } }
            internal bool Active { get { return gpuSrcActive[Slot]; } set { gpuSrcActive[Slot] = value; } }
#if DEV || AUTOTEST
            internal ExactEaseCohorts.Lease ClockLease=ExactEaseCohorts.Lease.Invalid;
#endif
            internal readonly MasterSlotList MasterSlots;
            internal GpuLiveSource(int slot) { Slot = slot; MasterSlots = new MasterSlotList(slot); }
        }
        // List<int> 와 같은 쓰임새(Add/Remove/Insert/AddRange/RemoveRange/IndexOf/Clear/Count)를 가진 목록. 바뀔 때마다 슬롯별 개수 배열을 맞춰
        // 진행 루프가 "아무도 안 쓰는 소스인가"를 객체 없이 배열로 물을 수 있게 한다.
        // 원본 하나가 맡은 장식 칸 목록. 순서·위치 의미는 List<int> 와 같다(묶음 되돌리기가 IndexOf/Insert 로 제자리 복원).
        // Remove 는 목록 길이에 비례했다: 장식 이동 효과 하나가 수천 칸을 다른 원본으로 옮기면 앞쪽부터 하나씩 빼며 뒤를 당겨
        // O(n^2) 복사가 됐다(Arche 219.6·274.8초 27~29ms, 2026-11-23). 이제 Remove 는 그 자리만 빈 칸(-1)으로 표시하고(O(1)),
        // 위치를 쓰는 연산(인덱스·IndexOf·Insert·RemoveAt·RemoveRange·순회) 직전에만 빈 칸을 순서대로 정리한다.
        // Count 는 살아 있는 칸 수 그대로다(원본 재활용·gpuSrcMasters 판단이 같다).
        static int[] gpuMasterSlotListPos = Array.Empty<int>();
        sealed class MasterSlotList
        {
            readonly List<int> list = new List<int>(64); readonly int slot;
            int live, holes;
            List<int> shadow;   // (검증) 원래 List<int> 연산을 그대로 따라 하는 사본
            void Check()
            {
                if (!dupCheck) { shadow = null; return; }
                if (shadow == null) { shadow = new List<int>(); foreach (var x in list) if (x >= 0) shadow.Add(x); return; }
                int k = 0; bool bad = live != shadow.Count;
                for (int r = 0; r < list.Count && !bad; r++) { int x = list[r]; if (x < 0) continue; if (k >= shadow.Count || shadow[k] != x) bad = true; k++; }
                if (bad || k != shadow.Count) { ShadowMismatch++; shadow = null; }
                ShadowChecks++;
            }
            internal MasterSlotList(int slot) { this.slot = slot; }
            void Sync() { gpuSrcMasters[slot] = live; }
            static void Pos(int v, int i)
            {
                if (v < 0) return;
                if (v >= gpuMasterSlotListPos.Length) Array.Resize(ref gpuMasterSlotListPos, Math.Max(v + 1, gpuMasterSlotListPos.Length * 2 + 64));
                gpuMasterSlotListPos[v] = i;
            }
            void Reindex(int from) { for (int i = from; i < list.Count; i++) Pos(list[i], i); }
            void Compact()
            {
                if (holes == 0) return;
                int w = 0;
                for (int r = 0; r < list.Count; r++) { int v = list[r]; if (v < 0) continue; list[w] = v; Pos(v, w); w++; }
                list.RemoveRange(w, list.Count - w); holes = 0;
            }
            internal int Count { get { return live; } }
            internal int Capacity { get { return list.Capacity; } set { Compact(); list.Capacity = value; } }
            internal int this[int i] { get { Compact(); return list[i]; } set { if (shadow != null) shadow[i] = value; Compact(); list[i] = value; Pos(value, i); Check(); } }
            internal void Add(int v) { shadow?.Add(v); list.Add(v); Pos(v, list.Count - 1); live++; Sync(); Check(); }
            internal void AddRange(IEnumerable<int> v) { int from = list.Count; list.AddRange(v); shadow?.AddRange(list.GetRange(from, list.Count - from)); live += list.Count - from; Reindex(from); Sync(); Check(); }
            internal void Insert(int i, int v) { shadow?.Insert(i, v); Compact(); list.Insert(i, v); live++; Reindex(i); Sync(); Check(); }
            internal bool Remove(int v)
            {
                bool sr = shadow != null && shadow.Remove(v); bool rr = RemoveCore(v); if (shadow != null && sr != rr) ShadowMismatch++; Check(); return rr;
            }
            bool RemoveCore(int v)
            {
                if (v >= 0 && v < gpuMasterSlotListPos.Length)
                {
                    int i = gpuMasterSlotListPos[v];
                    // 칸 값은 목록마다 살아 있는 것이 하나뿐이다(옮길 때 먼저 빼고 넣음). 그래서 이 자리가 List.Remove 가 뺄 첫 번째 것이다.
                    if (i >= 0 && i < list.Count && list[i] == v && (!dupCheck || DupOk(v, i)))
                    {
                        list[i] = -1; holes++; live--; Sync();
                        if (holes > 64 && holes * 2 > list.Count) Compact();
                        return true;
                    }
                }
                Compact(); int k = list.IndexOf(v);
                if (k < 0) { Sync(); return false; }
                list.RemoveAt(k); live--; Reindex(k); Sync(); return true;
            }
            bool DupOk(int v, int i) { int f = list.IndexOf(v); if (f == i) return true; DupMismatch++; return false; }
            internal void RemoveAt(int i) { shadow?.RemoveAt(i); Compact(); list.RemoveAt(i); live--; Reindex(i); Sync(); Check(); }
            internal void RemoveRange(int i, int n) { shadow?.RemoveRange(i, n); Compact(); list.RemoveRange(i, n); live -= n; Reindex(i); Sync(); Check(); }
            internal void Clear() { shadow?.Clear(); list.Clear(); live = 0; holes = 0; Sync(); Check(); }
            internal int IndexOf(int v) { Compact(); return list.IndexOf(v); }
            internal bool Contains(int v) { return v >= 0 && list.Contains(v); }
            internal List<int>.Enumerator GetEnumerator() { Compact(); return list.GetEnumerator(); }
        }
        // (자동 시험 검증) Remove 마다 앞쪽 중복을 실제로 찾는다. 기본은 끔(칸마다 원본 하나라는 불변식). 어긋나면 원래 방식으로 빼고 센다.
        internal static bool dupCheck; internal static long DupMismatch, ShadowMismatch, ShadowChecks;
        sealed class GpuLiveSlice
        {
            bool active;
            bool[] alphaDirty;
            internal GpuDecoCopyMask CopyMask;
            readonly List<int> pendingAlpha=new List<int>();
            // Shared static vertex storage still retains one renderer and sort
            // center per item. Visibility must remain independently selectable.
            internal bool Independent=>GpuDecoNativeBatch.Enabled && Renderers.Count==MasterItems.Length;
            bool HiddenAlpha(int item)
            {
                if(G1DrawHidden(MasterItems[item]))return true;
                var a=Channels[item*16+10];var b=Channels[item*16+11];
                return GpuDecoAlphaPolicy.Hidden(a.end,a.sourceIndex,b.end,b.sourceIndex);
            }
            void ApplyAlpha(int item)
            {
                var r=Renderers[item];if(!r && SpareRows==null)return;
                if(active && gpuCollapseOn){SyncG1CollapseItem(item);CollapseSpanAlpha(item,HiddenAlpha(item));ValidateDrawCollapseItem(item);}
                bool wanted=active && !G1DrawHidden(MasterItems[item]) && !gpuRenderMergeOn && (!gpuCollapseOn || DrawCollapseTextureFallback(item)) && (!Independent || !GpuCpuFallback(MasterItems[item])) && (!gpuZeroAlpha || !Independent || !HiddenAlpha(item)) && !DynExcludedZero(item);
                // 독립 렌더러를 아직 안 만든 항목: 묶음이 그린다. 묶음에서 빠졌는데 없으면 여기서 만든다(원래는 PrepareSpares/EnsureSpanSpares 가 먼저 만든다)
                if(!r)
                {
                    if(!wanted || !gpuCollapseOn)return;
                    r=EnsureSpare(this,item);SyncSpareCopies(this);SpareLate++;
                }
                CopyMask?.Set(item,wanted);
                if(r.enabled!=wanted){
#if DEV || AUTOTEST
                    if(GpuDecoCostProbe.Enabled)GpuDecoCostProbe.AlphaToggle();
#endif
                    r.enabled=wanted;
#if AUTOTEST
                    gpuAlphaToggles++;
#endif
                }
            }
            internal void RefreshItem(int item)=>ApplyAlpha(item);
            internal bool IsHiddenAlpha(int item)=>HiddenAlpha(item);
            internal void RefreshAlpha()
            {
                for(int i=0;i<Renderers.Count;i++)ApplyAlpha(i);
                if(alphaDirty!=null)Array.Clear(alphaDirty,0,alphaDirty.Length);
                pendingAlpha.Clear();
            }
            internal const int DirtyBlockSize = 256;
            internal double Start, End;
            internal GpuDecoData Data;
            internal GpuDecoGpu Gpu;
            internal CommandBuffer Commands;
            internal GpuDecoCopy NativeCopy;
            internal GpuDecoNativeBatch SharedBatch;
            internal int[] MasterItems = Array.Empty<int>();
            internal LiveChannel[] Channels = Array.Empty<LiveChannel>();
            internal Anchor[] FallbackAnchors = Array.Empty<Anchor>();
            internal bool[] DirtyBlocks = Array.Empty<bool>();
            int[] dirtyFirst=Array.Empty<int>(),dirtyEnd=Array.Empty<int>();
            internal int DirtyBlockMin = int.MaxValue, DirtyBlockMax = -1;
            internal readonly List<Mesh> Meshes = new List<Mesh>();
            internal readonly List<GraphicsBuffer> Buffers = new List<GraphicsBuffer>();
            internal readonly List<MeshRenderer> Renderers = new List<MeshRenderer>();
            internal int RunCount, SubmeshCount;
            // 독립 렌더러를 필요한 것만 만들 때(GpuDecoSpare.cs). null 이면 예전처럼 모두 만들었다.
            internal GpuLiveRow[] SpareRows; internal IntPtr[] SparePointers;
            internal int[] SpareOrder, SpareLayer;
            internal readonly List<int> SpareBuilt = new List<int>();
            internal bool SpareDirty;
            internal int SpareKernel;
            internal IndependentRunScratch SpareScratch;
            internal void InitChannels(int channelCount)
            {
                Channels = new LiveChannel[channelCount];
                alphaDirty=new bool[channelCount/16];
                FallbackAnchors = new Anchor[channelCount];
                int blocks = (channelCount + DirtyBlockSize - 1) / DirtyBlockSize;
                DirtyBlocks = new bool[blocks];
                dirtyFirst=new int[blocks];dirtyEnd=new int[blocks];
                DirtyBlockMin = int.MaxValue;
                DirtyBlockMax = -1;
            }
            internal void MarkDirty(int slot)
            {
                if((gpuZeroAlpha || gpuRenderMergePrepared || gpuCollapsePrepare) && ((slot&15)==10 || (slot&15)==11))
                {
                    int item=slot/16;
                    if((uint)item<(uint)alphaDirty.Length && !alphaDirty[item]) {alphaDirty[item]=true;pendingAlpha.Add(item);}
                }
                int b = slot >> 8;
                if ((uint)b >= (uint)DirtyBlocks.Length) return;
                if(!DirtyBlocks[b]){dirtyFirst[b]=slot;dirtyEnd[b]=slot+1;}
                else{dirtyFirst[b]=Math.Min(dirtyFirst[b],slot);dirtyEnd[b]=Math.Max(dirtyEnd[b],slot+1);}
                DirtyBlocks[b] = true;
                if (b < DirtyBlockMin) DirtyBlockMin = b;
                if (b > DirtyBlockMax) DirtyBlockMax = b;
            }
            // GpuFx(네이티브가 한 번에 쓰기)에 넘기는 배열들과 돌려받기
            internal bool FxNoAnchors=>Gpu!=null && Gpu.HasNativeLiveKernel;
            internal unsafe void FxView(ref FxSlice v)
            {
                v.Channels=(LiveChannel*)Data(Channels);v.Anchors=FxNoAnchors?null:(Anchor*)Data(FallbackAnchors);v.Dirty=(byte*)Data(DirtyBlocks);v.First=(int*)Data(dirtyFirst);v.End=(int*)Data(dirtyEnd);
                v.Alpha=(byte*)Data(alphaDirty);v.Blocks=DirtyBlocks.Length;v.Alphas=alphaDirty.Length;v.Count=0;v.Min=DirtyBlockMin;v.Max=DirtyBlockMax;
                v.Track=gpuZeroAlpha || gpuRenderMergePrepared || gpuCollapsePrepare?1:0;
            }
            // 보임 상태를 다시 적용하는 일(ApplyAlpha)이 채널에서 읽는 것은 '완전히 투명한가' 하나다. 그대로면 다시 적용할 것이 없다
            internal bool FxCanSkip=>active && Independent && !gpuRenderMergeOn;
#if AUTOTEST
            internal bool FxPending(int item)=>alphaDirty[item];
            // ApplyAlpha 를 부르면 무엇이든 바뀌는가(바뀌면 이유)
            internal string FxUnsettled(int item)
            {
                var r=Renderers[item];if(!r && SpareRows==null)return null;
                if(gpuCollapseOn)
                {
                    if(gpuCollapseMapCpu!=null && gpuCollapseSlotOfItem!=null && gpuCollapseIncluded[item])
                    {
                        bool show=!G1DrawHidden(gpuLiveSlices[0].MasterItems[item]);
                        if(gpuItemSlots!=null && gpuItemSlots.TryGetValue(item,out var slots)){int now=gpuItemDepthNow[item];foreach(int s in slots)if(gpuCollapseMapCpu[s]!=(show && gpuSlotDepth[s]==now?((uint)item|(gpuSlotBits!=null?gpuSlotBits[s]:0u)):uint.MaxValue))return "칸";}
                        else{int slot=gpuCollapseSlotOfItem[item];if(slot>=0 && gpuCollapseMapCpu[slot]!=(show?((uint)item|(gpuSlotBits!=null?gpuSlotBits[slot]:0u)):uint.MaxValue))return "칸";}
                    }
                    if(gpuSpanOfItem!=null && (uint)item<(uint)gpuSpanOfItem.Length && gpuSpanOfItem[item]>=0 && gpuItemHiddenState[item]!=HiddenAlpha(item))return "구간";
                    if(gpuCollapseIncluded!=null && !gpuCollapseIncluded[item] && !DrawCollapseTextureFallback(item) && !MergeHidden(item))return "밖";
                }
                bool wanted=active && !G1DrawHidden(MasterItems[item]) && !gpuRenderMergeOn && (!gpuCollapseOn || DrawCollapseTextureFallback(item)) && (!Independent || !GpuCpuFallback(MasterItems[item])) && (!gpuZeroAlpha || !Independent || !HiddenAlpha(item)) && !DynExcludedZero(item);
                if(!r)return !wanted || !gpuCollapseOn?null:"없는 렌더러";
                return r.enabled==wanted?null:"켜짐";
            }
#endif
            internal void FxDone(in FxSlice v,int[] pending)
            {
                DirtyBlockMin=v.Min;DirtyBlockMax=v.Max;if(v.Count==0)return;
                if(pendingAlpha.Capacity<pendingAlpha.Count+v.Count)pendingAlpha.Capacity=Math.Max(pendingAlpha.Capacity*2,pendingAlpha.Count+v.Count);
                pendingAlpha.AddRange(new ArraySegment<int>(pending,0,v.Count));
            }
            // One item always fits in one 256-channel block. Preserve the exact
            // sparse-write interval and alpha queue order, without widening it.
            internal void MarkEffectDirty(int item, int mask)
            {
                int first=0,last=15;
                while((mask&(1<<first))==0)first++;
                while((mask&(1<<last))==0)last--;
                int start=item*16+first,end=item*16+last+1,b=start>>8;
                if((gpuZeroAlpha || gpuRenderMergePrepared || gpuCollapsePrepare) && (mask&0xC00)!=0
                    && !alphaDirty[item]){alphaDirty[item]=true;pendingAlpha.Add(item);}
                if((uint)b>=(uint)DirtyBlocks.Length)return;
                if(!DirtyBlocks[b]){dirtyFirst[b]=start;dirtyEnd[b]=end;}
                else {dirtyFirst[b]=Math.Min(dirtyFirst[b],start);dirtyEnd[b]=Math.Max(dirtyEnd[b],end);}
                DirtyBlocks[b]=true;
                if(b<DirtyBlockMin)DirtyBlockMin=b;
                if(b>DirtyBlockMax)DirtyBlockMax=b;
            }
#if AUTOTEST
            internal sealed class EffectCopy
            {
                internal LiveChannel[] Channels=new LiveChannel[16];
                internal Anchor[] Anchors=new Anchor[16];
                internal int Item,First,End,Min,Max,Pending;
                internal bool Dirty,Alpha,Append;
                // Original MarkDirty, restricted to the one affected block/item.
                internal void MarkDirty(int c)
                {
                    int slot=Item*16+c,b=slot>>8;
                    if((gpuZeroAlpha||gpuRenderMergePrepared||gpuCollapsePrepare)&&(c==10||c==11)&&!Alpha)
                    {Alpha=true;Append=true;}
                    if(!Dirty){First=slot;End=slot+1;}
                    else {First=Math.Min(First,slot);End=Math.Max(End,slot+1);}
                    Dirty=true;if(b<Min)Min=b;if(b>Max)Max=b;
                }
            }
            internal EffectCopy EffectClone(int item)
            {
                int b=item>>4;var s=new EffectCopy{Item=item,First=dirtyFirst[b],End=dirtyEnd[b],Dirty=DirtyBlocks[b],
                    Alpha=alphaDirty[item],Min=DirtyBlockMin,Max=DirtyBlockMax,Pending=pendingAlpha.Count};
                Array.Copy(Channels,item*16,s.Channels,0,16);Array.Copy(FallbackAnchors,item*16,s.Anchors,0,16);
                return s;
            }
            internal bool EffectEquals(EffectCopy s)
            {
                int b=s.Item>>4;
                return EffectBits(Channels.AsSpan(s.Item*16,16),s.Channels.AsSpan())
                    && EffectBits(FallbackAnchors.AsSpan(s.Item*16,16),s.Anchors.AsSpan())
                    && DirtyBlocks[b]==s.Dirty && dirtyFirst[b]==s.First && dirtyEnd[b]==s.End
                    && alphaDirty[s.Item]==s.Alpha && DirtyBlockMin==s.Min && DirtyBlockMax==s.Max
                    && pendingAlpha.Count==s.Pending+(s.Append?1:0) && (!s.Append||pendingAlpha[pendingAlpha.Count-1]==s.Item);
            }
            internal GpuLiveSlice EffectWholeClone()
            {
                var s=new GpuLiveSlice{Channels=(LiveChannel[])Channels.Clone(),FallbackAnchors=(Anchor[])FallbackAnchors.Clone(),
                    DirtyBlocks=(bool[])DirtyBlocks.Clone(),dirtyFirst=(int[])dirtyFirst.Clone(),dirtyEnd=(int[])dirtyEnd.Clone(),
                    alphaDirty=(bool[])alphaDirty.Clone(),DirtyBlockMin=DirtyBlockMin,DirtyBlockMax=DirtyBlockMax};
                s.pendingAlpha.AddRange(pendingAlpha);return s;
            }
            internal void EffectWholeLoad(GpuLiveSlice s)   // GpuFx 대조: 이미 있는 복제본에 다시 담는다
            {
                Array.Copy(s.Channels,Channels,Channels.Length);Array.Copy(s.FallbackAnchors,FallbackAnchors,FallbackAnchors.Length);Array.Copy(s.DirtyBlocks,DirtyBlocks,DirtyBlocks.Length);
                Array.Copy(s.dirtyFirst,dirtyFirst,dirtyFirst.Length);Array.Copy(s.dirtyEnd,dirtyEnd,dirtyEnd.Length);Array.Copy(s.alphaDirty,alphaDirty,alphaDirty.Length);
                DirtyBlockMin=s.DirtyBlockMin;DirtyBlockMax=s.DirtyBlockMax;pendingAlpha.Clear();pendingAlpha.AddRange(s.pendingAlpha);
            }
            internal void EffectOverlay(EffectCopy s)
            {
                int b=s.Item>>4;
                Array.Copy(s.Channels,0,Channels,s.Item*16,16);Array.Copy(s.Anchors,0,FallbackAnchors,s.Item*16,16);
                DirtyBlocks[b]=s.Dirty;dirtyFirst[b]=s.First;dirtyEnd[b]=s.End;alphaDirty[s.Item]=s.Alpha;
                DirtyBlockMin=s.Min;DirtyBlockMax=s.Max;if(s.Append)pendingAlpha.Add(s.Item);
            }
            internal bool EffectWholeEquals(GpuLiveSlice s)=>EffectBits(Channels,s.Channels)&&EffectBits(FallbackAnchors,s.FallbackAnchors)
                && EffectBits(DirtyBlocks,s.DirtyBlocks)&&EffectBits(dirtyFirst,s.dirtyFirst)&&EffectBits(dirtyEnd,s.dirtyEnd)
                && EffectBits(alphaDirty,s.alphaDirty)&&pendingAlpha.SequenceEqual(s.pendingAlpha)
                && DirtyBlockMin==s.DirtyBlockMin&&DirtyBlockMax==s.DirtyBlockMax;
#endif
            // Native packet writers expose dirty blocks rather than individual channels.
            internal void MarkFullDirtyBlocks(int first,int last)
            {
                for(int b=first;b<=last;b++)if(DirtyBlocks[b])
                {dirtyFirst[b]=b*DirtyBlockSize;dirtyEnd[b]=Math.Min(Channels.Length,(b+1)*DirtyBlockSize);}
            }
            internal void FlushDirty()
            {
                if(pendingAlpha.Count!=0)
                {
                    if(active && Independent)foreach(int item in pendingAlpha)ApplyAlpha(item);
                    if(active && gpuRenderMergeOn)foreach(int item in pendingAlpha)RefreshGpuMergeItem(item);
                    if(active && gpuRenderMergeOn)FlushGpuMergeGroups();
                    foreach(int item in pendingAlpha)alphaDirty[item]=false;
                    pendingAlpha.Clear();
                }
                if (Gpu == null || DirtyBlockMin > DirtyBlockMax) return;
                int b = DirtyBlockMin;
                while (b <= DirtyBlockMax)
                {
                    if (!DirtyBlocks[b]) { b++; continue; }
                    int slotStart=dirtyFirst[b],slotEnd=dirtyEnd[b]-1;
                    DirtyBlocks[b++] = false;
                    while (b <= DirtyBlockMax && DirtyBlocks[b])
                    {
                        slotEnd=dirtyEnd[b]-1;
                        DirtyBlocks[b++] = false;
                    }
                    if (slotStart <= slotEnd)
                    {
#if DEV || AUTOTEST
                        if(GpuDecoCostProbe.Enabled)GpuDecoCostProbe.Upload(slotEnd-slotStart+1,Gpu.HasNativeLiveKernel?16:48);
#endif
                        Gpu.UploadDirtyLiveChannels(Channels, FallbackAnchors, slotStart, slotEnd);
                    }
                }
                DirtyBlockMin = int.MaxValue;
                DirtyBlockMax = -1;
            }
            internal void SetEnabled(bool on)
            {
                active=on;RefreshAlpha();
                if(!on)HideGpuMerge();
            }
            internal void Dispose()
            {
                SetEnabled(false);
                Renderers.Clear();
                try { NativeCopy?.Dispose(); } catch { }
                NativeCopy=null;
                if(SharedBatch!=null)
                {
                    SharedBatch.Dispose();SharedBatch=null;
                    // The batch owns these meshes; they are listed here for
                    // resource observation, not a second disposal owner.
                    Meshes.Clear();
                }
                try { Commands?.Dispose(); } catch { }
                Commands = null;
                for (int i = Buffers.Count - 1; i >= 0; i--)
                    try { Buffers[i]?.Dispose(); } catch { }
                Buffers.Clear();
                try { Gpu?.Dispose(); } catch { }
                Gpu = null;
                for (int i = Meshes.Count - 1; i >= 0; i--)
                    if (Meshes[i]) UnityEngine.Object.Destroy(Meshes[i]);
                Meshes.Clear();
            }
        }

        // Whole-song simultaneous effects exceed the old 2048-slot window
        // budget. Fixed preparation-time storage; never recycle a live clock.
        const int MaxLiveSources = 8192;
        static GpuDecoScopePlan gpuScope = GpuDecoScopePlan.Reference();
        static GpuDecoScopePlan gpuPreparedScope;
        static readonly List<GpuLiveSlice> gpuLiveSlices = new List<GpuLiveSlice>();
        static readonly HashSet<scrDecoration> gpuLiveOwnedSet = new HashSet<scrDecoration>();
        static readonly HashSet<scrVisualDecoration> gpuLiveOwnedVisuals = new HashSet<scrVisualDecoration>();
        static readonly Dictionary<scrDecoration, int> gpuLiveMasterByDeco = new Dictionary<scrDecoration, int>();
        static int[] gpuLiveOwnedIndices = Array.Empty<int>();
        static SpriteRenderer[] gpuLiveOwnedRenderers = Array.Empty<SpriteRenderer>();
        static bool[] gpuLiveOriginalOff = Array.Empty<bool>();
        static bool[] gpuLiveExternalOff = Array.Empty<bool>();
        // 소유 시작 때 원본 렌더러를 씬 렌더러 목록에서도 빼려고 enabled=false 로 바꾼 것(해제 때 되돌린다).
        static bool[] gpuLiveEnabledOff = Array.Empty<bool>();
        static void ReleaseOwnedEnabled(int i)
        {
            if (i < gpuLiveEnabledOff.Length && gpuLiveEnabledOff[i])
            {
                gpuLiveEnabledOff[i] = false;
                var r = gpuLiveOwnedRenderers[i];
                try { if (r) r.enabled = g1DrawVisible[i]; } catch { }
            }
        }
        static int[][] gpuLiveMasterToSliceItem = Array.Empty<int[]>();
        static int[][] gpuMasterDepths = Array.Empty<int[]>();   // 소유 장식 → 곡 중 갖는 깊이들(바뀌지 않으면 null)

        // Unified master channel & source state (no binary search; updated only on effect start/end)
        static LiveChannel[] gpuMasterChannels = Array.Empty<LiveChannel>();
        static Anchor[] gpuMasterAnchors = Array.Empty<Anchor>();
        static int[] gpuMasterSlotSource = Array.Empty<int>();
        static long[] gpuMasterRecOrder=Array.Empty<long>(),gpuMasterEngineOrder=Array.Empty<long>();
        static bool[] gpuMasterOrderObserved=Array.Empty<bool>();
        static readonly GpuLiveSource[] gpuSourcePool = new GpuLiveSource[MaxLiveSources];
        static readonly Stack<int> gpuFreeSourceSlots = new Stack<int>(MaxLiveSources);
        static readonly List<int> gpuActiveSourceSlots = new List<int>(256);
        static readonly float[] gpuSourceE = new float[MaxLiveSources];
        static readonly float[] gpuSourceProgress = new float[MaxLiveSources];
        // 소스 진행 루프가 읽는 슬롯별 값(GpuLiveSource 의 속성이 여기에 쓴다)
        static readonly float[] gpuSrcDur = new float[MaxLiveSources], gpuSrcOver = new float[MaxLiveSources], gpuSrcPeriod = new float[MaxLiveSources];
        static readonly int[] gpuSrcEase = new int[MaxLiveSources], gpuSrcStart = new int[MaxLiveSources], gpuSrcMasters = new int[MaxLiveSources];
        static readonly bool[] gpuSrcActive = new bool[MaxLiveSources];
#if DEV || AUTOTEST
        static ExactEaseMemo gpuClockMemo; // Null/default OFF. Explicit command only.
        static bool gpuClockMemoVerify;
        static long gpuClockMemoCompared,gpuClockMemoMismatch;
        static ExactEaseCohorts gpuClockCohorts;
        static bool gpuClockCohortVerify;
        static long gpuClockCohortCompared,gpuClockCohortMismatch;
        internal static void StopClockCohorts(){gpuClockCohorts=null;gpuClockCohortVerify=false;gpuClockCohortCompared=gpuClockCohortMismatch=0;}
        internal static void StopClockMemo(){gpuClockMemo=null;gpuClockMemoVerify=false;gpuClockMemoCompared=gpuClockMemoMismatch=0;}
        static float EvalMemoClock(int ease,float time,float duration,float over,float period)
            =>ZeroTween.Eval((Ease)ease,time,duration,over,period);
#endif
        static int gpuSourceHighWater = 1,gpuSourcePeakAllocated;

        // Current effect context during FastMove.Run
        static ffxMoveDecorationsPlus gpuCurrentFx;
        static DecoBakeCore.Event gpuCurrentEvent;
        static GpuLiveSource gpuCurrentAnimSource;
        static bool gpuCurrentFxParsed;

        static GameObject gpuLiveRoot;
        static AssetBundle gpuLiveBundle;
        static ComputeShader gpuLiveShader;
        static Camera gpuLiveCamera;
        static scrDecorationManager gpuLiveManager;
        static scrDecoration[] gpuLiveBaseline;
        static string gpuLiveBundleKey;
        static bool gpuLivePrepared, gpuLiveActive;
        static bool gpuLivePreparedNative;
        static bool gpuLivePreparedStatic,gpuLivePreparedBounds;
        static bool gpuLivePreparedCopy;
        static bool gpuLivePreparedEight;
        static bool gpuLivePreparedMasked;
#if DEV || AUTOTEST
        static GpuDecoCopy.Totals g2NativeStart;
#endif
#if DEV || AUTOTEST
        static GpuDecoThreadCpu g2ThreadCpu;
#endif
#if DEV || AUTOTEST
        static GpuDecoRenderMetrics g2RenderMetrics;
#endif
        static bool gpuZeroAlpha=true; // on-demand active-only alpha gating
        static bool gpuCopyMaskBypass; // paused validation only; reset on dispose
        static int gpuLiveCurrentSlice = -1, gpuLiveLastDispatchFrame = -1, gpuLiveLastSourceStepFrame = -1;
        static bool gpuLivePortalObserved;
        static double gpuLivePrepareMs, gpuLiveTransitionMs, gpuLiveTurnOnBakeTime;
        static float gpuLiveEnabledAt, gpuLiveZoomFactor = 1f;
        static long gpuLiveSkippedRecs;
#if DEV || AUTOTEST
        static long gpuCostCheckTicks, gpuCostClockTicks, gpuCostWholeTicks, gpuCostValidateTicks, gpuCostExecTicks, gpuCostProxyTicks, gpuCostCamTicks, gpuCostDdTicks, gpuCostAfterTicks, gpuCostFbEvalTicks, gpuCostFbCopyTicks;
        internal static long gpuAlphaToggles;
        static long gpuCostFrames, gpuCostProgressTicks, gpuCostUniformTicks, gpuCostDispatchTicks, gpuCostMiscTicks;
        static double gpuCostMaxMs;
#endif
        static readonly float[] gpuRestoreValues = new float[16];

        // G2 ABBA + stability gate state
#if DEV || AUTOTEST
        static int g2Window = -1, g2WindowFrame;
        static long g2WindowClock;
        static bool g2WindowMode;
        static double g2WindowSongStart;
        static long g2CostFrames0, g2ProgressTicks0, g2UniformTicks0, g2DispatchTicks0, g2MiscTicks0;
        static double g2CostMax0;
        static readonly bool[] g2WindowSeen = new bool[4];
        static readonly bool[] g2WindowValid = new bool[4];
        static readonly double[] g2WindowFps = new double[4];
        static readonly double[] g2WindowCostMs = new double[4];
        static readonly double[] g2WindowProgressMs = new double[4];
        static readonly double[] g2WindowUniformMs = new double[4];
        static readonly double[] g2WindowDispatchMs = new double[4];
        static readonly double[] g2WindowMiscMs = new double[4];
        static readonly double[] g2WindowMaxCostMs = new double[4];
        static readonly int[] g2WindowSpikes = new int[4];
        static readonly double[] g2WindowWorstMs = new double[4];
        static bool g2StabPauseResume, g2StabSongEnd, g2StabRetryRestart, g2StabReopenToggle;
        static string g2Error;

#endif
        internal static bool GpuLiveActive => gpuLiveActive;
        internal static int GpuLateOwnershipEpoch { get; private set; }
        internal static int GpuLiveOwned => gpuLiveActive ? gpuLiveOwnedSet.Count : 0;
        internal static int GpuOwnedVersion = 1;   // gpuLiveOwnedSet 이 바뀔 때마다 1씩. TightLate 가 장식마다 답을 기억하는 데 쓴다
        internal static bool GpuLateOn => gpuLiveActive;
        internal static bool SkipGpuLate(scrDecoration d) => gpuLiveActive && gpuLiveOwnedSet.Contains(d);
        internal static bool GpuLiveOwns(scrVisualDecoration d) => gpuLiveActive && gpuLiveOwnedVisuals.Contains(d);

        // Request B.2: Called from FastMove.Run -> DecoBake.SkipAdopt for each target decoration.
        // Updates the GPU channel table and shared source clock on effect start without creating CPU Recs.
        internal static bool GpuLiveSkip(ffxMoveDecorationsPlus fx, scrDecoration d, int keys)
        {
            if (!gpuLiveActive || !gpuLiveMasterByDeco.TryGetValue(d, out int masterIdx) || GpuCpuFallback(masterIdx)) return false;
            bool captured=false;
            try
            {
#if AUTOTEST || GPUDECO
                PreflightGpuImageTarget(fx,d,masterIdx);
#endif
                PrepareGpuEffect(fx);
                // 되돌리기용 장식별 16채널 복사는 오류 주입 시험일 때만 필요하다(사전 검증은 위에서 끝났고 Apply 는 배열 대입뿐).
                if(GpuRecoveryTesting){SaveGpuTarget(masterIdx,d);captured=true;}
#if AUTOTEST
                var effectShadow=gpuEffectCheck?CaptureEffectShadow(masterIdx,d):null;
#endif
                ApplyGpuLiveEffectToTarget(fx, masterIdx, d);
#if AUTOTEST
                if(effectShadow!=null)CheckEffectShadow(masterIdx,d,effectShadow);
#endif
                ApplyG1Visible(fx,masterIdx,d);
                ApplyG1Depth(fx,masterIdx,d);
#if AUTOTEST
                gpuLiveSkippedRecs+=keys;
#endif
                return true;
            }
            catch(Exception ex)
            {
                if(captured)
                    try {RollbackGpuTarget();}
                    catch(Exception rollback)
                    {
                        GpuLog("recovery_target_rollback_rejected="+rollback.GetType().Name+" continuity=DEGRADED");
                        // A partially rolled-back target cannot form a valid
                        // continuation plan. Release ownership without guessing.
                        StopGpuLive("target_rollback_rejected",false);
                        gpuRecoveryBlocked=true;return false;
                    }
#if AUTOTEST
                Lg.I("[gpudeco] effect_exception "+ex.Message);
#endif
                RecoverGpuLive("effect:"+ex.GetType().Name,!(ex is NotSupportedException));
                // The current/remaining targets go through normal FastMove once.
                // Already committed earlier targets are restored as CPU records.
                return false;
            }
            finally {gpuTargetUndoCount=0;gpuTargetUndoDecoration=null;}
        }

        internal static void InvalidateGpuSnapshot()
        {
#if AUTOTEST
            GpuDecoSnapshot.Stop(); GpuDecoSnapshot.SetDiagnostic("off"); gpuLastSnapshot = null; gpuSnapshotGeneration = -1; gpuLastG0 = false;
#endif
        }
        internal static void ResetGpuFrames() { gpuFrameCount = gpuFrameCursor = 0; gpuFrameSum = gpuProgressSum = 0; }
        internal static void ObserveGpuFrame()
        {
#if AUTOTEST
            ObserveGpuMergeFrame();
            ObserveDrawCollapseFrame();
#endif
            float rawDt = Time.unscaledDeltaTime;
#if DEV || AUTOTEST
            if (g2Window >= 0 && !GpuPlaybackState.Paused && Hitch.Playing && Time.frameCount > g2WindowFrame && rawDt > 0 && DecoBakeCore.Finite(rawDt))
            {
                double ms = rawDt * 1000.0;
                if (ms < 500.0)
                {
                    if (ms > 30.0) g2WindowSpikes[g2Window]++;
                    if (ms > g2WindowWorstMs[g2Window]) g2WindowWorstMs[g2Window] = ms;
                }
            }
#endif
            // This method is called only AFTER DecoAnim's paused early-return.
            // Hitch.Playing is the previous monitor tick, not an end event;
            // the old "15 frames since pause" value was never updated in pause.
            if (!gpuCapture || !ADOBase.controller || ADOBase.controller.paused || Time.timeScale == 0) return;
            float dt = rawDt; if (dt <= 0 || !DecoBakeCore.Finite(dt)) return;
            float step = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : Time.deltaTime) * DOTween.timeScale;
            if (step < 1e-6f || !DecoBakeCore.Finite(step)) return;
            if (gpuFrameCount == gpuFrameIntervals.Length) { gpuFrameSum -= gpuFrameIntervals[gpuFrameCursor]; gpuProgressSum -= gpuProgressSteps[gpuFrameCursor]; } else gpuFrameCount++;
            gpuProgressSteps[gpuFrameCursor] = step; gpuProgressSum += step;
            gpuFrameIntervals[gpuFrameCursor] = dt; gpuFrameSum += dt; gpuFrameCursor = (gpuFrameCursor + 1) % gpuFrameIntervals.Length;
        }
        internal static void NotifyGpuPlaybackEnded(string method)
        {
            if(!gpuLiveActive)return;
            if(GpuDecoPlayer.Product && DrawCollapsePolicy.DeferEndOnResult && (method=="FailAction" || method=="Fail2Action" || method=="OnLandOnPortal"))return; // 제품 경로(GpuDecoPlayer.End)와 같은 뜻: 전환 때 되돌린다
            gpuLivePortalObserved=method=="OnLandOnPortal";
            GpuLog("lifecycle_end source=existing_game_callback method="+method+" song="
                +(scrConductor.instance?scrConductor.instance.songposition_minusi:double.NaN).ToString("F6",Inv));
            StopGpuLive("GameCallback:"+method,method=="OnLandOnPortal");
        }
        internal static void BeginGpuSource(ffxMoveDecorationsPlus fx)
        {
#if AUTOTEST
            gpuEffectWhole=null;
#endif
            gpuSource = (enabled || gpuCapture || gpuLivePrepared || gpuLiveActive) ? fx : null;
            gpuCurrentFx = fx;
            gpuCurrentFxParsed = false;
            gpuCurrentEvent = null;
            gpuCurrentAnimSource = null;
        }
        internal static void EndGpuSource()
        {
#if AUTOTEST
            FinishEffectWhole();
#endif
#if DEV || AUTOTEST
            gpuPacketCurrent=null;
            gpuPacketTargetExpected=null;
#endif
            gpuSource = null;
            gpuCurrentFx = null;
            gpuCurrentFxParsed = false;
            gpuCurrentEvent = null;
            gpuCurrentAnimSource = null;
        }
        internal static void StampGpuRec(DecoAnim.Rec r)
        {
            r.GpuOrder=DecoAnim.NextGpuCreationOrder();
            r.GpuOrderObserved=true;
            r.GpuStartFrame = -1; r.GpuSource = 0; r.GpuStartSong = 0;
            r.GpuGeneration = -1;
            r.GpuCaptureEpoch = -1;
            if (!gpuSource) return;
            r.GpuSource = gpuSource.GetInstanceID(); r.GpuStartFrame = Time.frameCount;
            r.GpuGeneration = Generation;
            r.GpuCaptureEpoch = gpuCaptureEpoch;
            r.GpuStartSong = scrConductor.instance.songposition_minusi;
        }
        static void CheckGpuPrepareBudget()
        {
            if (gpuPrepareWatch == null || !gpuPrepareWatch.IsRunning || gpuPrepareWatch.Elapsed.TotalSeconds < 300) return;
            GpuLog("GPUDECO_G1=ERROR stage=prepare prepare_ms=" + gpuPrepareWatch.Elapsed.TotalMilliseconds.ToString("F6", CultureInfo.InvariantCulture)
                + " reason=first_export_budget_300s status=" + status);
            gpuPrepareWatch.Stop();
            throw new InvalidOperationException("gpudeco: open부터 첫 export까지 300초 예산 초과");
        }

        sealed class SpriteQuad { internal Vector2[] Corners, UV; internal int[] Triangles; internal Texture2D Texture; internal int TextureId; internal bool WrapU, WrapV; }
        static void RequireLive(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("gpudeco G2: " + reason);
        }

        // ── Request B.2: Source Pool & Incremental Channel Table Management ──
        static int gpuSourceDirtyMin=int.MaxValue,gpuSourceDirtyMax=-1;
        static void MarkGpuSourceDirty(int slot)
        {
            if(slot<gpuSourceDirtyMin)gpuSourceDirtyMin=slot;
            if(slot>gpuSourceDirtyMax)gpuSourceDirtyMax=slot;
        }

        static void ResetGpuLiveSourcePool()
        {
#if DEV || AUTOTEST
            gpuClockCohorts?.Reset();
#endif
            gpuActiveSourceSlots.Clear();
            gpuFreeSourceSlots.Clear();
            for (int i = MaxLiveSources - 1; i >= 0; i--)
            {
                if (gpuSourcePool[i] == null) gpuSourcePool[i] = new GpuLiveSource(i);
                else { gpuSourcePool[i].Active = false; gpuSourcePool[i].MasterSlots.Clear(); }
#if DEV || AUTOTEST
                gpuSourcePool[i].ClockLease=ExactEaseCohorts.Lease.Invalid;
#endif
                gpuFreeSourceSlots.Push(i);
                gpuSourceE[i] = 0f;
                gpuSourceProgress[i] = 0f;
            }
            gpuSourceHighWater = 1;gpuSourcePeakAllocated=0;
            gpuSourceDirtyMin=0;gpuSourceDirtyMax=MaxLiveSources-1;
        }

        static GpuLiveSource AllocateGpuLiveSource(int sourceId, int startFrame, float dur, Ease ease, float over, float period, float initialPos)
        {
            if (gpuFreeSourceSlots.Count == 0)
            {
                // Reusing a still-referenced source jumps its animation to the
                // endpoint. Only abandoned sources can be recycled mid-frame.
                int reclaim=-1;
                for(int i=0;i<gpuActiveSourceSlots.Count;i++)
                    if(gpuSourcePool[gpuActiveSourceSlots[i]].MasterSlots.Count==0) {reclaim=i;break;}
                if(reclaim<0)
                {
                    GpuLog("source_capacity_exhausted capacity="+MaxLiveSources+" allocated="+gpuActiveSourceSlots.Count
                        +" referenced="+gpuActiveSourceSlots.Count(s=>gpuSourcePool[s].MasterSlots.Count>0));
                    throw new InvalidOperationException("gpudeco source_pool_exhausted: no unreferenced source; unfinished animation retained");
                }
                CompleteGpuLiveSource(gpuSourcePool[gpuActiveSourceSlots[reclaim]]);
                gpuActiveSourceSlots.RemoveAt(reclaim);
            }
            int slot = gpuFreeSourceSlots.Pop();
            if (slot + 1 > gpuSourceHighWater) gpuSourceHighWater = slot + 1;
            var s = gpuSourcePool[slot];
            s.SourceId = sourceId;
            s.StartFrame = startFrame;
            s.StartSong=gpuSource && scrConductor.instance?scrConductor.instance.songposition_minusi:0;
            s.Dur = dur;
            s.Pos = initialPos;
            s.Ease = ease;
            s.Over = over;
            s.Period = period;
#if DEV || AUTOTEST
            s.ClockLease=gpuClockCohorts!=null?gpuClockCohorts.Acquire(Time.frameCount,startFrame,initialPos,(int)ease,dur,over,period):ExactEaseCohorts.Lease.Invalid;
#endif
            s.CurrentE = dur > 0f && initialPos > 0f
                ? (initialPos >= dur ? 1f : ZeroTween.Eval(ease, initialPos, dur, over, period))
                : 0f;
            s.Active = true;
            s.MasterSlots.Clear();
#if !CLOCK_ARRAYS
            gpuSourceE[slot] = s.CurrentE;
            gpuSourceProgress[slot] = initialPos;
#endif
            MarkGpuSourceDirty(slot);
            gpuActiveSourceSlots.Add(slot);
            gpuSourcePeakAllocated=Math.Max(gpuSourcePeakAllocated,gpuActiveSourceSlots.Count);
#if DEV || AUTOTEST
            UpdatePacketClock(s);
#endif
            return s;
        }

        // Evaluates the exact current float value of a master channel slot (matching DecoAnim.Apply).
        static float EvalMasterSlotCurrent(int masterSlot)
        {
            var ch = gpuMasterChannels[masterSlot];
            if (ch.sourceIndex < 0) return ch.end;
            // 소스 객체를 읽지 않고 슬롯별 배열만 읽는다(소스 번호 = 슬롯 번호, 값은 객체 속성과 같은 배열): 계산은 그대로.
            int s = ch.sourceIndex;
            if (!gpuSrcActive[s] || gpuSourceProgress[s] >= gpuSrcDur[s]) return ch.end;
            if (gpuSourceProgress[s] <= 0f) return ch.start;
            return (float)((double)ch.start + (double)ch.change * (double)gpuSourceE[s]);
        }

        static void PropagateMasterSlotToSlices(int masterIdx, int c, in LiveChannel lc, in Anchor anc)
        {
            var map = gpuLiveMasterToSliceItem[masterIdx];
            for (int s = 0; s < gpuLiveSlices.Count; s++)
            {
                int sliceItem = map[s];
                if (sliceItem < 0) continue;
                int sliceSlot = sliceItem * 16 + c;
                var slice = gpuLiveSlices[s];
                slice.Channels[sliceSlot] = lc;
                // The immutable live-kernel path uploads only LiveChannel (16 B).
                // Keep the old anchor mirror for legacy bundles/preparation only;
                // master anchors above remain authoritative for CPU restoration.
                if(slice.Gpu==null || !slice.Gpu.HasNativeLiveKernel)
                    slice.FallbackAnchors[sliceSlot] = anc;
                slice.MarkDirty(sliceSlot);
            }
        }

        static void DetachMasterSlotFromSource(int masterSlot)
        {
            int oldSlot = gpuMasterSlotSource[masterSlot];
            if (oldSlot < 0) return;
            gpuMasterSlotSource[masterSlot] = -1;
            var src = gpuSourcePool[oldSlot];
#if DEV || AUTOTEST
            if(GpuDecoCostProbe.Enabled)
            {
                // Same order and removal semantics as List.Remove, with one
                // search (not a second diagnostic search) and no clock reads.
                int index=src.MasterSlots.IndexOf(masterSlot);
                GpuDecoCostProbe.SourceRemoval(index,src.MasterSlots.Count);
                if(index>=0)src.MasterSlots.RemoveAt(index);
            }
            else
#endif
            src.MasterSlots.Remove(masterSlot);
        }

        // 칸 하나의 채널·앵커를 배열 칸에 바로 쓴다(2026-11-23). 예전엔 48바이트 Anchor 를 임시로 만들어 대입하고 값으로 넘겨
        // Mono 가 칸마다 여러 번 Buffer.Memcpy 엔진 호출로 복사했다(Arche 219.6초 장식 이동 효과 프레임의 약 18%).
        // 값은 예전 객체 초기화식과 같다(적지 않은 hi, lo, over, period 는 0).
        static void WriteMasterSlot(int masterSlot, float start, float change, float end, int sourceIndex, uint clock,
            float duration, float segStart, float segEnd, float segTarget, float over, float period, uint ease, uint scale)
        {
            ref var lc = ref gpuMasterChannels[masterSlot];
            lc.start = start; lc.change = change; lc.end = end; lc.sourceIndex = sourceIndex;
            ref var a = ref gpuMasterAnchors[masterSlot];
            a.valid = 1u; a.clock = clock;
            ref var g = ref a.segment;
            g.hi = 0f; g.lo = 0f; g.duration = duration; g.start = segStart; g.end = segEnd; g.target = segTarget;
            g.over = over; g.period = period; g.ease = ease; g.scale = scale;
        }

        static void SetMasterSlotStatic(int masterIdx, int c, float value, bool propagate=true)
        {
            int masterSlot = masterIdx * 16 + c;
            DetachMasterSlotFromSource(masterSlot);
            WriteMasterSlot(masterSlot, value, 0f, value, -1, 0u, 0f, value, value, value, 0f, 0f, 1u, (c == 5 || c == 6 || c == 12 || c == 13) ? 1u : 0u);
            if(propagate)PropagateMasterSlotToSlices(masterIdx, c, in gpuMasterChannels[masterSlot], in gpuMasterAnchors[masterSlot]);
        }

        static void SetMasterSlotAnimated(int masterIdx, int c, float start, float target, float end, GpuLiveSource src, bool isScale, bool propagate=true)
        {
            int masterSlot = masterIdx * 16 + c;
            DetachMasterSlotFromSource(masterSlot);
            float change = target - start;
            gpuMasterSlotSource[masterSlot] = src.Slot;
            src.MasterSlots.Add(masterSlot);
            WriteMasterSlot(masterSlot, start, change, end, src.Slot, (uint)src.Slot, src.Dur, start, end, target, src.Over, src.Period, (uint)src.Ease, isScale ? 1u : 0u);
            if(propagate)PropagateMasterSlotToSlices(masterIdx, c, in gpuMasterChannels[masterSlot], in gpuMasterAnchors[masterSlot]);
        }

        static void CompleteGpuLiveSource(GpuLiveSource src)
        {
            if (!src.Active) return;
#if DEV || AUTOTEST
            if(gpuClockCohorts!=null && src.ClockLease.Slot>=0)gpuClockCohorts.Release(src.ClockLease);
            src.ClockLease=ExactEaseCohorts.Lease.Invalid;
#endif
            src.Active = false;
            src.Pos = src.Dur;
            src.CurrentE = 1f;
#if !CLOCK_ARRAYS
            gpuSourceE[src.Slot] = 1f;
            gpuSourceProgress[src.Slot] = src.Dur;
#endif
            MarkGpuSourceDirty(src.Slot);
#if DEV || AUTOTEST
            UpdatePacketClock(src);
#endif
            for (int i = 0; i < src.MasterSlots.Count; i++)
            {
                int masterSlot = src.MasterSlots[i];
                if (gpuMasterSlotSource[masterSlot] != src.Slot) continue;
                gpuMasterSlotSource[masterSlot] = -1;
                float endVal = gpuMasterChannels[masterSlot].end;
                int masterIdx = masterSlot / 16, c = masterSlot % 16;
                WriteMasterSlot(masterSlot, endVal, 0f, endVal, -1, 0u, 0f, endVal, endVal, endVal, 0f, 0f, 1u, (c == 5 || c == 6 || c == 12 || c == 13) ? 1u : 0u);
                PropagateMasterSlotToSlices(masterIdx, c, in gpuMasterChannels[masterSlot], in gpuMasterAnchors[masterSlot]);
            }
            src.MasterSlots.Clear();
            gpuFreeSourceSlots.Push(src.Slot);
        }

        // Request B.1 & B.2: Advance all active sources once per frame by shared dt and evaluate double easing on CPU.
#if AUTOTEST
        internal static int SrcDebug;   // 측정 전용: 1 이면 이징을 선형으로, 2 면 소스 진행 루프를 통째로 건너뜀(화면이 틀어진다)
        internal static long SrcActiveSum, SrcFrames, PhAdvance, PhImages, PhDirty, PhUpload, PhFrames, PhAlphaItems, PhSlices, PhQ1, PhV1, PhV2, PhV3, PhV3Calls, PhV3Max;
        internal static string PhReport() { double f = 1000.0 / Stopwatch.Frequency / Math.Max(1, PhFrames); string r = "frames=" + PhFrames + " advance_ms=" + (PhAdvance * f).ToString("F5") + " images_ms=" + (PhImages * f).ToString("F5") + " dirty_ms=" + (PhDirty * f).ToString("F5") + " upload_ms=" + (PhUpload * f).ToString("F5"); r += " validate: order_tick_ms=" + (PhV1 * f).ToString("F5") + " excluded_vis_ms=" + (PhV2 * f).ToString("F5") + " full_validate_ms(avg)=" + (PhV3 * f).ToString("F5") + " full_calls=" + PhV3Calls + " full_max_ms=" + (PhV3Max * 1000.0 / Stopwatch.Frequency).ToString("F2") + " | events_loop_ms=" + (PhQ1 * f).ToString("F5") + " alpha_items_per_frame=" + ((double)PhAlphaItems / Math.Max(1, PhFrames)).ToString("F1") + " slices=" + gpuLiveSlices.Count + " calls_per_frame=" + ((double)PhSlices / Math.Max(1, PhFrames)).ToString("F2") + " alpha_checks_per_frame=" + ((double)(gpuImageAlphaChecks - phChecks0) / Math.Max(1, PhFrames)).ToString("F1") + " watching=" + gpuImageWake.Watching.Count + " pending=" + gpuImageWake.Pending.Count; phChecks0 = gpuImageAlphaChecks; PhAlphaItems = PhSlices = PhQ1 = PhV1 = PhV2 = PhV3 = PhV3Calls = PhV3Max = 0; PhAdvance = PhImages = PhDirty = PhUpload = PhFrames = 0; return r; }
        static long phChecks0;
        // 검증: 슬롯별 배열(gpuSrcMasters)이 실제 목록 길이와 같은지, 활성 목록에 없는데 활성인 슬롯이 없는지
        internal static string SrcCheck()
        {
            int bad = 0, n = 0, active = 0, inList = 0; var seen = new HashSet<int>();
            for (int i = 0; i < gpuActiveSourceSlots.Count; i++) { seen.Add(gpuActiveSourceSlots[i]); inList++; }
            for (int s = 0; s < gpuSourcePool.Length; s++)
            {
                var src = gpuSourcePool[s]; if (src == null) continue; n++;
                if (gpuSrcMasters[s] != src.MasterSlots.Count) bad++;
                if (gpuSrcActive[s]) { active++; if (!seen.Contains(s)) bad++; }
            }
            return "pool=" + n + " active_flag=" + active + " active_list=" + inList + " mismatches=" + bad;
        }
#endif
        static void AdvanceGpuLiveSources()
        {
            int fc=Time.frameCount;
            if (gpuLiveLastSourceStepFrame == fc) return;
            gpuLiveLastSourceStepFrame = fc;
            if (!ADOBase.controller || ADOBase.controller.paused || Time.timeScale == 0) return;
            float dt = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : Time.deltaTime) * DOTween.timeScale;
            if (dt < 1e-6f && dt > -1e-6f) return;
            if (!DecoBakeCore.Finite(dt) || dt <= 0f) return;
#if DEV || AUTOTEST
            gpuClockMemo?.BeginFrame();
#endif
#if AUTOTEST
            SrcActiveSum+=gpuActiveSourceSlots.Count;SrcFrames++;
            if(SrcDebug==2)return;
#endif
            for (int i = 0; i < gpuActiveSourceSlots.Count;)
            {
                int slot = gpuActiveSourceSlots[i];
                // 객체(gpuSourcePool[slot])는 끝낼 때와 시험용 분기에서만 건드린다: 슬롯별 배열만 읽어 캐시 미스를 피한다.
                if (!gpuSrcActive[slot] || gpuSrcMasters[slot] == 0)
                {
                    CompleteGpuLiveSource(gpuSourcePool[slot]);
                    int last = gpuActiveSourceSlots.Count - 1;
                    gpuActiveSourceSlots[i] = gpuActiveSourceSlots[last];
                    gpuActiveSourceSlots.RemoveAt(last);
                    continue;
                }
                // Sources created in scrVfxPlus.Update during frame F take their first Pos += dt step on frame F + 1,
                // matching DOTweenComponent.Update -> DecoAnim.UpdatePrefix ordering.
                if (gpuSrcStart[slot] >= fc)
                {
                    i++;
                    continue;
                }
#if DEV || AUTOTEST
                var src = gpuSourcePool[slot];
#endif
                float srcDur = gpuSrcDur[slot];
#if CLOCK_ARRAYS
                ref float position = ref gpuSourceProgress[slot];
                float nextPos = position + dt;
#else
                float nextPos = src.Pos + dt;
#endif
                if (nextPos >= srcDur)
                {
                    CompleteGpuLiveSource(gpuSourcePool[slot]);
                    int last = gpuActiveSourceSlots.Count - 1;
                    gpuActiveSourceSlots[i] = gpuActiveSourceSlots[last];
                    gpuActiveSourceSlots.RemoveAt(last);
                    continue;
                }
#if CLOCK_ARRAYS
                position = nextPos;
#else
                src.Pos = nextPos;
#endif
                float e;
#if DEV || AUTOTEST
                if(gpuClockCohorts!=null)
                {
                    if(!gpuClockCohorts.TryEvaluate(src.ClockLease,nextPos,out e))e=ZeroTween.Eval(src.Ease,nextPos,src.Dur,src.Over,src.Period);
                    if(gpuClockCohortVerify)
                    {
                        float original=ZeroTween.Eval(src.Ease,nextPos,src.Dur,src.Over,src.Period);gpuClockCohortCompared++;
                        if(BitConverter.SingleToInt32Bits(e)!=BitConverter.SingleToInt32Bits(original)){gpuClockCohortMismatch++;e=original;}
                    }
                }
                else if(gpuClockMemo!=null)
                {
                    e=gpuClockMemo.Evaluate((int)src.Ease,nextPos,src.Dur,src.Over,src.Period);
                    if(gpuClockMemoVerify)
                    {
                        float original=ZeroTween.Eval(src.Ease,nextPos,src.Dur,src.Over,src.Period);
                        gpuClockMemoCompared++;
                        if(BitConverter.SingleToInt32Bits(e)!=BitConverter.SingleToInt32Bits(original))
                        {gpuClockMemoMismatch++;e=original;}
                    }
                }
                else
#endif
#if AUTOTEST
                    if(SrcDebug==1)e=nextPos/srcDur;else
#endif
                    e=ZeroTween.Eval((Ease)gpuSrcEase[slot],nextPos,srcDur,gpuSrcOver[slot],gpuSrcPeriod[slot]);
#if !CLOCK_ARRAYS
                src.CurrentE = e;
#endif
                gpuSourceE[slot] = e;
#if !CLOCK_ARRAYS
                gpuSourceProgress[slot] = nextPos;
#endif
                MarkGpuSourceDirty(slot);
                i++;
            }
        }

        // Sole caller GpuLiveSkip completes preflight/PrepareGpuEffect before target undo capture.
        static void ApplyGpuLiveEffectToTarget(ffxMoveDecorationsPlus fx, int masterIdx, scrDecoration d)
        {
            bool batch=gpuEffectBatch && !GpuRecoveryTesting;
            int written=0;
            var e = gpuCurrentEvent;
            int baseIdx = gpuLiveOwnedIndices[masterIdx];
            var decRow = table.Decorations[baseIdx];
            if (e.ResetGlobalOrigin)
            {
                d.placementType = DecPlacementType.Global;
                d.startPos = new Vector2(decRow.GlobalX, decRow.GlobalY);
            }
            bool anim = e.Duration > 0f && gpuCurrentAnimSource != null;
            float easeEnd = gpuEffectCache ? gpuEffectEaseEnd : (!anim && (!float.IsNaN(e.Values[5]) || !float.IsNaN(e.Values[6]) || !float.IsNaN(e.Values[12]) || !float.IsNaN(e.Values[13])))
                ? ZeroTween.Eval((Ease)e.Ease, 1f, 1f, e.Over, e.Period)
                : 1f;
            float easeDurEnd = gpuEffectCache ? gpuEffectEaseDurEnd : anim && (!float.IsNaN(e.Values[5]) || !float.IsNaN(e.Values[6]) || !float.IsNaN(e.Values[12]) || !float.IsNaN(e.Values[13]))
                ? ZeroTween.Eval((Ease)e.Ease, e.Duration, e.Duration, e.Over, e.Period)
                : 1f;

            for (int i=0,n=gpuEffectCache?gpuEffectChannelCount:16;i<n;i++)
            {
                int c=gpuEffectCache?gpuEffectChannels[i]:i;
                float rawTarget = e.Values[c];
                if (!gpuEffectCache&&float.IsNaN(rawTarget)) continue;
                int masterSlot = masterIdx * 16 + c;
                // In DOTween/FastMove: relative target is captured BEFORE Kill(true), and start is read AFTER Kill(true) completes the previous tween.
                float currentBeforeKill = c<2 && e.RelativePosition ? EvalMasterSlotCurrent(masterSlot) : 0f;
                float afterKill = gpuMasterChannels[masterSlot].end;
                float target = rawTarget;
                if (c < 2)
                {
                    float origin = e.RelativePosition ? currentBeforeKill : (c == 0 ? d.startPos.x : d.startPos.y);
                    target = origin + rawTarget;
                }
                bool isScaleOrPar = c == 5 || c == 6 || c == 12 || c == 13;
                if (!anim)
                {
                    float finalVal = isScaleOrPar ? afterKill + (target - afterKill) * easeEnd : target;
                    SetMasterSlotStatic(masterIdx, c, finalVal,!batch);
                }
                else
                {
                    float startVal = afterKill;
                    float endVal = isScaleOrPar ? startVal + (target - startVal) * easeDurEnd : target;
                    SetMasterSlotAnimated(masterIdx, c, startVal, target, endVal, gpuCurrentAnimSource, isScaleOrPar,!batch);
                }
                written|=1<<c;
                GpuRecoveryFault("target_after_channel");
            }
            if(batch && written!=0)PropagateEffectToSlices(masterIdx,written);
            // Original FastMove constructor order, including parallax offsets
            // before pivot/rotation. Render-item order is never used here.
            if(anim)foreach(int c in gpuRecFirstChannels)
                if(!float.IsNaN(e.Values[c]))StampGpuMasterRecOrder(masterIdx,c);
        }

        static readonly int[] gpuRecFirstChannels={0,1,14,15,2,3,4,5,6,7,11,12};
        static void StampGpuMasterRecOrder(int master,int channel,long order=0,long engine=0,bool observed=true)
        {
            int n=channel==7?4:channel==12?2:1;
            if(order==0){order=DecoAnim.NextGpuCreationOrder();engine=DecoEngine.NextOrder();}
            for(int c=channel;c<channel+n;c++)
            {gpuMasterRecOrder[master*16+c]=order;gpuMasterEngineOrder[master*16+c]=engine;gpuMasterOrderObserved[master*16+c]=observed;}
        }

        static bool ChannelPositiveInWindow(DecoBakeCore.Table t, int index, int ch, double a, double b)
        {
            var track = t.Tracks[index * 16 + ch];
            float init = t.Decorations[index].Initial[ch];
            if (track.Length == 0) return init > 0f;
            int idxA = DecoBakeCore.Find(track, a);
            if (idxA < 0)
            {
                if (init > 0f) return true;
            }
            else
            {
                var s0 = track[idxA];
                double end0 = s0.T0 + (double)s0.Duration * t.Pitch / t.TweenScale;
                if (a < end0) { if (s0.Start > 0f || s0.Target > 0f || s0.End > 0f) return true; }
                else if (s0.End > 0f) return true;
            }
            for (int i = Math.Max(0, idxA); i < track.Length; i++)
            {
                var s = track[i];
                if (s.T0 > b) break;
                double end = s.T0 + (double)s.Duration * t.Pitch / t.TweenScale;
                if (end >= a && (s.Start > 0f || s.Target > 0f || s.End > 0f)) return true;
            }
            return false;
        }
        static bool VisibleInWindow(DecoBakeCore.Table t, int index, double a, double b)
            => ChannelPositiveInWindow(t, index, 10, a, b) && ChannelPositiveInWindow(t, index, 11, a, b);

        // Preparation-only locality hint, NOT an admission/culling rule. Renderer
        // creation/order and source vertex indices stay unchanged. Even a wrong
        // hint merely copies more chunks; actual alpha selects every frame.
        static double CopyLocalityHint(int index)
        {
            double a=double.PositiveInfinity,b=double.PositiveInfinity;
            for(int c=10;c<=11;c++)
            {
                double first=ChannelPositiveInWindow(table,index,c,.5,.5)? .5:double.PositiveInfinity;
                foreach(var s in table.Tracks[index*16+c])
                    if(s.T0>.5 && (s.Start>0 || s.Target>0 || s.End>0)){first=Math.Min(first,s.T0);break;}
                if(c==10)a=first;else b=first;
            }
            return Math.Max(a,b);
        }

        static SceneRenderOrder.Key CandidateSortKey(scrVisualDecoration d, SpriteRenderer r, Material m, Camera cam)
        {
            if (!r.forceRenderingOff) return GpuDecoScene.SortKey(r, m, cam, 0);
            Vector3 pos = d.pivotTrans.position;
            float distance;
            var mode = cam.transparencySortMode;
            if (mode == TransparencySortMode.Default) mode = GraphicsSettings.transparencySortMode;
            if (mode == TransparencySortMode.Default) mode = cam.orthographic ? TransparencySortMode.Orthographic : TransparencySortMode.Perspective;
            if (mode == TransparencySortMode.CustomAxis)
                distance = Vector3.Dot(pos, cam.transparencySortMode == TransparencySortMode.CustomAxis ? cam.transparencySortAxis : GraphicsSettings.transparencySortAxis);
            else
                distance = mode == TransparencySortMode.Orthographic ? Vector3.Dot(pos - cam.transform.position, cam.transform.forward) : (pos - cam.transform.position).sqrMagnitude;
            return new SceneRenderOrder.Key(SortingLayer.GetLayerValueFromID(r.sortingLayerID), r.sortingOrder,
                m ? m.renderQueue : -1, distance, m ? m.GetInstanceID() : 0, r.GetInstanceID(), 0, SceneRenderOrder.ShaderRank(m));
        }
        static string MaterialSignature(Material m)
        {
            var props = GpuDecoScene.Properties(m);
            if (props.TryGetValue("_MainTex", out var val))
            {
                int colon = val.IndexOf(':');
                if (colon >= 0) props["_MainTex"] = "tex" + val.Substring(colon);
            }
            return string.Join(";", props.Select(p => p.Key + "=" + p.Value));
        }
        static void PutVec(float[] output, int index, Vector3 v) { output[index] = v.x; output[index + 1] = v.y; output[index + 2] = v.z; }
        static Renderer[] prepSceneRenderers;   // 준비 한 번 안에서만: 장면의 모든 렌더러(꺼진 것 포함)
#if AUTOTEST
        internal static bool PrepDiag;   // 장벽 종류 진단(이름 모으기). 준비 시간을 부풀려 기본 끔
#endif
        static readonly Dictionary<int, string> placementNames = new Dictionary<int, string>();
        static string PlacementText(DecPlacementType t) { if (!placementNames.TryGetValue((int)t, out var s)) placementNames[(int)t] = s = t.ToString(); return s; }
        static GpuDecoData.Item CloneSliceItem(GpuDecoData.Item src)
        {
            return new GpuDecoData.Item
            {
                Index = src.Index, Id = src.Id, MaterialId = src.MaterialId, TextureId = src.TextureId,
                Layer = src.Layer, Order = src.Order, Flags = src.Flags, Placement = src.Placement,
                Initial = src.Initial, Actual = src.Actual, Tracks = src.Tracks,
                Anchors = new GpuDecoData.Anchor[16],
                Constants = src.Constants, Shape = src.Shape, OffsetBasis = src.OffsetBasis,
                Corners = src.Corners, UV = src.UV, World = src.World, Color = src.Color, Triangles = src.Triangles,
                RepeatX = src.RepeatX, RepeatY = src.RepeatY, WrapU = src.WrapU, WrapV = src.WrapV, BlendMode = src.BlendMode
            };
        }

        // Request B.4: Pre-playback preparation right after map open & bake ready.
        static void CompleteGpuLivePreparationBudget()
        {
            CheckGpuPrepareBudget();
            if(gpuPrepareWatch==null || !gpuPrepareWatch.IsRunning)return;
            gpuPrepareWatch.Stop();
            GpuLog("prepare_complete stage=live_prepare budget_ms=300000 elapsed_ms="
                +gpuPrepareWatch.Elapsed.TotalMilliseconds.ToString("F6",Inv));
        }
        static bool gpuLivePreparedFast;
        static void PrepareGpuLive()
        {
            var steps = PrepareGpuLiveSteps();
            try { while (steps.MoveNext()) { } }
            catch { DisposeGpuLive(); throw; }
        }
        // 나눠 하지 않을 때(PrepSliced 꺼짐)는 한 번에 끝까지 간다. 실패하면 부른 쪽이 DisposeGpuLive 를 부른다(반복기는 catch 안에서 쉴 수 없다)
        static IEnumerator PrepareGpuLiveSteps()
        {
            PrepStage("gpu_reuse_check");
            bool fast = GpuDecoPlayer.Product && Main.Config.GpuDecoFastPrepare;
            CheckGpuPrepareBudget();
            RequireLive(!GpuDecoNativeBatch.StaticCombine,"static_batch_live_not_validated; use paused storage comparison");
            RequireLive(ready && table != null && baselineObjects != null && manager != null, "decobake ready 필요");
            RequireLive(GpuDecoPlayer.Product || !string.IsNullOrEmpty(gpuBundlePath) && File.Exists(gpuBundlePath), "gpudeco bundle <path> 필요");
            if (!gpuRecoveryBlocked && gpuLivePrepared && gpuLivePreparedFast == fast && gpuRenderMergePrepared==gpuRenderMergePrepare && ReferenceEquals(gpuPreparedScope,gpuScope) && gpuLivePreparedStatic==GpuDecoNativeBatch.StaticCombine && gpuLivePreparedBounds==GpuDecoNativeBatch.RestoreSortBounds && gpuLivePreparedMasked==GpuDecoCopy.MaskedEnabled && gpuLivePreparedEight==GpuDecoCopy.EightUavEnabled && gpuLivePreparedCopy==GpuDecoCopy.Enabled && gpuLivePreparedNative==GpuDecoNativeBatch.Enabled && gpuLiveManager == manager && ReferenceEquals(gpuLiveBaseline, baselineObjects) && gpuLiveBundleKey == gpuBundlePath)
            {
                CompleteGpuLivePreparationBudget();
                GpuLog("prepare_ms=" + gpuLivePrepareMs.ToString("F6", Inv) + " phase=live_prepare_cached slices=" + gpuLiveSlices.Count
                    + " owned_union=" + gpuLiveOwnedRenderers.Length);
                yield break;
            }
            PrepStage("gpu_reset");
            DisposeGpuLive();
            var timer = Stopwatch.StartNew();
            PrepStage("flush_lazy_sprites");
            LazySprite.FlushAll();
            InvisibleSkip.ApplyAllLazy();
            PrepStage("baseline_and_camera");
            ValidateBaseline();
            RequireLive(SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && SystemInfo.supportsComputeShaders, "D3D11 compute required");
            var cam = GpuDecoScene.FindMain(); var camy = ADOBase.controller ? ADOBase.controller.camy : null;
            RequireLive(cam && cam.orthographic && camy, "orthographic camera required");
            var mode = cam.transparencySortMode;
            if (mode == TransparencySortMode.Default) mode = GraphicsSettings.transparencySortMode;
            var axis = mode == TransparencySortMode.CustomAxis
                ? (cam.transparencySortMode == TransparencySortMode.CustomAxis ? cam.transparencySortAxis : GraphicsSettings.transparencySortAxis)
                : cam.transform.forward;
            RequireLive(Mathf.Abs(axis.x) < 1e-6f && Mathf.Abs(axis.y) < 1e-6f && Mathf.Abs(axis.z) > 0, "Z sorting axis required");
            RequireLive(manager.transform.position == Vector3.zero && manager.transform.rotation == Quaternion.identity && manager.transform.lossyScale == Vector3.one, "manager transform must be identity");
            {
                PrepStage("bundle_and_compute");
                gpuLiveBundle = GpuDecoPlayer.Product ? TakeEarlyBundle() ?? LoadPlayerGpuBundle() : AssetBundle.LoadFromFile(Path.GetFullPath(gpuBundlePath));
                RequireLive(gpuLiveBundle, "bundle load failed");
                gpuLiveShader = gpuLiveBundle.LoadAsset<ComputeShader>("Assets/Shaders/GpuDeco.compute");
                RequireLive(gpuLiveShader, "compute asset missing");
                gpuLiveRoot = new GameObject("GpuDeco.Live") { hideFlags = HideFlags.HideAndDontSave };
                Application.quitting-=OnGpuLiveQuit;
                Application.quitting+=OnGpuLiveQuit;
                gpuLiveCamera = cam;
                gpuLiveZoomFactor = ADOBase.customLevel != null && ADOBase.customLevel.levelData != null
                    ? ADOBase.customLevel.levelData.camZoom / 100f : 1f;
                if (gpuLiveZoomFactor == 0f) gpuLiveZoomFactor = 1f;
                var ct = camy.transform;
                float camScale = camy.camobj.orthographicSize * .2f / gpuLiveZoomFactor;
                float[] camInit = { ct.position.x, ct.position.y, ct.eulerAngles.z, camScale };
                float ppw = Mathf.Max(cam.pixelHeight / (2 * cam.orthographicSize), cam.pixelWidth / (2 * cam.orthographicSize * cam.aspect));
                string fp = GpuDecoPlayer.Product ? "player" : TableFingerprint(); // 지문은 내보내기·스냅샷 검증용이라 제품에서는 건너뜀(SHA256 스트림 약 5초)

#if DEV || AUTOTEST
                var blockCensus = new LiveDeco.BlockCensus();
#else
                var blockCensus = new GpuDecoScene.BlockCensus();
#endif
                // 장면에 정렬 그룹이 하나도 없으면(꺼진 것 포함) 렌더러마다 부모를 거슬러 찾는 GetComponentInParent 는 늘 null 이다.
                bool anySortingGroup = UnityEngine.Object.FindObjectsByType<SortingGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length > 0;
                blockCensus.NoSortingGroup = !anySortingGroup;
                var protoItems = new Dictionary<int, GpuDecoData.Item>();
                var sliceMasks = new Dictionary<int, int>();
                var candidateByRenderer = new Dictionary<int, int>();
                var rejectCounts = new SortedDictionary<string, int>();
                int sliceCount = gpuScope.Starts.Length, windowCandidates = 0;
                if (PrepDue()) yield return null;
                PrepStage("image_admission_and_trim");
#if AUTOTEST || GPUDECO
                PrepareGpuImageAdmission();
                PrecomputeAllTrimBounds();
#endif
                {
                    long refs = 0; if (table.InputEvents != null) foreach (var e in table.InputEvents) if (e.Targets != null) refs += e.Targets.Length;
                    DrawCollapsePolicy.SplitNow = DrawCollapsePolicy.RunLodSplit && Main.Config.RunLod
                        && baselineObjects.Length < DrawCollapsePolicy.SplitAllDecos;   // 이벤트 대상 수는 DD(20.8만)·Exit(17.1만)도 커서 기준에서 뺐다
                    if (DrawCollapsePolicy.RunLodSplit && Main.Config.RunLod) Lg.I("[GPU 장식] RunLod 와 나눠 맡기: " + (DrawCollapsePolicy.SplitNow ? "나눔" : "전부 맡음") + " (장식 " + baselineObjects.Length + "개, 이벤트 대상 " + refs + ")");
                }
                if (PrepDue()) yield return null;
                PrepStage("candidate_admission");
                var spriteQuads = new Dictionary<int, SpriteQuad>();   // 같은 그림을 쓰는 장식이 많다: 꼭짓점·UV·면 배열을 장식마다 새로 받지 않는다
                var repeats = new Dictionary<int, Vector2>();
                for (int index = 0; index < baselineObjects.Length; index++)
                {
                    if ((index & 63) == 0 && PrepDue()) yield return null;
                    if (table.Decorations[index].Reasons.Count != 0) continue;
#if AUTOTEST || GPUDECO
                    if(!GpuImageAdmit(index))continue;
#endif
                    int mask = 0;
                    for (int s = 0; s < sliceCount; s++)
                        if (gpuScope.WholeSong || VisibleInWindow(table, index, gpuScope.Starts[s] - 0.25, gpuScope.Ends[s] + 0.25))
                            mask |= 1 << s;
                    if (mask == 0) continue;
                    windowCandidates++;
                    var d = baselineObjects[index] as scrVisualDecoration;
                    if (!d || (d.parallax.clampToScreen && !DrawCollapsePolicy.ScreenFixed))
                    {
                        rejectCounts.TryGetValue("clamp-or-null", out int rc0); rejectCounts["clamp-or-null"] = rc0 + 1;
                        continue;
                    }
                    string liveWhy =
#if DEV || AUTOTEST
                        !GpuDecoPlayer.Product ? LiveDecoRenderer.LiveGpuReason(d, cam, manager, blockCensus) :
#endif
                        GpuDecoScene.LiveGpuReason(d, cam, manager, blockCensus, fast);
                    if (liveWhy != null)
                    {
                        rejectCounts.TryGetValue(liveWhy, out int rc1); rejectCounts[liveWhy] = rc1 + 1;
                        continue;
                    }
                    var r = d.spriteRenderer; var sp = r.sprite;
                    int spriteId = sp.GetInstanceID();
                    if (!spriteQuads.TryGetValue(spriteId, out var quad))
                    {
                        quad = new SpriteQuad { Corners = sp.vertices, UV = sp.uv, Texture = sp.texture };
                        var tri = sp.triangles;
                        if (quad.Corners.Length == 4 && quad.UV.Length == 4 && tri.Length == 6)
                        {
#if AUTOTEST || GPUDECO
                            TryTrimRawQuad(quad.Texture, ref quad.Corners, ref quad.UV);
#endif
                            quad.Triangles = Array.ConvertAll(tri, x => (int)x);
                            quad.TextureId = quad.Texture.GetInstanceID();
                            quad.WrapU = quad.Texture.wrapModeU == TextureWrapMode.Repeat; quad.WrapV = quad.Texture.wrapModeV == TextureWrapMode.Repeat;
                        }
                        spriteQuads.Add(spriteId, quad);
                    }
                    if (quad.Triangles == null) continue;
                    var cornerSrc = quad.Corners; var uvSrc = quad.UV;
                    var itemMaterial = r.sharedMaterial; int itemMaterialId = itemMaterial.GetInstanceID();
                    if (!repeats.TryGetValue(itemMaterialId, out var repeat)) repeats.Add(itemMaterialId, repeat = new Vector2(GpuDecoBlend.EffectiveRepeat(r, "RepeatX"), GpuDecoBlend.EffectiveRepeat(r, "RepeatY")));
                    var geometry = LiveDecoGeometry.Capture(d.pivotTrans, d.childTransform, r.transform, cornerSrc, r.flipX, r.flipY);
                    if (geometry == null) continue;
                    var ts = d.scaleMultiplier * d.textureScaleMultiplier;
                    if (ts.x == 0 || ts.y == 0 || d.textureScaleMultiplier.x == 0 || d.textureScaleMultiplier.y == 0) continue;
                    var item = new GpuDecoData.Item
                    {
                        Index = index, Id = d.GetInstanceID(), MaterialId = itemMaterialId, TextureId = quad.TextureId,
                        Layer = r.sortingLayerID, Order = r.sortingOrder, Placement = PlacementText(d.placementType),
                        Flags = (d.lockScale ? 1 : 0) | (d.lockRotation ? 2 : 0) | (d.parallax.dontAlterX ? 4 : 0) | (d.parallax.dontAlterY ? 8 : 0) | (r.flipX ? 16 : 0) | (r.flipY ? 32 : 0)
                            | (DrawCollapsePolicy.ScreenFixed && d.parallax.clampToScreen ? 128 : 0) | (DrawCollapsePolicy.ScreenFixed && d.placementType == DecPlacementType.CameraAspect ? 256 : 0),
                        Constants = new[] { ts.x, ts.y, d.textureScaleMultiplier.x, d.textureScaleMultiplier.y, d.startRot, d.croppedPivotOffset.x, d.croppedPivotOffset.y, d.pivotTrans.position.z },
                        Initial = (float[])table.Decorations[index].Initial.Clone(),
                        Triangles = (int[])quad.Triangles.Clone(),
                        RepeatX = repeat.x, RepeatY = repeat.y,
                        WrapU = quad.WrapU, WrapV = quad.WrapV, BlendMode = GpuDecoBlend.ItemMode(d, r)
                    };
                    // Live G2 never binary-searches Tracks on GPU; pass empty Tracks to save VRAM and guarantee 0 fallback searches.
                    for (int ch = 0; ch < 16; ch++) item.Tracks[ch] = Array.Empty<DecoBakeCore.Segment>();
                    var corners = cornerSrc; var uv = uvSrc;
                    for (int v = 0; v < 4; v++)
                    {
                        PutVec(item.Shape, v * 3, geometry.Shape[v]);
                        item.Corners[v * 2] = corners[v].x; item.Corners[v * 2 + 1] = corners[v].y;
                        item.UV[v * 2] = uv[v].x; item.UV[v * 2 + 1] = uv[v].y;
                    }
                    var origin = geometry.Offset(Vector2.zero); PutVec(item.OffsetBasis, 0, origin);
                    PutVec(item.OffsetBasis, 3, geometry.Offset(Vector2.right) - origin);
                    PutVec(item.OffsetBasis, 6, geometry.Offset(Vector2.up) - origin);
                    protoItems.Add(index, item);
                    gpuScope.CheckItemBudget(protoItems.Count);
                    sliceMasks.Add(index, mask);
                    candidateByRenderer.Add(r.GetInstanceID(), index);
                }

                if (PrepDue()) yield return null;
                PrepStage("renderer_scan_and_signatures");
                // Native independent runs have one item. Only multi-item runs and
                // research render merging compare material signatures.
                bool independentFast = fast && GpuDecoNativeBatch.Enabled && !gpuRenderMergePrepare;
                var sigCache = independentFast ? null : new Dictionary<int, string>();
                var sharedMaterials = fast ? new List<Material>(1) : null;
                var auxiliaryOwners = new Dictionary<int, int>();
                if (gpuRenderMergePrepare || gpuCollapsePrepare) foreach (int index in protoItems.Keys)
                {
                    var d = (scrVisualDecoration)baselineObjects[index];
                    // Admission excludes mesh mode, filters, masks and editor
                    // borders. Keep all other hidden renderer types as barriers.
                    foreach (var auxiliary in new Renderer[] { d.meshRenderer, d.bordersRenderer, d.hitboxRenderer })
                        if (auxiliary && auxiliary != d.spriteRenderer)
                            auxiliaryOwners.Add(auxiliary.GetInstanceID(), index);
                }
                var masterRows = new List<GpuLiveRow>();
                var sceneRenderers = Resources.FindObjectsOfTypeAll<Renderer>();
                int scanned = 0;
                foreach (var r in sceneRenderers)
                {
                    if ((++scanned & 63) == 0 && PrepDue()) yield return null;
                    // Merged runs must also respect currently hidden barriers:
                    // a CPU decoration can wake later inside this time window.
                    if (!r || !r.gameObject.scene.IsValid() || (!(gpuRenderMergePrepare || gpuCollapsePrepare) && (!r.enabled || !r.gameObject.activeInHierarchy))
                        || (cam.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                    int candIdx;
                    bool isOwned = candidateByRenderer.TryGetValue(r.GetInstanceID(), out candIdx) && r.gameObject.activeInHierarchy;
                    if (!isOwned && r.forceRenderingOff && !(gpuRenderMergePrepare || gpuCollapsePrepare)) continue;
                    if (anySortingGroup && r.GetComponentInParent<SortingGroup>()) continue;
                    IReadOnlyList<Material> materials;
                    if (sharedMaterials != null)
                    {
                        r.GetSharedMaterials(sharedMaterials);
                        materials = sharedMaterials;
                    }
                    else materials = r.sharedMaterials;
                    if (materials == null) continue;
                    for (int slot = 0; slot < materials.Count; slot++)
                    {
                        var m = materials[slot];
                        if (!m || m.renderQueue <= 2500) continue;
                        if (isOwned && slot > 0) continue;
                        string sig = "";
                        if (isOwned && sigCache != null)
                        {
                            int matId = m.GetInstanceID();
                            if (!sigCache.TryGetValue(matId, out sig)) { sig = MaterialSignature(m); sigCache.Add(matId, sig); }
                        }
                        var key = isOwned
                            ? CandidateSortKey((scrVisualDecoration)baselineObjects[candIdx], (SpriteRenderer)r, m, cam)
                            : GpuDecoScene.SortKey(r, m, cam, slot);
                        int auxiliaryOwner;
                        if (!auxiliaryOwners.TryGetValue(r.GetInstanceID(), out auxiliaryOwner)) auxiliaryOwner = -1;
                        masterRows.Add(new GpuLiveRow { R = r, M = m, Item = isOwned ? candIdx : -1,
                            AuxiliaryOwner = auxiliaryOwner, Key = key, Signature = sig });
                    }
                }
                if (PrepDue()) yield return null;
                PrepStage("painter_sort");
                masterRows.Sort((a, b) => a.Key.CompareTo(b.Key));
                if (PrepDue()) yield return null;
                PrepStage("row_demotions_and_compaction");
                if(gpuCollapsePrepare && DrawCollapsePolicy.PartialMaskAdmit)
                {
                    DemotePerItemPrepareRows(masterRows,protoItems,null); if (PrepDue()) yield return null;
                    DemoteTieExcludedRows(masterRows); if (PrepDue()) yield return null;
                    DemoteSharedGrabRows(masterRows,protoItems); if (PrepDue()) yield return null;
                    DemoteDirectTextureOverflowRows(masterRows,null); if (PrepDue()) yield return null;
                }
                var collapseRows=gpuCollapsePrepare?new List<GpuLiveRow>(masterRows):null;
                if(gpuRenderMergePrepare)for(int i=1;i<masterRows.Count;i++)
                    RequireLive(!masterRows[i-1].Key.SameMaterialTie(masterRows[i].Key)
                        || masterRows[i-1].Item<0 && masterRows[i].Item<0,"rendermerge ambiguous material tie before barrier compaction");
                // Compact consecutive non-owned barrier rows so slice construction does not copy 30,000 barriers 9 times
                var compactedRows = new List<GpuLiveRow>(protoItems.Count * 2 + 16);
                for (int i = 0; i < masterRows.Count; i++)
                {
                    if (masterRows[i].Item < 0 && masterRows[i].AuxiliaryOwner < 0 && compactedRows.Count > 0
                        && compactedRows[compactedRows.Count - 1].Item < 0 && compactedRows[compactedRows.Count - 1].AuxiliaryOwner < 0)
                        continue;
                    compactedRows.Add(masterRows[i]);
                }
                masterRows = compactedRows;
                GpuLog("live_prepare_candidates window_visible=" + windowCandidates + " admitted=" + protoItems.Count
                    + " rejects=" + (rejectCounts.Count == 0 ? "none" : string.Join(",", rejectCounts.Select(kv => kv.Key + ":" + kv.Value))));

                if(!AcceptGpuOwnedCount(masterRows.Count(r=>r.Item>=0)))yield break;
#if AUTOTEST || GPUDECO
                if(collapseRows!=null)PreflightPlayerImageCoverage(collapseRows);
#endif
                PrepStage("texture_coverage");
                if (PrepDue()) yield return null;
                PrepStage("master_arrays");
                var ownedIndices = new List<int>();
                var ownedRenderers = new List<SpriteRenderer>();
                var baselineToMaster = new Dictionary<int, int>();
                gpuLiveOwnedSet.Clear(); GpuOwnedVersion++;
                gpuLiveOwnedVisuals.Clear();
                gpuLiveMasterByDeco.Clear();
                var masterDepths = new List<int[]>();
                foreach (var row in masterRows)
                {
                    if (row.Item < 0) continue;
                    int masterIdx = ownedIndices.Count;
                    var vd = (scrVisualDecoration)baselineObjects[row.Item];
                    baselineToMaster[row.Item] = masterIdx;
                    ownedIndices.Add(row.Item);
                    ownedRenderers.Add(vd.spriteRenderer);
                    gpuLiveOwnedSet.Add(vd); GpuOwnedVersion++;
                    gpuLiveOwnedVisuals.Add(vd);
                    gpuLiveMasterByDeco[vd] = masterIdx;
                    masterDepths.Add(g1DepthSets.TryGetValue(vd, out var depthSet) && depthSet.Count > 1 ? depthSet.OrderBy(x => x).ToArray() : null);
                }
                gpuMasterDepths = masterDepths.ToArray();
                gpuLiveOwnedIndices = ownedIndices.ToArray();
                gpuLiveOwnedRenderers = ownedRenderers.ToArray();
                gpuLiveOriginalOff = new bool[gpuLiveOwnedRenderers.Length];
                gpuLiveExternalOff = new bool[gpuLiveOwnedRenderers.Length];
                gpuLiveEnabledOff = new bool[gpuLiveOwnedRenderers.Length];
                int masterCount = gpuLiveOwnedIndices.Length;
                gpuMasterChannels = new LiveChannel[masterCount * 16];
                gpuMasterAnchors = new Anchor[masterCount * 16];
                gpuMasterSlotSource = new int[masterCount * 16];
                gpuMasterRecOrder=new long[masterCount*16];gpuMasterEngineOrder=new long[masterCount*16];
                gpuMasterOrderObserved=new bool[masterCount*16];
                for (int i = 0; i < gpuMasterSlotSource.Length; i++) gpuMasterSlotSource[i] = -1;
                gpuLiveMasterToSliceItem = new int[masterCount][];
                for (int m = 0; m < masterCount; m++)
                {
                    gpuLiveMasterToSliceItem[m] = new int[sliceCount];
                    for (int s = 0; s < sliceCount; s++) gpuLiveMasterToSliceItem[m][s] = -1;
                }
                ResetGpuLiveSourcePool();

                bool deferNativeCopy = independentFast && gpuCollapsePrepare && GpuDecoCopy.Enabled && GpuDecoCopy.MaskedEnabled;
                var runScratch = independentFast ? new IndependentRunScratch() : null;
                int copyKernel = gpuLiveShader.FindKernel("CopyRun");
                int totalRuns = 0, totalSubmeshes = 0;
                for (int s = 0; s < sliceCount; s++)
                {
                    if (PrepDue()) yield return null;
                    PrepStage("slice_items");
                    int bit = 1 << s;
                    var sliceRows = new List<GpuLiveRow>();
                    var sliceItems = new List<GpuDecoData.Item>();
                    var sliceMasters = new List<int>();
                    foreach (var row in masterRows)
                    {
                        if (row.Item < 0)
                        {
                            sliceRows.Add(new GpuLiveRow { R = row.R, M = row.M, Item = -1, Key = row.Key, Signature = row.Signature });
                        }
                        else if ((sliceMasks[row.Item] & bit) != 0)
                        {
                            int newIdx = sliceItems.Count;
                            int masterIdx = baselineToMaster[row.Item];
                            gpuLiveMasterToSliceItem[masterIdx][s] = newIdx;
                            sliceMasters.Add(masterIdx);
                            // 구간이 하나면(곡 전체) 원본을 그대로 쓴다: 이 뒤로 원본을 읽는 곳이 없다
                            var cloned = sliceCount == 1 ? protoItems[row.Item] : CloneSliceItem(protoItems[row.Item]);
                            for (int ch = 0; ch < 16; ch++)
                            {
                                float initVal = cloned.Initial[ch];
                                cloned.Anchors[ch] = new GpuDecoData.Anchor
                                {
                                    Valid = true, Clock = -1,
                                    Segment = new DecoBakeCore.Segment { Duration = 0f, Start = initVal, End = initVal, Target = initVal, Ease = 1, IsScale = (ch == 5 || ch == 6) }
                                };
                            }
                            sliceItems.Add(cloned);
                            sliceRows.Add(new GpuLiveRow { R = row.R, M = row.M, Item = newIdx, Key = row.Key, Signature = row.Signature });
                        }
                    }
                    var slice = new GpuLiveSlice
                    {
                        Start = gpuScope.Starts[s],
                        End = gpuScope.Ends[s],
                        MasterItems = sliceMasters.ToArray()
                    };
                    // Own every allocation from this point, including a failed
                    // GPU constructor or mesh build before native registration.
                    gpuLiveSlices.Add(slice);
                    slice.InitChannels(sliceItems.Count * 16);
                    if (PrepDue()) yield return null;
                    if (sliceItems.Count > 0)
                    {
                        slice.Data = new GpuDecoData
                        {
                            RawTime = gpuScope.WholeSong ? 0 : gpuScope.Starts[s], BakeTime = gpuScope.WholeSong ? 0 : gpuScope.Starts[s], Pitch = table.Pitch, TweenScale = table.TweenScale,
                            PixelsPerWorld = ppw, Frame = Time.frameCount, Awake = sliceItems.Count, Supported = table.Supported,
                            Fingerprint = fp, Camera = (float[])camInit.Clone(), Items = sliceItems.ToArray(),
                            Sources = new GpuDecoData.SourceClock[MaxLiveSources]
                        };
                        for (int k = 0; k < MaxLiveSources; k++)
                            slice.Data.Sources[k] = new GpuDecoData.SourceClock { Id = k + 1, StartFrame = 0, StartSong = 0, Progress = 0f };
                        slice.Gpu = new GpuDecoGpu(gpuLiveShader, slice.Data, MaxLiveSources) { UseAnchors = true, UseLiveMode = true };
                        PrepStage("independent_meshes");
                        slice.Commands = new CommandBuffer { name = "GpuDeco.Live copy slice " + s };
                        slice.Commands.SetComputeBufferParam(gpuLiveShader, copyKernel, "_CopySource", slice.Gpu.VertexBuffer);
                        slice.Commands.SetComputeIntParam(gpuLiveShader, "_CopyQuantizeColor", 1);
                        bool spares = SpareOnDemand && GpuDecoPlayer.Product && deferNativeCopy && collapseRows != null && sliceCount == 1;
                        if (spares) ReserveSpares(slice, sliceRows, copyKernel, runScratch);
                        for (int a = 0; !spares && a < sliceRows.Count;)
                        {
                            if (sliceRows[a].Item < 0) { a++; continue; }
                            int b = a + 1;
                            while (!GpuDecoNativeBatch.Enabled && b < sliceRows.Count && sliceRows[b].Item >= 0 && sliceRows[a].Key.SameBucket(sliceRows[b].Key)
                                && sliceRows[a].R.gameObject.layer == sliceRows[b].R.gameObject.layer) b++;
                            float z = slice.Data.Items[sliceRows[a].Item].Constants[7];
                            slice.SubmeshCount += BuildLiveRun(slice, sliceRows, a, b, copyKernel, z, scratch: runScratch);
                            slice.RunCount++;
                            a = b;
                        }
                        totalRuns += slice.RunCount;
                        totalSubmeshes += slice.SubmeshCount;
                        if (GpuDecoCopy.Enabled && !deferNativeCopy) PrepareLiveNativeCopy(slice, false);
                    }
                }
                if (PrepDue()) yield return null;
                PrepStage("merge_setup");
                PrepareGpuMerge(masterRows);
                if (collapseRows != null)
                {
                    prepSceneRenderers = sceneRenderers;
                    try { var collapse = PrepareDrawCollapse(collapseRows); while (collapse.MoveNext()) yield return null; } finally { prepSceneRenderers = null; }
                    if (PrepDue()) yield return null;
                    if (gpuLiveSlices[0].SpareRows != null) { PrepStage("spare_renderers"); PrepareSpares(); }
                    else if (deferNativeCopy) PrepareLiveNativeCopy(gpuLiveSlices[0], gpuCollapseTextureFallbackCount > 0);
                    else if (GpuDecoPlayer.Product) ReorderCopyForFallback();
                }
                PrepStage("publish_gpu_prepare");
                CompleteGpuLivePreparationBudget();
                gpuLiveManager = manager;
                gpuLiveBaseline = baselineObjects;
                gpuLiveBundleKey = gpuBundlePath;
                gpuLivePrepared = true;
                gpuLivePreparedFast = fast;
#if DEV || AUTOTEST
                if(gpuPacketMode!=0)CompileGpuPackets();
#endif
                gpuRecoveryBlocked=false;
                gpuPreparedScope = gpuScope;
                gpuLivePreparedNative=GpuDecoNativeBatch.Enabled;
                gpuLivePreparedStatic=GpuDecoNativeBatch.StaticCombine;gpuLivePreparedBounds=GpuDecoNativeBatch.RestoreSortBounds;
                gpuLivePreparedCopy=GpuDecoCopy.Enabled;
                gpuLivePreparedEight=GpuDecoCopy.EightUavEnabled;
                gpuLivePreparedMasked=GpuDecoCopy.MaskedEnabled;
                gpuLivePrepareMs = timer.Elapsed.TotalMilliseconds;
                GpuLog("prepare_ms=" + gpuLivePrepareMs.ToString("F6", Inv) + " phase=live_prepare slices=" + gpuLiveSlices.Count
                    + " owned_union=" + gpuLiveOwnedRenderers.Length + " total_runs=" + totalRuns + " total_submeshes=" + totalSubmeshes
                    + " live_kernel=" + (gpuLiveSlices.Count > 0 && gpuLiveSlices[0].Gpu != null && gpuLiveSlices[0].Gpu.HasNativeLiveKernel ? "EvaluateLive_sourceE" : "Evaluate_anchored_no_bsearch")
                    +" native_sort="+gpuLivePreparedNative+" native_copy="+gpuLivePreparedCopy+" eight_uav="+gpuLivePreparedEight+" static_batch="+gpuLivePreparedStatic
                    +" scope="+(gpuScope.WholeSong?"song_union":"reference")+" item_limit="+GpuDecoScopePlan.SongItemLimit+" masked_copy="+gpuLivePreparedMasked);
            }
        }

        static void PrepareLiveNativeCopy(GpuLiveSlice slice, bool fallbackFirst)
        {
            RequireLive(GpuDecoNativeBatch.Enabled && !GpuDecoNativeBatch.StaticCombine, "native copy requires independent renderers");
            RegisterLiveNativeCopy(slice, GpuDecoCopy.MaskedEnabled ? LiveCopyOrder(slice, fallbackFirst) : null, fallbackFirst);
        }

        static int[] LiveCopyOrder(GpuLiveSlice slice, bool fallbackFirst)
        {
            PrepStage(fallbackFirst ? "native_fallback_order" : "native_copy_order");
            var order = Enumerable.Range(0, slice.Data.Items.Length)
                .OrderBy(i => CopyLocalityHint(slice.Data.Items[i].Index)).ThenBy(i => i).ToArray();
            return fallbackFirst
                ? order.Where(i => gpuCollapseTextureFallback[i]).Concat(order.Where(i => !gpuCollapseTextureFallback[i])).ToArray()
                : order;
        }

        static void RegisterLiveNativeCopy(GpuLiveSlice slice, int[] order, bool fallbackFirst)
        {
            int count = slice.Data.Items.Length;
            if (order != null) slice.CopyMask = new GpuDecoCopyMask(count, order);
            PrepStage(fallbackFirst ? "native_fallback_register" : "native_copy_register");
            slice.NativeCopy = GpuDecoCopy.TryCreate(gpuLiveShader, slice.Gpu.VertexBuffer, slice.Buffers, count * 4, order);
            RequireLive(slice.NativeCopy != null, "native copy unavailable: " + GpuDecoCopy.Status);
        }

        // Unity copies these inputs during mesh and renderer setup. Each run
        // still has its original mesh, vertex buffer, renderer and sort key.
        sealed class IndependentRunScratch
        {
            internal readonly List<KeyValuePair<int, int>> Groups = new List<KeyValuePair<int, int>>(1);
            internal readonly VertexAttributeDescriptor[] Layout = {
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2)
            };
            internal readonly Vertex[] Vertices = new Vertex[4];
            internal readonly int[] Indices = new int[6];
            internal readonly Material[] Materials = new Material[1];
            internal readonly MaterialPropertyBlock Properties = new MaterialPropertyBlock();
            internal readonly int RendererColor = Shader.PropertyToID("_RendererColor"), Flip = Shader.PropertyToID("_Flip");
        }

        static int BuildLiveRun(GpuLiveSlice slice, List<GpuLiveRow> rows, int a, int b, int copyKernel, float z
#if DEV || AUTOTEST
            , MergeWindow merge=null
#endif
            , IndependentRunScratch scratch = null
            )
        {
#if DEV || AUTOTEST
            bool mapped = merge != null;
#else
            const bool mapped = false;
#endif
            var first = rows[a]; int count = b - a;
            var groups = scratch?.Groups ?? new List<KeyValuePair<int, int>>();
            groups.Clear();
            for (int n = 0; n < count;)
            {
                int start = n;
                int texId = slice.Data.Items[rows[a + start].Item].TextureId;
                string sig = rows[a + start].Signature;
                n++;
                while (n < count
                    && slice.Data.Items[rows[a + n].Item].TextureId == texId
                    && rows[a + n].Signature == sig) n++;
                groups.Add(new KeyValuePair<int, int>(start, n - start));
            }
            var mesh = new Mesh { name = "GpuDeco.Live run", indexFormat = IndexFormat.UInt32, vertexBufferTarget = GraphicsBuffer.Target.Raw };
            slice.Meshes.Add(mesh);
            mesh.SetVertexBufferParams(count * 4, scratch?.Layout ?? new[] {
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2) });
            mesh.SetVertexBufferData(scratch?.Vertices ?? new Vertex[count * 4], 0, 0, count * 4);
            mesh.subMeshCount = groups.Count;
            for (int g = 0; g < groups.Count; g++)
            {
                int start = groups[g].Key, len = groups[g].Value;
                var indices = scratch?.Indices ?? new int[len * 6];
                for (int k = 0; k < len; k++)
                {
                    var tri = slice.Data.Items[rows[a + start + k].Item].Triangles;
                    int baseVertex = (start + k) * 4;
                    for (int t = 0; t < 6; t++) indices[k * 6 + t] = tri[t] + baseVertex;
                }
                mesh.SetIndices(indices, MeshTopology.Triangles, g, false);
            }
            Vector3 sortCenter = first.R.bounds.center;
            var sr = first.R as SpriteRenderer;
            if (sr && sr.spriteSortPoint == SpriteSortPoint.Pivot) sortCenter = first.R.transform.position;
            mesh.bounds = new Bounds(sortCenter, new Vector3(2000000, 2000000, 0));
            mesh.UploadMeshData(!mapped);
            var buffer = mesh.GetVertexBuffer(0);
            slice.Buffers.Add(buffer);
            var go = new GameObject("GpuDeco.Live run") { hideFlags = HideFlags.HideAndDontSave, layer = first.R.gameObject.layer };
            go.transform.SetParent(gpuLiveRoot.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.enabled = false;
            slice.Renderers.Add(renderer);
            if (scratch == null) renderer.sharedMaterials = groups.Select(g => rows[a + g.Key].M).ToArray();
            else
            {
                scratch.Materials[0] = first.M;
                renderer.sharedMaterials = scratch.Materials;
            }
            if(mapped)
            {
                var mats=renderer.sharedMaterials;
                for(int i=1;i<mats.Length;i++)RequireLive(mats[i-1].GetInstanceID()<mats[i].GetInstanceID(),"merge submesh material IDs must increase strictly");
            }
            renderer.sortingLayerID = first.R.sortingLayerID;
            renderer.sortingOrder = first.R.sortingOrder;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            for (int g = 0; g < groups.Count; g++)
            {
                var props = scratch?.Properties ?? new MaterialPropertyBlock();
                var sprite = (SpriteRenderer)rows[a + groups[g].Key].R;
                if (scratch == null)
                {
                    props.SetTexture("_MainTex", sprite.sprite.texture);
                    props.SetColor("_RendererColor", Color.white);
                    props.SetVector("_Flip", Vector4.one);
                }
                else
                {
                    props.SetTexture(MaterialPropertyIds.P_MainTex, sprite.sprite.texture);
                    props.SetColor(scratch.RendererColor, Color.white);
                    props.SetVector(scratch.Flip, Vector4.one);
                }
                renderer.SetPropertyBlock(props, g);
            }
#if DEV || AUTOTEST
            if(mapped)
            {
                var map=new uint[count*4];
                for(int n=0;n<count;n++)for(int k=0;k<4;k++)map[n*4+k]=(uint)(rows[a+n].Item*4+k);
                var mapBuffer=new GraphicsBuffer(GraphicsBuffer.Target.Structured,map.Length,4);slice.Buffers.Add(mapBuffer);mapBuffer.SetData(map);
                merge.Maps.Add(mesh, new MergeMap { Buffer=mapBuffer, Values=map, Renderer=renderer });
                slice.Commands.SetComputeBufferParam(gpuLiveShader,copyKernel,"_CopyMap",mapBuffer);
            }
#endif
            slice.Commands.SetComputeIntParam(gpuLiveShader, "_CopyFirstVertex", first.Item * 4);
            slice.Commands.SetComputeIntParam(gpuLiveShader, "_CopyVertexCount", count * 4);
            slice.Commands.SetComputeBufferParam(gpuLiveShader, copyKernel, "_Vertices", buffer);
            slice.Commands.DispatchCompute(gpuLiveShader, copyKernel, (count * 4 + 63) / 64, 1, 1);
            return groups.Count;
        }

        static int FindGpuLiveSlice(double time)
        {
            if (gpuLiveSlices.Count == 0) return -1;
            if (gpuScope.Find(time)<0) return -1;
            if (gpuLiveCurrentSlice >= 0 && gpuLiveCurrentSlice < gpuLiveSlices.Count)
            {
                var cur = gpuLiveSlices[gpuLiveCurrentSlice];
                if (time >= cur.Start && time < cur.End) return gpuLiveCurrentSlice;
            }
            for (int i = 0; i < gpuLiveSlices.Count; i++)
                if (time >= gpuLiveSlices[i].Start && time < gpuLiveSlices[i].End) return i;
            return -1;
        }

        // Request B.1: Frame loop executing once per frame at scrDecorationManager.LateUpdate postfix (TightLate.ManagerEnd).
        static void DispatchGpuLiveSlice(double time)
        {
            GpuRecoveryFault("render_before");
#if AUTOTEST
            long t0 = Stopwatch.GetTimestamp();
#endif
            int s = FindGpuLiveSlice(time);
            if (s < 0) {StopGpuLive("outside_prepared_scope");return;}
            bool sliceChanged=s!=gpuLiveCurrentSlice;
            if (sliceChanged)
            {
                if (gpuLiveCurrentSlice >= 0 && gpuLiveCurrentSlice < gpuLiveSlices.Count)
                    gpuLiveSlices[gpuLiveCurrentSlice].SetEnabled(false);
                gpuLiveCurrentSlice = s;
                var next = gpuLiveSlices[s];
                if (next.Gpu != null)
                    next.Gpu.Bind();
                next.SetEnabled(true);
            }
            var active = gpuLiveSlices[gpuLiveCurrentSlice];
            if (active.Gpu == null) return;
#if AUTOTEST
            long t1 = Stopwatch.GetTimestamp();
#endif
            AdvanceGpuLiveSources();
#if AUTOTEST
            long phA=Stopwatch.GetTimestamp();
#endif
#if AUTOTEST || GPUDECO
            FlushGpuImagesBeforeVisible();
            if(!gpuLiveActive)return;
#endif
#if AUTOTEST
            long phB=Stopwatch.GetTimestamp();
            long probeAdvance=GpuDecoCostProbe.Enabled?Stopwatch.GetTimestamp():0;
#endif
            active.FlushDirty();
#if AUTOTEST
            long phC=Stopwatch.GetTimestamp();
            long probeDirty=GpuDecoCostProbe.Enabled?Stopwatch.GetTimestamp():0;
#endif
            // Inactive slices may have missed writes: switching always uploads the full used prefix.
            int sourceFirst=sliceChanged?0:gpuSourceDirtyMin;
            int sourceEnd=sliceChanged?gpuSourceHighWater:Math.Min(gpuSourceHighWater,gpuSourceDirtyMax+1);
            if(sourceFirst<sourceEnd)active.Gpu.UploadSourceE(gpuSourceE,gpuSourceProgress,sourceEnd,sourceFirst);
            gpuSourceDirtyMin=int.MaxValue;gpuSourceDirtyMax=-1;
#if AUTOTEST
            long t2 = Stopwatch.GetTimestamp();
            PhAdvance+=phA-t1;PhImages+=phB-phA;PhDirty+=phC-phB;PhUpload+=t2-phC;PhFrames++;
            if(GpuDecoCostProbe.Enabled)GpuDecoCostProbe.Frame(probeAdvance-t1,probeDirty-probeAdvance,t2-probeDirty,
                gpuSourceHighWater,active.CopyMask?.Low??0,active.CopyMask?.High??0);
            long cm0=Stopwatch.GetTimestamp();
#endif
            var camy = ADOBase.controller.camy;
            var ct = camy.transform;
            float orthoSize=camy.camobj.orthographicSize;
            float camScale = orthoSize * .2f / gpuLiveZoomFactor;
            var position=ct.position;
            var camera=new Vector4(position.x, position.y, ct.eulerAngles.z, camScale);
            // 화면 고정(Camera·CameraAspect) 장식: orthographicSize, pixelRect 가로/세로, 화면 높이/너비
            {var pr=camy.camobj.pixelRect;var ortho=new Vector4(orthoSize,pr.height>0?pr.width/pr.height:1f,Screen.width>0?(float)Screen.height/Screen.width:1f,0);
             foreach(var sl in gpuLiveSlices)sl.Gpu?.SetCameraOrtho(ortho);}
#if AUTOTEST
            long cm1=Stopwatch.GetTimestamp();
#endif
            CheckDrawCollapseBeforeDispatch(time);
#if AUTOTEST
            gpuCostCamTicks+=cm1-cm0;gpuCostValidateTicks+=Stopwatch.GetTimestamp()-cm1;
#endif
            bool single=GpuDecoCopy.SingleSubmission && !gpuRenderMergeOn && !gpuCollapseOn && active.SharedBatch==null
                && active.NativeCopy!=null && active.Gpu.UseLiveMode && active.Gpu.HasNativeLiveKernel;
            // These collapse branches write every uniform they consume in this dispatch.
            // Do not cache shared ComputeShader state across slices or command-buffer execution.
            bool collapseUniforms=gpuCollapseOn && (DrawCollapsePolicy.RecordedDispatch
                || DrawCollapsePolicy.GlobalVerts && (DrawCollapsePolicy.DirectDispatch
                    || GpuDecoPlayer.Product && DrawCollapsePolicy.MinimalDispatch));
            if(!single && !collapseUniforms)active.Gpu.SetLiveUniforms(camera,time);
#if AUTOTEST
            long t3 = Stopwatch.GetTimestamp();
#endif
            ulong maskLow=gpuCopyMaskBypass?ulong.MaxValue:active.CopyMask?.Low??ulong.MaxValue;
            ulong maskHigh=gpuCopyMaskBypass?ulong.MaxValue:active.CopyMask?.High??ulong.MaxValue;
            bool submitted=false;
            if(gpuCollapseOn)
            {
#if AUTOTEST
                long dd0=Stopwatch.GetTimestamp();
#endif
                DispatchDrawCollapse(time,camera,orthoSize); // Direct representative VBs; independent copies only for texture overflow.
#if AUTOTEST
                gpuCostDdTicks+=Stopwatch.GetTimestamp()-dd0;
#endif
                submitted=true;
            }
            else
            {
                submitted=single && active.NativeCopy.Execute(maskLow,maskHigh,active.Gpu,camera,time);
#if AUTOTEST
                if(GpuDecoCopy.SingleSubmission && !submitted)GpuDecoCopy.SingleFallbacks++;
#endif
            }
            if(!submitted)
            {
                if(single)active.Gpu.SetLiveUniforms(camera,time);
                active.Gpu.DispatchEvaluate();
                // If the optional backend rejects a callback, write the same current
                // vertices through the original path and invalidate the research gate.
                if(gpuRenderMergeOn)DispatchGpuMerge(time);
                else if(active.SharedBatch!=null)active.SharedBatch.Dispatch();
                else if(active.NativeCopy==null || !active.NativeCopy.Execute(maskLow,maskHigh))Graphics.ExecuteCommandBuffer(active.Commands);
            }
#if AUTOTEST
            long af0=Stopwatch.GetTimestamp();
#endif
            GpuRecoveryFault("render_after");
#if AUTOTEST
            long t4 = Stopwatch.GetTimestamp();
            gpuCostAfterTicks+=t4-af0;
            gpuCostMiscTicks += t1 - t0;
            gpuCostProgressTicks += t2 - t1;
            gpuCostUniformTicks += t3 - t2;
            gpuCostDispatchTicks += t4 - t3;
            gpuCostFrames++;
            double totalMs = (t4 - t0) * 1000.0 / Stopwatch.Frequency;
            if (totalMs > gpuCostMaxMs) gpuCostMaxMs = totalMs;
            if (totalMs > 4.0 && GpuDecoPlayer.Product)
            {
                double f = 1000.0 / Stopwatch.Frequency;
                Lg.I("[GPU 장식] 느린 프레임 " + totalMs.ToString("F1") + "ms: 슬라이스 " + ((t1 - t0) * f).ToString("F1") + " 진행·이미지 " + ((t2 - t1) * f).ToString("F1")
                    + " 유니폼·검증 " + ((t3 - t2) * f).ToString("F1") + " 디스패치 " + ((t4 - t3) * f).ToString("F1") + " | 곡 " + time.ToString("F2") + "초");
            }
#endif
        }

        // Primary hook: called at the end of scrDecorationManager.LateUpdate (TightLate.ManagerEnd)
        // after all Update/FastMove/DecoAnim and camera LateUpdate work, before any Camera renders.
        internal static void GpuLiveFrame()
        {
            if (!gpuLiveActive) return;
            int frame=Time.frameCount;
            if (gpuLiveLastDispatchFrame == frame) return;
            gpuLiveLastDispatchFrame = frame;
            try
            {
#if AUTOTEST
                long pf0=Stopwatch.GetTimestamp();
#endif
                CheckPlayerFrame();
                DecoDetach.ActiveTick(manager ? manager.transform : null, GpuLiveOwned, baselineObjects != null ? baselineObjects.Length : 0);
#if AUTOTEST
                long pf1=Stopwatch.GetTimestamp();
#endif
                AdvanceClock();
#if AUTOTEST
                long pf2=Stopwatch.GetTimestamp();
#endif
                DispatchGpuLiveSlice(BakeTime);
                DepthCullFrame();
#if AUTOTEST
                gpuCostCheckTicks+=pf1-pf0;gpuCostClockTicks+=pf2-pf1;gpuCostWholeTicks+=Stopwatch.GetTimestamp()-pf0;
#endif
            }
            catch (Exception e)
            {
                if(gpuCollapseOn){gpuCollapseFault=e.GetType().Name+":"+e.Message;GpuLog("DRAWCOLLAPSE_RUNTIME_ERROR "+gpuCollapseFault);}
#if AUTOTEST
                Lg.I("[GPU 장식] 프레임 예외: "+e);
#endif
                RecoverGpuLive("LateUpdateException:"+e.GetType().Name);
            }
        }

        // Fallback hook: only runs if a frame was rendered while paused without scrDecorationManager.LateUpdate running.
        static void OnGpuLivePreCull(Camera cam)
        {
            if (!gpuLiveActive || cam != gpuLiveCamera || gpuLiveLastDispatchFrame == Time.frameCount) return;
            GpuLiveFrame();
        }

        // Captures all 16 live logical channels and any in-flight DecoAnim.Recs on owned decorations at turn-on.
        static void CaptureInitialGpuLiveState()
        {
#if AUTOTEST
            {   // 켜는 순간의 기준 위치와 표가 쓰는 기준 위치가 같은가 (기준 위치는 애니메이션으로는 바뀌지 않는다)
                int off = 0; double worst = 0;
                foreach (var kv in initial) { var x = kv.Key; if (!x || x.placementType == DecPlacementType.Global) continue; double far = Math.Max(Math.Abs(x.startPos.x - kv.Value.OriginalX), Math.Abs(x.startPos.y - kv.Value.OriginalY)); if (far != 0) { off++; worst = Math.Max(worst, far); } }
                Lg.I("[GPU 장식] 기준 위치 대조: " + initial.Count + "개 중 다름 " + off + "개, 가장 큰 차이 " + worst.ToString("R", Inv) + " | 까닭 " + ReWhy());
            }
#endif
            ResetGpuLiveSourcePool();
            Array.Clear(gpuMasterRecOrder,0,gpuMasterRecOrder.Length);Array.Clear(gpuMasterEngineOrder,0,gpuMasterEngineOrder.Length);
            Array.Clear(gpuMasterOrderObserved,0,gpuMasterOrderObserved.Length);
            var recSourceMap = new Dictionary<long, GpuLiveSource>();
            bool captureNatives=gpuNativeAdoptions.Count>0;
            if(captureNatives)PrepareNativeAdoptionSources();
            int masterCount = gpuLiveOwnedIndices.Length;
            for (int m = 0; m < masterCount; m++)
            {
                int baseIdx = gpuLiveOwnedIndices[m];
                var d = baselineObjects[baseIdx] as scrVisualDecoration;
                if (!d) continue;
                var c = d.color;
                var p = d.parallax != null ? d.parallax.multiplier : Vector2.zero;
                gpuRestoreValues[0] = d.pivotPosVec.x;
                gpuRestoreValues[1] = d.pivotPosVec.y;
                gpuRestoreValues[2] = d.pivotOffsetVec.x;
                gpuRestoreValues[3] = d.pivotOffsetVec.y;
                gpuRestoreValues[4] = d.rotAngle;
                gpuRestoreValues[5] = d.scaleVec.x;
                gpuRestoreValues[6] = d.scaleVec.y;
                gpuRestoreValues[7] = c.r;
                gpuRestoreValues[8] = c.g;
                gpuRestoreValues[9] = c.b;
                gpuRestoreValues[10] = c.a;
                gpuRestoreValues[11] = d.opacity;
                gpuRestoreValues[12] = p.x;
                gpuRestoreValues[13] = p.y;
                gpuRestoreValues[14] = d.parallaxOffset.x;
                gpuRestoreValues[15] = d.parallaxOffset.y;
                for (int ch = 0; ch < 16; ch++)
                    SetMasterSlotStatic(m, ch, gpuRestoreValues[ch]);

                if(GpuCpuFallback(m))continue;

                NativeAdoptSpec nativeBundle=null;
                if(captureNatives && gpuNativeAdoptions.TryGetValue(m,out nativeBundle))
                {
                    CaptureNativeAdoption(nativeBundle); // Validate/capture the complete decoration atomically.
                    GpuRecoveryFault("activation_after_record");
                }
                if (d.eventTweens != null && d.eventTweens.Count > 0)
                {
                    foreach (var pair in d.eventTweens)
                    {
                        var tween = pair.Value;
                        var r = tween?.id as DecoAnim.Rec;
                        if (r == null)
                        {
                            if (tween != null && tween.active)
                            {
                                if(nativeBundle==null || !NativeBundleContains(nativeBundle,pair.Key,tween))
                                    throw new NotSupportedException("native tween appeared during GPU activation");
                            }
                            continue;
                        }
                        if (!r.Running || !ReferenceEquals(r.D, d) || r.Dur <= 0f || !GpuDecoGpu.LiveSupported((int)r.E))
                            continue;
                        SaveGpuActivationRecord(r);
                        if (!r.Started && (r.Key == 7 || r.Key == 8))
                        {
                            r.VStart = d.scaleVec;
                            r.VChange = r.VEnd - r.VStart;
                            r.Started = true;
                        }
                        // Detach r from DecoEngine and DecoAnim.Batch (syncing r.Pos) without jumping to endpoint
                        if (tween.active) tween.Kill(false);
                        else r.Running = false;
                        GpuRecoveryFault("activation_after_record");
                        float currentPos = r.Pos;
                        int srcId = r.GpuSource != 0 ? r.GpuSource : (((int)r.E << 24) ^ BitConverter.SingleToInt32Bits(r.Dur) ^ BitConverter.SingleToInt32Bits(currentPos));
                        int startFrame = r.GpuStartFrame >= 0 ? r.GpuStartFrame : Time.frameCount - 1;
                        long token = ((long)srcId << 32) | (uint)startFrame;
                        if (!recSourceMap.TryGetValue(token, out var liveSrc) || Math.Abs(liveSrc.Pos - currentPos) > 1e-6f || liveSrc.Dur != r.Dur || liveSrc.Ease != r.E)
                        {
                            liveSrc = AllocateGpuLiveSource(srcId, startFrame, r.Dur, r.E, r.Over, r.Period, currentPos);
                            liveSrc.StartSong=r.GpuStartSong;
                            recSourceMap[token] = liveSrc;
                        }
                        float easeEnd = ZeroTween.Eval(r.E, r.Dur, r.Dur, r.Over, r.Period);
                        switch (r.Key)
                        {
                            case 1: case 2: case 3: case 4: case 5: case 10: case 12: case 13:
                                int ch = r.Key <= 5 ? r.Key - 1 : r.Key == 10 ? 11 : r.Key + 2;
                                SetMasterSlotAnimated(m, ch, r.FStart, r.FEnd, r.FEnd, liveSrc, false);
                                break;
                            case 7:
                                SetMasterSlotAnimated(m, 5, r.VStart.x, r.VEnd.x, r.VStart.x + (r.VEnd.x - r.VStart.x) * easeEnd, liveSrc, true);
                                break;
                            case 8:
                                SetMasterSlotAnimated(m, 6, r.VStart.y, r.VEnd.y, r.VStart.y + (r.VEnd.y - r.VStart.y) * easeEnd, liveSrc, true);
                                break;
                            case 9:
                                for (int comp = 0; comp < 4; comp++)
                                    SetMasterSlotAnimated(m, 7 + comp, r.CStart[comp], r.CEnd[comp], r.CEnd[comp], liveSrc, false);
                                break;
                            case 11:
                                SetMasterSlotAnimated(m, 12, r.VStart.x, r.VEnd.x, r.VStart.x + (r.VEnd.x - r.VStart.x) * easeEnd, liveSrc, true);
                                SetMasterSlotAnimated(m, 13, r.VStart.y, r.VEnd.y, r.VStart.y + (r.VEnd.y - r.VStart.y) * easeEnd, liveSrc, true);
                                break;
                        }
                        int first=r.Key<=5?r.Key-1:r.Key==7?5:r.Key==8?6:r.Key==9?7:r.Key==10?11:r.Key==11?12:r.Key+2;
                        if((uint)first<16)StampGpuMasterRecOrder(m,first,r.GpuOrder,r.EngineOrder,r.GpuOrderObserved);
                    }
                }
                // No clock is inferred from table/song time. A channel without
                // a running captured record keeps the actual CPU value above.
            }
        }

#if AUTOTEST
        static long actT0;static System.Text.StringBuilder actSb;
        internal static void ActStart(){actSb=new System.Text.StringBuilder();actT0=Stopwatch.GetTimestamp();}
        internal static void ActMark(string n){if(actSb==null)return;long t=Stopwatch.GetTimestamp();actSb.Append(n).Append(' ').Append(((t-actT0)*1000.0/Stopwatch.Frequency).ToString("F1")).Append("ms | ");actT0=t;}
        internal static void ActEnd(){if(actSb!=null){Lg.I("[GPU 장식] 켜기 단계: "+actSb);actSb=null;}}
#else
        internal static void ActStart(){}internal static void ActMark(string n){}internal static void ActEnd(){}
#endif
        static void StartGpuLive()
        {
            if (gpuLiveActive) return;
            RequireLive(!gpuRecoveryBlocked,"GPU recovery requires live prepare before enabling again");
            if (!gpuLivePrepared || !ReferenceEquals(gpuPreparedScope,gpuScope) || gpuLivePreparedStatic!=GpuDecoNativeBatch.StaticCombine || gpuLivePreparedBounds!=GpuDecoNativeBatch.RestoreSortBounds || gpuLivePreparedMasked!=GpuDecoCopy.MaskedEnabled || gpuLivePreparedEight!=GpuDecoCopy.EightUavEnabled || gpuLivePreparedCopy!=GpuDecoCopy.Enabled || gpuLivePreparedNative!=GpuDecoNativeBatch.Enabled || gpuLiveManager != manager || !ReferenceEquals(gpuLiveBaseline, baselineObjects) || gpuLiveBundleKey != gpuBundlePath)
            {
                RequireLive(!GpuDecoPlayer.Product, "?? ? GPU ??? ??");
                PrepareGpuLive();
            }
            ActStart();
            var sw = Stopwatch.StartNew();
            InvisibleSkip.ApplyAllLazy();
            AdvanceClock();ActMark("지연적용·시계");
            RequireLive(FindGpuLiveSlice(BakeTime)>=0,"time outside prepared scope; originals retained");
            try
            {
            ClassifyGpuActivationOwnership();GpuFxPrepare();ActMark("소유분류");
            CaptureG1DrawState();
#if DEV || AUTOTEST
            ClassifyPacketTargetGuards();ActMark("패킷분류");
#endif
            for (int i = 0; i < gpuLiveOwnedRenderers.Length; i++)
            {
                var r = gpuLiveOwnedRenderers[i];
                gpuLiveOriginalOff[i] = r && r.forceRenderingOff;
                var d=baselineObjects[gpuLiveOwnedIndices[i]];
                gpuLiveExternalOff[i]=gpuLiveOriginalOff[i] && !(InvisibleSkip.Enabled && d && InvisibleSkip.IsHidden(d));
            }
            }
            catch {ClearGpuActivationUndo();LogNativeAdoptionTiming();throw;}
            bool activationCommitted=false;
            try
            {
            ActMark("외부꺼짐읽기");BeginGpuActivationUndo();
            CaptureInitialGpuLiveState();ActMark("초기상태캡처");
#if AUTOTEST || GPUDECO
            CaptureGpuImageActivation();
#endif
            GpuRecoveryFault("activation_after_capture");
            for (int s = 0; s < gpuLiveSlices.Count; s++)
                gpuLiveSlices[s].FlushDirty();ActMark("더티올리기");
            // 곡 시계가 돌기 전에 켰으면(게임 화면의 시작 키 전, 편집기 재생 준비 프레임) 이 값은 지난 재생이 멈춘 시각이다. 그대로 적으면 이번 재생이 같은 시각에
            // 일시정지된 채 꺼질 때 "방금 켰다"로 보고 값 되돌리기를 건너뛰어, 원본 장식이 곡 처음 상태로 나왔다(Exit 20.002146초, 2026-12-29). NaN 이면 늘 되돌린다.
            var turnOnSong = scrConductor.instance;
            gpuLiveTurnOnBakeTime = GpuDecoPlayer.EditorReadyNow || !turnOnSong || !turnOnSong.hasSongStarted ? double.NaN : BakeTime;
            gpuLiveEnabledAt = Time.realtimeSinceStartup;
            gpuLivePortalObserved = false;
            gpuLiveCurrentSlice = -1;
            gpuLiveLastDispatchFrame = -1;
            gpuLiveLastSourceStepFrame = Time.frameCount; // Do not advance Pos on the paused turn-on call itself
            gpuLiveActive = true;
            for (int i = 0; i < gpuLiveOwnedRenderers.Length; i++)
            {
                var r = gpuLiveOwnedRenderers[i];
                if (r && !GpuCpuFallback(i))
                {
                    r.forceRenderingOff = true;
                    if (DrawCollapsePolicy.DisableOwnedRenderers && r.enabled) { gpuLiveEnabledOff[i] = true; r.enabled = false; }
                }
            }
            ActMark("원본렌더러끄기");Camera.onPreCull -= OnGpuLivePreCull;
            Camera.onPreCull += OnGpuLivePreCull;
            DispatchGpuLiveSlice(BakeTime);ActMark("첫디스패치");
            GpuRecoveryFault("activation_after_dispatch");
            gpuLiveLastDispatchFrame = Time.frameCount;
            gpuLiveTransitionMs = sw.Elapsed.TotalMilliseconds;
            var slice = gpuLiveCurrentSlice >= 0 ? gpuLiveSlices[gpuLiveCurrentSlice] : null;
            long nativeCommitStart=Stopwatch.GetTimestamp();
            try
            {
                CommitGpuActivationUndo();activationCommitted=true;
                CommitNativeAdoptions();
            }
            finally {nativeCommitTicks+=Stopwatch.GetTimestamp()-nativeCommitStart;}
            GpuLog("on=True scope="+(gpuScope.WholeSong?"song_union":"live_G2")+" owned=" + GpuLiveOwned
                + " active_sources=" + gpuActiveSourceSlots.Count
                + " slice=" + gpuLiveCurrentSlice
                + " slice_owned=" + (slice?.Data?.Items?.Length ?? 0)
                + " runs=" + (slice?.RunCount ?? 0)
                + " submeshes=" + (slice?.SubmeshCount ?? 0)
                + " transition_ms=" + gpuLiveTransitionMs.ToString("F6", Inv)
                + " prepare_ms=" + gpuLivePrepareMs.ToString("F6", Inv));
            }
            catch(Exception ex)
            {
                if(activationCommitted)RecoverGpuLive("activation_committed:"+ex.GetType().Name);
                else
                {
                    RollbackGpuActivation(ex.GetType().Name);
                    if(!GpuRecoveryTesting)Resilience.RecordFeatureFailure("GpuDecoLive","activation:"+ex.GetType().Name);
                }
                if(!GpuRecoveryTesting)throw new InvalidOperationException("GPU activation refused; CPU rollback attempted",ex);
            }
            finally {ClearGpuActivationUndo();LogNativeAdoptionTiming();}
        }

#if DEV || AUTOTEST
        static void LogGpuLiveCost(string scope)
        {
            long f = Math.Max(1L, gpuCostFrames);
            double tf = Stopwatch.Frequency / 1000.0;
            double pMs = gpuCostProgressTicks / tf / f;
            double uMs = gpuCostUniformTicks / tf / f;
            double dMs = gpuCostDispatchTicks / tf / f;
            double mMs = gpuCostMiscTicks / tf / f;
            double totMs = pMs + uMs + dMs + mMs;
            Lg.I("[gpudeco] cost scope=" + scope + " frames=" + gpuCostFrames
                + " cpu_scope=managed_only native_copy_accounting=G2_window_stats"
                + " total_ms=" + totMs.ToString("F6", Inv)
                + " progress_ms=" + pMs.ToString("F6", Inv)
                + " uniform_ms=" + uMs.ToString("F6", Inv)
                + " dispatch_ms=" + dMs.ToString("F6", Inv)
                + " misc_ms=" + mMs.ToString("F6", Inv)
                + " max_ms=" + gpuCostMaxMs.ToString("F6", Inv)
                + " budget_le_0.5ms=" + (totMs <= 0.5)
                + " validate_ms=" + (gpuCostValidateTicks / tf / f).ToString("F6", Inv)
                + " cam_ms=" + (gpuCostCamTicks / tf / f).ToString("F6", Inv)
                + " exec_ms=" + (gpuCostExecTicks / tf / f).ToString("F6", Inv)
                + " proxy_ms=" + (gpuCostProxyTicks / tf / f).ToString("F6", Inv)
                + " check_ms=" + (gpuCostCheckTicks / tf / f).ToString("F6", Inv)
                + " clock_ms=" + (gpuCostClockTicks / tf / f).ToString("F6", Inv)
                + " dd_ms=" + (gpuCostDdTicks / tf / f).ToString("F6", Inv) + " after_ms=" + (gpuCostAfterTicks / tf / f).ToString("F6", Inv) + " fb_eval_ms=" + (gpuCostFbEvalTicks / tf / f).ToString("F6", Inv) + " fb_copy_ms=" + (gpuCostFbCopyTicks / tf / f).ToString("F6", Inv) + " fb_submit_ms=" + (GpuDecoCopy.DbgSubmitTicks / tf / f).ToString("F6", Inv) + " fb_exec_ms=" + (GpuDecoCopy.DbgExecTicks / tf / f).ToString("F6", Inv) + " span_tog=" + (gpuSpanToggles / (double)f).ToString("F2", Inv) + " alpha_tog=" + (gpuAlphaToggles / (double)f).ToString("F2", Inv) + " whole_frame_ms=" + (gpuCostWholeTicks / tf / f).ToString("F6", Inv));
        }

#endif
        // Request B.3: Full restoration of owned decorations on off, song end, retry, restart, editor return, map reopen, and unload.
        internal static void StopGpuLive(string reason, bool syncState = true)
        {
            HideDrawCollapse();
            HideGpuMerge();
#if AUTOTEST
            ResetGpuAblation();
            ResetGpuMicroWindow();
            ResetGpuStorage(false);
#endif
            gpuLastRestoreComplete=true;
            double time = BakeTime;
            bool canSync = syncState && ready && table != null && baselineObjects != null && !SceneReset.Resetting
                && (Hitch.Playing || GpuPlaybackState.PlaybackContinuity || gpuLivePortalObserved)
                && ReferenceEquals(gpuLiveBaseline,baselineObjects) && gpuLiveManager==manager;
            bool syncValues=canSync && !(GpuPlaybackState.Paused && Math.Abs(time-gpuLiveTurnOnBakeTime)<=1e-6);
            List<DecoAnim.GpuResumeSpec> resume=null;
            int unknownOrders=0;
            if(gpuLiveActive && canSync && !gpuLivePortalObserved)
            {
                // CPU Update has already passed in LateUpdate/pre-cull. Catch
                // up once there, but never pre-step an upcoming CPU Update.
                if(DecoAnim.GpuCpuUpdateFrame==Time.frameCount)AdvanceGpuLiveSources();
                resume=BuildGpuResumePlan(out unknownOrders);
            }
            Camera.onPreCull -= OnGpuLivePreCull;
            for (int i = 0; i < gpuLiveSlices.Count; i++)
                gpuLiveSlices[i].SetEnabled(false);
            gpuLiveCurrentSlice = -1;
            if (!gpuLiveActive) return;
            gpuLiveActive = false;
            DecoDetach.BeginReattach();   // GPU 장식이 꺼졌다: 떼어 둔 장식 루트를 다시 붙이기 시작(프레임마다 조금씩, ClearDecorations 직전엔 전부)
            TightLate.ClearGpuList();
#if AUTOTEST || GPUDECO
            gpuImagePending.Clear();
#endif
            long restoreBegin=Stopwatch.GetTimestamp();
            bool restored = true;
            if(resume!=null)DecoAnim.BeginGpuResume();
            for (int i = 0; i < gpuLiveOwnedRenderers.Length; i++)
            {
                if(GpuCpuFallback(i))continue;
                ReleaseOwnedEnabled(i);
                try
                {
                    var r = gpuLiveOwnedRenderers[i];
                    if (!r) continue;
                    if (!syncValues)
                    {
                        r.forceRenderingOff = RestoredGpuRendererOff(i);
                        continue;
                    }
                    int idx = gpuLiveOwnedIndices[i];
                    var d = baselineObjects[idx] as scrVisualDecoration;
                    if (!d) { r.forceRenderingOff = false; continue; }
                    for (int ch = 0; ch < 16; ch++)
                        gpuRestoreValues[ch] = EvalMasterSlotCurrent(i * 16 + ch);
                    int mask = 0;
                    if (d.pivotPosVec.x != gpuRestoreValues[0]) mask |= 1 << 0;
                    if (d.pivotPosVec.y != gpuRestoreValues[1]) mask |= 1 << 1;
                    if (d.pivotOffsetVec.x != gpuRestoreValues[2]) mask |= 1 << 2;
                    if (d.pivotOffsetVec.y != gpuRestoreValues[3]) mask |= 1 << 3;
                    if (d.rotAngle != gpuRestoreValues[4]) mask |= 1 << 4;
                    if (d.scaleVec.x != gpuRestoreValues[5]) mask |= 1 << 5;
                    if (d.scaleVec.y != gpuRestoreValues[6]) mask |= 1 << 6;
                    if (d.color.r != gpuRestoreValues[7] || d.color.g != gpuRestoreValues[8]
                        || d.color.b != gpuRestoreValues[9] || d.color.a != gpuRestoreValues[10])
                        mask |= (1 << 7) | (1 << 8) | (1 << 9) | (1 << 10);
                    if (d.opacity != gpuRestoreValues[11]) mask |= 1 << 11;
                    if (d.parallax.multiplier.x != gpuRestoreValues[12]) mask |= 1 << 12;
                    if (d.parallax.multiplier.y != gpuRestoreValues[13]) mask |= 1 << 13;
                    if (d.parallaxOffset.x != gpuRestoreValues[14]) mask |= 1 << 14;
                    if (d.parallaxOffset.y != gpuRestoreValues[15]) mask |= 1 << 15;
                    float alpha = gpuRestoreValues[10] * gpuRestoreValues[11];
                    bool wasHidden = InvisibleSkip.Enabled && InvisibleSkip.IsHidden(d);
                    bool nowHidden = InvisibleSkip.Enabled && alpha <= 0f;
                    r.forceRenderingOff = wasHidden;
                    if (wasHidden != nowHidden)
                        mask |= (15 << 7) | (1 << 11);
                    if (mask != 0) DecoAnim.BakeWrite(d, gpuRestoreValues, 0, mask);
                    // Camera inputs advance while GPU owns the pose, even if every logical value is constant.
                    if(d.lockRotation || d.lockScale || d.parallax.dontAlterX || d.parallax.dontAlterY)d.UpdatePosition();
#if AUTOTEST || GPUDECO
                    // Image setters read a managed mirror while the Transform
                    // remains GPU-owned. A same-value restore still needs pose.
                    if(gpuImageCandidate&&GpuImageActor(idx))d.UpdatePosition();
#endif
                    if (nowHidden) InvisibleSkip.After(d);
                    else if (Dormancy.Enabled) Dormancy.WakePost(d);
                    r.forceRenderingOff=gpuLiveExternalOff[i] || nowHidden;
                }
                catch (Exception e)
                {
                    restored = false;
                    GpuLog("restore_error=" + e.Message);
                }
            }
            int resumed=0;
            if(resume!=null)
            {
                foreach(var spec in resume)
                    try {DecoAnim.ResumeGpuRecord(spec);resumed++;}
                    catch(Exception e){restored=false;GpuLog("resume_error="+e.GetType().Name+":"+e.Message);}
                DecoAnim.EndGpuResume();
            }
            GpuLog("source_capacity capacity="+MaxLiveSources+" peak_allocated="+gpuSourcePeakAllocated
                +" high_water="+gpuSourceHighWater+" scope=allocated_clocks_not_per_decoration_cost reason="+reason);
            ResetGpuLiveSourcePool();
            gpuLastRestoreComplete=restored;
#if AUTOTEST
            ObserveGpuMergeRestore(restored);
#endif
#if AUTOTEST
            LogGpuLiveCost(reason);
#endif
            GpuLog("on=False owned=0 originals_restored=" + restored + " reason=" + reason
                +" song="+time.ToString("F6",Inv)+" sync="+syncValues+" turn_on="+gpuLiveTurnOnBakeTime.ToString("F6",Inv)
                +" resumed_recs="+resumed+" resume_expected="+(resume?.Count??0)+" unobserved_order="+unknownOrders
                +" restore_ms="+((Stopwatch.GetTimestamp()-restoreBegin)*1000.0/Stopwatch.Frequency).ToString("F6",Inv));
        }

        static void OnGpuLiveQuit()
        {
            try {StopGpuLive("Application.quitting",false);DisposeGpuLive();GpuLog("shutdown_disposed=True native_contexts="+GpuDecoCopy.ActiveContexts);}
            catch(Exception e) {GpuLog("shutdown_disposed=False reason="+e.GetType().Name);}
        }
        // 옛 준비를 지우고 같은 프레임에 새로 준비할 때(편집한 뒤의 첫 재생) 쓴다. Destroy 는 프레임 끝에야 지워서, 새 준비가 장면의 렌더러를 모을 때
        // 옛 GPU 장식 렌더러가 남아 '다른 물체'로 잡혔다: 같은 재질끼리 순서를 정할 수 없다며 포기하거나 맡을 장식이 0개가 됐다(2026-12-29).
        static bool gpuDisposeNow; internal static bool DisposeNowOn = true;
        internal static void DropObject(GameObject g)
        {
            if (!g) return;
            if (gpuDisposeNow && DisposeNowOn) UnityEngine.Object.DestroyImmediate(g); else UnityEngine.Object.Destroy(g);
        }
        static void DisposeBeforePrepare()
        {
            gpuDisposeNow = true;
            try { DisposeGpuLive(); } finally { gpuDisposeNow = false; }
        }
        internal static void DisposeGpuLive()
        {
            TightLate.ClearGpuList();
#if AUTOTEST
            ResetGpuAblation();
#endif
#if DEV || AUTOTEST
            ClearGpuPackets();
#endif
            ClearGpuActivationUndo();
            gpuTargetUndoDecoration=null;gpuTargetUndoCount=0;
#if AUTOTEST
            gpuRecoveryFaultStage=null;
            DecoAnim.CancelGpuResumeAudit();
#endif
#if DEV || AUTOTEST
            GpuDecoCostProbe.Enabled=false;
#endif
            gpuCopyMaskBypass=false;
            Application.quitting-=OnGpuLiveQuit;
#if DEV || AUTOTEST
            g2ThreadCpu?.Dispose();g2ThreadCpu=null;
#endif
#if DEV || AUTOTEST
            g2RenderMetrics?.Dispose();g2RenderMetrics=null;
#endif
            try {StopGpuLive("Dispose");}
            catch(Exception e)
            {
                // Unload must quiesce callbacks/resources even if the strict
                // resume preflight rejected externally changed animation data.
                GpuLog("resume_dispose_rejected="+e.GetType().Name+" forced_quiescence=True");
                StopGpuLive("dispose_forced",false);
            }
            DisposeGpuMerge();
            DisposeDrawCollapse();
#if DEV || AUTOTEST
            gpuRenderMergeOn=false;
            gpuMergeRows=null;
#endif
            for (int i = gpuLiveSlices.Count - 1; i >= 0; i--)
                gpuLiveSlices[i].Dispose();
            gpuLiveSlices.Clear();
            DropObject(gpuLiveRoot);
            gpuLiveRoot = null;
            if (gpuLiveBundle)
            {
                try { gpuLiveBundle.Unload(true); } catch { }
                gpuLiveBundle = null;
            }
            gpuLiveShader = null;
            gpuLiveCamera = null;
            gpuLiveManager = null;
            gpuLiveBaseline = null;
            gpuLiveBundleKey = null;
            gpuLiveOwnedSet.Clear(); GpuOwnedVersion++;
            gpuLiveOwnedVisuals.Clear();
            gpuLiveMasterByDeco.Clear();
            gpuLiveCpuFallback=Array.Empty<bool>();gpuLiveCpuFallbackCount=0;
            gpuLiveOwnedIndices = Array.Empty<int>();
            gpuMasterDepths = Array.Empty<int[]>();
            gpuLiveOwnedRenderers = Array.Empty<SpriteRenderer>();
            gpuLiveEnabledOff = Array.Empty<bool>();
            gpuLiveOriginalOff = Array.Empty<bool>();
            gpuLiveExternalOff = Array.Empty<bool>();
            gpuLiveMasterToSliceItem = Array.Empty<int[]>();
            gpuMasterChannels = Array.Empty<LiveChannel>();
            gpuMasterAnchors = Array.Empty<Anchor>();
            gpuMasterSlotSource = Array.Empty<int>();
            gpuMasterRecOrder=gpuMasterEngineOrder=Array.Empty<long>();
            gpuMasterOrderObserved=Array.Empty<bool>();
            gpuLivePrepared = false;
            gpuLivePreparedFast = false;
            gpuPreparedScope = null;
            gpuLivePreparedNative=false;
            gpuLivePreparedStatic=gpuLivePreparedBounds=false;
            gpuLivePreparedCopy=false;
            gpuLivePreparedEight=false;
            gpuLivePreparedMasked=false;
        }

        static bool RestoredGpuRendererOff(int i)
        {
            var d=baselineObjects!=null && i<gpuLiveOwnedIndices.Length && gpuLiveOwnedIndices[i]<baselineObjects.Length
                ?baselineObjects[gpuLiveOwnedIndices[i]]:null;
            bool external=i<gpuLiveExternalOff.Length && gpuLiveExternalOff[i];
            return external || (InvisibleSkip.Enabled && d?InvisibleSkip.IsHidden(d):i<gpuLiveOriginalOff.Length && gpuLiveOriginalOff[i]);
        }
        static int CountUnrestoredOwned()
        {
            int bad = 0;
            for (int i = 0; i < gpuLiveOwnedRenderers.Length; i++)
            {
                if(GpuCpuFallback(i))continue;
                var r = gpuLiveOwnedRenderers[i];
                if (!r) continue;
                if (r.forceRenderingOff!=RestoredGpuRendererOff(i)) bad++;
            }
            return bad;
        }

        // Request B.5: G2 commands matching tools/optimization/gpudeco-perf-steps.py
#if DEV || AUTOTEST
        static void LogGpuRenderCensus(int window,string edge)
        {
            if(!gpuLiveActive || gpuLiveCurrentSlice<0 || gpuLiveCurrentSlice>=gpuLiveSlices.Count)return;
            var slice=gpuLiveSlices[gpuLiveCurrentSlice];int zero=0,unknown=0,enabledCount=0;
            for(int i=0;i<slice.MasterItems.Length;i++)
            {
                var a=slice.Channels[i*16+10];var b=slice.Channels[i*16+11];
                if(GpuDecoAlphaPolicy.Hidden(a.end,a.sourceIndex,b.end,b.sourceIndex))zero++;
                else if(a.sourceIndex>=0 || b.sourceIndex>=0)unknown++;
            }
            int visibleCount=0;foreach(var renderer in slice.Renderers)if(renderer && renderer.enabled){enabledCount++;if(renderer.isVisible)visibleCount++;}
            GpuLog("render_census window="+window+" edge="+edge+" slice="+gpuLiveCurrentSlice+" allocated_renderers="+slice.Renderers.Count+" enabled_renderers="+enabledCount+" visible_renderers="+visibleCount
                +" items="+slice.MasterItems.Length+" proven_constant_zero_alpha="+zero+" animated_alpha="+unknown+" zeroalpha="+gpuZeroAlpha+" skipped_by_this_probe=0");
        }
        static bool HandleG2Command(string sub)
        {
            var a = sub.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (a.Length == 1 && a[0] == "reset")
            {
    #if DEV || AUTOTEST
            g2ThreadCpu?.Dispose();g2ThreadCpu=null;
#endif
    #if DEV || AUTOTEST
            g2RenderMetrics?.Dispose();g2RenderMetrics=null;
#endif
                StopGpuLive("g2_reset");
                g2Window = -1; g2Error = null;
                Array.Clear(g2WindowSeen, 0, 4); Array.Clear(g2WindowValid, 0, 4);
                Array.Clear(g2WindowFps, 0, 4); Array.Clear(g2WindowCostMs, 0, 4);
                Array.Clear(g2WindowProgressMs, 0, 4); Array.Clear(g2WindowUniformMs, 0, 4);
                Array.Clear(g2WindowDispatchMs, 0, 4); Array.Clear(g2WindowMiscMs, 0, 4);
                Array.Clear(g2WindowMaxCostMs, 0, 4);
                Array.Clear(g2WindowSpikes, 0, 4); Array.Clear(g2WindowWorstMs, 0, 4);
                g2StabPauseResume = g2StabSongEnd = g2StabRetryRestart = g2StabReopenToggle = false;
                gpuCostFrames = gpuCostProgressTicks = gpuCostUniformTicks = gpuCostDispatchTicks = gpuCostMiscTicks = 0;
                gpuCostMaxMs = 0;
                GpuLog("g2_reset=True");
                return true;
            }
            if (a.Length == 2 && a[0] == "ready")
            {
                bool on = a[1] == "on";
                if (a[1] != "on" && a[1] != "off") throw new ArgumentException("gpudeco g2 ready on|off");
                double song = scrConductor.instance ? scrConductor.instance.songposition_minusi : double.NaN;
                RequireLive(GpuPlaybackState.Paused && gpuLiveActive == on && (!on || GpuLiveOwned > 0) && Math.Abs(song - 258.0) <= 0.6,
                    "ready requires paused state at 258s with matching mode");
                GpuLog("g2_prepared mode=" + a[1] + " song=" + song.ToString("F6", Inv) + " paused=True owned=" + GpuLiveOwned
                    + " transition_ms=" + (on ? gpuLiveTransitionMs : 0.0).ToString("F6", Inv)
                    + " prepare_ms=" + gpuLivePrepareMs.ToString("F6", Inv)
                    + " resume_then_play_to=262 minimum_on_warmup_s=3");
                return true;
            }
            if (a.Length == 3 && a[0] == "begin")
            {
                bool nextMode = a[1] == "on";
                int idx = int.Parse(a[2], Inv);
                double song = scrConductor.instance ? scrConductor.instance.songposition_minusi : double.NaN;
                float warmup = nextMode ? Time.realtimeSinceStartup - gpuLiveEnabledAt : 0f;
                bool expectedMode = idx == 1 || idx == 2;
                RequireLive(!GpuDecoCostProbe.Enabled && g2Window == -1 && idx >= 0 && idx <= 3 && nextMode == expectedMode && !GpuPlaybackState.Paused
                    && gpuLiveActive == nextMode && (!nextMode || (GpuLiveOwned > 0 && warmup >= 3f))
                    && Math.Abs(song - 262.0) <= 0.6,
                    "invalid ABBA window begin idx=" + idx + " mode=" + a[1] + " song=" + song.ToString("F6", Inv) + " warmup=" + warmup.ToString("F3", Inv));
                g2Window = idx; g2WindowMode = nextMode; g2WindowSongStart = song;
                g2NativeStart=GpuDecoCopy.ReadTotals();
                if(GpuDecoThreadCpu.Enabled)GpuLog("diagnostic_screen window="+idx+" "+GpuDecoRenderMetrics.ScreenState());
                if(GpuDecoThreadCpu.Enabled)LogGpuRenderCensus(idx,"begin");
                g2RenderMetrics?.Dispose();g2RenderMetrics=GpuDecoThreadCpu.Enabled?new GpuDecoRenderMetrics():null;
                g2ThreadCpu?.Dispose();g2ThreadCpu=GpuDecoThreadCpu.Enabled?GpuDecoThreadCpu.Begin(GpuLog):null;
                g2WindowFrame = Time.frameCount; g2WindowClock = Stopwatch.GetTimestamp();
                g2WindowSpikes[idx] = 0; g2WindowWorstMs[idx] = 0;
                g2CostFrames0 = gpuCostFrames; g2ProgressTicks0 = gpuCostProgressTicks;
                g2UniformTicks0 = gpuCostUniformTicks; g2DispatchTicks0 = gpuCostDispatchTicks;
                g2MiscTicks0 = gpuCostMiscTicks; g2CostMax0 = gpuCostMaxMs; gpuCostMaxMs = 0;
                GpuLog("g2_window_begin index=" + idx + " mode=" + a[1] + " song=" + song.ToString("F6", Inv)
                    + " warmup_excluded_s=" + warmup.ToString("F3", Inv)
                    + " minimum_on_warmup_s=3 transition_ms=" + (nextMode ? gpuLiveTransitionMs : 0.0).ToString("F6", Inv));
                return true;
            }
            if (a.Length == 1 && a[0] == "end")
            {
                RequireLive(g2Window >= 0 && g2Window <= 3, "no active G2 window");
                int idx = g2Window; g2Window = -1;
                double elapsed = (Stopwatch.GetTimestamp() - g2WindowClock) / (double)Stopwatch.Frequency;
                int frames = Time.frameCount - g2WindowFrame;
                // Snapshot after the FPS window; this may include boundary callbacks.
                // Count it as an upper bound, never omit render-thread copy CPU.
                var nativeEnd=GpuDecoCopy.ReadTotals();
                var threadCpu=g2ThreadCpu;g2ThreadCpu=null;
                threadCpu?.Complete(idx,frames,elapsed,GpuDecoCopy.RenderThreadId(),GpuLog);
                var renderMetrics=g2RenderMetrics;g2RenderMetrics=null;
                renderMetrics?.Report(idx,GpuLog);
                if(renderMetrics!=null)LogGpuRenderCensus(idx,"end");
                double fps = frames / Math.Max(1e-6, elapsed);
                double songEnd = scrConductor.instance ? scrConductor.instance.songposition_minusi : double.NaN;
                bool valid = !GpuPlaybackState.Paused && gpuLiveActive == g2WindowMode && (!g2WindowMode || GpuLiveOwned > 0)
                    && frames > 0 && elapsed > 0 && Math.Abs(songEnd - 276.0) <= 0.6 && songEnd > g2WindowSongStart && Hitch.Playing;
                valid &= nativeEnd.Errors==0 && (!g2WindowMode || !GpuDecoCopy.Enabled || nativeEnd.Executed>g2NativeStart.Executed);
                g2WindowSeen[idx] = true; g2WindowValid[idx] = valid; g2WindowFps[idx] = fps;
                if (g2WindowMode)
                {
                    long cf = Math.Max(1L, gpuCostFrames - g2CostFrames0);
                    double tf = Stopwatch.Frequency / 1000.0;
                    double pMs = (gpuCostProgressTicks - g2ProgressTicks0) / tf / cf;
                    double uMs = (gpuCostUniformTicks - g2UniformTicks0) / tf / cf;
                    double dMs = (gpuCostDispatchTicks - g2DispatchTicks0) / tf / cf;
                    double mMs = (gpuCostMiscTicks - g2MiscTicks0) / tf / cf;
                    double nativeMs=(nativeEnd.Ticks-g2NativeStart.Ticks)/tf/cf;
                    double managedMs=pMs+uMs+dMs+mMs;
                    double totMs = managedMs+nativeMs;
                    g2WindowCostMs[idx] = totMs; g2WindowProgressMs[idx] = pMs;
                    g2WindowUniformMs[idx] = uMs; g2WindowDispatchMs[idx] = dMs;
                    g2WindowMiscMs[idx] = mMs; g2WindowMaxCostMs[idx] = gpuCostMaxMs;
                    GpuLog("cost window=" + idx + " frames=" + cf
                        + " total_ms=" + totMs.ToString("F6", Inv)
                        + " progress_ms=" + pMs.ToString("F6", Inv)
                        + " uniform_ms=" + uMs.ToString("F6", Inv)
                        + " dispatch_ms=" + dMs.ToString("F6", Inv)
                        + " misc_ms=" + mMs.ToString("F6", Inv)
                        + " managed_ms="+managedMs.ToString("F6",Inv)+" native_upper_ms="+nativeMs.ToString("F6",Inv)
                        + " native_callbacks="+(nativeEnd.Executed-g2NativeStart.Executed)+" native_submitted="+(nativeEnd.Submitted-g2NativeStart.Submitted)
                        + " native_errors="+(nativeEnd.Errors-g2NativeStart.Errors)
                        + " native_max_lifetime_ms="+(nativeEnd.MaxTicks/tf).ToString("F6",Inv)
                        + " max_ms=" + gpuCostMaxMs.ToString("F6", Inv)
                        + " budget_le_0.5ms=" + (totMs <= 0.5));
                }
                gpuCostMaxMs = Math.Max(g2CostMax0, gpuCostMaxMs);
                GpuLog("FPS mode=" + (g2WindowMode ? "on" : "off") + " index=" + idx
                    + " fps=" + fps.ToString("F6", Inv) + " ms=" + (1000.0 / fps).ToString("F6", Inv)
                    + " frames=" + frames + " elapsed_s=" + elapsed.ToString("F6", Inv)
                    + " song_begin=" + g2WindowSongStart.ToString("F6", Inv) + " song_end=" + songEnd.ToString("F6", Inv)
                    + " spikes_30ms=" + g2WindowSpikes[idx] + " worst_frame_ms=" + g2WindowWorstMs[idx].ToString("F6", Inv)
                    + " valid=" + valid);
                return true;
            }
            if (a.Length == 2 && a[0] == "stability")
            {
                string kind = a[1];
                int sfErr = Resilience.TotalErrors;
                if (kind == "pause_resume")
                {
                    bool ok = gpuLiveActive && GpuLiveOwned > 0 && !GpuPlaybackState.Paused && Hitch.Playing && sfErr == 0;
                    g2StabPauseResume = ok;
                    if (!ok && g2Error == null) g2Error = "stability_pause_resume_failed";
                    GpuLog("stability checkpoint=pause_resume pass=" + ok + " active=" + gpuLiveActive + " owned=" + GpuLiveOwned + " sf_errors=" + sfErr);
                    return true;
                }
                if (kind == "song_end")
                {
                    int unrestored = CountUnrestoredOwned();
                    bool ok = gpuLivePortalObserved && !gpuLiveActive && unrestored == 0 && sfErr == 0;
                    g2StabSongEnd = ok;
                    if (!ok && g2Error == null) g2Error = "stability_song_end_failed";
                    GpuLog("stability checkpoint=song_end pass=" + ok + " portal_observed="+gpuLivePortalObserved+" active=" + gpuLiveActive + " unrestored=" + unrestored + " sf_errors=" + sfErr);
                    return true;
                }
                if (kind == "retry_restart")
                {
                    int unrestored = CountUnrestoredOwned();
                    bool ok = !gpuLiveActive && unrestored == 0 && sfErr == 0;
                    g2StabRetryRestart = ok;
                    if (!ok && g2Error == null) g2Error = "stability_retry_restart_failed";
                    GpuLog("stability checkpoint=retry_restart pass=" + ok + " active=" + gpuLiveActive + " unrestored=" + unrestored + " sf_errors=" + sfErr);
                    return true;
                }
                if (kind == "reopen_toggle")
                {
                    int unrestoredBefore = CountUnrestoredOwned();
                    DisposeGpuLive();
                    GC.Collect();
                    int activeBuffers = gpuLiveSlices.Sum(s => s.Buffers.Count);
                    int activeMeshes = gpuLiveSlices.Sum(s => s.Meshes.Count);
                    bool ok = !gpuLiveActive && !gpuLivePrepared && unrestoredBefore == 0 && activeBuffers == 0 && activeMeshes == 0 && sfErr == 0;
                    g2StabReopenToggle = ok;
                    if (!ok && g2Error == null) g2Error = "stability_reopen_toggle_failed";
                    GpuLog("stability checkpoint=reopen_toggle pass=" + ok + " active=" + gpuLiveActive
                        + " unrestored=" + unrestoredBefore + " leaked_buffers=" + activeBuffers
                        + " leaked_meshes=" + activeMeshes + " heap_mb=" + (GC.GetTotalMemory(false) >> 20) + " sf_errors=" + sfErr);
                    return true;
                }
                throw new ArgumentException("gpudeco g2 stability pause_resume|song_end|retry_restart|reopen_toggle");
            }
            if (a.Length == 1 && a[0] == "result")
            {
                DisposeGpuLive();
                int sfErr = Resilience.TotalErrors;
                bool allWindows = g2WindowSeen.All(x => x) && g2WindowValid.All(x => x);
                bool allStab = g2StabPauseResume && g2StabSongEnd && g2StabRetryRestart && g2StabReopenToggle && sfErr == 0;
                double offFps = (g2WindowFps[0] + g2WindowFps[3]) * 0.5;
                double onFps = (g2WindowFps[1] + g2WindowFps[2]) * 0.5;
                double gainPct = offFps > 0 ? (onFps - offFps) / offFps * 100.0 : 0.0;
                double costMs = (g2WindowCostMs[1] + g2WindowCostMs[2]) * 0.5;
                double progMs = (g2WindowProgressMs[1] + g2WindowProgressMs[2]) * 0.5;
                double unifMs = (g2WindowUniformMs[1] + g2WindowUniformMs[2]) * 0.5;
                double dispMs = (g2WindowDispatchMs[1] + g2WindowDispatchMs[2]) * 0.5;
                double miscMs = (g2WindowMiscMs[1] + g2WindowMiscMs[2]) * 0.5;
                int spikesOff = g2WindowSpikes[0] + g2WindowSpikes[3];
                int spikesOn = g2WindowSpikes[1] + g2WindowSpikes[2];
                int newSpikes = Math.Max(0, spikesOn - spikesOff);
                string verdict, reason;
                if (!allWindows)
                {
                    verdict = "ERROR";
                    reason = g2Error ?? "missing_or_invalid_abba_window";
                }
                else if (!allStab || newSpikes > 0)
                {
                    verdict = "STABILITY_FAIL";
                    reason = !allStab ? (g2Error ?? "stability_checkpoint_failed") : "new_frame_spikes_gt_30ms";
                }
                else if (gainPct < 25.0 || costMs > 0.5)
                {
                    verdict = "FPS_FAIL";
                    reason = gainPct < 25.0 ? "fps_gain_lt_25pct" : "cpu_cost_gt_0.5ms";
                }
                else
                {
                    verdict = "PASS";
                    reason = "abba_fps_cpu_cost_and_stability_passed";
                }
                GpuLog("GPUDECO_G2=" + verdict + " reason=" + reason
                    + " on_fps=" + onFps.ToString("F6", Inv)
                    + " off_fps=" + offFps.ToString("F6", Inv)
                    + " gain_pct=" + gainPct.ToString("F6", Inv)
                    + " cost_ms=" + costMs.ToString("F6", Inv)
                    + " progress_ms=" + progMs.ToString("F6", Inv)
                    + " uniform_ms=" + unifMs.ToString("F6", Inv)
                    + " dispatch_ms=" + dispMs.ToString("F6", Inv)
                    + " misc_ms=" + miscMs.ToString("F6", Inv)
                    + " prepare_ms=" + gpuLivePrepareMs.ToString("F6", Inv)
                    + " transition_ms=" + gpuLiveTransitionMs.ToString("F6", Inv)
                    + " spikes30ms_on=" + spikesOn + " spikes30ms_off=" + spikesOff
                    + " sf_errors=" + sfErr
                    + " stability=" + allStab);
                return true;
            }
            throw new ArgumentException("gpudeco g2 reset|ready|begin|end|stability|result");
        }

        internal static bool GpuStep(string arg)
        {
            string command = (arg ?? "").Trim();
#if AUTOTEST
            if (command == "prep digest") { LogPlayerPrepDigest(); return true; }
#endif
            if (command == "ready") return Step("ready");
            if (command == "scheduled")
            {
                CheckGpuPrepareBudget();
                if (!enabled || status.StartsWith("중단:")) throw new InvalidOperationException("gpudeco scheduled: " + status);
                bool scheduled = collector != null || job != null || ready;
                if (scheduled) GpuLog("prepare_stage=PrepVfx-observed generation=" + generation + " status=" + status);
                return scheduled;
            }
            if (command.StartsWith("bundle ", StringComparison.OrdinalIgnoreCase))
            {
                gpuBundlePath = Path.GetFullPath(command.Substring(7).Trim());
                if (!File.Exists(gpuBundlePath)) throw new FileNotFoundException("gpudeco bundle", gpuBundlePath);
                return true;
            }
            if (command == "cost") { LogGpuLiveCost("manual"); return true; }
            if(command=="clockcohort on" || command=="clockcohort off" || command=="clockcohort verify")
            {
                RequireLive(!gpuLiveActive && !gpuLivePrepared,"configure clock cohorts before GPU preparation");
                StopClockMemo();StopClockCohorts();
                if(command!="clockcohort off")
                {
                    RequireLive(ZeroTween.CanEase,"original easing evaluator unavailable");
                    var pool=new ExactEaseCohorts(EvalMemoClock,MaxLiveSources);
                    var warm=pool.Acquire(0,0,0,(int)Ease.Linear,1,1.70158f,.3f);pool.TryEvaluate(warm,.25f,out _);pool.Release(warm);pool.Reset();
                    gpuClockCohorts=pool;gpuClockCohortVerify=command=="clockcohort verify";
                }
                GpuLog("clockcohort enabled="+(gpuClockCohorts!=null)+" verify="+gpuClockCohortVerify+" default_off=True Player_included=False");return true;
            }
            if(command=="clockcohort state")
            {
                var p=gpuClockCohorts;
                GpuLog("clockcohort enabled="+(p!=null)+" verify="+gpuClockCohortVerify+" hits="+(p?.Hits??0)+" misses="+(p?.Misses??0)
                    +" groups="+(p?.LiveGroups??0)+" peak_groups="+(p?.PeakGroups??0)+" invalid_reads="+(p?.InvalidReads??0)
                    +" invalid_releases="+(p?.InvalidReleases??0)+" capacity_fallbacks="+(p?.CapacityFallbacks??0)
                    +" compared="+gpuClockCohortCompared+" mismatch="+gpuClockCohortMismatch+" gain=UNMEASURED");return true;
            }
            if (command == "clockmemo on" || command == "clockmemo off" || command=="clockmemo verify")
            {
                RequireLive(!gpuLiveActive,"change clock memo only before ownership or after disposal");
                StopClockCohorts();
                StopClockMemo();gpuClockMemo=command=="clockmemo off"?null:new ExactEaseMemo(EvalMemoClock);
                gpuClockMemoVerify=command=="clockmemo verify";
                GpuLog("clockmemo enabled="+(gpuClockMemo!=null)+" verify="+gpuClockMemoVerify+" default_off=True Player_included=False");return true;
            }
            if(command=="clockmemo state")
            {
                GpuLog("clockmemo enabled="+(gpuClockMemo!=null)+" hits="+(gpuClockMemo?.Hits??0)+" misses="+(gpuClockMemo?.Misses??0)
                    +" compared="+gpuClockMemoCompared+" mismatch="+gpuClockMemoMismatch+" verify="+gpuClockMemoVerify
                    +" scope=exact_input_per_frame_cache gain=UNMEASURED");return true;
            }
            if(command=="clockmemo reference")
            {
                RequireLive(gpuLiveActive && ADOBase.controller && ADOBase.controller.paused,
                    "clock reference upload requires paused GPU ownership");
                int compared=0,mismatch=0;
                foreach(int slot in gpuActiveSourceSlots)
                {
                    var s=gpuSourcePool[slot];if(!s.Active || s.MasterSlots.Count==0)continue;
                    float value=s.Pos<=0?0:s.Pos>=s.Dur?1:ZeroTween.Eval(s.Ease,s.Pos,s.Dur,s.Over,s.Period);
                    compared++;if(BitConverter.SingleToInt32Bits(value)!=BitConverter.SingleToInt32Bits(s.CurrentE))mismatch++;
                    s.CurrentE=value;gpuSourceE[slot]=value;MarkGpuSourceDirty(slot);
                }
                GpuLog("clockmemo reference_compared="+compared+" mismatch="+mismatch+" paused=True clocks_advanced=0");return true;
            }
            if (command == "clockarrays state")
            {
#if CLOCK_ARRAYS
                const bool packed = true;
#else
                const bool packed = false;
#endif
                int active = 0, mismatch = 0;
                foreach (int slot in gpuActiveSourceSlots)
                {
                    var source = gpuSourcePool[slot];
                    if (!source.Active) continue;
                    active++;
                    if (BitConverter.SingleToInt32Bits(source.Pos) != BitConverter.SingleToInt32Bits(gpuSourceProgress[slot])
                        || BitConverter.SingleToInt32Bits(source.CurrentE) != BitConverter.SingleToInt32Bits(gpuSourceE[slot]))
                        mismatch++;
                }
                GpuLog("clockarrays enabled=" + packed + " active=" + active + " mirror_mismatch=" + mismatch);
                RequireLive(mismatch == 0, "source clock and upload values differ");
                return true;
            }
            if (command == "clockaudit")
            {
                // Explicit, bounded diagnostic only. Does not change clocks or run per frame.
                var groups = new Dictionary<(int,int,int,int,int), (int Count,int Value)>();
                int active=0,duplicates=0,valueMismatch=0,adjacent=0; (int,int,int,int,int) previous=default;
                foreach(int slot in gpuActiveSourceSlots)
                {
                    var s=gpuSourcePool[slot];if(!s.Active || s.MasterSlots.Count==0)continue;
                    var key=((int)s.Ease,BitConverter.SingleToInt32Bits(s.Pos),BitConverter.SingleToInt32Bits(s.Dur),
                        BitConverter.SingleToInt32Bits(s.Over),BitConverter.SingleToInt32Bits(s.Period));
                    int value=BitConverter.SingleToInt32Bits(s.CurrentE);
                    if(active>0 && key==previous)adjacent++;previous=key;active++;
                    if(groups.TryGetValue(key,out var old)){duplicates++;if(old.Value!=value)valueMismatch++;groups[key]=(old.Count+1,old.Value);}
                    else groups.Add(key,(1,value));
                }
                GpuLog("clockaudit song="+BakeTime.ToString("R",Inv)+" active="+active+" exact_groups="+groups.Count
                    +" duplicate_evals="+duplicates+" adjacent_duplicates="+adjacent+" current_e_mismatch="+valueMismatch
                    +" scope=single_command_no_timing_evidence");return true;
            }
            if (command == "cost reset") { gpuCostFrames = gpuCostProgressTicks = gpuCostUniformTicks = gpuCostDispatchTicks = gpuCostMiscTicks = gpuCostCheckTicks = gpuCostClockTicks = gpuCostWholeTicks = gpuCostValidateTicks = gpuCostExecTicks = gpuCostProxyTicks = gpuCostCamTicks = gpuCostDdTicks = gpuCostAfterTicks = gpuCostFbEvalTicks = gpuCostFbCopyTicks = 0; GpuDecoCopy.DbgSubmitTicks = GpuDecoCopy.DbgExecTicks = 0; gpuCostMaxMs = 0; return true; }
            if (command == "live prepare") { PrepareGpuLive(); return true; }
            if (command == "live scope song" || command == "live scope reference")
            {
                RequireLive(!gpuLiveActive && g2Window<0,"stop playback ownership before changing scope");
                DisposeGpuLive();
                gpuScope=command.EndsWith(" song",StringComparison.Ordinal)?GpuDecoScopePlan.Song():GpuDecoScopePlan.Reference();
                GpuLog("scope="+(gpuScope.WholeSong?"song_union":"reference")+" default_off=True Player_included=False");
                return true;
            }
            if (command == "live on") { StartGpuLive(); return true; }
            if (command == "live off") { StopGpuLive("live_off"); return true; }
            if (command == "live state")
            {
                // Boundary-only query; render-thread time is not GPU time.
                var native=GpuDecoCopy.ReadTotals();
                GpuLog("live_state active=" + gpuLiveActive + " prepared=" + gpuLivePrepared
                    + " owned=" + GpuLiveOwned + " active_sources=" + gpuActiveSourceSlots.Count
                    + " slice=" + gpuLiveCurrentSlice + " skipped_recs=" + gpuLiveSkippedRecs
                    + " native_submitted="+native.Submitted+" native_executed="+native.Executed+" native_errors="+native.Errors
                    + " native_cpu_total_ms="+(native.Ticks*1000.0/Stopwatch.Frequency).ToString("F6",Inv)
                    + " native_cpu_lifetime_max_ms="+(native.MaxTicks*1000.0/Stopwatch.Frequency).ToString("F6",Inv));
                return true;
            }
            if(command=="nombp on"||command=="nombp off"){RequireLive(!gpuLiveActive,"nombp must be set before live prepare/on");GpuDecoNativeBatch.NoMpb=command.EndsWith("on");GpuLog("nombp="+GpuDecoNativeBatch.NoMpb);return true;}
            if(command=="live census") {LogGpuRenderCensus(-1,"explicit");return true;}
            if(GpuDrawCollapseCommand(command))return true;
            if(command=="submitsingle on" || command=="submitsingle off")
            {
                RequireLive(!gpuLiveActive && g2Window==-1,"single submission toggle requires inactive GPU ownership");
                GpuDecoCopy.SingleSubmission=command.EndsWith(" on",StringComparison.Ordinal);
                GpuDecoCopy.SingleExecutions=GpuDecoCopy.SingleFallbacks=0;
                GpuLog("single_submit="+GpuDecoCopy.SingleSubmission+" research_only=True default=False");return true;
            }
            if(command=="submitsingle state" || command=="submitsingle validate")
            {
                if(command.EndsWith("validate",StringComparison.Ordinal))
                {
                    double hz=Screen.currentResolution.refreshRateRatio.value;
                    RequireLive(gpuLiveActive && GpuLiveOwned==23547 && Screen.width==3440 && Screen.height==1440
                        && Math.Abs(hz-165)<.1,"modcpu single submission requires owned=23547 and 3440x1440@165");
                    RequireLive(!TightLate.GpuListCaching && !gpuRenderMergeOn,"modcpu must isolate single submission");
                    RequireLive(GpuDecoCopy.ReadTotals().Errors==0,"modcpu native/managed copy errors");
                    RequireLive(!GpuDecoCopy.SingleSubmission || GpuDecoCopy.SingleExecutions>0 && GpuDecoCopy.SingleFallbacks==0,
                        "single submission unavailable or fell back; not candidate evidence");
                }
                GpuLog("single_submit="+GpuDecoCopy.SingleSubmission+" executions="+GpuDecoCopy.SingleExecutions
                    +" fallbacks="+GpuDecoCopy.SingleFallbacks+" owned="+GpuLiveOwned);return true;
            }
#if AUTOTEST
            if(command=="light adoptnative on" || command=="light adoptnative off")
            {
                SetNativeAdoption(command.EndsWith(" on",StringComparison.Ordinal));
                GpuLog("light adoptnative="+DrawCollapsePolicy.AdoptNativeTweens
                    +" default=False channels=PositionX,PositionY,Rotation,ScaleX,ScaleY,Color atomic_decoration=True");return true;
            }
#endif
#if AUTOTEST
            if (command.StartsWith("light skip ",StringComparison.Ordinal))
            {
                // 진단 전용: 메인 스레드 큰 단계를 통째로 건너뛰어 상한을 잰다. light skip <이름> on|off
                var lp=command.Split(' ');LightProbe.Set(lp[2],lp.Length>3 && lp[3]=="on");
                GpuLog("light skip "+lp[2]+" "+(lp.Length>3?lp[3]:"off"));return true;
            }
#endif
            if (command == "latecache on" || command == "latecache off")
            {
                RequireLive(!gpuLiveActive, "late cache toggle requires inactive GPU ownership");
                TightLate.GpuListCaching = command.EndsWith(" on", StringComparison.Ordinal);
                TightLate.ClearGpuList();
                GpuLog(TightLate.GpuListStats + " research_only=True default=False"); return true;
            }
            if (command == "latecache state") { GpuLog(TightLate.GpuListStats); return true; }
            if (command == "latecache validate")
            {
                double hz = Screen.currentResolution.refreshRateRatio.value;
                RequireLive(gpuLiveActive && GpuLiveOwned == 23547 && Screen.width == 3440 && Screen.height == 1440
                    && Math.Abs(hz - 165) < .1, "modcpu requires owned=23547 and 3440x1440@165; actual="
                    + GpuLiveOwned + "/" + Screen.width + "x" + Screen.height + "@" + hz.ToString("F3", Inv));
                RequireLive(!TightLate.GpuListCaching || TightLate.GpuListReady, "modcpu late cache unavailable; fallback is not candidate evidence");
                GpuLog("late_cache_environment=True owned=" + GpuLiveOwned + " display=" + Screen.width + "x" + Screen.height
                    + "@" + hz.ToString("F3", Inv) + " " + TightLate.GpuListStats); return true;
            }
            // rendermerge playbackready 같은 대기형은 false 가 "아직" 이다(다른 명령처럼 사용법 예외로 떨어지지 않게).
            if(command.StartsWith("rendermerge ",StringComparison.Ordinal))return GpuRenderMergeCommand(command);
#if AUTOTEST
            if(GpuAblationCommand(command))return true;
            if(GpuHideBelowCommand(command))return true;
            if(command.StartsWith("depth ",StringComparison.Ordinal)){GpuLog(DepthCullCommand(command.Substring(6).Trim()));return true;}
            if(GpuEffectCostCommand(command))return true;
            if(GpuStorageCommand(command))return true;
            if(GpuImagePlanCommand(command))return true;
            if(command=="resources mark"){MarkGpuResources();return true;}
            if(command=="effectcache fixture"){TestGpuEffectCache();return true;}
            if(command=="flashfixture"){TestGpuFlash();return true;}
            if(command=="admission on" || command=="admission off")
            {
                RequireLive(!gpuLiveActive && !gpuLivePrepared,"admission mode requires before preparation");
                gpuWorkloadGate=command.EndsWith(" on",StringComparison.Ordinal);
                GpuLog("WORKLOAD_GATE enabled="+gpuWorkloadGate+" default=False");return true;
            }
            if(command=="packetfixture"){GpuLog(GpuDecoPacketFixture.Run());return true;}
            if(command=="packetguardfixture"){GpuLog(PacketGuardFixture());return true;}
            if(GpuPacketCommand(command))return true;
            if(command=="effectcache on"||command=="effectcache off")
            {
                RequireLive(!gpuLiveActive,"effect cache toggle requires inactive GPU ownership");
                gpuEffectCache=command.EndsWith(" on",StringComparison.Ordinal);gpuCurrentFxParsed=false;
                GpuLog("effect_cache="+gpuEffectCache+" research_only=True default=False");return true;
            }
            if(command=="micro begin"||command=="micro end"){GpuMicroWindow(command.EndsWith(" begin",StringComparison.Ordinal)?"begin":"end");return true;}
            if(command=="resources clean" || command=="resources cleanreload"){CheckGpuResources(command.EndsWith("reload",StringComparison.Ordinal));return true;}
            if(command=="resources restoreauto"){RestoreGpuProbeAuto();return true;}
            if(command=="reload")return AutoTest.ReloadGpuTrace();
            if(command=="originaltrace on" || command=="originaltrace off")
            {FastMove.SetGpuOriginalTrace(command.EndsWith(" on",StringComparison.Ordinal));GpuLog("original_guard_trace="+FastMove.GpuOriginalTrace+" one_fallback_only=True performance=False");return true;}
            if(command=="live values"){ProbeGpuActivationValues();return true;}
            if(command=="resumecheck supported" || command=="resumecheck handoff")
            {
                RequireLive(GpuPlaybackState.Paused && !Hitch.Playing && gpuLiveActive && g2Window==-1,
                    "resume fixture requires paused active GPU and stale playing sample");
                RunGpuResumeFrameFixture(command.EndsWith(" handoff",StringComparison.Ordinal));return true;
            }
            if(command.StartsWith("transitioncheck ",StringComparison.Ordinal))
            {
                RequireLive(GpuPlaybackState.Paused && gpuLiveActive && g2Window==-1,"transition fixture requires paused GPU ownership");
                string kind=command.Substring(16);
                RequireLive(new[]{"off","reset","generation","shutdown"}.Contains(kind),"unknown CPU transition");
                var plan=BuildGpuResumePlan(out int unknown);GpuLog("transition_audit kind="+kind+" unobserved_order_excluded="+unknown);
                GpuLog(DecoAnim.TestGpuResumeHandoff(plan,()=>RunGpuCpuTransition(kind)));return true;
            }
            if(command.StartsWith("activationcheck ",StringComparison.Ordinal))
            {
                RequireLive(GpuPlaybackState.Paused && !gpuLiveActive && gpuLivePrepared && g2Window==-1,"activation fixture requires paused prepared CPU ownership");
                string stage="activation_"+command.Substring(16);
                RequireLive(new[]{"activation_after_record","activation_after_capture","activation_after_dispatch"}.Contains(stage),"unknown activation stage");
                GpuLog(DecoAnim.TestGpuResumeRoundtrip(()=>RunGpuActivationFault(stage),d=>gpuLiveMasterByDeco.ContainsKey(d)));return true;
            }
            if(command.StartsWith("recovery ",StringComparison.Ordinal))
            {
                RequireLive(GpuPlaybackState.Paused && gpuLiveActive && g2Window==-1,"recovery fixture requires paused active ownership");
                string stage=command.Substring(9);
                if(stage=="force"){TestGpuForcedQuiescence();return true;}
                RequireLive(new[]{"render_before","render_after","preflight","target_after_channel"}.Contains(stage),"unknown recovery fixture");
                var plan=BuildGpuResumePlan(out int unknown);
                GpuLog("recovery_audit stage="+stage+" unobserved_order_excluded="+unknown);
                GpuLog(DecoAnim.TestGpuResumeHandoff(plan,()=>RunGpuRecoveryFault(stage)));return true;
            }
            if(command=="cpu census")
            {
                RequireLive(gpuLivePrepared && g2Window==-1,"CPU census is a preparation/boundary diagnostic only");
                // Boundary-only lookup; never re-run admission here, as it can
                // update an uninitialized parallax Transform. No frame probes.
                var baselineIndex=new Dictionary<scrDecoration,int>();
                for(int i=0;i<baselineObjects.Length;i++)if(baselineObjects[i])baselineIndex[baselineObjects[i]]=i;
                var visualFlags=new int[baselineObjects.Length];
                bool visualKnown=baselineVisualFlags!=null&&baselineEvents!=null&&baselineVisualFlags.Length==baselineEvents.Length;
                if(visualKnown)for(int e=0;e<baselineEvents.Length;e++)
                    foreach(int i in baselineEvents[e].Targets)visualFlags[i]|=baselineVisualFlags[e];
                string Exclusion(scrDecoration d)
                {
                    if(gpuLiveMasterByDeco.TryGetValue(d,out int master))
                        return GpuCpuFallback(master)?"live_CPU_fallback":"allocated_not_owned";
                    if(!baselineIndex.TryGetValue(d,out int i))return "outside_baseline";
                    var rs=table.Decorations[i].Reasons;
                    return (rs.Count==0?"live_geometry_or_scope_rejection":string.Join("+",rs.OrderBy(r=>r,StringComparer.Ordinal)))
                        +"[visual="+(visualKnown?visualFlags[i].ToString(Inv):"UNMEASURED")+"]";
                }
                GpuLog(DecoAnim.GpuCpuCensus(d=>gpuLiveActive?gpuLiveOwnedSet.Contains(d):gpuLiveMasterByDeco.ContainsKey(d),Exclusion)+" source_clocks="+gpuActiveSourceSlots.Count
                    +" allocated_total="+gpuLiveOwnedIndices.Length+" GPU_owned="+GpuLiveOwned+" GPU_active="+gpuLiveActive
                    +" raw_song="+(scrConductor.instance?scrConductor.instance.songposition_minusi.ToString("R",Inv):"UNMEASURED")
                    +" visual_flag_bits=image1,original_size2,smoothing4,crop8");return true;
            }
            if(command=="resumetest keys" || command=="resumetest gpukeys")
            {
                RequireLive(GpuPlaybackState.Paused && !gpuLiveActive && g2Window==-1,"key fixture requires paused CPU ownership");
                bool gpu=command=="resumetest gpukeys";
                RequireLive(!gpu || gpuLivePrepared,"GPU key fixture requires prepared scope");
                var idle=baselineObjects?.OfType<scrVisualDecoration>().FirstOrDefault(d=>d && d.pivotTrans!=null && d.eventTweens!=null
                    && d.eventTweens.Count==0 && DecoAnim.HasParallax(d) && (!gpu || gpuLiveMasterByDeco.ContainsKey(d)));
                RequireLive(idle!=null,"key fixture has no idle decoration; not measured");
                GpuLog(DecoAnim.GpuResumeKeyFixture(idle,gpu?(Action)(()=>{StartGpuLive();StopGpuLive("live_off");}):null));return true;
            }
            if(command=="resumetest handoff")
            {
                RequireLive(GpuPlaybackState.Paused && gpuLiveActive && g2Window==-1,"resume handoff fixture requires paused GPU ownership");
                var plan=BuildGpuResumePlan(out int unknown);
                GpuLog("resume_handoff unobserved_order_excluded="+unknown);
                GpuLog(DecoAnim.TestGpuResumeHandoff(plan,()=>StopGpuLive("live_off")));return true;
            }
            if(command=="resumetest")
            {
                RequireLive(GpuPlaybackState.Paused && !gpuLiveActive && gpuLivePrepared && g2Window==-1,"resume fixture requires paused prepared CPU playback");
                GpuLog(DecoAnim.TestGpuResumeRoundtrip(()=>{StartGpuLive();StopGpuLive("live_off");},d=>gpuLiveMasterByDeco.ContainsKey(d)));return true;
            }
            if(command=="resumetest result")
            {
                string result=DecoAnim.GpuResumeAuditResult;GpuLog(result);
                RequireLive(result.Contains("frames=12 ") && result.Contains("mismatch=0 ") && !result.Contains("continued=0 "),"resume continuation audit failed");return true;
            }
#endif
            if(command.StartsWith("costprobe ",StringComparison.Ordinal))
            {
                string action=command.Substring(10);
                RequireLive(g2Window==-1,"cost probe is not a G2 acceptance measurement");
                if(action=="report") {GpuLog(GpuDecoCostProbe.Report());return true;}
                RequireLive(!gpuLiveActive || GpuPlaybackState.Paused,"cost probe changes require stopped or paused playback");
                if(action=="on" || action=="reset") {GpuDecoCostProbe.Reset();GpuDecoCostProbe.Enabled=true;}
                else if(action=="off") {GpuLog(GpuDecoCostProbe.Report());GpuDecoCostProbe.Enabled=false;}
                else throw new ArgumentException("costprobe on|off|reset|report");
                GpuLog("cost_probe_enabled="+GpuDecoCostProbe.Enabled+" acceptance=False");return true;
            }
            if(command=="copymask all" || command=="copymask active")
            {
                RequireLive(GpuPlaybackState.Paused && gpuLiveActive && gpuLivePreparedMasked,"paused masked-copy ownership required");
                gpuCopyMaskBypass=command.EndsWith(" all",StringComparison.Ordinal);
                var mask=gpuLiveSlices[gpuLiveCurrentSlice].CopyMask;
                int chunks=0;ulong low=mask.Low,high=mask.High;
                while(low!=0){low&=low-1;chunks++;}while(high!=0){high&=high-1;chunks++;}
                GpuLog("copy_mask bypass="+gpuCopyMaskBypass+" active_chunks="+chunks+" total_chunks="
                    +((gpuLiveOwnedRenderers.Length+511)/512)+" renderer_order_changed=False");return true;
            }
#if AUTOTEST
            if (command == "light prepreuse on" || command == "light prepreuse off" || command == "light prepreuse verify")
            {
                playerPrepReuseEnabled = command != "light prepreuse off";
                playerPrepVerify = command == "light prepreuse verify";
                GpuLog("light prepreuse=" + playerPrepReuseEnabled + " verify=" + playerPrepVerify);
                return true;
            }
#endif
            if(command=="light midreuse on" || command=="light midreuse off")
            {
                DrawCollapsePolicy.MidReusePlan=command.EndsWith(" on",StringComparison.Ordinal);
                GpuLog("light midreuse="+DrawCollapsePolicy.MidReusePlan);return true;
            }
            if(command=="light catchup on" || command=="light catchup off")
            {
                DrawCollapsePolicy.ActivateInCatchUp=command.EndsWith(" on",StringComparison.Ordinal);
                GpuLog("light catchup="+DrawCollapsePolicy.ActivateInCatchUp);return true;
            }
            if(command=="light deferend on" || command=="light deferend off")
            {
                DrawCollapsePolicy.DeferEndOnResult=command.EndsWith(" on",StringComparison.Ordinal);
                GpuLog("light deferend="+DrawCollapsePolicy.DeferEndOnResult);return true;
            }
            if(command=="light prestart on" || command=="light prestart off")
            {
                DrawCollapsePolicy.PreStartActivate=command.EndsWith(" on",StringComparison.Ordinal);
                GpuLog("light prestart="+DrawCollapsePolicy.PreStartActivate);return true;
            }
            if(command.StartsWith("vrambudget ",StringComparison.Ordinal))
            {
                RequireLive(!gpuLiveActive,"vrambudget must be set before live prepare/on");
                string v=command.Substring(11).Trim();
                if(v=="on")DrawCollapsePolicy.VramBudget=true;else if(v=="off")DrawCollapsePolicy.VramBudget=false;
                else {DrawCollapsePolicy.VramBudget=true;DrawCollapsePolicy.VramReserveMB=int.Parse(v,Inv);}
                GpuLog("vrambudget="+DrawCollapsePolicy.VramBudget+" reserve_mb="+DrawCollapsePolicy.VramReserveMB+" monitor_used_mb="+SystemMonitor.VramUsedMB.ToString("F0",Inv));return true;
            }
            if(command=="zeroalpha on" || command=="zeroalpha off")
            {
                RequireLive(g2Window==-1 && (!gpuLiveActive || GpuPlaybackState.Paused),"zeroalpha changes require stopped or paused playback");
                bool next=command.EndsWith(" on",StringComparison.Ordinal);
                RequireLive(!next || GpuDecoNativeBatch.Enabled,"zeroalpha requires independent renderer path");
                gpuZeroAlpha=next;foreach(var slice in gpuLiveSlices)slice.RefreshAlpha();
                GpuLog("zeroalpha="+gpuZeroAlpha+" rule=both_factors_constant_one_exactly_zero count="+gpuLiveSlices.Count+" collisions_changed=0");return true;
            }
            if (command.StartsWith("g2 ", StringComparison.OrdinalIgnoreCase)) return HandleG2Command(command.Substring(3));
            if (command=="threadcpu on" || command=="threadcpu off")
            {
                RequireLive(g2Window==-1,"threadcpu changes require no active G2 window");
#if AUTOTEST
                RequireLive(gpuMicroTick==0,"threadcpu changes require no active micro window");
#endif
    #if DEV || AUTOTEST
            g2ThreadCpu?.Dispose();g2ThreadCpu=null;
#endif
    #if DEV || AUTOTEST
            g2RenderMetrics?.Dispose();g2RenderMetrics=null;
#endif
                GpuDecoThreadCpu.Enabled=command.EndsWith(" on",StringComparison.Ordinal);
                GpuLog("threadcpu enabled="+GpuDecoThreadCpu.Enabled+" sampling=G2_or_explicit_micro_boundaries_only scheduling_changes=0");return true;
            }
            if (command == "reset")
            {
                InvalidateGpuSnapshot(); StopGpuLive("reset");
#if AUTOTEST
                gpuPixelGate = new GpuDecoPixelGate();
                GpuDecoSnapshot.SetDiagnostic("off");
#endif
                gpuCapture = false; gpuSource = null; gpuPrepareWatch = null; gpuExportOwnedLow = false; gpuExports = 0; GpuLog("export_result_reset=True"); return true;
            }
            if (command == "prepare") { gpuCaptureEpoch++; gpuCapture = true; ResetGpuFrames(); gpuPrepareWatch = Stopwatch.StartNew(); GpuLog("prepare_begin budget_ms=300000 includes=open,bake,seek,export source_clock_capture=True"); return true; }
            if (command == "off") { InvalidateGpuSnapshot(); StopGpuLive("off"); gpuCapture = false; gpuSource = null; gpuPrepareWatch = null; GpuLog("on=False owned=0"); return true; }
            if (command == "state")
            {
#if AUTOTEST
                bool anyOn = GpuDecoSnapshot.Active || gpuLiveActive;
                int anyOwned = GpuDecoSnapshot.Active ? GpuDecoSnapshot.Owned : GpuLiveOwned;
                string stg = gpuLiveActive ? "live-G2" : "paused-G1";
                GpuLog("on=" + anyOn + " owned=" + anyOwned + " stage=" + stg + " ready=" + ready + " generation=" + Generation);
#else
                GpuLog("on=" + gpuLiveActive + " owned=" + GpuLiveOwned + " stage=" + (gpuLiveActive ? "live-G2" : "export-lab") + " ready=" + ready + " generation=" + Generation);
#endif
                return true;
            }
#if AUTOTEST
            // Request A.1: 1-command 5-candidate isolator on the current paused frame (multi-frame async readback state machine)
            if(command.StartsWith("alpha pixel ",StringComparison.Ordinal))
            {
                int sample=int.Parse(command.Substring(12),Inv);
                RequireLive(GpuPlaybackState.Paused && gpuLiveActive && !gpuZeroAlpha,"alpha pixel requires restored unculled live state");
                var diff=FrameCompare.GatePixel(out long restored,out bool stable,false);
                FrameCompare.SaveGateShots("gpudeco-alpha-live-"+sample+"-"+DateTime.UtcNow.ToString("yyyyMMddHHmmssfff",Inv));
                GpuLog("zeroalpha_pixel sample="+sample+" different="+diff.Changed+" pixels="+diff.OutsidePixels+" maxdiff="+diff.Max.Max()+" aa2="+restored+" stable="+stable
                    +" scope=live_cull_off_on_off_same_frozen_frame "+GpuDecoRenderMetrics.ScreenState());
                RequireLive(diff.Changed==0 && diff.Max.Max()==0 && restored==0 && stable,"zeroalpha paired pixels changed");return true;
            }
            if(command=="orderprobe") {GpuDecoOrderProbe.Run();return true;}
            if(command=="orderprobe scene") {GpuDecoOrderProbe.Run(true);return true;}
            if(command=="nativecopy on" || command=="nativecopy off" || command=="nativecopy on8" || command=="nativecopy on8masked" || command=="nativecopy onmasked")
            {
                RequireLive(!gpuLiveActive && !GpuDecoSnapshot.Active,"stop drawing before changing native copy mode");
                bool enabled=command!="nativecopy off";
                RequireLive(!enabled || (GpuDecoNativeBatch.Enabled && !GpuDecoNativeBatch.StaticCombine),"native copy requires nativebatch on");
                GpuDecoCopy.Enabled=enabled;
                GpuDecoCopy.EightUavEnabled=command=="nativecopy on8" || command=="nativecopy on8masked";
                GpuDecoCopy.MaskedEnabled=command=="nativecopy on8masked" || command=="nativecopy onmasked";
                GpuLog("native_copy="+enabled+" eight_uav="+GpuDecoCopy.EightUavEnabled+" masked="+GpuDecoCopy.MaskedEnabled+" active_contexts="+GpuDecoCopy.ActiveContexts);return true;
            }
            if(command=="nativebatch on" || command=="nativebatch off" || command=="nativebatch static" || command=="nativebatch staticbounds")
            {
                RequireLive(!gpuLiveActive && !GpuDecoSnapshot.Active,"stop drawing before changing native batch mode");
                GpuDecoNativeBatch.Enabled=command!="nativebatch off";
                GpuDecoNativeBatch.StaticCombine=command=="nativebatch static" || command=="nativebatch staticbounds";
                GpuDecoNativeBatch.RestoreSortBounds=command=="nativebatch staticbounds";
                GpuLog("native_batch="+GpuDecoNativeBatch.Enabled+" static_batch="+GpuDecoNativeBatch.StaticCombine+" restore_sort_bounds="+GpuDecoNativeBatch.RestoreSortBounds+" live_validated=False");return true;
            }
            if (command == "diag5")
                return StepG1Diag5();
            // Request A.2: Automated binary search isolating the minimal offending decoration set in the top diff region
            if (command.StartsWith("bisect", StringComparison.OrdinalIgnoreCase))
            {
                int regIdx = 0;
                if (command.Length > 6) int.TryParse(command.Substring(6).Trim(), NumberStyles.Integer, Inv, out regIdx);
                return StepG1Bisect(regIdx);
            }
            // Request A.2: CPU vs GPU vertex world/clip/screen & RGBA oracle comparison
            if (command.StartsWith("oracle", StringComparison.OrdinalIgnoreCase))
            {
                int targetId = 0;
                if (command.Length > 6) int.TryParse(command.Substring(6).Trim(), NumberStyles.Integer, Inv, out targetId);
                bool startedHere = false;
                if (!GpuDecoSnapshot.Active)
                {
                    GpuDecoSnapshot.Start(gpuLastSnapshot, baselineObjects, gpuBundlePath);
                    startedHere = true;
                }
                try { GpuDecoSnapshot.CompareSpriteVsGpuOracle(baselineObjects, targetId, 32); }
                finally { if (startedHere) GpuDecoSnapshot.Stop(); }
                return true;
            }
            if (command.StartsWith("diagnostic ", StringComparison.OrdinalIgnoreCase))
            {
                string mode = command.Substring(11).Trim();
                if (mode == "pixel")
                {
                    if (GpuDecoSnapshot.Active || gpuLastSnapshot == null || !GpuPlaybackState.Paused
                        || gpuSnapshotGeneration != Generation || !scrConductor.instance
                        || Math.Abs(scrConductor.instance.songposition_minusi - gpuLastSnapshot.RawTime) > 1e-6)
                        throw new InvalidOperationException("diagnostic pixel requires draw off + unchanged paused export");
                    gpuPixelGate.Diagnostic();
                    var r = FrameCompare.GatePixel(out long restored, out bool stable, false);
                    FrameCompare.SaveGateShots("gpudeco-attribution-" + GpuDecoSnapshot.DiagnosticMode + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture));
                    GpuLog("GPUDECO_ATTRIBUTION=MEASURED mode=" + GpuDecoSnapshot.DiagnosticMode + " raw=" + gpuLastSnapshot.RawTime.ToString("R", CultureInfo.InvariantCulture)
                        + " changed=" + r.Changed + " total=" + r.OutsidePixels + " max=" + r.Max.Max() + " aa2=" + restored + " stable=" + stable + " regions=" + r.Regions
                        + " acceptance=NOT_EVALUATED live_animation=UNMEASURED");
                    TraceGpuPixelRegions(r.Regions);
                    return true;
                }
                GpuDecoSnapshot.SetDiagnostic(mode);
                if (mode != "off") gpuPixelGate.Diagnostic();
                GpuLog("diagnostic=" + mode + " acceptance=BLOCKED_UNTIL_RESET"); return true;
            }
            if (command == "draw off") { GpuDecoSnapshot.Stop(); return true; }
            if (command == "on")
            {
                if (gpuSnapshotGeneration == Generation && gpuLastSnapshot != null)
                {
                    gpuLastG0 = false;
                    try
                    {
                        if (string.IsNullOrEmpty(gpuBundlePath)) throw new InvalidOperationException("gpudeco: fresh export + bundle <path> required");
                        gpuLastG0 = GpuDecoSnapshot.Start(gpuLastSnapshot, baselineObjects, gpuBundlePath);
                    }
                    catch (Exception e) { gpuPixelGate.Error = e.Message.Contains("G0_FAIL") ? "G0_FAIL" : "renderer_error"; GpuLog("GPUDECO_G1=" + (gpuPixelGate.Error == "G0_FAIL" ? "G0_FAIL" : "ERROR") + " stage=paused-render reason=" + e.GetType().Name + ":" + e.Message); throw; }
                    return true;
                }
                if (gpuLivePrepared) { StartGpuLive(); return true; }
                gpuPixelGate.Error = "renderer_error";
                GpuLog("GPUDECO_G1=ERROR stage=paused-render reason=InvalidOperationException:gpudeco: fresh export + bundle <path> required");
                throw new InvalidOperationException("gpudeco: fresh export + bundle <path> required");
            }
            if (command.StartsWith("pixel ", StringComparison.OrdinalIgnoreCase))
            {
                int index = int.Parse(command.Substring(6), CultureInfo.InvariantCulture);
                if (GpuDecoSnapshot.Active || gpuLastSnapshot == null || index < 0 || index > 2 || Math.Abs(gpuLastSnapshot.RawTime - new[] { 262, 270, 276 }[index]) > .25
                    || gpuSnapshotGeneration != Generation || !scrConductor.instance || Math.Abs(scrConductor.instance.songposition_minusi - gpuLastSnapshot.RawTime) > 1e-6)
                { gpuPixelGate.Error = "invalid_pixel_state"; GpuLog("GPUDECO_G1=ERROR stage=pixel reason=invalid_pixel_state"); throw new InvalidOperationException("gpudeco pixel: draw off + same paused export/sample required"); }
                var r = FrameCompare.GatePixel(out long restored, out bool stable, false);
                FrameCompare.SaveGateShots("gpudeco-" + new[] { 262, 270, 276 }[index] + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture));
                gpuPixelGate.Pixel(index, gpuLastSnapshot.Awake, gpuLastSnapshot.Items.Length, gpuLastG0, r.Changed, r.OutsidePixels, r.Max.Max(), restored, stable);
                GpuLog("G1 sample=" + index + " raw=" + gpuLastSnapshot.RawTime.ToString("R", CultureInfo.InvariantCulture) + " different=" + r.Changed + " pixels=" + r.OutsidePixels + " maxdiff=" + r.Max.Max() + " aa2=" + restored + " stable=" + stable + " regions=" + r.Regions + " mask=none auxiliary=" + GpuDecoCoverage.Auxiliary(gpuLastSnapshot.Awake));
                if (r.Max.Max() > 3 || r.Ratio > .003) TraceGpuPixelRegions(r.Regions);
                return true;
            }
            if (command == "result") { string verdict = gpuPixelGate.Verdict(out string reason); GpuLog("GPUDECO_G1=" + (gpuExportOwnedLow ? "OWNED_LOW" : verdict) + " scope=paused_G1 exports=" + gpuExports + " reason=" + reason + " live_animation=" + (g2WindowSeen.Any(x => x) ? "MEASURED" : "UNMEASURED") + " G2=" + (g2WindowSeen.Any(x => x) ? "MEASURED" : "UNMEASURED")); return true; }
            if (command.StartsWith("export ", StringComparison.OrdinalIgnoreCase)) { ExportGpu(command.Substring(7).Trim()); return true; }
#endif
            if (command == "result") { GpuLog("GPUDECO_G1=" + (gpuExportOwnedLow ? "OWNED_LOW" : "ERROR") + " exports=" + gpuExports + " reason=AUTOTEST_paused_pixel_gate_required"); return true; }
            if (command == "on")
            {
                if (gpuLivePrepared) { StartGpuLive(); return true; }
                throw new InvalidOperationException("gpudeco on: live prepare or AUTOTEST paused G1 gate required");
            }
            throw new ArgumentException("gpudeco off|state|scheduled|ready|live prepare|live on|live off|live state|g2 ...|diag5|bisect|oracle|export <새 파일 경로>(AUTOTEST 전용)");
        }
#endif
#if AUTOTEST
        static void GpuLog(string s) { Lg.I("[gpudeco] " + s); }
#else
        static void GpuLog(string s) { if (!GpuDecoPlayer.Product) Lg.I("[gpudeco] " + s); }
#endif
        static AssetBundle LoadPlayerGpuBundle()
        {
            using (var stream = typeof(DecoBake).Assembly.GetManifestResourceStream("StutterFix.gpudeco"))
            {
                RequireLive(stream != null, "GPU 장식 번들 없음");
                var bytes = new byte[checked((int)stream.Length)];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int count = stream.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) throw new EndOfStreamException("GPU 장식 번들 읽기 실패");
                    offset += count;
                }
                return AssetBundle.LoadFromMemory(bytes);
            }
        }
#if AUTOTEST
        // Request A.1: Multi-frame state machine running FrameCompare.Step across all 6 diagnostic modes on the same paused frame
        static readonly string[] G1DiagModes = { "unorm8", "floatcolor", "single", "world", "localz", "float_single_localz" };
        static int g1DiagIndex = -1, g1DiagPhase = 0, g1DiagWait = 0;

        static bool StepG1CaptureCycle(HashSet<int> excludedIds, out FrameCompareMetrics.Result result, out long restored, out bool stable)
        {
            result = null; restored = 0; stable = false;
            switch (g1DiagPhase)
            {
                case 0:
                    if (GpuDecoSnapshot.Active) GpuDecoSnapshot.Stop();
                    g1DiagPhase = 1;
                    return false;
                case 1:
                    if (!FrameCompare.Step("grab A")) return false;
                    GpuDecoSnapshot.Start(gpuLastSnapshot, baselineObjects, gpuBundlePath, excludedIds);
                    g1DiagWait = 0;
                    g1DiagPhase = 2;
                    return false;
                case 2:
                    if (++g1DiagWait < 3) return false;
                    g1DiagPhase = 3;
                    return false;
                case 3:
                    if (!FrameCompare.Step("grab B")) return false;
                    GpuDecoSnapshot.Stop();
                    g1DiagWait = 0;
                    g1DiagPhase = 4;
                    return false;
                case 4:
                    if (++g1DiagWait < 3) return false;
                    g1DiagPhase = 5;
                    return false;
                case 5:
                    if (!FrameCompare.Step("grab A2")) return false;
                    g1DiagPhase = 6;
                    return false;
                case 6:
                    if (!FrameCompare.Step("assertzero A A2 png")) return false;
                    g1DiagPhase = 7;
                    return false;
                case 7:
                    if (!FrameCompare.Step("diff A B 0 png")) return false;
                    result = FrameCompare.GatePixel(out restored, out stable, false);
                    g1DiagPhase = 0;
                    return true;
                default:
                    g1DiagPhase = 0;
                    return true;
            }
        }

        static bool StepG1Diag5()
        {
            if (gpuLastSnapshot == null || !GpuPlaybackState.Paused || gpuSnapshotGeneration != Generation || string.IsNullOrEmpty(gpuBundlePath))
                throw new InvalidOperationException("gpudeco diag5 requires paused frame after gpudeco export + bundle");
            if (g1DiagIndex < 0)
            {
                gpuPixelGate.Diagnostic();
                g1DiagIndex = 0;
                g1DiagPhase = 0;
                GpuDecoSnapshot.SetDiagnostic(G1DiagModes[0]);
            }
            if (!StepG1CaptureCycle(null, out var r, out long restored, out bool stable))
                return false;
            string m = G1DiagModes[g1DiagIndex];
            GpuLog("G1_diag5 mode=" + m
                + " raw=" + gpuLastSnapshot.RawTime.ToString("R", Inv)
                + " changed=" + r.Changed
                + " maxdiff=" + r.Max.Max()
                + " max_rgba=" + string.Join(",", r.Max)
                + " aa2=" + restored
                + " stable=" + stable
                + " regions=" + r.Regions);
            g1DiagIndex++;
            if (g1DiagIndex < G1DiagModes.Length)
            {
                GpuDecoSnapshot.SetDiagnostic(G1DiagModes[g1DiagIndex]);
                return false;
            }
            g1DiagIndex = -1;
            GpuDecoSnapshot.SetDiagnostic("off");
            return true;
        }

        // Request A.2: Detailed diff-region dump (both owned items AND non-owned barrier renderers)
        static void TraceGpuPixelRegions(string regions)
        {
            var cam = GpuDecoScene.FindMain(); if (!cam || gpuLastSnapshot == null || string.IsNullOrEmpty(regions)) return;
            var ownedByRenderer = new Dictionary<int, GpuDecoData.Item>();
            foreach (var item in gpuLastSnapshot.Items)
            {
                var d = baselineObjects[item.Index] as scrVisualDecoration;
                if (d && d.spriteRenderer) ownedByRenderer[d.spriteRenderer.GetInstanceID()] = item;
            }
            foreach (string token in regions.Split(';'))
            {
                int close = token.IndexOf(')'); if (!token.StartsWith("(") || close < 0) continue;
                var v = token.Substring(1, close - 1).Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                if (v.Length != 4) continue;
                var area = new Rect(v[0], v[1], v[2], v[3]);
                int count = 0;
                foreach (var item in gpuLastSnapshot.Items)
                {
                    var p = Enumerable.Range(0, 4).Select(k => cam.WorldToScreenPoint(new Vector3(item.World[k * 3], item.World[k * 3 + 1], item.World[k * 3 + 2]))).ToArray();
                    var box = Rect.MinMaxRect(p.Min(x => x.x), p.Min(x => x.y), p.Max(x => x.x), p.Max(x => x.y));
                    if (!box.Overlaps(area)) continue;
                    var d = baselineObjects[item.Index] as scrVisualDecoration;
                    var sr = d ? d.spriteRenderer : null;
                    var m = sr ? sr.sharedMaterial : null;
                    string blend = m ? string.Join(",", new[] { "_SrcBlend", "_DstBlend", "_BlendOp" }.Select(n => n + "=" + (m.HasProperty(n) ? m.GetFloat(n).ToString("R", CultureInfo.InvariantCulture) : "absent"))) : "missing";
                    int spriteVerts = (sr && sr.sprite) ? sr.sprite.vertices.Length : -1;
                    float boundsZ = sr ? sr.bounds.center.z : float.NaN;
                    GpuLog("G1_region_candidate role=OWNED region=" + token + " index=" + item.Index + " id=" + item.Id
                        + " tex=" + item.TextureId + " mat=" + item.MaterialId
                        + " layer=" + item.Layer + " order=" + item.Order
                        + " z=" + item.World[2].ToString("R", CultureInfo.InvariantCulture)
                        + " boundsZ=" + boundsZ.ToString("R", CultureInfo.InvariantCulture)
                        + " alpha=" + item.Color[3].ToString("R", CultureInfo.InvariantCulture)
                        + " spriteVerts=" + spriteVerts
                        + " screenRect=(" + box.xMin.ToString("F1", Inv) + "," + box.yMin.ToString("F1", Inv) + "," + box.width.ToString("F1", Inv) + "," + box.height.ToString("F1", Inv) + ")"
                        + " blend=" + blend);
                    if (++count >= 16) break;
                }
                int barrierCount = 0;
                foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                {
                    if (!r || !r.gameObject.scene.IsValid() || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff
                        || (cam.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                    if (ownedByRenderer.ContainsKey(r.GetInstanceID())) continue;
                    var b = r.bounds;
                    Vector3 sMin = cam.WorldToScreenPoint(b.min), sMax = cam.WorldToScreenPoint(b.max);
                    var box = Rect.MinMaxRect(Mathf.Min(sMin.x, sMax.x), Mathf.Min(sMin.y, sMax.y), Mathf.Max(sMin.x, sMax.x), Mathf.Max(sMin.y, sMax.y));
                    if (!box.Overlaps(area)) continue;
                    var m = r.sharedMaterial;
                    GpuLog("G1_region_candidate role=BARRIER region=" + token + " rendererId=" + r.GetInstanceID()
                        + " type=" + r.GetType().Name + " name=" + r.name
                        + " mat=" + (m ? m.GetInstanceID() : 0) + " shader=" + (m && m.shader ? m.shader.name : "none")
                        + " layer=" + r.sortingLayerID + " order=" + r.sortingOrder
                        + " boundsZ=" + b.center.z.ToString("R", Inv));
                    if (++barrierCount >= 8) break;
                }
            }
        }

        // Request A.2: Multi-frame automated binary search excluding subsets of region-overlapping decorations
        static int g1BisectStage = -1, g1BisectLo = 0, g1BisectHi = 0, g1BisectStepCount = 0, g1BisectBaseMax = 0;
        static string g1BisectTargetPrefix;
        static readonly List<int> g1BisectCandidates = new List<int>();
        static HashSet<int> g1BisectActiveExcl;

        static bool StepG1Bisect(int regionIndex)
        {
            if (gpuLastSnapshot == null || !GpuPlaybackState.Paused || gpuSnapshotGeneration != Generation || string.IsNullOrEmpty(gpuBundlePath))
                throw new InvalidOperationException("gpudeco bisect requires paused frame after gpudeco export + bundle");
            if (g1BisectStage < 0)
            {
                gpuPixelGate.Diagnostic();
                GpuDecoSnapshot.SetDiagnostic("off");
                g1BisectStage = 0;
                g1DiagPhase = 0;
                g1BisectStepCount = 0;
                g1BisectCandidates.Clear();
                g1BisectActiveExcl = null;
            }
            if (!StepG1CaptureCycle(g1BisectActiveExcl, out var res, out _, out _))
                return false;

            if (g1BisectStage == 0)
            {
                g1BisectBaseMax = res.Max.Max();
                GpuLog("G1_bisect_start base_changed=" + res.Changed + " base_max=" + g1BisectBaseMax + " regions=" + res.Regions);
                if (g1BisectBaseMax <= 3 || string.IsNullOrEmpty(res.Regions))
                {
                    GpuLog("G1_bisect_done status=already_within_tolerance max=" + g1BisectBaseMax);
                    g1BisectStage = -1;
                    return true;
                }
                var tokens = res.Regions.Split(';').Where(t => t.StartsWith("(") && t.Contains(")")).ToArray();
                if (tokens.Length == 0) { g1BisectStage = -1; return true; }
                string targetToken = tokens[Math.Min(Math.Max(0, regionIndex), tokens.Length - 1)];
                int close = targetToken.IndexOf(')');
                g1BisectTargetPrefix = targetToken.Substring(0, close + 1);
                var coords = targetToken.Substring(1, close - 1).Split(',').Select(x => float.Parse(x, Inv)).ToArray();
                var area = new Rect(coords[0], coords[1], coords[2], coords[3]);
                var cam = GpuDecoScene.FindMain();
                foreach (var item in gpuLastSnapshot.Items)
                {
                    var p = Enumerable.Range(0, 4).Select(k => cam.WorldToScreenPoint(new Vector3(item.World[k * 3], item.World[k * 3 + 1], item.World[k * 3 + 2]))).ToArray();
                    var box = Rect.MinMaxRect(p.Min(x => x.x), p.Min(x => x.y), p.Max(x => x.x), p.Max(x => x.y));
                    if (box.Overlaps(area)) g1BisectCandidates.Add(item.Id);
                }
                GpuLog("G1_bisect_candidates region=" + targetToken + " count=" + g1BisectCandidates.Count + " ids=" + string.Join(",", g1BisectCandidates));
                if (g1BisectCandidates.Count == 0) { g1BisectStage = -1; return true; }
                g1BisectLo = 0;
                g1BisectHi = g1BisectCandidates.Count - 1;
                if (g1BisectLo == g1BisectHi)
                {
                    FinishG1Bisect();
                    return true;
                }
                g1BisectStage = 1;
                PrepareNextG1BisectHalf();
                return false;
            }

            int mid = (g1BisectLo + g1BisectHi) / 2;
            bool regionGone = string.IsNullOrEmpty(res.Regions) || !res.Regions.Contains(g1BisectTargetPrefix);
            GpuLog("G1_bisect_step step=" + (++g1BisectStepCount) + " range=[" + g1BisectLo + ".." + mid + "]/" + g1BisectHi
                + " excluded=" + g1BisectActiveExcl.Count + " max=" + res.Max.Max() + " changed=" + res.Changed
                + " region_cleared=" + regionGone + " regions=" + res.Regions);
            if (regionGone || res.Max.Max() < g1BisectBaseMax)
                g1BisectHi = mid;
            else
                g1BisectLo = mid + 1;

            if (g1BisectLo < g1BisectHi)
            {
                PrepareNextG1BisectHalf();
                return false;
            }
            FinishG1Bisect();
            return true;
        }

        static void PrepareNextG1BisectHalf()
        {
            int mid = (g1BisectLo + g1BisectHi) / 2;
            g1BisectActiveExcl = new HashSet<int>();
            for (int i = g1BisectLo; i <= mid; i++) g1BisectActiveExcl.Add(g1BisectCandidates[i]);
        }

        static void FinishG1Bisect()
        {
            int culpritId = g1BisectCandidates[g1BisectLo];
            var culpritItem = gpuLastSnapshot.Items.First(x => x.Id == culpritId);
            GpuLog("G1_bisect_culprit id=" + culpritId + " index=" + culpritItem.Index
                + " tex=" + culpritItem.TextureId + " mat=" + culpritItem.MaterialId
                + " order=" + culpritItem.Order + " z=" + culpritItem.World[2].ToString("R", Inv)
                + " alpha=" + culpritItem.Color[3].ToString("R", Inv));
            GpuDecoSnapshot.Start(gpuLastSnapshot, baselineObjects, gpuBundlePath);
            try { GpuDecoSnapshot.CompareSpriteVsGpuOracle(baselineObjects, culpritId, 4); }
            finally { GpuDecoSnapshot.Stop(); }
            g1BisectStage = -1;
            g1BisectActiveExcl = null;
        }

#if DEV || AUTOTEST
        static void Put(float[] output, int index, Vector3 v) { output[index] = v.x; output[index + 1] = v.y; output[index + 2] = v.z; }
        static void ExportGpuAnchors(scrDecoration d, GpuDecoData.Item item, List<GpuDecoData.SourceClock> clocks,
            Dictionary<long, int> indices, Dictionary<string, int> counters)
        {
            foreach (var pair in d.eventTweens)
            {
                var r = pair.Value?.id as DecoAnim.Rec;
                if (r == null || r.GpuStartFrame < 0 || r.GpuGeneration != Generation || r.GpuCaptureEpoch != gpuCaptureEpoch || !ReferenceEquals(r.D, d)) continue;
                if (!r.Started && (!r.Running || r.Pos != 0 || r.Key == 7 || r.Key == 8)) continue;
                if (r.Pos < 0 || r.Dur <= 0 || (!r.Running && r.Pos < r.Dur)) continue;
                bool completed = !r.Running && r.Pos >= r.Dur;
                int clock = -1;
                long token = ((long)r.GpuSource << 32) | (uint)r.GpuStartFrame;
                if (!completed && !indices.TryGetValue(token, out clock))
                {
                    indices.Add(token, clock = clocks.Count);
                    clocks.Add(new GpuDecoData.SourceClock { Id = r.GpuSource, StartFrame = r.GpuStartFrame, StartSong = r.GpuStartSong, Progress = r.Pos });
                }
                if (!completed && clocks[clock].Progress != r.Pos) throw new InvalidOperationException("export: 같은 소스의 실제 진행값 불일치 source=" + r.GpuSource);
                Action<int, float, float, bool> add = (ch, start, target, scale) =>
                {
                    var s = new DecoBakeCore.Segment
                    {
                        Duration = r.Dur, Start = start, Target = target, End = target,
                        Ease = (int)r.E, Over = r.Over, Period = r.Period, IsScale = scale
                    };
                    if (scale) s.End = start + (target - start) * ZeroTween.Eval(r.E, r.Dur, r.Dur, r.Over, r.Period);
                    if (completed) s.Duration = 0;
                    item.Anchors[ch] = new GpuDecoData.Anchor { Valid = true, Clock = clock, Segment = s };
                    if (!r.Started) { counters.TryGetValue("pending_start", out int pending); counters["pending_start"] = pending + 1; }
                };
                switch (r.Key)
                {
                    case 1: case 2: case 3: case 4: case 5: case 10: case 12: case 13:
                        int ch = r.Key <= 5 ? r.Key - 1 : r.Key == 10 ? 11 : r.Key + 2;
                        add(ch, r.FStart, r.FEnd, false); break;
                    case 7: add(5, r.VStart.x, r.VEnd.x, true); break;
                    case 8: add(6, r.VStart.y, r.VEnd.y, true); break;
                    case 9:
                        for (int c = 0; c < 4; c++) add(7 + c, r.CStart[c], r.CEnd[c], false); break;
                    case 11:
                        add(12, r.VStart.x, r.VEnd.x, true); add(13, r.VStart.y, r.VEnd.y, true); break;
                }
            }
            for (int ch = 0; ch < 16; ch++)
            {
                string key = !item.Anchors[ch].Valid ? "table_fallback" : item.Anchors[ch].Segment.Duration == 0 ? "completed_endpoint" : "anchored";
                counters.TryGetValue(key, out int n); counters[key] = n + 1;
            }
        }
        static void ExportGpu(string path)
        {
            CheckGpuPrepareBudget();
            string output = Path.GetFullPath(path);
            if (!gpuCapture) throw new InvalidOperationException("export: gpudeco prepare 후 실제 효과 시작 관찰 필요");
            if (File.Exists(output))
            {
                GpuLog("GPUDECO_G1=ERROR stage=export reason=output_exists path=" + output);
                throw new IOException("export: 기존 정답 파일 보존; 생성기로 새 출력 폴더를 지정하세요: " + output);
            }
            var watch = Stopwatch.StartNew();
            if (!ready || table == null || Adopting || LiveDecoRenderer.Active) throw new InvalidOperationException("export: bake ready, adopt/livedeco off 필요");
            if (!ADOBase.controller || !ADOBase.controller.paused || Time.timeScale != 0) throw new InvalidOperationException("export: framecmp pause 필요");
            ValidateBaseline();
            var cam = GpuDecoScene.FindMain(); var camy = ADOBase.controller.camy;
            if (!cam || !cam.orthographic || !camy || !Dormancy.LiveTrackingReady) throw new InvalidOperationException("export: 직교 카메라/Dormancy 필요");
            if (!manager || manager.transform.position != Vector3.zero || manager.transform.rotation != Quaternion.identity || manager.transform.lossyScale != Vector3.one)
                throw new InvalidOperationException("export: 관리자 변환이 단위 변환이 아님");
            var data = new GpuDecoData
            {
                RawTime = scrConductor.instance.songposition_minusi, BakeTime = BakeTime, Pitch = table.Pitch,
                TweenScale = table.TweenScale, Frame = Time.frameCount, Awake = Dormancy.AwakeList.Count, Supported = table.Supported, Fingerprint = TableFingerprint(),
                PixelsPerWorld = Mathf.Max(cam.pixelHeight / (2 * cam.orthographicSize), cam.pixelWidth / (2 * cam.orthographicSize * cam.aspect))
            };
            var ct = camy.transform; data.Camera = new[] { ct.position.x, ct.position.y, ct.eulerAngles.z,
                camy.camobj.orthographicSize * .2f / (ADOBase.customLevel.levelData.camZoom / 100f) };
            var awakeSet = new HashSet<scrDecoration>(Dormancy.AwakeList); var items = new List<GpuDecoData.Item>();
            var reasons = new SortedDictionary<string, int>();
            var sources = new List<GpuDecoData.SourceClock>(); var sourceIndices = new Dictionary<long, int>();
            var anchorCounts = new Dictionary<string, int>();
            for (int index = 0; index < baselineObjects.Length; index++)
            {
                var d = baselineObjects[index] as scrVisualDecoration;
                if (!d || !awakeSet.Contains(d)) continue;
                string why = table.Decorations[index].Reasons.Count != 0 ? "bake-unsupported" : LiveDecoRenderer.ExportReason(d, cam, manager);
                if (why == null && d.parallax.clampToScreen && !DrawCollapsePolicy.ScreenFixed) why = "clamp-screen";
                if (why == null && !DrawCollapsePolicy.AllowOversized && !GpuDecoCoverage.Auxiliary(data.Awake) && d.spriteRenderer != null)
                {
                    var bSize = d.spriteRenderer.bounds.size;
                    if (bSize.x > 25f || bSize.y > 25f) why = "oversized-world-quad";
                }
                var r = d.spriteRenderer; LiveDecoGeometry geometry = null;
                if (why == null)
                {
                    var s = r.sprite;
                    if (s.vertices.Length != 4 || s.uv.Length != 4 || s.triangles.Length != 6) why = "nonquad";
                    else geometry = LiveDecoGeometry.Capture(d.pivotTrans, d.childTransform, r.transform, s.vertices, r.flipX, r.flipY);
                    if (geometry == null) why = "child-chain";
                }
                if (why != null) { reasons.TryGetValue(why, out int n); reasons[why] = n + 1; continue; }
                var item = new GpuDecoData.Item
                {
                    Index = index, Id = d.GetInstanceID(), MaterialId = r.sharedMaterial.GetInstanceID(), TextureId = r.sprite.texture.GetInstanceID(),
                    Layer = r.sortingLayerID, Order = r.sortingOrder, Placement = PlacementText(d.placementType),
                    Flags = (d.lockScale ? 1 : 0) | (d.lockRotation ? 2 : 0) | (d.parallax.dontAlterX ? 4 : 0) | (d.parallax.dontAlterY ? 8 : 0) | (r.flipX ? 16 : 0) | (r.flipY ? 32 : 0)
                        | (DrawCollapsePolicy.ScreenFixed && d.parallax.clampToScreen ? 128 : 0) | (DrawCollapsePolicy.ScreenFixed && d.placementType == DecPlacementType.CameraAspect ? 256 : 0)
                };
                var ts = d.scaleMultiplier * d.textureScaleMultiplier;
                item.Constants = new[] { ts.x, ts.y, d.textureScaleMultiplier.x, d.textureScaleMultiplier.y, d.startRot, d.croppedPivotOffset.x, d.croppedPivotOffset.y, d.pivotTrans.position.z }; item.RepeatX = GpuDecoBlend.EffectiveRepeat(r, "RepeatX"); item.RepeatY = GpuDecoBlend.EffectiveRepeat(r, "RepeatY"); item.WrapU = r.sprite && r.sprite.texture && r.sprite.texture.wrapModeU == TextureWrapMode.Repeat; item.WrapV = r.sprite && r.sprite.texture && r.sprite.texture.wrapModeV == TextureWrapMode.Repeat; item.BlendMode = GpuDecoBlend.ItemMode(d, r);
                if (ts.x == 0 || ts.y == 0 || d.textureScaleMultiplier.x == 0 || d.textureScaleMultiplier.y == 0) throw new InvalidOperationException("export: zero static scale");
                var c = d.color; var p = d.parallax.multiplier;
                item.Actual = new[] { d.pivotPosVec.x, d.pivotPosVec.y, d.pivotOffsetVec.x, d.pivotOffsetVec.y, d.rotAngle, d.scaleVec.x, d.scaleVec.y,
                    c.r, c.g, c.b, c.a, d.opacity, p.x, p.y, d.parallaxOffset.x, d.parallaxOffset.y };
                var color = r.color; item.Color = new[] { color.r, color.g, color.b, color.a };
                item.Initial = (float[])table.Decorations[index].Initial.Clone();
                for (int ch = 0; ch < 16; ch++) item.Tracks[ch] = table.Tracks[index * 16 + ch];
                var corners = r.sprite.vertices; var uv = r.sprite.uv;
                for (int v = 0; v < 4; v++)
                {
                    Put(item.Shape, v * 3, geometry.Shape[v]); item.Corners[v * 2] = corners[v].x; item.Corners[v * 2 + 1] = corners[v].y;
                    item.UV[v * 2] = uv[v].x; item.UV[v * 2 + 1] = uv[v].y;
                    var local = corners[v]; if (r.flipX) local.x = -local.x; if (r.flipY) local.y = -local.y;
                    Put(item.World, v * 3, r.transform.TransformPoint(local));
                }
                var origin = geometry.Offset(Vector2.zero); Put(item.OffsetBasis, 0, origin);
                Put(item.OffsetBasis, 3, geometry.Offset(Vector2.right) - origin); Put(item.OffsetBasis, 6, geometry.Offset(Vector2.up) - origin);
                item.Triangles = r.sprite.triangles.Select(x => (int)x).ToArray();
                ExportGpuAnchors(d, item, sources, sourceIndices, anchorCounts);
                int missing = data.MotionWithoutClock(item);
                if (missing >= 0) { string reason = "source-clock-missing-slot-" + missing; reasons.TryGetValue(reason, out int count); reasons[reason] = count + 1; continue; }
                items.Add(item);
            }
            data.Items = items.ToArray();
            data.Sources = sources.ToArray();
            data.FrameSamples = gpuFrameCount; data.MeanFrameSeconds = gpuFrameCount == 0 ? 0 : (float)(gpuFrameSum / gpuFrameCount);
            data.MeanProgressStep = gpuFrameCount == 0 ? 0 : (float)(gpuProgressSum / gpuFrameCount);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None)) data.Write(stream);
            gpuLastSnapshot = data; gpuSnapshotGeneration = Generation; gpuLastG0 = false;
            CheckGpuPrepareBudget();
            if (gpuExports == 0 && gpuPrepareWatch != null)
            {
                gpuPrepareWatch.Stop();
                GpuLog("prepare_ms=" + gpuPrepareWatch.Elapsed.TotalMilliseconds.ToString("F6", CultureInfo.InvariantCulture)
                    + " phase=first_export includes=open,bake,seek,export bake_wall_ms=" + workerWallMs.ToString("F6", CultureInfo.InvariantCulture));
            }
            GpuLog("prepare_ms=" + watch.Elapsed.TotalMilliseconds.ToString("F6", CultureInfo.InvariantCulture) + " phase=export owned=" + items.Count + " awake=" + data.Awake
                + " raw=" + data.RawTime.ToString("R", CultureInfo.InvariantCulture) + " tb=" + data.BakeTime.ToString("R", CultureInfo.InvariantCulture) + " path=" + output);
            GpuLog("export_reject " + string.Join(" ", reasons.Select(x => x.Key + "=" + x.Value)));
            GpuLog("export_schema=2 sources=" + sources.Count + " " + string.Join(" ", anchorCounts.Select(x => x.Key + "=" + x.Value))
                + " anchor_input=actual_Rec_Pos_and_start_parameters fallback=unobserved,unstarted,native_or_direct start_phase=recorded_not_inferred");
            GpuLog("coverage=" + ((double)items.Count / Math.Max(1, data.Awake)).ToString("F6", CultureInfo.InvariantCulture)
                + " auxiliary=" + GpuDecoCoverage.Auxiliary(data.Awake));
            gpuExports++;
            if (GpuDecoCoverage.OwnedLow(data.Awake, items.Count))
            {
                gpuExportOwnedLow = true; GpuLog("GPUDECO_G1=OWNED_LOW stage=export owned=" + items.Count + " awake=" + data.Awake + " required_coverage=0.7");
                throw new InvalidOperationException("GPUDECO_G1=OWNED_LOW; 이후 시험 중단");
            }
        }
#endif
#endif
    }
}
#endif
