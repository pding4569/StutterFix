// 필요한 칸만 그리기: 본 카메라 장면 동안만 렌더 스레드의 그리기 함수표를 바꿔, 스프라이트 사각형 하나하나를
// "알파가 0 이 아닌 텍셀을 읽을 수 있는 칸"만 가위 사각형으로 나눠 그린다. 같은 정점·같은 셰이더라 남은 픽셀은 비트까지 같다.
// 조금이라도 모르는 상태(다른 셰이더, 깊이·스텐실 쓰기, 밉, 읽지 못한 정점)는 전부 원래대로 통째로 그린다.
// 계산은 cutdraw_core.h, 그림의 알파 표는 계산 셰이더(cutdraw.hlsl)가 GPU 가 실제로 읽는 값으로 만든다.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <emmintrin.h>
#include <smmintrin.h>
#include <intrin.h>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#include <memory>
#include <atomic>
#include <algorithm>
#include <cstring>
#include <cstdio>
#include "cutdraw.h"
#include "cutdraw_core.h"
#include "cutdraw_shader_bytes.h"
#include "cuttwin_shader_bytes.h"
#include "cutmany_shader_bytes.h"
#include "cutgrab_shader_bytes.h"

template<class T> static void Drop(T*& p) { if(p) { p->Release(); p=nullptr; } }
static ID3D11Device* device; static ID3D11DeviceContext* context;
static void** cOrig; static void* cMine[512]; static bool cActive, cBusy, cBound; static ID3D11Resource* cCam; static UINT cW, cH;
static volatile LONG cfgMode=1, cfgCell=64, cfgMerge=6000, cfgMost=64;
static SRWLOCK statLock=SRWLOCK_INIT; static SfCutStatus cs_stat={}, published={};
static volatile LONG cfgReuse=1; static uint32_t cfgStamp=1; static uint64_t planned, reused, ahead, late, unready, wild, fresh, tally[12];   // 그 자리에서 세운 계획, 지난 것을 다시 쓴 것, 미리 세운 것을 쓴 것, 짐작이 어긋난 것
static cut::Plan plan; static double qpcUs;

template<class F> static F Orig(int slot) { return reinterpret_cast<F>(cOrig[slot]); }
typedef HRESULT(STDMETHODCALLTYPE* FMap)(ID3D11DeviceContext*,ID3D11Resource*,UINT,D3D11_MAP,UINT,D3D11_MAPPED_SUBRESOURCE*);
typedef void(STDMETHODCALLTYPE* FUnmap)(ID3D11DeviceContext*,ID3D11Resource*,UINT);
typedef void(STDMETHODCALLTYPE* FIndexed)(ID3D11DeviceContext*,UINT,UINT,INT);
typedef void(STDMETHODCALLTYPE* FRs)(ID3D11DeviceContext*,ID3D11RasterizerState*);
typedef void(STDMETHODCALLTYPE* FScissor)(ID3D11DeviceContext*,UINT,const D3D11_RECT*);

// ---------- 언제 자를지 ----------
// 자르기는 렌더 스레드 시간을 GPU 시간과 바꾸는 것이라, GPU 가 밀릴 때만 이득이다(Exit 130초: GPU 가 한가한데 늘 자르면 -1%).
// 장면 끝마다 표시를 남기고, 다음 장면을 다 보냈을 때도 GPU 가 앞 장면을 못 끝냈으면 밀린 것이다. 한 장면 시간보다 GPU 가 오래 걸린다는 뜻이라
// CPU 가 한계인 장면(예: Arche 를 GpuDeco 없이)은 걸리지 않는다. 열두 장면 넘게 이어지면 켠다(한두 번 튀는 것은 무시).
// 켜면 GPU 가 빨라져 더는 밀리지 않으므로, 아끼는 픽셀이 화면 세 장을 넘는 동안은 켜 둔다(껐다 켰다 하지 않게).
// 켜고 300장면 뒤에 장면 간격을 켜기 직전과 비교한다. 빨라지지 않았고 GPU 도 밀리지 않으면 이 PC·이 장면에서는 손해이므로 끄고 한동안 다시 켜지 않는다.
// 꺼져 있을 때도 여덟 장면에 한 번은 쓰이는 그림을 살펴 알파 표를 만들어 둔다: 갑자기 무거워지는 장면에서 바로 자른다.
static ID3D11Query* fence; static bool fenceSet, warmOnly; static int gate=-1, hot, streak, judge, delays, tries; static uint64_t gateTurn, banUntil; static double savedAverage;   // cfgMode: 0 끔, 1 GPU 가 밀릴 때만, 2 늘(시험)
static int64_t lastEnd; static float laps[64];
static int probe, again; static uint64_t breakAt; static double offNow;   // 켬 48 -> 끔 28 -> 켬 28 을 이어서 잰다
static double onLap, offLap, banLap; static uint64_t judgedAt, turnedOn;   // 켠 채로 잰 간격과, 바로 이어 잠깐 끄고 잰 간격을 견준다
// 쉬는 동안의 비용(2026-12-23 Timeline 100초, 그리기 650번): 사건 0.6%, 장면마다 표시 0.7%, 여덟 장면에 한 번 살핌 1.6%.
// 살펴도 새 그림이 없으면 간격을 64장면까지 늘리고(새 그림이 나오거나 GPU 가 밀리기 시작하면 바로), 표시는 네 장면에 한 번만 남기고 센다
static int calm=8; static uint64_t lastWarm; static size_t warmSeen; static bool fenceEver;
struct GateNote { uint64_t turn; char what; float on, off; int tables, streak; }; static GateNote gateNotes[64]; static uint32_t gateCount;   // 진단: 켜고 끈 판정의 숫자(장면 간격 us)
static void GateSay(char what,double on,double off,int tables) { GateNote& g=gateNotes[gateCount++%64]; g={gateTurn,what,static_cast<float>(on*qpcUs),static_cast<float>(off*qpcUs),tables,streak}; }
static void GateReset() { fenceSet=fenceEver=false; calm=8; lastWarm=0; warmSeen=0; gate=-1; hot=streak=judge=delays=tries=probe=again=0; breakAt=0; gateTurn=banUntil=0; savedAverage=0; lastEnd=0; judgedAt=0; }
static volatile LONG cfgOmit=0;   // 상한 시험(화면이 틀린다): 1 마스크, 2 24바이트 묶음, 4 28바이트 묶음을 아예 안 그림
static volatile LONG cfgDustMost=64, cfgDustSave=60000;   // 입자는 매 프레임 움직여 계획을 거의 다시 못 쓴다: 한 묶음에 이만큼까지, 이만큼(픽셀) 줄어들 것만
// 기본으로 끔(2026-12-28): Lost 326초에서 본 카메라 GPU 는 1552 -> 1408us 로 주는데 FPS 는 여러 번 재면 +0.3% 로 오차 안이고, scam 140초는 -1~-3% 였다
static volatile LONG cfgDust=0;   // 입자 묶음(정점 28바이트: 위치·색·UV 뒤에 이 셰이더들이 읽지 않는 4바이트)도 자른다
static volatile LONG cfgBlend=1;   // 혼합 모드 장식(종류 5: 정점 단계·상수·성질이 1 과 같다)도 자른다
static volatile LONG cfgBatch=1, cfgFlutter=0;   // 시험: 일곱 장면마다 그대로 -> 살핌 -> 자름을 돌아가며
static int Gate(bool always) { gateTurn++; if(cfgFlutter) return static_cast<int>(gateTurn/7%3); if(always || cfgMode==2) return 2; if(!context || !fenceEver) return 1; if(hot) return probe?0:2; if(gateTurn-lastWarm<static_cast<uint64_t>(streak>=8?8:calm)) return 0; lastWarm=gateTurn; return 1; }   // 0 손대지 않음, 1 그림만 살핌, 2 자름
static double Middle(int n) { float t[64]; for(int k=0;k<n;k++) t[k]=laps[(gateTurn-static_cast<uint64_t>(k))%64]; std::nth_element(t,t+n/2,t+n); return t[n/2]; }
static void Fence(bool building)
{
    if(cfgMode!=1 || !context || !device) return; LARGE_INTEGER t; QueryPerformanceCounter(&t); laps[gateTurn%64]=lastEnd?static_cast<float>(t.QuadPart-lastEnd):0; lastEnd=t.QuadPart;
    if(!fence) { D3D11_QUERY_DESC d={D3D11_QUERY_EVENT,0}; if(FAILED(device->CreateQuery(&d,&fence))) { fence=nullptr; return; } }
    // 재생을 시작하거나 다시 하면 한참 멈췄다가 무거운 첫 장면들이 이어진다. 그 앞뒤를 견주면 틀리므로 처음부터 다시 잰다(2026-12-23: 여기서 잘못 꺼져 HELLO 54초가 350 대신 267 FPS 였다)
    if(laps[gateTurn%64]*qpcUs>50000) { breakAt=gateTurn; banUntil=0; tries=delays=probe=again=0; if(hot) { judge=300; judgedAt=gateTurn; } }
    fenceEver=true; const bool sparse=!hot; if(sparse && gateTurn%4>=2) { fenceSet=false; return; }
    BOOL done=FALSE; const bool behind=fenceSet && context->GetData(fence,&done,sizeof(done),D3D11_ASYNC_GETDATA_DONOTFLUSH)==S_FALSE; if(sparse && gateTurn%4==1) fenceSet=false; else { context->End(fence); fenceSet=true; if(sparse) return; }
    if(behind) cs_stat.behind++; streak=behind?std::min(24,streak+(sparse?8:2)):std::max(0,streak-(sparse?4:1));
    if(!hot && gateTurn<banUntil && gateTurn%32==1 && streak>=24 && Middle(48)>banLap*1.15) { banUntil=0; tries=0; }   // 가벼운 구간에서 되돌린 뒤 무거운 구간이 오면 기다리지 않는다
    if(!hot) { if(streak>=24 && gateTurn>=banUntil) { hot=300; judge=300; delays=probe=0; judgedAt=0; offLap=Middle(20); turnedOn=gateTurn; GateSay('+',0,offLap,building); } return; }
    // 곡 내용이 계속 바뀌므로 켜기 전과 견주면 틀린다. 끈 장면 28개를 바로 붙여 재고, 1.5% 넘게 빨라지지 않았으면 끈다(GPU 가 밀려 있어도)
    // 장면이 점점 가벼워지거나 무거워지는 중이면 앞만 재서는 속는다. 끈 뒤에 다시 켜서도 재고, 끈 값이 두 켠 값 사이에 있으면 판단을 미룬다
    if(probe) { if(--probe==0) { offNow=Middle(20); again=28; } return; }
    if(again)
    {
        if(--again) return; const double after=Middle(20), low=std::min(onLap,after), high=std::max(onLap,after), on=(onLap+after)/2;
        if(high>low*1.05 && offNow>low*0.985 && offNow<high*1.015 && delays<20) { GateSay('?',onLap,offNow,building); judge=150; delays++; judgedAt=gateTurn; onLap=after; return; }
        if(on>offNow*0.985) { hot=streak=0; banLap=offNow; banUntil=gateTurn+(1500ull<<std::min(tries,5)); tries++; cs_stat.rejected++; GateSay('X',on,offNow,building); }
        else { GateSay('O',on,offNow,building); tries=delays=0; judge=on<offNow*0.92?2000:700; judgedAt=gateTurn; onLap=after; }   // 겨우 이긴 판정은 곧 뒤집힐 수 있어 일찍 다시 잰다(다시 재는 값은 28장면 x 이득 8% 이하)
        return;
    }
    if(judge>60 && judge<1400 && gateTurn%64==0 && judgedAt && gateTurn-judgedAt>300 && gateTurn-breakAt>200 && Middle(48)>onLap*1.2) judge=2;   // 구간이 바뀌어 눈에 띄게 느려졌으면 바로 다시 잰다
    if(judge>2 && !judgedAt && gateTurn-turnedOn>=120 && gateTurn%32==0 && Middle(48)>offLap*1.03) judge=2;   // 켜기 직전보다 뚜렷이 느리면 표가 덜 됐어도 바로 끈 것과 견준다
    if(streak>=24) hot=300; else if(!behind && savedAverage<3.0*cW*cH && --hot==0) GateSay('-',Middle(20),0,building);
    if(judge && --judge==60 && building && delays<20) { judge=120; delays++; }   // 표가 다 되기 전에는 재지 않는다
    if(judge==1) { judge=0; onLap=Middle(48); probe=28; }
}

// ---------- 지금 묶여 있는 상태 (장면 시작 때 물어보고 그 뒤로 따라간다) ----------
static ID3D11PixelShader* sPs; static ID3D11VertexShader* sVs; static ID3D11ShaderResourceView* sSrv; static ID3D11RasterizerState* sRs; static ID3D11BlendState* sBlend; static ID3D11DepthStencilState* sDepth;
static ID3D11Buffer *sVb, *sIb, *sCb[4], *sPCb, *sUv; static UINT sUvStride, sUvOff, sStride, sVbOff, sIbOff, sNsc; static DXGI_FORMAT sIbFmt; static D3D11_PRIMITIVE_TOPOLOGY sTopo; static D3D11_VIEWPORT sVp; static UINT sNvp; static D3D11_RECT sSc[16];
static ID3D11GeometryShader *manyGs, *grabGs; static int gsOn; static bool gsGame, vpMany;   // gsOn: 1 보통, 2 혼합 모드(cutgrab.hlsl)
static volatile LONG cfgMate=1, cfgMany=1; static uint64_t bunches;   // 가위 16개를 한 번에(cutmany.hlsl): 지금 묶여 있는지, 게임이 자기 것을 묶었는지, 뷰포트 16개를 넣었는지
static bool rsCut;                                  // 지금 가위를 켠 복제 상태가 묶여 있음
// 셰이더 종류(2026-12-22 게임 에셋의 DXBC 로 확인): 텍스처 알파가 0 이면 바탕에 아무것도 남기지 않는다
//   1 Sprites/Default           위치에 cb3[1].xy(뒤집기), UV 그대로,                 출력 (rgb*a, a)
//   2 Sprites/Tile              위치 그대로,              UV * cb0[3].xy,            출력 (rgb*a, a)
//   3 Legacy Particles/Additive 위치 그대로,              UV * cb0[3].xy + cb0[3].zw, 출력 (rgb, a) - 원본 계수가 원본 알파일 때만
//   4 Sprites/Mask              위치·UV 그대로(물체 cb0, 카메라 cb1), 알파 < 픽셀 cb0[3].x 면 버림 - 기준이 0 보다 클 때만. 버린 픽셀은 색·깊이·스텐실 어디에도 남지 않으므로 섞기·스텐실 상태를 묻지 않는다
template<class T> struct Known { T* shader; int kind; }; static std::vector<Known<ID3D11PixelShader>> knownPs; static std::vector<Known<ID3D11VertexShader>> knownVs; static int psKind, vsKind;
struct SamplerInfo { bool ok, ru, rv; }; static std::unordered_map<ID3D11SamplerState*,SamplerInfo> samplers; static SamplerInfo sampler, samplerAt[2]; static int psRaw;   // 혼합 모드(종류 5)는 0번 칸이 저장한 화면, 1번 칸이 장식 그림이다. sampler 는 지금 셰이더가 장식 그림을 읽는 칸의 것
static std::unordered_map<ID3D11RasterizerState*,ID3D11RasterizerState*> scissorOn; static std::unordered_map<ID3D11BlendState*,int> blendOk; static std::unordered_map<ID3D11DepthStencilState*,bool> depthOk; static int bOk; static bool dOk;   // bOk: 1 = (0,0,0,0) 이면 바탕 그대로, 2 = 알파만 0 이어도 바탕 그대로

