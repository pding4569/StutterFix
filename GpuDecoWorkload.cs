#if DEV || AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace StutterFix
{
    internal static partial class DecoBake
    {
        // Preparation-only census. Midpoint quadrature is explicitly an estimate,
        // not a visibility proof or a frame-time predictor. No per-frame work.
        // 표를 만든 직후(이미지 계획·텍스처 배열 전)에 "CPU 길이면 매 프레임 훑을 장식 수"를 센다: 렌더러가 켜져 있고 투명도가 0 이 아닌 것.
        // 게임 GetVisible·모드 Dormancy.IsDormant 와 같은 규칙이다. GPU 장식은 이 수만큼 훑기·위치 쓰기·엔진 갱신을 없앤다.
        // 2026-12-22 같은 실행 비교(줄어든 훑기 -> FPS): Arche 258초 2,060 -> 약 +130%, Exit 26초 1,072 -> +29%, Timeline 477 -> +21%, Windflower 30 -> +1%, HELLO 27 -> +3%, Exit 56초 약 60 -> -3%.
        // 맡는 비율, 투명도만 본 수, 시차로 움직이는 수는 모두 결과와 어긋났다(HELLO 가 1,357개·938개로 나왔다).
        const int WorkSteps=64;
        internal struct ShownChange { internal double T; internal bool On; }
        static bool[] shownStart;static List<ShownChange>[] shownLater;
        internal struct WorkEstimate { internal bool Known; internal double Mean,Peak,Ms; internal int[] At; }
        internal static bool WorkCacheOn=true;static object workTable;static double workEnd;static WorkEstimate workLast;
        internal static WorkEstimate EstimateWork(double end)
        {
            long begin=System.Diagnostics.Stopwatch.GetTimestamp();
            var r=new WorkEstimate{At=new int[WorkSteps]};
            if(table!=null && shownStart!=null && shownLater!=null && shownStart.Length==table.Decorations.Length
                && end>0 && !double.IsInfinity(end) && !double.IsNaN(end))
            {
                r.Known=true;
                for(int d=0;d<table.Decorations.Length;d++)
                {
                    if(table.Decorations[d].Reasons.Count!=0)continue;
                    var later=shownLater[d];bool on=shownStart[d];int next=0;
                    if(!on && later==null)continue;
                    bool still=table.Tracks[d*DecoBakeCore.Channels+10].Length==0 && table.Tracks[d*DecoBakeCore.Channels+11].Length==0;
                    if(still && !(table.Decorations[d].Initial[10]>0 && table.Decorations[d].Initial[11]>0))continue;
                    for(int i=0;i<WorkSteps;i++)
                    {
                        double t=end*(i+.5)/WorkSteps;
                        while(later!=null && next<later.Count && later[next].T<=t)on=later[next++].On;
                        if(on && (still || table.Eval(d,11,t)>0 && table.Eval(d,10,t)>0))r.At[i]++;
                    }
                }
                var sorted=(int[])r.At.Clone();Array.Sort(sorted);
                double sum=0;foreach(int c in sorted)sum+=c;r.Mean=sum/WorkSteps;
                // 가장 무거운 10% 구간의 평균
                int top=Math.Max(1,WorkSteps/10);sum=0;for(int i=WorkSteps-top;i<WorkSteps;i++)sum+=sorted[i];
                r.Peak=sum/top;
            }
            r.Ms=(System.Diagnostics.Stopwatch.GetTimestamp()-begin)*1000.0/System.Diagnostics.Stopwatch.Frequency;
            return r;
        }
        static bool gpuWorkloadGate; // explicit research candidate, default off
        static bool CheckGpuWorkload(double end)
        {
            const int samples=128;
            if(table==null || table.InputEvents==null || gpuLiveOwnedIndices.Length==0)return false;
            if(end<=0 || double.IsInfinity(end) || double.IsNaN(end))return false;
            var owned=new bool[table.Decorations.Length];
            foreach(int d in gpuLiveOwnedIndices)owned[d]=true;
            long references=0,visibleReferences=0,visible=0,moving=0;
            foreach(var e in table.InputEvents)
            {
                if(e.T0<0 || e.T0>end || e.Targets==null || e.Reasons.Length!=0)continue;
                foreach(int d in e.Targets)
                    if((uint)d<(uint)owned.Length && owned[d])
                    {
                        references++;
                        if(table.Eval(d,10,e.T0)>0 && table.Eval(d,11,e.T0)>0)visibleReferences++;
                    }
            }
            var perSample=new int[samples];
            for(int sample=0;sample<samples;sample++)
            {
                double t=end*(sample+.5)/samples;long visibleBefore=visible;
                foreach(int d in gpuLiveOwnedIndices)
                {
                    if(!(table.Eval(d,10,t)>0 && table.Eval(d,11,t)>0))continue;
                    visible++;
                    for(int c=0;c<16;c++)
                    {
                        if(c>=7 && c<=11)continue;
                        var track=table.Tracks[d*16+c];int at=DecoBakeCore.Find(track,t);
                        if(at<0)continue;
                        var s=track[at];
                        if(s.Duration>0 && s.Start!=s.Target && t<s.T0+s.Duration*table.Pitch/table.TweenScale)
                        {moving++;break;}
                    }
                }
                perSample[sample]=(int)(visible-visibleBefore);
            }
            string F(double x)=>x.ToString("F6",CultureInfo.InvariantCulture);
            bool admit=GpuDecoPlayerPolicy.ProfitableWorkload((double)gpuLiveOwnedIndices.Length/owned.Length,
                visibleReferences/end,(double)moving/samples);
            GpuLog("WORKLOAD owned="+gpuLiveOwnedIndices.Length+" total="+owned.Length
                +" ownership="+F((double)gpuLiveOwnedIndices.Length/owned.Length)
                +" horizon_s="+F(end)+" event_targets="+references+" visible_event_targets="+visibleReferences
                +" visible_applications_per_s="+F(visibleReferences/end)
                +" mean_visible_est="+F((double)visible/samples)+" mean_visible_moving_est="+F((double)moving/samples)
                +" midpoint_samples="+samples+" horizon=last_floor_entry performance_predictor=False");
#if AUTOTEST
            GpuLog("WORKLOAD_VISIBLE step_s="+F(end/samples)+" counts="+string.Join(",",perSample));
#endif
            GpuLog("WORKLOAD_GATE enabled="+gpuWorkloadGate+" candidate_admit="+admit
                +" calibration=observed_beneficial_lower_bound unseen_chart_performance=UNVERIFIED");
            return admit;
        }
    }
}
#endif
