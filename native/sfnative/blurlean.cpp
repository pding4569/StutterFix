// 움직임 흐림 줄이기: 게임의 CameraMotionBlur 마지막 단계(화면 전체, 한 픽셀에 44번 읽기) 가운데 깊이 읽기 11번은
// 깊이 그림이 한 값이면 결과에 아무 영향이 없다(앞뒤 가림 항이 정확히 1). 이 게임의 장면은 대개 깊이를 쓰지 않아 깊이 그림은 지운 그대로다.
// 같은 프레임에 "지운 뒤 아무것도 그리지 않았다"를 직접 센 경우에만, 그 그리기 하나의 픽셀 셰이더를 깊이를 읽지 않는 것으로 바꿔 그린다.
// 조금이라도 다르면(깊이에 그림, 다른 깊이 그림, 모르는 셰이더) 게임 셰이더 그대로 그린다. 렌더 스레드에서만 돈다.
#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <cstdint>
#include <cstring>
#include <algorithm>
#include "blurlean_shader_bytes.h"
#include "superlean_shader_bytes.h"
#include "hole_shader_bytes.h"

namespace {
template<class T> void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
ID3D11Device* device; ID3D11DeviceContext* context; ID3D11PixelShader *known, *lean;
void** orig; void* mine[512]; int mode;   // mode: 0 손대지 않음, 1 깊이 그림을 그리는 동안, 2 흐림이 도는 동안, 3 다른 필터(filters)가 도는 동안
ID3D11Resource *cleared, *empty; unsigned touched;   // empty: 이번 프레임에 지우기만 한 깊이 그림(주소만 견준다. 프레임 끝에 버린다)
}
struct SfBlurStatus { uint64_t depthPasses, emptyPasses, seen, swapped, notEmpty, twinChecked, twinBad, twinPixels; uint32_t twinMax, learned, bytes, format; };
static_assert(sizeof(SfBlurStatus)==80,"관리 코드와 네이티브 상태 ABI");
struct SfFilterStatus { uint64_t seen, swapped, twinChecked, twinBad, twinPixels; uint32_t twinMax, learned, begun, hooked, draws, other, two, rule; };
static_assert(sizeof(SfFilterStatus)==72,"관리 코드와 네이티브 상태 ABI");
namespace {
SfBlurStatus st; volatile LONG twin;
// 같은 결과를 더 적은 계산으로 내는 필터 셰이더. 게임 필터가 도는 동안에만 끼어들어 그 필터의 픽셀 셰이더 하나를 바꾼다.
// 0 SuperComputer: 화면 전체가 난수 610개만 쓰는데 원본은 픽셀마다 90개를 다시 구한다 -> 표를 GPU 로 한 번 만들고 읽는다(superlean.hlsl)
// 1 BlurHole: 흐림의 몫이 8비트 반 칸도 안 되는 가운데는 한 번만 읽고(holelean), 간격이 정수면 25번 읽기를 세로·가로 두 단계로 나눈다(holepre, holetwo)
constexpr int FILTERS=2; struct Filter { ID3D11PixelShader *known, *lean; SfFilterStatus st; }; Filter filters[FILTERS]; int current;
ID3D11DeviceContext1* context1; ID3D11ComputeShader* tableShader; ID3D11Buffer *table, *tableConst; ID3D11UnorderedAccessView* tableOut;
ID3D11PixelShader *holePre, *holeTwo; bool two; ID3D11Texture2D* mid; ID3D11RenderTargetView* midOut; ID3D11ShaderResourceView* midIn; UINT midW, midH, midBad;   // 두 단계의 중간 그림(R32_UINT). midBad: 못 만든 너비(다시 시도하지 않는다)
template<class F> F Orig(int slot) { return reinterpret_cast<F>(orig[slot]); }
typedef void(STDMETHODCALLTYPE* FIndexed)(ID3D11DeviceContext*,UINT,UINT,INT);
typedef void(STDMETHODCALLTYPE* FDraw)(ID3D11DeviceContext*,UINT,UINT);

ID3D11Resource* ResourceOf(ID3D11View* v) { if(!v) return nullptr; ID3D11Resource* r=nullptr; v->GetResource(&r); if(r) r->Release(); return r; }   // 묶여 있는 동안은 살아 있다
// 지금 그리기가 흐림의 마지막 단계이고, 읽을 깊이 그림이 비어 있는가
bool Lean()
{
    ID3D11PixelShader* p=nullptr; context->PSGetShader(&p,nullptr,nullptr); if(p) p->Release(); if(!p || p!=known) return false; st.seen++;
    ID3D11ShaderResourceView* v=nullptr; context->PSGetShaderResources(3,1,&v); ID3D11Resource* r=ResourceOf(v); Drop(v); if(!empty || r!=empty) { st.notEmpty++; return false; } return true;
}
// 시험: 같은 자리에 줄인 셰이더로도 그려 바이트로 견준다. NVIDIA 드라이버는 자주 쓰는 셰이더를 실행 중에 다시 번역하며 원본 스스로 수십 픽셀이 1 씩 바뀌므로,
// 두 셰이더의 번역 시점이 어긋난 동안에는 최대 1 의 차이가 나온다(docs/blur-lean-20261223.md). 2 이상이거나 수가 많으면 진짜 문제다.
// 화면에는 원본이 남는다. 화면을 읽어 오느라 느리다
template<class D,class S> void Twin(D draw,S swap,S back,uint64_t& checked,uint64_t& badFrames,uint64_t& pixels,uint32_t& worst)
{
    ID3D11RenderTargetView* rt=nullptr; ID3D11DepthStencilView* ds=nullptr; context->OMGetRenderTargets(1,&rt,&ds); if(!rt) { Drop(ds); draw(); return; }
    ID3D11Resource* res=nullptr; rt->GetResource(&res); auto t=static_cast<ID3D11Texture2D*>(res); D3D11_TEXTURE2D_DESC d; t->GetDesc(&d); D3D11_RENDER_TARGET_VIEW_DESC rd; rt->GetDesc(&rd); ID3D11Texture2D *other=nullptr, *read[2]={}; ID3D11RenderTargetView* ot=nullptr; st.format=rd.Format;
    bool ok=d.SampleDesc.Count==1 && SUCCEEDED(device->CreateTexture2D(&d,nullptr,&other)) && SUCCEEDED(device->CreateRenderTargetView(other,&rd,&ot)); auto sd=d; sd.Usage=D3D11_USAGE_STAGING; sd.BindFlags=0; sd.MiscFlags=0; sd.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    for(auto& r:read) ok=ok && SUCCEEDED(device->CreateTexture2D(&sd,nullptr,&r)); if(ok) context->CopyResource(other,res); draw();   // 가위(검은 띠) 밖은 둘 다 안 그리므로 그리기 전의 내용을 똑같이 넣어 둔다. 그린 뒤에 베끼면 잘못 그린 자리가 가려진다
    if(ok)
    {
        context->OMSetRenderTargets(1,&ot,ds); 
        swap();
        draw(); back(); context->OMSetRenderTargets(1,&rt,ds); context->CopyResource(read[0],res); context->CopyResource(read[1],other);
        const UINT size=rd.Format==DXGI_FORMAT_R16G16B16A16_FLOAT?8u:4u; D3D11_MAPPED_SUBRESOURCE a,b; st.bytes=size;
        if(SUCCEEDED(context->Map(read[0],0,D3D11_MAP_READ,0,&a)))
        {
            if(SUCCEEDED(context->Map(read[1],0,D3D11_MAP_READ,0,&b)))
            {
                uint64_t bad=0; uint32_t most=0;
                for(UINT y=0;y<d.Height;y++)
                {
                    auto p=static_cast<const uint8_t*>(a.pData)+static_cast<size_t>(y)*a.RowPitch, q=static_cast<const uint8_t*>(b.pData)+static_cast<size_t>(y)*b.RowPitch; if(!memcmp(p,q,static_cast<size_t>(d.Width)*size)) continue;
                    for(UINT x=0;x<d.Width;x++) if(memcmp(p+static_cast<size_t>(x)*size,q+static_cast<size_t>(x)*size,size)) { bad++; if(size==4) for(UINT k=0;k<4;k++) { const int e=static_cast<int>(p[x*4+k])-static_cast<int>(q[x*4+k]); most=std::max(most,static_cast<uint32_t>(e<0?-e:e)); } }
                }
                checked++; if(bad) badFrames++;
                pixels+=bad; worst=std::max(worst,most); context->Unmap(read[1],0);
            }
            context->Unmap(read[0],0);
        }
    }
    for(auto& r:read) Drop(r); Drop(ot); Drop(other); Drop(res); Drop(rt); Drop(ds);
}
void MakeTable()
{
    ID3D11ComputeShader* s=nullptr; ID3D11Buffer *b=nullptr, *p=nullptr; ID3D11UnorderedAccessView *u=nullptr, *none=nullptr; UINT f=0,n=0,pf=0,pn=0; ID3D11ClassInstance* ci[1]; UINT cn=0;
    context1->PSGetConstantBuffers1(0,1,&p,&pf,&pn); context->CSGetShader(&s,ci,&cn); context1->CSGetConstantBuffers1(0,1,&b,&f,&n); context->CSGetUnorderedAccessViews(0,1,&u);
    context->CSSetShader(tableShader,nullptr,0); context1->CSSetConstantBuffers1(0,1,&p,&pf,&pn); context->CSSetUnorderedAccessViews(0,1,&tableOut,nullptr); context->Dispatch(10,1,1);
    context->CSSetUnorderedAccessViews(0,1,&none,nullptr); if(u) { const UINT keep=~0u; context->CSSetUnorderedAccessViews(0,1,&u,&keep); } if(b && n) context1->CSSetConstantBuffers1(0,1,&b,&f,&n); else context->CSSetConstantBuffers(0,1,&b); context->CSSetShader(s,nullptr,0);
    context->CopyResource(tableConst,table); Drop(p); Drop(s); Drop(b); Drop(u);
}
// 지금 그리기가 그 필터이고 8비트 그림에 그리는가(실수 그림은 가운데 건너뛰기의 반올림이 보일 수 있어 원본대로)
bool Mine(Filter& f)
{
    ID3D11PixelShader* p=nullptr; context->PSGetShader(&p,nullptr,nullptr); if(p) p->Release(); f.st.draws++; if(!p || p!=f.known) { f.st.other++; return false; } f.st.seen++;
    ID3D11RenderTargetView* rt=nullptr; context->OMGetRenderTargets(1,&rt,nullptr); if(!rt) return false; D3D11_RENDER_TARGET_VIEW_DESC d; rt->GetDesc(&d); Drop(rt);
    return d.Format==DXGI_FORMAT_R8G8B8A8_UNORM || d.Format==DXGI_FORMAT_B8G8R8A8_UNORM;
}
void DropMid() { Drop(midIn); Drop(midOut); Drop(mid); midW=midH=midBad=0; }
bool Mid(UINT w,UINT h)
{
    if(mid && midW==w && midH==h) return true; if(midBad==w*65536+h) return false; DropMid(); D3D11_TEXTURE2D_DESC d={w,h,1,1,DXGI_FORMAT_R32_UINT,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET,0,0};
    if(FAILED(device->CreateTexture2D(&d,nullptr,&mid)) || FAILED(device->CreateRenderTargetView(mid,nullptr,&midOut)) || FAILED(device->CreateShaderResourceView(mid,nullptr,&midIn))) { DropMid(); midBad=w*65536+h; return false; } midW=w; midH=h; return true;
}
// 두 단계로 나눠도 되는가: 원본 그림이 그릴 그림과 같은 크기의 8비트 한 장이고, 밖을 가장자리 색으로 읽고, 섞지 않고 덮어쓴다. 간격이 정수인지는 관리 코드가 본다(two)
bool TwoStep()
{
    if(!two || !holeTwo || !holePre) return false; UINT w=0,h=0; bool ok=false;
    { ID3D11RenderTargetView* v=nullptr; context->OMGetRenderTargets(1,&v,nullptr); auto r=static_cast<ID3D11Texture2D*>(ResourceOf(v)); if(r) { D3D11_TEXTURE2D_DESC d; r->GetDesc(&d); w=d.Width; h=d.Height; ok=d.SampleDesc.Count==1; } Drop(v); } if(!ok || w>4096 || h>4096) return false;
    { ID3D11ShaderResourceView* v=nullptr; context->PSGetShaderResources(0,1,&v); ok=false; if(v) { D3D11_SHADER_RESOURCE_VIEW_DESC k; v->GetDesc(&k); if(k.ViewDimension==D3D11_SRV_DIMENSION_TEXTURE2D && (k.Format==DXGI_FORMAT_R8G8B8A8_UNORM || k.Format==DXGI_FORMAT_B8G8R8A8_UNORM)) { D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(ResourceOf(v))->GetDesc(&d); ok=d.Width==w && d.Height==h && d.MipLevels==1 && d.ArraySize==1; } } Drop(v); } if(!ok) return false;
    { ID3D11SamplerState* s=nullptr; context->PSGetSamplers(0,1,&s); ok=false; if(s) { D3D11_SAMPLER_DESC d; s->GetDesc(&d); ok=d.AddressU==D3D11_TEXTURE_ADDRESS_CLAMP && d.AddressV==D3D11_TEXTURE_ADDRESS_CLAMP; } Drop(s); } if(!ok) return false;
    { ID3D11BlendState* s=nullptr; float k[4]; UINT m=0; context->OMGetBlendState(&s,k,&m); if(s) { D3D11_BLEND_DESC d; s->GetDesc(&d); ok=!d.RenderTarget[0].BlendEnable && d.RenderTarget[0].RenderTargetWriteMask==15; } Drop(s); } return ok && Mid(w,h);
}
template<class D> void Hole(Filter& f,D draw)
{
    const bool split=TwoStep(); if(split) f.st.two++; ID3D11ShaderResourceView* was=nullptr;
    const auto swap=[&](bool on)
    {
        if(!on) { context->PSSetShader(f.known,nullptr,0); if(split) { context->PSSetShaderResources(1,1,&was); Drop(was); } return; }
        if(!split) { context->PSSetShader(f.lean,nullptr,0); return; }
        ID3D11RenderTargetView* rt=nullptr; ID3D11DepthStencilView* ds=nullptr; const float none[4]={}; context->OMGetRenderTargets(1,&rt,&ds); context->PSGetShaderResources(1,1,&was);
        context->ClearRenderTargetView(midOut,none); context->OMSetRenderTargets(1,&midOut,nullptr); context->PSSetShader(holePre,nullptr,0); draw();   // 0 으로 지운다: 검은 띠 가위 밖은 0 으로 남아 뒤 단계가 원본 식으로 센다
        context->OMSetRenderTargets(1,&rt,ds); context->PSSetShaderResources(1,1,&midIn); context->PSSetShader(holeTwo,nullptr,0); Drop(rt); Drop(ds);
    };
    struct Call { const decltype(swap)& s; bool on; void operator()() const { s(on); } };
    if(twin && f.st.swapped%8==0) Twin(draw,Call{swap,true},Call{swap,false},f.st.twinChecked,f.st.twinBad,f.st.twinPixels,f.st.twinMax); else { swap(true); draw(); swap(false); }
}
template<class D> void Swapped(D draw)
{
    Filter& f=filters[current]; if(!Mine(f)) { draw(); return; } f.st.swapped++; if(current==1) { Hole(f,draw); return; } MakeTable(); ID3D11Buffer* b=nullptr; UINT first=0,count=0; context1->PSGetConstantBuffers1(1,1,&b,&first,&count);
    const auto swap=[&](bool on) { if(on) { context->PSSetConstantBuffers(1,1,&tableConst); context->PSSetShader(f.lean,nullptr,0); } else { context->PSSetShader(f.known,nullptr,0); if(b && count) context1->PSSetConstantBuffers1(1,1,&b,&first,&count); else context->PSSetConstantBuffers(1,1,&b); } };
    struct Call { const decltype(swap)& s; bool on; void operator()() const { s(on); } };
    if(twin && f.st.swapped%8==0) Twin(draw,Call{swap,true},Call{swap,false},f.st.twinChecked,f.st.twinBad,f.st.twinPixels,f.st.twinMax); else { swap(true); draw(); swap(false); } Drop(b);
}
template<class D> void Do(D draw)
{
    if(mode==3) { Swapped(draw); return; }
    if(mode==1) { touched++; draw(); return; }
    if(mode!=2 || !Lean()) { draw(); return; }
    st.swapped++; struct Set { ID3D11PixelShader* p; void operator()() const { context->PSSetShader(p,nullptr,0); } };
    if(twin && st.swapped%8==0) { Twin(draw,Set{lean},Set{known},st.twinChecked,st.twinBad,st.twinPixels,st.twinMax); return; }
    context->PSSetShader(lean,nullptr,0); draw(); context->PSSetShader(known,nullptr,0);
}
void STDMETHODCALLTYPE HDrawIndexed(ID3D11DeviceContext* c,UINT n,UINT s,INT b) { Do([&] { Orig<FIndexed>(12)(c,n,s,b); }); }
void STDMETHODCALLTYPE HDraw(ID3D11DeviceContext* c,UINT n,UINT s) { Do([&] { Orig<FDraw>(13)(c,n,s); }); }
void STDMETHODCALLTYPE HDrawII(ID3D11DeviceContext* c,UINT a,UINT b,UINT d,INT e,UINT f) { touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,UINT,INT,UINT)>(orig[20])(c,a,b,d,e,f); }
void STDMETHODCALLTYPE HDrawI(ID3D11DeviceContext* c,UINT a,UINT b,UINT d,UINT e) { touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,UINT,UINT)>(orig[21])(c,a,b,d,e); }
void STDMETHODCALLTYPE HDrawAuto(ID3D11DeviceContext* c) { touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*)>(orig[38])(c); }
void STDMETHODCALLTYPE HDrawIIn(ID3D11DeviceContext* c,ID3D11Buffer* b,UINT o) { touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,UINT)>(orig[39])(c,b,o); }
void STDMETHODCALLTYPE HDrawIn(ID3D11DeviceContext* c,ID3D11Buffer* b,UINT o) { touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,UINT)>(orig[40])(c,b,o); }
void STDMETHODCALLTYPE HCopyRegion(ID3D11DeviceContext* c,ID3D11Resource* d,UINT s,UINT x,UINT y,UINT z,ID3D11Resource* r,UINT q,const D3D11_BOX* b) { if(d==cleared) touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Resource*,UINT,UINT,UINT,UINT,ID3D11Resource*,UINT,const D3D11_BOX*)>(orig[46])(c,d,s,x,y,z,r,q,b); }
void STDMETHODCALLTYPE HCopy(ID3D11DeviceContext* c,ID3D11Resource* d,ID3D11Resource* r) { if(d==cleared) touched++; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Resource*,ID3D11Resource*)>(orig[47])(c,d,r); }
void STDMETHODCALLTYPE HClearDs(ID3D11DeviceContext* c,ID3D11DepthStencilView* v,UINT flags,FLOAT z,UINT8 s) { if(flags&D3D11_CLEAR_DEPTH) { cleared=ResourceOf(v); touched=0; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11DepthStencilView*,UINT,FLOAT,UINT8)>(orig[53])(c,v,flags,z,s); }