static int BlendOk(ID3D11BlendState* s)
{
    if(!s) return 0; auto f=blendOk.find(s); if(f!=blendOk.end()) return f->second;
    // 셰이더가 (0,0,0,0) 을 내면 바탕이 그대로인 섞기만: 바탕 계수가 1, 1-원본알파, 1-원본색 이고 더하기
    D3D11_BLEND_DESC d; s->GetDesc(&d); auto& r=d.RenderTarget[0]; auto keep=[](D3D11_BLEND b) { return b==D3D11_BLEND_ONE || b==D3D11_BLEND_INV_SRC_ALPHA || b==D3D11_BLEND_INV_SRC_COLOR; };
    bool ok=r.BlendEnable && r.BlendOp==D3D11_BLEND_OP_ADD && r.BlendOpAlpha==D3D11_BLEND_OP_ADD && keep(r.DestBlend) && keep(r.DestBlendAlpha) && !d.AlphaToCoverageEnable;
    bool alpha=ok && r.SrcBlend==D3D11_BLEND_SRC_ALPHA && (r.SrcBlendAlpha==D3D11_BLEND_SRC_ALPHA || !(r.RenderTargetWriteMask&D3D11_COLOR_WRITE_ENABLE_ALPHA));
    s->AddRef(); return blendOk[s]=(ok?1:0)|(alpha?2:0);
}
static bool DepthOk(ID3D11DepthStencilState* s)
{
    if(!s) return false; auto f=depthOk.find(s); if(f!=depthOk.end()) return f->second; D3D11_DEPTH_STENCIL_DESC d; s->GetDesc(&d);
    auto keep=[](const D3D11_DEPTH_STENCILOP_DESC& o) { return o.StencilFailOp==D3D11_STENCIL_OP_KEEP && o.StencilDepthFailOp==D3D11_STENCIL_OP_KEEP && o.StencilPassOp==D3D11_STENCIL_OP_KEEP; };
    bool ok=!(d.DepthEnable && d.DepthWriteMask==D3D11_DEPTH_WRITE_MASK_ALL) && (!d.StencilEnable || !d.StencilWriteMask || (keep(d.FrontFace) && keep(d.BackFace)));
    s->AddRef(); return depthOk[s]=ok;
}
static SamplerInfo SamplerOf(ID3D11SamplerState* s)
{
    if(!s) return {}; auto f=samplers.find(s); if(f!=samplers.end()) return f->second; D3D11_SAMPLER_DESC d; s->GetDesc(&d); SamplerInfo i={};
    auto known=[](D3D11_TEXTURE_ADDRESS_MODE m) { return m==D3D11_TEXTURE_ADDRESS_WRAP || m==D3D11_TEXTURE_ADDRESS_CLAMP; };
    i.ok=known(d.AddressU) && known(d.AddressV) && (d.Filter==D3D11_FILTER_MIN_MAG_MIP_POINT || d.Filter==D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT || d.Filter==D3D11_FILTER_MIN_MAG_MIP_LINEAR); i.ru=d.AddressU==D3D11_TEXTURE_ADDRESS_WRAP; i.rv=d.AddressV==D3D11_TEXTURE_ADDRESS_WRAP;
    s->AddRef(); return samplers[s]=i;
}
static ID3D11RasterizerState* ScissorOn(ID3D11RasterizerState* s)
{
    if(!s) return nullptr; auto f=scissorOn.find(s); if(f!=scissorOn.end()) return f->second; D3D11_RASTERIZER_DESC d; s->GetDesc(&d); ID3D11RasterizerState* n=nullptr;
    if(!d.ScissorEnable && d.FillMode==D3D11_FILL_SOLID)   // MultisampleEnable 은 유니티가 늘 켜 둔다. 복제에도 그대로 있으므로 같은 삼각형을 같은 규칙으로 그린다
    { d.ScissorEnable=TRUE; if(FAILED(device->CreateRasterizerState(&d,&n))) n=nullptr; }
    s->AddRef(); scissorOn[s]=n; return n;
}

// ---------- 그림의 알파 표 ----------
static const GUID kGridId={0x6d2f1c4a,0x5b0e,0x4d7e,{0x9a,0x11,0x3c,0x52,0x7e,0x08,0xb1,0x64}};
// 그리기 하나(같은 그림 중 짐작한 자리에 가장 가까운 것으로 찾는다)의 계획. now 는 렌더 스레드만, ahead 는 state 가 4 인 동안 일꾼만, 2 면 렌더 스레드가 만진다
struct Kept { cut::Sheet now, ahead; std::atomic<int> state{0}; cut::Affine last; double sx[2][4]={}, sy[2][4]={}, gx[4]={}, gy[4]={}; bool guessed=false; double miss[3]={-1,-1,-1}, px[4]={}, py[4]={}, margin=0, guessErr=0; double at[4][3]={}, was[4][3]={}; float uv[4][2]={}; double err=0; uint64_t seen=0; int run=0, order=0; bool ru=false, rv=false; };   // state: 0 없음, 1 줄 섬, 4 세우는 중, 2 다 됨
struct Picture { int state=3; uint64_t used=0; const void* res=nullptr; bool audit=false; int round=0, dumped=0; ID3D11ShaderResourceView* view=nullptr; UINT w=0,h=0; int shift=2,words=0,rows=0,rest[6]={}, dull=0; std::shared_ptr<const cut::Grid> grid; std::shared_ptr<cut::Grid> fresh; std::atomic<uint32_t> ready{0}; std::atomic<uint32_t> ticket{0}; std::vector<Kept*> kept, prev, pool; uint64_t turn=0; size_t next=0; uint32_t version=0; ~Picture() { for(auto l:{&kept,&prev,&pool}) for(auto k:*l) delete k; } };   // state: 0 기다림, 1 GPU 계산 중, 2 준비됨, 3 안 씀, 4 아직 필요 없었음
// 그림 번호는 SRV 자신에 붙여 둔다(그림이 지워지고 같은 주소가 다시 쓰여도 헷갈리지 않는다). 정리할 때마다 세대가 바뀌어 옛 번호는 무시된다
struct Tag { uint32_t generation; int32_t index; }; static uint32_t generation=1;
static std::vector<Picture*> pictures; static std::vector<int> waiting; static int current=-1;   // current: 지금 묶인 그림
struct Job { ID3D11Buffer *out,*read; ID3D11UnorderedAccessView* uav; int picture; bool busy, stale; }; static Job jobs[4]; static ID3D11ComputeShader* gridCs; static ID3D11Buffer* gridCb; static const UINT kWords=131072;   // 2048 x 2048 비트

