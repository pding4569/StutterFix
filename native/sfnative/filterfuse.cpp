// 화면 필터 잇기(2026-12-25): 앞 필터의 결과를 뒤 필터가 같은 자리에서만 읽으면, 두 그리기를 셰이더 하나로 합쳐 화면 전체를 한 번 덜 쓰고 덜 읽는다.
// 게임이 GPU 에 넘긴 바이트코드를 실행 중에 이어 붙인다(fuse_core.h). 앞 필터의 그리기를 미뤄 두었다가 뒤 필터가 오면 함께, 아니면 원래대로 먼저 그린다.
// 렌더 스레드에서만 돈다. 카메라의 필터 구간(BeforeImageEffects ~ AfterImageEffects) 동안에만 컨텍스트의 함수표를 바꿔 끼운다.
//
// 차례: 처음 보는 필터 순서는 한 프레임 동안 살펴 적기만 하고(Look) 다른 스레드가 어디를 이을지 정해 셰이더를 만든다(Work). 다 되면 다음 프레임부터 그 계획(Plan)대로 미룬다.
// 미룰 때는 그때의 상태를 통째로 적어 둔다(Part). 게임은 상수 버퍼를 크기별로 돌려쓰며 매번 새로 쓰므로 내용도 베껴 둔다(Buffer).
// 게임은 임시 그림 두 장을 번갈아 쓴다. 짝수 개를 이으면 읽는 그림과 쓰는 그림이 같아지므로 우리 그림(spare)에 그리고, 다음에 그 그림을 읽는 그리기에 대신 물려 준다(alias).
// #define SF_FUSE_DUMP   // 시험용: 다르게 나온 대조를 C:/Temp 에 적는다
#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <cstdint>
#include <cstring>
#include <vector>
#include <memory>
#include <unordered_map>
#include <algorithm>
#ifdef SF_FUSE_DUMP
#include <cstdio>
#endif
#include "tablecopy.h"
#include "fuse_core.h"
#include "fuse_tails.h"
#pragma warning(disable:4324)   // 상수 내용은 16바이트로 맞춘다(게임이 SSE 로 쓴다)

bool BarNow(D3D11_RECT* r); void BarPut(const D3D11_RECT& r); uint32_t BlurRule();   // barcut.cpp: 지금 걸려 있는 검은 띠 가위. blurlean.cpp: 색을 8비트로 줄이는 규칙(1 이 아는 규칙)
struct SfFuseStatus { uint64_t regions, draws, held, joined, saved, late, miss, spared, copied, twinChecked, twinBad, twinPixels; uint32_t twinMax, plans, chains, failed, waiting, warmUs, made, on, slow, codeKb; };
static_assert(sizeof(SfFuseStatus)==136,"관리 코드와 네이티브 상태 ABI");

