// 두 배율 그리기. GPU 명령과 자원의 수명은 렌더 스레드 하나에서만 다룬다.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_4.h>
#include <unordered_map>
#include <algorithm>
#include <cmath>
#include <cstring>
#include "twoscale.h"
#include "twoscale_shader_bytes.h"
#include "twoscale_budget.h"

template<class T> static void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
static ID3D11Device* device;
static ID3D11DeviceContext* context;
struct Params { UINT W,H,Y0,S; float tErr,tUp,tTime; UINT mode,frame,probe,dilate,AH; };
static Params tp={0,0,0,4,2.f/255,6.f/255,8.f/255,0,0,16,1,0};
struct Config { int s=4; float err=2.f/255,up=6.f/255,time=8.f/255; int dilate=1,probe=16,mode=0,force=-1; };
static Config config, applied;
static SRWLOCK apiLock=SRWLOCK_INIT;
static SfTsStatus published={}, tsStat={};
static ID3D11VertexShader* tVs;
static ID3D11PixelShader *tMask,*tShrink,*tCompose,*tEstimateShrink;
static ID3D11ComputeShader *tPick,*tSpread,*tEstimate;
static ID3D11Texture2D *tAtlas,*tDepth,*tCls,*tRaw,*tHistory,*tPrev,*eLow;
static ID3D11RenderTargetView *tAtlasR,*eLowR,*tCamR;
static ID3D11DepthStencilView *tDepthV,*tCamD;
static ID3D11ShaderResourceView *tAtlasS,*tClsS,*tRawS,*tHistoryS,*tPrevS,*tCamS,*eLowS;
static ID3D11UnorderedAccessView *tClsU,*tRawU;
static ID3D11Buffer* tCb;
static ID3D11SamplerState* tLin;
static ID3D11DepthStencilState *tDsWrite,*tDsOff;
static ID3D11BlendState *tNoColor,*tOpaque;
static ID3D11RasterizerState* tRs;
static ID3D11Resource* tCam;
static UINT tSNow;
static bool prevValid;
static uint64_t tDrawCount,tGrabCount,tRebindCount,tForeign;

static double Clock();
static double now;
#include "twoscale_small.inl"
#include "twoscale_core.inl"
#include "twoscale_small_impl.inl"

// 이유: 0 대기, 1 이득 확인 중, 2 이득 확인, 3 화소가 세밀함, 4 GPU 여유,
// 5 이득 없음, 6 놓침으로 세션 중단, 7 미지원 대상, 8 강제 끔, 9 자원 실패, 10 재측정.
static bool enabled, killed, sceneOpen, rebasePending;
// 큰 그림은 붙을 때 한 번만 만든다. 압박/실패/설정 변경으로 풀면 자동 모드는 다음 붙기까지 쉰다.
// primed: 이번 카메라에서 만들기를 시도했음. warmFrames: 곡 시작 때 켠 길을 미리 돌려 셰이더·메모리를 데우는 프레임 수.
static bool primed, warming, initializationFailed;
static unsigned warmFrames;
static unsigned epoch=1, highFrames, baselineFrames;
static double lastBegin,lastSample,restSince,nextTry,lastBaseline;
static IDXGIAdapter3* memoryAdapter;
static double memoryPoll;
static double allocationUntil;
static uint64_t memoryFree;
static bool memoryKnown,memoryBlocked;
static unsigned backoff=4;
static double restTimes[64], onTimes[64];
static unsigned restN,onN,restAt,onAt,trialN;
static double trial[24], rebase[6];
static unsigned rebaseN;
struct QuerySlot { ID3D11Query *disjoint,*a,*b; bool busy; unsigned epoch; int kind; double frameMs; };
static QuerySlot queries[8];
static int openQuery=-1;
struct ReadSlot { ID3D11Texture2D* tex; bool busy; unsigned epoch; bool estimate; };
static ReadSlot reads[3];
static bool estimatePending;

