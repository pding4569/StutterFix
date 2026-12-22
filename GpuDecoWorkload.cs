#if DEV || AUTOTEST || GPUDECO
using System;
using System.Globalization;
using System.Linq;

namespace StutterFix
{
    internal static partial class DecoBake
    {
        // Preparation-only census. Midpoint quadrature is explicitly an estimate,
        // not a visibility proof or a frame-time predictor. No per-frame work.
        // 표를 만든 직후(이미지 계획·텍스처 배열 전)에 "곡 동안 실제로 보이는 장식 수"를 센다. GPU 장식이 줄이는 시간은 보이는 장식 수에 비례하고 고정 비용이 있다.
        // 맡는 비율은 기준이 못 된다: Exit 는 85% 를 맡고도 565 -> 550 FPS (보이는 장식 평균 170개), Timeline 은 80% 로 591 -> 713 (477개). 2026-12-22 같은 판 비교.
        const int VisibleSteps=64;
        internal static void EstimateVisible(double end,out double mean,out double peak,out double ms)
        {
            long begin=System.Diagnostics.Stopwatch.GetTimestamp();mean=peak=0;
            if(table!=null && end>0 && !double.IsInfinity(end) && !double.IsNaN(end))
            {
                var counts=new int[VisibleSteps];int always=0;
                for(int d=0;d<table.Decorations.Length;d++)
                {
                    if(table.Decorations[d].Reasons.Count!=0)continue;
                    if(table.Tracks[d*DecoBakeCore.Channels+10].Length==0 && table.Tracks[d*DecoBakeCore.Channels+11].Length==0)
                    {
                        if(table.Decorations[d].Initial[10]>0 && table.Decorations[d].Initial[11]>0)always++;
                        continue;
                    }
                    for(int i=0;i<VisibleSteps;i++)
                    {
                        double t=end*(i+.5)/VisibleSteps;
                        if(table.Eval(d,11,t)>0 && table.Eval(d,10,t)>0)counts[i]++;
                    }
                }
                Array.Sort(counts);
                double sum=0;foreach(int c in counts)sum+=c+always;
                mean=sum/VisibleSteps;
                // 가장 무거운 10% 구간의 평균
                int top=Math.Max(1,VisibleSteps/10);sum=0;for(int i=VisibleSteps-top;i<VisibleSteps;i++)sum+=counts[i]+always;
                peak=sum/top;
            }
            ms=(System.Diagnostics.Stopwatch.GetTimestamp()-begin)*1000.0/System.Diagnostics.Stopwatch.Frequency;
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
