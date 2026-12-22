#if AUTOTEST || DEV
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace StutterFix
{
    // 시험 spancost [프레임 수=40]: 멈춘 장면에서 묶음 구간을 하나씩 숨겨 프레임 시간이 얼마나 주는지 잰다(GPU 가 병목일 때 어느 그리기가 비싼지).
    // 20개마다 아무것도 숨기지 않은 값을 다시 재서 그 사이 변화를 함께 적는다. 숨긴 렌더러는 바로 되돌린다.
    internal static partial class DecoBake
    {
        static List<int> scOrder;static int scAt,scFrame,scFrames;static long scLast,scSum;static double scBase;static bool scBaseline;
        static readonly List<(double Ms,int Span)> scOut=new List<(double,int)>();static readonly List<double> scBases=new List<double>();
        internal static bool SpanCost(string arg)
        {
            const int settle=8;
            long now=Stopwatch.GetTimestamp();
            if(scOrder==null)
            {
                scFrames=int.TryParse(arg.Trim(),out int f) && f>0?f:40;
                scOrder=new List<int>();scOut.Clear();scBases.Clear();
                for(int k=0;k<gpuCollapseSpans.Count;k++){var r=gpuCollapseSpans[k].Renderer;if(r && r.enabled && r.isVisible)scOrder.Add(k);}
                if(!gpuCollapseOn || scOrder.Count==0){Lg.I("[spancost] 켜진 구간 없음");scOrder=null;return true;}
                scAt=0;scFrame=0;scSum=0;scBaseline=true;scLast=now;return false;
            }
            scFrame++;
            if(scFrame>settle)scSum+=now-scLast;
            scLast=now;
            if(scFrame<settle+scFrames)return false;
            double ms=scSum*1000.0/Stopwatch.Frequency/scFrames;scFrame=0;scSum=0;
            if(scBaseline){scBase=ms;scBases.Add(ms);scBaseline=false;}
            else
            {
                int k=scOrder[scAt];gpuCollapseSpans[k].Renderer.forceRenderingOff=false;
                scOut.Add((scBase-ms,k));scAt++;
                if(scAt>=scOrder.Count){Report();scOrder=null;return true;}
                if(scAt%20==0){scBaseline=true;return false;}
            }
            gpuCollapseSpans[scOrder[scAt]].Renderer.forceRenderingOff=true;
            return false;
        }
        // 시험 drawcost [프레임 수=40]: 묶음 구간이 아닌 보이는 렌더러를 (종류, 재질, 그림)으로 모아 한 묶음씩 숨겨 잰다. 첫 줄은 모두 숨긴 값, 둘째 줄은 묶음 구간을 모두 숨긴 값.
        static List<(string Label,List<Renderer> Rs)> dcGroups;static readonly List<Renderer> dcHidden=new List<Renderer>();
        static void DcHide(List<Renderer> rs){dcHidden.Clear();foreach(var r in rs)if(r && !r.forceRenderingOff){r.forceRenderingOff=true;dcHidden.Add(r);}}
        internal static bool DrawCost(string arg)
        {
            const int settle=8;long now=Stopwatch.GetTimestamp();
            if(dcGroups==null)
            {
                scFrames=int.TryParse(arg.Trim(),out int f) && f>0?f:40;scOut.Clear();scBases.Clear();
                var spans=new HashSet<Renderer>();foreach(var s in gpuCollapseSpans)if(s.Renderer)spans.Add(s.Renderer);
                var rest=UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None).Where(r=>r.enabled && r.isVisible && !r.forceRenderingOff && !spans.Contains(r)).ToList();
                string Label(Renderer r)
                {
                    var t=r is SpriteRenderer sr && sr.sprite?sr.sprite.texture:r.sharedMaterial && r.sharedMaterial.HasProperty("_MainTex")?r.sharedMaterial.mainTexture:null;
                    var t2=t as Texture2D;
                    return r.GetType().Name+" | "+(r.sharedMaterial?r.sharedMaterial.shader.name:"-")+" | "+(t?t.name+" "+t.width+"x"+t.height+(t2?" "+t2.graphicsFormat:""):"-");
                }
                dcGroups=rest.GroupBy(Label).Select(g=>(g.Key,g.ToList())).OrderByDescending(g=>g.Item2.Count).ToList();
                dcGroups.Insert(0,("(묶음 구간 모두)",spans.Where(r=>r.enabled && r.isVisible).ToList()));
                dcGroups.Insert(0,("(묶음 바깥 모두)",rest));
                scAt=0;scFrame=0;scSum=0;scBaseline=true;scLast=now;return false;
            }
            scFrame++;if(scFrame>settle)scSum+=now-scLast;scLast=now;
            if(scFrame<settle+scFrames)return false;
            double ms=scSum*1000.0/Stopwatch.Frequency/scFrames;scFrame=0;scSum=0;
            if(scBaseline){scBase=ms;scBases.Add(ms);scBaseline=false;}
            else
            {
                foreach(var r in dcHidden)if(r)r.forceRenderingOff=false;
                scOut.Add((scBase-ms,scAt));scAt++;
                if(scAt>=dcGroups.Count)
                {
                    Lg.I("[drawcost] 종류 "+(dcGroups.Count-2)+", 숨기지 않은 프레임 "+string.Join(" ",scBases.Select(b=>b.ToString("F3",Inv)))+"ms");
                    foreach(var x in scOut.Take(2).Concat(scOut.Skip(2).OrderByDescending(x=>x.Ms).Take(16)))
                        Lg.I("[drawcost] "+x.Ms.ToString("F3",Inv)+"ms x"+dcGroups[x.Span].Rs.Count+" "+dcGroups[x.Span].Label);
                    foreach(var c in Camera.allCameras.OrderBy(c=>c.depth))
                        Lg.I("[drawcost] 카메라 "+c.name+" 깊이 "+c.depth.ToString("F2",Inv)+" 대상 "+(c.targetTexture?c.targetTexture.width+"x"+c.targetTexture.height:"화면")+" 필터 "+string.Join(",",c.GetComponents<MonoBehaviour>().Where(m=>m && m.enabled).Select(m=>m.GetType().Name)));
                    dcGroups=null;return true;
                }
                if(scAt%20==0){scBaseline=true;return false;}
            }
            DcHide(dcGroups[scAt].Rs);
            return false;
        }
        static void Report()
        {
            Lg.I("[spancost] 켜진 구간 "+scOrder.Count+"/"+gpuCollapseSpans.Count+", 숨기지 않은 프레임 "+string.Join(" ",scBases.Select(b=>b.ToString("F3",Inv)))+"ms, 줄어든 시간 합계 "+scOut.Sum(x=>x.Ms).ToString("F2",Inv)+"ms");
            var slice=gpuLiveSlices[0];
            foreach(var x in scOut.OrderByDescending(x=>x.Ms).Take(14))
            {
                var sp=gpuCollapseSpans[x.Span];var b=sp.Renderer.bounds;
                var tex=sp.Items.Select(id=>(gpuCollapseOwnedRows[CR(id)]?.R as SpriteRenderer)?.sprite?.texture).Where(t=>t).GroupBy(t=>t.GetInstanceID())
                    .Select(g=>g.First().name+" "+g.First().width+"x"+g.First().height+" "+g.First().graphicsFormat+" "+g.First().filterMode+" x"+g.Count()).Take(3);
                Lg.I("[spancost] "+x.Ms.ToString("F3",Inv)+"ms 구간 "+x.Span+" 장식 "+sp.Items.Length+"개(그리는 점 "+(sp.ActiveIndices?.Length??0)+") 직접 "+(sp.NoDirect?"없음":sp.Few!=null?"적음 "+sp.Few.Count:"많음")
                    +" 순서 "+sp.First.Order+" 넓이 "+b.size.x.ToString("F0",Inv)+"x"+b.size.y.ToString("F0",Inv)+" | "+string.Join(" ; ",tex));
            }
        }
    }
}
#endif