namespace {
constexpr UINT SLOTS=160, DEVSLOTS=96, CBMAX=1024, SRVS=16, SMPS=16, CBS=14, VCBS=8; constexpr int MOST=8;
typedef ID3D11DeviceContext Ctx;
template<class T> void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
ID3D11Device* device; Ctx* context; ID3D11DeviceContext1* context1; SfFuseStatus st; volatile LONG twin, salt, replan;   // 시험용: twin 대조, salt 처음 보는 셰이더로, replan 계획 다시
void* mine[SLOTS]; void** orig; void** copied; bool open, busy; template<class F> F Orig(int slot) { return reinterpret_cast<F>(orig[slot]); }
struct Busy { Busy() { busy=true; } ~Busy() { busy=false; } };
ID3D11Resource* ResourceOf(ID3D11View* v) { if(!v) return nullptr; ID3D11Resource* r=nullptr; v->GetResource(&r); if(r) r->Release(); return r; }   // 묶여 있는 동안은 살아 있다
bool Tail(uint64_t h) { return std::binary_search(std::begin(fuseTails),std::end(fuseTails),h); }

// 셰이더 기억: 게임이 만들 때 바이트코드를 적어 둔다. 어느 스레드에서나 불린다
struct Code { uint64_t hash; std::vector<uint8_t> bytes; };
void* devMine[DEVSLOTS]; void** devOrig; SRWLOCK lock=SRWLOCK_INIT; std::unordered_map<void*,std::shared_ptr<Code>>* codes; std::unordered_map<uint64_t,std::shared_ptr<Code>>* kinds; size_t kept; volatile LONG made;   // kinds: 내용이 같은 셰이더는 한 벌만 둔다. kept: 그 크기 합
uint64_t Hash(const void* p,size_t n) { uint64_t h=14695981039346656037ull; auto b=static_cast<const uint8_t*>(p); for(size_t i=0;i<n;i++) { h^=b[i]; h*=1099511628211ull; } return h; }
void Remember(void* s,const void* code,SIZE_T n) { InterlockedIncrement(&made); try { auto b=static_cast<const uint8_t*>(code); const uint64_t h=Hash(code,n); AcquireSRWLockExclusive(&lock); try { if(!codes) { codes=new std::unordered_map<void*,std::shared_ptr<Code>>(); kinds=new std::unordered_map<uint64_t,std::shared_ptr<Code>>(); } auto& c=(*kinds)[h]; if(!c || c->bytes.size()!=n || memcmp(c->bytes.data(),b,n)) { c=std::make_shared<Code>(Code{h,std::vector<uint8_t>(b,b+n)}); kept+=n; } (*codes)[s]=c; } catch(...) {} ReleaseSRWLockExclusive(&lock); } catch(...) {} }
HRESULT STDMETHODCALLTYPE HVs(ID3D11Device* d,const void* p,SIZE_T n,ID3D11ClassLinkage* l,ID3D11VertexShader** s) { const HRESULT r=reinterpret_cast<HRESULT(STDMETHODCALLTYPE*)(ID3D11Device*,const void*,SIZE_T,ID3D11ClassLinkage*,ID3D11VertexShader**)>(devOrig[12])(d,p,n,l,s); if(SUCCEEDED(r) && s && *s && p) Remember(*s,p,n); return r; }
HRESULT STDMETHODCALLTYPE HPs(ID3D11Device* d,const void* p,SIZE_T n,ID3D11ClassLinkage* l,ID3D11PixelShader** s) { const HRESULT r=reinterpret_cast<HRESULT(STDMETHODCALLTYPE*)(ID3D11Device*,const void*,SIZE_T,ID3D11ClassLinkage*,ID3D11PixelShader**)>(devOrig[15])(d,p,n,l,s); if(SUCCEEDED(r) && s && *s && p) Remember(*s,p,n); return r; }
std::shared_ptr<Code> CodeOf(void* s) { std::shared_ptr<Code> c; AcquireSRWLockShared(&lock); if(codes) { auto i=codes->find(s); if(i!=codes->end()) c=i->second; } ReleaseSRWLockShared(&lock); return c; }

// 상수 버퍼의 내용: 구간 안에서 게임이 새로 쓰면 우리 메모리에 받았다가 옮겨 준다. known 이 거짓이면 내용을 모른다
struct Buffer { ID3D11Buffer* b; UINT size; bool constant, mapped; uint32_t known; void* real; uint32_t version; alignas(16) uint8_t data[CBMAX]; };
std::vector<std::unique_ptr<Buffer>> buffers; std::vector<ID3D11Resource*> keys; int mapped; uint32_t versions, epoch=1;   // known==epoch: 이번 구간에 새로 쓴 내용
Buffer* Find(ID3D11Resource* r,bool add)
{
    for(size_t i=0,n=keys.size();i<n;i++) if(keys[i]==r) return buffers[i].get(); if(!add || buffers.size()>=256) return nullptr; D3D11_RESOURCE_DIMENSION k; r->GetType(&k); if(k!=D3D11_RESOURCE_DIMENSION_BUFFER) return nullptr;
    auto n=std::make_unique<Buffer>(); n->b=static_cast<ID3D11Buffer*>(r); n->b->AddRef(); D3D11_BUFFER_DESC d; n->b->GetDesc(&d); n->size=d.ByteWidth; n->constant=(d.BindFlags&D3D11_BIND_CONSTANT_BUFFER) && d.ByteWidth<=CBMAX && d.Usage==D3D11_USAGE_DYNAMIC; n->known=0; n->mapped=false; n->real=nullptr; n->version=0; keys.reserve(keys.size()+1); buffers.push_back(std::move(n)); keys.push_back(r); return buffers.back().get();
}

struct Range { ID3D11Buffer* b; UINT first,num; uint32_t version; UINT size; bool has; alignas(16) uint8_t data[CBMAX]; };
struct Part
{
    ID3D11VertexShader* vs; ID3D11PixelShader* ps; ID3D11InputLayout* il; D3D11_PRIMITIVE_TOPOLOGY pt; ID3D11Buffer *vb,*ib; UINT stride,voff,ioff; DXGI_FORMAT ifmt; ID3D11RasterizerState* rs; ID3D11BlendState* bs; float bf[4]; UINT bm; ID3D11DepthStencilState* dss; UINT ref;
    ID3D11RenderTargetView *rtv, *more[7]; ID3D11DepthStencilView* dsv; D3D11_VIEWPORT vp; UINT vpn; ID3D11ShaderResourceView* srv[SRVS]; ID3D11SamplerState* smp[SMPS]; Range cb[CBS], vcb[VCBS]; uint32_t cbMask, vcbMask; bool indexed; UINT n,start; INT base; D3D11_RECT bar; bool barOn;
};
Part parts[MOST], now; int held;

// 어디를 이을지. 셰이더 정보와 이은 셰이더는 순서들끼리 나눠 쓴다
struct Info { ID3D11PixelShader* ps; std::shared_ptr<Code> code; fuse::Shader s; bool heavy=false, bar=false; };   // heavy: 반복문이 있거나 그림을 여러 번 읽는다. bar: 검은 띠를 두르는 필터
struct Chain { ID3D11PixelShader* ps=nullptr; fuse::Linked map; int n=0; bool warm=false, bad=false; ULONGLONG at=0; };
struct Step { void *ps,*vs,*bs,*dss,*rs; DXGI_FORMAT fmt; UINT w,h; bool fit; uint32_t cbs, vcbs, srvs; UINT views, samplers; int slot; fuse::Tap tap; Chain* end; int index; bool hold; };   // hold: 미룬다. end: 여기서 이어 그린다. index: 묶음 안 차례
struct Plan { volatile LONG state=0; std::vector<Step> steps; std::vector<Chain*> chains; int misses=0; };   // state: 0 만드는 중, 1 됨, 2 이을 것 없음
struct Look { void *ps,*vs,*bs,*dss,*rs; ID3D11Resource *rt, *srv[8]; DXGI_FORMAT fmt; UINT w,h,n; bool fit; };
struct Job { Plan* plan; std::vector<Look> looks; };
std::unordered_map<uint64_t,std::unique_ptr<Plan>> plans; std::unordered_map<void*,std::unique_ptr<Info>> infos; std::unordered_map<uint64_t,std::unique_ptr<Chain>> chains; std::unordered_map<void*,uint32_t> vertexCbs; SRWLOCK work=SRWLOCK_INIT; volatile LONG jobs;
volatile LONG rest[3]; LONG gen[2]; int quiet[2];   // rest: 관리 쪽이 읽는 답. 필터 구성 번호<<8 | 이을 것이 없던 구간이 이어진 횟수. [2] 는 GPU 가 한 프레임 넘게 뒤처졌는지 최근 답들(비트 하나씩, 새것이 아래)
ID3D11Query* fence; bool fenced;
void Mark() { if(!device) return; if(!fence) { const D3D11_QUERY_DESC d={D3D11_QUERY_EVENT,0}; if(FAILED(device->CreateQuery(&d,&fence))) return; } context->End(fence); fenced=true; }
void Ask() { if(!fenced) return; fenced=false; BOOL done=FALSE; rest[2]=rest[2]<<1|(context->GetData(fence,&done,sizeof(done),D3D11_ASYNC_GETDATA_DONOTFLUSH)==S_FALSE?1:0); }   // 앞 프레임 시작에 남긴 표시를 다음 프레임 시작에 본다. 기다리지 않는다
Plan *last[2], *plan; int camera, step; bool match, looking, wantLook[2]; uint64_t key; std::vector<Look> looks;

double Now() { LARGE_INTEGER a,f; QueryPerformanceCounter(&a); QueryPerformanceFrequency(&f); return static_cast<double>(a.QuadPart)*1e6/static_cast<double>(f.QuadPart); }
// 시험용 발자국: 그래픽 장치가 끊기면 마지막 일들을 적는다
// #define SF_FUSE_TRAIL
#ifdef SF_FUSE_TRAIL
struct Mark { double t; const char* what; uint64_t a,b; DWORD tid; }; Mark trail[4096]; volatile LONG trailAt; bool lostTold;
void Trail(const char* what,uint64_t a=0,uint64_t b=0) { const LONG i=InterlockedIncrement(&trailAt)-1; trail[i&4095]={Now(),what,a,b,GetCurrentThreadId()}; }
void Lost(const char* where)
{
    if(lostTold || !device) return; const HRESULT h=device->GetDeviceRemovedReason(); if(h==S_OK) return; lostTold=true; FILE* f=nullptr; if(fopen_s(&f,"C:/Temp/fusetrail.txt","w") || !f) return; const double t=Now(); fprintf(f,"reason %08lx at %s regions %llu joined %llu\n",static_cast<unsigned long>(h),where,st.regions,st.joined);
    const LONG n=trailAt; for(LONG i=n>4096?n-4096:0;i<n;i++) { const Mark& m=trail[i&4095]; fprintf(f,"%10.0f %5lu %s %llx %llx\n",m.t-t,m.tid,m.what,m.a,m.b); } fclose(f);
}
#else
#define Trail(...) (void)0
#define Lost(x) (void)0
#endif
// 정점 셰이더가 쓰는 상수 버퍼(선언만 훑는다)
uint32_t CbsOf(const std::vector<uint8_t>& b)
{
    auto u=[&](size_t at) { uint32_t v=0; if(at+4<=b.size()) memcpy(&v,&b[at],4); return v; }; uint32_t mask=0; const uint32_t n=u(28); if(n>32) return ~0u;
    for(uint32_t c=0;c<n;c++) { const size_t at=u(32+c*4); const uint32_t tag=u(at); if(tag!=0x52444853u && tag!=0x58454853u) continue; const size_t end=at+8+static_cast<size_t>(u(at+12))*4; for(size_t i=at+16;i<end && i+4<=b.size();) { const uint32_t w=u(i), op=w&0x7ff, len=op==53?u(i+4):(w>>24&0x7f); if(!len) return ~0u; if(op==89) { if(u(i+8)>=VCBS) return ~0u; mask|=1u<<u(i+8); } i+=static_cast<size_t>(len)*4; } }
    return mask;
}
Info* InfoOf(void* ps) { auto i=infos.find(ps); if(i!=infos.end()) return i->second.get(); auto c=CodeOf(ps); auto n=std::make_unique<Info>(); n->ps=static_cast<ID3D11PixelShader*>(ps); n->ps->AddRef(); if(c) { n->code=c; n->s=fuse::Parse(c->bytes.data(),c->bytes.size()); int reads=0; for(auto& o:n->s.ops) { if(o.code==48) n->heavy=true; if(o.code>=fuse::opSampleFirst && o.code<=fuse::opSampleLast) reads++; } if(reads>6) n->heavy=true; for(uint64_t h:fuseBars) if(h==c->hash) n->bar=true; } auto p=n.get(); infos[ps]=std::move(n); return p; }   // 붙잡고 있어 주소가 다른 셰이더에 다시 쓰이지 않는다
uint64_t Same(void* vs) { auto c=CodeOf(vs); return c?c->hash:0; }
bool Join(const Look& a,const Look& b,int& slot,fuse::Tap& tap)
{
    if(!a.fit || !b.fit || a.w!=b.w || a.h!=b.h || a.fmt!=b.fmt || !Same(a.vs) || Same(a.vs)!=Same(b.vs)) return false; Info *x=InfoOf(a.ps), *y=InfoOf(b.ps); if(!x->s.ok || !y->s.ok || !y->code || !Tail(y->code->hash)) return false; slot=-1;
    for(int i=0;i<8;i++) if((y->s.srvs>>i&1) && b.srv[i]==a.rt) { if(slot>=0) return false; slot=i; } if(slot<0) return false; tap=fuse::SamePlace(y->s,static_cast<uint32_t>(slot)); return tap.ok && !(x->s.srvs>>SRVS) && !(y->s.srvs>>8);
}
void Work(Job& j)
{
    auto& L=j.looks; Plan& p=*j.plan; const int n=static_cast<int>(L.size()); p.steps.resize(L.size()); std::vector<int> slot(L.size(),-1); std::vector<fuse::Tap> tap(L.size());
    for(int i=0;i<n;i++) { Step& s=p.steps[i]; const Look& l=L[i]; s={l.ps,l.vs,l.bs,l.dss,l.rs,l.fmt,l.w,l.h,l.fit,0,0,0,0,0,-1,fuse::Tap(),nullptr,0,false}; Info* f=InfoOf(l.ps); s.cbs=f->s.cbs; s.srvs=f->s.srvs; for(UINT b=0;b<SRVS;b++) { if(f->s.srvs>>b&1) s.views=b+1; if(f->s.samplers>>b&1) s.samplers=b+1; } auto v=vertexCbs.find(l.vs); if(v==vertexCbs.end()) { auto c=CodeOf(l.vs); v=vertexCbs.emplace(l.vs,c?CbsOf(c->bytes):~0u).first; } s.vcbs=v->second; }
    for(int i=0;i<n;)
    {
        int e=i; bool heavy=InfoOf(L[i].ps)->heavy; while(e+1<n && e+1-i<MOST-1 && !(heavy && InfoOf(L[e+1].ps)->bar) && p.steps[i].vcbs!=~0u && Join(L[e],L[e+1],slot[e+1],tap[e+1])) { bool again=false; for(int k=e+2;k<n && !again;k++) { const Info* f=InfoOf(L[k].ps); for(int r=0;r<8;r++) if(L[k].srv[r] && L[k].srv[r]==L[e].rt && (!f->s.ok || (f->s.srvs>>r&1))) again=true; if(L[k].rt==L[e].rt) break; } if(again) break; e++; heavy=heavy || InfoOf(L[e].ps)->heavy; }   // 뒤에서 그 그림을 또 읽으면 잇지 않는다. 무거운 필터는 띠와 잇지 않는다: 띠에 가릴 자리를 건너뛰던 것(BarCut)이 이으면 다시 계산된다(Windflower 38초 0.94 -> 1.03ms)
        Chain* c=nullptr;
        for(;e>i;e--)
        {
            if(e==n-1 && e==i+1) { bool round=false; for(int r=0;r<8;r++) if((p.steps[i].srvs>>r&1) && L[i].srv[r]==L[e].rt) round=true; if(round) break; }   // 화면에서 읽어 화면에 쓰는 딱 둘: 옮기는 값이 아낀 값과 같다
            uint64_t k=1469598103934665603ull^static_cast<uint64_t>(salt); for(int q=i;q<=e;q++) { k^=reinterpret_cast<uintptr_t>(L[q].ps)+static_cast<uint64_t>(slot[q]+1)*0x9e3779b97f4a7c15ull; k*=1099511628211ull; } auto& at=chains[k];
            if(!at)
            {
                at=std::make_unique<Chain>(); at->n=e-i+1; std::vector<fuse::Shader*> ps; std::vector<uint32_t> from; for(int q=i;q<=e;q++) { ps.push_back(&infos[L[q].ps]->s); from.push_back(q==i?0:static_cast<uint32_t>(slot[q])); }
                Trail("link",static_cast<uint64_t>(at->n)); at->map=fuse::Link(ps,from,salt?static_cast<uint32_t>(salt)+static_cast<uint32_t>(chains.size()):0u); if(!at->map.ok || at->map.srvs.size()>SRVS || FAILED(device->CreatePixelShader(at->map.bytes.data(),at->map.bytes.size(),nullptr,&at->ps))) { at->bad=true; st.failed++; } else st.chains++; at->at=GetTickCount64();
            }
            if(!at->bad) { c=at.get(); break; }
        }
        if(c) { for(int q=i;q<=e;q++) { Step& s=p.steps[q]; s.index=q-i; s.hold=q<e; if(q>i) { s.slot=slot[q]; s.tap=tap[q]; } } p.steps[e].end=c; p.chains.push_back(c); } i=e+1;
    }
    Trail("planned",static_cast<uint64_t>(n),p.chains.size()); Lost("plan"); InterlockedExchange(&p.state,p.chains.empty()?2:1);
}
void CALLBACK Pool(PTP_CALLBACK_INSTANCE,void* x) { std::unique_ptr<Job> j(static_cast<Job*>(x)); AcquireSRWLockExclusive(&work); try { Work(*j); } catch(...) { InterlockedExchange(&j->plan->state,2); } ReleaseSRWLockExclusive(&work); for(auto& l:j->looks) { static_cast<IUnknown*>(l.ps)->Release(); static_cast<IUnknown*>(l.vs)->Release(); } InterlockedDecrement(&jobs); }

// 상태 적기와 다시 묶기
UINT Top(uint32_t m) { UINT n=0; while(m) { n++; m>>=1; } return n; }
void Get(Range& r,ID3D11Buffer* b,UINT first,UINT num) { r.b=b; r.first=first; r.num=num; r.has=false; r.version=0; if(!b) return; if(Buffer* x=Find(b,true)) { r.version=x->version; r.size=x->size; if(x->known==epoch && !first) { memcpy(r.data,x->data,x->size); r.has=true; } } }
void Grab(Part& p,uint32_t cbs,uint32_t vcbs,UINT views=SRVS,UINT samplers=SMPS)
{
    context->VSGetShader(&p.vs,nullptr,nullptr); context->PSGetShader(&p.ps,nullptr,nullptr); context->IAGetInputLayout(&p.il); context->IAGetPrimitiveTopology(&p.pt); context->IAGetVertexBuffers(0,1,&p.vb,&p.stride,&p.voff); context->IAGetIndexBuffer(&p.ib,&p.ifmt,&p.ioff); context->RSGetState(&p.rs); context->OMGetBlendState(&p.bs,p.bf,&p.bm); context->OMGetDepthStencilState(&p.dss,&p.ref);
    { ID3D11RenderTargetView* t[8]={}; context->OMGetRenderTargets(8,t,&p.dsv); p.rtv=t[0]; for(int i=0;i<7;i++) p.more[i]=t[i+1]; } p.vpn=1; context->RSGetViewports(&p.vpn,&p.vp); if(views) context->PSGetShaderResources(0,views,p.srv); if(samplers) context->PSGetSamplers(0,samplers,p.smp); ID3D11Buffer* b[CBS]; UINT f[CBS], n[CBS]; p.cbMask=cbs; p.vcbMask=vcbs;
    const UINT pn=Top(cbs), vn=Top(vcbs); if(pn) context1->PSGetConstantBuffers1(0,pn,b,f,n); for(UINT i=0;i<pn;i++) if(cbs>>i&1) Get(p.cb[i],b[i],f[i],n[i]); else Drop(b[i]); if(vn) context1->VSGetConstantBuffers1(0,vn,b,f,n); for(UINT i=0;i<vn;i++) if(vcbs>>i&1) Get(p.vcb[i],b[i],f[i],n[i]); else Drop(b[i]);
    p.bar=D3D11_RECT{}; p.barOn=BarNow(&p.bar);
}
void Free(Part& p) { Drop(p.vs); Drop(p.ps); Drop(p.il); Drop(p.vb); Drop(p.ib); Drop(p.rs); Drop(p.bs); Drop(p.dss); Drop(p.rtv); for(auto& x:p.more) Drop(x); Drop(p.dsv); for(auto& x:p.srv) Drop(x); for(auto& x:p.smp) Drop(x); for(UINT i=0;i<CBS;i++) if(p.cbMask>>i&1) Drop(p.cb[i].b); for(UINT i=0;i<VCBS;i++) if(p.vcbMask>>i&1) Drop(p.vcb[i].b); p.cbMask=p.vcbMask=0; }
// 적어 둔 뒤 게임이 그 버퍼를 새로 썼으면 적어 둔 내용을 우리 버퍼에 담아 대신 묶는다
ID3D11Buffer* pool[64]; UINT poolAt;
ID3D11Buffer* Fill(const Range& r)
{
    Buffer* x=Find(r.b,false); if(!r.has || !x || x->version==r.version) return r.b; auto& b=pool[poolAt++&63]; if(!b) { const D3D11_BUFFER_DESC d={CBMAX,D3D11_USAGE_DYNAMIC,D3D11_BIND_CONSTANT_BUFFER,D3D11_CPU_ACCESS_WRITE,0,0}; if(FAILED(device->CreateBuffer(&d,nullptr,&b))) return r.b; }
    D3D11_MAPPED_SUBRESOURCE m; if(FAILED(Orig<HRESULT(STDMETHODCALLTYPE*)(Ctx*,ID3D11Resource*,UINT,D3D11_MAP,UINT,D3D11_MAPPED_SUBRESOURCE*)>(14)(context,b,0,D3D11_MAP_WRITE_DISCARD,0,&m))) return r.b; memcpy(m.pData,r.data,r.size); Orig<void(STDMETHODCALLTYPE*)(Ctx*,ID3D11Resource*,UINT)>(15)(context,b,0); return b;
}
void Bind(bool pixel,UINT i,const Range& r,bool old)
{
    if(!r.b) { ID3D11Buffer* none=nullptr; if(pixel) context->PSSetConstantBuffers(i,1,&none); else context->VSSetConstantBuffers(i,1,&none); return; } ID3D11Buffer* b=old?Fill(r):r.b; const UINT f=r.first, n=r.num;
    if(b!=r.b) { if(pixel) context->PSSetConstantBuffers(i,1,&b); else context->VSSetConstantBuffers(i,1,&b); } else if(pixel) context1->PSSetConstantBuffers1(i,1,&b,&f,&n); else context1->VSSetConstantBuffers1(i,1,&b,&f,&n);
}
void Put(const Part& p,bool old)
{
    ID3D11ShaderResourceView* none[SRVS]={}; context->PSSetShaderResources(0,SRVS,none); { ID3D11RenderTargetView* t[8]={p.rtv}; UINT n=1; for(UINT i=0;i<7;i++) if((t[i+1]=p.more[i])!=nullptr) n=i+2; context->OMSetRenderTargets(n,t,p.dsv); } BarPut(p.barOn?p.bar:D3D11_RECT{0,0,32767,32767}); context->PSSetShaderResources(0,SRVS,p.srv); context->PSSetSamplers(0,SMPS,p.smp); context->VSSetShader(p.vs,nullptr,0); context->PSSetShader(p.ps,nullptr,0);
    context->IASetInputLayout(p.il); context->IASetPrimitiveTopology(p.pt); context->IASetVertexBuffers(0,1,&p.vb,&p.stride,&p.voff); context->IASetIndexBuffer(p.ib,p.ifmt,p.ioff); context->RSSetState(p.rs); context->OMSetBlendState(p.bs,p.bf,p.bm); context->OMSetDepthStencilState(p.dss,p.ref); if(p.vpn) context->RSSetViewports(1,&p.vp);
    for(UINT i=0;i<CBS;i++) if(p.cbMask>>i&1) Bind(true,i,p.cb[i],old); for(UINT i=0;i<VCBS;i++) if(p.vcbMask>>i&1) Bind(false,i,p.vcb[i],old);
}
void Raw(const Part& p) { if(p.indexed) Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,UINT,INT)>(12)(context,p.n,p.start,p.base); else Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,UINT)>(13)(context,p.n,p.start); }

