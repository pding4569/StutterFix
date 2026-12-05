static void SmallDrop(SmallImage& image) {
    if(image.low) { for(auto& slot:smallLow) if(slot==image.low) slot=nullptr; smallBytes-=image.bytes; smallCount--; Drop(image.low); }
    image.bytes=0;
}
static void SmallBind(bool low) {
    if(low==smallBound) return;
    auto set=reinterpret_cast<PfSrv>(tOrig[8]);
    for(UINT i=0;i<8;i++) if(smallLow[i]) {
        if(low) smallSlots[i]->AddRef();
        set(context,i,1,low?&smallLow[i]:&smallSlots[i]);
        if(!low) smallSlots[i]->Release();
    }
    smallBound=low;
}
static bool SmallFormat(DXGI_FORMAT f,bool& srgb) {
    srgb=false;
    switch(f) {
    case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
    case DXGI_FORMAT_BC1_UNORM_SRGB: case DXGI_FORMAT_BC3_UNORM_SRGB: case DXGI_FORMAT_BC7_UNORM_SRGB: srgb=true; return true;
    case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM:
    case DXGI_FORMAT_BC1_UNORM: case DXGI_FORMAT_BC3_UNORM: case DXGI_FORMAT_BC7_UNORM: return true;
    default: return false;
    }
}
static uint64_t SmallSize(UINT w,UINT h) {
    uint64_t bytes=0;
    for(;;) { bytes+=uint64_t(w)*h*4; if(w==1 && h==1) return bytes; w=std::max(1u,w/2); h=std::max(1u,h/2); }
}
static bool SmallRoom(uint64_t bytes,ID3D11ShaderResourceView* except) {
    constexpr uint64_t limit=64*tsbudget::MB;
    if(bytes>limit) return false;
    while(smallBytes+bytes>limit) {
        auto oldest=smallImages.end();
        for(auto it=smallImages.begin();it!=smallImages.end();++it) if(it->first!=except && it->second.low &&
           (oldest==smallImages.end() || UINT(tp.frame-it->second.used)>UINT(tp.frame-oldest->second.used))) oldest=it;
        if(oldest==smallImages.end()) return false;
        // 슬롯에 빌려 둔 작은 그림 주소도 무효화한다. 원본은 계속 문맥에 묶여 있다.
        for(auto& slot:smallLow) if(slot==oldest->second.low) slot=nullptr;
        SmallDrop(oldest->second);
    }
    return true;
}
static bool SmallBuild(ID3D11ShaderResourceView* source,const D3D11_TEXTURE2D_DESC& input,bool srgb,SmallImage& image) {
    UINT w=(input.Width+3)/4,h=(input.Height+3)/4;
    uint64_t bytes=SmallSize(w,h);
    SmallDrop(image);
    if(!SmallRoom(bytes,source)) return false;
    if(!smallPS && FAILED(device->CreatePixelShader(ts_smallReduce,sizeof(ts_smallReduce),nullptr,&smallPS))) return false;
    if(!smallCB) { D3D11_BUFFER_DESC bd={16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; if(FAILED(device->CreateBuffer(&bd,nullptr,&smallCB))) return false; }
    D3D11_TEXTURE2D_DESC d={}; d.Width=w; d.Height=h; d.ArraySize=d.SampleDesc.Count=1;
    d.Format=srgb?DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:DXGI_FORMAT_R8G8B8A8_UNORM;
    d.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
    ID3D11Texture2D* tex=nullptr; ID3D11ShaderResourceView* all=nullptr;
    if(FAILED(device->CreateTexture2D(&d,nullptr,&tex))) return false;
    bool wasBusy=tBusy; tBusy=true;
    SpSave save={}; save.Get(); bool ok=true;
    tex->GetDesc(&d);
    for(UINT mip=0;mip<d.MipLevels && ok;mip++) {
        ID3D11RenderTargetView* r=nullptr; ID3D11ShaderResourceView* previous=nullptr;
        D3D11_RENDER_TARGET_VIEW_DESC rd={}; rd.Format=d.Format; rd.ViewDimension=D3D11_RTV_DIMENSION_TEXTURE2D; rd.Texture2D.MipSlice=mip;
        ok=SUCCEEDED(device->CreateRenderTargetView(tex,&rd,&r));
        if(mip && ok) { D3D11_SHADER_RESOURCE_VIEW_DESC sd={}; sd.Format=d.Format; sd.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MostDetailedMip=mip-1; sd.Texture2D.MipLevels=1;
            ok=SUCCEEDED(device->CreateShaderResourceView(tex,&sd,&previous)); }
        if(ok) {
            context->OMSetRenderTargets(0,nullptr,nullptr);
            ID3D11ShaderResourceView* in=mip?previous:source;
            context->PSSetShaderResources(0,1,&in); context->OMSetRenderTargets(1,&r,nullptr);
            context->OMSetBlendState(tOpaque,nullptr,0xffffffff); context->OMSetDepthStencilState(tDsOff,0);
            UINT args[4]={mip?2u:4u,0,0,0}; context->UpdateSubresource(smallCB,0,nullptr,args,0,0);
            TwoPass(smallPS,0,0,float(w),float(h),smallCB);
        }
        Drop(previous); Drop(r); w=std::max(1u,w/2); h=std::max(1u,h/2);
    }
    context->OMSetRenderTargets(0,nullptr,nullptr); ID3D11ShaderResourceView* empty=nullptr; context->PSSetShaderResources(0,1,&empty);
    if(ok) ok=SUCCEEDED(device->CreateShaderResourceView(tex,nullptr,&all));
    save.Put(); tBusy=wasBusy; Drop(tex);
    if(ok) { image.low=all; image.bytes=bytes; image.built=now; smallBytes+=bytes; smallCount++; } else Drop(all);
    return ok;
}
static ID3D11ShaderResourceView* SmallFor(ID3D11ShaderResourceView* view) {
    if(!view) return nullptr;
    auto found=smallImages.find(view); uint64_t tag=0; UINT size=sizeof(tag);
    bool tagged=SUCCEEDED(view->GetPrivateData(smallViewTag,&size,&tag));
    if(found!=smallImages.end() && (!tagged || tag!=found->second.tag)) { SmallDrop(found->second); smallImages.erase(found); found=smallImages.end(); }
    D3D11_SHADER_RESOURCE_VIEW_DESC vd={}; view->GetDesc(&vd);
    bool srgb=false;
    if(vd.ViewDimension!=D3D11_SRV_DIMENSION_TEXTURE2D || vd.Texture2D.MostDetailedMip || !SmallFormat(vd.Format,srgb)) return nullptr;
    ID3D11Resource* resource=nullptr; view->GetResource(&resource);
    uint64_t resourceTag=0; size=sizeof(resourceTag); float ratio=0;
    bool resourceTagged=SUCCEEDED(resource->GetPrivateData(smallResourceTag,&size,&resourceTag));
    AcquireSRWLockExclusive(&apiLock); auto ri=smallRatios.find(resource);
    if(ri!=smallRatios.end() && resourceTagged && ri->second.tag==resourceTag) ratio=ri->second.ratio;
    ReleaseSRWLockExclusive(&apiLock);
    if(ratio<0.6f) { if(found!=smallImages.end()) SmallDrop(found->second); Drop(resource); return nullptr; }
    ID3D11Texture2D* tex=nullptr; D3D11_TEXTURE2D_DESC d={};
    if(SUCCEEDED(resource->QueryInterface(__uuidof(ID3D11Texture2D),reinterpret_cast<void**>(&tex)))) tex->GetDesc(&d);
    Drop(tex); Drop(resource);
    bool resourceSrgb=false;
    if(d.MipLevels!=1 || d.ArraySize!=1 || d.Width<512 || d.Height<512 || d.SampleDesc.Count!=1 ||
       (d.BindFlags&(D3D11_BIND_RENDER_TARGET|D3D11_BIND_UNORDERED_ACCESS|D3D11_BIND_DEPTH_STENCIL)) ||
       (!SmallFormat(d.Format,resourceSrgb) && d.Format!=DXGI_FORMAT_R8G8B8A8_TYPELESS && d.Format!=DXGI_FORMAT_B8G8R8A8_TYPELESS &&
        d.Format!=DXGI_FORMAT_BC1_TYPELESS && d.Format!=DXGI_FORMAT_BC3_TYPELESS && d.Format!=DXGI_FORMAT_BC7_TYPELESS)) return nullptr;
    if(found==smallImages.end()) {
        SmallImage image; AcquireSRWLockExclusive(&apiLock); image.tag=++smallSerial; ReleaseSRWLockExclusive(&apiLock);
        if(FAILED(view->SetPrivateData(smallViewTag,sizeof(image.tag),&image.tag))) return nullptr;
        image.resourceTag=resourceTag; found=smallImages.emplace(view,image).first;
    }
    auto& image=found->second; image.used=tp.frame;
    if(image.resourceTag!=resourceTag) { SmallDrop(image); image.resourceTag=resourceTag; }
    if((!image.low || now-image.built>=2) && tp.frame>=smallBuildFrame) {
        // 요청된 큰 그림은 다음 프레임 하나도 비워 둔다. 한 프레임 한 장을 넘기지 않는다.
        smallBuildFrame=tp.frame+(uint64_t(d.Width)*d.Height>2048ull*2048?2:1);
        SmallBuild(view,d,srgb,image);
    }
    for(UINT i=0;i<8;i++) if(smallSlots[i]==view) smallLow[i]=image.low;
    return image.low;
}
static void SmallSet(UINT start,UINT count,ID3D11ShaderResourceView* const* views) {
    // 꺼 둔다: 곡 중에 2초마다 큰 그림의 축소본(최대 64MB)을 새로 만들어 끊김 후보였고 이득은 약 0.7%였다.
    if(!kSmallImages) return;
    for(UINT i=start;i<8 && i-start<count;i++) { smallSlots[i]=views?views[i-start]:nullptr; smallLow[i]=SmallFor(smallSlots[i]); }
}
static void SmallSlotsBegin() {
    if(!kSmallImages) return;
    ID3D11ShaderResourceView* slots[8]={}; context->PSGetShaderResources(0,8,slots);
    SmallSet(0,8,slots); for(auto& p:slots) Drop(p);
}
static void SmallSlotsEnd() { SmallBind(false); memset(smallSlots,0,sizeof(smallSlots)); memset(smallLow,0,sizeof(smallLow)); }
static void SmallPrune() {
    for(auto it=smallImages.begin();it!=smallImages.end();) {
        if(UINT(tp.frame-it->second.used)>=300) { SmallDrop(it->second); it=smallImages.erase(it); } else ++it;
    }
}
static void SmallRelease() {
    SmallSlotsEnd(); for(auto& pair:smallImages) SmallDrop(pair.second); smallImages.clear(); smallBuildFrame=0;
}
static void SmallShutdown() {
    SmallRelease(); Drop(smallPS); Drop(smallCB);
    // 준비 API는 메인 스레드, 정리 이벤트는 렌더 큐에서 온다. 약한 등록 표를 여기서
    // 지우면 이미 끝난 새 준비의 등록까지 지울 수 있다. 표는 8192개로 제한되고
    // GPU/COM 참조가 없으며, 다음 준비의 새 PrivateData 표식으로 수명을 구분한다.
}
extern "C" void __stdcall sf_ts_texture(void* ptr,float ratio) {
    if(!ptr) return;
    auto resource=static_cast<ID3D11Resource*>(ptr);
    AcquireSRWLockExclusive(&apiLock);
    auto it=smallRatios.find(resource);
    // 제거 때도 원본은 건드리지 않는다. 표식만 남겨 주소가 재사용되어도 다시 허용하지 않는다.
    if(it!=smallRatios.end()) { it->second.ratio=std::isfinite(ratio) && ratio>0?ratio:0; it->second.serial=++smallSerial; }
    ReleaseSRWLockExclusive(&apiLock);
}
extern "C" void __stdcall sf_ts_prepare_texture(void* ptr) {
    if(!ptr) return;
    auto resource=static_cast<ID3D11Resource*>(ptr);
    AcquireSRWLockExclusive(&apiLock);
    uint64_t tag=++smallSerial;
    if(SUCCEEDED(resource->SetPrivateData(smallResourceTag,sizeof(tag),&tag))) smallRatios[resource]={tag,0,++smallSerial};
    if(smallRatios.size()>8192) { auto oldest=smallRatios.begin(); for(auto it=smallRatios.begin();it!=smallRatios.end();++it) if(it->second.serial<oldest->second.serial) oldest=it; smallRatios.erase(oldest); }
    ReleaseSRWLockExclusive(&apiLock);
}