static int PictureOf(ID3D11ShaderResourceView* v)
{
    if(!v) return -1; Tag tag={}; UINT size=sizeof(tag); if(SUCCEEDED(v->GetPrivateData(kGridId,&size,&tag)) && size==sizeof(tag) && tag.generation==generation && tag.index>=0 && tag.index<static_cast<int>(pictures.size())) return tag.index;
    auto p=new Picture(); D3D11_SHADER_RESOURCE_VIEW_DESC sd; v->GetDesc(&sd); ID3D11Resource* r=nullptr; v->GetResource(&r); ID3D11Texture2D* t=nullptr;
    if(r && sd.ViewDimension==D3D11_SRV_DIMENSION_TEXTURE2D && sd.Texture2D.MostDetailedMip==0 && SUCCEEDED(r->QueryInterface(__uuidof(ID3D11Texture2D),reinterpret_cast<void**>(&t))))
    {
        D3D11_TEXTURE2D_DESC d; t->GetDesc(&d); Drop(t);
        if(d.MipLevels==1 && d.ArraySize==1 && d.SampleDesc.Count==1 && !(d.BindFlags&(D3D11_BIND_RENDER_TARGET|D3D11_BIND_UNORDERED_ACCESS|D3D11_BIND_DEPTH_STENCIL)) && (d.Usage==D3D11_USAGE_DEFAULT || d.Usage==D3D11_USAGE_IMMUTABLE) && d.Width>=16 && d.Height>=16)
        {
            p->w=d.Width; p->h=d.Height; const UINT side=std::max(d.Width,d.Height); p->shift=side<=512?1:side<=8192?2:3;   // 칸 한 변 2, 4, 8 텍셀
            p->words=static_cast<int>((((d.Width-1)>>p->shift)+32)/32); p->rows=static_cast<int>(((d.Height-1)>>p->shift)+1); if(static_cast<UINT>(p->words)*static_cast<UINT>(p->rows)>kWords) p->state=3; else
            p->state=4;
        }
    }
    p->res=r; Drop(r); tag={generation,static_cast<int32_t>(pictures.size())}; pictures.push_back(p); v->SetPrivateData(kGridId,sizeof(tag),&tag); return tag.index;
}
// 유니티가 이미 있는 그림의 내용을 바꿨다고 C# 이 알려 온 것(업로드가 끝난 뒤에 적힌다). 다음 장면 시작 때 표를 버린다
struct Touch { const void* res; bool never; }; static std::vector<Touch> touches; static SRWLOCK touchLock=SRWLOCK_INIT; static volatile LONG touched=0;
// VRAM 에서 내보내(Offer) 내용이 없을 수 있는 그림. 렌더 스레드에서만 만진다. 그동안은 표를 만들지 않는다: 빈 내용으로 만들면 그림이 돌아온 뒤에도 안 그려진다.
// 이미 만든 표는 그대로 쓴다: 돌아오는 내용은 같은 파일의 같은 픽셀이다
static std::unordered_set<const void*> absent;
void CutAbsent(ID3D11Resource* r,bool gone) { if(gone) absent.insert(r); else absent.erase(r); }
static void Touches()
{
    if(!InterlockedExchange(&touched,0)) return; std::vector<Touch> t; AcquireSRWLockExclusive(&touchLock); t.swap(touches); ReleaseSRWLockExclusive(&touchLock);
    for(auto& x:t) absent.erase(x.res);
    for(auto& x:t) for(size_t i=0;i<pictures.size();i++) if(pictures[i]->res==x.res && pictures[i]->state!=3)
    {
        auto& p=*pictures[i]; for(auto& j:jobs) if(j.busy && j.picture==static_cast<int>(i)) j.stale=true;   // 옛 내용으로 계산 중인 결과는 버린다
        for(size_t k=0;k<waiting.size();k++) if(waiting[k]==static_cast<int>(i)) { waiting.erase(waiting.begin()+static_cast<ptrdiff_t>(k)); break; }
        Drop(p.view); p.audit=false; p.ticket++; p.state=x.never?3:4;   // ticket: 일꾼이 옛 내용으로 만들던 표도 버려진다
    }
}
static bool GridInit()
{
    if(gridCs) return true; if(!manyGs && FAILED(device->CreateGeometryShader(kCutMany,sizeof(kCutMany),nullptr,&manyGs))) manyGs=nullptr; if(!grabGs && FAILED(device->CreateGeometryShader(kCutGrab,sizeof(kCutGrab),nullptr,&grabGs))) grabGs=nullptr; if(FAILED(device->CreateComputeShader(cut_grid,sizeof(cut_grid),nullptr,&gridCs))) return false;
    D3D11_BUFFER_DESC d={32,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; if(FAILED(device->CreateBuffer(&d,nullptr,&gridCb))) return false;
    for(auto& j:jobs)
    {
        D3D11_BUFFER_DESC b={kWords*4,D3D11_USAGE_DEFAULT,D3D11_BIND_UNORDERED_ACCESS,0,D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,4}; if(FAILED(device->CreateBuffer(&b,nullptr,&j.out)) || FAILED(device->CreateUnorderedAccessView(j.out,nullptr,&j.uav))) return false;
        b.Usage=D3D11_USAGE_STAGING; b.BindFlags=0; b.CPUAccessFlags=D3D11_CPU_ACCESS_READ; if(FAILED(device->CreateBuffer(&b,nullptr,&j.read))) return false;
    }
    return true;
}
static volatile LONG cfgAudit=0; static uint64_t audited, auditBad;   // 시험: 쓰는 표를 전부 다시 계산해 처음 것과 비교
// ---------- 일꾼 ----------
// 장면이 끝나면 다음 장면의 위치를 짐작해 계획을 미리 세운다. 렌더 스레드는 기다리지 않는다: 안 됐거나 어긋났으면 그 자리에서 직접 세운다
struct Task { Kept* kept; Picture* picture; cut::Affine map; double err, margin; bool ru, rv; uint32_t version; std::shared_ptr<const cut::Grid> grid; std::vector<uint32_t> bits; uint32_t ticket; int cell, most; int64_t merge; };
static std::vector<Task> tasks; static size_t taskAt; static SRWLOCK taskLock=SRWLOCK_INIT; static HANDLE taskWake, taskThreads[2]; static int taskCount; static volatile LONG taskQuit, taskBusy, taskActive, cfgWorkers=2;   // cfgWorkers: 한꺼번에 도는 일꾼 수(0 = 미리 세우지 않음)
static DWORD WINAPI Worker(void*)
{
    cut::Plan w; for(;;)
    {
        WaitForSingleObject(taskWake,INFINITE); if(taskQuit) { SetEvent(taskWake); return 0; }
        if(InterlockedIncrement(&taskActive)>(cfgWorkers>1?2:1)) { InterlockedDecrement(&taskActive); continue; }
        for(bool first=true;;)
        {
            Task t; bool have=false; AcquireSRWLockExclusive(&taskLock); if(taskAt<tasks.size()) { t=std::move(tasks[taskAt++]); have=true; InterlockedIncrement(&taskBusy); } const bool more=taskAt+4<tasks.size(); ReleaseSRWLockExclusive(&taskLock); if(!have) break; if(first && more && cfgWorkers>1) SetEvent(taskWake); first=false;   // 일이 많으면 옆 일꾼도 깨운다
            if(t.kept)
            {
                int queued=1; if(t.kept->state.compare_exchange_strong(queued,4,std::memory_order_acquire))
                {
                    w.cell=t.cell; w.merge=t.merge; w.most=t.most; w.err=t.err; w.margin=t.margin; auto& a=t.kept->ahead; if(w.Build(t.map,*t.grid,t.ru,t.rv)) { w.Keep(a,t.map,t.ru,t.rv); a.version=t.version; } else a.set=false; t.kept->state.store(2,std::memory_order_release);
                }
            }
            else { auto g=std::make_shared<cut::Grid>(); g->Build(static_cast<int>(t.picture->w),static_cast<int>(t.picture->h),t.picture->shift,t.bits.data()); AcquireSRWLockExclusive(&taskLock); if(t.picture->ticket.load()==t.ticket) { t.picture->fresh=g; t.picture->ready.store(t.ticket,std::memory_order_release); } ReleaseSRWLockExclusive(&taskLock); }
            InterlockedDecrement(&taskBusy);
        }
        InterlockedDecrement(&taskActive);
    }
}
static std::vector<Task> gridTasks;   // 렌더 스레드가 모아 둔 표 만들기
// 줄 선 일을 모두 지우고 지금 하는 일이 끝날 때까지 기다린다(그림을 버리기 전에만. 곡 중에는 부르지 않는다)
static void TaskClear() { AcquireSRWLockExclusive(&taskLock); tasks.clear(); taskAt=0; gridTasks.clear(); ReleaseSRWLockExclusive(&taskLock); while(taskBusy) SwitchToThread(); }
static void TaskStop() { TaskClear(); if(!taskCount) return; InterlockedExchange(&taskQuit,1); SetEvent(taskWake); WaitForMultipleObjects(static_cast<DWORD>(taskCount),taskThreads,TRUE,2000); for(int i=0;i<taskCount;i++) { CloseHandle(taskThreads[i]); taskThreads[i]=nullptr; } CloseHandle(taskWake); taskWake=nullptr; taskCount=0; taskQuit=0; }
static bool TaskStart()
{
    if(taskCount) return true; if(!taskWake) taskWake=CreateEventW(nullptr,FALSE,FALSE,nullptr); if(!taskWake) return false;
    SYSTEM_INFO si; GetSystemInfo(&si); const int want=si.dwNumberOfProcessors>=6?2:1; for(int i=0;i<want;i++) { HANDLE h=CreateThread(nullptr,0,Worker,nullptr,0,nullptr); if(h) { SetThreadPriority(h,THREAD_PRIORITY_BELOW_NORMAL); taskThreads[taskCount++]=h; } } return taskCount>0;
}
// 그려질 것마다 자리를 짐작해 줄을 세운다. 두 번 부른다:
//   장면이 끝나자마자(w 없음): 화면 자리를 이어 짐작. 다음 장면까지 시간이 넉넉해 대부분 여기서 끝난다
//   다음 장면의 진짜 카메라 행렬이 왔을 때(w): 월드 자리를 이어 진짜 카메라로 옮긴다. 흔들리는 카메라는 짐작할 수 없다. 앞에서 세운 것이 맞지 않을 것만 다시 세운다
// 일꾼이 자물쇠를 쥐고 있으면 잠깐만 돌며 기다리고, 안 되면 건너뛴다
static void TaskFill(const float* w)
{
    if(!cfgReuse || !cfgMode || !cfgWorkers || knownPs.empty() || !TaskStart()) return; bool locked=false; for(int i=0;i<200 && !locked;i++) { locked=TryAcquireSRWLockExclusive(&taskLock)!=0; if(!locked) _mm_pause(); } if(!locked) return;
    tasks.erase(tasks.begin(),tasks.begin()+static_cast<ptrdiff_t>(taskAt)); taskAt=0; for(auto& t:tasks) if(t.kept) { int q=1; t.kept->state.compare_exchange_strong(q,0); } tasks.erase(std::remove_if(tasks.begin(),tasks.end(),[](const Task& t) { return t.kept!=nullptr; }),tasks.end()); gridTasks.insert(gridTasks.begin(),std::make_move_iterator(tasks.begin()),std::make_move_iterator(tasks.end())); tasks.clear();
    // 렌더 스레드가 쓰는 순서대로 앞에서부터. 표 만들기는 급하지 않으니 맨 뒤로
    struct Turn { int order; Kept* k; Picture* p; }; static std::vector<Turn> turns; turns.clear();
    for(auto pp:pictures) if(pp->turn==cs_stat.scenes && pp->state==2) for(auto k:pp->kept) { if(k->seen==cs_stat.scenes && k->run>=2) turns.push_back({k->order,k,pp}); }
    std::sort(turns.begin(),turns.end(),[](const Turn& x,const Turn& y) { return x.order<y.order; });
    for(auto& t:turns)
    {
        auto& k=*t.k; auto& p=*t.p; const uint32_t stamp=p.version*1000003u+cfgStamp;
        int q=1; if(!k.state.compare_exchange_strong(q,0) && q==4) continue;   // 일꾼이 지금 세우는 중이면 건드리지 않는다
        // 짐작 셋: 0 월드 자리를 이어 진짜 카메라로, 1 화면 자리를 이어, 2 지난 화면 자리 그대로(카메라를 따라다니는 장식). 요즘 가장 덜 어긋난 것을 쓴다
        k.guessed=false; bool sane=w!=nullptr;
        for(int i=0;i<4 && sane;i++) { const double a=2*k.at[i][0]-k.was[i][0], b=2*k.at[i][1]-k.was[i][1], d=2*k.at[i][2]-k.was[i][2], h=w[3]*a+w[7]*b+w[11]*d+w[15]; if(!(h>1e-6)) { sane=false; break; } k.gx[i]=k.last.left+((w[0]*a+w[4]*b+w[8]*d+w[12])/h*0.5+0.5)*k.last.width; k.gy[i]=k.last.top+(0.5-(w[1]*a+w[5]*b+w[9]*d+w[13])/h*0.5)*k.last.height; }
        k.guessed=sane; int best=sane?0:2; double slip=k.miss[best]<0?2:k.miss[best]; for(int i=1;i<3;i++) if(k.miss[i]>=0 && k.miss[i]<slip*0.9) { slip=k.miss[i]; best=i; }
        if(!w && slip>12) continue;   // 화면 짐작이 잘 안 맞는 것은 진짜 카메라가 온 뒤에
        cut::Affine m=k.last; if(best<2) for(int i=0;i<4;i++) { m.sx[i]=best==0?k.gx[i]:2*k.sx[0][i]-k.sx[1][i]; m.sy[i]=best==0?k.gy[i]:2*k.sy[0][i]-k.sy[1][i]; } if(best<2 && !cut::Solve(m)) { k.state.store(0); continue; }
        memcpy(k.px,m.sx,sizeof(k.px)); memcpy(k.py,m.sy,sizeof(k.py)); if(w) tally[slip<0.5?0:slip<2?1:slip<8?2:slip<48?3:4]++;
        double step=0; for(int i=0;i<4;i++) step=std::max(step,std::max(std::fabs(m.sx[i]-k.sx[0][i]),std::fabs(m.sy[i]-k.sy[0][i]))); if(slip>48) { k.state.store(0); wild++; continue; }   // 짐작이 안 맞는 움직임
        if(k.now.version==stamp && k.now.Fits(m,k.err+slip,k.ru,k.rv)) { k.state.store(0); continue; }   // 지금 계획이 이 장면에도 맞을 것이다
        if(q==2 && k.ahead.set && k.ahead.version==stamp && k.ahead.Fits(m,k.err+std::min(slip,1.0),k.ru,k.rv)) continue;   // 앞에서 세워 둔 것이 맞을 것이다
        const double margin=step<0.02?1.5:std::min(32.0,0.75+slip*1.5); k.margin=margin; k.guessErr=k.err; k.state.store(1,std::memory_order_release);   // 거의 멈춘 것은 여유를 두어 오래 쓰고, 움직이는 것은 어긋남만큼만 둔다
        tasks.push_back({&k,nullptr,m,k.err,margin,k.ru,k.rv,stamp,p.grid,{},0,plan.cell,plan.most,plan.merge});
    }
    for(auto& t:gridTasks) tasks.push_back(std::move(t)); gridTasks.clear();
    const bool any=!tasks.empty(); ReleaseSRWLockExclusive(&taskLock); if(any) SetEvent(taskWake);
}
// 장면이 끝난 뒤(원래 함수표로 돌아온 뒤): 끝난 계산을 받고, 기다리는 그림을 한 프레임에 1600만 텍셀까지만 새로 계산시킨다
static void GridTick()
{
    ID3D11DeviceContext* c=context;
    for(auto pp:pictures) if(pp->state==1 && pp->ticket && pp->ready.load(std::memory_order_acquire)==pp->ticket) { pp->grid=std::move(pp->fresh); pp->fresh.reset(); pp->version++; pp->state=2; cs_stat.grids++; }
    for(auto& j:jobs) if(j.busy)
    {
        D3D11_MAPPED_SUBRESOURCE m; if(FAILED(c->Map(j.read,0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&m))) continue;
        auto& p=*pictures[j.picture]; static std::vector<uint32_t> bits; bits.resize(static_cast<size_t>(p.words)*p.rows); memcpy(bits.data(),m.pData,bits.size()*4);
        c->Unmap(j.read,0); j.busy=false; if(j.stale) { j.stale=p.audit=false; if(p.state==1) p.state=4; continue; }
        if(p.audit) { cut::Grid g; g.Build(static_cast<int>(p.w),static_cast<int>(p.h),p.shift,bits.data()); audited++; if(!p.grid || g.bits!=p.grid->bits) auditBad++; p.audit=false; continue; }
        Task t={}; t.picture=&p; t.bits=bits; t.ticket=++p.ticket; gridTasks.push_back(std::move(t));
    }
    if(waiting.empty()) return; if(!GridInit()) { waiting.clear(); return; }
    ID3D11ComputeShader* cs=nullptr; ID3D11ClassInstance* ci[1]={}; UINT nci=0; ID3D11ShaderResourceView* sv=nullptr; ID3D11UnorderedAccessView* uv=nullptr; ID3D11Buffer* cb=nullptr; bool saved=false; UINT64 texels=0;
    for(auto& j:jobs)
    {
        if(j.busy || waiting.empty() || texels>16000000) continue; int id=waiting.back(); waiting.pop_back(); auto& p=*pictures[id]; if(p.used+1<cs_stat.scenes || absent.count(p.res)) { if(p.audit) { p.audit=false; p.round=0; } else p.state=4; Drop(p.view); continue; }   // 한동안 안 그린 그림은 내용이 내려가 있을 수 있다(ImageOffload). 다시 그릴 때 계산
        if(!saved) { c->CSGetShader(&cs,ci,&nci); c->CSGetShaderResources(0,1,&sv); c->CSGetUnorderedAccessViews(0,1,&uv); c->CSGetConstantBuffers(0,1,&cb); saved=true; }
        UINT k[8]={p.w,p.h,static_cast<UINT>(p.shift),static_cast<UINT>(p.words),static_cast<UINT>(p.rows),0,0,0}; c->UpdateSubresource(gridCb,0,nullptr,k,0,0);
        c->CSSetShader(gridCs,nullptr,0); c->CSSetConstantBuffers(0,1,&gridCb); c->CSSetShaderResources(0,1,&p.view); c->CSSetUnorderedAccessViews(0,1,&j.uav,nullptr); c->Dispatch((k[3]+1)/2,(k[4]+31)/32,1);
        ID3D11UnorderedAccessView* nu=nullptr; ID3D11ShaderResourceView* ns=nullptr; c->CSSetUnorderedAccessViews(0,1,&nu,nullptr); c->CSSetShaderResources(0,1,&ns); { D3D11_BOX box={0,0,0,k[3]*k[4]*4,1,1}; c->CopySubresourceRegion(j.read,0,0,0,0,j.out,0,&box); }
        j.picture=id; j.busy=true; if(!p.audit) p.state=1; Drop(p.view); texels+=static_cast<UINT64>(k[0])*k[1];
    }
    if(saved) { c->CSSetShader(cs,nullptr,0); c->CSSetShaderResources(0,1,&sv); c->CSSetUnorderedAccessViews(0,1,&uv,nullptr); c->CSSetConstantBuffers(0,1,&cb); Drop(cs); Drop(sv); Drop(uv); Drop(cb); }
}

// ---------- 고정 메시 (스프라이트 마스크) ----------
// 마스크는 스프라이트의 고정 메시(위치와 UV 가 다른 버퍼)를 그대로 그린다. 처음 볼 때 GPU 에서 한 번 읽어 와 기억한다. 참조를 쥐고 있어 같은 주소가 다른 버퍼로 바뀌지 않는다.
// 가끔 다시 읽어, 누가 내용을 바꿨으면 그 메시는 다시는 자르지 않는다
struct Corner { float x,y,z; uint32_t c; float u,v; };
struct Shape { ID3D11Buffer *vb,*uv,*ib; UINT at,uvAt,ibAt; int state; uint64_t read, used; unsigned char data[92]; Corner v[4]; };   // state: 0 기다림, 1 읽는 중, 2 준비됨, 3 안 씀
static std::vector<Shape> shapes; static std::vector<size_t> shapeCopy; static ID3D11Buffer* shapeRead; static bool shapeBusy; static const UINT kShapeBytes=128, kShapeMost=16;
static const Corner* ShapeOf(UINT start,INT base)
{
    if(!sVb || !sUv || !sIb || sStride!=12 || sUvStride!=8 || base<0) return nullptr; const UINT at=sVbOff+static_cast<UINT>(base)*12, uvAt=sUvOff+static_cast<UINT>(base)*8, ibAt=sIbOff+start*2;
    for(auto& x:shapes) if(x.vb==sVb && x.uv==sUv && x.ib==sIb && x.at==at && x.uvAt==uvAt && x.ibAt==ibAt) { x.used=cs_stat.scenes; return x.state==2?x.v:nullptr; }
    if(shapes.size()>=256) return nullptr; D3D11_BUFFER_DESC a,b,c; sVb->GetDesc(&a); sUv->GetDesc(&b); sIb->GetDesc(&c); Shape n={}; n.vb=sVb; n.uv=sUv; n.ib=sIb; n.at=at; n.uvAt=uvAt; n.ibAt=ibAt; n.used=cs_stat.scenes;
    n.state=a.Usage==D3D11_USAGE_DYNAMIC || b.Usage==D3D11_USAGE_DYNAMIC || c.Usage==D3D11_USAGE_DYNAMIC || at+48>a.ByteWidth || uvAt+32>b.ByteWidth || ibAt+12>c.ByteWidth?3:0; sVb->AddRef(); sUv->AddRef(); sIb->AddRef(); shapes.push_back(n); return nullptr;
}
static void ShapeTick()
{
    if(shapes.empty()) return; auto c=context;
    if(shapeBusy)
    {
        D3D11_MAPPED_SUBRESOURCE m; if(FAILED(c->Map(shapeRead,0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&m))) return;
        for(size_t i=0;i<shapeCopy.size();i++)
        {
            auto& x=shapes[shapeCopy[i]]; auto d=static_cast<const unsigned char*>(m.pData)+i*kShapeBytes; x.read=cs_stat.scenes; if(x.state==2) { if(memcmp(x.data,d,92)) x.state=3; continue; }
            memcpy(x.data,d,92); float p[12],t[8]; uint16_t idx[6]; memcpy(p,d,48); memcpy(t,d+48,32); memcpy(idx,d+80,12); x.state=2; for(auto j:idx) if(j>3) x.state=3; for(int j=0;j<4;j++) x.v[j]={p[j*3],p[j*3+1],p[j*3+2],0xffffffffu,t[j*2],t[j*2+1]};
        }
        c->Unmap(shapeRead,0); shapeBusy=false; shapeCopy.clear(); return;
    }
    for(size_t i=0;i<shapes.size() && shapeCopy.size()<kShapeMost;i++) { auto& x=shapes[i]; if(x.state==0 || (x.state==2 && x.used+1>=cs_stat.scenes && x.read+600<cs_stat.scenes)) shapeCopy.push_back(i); } if(shapeCopy.empty()) return;
    if(!shapeRead) { D3D11_BUFFER_DESC d={kShapeBytes*kShapeMost,D3D11_USAGE_STAGING,0,D3D11_CPU_ACCESS_READ,0,0}; if(FAILED(device->CreateBuffer(&d,nullptr,&shapeRead))) { shapeRead=nullptr; shapeCopy.clear(); return; } }
    for(size_t i=0;i<shapeCopy.size();i++) { auto& x=shapes[shapeCopy[i]]; if(x.state==0) x.state=1; const UINT to=static_cast<UINT>(i)*kShapeBytes; D3D11_BOX a={x.at,0,0,x.at+48,1,1}, b={x.uvAt,0,0,x.uvAt+32,1,1}, d={x.ibAt,0,0,x.ibAt+12,1,1}; c->CopySubresourceRegion(shapeRead,0,to,0,0,x.vb,0,&a); c->CopySubresourceRegion(shapeRead,0,to+48,0,0,x.uv,0,&b); c->CopySubresourceRegion(shapeRead,0,to+80,0,0,x.ib,0,&d); }
    shapeBusy=true;
}
static void ShapeFree() { for(auto& x:shapes) { Drop(x.vb); Drop(x.uv); Drop(x.ib); } shapes.clear(); shapeCopy.clear(); }   // 읽는 중이던 복사는 끝나면 버린다

// ---------- 동적 버퍼 ----------
// 정점·색인: 유니티가 다 쓰고 Unmap 한 것을 바로 닫지 않고 다음 그리기까지 미뤄, 아직 열린 메모리에서 방금 쓴 정점을 읽는다.
// 상수: 유니티에게 우리 메모리를 주고 Unmap 때 그대로 옮긴다(그래야 느린 쓰기 전용 메모리를 읽지 않는다).
struct Open { unsigned char shadow[1024]; ID3D11Resource* res; void* ptr; UINT size; bool deferred, constant, shadowed, valid; };
static const int kOpens=160; static Open opens[kOpens]; static ID3D11Resource* openRes[kOpens]; static int openCount; static int deferredCount;
static Open* Find(ID3D11Resource* r) { if(!r) return nullptr; for(int i=0;i<openCount;i++) if(openRes[i]==r) return &opens[i]; return nullptr; }
static void Flush() { if(!deferredCount) return; for(int i=0;i<openCount && deferredCount;i++) if(opens[i].deferred && deferredCount--) { opens[i].deferred=false; opens[i].ptr=nullptr; Orig<FUnmap>(15)(context,opens[i].res,0); } deferredCount=0; }
static HRESULT STDMETHODCALLTYPE HMap(ID3D11DeviceContext* c,ID3D11Resource* r,UINT s,D3D11_MAP t,UINT f,D3D11_MAPPED_SUBRESOURCE* m)
{
    auto call=Orig<FMap>(14); if(cBusy || s!=0 || !r || !m || (t!=D3D11_MAP_WRITE_DISCARD && t!=D3D11_MAP_WRITE_NO_OVERWRITE)) { if(!cBusy) Flush(); return call(c,r,s,t,f,m); }
    Open* o=Find(r); if(o && o->deferred) { o->deferred=false; deferredCount--; Orig<FUnmap>(15)(c,r,0); }
    HRESULT hr=call(c,r,s,t,f,m); if(FAILED(hr)) return hr;
    if(!o)
    {
        D3D11_RESOURCE_DIMENSION dim; r->GetType(&dim); if(dim!=D3D11_RESOURCE_DIMENSION_BUFFER || openCount>=kOpens) return hr;
        D3D11_BUFFER_DESC d; static_cast<ID3D11Buffer*>(r)->GetDesc(&d); openRes[openCount]=r; o=&opens[openCount++]; o->res=r; o->size=d.ByteWidth; o->constant=(d.BindFlags&D3D11_BIND_CONSTANT_BUFFER)!=0; o->deferred=o->shadowed=o->valid=false;
    }
    o->ptr=m->pData; if(o->constant && t==D3D11_MAP_WRITE_DISCARD && o->size<=sizeof(o->shadow)) { o->shadowed=true; m->pData=o->shadow; }
    return hr;
}
static volatile LONG cfgNotes=0; static std::vector<ID3D11Resource*> strays; static uint64_t strayCount;   // 진단: 장면 앞에서 열려 있다가 장면 안에서 닫힌 버퍼
static void STDMETHODCALLTYPE HUnmap(ID3D11DeviceContext* c,ID3D11Resource* r,UINT s)
{
    Open* o=cBusy||s?nullptr:Find(r); if(!o || !o->ptr) { if(cfgNotes && !cBusy) { strayCount++; if(strays.size()<64) strays.push_back(r); } Orig<FUnmap>(15)(c,r,s); return; }
    if(o->constant) { if(o->shadowed) { memcpy(o->ptr,o->shadow,o->size); o->shadowed=false; o->valid=true; } o->ptr=nullptr; Orig<FUnmap>(15)(c,r,s); return; }
    if(!o->deferred) { o->deferred=true; deferredCount++; }
}
// 우리가 여는 것을 보지 못한 버퍼(입자는 앞 프레임 끝에 미리 열어 두고, 장면 안에서 닫자마자 그린다)나 이미 닫은 버퍼를 읽으려고 다시 연다.
// 덮어쓰지 않기(NO_OVERWRITE)로 열면 내용이 그대로고 기다리지 않는다. 닫는 것은 다른 것과 똑같이 다음 그리기 직전(Flush)이다
static uint64_t reopened;
static Open* Reopen(ID3D11Buffer* b)
{
    Open* o=Find(b); if(!b || (o && (o->deferred || o->ptr))) return o;
    if(!o) { D3D11_BUFFER_DESC d; b->GetDesc(&d); if(d.Usage!=D3D11_USAGE_DYNAMIC || (d.BindFlags&D3D11_BIND_CONSTANT_BUFFER) || openCount>=kOpens) return nullptr; openRes[openCount]=b; o=&opens[openCount++]; o->res=b; o->size=d.ByteWidth; o->ptr=nullptr; o->constant=o->deferred=o->shadowed=o->valid=false; }
    if(o->constant) return o; D3D11_MAPPED_SUBRESOURCE m; if(FAILED(Orig<FMap>(14)(context,b,0,D3D11_MAP_WRITE_NO_OVERWRITE,0,&m))) return o; o->ptr=m.pData; o->deferred=true; deferredCount++; reopened++; return o;
}
// 쓰기 전용 메모리 읽기 (16바이트 단위 흘려 읽기)
static void ReadWc(void* to,const void* from,size_t n)
{
    auto a=reinterpret_cast<uintptr_t>(from)&~static_cast<uintptr_t>(15); _mm_mfence(); size_t head=reinterpret_cast<uintptr_t>(from)-a, total=(head+n+15)/16; alignas(16) unsigned char tmp[160];
    if(total>10) { auto out=static_cast<unsigned char*>(to); size_t skip=head; for(size_t left=n;left;) { const size_t blocks=std::min<size_t>(10,(skip+left+15)/16), take=std::min(left,blocks*16-skip); for(size_t i=0;i<blocks;i++) _mm_store_si128(reinterpret_cast<__m128i*>(tmp)+i,_mm_stream_load_si128(reinterpret_cast<__m128i*>(a)+i)); memcpy(out,tmp+skip,take); out+=take; left-=take; a+=blocks*16; skip=0; } return; }
    for(size_t i=0;i<total;i++) _mm_store_si128(reinterpret_cast<__m128i*>(tmp)+i,_mm_stream_load_si128(reinterpret_cast<__m128i*>(a)+i)); memcpy(to,tmp+head,n);
}

// 시험: 다음 장면 하나의 계획 입력(사각형과 알파 표)을 파일로 남긴다. tools/cutcheck replay 가 읽는다
static volatile LONG cfgDump=0; static wchar_t dumpPath[512]; static std::vector<unsigned char> dumpData; static int dumpCount, dumpNo; static bool dumping;
static void Put(const void* p,size_t n) { auto b=static_cast<const unsigned char*>(p); dumpData.insert(dumpData.end(),b,b+n); }
static void DumpEnd() { if(!dumping) return; dumping=false; HANDLE f=CreateFileW(dumpPath,GENERIC_WRITE,0,nullptr,CREATE_ALWAYS,0,nullptr); if(f==INVALID_HANDLE_VALUE) return; DWORD w; WriteFile(f,&dumpCount,4,&w,nullptr); WriteFile(f,dumpData.data(),static_cast<DWORD>(dumpData.size()),&w,nullptr); CloseHandle(f); dumpData.clear(); }

#include "cuttwin.h"
#include "tablecopy.h"
// 진단: 이어진 장면 몇 개의 사각형 자리(움직임이 짐작되는 것인지 보려고). 파일로 적으라는 요청이 있을 때만
struct Step { int32_t scene,picture,turn,order; double box[4], at[2], grad[4], off[3]; }; static volatile LONG cfgSteps=0; static std::vector<Step> steps; static wchar_t stepPath[512];
static void StepEnd() { if(cfgSteps<=0) return; if(InterlockedDecrement(&cfgSteps)>0) return; HANDLE f=CreateFileW(stepPath,GENERIC_WRITE,0,nullptr,CREATE_ALWAYS,0,nullptr); if(f!=INVALID_HANDLE_VALUE) { DWORD w; WriteFile(f,steps.data(),static_cast<DWORD>(steps.size()*sizeof(Step)),&w,nullptr); CloseHandle(f); } steps.clear(); }
// ---------- 그리기 ----------
static bool scDirty;   // 우리가 가위 사각형을 바꿨음
typedef void(STDMETHODCALLTYPE* FGs)(ID3D11DeviceContext*,ID3D11GeometryShader*,ID3D11ClassInstance* const*,UINT); typedef void(STDMETHODCALLTYPE* FViewports)(ID3D11DeviceContext*,UINT,const D3D11_VIEWPORT*);
static void Many(int on) { if(on!=gsOn) { Orig<FGs>(23)(context,on==2?grabGs:on?manyGs:nullptr,nullptr,0); gsOn=on; } if(on && !vpMany) { D3D11_VIEWPORT v[16]; for(auto& x:v) x=sVp; Orig<FViewports>(44)(context,16,v); vpMany=true; } }
static void Whole() { if(gsOn) Many(0); if(rsCut) { Orig<FRs>(43)(context,sRs); rsCut=false; } if(scDirty && !ScissorOn(sRs)) { Orig<FScissor>(45)(context,sNsc,sNsc?sSc:nullptr); scDirty=false; } }
static void Settle() { Flush(); Whole(); if(scDirty) { Orig<FScissor>(45)(context,sNsc,sNsc?sSc:nullptr); scDirty=false; } }   // 게임이 묶은 상태 그대로
// 진단: 자르지 못한 그리기를 (셰이더 쌍, 상태)별로 센다. 파일로 적으라는 요청이 있을 때만
struct NoteKey { void *ps,*vs; int kind; UINT n,stride,bits; bool operator==(const NoteKey& o) const { return !memcmp(this,&o,sizeof(o)); } }; struct Note { NoteKey k; uint64_t count; }; static std::vector<Note> notes;
// 카메라 행렬: 앞 카메라와 같으면 유니티가 버퍼를 다시 올리지 않아 후크로는 볼 수 없다. 그때는 C# 이 렌더 직전에 순서대로 넘긴 것을 쓴다
static float viaVp[16]; static bool viaSet, viaReady;
static UINT whyBits;   // 진단: 이 그리기에서 늘어난 이유 번호들
static UINT missing;   // 진단: 못 찾은 버퍼 (1 정점, 2 색인, 4 물체, 8 카메라, 16 재질, 32 목록이 꽉 참)
static char rawNote[2048]; static int rawAt; static std::vector<uint64_t> rawSeen;   // 진단: 아는 셰이더의 정점 배치(셰이더·간격마다 한 번)
static void Raw(UINT start,INT base)
{
    const int kind=psKind==vsKind?psKind:0; if(!kind || base<0 || rawAt>1700) return; auto key=static_cast<uint64_t>(kind)<<32|sStride; for(auto x:rawSeen) if(x==key) return; Open *vb=sStride==28?Reopen(sVb):Find(sVb), *ib=sStride==28?Reopen(sIb):Find(sIb);
    if((!vb || !ib) && sVb && sIb) { D3D11_BUFFER_DESC v,i; sVb->GetDesc(&v); sIb->GetDesc(&i); ID3D11Buffer* b[4]={}; UINT st[4]={},of[4]={}; context->IAGetVertexBuffers(0,4,b,st,of); rawSeen.push_back(key); rawAt+=sprintf_s(rawNote+rawAt,sizeof(rawNote)-static_cast<size_t>(rawAt),"raw kind %d stride %u stray %d%d/%zu unmapped %d%d vb usage %d size %u bind %x ib usage %d size %u streams %u %u %u %u start %u base %d\n",kind,sStride,std::count(strays.begin(),strays.end(),static_cast<ID3D11Resource*>(sVb))?1:0,std::count(strays.begin(),strays.end(),static_cast<ID3D11Resource*>(sIb))?1:0,strays.size(),vb?0:1,ib?0:1,static_cast<int>(v.Usage),v.ByteWidth,v.BindFlags,static_cast<int>(i.Usage),i.ByteWidth,b[0]?st[0]:0,b[1]?st[1]:0,b[2]?st[2]:0,b[3]?st[3]:0,start,base); for(auto x:b) if(x) x->Release(); return; }
    if(!vb || !ib || !vb->deferred || !ib->deferred || !vb->ptr || !ib->ptr || sIbFmt!=DXGI_FORMAT_R16_UINT || !sStride || sStride>64) return;
    uint16_t i=0; ReadWc(&i,static_cast<char*>(ib->ptr)+sIbOff+start*2,2); const UINT at=sVbOff+(static_cast<UINT>(base)+i)*sStride; if(at+2*sStride>vb->size) return; rawSeen.push_back(key); float f[32]={}; ReadWc(f,static_cast<char*>(vb->ptr)+at,2*sStride);
    rawAt+=sprintf_s(rawNote+rawAt,sizeof(rawNote)-static_cast<size_t>(rawAt),"raw kind %d stride %u:",kind,sStride); for(UINT j=0;j<sStride/2;j++) { uint32_t u; memcpy(&u,&f[j],4); rawAt+=sprintf_s(rawNote+rawAt,sizeof(rawNote)-static_cast<size_t>(rawAt)," %.5g/%08x",static_cast<double>(f[j]),u); } rawAt+=sprintf_s(rawNote+rawAt,sizeof(rawNote)-static_cast<size_t>(rawAt),"\n");
}
static void Mark(UINT n)
{
    NoteKey k; memset(&k,0,sizeof(k)); k.ps=sPs; k.vs=sVs; k.kind=psKind*10+vsKind; { UINT size=0; while((n>>size)>1) size++; k.n=n==6?6u:1000u+size; } k.stride=sStride; k.bits=(cBound?1u:0u)|(bOk&1?2u:0u)|(bOk&2?4u:0u)|(dOk?8u:0u)|(sTopo==D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST?16u:0u)|(sIbFmt==DXGI_FORMAT_R16_UINT?32u:0u)|(sNvp==1?64u:0u)|(missing<<8)|(whyBits<<16);
    for(auto& x:notes) if(x.k==k) { x.count++; return; } if(notes.size()<256) notes.push_back({k,1});
}
// 진단: 그리기마다 GPU 시각을 찍어 (셰이더, 그림 크기, 색인 수)별로 더한다. 파일 요청(clock:)이 있을 때만, 결과는 여섯 장면 뒤에 기다리지 않고 읽는다
struct ClockRow { ID3D11PixelShader* ps; ID3D11BlendState* blend; UINT w,h,format,n,kind,cut; bool operator==(const ClockRow& o) const { return !memcmp(this,&o,sizeof(o)); } }; struct ClockSum { ClockRow k; double ticks; uint64_t count; };
static const int kStamps=1500; static ID3D11Query *stamps[kStamps], *stampSpan; static ClockRow stampRow[kStamps]; static int stampN, clockState; static uint64_t clockAt, clockScenes; static double clockTotal; static volatile LONG cfgClock=0; static wchar_t clockPath[260]; static std::vector<ClockSum> clockSums;
static void ClockBegin()
{
    if(cfgClock<=0 || clockState || !device) return; if(!stampSpan) { D3D11_QUERY_DESC d={D3D11_QUERY_TIMESTAMP_DISJOINT,0}; device->CreateQuery(&d,&stampSpan); d.Query=D3D11_QUERY_TIMESTAMP; for(auto& q:stamps) if(FAILED(device->CreateQuery(&d,&q))) { q=nullptr; cfgClock=0; return; } }
    context->Begin(stampSpan); context->End(stamps[0]); stampN=1; clockState=1;
}
static void ClockDraw(UINT n,UINT cut)
{
    if(clockState!=1 || stampN>=kStamps-1) return; ClockRow r; memset(&r,0,sizeof(r)); r.ps=sPs; r.blend=sBlend; r.n=n; r.kind=static_cast<UINT>(psKind*10+vsKind); r.cut=cut|(cBound?0u:4u);
    if(sSrv) { ID3D11Resource* x=nullptr; sSrv->GetResource(&x); D3D11_RESOURCE_DIMENSION dim; x->GetType(&dim); if(dim==D3D11_RESOURCE_DIMENSION_TEXTURE2D) { D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(x)->GetDesc(&d); r.w=d.Width; r.h=d.Height; r.format=d.Format; } x->Release(); }
    stampRow[stampN]=r; context->End(stamps[stampN++]);
}
static void ClockEnd()
{
    if(clockState==1) { memset(&stampRow[stampN],0,sizeof(ClockRow)); context->End(stamps[stampN++]); context->End(stampSpan); clockState=2; clockAt=cs_stat.scenes; return; }
    if(clockState!=2 || cs_stat.scenes<clockAt+6) return; D3D11_QUERY_DATA_TIMESTAMP_DISJOINT d; if(context->GetData(stampSpan,&d,sizeof(d),D3D11_ASYNC_GETDATA_DONOTFLUSH)!=S_OK) return; clockState=0; if(d.Disjoint) return;
    UINT64 last=0; for(int i=0;i<stampN;i++) { UINT64 t=0; if(context->GetData(stamps[i],&t,sizeof(t),D3D11_ASYNC_GETDATA_DONOTFLUSH)!=S_OK) return; if(i) { const double us=static_cast<double>(t-last)*1e6/static_cast<double>(d.Frequency); clockTotal+=us; ClockSum* f=nullptr; for(auto& x:clockSums) if(x.k==stampRow[i]) { f=&x; break; } if(!f) { clockSums.push_back({stampRow[i],0,0}); f=&clockSums.back(); } f->ticks+=us; f->count++; } last=t; }
    clockScenes++; if(--cfgClock>0) return; std::sort(clockSums.begin(),clockSums.end(),[](const ClockSum& a,const ClockSum& b) { return a.ticks>b.ticks; });
    FILE* f=nullptr; if(_wfopen_s(&f,clockPath,L"w") || !f) return; D3D11_TEXTURE2D_DESC td={}; if(cCam) static_cast<ID3D11Texture2D*>(cCam)->GetDesc(&td); fprintf(f,"scenes %llu total %.1f us per scene, target %ux%u format %d samples %u\n",static_cast<unsigned long long>(clockScenes),clockTotal/static_cast<double>(clockScenes),td.Width,td.Height,static_cast<int>(td.Format),td.SampleDesc.Count);
    for(auto& x:clockSums) fprintf(f,"%8.1f us %7.1f draws | ps %p blend %p kind %u tex %ux%u f%u n %u cut %u\n",x.ticks/static_cast<double>(clockScenes),static_cast<double>(x.count)/static_cast<double>(clockScenes),static_cast<void*>(x.k.ps),static_cast<void*>(x.k.blend),x.k.kind,x.k.w,x.k.h,x.k.format,x.k.n,x.k.cut); fclose(f);
}
static unsigned long long lapAt, lapSum[5], lapCount[5]; static void Lap(int i) { if(!cfgNotes) { lapAt=0; return; } auto t=__rdtsc(); if(i>=0 && lapAt) { lapSum[i]+=t-lapAt; lapCount[i]++; } lapAt=__rdtsc(); }   // 진단: 찾기, 정점 읽기, 변환, 계획, 그리기
static volatile LONG cfgFrom=0, cfgTo=1000000, cfgOldMargin=0; static int order;   // 시험: 장면의 몇 번째 사각형부터 몇 번째까지만 자를지
static double errMax;   // 진단: 지금까지 가장 큰 위치 오차 한계
static int One(const Corner* v,int kind,Picture& p,const float* k,const float* o,const float* w,cut::Sheet*& sheet);
static void Paint(const cut::Sheet& old,UINT n,UINT start,INT base,FIndexed draw)
{
    Flush(); if(!rsCut) { Orig<FRs>(43)(context,ScissorOn(sRs)); rsCut=true; }
    scDirty=true; auto set=Orig<FScissor>(45); auto& rects=old.out; size_t leave=cfgBreak && rects.size()>1?rects.size()/2:rects.size();
    if(cfgMany && manyGs && (psRaw!=5 || grabGs) && !gsGame && sNvp==1 && psKind!=4 && leave>2)
    {
        Many(psRaw==5?2:1); for(size_t i=0;i<leave;i+=16) { D3D11_RECT d[16]={}; for(size_t j=0;j<16 && i+j<leave;j++) { auto& r=rects[i+j]; d[j]={r.l,r.t,r.r,r.b}; } set(context,16,d); draw(context,n,start,base); bunches++; }
    }
    else { Many(0); for(auto& r:rects) { if(!leave--) continue; D3D11_RECT d={r.l,r.t,r.r,r.b}; set(context,1,&d); draw(context,n,start,base); } }
    cs_stat.cut++; cs_stat.rects+=rects.size(); cs_stat.pixels+=static_cast<uint64_t>(old.whole-old.area);
}
static int Dull(Picture& p) { p.dull=std::min(p.dull+1,7); return 15<<p.dull; }   // 이득이 없는 입자 그림: 30, 60, ... 1920장면씩 더 오래 쉰다
static uint64_t dustGood, dustIdle;   // 입자 묶음을 잘라 이득이던 횟수, 손해라 쉬게 한 횟수
// 여러 사각형 묶음(파티클). 큰 것만 하나씩 잘라 그리고 나머지는 이어진 만큼 한 번에 그린다. 차례가 그대로라 결과가 같다
static int Batch(UINT n,UINT start,INT base,FIndexed draw,int kind,Open* vb,Open* ib,Picture& p,const float* k,const float* o,const float* w)
{
    LARGE_INTEGER bt0,bt1; QueryPerformanceCounter(&bt0); static std::vector<uint16_t> idx; static std::vector<unsigned char> raw; static std::vector<int> how; static std::vector<cut::Sheet*> sheets; const UINT m=n/6, iat=sIbOff+start*2;
    idx.resize(n); ReadWc(idx.data(),static_cast<char*>(ib->ptr)+iat,n*2); UINT lo=65535,hi=0; for(auto i:idx) { lo=std::min<UINT>(lo,i); hi=std::max<UINT>(hi,i); }
    const UINT vat=sVbOff+(static_cast<UINT>(base)+lo)*sStride, count=hi-lo+1; if(count>4*m || static_cast<uint64_t>(vat)+static_cast<uint64_t>(count)*sStride>vb->size) { cs_stat.why[3]++; return 0; }
    raw.resize(static_cast<size_t>(count)*sStride); ReadWc(raw.data(),static_cast<char*>(vb->ptr)+vat,raw.size()); how.assign(m,0); sheets.assign(m,nullptr); int hits=0;
    // 화면에서 넓은 사각형만 본다: 물체·카메라 행렬의 2x2 로 넓이를 어림한다
    const double a00=static_cast<double>(w[0])*o[0]+static_cast<double>(w[4])*o[1]+static_cast<double>(w[8])*o[2], a01=static_cast<double>(w[0])*o[4]+static_cast<double>(w[4])*o[5]+static_cast<double>(w[8])*o[6], a10=static_cast<double>(w[1])*o[0]+static_cast<double>(w[5])*o[1]+static_cast<double>(w[9])*o[2], a11=static_cast<double>(w[1])*o[4]+static_cast<double>(w[5])*o[5]+static_cast<double>(w[9])*o[6];
    const double toPx=std::fabs(a00*a11-a01*a10)*0.25*sVp.Width*sVp.Height;
    // 화면에 보이는 만큼만 센다. 화면 밖 사각형은 묶음째 두어도 그래픽카드가 거의 공짜로 버리는데, 하나씩 계획하면 묶음만 잘게 쪼개진다(2026-12-28 scam 140초: 장면당 440개)
    double toX[4], toY[4], toW[4]; for(int j=0;j<4;j++) { const double o0=o[j*4],o1=o[j*4+1],o2=o[j*4+2],o3=j==3?1.0:0.0; toX[j]=w[0]*o0+w[4]*o1+w[8]*o2+w[12]*o3; toY[j]=w[1]*o0+w[5]*o1+w[9]*o2+w[13]*o3; toW[j]=w[3]*o0+w[7]*o1+w[11]*o2+w[15]*o3; }
    const bool flat=toW[0]==0 && toW[1]==0 && toW[2]==0 && toW[3]>0; const double scale=flat?1/toW[3]:0; int left=sStride==28?static_cast<int>(cfgDustMost):1<<30;
    for(UINT i=0;i<m && left;i++)
    {
        UINT q=65535,z=0; for(int j=0;j<6;j++) { q=std::min<UINT>(q,idx[i*6+static_cast<UINT>(j)]); z=std::max<UINT>(z,idx[i*6+static_cast<UINT>(j)]); } if(z-q>3 || q+3>hi) continue;
        Corner v[4]; for(UINT j=0;j<4;j++) memcpy(&v[j],&raw[static_cast<size_t>(q-lo+j)*sStride],24);   // 24 뒤에 붙은 값(28 간격)은 이 셰이더들이 읽지 않는다
        const double area=std::fabs((static_cast<double>(v[1].x)-v[0].x)*(static_cast<double>(v[2].y)-v[0].y)-(static_cast<double>(v[2].x)-v[0].x)*(static_cast<double>(v[1].y)-v[0].y))*toPx; if(!(area>=40000)) continue;
        if(flat)
        {
            double x0=1e9,x1=-1e9,y0=1e9,y1=-1e9; for(auto& c:v) { const double cx=kind==1?static_cast<double>(c.x)*k[4]:c.x, cy=kind==1?static_cast<double>(c.y)*k[5]:c.y, x=(toX[0]*cx+toX[1]*cy+toX[2]*c.z+toX[3])*scale, y=(toY[0]*cx+toY[1]*cy+toY[2]*c.z+toY[3])*scale; x0=std::min(x0,x); x1=std::max(x1,x); y0=std::min(y0,y); y1=std::max(y1,y); }
            const double seen=std::min(area,std::max(0.0,std::min(1.0,x1)-std::max(-1.0,x0))*std::max(0.0,std::min(1.0,y1)-std::max(-1.0,y0))*0.25*sVp.Width*sVp.Height);
            if(!(seen>=40000) || (sStride==28 && !(seen*(1-p.grid->used)>=cfgDustSave))) continue;
        }
        left--;
        how[i]=One(v,kind,p,k,o,w,sheets[i]); if(how[i]) hits++;
    }
    if(!hits) { p.rest[psRaw]=sStride==28?Dull(p):15; return 0; }   // 자를 것이 없는 묶음은 한동안 읽지 않는다
    double spared=0; UINT from=0; auto plain=[&](UINT to) { if(to>from) { Flush(); Whole(); draw(context,(to-from)*6,start+from*6,base); } };
    for(UINT i=0;i<m;i++) if(how[i]) { plain(i); if(how[i]==2) { Paint(*sheets[i],6,start+i*6,base,draw); spared+=static_cast<double>(sheets[i]->whole-sheets[i]->area); } from=i+1; } plain(m);
    // 입자: 우리가 쓴 시간이 그래픽카드가 아낀 시간보다 길면 이 묶음은 한동안 그대로 둔다. 화면 한 장(410만 픽셀)을 덮는 데 약 35us 로 친다(RTX 4060 Ti, 더 느린 카드에서는 더 이득이다)
    if(sStride==28) { QueryPerformanceCounter(&bt1); if(spared*8.4e-6<static_cast<double>(bt1.QuadPart-bt0.QuadPart)*qpcUs) { p.rest[psRaw]=Dull(p); dustIdle++; } else { dustGood++; p.dull=0; } }
    return 1;
}
// 아무도 확인하지 않는 마스크(SpriteMaskRest.cs): 관리 쪽이 자르기 기준(_Cutoff)에 표시 값을 넣어 둔다. 색을 그리지 않고, 남기는 표시(스텐실)를 보는 그림도 없으므로 통째로 건너뛴다.
// 엔진에서 끄면 앞뒤 그림의 묶음이 달라질 수 있다. 여기서 버리면 묶음은 그대로다
static const uint32_t kMaskIdle=0x3F7F1235; static unsigned long long idleMasks;
static bool MaskIdle() { Open* own=Find(sPCb); if(!own || !own->valid || own->size<64) return false; uint32_t u; memcpy(&u,static_cast<const char*>(static_cast<const void*>(own->shadow))+48,4); return u==kMaskIdle; }
// 1 = 끝냄(잘라 그렸거나 그릴 것이 없음), 0 = 원래대로
static int Try(UINT n,UINT start,INT base,FIndexed draw)
{
    missing=0; const int kind=psKind==vsKind?psKind:0; if(!cBound || !kind) { cs_stat.why[0]++; return 0; }
    if(kind==4 && MaskIdle()) { idleMasks++; return 1; }
    const bool many=n!=6; if(cfgOmit && ((cfgOmit&1 && kind==4) || (many && ((cfgOmit&2 && sStride==24) || (cfgOmit&4 && sStride==28))))) return 1;
    if(many) { auto x=current<0?nullptr:pictures[current]; if(x) x->used=cs_stat.scenes; if(n%6 || n>6*512 || kind==4 || !cfgBatch || !x || !sampler.ok || (warmOnly && x->state!=4) || x->state==3) { cs_stat.why[3]++; return 0; } if(x->rest[psRaw]) { x->rest[psRaw]--; cs_stat.why[3]++; return 0; } }
    const bool dust=many && sStride==28 && cfgDust;
    if((kind!=4 && (!(bOk&(kind==3?2:1)) || !dOk)) || sTopo!=D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST || (kind!=4 && sStride!=24 && !dust) || sIbFmt!=DXGI_FORMAT_R16_UINT || sNvp!=1 || base<0) { cs_stat.why[1]++; return 0; }
    Lap(-1); Open *vb=dust?Reopen(sVb):Find(sVb), *ib=dust?Reopen(sIb):Find(sIb), *obj=Find(sCb[kind==4?0:1]), *frame=Find(sCb[kind==4?1:2]), *own=Find(kind==4?sPCb:sCb[kind==1?3:0]);   // own: 셰이더마다 다른 상수(뒤집기 / UV 배율)
    UINT vat=sVbOff+static_cast<UINT>(base)*sStride, iat=sIbOff+start*2;
    const Corner* fixed=kind==4?ShapeOf(start,base):nullptr;
    if((kind==4?!fixed:(!vb || !ib || !vb->deferred || !ib->deferred || !vb->ptr || !ib->ptr || vat+96>vb->size || iat+n*2>ib->size)) || !obj || !obj->valid || obj->size<64 || (!(frame && frame->valid && frame->size>=336) && !viaReady) || !own || !own->valid || own->size<(kind==1?32u:64u))
    {
        if(cfgNotes) missing=(kind==4?(fixed?0u:1u):(!vb||!vb->deferred||!vb->ptr||vat+96>vb->size?1u:0u)|(!ib||!ib->deferred||!ib->ptr||iat+n*2>ib->size?2u:0u))|(!obj||!obj->valid||obj->size<64?4u:0u)|(!(frame && frame->valid && frame->size>=336) && !viaReady?8u:0u)|(!own||!own->valid||own->size<(kind==1?32u:64u)?16u:0u)|(openCount>=kOpens?32u:0u);
        cs_stat.why[2]++; return 0;
    }
    Lap(0);
    auto k=reinterpret_cast<const float*>(own->shadow); Corner v[4];
    if(kind==4 && !(k[12]>0)) { cs_stat.why[1]++; return 0; }
    if((kind==1 && k[3]==0) || (kind==2 && k[11]==0)) { cs_stat.skipped++; cs_stat.clear++; return 1; }   // 색 알파가 0: 셰이더가 알파 0 만 낸다. 종류 2 는 재질 색(cb0[2]), 종류 1 은 렌더러 색(cb3[0])도 곱한다
    if(fixed) memcpy(v,fixed,sizeof(v));
    else if(!many)
    {
        uint16_t idx[6]; ReadWc(idx,static_cast<char*>(ib->ptr)+iat,12); for(auto i:idx) if(i>3) { cs_stat.why[3]++; return 0; }
        ReadWc(v,static_cast<char*>(vb->ptr)+vat,96); Lap(1); if(kind!=4 && !((v[0].c|v[1].c|v[2].c|v[3].c)>>24)) { cs_stat.skipped++; cs_stat.clear++; return 1; }
    }
    if(current<0 || !sampler.ok) { cs_stat.why[5]++; return 0; }
    auto& p=*pictures[current]; p.used=cs_stat.scenes; if(p.state==4) { p.state=0; p.view=sSrv; sSrv->AddRef(); waiting.push_back(current); } if(cfgAudit && p.state==2 && p.round!=cfgAudit) { p.round=cfgAudit; p.audit=true; p.view=sSrv; sSrv->AddRef(); waiting.push_back(current); }
    if(warmOnly) return 0;
    if(p.state!=2) { cs_stat.why[p.state==3?5:4]++; return 0; }
    if(p.grid->used>0.97) { cs_stat.why[6]++; return 0; }
    auto o=reinterpret_cast<const float*>(obj->shadow), w=frame && frame->valid && frame->size>=336?reinterpret_cast<const float*>(frame->shadow+272):viaVp;
    if(many) return Batch(n,start,base,draw,kind,vb,ib,p,k,o,w);
    cut::Sheet* sheet=nullptr; const int how=One(v,kind,p,k,o,w,sheet); if(how==2) { Paint(*sheet,n,start,base,draw); Lap(4); } return how?1:0;
}
// 사각형 하나의 계획. 0 = 통째로, 1 = 그릴 것이 없음, 2 = sheet 의 가위대로
static int One(const Corner* v,int kind,Picture& p,const float* k,const float* o,const float* w,cut::Sheet*& sheet)
{
    if(kind!=4 && !((v[0].c|v[1].c|v[2].c|v[3].c)>>24)) { cs_stat.skipped++; cs_stat.clear++; return 1; }
    cut::Vertex q[4]; double world[4][3];
    float fx=1,fy=1,su=1,sv=1,ou=0,ov=0; if(kind==1) { fx=k[4]; fy=k[5]; } else if(kind!=4) { su=k[12]; sv=k[13]; if(kind==3) { ou=k[14]; ov=k[15]; } }
    const double eps=(w==viaVp?2.0:1.0)/4194304; plan.err=0;   // 32비트 소수 네 번 반올림의 한계. 더한 항들의 크기에 비례한다
    for(int i=0;i<4;i++)
    {
        double x=static_cast<double>(v[i].x)*fx, y=static_cast<double>(v[i].y)*fy, z=v[i].z, a=o[0]*x+o[4]*y+o[8]*z+o[12], b=o[1]*x+o[5]*y+o[9]*z+o[13], d=o[2]*x+o[6]*y+o[10]*z+o[14]; world[i][0]=a; world[i][1]=b; world[i][2]=d;
        q[i].x=static_cast<float>(w[0]*a+w[4]*b+w[8]*d+w[12]); q[i].y=static_cast<float>(w[1]*a+w[5]*b+w[9]*d+w[13]); q[i].z=0; q[i].w=static_cast<float>(w[3]*a+w[7]*b+w[11]*d+w[15]); q[i].u=v[i].u*su+ou; q[i].v=v[i].v*sv+ov;
        auto sum=[&](int at) { return std::fabs(o[at]*x)+std::fabs(o[at+4]*y)+std::fabs(o[at+8]*z)+std::fabs(static_cast<double>(o[at+12])); }; double ea=sum(0), eb=sum(1), ed=sum(2);
        auto clip=[&](int at) { return eps*(std::fabs(w[at])*ea+std::fabs(w[at+4])*eb+std::fabs(w[at+8])*ed+std::fabs(w[at]*a)+std::fabs(w[at+4]*b)+std::fabs(w[at+8]*d)+std::fabs(static_cast<double>(w[at+12]))); };
        double iw=1.0/std::max(1e-6,static_cast<double>(q[i].w)), nx=std::fabs(q[i].x*iw), ny=std::fabs(q[i].y*iw), ew=clip(3), ex=((clip(0)+nx*ew)*iw+(nx+1)*eps)*0.5*sVp.Width, ey=((clip(1)+ny*ew)*iw+(ny+1)*eps)*0.5*sVp.Height; plan.err=std::max(plan.err,std::max(ex,ey));
    }
    if(const int at=order++; at<cfgFrom || at>=cfgTo) return 0;
    if(plan.err>errMax) errMax=plan.err; if(cfgOldMargin) plan.err=0; if(!(plan.err<24)) { cs_stat.why[7]++; return 0; }
    if(dumping)
    {
        int h[8]={static_cast<int>(p.w),static_cast<int>(p.h),p.shift,p.words,p.rows,sampler.ru?1:0,sampler.rv?1:0,current}; Put(h,32); Put(q,96); dumpCount++;
        if(p.dumped!=dumpNo) { p.dumped=dumpNo; auto& l=p.grid->level[0]; for(int y=0;y<p.rows;y++) Put(&p.grid->bits[l.any+static_cast<size_t>(y)*l.pitch],static_cast<size_t>(p.words)*4); }
    }
    Lap(2);
    // 같은 그림의 몇 번째 그리기인지로 지난 프레임의 계획을 찾는다. 여유 안에서만 움직였으면 그대로 쓴다
    cut::Affine map; if(!cut::Plan::Map(q,static_cast<int>(sVp.TopLeftX),static_cast<int>(sVp.TopLeftY),static_cast<int>(sVp.Width),static_cast<int>(sVp.Height),*p.grid,map)) { cs_stat.why[7]++; return 0; }
    if(p.turn!=cs_stat.scenes) { p.turn=cs_stat.scenes; p.next=0; for(auto x:p.prev) if(x) p.pool.push_back(x); p.prev.clear(); std::swap(p.prev,p.kept); }
    // 지난 장면의 목록과 순서대로 맞춘다. 사이에 생기거나 사라진 것이 있으면 자리가 맞는 다음 것으로 건너뛴다. 짝이 틀려도 쓰기 전에 Fits 가 거른다
    static Kept spare; Kept* mate=nullptr; double near1=64; size_t pick=0;
    // 흔들리는 카메라는 화면 자리를 한 프레임에 백 픽셀 넘게 옮긴다(2026-12-24 HELLO 50초, Lost 126초: 가운뎃값 137px). 그때는 월드 자리로 짝을 찾는다
    // 화면 밖 수만 픽셀까지 확대된 그림(HELLO 터널)은 보이는 곳이 조금만 움직여도 모서리가 멀리 간다: 화면에 보이는 자리에서의 차이로도 잰다
    const double perX=cfgMate?std::hypot(static_cast<double>(w[0]),static_cast<double>(w[4]))*0.5*sVp.Width/std::max(1e-6,static_cast<double>(q[0].w)):0, perY=cfgMate?std::hypot(static_cast<double>(w[1]),static_cast<double>(w[5]))*0.5*sVp.Height/std::max(1e-6,static_cast<double>(q[0].w)):0, per=std::max(perX,perY);
    for(size_t i=p.next;i<p.prev.size() && i<p.next+4;i++) { double d=0; for(int j=0;j<4;j++) d=std::max(d,std::max(std::fabs(p.prev[i]->px[j]-map.sx[j]),std::fabs(p.prev[i]->py[j]-map.sy[j]))); if(per>0 && d>=1) { double e=0; for(int j=0;j<4;j++) e=std::max(e,std::max(std::fabs(p.prev[i]->at[j][0]-world[j][0]),std::fabs(p.prev[i]->at[j][1]-world[j][1]))*per); d=std::min(std::min(d,e),cut::Apart(map,p.prev[i]->last)); } if(d<near1*0.8) { near1=d; pick=i; mate=p.prev[i]; if(d<1) break; } }
    if(mate) { p.prev[pick]=nullptr; for(size_t i=p.next;i<pick;i++) { p.pool.push_back(p.prev[i]); p.prev[i]=nullptr; } p.next=pick+1; }
    else if(p.kept.size()<512) { if(p.pool.empty()) mate=new Kept(); else { mate=p.pool.back(); p.pool.pop_back(); } mate->seen=0; mate->run=0; } else { mate=&spare; spare.now.set=false; spare.seen=0; }
    if(mate!=&spare) p.kept.push_back(mate); auto& k2=*mate;
    if(cfgSteps>0) steps.push_back({static_cast<int32_t>(cs_stat.scenes),current,static_cast<int32_t>(p.kept.size()),order,{map.fx0,map.fy0,map.fx1,map.fy1},{map.x0,map.y0},{map.ux,map.uy,map.vx,map.vy},{-1,-1,-1}});
    const uint32_t stamp=p.version*1000003u+cfgStamp; const bool follows=k2.seen+1==cs_stat.scenes; const int at=k2.state.load(std::memory_order_acquire); bool fits=k2.now.version==stamp && k2.now.Fits(map,plan.err,sampler.ru,sampler.rv);
    if(at==2)
    {
        k2.state.store(0,std::memory_order_relaxed);
        if(!fits && k2.ahead.set && k2.ahead.version==stamp && follows && k2.ahead.Fits(map,plan.err,sampler.ru,sampler.rv)) { std::swap(k2.now,k2.ahead); fits=true; ahead++; }
        else if(!fits) { late++; if(cfgNotes) { double d=0; for(int i=0;i<4;i++) d=std::max(d,std::max(std::fabs(k2.gx[i]-map.sx[i]),std::fabs(k2.gy[i]-map.sy[i]))); tally[!k2.ahead.set?5:k2.ahead.version!=stamp?6:!follows?7:plan.err>k2.guessErr+0.3?8:d>k2.margin?9:10]++; } }
    }
    else { int queued=1; if(at==1) k2.state.compare_exchange_strong(queued,0); if(fits) reused++; else if(at) unready++; else if(!follows || k2.run<2) fresh++; }   // 줄에 서 있기만 했으면 빼고 직접 한다
    if(!fits)
    {
        const double moved=follows && k2.run>0?cut::Apart(map,k2.last):1e9; plan.margin=cfgReuse?(moved<0.02?1.5:moved<8?std::min(24.0,std::max(2.0,moved*3)):0):0;
        if(!plan.Build(map,*p.grid,sampler.ru,sampler.rv)) { k2.now.set=false; k2.run=0; cs_stat.why[7]++; return 0; }
        plan.Keep(k2.now,map,sampler.ru,sampler.rv); k2.now.version=stamp; planned++;
    }
    // 다음 짐작에 쓸 움직임. drift: 짐작이 실제와 어긋난 픽셀(빨리 커지고 천천히 준다)
    double off[3]={-1,-1,-1}; if(follows && k2.run>=2)
    {
        for(int i=0;i<4;i++) { if(k2.guessed) off[0]=std::max(off[0],std::max(std::fabs(map.sx[i]-k2.gx[i]),std::fabs(map.sy[i]-k2.gy[i]))); off[1]=std::max(off[1],std::max(std::fabs(map.sx[i]-2*k2.sx[0][i]+k2.sx[1][i]),std::fabs(map.sy[i]-2*k2.sy[0][i]+k2.sy[1][i]))); off[2]=std::max(off[2],std::max(std::fabs(map.sx[i]-k2.sx[0][i]),std::fabs(map.sy[i]-k2.sy[0][i]))); }
        for(int i=0;i<3;i++) if(off[i]>=0) { const double lost=std::min(1000.0,off[i]); k2.miss[i]=k2.miss[i]<0?lost:std::max(lost,k2.miss[i]*0.7); }
    }
    k2.guessed=false; if(cfgSteps>0 && !steps.empty()) memcpy(steps.back().off,off,sizeof(off)); memcpy(k2.sx[1],k2.sx[0],sizeof(map.sx)); memcpy(k2.sy[1],k2.sy[0],sizeof(map.sy)); memcpy(k2.sx[0],map.sx,sizeof(map.sx)); memcpy(k2.sy[0],map.sy,sizeof(map.sy));
    k2.run=follows?std::min(k2.run+1,1000):1; memcpy(k2.was,k2.at,sizeof(k2.at)); memcpy(k2.at,world,sizeof(world)); for(int i=0;i<4;i++) { k2.uv[i][0]=q[i].u; k2.uv[i][1]=q[i].v; } k2.last=map; k2.err=plan.err; k2.ru=sampler.ru; k2.rv=sampler.rv; k2.seen=cs_stat.scenes; k2.order=order; memcpy(k2.px,map.sx,sizeof(k2.px)); memcpy(k2.py,map.sy,sizeof(k2.py)); if(k2.run<2) k2.miss[0]=k2.miss[1]=k2.miss[2]=-1; Lap(3); auto& old=k2.now; auto& rects=old.out;
    if(rects.empty()) { cs_stat.skipped++; cs_stat.pixels+=static_cast<uint64_t>(old.whole); return 1; }
    // 축에 나란하지 않은 사각형은 감싸는 상자가 실제보다 크다. 줄어드는 것이 적으면 통째로
    if(old.area*20>old.whole*17 || old.whole-old.area<20000) { cs_stat.why[8]++; return 0; }
    if(!ScissorOn(sRs)) { cs_stat.why[1]++; return 0; } if(&k2==&spare) { cs_stat.why[8]++; return 0; }   // 기억할 자리가 없는 것은 다음 사각형이 덮어쓴다
    sheet=&k2.now; return 2;
}
static void STDMETHODCALLTYPE HDrawIndexed(ID3D11DeviceContext* c,UINT n,UINT s,INT b)
{
    auto f=Orig<FIndexed>(12); if(cBusy) { f(c,n,s,b); return; } cs_stat.draws++;
    LARGE_INTEGER t0,t1; QueryPerformanceCounter(&t0); uint64_t why0[9]; if(cfgNotes) memcpy(why0,cs_stat.why,sizeof(why0)); int done=Try(n,s,b,f); if(cfgNotes) { whyBits=0; for(int i=0;i<9;i++) if(cs_stat.why[i]!=why0[i]) whyBits|=1u<<i; } QueryPerformanceCounter(&t1); cs_stat.setupUs+=static_cast<double>(t1.QuadPart-t0.QuadPart)*qpcUs;
    if(!done) { if(cfgNotes) { Mark(n); if(sStride!=24 || psKind==4) Raw(s,b); } Flush(); Whole(); f(c,n,s,b); } ClockDraw(n,static_cast<UINT>(done)); if(twinOn && cBound) { Settle(); TwinRun([&] { f(c,n,s,b); }); }
}
#define PASS(NAME,SLOT,PARAMS,ARGS) static void STDMETHODCALLTYPE NAME PARAMS { if(!cBusy) { Flush(); Whole(); } reinterpret_cast<void(STDMETHODCALLTYPE*)PARAMS>(cOrig[SLOT])ARGS; }
#define PASSDRAW(NAME,SLOT,PARAMS,ARGS) static void STDMETHODCALLTYPE NAME PARAMS { auto f=reinterpret_cast<void(STDMETHODCALLTYPE*)PARAMS>(cOrig[SLOT]); if(!cBusy) { Flush(); Whole(); } f ARGS; if(!cBusy) ClockDraw(0,0); if(!cBusy && twinOn && cBound) { Settle(); TwinRun([&] { f ARGS; }); } }
PASSDRAW(HDraw,13,(ID3D11DeviceContext* c,UINT a,UINT b),(c,a,b))
PASSDRAW(HDrawII,20,(ID3D11DeviceContext* c,UINT a,UINT b,UINT d,INT e,UINT g),(c,a,b,d,e,g))
PASSDRAW(HDrawI,21,(ID3D11DeviceContext* c,UINT a,UINT b,UINT d,UINT e),(c,a,b,d,e))
PASSDRAW(HDrawAuto,38,(ID3D11DeviceContext* c),(c))
PASSDRAW(HDrawIIn,39,(ID3D11DeviceContext* c,ID3D11Buffer* b,UINT o),(c,b,o))
PASSDRAW(HDrawIn,40,(ID3D11DeviceContext* c,ID3D11Buffer* b,UINT o),(c,b,o))
PASS(HDispatch,41,(ID3D11DeviceContext* c,UINT a,UINT b,UINT d),(c,a,b,d))
PASS(HDispatchIn,42,(ID3D11DeviceContext* c,ID3D11Buffer* b,UINT o),(c,b,o))
#define PASSCOPY(NAME,SLOT,PARAMS,ARGS) static void STDMETHODCALLTYPE NAME PARAMS { if(!cBusy) { Flush(); Whole(); if(twinOn && s==cCam) TwinCheck(); } reinterpret_cast<void(STDMETHODCALLTYPE*)PARAMS>(cOrig[SLOT])ARGS; }
PASSCOPY(HCopyRegion,46,(ID3D11DeviceContext* c,ID3D11Resource* d,UINT ds,UINT x,UINT y,UINT z,ID3D11Resource* s,UINT ss,const D3D11_BOX* b),(c,d,ds,x,y,z,s,ss,b))
PASSCOPY(HCopy,47,(ID3D11DeviceContext* c,ID3D11Resource* d,ID3D11Resource* s),(c,d,s))
PASS(HUpdate,48,(ID3D11DeviceContext* c,ID3D11Resource* r,UINT s,const D3D11_BOX* b,const void* p,UINT rp,UINT dp),(c,r,s,b,p,rp,dp))
PASS(HExecute,58,(ID3D11DeviceContext* c,ID3D11CommandList* l,BOOL r),(c,l,r))
PASS(HClearState,110,(ID3D11DeviceContext* c),(c))
PASS(HFlushAll,111,(ID3D11DeviceContext* c),(c))
template<class T> static int KindOf(const std::vector<Known<T>>& a,T* p) { for(auto& x:a) if(x.shader==p) return x.kind; return 0; }
static int Same(int kind) { return kind==5?(cfgBlend?1:0):kind; }
static void STDMETHODCALLTYPE HVsCb(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11Buffer* const* b) { if(!cBusy) for(UINT i=0;i<n;i++) if(s+i<4) sCb[s+i]=b?b[i]:nullptr; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11Buffer* const*)>(cOrig[7])(c,s,n,b); }
static void STDMETHODCALLTYPE HPsCb(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11Buffer* const* b) { if(!cBusy && s==0 && n) sPCb=b?b[0]:nullptr; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11Buffer* const*)>(cOrig[16])(c,s,n,b); }
static void STDMETHODCALLTYPE HPsCb1(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11Buffer* const* b,const UINT* f,const UINT* k) { if(!cBusy) sPCb=nullptr; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11Buffer* const*,const UINT*,const UINT*)>(cOrig[123])(c,s,n,b,f,k); }
static void STDMETHODCALLTYPE HPsSrv(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11ShaderResourceView* const* v) { if(!cBusy && s==0 && n) { auto x=v?v[0]:nullptr; if(x!=sSrv) { sSrv=x; current=PictureOf(x); } } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11ShaderResourceView* const*)>(cOrig[8])(c,s,n,v); }
static void STDMETHODCALLTYPE HPs(ID3D11DeviceContext* c,ID3D11PixelShader* p,ID3D11ClassInstance* const* k,UINT n) { if(!cBusy) { sPs=p; psRaw=n==0?KindOf(knownPs,p):0; psKind=Same(psRaw); sampler=samplerAt[psRaw==5]; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11PixelShader*,ID3D11ClassInstance* const*,UINT)>(cOrig[9])(c,p,k,n); }
static void STDMETHODCALLTYPE HSampler(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11SamplerState* const* v) { if(!cBusy && s<2 && n) { for(UINT i=s;i<2 && i<s+n;i++) samplerAt[i]=SamplerOf(v?v[i-s]:nullptr); sampler=samplerAt[psRaw==5]; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11SamplerState* const*)>(cOrig[10])(c,s,n,v); }
static void STDMETHODCALLTYPE HVs(ID3D11DeviceContext* c,ID3D11VertexShader* p,ID3D11ClassInstance* const* k,UINT n) { if(!cBusy) { sVs=p; vsKind=n==0?Same(KindOf(knownVs,p)):0; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11VertexShader*,ID3D11ClassInstance* const*,UINT)>(cOrig[11])(c,p,k,n); }
static void STDMETHODCALLTYPE HVb(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11Buffer* const* b,const UINT* st,const UINT* o) { if(!cBusy && s==0 && n) { sVb=b?b[0]:nullptr; sStride=st?st[0]:0; sVbOff=o?o[0]:0; } if(!cBusy && s<=1 && s+n>1) { const UINT i=1-s; sUv=b?b[i]:nullptr; sUvStride=st?st[i]:0; sUvOff=o?o[i]:0; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11Buffer* const*,const UINT*,const UINT*)>(cOrig[18])(c,s,n,b,st,o); }
static void STDMETHODCALLTYPE HIb(ID3D11DeviceContext* c,ID3D11Buffer* b,DXGI_FORMAT f,UINT o) { if(!cBusy) { sIb=b; sIbFmt=f; sIbOff=o; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,DXGI_FORMAT,UINT)>(cOrig[19])(c,b,f,o); }
static void STDMETHODCALLTYPE HTopo(ID3D11DeviceContext* c,D3D11_PRIMITIVE_TOPOLOGY t) { if(!cBusy) sTopo=t; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,D3D11_PRIMITIVE_TOPOLOGY)>(cOrig[24])(c,t); }
static void STDMETHODCALLTYPE HVsCb1(ID3D11DeviceContext* c,UINT s,UINT n,ID3D11Buffer* const* b,const UINT* f,const UINT* k) { if(!cBusy) for(auto& x:sCb) x=nullptr; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,ID3D11Buffer* const*,const UINT*,const UINT*)>(cOrig[119])(c,s,n,b,f,k); }
static void BoundOf(UINT n,ID3D11RenderTargetView* const* r) { cBound=false; if(n>=1 && r && r[0]) { bool more=false; for(UINT i=1;i<n;i++) if(r[i]) more=true; ID3D11Resource* x=nullptr; r[0]->GetResource(&x); cBound=!more && x==cCam; Drop(x); } }
typedef void(STDMETHODCALLTYPE* FClearRt)(ID3D11DeviceContext*,ID3D11RenderTargetView*,const FLOAT*); typedef void(STDMETHODCALLTYPE* FClearDs)(ID3D11DeviceContext*,ID3D11DepthStencilView*,UINT,FLOAT,UINT8);
static void STDMETHODCALLTYPE HClearRt(ID3D11DeviceContext* c,ID3D11RenderTargetView* v,const FLOAT* k) { auto f=reinterpret_cast<FClearRt>(cOrig[50]); f(c,v,k); if(twinOn && cBound && v==sRtv) f(c,twinRtv,k); }
static void STDMETHODCALLTYPE HClearDs(ID3D11DeviceContext* c,ID3D11DepthStencilView* v,UINT g,FLOAT d,UINT8 s) { auto f=reinterpret_cast<FClearDs>(cOrig[53]); f(c,v,g,d,s); if(twinOn && cBound && v==sDsv && twinDsv) f(c,twinDsv,g,d,s); }
static void STDMETHODCALLTYPE HTargets(ID3D11DeviceContext* c,UINT n,ID3D11RenderTargetView* const* r,ID3D11DepthStencilView* d) { if(!cBusy) { const bool was=cBound; BoundOf(n,r); if(twinOn && was && !cBound) TwinCheck(); sRtv=n && r?r[0]:nullptr; sDsv=d; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView* const*,ID3D11DepthStencilView*)>(cOrig[33])(c,n,r,d); }
static void STDMETHODCALLTYPE HTargetsUav(ID3D11DeviceContext* c,UINT n,ID3D11RenderTargetView* const* r,ID3D11DepthStencilView* d,UINT s,UINT k,ID3D11UnorderedAccessView* const* u,const UINT* i) { if(!cBusy) cBound=false; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView* const*,ID3D11DepthStencilView*,UINT,UINT,ID3D11UnorderedAccessView* const*,const UINT*)>(cOrig[34])(c,n,r,d,s,k,u,i); }
static void STDMETHODCALLTYPE HBlend(ID3D11DeviceContext* c,ID3D11BlendState* s,const FLOAT f[4],UINT m) { if(!cBusy) { sBlend=s; bOk=m==0xffffffff?BlendOk(s):0; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11BlendState*,const FLOAT*,UINT)>(cOrig[35])(c,s,f,m); }
static void STDMETHODCALLTYPE HDepth(ID3D11DeviceContext* c,ID3D11DepthStencilState* s,UINT r) { if(!cBusy) { sDepth=s; dOk=DepthOk(s); } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11DepthStencilState*,UINT)>(cOrig[36])(c,s,r); }
static void STDMETHODCALLTYPE HRs(ID3D11DeviceContext* c,ID3D11RasterizerState* s) { if(!cBusy) { sRs=s; rsCut=false; } Orig<FRs>(43)(c,s); }
static void STDMETHODCALLTYPE HGs(ID3D11DeviceContext* c,ID3D11GeometryShader* g,ID3D11ClassInstance* const* k,UINT n) { if(!cBusy) { gsGame=g!=nullptr; gsOn=0; } Orig<FGs>(23)(c,g,k,n); }
static void STDMETHODCALLTYPE HViewports(ID3D11DeviceContext* c,UINT n,const D3D11_VIEWPORT* v) { if(!cBusy) { vpMany=false; sNvp=n; if(n && v) sVp=v[0]; } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,const D3D11_VIEWPORT*)>(cOrig[44])(c,n,v); }
static void STDMETHODCALLTYPE HScissors(ID3D11DeviceContext* c,UINT n,const D3D11_RECT* r) { if(!cBusy) { sNsc=std::min(16u,n); for(UINT i=0;i<sNsc;i++) sSc[i]=r[i]; scDirty=false; } Orig<FScissor>(45)(c,n,r); }