// 우리 그림: 그림 aliasOf 의 내용은 지금 spare 에 있다
ID3D11Texture2D* spare; ID3D11RenderTargetView* spareOut; ID3D11ShaderResourceView* spareIn; D3D11_TEXTURE2D_DESC spareDesc; ID3D11Resource *aliasOf, *lastRt; bool aliasRead;
void DropSpare() { Drop(spareIn); Drop(spareOut); Drop(spare); aliasOf=nullptr; }
bool Spare(ID3D11Resource* like,DXGI_FORMAT view)
{
    D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(like)->GetDesc(&d); if(spare && spareDesc.Width==d.Width && spareDesc.Height==d.Height && spareDesc.Format==d.Format) return true; DropSpare(); d.MiscFlags=0; d.CPUAccessFlags=0; d.Usage=D3D11_USAGE_DEFAULT; d.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
    const CD3D11_RENDER_TARGET_VIEW_DESC r(D3D11_RTV_DIMENSION_TEXTURE2D,view); const CD3D11_SHADER_RESOURCE_VIEW_DESC s(D3D11_SRV_DIMENSION_TEXTURE2D,view,0,1); if(FAILED(device->CreateTexture2D(&d,nullptr,&spare)) || FAILED(device->CreateRenderTargetView(spare,&r,&spareOut)) || FAILED(device->CreateShaderResourceView(spare,&s,&spareIn))) { DropSpare(); return false; } spareDesc=d; return true;
}
void Settle() { if(!aliasOf) return; Busy b; context->CopyResource(aliasOf,spare); st.copied++; aliasOf=nullptr; }   // 우리가 모르는 일이 그 그림을 쓰려 한다: 진짜 그림에 옮겨 놓는다

