#if DEV || AUTOTEST || GPUDECO || GPU_PREPARATION_CHECK
using System.Diagnostics;
#if AUTOTEST
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
#endif

namespace StutterFix
{
    internal static partial class DecoBake
    {
        [Conditional("AUTOTEST")]
        internal static void BeginPlayerPrepTiming(bool fast)
        {
#if AUTOTEST
            prepStages = new StringBuilder("[GPU 장식] PREP_STAGES fast=").Append(fast);
            prepStart = prepLast = Stopwatch.GetTimestamp();
            prepHeap = GC.GetTotalMemory(false) >> 20;
            prepPhase = "entry_checks";
#endif
        }

        [Conditional("AUTOTEST")]
        internal static void PrepStage(string next)
        {
#if AUTOTEST
            if (prepStages == null) return;
            long now = Stopwatch.GetTimestamp();
            long heap = GC.GetTotalMemory(false) >> 20;
            prepStages.Append(' ').Append(prepPhase).Append('=').Append(PrepMilliseconds(now - prepLast));
            if (heap - prepHeap >= 8) prepStages.Append('/').Append(heap - prepHeap).Append("MB");   // 이 단계에서 늘어난 관리 힙(GC 멈춤 중이라 할당량)
            prepPhase = next;
            prepLast = now; prepHeap = heap;
#endif
        }

        [Conditional("AUTOTEST")]
        internal static void EndPlayerPrepTiming(bool ready)
        {
#if AUTOTEST
            PrepStage(null);
            var result = prepStages.Append(" total_ms=").Append(PrepMilliseconds(prepLast - prepStart))
                .Append(" ready=").Append(ready).ToString();
            prepStages = null;
            Lg.I(result);
#endif
        }

#if AUTOTEST
        static long prepPaused;
        internal static void PausePlayerPrepTiming() { prepPaused = Stopwatch.GetTimestamp(); }
        internal static void ResumePlayerPrepTiming() { if (prepPaused == 0) return; long gap = Stopwatch.GetTimestamp() - prepPaused; prepPaused = 0; prepLast += gap; prepStart += gap; }
        static StringBuilder prepStages;
        static string prepPhase;
        static long prepStart, prepLast, prepHeap;
        static string PrepMilliseconds(long ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("F1", Inv);

        // Compare fresh opens of the same chart. Unity instance IDs are used
        // for lookup only. This command deliberately runs outside timing runs.
        static void LogPlayerPrepDigest()
        {
            RequireLive(GpuDecoPlayer.Product && gpuLivePrepared && !gpuRecoveryBlocked && gpuLiveSlices.Count == 1
                && gpuImageCollapseAddresses != null && table != null, "prep digest requires successful product preparation");
            RequireLive(scrConductor.instance && !scrConductor.instance.hasSongStarted, "prep digest requires the start screen");

            var source = gpuLiveSlices[0];
            using var hash = SHA256.Create();
            using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            using var writer = new BinaryWriter(sink, Encoding.UTF8, true);
            void Floats(float[] values) { writer.Write(values.Length); foreach (float value in values) writer.Write(value); }
            void Ints(int[] values) { writer.Write(values?.Length ?? -1); if (values != null) foreach (int value in values) writer.Write(value); }
            void Address(int textureId)
            {
                bool found = gpuImageCollapseAddresses.TryGetValue(textureId, out var address);
                writer.Write(found);
                if (found) { writer.Write(address.x); writer.Write(address.y); writer.Write(address.z); writer.Write(address.w); }
            }

            writer.Write(gpuCollapseArrays.Count);
            foreach (var array in gpuCollapseArrays)
            {
                writer.Write(array.width); writer.Write(array.height); writer.Write(CollapseArrayDepth(array));
                writer.Write((int)array.graphicsFormat);
            }
            writer.Write(gpuCollapseDirect.Count);
            foreach (var texture in gpuCollapseDirect)
            {
                writer.Write(texture.name); writer.Write(texture.width); writer.Write(texture.height);
                writer.Write((int)texture.graphicsFormat);
            }
            writer.Write(gpuImageVariants?.Length ?? 0);
            if (gpuImageVariants != null) foreach (var variant in gpuImageVariants)
            {
                writer.Write((int)variant.Status);
                Address(variant.TextureId);
            }
            writer.Write(source.Data.Items.Length);
            for (int i = 0; i < source.Data.Items.Length; i++)
            {
                var item = source.Data.Items[i];
                writer.Write(item.Index); writer.Write(item.Flags); writer.Write(item.BlendMode);
                writer.Write(item.RepeatX); writer.Write(item.RepeatY); writer.Write(item.WrapU); writer.Write(item.WrapV);
                writer.Write(gpuCollapseIncluded[i]); writer.Write(gpuCollapseTextureFallback[i]);
                Floats(item.Constants); Floats(item.Shape); Floats(item.OffsetBasis); Floats(item.UV); Ints(item.Triangles);
                Address(item.TextureId);
            }
            writer.Write(gpuCollapseSpans.Count);
            foreach (var span in gpuCollapseSpans) { Ints(span.Items); Ints(span.Recs); }
            writer.Flush(); sink.FlushFinalBlock();
            GpuLog("PREP_DIGEST fast=" + gpuLivePreparedFast + " owned=" + source.Data.Items.Length
                + " fallback=" + gpuCollapseTextureFallbackCount + " spans=" + gpuCollapseSpans.Count
                + " table=" + TableFingerprint() + " layout=" + BitConverter.ToString(hash.Hash).Replace("-", ""));
        }
#endif

        // Run after all row demotions, before allocating slices or consuming Data.
        // An empty slice intentionally has no Data; it is not a preparation fault.
        static bool AcceptGpuOwnedCount(int owned)
        {
            int minimum=GpuDecoPlayer.Product?GpuDecoPlayerPolicy.MinimumOwned:1;
            // 2026-11-23: 맡는 비율이 낮으면 GPU 장식 관리 비용만 더해진다(11맵 켬/끔: 맡는 비율 Exit 86% +11%, Timeline 80% +21%,
            // WF 63% +1.8%, HELLO 61% +1.5%, PLUM 37% 0%, 7777 30% -2.5%, Lost 25% -5%, DD 9% -13%). 장식 수 대신 맡는 비율로 정한다.
            int total=scrDecorationManager.instance?scrDecorationManager.instance.allDecorations.Count:0;
            int percent=Main.Config==null?0:Main.Config.GpuDecoMinOwnedPercent;
            bool ratioOk=!GpuDecoPlayer.Product||total<=0||(long)owned*100>=(long)total*percent;
            if(owned>=minimum&&ratioOk)return true;
            string reason=ratioOk?"소유 장식 "+owned+"개 (최소 "+minimum+")":"소유 장식 "+owned+"/"+total+"개 = "+(total>0?(100L*owned/total):0)+"% < 기준 "+percent+"%: 맡는 장식이 적어 원래 경로 사용";
            if(GpuDecoPlayer.Product)GpuDecoPlayer.Skip(reason);
            else Lg.I("[GPU 장식] 건너뜀: "+reason);
            DisposeGpuLive();
            return false;
        }
    }
}
#endif
