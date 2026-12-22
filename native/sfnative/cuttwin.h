// 시험 전용: 본 카메라에 가는 그리기를 전부 쌍둥이 그림에도 통째로 한 번 더 그리고, 장면 끝에서 두 그림을 픽셀마다 비교한다.
// 같은 프레임·같은 정점·같은 바탕이라, 다르면 자르기가 화면을 바꾼 것이다. 플레이 중 모든 장면에서 돌릴 수 있다. cutdraw.cpp 안에서만 쓴다
static volatile LONG cfgBase=0; static uint64_t twinTurn;   // 조사: 쌍둥이의 바탕만 다른 색으로 시작한다. 끝까지 다른 픽셀 = 바탕이 비쳐 보이는 자리. 1 장면 끝에서만(그랩이 있으면 덮인 쪽으로 틀릴 수 있다), 2 첫 그랩 직전까지만
// 3 장면마다 다른 차례 R 에서 쌍둥이를 통째로 다른 색으로 덮고, 그 뒤 첫 그랩이나 장면 끝에서 센다. 같은 픽셀 = R 까지 칠한 것이 나중에 완전히 가려지는 자리
static const UINT kBase=32; static UINT baseAt, baseSeen, baseLast, baseTurn; static bool baseDone; static UINT twinBucket[4]; static uint64_t baseSum[kBase], baseCount[kBase]; static const UINT kTwinOut=4+64*36; static double baseMap[64*36]; static uint64_t baseMapped;
static volatile LONG cfgTwin=0, cfgBreak=0;   // cfgBreak: 일부러 가위 사각형 하나를 빼서 이 검사가 잡는지 본다
static bool twinOn; static ID3D11RenderTargetView *sRtv, *twinRtv; static ID3D11DepthStencilView *sDsv, *twinDsv; static ID3D11Texture2D *twinTex, *twinDepth; static ID3D11ShaderResourceView *twinA, *twinB; static ID3D11Resource *twinFor, *twinDepthFor;
static ID3D11ComputeShader* twinCs; static ID3D11Buffer *twinCb, *twinOut, *twinRead[4]; static ID3D11UnorderedAccessView* twinUav; static bool twinBusy[4]; static uint64_t twinScene[4]; static char twinError[120];
static uint64_t twinScenes, twinBad, twinPixels, twinDraws, twinFirst, twinChecks; static UINT twinMax, twinAt, twinMost;
static void TwinFree() { twinOn=false; Drop(twinRtv); Drop(twinDsv); Drop(twinTex); Drop(twinDepth); Drop(twinA); Drop(twinB); twinFor=twinDepthFor=nullptr; }
static void TwinRelease() { TwinFree(); Drop(twinCs); Drop(twinCb); Drop(twinOut); Drop(twinUav); for(int i=0;i<4;i++) { Drop(twinRead[i]); twinBusy[i]=false; } }
static bool TwinFail(const char* why) { strcpy_s(twinError,why); TwinFree(); return false; }
static void BaseClear() { const float odd[4]={0.93f,0.17f,0.81f,0.37f}; context->ClearRenderTargetView(twinRtv,odd); }
static bool TwinReady(ID3D11RenderTargetView* rt,ID3D11DepthStencilView* ds)
{
    if(!twinCs)
    {
        if(FAILED(device->CreateComputeShader(cut_twin,sizeof(cut_twin),nullptr,&twinCs))) return TwinFail("shader"); D3D11_BUFFER_DESC d={16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; if(FAILED(device->CreateBuffer(&d,nullptr,&twinCb))) return TwinFail("cb");
        d={kTwinOut*4,D3D11_USAGE_DEFAULT,D3D11_BIND_UNORDERED_ACCESS,0,D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,4}; if(FAILED(device->CreateBuffer(&d,nullptr,&twinOut)) || FAILED(device->CreateUnorderedAccessView(twinOut,nullptr,&twinUav))) return TwinFail("out");
        d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; for(auto& r:twinRead) if(FAILED(device->CreateBuffer(&d,nullptr,&r))) return TwinFail("read");
    }
    ID3D11Resource* dr=nullptr; if(ds) ds->GetResource(&dr); const bool same=twinFor==cCam && twinDepthFor==dr && twinTex; 
    if(!same)
    {
        TwinFree(); D3D11_TEXTURE2D_DESC td; static_cast<ID3D11Texture2D*>(cCam)->GetDesc(&td); if(td.SampleDesc.Count!=1 || !(td.BindFlags&D3D11_BIND_SHADER_RESOURCE)) { Drop(dr); return TwinFail("camera texture"); }
        D3D11_RENDER_TARGET_VIEW_DESC rd; rt->GetDesc(&rd); D3D11_SHADER_RESOURCE_VIEW_DESC sd={}; sd.Format=rd.Format; sd.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels=1;
        if(FAILED(device->CreateTexture2D(&td,nullptr,&twinTex)) || FAILED(device->CreateRenderTargetView(twinTex,&rd,&twinRtv)) || FAILED(device->CreateShaderResourceView(cCam,&sd,&twinA)) || FAILED(device->CreateShaderResourceView(twinTex,&sd,&twinB))) { Drop(dr); return TwinFail("twin texture"); }
        if(dr) { D3D11_DEPTH_STENCIL_VIEW_DESC vd; ds->GetDesc(&vd); D3D11_TEXTURE2D_DESC zd; static_cast<ID3D11Texture2D*>(dr)->GetDesc(&zd); if(FAILED(device->CreateTexture2D(&zd,nullptr,&twinDepth)) || FAILED(device->CreateDepthStencilView(twinDepth,&vd,&twinDsv))) { Drop(dr); return TwinFail("twin depth"); } }
        twinFor=cCam; twinDepthFor=dr;
    }
    context->CopyResource(twinTex,cCam); if(dr) context->CopyResource(twinDepth,dr); Drop(dr); static UINT zero[kTwinOut]; zero[2]=0xffffffff; context->UpdateSubresource(twinOut,0,nullptr,zero,0,0); twinTurn=0; baseLast=baseSeen?baseSeen:baseLast; baseSeen=0; baseDone=false; baseAt=cfgBase==3?baseLast*(++baseTurn%kBase)/kBase:0; if(cfgBase && !baseAt) BaseClear(); return true;
}
// 장면 시작(함수표를 바꾸기 전)
static void TwinBegin(ID3D11RenderTargetView* rt,ID3D11DepthStencilView* ds) { twinOn=false; if(!cfgTwin) { if(twinTex) TwinFree(); return; } if(!cBound) { strcpy_s(twinError,"camera not bound"); return; } twinOn=TwinReady(rt,ds); }
template<class F> static void TwinRun(F f)   // 쌍둥이를 묶고 f 를 한 뒤 되돌린다. 상태는 게임이 묶은 그대로여야 한다
{
    auto set=reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView* const*,ID3D11DepthStencilView*)>(cOrig[33]); auto r=sRtv; auto d=sDsv;
    set(context,1,&twinRtv,d?twinDsv:nullptr); f(); set(context,1,&r,d); twinDraws++; if(++baseSeen==baseAt && cfgBase==3) BaseClear();
}
// 지금까지 그린 것을 비교해 더한다. 장면 끝, 그리고 게임이 장면 그림을 읽어 가기 직전(그랩 셰이더: 그 뒤 화면 전체를 덮으면 끝에서는 차이가 안 보인다)
static void TwinCheck(bool last=false)
{
    if(cfgBase==1 && !last) return; if(cfgBase==2 && twinTurn++) return; if(cfgBase==3) { if(baseSeen<baseAt || baseDone) return; baseDone=true; }
    auto c=context; const bool was=cBusy; cBusy=true; ID3D11RenderTargetView *rt[8]={}, *none[8]={}; ID3D11DepthStencilView* ds=nullptr; c->OMGetRenderTargets(8,rt,&ds); ID3D11ComputeShader* cs=nullptr; ID3D11ClassInstance* ci[1]; UINT n=0; c->CSGetShader(&cs,ci,&n); ID3D11ShaderResourceView* sv[2]={}; c->CSGetShaderResources(0,2,sv); ID3D11UnorderedAccessView* uv=nullptr; c->CSGetUnorderedAccessViews(0,1,&uv); ID3D11Buffer* cb=nullptr; c->CSGetConstantBuffers(0,1,&cb);
    c->OMSetRenderTargets(8,none,nullptr); const UINT size[4]={cW,cH,cfgBase==3?1u:0u,0}; c->UpdateSubresource(twinCb,0,nullptr,size,0,0);
    ID3D11ShaderResourceView *in[2]={twinA,twinB}, *no[2]={}; ID3D11UnorderedAccessView* nu=nullptr; c->CSSetShader(twinCs,nullptr,0); c->CSSetConstantBuffers(0,1,&twinCb); c->CSSetShaderResources(0,2,in); c->CSSetUnorderedAccessViews(0,1,&twinUav,nullptr); c->Dispatch((cW+7)/8,(cH+7)/8,1);
    c->CSSetUnorderedAccessViews(0,1,&nu,nullptr); c->CSSetShaderResources(0,2,no); c->CSSetShader(cs,nullptr,0); c->CSSetShaderResources(0,2,sv); c->CSSetUnorderedAccessViews(0,1,&uv,nullptr); c->CSSetConstantBuffers(0,1,&cb); c->OMSetRenderTargets(8,rt,ds); Drop(cs); Drop(sv[0]); Drop(sv[1]); Drop(uv); Drop(cb); for(auto& r:rt) Drop(r); Drop(ds); cBusy=was; twinChecks++;
}
// 장면 끝(함수표를 되돌린 뒤)
static void TwinEnd()
{
    for(int i=0;i<4;i++) if(twinBusy[i])
    {
        D3D11_MAPPED_SUBRESOURCE m; if(FAILED(context->Map(twinRead[i],0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&m))) continue; auto p=static_cast<const UINT*>(m.pData); twinScenes++;
        if(p[0]) { if(!twinBad) { twinFirst=twinScene[i]; twinAt=p[2]; } twinBad++; twinPixels+=p[0]; twinMax=std::max(twinMax,p[1]); twinMost=std::max(twinMost,p[0]); } if(cfgBase==3 && twinBucket[i]<kBase) { baseSum[twinBucket[i]]+=p[3]; baseCount[twinBucket[i]]++; if(twinBucket[i]>=kBase*3/4) { for(int k=0;k<64*36;k++) baseMap[k]+=p[4+k]; baseMapped++; } } context->Unmap(twinRead[i],0); twinBusy[i]=false;
    }
    if(!twinOn) return; TwinCheck(true); twinOn=false; int k=-1; for(int i=0;i<4;i++) if(!twinBusy[i]) k=i; if(k<0) return; context->CopyResource(twinRead[k],twinOut); twinBusy[k]=true; twinScene[k]=cs_stat.scenes; twinBucket[k]=baseSeen>=baseAt?baseTurn%kBase:kBase;
}