// 미뤄 둔 것을 원래 차례대로 그린다
void Late(int upto) { for(int i=0;i<upto;i++) { Put(parts[i],true); Raw(parts[i]); if(aliasOf && ResourceOf(parts[i].rtv)==aliasOf) aliasOf=nullptr; } }
void FreeHeld() { for(int i=0;i<held;i++) Free(parts[i]); held=0; }
void Flush() { if(!held) return; Busy b; Trail("late",static_cast<uint64_t>(held)); Grab(now,(1u<<CBS)-1,(1u<<VCBS)-1); Late(held); Put(now,false); Free(now); st.late+=held; FreeHeld(); }
void Other() { if(busy) return; Flush(); Settle(); }   // 이 구간에서 드문 명령: 전부 제자리로 돌려놓고 지나간다
// 이 그림을 읽거나 쓰거나 지우려 한다: 미뤄 둔 그리기나 우리 그림과 얽힌 때만 제자리로 돌려놓는다
void Touch(ID3D11Resource* r,bool gone=false) { if(busy || !r) return; bool hit=false; for(int i=0;i<held && !hit;i++) { if(ResourceOf(parts[i].rtv)==r) hit=true; for(auto v:parts[i].srv) if(v && ResourceOf(v)==r) hit=true; } if(hit) Flush(); if(aliasOf==r) { if(gone) aliasOf=nullptr; else Settle(); } }
bool HeldUses(ID3D11Resource* r) { for(int i=0;i<held;i++) { const Part& p=parts[i]; if(p.vb==r || p.ib==r) return true; for(UINT k=0;k<CBS;k++) if((p.cbMask>>k&1) && p.cb[k].b==r && !p.cb[k].has) return true; for(UINT k=0;k<VCBS;k++) if((p.vcbMask>>k&1) && p.vcb[k].b==r && !p.vcb[k].has) return true; } return false; }