static void Restore()   // 함수표를 되돌리고 우리가 바꾼 상태를 원래대로
{
    if(!cActive) return; Flush(); Whole(); if(vpMany) { Orig<FViewports>(44)(context,sNvp,&sVp); vpMany=false; } if(scDirty) { Orig<FScissor>(45)(context,sNsc,sNsc?sSc:nullptr); scDirty=false; }
    cActive=false; TableSettle(reinterpret_cast<void***>(context)); openCount=deferredCount=0; strays.clear();
}
static uint64_t pixelsAt;
static volatile LONG cfgDrag;   // 시험용: 렌더 스레드를 장면마다 이만큼(us) 일부러 늦춘다. FPS 가 얼마나 떨어지는지 보면 이 스레드를 줄였을 때 얻을 것을 고치기 전에 안다
static void Begin(void* data)
{
    if(cfgDrag>0) { LARGE_INTEGER f,a,b; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&a); do { _mm_pause(); QueryPerformanceCounter(&b); } while((b.QuadPart-a.QuadPart)*1000000<cfgDrag*f.QuadPart); }
    if(cActive) Restore(); if(!data || !cfgMode || knownPs.empty()) return; auto res=static_cast<ID3D11Resource*>(data); ID3D11Device* dev=nullptr; res->GetDevice(&dev); if(!dev) return;
    if(dev!=device) { Drop(device); Drop(context); device=dev; dev=nullptr; device->GetImmediateContext(&context); } Drop(dev); if(!context) return; { static const bool own=TableOwn(cMine,512,&cOrig,[] { return cActive; }); (void)own; } if(TablePlace(reinterpret_cast<void***>(context),cMine)!=2) { cs_stat.idle++; return; }
    const int turn=gate<0?Gate(cfgTwin!=0 || cfgDump!=0 || cfgClock>0):gate; gate=-1; if(!turn) { cs_stat.idle++; return; } warmOnly=turn==1; if(warmOnly) cs_stat.warm++; else cs_stat.full++; pixelsAt=cs_stat.pixels;
    LARGE_INTEGER t0,t1,fq; QueryPerformanceCounter(&t0); ID3D11DeviceContext* c=context; Touches(); if(InterlockedExchange(&cfgDump,0)) { dumping=true; dumpNo++; dumpCount=0; dumpData.clear(); }
    cCam=res; D3D11_TEXTURE2D_DESC td; static_cast<ID3D11Texture2D*>(res)->GetDesc(&td); cW=td.Width; cH=td.Height; const bool bunch=cfgMany && manyGs;   // 열여섯 개씩 자를 수 없으면 명령이 늘지 않게 크게 자른다(예전 값)
    plan.cell=std::max<int>(bunch?static_cast<int>(cfgCell):std::max(static_cast<int>(cfgCell),96),(static_cast<int>(std::max(cW,cH))+63)/64); plan.merge=bunch?static_cast<int>(cfgMerge):std::max(static_cast<int>(cfgMerge),24000); plan.most=bunch?static_cast<int>(cfgMost):std::min(static_cast<int>(cfgMost),32); { static int64_t last[3]={}; const int64_t now[3]={plan.cell,plan.merge,plan.most}; if(memcmp(last,now,sizeof(now))) { memcpy(last,now,sizeof(now)); cfgStamp++; } }
    ID3D11RenderTargetView* rt[8]={}; ID3D11DepthStencilView* ds=nullptr; c->OMGetRenderTargets(8,rt,&ds); BoundOf(8,rt); sRtv=rt[0]; sDsv=ds; TwinBegin(rt[0],ds); for(auto& r:rt) Drop(r); Drop(ds);
    // 지금 상태를 물어보고 참조는 바로 놓는다(묶여 있는 동안은 살아 있다)
    ID3D11ClassInstance* ci[1]; UINT n=0; c->PSGetShader(&sPs,ci,&n); if(sPs) sPs->Release(); psRaw=KindOf(knownPs,sPs); psKind=Same(psRaw); n=0; c->VSGetShader(&sVs,ci,&n); if(sVs) sVs->Release(); vsKind=Same(KindOf(knownVs,sVs));
    c->PSGetShaderResources(0,1,&sSrv); current=PictureOf(sSrv); if(sSrv) sSrv->Release(); ID3D11SamplerState* held[2]={}; c->PSGetSamplers(0,2,held); for(int i=0;i<2;i++) { samplerAt[i]=SamplerOf(held[i]); Drop(held[i]); } sampler=samplerAt[psRaw==5];
    c->RSGetState(&sRs); if(sRs) sRs->Release(); float bf[4]; UINT mask=0,ref; c->OMGetBlendState(&sBlend,bf,&mask); bOk=mask==0xffffffff?BlendOk(sBlend):0; if(sBlend) sBlend->Release(); c->OMGetDepthStencilState(&sDepth,&ref); dOk=DepthOk(sDepth); if(sDepth) sDepth->Release();
    c->IAGetVertexBuffers(0,1,&sVb,&sStride,&sVbOff); if(sVb) sVb->Release(); c->IAGetVertexBuffers(1,1,&sUv,&sUvStride,&sUvOff); if(sUv) sUv->Release(); c->IAGetIndexBuffer(&sIb,&sIbFmt,&sIbOff); if(sIb) sIb->Release(); c->IAGetPrimitiveTopology(&sTopo); c->VSGetConstantBuffers(0,4,sCb); for(auto b:sCb) if(b) b->Release(); c->PSGetConstantBuffers(0,1,&sPCb); if(sPCb) sPCb->Release();
    D3D11_VIEWPORT vps[16]; sNvp=16; c->RSGetViewports(&sNvp,vps); if(sNvp) sVp=vps[0]; sNsc=16; c->RSGetScissorRects(&sNsc,sSc); rsCut=scDirty=false; openCount=deferredCount=0; { ID3D11GeometryShader* g=nullptr; n=0; c->GSGetShader(&g,ci,&n); gsGame=g!=nullptr; if(g) g->Release(); gsOn=vpMany=false; }
    void*** object=reinterpret_cast<void***>(context); cOrig=*object; TableCopy(cOrig,cMine,512);
