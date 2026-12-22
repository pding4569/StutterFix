#if AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using UnityEngine;

namespace StutterFix
{
    // 큰 이미지 장식의 쿼드를 불투명한 부분에만 맞게 줄인다(투명 여백을 래스터라이즈하지 않으려고).
    // 텍스처의 알파>0 칸 범위를 컴퓨트로 한 번 구하고(여백 더함), 스프라이트 정점과 UV 를 같은 비율로 안쪽으로 옮긴다.
    internal static partial class DecoBake
    {
        static readonly Dictionary<int,Vector4> gpuTrimBounds=new Dictionary<int,Vector4>();
        static readonly HashSet<int> gpuTrimProbed=new HashSet<int>();
        static int gpuTrimTrimmed,gpuTrimKept;
        internal static void PrecomputeAllTrimBounds()
        {
            ReadTrimBounds();   // 먼저 보내 둔 것
            if(!DrawCollapsePolicy.TightLargeQuads||baselineObjects==null||!gpuLiveShader||!gpuLiveShader.HasKernel("AlphaBounds"))return;
            var allTex=UnprobedTrimTextures();
            if(allTex.Count==0)return;
            int prevMin=DrawCollapsePolicy.TightMinSide;
            DrawCollapsePolicy.TightMinSide=DrawCollapsePolicy.TrimMinSide;
            try{ComputeTrimBounds(gpuLiveShader,allTex);}finally{DrawCollapsePolicy.TightMinSide=prevMin;}
        }
        // 장식 수집이 끝나 어떤 그림이 있는지 알게 된 때. GPU 는 표를 굽고 확인하는 동안 재고, 준비가 답을 읽을 때는 끝나 있다.
        static AssetBundle gpuEarlyBundle;
        static AssetBundle TakeEarlyBundle(){var b=gpuEarlyBundle;gpuEarlyBundle=null;return b?b:null;}
        static void DropEarlyTrim()
        {
            foreach(var s in trimSent){s.Out.Release();gpuTrimProbed.Remove(s.Id);}trimSent.Clear();trimPending.Clear();
            if(gpuEarlyBundle){try{gpuEarlyBundle.Unload(true);}catch{}}gpuEarlyBundle=null;
        }
        internal static bool EarlyTrim=true;
        static void StartEarlyTrim()
        {
            if(!EarlyTrim||!DrawCollapsePolicy.TightLargeQuads||baselineObjects==null||baselineDecorations==null||gpuLiveBundle||gpuEarlyBundle)return;
            int able=0;foreach(var d in baselineDecorations)if(d.Reasons.Count==0)able++;
            if(able<GpuDecoPlayerPolicy.MinimumOwned||(long)able*100<(long)baselineDecorations.Length*Main.Config.GpuDecoMinOwnedPercent)return;   // 곧 거절될 맵
            GpuDecoCopy.Warm();
            LazySprite.FlushAll();
            var textures=UnprobedTrimTextures();if(textures.Count==0)return;
            gpuEarlyBundle=LoadPlayerGpuBundle();var cs=gpuEarlyBundle?gpuEarlyBundle.LoadAsset<ComputeShader>("Assets/Shaders/GpuDeco.compute"):null;
            if(!cs||!cs.HasKernel("AlphaBounds")){foreach(int id in textures.Keys)gpuTrimProbed.Remove(id);return;}
            int prevMin=DrawCollapsePolicy.TightMinSide;
            DrawCollapsePolicy.TightMinSide=DrawCollapsePolicy.TrimMinSide;
            try{SendTrimBounds(cs,textures);}finally{DrawCollapsePolicy.TightMinSide=prevMin;}
            GL.Flush();
        }
        static Dictionary<int,Texture2D> UnprobedTrimTextures()
        {
            var allTex=new Dictionary<int,Texture2D>();
            for(int i=0;i<baselineObjects.Length;i++)
            {
                var vd=baselineObjects[i] as scrVisualDecoration;
                var t=vd?.spriteRenderer?.sprite?.texture;
                if(t && Math.Max(t.width,t.height)>=DrawCollapsePolicy.TrimMinSide && t.mipmapCount==1)
                {
                    int id=t.GetInstanceID();
                    if(gpuTrimProbed.Add(id))allTex[id]=t;
                }
            }
            return allTex;
        }
        internal static void TryTrimRawQuad(Texture2D texture,ref Vector2[] corners,ref Vector2[] uv)
        {
            if(!DrawCollapsePolicy.TightLargeQuads||!texture||corners==null||uv==null||corners.Length!=4||uv.Length!=4)return;
            int id=texture.GetInstanceID();
            if(!gpuTrimBounds.TryGetValue(id,out var b))
            {
                if(!gpuTrimProbed.Add(id)||Math.Max(texture.width,texture.height)<DrawCollapsePolicy.TrimMinSide||texture.mipmapCount!=1||!gpuLiveShader||!gpuLiveShader.HasKernel("AlphaBounds"))return;
                var one=new Dictionary<int,Texture2D>{{id,texture}};
                int prevMin=DrawCollapsePolicy.TightMinSide;
                DrawCollapsePolicy.TightMinSide=DrawCollapsePolicy.TrimMinSide;
                try{ComputeTrimBounds(gpuLiveShader,one);}finally{DrawCollapsePolicy.TightMinSide=prevMin;}
                if(!gpuTrimBounds.TryGetValue(id,out b))return;
            }
            float uA=Mathf.Min(Mathf.Min(uv[0].x,uv[1].x),Mathf.Min(uv[2].x,uv[3].x)),uB=Mathf.Max(Mathf.Max(uv[0].x,uv[1].x),Mathf.Max(uv[2].x,uv[3].x));
            float vA=Mathf.Min(Mathf.Min(uv[0].y,uv[1].y),Mathf.Min(uv[2].y,uv[3].y)),vB=Mathf.Max(Mathf.Max(uv[0].y,uv[1].y),Mathf.Max(uv[2].y,uv[3].y));
            float du=uB-uA,dv=vB-vA;
            if(du<=1e-5f||dv<=1e-5f||uA<0||vA<0||uB>1||vB>1)return;
            int cornerMask=0;
            for(int k=0;k<4;k++)
            {
                float sk0=(uv[k].x-uA)/du,tk0=(uv[k].y-vA)/dv;
                if((sk0>1e-4f&&sk0<1f-1e-4f)||(tk0>1e-4f&&tk0<1f-1e-4f))return;
                cornerMask|=1<<((sk0>.5f?1:0)|(tk0>.5f?2:0));
            }
            if(cornerMask!=15)return;
            float u0=Mathf.Max(uA,b.x),u1=Mathf.Min(uB,b.z),v0=Mathf.Max(vA,b.y),v1=Mathf.Min(vB,b.w);
            if(u0>=u1||v0>=v1||(u1-u0)*(v1-v0)>=DrawCollapsePolicy.TightMaxAreaRatio*du*dv)return;
            var pv=new Vector2[4];var puv=new Vector2[4];
            for(int k=0;k<4;k++)
            {
                float sk=(uv[k].x-uA)/du,tk=(uv[k].y-vA)/dv;
                float nu=Mathf.Lerp(u0,u1,sk),nv=Mathf.Lerp(v0,v1,tk);
                float sn=(nu-uA)/du,tn=(nv-vA)/dv;
                Vector2 acc=Vector2.zero;
                for(int j=0;j<4;j++)
                {
                    float sj=(uv[j].x-uA)/du,tj=(uv[j].y-vA)/dv;
                    float w=(1f-Mathf.Abs(sn-sj))*(1f-Mathf.Abs(tn-tj));
                    acc+=corners[j]*w;
                }
                pv[k]=acc;puv[k]=new Vector2(nu,nv);
            }
            corners=pv;uv=puv;gpuTrimTrimmed++;
        }
        static long gpuTrimPixelsSaved;