// buried: 끄려는데 다른 기능(CutDraw)의 표가 위에 얹혀 있어 못 뺀 상태. 그 표가 걷힐 때까지 다시 끼어들면 서로를 끝없이 부르게 되므로 쉰다
bool buried;
void Unhook() { if(!context) return; void*** o=reinterpret_cast<void***>(context); if(orig && *o==mine) { *o=orig; buried=false; } else if(mode) buried=true; mode=0; }
void Hook(int m)
{
    Unhook(); if(!context || (m==3?!filters[current].lean:!known || !lean)) return; void*** o=reinterpret_cast<void***>(context); if(buried) { if(*o!=orig) return; buried=false; } static void** copied;
    if(copied!=*o)
    {
        SIZE_T done=0; while(done<sizeof(mine)) { MEMORY_BASIC_INFORMATION i={}; auto p=reinterpret_cast<unsigned char*>(*o)+done; if(!VirtualQuery(p,&i,sizeof(i)) || i.State!=MEM_COMMIT || (i.Protect&(PAGE_GUARD|PAGE_NOACCESS))) break;
            const SIZE_T n=std::min<SIZE_T>(sizeof(mine)-done,static_cast<SIZE_T>(static_cast<unsigned char*>(i.BaseAddress)+i.RegionSize-p)); memcpy(reinterpret_cast<unsigned char*>(mine)+done,p,n); done+=n; }
        if(done<115*sizeof(void*)) { copied=nullptr; return; } copied=*o; orig=*o;
#define SLOT(I,F) mine[I]=reinterpret_cast<void*>(&F)
        SLOT(12,HDrawIndexed); SLOT(13,HDraw); SLOT(20,HDrawII); SLOT(21,HDrawI); SLOT(38,HDrawAuto); SLOT(39,HDrawIIn); SLOT(40,HDrawIn); SLOT(46,HCopyRegion); SLOT(47,HCopy); SLOT(53,HClearDs);
#undef SLOT
    }
    orig=*o; mode=m; *o=mine;
}
void DropFilters() { for(auto& f:filters) { Drop(f.known); Drop(f.lean); f.st.learned=0; } Drop(tableOut); Drop(table); Drop(tableConst); Drop(tableShader); Drop(context1); Drop(holePre); Drop(holeTwo); DropMid(); }
// 그림의 장치가 지금 것과 다르면 갈아탄다
bool Device(void* data)
{
    auto res=static_cast<ID3D11Resource*>(data); if(!res) return false; Unhook(); ID3D11Device* d=nullptr; res->GetDevice(&d); if(!d) return false; if(d==device && context) { d->Release(); return true; }
    DropFilters(); Drop(known); Drop(lean); Drop(context); Drop(device); device=d; device->GetImmediateContext(&context); return context!=nullptr;
}
// 실수를 8비트 색으로 줄이는 규칙이 아는 두 가지 가운데 하나인가: 경계 255개의 바로 위와 아래를 그려 읽어 본다(곡 밖에서 한 번)
bool Rule()
{
    ID3D11PixelShader* ps=nullptr; ID3D11VertexShader* vs=nullptr; ID3D11Texture2D *t=nullptr,*s=nullptr; ID3D11RenderTargetView* v=nullptr; D3D11_TEXTURE2D_DESC d={255,4,1,1,DXGI_FORMAT_R8G8B8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_RENDER_TARGET,0,0}, r=d; r.Usage=D3D11_USAGE_STAGING; r.BindFlags=0; r.CPUAccessFlags=D3D11_CPU_ACCESS_READ; bool same=false;
    if(SUCCEEDED(device->CreatePixelShader(rop_rule,sizeof(rop_rule),nullptr,&ps)) && SUCCEEDED(device->CreateVertexShader(rop_cover,sizeof(rop_cover),nullptr,&vs)) && SUCCEEDED(device->CreateTexture2D(&d,nullptr,&t)) && SUCCEEDED(device->CreateTexture2D(&r,nullptr,&s)) && SUCCEEDED(device->CreateRenderTargetView(t,nullptr,&v)))
    {
        ID3D11RenderTargetView* rt[8]={}; ID3D11DepthStencilView* ds=nullptr; ID3D11VertexShader* ov=nullptr; ID3D11PixelShader* op=nullptr; ID3D11InputLayout* il=nullptr; ID3D11RasterizerState* rs=nullptr; ID3D11BlendState* bs=nullptr; float bf[4]; UINT bm=0,nv=16; D3D11_PRIMITIVE_TOPOLOGY pt; D3D11_VIEWPORT vp[16];
        context->OMGetRenderTargets(8,rt,&ds); context->VSGetShader(&ov,nullptr,nullptr); context->PSGetShader(&op,nullptr,nullptr); context->IAGetInputLayout(&il); context->IAGetPrimitiveTopology(&pt); context->RSGetState(&rs); context->OMGetBlendState(&bs,bf,&bm); context->RSGetViewports(&nv,vp);
        const D3D11_VIEWPORT all={0,0,255,4,0,1}; context->OMSetRenderTargets(1,&v,nullptr); context->RSSetViewports(1,&all); context->RSSetState(nullptr); context->OMSetBlendState(nullptr,nullptr,~0u); context->IASetInputLayout(nullptr); context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); context->VSSetShader(vs,nullptr,0); context->PSSetShader(ps,nullptr,0); context->Draw(3,0); context->CopyResource(s,t);
        context->OMSetRenderTargets(8,rt,ds); context->RSSetViewports(nv,nv?vp:nullptr); context->RSSetState(rs); context->OMSetBlendState(bs,bf,bm); context->IASetInputLayout(il); context->IASetPrimitiveTopology(pt); context->VSSetShader(ov,nullptr,0); context->PSSetShader(op,nullptr,0);
        for(auto& x:rt) Drop(x); Drop(ds); Drop(ov); Drop(op); Drop(il); Drop(rs); Drop(bs); D3D11_MAPPED_SUBRESOURCE m;
        if(SUCCEEDED(context->Map(s,0,D3D11_MAP_READ,0,&m))) { int bad[2]={}; for(int y=0;y<4;y++) for(int k=0;k<255;k++) if(static_cast<const uint8_t*>(m.pData)[static_cast<size_t>(y)*m.RowPitch+k*4]!=(y&1?k:k+1)) bad[y/2]++; context->Unmap(s,0); same=!bad[0] || !bad[1]; filters[1].st.rule=same?(!bad[0]?1u:2u):0u; }
    }
    Drop(v); Drop(s); Drop(t); Drop(vs); Drop(ps); return same;
}
void LearnHole(Filter& f)
{
    context->PSGetShader(&f.known,nullptr,nullptr); if(!f.known || FAILED(device->CreatePixelShader(hole_lean,sizeof(hole_lean),nullptr,&f.lean))) { Drop(f.known); return; }
    context->PSSetShader(f.lean,nullptr,0); context->Draw(3,0); Drop(holePre); Drop(holeTwo);
    if(Rule() && SUCCEEDED(device->CreatePixelShader(hole_pre,sizeof(hole_pre),nullptr,&holePre)) && SUCCEEDED(device->CreatePixelShader(hole_two,sizeof(hole_two),nullptr,&holeTwo)) && Mid(8,8))
    {   // 드라이버가 곡 중에 처음 준비하지 않도록 작은 그림에 한 번 그려 둔다
        ID3D11RenderTargetView* rt=nullptr; ID3D11DepthStencilView* ds=nullptr; ID3D11ShaderResourceView* was=nullptr; context->OMGetRenderTargets(1,&rt,&ds); context->PSGetShaderResources(1,1,&was);
        context->OMSetRenderTargets(1,&midOut,nullptr); context->PSSetShader(holePre,nullptr,0); context->Draw(3,0); context->OMSetRenderTargets(1,&rt,ds); context->PSSetShaderResources(1,1,&midIn); context->PSSetShader(holeTwo,nullptr,0); context->Draw(3,0); context->PSSetShaderResources(1,1,&was); Drop(was); Drop(rt); Drop(ds);
    }
    else { Drop(holePre); Drop(holeTwo); } context->PSSetShader(f.known,nullptr,0); f.st.learned=1;
}
void LearnFilter(int k,void* data)
{
    if(!Device(data) || k<0 || k>=FILTERS || device->GetFeatureLevel()<D3D_FEATURE_LEVEL_11_0) return; Filter& f=filters[k]; Drop(f.known); Drop(f.lean); f.st.learned=0; if(k==1) { LearnHole(f); return; }
    if(!context1 && FAILED(context->QueryInterface(__uuidof(ID3D11DeviceContext1),reinterpret_cast<void**>(&context1)))) return;
    if(!tableOut)
    {
        D3D11_BUFFER_DESC d={610*16,D3D11_USAGE_DEFAULT,D3D11_BIND_UNORDERED_ACCESS,0,0,0}, c={610*16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; D3D11_UNORDERED_ACCESS_VIEW_DESC u={}; u.Format=DXGI_FORMAT_R32G32B32A32_FLOAT; u.ViewDimension=D3D11_UAV_DIMENSION_BUFFER; u.Buffer.NumElements=610;
        if(FAILED(device->CreateBuffer(&d,nullptr,&table)) || FAILED(device->CreateBuffer(&c,nullptr,&tableConst)) || FAILED(device->CreateComputeShader(super_table,sizeof(super_table),nullptr,&tableShader)) || FAILED(device->CreateUnorderedAccessView(table,&u,&tableOut))) { DropFilters(); return; }
    }
    context->PSGetShader(&f.known,nullptr,nullptr); if(!f.known || FAILED(device->CreatePixelShader(super_lean,sizeof(super_lean),nullptr,&f.lean))) { Drop(f.known); return; }
    ID3D11Buffer* b=nullptr; context->PSGetConstantBuffers(1,1,&b); MakeTable(); context->PSSetConstantBuffers(1,1,&tableConst); context->PSSetShader(f.lean,nullptr,0); context->Draw(3,0); context->PSSetShader(f.known,nullptr,0); context->PSSetConstantBuffers(1,1,&b); Drop(b); f.st.learned=1;
}
void Learn(void* data)
{
    if(!Device(data)) return; Drop(known); Drop(lean); st.learned=0;
    context->PSGetShader(&known,nullptr,nullptr); if(!known || FAILED(device->CreatePixelShader(blur_lean,sizeof(blur_lean),nullptr,&lean))) { Drop(known); return; }
    context->PSSetShader(lean,nullptr,0); context->Draw(3,0); context->PSSetShader(known,nullptr,0); st.learned=1;   // 드라이버가 곡 중에 처음 준비하지 않도록 작은 그림에 한 번 그려 둔다
}
// 9 중간 그림 버리기(곡 밖), 300+k 필터 시작(두 단계로 나눠도 되는 값). 0 셰이더 기억, 1 깊이 그림 시작, 2 깊이 그림 끝, 3 본 장면 시작, 4 흐림 시작, 5 흐림 끝, 6 정리, 7 필터 끝, 8 필터 정리, 100+k 필터 셰이더 기억, 200+k 필터 시작
void __stdcall Event(int id,void* data)
{
    if(id==0) Learn(data);
    else if(id==1) { empty=cleared=nullptr; touched=1; Hook(1); }
    else if(id==2) { const bool on=mode==1; Unhook(); if(on) { st.depthPasses++; empty=cleared && !touched?cleared:nullptr; if(empty) st.emptyPasses++; } cleared=nullptr; }
    else if(id==3) { if(mode==1) { Unhook(); empty=nullptr; } if(context && empty) { ID3D11DepthStencilView* d=nullptr; context->OMGetRenderTargets(0,nullptr,&d); if(ResourceOf(d)==empty) empty=nullptr; Drop(d); } }   // 본 장면이 같은 깊이 그림에 쓰면 비어 있다고 볼 수 없다
    else if(id==4) Hook(2);
    else if(id==5) { Unhook(); empty=nullptr; }
    else if(id==6 || id==8) { Unhook(); if(id==6) { Drop(known); Drop(lean); st.learned=0; } else DropFilters(); if(!known && !context1 && !filters[1].known) { Drop(context); Drop(device); } }
    else if(id==7) { if(mode==3) Unhook(); }
    else if(id==9) DropMid();
    else if((id>=200 && id<200+FILTERS) || (id>=300 && id<300+FILTERS)) { if(mode==1) return; two=id>=300; current=id%100; Hook(3); filters[current].st.begun++; if(mode==3) filters[current].st.hooked++; }   // 깊이 그림을 세는 중이면(겹칠 일은 없지만) 건드리지 않는다
    else if(id>=100 && id<100+FILTERS) LearnFilter(id-100,data);
}
}
extern "C" {
void* __stdcall sf_blur_event() { return reinterpret_cast<void*>(&Event); }
void __stdcall sf_blur_status(SfBlurStatus* out) { if(out) *out=st; }   // 진단용: 렌더 스레드와 겹쳐 읽어 값이 조금 어긋나도 된다
void __stdcall sf_blur_twin(int on) { twin=on; if(on) { st.twinChecked=st.twinBad=st.twinPixels=0; st.twinMax=0; for(auto& f:filters) { f.st.twinChecked=f.st.twinBad=f.st.twinPixels=0; f.st.twinMax=0; } } }
void __stdcall sf_filter_status(int k,SfFilterStatus* out) { if(out && k>=0 && k<FILTERS) *out=filters[k].st; }
}
