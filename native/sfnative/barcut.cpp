// 검은 띠(와이드스크린 필터)가 덮을 자리는 처음부터 그리지 않는다(2026-12-23).
// 관리 코드(BarCut.cs)가 필터 차례와 닿는 거리로 "이 뒤로 필요한 직사각형"을 구해 준다. 여기서는 그 구간의 그리기에 가위만 씌운다.
// 구간 동안 컨텍스트의 함수표를 바꿔 래스터 상태를 가위 켠 복제로, 가위 자리를 그 직사각형으로 묶는다. 화면과 크기가 같은 그림에만 건다.
// 다른 기능(CutDraw, BlurLean)이 이 위에 얹혀도 자기가 묶은 상태를 그대로 읽게, 읽는 함수도 원래 값을 돌려준다.
#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <cstdint>
#include <cstring>
#include <algorithm>

struct SfBarStatus { uint64_t windows, targets, cutTargets, states; uint32_t open, failed; int32_t l,t,r,b; };
static_assert(sizeof(SfBarStatus)==56,"관리 코드와 네이티브 상태 ABI");

namespace {
constexpr UINT SLOTS=160;
typedef void(STDMETHODCALLTYPE* FTargets)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView*const*,ID3D11DepthStencilView*);
typedef void(STDMETHODCALLTYPE* FTargetsUav)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView*const*,ID3D11DepthStencilView*,UINT,UINT,ID3D11UnorderedAccessView*const*,const UINT*);
typedef void(STDMETHODCALLTYPE* FRs)(ID3D11DeviceContext*,ID3D11RasterizerState*);
typedef void(STDMETHODCALLTYPE* FScissor)(ID3D11DeviceContext*,UINT,const D3D11_RECT*);
typedef void(STDMETHODCALLTYPE* FGetRs)(ID3D11DeviceContext*,ID3D11RasterizerState**);
typedef void(STDMETHODCALLTYPE* FGetScissor)(ID3D11DeviceContext*,UINT*,D3D11_RECT*);

ID3D11Device* device; ID3D11DeviceContext* context; void* mine[SLOTS]; void** orig; void** copied; SfBarStatus st;
bool active, buried; volatile LONG wide, high; D3D11_RECT bar;
ID3D11RasterizerState* appRs; bool appScissor; UINT appCount; D3D11_RECT appRects[16];   // 게임(또는 위에 얹힌 기능)이 묶었다고 아는 값
bool full;                                    // 지금 그리는 그림이 화면 크기인가
struct Twin { ID3D11RasterizerState* from,*to; bool scissor; }; Twin twins[64]; int twinCount; ID3D11RasterizerState* plain;   // plain: 상태 없음(기본값)의 가위 켠 복제
template<class T> void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
template<class F> F Orig(int slot) { return reinterpret_cast<F>(orig[slot]); }