// 이어 그리며 바꾼 칸만 되돌린다
void Back(const Part& p,const Chain& c,bool target,UINT views,UINT samplers)
{
    if(target) { ID3D11ShaderResourceView* none[SRVS]={}; context->PSSetShaderResources(0,SRVS,none); ID3D11RenderTargetView* t[8]={p.rtv}; UINT n=1; for(UINT i=0;i<7;i++) if((t[i+1]=p.more[i])!=nullptr) n=i+2; context->OMSetRenderTargets(n,t,p.dsv); context->PSSetShaderResources(0,SRVS,p.srv); } else if(views) context->PSSetShaderResources(0,views,p.srv);
    if(samplers) context->PSSetSamplers(0,samplers,p.smp); for(UINT i=0;i<c.map.cbs.size();i++) Bind(true,i,p.cb[i],false); context->PSSetShader(p.ps,nullptr,0);
}
// 이어 그리기에 쓸 상수·그림·샘플러를 모은다. 마지막 셰이더 것은 지금 묶여 있는 것
void Run(const Chain& c,const Part& cur,ID3D11RenderTargetView* to,ID3D11RenderTargetView* probe=nullptr)
{
    const int end=c.n-1; auto from=[&](int part) -> const Part& { return part==end?cur:parts[part]; }; if(to) { ID3D11ShaderResourceView* none[SRVS]={}; context->PSSetShaderResources(0,SRVS,none); context->OMSetRenderTargets(1,&to,to==probe?nullptr:cur.dsv); }
    ID3D11ShaderResourceView* v[SRVS]={}; for(size_t i=0;i<c.map.srvs.size();i++) v[i]=from(c.map.srvs[i].part).srv[c.map.srvs[i].slot]; ID3D11SamplerState* s[SMPS]={}; for(size_t i=0;i<c.map.samplers.size();i++) s[i]=from(c.map.samplers[i].part).smp[c.map.samplers[i].slot];
    if(twin==2) v[0]=nullptr;   // 시험: 일부러 틀리게
    if(!c.map.srvs.empty()) context->PSSetShaderResources(0,static_cast<UINT>(c.map.srvs.size()),v); if(!c.map.samplers.empty()) context->PSSetSamplers(0,static_cast<UINT>(c.map.samplers.size()),s);
    for(size_t i=0;i<c.map.cbs.size();i++) Bind(true,static_cast<UINT>(i),from(c.map.cbs[i].part).cb[c.map.cbs[i].slot],c.map.cbs[i].part!=end); context->PSSetShader(c.ps,nullptr,0); Raw(cur);
}
#ifdef SF_FUSE_DUMP
// 시험용 빌드에서만: 다르게 나온 한 번을 통째로 적어 게임 밖에서 다시 그려 본다(tools/fusecheck/fusereplay.cpp)
struct Dump
{
    FILE* f=nullptr; int no=0;
    void Put(uint32_t tag,uint32_t id,uint32_t a,uint32_t b,uint32_t c,const void* p,size_t n) { const uint32_t h[6]={tag,id,a,b,c,static_cast<uint32_t>(n)}; fwrite(h,4,6,f); if(n) fwrite(p,1,n,f); }
    void Tex(uint32_t tag,uint32_t id,ID3D11Resource* res,uint32_t view) { ID3D11Texture2D* t=nullptr; if(!res || FAILED(res->QueryInterface(__uuidof(ID3D11Texture2D),reinterpret_cast<void**>(&t)))) return; D3D11_TEXTURE2D_DESC d; t->GetDesc(&d); d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.MiscFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; d.MipLevels=1; d.ArraySize=1; ID3D11Texture2D* r=nullptr;
        if(SUCCEEDED(device->CreateTexture2D(&d,nullptr,&r))) { context->CopySubresourceRegion(r,0,0,0,0,t,0,nullptr); D3D11_MAPPED_SUBRESOURCE m; if(SUCCEEDED(context->Map(r,0,D3D11_MAP_READ,0,&m))) { const bool bc=d.Format>=70 && d.Format<=99; const UINT rows=bc?(d.Height+3)/4:d.Height; std::vector<uint8_t> v; for(UINT y=0;y<rows;y++) { auto q=static_cast<const uint8_t*>(m.pData)+static_cast<size_t>(y)*m.RowPitch; v.insert(v.end(),q,q+m.RowPitch); } Put(tag,id,d.Width,d.Height,view,v.data(),v.size()); Put(tag+100,id,m.RowPitch,d.Format,rows,nullptr,0); context->Unmap(r,0); } Drop(r); } t->Release(); }
    void Buf(uint32_t tag,uint32_t id,ID3D11Buffer* b,UINT at,UINT n,uint32_t extra) { if(!b) return; D3D11_BUFFER_DESC d; b->GetDesc(&d); if(at>=d.ByteWidth) return; n=std::min(n,d.ByteWidth-at); D3D11_BUFFER_DESC k={n,D3D11_USAGE_STAGING,0,D3D11_CPU_ACCESS_READ,0,0}; ID3D11Buffer* r=nullptr; if(FAILED(device->CreateBuffer(&k,nullptr,&r))) return; const D3D11_BOX x={at,0,0,at+n,1,1}; context->CopySubresourceRegion(r,0,0,0,0,b,0,&x); D3D11_MAPPED_SUBRESOURCE m; if(SUCCEEDED(context->Map(r,0,D3D11_MAP_READ,0,&m))) { Put(tag,id,extra,at,0,m.pData,n); context->Unmap(r,0); } Drop(r); }
};
int dumps;
void DumpCase(const Chain& c,const Part& cur,ID3D11Resource* out,ID3D11Resource* before,ID3D11Resource* joined)
{
    if(dumps>=6) return; Dump d; char name[64]; sprintf_s(name,"C:/Temp/fusebad-%d.bin",dumps++); if(fopen_s(&d.f,name,"wb") || !d.f) return; auto part=[&](int i) -> const Part& { return i==c.n-1?cur:parts[i]; };
    for(int i=0;i<c.n;i++)
    {
        const Part& p=part(i); const uint32_t id=static_cast<uint32_t>(i)<<8; if(auto k=CodeOf(p.ps)) d.Put(1,id,0,0,0,k->bytes.data(),k->bytes.size()); if(auto k=CodeOf(p.vs)) d.Put(2,id,p.stride,0,0,k->bytes.data(),k->bytes.size());
        for(UINT k=0;k<SRVS;k++) if(p.srv[k]) { D3D11_SHADER_RESOURCE_VIEW_DESC v; p.srv[k]->GetDesc(&v); ID3D11Resource* r=ResourceOf(p.srv[k]); bool own=false; for(int q=0;q<i;q++) if(ResourceOf(part(q).rtv)==r) own=true; if(!own) d.Tex(3,id|k,r==out?before:r,v.Format); }
        for(UINT k=0;k<CBS;k++) if(p.cb[k].b) { if(p.cb[k].has) d.Put(4,id|k,p.cb[k].size,0,0,p.cb[k].data,p.cb[k].size); else d.Buf(4,id|k,p.cb[k].b,0,65536,0); } for(UINT k=0;k<VCBS;k++) if(p.vcb[k].b) { if(p.vcb[k].has) d.Put(5,id|k,p.vcb[k].size,0,0,p.vcb[k].data,p.vcb[k].size); else d.Buf(5,id|k,p.vcb[k].b,0,65536,0); }
        for(UINT k=0;k<SMPS;k++) if(p.smp[k]) { D3D11_SAMPLER_DESC q; p.smp[k]->GetDesc(&q); d.Put(6,id|k,0,0,0,&q,sizeof(q)); } d.Buf(7,id,p.vb,p.voff+static_cast<UINT>(p.base)*p.stride,p.stride*64,p.stride); d.Buf(8,id,p.ib,p.ioff+p.start*(p.ifmt==DXGI_FORMAT_R16_UINT?2u:4u),6*(p.ifmt==DXGI_FORMAT_R16_UINT?2u:4u),p.ifmt);
    }
    d.Put(9,0,0,0,0,c.map.bytes.data(),c.map.bytes.size()); d.Put(12,0,static_cast<uint32_t>(c.map.cbs.size()),static_cast<uint32_t>(c.map.srvs.size()),static_cast<uint32_t>(c.map.samplers.size()),nullptr,0); std::vector<uint8_t> z; for(auto* l:{&c.map.cbs,&c.map.srvs,&c.map.samplers}) for(auto& x:*l) { z.push_back(x.part); z.push_back(x.slot); } d.Put(13,0,0,0,0,z.data(),z.size()); d.Tex(10,0,out,28); d.Tex(11,0,joined,28); fclose(d.f);
}
#endif
bool Compare(ID3D11Texture2D* a,ID3D11Texture2D* b)
{
    bool same=true; D3D11_TEXTURE2D_DESC d; a->GetDesc(&d); d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.MiscFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; ID3D11Texture2D* r[2]={}; D3D11_MAPPED_SUBRESOURCE m[2]; if(SUCCEEDED(device->CreateTexture2D(&d,nullptr,&r[0])) && SUCCEEDED(device->CreateTexture2D(&d,nullptr,&r[1])))
    {
        context->CopyResource(r[0],a); context->CopyResource(r[1],b);
        if(SUCCEEDED(context->Map(r[0],0,D3D11_MAP_READ,0,&m[0]))) { if(SUCCEEDED(context->Map(r[1],0,D3D11_MAP_READ,0,&m[1])))
        {
            uint64_t bad=0; int most=0; for(UINT y=0;y<d.Height;y++) { auto p=static_cast<const uint8_t*>(m[0].pData)+static_cast<size_t>(y)*m[0].RowPitch, q=static_cast<const uint8_t*>(m[1].pData)+static_cast<size_t>(y)*m[1].RowPitch; if(!memcmp(p,q,static_cast<size_t>(d.Width)*4)) continue; for(UINT x=0;x<d.Width;x++) if(memcmp(p+x*4,q+x*4,4)) { bad++; for(int k=0;k<4;k++) most=std::max(most,abs(p[x*4+k]-q[x*4+k])); } }
            st.twinChecked++; if(bad) { st.twinBad++; same=false; } st.twinPixels+=bad; st.twinMax=std::max(st.twinMax,static_cast<uint32_t>(most)); context->Unmap(r[1],0);
        } context->Unmap(r[0],0); }
    }
    Drop(r[0]); Drop(r[1]); return same;
}
// 새 셰이더는 만든 뒤 조금 두었다가 처음 한 번은 작은 그림에 그린다(드라이버의 첫 준비가 화면 그리기에 걸리지 않게). 상태도 입력도 진짜로 이어 그릴 때와 같아야 한다: 엉뚱한 정점 셰이더나 상수로 그리면 GPU 가 멈춘다
ID3D11Texture2D* tiny; ID3D11RenderTargetView* tinyOut; uint32_t warmed; double warmAt[256]; volatile LONG warmCount;   // 처음 그린 시각들(us): 끊김과 겹치는지 보려고
bool Ripe(const Chain& c) { return c.warm || (warmed!=epoch && GetTickCount64()-c.at>400); }
void Warm(Chain& c,const Part& cur)
{
    const double t=Now(); warmAt[warmCount&255]=t; InterlockedIncrement(&warmCount); warmed=epoch; c.warm=true; if(!tiny) { const D3D11_TEXTURE2D_DESC d={8,8,1,1,DXGI_FORMAT_R8G8B8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_RENDER_TARGET,0,0}; if(FAILED(device->CreateTexture2D(&d,nullptr,&tiny)) || FAILED(device->CreateRenderTargetView(tiny,nullptr,&tinyOut))) { Drop(tiny); return; } }
    Trail("warm",reinterpret_cast<uintptr_t>(c.ps)); Run(c,cur,tinyOut,tinyOut); Put(cur,false); const uint32_t us=static_cast<uint32_t>(Now()-t); st.warmUs=std::max(st.warmUs,us); if(us>1000) st.slow++;
}
// 계획의 묶음 끝에 왔다. 조건이 하나라도 다르면 거짓(원래대로 그린다)
bool Fuse(const Step& s,bool indexed,UINT n,UINT start,INT base)
{
    Chain& c=*s.end; if(held!=s.index || !Ripe(c)) return false; Busy b; const UINT views=std::max(s.views,static_cast<UINT>(c.map.srvs.size())), samplers=std::max(s.samplers,static_cast<UINT>(c.map.samplers.size())); if(twin || !c.warm) Grab(now,(1u<<CBS)-1,(1u<<VCBS)-1); else Grab(now,s.cbs|((1u<<c.map.cbs.size())-1),s.vcbs,SRVS,samplers); now.indexed=indexed; now.n=n; now.start=start; now.base=base; bool ok=now.bs==s.bs && now.dss==s.dss && now.rs==s.rs && now.rtv; ID3D11Resource* out=ResourceOf(now.rtv); D3D11_RENDER_TARGET_VIEW_DESC rd={};
    if(ok) { now.rtv->GetDesc(&rd); D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(out)->GetDesc(&d); ok=rd.Format==s.fmt && d.Width==s.w && d.Height==s.h; }
    for(int i=1;i<=held && ok;i++)   // 앞 그림을 정확히 그 자리에서 읽고, 다른 자리에서는 읽지 않는다
    {
        const Part& p=i==held?now:parts[i]; const Step& q=plan->steps[static_cast<size_t>(step)-static_cast<size_t>(held-i)]; ID3D11Resource* prev=ResourceOf(parts[i-1].rtv); for(int k=0;k<8;k++) { const bool is=prev && ResourceOf(p.srv[k])==prev; if(k==q.slot?!is:(is && (q.srvs>>k&1))) ok=false; }
        if(ok && q.tap.scaled) { const Range& r=p.cb[q.tap.cb]; float f[4]; ok=r.b && r.has && r.first==0 && (q.tap.row+1)*16<=r.size; if(ok) { memcpy(f,r.data+q.tap.row*16,16); ok=f[0]==1 && f[1]==1 && f[2]==0 && f[3]==0; } }
    }
    const Part& head=held?parts[0]:now; for(int i=1;i<=held && ok;i++) { const Part& p=i==held?now:parts[i]; for(UINT k=0;k<VCBS && ok;k++) if(s.vcbs>>k&1) { const Range &x=head.vcb[k], &y=p.vcb[k]; if(x.b!=y.b || x.first!=y.first || !x.b) ok=false; else if(x.version!=y.version) ok=x.has && y.has && !memcmp(x.data,y.data,x.size); } ok=ok && p.stride==head.stride && p.il==head.il && p.pt==head.pt; }   // 네모의 자리(정점 상수)가 다르면 같은 자리가 아니다
    bool same=false, ours=false, dead=false; if(ok) for(auto& m:c.map.srvs) { ID3D11Resource* v=ResourceOf((m.part==held?now:parts[m.part]).srv[m.slot]); if(v && v==out) same=true; if(v && v==spare) ours=true; if(v && v==aliasOf && m.part==held) ok=false; }
    for(int i=0;i<held;i++) if(aliasOf && ResourceOf(parts[i].rtv)==aliasOf) dead=true;   // 미뤄 둔 그리기가 덮어쓸 그림이었다: 우리 그림의 내용은 더 쓸 데가 없다
    if(ok && same) ok=!ours && (!aliasOf || aliasOf==out || dead) && Spare(out,rd.Format);
    if(!ok) { Free(now); st.miss++; if(++plan->misses>8) InterlockedExchange(&plan->state,2); return false; }
    if(!c.warm) { Warm(c,now); Free(now); return false; }   // 이번에는 원래대로 그린다
    if(twin && st.joined%8==0)
    {   // 시험: 원래대로 차례로 그린 것과 이어 그린 것을 바이트로 견준다. 화면에는 원래 것이 남는다
        D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(out)->GetDesc(&d); d.MiscFlags=0; ID3D11Texture2D *a=nullptr,*o=nullptr,*was=nullptr; ID3D11RenderTargetView* v=nullptr; const bool can=SUCCEEDED(device->CreateTexture2D(&d,nullptr,&a)) && SUCCEEDED(device->CreateTexture2D(&d,nullptr,&o)) && SUCCEEDED(device->CreateRenderTargetView(a,&rd,&v));
        if(can && SUCCEEDED(device->CreateTexture2D(&d,nullptr,&was))) context->CopyResource(was,out); if(can) { context->CopyResource(a,out); Run(c,now,v); context->CopyResource(o,a); } Late(held); Put(now,false); Raw(now); if(aliasOf==out || dead) aliasOf=nullptr; if(can && !Compare(static_cast<ID3D11Texture2D*>(out),o))
        {
#ifdef SF_FUSE_DUMP
            if(twin==1) DumpCase(c,now,out,was,o);
#endif
        }
        Drop(v); Drop(a); Drop(o); Drop(was); Put(now,false);
    }
    else { Run(c,now,same?spareOut:nullptr); Back(now,c,same,views,samplers); if(same) { aliasOf=out; aliasRead=false; st.spared++; } else if(aliasOf==out || dead) aliasOf=nullptr; }
    Trail("join",reinterpret_cast<uintptr_t>(c.ps),static_cast<uint64_t>(held)); lastRt=out; st.joined++; st.saved+=held; FreeHeld(); Free(now); return true;
}
// 처음 보는 순서를 살필 때만: 이 그리기가 화면 전체를 덮어쓰는 보통 필터인가
void See(ID3D11PixelShader* ps,ID3D11VertexShader* vs,bool indexed,UINT n)
{
    Look l={}; l.ps=ps; l.vs=vs; l.n=n; Part p={}; Grab(p,0,0); l.bs=p.bs; l.dss=p.dss; l.rs=p.rs; l.rt=ResourceOf(p.rtv); for(int i=0;i<8;i++) l.srv[i]=ResourceOf(p.srv[i]); bool fit=indexed && n==6 && ps && vs && p.rtv && p.vpn==1 && p.pt==D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST;
    if(fit) { D3D11_RENDER_TARGET_VIEW_DESC r; p.rtv->GetDesc(&r); D3D11_RESOURCE_DIMENSION k; l.rt->GetType(&k); l.fmt=r.Format; fit=(r.Format==DXGI_FORMAT_R8G8B8A8_UNORM || r.Format==DXGI_FORMAT_B8G8R8A8_UNORM) && r.ViewDimension==D3D11_RTV_DIMENSION_TEXTURE2D && k==D3D11_RESOURCE_DIMENSION_TEXTURE2D; if(fit) { D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(l.rt)->GetDesc(&d); l.w=d.Width; l.h=d.Height; fit=d.MipLevels==1 && d.ArraySize==1 && d.SampleDesc.Count==1 && p.vp.TopLeftX==0 && p.vp.TopLeftY==0 && p.vp.Width==static_cast<float>(d.Width) && p.vp.Height==static_cast<float>(d.Height); } }
    if(fit && p.bs) { D3D11_BLEND_DESC d; p.bs->GetDesc(&d); fit=!d.RenderTarget[0].BlendEnable && d.RenderTarget[0].RenderTargetWriteMask==15 && !d.AlphaToCoverageEnable; } if(fit && p.rs) { D3D11_RASTERIZER_DESC d; p.rs->GetDesc(&d); fit=!d.ScissorEnable && d.FillMode==D3D11_FILL_SOLID; }
    if(fit && p.dss) { D3D11_DEPTH_STENCIL_DESC d; p.dss->GetDesc(&d); fit=(!d.DepthEnable || d.DepthFunc==D3D11_COMPARISON_ALWAYS) && !d.StencilEnable; } else if(fit) fit=!p.dsv;
    for(int i=0;i<8 && fit;i++) if(p.srv[i]) { D3D11_SHADER_RESOURCE_VIEW_DESC d; p.srv[i]->GetDesc(&d); if(d.ViewDimension==D3D11_SRV_DIMENSION_TEXTURE2D && l.srv[i]==l.rt) fit=false; }
    l.fit=fit; Free(p); looks.push_back(l); if(ps) ps->AddRef(); if(vs) vs->AddRef();
}
void DropLooks() { for(auto& l:looks) { if(l.ps) static_cast<IUnknown*>(l.ps)->Release(); if(l.vs) static_cast<IUnknown*>(l.vs)->Release(); } looks.clear(); }

