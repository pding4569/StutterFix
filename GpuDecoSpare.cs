#if DEV || AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace StutterFix
{
    // 독립 렌더러(장식마다 게임 오브젝트·메시·렌더러 하나)를 필요한 장식에만 만든다(2026-12-22).
    // 제품 경로는 묶어 그리기만 쓴다: 문제가 생기면 독립 렌더러를 켜지 않고 원래 장식 처리로 통째로 돌아간다(CheckDrawCollapseBeforeDispatch).
    // 그런데 준비 때 소유 장식 전부의 독립 렌더러를 만들었다: Arche 28,609개를 만들고 0개를 썼다(메시 585ms + 복사 등록 562ms).
    // 필요한 것은 (1) 텍스처·동점 때문에 묶음에서 빠진 장식 (2) 곡 중에 장벽 순서가 바뀌면 통째로 빠질 수 있는 구간뿐이다.
    // (2)는 그 순간에 만들면 끊기므로(Arche 864개 구간) 준비 때 미리 만든다. 예측에서 빠진 구간은 그 자리에서 만들고 로그로 남긴다.
    internal static partial class DecoBake
    {
        internal static bool SpareOnDemand=true;
        internal static int SpareAhead,SpareLate;   // 미리 만든 수 / 곡 중에 만든 수
        static readonly List<GpuLiveRow> spareOne=new List<GpuLiveRow>(1);

        static void ReserveSpares(GpuLiveSlice slice,List<GpuLiveRow> rows,int kernel,IndependentRunScratch scratch)
        {
            int n=slice.Data.Items.Length;
            slice.SpareRows=new GpuLiveRow[n];slice.SpareKernel=kernel;slice.SpareScratch=scratch;
            foreach(var row in rows)
            {
                if(row.Item<0)continue;
                RequireLive(row.Item==slice.Renderers.Count,"spare row order");
                slice.SpareRows[row.Item]=row;
                slice.Renderers.Add(null);slice.Meshes.Add(null);slice.Buffers.Add(null);
                slice.RunCount++;slice.SubmeshCount++;
            }
            RequireLive(slice.Renderers.Count==n,"spare row count");
            slice.SpareOrder=new int[n];slice.SpareLayer=new int[n];
            for(int i=0;i<n;i++){var r=slice.SpareRows[i].R;slice.SpareOrder[i]=r.sortingOrder;slice.SpareLayer[i]=r.sortingLayerID;}
            SpareAhead=SpareLate=0;
        }

        // 이 항목의 독립 렌더러. 없으면 지금 만든다(복사 등록은 SyncSpareCopies 가 모아서 한다).
        static MeshRenderer EnsureSpare(GpuLiveSlice slice,int item)
        {
            var have=slice.Renderers[item];
            if(have || slice.SpareRows==null)return have;
            var row=slice.SpareRows[item];
            RequireLive(row!=null && row.R,"spare renderer lost its original");
            int end=slice.Renderers.Count,meshEnd=slice.Meshes.Count,bufferEnd=slice.Buffers.Count;
            spareOne.Clear();
            // 재질·그림·정렬 값은 지금 원본에서 읽는다(곡 중에 그림이 바뀐 뒤 만들어도 맞다)
            spareOne.Add(new GpuLiveRow{R=row.R,M=row.M,Item=item,Key=row.Key,Signature=row.Signature});
            int runs=BuildLiveRun(slice,spareOne,0,1,slice.SpareKernel,slice.Data.Items[item].Constants[7],scratch:slice.SpareScratch);
            RequireLive(runs==1 && slice.Renderers.Count==end+1 && slice.Meshes.Count==meshEnd+1 && slice.Buffers.Count==bufferEnd+1,"spare renderer layout");
            slice.Renderers[item]=slice.Renderers[end];slice.Renderers.RemoveAt(end);
            slice.Meshes[item]=slice.Meshes[meshEnd];slice.Meshes.RemoveAt(meshEnd);
            slice.Buffers[item]=slice.Buffers[bufferEnd];slice.Buffers.RemoveAt(bufferEnd);
            slice.SpareBuilt.Add(item);slice.SpareDirty=true;
            return slice.Renderers[item];
        }

        // 만들어 둔 독립 렌더러만 정점 복사 대상으로 등록한다.
        static void SyncSpareCopies(GpuLiveSlice slice)
        {
            if(slice.SpareRows==null || !slice.SpareDirty)return;
            slice.SpareDirty=false;
            try{slice.NativeCopy?.Dispose();}catch{}
            slice.NativeCopy=null;slice.CopyMask=null;
            if(slice.SpareBuilt.Count==0)return;
            RequireLive(GpuDecoNativeBatch.Enabled && !GpuDecoNativeBatch.StaticCombine,"native copy requires independent renderers");
            int count=slice.Data.Items.Length;
            // 지금 묶음에서 빠져 있는 것을 앞에 모아 복사 덩어리(512개) 수를 줄인다
            var order=slice.SpareBuilt.OrderBy(i=>gpuCollapseTextureFallback!=null && gpuCollapseTextureFallback[i]?0:1)
                .ThenBy(i=>CopyLocalityHint(slice.Data.Items[i].Index)).ThenBy(i=>i).ToArray();
            slice.CopyMask=new GpuDecoCopyMask(count,order);
            slice.NativeCopy=GpuDecoCopy.TryCreate(gpuLiveShader,slice.Gpu.VertexBuffer,slice.Buffers,count*4,order,slice.SparePointers??(slice.SparePointers=new IntPtr[count]));
            RequireLive(slice.NativeCopy!=null,"native copy unavailable: "+GpuDecoCopy.Status);
            foreach(int item in slice.SpareBuilt)slice.CopyMask.Set(item,slice.Renderers[item] && slice.Renderers[item].enabled);
        }

        // 계획이 정해진 뒤: 지금 빠져 있는 장식과, 곡 중에 빠질 수 있는 구간의 장식을 만들어 둔다.
        static void PrepareSpares()
        {
            if(gpuLiveSlices.Count==0)return;
            var slice=gpuLiveSlices[0];
            if(slice.SpareRows==null)return;
            long t0=Stopwatch.GetTimestamp();int before=slice.SpareBuilt.Count,spans=0;
            for(int i=0;i<gpuCollapseTextureFallback.Length;i++)if(gpuCollapseTextureFallback[i])EnsureSpare(slice,i);
            int fallback=slice.SpareBuilt.Count-before;
            // 장벽이 가질 수 있는 자리: 준비 때 묶음 그대로(켜지고 꺼질 수 있음) + 깊이 이벤트로 옮겨 갈 수 있는 깊이
            var still=new Dictionary<(int,int,int,int),List<long>>();
            foreach(var b in gpuCollapseBarriers)
            {
                if(!b.R)continue;
                var key=BKey(b.Key.Layer,b.Key.Order,b.Key.Queue,b.Key.Distance);
                if(!still.TryGetValue(key,out var list))still[key]=list=new List<long>();
                list.Add(b.Key.Rank);
            }
            var moving=new Dictionary<int,List<long>>();   // 순서(-깊이) -> 순위
            var anywhere=new List<long>();                 // 어느 깊이로 갈지 모르는 장벽
            void Moves(Renderer r,HashSet<int> depths)
            {
                if(!r || gpuBarrierRowById==null || !gpuBarrierRowById.TryGetValue(r.GetInstanceID(),out var row))return;
                if(depths.Contains(int.MinValue)){anywhere.Add(row.Key.Rank);return;}
                foreach(int depth in depths)
                {
                    if(!moving.TryGetValue(-depth,out var list))moving[-depth]=list=new List<long>();
                    list.Add(row.Key.Rank);
                }
            }
            foreach(var pair in g1EventDepths)
            {
                if(!(pair.Key is scrVisualDecoration d) || !d)continue;
                Moves(d.spriteRenderer,pair.Value);Moves(d.meshRenderer,pair.Value);
            }
            for(int k=0;k<gpuCollapseSpans.Count;k++)
            {
                var sp=gpuCollapseSpans[k];long first=sp.First.Rank,last=sp.Last.Rank;bool front=false,back=false,inside=false;
                void Look(List<long> ranks)
                {
                    foreach(long a in ranks)
                    {
                        if((a>>32)!=(first>>32))continue;   // ReclassifyBucket 과 같은 규칙
                        if(a<first)front=true;else if(a>last)back=true;else inside=true;
                    }
                }
                if(still.TryGetValue(BKey(sp.First.Layer,sp.First.Order,sp.First.Queue,sp.First.Distance),out var here))Look(here);
                if(moving.TryGetValue(sp.First.Order,out var come))Look(come);
                if(anywhere.Count!=0)Look(anywhere);
                if(!inside && !(front && back))continue;
                spans++;foreach(int id in sp.Items)EnsureSpare(slice,CR(id));
            }
            SyncSpareCopies(slice);
            SpareAhead=slice.SpareBuilt.Count;
            if(slice.SpareBuilt.Count!=before || before==0)
                Lg.I("[GPU 장식] 독립 렌더러: 소유 "+slice.Renderers.Count+"개 중 "+slice.SpareBuilt.Count+"개만 만듦 (묶음에서 빠진 것 "+fallback+"개, 곡 중 빠질 수 있는 구간 "+spans+"/"+gpuCollapseSpans.Count+"개) "+DcMs(t0).ToString("F1",Inv)+"ms");
        }

        // 곡 중에 구간이 묶음에서 빠질 때(ExcludeSpanDynamic). 미리 만든 것이면 아무 일도 하지 않는다.
        static void EnsureSpanSpares(GpuLiveSlice slice,int span)
        {
            if(slice.SpareRows==null)return;
            long t0=Stopwatch.GetTimestamp();int before=slice.SpareBuilt.Count;
            foreach(int id in gpuCollapseSpans[span].Items)EnsureSpare(slice,CR(id));
            int made=slice.SpareBuilt.Count-before;if(made==0)return;
            double build=DcMs(t0);SyncSpareCopies(slice);SpareLate+=made;
            Lg.I("[GPU 장식] 곡 중 독립 렌더러 "+made+"개를 새로 만듦: 구간 "+span+" 은 미리 예측하지 못함, "+DcMs(t0).ToString("F1",Inv)+"ms (만들기 "+build.ToString("F1",Inv)+"ms)");
#if AUTOTEST
            LogUnpredicted(span);
#endif
        }
#if AUTOTEST
        // 예측에서 빠진 이유 찾기: 이 구간을 가른 장벽이 준비 때는 어디에 있었나
        static void LogUnpredicted(int span)
        {
            var sp=gpuCollapseSpans[span];var key=BKey(sp.First.Layer,sp.First.Order,sp.First.Queue,sp.First.Distance);
            Lg.I("[GPU 장식] 예측 빠짐: 구간 "+span+" 묶음 "+key+" 순위 "+sp.First.Rank+"~"+sp.Last.Rank);
            if(!gpuBucketMembers.TryGetValue(key,out var set))return;
            foreach(int w in set)
            {
                var row=gpuWatchRows[w];var d=row.R?row.R.GetComponentInParent<scrDecoration>():null;
                HashSet<int> depths=null;bool has=d && g1EventDepths.TryGetValue(d,out depths);
                Lg.I("[GPU 장식]   장벽 "+(row.R?row.R.GetType().Name+":"+row.R.name:"없음")+" 준비 때 묶음 "+BKey(row.Key.Layer,row.Key.Order,row.Key.Queue,row.Key.Distance)+" 순위 "+row.Key.Rank
                    +" 지금 순위 "+gpuWatchMat[w]+" 장식 "+(d?d.GetType().Name:"없음")+" 깊이 "+(has?string.Join(",",depths):"기록 없음")+" 이벤트 깊이 "+(d is scrVisualDecoration v&&v.spriteRenderer?(-v.spriteRenderer.sortingOrder).ToString():"-")+" 초기 기록 "+(d && g1Initial.ContainsKey(d))+" 소유 분석 대상 "+(d && g1DepthSets.ContainsKey(d)));
            }
        }
#endif
        internal static string SpareStatus()
        {
            if(gpuLiveSlices.Count==0)return "없음";
            var s=gpuLiveSlices[0];return s.SpareRows==null?"모두 미리 만듦 "+s.Renderers.Count:"만든 것 "+s.SpareBuilt.Count+"/"+s.Renderers.Count+", 곡 중에 만든 것 "+SpareLate;
        }
    }
}
#endif
