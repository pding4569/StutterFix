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

namespace {
template<class T> void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
ID3D11Device* device; ID3D11DeviceContext* context; ID3D11PixelShader *known, *lean;
void** orig; void* mine[512]; int mode;   // mode: 0 손대지 않음, 1 깊이 그림을 그리는 동안, 2 흐림이 도는 동안
ID3D11Resource *cleared, *empty; unsigned touched;   // empty: 이번 프레임에 지우기만 한 깊이 그림(주소만 견준다. 프레임 끝에 버린다)
}
struct SfBlurStatus { uint64_t depthPasses, emptyPasses, seen, swapped, notEmpty, twinChecked, twinBad, twinPixels; uint32_t twinMax, learned, bytes, format; };
static_assert(sizeof(SfBlurStatus)==80,"관리 코드와 네이티브 상태 ABI");
namespace {
SfBlurStatus st; volatile LONG twin;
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
template<class D> void Twin(D draw)
{
    ID3D11RenderTargetView* rt=nullptr; ID3D11DepthStencilView* ds=nullptr; context->OMGetRenderTargets(1,&rt,&ds); if(!rt) { Drop(ds); draw(); return; }
    ID3D11Resource* res=nullptr; rt->GetResource(&res); auto t=static_cast<ID3D11Texture2D*>(res); D3D11_TEXTURE2D_DESC d; t->GetDesc(&d); D3D11_RENDER_TARGET_VIEW_DESC rd; rt->GetDesc(&rd); ID3D11Texture2D *other=nullptr, *read[2]={}; ID3D11RenderTargetView* ot=nullptr; st.format=rd.Format;
    bool ok=d.SampleDesc.Count==1 && SUCCEEDED(device->CreateTexture2D(&d,nullptr,&other)) && SUCCEEDED(device->CreateRenderTargetView(other,&rd,&ot)); auto sd=d; sd.Usage=D3D11_USAGE_STAGING; sd.BindFlags=0; sd.MiscFlags=0; sd.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    for(auto& r:read) ok=ok && SUCCEEDED(device->CreateTexture2D(&sd,nullptr,&r)); draw();
    if(ok)
    {
        context->OMSetRenderTargets(1,&ot,ds); 
        context->PSSetShader(lean,nullptr,0);
        draw(); context->PSSetShader(known,nullptr,0); context->OMSetRenderTargets(1,&rt,ds); context->CopyResource(read[0],res); context->CopyResource(read[1],other);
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
                st.twinChecked++; if(bad) st.twinBad++;
                st.twinPixels+=bad; st.twinMax=std::max(st.twinMax,most); context->Unmap(read[1],0);
            }
            context->Unmap(read[0],0);
        }
    }
    for(auto& r:read) Drop(r); Drop(ot); Drop(other); Drop(res); Drop(rt); Drop(ds);
}
template<class D> void Do(D draw)
{
    if(mode==1) { touched++; draw(); return; }
    if(mode!=2 || !Lean()) { draw(); return; }
    st.swapped++; if(twin && st.swapped%8==0) { Twin(draw); return; }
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
    Unhook(); if(!context || !known || !lean) return; void*** o=reinterpret_cast<void***>(context); if(buried) { if(*o!=orig) return; buried=false; } static void** copied;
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
void Learn(void* data)
{
    auto res=static_cast<ID3D11Resource*>(data); if(!res) return; Unhook(); Drop(known); Drop(lean); Drop(context); Drop(device); res->GetDevice(&device); if(!device) return; device->GetImmediateContext(&context);
    context->PSGetShader(&known,nullptr,nullptr); if(!known || FAILED(device->CreatePixelShader(blur_lean,sizeof(blur_lean),nullptr,&lean))) { Drop(known); return; }
    context->PSSetShader(lean,nullptr,0); context->Draw(3,0); context->PSSetShader(known,nullptr,0); st.learned=1;   // 드라이버가 곡 중에 처음 준비하지 않도록 작은 그림에 한 번 그려 둔다
}
// 0 셰이더 기억, 1 깊이 그림 시작, 2 깊이 그림 끝, 3 본 장면 시작, 4 흐림 시작, 5 흐림 끝, 6 정리
void __stdcall Event(int id,void* data)
{
    if(id==0) Learn(data);
    else if(id==1) { empty=cleared=nullptr; touched=1; Hook(1); }
    else if(id==2) { const bool on=mode==1; Unhook(); if(on) { st.depthPasses++; empty=cleared && !touched?cleared:nullptr; if(empty) st.emptyPasses++; } cleared=nullptr; }
    else if(id==3) { if(mode==1) { Unhook(); empty=nullptr; } if(context && empty) { ID3D11DepthStencilView* d=nullptr; context->OMGetRenderTargets(0,nullptr,&d); if(ResourceOf(d)==empty) empty=nullptr; Drop(d); } }   // 본 장면이 같은 깊이 그림에 쓰면 비어 있다고 볼 수 없다
    else if(id==4) Hook(2);
    else if(id==5) { Unhook(); empty=nullptr; }
    else if(id==6) { Unhook(); Drop(known); Drop(lean); Drop(context); Drop(device); st.learned=0; }
}
}
extern "C" {
void* __stdcall sf_blur_event() { return reinterpret_cast<void*>(&Event); }
void __stdcall sf_blur_status(SfBlurStatus* out) { if(out) *out=st; }   // 진단용: 렌더 스레드와 겹쳐 읽어 값이 조금 어긋나도 된다
void __stdcall sf_blur_twin(int on) { twin=on; if(on) { st.twinChecked=st.twinBad=st.twinPixels=0; st.twinMax=0; } }
}
