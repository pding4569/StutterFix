#if DEV || AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static partial class DecoBake
    {
        // Captured at Setup, before scrubbing or native animation can mutate it.
        sealed class G1Initial
        {
            internal bool Visible, Smooth, CustomRange;
            internal int Depth, FrontLayer, FrontOrder, BackLayer, BackOrder, Width, Height;
            internal Vector2 Crop, TextureScale;
            internal MaskingType Mask;
            internal string Target;
            internal static bool Same(G1Initial a, G1Initial b)
            {
                if (a == null || b == null) return a == b;
                return a.Visible==b.Visible && a.Smooth==b.Smooth && a.CustomRange==b.CustomRange && a.Depth==b.Depth && a.FrontLayer==b.FrontLayer && a.FrontOrder==b.FrontOrder
                    && a.BackLayer==b.BackLayer && a.BackOrder==b.BackOrder && a.Width==b.Width && a.Height==b.Height && a.Crop.Equals(b.Crop) && a.TextureScale.Equals(b.TextureScale)
                    && a.Mask==b.Mask && a.Target==b.Target;
            }
        }
        static readonly Dictionary<scrDecoration,G1Initial> g1Initial = new Dictionary<scrDecoration,G1Initial>();
        // 곡 중 깊이가 바뀌는 장식의 모든 깊이(처음 깊이 포함). 깊이 인스턴스를 켰을 때만 채운다.
        static readonly Dictionary<scrDecoration,HashSet<int>> g1DepthSets = new Dictionary<scrDecoration,HashSet<int>>();
        static readonly Dictionary<scrDecoration,HashSet<int>> g1EventDepths = new Dictionary<scrDecoration,HashSet<int>>();
        static readonly AccessTools.FieldRef<scrDecoration,bool> g1RendererEnabled = AccessTools.FieldRefAccess<scrDecoration,bool>("rendererEnabled");
        static readonly AccessTools.FieldRef<scrVisualDecoration,MaskingType> g1Mask = AccessTools.FieldRefAccess<scrVisualDecoration,MaskingType>("maskingType");
        static void CaptureG1Initial(scrDecoration d)
        {
            if(!(d is scrVisualDecoration v) || !v.spriteRenderer || !v.spriteMask || !v.spriteAlphaMask)return;
            var r=v.spriteRenderer;var m=v.spriteMask;var tex=r.sprite?r.sprite.texture:null;
            g1Initial[d]=new G1Initial { Visible=g1RendererEnabled(d), Smooth=v.smoothing, Mask=g1Mask(v), Target=v.spriteAlphaMask.targetTag,
                Depth=-r.sortingOrder, Width=tex?tex.width:0, Height=tex?tex.height:0, Crop=d.croppedPivotOffset, TextureScale=d.textureScaleMultiplier, CustomRange=m.isCustomRangeActive,
                FrontLayer=m.frontSortingLayerID, FrontOrder=m.frontSortingOrder, BackLayer=m.backSortingLayerID, BackOrder=m.backSortingOrder };
        }
        // Once any value changes, the decoration is excluded for the entire song.
        // Thus comparing all writes against Setup is also a complete constant-value proof.
        // 아래 함수가 이 효과에 대해 볼 것이 있는지(없으면 장식마다 부르지 않는다)
        static bool NeedsG1ValueReasons(ffxMoveDecorationsPlus f)=>f.depthUsed || f.cropPivotOffsetUsed || f.smoothingUsed || f.originalSizeUsed
            || f.maskingTypeUsed || f.maskingTargetUsed || f.useMaskingDepthUsed || f.maskingFrontDepthUsed || f.maskingBackDepthUsed;
        static void AddG1ValueReasons(ffxMoveDecorationsPlus f,scrDecoration d,DecoBakeCore.Decoration row,bool alwaysVisible,bool hasImageWrites)
        {
            // 소유하지 않을 장식의 깊이도 모두 모은다: 묶음을 가르는 장벽이 곡 중에 어느 깊이로 올 수 있는지(PrepareSpares)
            if(f.depthUsed)
            {
                if(!g1EventDepths.TryGetValue(d,out var seen))g1EventDepths[d]=seen=new HashSet<int>();
                seen.Add(d.syncFloorDepth?int.MinValue:f.targetDepth);   // 타일 깊이 따르기는 값을 미리 모른다
            }
            if(!g1Initial.TryGetValue(d,out var s)){row.Reasons.Add("초기 부가 상태 없음");return;}
            var v=(scrVisualDecoration)d;
            if(f.depthUsed && (d.syncFloorDepth || f.targetDepth!=s.Depth))
            {
                // 깊이 인스턴스: 이 장식이 곡 중에 갖는 깊이를 모두 모은다(타일 깊이 따르기는 값이 타일에서 오므로 제외)
                if(DrawCollapsePolicy.DepthInstances && !d.syncFloorDepth)
                {
                    if(!g1DepthSets.TryGetValue(d,out var set)){set=new HashSet<int>{s.Depth};g1DepthSets[d]=set;}
                    set.Add(f.targetDepth);
                    if(set.Count>DrawCollapsePolicy.MaxDepthInstances)row.Reasons.Add("깊이 변경 많음");
                }
                else row.Reasons.Add("깊이 변경");
            }
            if(f.cropPivotOffsetUsed && !(f.targetCropPivotOffset/100f).Equals(s.Crop))row.Reasons.Add("크롭 변경");
            if(f.smoothingUsed && f.targetSmoothing!=s.Smooth)row.Reasons.Add("부드럽게 변경");
            if(f.originalSizeUsed)
            {
                // An image write can change dimensions before SetTextureScaleMultiplier.
                if(f.targetOriginalSize.x!=0 && f.targetOriginalSize.y!=0 && (hasImageWrites || s.Width==0 || s.Height==0
                    || !new Vector2(f.targetOriginalSize.x/s.Width,f.targetOriginalSize.y/s.Height).Equals(s.TextureScale))
                    )
                    row.Reasons.Add("원래크기 변경/이미지 의존");
            }
            if(f.maskingTypeUsed && (f.targetMaskingType!=s.Mask || !alwaysVisible))row.Reasons.Add("마스크 종류/숨김 재활성화");
            if(f.maskingTargetUsed && f.targetmaskingTarget!=s.Target)row.Reasons.Add("마스크 대상 변경");
            if(f.useMaskingDepthUsed && f.targetUseMaskingDepth!=s.CustomRange)row.Reasons.Add("마스크 범위 사용 변경");
            if(f.maskingFrontDepthUsed || f.maskingBackDepthUsed)
            {
                // Reproduce SetMaskingDepth, including its unusual old front inverse.
                int front=f.maskingFrontDepthUsed?f.targetMaskingFrontDepth:-s.FrontOrder-1;
                int back=f.maskingBackDepthUsed?f.targetMaskingBackDepth:-s.BackOrder;
                if(back<front){int t=front;front=back;back=t;}
                if(s.FrontLayer!=SortingLayer.NameToID(front>=0?"Bg":"Default") || s.FrontOrder!=-front+1
                    || s.BackLayer!=SortingLayer.NameToID(back>=0?"Bg":"Default") || s.BackOrder!=-back)
                    row.Reasons.Add("마스크 깊이 변경");
            }
        }
        static bool[] g1DrawVisible=Array.Empty<bool>();
        static bool[] g1ImageEmpty=Array.Empty<bool>(),g1ImageExpectedEmpty=Array.Empty<bool>();
        static readonly AccessTools.FieldRef<scrDecoration,bool> g1ForceHide = AccessTools.FieldRefAccess<scrDecoration,bool>("forceHide");
        static void CaptureG1DrawState()
        {
            g1DrawVisible=new bool[gpuLiveOwnedIndices.Length];
            g1ImageEmpty=new bool[g1DrawVisible.Length];g1ImageExpectedEmpty=new bool[g1DrawVisible.Length];
            for(int m=0;m<g1DrawVisible.Length;m++)g1DrawVisible[m]=gpuLiveOwnedRenderers[m].enabled;
        }
        static bool G1DrawHidden(int master)=>(uint)master<(uint)g1DrawVisible.Length && (!g1DrawVisible[master] || g1ImageEmpty[master]);
        static bool G1ExpectedEmpty(int master)=>(uint)master<(uint)g1ImageEmpty.Length && g1ImageEmpty[master];
        readonly struct G1EventGuard : IEquatable<G1EventGuard>
        {
            readonly int flags,depth,front,back;
            readonly Vector2 size,crop;
            readonly bool smooth,customRange;
            readonly MaskingType mask;
            readonly string target;
            internal G1EventGuard(ffxMoveDecorationsPlus f)
            {
                flags=(f.depthUsed?1:0)|(f.originalSizeUsed?2:0)|(f.cropPivotOffsetUsed?4:0)|(f.smoothingUsed?8:0)
                    |(f.maskingTypeUsed?16:0)|(f.maskingTargetUsed?32:0)|(f.useMaskingDepthUsed?64:0)
                    |(f.maskingFrontDepthUsed?128:0)|(f.maskingBackDepthUsed?256:0);
                depth=f.targetDepth;front=f.targetMaskingFrontDepth;back=f.targetMaskingBackDepth;
                size=f.targetOriginalSize;crop=f.targetCropPivotOffset;smooth=f.targetSmoothing;
                customRange=f.targetUseMaskingDepth;mask=f.targetMaskingType;target=f.targetmaskingTarget;
            }
            public bool Equals(G1EventGuard b)=>flags==b.flags && depth==b.depth && front==b.front && back==b.back
                && size.Equals(b.size) && crop.Equals(b.crop) && smooth==b.smooth && customRange==b.customRange && mask==b.mask && target==b.target;
        }
        static readonly Dictionary<int,G1EventGuard> g1EventGuards=new Dictionary<int,G1EventGuard>();
        static void CaptureG1EventGuard(ffxMoveDecorationsPlus f)
        {
            var value=new G1EventGuard(f);int id=f.GetInstanceID();
            if(g1EventGuards.TryGetValue(id,out var previous))RequireLive(previous.Equals(value),"ambiguous G1 no-op event source");
            else g1EventGuards.Add(id,value);
        }
        static void ValidateG1EventGuard(ffxMoveDecorationsPlus f)
        {
            RequireLive(g1EventGuards.TryGetValue(f.GetInstanceID(),out var saved) && saved.Equals(new G1EventGuard(f)),
                "G1 constant-field event changed after preparation");
        }
        static void RefreshG1Draw(int master)
        {
            for(int s=0;s<gpuLiveSlices.Count;s++)
            {int item=gpuLiveMasterToSliceItem[master][s];if(item>=0)gpuLiveSlices[s].RefreshItem(item);}
        }
        internal static bool G1VisibilityConsistent(scrVisualDecoration d)=>d.spriteRenderer.enabled==g1RendererEnabled(d);
        static void SyncG1CollapseItem(int item)
        {
            RequireLive(!gpuCollapseOn || DrawCollapsePolicy.GlobalVerts,"G1 discrete visibility requires global collapse map");
            if(!gpuCollapseOn || gpuCollapseMapCpu==null || gpuCollapseSlotOfItem==null || !gpuCollapseIncluded[item])return;
            WriteItemSlots(item,!G1DrawHidden(gpuLiveSlices[0].MasterItems[item]),true);
        }
        // 게임 ffxMoveDecorationsPlus.StartEffect 와 같은 자리(SetVisible 바로 뒤)에서 깊이를 바꾼다. 원래 렌더러는 그리지 않지만
        // 정렬 상태를 게임과 같게 두고, SetDepth 후크가 GPU 쪽 자리(깊이 인스턴스)와 독립 렌더러를 맞춘다.
        static void ApplyG1Depth(ffxMoveDecorationsPlus f,int master,scrDecoration d)
        {
            if(!f.depthUsed || !DrawCollapsePolicy.DepthInstances)return;   // 끄면 소유 장식의 깊이 이벤트는 모두 같은 값(준비 때 거름)
            d.SetDepth(f.targetDepth);
        }
        static void ApplyG1Visible(ffxMoveDecorationsPlus f,int master,scrDecoration d)
        {
            if(!f.visibleUsed)return;
            bool visible=f.visible && !g1ForceHide(d);
            d.SetVisible(visible); // Keep rendererEnabled separate from the physically suppressed CPU renderer.
            g1DrawVisible[master]=visible;
            var r=gpuLiveOwnedRenderers[master];r.forceRenderingOff=true;
            if(DrawCollapsePolicy.DisableOwnedRenderers){gpuLiveEnabledOff[master]=true;r.enabled=false;}
            RefreshG1Draw(master);
        }
    }
}
#endif