static double Clock() { LARGE_INTEGER n,f; QueryPerformanceCounter(&n); QueryPerformanceFrequency(&f); return double(n.QuadPart)/double(f.QuadPart); }
static double Median(const double* x,unsigned n) { if(!n) return 0; double a[64]; memcpy(a,x,n*sizeof(double)); std::sort(a,a+n); return (a[(n-1)/2]+a[n/2])*0.5; }
static void Publish() {
    tsStat.version=2; tsStat.enabled=enabled?1:0; tsStat.mode=static_cast<int>(tp.mode);
    tsStat.freeMB=memoryKnown?double(memoryFree)/tsbudget::MB:-1;
    tsStat.memoryBlocked=memoryBlocked?1u:0u;
    tsStat.smallMB=double(smallBytes)/tsbudget::MB; tsStat.smallCount=smallCount;
    tsStat.draws=tDrawCount; tsStat.copies=tGrabCount;
    tsStat.enabledRatio=tsStat.scenes?double(tsStat.enabledScenes)/double(tsStat.scenes):0;
    tsStat.resources=0;
#define TS_REF(p) tsStat.resources+=(p)?1u:0u
    TS_REF(tAtlas); TS_REF(tDepth); TS_REF(tCls); TS_REF(tRaw); TS_REF(tHistory); TS_REF(tPrev); TS_REF(eLow);
    TS_REF(tAtlasR); TS_REF(tDepthV); TS_REF(eLowR); TS_REF(tAtlasS); TS_REF(tClsS); TS_REF(tRawS); TS_REF(tHistoryS); TS_REF(tPrevS); TS_REF(eLowS); TS_REF(tClsU); TS_REF(tRawU);
    TS_REF(tVs); TS_REF(tMask); TS_REF(tShrink); TS_REF(tCompose); TS_REF(tEstimateShrink); TS_REF(tPick); TS_REF(tSpread); TS_REF(tEstimate); TS_REF(tCb); TS_REF(tLin); TS_REF(tDsWrite); TS_REF(tDsOff); TS_REF(tNoColor); TS_REF(tOpaque); TS_REF(tRs);
    TS_REF(device); TS_REF(context);
    TS_REF(memoryAdapter); TS_REF(smallPS); TS_REF(smallCB);
    tsStat.resources+=smallCount;
    for(const auto& q:queries) { TS_REF(q.disjoint); TS_REF(q.a); TS_REF(q.b); }
    for(const auto& r:reads) { TS_REF(r.tex); }
#undef TS_REF
    tsStat.cameraRefs=(tCam?1u:0u)+(tCamS?1u:0u)+(tCamR?1u:0u)+(tCamD?1u:0u);
    double retry=std::max(nextTry,allocationUntil);
    tsStat.cooldown=now<retry?static_cast<unsigned>(std::ceil(retry-now)):0;
    tsStat.highFrames=highFrames;
    AcquireSRWLockExclusive(&apiLock); published=tsStat; ReleaseSRWLockExclusive(&apiLock);
}
static void Rest(int reason,bool retreat) {
    if(enabled) { enabled=false; tsStat.transitions++; restSince=now; }
    tsStat.reason=reason; baselineFrames=0; rebasePending=false; rebaseN=0; trialN=0; highFrames=0; epoch++;
    restN=restAt=onN=onAt=0;
    if(retreat) { nextTry=now+backoff; backoff=std::min(60u,backoff*2); }
}
static void BigRelease() {
    warmFrames=0;
    SmallRelease();
    Drop(tAtlasS); Drop(tAtlasR); Drop(tAtlas); Drop(tDepthV); Drop(tDepth);
    Drop(tPrevS); Drop(tPrev);
    prevValid=false;
}
static void CameraRelease() {
    BigRelease(); Drop(tCamS); Drop(tCamR); Drop(tCamD); Drop(tCam);
    Drop(tClsU); Drop(tClsS); Drop(tCls); Drop(tRawU); Drop(tRawS); Drop(tRaw);
    Drop(tHistoryS); Drop(tHistory);
    Drop(eLowR); Drop(eLowS); Drop(eLow);
    for(auto& r:reads) { Drop(r.tex); r={}; }
    estimatePending=false; tSNow=0; primed=warming=false; warmFrames=0;
}
static void Release() {
    if(context) {
        if(tActive) { if(tVpKnown && tAtLow) TwoSide(context,false); TwoHook(false); if(tBound) context->OMSetRenderTargets(1,&tCamR,tCamD); }
        tActive=tBusy=tBound=false;
    }
    CameraRelease();
    for(auto& q:queries) { Drop(q.disjoint); Drop(q.a); Drop(q.b); q={}; }
    openQuery=-1; sceneOpen=false;
    Drop(tVs); Drop(tMask); Drop(tShrink); Drop(tCompose); Drop(tEstimateShrink); Drop(tPick); Drop(tSpread); Drop(tEstimate);
    Drop(tCb); Drop(tLin); Drop(tDsWrite); Drop(tDsOff); Drop(tNoColor); Drop(tOpaque); Drop(tRs);
    Drop(context); Drop(device);
    Drop(memoryAdapter); memoryKnown=memoryBlocked=false; memoryPoll=0; memoryFree=0; allocationUntil=0;
    SmallShutdown();
    enabled=killed=rebasePending=false; epoch++; highFrames=baselineFrames=trialN=rebaseN=restN=onN=restAt=onAt=0;
    initializationFailed=false;
    lastBegin=lastSample=nextTry=lastBaseline=0; restSince=now; backoff=4;
    tsStat={}; tDrawCount=tGrabCount=tRebindCount=tForeign=0; tp.W=tp.H=0;
}
// 11 예산 부족, 12 메모리 압박 뒤 회복 대기. 강제 켬도 예산 검사를 우회하지 않는다.
static void MemoryPoll() {
    if(memoryPoll && now-memoryPoll<1) return;
    memoryPoll=now; memoryKnown=false;
    if(!memoryAdapter) {
        IDXGIDevice* dx=nullptr; IDXGIAdapter* a=nullptr;
        if(SUCCEEDED(device->QueryInterface(__uuidof(IDXGIDevice),reinterpret_cast<void**>(&dx)))) {
            if(SUCCEEDED(dx->GetAdapter(&a))) a->QueryInterface(__uuidof(IDXGIAdapter3),reinterpret_cast<void**>(&memoryAdapter));
        }
        Drop(a); Drop(dx);
    }
    DXGI_QUERY_VIDEO_MEMORY_INFO info={};
    if(memoryAdapter && SUCCEEDED(memoryAdapter->QueryVideoMemoryInfo(0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&info))) {
        memoryKnown=true; memoryFree=tsbudget::Free(info.Budget,info.CurrentUsage);
    }
}
static bool MemoryStart() {
    // 허용한 깊이 형식 중 D32S8(8바이트)까지 포함해 보수적으로 계산한다.
    uint64_t needed=tAtlas?0:uint64_t(tp.W)*tp.AH*12+uint64_t((tp.W+tp.S-1)/tp.S)*((tp.H+tp.S-1)/tp.S)*4+tsbudget::MB*64;
    if(tsbudget::CanStart(memoryKnown,memoryFree,needed,memoryBlocked)) { memoryBlocked=false; return true; }
    tsStat.reason=memoryBlocked?12:11; return false;
}
static void AllocationFailed() { Rest(9,false); BigRelease(); allocationUntil=nextTry=now+60; }
static bool Shaders() {
    if(tVs) return true;
    HRESULT h=device->CreateVertexShader(ts_vs,sizeof(ts_vs),nullptr,&tVs);
    h|=device->CreatePixelShader(ts_mask,sizeof(ts_mask),nullptr,&tMask);
    h|=device->CreatePixelShader(ts_shrink,sizeof(ts_shrink),nullptr,&tShrink);
    h|=device->CreatePixelShader(ts_compose,sizeof(ts_compose),nullptr,&tCompose);
    h|=device->CreatePixelShader(ts_estimateShrink,sizeof(ts_estimateShrink),nullptr,&tEstimateShrink);
    h|=device->CreateComputeShader(ts_pick,sizeof(ts_pick),nullptr,&tPick);
    h|=device->CreateComputeShader(ts_spread,sizeof(ts_spread),nullptr,&tSpread);
    h|=device->CreateComputeShader(ts_estimate,sizeof(ts_estimate),nullptr,&tEstimate);
    D3D11_BUFFER_DESC bd={sizeof(Params),D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0};
    h|=device->CreateBuffer(&bd,nullptr,&tCb);
    D3D11_DEPTH_STENCIL_DESC dd={}; dd.DepthEnable=TRUE; dd.DepthWriteMask=D3D11_DEPTH_WRITE_MASK_ALL; dd.DepthFunc=D3D11_COMPARISON_ALWAYS;
    h|=device->CreateDepthStencilState(&dd,&tDsWrite); dd.DepthEnable=FALSE; dd.DepthWriteMask=D3D11_DEPTH_WRITE_MASK_ZERO;
    h|=device->CreateDepthStencilState(&dd,&tDsOff);
    D3D11_BLEND_DESC bl={}; auto& b=bl.RenderTarget[0]; b.SrcBlend=b.SrcBlendAlpha=D3D11_BLEND_ONE; b.DestBlend=b.DestBlendAlpha=D3D11_BLEND_ZERO; b.BlendOp=b.BlendOpAlpha=D3D11_BLEND_OP_ADD;
    h|=device->CreateBlendState(&bl,&tNoColor); b.RenderTargetWriteMask=15; h|=device->CreateBlendState(&bl,&tOpaque);
    D3D11_RASTERIZER_DESC rd={}; rd.FillMode=D3D11_FILL_SOLID; rd.CullMode=D3D11_CULL_NONE;
    h|=device->CreateRasterizerState(&rd,&tRs);
    D3D11_SAMPLER_DESC sd={}; sd.Filter=D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT; sd.AddressU=sd.AddressV=sd.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP; sd.ComparisonFunc=D3D11_COMPARISON_NEVER; sd.MaxLOD=D3D11_FLOAT32_MAX;
    h|=device->CreateSamplerState(&sd,&tLin);
    if(FAILED(h)) { Drop(tVs); return false; } return true;
}
static bool Texture(UINT w,UINT h,DXGI_FORMAT format,UINT bind,ID3D11Texture2D** t,ID3D11ShaderResourceView** s=nullptr,ID3D11RenderTargetView** r=nullptr,ID3D11UnorderedAccessView** u=nullptr) {
    D3D11_TEXTURE2D_DESC d={}; d.Width=w; d.Height=h; d.MipLevels=d.ArraySize=d.SampleDesc.Count=1; d.Format=format; d.BindFlags=bind;
    HRESULT hr=device->CreateTexture2D(&d,nullptr,t); if(FAILED(hr)) return false;
    if(s) hr|=device->CreateShaderResourceView(*t,nullptr,s);
    if(r) hr|=device->CreateRenderTargetView(*t,nullptr,r);
    if(u) hr|=device->CreateUnorderedAccessView(*t,nullptr,u);
    return SUCCEEDED(hr);
}
static bool CameraInit(ID3D11Resource* res,ID3D11RenderTargetView* r,ID3D11DepthStencilView* d,const D3D11_TEXTURE2D_DESC& cd,DXGI_FORMAT fmt) {
    if(tCam==res && tSNow==tp.S) {
        if(tCamR!=r) { Drop(tCamR); tCamR=r; r->AddRef(); }
        if(tCamD!=d) { Drop(tCamD); tCamD=d; d->AddRef(); } return true;
    }
    CameraRelease(); Rest(0,false); lastSample=nextTry=0;
    tCam=res; res->AddRef(); tCamR=r; r->AddRef(); tCamD=d; d->AddRef(); tSNow=tp.S;
    tp.W=cd.Width; tp.H=cd.Height; tp.Y0=((tp.H+63)&~63u)+64; tp.AH=tp.Y0+(tp.H+tp.S-1)/tp.S;
    D3D11_SHADER_RESOURCE_VIEW_DESC sv={}; sv.Format=fmt; sv.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D; sv.Texture2D.MipLevels=1;
    if(FAILED(device->CreateShaderResourceView(res,&sv,&tCamS))) return false;
    UINT tw=(tp.W+7)/8,th=(tp.H+7)/8;
    if(!Texture(tw,th,DXGI_FORMAT_R8_UINT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS,&tCls,&tClsS,nullptr,&tClsU) ||
       !Texture(tw,th,DXGI_FORMAT_R8_UINT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS,&tRaw,&tRawS,nullptr,&tRawU) ||
       !Texture(tw,th,DXGI_FORMAT_R8_UINT,D3D11_BIND_SHADER_RESOURCE,&tHistory,&tHistoryS) ||
       !Texture((tp.W+tp.S-1)/tp.S,(tp.H+tp.S-1)/tp.S,fmt,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET,&eLow,&eLowS,&eLowR)) return false;
    D3D11_TEXTURE2D_DESC st={}; tCls->GetDesc(&st); st.Usage=D3D11_USAGE_STAGING; st.BindFlags=0; st.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    for(auto& q:reads) if(FAILED(device->CreateTexture2D(&st,nullptr,&q.tex))) return false;
    UINT one[4]={1,1,1,1}; context->ClearUnorderedAccessViewUint(tClsU,one); context->ClearUnorderedAccessViewUint(tRawU,one); tsStat.fullRatio=1; return true;
}
static bool BigInit() {
    if(tAtlas) return true;
    D3D11_RENDER_TARGET_VIEW_DESC rv={}; tCamR->GetDesc(&rv);
    D3D11_DEPTH_STENCIL_VIEW_DESC dv={}; tCamD->GetDesc(&dv);
    bool ok=Texture(tp.W,tp.AH,rv.Format,D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE,&tAtlas,&tAtlasS,&tAtlasR) &&
        Texture(tp.W,tp.AH,dv.Format,D3D11_BIND_DEPTH_STENCIL,&tDepth) &&
        SUCCEEDED(device->CreateDepthStencilView(tDepth,nullptr,&tDepthV)) &&
        Texture((tp.W+tp.S-1)/tp.S,(tp.H+tp.S-1)/tp.S,rv.Format,D3D11_BIND_SHADER_RESOURCE,&tPrev,&tPrevS);
    if(!ok) BigRelease();
    return ok;
}
static void Collect() {
    for(auto& q:queries) if(q.busy) {
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj={}; UINT64 a=0,b=0;
        if(context->GetData(q.disjoint,&dj,sizeof(dj),D3D11_ASYNC_GETDATA_DONOTFLUSH)!=S_OK ||
           context->GetData(q.a,&a,sizeof(a),D3D11_ASYNC_GETDATA_DONOTFLUSH)!=S_OK ||
           context->GetData(q.b,&b,sizeof(b),D3D11_ASYNC_GETDATA_DONOTFLUSH)!=S_OK) continue;
        q.busy=false; if(dj.Disjoint || !dj.Frequency || b<a || q.epoch!=epoch || q.kind==3) continue;
        double ms=double(b-a)*1000/double(dj.Frequency); tsStat.samples++;
        if(q.kind==1) {
            onTimes[onAt++%64]=ms; onN=std::min(64u,onN+1); tsStat.t1=Median(onTimes,onN);
            if(trialN<24) { trial[trialN++]=ms; if(trialN==24) {
                tsStat.t1=Median(trial,24);
                if(tsStat.t1>0.93*tsStat.t0 && applied.force<0) Rest(5,true);
                else { tsStat.reason=2; backoff=4; }
            } }
        } else if(q.kind==2) {
            if(rebaseN<6) rebase[rebaseN++]=ms;
        } else if(q.kind==0) {
            restTimes[restAt++%64]=ms; restN=std::min(64u,restN+1);
            tsStat.t0=Median(restTimes,restN);
        }
    }
    for(auto& r:reads) if(r.busy) {
        D3D11_MAPPED_SUBRESOURCE m={}; if(FAILED(context->Map(r.tex,0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&m))) continue;
        unsigned n=0,total=((tp.W+7)/8)*((tp.H+7)/8);
        for(UINT y=0;y<(tp.H+7)/8;y++) { auto p=static_cast<const unsigned char*>(m.pData)+y*m.RowPitch; for(UINT x=0;x<(tp.W+7)/8;x++) n+=p[x]!=0; }
        context->Unmap(r.tex,0); r.busy=false;
        if(r.epoch!=epoch) continue;
        tsStat.fullRatio=total?double(n)/total:1;
        if(r.estimate) estimatePending=false;
        if(r.estimate && !enabled && now>=nextTry && applied.force<0) tsStat.reason=tsStat.fullRatio>=0.5?3:4;
        if(r.estimate && !enabled && !killed && now>=nextTry && applied.force<0 && tsStat.fullRatio<0.5 && restN>=6 && tsStat.t0>=0.8 && tsStat.t0>=tsStat.frameMs*0.3) {
            // 곡 중에는 큰 그림을 새로 만들지 않는다. 곡 시작 때 못 만들었거나 메모리 압박으로 풀었으면 다음 곡까지 쉰다.
            if(!tAtlas) tsStat.reason=memoryBlocked?12:11;
            else if(MemoryStart()) { enabled=true; tsStat.transitions++; tsStat.reason=1; epoch++; trialN=onN=onAt=0; lastBaseline=now; highFrames=0; }
        }
    }
}
static void QueryBegin(int kind) {
    openQuery=-1;
    for(unsigned i=0;i<8;i++) if(!queries[i].busy) {
        auto& q=queries[i];
        if(!q.disjoint) { D3D11_QUERY_DESC d={D3D11_QUERY_TIMESTAMP_DISJOINT,0}; if(FAILED(device->CreateQuery(&d,&q.disjoint))) break;
            d.Query=D3D11_QUERY_TIMESTAMP; if(FAILED(device->CreateQuery(&d,&q.a)) || FAILED(device->CreateQuery(&d,&q.b))) { Drop(q.disjoint); Drop(q.a); Drop(q.b); break; } }
        q.kind=kind; q.epoch=epoch; q.frameMs=tsStat.frameMs; context->Begin(q.disjoint); context->End(q.a); openQuery=static_cast<int>(i); break;
    }
}
static void QueryEnd() { if(openQuery>=0) { auto& q=queries[openQuery]; context->End(q.b); context->End(q.disjoint); q.busy=true; openQuery=-1; } }
static void Readback(bool estimate) {
    for(auto& r:reads) if(!r.busy) { context->CopyResource(r.tex,estimate?tRaw:tCls); r.busy=true; r.epoch=epoch; r.estimate=estimate; if(estimate) estimatePending=true; break; }
}
static void Spread() {
    ID3D11ShaderResourceView* in[6]={nullptr,nullptr,nullptr,tRawS,nullptr,nullptr};
    context->CSSetShaderResources(0,6,in); context->CSSetShader(tSpread,nullptr,0); context->CSSetUnorderedAccessViews(0,1,&tClsU,nullptr);
    context->Dispatch(((tp.W+7)/8+7)/8,((tp.H+7)/8+7)/8,1);
    ID3D11UnorderedAccessView* nu=nullptr; context->CSSetUnorderedAccessViews(0,1,&nu,nullptr);
}
static void Estimate() {
    SpSave s={}; s.Get(); auto c=context;
    c->UpdateSubresource(tCb,0,nullptr,&tp,0,0);
    c->OMSetRenderTargets(1,&eLowR,nullptr); c->OMSetBlendState(tOpaque,nullptr,0xffffffff); c->OMSetDepthStencilState(tDsOff,0);
    c->PSSetShaderResources(0,1,&tCamS);
    TwoPass(tEstimateShrink,0,0,float((tp.W+tp.S-1)/tp.S),float((tp.H+tp.S-1)/tp.S));
    c->OMSetRenderTargets(0,nullptr,nullptr); ID3D11ShaderResourceView* ns[5]={}; c->PSSetShaderResources(0,3,ns);
    ID3D11ShaderResourceView* in[5]={tCamS,nullptr,nullptr,nullptr,eLowS}; c->CSSetShaderResources(0,5,in);
    c->CSSetShader(tEstimate,nullptr,0); c->CSSetConstantBuffers(0,1,&tCb); c->CSSetSamplers(0,1,&tLin); c->CSSetUnorderedAccessViews(0,1,&tRawU,nullptr);
    c->Dispatch(((tp.W+7)/8+7)/8,((tp.H+7)/8+7)/8,1);
    ID3D11UnorderedAccessView* nu=nullptr; c->CSSetUnorderedAccessViews(0,1,&nu,nullptr); Spread(); Readback(true); s.Put();
}
static void BeginAtlas() {
    SpSave s={}; s.Get(); auto c=context;
    c->UpdateSubresource(tCb,0,nullptr,&tp,0,0);
    c->OMSetRenderTargets(0,nullptr,nullptr);
    c->CopySubresourceRegion(tAtlas,0,0,0,0,tCam,0,nullptr);
    c->ClearDepthStencilView(tDepthV,D3D11_CLEAR_DEPTH|D3D11_CLEAR_STENCIL,0,0);
    c->OMSetRenderTargets(1,&tAtlasR,tDepthV); c->OMSetBlendState(tOpaque,nullptr,0xffffffff); c->OMSetDepthStencilState(tDsOff,0);
    c->PSSetShaderResources(0,1,&tCamS); TwoPass(tShrink,0,float(tp.Y0),float((tp.W+tp.S-1)/tp.S),float((tp.H+tp.S-1)/tp.S));
    // 첫 프레임의 시간 변화도 앞 카메라의 실제 축소본으로 초기화한다.
    c->OMSetRenderTargets(0,nullptr,nullptr); D3D11_BOX b={0,tp.Y0,0,(tp.W+tp.S-1)/tp.S,tp.Y0+(tp.H+tp.S-1)/tp.S,1};
    if(!prevValid) { c->CopySubresourceRegion(tPrev,0,0,0,0,tAtlas,0,&b); prevValid=true; }
    c->OMSetRenderTargets(1,&tAtlasR,tDepthV); c->OMSetBlendState(tNoColor,nullptr,0xffffffff); c->OMSetDepthStencilState(tDsWrite,0);
    ID3D11ShaderResourceView* m[3]={nullptr,tClsS,nullptr}; c->PSSetShaderResources(0,3,m);
    if(tp.mode!=4) TwoPass(tMask,0,0,float(tp.W),float(tp.H));
    s.Put(); c->OMSetRenderTargets(1,&tAtlasR,tDepthV);
    tVpKnown=tAtLow=tBusy=false; tBound=tActive=true;
    SmallSlotsBegin();
    if(!TwoHook(true)) { tActive=tBound=false; SmallSlotsEnd(); c->OMSetRenderTargets(1,&tCamR,tCamD); AllocationFailed(); }
}
static void EndAtlas() {
    if(!tActive) return;
    if(tVpKnown && tAtLow) TwoSide(context,false);
    SmallBind(false);
    bool lost=*reinterpret_cast<void***>(context)!=tMine;
    if(lost) { tsStat.missed++; killed=true; }
    bool bound=tBound;
    TwoHook(false); tActive=false;
    SmallSlotsEnd();
    TwoCompose();
    SpSave s={}; s.Get(); auto c=context; c->OMSetRenderTargets(0,nullptr,nullptr);
    ID3D11ShaderResourceView* ns[6]={}; c->PSSetShaderResources(0,3,ns);
    c->CSSetConstantBuffers(0,1,&tCb); c->CSSetSamplers(0,1,&tLin);
    c->CopyResource(tHistory,tRaw);
    ID3D11ShaderResourceView* in[6]={tAtlasS,tClsS,tPrevS,nullptr,nullptr,tHistoryS}; c->CSSetShaderResources(0,6,in);
    c->CSSetShader(tPick,nullptr,0); c->CSSetUnorderedAccessViews(0,1,&tRawU,nullptr);
    c->Dispatch(((tp.W+7)/8+7)/8,((tp.H+7)/8+7)/8,1);
    ID3D11UnorderedAccessView* nu=nullptr; c->CSSetUnorderedAccessViews(0,1,&nu,nullptr); Spread(); c->CSSetShaderResources(0,6,ns);
    D3D11_BOX b={0,tp.Y0,0,(tp.W+tp.S-1)/tp.S,tp.Y0+(tp.H+tp.S-1)/tp.S,1}; c->CopySubresourceRegion(tPrev,0,0,0,0,tAtlas,0,&b);
    if(!warming) Readback(false);
    else { UINT one[4]={1,1,1,1}; c->ClearUnorderedAccessViewUint(tClsU,one); c->ClearUnorderedAccessViewUint(tRawU,one); }
    s.Put(); if(bound) c->OMSetRenderTargets(1,&tCamR,tCamD);
    if(lost) Rest(6,false);
}
static bool Valid(ID3D11Resource* data,ID3D11RenderTargetView*& r,ID3D11DepthStencilView*& d,D3D11_TEXTURE2D_DESC& cd,DXGI_FORMAT& fmt) {
    ID3D11RenderTargetView* all[8]={}; context->OMGetRenderTargets(8,all,&d); r=all[0]; bool mrt=false;
    for(int i=1;i<8;i++) { if(all[i]) mrt=true; Drop(all[i]); }
    if(!r || !d || mrt) return false;
    ID3D11Resource* res=nullptr; r->GetResource(&res); bool match=res==data; Drop(res); if(!match) return false;
    ID3D11Texture2D* t=nullptr; if(FAILED(data->QueryInterface(__uuidof(ID3D11Texture2D),reinterpret_cast<void**>(&t)))) return false;
    t->GetDesc(&cd); Drop(t);
    D3D11_RENDER_TARGET_VIEW_DESC rv={}; r->GetDesc(&rv); fmt=rv.Format;
    if(cd.SampleDesc.Count!=1 || cd.ArraySize!=1 || rv.ViewDimension!=D3D11_RTV_DIMENSION_TEXTURE2D || rv.Texture2D.MipSlice!=0 || !(cd.BindFlags&D3D11_BIND_SHADER_RESOURCE)) return false;
    if(fmt!=DXGI_FORMAT_R8G8B8A8_UNORM && fmt!=DXGI_FORMAT_B8G8R8A8_UNORM && fmt!=DXGI_FORMAT_R8G8B8A8_UNORM_SRGB && fmt!=DXGI_FORMAT_B8G8R8A8_UNORM_SRGB) return false;
    D3D11_DEPTH_STENCIL_VIEW_DESC dv={}; d->GetDesc(&dv); if(dv.ViewDimension!=D3D11_DSV_DIMENSION_TEXTURE2D || dv.Texture2D.MipSlice || dv.Flags) return false;
    ID3D11Resource* dr=nullptr; ID3D11Texture2D* dt=nullptr; d->GetResource(&dr);
    bool depthOK=SUCCEEDED(dr->QueryInterface(__uuidof(ID3D11Texture2D),reinterpret_cast<void**>(&dt))); Drop(dr);
    if(!depthOK) return false;
    D3D11_TEXTURE2D_DESC dd={}; dt->GetDesc(&dd); Drop(dt);
    if(dd.Width!=cd.Width || dd.Height!=cd.Height || dd.SampleDesc.Count!=1 || dd.ArraySize!=1) return false;
    UINT n=16; D3D11_VIEWPORT vp[16]={}; context->RSGetViewports(&n,vp);
    return n==1 && vp[0].TopLeftX==0 && vp[0].TopLeftY==0 && vp[0].Width==float(cd.Width) && vp[0].Height==float(cd.Height) && vp[0].MinDepth==0 && vp[0].MaxDepth==1 && cd.Width>=8 && cd.Height>=8;
}
static void Begin(void* ptr) {
    if(!ptr || sceneOpen) return;
    now=Clock(); auto data=static_cast<ID3D11Resource*>(ptr); ID3D11Device* dev=nullptr; data->GetDevice(&dev);
    if(!dev) return;
    if(dev!=device) { if(device) Release(); device=dev; dev=nullptr; device->GetImmediateContext(&context); }
    Drop(dev); if(!context) return;
    if(now<allocationUntil) { tsStat.reason=9; Publish(); return; }
    if(FAILED(device->GetDeviceRemovedReason())) { Release(); tsStat.reason=9; Publish(); return; }
    Config next; AcquireSRWLockShared(&apiLock); next=config; ReleaseSRWLockShared(&apiLock);
    if(initializationFailed && next.force!=1) { tsStat.reason=9; Publish(); return; }
    bool keepPrimed=primed && tCam==data;
    bool changed=next.s!=applied.s || next.mode!=applied.mode || next.err!=applied.err || next.up!=applied.up || next.time!=applied.time || next.dilate!=applied.dilate || next.probe!=applied.probe;
    applied=next; tp.S=static_cast<UINT>(next.s); tp.tErr=next.err; tp.tUp=next.up; tp.tTime=next.time; tp.mode=static_cast<UINT>(next.mode); tp.dilate=static_cast<UINT>(next.dilate); tp.probe=static_cast<UINT>(next.probe);
    if(changed) { CameraRelease(); Rest(0,false); lastSample=nextTry=0; }
    tsStat.frameMs=lastBegin?std::max(0.0,(now-lastBegin)*1000):0; lastBegin=now;
    MemoryPoll();
    if(tsbudget::Pressure(memoryKnown,memoryFree,enabled || tAtlas || smallCount)) {
        Rest(12,false); memoryBlocked=true; BigRelease();
    }
    Collect();
    ID3D11RenderTargetView* r=nullptr; ID3D11DepthStencilView* d=nullptr; D3D11_TEXTURE2D_DESC cd={}; DXGI_FORMAT fmt={};
    bool valid=Valid(data,r,d,cd,fmt);
    if(!valid) {
        Drop(r); Drop(d);
        if(tCam && tCam!=data) CameraRelease();
        Rest(7,false); Publish(); return;
    }
    bool ok=Shaders() && CameraInit(data,r,d,cd,fmt); Drop(r); Drop(d);
    if(!ok) { Release(); initializationFailed=true; Rest(9,false); allocationUntil=nextTry=now+60; Publish(); return; }
    if(keepPrimed) primed=true;
    if(killed) { tsStat.reason=6; Publish(); return; }
    if(!primed) {
        // 곡 시작(카운트다운) 때: 큰 그림을 만들고, 켠 길을 2프레임 돌려 메모리 올리기와 셰이더 첫 실행을 여기서 치른다.
        // 그 프레임의 결과는 모든 칸이 원래 해상도라(분류 초기값 1) 원래 그림과 같다.
        primed=true;
        if(next.force!=0 && MemoryStart()) {
            if(BigInit()) warmFrames=2; else AllocationFailed();
        }
    }
    if(next.force>=0) warmFrames=0;
    if(next.force==0) { if(enabled) Rest(8,false); tsStat.reason=8; }
    else if(next.force==1 && !enabled && now>=nextTry && MemoryStart()) { enabled=true; tsStat.reason=1; tsStat.transitions++; epoch++; trialN=0; lastBaseline=now; }
    if(memoryBlocked && !enabled) tsStat.reason=12;
    if(enabled && next.force<0) {
        if(tsStat.fullRatio>0.65) highFrames++; else highFrames=0;
        if(highFrames>=60) Rest(3,true);
        else if(!rebasePending && now-lastBaseline>=8) { baselineFrames=6; rebasePending=true; rebaseN=0; tsStat.reason=10; epoch++; }
        else if(rebasePending && !baselineFrames && rebaseN>=6) {
            tsStat.t0=Median(rebase,6); rebasePending=false; lastBaseline=now; epoch++;
            if(tsStat.t1>0.93*tsStat.t0) Rest(5,true); else tsStat.reason=2;
        }
        else if(rebasePending && !baselineFrames && now-lastBaseline>=10) { rebasePending=false; lastBaseline=now; epoch++; tsStat.reason=2; }
    }
    if(enabled && !baselineFrames && !tAtlas && (next.force!=1 || !MemoryStart() || !BigInit())) {
        if(tsStat.reason==11 || tsStat.reason==12) { int reason=tsStat.reason; Rest(reason,false); }
        else AllocationFailed();
    }
    tp.frame++;
    SmallPrune();
    warming=!enabled && warmFrames && tAtlas;
    QueryBegin(warming?3:enabled?(baselineFrames?2:1):0); sceneOpen=true; tsStat.scenes++;
    if((enabled && !baselineFrames) || warming) { BeginAtlas(); if(tActive && !warming) tsStat.enabledScenes++; }
    Publish();
}
static void End() {
    if(!sceneOpen) return;
    bool wasWarming=warming;
    EndAtlas(); QueryEnd(); sceneOpen=false;
    if(warming) { warming=false; if(warmFrames) warmFrames--; }
    if(enabled && baselineFrames) baselineFrames--;
    if(!wasWarming && !enabled && !killed && applied.force<0 && now>=nextTry && now-lastSample>=0.25 && !estimatePending) { Estimate(); lastSample=now; }
    Publish();
}
static void __stdcall Event(int id,void* data) {
    if(id==2) {
        now=Clock(); Release();
        // 관리 코드가 기록한 이벤트의 수명 동안만 잡은 참조. 정리 명령 뒤에 렌더 스레드에서 놓는다.
        if(data) static_cast<ID3D11Resource*>(data)->Release();
        Publish(); return;
    }
    if(id==0) Begin(data); else if(id==1) End();
}
extern "C" void* __stdcall sf_ts_event() { return reinterpret_cast<void*>(&Event); }
extern "C" void __stdcall sf_ts_config(int s,float err,float up,float time,int dilate,int probe,int mode,int force) {
    Config c; c.s=s==2?2:4; c.err=std::isfinite(err)?std::clamp(err,0.f,1.f):2.f/255; c.up=std::isfinite(up)?std::clamp(up,0.f,1.f):6.f/255; c.time=std::isfinite(time)?std::clamp(time,0.f,1.f):8.f/255;
    c.dilate=std::clamp(dilate,0,4); c.probe=std::clamp(probe,0,1024); c.mode=std::clamp(mode,0,4); c.force=std::clamp(force,-1,1);
    AcquireSRWLockExclusive(&apiLock); config=c; ReleaseSRWLockExclusive(&apiLock);
}
extern "C" void __stdcall sf_ts_status(SfTsStatus* out) { if(!out) return; AcquireSRWLockShared(&apiLock); *out=published; ReleaseSRWLockShared(&apiLock); }