template<class D> void Do(bool indexed,UINT n,UINT start,INT base,D draw)
{
    if(!open || busy) { draw(); return; } ID3D11PixelShader* ps=nullptr; ID3D11VertexShader* vs=nullptr; context->PSGetShader(&ps,nullptr,nullptr); context->VSGetShader(&vs,nullptr,nullptr); if(ps) ps->Release(); if(vs) vs->Release(); st.draws++;
    key^=reinterpret_cast<uintptr_t>(ps)*31+reinterpret_cast<uintptr_t>(vs)+n; key*=1099511628211ull; if(looking) See(ps,vs,indexed,n); if(!plan) { step++; draw(); return; } const Step* s=nullptr; if(plan && match) { if(step<static_cast<int>(plan->steps.size()) && plan->steps[step].ps==ps && plan->steps[step].vs==vs && indexed && n==6) s=&plan->steps[step]; else match=false; }
    if(s && s->end && held && Fuse(*s,indexed,n,start,base)) { step++; return; }
    if(held && !(s && s->hold && s->index==held)) Flush();
    // 우리 그림에 있는 내용을 읽으면 그것을 물려 준다
    ID3D11ShaderResourceView* was[8]={}; UINT swapped=0; if(aliasOf) { Busy b; context->PSGetShaderResources(0,8,was); for(UINT i=0;i<8;i++) if(was[i] && ResourceOf(was[i])==aliasOf) { context->PSSetShaderResources(i,1,&spareIn); swapped|=1u<<i; } if(s && (swapped&s->srvs)) aliasRead=true; ID3D11RenderTargetView* v=nullptr; context->OMGetRenderTargets(1,&v,nullptr); lastRt=ResourceOf(v); Drop(v); }
    const auto back=[&] { if(swapped) { Busy b; for(UINT i=0;i<8;i++) if(swapped>>i&1) context->PSSetShaderResources(i,1,&was[i]); } for(auto& x:was) Drop(x); };
    if(s && s->hold && s->index==held && held<MOST-1)
    {
        Busy b; Part& p=parts[held]; Grab(p,s->cbs,s->vcbs,s->views,s->samplers); p.indexed=indexed; p.n=n; p.start=start; p.base=base; bool ok=p.bs==s->bs && p.dss==s->dss && p.rs==s->rs && p.rtv && !p.dsv; if(ok) { Chain* c=nullptr; for(size_t k=static_cast<size_t>(step);k<plan->steps.size() && !c;k++) c=plan->steps[k].end; ok=c && Ripe(*c); }
        if(ok) { held++; st.held++; step++; busy=false; back(); return; } Free(p);
    }
    if(held) { Flush(); }
    if(aliasOf) { ID3D11RenderTargetView* v=nullptr; context->OMGetRenderTargets(1,&v,nullptr); const bool onto=ResourceOf(v)==aliasOf; Drop(v); if(onto) { if(s && s->fit) { auto keep=aliasOf; draw(); back(); if(aliasOf==keep) aliasOf=nullptr; step++; return; } Settle(); } }
    draw(); back(); step++;
}
void STDMETHODCALLTYPE HDrawIndexed(Ctx* c,UINT n,UINT s,INT b) { Do(true,n,s,b,[&] { Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,UINT,INT)>(12)(c,n,s,b); }); }
void STDMETHODCALLTYPE HDraw(Ctx* c,UINT n,UINT s) { Do(false,n,s,0,[&] { Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,UINT)>(13)(c,n,s); }); }
HRESULT STDMETHODCALLTYPE HMap(Ctx* c,ID3D11Resource* r,UINT s,D3D11_MAP t,UINT f,D3D11_MAPPED_SUBRESOURCE* m)
{
    auto real=Orig<HRESULT(STDMETHODCALLTYPE*)(Ctx*,ID3D11Resource*,UINT,D3D11_MAP,UINT,D3D11_MAPPED_SUBRESOURCE*)>(14); if(!open || busy || !r || (!plan && !looking)) return real(c,r,s,t,f,m); if(t==D3D11_MAP_READ || t==D3D11_MAP_READ_WRITE) { Other(); return real(c,r,s,t,f,m); }
    if(t!=D3D11_MAP_WRITE_DISCARD) { if(Buffer* b=Find(r,false)) if(b->constant) { if(held && HeldUses(r)) Flush(); b->known=0; b->version=++versions; } return real(c,r,s,t,f,m); } if(held && HeldUses(r)) Flush(); Buffer* b=nullptr; try { b=Find(r,true); } catch(...) {} const HRESULT h=real(c,r,s,t,f,m); if(FAILED(h) || !b || !m) { if(b) { b->known=0; b->version=++versions; } return h; }
    b->version=++versions; if(!b->constant) return h; b->real=m->pData; b->mapped=true; mapped++; m->pData=b->data; return h;   // 게임은 우리 메모리에 쓰고, 풀 때 옮긴다
}
void STDMETHODCALLTYPE HUnmap(Ctx* c,ID3D11Resource* r,UINT s) { if(mapped && !busy) if(Buffer* b=Find(r,false)) if(b->mapped) { memcpy(b->real,b->data,b->size); b->mapped=false; mapped--; b->known=epoch; } Orig<void(STDMETHODCALLTYPE*)(Ctx*,ID3D11Resource*,UINT)>(15)(c,r,s); }
void Wrote(ID3D11Resource* d);
#define RARE(NAME,SLOT,PARAMS,ARGS) void STDMETHODCALLTYPE NAME PARAMS { if(open) Other(); Orig<void(STDMETHODCALLTYPE*) PARAMS>(SLOT) ARGS; }
RARE(HDrawII,20,(Ctx* c,UINT a,UINT b,UINT d,INT e,UINT f),(c,a,b,d,e,f)) RARE(HDrawI,21,(Ctx* c,UINT a,UINT b,UINT d,UINT e),(c,a,b,d,e)) RARE(HDrawAuto,38,(Ctx* c),(c)) RARE(HDrawIIn,39,(Ctx* c,ID3D11Buffer* b,UINT o),(c,b,o)) RARE(HDrawIn,40,(Ctx* c,ID3D11Buffer* b,UINT o),(c,b,o))
RARE(HDispatch,41,(Ctx* c,UINT a,UINT b,UINT d),(c,a,b,d)) RARE(HDispatchIn,42,(Ctx* c,ID3D11Buffer* b,UINT o),(c,b,o))
 RARE(HMips,54,(Ctx* c,ID3D11ShaderResourceView* v),(c,v)) RARE(HExecute,58,(Ctx* c,ID3D11CommandList* l,BOOL b),(c,l,b))
 RARE(HClearView,132,(ID3D11DeviceContext1* c,ID3D11View* v,const FLOAT* f,const D3D11_RECT* r,UINT n),(c,v,f,r,n)) RARE(HDiscardV1,133,(ID3D11DeviceContext1* c,ID3D11View* v,const D3D11_RECT* r,UINT n),(c,v,r,n))
