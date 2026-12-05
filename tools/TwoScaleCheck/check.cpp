// 창이나 Present 없이 실제 제품 DLL의 렌더 이벤트를 검증한다.
#define NOMINMAX
#include <windows.h>
#include <tlhelp32.h>
#include <d3d11.h>
#include <d3d11sdklayers.h>
#include <d3dcompiler.h>
#include <dxgi1_4.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>
#include <vector>
#include <algorithm>
#include <stdexcept>
#include "../../native/sfnative/twoscale.h"
#include "../../native/sfnative/twoscale_budget.h"

template<class T> static void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
static void Check(bool ok,const char* text) { if(!ok) throw std::runtime_error(text); }
static void HR(HRESULT h) { if(FAILED(h)) { char s[80]; sprintf_s(s,"HRESULT %08lx",static_cast<unsigned long>(h)); throw std::runtime_error(s); } }
static bool Game() {
    HANDLE s=CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0); if(s==INVALID_HANDLE_VALUE) return true;
    PROCESSENTRY32W p={}; p.dwSize=sizeof(p); bool found=false;
    if(Process32FirstW(s,&p)) do { if(_wcsicmp(p.szExeFile,L"A Dance of Fire and Ice.exe")==0) { found=true; break; } } while(Process32NextW(s,&p));
    CloseHandle(s); return found;
}
static const char* shader=R"(
cbuffer P:register(b0) { float4 color; float detail; float w; float h; float pad; };
struct V { float4 pos:SV_Position; float2 uv:TEXCOORD; };
V vs(uint id:SV_VertexID) {
  float2 q[6]={float2(-1,-1),float2(-1,1),float2(1,-1),float2(1,-1),float2(-1,1),float2(1,1)};
  V v; v.pos=float4(q[id%6],0.5,1); v.uv=q[id%6]*float2(.5,-.5)+.5; return v;
}
V fromBuffer(float4 pos:POSITION,float2 uv:TEXCOORD) { V v; v.pos=pos; v.uv=uv; return v; }
[maxvertexcount(3)] void gs(triangle V v[3],inout TriangleStream<V> s) { s.Append(v[0]);s.Append(v[1]);s.Append(v[2]); }
float4 ps(V v):SV_Target {
  float f=detail!=0?(((uint)(v.uv.x*w)^(uint)(v.uv.y*h))&1):1;
  return float4(color.rgb*(detail!=0?f:0.7+v.uv.x*0.2),color.a);
}
Texture2D<float4> picture:register(t0);
Texture2D<float4> picture7:register(t7);
SamplerState linearSampler:register(s0);
float4 textured(V v):SV_Target { return (picture.SampleLevel(linearSampler,v.uv,0)+picture7.SampleLevel(linearSampler,v.uv,0))*.5; }
)";
// 제품에는 시험 시계/내보내기를 더하지 않는다. 독립 장치의 COM 표만 수명 안에서 바꾸고 복원한다.
static void* PatchSlot(void** slot,void* value) {
    DWORD before=0,ignored=0; Check(VirtualProtect(slot,sizeof(void*),PAGE_READWRITE,&before)!=0,"시험 함수표 쓰기 실패");
    void* old=InterlockedExchangePointer(slot,value);
    Check(VirtualProtect(slot,sizeof(void*),before,&ignored)!=0,"시험 함수표 보호 복원 실패"); return old;
}
struct DeviceProbe {
    void** slot; void* original; UINT height; unsigned atlasCalls=0; bool failAtlas=false;
    inline static DeviceProbe* active=nullptr;
    static HRESULT __stdcall Create(ID3D11Device* d,const D3D11_TEXTURE2D_DESC* desc,const D3D11_SUBRESOURCE_DATA* data,ID3D11Texture2D** out) {
        auto& p=*active;
        if(desc->Height>p.height && (desc->BindFlags&D3D11_BIND_RENDER_TARGET)) {
            p.atlasCalls++; if(p.failAtlas) { if(out) *out=nullptr; return E_OUTOFMEMORY; }
        }
        using Fn=HRESULT(__stdcall*)(ID3D11Device*,const D3D11_TEXTURE2D_DESC*,const D3D11_SUBRESOURCE_DATA*,ID3D11Texture2D**);
        return reinterpret_cast<Fn>(p.original)(d,desc,data,out);
    }
    DeviceProbe(ID3D11Device* d,UINT h):slot(*reinterpret_cast<void***>(d)+5),height(h) {
        Check(!active,"중첩 장치 시험"); active=this; original=PatchSlot(slot,reinterpret_cast<void*>(&Create));
    }
    ~DeviceProbe() { PatchSlot(slot,original); active=nullptr; }
};
struct MemoryProbe {
    IDXGIAdapter3* adapter=nullptr; void** slot=nullptr; void* original=nullptr; bool pressure=false;
    inline static MemoryProbe* active=nullptr;
    static HRESULT __stdcall Query(IDXGIAdapter3*,UINT,DXGI_MEMORY_SEGMENT_GROUP,DXGI_QUERY_VIDEO_MEMORY_INFO* out) {
        *out={}; out->Budget=4ull*1024*1024*1024; out->CurrentUsage=active->pressure?out->Budget-100ull*1024*1024:0; return S_OK;
    }
    MemoryProbe(ID3D11Device* d) {
        IDXGIDevice* dx=nullptr; IDXGIAdapter* a=nullptr; HR(d->QueryInterface(__uuidof(IDXGIDevice),reinterpret_cast<void**>(&dx))); HR(dx->GetAdapter(&a));
        HRESULT hr=a->QueryInterface(__uuidof(IDXGIAdapter3),reinterpret_cast<void**>(&adapter)); Drop(a); Drop(dx); HR(hr);
        Check(!active,"중첩 메모리 시험"); slot=*reinterpret_cast<void***>(adapter)+14; active=this; original=PatchSlot(slot,reinterpret_cast<void*>(&Query));
    }
    ~MemoryProbe() { PatchSlot(slot,original); active=nullptr; Drop(adapter); }
};
struct Fixture {
    ID3D11Device* d=nullptr; ID3D11DeviceContext* c=nullptr; ID3D11InfoQueue* info=nullptr;
    ID3D11Texture2D *tex=nullptr,*depth=nullptr,*other=nullptr,*snap=nullptr,*region=nullptr,*staging=nullptr;
    ID3D11RenderTargetView *rt=nullptr,*otherR=nullptr; ID3D11DepthStencilView* ds=nullptr;
    ID3D11VertexShader *vs=nullptr,*bufferVS=nullptr; ID3D11PixelShader* ps=nullptr; ID3D11GeometryShader* gs=nullptr;
    ID3D11InputLayout* layout=nullptr; ID3D11Buffer *cb=nullptr,*idx=nullptr,*ind=nullptr,*indexedInd=nullptr,*so=nullptr;
    ID3D11BlendState* blend=nullptr; ID3D11DepthStencilState* zstate=nullptr; ID3D11RasterizerState* raster=nullptr;
    using Event=void(__stdcall*)(int,void*); Event event=nullptr;
    using Config=void(__stdcall*)(int,float,float,float,int,int,int,int); Config config=nullptr;
    using Status=void(__stdcall*)(SfTsStatus*); Status status=nullptr;
    using Texture=void(__stdcall*)(void*,float); Texture textureRatio=nullptr;
    using PrepareTexture=void(__stdcall*)(void*); PrepareTexture prepareTexture=nullptr;
    UINT W=2560,H=1600; bool debug=false;
    void** original=nullptr;
    ID3DBlob* Compile(const char* entry,const char* target) {
        ID3DBlob *b=nullptr,*e=nullptr; HRESULT h=D3DCompile(shader,strlen(shader),nullptr,nullptr,nullptr,entry,target,D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&b,&e);
        if(e) { if(FAILED(h)) fputs(static_cast<const char*>(e->GetBufferPointer()),stderr); e->Release(); } HR(h); return b;
    }
    Fixture(HMODULE dll) {
        auto get=reinterpret_cast<void*(__stdcall*)()>(GetProcAddress(dll,"sf_ts_event")); Check(get!=nullptr,"sf_ts_event 없음");
        event=reinterpret_cast<Event>(get()); config=reinterpret_cast<Config>(GetProcAddress(dll,"sf_ts_config")); status=reinterpret_cast<Status>(GetProcAddress(dll,"sf_ts_status")); Check(config && status,"내보내기 없음");
        textureRatio=reinterpret_cast<Texture>(GetProcAddress(dll,"sf_ts_texture")); Check(textureRatio!=nullptr,"sf_ts_texture 없음");
        prepareTexture=reinterpret_cast<PrepareTexture>(GetProcAddress(dll,"sf_ts_prepare_texture")); Check(prepareTexture!=nullptr,"sf_ts_prepare_texture 없음");
        D3D_FEATURE_LEVEL level; HRESULT h=D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,D3D11_CREATE_DEVICE_DEBUG,nullptr,0,D3D11_SDK_VERSION,&d,&level,&c);
        debug=SUCCEEDED(h); if(!debug) HR(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,nullptr,0,D3D11_SDK_VERSION,&d,&level,&c));
        if(debug) HR(d->QueryInterface(__uuidof(ID3D11InfoQueue),reinterpret_cast<void**>(&info)));
        IDXGIDevice* dx=nullptr; IDXGIAdapter* ad=nullptr; HR(d->QueryInterface(__uuidof(IDXGIDevice),reinterpret_cast<void**>(&dx))); HR(dx->GetAdapter(&ad)); DXGI_ADAPTER_DESC desc={}; ad->GetDesc(&desc); printf("GPU=%ls debug=%d\n",desc.Description,debug?1:0); Drop(ad); Drop(dx);
        original=*reinterpret_cast<void***>(c);
        ID3DBlob* b=Compile("vs","vs_5_0"); HR(d->CreateVertexShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&vs)); Drop(b);
        b=Compile("ps","ps_5_0"); HR(d->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&ps)); Drop(b);
        b=Compile("gs","gs_5_0"); D3D11_SO_DECLARATION_ENTRY de[2]={{0,"SV_Position",0,0,4,0},{0,"TEXCOORD",0,0,2,0}}; UINT stride=24;
        HR(d->CreateGeometryShaderWithStreamOutput(b->GetBufferPointer(),b->GetBufferSize(),de,2,&stride,1,D3D11_SO_NO_RASTERIZED_STREAM,nullptr,&gs)); Drop(b);
        b=Compile("fromBuffer","vs_5_0"); HR(d->CreateVertexShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&bufferVS));
        D3D11_INPUT_ELEMENT_DESC il[2]={{"POSITION",0,DXGI_FORMAT_R32G32B32A32_FLOAT,0,0,D3D11_INPUT_PER_VERTEX_DATA,0},{"TEXCOORD",0,DXGI_FORMAT_R32G32_FLOAT,0,16,D3D11_INPUT_PER_VERTEX_DATA,0}};
        HR(d->CreateInputLayout(il,2,b->GetBufferPointer(),b->GetBufferSize(),&layout)); Drop(b);
        D3D11_BUFFER_DESC bd={32,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; HR(d->CreateBuffer(&bd,nullptr,&cb));
        UINT indices[6]={0,1,2,3,4,5}; bd.ByteWidth=24; bd.BindFlags=D3D11_BIND_INDEX_BUFFER; D3D11_SUBRESOURCE_DATA data={indices,0,0}; HR(d->CreateBuffer(&bd,&data,&idx));
        UINT args[5]={6,1,0,0,0}; bd.ByteWidth=20; bd.BindFlags=0; bd.MiscFlags=D3D11_RESOURCE_MISC_DRAWINDIRECT_ARGS; data.pSysMem=args;
        HR(d->CreateBuffer(&bd,&data,&indexedInd)); HR(d->CreateBuffer(&bd,&data,&ind));
        bd.ByteWidth=6*24; bd.BindFlags=D3D11_BIND_VERTEX_BUFFER|D3D11_BIND_STREAM_OUTPUT; bd.MiscFlags=0; HR(d->CreateBuffer(&bd,nullptr,&so));
        D3D11_BLEND_DESC bl={}; auto& a=bl.RenderTarget[0]; a.BlendEnable=TRUE; a.SrcBlend=D3D11_BLEND_SRC_ALPHA; a.DestBlend=D3D11_BLEND_INV_SRC_ALPHA; a.BlendOp=D3D11_BLEND_OP_ADD; a.SrcBlendAlpha=D3D11_BLEND_ONE; a.DestBlendAlpha=D3D11_BLEND_INV_SRC_ALPHA; a.BlendOpAlpha=D3D11_BLEND_OP_ADD; a.RenderTargetWriteMask=15;
        HR(d->CreateBlendState(&bl,&blend));
        D3D11_DEPTH_STENCIL_DESC zd={}; zd.DepthEnable=TRUE; zd.DepthFunc=D3D11_COMPARISON_GREATER_EQUAL; zd.DepthWriteMask=D3D11_DEPTH_WRITE_MASK_ZERO; HR(d->CreateDepthStencilState(&zd,&zstate));
        D3D11_RASTERIZER_DESC rd={}; rd.FillMode=D3D11_FILL_SOLID; rd.CullMode=D3D11_CULL_NONE; rd.DepthClipEnable=TRUE; HR(d->CreateRasterizerState(&rd,&raster));
        c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); c->VSSetShader(vs,nullptr,0); c->GSSetShader(gs,nullptr,0); UINT offset=0; c->SOSetTargets(1,&so,&offset); c->Draw(6,0); c->SOSetTargets(0,nullptr,nullptr); c->GSSetShader(nullptr,nullptr,0);
        Targets(2560,1600);
    }
    void Targets(UINT w,UINT h,DXGI_FORMAT format=DXGI_FORMAT_R8G8B8A8_UNORM) {
        event(2,nullptr); c->ClearState(); Drop(rt); Drop(ds); Drop(tex); Drop(depth); Drop(otherR); Drop(other); Drop(snap); Drop(region); Drop(staging);
        W=w; H=h; D3D11_TEXTURE2D_DESC t={}; t.Width=w;t.Height=h;t.MipLevels=t.ArraySize=t.SampleDesc.Count=1;t.Format=format;t.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
        HR(d->CreateTexture2D(&t,nullptr,&tex)); HR(d->CreateRenderTargetView(tex,nullptr,&rt)); HR(d->CreateTexture2D(&t,nullptr,&other)); HR(d->CreateRenderTargetView(other,nullptr,&otherR));
        t.BindFlags=0; HR(d->CreateTexture2D(&t,nullptr,&snap)); HR(d->CreateTexture2D(&t,nullptr,&region));
        t.Usage=D3D11_USAGE_STAGING; t.CPUAccessFlags=D3D11_CPU_ACCESS_READ; HR(d->CreateTexture2D(&t,nullptr,&staging));
        t.Usage=D3D11_USAGE_DEFAULT; t.CPUAccessFlags=0; t.Format=DXGI_FORMAT_D24_UNORM_S8_UINT; t.BindFlags=D3D11_BIND_DEPTH_STENCIL; HR(d->CreateTexture2D(&t,nullptr,&depth)); HR(d->CreateDepthStencilView(depth,nullptr,&ds));
    }
    void Setup() {
        c->OMSetRenderTargets(1,&rt,ds); float bg[4]={.07f,.11f,.13f,1}; c->ClearRenderTargetView(rt,bg); c->ClearDepthStencilView(ds,D3D11_CLEAR_DEPTH|D3D11_CLEAR_STENCIL,0,0);
        D3D11_VIEWPORT vp={0,0,float(W),float(H),0,1}; c->RSSetViewports(1,&vp); D3D11_RECT sc={0,0,static_cast<LONG>(W),static_cast<LONG>(H)}; c->RSSetScissorRects(1,&sc); c->RSSetState(raster);
        c->IASetInputLayout(nullptr); c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); c->IASetIndexBuffer(idx,DXGI_FORMAT_R32_UINT,0); c->VSSetShader(vs,nullptr,0); c->PSSetShader(ps,nullptr,0); c->GSSetShader(nullptr,nullptr,0); c->PSSetConstantBuffers(0,1,&cb); c->OMSetBlendState(blend,nullptr,~0u); c->OMSetDepthStencilState(zstate,0);
    }
    void Draw(int i,bool detail,bool indirect) {
        float p[8]={.1f+float(i%5)*.12f,.17f+float(i%3)*.11f,.35f,.16f,detail?1.f:0.f,float(W),float(H),0}; c->UpdateSubresource(cb,0,nullptr,p,0,0);
        switch(indirect?i%7:1) {
        case 0:c->DrawIndexed(6,0,0);break;
        case 1:c->Draw(6,0);break;
        case 2:c->DrawIndexedInstanced(6,1,0,0,0);break;
        case 3:c->DrawInstanced(6,1,0,0);break;
        case 4:c->DrawIndexedInstancedIndirect(indexedInd,0);break;
        case 5:c->DrawInstancedIndirect(ind,0);break;
        case 6: { UINT stride=24,offset=0; c->IASetInputLayout(layout); c->IASetVertexBuffers(0,1,&so,&stride,&offset); c->VSSetShader(bufferVS,nullptr,0); c->DrawAuto(); c->IASetInputLayout(nullptr); c->VSSetShader(vs,nullptr,0); break; }
        }
    }
    void Frame(bool events,bool detail=false,bool foreign=false,bool indirect=true,int layers=70) {
        Check(!Game(),"시험 중 게임이 시작됨: GPU 시험 중단"); Setup();
        if(events) event(0,tex);
        for(int i=0;i<layers;i++) {
            Draw(i,detail,indirect);
            if(i==27) { c->CopyResource(snap,tex); D3D11_BOX b={0,0,0,W,H,1}; c->CopySubresourceRegion(region,0,0,0,0,tex,0,&b); }
            if(foreign && i==38) {
                c->OMSetRenderTargets(1,&otherR,ds); Draw(i,true,false); c->OMSetRenderTargets(1,&rt,ds);
            }
        }
        if(events) event(1,tex);
        Check(*reinterpret_cast<void***>(c)==original,"프레임 끝 함수표 복원 실패");
    }
    std::vector<unsigned char> Read(ID3D11Texture2D* t) {
        c->CopyResource(staging,t); D3D11_MAPPED_SUBRESOURCE m={}; HR(c->Map(staging,0,D3D11_MAP_READ,0,&m)); std::vector<unsigned char> a(size_t(W)*H*4);
        for(UINT y=0;y<H;y++) memcpy(a.data()+size_t(y)*W*4,static_cast<unsigned char*>(m.pData)+size_t(y)*m.RowPitch,size_t(W)*4);
        c->Unmap(staging,0); return a;
    }
    void Equal(const std::vector<unsigned char>& a,ID3D11Texture2D* t,const char* label) {
        auto b=Read(t); size_t mismatch=0; unsigned mx=0; for(size_t i=0;i<a.size();i++) { mismatch+=a[i]!=b[i]; mx=std::max(mx,static_cast<unsigned>(abs(int(a[i])-int(b[i])))); }
        printf("%s bytes=%zu mismatch=%zu maxRGBA=%u\n",label,a.size(),mismatch,mx); Check(mismatch==0,label);
    }
    void Quality(const std::vector<unsigned char>& a) {
        auto b=Read(tex); unsigned mx=0; double sq=0;
        for(size_t i=0;i<a.size();i++) { int e=int(a[i])-int(b[i]); mx=std::max(mx,static_cast<unsigned>(abs(e))); sq+=e*e; }
        double mse=sq/double(a.size()); printf("보통 모드 화질 maxRGBA=%u MSE=%.7f PSNR_RGBA=%.4f dB\n",mx,mse,mse?10*log10(255.*255./mse):999.);
        Check(mx<=3,"보통 모드 maxRGBA 3 초과");
    }
    void Unsupported() {
        Setup(); c->OMSetRenderTargets(1,&rt,nullptr); event(0,tex); Check(*reinterpret_cast<void***>(c)==original && Stat().reason==7,"깊이 없음 우회 실패"); event(1,tex);
        Setup(); D3D11_VIEWPORT vp={1,0,float(W-1),float(H),0,1}; c->RSSetViewports(1,&vp); event(0,tex); Check(*reinterpret_cast<void***>(c)==original && Stat().reason==7,"부분 뷰포트 우회 실패"); event(1,tex);
        Setup(); event(0,other); Check(*reinterpret_cast<void***>(c)==original && Stat().reason==7 && Stat().cameraRefs==0,"다른 camRT 우회와 이전 참조 해제 실패"); event(1,other);
        puts("미지원 대상 깊이 없음/부분 뷰포트/다른 camRT 우회 통과"); event(2,nullptr);
    }
    SfTsStatus Stat() { SfTsStatus s={}; status(&s); return s; }
    void SmallPictures() {
        Targets(803,607);
        ID3D11PixelShader* sample=nullptr; ID3D11SamplerState* sampler=nullptr;
        auto code=Compile("textured","ps_5_0"); HR(d->CreatePixelShader(code->GetBufferPointer(),code->GetBufferSize(),nullptr,&sample)); Drop(code);
        D3D11_SAMPLER_DESC sd={}; sd.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR; sd.AddressU=sd.AddressV=sd.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP; sd.MaxLOD=D3D11_FLOAT32_MAX;
        HR(d->CreateSamplerState(&sd,&sampler));
        for(auto format:{DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_B8G8R8A8_UNORM_SRGB}) {
            D3D11_TEXTURE2D_DESC td={}; td.Width=td.Height=512; td.MipLevels=td.ArraySize=td.SampleDesc.Count=1; td.Format=format; td.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            std::vector<unsigned char> pixels(512*512*4,127);
            D3D11_SUBRESOURCE_DATA data={pixels.data(),512*4,0}; ID3D11Texture2D* source=nullptr;
            HR(d->CreateTexture2D(&td,&data,&source)); ID3D11ShaderResourceView* view=nullptr; HR(d->CreateShaderResourceView(source,nullptr,&view));
            auto frame=[&](bool events) {
                Check(!Game(),"시험 중 게임이 시작됨: GPU 시험 중단"); Setup();
                c->PSSetShader(sample,nullptr,0); c->PSSetSamplers(0,1,&sampler);
                c->PSSetShaderResources(0,1,&view); c->PSSetShaderResources(7,1,&view);
                if(events) event(0,tex);
                c->PSSetShaderResources(0,1,&view); c->PSSetShaderResources(7,1,&view);
                for(int i=0;i<3;i++) c->Draw(6,0);
                if(events) event(1,tex);
                ID3D11ShaderResourceView* slots[8]={}; c->PSGetShaderResources(0,8,slots);
                Check(slots[0]==view && slots[7]==view,"작은 그림 비활성 슬롯 복원 실패"); for(auto& v:slots) Drop(v);
                Check(!Stat().smallCount && Stat().smallMB==0,"꺼진 작은 그림이 생성됨");
            };
            frame(false); auto expected=Read(tex);
            prepareTexture(source); textureRatio(source,1);
            config(4,3.f/255,9.f/255,8.f/255,1,32,2,1);
            for(int i=0;i<3;i++) frame(true);
            Equal(expected,tex,"작은 그림 비활성 mode2");
            config(4,3.f/255,9.f/255,8.f/255,1,32,3,1);
            textureRatio(source,0); for(int i=0;i<3;i++) frame(true); auto low=Read(tex);
            textureRatio(source,1); for(int i=0;i<3;i++) frame(true); Equal(low,tex,"작은 그림 등록 무시 mode3");
            c->ClearState(); Drop(view); Check(source->Release()==0,"꺼진 작은 그림 원본 참조 누수"); source=nullptr;
            event(2,nullptr); Check(!Stat().resources,"작은 그림 비활성 정리 누수");
        }
        Drop(sample); Drop(sampler); Errors();
        puts("PASS small disabled: exports/slots/count=0/MB=0/source refs=0");
    }
    void Warmup() {
        for(int scale:{2,4}) for(auto format:{DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_B8G8R8A8_UNORM,DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,DXGI_FORMAT_B8G8R8A8_UNORM_SRGB}) {
            Targets(803,607,format);
            config(scale,2.f/255,6.f/255,8.f/255,1,16,0,0);
            Frame(true); unsigned without=Stat().resources; event(2,nullptr);
            Frame(false); auto expected=Read(tex), mid=Read(snap), copied=Read(region);
            config(scale,2.f/255,6.f/255,8.f/255,1,16,0,-1);
            Setup(); event(0,tex); auto first=Stat();
            printf("prime scale=%d format=%u resources=%u/%u\n",scale,unsigned(format),first.resources,without);
            Check(first.resources==without+7 && !first.enabled && !first.enabledScenes,"첫 자동 Begin에서 큰 그림 미리 만들기 실패");
            for(int i=0;i<70;i++) {
                Draw(i,false,true);
                if(i==27) { c->CopyResource(snap,tex); D3D11_BOX box={0,0,0,W,H,1}; c->CopySubresourceRegion(region,0,0,0,0,tex,0,&box); }
            }
            event(1,tex); Equal(expected,tex,"데우기 1 바이트 일치"); Equal(mid,snap,"데우기 1 중간 복사"); Equal(copied,region,"데우기 1 영역 복사");
            Sleep(300); // 첫 End의 Estimate가 두 번째 분류를 바꿀 수 있던 경로.
            Frame(true); Equal(expected,tex,"데우기 2 바이트 일치"); Equal(mid,snap,"데우기 2 중간 복사"); Equal(copied,region,"데우기 2 영역 복사");
            Setup(); event(0,tex); auto second=Stat(); event(1,tex);
            Check(!second.enabledScenes && !second.samples && second.t0==0 && second.t1==0 && second.fullRatio==1,"데우기 측정/분류 오염");
            Check(*reinterpret_cast<void***>(c)==original,"데우기 함수표 복원 실패");
            event(2,nullptr); Errors();
        }
        Targets(803,607); config(4,2.f/255,6.f/255,8.f/255,1,16,0,-1);
        Frame(true); Read(tex); Frame(true); Read(tex);
        config(4,2.f/255,6.f/255,8.f/255,1,16,0,0); Frame(true); Read(tex);
        unsigned retained=Stat().resources;
        puts("idle retention: waiting 31.1 real seconds"); fflush(stdout);
        Sleep(31100); Frame(true); Read(tex);
        Check(Stat().resources==retained,"31초 쉬는 동안 큰 그림 반환됨");
        event(2,nullptr); Errors();
        // 데우기 중 놓침은 이후 force와 설정 변경으로도 되살리지 않는다.
        config(4,2.f/255,6.f/255,8.f/255,1,16,0,-1); Setup(); event(0,tex);
        *reinterpret_cast<void***>(c)=original; Draw(0,false,false); event(1,tex);
        Check(Stat().missed==1 && Stat().reason==6,"데우기 놓침 중단 실패");
        config(2,2.f/255,6.f/255,8.f/255,1,16,0,1); Frame(true);
        Check(!Stat().enabled && Stat().reason==6,"설정/강제 켬이 놓친 세션 재시작");
        event(2,nullptr); Errors();
        puts("PASS automatic first Begin / two exact warm frames / sample exclusion / 31s retention / warm missed");
    }
    void AllocationFailure() {
        // 카메라는 유효하나 위아래 아틀라스는 D3D11의 16384 높이를 넘는다.
        Targets(16,13200); config(4,3.f/255,9.f/255,8.f/255,1,32,2,1);
        Frame(true,false,false,false,1); auto first=Stat();
        Check(!first.enabled && first.reason==9 && first.cooldown>=59 && !first.smallCount,"할당 실패 때 60초 후퇴 실패");
        Frame(true,false,false,false,1); auto second=Stat();
        Check(second.reason==9 && second.cooldown>=59 && !second.enabled,"카메라 재초기화가 실패 후퇴를 취소함");
        event(2,nullptr); Check(!Stat().resources,"할당 실패 정리 누수");
        if(info) info->ClearStoredMessages(); // 의도한 CreateTexture2D 거절 메시지.
        puts("PASS allocation failure cleanup/60-second cooldown");
        Targets(803,607);
    }
    void NoRecreate() {
        Targets(2560,1600);
        DeviceProbe allocation(d,H); MemoryProbe memory(d);
        auto cfg=[&](int force,int scale=4) { config(scale,2.f/255,6.f/255,8.f/255,1,16,0,force); };
        auto eligible=[&]() {
            ULONGLONG start=GetTickCount64(); bool ready=false;
            while(GetTickCount64()-start<12000) {
                Frame(true,false,false,false,80); c->Flush(); auto s=Stat();
                if(!s.enabled && s.fullRatio<0.5 && s.t0>=0.8 && s.t0>=s.frameMs*0.3 && (s.reason==11 || s.reason==12)) { ready=true; break; }
            }
            auto s=Stat(); printf("no recreate eligible=%d reason=%d f=%.5f T0=%.4f frame=%.4f atlasCalls=%u\n",ready?1:0,s.reason,s.fullRatio,s.t0,s.frameMs,allocation.atlasCalls);
            Check(ready,"자원 없는 자동 켜기 조건 관찰 실패");
        };
        memory.pressure=true; cfg(-1); unsigned before=allocation.atlasCalls; Frame(true);
        Check(!Stat().enabled && Stat().reason==11 && allocation.atlasCalls==before,"처음 예산 부족 때 큰 그림 생성");
        cfg(1); Frame(true); Check(!Stat().enabled && allocation.atlasCalls==before,"force1 예산 검사 우회");
        memory.pressure=false; Sleep(1100); cfg(-1); eligible();
        Check(allocation.atlasCalls==before,"시작 예산 부족 회복 뒤 자동 재생성");
        event(2,nullptr);
        cfg(0); Frame(true); before=allocation.atlasCalls;
        cfg(-1); Frame(true); Check(allocation.atlasCalls==before,"강제 끔에서 자동 전환이 곡 중 큰 그림 생성");
        cfg(1); Frame(true); Check(Stat().enabled && allocation.atlasCalls==before+1,"force1 곡 중 할당 허용 실패");
        event(2,nullptr); cfg(-1); Frame(true); Read(tex); before=allocation.atlasCalls;
        cfg(-1,2); Frame(true); Check(!Stat().enabled && allocation.atlasCalls==before,"데우기 중 설정 변경이 자동 재할당");
        cfg(1,2); Frame(true); Check(Stat().enabled && allocation.atlasCalls==before+1,"설정 변경 뒤 force1 실패");
        event(2,nullptr); cfg(-1); Frame(true); Read(tex); // 두 번째 데우기 전에 압박을 주입한다.
        before=allocation.atlasCalls; unsigned withAtlas=Stat().resources;
        memory.pressure=true; Sleep(1100); Frame(true);
        Check(Stat().memoryBlocked && Stat().reason==12 && Stat().freeMB==100 && Stat().resources<=withAtlas-7,"압박 때 큰 그림 반환 실패");
        memory.pressure=false; Sleep(1100); eligible();
        Check(allocation.atlasCalls==before,"압박 회복 후 자동 큰 그림 재생성");
        cfg(1); Frame(true); Check(Stat().enabled && allocation.atlasCalls==before+1,"압박 회복 뒤 force1 재생성 실패");
        event(2,nullptr); cfg(-1); allocation.failAtlas=true; Frame(true); auto failed=Stat();
        Check(!failed.enabled && failed.reason==9 && failed.cooldown>=59,"자동 시작 할당 실패 후퇴 실패");
        before=allocation.atlasCalls; allocation.failAtlas=false;
        puts("allocation recovery: waiting 60.2 real seconds"); fflush(stdout);
        // 한 번에 60초 넘는 대기 없이 실제 시계로 후퇴 만료를 확인한다.
        Sleep(30100); Check(!Game(),"시험 중 게임이 시작됨: GPU 시험 중단"); Sleep(30100);
        eligible(); Check(allocation.atlasCalls==before,"할당 실패 후퇴 만료 뒤 자동 재생성");
        cfg(1); Frame(true); Check(Stat().enabled && allocation.atlasCalls==before+1,"할당 실패 뒤 force1 복구 실패");
        event(2,nullptr); Check(!Stat().resources,"재할당 정책 시험 정리 누수"); Errors();
        puts("PASS force0/1/settings/pressure/allocation failure: no automatic recreation, forced recovery");
    }
    void CleanupCheck() {
        event(2,nullptr); c->ClearState(); tex->AddRef(); ULONG before=tex->Release();
        config(4,2.f/255,6.f/255,8.f/255,1,16,2,1); Frame(true); c->ClearState(); event(2,nullptr);
        tex->AddRef(); ULONG after=tex->Release(); auto s=Stat();
        printf("정리 resources=%u cameraRefs=%u textureRefs=%lu/%lu vtable=%d\n",s.resources,s.cameraRefs,static_cast<unsigned long>(before),static_cast<unsigned long>(after),*reinterpret_cast<void***>(c)==original?1:0);
        Check(!s.resources && !s.cameraRefs && before==after && *reinterpret_cast<void***>(c)==original,"정리 후 참조 또는 함수표 남음");
        tex->AddRef(); event(2,tex); tex->AddRef(); ULONG pinned=tex->Release(); Check(pinned==before,"관리 코드 카메라 고정 참조 해제 실패");
    }
    void Errors() {
        if(!info) return; unsigned errors=0;
        UINT64 count=info->GetNumStoredMessagesAllowedByRetrievalFilter();
        for(UINT64 i=0;i<count;i++) { SIZE_T n=0; info->GetMessage(i,nullptr,&n); std::vector<unsigned char> data(n); auto m=reinterpret_cast<D3D11_MESSAGE*>(data.data()); HR(info->GetMessage(i,m,&n));
            if(m->Severity<=D3D11_MESSAGE_SEVERITY_WARNING) { printf("D3D11: %s\n",m->pDescription); errors++; } }
        printf("D3D11 warnings/errors=%u\n",errors); Check(!errors,"D3D11 디버그 경고/오류"); info->ClearStoredMessages();
    }
    ~Fixture() {
        if(event) event(2,nullptr); if(c) c->ClearState();
        Drop(rt);Drop(ds);Drop(tex);Drop(depth);Drop(otherR);Drop(other);Drop(snap);Drop(region);Drop(staging);Drop(vs);Drop(bufferVS);Drop(ps);Drop(gs);Drop(layout);Drop(cb);Drop(idx);Drop(ind);Drop(indexedInd);Drop(so);Drop(blend);Drop(zstate);Drop(raster);Drop(info);Drop(c);Drop(d);
    }
};
int main(int argc,char** argv) {
    setvbuf(stdout,nullptr,_IONBF,0);
    HMODULE dll=nullptr;
    try {
        using namespace tsbudget;
        Check(Free(10,20)==0,"예산 뺄셈 언더플로");
        Check(CanStart(false,0,100*MB,true),"예산 미지원 우회");
        Check(!CanStart(true,499*MB,100*MB,false) && CanStart(true,500*MB,100*MB,false),"진입 필요량+400MB 경계");
        Check(!CanStart(true,599*MB,100*MB,true) && CanStart(true,600*MB,100*MB,true),"회복 600MB 경계");
        Check(Pressure(true,199*MB,true) && !Pressure(true,200*MB,true) && !Pressure(true,0,false) && !Pressure(false,0,true),"압박 200MB 경계");
        Check(!CanStart(true,UINT64_MAX,UINT64_MAX,false),"진입 합계 오버플로");
        puts("PASS memory policy unknown/entry/pressure/recovery/underflow/overflow");
        Check(argc==2,"사용법: TwoScaleCheck sfnative.dll");
        Check(!Game(),"게임 실행 중: GPU 시험 금지"); dll=LoadLibraryA(argv[1]); Check(dll!=nullptr,"제품 DLL 불러오기 실패");
        {
            Fixture f(dll);
            f.SmallPictures();
            f.Warmup();
            f.AllocationFailure();
            f.NoRecreate();
            f.config(4,2.f/255,6.f/255,8.f/255,1,16,2,1);
            f.Frame(false); auto expected=f.Read(f.tex), mid=f.Read(f.snap), region=f.Read(f.region);
            f.Frame(true); f.Equal(expected,f.tex,"모두 원래"); f.Equal(mid,f.snap,"중간 CopyResource"); f.Equal(region,f.region,"중간 CopySubresourceRegion");
            f.Frame(true,false,true); f.Equal(expected,f.tex,"다른 대상 왕복과 간접 그리기");
            auto s=f.Stat(); printf("실제 가로채기 scenes=%llu draws=%llu copies=%llu missed=%llu\n",s.scenes,s.draws,s.copies,s.missed); Check(s.draws==140 && s.copies==4 && !s.missed,"그리기/복사 개수 오류");
            f.CleanupCheck(); f.Errors();
            f.config(4,2.f/255,6.f/255,8.f/255,1,16,2,1); f.Setup(); f.event(0,f.tex);
            *reinterpret_cast<void***>(f.c)=f.original; f.Draw(0,false,false); f.event(1,f.tex);
            auto lost=f.Stat(); Check(lost.missed==1 && !lost.enabled && lost.reason==6,"놓침 때 세션 중단 실패");
            f.Frame(true); Check(!f.Stat().enabled && f.Stat().missed==1,"놓친 세션이 다시 켜짐");
            puts("함수표 놓침 1회 후 세션 중단 통과"); f.event(2,nullptr);
            f.Unsupported();
            for(auto fmt:{DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_B8G8R8A8_UNORM,DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,DXGI_FORMAT_B8G8R8A8_UNORM_SRGB}) {
                f.Targets(803,607,fmt); f.config(4,2.f/255,6.f/255,8.f/255,1,16,2,1);
                f.Frame(false); auto b=f.Read(f.tex); f.Frame(true); f.Equal(b,f.tex,"크기 변경 홀수 크기와 색 형식");
                f.event(2,nullptr); f.CleanupCheck(); f.Errors();
            }
            f.Targets(2560,1600);
            f.Frame(false,false,false,false,80); auto smooth=f.Read(f.tex);
            f.config(4,2.f/255,6.f/255,8.f/255,1,16,3,1);
            for(int i=0;i<10;i++) f.Frame(true,false,false,false,80);
            auto low=f.Read(f.tex); unsigned maximum=0; double sq=0;
            for(size_t i=0;i<smooth.size();i++) { int e=int(smooth[i])-int(low[i]); maximum=std::max(maximum,static_cast<unsigned>(abs(e))); sq+=e*e; }
            printf("축소본 진단 max=%u mse=%.6f first=%u,%u,%u / %u,%u,%u\n",maximum,sq/double(smooth.size()),smooth[0],smooth[1],smooth[2],low[0],low[1],low[2]); fflush(stdout);
            f.event(2,nullptr); f.config(4,2.f/255,6.f/255,8.f/255,1,16,0,-1);
            ULONGLONG start=GetTickCount64(), report=start; bool activated=false;
            while(GetTickCount64()-start<12000) {
                f.Frame(true,false,false,false,80); f.c->Flush(); auto p=f.Stat();
                if(GetTickCount64()-report>1000) { printf("planner 관찰 enabled=%d reason=%d f=%.5f T0=%.4f T1=%.4f frame=%.4f samples=%llu cooldown=%u\n",p.enabled,p.reason,p.fullRatio,p.t0,p.t1,p.frameMs,p.samples,p.cooldown); fflush(stdout); report=GetTickCount64(); }
                if(p.enabled && p.reason==2) { activated=true; printf("planner 부드러움 on f=%.6f T0=%.4f T1=%.4f samples=%llu\n",p.fullRatio,p.t0,p.t1,p.samples); break; }
            }
            Check(activated,"planner가 부드러운 장면에서 이득 확인 후 켜지지 않음");
            for(int i=0;i<12;i++) f.Frame(true,false,false,false,80);
            f.Quality(smooth);
            auto beforeBaseline=f.Stat(); start=GetTickCount64(); bool sawBaseline=false, baselineDone=false;
            while(GetTickCount64()-start<11000) {
                f.Frame(true,false,false,false,80); f.c->Flush(); auto p=f.Stat();
                if(p.reason==10) sawBaseline=true;
                if(sawBaseline && p.enabled && p.reason==2) {
                    auto off=(p.scenes-beforeBaseline.scenes)-(p.enabledScenes-beforeBaseline.enabledScenes);
                    printf("8초 재측정 쉼 프레임=%llu T0=%.4f T1=%.4f\n",off,p.t0,p.t1); Check(off==6,"재측정이 6프레임이 아님"); baselineDone=true; break;
                }
            }
            Check(baselineDone,"8초 재측정 완료 실패");
            start=GetTickCount64(); bool rested=false;
            while(GetTickCount64()-start<12000) {
                f.Frame(true,true,false,false,80); f.c->Flush(); auto p=f.Stat();
                if(!p.enabled && (p.reason==3 || p.reason==5)) { rested=true; printf("planner 세밀함 rest reason=%d f=%.6f T0=%.4f T1=%.4f cooldown=%u\n",p.reason,p.fullRatio,p.t0,p.t1,p.cooldown); break; }
            }
            Check(rested,"planner가 세밀한 장면에서 쉬지 않음");
            f.event(2,nullptr); f.CleanupCheck(); f.Errors();
        }
        // 다른 장치와 새 관리 DLL에 해당하는 재연결도 같은 네이티브에서 검사한다.
        { Fixture f(dll); f.config(4,2.f/255,6.f/255,8.f/255,1,16,2,1); f.Frame(false); auto b=f.Read(f.tex); f.Frame(true); f.Equal(b,f.tex,"장치 변경과 재연결"); f.event(2,nullptr); f.CleanupCheck(); f.Errors(); }
        FreeLibrary(dll); puts("PASS TwoScaleCheck"); return 0;
    } catch(const std::exception& e) { fprintf(stderr,"FAIL: %s\n",e.what()); if(dll) FreeLibrary(dll); return strstr(e.what(),"게임")?2:1; }
}
