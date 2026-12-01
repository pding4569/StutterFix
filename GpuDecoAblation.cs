#if AUTOTEST
using System;
using System.Globalization;
using System.Collections.Generic;
using UnityEngine;

namespace StutterFix
{
    internal static partial class DecoBake
    {
        // Explicit attribution experiment, never a visual-equivalence mode.
        // Only replacement renderers are touched, not original SpriteRenderers.
        static readonly Dictionary<Renderer,bool> gpuAblationDrawUndo=new Dictionary<Renderer,bool>();
        static long gpuAblationRestored,gpuAblationRestoreErrors;
        static GameObject gpuAblationRoot;
        static bool gpuAblationRootWasActive;
        static bool GpuAblationCommand(string command)
        {
            if(!command.StartsWith("ablate ",StringComparison.Ordinal))return false;
            string mode=command.Substring(7);
            if(mode=="state") {LogGpuAblation();return true;}
            RequireLive(g2Window<0,"ablation cannot be used in G2 acceptance windows");
            RequireLive(mode=="off"||mode=="copy"||mode=="draw"||mode=="both"||mode=="root"||mode=="rootcopy","ablate off|copy|draw|both|root|rootcopy|state");
            RequireLive(mode=="off"||gpuLiveActive,"ablation requires active GPU ownership");
            if(mode=="copy"||mode=="both"||mode=="rootcopy")
            {
                RequireLive(GpuDecoCopy.Enabled&&GpuDecoCopy.MaskedEnabled,"copy ablation requires masked native copies");
                foreach(var s in gpuLiveSlices)RequireLive(s.NativeCopy!=null&&s.NativeCopy.Ready,"missing native copy context");
            }
            ResetGpuAblation();
            RequireLive(gpuAblationRestoreErrors==0,"ablation renderer restore failed");
            try
            {
                if(mode=="draw"||mode=="both")foreach(var s in gpuLiveSlices)foreach(var r in s.Renderers)
                    if(r&&!gpuAblationDrawUndo.ContainsKey(r)) {gpuAblationDrawUndo.Add(r,r.forceRenderingOff);r.forceRenderingOff=true;}
                if(mode=="root"||mode=="rootcopy")
                {
                    RequireLive(gpuLiveRoot,"missing replacement renderer root");
                    gpuAblationRoot=gpuLiveRoot;gpuAblationRootWasActive=gpuLiveRoot.activeSelf;
                    gpuAblationRoot.SetActive(false);
                }
                GpuDecoCopy.AblateDestinations=mode=="copy"||mode=="both"||mode=="rootcopy";
            }
            catch {ResetGpuAblation();throw;}
            LogGpuAblation();return true;
        }
        // 상한 진단(화면이 틀릴 수 있음): 그리기 순서 키가 (층, 순서)보다 앞인 구간·원본 렌더러를 통째로 숨긴다.
        // 화면 전체 불투명 그림 아래가 정말 안 보이는지(캡처 대조)와 그만큼의 GPU 시간을 잰다. hidebelow off 로 되돌림.
        static readonly List<KeyValuePair<Renderer,bool>> hideBelowUndo=new List<KeyValuePair<Renderer,bool>>();
        static bool GpuHideBelowCommand(string command)
        {
            if(!command.StartsWith("hidebelow ",StringComparison.Ordinal))return false;
            string arg=command.Substring(10).Trim();
            if(arg=="off")
            {
                int back=0;foreach(var p in hideBelowUndo)if(p.Key){p.Key.forceRenderingOff=p.Value;back++;}
                hideBelowUndo.Clear();GpuLog("hidebelow restored="+back);return true;
            }
            RequireLive(hideBelowUndo.Count==0,"hidebelow already active");
            var parts=arg.Split(' ');
            RequireLive(parts.Length==2,"hidebelow <sortingLayerValue> <order> | off");
            int layer=int.Parse(parts[0],CultureInfo.InvariantCulture),order=int.Parse(parts[1],CultureInfo.InvariantCulture);
            bool Below(int l,int o)=>l<layer||(l==layer&&o<order);
            int spans=0,spanItems=0,straddle=0,orig=0;
            foreach(var sp in gpuCollapseSpans)
            {
                if(!sp.Renderer)continue;
                if(Below(sp.Last.Layer,sp.Last.Order)){hideBelowUndo.Add(new KeyValuePair<Renderer,bool>(sp.Renderer,sp.Renderer.forceRenderingOff));sp.Renderer.forceRenderingOff=true;spans++;spanItems+=sp.Items.Length;}
                else if(Below(sp.First.Layer,sp.First.Order))straddle++;
            }
            var cam=gpuLiveCamera;
            foreach(var r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if(!r||!r.gameObject.scene.IsValid()||!r.enabled||!r.gameObject.activeInHierarchy||r.forceRenderingOff||r is SpriteMask)continue;
                if(cam&&(cam.cullingMask&(1<<r.gameObject.layer))==0)continue;
                if(!GpuCensus.IsDecoration(r))continue;
                if(!Below(SortingLayer.GetLayerValueFromID(r.sortingLayerID),r.sortingOrder))continue;
                hideBelowUndo.Add(new KeyValuePair<Renderer,bool>(r,r.forceRenderingOff));r.forceRenderingOff=true;orig++;
            }
            GpuLog("hidebelow layer="+layer+" order="+order+" spans_hidden="+spans+" span_items="+spanItems+" straddling_spans_kept="+straddle+" original_hidden="+orig+" of_spans="+gpuCollapseSpans.Count);
            return true;
        }
        static void ResetGpuAblation()
        {
            GpuDecoCopy.AblateDestinations=false;
            try
            {
                if(gpuAblationRoot)
                {
                    gpuAblationRoot.SetActive(gpuAblationRootWasActive);
                    if(gpuAblationRoot.activeSelf!=gpuAblationRootWasActive)gpuAblationRestoreErrors++;
                }
            }
            catch {gpuAblationRestoreErrors++;}
            gpuAblationRoot=null;
            foreach(var pair in gpuAblationDrawUndo)try
            {
                if(!pair.Key)continue;
                pair.Key.forceRenderingOff=pair.Value;
                if(pair.Key.forceRenderingOff!=pair.Value)gpuAblationRestoreErrors++;else gpuAblationRestored++;
            }
            catch {gpuAblationRestoreErrors++;}
            gpuAblationDrawUndo.Clear();
        }
        static void LogGpuAblation()
        {
            int hidden=0;foreach(var p in gpuAblationDrawUndo)if(p.Key&&p.Key.forceRenderingOff)hidden++;
            var native=GpuDecoCopy.ReadTotals();
            GpuLog("ablation destination_copy_skipped="+GpuDecoCopy.AblateDestinations+" draw_hidden="+hidden
                +" saved_renderers="+gpuAblationDrawUndo.Count+" "+GpuDecoRenderMetrics.ScreenState()
                +" replacement_root_inactive="+(gpuAblationRoot&&!gpuAblationRoot.activeSelf)
                +" native_submitted="+native.Submitted+" native_executed="+native.Executed+" native_errors="+native.Errors
                +" native_cpu_total_ms="+(native.Ticks*1000.0/System.Diagnostics.Stopwatch.Frequency).ToString("F6",Inv)
                +" restored_flags="+gpuAblationRestored+" restore_errors="+gpuAblationRestoreErrors
                +" attribution_only=True visual_acceptance=False normalization_and_evaluate_preserved=True");
        }
    }
}
#endif