        static void PrepareGpuTrimBounds(Dictionary<int,Texture2D> textures)
        {
            gpuTrimTrimmed=gpuTrimKept=0;gpuTrimPixelsSaved=0;
            if(!DrawCollapsePolicy.TightLargeQuads||gpuLiveSlices==null||gpuLiveSlices.Count==0)return;
            var cs=gpuLiveSlices[0].Gpu?.Shader;if(!cs||!cs.HasKernel("AlphaBounds"))return;
            ComputeTrimBounds(cs,textures);
        }
        struct TrimSent { internal int Id; internal Texture2D Tex; internal ComputeBuffer Out; }
        static readonly List<TrimSent> trimSent=new List<TrimSent>();static readonly HashSet<int> trimPending=new HashSet<int>();
        // 그림 바꾸기 이벤트의 그림까지 모두 알게 된 때 미리 보낸다(나중 단계가 같은 목록으로 부르면 답만 읽는다)
        static void SendTrimAhead(Dictionary<int,Texture2D> textures)
        {
            if(!EarlyTrim||!DrawCollapsePolicy.TightLargeQuads||!gpuLiveShader||!gpuLiveShader.HasKernel("AlphaBounds"))return;
            int had=trimSent.Count;SendTrimBounds(gpuLiveShader,textures);if(trimSent.Count!=had)GL.Flush();
        }
        // 맵이 바뀌었다: 지난 맵 그림의 기록을 버린다. 판이 끝날 때는 버리지 않는다(같은 그림이라 답이 같다. 전에는 답만 지우고 잰 표시를 남겨
        // 편집기 두 번째 재생부터 여백을 줄이지 못했다).
        static void ForgetTrim(){DropEarlyTrim();gpuTrimBounds.Clear();gpuTrimProbed.Clear();}
        static void ComputeTrimBounds(ComputeShader cs,Dictionary<int,Texture2D> textures){SendTrimBounds(cs,textures);ReadTrimBounds();}
        static void SendTrimBounds(ComputeShader cs,Dictionary<int,Texture2D> textures)
        {
            int kernel=cs.FindKernel("AlphaBounds");
            // 그림마다 GPU 에 보내고 답을 기다리면 그림 수만큼 GPU 를 오간다(Arche 준비 때 162ms). 답 그릇을 그림마다 따로 두어 모두 보낸 뒤 읽는다.
            var clean=new uint[]{uint.MaxValue,uint.MaxValue,0,0,0};
            foreach(var pair in textures)
            {
                var t=pair.Value;
                if(!t||gpuTrimBounds.ContainsKey(pair.Key)||Math.Max(t.width,t.height)<DrawCollapsePolicy.TightMinSide||t.mipmapCount!=1||!trimPending.Add(pair.Key))continue;
                var buffer=new ComputeBuffer(5,4);trimSent.Add(new TrimSent{Id=pair.Key,Tex=t,Out=buffer});
                buffer.SetData(clean);
                cs.SetTexture(kernel,"_TrimTex",t);cs.SetBuffer(kernel,"_TrimOut",buffer);
                cs.SetInts("_TrimSize",t.width,t.height);
                cs.Dispatch(kernel,(t.width+15)/16,(t.height+15)/16,1);
            }
        }
        static void ReadTrimBounds()
        {
            if(trimSent.Count==0)return;
            long t0=System.Diagnostics.Stopwatch.GetTimestamp();int n=0;var result=new uint[5];
            try
            {
                foreach(var s in trimSent)
                {
                    var t=s.Tex;if(!t)continue;s.Out.GetData(result);
                    if(result[0]==uint.MaxValue||result[2]<result[0]||result[3]<result[1])continue; // 완전 투명: 줄이지 않음
                    int m=DrawCollapsePolicy.TightMarginTexels;
                    float u0=Mathf.Max(0,(result[0]-m))/(float)t.width,u1=Mathf.Min(t.width,result[2]+1+m)/(float)t.width;
                    float v0=Mathf.Max(0,(result[1]-m))/(float)t.height,v1=Mathf.Min(t.height,result[3]+1+m)/(float)t.height;
                    gpuTrimBounds[s.Id]=new Vector4(u0,v0,u1,v1);n++;
                }
            }
            finally{foreach(var s in trimSent)s.Out.Release();trimSent.Clear();trimPending.Clear();}
            if(n>0)GpuLog("GPUTRIM_BOUNDS textures="+n+" margin="+DrawCollapsePolicy.TightMarginTexels
                +" ms="+(System.Diagnostics.Stopwatch.GetTimestamp()-t0)*1000.0/System.Diagnostics.Stopwatch.Frequency);
        }