const Twin* Find(ID3D11RasterizerState* s)
{
    for(int i=0;i<twinCount;i++) if(twins[i].from==s) return &twins[i];
    if(twinCount==64) return nullptr; D3D11_RASTERIZER_DESC d; s->GetDesc(&d); Twin t={s,nullptr,d.ScissorEnable!=FALSE}; if(!t.scissor) { d.ScissorEnable=TRUE; if(FAILED(device->CreateRasterizerState(&d,&t.to))) return nullptr; }
    s->AddRef(); st.states++; twins[twinCount++]=t; return &twins[twinCount-1];
}
void Apply(bool state=true)
{
    auto rs=Orig<FRs>(43); auto sc=Orig<FScissor>(45); D3D11_RECT cut[16]={bar}; UINT n=1;
    if(active && full)
    {
        ID3D11RasterizerState* s=nullptr; if(!appRs) s=plain; else { const Twin* t=Find(appRs); if(t) s=t->scissor?appRs:t->to; appScissor=t && t->scissor; } if(!appRs) appScissor=false;
        if(s)
        {
            // 받은 네모를 모두 줄여서 모두 넘긴다. 첫 번째만 넘기면 뷰포트 여러 개로 나눠 그리는 쪽(CutDraw 의 열여섯 개씩 자르기)에서 1번부터가 통째로 안 그려진다(2026-12-25)
            if(appScissor && appCount) for(n=0;n<appCount;n++) { const D3D11_RECT& a=appRects[n]; D3D11_RECT& c=cut[n]; c.left=std::max(bar.left,a.left); c.top=std::max(bar.top,a.top); c.right=std::max(c.left,std::min(bar.right,a.right)); c.bottom=std::max(c.top,std::min(bar.bottom,a.bottom)); }
            if(state) rs(context,s); sc(context,n,cut); return;
        }
        st.failed++;
    }
    rs(context,appRs); sc(context,appCount,appCount?appRects:nullptr);
}
bool Full(UINT n,ID3D11RenderTargetView*const* rt,ID3D11DepthStencilView* ds)
{
    ID3D11View* v=nullptr; for(UINT i=0;rt && i<n && n<=8 && !v;i++) v=rt[i]; if(!v) v=ds; if(!v) return false; ID3D11Resource* r=nullptr; v->GetResource(&r); if(!r) return false; D3D11_RESOURCE_DIMENSION k; r->GetType(&k); bool f=false;
    if(k==D3D11_RESOURCE_DIMENSION_TEXTURE2D) { D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(r)->GetDesc(&d); f=d.Width==static_cast<UINT>(wide) && d.Height==static_cast<UINT>(high); } r->Release(); st.targets++; if(f) st.cutTargets++; return f;
}
void Target(bool f) { if(f!=full) { full=f; Apply(); } }
void STDMETHODCALLTYPE HTargets(ID3D11DeviceContext* c,UINT n,ID3D11RenderTargetView*const* rt,ID3D11DepthStencilView* ds) { Orig<FTargets>(33)(c,n,rt,ds); if(active) Target(Full(n,rt,ds)); }
void STDMETHODCALLTYPE HTargetsUav(ID3D11DeviceContext* c,UINT n,ID3D11RenderTargetView*const* rt,ID3D11DepthStencilView* ds,UINT a,UINT b,ID3D11UnorderedAccessView*const* u,const UINT* i) { Orig<FTargetsUav>(34)(c,n,rt,ds,a,b,u,i); if(active && n!=D3D11_KEEP_RENDER_TARGETS_AND_DEPTH_STENCIL) Target(Full(n,rt,ds)); }
void STDMETHODCALLTYPE HRs(ID3D11DeviceContext* c,ID3D11RasterizerState* s) { if(!active) { Orig<FRs>(43)(c,s); return; } if(s==appRs) return; if(s) s->AddRef(); Drop(appRs); appRs=s; if(full) Apply(); else Orig<FRs>(43)(c,s); }
void STDMETHODCALLTYPE HScissor(ID3D11DeviceContext* c,UINT n,const D3D11_RECT* r) { if(!active) { Orig<FScissor>(45)(c,n,r); return; } appCount=std::min(16u,n); for(UINT i=0;i<appCount;i++) appRects[i]=r[i]; if(!full) Orig<FScissor>(45)(c,n,r); else if(appScissor) Apply(false); }
void STDMETHODCALLTYPE HGetRs(ID3D11DeviceContext* c,ID3D11RasterizerState** s) { if(!active) { Orig<FGetRs>(94)(c,s); return; } if(s) { *s=appRs; if(appRs) appRs->AddRef(); } }
void STDMETHODCALLTYPE HGetScissor(ID3D11DeviceContext* c,UINT* n,D3D11_RECT* r) { if(!active || !n) { Orig<FGetScissor>(96)(c,n,r); return; } if(r) { const UINT k=std::min(*n,appCount); for(UINT i=0;i<k;i++) r[i]=appRects[i]; for(UINT i=k;i<*n;i++) r[i]=D3D11_RECT{}; *n=k; } else *n=appCount; }

