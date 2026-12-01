#if DEV || AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 깊이 가림: 장식 구간을 그리기 전에 "알파가 정확히 1 인 일반 섞기 픽셀"의 깊이를 먼저 쓰고(뒤 순위일수록 가깝게),
    // 본 그리기는 조기 깊이 시험으로 그 아래 픽셀의 셰이더·섞기를 건너뛴다. 가려진 픽셀의 최종 색은 가리개 색 그대로라 화면이 같다.
    // 깊이 값은 0.5~0.99(원래 스프라이트 깊이보다 멀다)라서 원래 렌더러(장벽)는 막히지 않는다.
    // 곡 중에 그리기 순서가 바뀔 수 있는 구간(동점 거리 보정·독립 렌더러, 그리고 그와 같은 (층,순서) 범위)은 순위 0 = 가리지도 가려지지도 않음.
    internal static partial class DecoBake
    {
        internal static bool DepthCullEnabled;
        static ComputeBuffer depthRank;
        static uint[] depthRankCpu;
        static CommandBuffer depthCb;
        static Camera depthCam;
        static int depthPass=-1, depthRankSpans=-1, depthRankCount=-1, depthDrawn, depthExcludedSpans, depthLastFrame=-1;
        static bool depthRankDirty=true;
        static readonly int DepthOnId=Shader.PropertyToID("_SfDepthOn"), DepthScaleId=Shader.PropertyToID("_SfDepthScale"), DepthRankId=Shader.PropertyToID("_SfDepthRank");
        static readonly int SrcBlendId=Shader.PropertyToID("_SrcBlend"), DstBlendId=Shader.PropertyToID("_DstBlend"), BlendOpId=Shader.PropertyToID("_BlendOp");

        internal static void DepthCullMarkDirty() { depthRankDirty=true; }

        internal static string DepthCullCommand(string arg)
        {
            if(arg=="on"){DepthCullEnabled=true;depthRankDirty=true;return DepthCullState();}
            if(arg=="off"){DepthCullEnabled=false;DepthCullRelease();return DepthCullState();}
            if(arg=="state"){var st=DepthCullState();preTicks=0;preFrames=0;return st;}
            if(arg=="spanprepass on"||arg=="spanprepass off"){DepthSpanPrepass=arg.EndsWith("on");return DepthCullState();}
            if(arg=="bigall")
            {
                // 종류 상관없이 메인 카메라에서 화면을 넓게 덮는 렌더러(진단)
                var cam=gpuLiveCamera?gpuLiveCamera:GpuDecoScene.FindMain();if(!cam)return "no camera";
                var vp=cam.projectionMatrix*cam.worldToCameraMatrix;
                var sb=new System.Text.StringBuilder("depth bigall:");int n=0;
                foreach(var r in Resources.FindObjectsOfTypeAll<Renderer>())
                {
                    if(!r||!r.gameObject.scene.IsValid()||!r.enabled||!r.gameObject.activeInHierarchy||r.forceRenderingOff)continue;
                    if((cam.cullingMask&(1<<r.gameObject.layer))==0)continue;
                    var bb=r.bounds;float x0=9,y0=9,x1=-9,y1=-9;
                    for(int c=0;c<4;c++){var q=vp.MultiplyPoint(new Vector3((c&1)==0?bb.min.x:bb.max.x,(c&2)==0?bb.min.y:bb.max.y,bb.center.z));x0=Mathf.Min(x0,q.x);x1=Mathf.Max(x1,q.x);y0=Mathf.Min(y0,q.y);y1=Mathf.Max(y1,q.y);}
                    float cover=Mathf.Max(0,Mathf.Min(1,x1)-Mathf.Max(-1,x0))*Mathf.Max(0,Mathf.Min(1,y1)-Mathf.Max(-1,y0))/4f;
                    if(cover<0.5f)continue;
                    var m=r.sharedMaterial;var sr=r as SpriteRenderer;
                    Texture t=sr&&sr.sprite?sr.sprite.texture:(m&&m.HasProperty("_MainTex")?m.mainTexture:null);
                    sb.Append(" | ").Append(r.GetType().Name).Append(" ").Append(SortingLayer.GetLayerValueFromID(r.sortingLayerID)).Append("/").Append(r.sortingOrder)
                      .Append(" ").Append(r.name).Append(" go=").Append(r.transform.parent?r.transform.parent.name:"-").Append(" cover=").Append(cover.ToString("F2"))
                      .Append(" sh=").Append(m&&m.shader?m.shader.name:"-").Append(" tex=").Append(t?t.name+" "+t.GetType().Name:"-")
                      .Append(sr?" a="+sr.color.a.ToString("R"):"").Append(" layer=").Append(r.gameObject.layer);
                    if(++n>=60)break;
                }
                return sb.ToString();
            }
            if(arg=="occluders")
            {
                // 원래 렌더러(구간 아님) 중 가리개 후보: 색 알파 1, 단순 그리기, 화면 넓이 비율(경계 상자 기준)
                var cam=gpuLiveCamera;if(!cam)return "no camera";
                var vp=cam.projectionMatrix*cam.worldToCameraMatrix;
                var sb=new System.Text.StringBuilder("depth occluders:");int n=0;
                foreach(var r in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                {
                    if(!r||!r.gameObject.scene.IsValid()||!r.enabled||!r.gameObject.activeInHierarchy||r.forceRenderingOff||!r.sprite)continue;
                    if((cam.cullingMask&(1<<r.gameObject.layer))==0)continue;
                    if(r.color.a<0.999f)continue;
                    var bb=r.bounds;float x0=9,y0=9,x1=-9,y1=-9;
                    for(int c=0;c<4;c++){var p=vp.MultiplyPoint(new Vector3((c&1)==0?bb.min.x:bb.max.x,(c&2)==0?bb.min.y:bb.max.y,bb.center.z));x0=Mathf.Min(x0,p.x);x1=Mathf.Max(x1,p.x);y0=Mathf.Min(y0,p.y);y1=Mathf.Max(y1,p.y);}
                    float cover=Mathf.Max(0,Mathf.Min(1,x1)-Mathf.Max(-1,x0))*Mathf.Max(0,Mathf.Min(1,y1)-Mathf.Max(-1,y0))/4f;
                    if(cover<0.2f)continue;
                    var m=r.sharedMaterial;var t=r.sprite.texture;
                    sb.Append(" | ").Append(SortingLayer.GetLayerValueFromID(r.sortingLayerID)).Append("/").Append(r.sortingOrder).Append(" ").Append(r.name)
                      .Append(" a=").Append(r.color.a.ToString("R")).Append(" cover=").Append(cover.ToString("F2")).Append(" sh=").Append(m&&m.shader?m.shader.name:"-")
                      .Append(" tex=").Append(t?t.name+" "+t.format:"-").Append(" mode=").Append(r.drawMode).Append(" mask=").Append(r.maskInteraction).Append(" mpb=").Append(r.HasPropertyBlock()?1:0);
                    if(++n>=40)break;
                }
                return sb.ToString();
            }
            if(arg.StartsWith("view ")){var q=arg.Substring(5).Split(' ');Shader.SetGlobalFloat("_SfDbgView",float.Parse(q[0]));if(q.Length>2){Shader.SetGlobalFloat("_SfDbgLo",float.Parse(q[1]));Shader.SetGlobalFloat("_SfDbgHi",float.Parse(q[2]));}return "depth view "+arg;}
            if(arg.StartsWith("vcolor "))
            {
                var q=arg.Substring(7).Split(' ');int lo=int.Parse(q[0]),hi=int.Parse(q[1]);
                var sb=new System.Text.StringBuilder("depth vcolor:");
                if(gpuCollapseAllVerts==null||gpuCollapseMapCpu==null)return "no verts";
                var f=new float[60];var src=gpuLiveSlices[0];
                for(int sl=lo;sl<=hi && sl<gpuCollapseAllCount;sl++)
                {
                    var u=new uint[60];gpuCollapseAllVerts.GetData(u,0,sl*60,60);
                    float a0=BitConverter.ToSingle(BitConverter.GetBytes(u[6]),0),a1=BitConverter.ToSingle(BitConverter.GetBytes(u[15+6]),0);
                    int it=(int)(gpuCollapseMapCpu[sl]&0x3FFFFu);
                    var mi=it<src.MasterItems.Length?src.MasterItems[it]:-1;var r=mi>=0&&mi<gpuLiveOwnedRenderers.Length?gpuLiveOwnedRenderers[mi]:null;
                    sb.Append(" | slot=").Append(sl).Append(" item=").Append(it).Append(" gpuA=").Append(a0.ToString("R")).Append("/").Append(a1.ToString("R"))
                      .Append(" orig=").Append(r?r.name+" a="+r.color.a.ToString("R")+" tex="+(r.sprite&&r.sprite.texture?r.sprite.texture.name:"-"):"-");
                }
                return sb.ToString();
            }
            if(arg=="occglobal on"||arg=="occglobal off"){Shader.SetGlobalFloat("_SfOccUseGlobal",arg.EndsWith("on")?1f:0f);return arg;}
            if(arg=="spans")
            {
                var sb=new System.Text.StringBuilder("depth spans:");
                for(int k=0;k<gpuCollapseSpans.Count;k++)
                {
                    var sp=gpuCollapseSpans[k];if(!sp.Renderer||!sp.Renderer.enabled)continue;
                    var m=sp.Material;
                    sb.Append(" | k=").Append(k).Append(" ").Append(sp.First.Layer).Append("/").Append(sp.First.Order).Append("..").Append(sp.Last.Layer).Append("/").Append(sp.Last.Order)
                      .Append(" base=").Append(sp.Base).Append(" n=").Append(sp.Items.Length).Append(" dyn=").Append(sp.DynState).Append(sp.Nudged?"N":"")
                      .Append(" off=").Append(depthSpanOff!=null&&k<depthSpanOff.Length&&depthSpanOff[k]?1:0)
                      .Append(" blend=").Append(m&&m.shader==gpuCollapseShader?"n":"g")
                      .Append(" sort=").Append(sp.Renderer.sortingLayerID==0?"":SortingLayer.GetLayerValueFromID(sp.Renderer.sortingLayerID)+"/").Append(sp.Renderer.sortingOrder);
                }
                return sb.ToString();
            }
            if(arg.StartsWith("debug ")){string v=arg.Substring(6);float f=v=="on"?1f:v=="off"?0f:float.Parse(v,System.Globalization.CultureInfo.InvariantCulture);Shader.SetGlobalFloat("_SfDepthDebug",f);return "depth debug "+f;}
            throw new ArgumentException("gpudeco depth on|off|state");
        }
        static string DepthCullState()
        {
            RenderTexture t=depthCam?depthCam.targetTexture:null;
            return "depthcull enabled="+DepthCullEnabled+" pass="+depthPass+" spans="+gpuCollapseSpans.Count+" slots="+depthRankCount
                +" excluded_spans="+depthExcludedSpans+" prepass_draws="+depthDrawn+" occ_candidates="+occCandidates.Count+" occ_drawn="+occDrawn+" occ_skipped="+occSkipped+" occ_pending="+occPending+" opaque_tex="+CountOpaque()+" occ_shader="+(occShader?1:0)+" prerender_ms="+(preFrames>0?(preTicks*1000.0/System.Diagnostics.Stopwatch.Frequency/preFrames).ToString("F3"):"-")+" skip_off="+skipOff+" skip_shader="+skipShader+" skip_dyn="+skipDyn+" skip_blend="+skipBlend+" target_depth_bits="+(t?t.depth.ToString():"-")
                +" camera="+(depthCam?depthCam.name:"-");
        }

        // GpuLiveFrame 끝(카메라 그리기 전)에서 매 프레임 부른다.
        internal static void DepthCullFrame()
        {
            if(!DepthCullEnabled || !gpuCollapseOn || gpuCollapseSpans.Count==0 || gpuCollapseShader==null || !gpuLiveCamera || RenderLod.Enabled)
            {
                if(depthCb!=null)DepthCullRelease();
                return;
            }
            if(depthLastFrame==Time.frameCount)return;
            depthLastFrame=Time.frameCount;
            if(depthPass<0)foreach(var s0 in gpuCollapseSpans)if(s0.Material && s0.Material.shader==gpuCollapseShader){depthPass=s0.Material.FindPass("SFDEPTH");break;}
            if(depthPass<0){DepthCullEnabled=false;Lg.I("[GPU 장식] 깊이 가림: 셰이더에 SFDEPTH 패스가 없어 끔(옛 번들)");return;}
            if(depthRankDirty || depthRankSpans!=gpuCollapseSpans.Count || depthRankCount!=gpuCollapseAllCount)BuildDepthRank();
            if(depthCam!=gpuLiveCamera)
            {
                if(depthCam && depthCb!=null)depthCam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha,depthCb);
                depthCam=gpuLiveCamera;
                if(depthCb==null)depthCb=new CommandBuffer{name="StutterFix GpuDeco depth prepass"};
                depthCam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha,depthCb);
            }
            if(!depthHooked){Camera.onPreRender+=DepthPreRender;depthHooked=true;}
            Shader.SetGlobalFloat(DepthOnId,1f);
        }
        static bool depthHooked;
        // 그릴 구간 목록은 컬링 뒤(onPreRender)에 만든다: LateUpdate 뒤에 켜고 꺼진 구간이 가리개로 남지 않게.
        static void DepthPreRender(Camera camArg)
        {
            var cam=camArg;
            if(cam!=depthCam || depthCb==null)return;
            long t0=System.Diagnostics.Stopwatch.GetTimestamp();
            depthCb.Clear();
            if(!DepthCullEnabled || !gpuCollapseOn || depthPass<0)return;
            depthCb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            depthCb.ClearRenderTarget(true,false,Color.clear,1f);
            int drawn=0;skipOff=skipShader=skipDyn=skipBlend=0;
            if(DepthSpanPrepass)for(int k=0;k<gpuCollapseSpans.Count;k++)
            {
                var sp=gpuCollapseSpans[k];
                if(!sp.Renderer || !sp.Renderer.enabled || sp.Renderer.forceRenderingOff){skipOff++;continue;}
                if(!sp.Material || sp.Material.shader!=gpuCollapseShader){skipShader++;continue;}
                if(depthSpanOff!=null && k<depthSpanOff.Length && depthSpanOff[k]){skipDyn++;continue;}
                var m=sp.Material;
                if(m.GetFloat(SrcBlendId)!=1f || m.GetFloat(DstBlendId)!=10f || m.GetFloat(BlendOpId)!=0f){skipBlend++;continue;}
                depthCb.DrawRenderer(sp.Renderer,m,0,depthPass);drawn++;
            }
            depthDrawn=drawn;
            // 원래 렌더러(장벽) 중 불투명 텍셀이 많은 스프라이트: 화면을 넓게 덮는 위쪽 몇 개만 픽셀 단위로 깊이를 쓴다(앞에서 뒤로).
            int occ=0;occSkipped=0;picks.Clear();
            if(occShader && depthSpanFirst!=null)
            {
                var vp=cam.projectionMatrix*cam.worldToCameraMatrix;
                for(int ci=occCandidates.Count-1;ci>=0;ci--)
                {
                    var r=occCandidates[ci];
                    if(!r){occCandidates.RemoveAt(ci);continue;}
                    if(!r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy || !r.isVisible || !r.sprite)continue;
                    var t=r.sprite.texture;if(!t)continue;
                    float frac=OpaqueFraction(t);if(frac<0f)continue;   // 아직 확인 중
                    if(frac<OccMinOpaque){occCandidates.RemoveAt(ci);continue;}   // 불투명 텍셀이 적은 그림은 후보에서 뺀다(매 프레임 훑는 비용)
                    if(r.color.a!=1f || r.flipX || r.flipY){occSkipped++;continue;}
                    var m=r.sharedMaterial;
                    if(!m || (m.HasProperty(ColorId) && m.GetColor(ColorId).a!=1f)){occSkipped++;continue;}
                    var bb=r.bounds;float x0=9,y0=9,x1=-9,y1=-9;
                    for(int c=0;c<4;c++){var q=vp.MultiplyPoint(new Vector3((c&1)==0?bb.min.x:bb.max.x,(c&2)==0?bb.min.y:bb.max.y,bb.center.z));x0=Mathf.Min(x0,q.x);x1=Mathf.Max(x1,q.x);y0=Mathf.Min(y0,q.y);y1=Mathf.Max(y1,q.y);}
                    float cover=Mathf.Max(0,Mathf.Min(1,x1)-Mathf.Max(-1,x0))*Mathf.Max(0,Mathf.Min(1,y1)-Mathf.Max(-1,y0))/4f;
                    if(cover<OccMinCover){occSkipped++;continue;}
                    long lo=((long)SortingLayer.GetLayerValueFromID(r.sortingLayerID)<<32)+((long)r.sortingOrder+0x80000000L);
                    // 가리개의 (층,순서) 묶음 시작 자리: 그보다 앞 묶음의 항목만 가린다(같은 묶음 안 순서는 엔진이 정하므로 건드리지 않음).
                    int j=bucketLo.BinarySearch(lo);if(j<0)j=~j;
                    int pos=j<bucketStart.Count?bucketStart[j]:gpuCollapseAllCount;
                    if(pos==0)continue;   // 아래에 가릴 구간이 없다
                    picks.Add((pos,r,m));
                }
                picks.Sort((a,b)=>b.Item1.CompareTo(a.Item1));
                for(int pi=0;pi<picks.Count && occ<OccMax;pi++)
                {
                    var (pos,r,m)=picks[pi];
                    if(!occMats.TryGetValue(m,out var om) || !om)
                    {
                        om=new Material(occShader){hideFlags=HideFlags.HideAndDontSave};om.CopyPropertiesFromMaterial(m);
                        om.SetFloat("_SfOccTile",m.shader.name=="Sprites/Tile"?1f:0f);occMats[m]=om;
                    }
                    om.SetTexture("_MainTex",r.sprite.texture);
                    depthCb.SetGlobalFloat(OccRankId,pos+0.5f);
                    depthCb.SetGlobalTexture(OccTexId,r.sprite.texture);
                    depthCb.DrawRenderer(r,om,0,0);occ++;
                }
            }
            occDrawn=occ;
            preTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-t0;preFrames++;
        }
        static long preTicks;static int preFrames;
        static readonly int OccTexId=Shader.PropertyToID("_SfOccTex");
        static readonly int OccRankId=Shader.PropertyToID("_SfOccRank"), ColorId=Shader.PropertyToID("_Color");
        static Shader occShader;
        static readonly Dictionary<Material,Material> occMats=new Dictionary<Material,Material>();
        static readonly List<(int,SpriteRenderer,Material)> picks=new List<(int,SpriteRenderer,Material)>();
        internal static bool DepthSpanPrepass=false;
        internal static float OccMinOpaque=0.02f,OccMinCover=0.3f;internal static int OccMax=6;
        static readonly List<SpriteRenderer> occCandidates=new List<SpriteRenderer>();
        static long[] depthSpanFirst,depthSpanLast;
        static readonly List<long> bucketLo=new List<long>();static readonly List<int> bucketStart=new List<int>();
        static int occDrawn,occSkipped,occPending;
        // 텍스처의 알파 255 텍셀 비율(한 번 GPU 에서 읽음). -1 = 확인 중.
        static readonly Dictionary<Texture,float> opaqueTex=new Dictionary<Texture,float>();
        static float OpaqueFraction(Texture t)
        {
            if(opaqueTex.TryGetValue(t,out float f))return f;
            opaqueTex[t]=-1f;occPending++;
            try
            {
                AsyncGPUReadback.Request(t,0,TextureFormat.RGBA32,req=>
                {
                    occPending--;
                    if(req.hasError){opaqueTex[t]=0f;return;}
                    var d=req.GetData<byte>();long n=0;
                    for(int i=3;i<d.Length;i+=4)if(d[i]==255)n++;
                    opaqueTex[t]=d.Length>0?(float)n*4/d.Length:0f;
                });
            }
            catch{opaqueTex[t]=0f;occPending--;}
            return -1f;
        }
        static void BuildOccluders()
        {
            occCandidates.Clear();
            var seen=new HashSet<Renderer>();
            foreach(var row in gpuCollapseBarriers)
            {
                var sr=row.R as SpriteRenderer;
                if(!sr || !seen.Add(sr) || sr.drawMode!=SpriteDrawMode.Simple || sr.maskInteraction!=SpriteMaskInteraction.None)continue;
                var m=sr.sharedMaterial;if(!m || !m.shader || sr.sharedMaterials.Length!=1 || m.passCount!=1)continue;
                string sh=m.shader.name;if(sh!="Sprites/Default" && sh!="Sprites/Tile")continue;
                if(m.HasProperty("_Stencil") || m.HasProperty("_StencilComp") || m.HasProperty("_BLENDMODES_BlendStencilComp"))continue;
                bool kw=false;foreach(var k in m.shaderKeywords){kw=true;break;}if(kw)continue;
                if(sr.GetComponentInParent<SortingGroup>())continue;
                var deco=sr.GetComponentInParent<scrVisualDecoration>();
                if(deco && (deco.isMask() || (int)DepthBlendMode(deco)!=0 || (deco.blendModeEffect && deco.blendModeEffect.enabled)))continue;
                occCandidates.Add(sr);
            }
            depthSpanFirst=new long[gpuCollapseSpans.Count];depthSpanLast=new long[gpuCollapseSpans.Count];
            for(int k=0;k<gpuCollapseSpans.Count;k++){depthSpanFirst[k]=LO(gpuCollapseSpans[k].First);depthSpanLast[k]=Math.Max(k>0?depthSpanLast[k-1]:long.MinValue,LO(gpuCollapseSpans[k].Last));}
            for(int k=1;k<depthSpanFirst.Length;k++)if(depthSpanFirst[k]<depthSpanFirst[k-1]){depthSpanFirst=null;break;}   // 정렬 가정이 깨지면 원래 렌더러 가리개를 쓰지 않는다
            if(!occShader && gpuLiveBundle)occShader=gpuLiveBundle.LoadAsset<Shader>("Assets/Shaders/GpuDecoOccluder.shader");
        }
        static readonly HarmonyLib.AccessTools.FieldRef<scrVisualDecoration,DecorationBlendMode> DepthBlendMode=
            HarmonyLib.AccessTools.FieldRefAccess<scrVisualDecoration,DecorationBlendMode>("blendMode");
        static bool[] depthSpanOff;
        static int skipOff,skipShader,skipDyn,skipBlend;
        static void BuildDepthRank()
        {
            depthRankDirty=false;depthRankSpans=gpuCollapseSpans.Count;depthRankCount=gpuCollapseAllCount;
            int n=Math.Max(1,gpuCollapseAllCount);
            if(depthRankCpu==null || depthRankCpu.Length!=n)depthRankCpu=new uint[n];
            Array.Clear(depthRankCpu,0,depthRankCpu.Length);
            // 순위 = 그 항목이 속한 (층,순서) 묶음의 첫 자리. 곡 중 순서 바뀜(동점 거리 보정·장벽)은 같은 묶음 안에서만 일어나므로
            // 묶음끼리만 가리고 묶음 안에서는 서로 가리지 않는다(같은 깊이 = LEqual 통과). 그래서 순서가 바뀌는 구간도 가리개로 쓴다.
            depthSpanOff=new bool[gpuCollapseSpans.Count];depthExcludedSpans=0;
            long prev=long.MinValue;int start=0;bucketLo.Clear();bucketStart.Clear();
            for(int k=0;k<gpuCollapseSpans.Count;k++)
            {
                var sp=gpuCollapseSpans[k];
                for(int e=0;e<sp.Items.Length;e++)
                {
                    int slot=sp.Base+e;if((uint)slot>=(uint)n)continue;
                    long lo=LO(CRow(sp.Items[e]).Key);
                    if(lo<prev){Array.Clear(depthRankCpu,0,depthRankCpu.Length);depthExcludedSpans=-1;Lg.I("[GPU 장식] 깊이 가림: 자리 순서가 (층,순서) 순이 아니라 순위를 끔");goto done;}
                    if(lo!=prev){prev=lo;start=slot;bucketLo.Add(lo);bucketStart.Add(slot);}
                    depthRankCpu[slot]=(uint)(start+1);
                }
            }
            done:
            if(depthRank==null || depthRank.count!=n){depthRank?.Release();depthRank=new ComputeBuffer(n,4);}
            depthRank.SetData(depthRankCpu);
            Shader.SetGlobalBuffer(DepthRankId,depthRank);
            Shader.SetGlobalFloat(DepthScaleId,0.49f/(n+1));
            BuildOccluders();
        }
        static string CountOpaque(){int a=0,b=0;foreach(var v in opaqueTex.Values){if(v>=OccMinOpaque)a++;if(v>=0)b++;}return a+"/"+b;}
        static long LO(SceneRenderOrder.Key k)=>((long)k.Layer<<32)+((long)k.Order+0x80000000L);

        internal static void DepthCullRelease()
        {
            Shader.SetGlobalFloat(DepthOnId,0f);
            if(depthHooked){Camera.onPreRender-=DepthPreRender;depthHooked=false;}
            if(depthCam && depthCb!=null)depthCam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha,depthCb);
            depthCam=null;depthCb?.Release();depthCb=null;
            depthRank?.Release();depthRank=null;depthRankCpu=null;depthSpanOff=null;
            occCandidates.Clear();depthSpanFirst=depthSpanLast=null;foreach(var om in occMats.Values)if(om)UnityEngine.Object.Destroy(om);occMats.Clear();occShader=null;
            depthRankSpans=depthRankCount=-1;depthRankDirty=true;depthPass=-1;depthDrawn=0;depthLastFrame=-1;
        }
    }
}
#endif