        internal static void TrimBoundsFor(Dictionary<int,Texture2D> textures){if(gpuLiveShader&&gpuLiveShader.HasKernel("AlphaBounds"))ComputeTrimBounds(gpuLiveShader,textures);}
        internal static bool TryGetTrimBounds(Texture2D t,out Vector4 b)=>gpuTrimBounds.TryGetValue(t.GetInstanceID(),out b);
        // 원본 변형의 정점·UV 를 불투명 범위로 좁힌 복사본을 돌려준다(줄일 수 없으면 원본 그대로).
        static GpuDecoImageVariant TightVariant(GpuDecoImageVariant v,Texture2D texture)
        {
            if(!DrawCollapsePolicy.TightLargeQuads||v==null||!texture||!gpuTrimBounds.TryGetValue(texture.GetInstanceID(),out var b)||v.Vertices==null||v.UV==null||v.Vertices.Length!=4||v.UV.Length!=4)return v;
            var uv=v.UV;
            float uA=Mathf.Min(Mathf.Min(uv[0].x,uv[1].x),Mathf.Min(uv[2].x,uv[3].x)),uB=Mathf.Max(Mathf.Max(uv[0].x,uv[1].x),Mathf.Max(uv[2].x,uv[3].x));
            float vA=Mathf.Min(Mathf.Min(uv[0].y,uv[1].y),Mathf.Min(uv[2].y,uv[3].y)),vB=Mathf.Max(Mathf.Max(uv[0].y,uv[1].y),Mathf.Max(uv[2].y,uv[3].y));
            float du=uB-uA,dv=vB-vA;
            if(du<=1e-5f||dv<=1e-5f||uA<0||vA<0||uB>1||vB>1){gpuTrimKept++;return v;}
            // 네 모서리가 UV 범위의 네 꼭짓점에 정확히 놓인 사각형일 때만 줄인다(모서리가 깎이거나 비스듬한 스프라이트 메시는 아래 쌍선형 가정이 틀려 옅은 부분이 잘린다: Arche 180초).
            {
                int corners=0;
                for(int k=0;k<4;k++)
                {
                    float sk0=(uv[k].x-uA)/du,tk0=(uv[k].y-vA)/dv;
                    if((sk0>1e-4f&&sk0<1f-1e-4f)||(tk0>1e-4f&&tk0<1f-1e-4f)){gpuTrimKept++;return v;}
                    corners|=1<<((sk0>.5f?1:0)|(tk0>.5f?2:0));
                }
                if(corners!=15){gpuTrimKept++;return v;}
            }
            float u0=Mathf.Max(uA,b.x),u1=Mathf.Min(uB,b.z),v0=Mathf.Max(vA,b.y),v1=Mathf.Min(vB,b.w);
            if(u0>=u1||v0>=v1||(u1-u0)*(v1-v0)>=DrawCollapsePolicy.TightMaxAreaRatio*du*dv){gpuTrimKept++;return v;}
            // 각 모서리가 (uA..uB, vA..vB) 의 어느 쪽 끝인지(0/1)를 알아내 새 범위의 같은 쪽 끝으로 옮기고, 정점은 쌍선형으로 내분한다.
            var pv=new Vector2[4];var puv=new Vector2[4];
            for(int k=0;k<4;k++)
            {
                float sk=(uv[k].x-uA)/du,tk=(uv[k].y-vA)/dv;
                float nu=Mathf.Lerp(u0,u1,sk),nv=Mathf.Lerp(v0,v1,tk);
                float sn=(nu-uA)/du,tn=(nv-vA)/dv;
                Vector2 acc=Vector2.zero;
                for(int j=0;j<4;j++)
                {
                    float sj=(uv[j].x-uA)/du,tj=(uv[j].y-vA)/dv;
                    float w=(1f-Mathf.Abs(sn-sj))*(1f-Mathf.Abs(tn-tj));
                    acc+=v.Vertices[j]*w;
                }
                pv[k]=acc;puv[k]=new Vector2(nu,nv);
            }
            gpuTrimTrimmed++;
#if AUTOTEST
            if(GpuDecoPlayer.Product && gpuTrimTrimmed<=60)
                Lg.I("[GPU 트림] "+texture.name+" "+texture.width+"x"+texture.height+" fmt="+texture.format+" uv["+uA.ToString("F3")+","+uB.ToString("F3")+"]x["+vA.ToString("F3")+","+vB.ToString("F3")
                    +"] 경계 u["+b.x.ToString("F3")+","+b.z.ToString("F3")+"] v["+b.y.ToString("F3")+","+b.w.ToString("F3")+"] 면적 "+(((u1-u0)*(v1-v0))/(du*dv)).ToString("F3")
                    +" 정점0 ("+v.Vertices[0].x.ToString("F2")+","+v.Vertices[0].y.ToString("F2")+") 정점2 ("+v.Vertices[2].x.ToString("F2")+","+v.Vertices[2].y.ToString("F2")+")");
#endif
            return v.WithGeometry(pv,puv);
        }
    }
}
#endif