#undef RARE
#define BYRES(NAME,SLOT,PARAMS,ARGS,WHAT) void STDMETHODCALLTYPE NAME PARAMS { if(open) { WHAT; } Orig<void(STDMETHODCALLTYPE*) PARAMS>(SLOT) ARGS; }
BYRES(HCopyRegion,46,(Ctx* c,ID3D11Resource* d,UINT s,UINT x,UINT y,UINT z,ID3D11Resource* r,UINT q,const D3D11_BOX* b),(c,d,s,x,y,z,r,q,b),Wrote(d);Touch(r)) BYRES(HCopy,47,(Ctx* c,ID3D11Resource* d,ID3D11Resource* r),(c,d,r),Touch(r);Wrote(d))
BYRES(HClearRt,50,(Ctx* c,ID3D11RenderTargetView* v,const FLOAT* f),(c,v,f),Touch(ResourceOf(v),true)) BYRES(HClearDs,53,(Ctx* c,ID3D11DepthStencilView* v,UINT f,FLOAT z,UINT8 s),(c,v,f,z,s),Touch(ResourceOf(v))) BYRES(HResolve,57,(Ctx* c,ID3D11Resource* d,UINT a,ID3D11Resource* s,UINT b,DXGI_FORMAT f),(c,d,a,s,b,f),Touch(d);Touch(s))
BYRES(HCopyRegion1,115,(ID3D11DeviceContext1* c,ID3D11Resource* d,UINT s,UINT x,UINT y,UINT z,ID3D11Resource* r,UINT q,const D3D11_BOX* b,UINT f),(c,d,s,x,y,z,r,q,b,f),Wrote(d);Touch(r)) BYRES(HDiscardR,117,(ID3D11DeviceContext1* c,ID3D11Resource* r),(c,r),Touch(r,true)) BYRES(HDiscardV,118,(ID3D11DeviceContext1* c,ID3D11View* v),(c,v),Touch(ResourceOf(v),true))
#undef BYRES
void Wrote(ID3D11Resource* d) { if(!open || busy) return; if(held && HeldUses(d)) Flush(); Touch(d); if(Buffer* b=Find(d,false)) { b->known=0; b->version=++versions; } }
void STDMETHODCALLTYPE HUpdate(Ctx* c,ID3D11Resource* d,UINT s,const D3D11_BOX* b,const void* p,UINT a,UINT e) { Wrote(d); Orig<void(STDMETHODCALLTYPE*)(Ctx*,ID3D11Resource*,UINT,const D3D11_BOX*,const void*,UINT,UINT)>(48)(c,d,s,b,p,a,e); }
void STDMETHODCALLTYPE HUpdate1(ID3D11DeviceContext1* c,ID3D11Resource* d,UINT s,const D3D11_BOX* b,const void* p,UINT a,UINT e,UINT f) { Wrote(d); Orig<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext1*,ID3D11Resource*,UINT,const D3D11_BOX*,const void*,UINT,UINT,UINT)>(116)(c,d,s,b,p,a,e,f); }