#define SLOT(I,F) cMine[I]=reinterpret_cast<void*>(&F)
    SLOT(7,HVsCb); SLOT(8,HPsSrv); SLOT(9,HPs); SLOT(10,HSampler); SLOT(11,HVs); SLOT(12,HDrawIndexed); SLOT(13,HDraw); SLOT(14,HMap); SLOT(15,HUnmap); SLOT(16,HPsCb); SLOT(18,HVb); SLOT(19,HIb); SLOT(20,HDrawII); SLOT(21,HDrawI); SLOT(24,HTopo); SLOT(23,HGs);
    SLOT(33,HTargets); SLOT(34,HTargetsUav); SLOT(35,HBlend); SLOT(36,HDepth); SLOT(38,HDrawAuto); SLOT(39,HDrawIIn); SLOT(40,HDrawIn); SLOT(41,HDispatch); SLOT(42,HDispatchIn); SLOT(43,HRs); SLOT(44,HViewports); SLOT(45,HScissors);
    if(twinOn) { SLOT(50,HClearRt); SLOT(53,HClearDs); } SLOT(46,HCopyRegion); SLOT(47,HCopy); SLOT(48,HUpdate); SLOT(58,HExecute); SLOT(119,HVsCb1); SLOT(123,HPsCb1); SLOT(110,HClearState); SLOT(111,HFlushAll);
