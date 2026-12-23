#if AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    internal static partial class DecoBake
    {
        static bool gpuImageCandidate,gpuImageOwn=true,gpuImageUploadFault,gpuImageMatrix,gpuImageRefreshPose;
        static bool[] gpuImageEligible=Array.Empty<bool>(),gpuImageAffected=Array.Empty<bool>();
        static readonly GpuDecoImageWakeQueue gpuImageWake=new GpuDecoImageWakeQueue();
        static HashSet<int> gpuImagePending=>gpuImageWake.Pending;
        static HashSet<int> gpuImageAlphaWatch=>gpuImageWake.Watching;
        // Read the existing event queue before FlushDirty consumes it. No patch
        // or mutation of the concurrently owned GpuDecoExport.cs is needed.
        static readonly AccessTools.FieldRef<GpuLiveSlice,List<int>> gpuImageAlphaEvents=
            AccessTools.FieldRefAccess<GpuLiveSlice,List<int>>("pendingAlpha");
        static readonly List<int> gpuImagePendingScratch=new List<int>();
        static readonly Dictionary<int,HashSet<int>> gpuImagePlannedTargets=new Dictionary<int,HashSet<int>>();
        static readonly MaterialPropertyBlock gpuImageBlock=new MaterialPropertyBlock();
        static Dictionary<int,Vector4> gpuImageCollapseAddresses;
        static Dictionary<int,Texture2D> gpuImageCollapseRegisteredTextures;
        const double GpuImageCollapseStart=257.5,GpuImageCollapseEnd=270.25;
        static bool[] gpuImageCollapseVariants;
        static ComputeBuffer gpuImageCollapseAddressOwner;
        static readonly Vector4[] gpuImageCollapseTextureUpload=new Vector4[2];
        static bool GpuImageCollapseUvInUnitRange(float[] uv)
        {
            if(uv==null||uv.Length!=8)return false;
            foreach(float value in uv)
                if(!(value>=-1e-4f&&value<=1f+1e-4f))return false;
            return true;
        }
        static void RequireGpuImageCollapseSampling(int item,Texture2D texture)
        {
            RequireLive(texture.mipmapCount==1,"image collapse changed mips");
            // UpdateImageGeometry has just stored this variant's four UV pairs
            // in Data.Items. Inspect those exact uploaded values without another
            // sprite getter/allocation or mutating the shared texture's wrap.
            var uv=gpuLiveSlices[0].Data.Items[item].UV;
            bool valid=GpuImageCollapseUvInUnitRange(uv);
            if(!valid)GpuLog("GPUIMG_DIAG mode=collapse_uv_rejected item="+item
                +" texture_id="+texture.GetInstanceID()+" reason=image_uv_outside_unit_range performance=False");
            RequireLive(valid,"image_uv_outside_unit_range");
        }
        // Hooks for PrepareDrawCollapse's owner. Register before allocating
        // arrays, then retain the addresses AFTER allocating the texture buffer.
        static void RegisterGpuImageCollapseVariants(Dictionary<int,Texture2D> textures)
        {
            gpuImageCollapseRegisteredTextures=null;
            gpuImageCollapseVariants=null;
            var selected=CollectGpuImageCollapseVariants(textures,gpuLiveOwnedIndices);
            if(selected==null)return;
            gpuImageCollapseVariants=selected;
            gpuImageCollapseRegisteredTextures=textures;
            PrepareGpuTrimBounds(textures);
#if DEV || AUTOTEST
            int retained=0,skipped=0;
            for(int i=0;i<selected.Length;i++)
            {
                if(gpuImageVariants[i].Status!=GpuDecoImageVariant.Kind.ReadyQuad)continue;
                if(selected[i])retained++;else skipped++;
            }
            GpuLog("GPUIMG_DIAG mode=collapsewindow start="+GpuImageCollapseStart.ToString("R",Inv)
                +" end="+GpuImageCollapseEnd.ToString("R",Inv)+" owned="+gpuLiveOwnedIndices.Length
                +" selected_quad_variants="+retained+" skipped_quad_variants="+skipped
                +" registered="+textures.Count+" initial_physical_textures_retained=True performance=False");
#endif
        }

        static bool[] CollectGpuImageCollapseVariants(Dictionary<int,Texture2D> textures,int[] owners)
        {
            if(!gpuImageCandidate||!gpuImageOwn||gpuImageVariants==null)return null;
            RequireLive(gpuImageTimeline!=null&&gpuImageTimeline.SelectorCount==gpuImageVariants.Length,
                "image collapse timeline missing");
            var selected=gpuImageTimeline.SelectWindowVariants(GpuDecoPlayer.Product ? double.MinValue : GpuImageCollapseStart,
                GpuDecoPlayer.Product ? double.MaxValue : GpuImageCollapseEnd,owners);
            for(int i=0;i<gpuImageVariants.Length;i++)
            {
                var v=gpuImageVariants[i];
                if(!selected[i]||v.Status!=GpuDecoImageVariant.Kind.ReadyQuad)continue;
                var sprite=v.Source?.sprite;var t=sprite?sprite.texture:null;
                RequireLive(t&&t.mipmapCount==1,"image collapse variant texture/mips unsupported");
                textures[t.GetInstanceID()]=t;
            }
            return selected;
        }

        static bool PrecheckGpuImageCollapseCoverage(Dictionary<int,Texture2D> textures,bool[] variants,
            CollapseTexturePlan plan,string stage)
        {
            if(variants==null)return true;
            var directIds=new HashSet<int>(plan.Direct.Select(t=>t.GetInstanceID()));
            var planned=new HashSet<int>(directIds);
            planned.UnionWith(plan.Small.Select(t=>t.GetInstanceID()));
            foreach(var group in plan.Exact)planned.UnionWith(group.Select(t=>t.GetInstanceID()));
            int missing=0,directRequired=0,variantMissing=0;
            foreach(var pair in textures)
            {
                bool has=planned.Contains(pair.Key);
                if(has?directIds.Contains(pair.Key):CollapseSize(pair.Value)==0)directRequired++;
                if(!has)missing++;
            }
            for(int i=0;i<gpuImageVariants.Length;i++)
                if(variants[i]&&gpuImageVariants[i].Status==GpuDecoImageVariant.Kind.ReadyQuad
                    &&!planned.Contains(gpuImageVariants[i].TextureId))variantMissing++;
            bool valid=missing==0&&variantMissing==0&&directRequired<=DrawCollapsePolicy.GlobalDirectLimit;
            GpuLog("GPUIMG_DIAG mode="+stage+" registered="+textures.Count+" planned="+planned.Count
                +" missing="+missing+" direct_required="+directRequired+" direct_limit="+DrawCollapsePolicy.GlobalDirectLimit
                +" variant_entries_missing="+variantMissing+" valid="+valid+" "+plan.BudgetLog+" performance=False");
            return valid;
        }

        const string ImageCoverageFailure="image collapse texture coverage incomplete; inspect GPUIMG_DIAG and change texture-bank preparation before retry";
#if AUTOTEST
        internal static bool LoadBGpuCoverageShadow;
#endif
        static void PreflightPlayerImageCoverage(List<GpuLiveRow> rows)
        {
            if(!GpuDecoPlayer.Product||!Main.Config.LoadBEarlyGpuCheck||!ImagePrefetch.FitActive
                ||!ADOBase.customLevel||!string.Equals(ADOBase.customLevel.levelPath,VramGuard.Level,StringComparison.OrdinalIgnoreCase)
                ||!gpuImageCandidate||!gpuImageOwn||gpuImageVariants==null||SystemInfo.maxTextureArraySlices<=0)return;
            var textures=new Dictionary<int,Texture2D>();
            var usage=new Dictionary<int,int>();
            var owners=new List<int>();
            foreach(var row in rows)
            {
                if(row.Item<0)continue;
                var sr=row.R as SpriteRenderer;
                var sprite=sr?sr.sprite:null;
                var t=sprite?sprite.texture:null;
                // The full validator handles unexpected renderer or texture state.
                if(!t||t.mipmapCount!=1)return;
                int id=t.GetInstanceID();
                textures[id]=t;
                usage.TryGetValue(id,out int count);
                usage[id]=count+1;
                owners.Add(row.Item);
            }
            bool valid;
            try
            {
                var variants=CollectGpuImageCollapseVariants(textures,owners.ToArray());
                long budget=CollapseVramBudget(out var why);
                var plan=PlanCollapseTextures(textures,usage,budget,why);
                valid=PrecheckGpuImageCollapseCoverage(textures,variants,plan,"collapsecoverage_early");
            }
            catch { return; } // Let the original validator diagnose unexpected texture state.
#if AUTOTEST
            if (LoadBGpuCoverageShadow) return;
#endif
            RequireLive(valid,ImageCoverageFailure);
            SendTrimAhead(textures);
        }

        static void RememberGpuImageCollapseAddresses(Dictionary<int,Vector4> addresses)
        {
            gpuImageCollapseAddresses=null;gpuImageCollapseAddressOwner=null;
            if(gpuImageCandidate&&gpuImageOwn)
            {
                RequireLive(gpuImageCollapseRegisteredTextures!=null&&gpuImageCollapseVariants!=null,"image collapse texture registry missing");
                int missing=0,missingDirect=0,missingArray=0,directRequired=0,variantMissing=0;
                foreach(var pair in gpuImageCollapseRegisteredTextures)
                {
                    var t=pair.Value;
                    bool hasAddress=addresses.TryGetValue(pair.Key,out var address);
                    bool direct=hasAddress?address.x>=DrawCollapsePolicy.ArrayBindings:CollapseSize(t)==0;
                    if(direct)directRequired++;
                    if(hasAddress)continue;
                    missing++;if(direct)missingDirect++;else missingArray++;
                    if(missing<=8)GpuLog("GPUIMG_DIAG mode=collapsecoverage_missing texture_id="+pair.Key
                        +" width="+t.width+" height="+t.height+" format="+t.graphicsFormat+" tier="+CollapseSize(t));
                }
                for(int i=0;i<gpuImageVariants.Length;i++)
                    if(gpuImageCollapseVariants[i]&&gpuImageVariants[i].Status==GpuDecoImageVariant.Kind.ReadyQuad
                        &&!addresses.ContainsKey(gpuImageVariants[i].TextureId))variantMissing++;
                bool valid=missing==0&&variantMissing==0&&directRequired<=DrawCollapsePolicy.GlobalDirectLimit
                    &&gpuCollapseArrays.Count<=DrawCollapsePolicy.ArrayBindings;
                GpuLog("GPUIMG_DIAG mode=collapsecoverage registered="+gpuImageCollapseRegisteredTextures.Count
                    +" addressed="+addresses.Count+" missing="+missing+" missing_direct="+missingDirect+" missing_array="+missingArray
                    +" direct_required="+directRequired+" direct_limit="+DrawCollapsePolicy.GlobalDirectLimit
                    +" arrays_used="+gpuCollapseArrays.Count+" array_limit="+DrawCollapsePolicy.ArrayBindings
                    +" variant_entries_missing="+variantMissing+" valid="+valid+" start="+GpuImageCollapseStart.ToString("R",Inv)
                    +" end="+GpuImageCollapseEnd.ToString("R",Inv)+" stage=prepare performance=False");
                if(!valid)
                    foreach(var group in gpuImageCollapseRegisteredTextures.Values.GroupBy(t=>t.width+"x"+t.height+"/"+t.graphicsFormat+"/tier="+CollapseSize(t)))
                        GpuLog("GPUIMG_DIAG mode=collapsecoverage_group size_format="+group.Key+" textures="+group.Count()
                            +" addressed="+group.Count(t=>addresses.ContainsKey(t.GetInstanceID()))+" performance=False");
                if(!valid)GpuLog("IMAGEOWN=FAIL fps_before=NA fps_after=NA gain_pct=NA pixel_max=NA reason=COLLAPSE_TEXTURE_COVERAGE");
                // Fail before StartGpuLive detaches any CPU records. Do not hide
                // overflow by skipping updates or relaxing the fallback gate.
                RequireLive(valid,"image collapse texture coverage incomplete; inspect GPUIMG_DIAG and change texture-bank preparation before retry");
            }
            gpuImageCollapseAddresses=addresses;gpuImageCollapseAddressOwner=gpuCollapseTexture;
        }
        static readonly float[] gpuImageFields=new float[16];
        static readonly AccessTools.FieldRef<scrVisualDecoration,Vector2> gpuImageOriginalSize=
            AccessTools.FieldRefAccess<scrVisualDecoration,Vector2>("<spriteUnscaledSize>k__BackingField");
        static long gpuImageSetters,gpuImageUploads,gpuImageFlushes,gpuImageRestores,gpuImagePoseUpdates,gpuImageAlphaChecks,gpuImageAlphaDirty;
        static bool ImageOnlyEvent(ffxMoveDecorationsPlus f)=>gpuImageCandidate&&f.imageFilenameUsed&&!f.originalSizeUsed&&!f.smoothingUsed&&!f.cropPivotOffsetUsed;
        static void ClearGpuImagePlaybackMap()
        {
#if AUTOTEST
            StopGpuImageVertexDiagnostic(false);
#endif
            gpuImageRefreshPose=false;gpuImageChecked=null;gpuImageCheckedFx=null;
            gpuImageCollapseAddresses=null;gpuImageCollapseAddressOwner=null;gpuImageCollapseRegisteredTextures=null;gpuImageCollapseVariants=null;
            gpuImageEligible=Array.Empty<bool>();gpuImageAffected=Array.Empty<bool>();gpuImageWake.Clear();gpuImagePendingScratch.Clear();gpuImagePlannedTargets.Clear();
        }
        static void PrepareGpuImageAdmission()
        {
            gpuImageWake.Clear();gpuImageEligible=Array.Empty<bool>();
            if(!gpuImageCandidate)return;
            RequireLive(gpuScope.WholeSong&&GpuDecoNativeBatch.Enabled&&!GpuDecoNativeBatch.StaticCombine&&GpuDecoCopy.Enabled,
                "image playback requires song scope and independent native copy");
            RequireLive(gpuImageTimeline!=null&&gpuImageVariants!=null&&gpuImageTimeline.RepeatedSources==0&&!gpuImageShadow,"compile unique image variants before GPU preparation");
            gpuImageEligible=new bool[baselineObjects.Length];var affected=gpuImageAffected=new bool[baselineObjects.Length];var bad=new bool[baselineObjects.Length];
            gpuImageSourceMap.Clear();gpuImagePlannedTargets.Clear();
            for(int e=0;e<gpuImageTimeline.EventCount;e++)
            {
                var ev=gpuImageTimeline.Event(e);var targets=gpuImageTimeline.Targets(e);
                gpuImageSourceMap.Add(ev.Source,e);gpuImagePlannedTargets.Add(ev.Source,new HashSet<int>(targets.ToArray()));
                var v=gpuImageVariants[ev.Selector];
                foreach(int index in targets)
                {
                    affected[index]=true;
                    var d=baselineObjects[index] as scrVisualDecoration;
                    if(ev.VisualFlags!=1||(v.Status!=GpuDecoImageVariant.Kind.ReadyQuad && v.Status!=GpuDecoImageVariant.Kind.Missing)||!d||!d.spriteRenderer||!d.spriteRenderer.sprite
                        ||gpuImageOriginalSize(d)==Vector2.zero||d.hitbox!=0||LazySprite.GpuPeekPending(d,out _)) {bad[index]=true;continue;}
                    if(v.Status==GpuDecoImageVariant.Kind.Missing)continue;
                    var tri=d.spriteRenderer.sprite.triangles;
                    if(tri.Length!=v.Triangles.Length||!tri.SequenceEqual(v.Triangles))bad[index]=true;
                }
            }
            for(int i=0;i<affected.Length;i++)gpuImageEligible[i]=affected[i]&&!bad[i];
            gpuImageWake.Reserve(gpuImageEligible.Count(x=>x));
            gpuImagePendingScratch.Capacity=Math.Max(gpuImagePendingScratch.Capacity,baselineObjects.Length);
            GpuLog("image_admission affected="+affected.Count(x=>x)+" eligible="+gpuImageEligible.Count(x=>x)+" excluded="+bad.Count(x=>x)+" null_argument_policy=CPU");
        }
        static bool GpuImageAdmit(int index)=>!gpuImageCandidate||!gpuImageAffected[index]||gpuImageEligible[index];
        static bool GpuImageActor(int index)=>(uint)index<(uint)gpuImageEligible.Length&&gpuImageEligible[index];
        static void PreflightGpuImageTarget(ffxMoveDecorationsPlus fx,scrDecoration d,int master)
        {
            if(!fx.imageFilenameUsed)return;
            // 효과마다 같은 확인(사건·이미지)은 한 번만. 대상마다 다른 것은 "이 장식이 준비 때 정한 대상인가" 뿐이다.
            // Arche 258.0초(이미지 바꾸기 효과 하나에 장식 수천 개)에서 대상마다 1.2ms 를 다시 확인했다.
            if(gpuImageChecked!=null&&ReferenceEquals(gpuImageCheckedFx,fx)&&gpuImageCheckedRun==FastMove.Effects)
            {
                int target=gpuLiveOwnedIndices[master];
                RequireLive(GpuImageActor(target)&&gpuImageChecked.Contains(target),"unprepared GPU image target");
                return;
            }
            gpuImageChecked=null;
            RequireLive(gpuImageCandidate&&gpuImageOwn&&ImageOnlyEvent(fx)&&GpuImageActor(gpuLiveOwnedIndices[master]),"unprepared GPU image target");
            RequireLive(gpuImageSourceMap.TryGetValue(fx.GetInstanceID(),out int slot)
                &&gpuImageTimeline.HeaderMatches(slot,FastMove.GpuImageSelector(fx),1)
                &&gpuImagePlannedTargets[fx.GetInstanceID()].Contains(gpuLiveOwnedIndices[master]),"image event changed after preparation");
            var v=gpuImageVariants[gpuImageTimeline.Event(slot).Selector];
            if(v.Status==GpuDecoImageVariant.Kind.Missing)
            {
                RequireLive(GpuDecoImageVariant.Capture(FastMove.GpuImageSelector(fx)).Status==GpuDecoImageVariant.Kind.Missing,
                    "missing image became available after preparation");
                RememberGpuImageCheck(fx,true);
                return;
            }
            RequireLive(FastMove.TryGpuImageSprite(FastMove.GpuImageSelector(fx),out var source)&&ReferenceEquals(source,v.Source)
                &&source!=null&&source.sprite&&source.sprite.GetInstanceID()==v.SpriteId&&source.sprite.texture&&source.sprite.texture.GetInstanceID()==v.TextureId,
                "image asset changed after preparation");
            RememberGpuImageCheck(fx,false);
        }
        static HashSet<int> gpuImageChecked;static ffxMoveDecorationsPlus gpuImageCheckedFx;static long gpuImageCheckedRun;static bool gpuImageCheckedMissing;
        internal static long GpuImageQuick;internal static bool GpuImageLean=true;
#if AUTOTEST
        internal static readonly long[] GpuImageWhy=new long[12];   // 대상, 투명, 이미 미룸, 투명한데 못 미룬 이유 1~6(InvisibleSkip.SpriteLazyWhy)
        internal static bool GpuImageVerify;internal static long GpuImageChecks,GpuImageBad;
#endif
        static void RememberGpuImageCheck(ffxMoveDecorationsPlus fx,bool missing)
        {
            if(!GpuImageLean)return;
            gpuImageChecked=gpuImagePlannedTargets[fx.GetInstanceID()];gpuImageCheckedFx=fx;gpuImageCheckedRun=FastMove.Effects;gpuImageCheckedMissing=missing;
        }
        // 투명한 채로 이미지 바꾸기를 이미 미뤄 둔 장식: 미뤄 둔 이미지만 새것으로 바꾼다. 원래 길은 값 16개를 계산해 장식에 넣고 색·보임을 다시 맞춘 뒤
        // 똑같이 미룬다. 그 값들은 미룬 이미지를 넣기 바로 전(GpuImageSpriteWillFlush, FlushGpuImagesBeforeVisible)에 다시 맞춘다.
        static bool DeferGpuImageAgain(ffxMoveDecorationsPlus fx,scrVisualDecoration d,int master)
        {
            if(gpuImageChecked==null||!ReferenceEquals(gpuImageCheckedFx,fx)||gpuImageCheckedRun!=FastMove.Effects)return false;
#if AUTOTEST
            GpuImageWhy[0]++;bool z=EvalMasterSlotCurrent(master*16+10)*EvalMasterSlotCurrent(master*16+11)<=0f;if(z)GpuImageWhy[1]++;if(LazySprite.Has(d))GpuImageWhy[2]++;if(z&&!LazySprite.CanDefer(d))GpuImageWhy[2+InvisibleSkip.SpriteLazyWhy(d)]++;
#endif
            if(!(EvalMasterSlotCurrent(master*16+10)*EvalMasterSlotCurrent(master*16+11)<=0f)||!FastMove.DeferGpuImage(fx,d))return false;
            g1ImageExpectedEmpty[master]=gpuImageCheckedMissing;gpuImageSetters++;gpuImageWake.Defer(master);GpuImageQuick++;
#if AUTOTEST
            // 원래 길: 값을 맞추고(Sync) 미룰 수 있으면 미룬다. 맞춘 뒤에도 미룰 수 있어야 같은 결과다
            if(GpuImageVerify){SyncGpuImageFields(master,d);GpuImageChecks++;if(!LazySprite.CanDefer(d)||!LazySprite.GpuPeekPending(d,out var want)||!ReferenceEquals(want,FastMove.EffectSprite(fx))||!gpuImagePending.Contains(master))GpuImageBad++;}
#endif
            return true;
        }
        static void SyncGpuImageFields(int master,scrVisualDecoration d)
        {
            for(int c=0;c<16;c++)
            {
                gpuImageFields[c]=EvalMasterSlotCurrent(master*16+c);
                RequireLive(DecoBakeCore.Finite(gpuImageFields[c]),"nonfinite image logical state");
            }
            DecoAnim.CopyGpuImageFields(d,gpuImageFields);
            InvisibleSkip.SyncGpuImageColor(d,new Color(gpuImageFields[7],gpuImageFields[8],gpuImageFields[9],gpuImageFields[10]*gpuImageFields[11]));
        }
        static GpuDecoData.Item CaptureGpuImageItem(scrVisualDecoration d,GpuDecoImageVariant v)=>CaptureGpuImageItem(d,v,out _);
        static GpuDecoData.Item CaptureGpuImageItem(scrVisualDecoration d,GpuDecoImageVariant v,out LiveDecoGeometry g)
        {
            var r=d.spriteRenderer;
            g=LiveDecoGeometry.Capture(d.pivotTrans,d.childTransform,r.transform,v.Vertices,r.flipX,r.flipY);
            RequireLive(g!=null,"image fixture unsupported child chain");
            var ts=d.scaleMultiplier*d.textureScaleMultiplier;var c=d.color;var px=d.parallax.multiplier;
            var item=new GpuDecoData.Item
            {
                Id=d.GetInstanceID(),TextureId=v.TextureId,
                Flags=(d.lockScale?1:0)|(d.lockRotation?2:0)|(d.parallax.dontAlterX?4:0)|(d.parallax.dontAlterY?8:0)|(r.flipX?16:0)|(r.flipY?32:0),
                Constants=new[]{ts.x,ts.y,d.textureScaleMultiplier.x,d.textureScaleMultiplier.y,d.startRot,d.croppedPivotOffset.x,d.croppedPivotOffset.y,d.pivotTrans.position.z},
                Initial=new[]{d.pivotPosVec.x,d.pivotPosVec.y,d.pivotOffsetVec.x,d.pivotOffsetVec.y,d.rotAngle,d.scaleVec.x,d.scaleVec.y,c.r,c.g,c.b,c.a,d.opacity,px.x,px.y,d.parallaxOffset.x,d.parallaxOffset.y},
                Triangles=v.Triangles.Select(x=>(int)x).ToArray()
            };
            for(int ch=0;ch<16;ch++)item.Tracks[ch]=Array.Empty<DecoBakeCore.Segment>();
            for(int n=0;n<4;n++)
            {
                PutVec(item.Shape,n*3,g.Shape[n]);item.UV[n*2]=v.UV[n].x;item.UV[n*2+1]=v.UV[n].y;
            }
            var origin=g.Offset(Vector2.zero);PutVec(item.OffsetBasis,0,origin);
            PutVec(item.OffsetBasis,3,g.Offset(Vector2.right)-origin);PutVec(item.OffsetBasis,6,g.Offset(Vector2.up)-origin);
            return item;
        }
        static void RefreshGpuImageGeometry(int master,scrVisualDecoration d)
        {
            if(!d.spriteRenderer.sprite)
            {
                // 혼합 모드 장식은 활성화 순간 이미지가 비어 있을 수 있다(원래도 그리지 않음): 빈 칸으로 맡는다
                if(!g1ImageExpectedEmpty[master] && DrawCollapsePolicy.BlendModes && GpuDecoBlend.Id(d)>0)g1ImageExpectedEmpty[master]=true;
                RequireLive(g1ImageExpectedEmpty[master],"unexpected missing GPU image sprite: "+d.name+" master="+master+" blend="+GpuDecoBlend.Id(d)+" renderer="+(d.spriteRenderer?d.spriteRenderer.enabled.ToString():"null"));
                g1ImageEmpty[master]=true;RefreshG1Draw(master);return;
            }
            // Explicit diagnostic A only; no per-frame Transform writes.
            // The logical fields must already be current before this call.
            if(gpuImageRefreshPose){d.UpdatePosition();gpuImagePoseUpdates++;}
            var source=d.spriteRenderer;
            RequireLive(source&&source.sprite&&source.sprite.texture&&!source.sprite.associatedAlphaSplitTexture,"GPU image missing physical sprite");
            var variant=GpuDecoImageVariant.CaptureSprite(source.sprite);
            RequireLive(variant.Status==GpuDecoImageVariant.Kind.ReadyQuad,"GPU image no longer a quad");
            variant=TightVariant(variant,source.sprite.texture);
            var next=CaptureGpuImageItem(d,variant,out var geometry);
            for(int s=0;s<gpuLiveSlices.Count;s++)
            {
                var slice=gpuLiveSlices[s];int item=gpuLiveMasterToSliceItem[master][s];
                if(item<0)continue;
                RequireLive(slice.Independent&&slice.Gpu!=null&&slice.Gpu.HasNativeLiveKernel&&slice.Renderers.Count==slice.Data.Items.Length,"GPU image renderer mapping");
                var prior=slice.Data.Items[item];var renderer=slice.Renderers[item];
                // 독립 렌더러를 만들지 않은 항목은 준비 때 적어 둔 재질·순서와 비교한다
                var spare=renderer||slice.SpareRows==null?null:slice.SpareRows[item];
                var prepared=renderer?renderer.sharedMaterial:spare?.M;
                int preparedLayer=renderer?renderer.sortingLayerID:spare!=null?slice.SpareLayer[item]:0,preparedOrder=renderer?renderer.sortingOrder:spare!=null?slice.SpareOrder[item]:0;
                RequireLive((renderer||spare!=null)&&source.sharedMaterial&&prepared
                    &&(source.sharedMaterial.shader==prepared.shader || prior.BlendMode>0 || GpuDecoBlend.ShaderFits(source.sharedMaterial.shader,prior.BlendMode))
                    &&source.sharedMaterial.renderQueue==prepared.renderQueue
                    &&source.sortingLayerID==preparedLayer&&source.sortingOrder==preparedOrder,"GPU image material/order changed");
                next.Index=prior.Index;next.Id=prior.Id;next.MaterialId=source.sharedMaterial.GetInstanceID();
                next.Flags|=prior.Flags&(128|256);   // 화면 고정(시차 clampToScreen / CameraAspect) 표시는 이미지가 바뀌어도 그대로
                next.RepeatX=prior.RepeatX;next.RepeatY=prior.RepeatY;next.BlendMode=prior.BlendMode;
                next.Initial=prior.Initial;next.Tracks=prior.Tracks;next.Anchors=prior.Anchors;
                if(gpuImageMatrix)
                {
                    RequireLive(slice.Gpu.HasImageGeometry&&geometry.SupportsImageMatrix,"image matrix chain unsupported");
                    slice.Gpu.UpdateImageMatrix(item,geometry.ImageMatrix,variant.Vertices,source.flipX,source.flipY);
                    next.Flags|=64;
                }
                slice.Gpu.UpdateImageGeometry(item,next);
                UpdateDrawCollapseTextureSlot(item,source.sprite.texture,source.sharedMaterial);
                if(gpuImageUploadFault){gpuImageUploadFault=false;throw new InvalidOperationException("injected_image_upload");}
                if(spare!=null){spare.M=source.sharedMaterial;gpuImageUploads++;continue;}
                renderer.sharedMaterial=source.sharedMaterial;
                gpuImageBlock.Clear();renderer.GetPropertyBlock(gpuImageBlock,0);
                gpuImageBlock.SetTexture(Shader.PropertyToID("_MainTex"),source.sprite.texture);
                gpuImageBlock.SetColor(Shader.PropertyToID("_RendererColor"),Color.white);
                gpuImageBlock.SetVector(Shader.PropertyToID("_Flip"),Vector4.one);
                renderer.SetPropertyBlock(gpuImageBlock,0);
                gpuImageUploads++;
            }
            g1ImageEmpty[master]=false;RefreshG1Draw(master);
        }
        static void CaptureGpuImageActivation()
        {
#if AUTOTEST
            StopGpuImageVertexDiagnostic(false);
#endif
            gpuImageChecked=null;gpuImageWake.Clear();gpuImageSetters=gpuImageUploads=gpuImageFlushes=gpuImageRestores=gpuImagePoseUpdates=gpuImageAlphaChecks=gpuImageAlphaDirty=0;
            if(!gpuImageCandidate||!gpuImageOwn)return;
            for(int m=0;m<gpuLiveOwnedIndices.Length;m++)
            {
                if(GpuCpuFallback(m)||!GpuImageActor(gpuLiveOwnedIndices[m]))continue;
                var d=baselineObjects[gpuLiveOwnedIndices[m]] as scrVisualDecoration;
                RefreshGpuImageGeometry(m,d);
                if(LazySprite.GpuPeekPending(d,out _))gpuImageWake.Defer(m);
            }
            GpuLog("GPUIMG_DIAG stage=activation refreshpose="+gpuImageRefreshPose+" pose_updates="+gpuImagePoseUpdates+" pixel_max=NA performance=False");
        }
        // Called only AFTER the scalar target was committed. Never rerun that
        // target's scalar effect if the separate image upload fails.
        internal static void RunGpuImageEffect(ffxMoveDecorationsPlus fx,scrDecoration decoration)
        {
            if(!gpuImageCandidate||!gpuLiveActive||!fx.imageFilenameUsed||!gpuLiveMasterByDeco.TryGetValue(decoration,out int master)||GpuCpuFallback(master))return;
            var d=(scrVisualDecoration)decoration;int stage=0;
            if(GpuImageLean&&DeferGpuImageAgain(fx,d,master))return;
            try
            {
                SyncGpuImageFields(master,d);
                g1ImageExpectedEmpty[master]=gpuImageVariants[gpuImageTimeline.Event(gpuImageSourceMap[fx.GetInstanceID()]).Selector].Status==GpuDecoImageVariant.Kind.Missing;
                stage=1;FastMove.RunGpuImageBlock(fx,d);gpuImageSetters++;stage=2;
                if(!gpuLiveActive)return;
                if(LazySprite.GpuPeekPending(d,out _))gpuImageWake.Defer(master);
                else {gpuImageWake.Remove(master);RefreshGpuImageGeometry(master,d);}
            }
            catch(Exception ex)
            {
                gpuImageRestores++;RecoverGpuLive("image_stage"+stage+":"+ex.GetType().Name,false);
                if(stage==0){FastMove.RunGpuImageBlock(fx,d);gpuImageSetters++;}
                else if(stage==1)throw; // Original setter failed: do not invoke it twice.
            }
            finally {if(gpuLiveActive&&d.spriteRenderer)d.spriteRenderer.forceRenderingOff=true;}
        }
        internal static void GpuImageSpriteFlushed(scrVisualDecoration d)
        {
            if(!gpuImageCandidate||!gpuLiveActive||!gpuLiveMasterByDeco.TryGetValue(d,out int master)||GpuCpuFallback(master)||!GpuImageActor(gpuLiveOwnedIndices[master]))return;
            try {gpuImageWake.Remove(master);RefreshGpuImageGeometry(master,d);gpuImageFlushes++;}
            catch(Exception ex){gpuImageRestores++;RecoverGpuLive("image_flush:"+ex.GetType().Name,false);throw;}
        }
        internal static void GpuImageSpriteWillFlush(scrVisualDecoration d)
        {
            if(!gpuImageCandidate||!gpuLiveActive||!gpuLiveMasterByDeco.TryGetValue(d,out int master)
                ||GpuCpuFallback(master)||!GpuImageActor(gpuLiveOwnedIndices[master]))return;
            try {SyncGpuImageFields(master,d);}
            catch(Exception ex)
            {
                gpuImageRestores++;RecoverGpuLive("image_preflush:"+ex.GetType().Name,false);
                // LazySprite removed this pending entry already. Continue with
                // its original setter exactly once, now under CPU ownership.
            }
        }
        static void FlushGpuImagesBeforeVisible()
        {
#if AUTOTEST
            long q0=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            if(!gpuImageCandidate||gpuImagePending.Count==0)return;
            foreach(var slice in gpuLiveSlices)
            {
#if AUTOTEST
                PhAlphaItems+=gpuImageAlphaEvents(slice).Count;PhSlices++;
#endif
                foreach(int item in gpuImageAlphaEvents(slice))
                {
                    int master=slice.MasterItems[item];
                    if(gpuImageWake.AlphaDirty(master))gpuImageAlphaDirty++;
                }
            }
            // A dirty start may still have alpha=0. Keep ONLY pending images
            // with animated alpha until they become visible or static. Looking
            // only at MarkDirty would miss the following frame's 0 -> positive.
#if AUTOTEST
            PhQ1+=System.Diagnostics.Stopwatch.GetTimestamp()-q0;
#endif
            gpuImageWake.Snapshot(gpuImagePendingScratch);
            foreach(int master in gpuImagePendingScratch)
            {
                if(!gpuLiveActive)break;
                if(GpuCpuFallback(master)||!gpuImagePending.Contains(master)){gpuImageAlphaWatch.Remove(master);continue;}
                var d=baselineObjects[gpuLiveOwnedIndices[master]] as scrVisualDecoration;
                if(!LazySprite.GpuPeekPending(d,out _)){gpuImageWake.Remove(master);continue;}
                gpuImageAlphaChecks++;
                float alpha=EvalMasterSlotCurrent(master*16+10)*EvalMasterSlotCurrent(master*16+11);
                bool animated=gpuMasterChannels[master*16+10].sourceIndex>=0||gpuMasterChannels[master*16+11].sourceIndex>=0;
                if(gpuImageWake.ShouldFlush(master,alpha,animated))
                {
                    SyncGpuImageFields(master,d);
                    if(LazySprite.GpuPeekPending(d,out _))LazySprite.Flush(d);
                }
            }
        }
#if AUTOTEST
        static void AuditGpuImagePixels()
        {
            RequireLive(gpuLiveActive&&FrameCompare.Paused&&gpuImageCandidate,"image audit requires paused active GPU");
            int visible=0,poseBad=0,colorBad=0,uvBad=0,materialBad=0,raw=0;float maxWorld=0,maxDegrees=0;
            var examples=new List<string>();
            for(int s=0;s<gpuLiveSlices.Count;s++)
            {
                var slice=gpuLiveSlices[s];var points=slice.Gpu.ReadImageVertices();
                for(int i=0;i<slice.MasterItems.Length;i++)
                {
                    int master=slice.MasterItems[i];if(GpuCpuFallback(master)||!GpuImageActor(gpuLiveOwnedIndices[master]))continue;
                    var d=(scrVisualDecoration)baselineObjects[gpuLiveOwnedIndices[master]];var r=d.spriteRenderer;
                    if(r.color.a<=0)continue;visible++;raw++;
                    var corners=r.sprite.vertices;var uv=r.sprite.uv;float error=0;
                    bool col=false,tex=false;
                    for(int k=0;k<4;k++)
                    {
                        var local=corners[k];if(r.flipX)local.x=-local.x;if(r.flipY)local.y=-local.y;
                        var expected=r.transform.TransformPoint(local);var point=points[i*4+k];
                        error=Mathf.Max(error,Vector3.Distance(expected,point.position));
                        if(!GpuDecoGpu.DrawColor(point.color).Equals(GpuDecoGpu.DrawColor(r.color)))col=true;
                        if(!point.uv.Equals(uv[k]))tex=true;
                    }
                    if(col)colorBad++;if(tex)uvBad++;
                    if(error>1e-5f){poseBad++;if(examples.Count<8)examples.Add(gpuLiveOwnedIndices[master]+":"+error.ToString("R",Inv)+":"+d.rotAngle.ToString("R",Inv));}
                    maxWorld=Mathf.Max(maxWorld,error);maxDegrees=Mathf.Max(maxDegrees,Mathf.Abs(d.rotAngle));
                    if(!slice.Renderers[i])continue;   // 독립 렌더러를 만들지 않은 항목
                    gpuImageBlock.Clear();slice.Renderers[i].GetPropertyBlock(gpuImageBlock,0);
                    if(gpuImageBlock.GetTexture(Shader.PropertyToID("_MainTex"))!=r.sprite.texture||slice.Renderers[i].sharedMaterial!=r.sharedMaterial)materialBad++;
                }
            }
            GpuLog("image_audit visible="+visible+" pose_error_gt_1e5="+poseBad+" max_world_error="+maxWorld.ToString("R",Inv)
                +" color8_mismatch="+colorBad+" UV_mismatch="+uvBad+" material_texture_mismatch="+materialBad+" max_abs_degrees="+maxDegrees.ToString("R",Inv)
                +" examples_index_error_degrees="+string.Join(",",examples)+" scope=boundary_CPU_transform_not_live_reference performance=False");
        }
        static void LogGpuImagePlayback()=>GpuLog("image_playback candidate="+gpuImageCandidate+" own="+gpuImageOwn+" setters="+gpuImageSetters+" uploads="+gpuImageUploads+" flushes="+gpuImageFlushes+" pending="+gpuImagePending.Count+" recoveries="+gpuImageRestores+" GPU_active="+gpuLiveActive
            +" alpha_watch="+gpuImageAlphaWatch.Count+" alpha_checks="+gpuImageAlphaChecks+" alpha_dirty="+gpuImageAlphaDirty+" refreshpose="+gpuImageRefreshPose+" pose_updates="+gpuImagePoseUpdates);
        // Explicit paused-boundary diagnostic only. CPU transforms are a valid
        // reference immediately after activation, before any live GPU motion.
        static void LocateGpuImageDifference(bool cpuVertices=false)
        {
            RequireLive(gpuLiveActive&&FrameCompare.Paused&&gpuImageCandidate,"image locate requires paused activation");
            if(cpuVertices){StartGpuImageVertexDiagnostic();return;}
            var regions=new[]{new Rect(1566,798,68,36),new Rect(254,638,68,36)};
            var cameras=Camera.allCameras;int matches=0;
            foreach(var slice in gpuLiveSlices)
            {
                var points=slice.Gpu.ReadImageVertices();
                for(int i=0;i<slice.MasterItems.Length;i++)
                {
                    int master=slice.MasterItems[i];if(GpuCpuFallback(master)||!GpuImageActor(gpuLiveOwnedIndices[master]))continue;
                    var d=(scrVisualDecoration)baselineObjects[gpuLiveOwnedIndices[master]];var r=d.spriteRenderer;
                    if(r.color.a<=0||!r.enabled||!r.gameObject.activeInHierarchy)continue;
                    var local=r.sprite.vertices;
                    foreach(var camera in cameras)
                    {
                        if(!camera.enabled||!camera.targetTexture||(camera.cullingMask&(1<<r.gameObject.layer))==0)continue;
                        Vector2 lo=new Vector2(float.PositiveInfinity,float.PositiveInfinity),hi=-lo;float screenError=0;
                        for(int k=0;k<4;k++)
                        {
                            Vector3 v=local[k];if(r.flipX)v.x=-v.x;if(r.flipY)v.y=-v.y;
                            Vector2 a=camera.WorldToScreenPoint(r.transform.TransformPoint(v)),b=camera.WorldToScreenPoint(points[i*4+k].position);
                            lo=Vector2.Min(lo,Vector2.Min(a,b));hi=Vector2.Max(hi,Vector2.Max(a,b));screenError=Mathf.Max(screenError,Vector2.Distance(a,b));
                        }
                        var rect=Rect.MinMaxRect(lo.x,lo.y,hi.x,hi.y);if(!regions.Any(x=>x.Overlaps(rect)))continue;
                        matches++;var item=slice.Data.Items[i];
                        string V(Vector3 v)=>v.x.ToString("R",Inv)+","+v.y.ToString("R",Inv)+","+v.z.ToString("R",Inv);
                        var matrix=r.localToWorldMatrix;
                        GpuLog("image_locate index="+gpuLiveOwnedIndices[master]+" camera_id="+camera.GetInstanceID()+" layer="+r.gameObject.layer+" order="+r.sortingOrder
                            +" rect="+V(lo)+";"+V(hi)+" screen_error="+screenError.ToString("R",Inv)+" angle="+d.rotAngle.ToString("R",Inv)
                            +" position="+V(d.pivotTrans.position)+" scale="+V(d.pivotTrans.localScale)+" child_offset="+V(d.childTransform.localPosition)
                            +" matrix="+V(matrix.GetColumn(0))+";"+V(matrix.GetColumn(1))+";"+V(matrix.GetColumn(3))
                            +" raw_corners="+string.Join(";",local.Select(x=>V(x)))+" gpu_corners="+string.Join(";",Enumerable.Range(0,4).Select(k=>V(points[i*4+k].position)))
                            +" color="+r.color.ToString("R")+" constants="+string.Join(",",item.Constants.Select(x=>x.ToString("R",Inv)))+" flags="+item.Flags);
                    }
                }
            }
            GpuLog("image_locate matches="+matches+" scope=explicit_activation_boundary performance=False");
        }
        static bool GpuImagePlaybackCommand(string command)
        {
            if(GpuImageDiagnosticCommand(command))return true;
            if(command=="images matrix on"||command=="images matrix off")
            {RequireLive(FrameCompare.Paused&&!gpuLiveActive,"image matrix toggle requires paused CPU");gpuImageMatrix=command.EndsWith(" on",StringComparison.Ordinal);return true;}
            if(command=="images playback on"||command=="images playback off")
            {
                RequireLive(!ready&&!gpuLiveActive&&!gpuLivePrepared,"select image candidate before map snapshot");
                gpuImageCandidate=command.EndsWith(" on",StringComparison.Ordinal);gpuImageOwn=true;LogGpuImagePlayback();return true;
            }
            if(command=="images own on"||command=="images own off")
            {
                RequireLive(FrameCompare.Paused&&!gpuLiveActive&&gpuImageCandidate,"image ownership toggle requires paused CPU");
                gpuImageOwn=command.EndsWith(" on",StringComparison.Ordinal);LogGpuImagePlayback();return true;
            }
            if(command=="images playback state"){LogGpuImagePlayback();return true;}
            if(command=="images audit"){AuditGpuImagePixels();return true;}
            if(command=="images locate"){LocateGpuImageDifference();return true;}
            if(command=="images isolated"){throw new NotSupportedException("images isolated: unfinished draft (excluded from build)");}
            if(command=="images requireactive")
            {LogGpuImagePlayback();RequireLive(gpuLiveActive&&gpuImageSetters>0&&gpuImageRestores==0&&GpuDecoCopy.ReadTotals().Errors==0,"GPU image window not retained");return true;}
            if(command=="images requirefallback")
            {LogGpuImagePlayback();RequireLive(!gpuLiveActive&&gpuImageRestores>0&&gpuLastRestoreComplete,"GPU image failure did not restore CPU");return true;}
            if(command=="images failupload")
            {RequireLive(gpuLiveActive&&gpuImageCandidate,"active image candidate required");gpuImageUploadFault=true;return true;}
            return false;
        }
#endif
    }
}
#endif