bool Table()
{
    void*** o=reinterpret_cast<void***>(context); if(*o==mine) { buried=false; return true; } if(buried) { if(*o!=orig) return false; buried=false; }   // 우리 표 위에 다른 표가 얹힌 채면 다시 끼어들지 않는다(서로를 끝없이 부르게 된다)
    if(copied==*o) { orig=*o; return true; }
    SIZE_T done=0; while(done<sizeof(mine)) { MEMORY_BASIC_INFORMATION i={}; auto p=reinterpret_cast<unsigned char*>(*o)+done; if(!VirtualQuery(p,&i,sizeof(i)) || i.State!=MEM_COMMIT || (i.Protect&(PAGE_GUARD|PAGE_NOACCESS))) break;
        const SIZE_T n=std::min<SIZE_T>(sizeof(mine)-done,static_cast<SIZE_T>(static_cast<unsigned char*>(i.BaseAddress)+i.RegionSize-p)); memcpy(reinterpret_cast<unsigned char*>(mine)+done,p,n); done+=n; }
    if(done<115*sizeof(void*)) { copied=nullptr; return false; } copied=orig=*o;
    mine[33]=reinterpret_cast<void*>(&HTargets); mine[34]=reinterpret_cast<void*>(&HTargetsUav); mine[43]=reinterpret_cast<void*>(&HRs); mine[45]=reinterpret_cast<void*>(&HScissor); mine[94]=reinterpret_cast<void*>(&HGetRs); mine[96]=reinterpret_cast<void*>(&HGetScissor); return true;
}
void Close()
{
    if(!active) return; active=false; Apply(); Drop(appRs); st.open=0; void*** o=reinterpret_cast<void***>(context); if(*o==mine) *o=orig; else buried=true;   // 다른 표가 위에 얹혀 있으면 우리 표는 그대로 통과만 시킨다
}
void Open(LONG l,LONG t)
{
    if(!context || !wide || !high) return; bar={l,t,std::max(l,wide-l),std::max(t,high-t)}; st.l=bar.left; st.t=bar.top; st.r=bar.right; st.b=bar.bottom;
    if(active) { if(full) Apply(); return; } if(!Table()) { st.failed++; return; }
    Orig<FGetRs>(94)(context,&appRs); appCount=16; Orig<FGetScissor>(96)(context,&appCount,nullptr); appCount=std::min(16u,appCount); if(appCount) Orig<FGetScissor>(96)(context,&appCount,appRects); appScissor=false; if(appRs) { const Twin* k=Find(appRs); appScissor=k && k->scissor; }
    ID3D11RenderTargetView* rt[8]={}; ID3D11DepthStencilView* ds=nullptr; context->OMGetRenderTargets(8,rt,&ds); full=Full(8,rt,ds); for(auto& x:rt) Drop(x); Drop(ds);
    active=true; st.open=1; st.windows++; *reinterpret_cast<void***>(context)=mine; Apply();
}
void Forget() { Close(); for(int i=0;i<twinCount;i++) { Drop(twins[i].from); Drop(twins[i].to); } twinCount=0; Drop(plain); Drop(context); Drop(device); }
void Learn(void* data)
{
    auto res=static_cast<ID3D11Resource*>(data); if(!res) return; ID3D11Device* d=nullptr; res->GetDevice(&d); if(!d) return; if(d==device) { d->Release(); return; } Forget(); device=d; device->GetImmediateContext(&context);
    D3D11_RASTERIZER_DESC k={}; k.FillMode=D3D11_FILL_SOLID; k.CullMode=D3D11_CULL_BACK; k.DepthClipEnable=TRUE; k.ScissorEnable=TRUE; if(FAILED(device->CreateRasterizerState(&k,&plain))) plain=nullptr;
}
// 0 장치 기억(그림), 3 정리
void __stdcall Event(int id,void* data) { if(id==0) Learn(data); else if(id==3) Forget(); }
// 0 구간 끝, 그 밖: 구간 시작이나 직사각형 바꾸기. 띠는 늘 가운데 대칭이라 왼쪽 13비트, 위쪽 13비트면 된다
void __stdcall Set(int id) { if(id==0) Close(); else Open(id&0x1fff,id>>13&0x1fff); }
}
extern "C" {
void* __stdcall sf_bar_event() { return reinterpret_cast<void*>(&Event); }
void* __stdcall sf_bar_set() { return reinterpret_cast<void*>(&Set); }
void __stdcall sf_bar_size(int w,int h) { wide=w; high=h; }
void __stdcall sf_bar_status(SfBarStatus* out) { if(out) *out=st; }   // 진단용
}