#undef SLOT
    ClockBegin(); cBusy=false; cActive=true; order=0; viaReady=viaSet; viaSet=false; TableLink(object,cMine); cs_stat.scenes++; QueryPerformanceCounter(&t1); QueryPerformanceFrequency(&fq); qpcUs=1e6/static_cast<double>(fq.QuadPart); cs_stat.setupUs+=static_cast<double>(t1.QuadPart-t0.QuadPart)*qpcUs;
}
static void End()
{
    if(!cActive) { Fence(!waiting.empty()); return; } Restore(); ClockEnd(); if(!warmOnly) savedAverage=savedAverage*0.95+0.05*static_cast<double>(cs_stat.pixels-pixelsAt); DumpEnd(); StepEnd(); TwinEnd(); LARGE_INTEGER t0,t1; QueryPerformanceCounter(&t0); GridTick(); ShapeTick(); if(!warmOnly) TaskFill(nullptr); else { calm=pictures.size()!=warmSeen || !waiting.empty()?8:std::min(64,calm*2); warmSeen=pictures.size(); } Fence(!waiting.empty()); cs_stat.hot=static_cast<uint32_t>(hot); QueryPerformanceCounter(&t1); cs_stat.setupUs+=static_cast<double>(t1.QuadPart-t0.QuadPart)*qpcUs; cs_stat.pictures=static_cast<uint32_t>(pictures.size()); cs_stat.waiting=static_cast<uint32_t>(waiting.size());
    AcquireSRWLockExclusive(&statLock); published=cs_stat; ReleaseSRWLockExclusive(&statLock);
}
// 방금 그린 그리기의 셰이더를 "알파 0 이면 (0,0,0,0)"인 것으로 기억한다. C# 이 아는 셰이더로 작은 그림에 그린 직후에만 부른다
static void Learn(void* data,int kind)
{
    auto res=static_cast<ID3D11Resource*>(data); if(!res) return; ID3D11Device* dev=nullptr; res->GetDevice(&dev); if(!dev) return; ID3D11DeviceContext* c=nullptr; dev->GetImmediateContext(&c);
    if(!device) { device=dev; device->GetImmediateContext(&context); GridInit(); } else dev->Release();   // 표 계산용 셰이더와 버퍼도 곡 밖에서 미리 만든다
    ID3D11PixelShader* p=nullptr; ID3D11VertexShader* v=nullptr; ID3D11ClassInstance* ci[1]; UINT n=0; c->PSGetShader(&p,ci,&n); n=0; c->VSGetShader(&v,ci,&n);
    if(p) { if(KindOf(knownPs,p)) p->Release(); else knownPs.push_back({p,kind}); } if(v) { if(KindOf(knownVs,v)) v->Release(); else knownVs.push_back({v,kind}); } c->Release(); cs_stat.shaders=static_cast<uint32_t>(knownPs.size()*100+knownVs.size());
}
// 맵이 바뀔 때: 그림별 표만 버린다. 셰이더·상태 목록은 참조를 쥐고 있어 주소가 다른 것으로 바뀌지 않으므로 그대로 쓴다
static void ReleaseTables() { GateReset(); Restore(); TwinFree(); TaskClear(); ShapeFree(); for(auto p:pictures) { Drop(p->view); delete p; } pictures.clear(); waiting.clear(); current=-1; generation++; for(auto& j:jobs) j.busy=j.stale=false; }
static void Release()
{
    ReleaseTables(); TwinRelease(); TaskStop(); Drop(shapeRead); shapeBusy=false; for(auto& j:jobs) { Drop(j.out); Drop(j.read); Drop(j.uav); } Drop(gridCs); Drop(gridCb); Drop(manyGs); Drop(grabGs); Drop(fence); for(auto& q:stamps) Drop(q); Drop(stampSpan); clockState=0; GateReset();
    for(auto& x:scissorOn) { auto k=x.first; auto s=x.second; if(k) k->Release(); if(s) s->Release(); } for(auto& x:blendOk) x.first->Release(); for(auto& x:depthOk) x.first->Release(); for(auto& x:samplers) x.first->Release();
    scissorOn.clear(); blendOk.clear(); depthOk.clear(); samplers.clear(); for(auto& x:knownPs) x.shader->Release(); for(auto& x:knownVs) x.shader->Release(); knownPs.clear(); knownVs.clear(); Drop(context); Drop(device); cCam=nullptr;
}
static void __stdcall Event(int id,void* data) { if(id==0) Begin(data); else if(id==1) End(); else if(id==4) { if(data) static_cast<IUnknown*>(data)->Release(); } else if(id==2) ReleaseTables(); else if(id==5) Release(); else if(id==6) { if(data) { memcpy(viaVp,data,sizeof(viaVp)); viaSet=true; if(!cActive && cfgMode) { if(gate<0) gate=Gate(cfgTwin!=0 || cfgDump!=0); LARGE_INTEGER t0,t1; QueryPerformanceCounter(&t0); if(gate==2) TaskFill(viaVp); QueryPerformanceCounter(&t1); cs_stat.setupUs+=static_cast<double>(t1.QuadPart-t0.QuadPart)*qpcUs; } } } else if(id>16 && id<=21) Learn(data,id-16); }