void STDMETHODCALLTYPE P33(Ctx* c,UINT n,ID3D11RenderTargetView*const* rt,ID3D11DepthStencilView* ds) { Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,ID3D11RenderTargetView*const*,ID3D11DepthStencilView*)>(33)(c,n,rt,ds); }
void STDMETHODCALLTYPE P34(Ctx* c,UINT n,ID3D11RenderTargetView*const* rt,ID3D11DepthStencilView* ds,UINT a,UINT b,ID3D11UnorderedAccessView*const* u,const UINT* i) { Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,ID3D11RenderTargetView*const*,ID3D11DepthStencilView*,UINT,UINT,ID3D11UnorderedAccessView*const*,const UINT*)>(34)(c,n,rt,ds,a,b,u,i); }
void STDMETHODCALLTYPE P43(Ctx* c,ID3D11RasterizerState* s) { Orig<void(STDMETHODCALLTYPE*)(Ctx*,ID3D11RasterizerState*)>(43)(c,s); }
void STDMETHODCALLTYPE P45(Ctx* c,UINT n,const D3D11_RECT* r) { Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT,const D3D11_RECT*)>(45)(c,n,r); }
void STDMETHODCALLTYPE P94(Ctx* c,ID3D11RasterizerState** s) { Orig<void(STDMETHODCALLTYPE*)(Ctx*,ID3D11RasterizerState**)>(94)(c,s); }
void STDMETHODCALLTYPE P96(Ctx* c,UINT* n,D3D11_RECT* r) { Orig<void(STDMETHODCALLTYPE*)(Ctx*,UINT*,D3D11_RECT*)>(96)(c,n,r); }
bool Table()
{
    void*** o=reinterpret_cast<void***>(context); static const bool own=TableOwn(mine,SLOTS,&orig,[] { return open; }); (void)own; const int place=TablePlace(o,mine); if(place==1) return TableThrough(o,mine);   // 배경 카메라의 필터 중간에 띠 자르기가 우리 위에 얹혀 본 카메라까지 이어진다. 그 자리에서 다시 일한다
    if(place==0) return false; if(copied==*o && !TableIsOwn(*o)) { orig=*o; return true; }
    if(TableCopy(*o,mine,SLOTS)<134) { copied=nullptr; return false; } copied=orig=*o; Trail("table",reinterpret_cast<uintptr_t>(orig),TableIsOwn(orig));
#define SLOT(I,F) mine[I]=reinterpret_cast<void*>(&F)
    SLOT(12,HDrawIndexed); SLOT(13,HDraw); SLOT(14,HMap); SLOT(15,HUnmap); SLOT(20,HDrawII); SLOT(21,HDrawI); SLOT(38,HDrawAuto); SLOT(39,HDrawIIn); SLOT(40,HDrawIn); SLOT(41,HDispatch); SLOT(42,HDispatchIn); SLOT(46,HCopyRegion); SLOT(47,HCopy); SLOT(48,HUpdate); SLOT(50,HClearRt); SLOT(53,HClearDs); SLOT(54,HMips); SLOT(57,HResolve); SLOT(58,HExecute); SLOT(115,HCopyRegion1); SLOT(116,HUpdate1); SLOT(117,HDiscardR); SLOT(118,HDiscardV); SLOT(132,HClearView); SLOT(133,HDiscardV1);
    SLOT(33,P33); SLOT(34,P34); SLOT(43,P43); SLOT(45,P45); SLOT(94,P94); SLOT(96,P96);   // 검은 띠 기능이 끼어드는 자리는 그때그때 아래 표를 부른다: 위에 얹히는 표가 우리 표를 한 번만 베끼기 때문이다
#undef SLOT
    return true;
}
void Close()
{
    if(!open) return; Flush(); if(aliasOf && (!aliasRead || aliasOf==lastRt)) Settle(); aliasOf=nullptr;   // 이미 읽힌 임시 그림은 버려도 된다. 마지막에 쓴 그림(화면)은 옮겨 놓는다
    const uint64_t full=key^static_cast<uint64_t>(camera)<<56; auto it=plans.find(full); Plan* next=nullptr;
    if(it!=plans.end()) { next=it->second->state==1?it->second.get():nullptr; wantLook[camera]=false; } else if(looking && !looks.empty() && plans.size()<512)
    {
        bool all=true; for(auto& l:looks) if(!l.ps || !l.vs) all=false; auto p=std::make_unique<Plan>(); if(!all) p->state=2; else { auto j=new Job{p.get(),{}}; j->looks.swap(looks); InterlockedIncrement(&jobs); if(!TrySubmitThreadpoolCallback(Pool,j,nullptr)) { InterlockedDecrement(&jobs); p->state=2; looks.swap(j->looks); delete j; } } plans[full]=std::move(p); st.plans++; wantLook[camera]=false;
    }
    else wantLook[camera]=!looks.empty() || step>0;
    quiet[camera]=it!=plans.end() && it->second->state==2?std::min(quiet[camera]+1,255):0; rest[camera]=gen[camera]<<8|quiet[camera];
    DropLooks(); last[camera]=next; plan=nullptr; open=false; st.on=0; void*** o=reinterpret_cast<void***>(context); TableSettle(o); if(TableRow(mine)->linked) Trail("buried",reinterpret_cast<uintptr_t>(*o),reinterpret_cast<uintptr_t>(orig)); Trail("close",static_cast<uint64_t>(step),mapped); Lost("close");
}
void Open(int c,LONG g)
{
    Close(); if(gen[c]!=g) { gen[c]=g; quiet[c]=0; } if(!context1 || BlurRule()!=1 || !Table()) return; if(replan && !jobs) { replan=0; last[0]=last[1]=nullptr; plans.clear(); wantLook[0]=wantLook[1]=true; } camera=c; step=0; key=14695981039346656037ull; plan=last[c]; match=true; looking=wantLook[c]; held=0; aliasOf=lastRt=nullptr; epoch++; open=true; st.on=1; st.regions++; st.made=static_cast<uint32_t>(made); st.codeKb=static_cast<uint32_t>(kept>>10); st.waiting=static_cast<uint32_t>(jobs); Lost("open"); Trail("open",static_cast<uint64_t>(c),plan?1u:looking?2u:0u); if(!TableRow(mine)->linked) TableLink(reinterpret_cast<void***>(context),mine);
}
void Forget()
{
    Close(); for(int i=0;i<2000 && jobs;i++) Sleep(1); if(jobs) return; last[0]=last[1]=nullptr; plans.clear(); for(auto& c:chains) Drop(c.second->ps); chains.clear(); for(auto& i:infos) Drop(i.second->ps); infos.clear(); vertexCbs.clear(); for(auto& b:buffers) Drop(b->b); buffers.clear(); keys.clear(); for(auto& b:pool) Drop(b); DropSpare(); Drop(tinyOut); Drop(tiny); Drop(fence); fenced=false;
    if(device && devOrig) { void*** o=reinterpret_cast<void***>(device); if(*o==devMine) *o=devOrig; } AcquireSRWLockExclusive(&lock); if(codes) { codes->clear(); kinds->clear(); kept=0; } ReleaseSRWLockExclusive(&lock); Drop(context1); Drop(context); Drop(device); copied=nullptr;
}
void Learn(void* data)
{
    auto res=static_cast<ID3D11Resource*>(data); if(!res) return; ID3D11Device* d=nullptr; res->GetDevice(&d); if(!d) return; if(d==device) { d->Release(); return; } Forget(); if(device) { d->Release(); return; } device=d; device->GetImmediateContext(&context); if(!context || (device->GetCreationFlags()&D3D11_CREATE_DEVICE_SINGLETHREADED)) return;
    context->QueryInterface(__uuidof(ID3D11DeviceContext1),reinterpret_cast<void**>(&context1)); void*** o=reinterpret_cast<void***>(device); if(TableCopy(*o,devMine,DEVSLOTS)<43) { Drop(context1); return; } devOrig=*o; devMine[12]=reinterpret_cast<void*>(&HVs); devMine[15]=reinterpret_cast<void*>(&HPs); *o=devMine;
}
// 0 장치 기억(그림), 1/2 본·배경 카메라의 필터 시작, 3 필터 끝, 4 정리, 5 우리 그림 버리기(곡 밖)
// 1, 2 는 위 자리에 필터 구성 번호를 달고 온다. 값 없이 부르는 길(GL.IssuePluginEvent)로도 오므로 data 는 0 에서만 본다
void __stdcall Event(int full,void* data) { const int id=full&255; if(id==0) Learn(data); else if(id==1 || id==2) Open(id-1,full>>8); else if(id==3) Close(); else if(id==4) Forget(); else if(id==5 && !open) DropSpare(); else if(id==6) Mark(); else if(id==7) Ask(); }
}
extern "C" {
const volatile LONG* __stdcall sf_fuse_rest() { return rest; }
void* __stdcall sf_fuse_event() { return reinterpret_cast<void*>(&Event); }
void __stdcall sf_fuse_status(SfFuseStatus* out) { if(out) *out=st; }   // 진단용: 렌더 스레드와 겹쳐 읽어 값이 조금 어긋나도 된다
// 지금부터 back us 안에 처음 그린 이은 셰이더 수. last: 마지막이 몇 us 전인지(없으면 -1)
int __stdcall sf_fuse_warms(double within,double* ago) { const double at=Now(); const LONG n=warmCount; int k=0; double best=-1; for(LONG i=n>256?n-256:0;i<n;i++) { const double d=at-warmAt[i&255]; if(d<=within) k++; best=d; } if(ago) *ago=best; return k; }
void __stdcall sf_fuse_cold(int seed) { salt=seed; st.warmUs=st.slow=0; replan=1; }   // 시험: 드라이버가 처음 보는 셰이더로 다시 만든다
void __stdcall sf_fuse_twin(int on) { twin=on; if(on) { st.twinChecked=st.twinBad=st.twinPixels=0; st.twinMax=0; } }
}