extern "C" {
void __stdcall sf_cut_touch(const void* res,int never) { if(!res) return; AcquireSRWLockExclusive(&touchLock); if(touches.size()<4096) touches.push_back({res,never!=0}); ReleaseSRWLockExclusive(&touchLock); InterlockedExchange(&touched,1); }
// 렌더 스레드와 겹쳐 읽는 진단용(자동 시험): 목록이 256개를 넘지 않고 값이 조금 어긋나도 된다
void __stdcall sf_cut_dump(const wchar_t* path) { if(!wcsncmp(path,L"clock:",6)) { wcsncpy_s(clockPath,path+6,_TRUNCATE); clockSums.clear(); clockScenes=0; clockTotal=0; InterlockedExchange(&cfgClock,40); return; } if(!wcsncmp(path,L"steps:",6)) { wcsncpy_s(stepPath,path+6,_TRUNCATE); InterlockedExchange(&cfgSteps,60); return; } wcsncpy_s(dumpPath,path,_TRUNCATE); InterlockedExchange(&cfgDump,1); }
void __stdcall sf_cut_range(int from,int to) { if(from==-1) { cfgOldMargin=to; return; } if(from==-2) { cfgReuse=to; return; } if(from==-3) { cfgWorkers=std::min(2,std::max(0,to)); return; } if(from==-4) { cfgTwin=to; twinScenes=twinBad=twinPixels=twinDraws=twinFirst=twinChecks=0; twinMax=twinAt=twinMost=0; twinError[0]=0; return; } if(from==-5) { cfgBreak=to; return; } if(from==-6) { cfgFlutter=to; return; } if(from==-7) { cfgBatch=to; return; } if(from==-8) { cfgOmit=to; return; } if(from==-10) { cfgMany=to; return; } if(from==-11) { cfgMate=to; return; } if(from==-12) { cfgBlend=to; return; } if(from==-13) { cfgDust=to; return; } if(from==-14) { cfgDustSave=to; return; } if(from==-15) { cfgDustMost=to; return; } if(from==-16) { cfgDrag=to; return; } if(from==-9) { cfgBase=to; memset(baseSum,0,sizeof(baseSum)); memset(baseCount,0,sizeof(baseCount)); return; } cfgFrom=from; cfgTo=to; }
// 쌍둥이 검사 결과: 비교한 장면, 다른 장면, 다른 픽셀 합, 그리기 수, 처음 다른 장면, 최대 차이, 처음 다른 자리, 한 장면 최대 다른 픽셀
int __stdcall sf_cut_twin(unsigned long long* v,char* error,int size) { v[0]=twinScenes; v[1]=twinBad; v[2]=twinPixels; v[3]=twinDraws; v[4]=twinFirst; v[5]=twinMax; v[6]=twinAt; v[7]=twinMost; v[8]=twinChecks; strcpy_s(error,static_cast<size_t>(size),twinError); return 1; }
int __stdcall sf_cut_audit(int round,unsigned long long* counts) { cfgAudit=round; if(counts) { counts[0]=audited; counts[1]=auditBad; } return 1; }
int __stdcall sf_cut_notes(int on,char* out,int size)
{
    cfgNotes=on; if(!out || size<200) return 0; int at=0; for(auto& x:knownPs) at+=sprintf_s(out+at,size-at,"ps %p kind %d\n",static_cast<void*>(x.shader),x.kind); for(auto& x:knownVs) at+=sprintf_s(out+at,size-at,"vs %p kind %d\n",static_cast<void*>(x.shader),x.kind);
    if(cfgBase==3 && cW) for(UINT i=0;i<kBase;i++) at+=sprintf_s(out+at,size-at,"hidden %u/%u of %u count %llu %.2f%%\n",i,kBase,baseLast,static_cast<unsigned long long>(baseCount[i]),baseCount[i]?100.0-100.0*static_cast<double>(baseSum[i])/static_cast<double>(baseCount[i])/(static_cast<double>(cW)*cH):0.0);
    if(cfgBase==3 && cW && baseMapped) for(int y=0;y<36;y++) { char row[65]; const double full=static_cast<double>(cW)*cH/(64*36)*static_cast<double>(baseMapped); for(int x=0;x<64;x++) { const double v=1-baseMap[y*64+x]/full; row[x]=v>0.995?'#':v>0.9?'+':v>0.5?'-':v>0.1?'.':' '; } row[64]=0; at+=sprintf_s(out+at,size-at,"hidden map %02d |%s|\n",y,row); }
    for(uint32_t i=gateCount>64?gateCount-64:0;i<gateCount;i++) { const GateNote& g=gateNotes[i%64]; at+=sprintf_s(out+at,size-at,"gate %llu %c on %.0f off %.0f us tables %d streak %d\n",static_cast<unsigned long long>(g.turn),g.what,g.on,g.off,g.tables,g.streak); }
    for(int i=0;i<5;i++) at+=sprintf_s(out+at,size-at,"lap %d count %llu avg %.0f clk\n",i,lapCount[i],lapCount[i]?static_cast<double>(lapSum[i])/static_cast<double>(lapCount[i]):0.0);
    at+=sprintf_s(out+at,size-at,"idle masks %llu dust good %llu idle %llu reopened %llu\n",idleMasks,static_cast<unsigned long long>(dustGood),static_cast<unsigned long long>(dustIdle),static_cast<unsigned long long>(reopened));
    at+=sprintf_s(out+at,size-at,"bunches %llu, position error max %.4f px\nplanned %llu reused %llu ahead %llu missed %llu unready %llu wild %llu new %llu\nslip <.5 %llu <2 %llu <8 %llu <48 %llu more %llu | miss unset %llu version %llu gap %llu err %llu far %llu other %llu\n",static_cast<unsigned long long>(bunches),errMax,static_cast<unsigned long long>(planned),static_cast<unsigned long long>(reused),static_cast<unsigned long long>(ahead),static_cast<unsigned long long>(late),static_cast<unsigned long long>(unready),static_cast<unsigned long long>(wild),static_cast<unsigned long long>(fresh),tally[0],tally[1],tally[2],tally[3],tally[4],tally[5],tally[6],tally[7],tally[8],tally[9],tally[10]); memset(tally,0,sizeof(tally)); errMax=0; planned=reused=ahead=late=unready=wild=fresh=0;
    for(size_t i=0;i<notes.size() && at<size-160;i++) { auto& x=notes[i]; at+=sprintf_s(out+at,size-at,"%llu ps %p vs %p kind %d n %u stride %u bits %u\n",static_cast<unsigned long long>(x.count),x.k.ps,x.k.vs,x.k.kind,x.k.n,x.k.stride,x.k.bits); } if(rawAt && at+rawAt+2<size) at+=sprintf_s(out+at,size-at,"%s",rawNote); return at;
}
void* __stdcall sf_cut_event() { return reinterpret_cast<void*>(&Event); }
// GL.IssuePluginEvent 로 부르는 길: 행렬 칸 번호만 넘긴다(명령 묶음 실행보다 메인 스레드가 가볍다)
static char* rowBase; static void __stdcall RowEvent(int slot) { if(rowBase && slot>=0 && slot<8) Event(6,rowBase+slot*64); }
void* __stdcall sf_cut_row_event(void* rows) { rowBase=static_cast<char*>(rows); return reinterpret_cast<void*>(&RowEvent); }
void __stdcall sf_cut_config(int mode,int cell,int merge,int most) { most=std::max(4,most); { int id[4]; __cpuid(id,1); if(!(id[2]&(1<<19))) mode=0; }   // SSE4.1 이 없는 CPU 에서는 쓰지 않는다
    cfgCell=cell; cfgMerge=merge; cfgMost=most; cfgMode=mode; }   // 바뀐 값은 다음 장면부터, 옛 계획은 Begin 이 버린다
void __stdcall sf_cut_status(SfCutStatus* out) { if(!out) return; AcquireSRWLockShared(&statLock); *out=published; ReleaseSRWLockShared(&statLock); }
}
