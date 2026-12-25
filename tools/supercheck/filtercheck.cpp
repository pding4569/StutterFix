// 화면 필터 하나의 원본 기계어(이 PC 에서 뽑은 파일, 저장소에 없음)와 고쳐 쓴 셰이더의 결과·GPU 시간 비교. 실제 게임 그림(자동 시험 filterdump)과 임의 그림, 임의 설정값으로 견준다.
// filtercheck <원본.ps> <고친.hlsl> <바이트 파일|-> <이름> <그림.bin|-> <상수 개수> <임의 판 수> <번호=값|번호~낮음~높음>...
#define NOMINMAX
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>
#include <random>
#include <algorithm>
#include <cmath>
#pragma comment(lib,"d3d11.lib")
#pragma comment(lib,"d3dcompiler.lib")
static ID3D11Device* dev; static ID3D11DeviceContext* ctx; static ID3D11VertexShader* vs; static IDXGISwapChain* chain;
static void Need(HRESULT r,const char* w) { if(FAILED(r)) { printf("실패 %s %08lx\n",w,(unsigned long)r); exit(1); } }
static std::string File(const char* p) { std::string v; FILE* f=fopen(p,"rb"); if(!f) { printf("없음 %s\n",p); exit(1); } fseek(f,0,SEEK_END); v.resize((size_t)ftell(f)); fseek(f,0,SEEK_SET); fread(v.data(),1,v.size(),f); fclose(f); return v; }
static ID3DBlob* Compile(const std::string& s,const char* target) { ID3DBlob *b=nullptr,*e=nullptr; if(FAILED(D3DCompile(s.data(),s.size(),"lean",nullptr,nullptr,"main",target,D3DCOMPILE_OPTIMIZATION_LEVEL3|D3DCOMPILE_IEEE_STRICTNESS,0,&b,&e))) { printf("%s\n",(char*)e->GetBufferPointer()); exit(1); } return b; }
struct Tex { ID3D11Texture2D* t; ID3D11ShaderResourceView* s; ID3D11RenderTargetView* r; };
static UINT W=2560,H=1600;
static Tex Make(const void* data) { Tex x={}; D3D11_TEXTURE2D_DESC d={W,H,1,1,DXGI_FORMAT_R8G8B8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET,0,0}; D3D11_SUBRESOURCE_DATA i={data,W*4,0}; Need(dev->CreateTexture2D(&d,data?&i:nullptr,&x.t),"tex"); dev->CreateShaderResourceView(x.t,nullptr,&x.s); dev->CreateRenderTargetView(x.t,nullptr,&x.r); return x; }
static std::vector<uint8_t> Read(const Tex& x) { D3D11_TEXTURE2D_DESC d; x.t->GetDesc(&d); d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; ID3D11Texture2D* s; Need(dev->CreateTexture2D(&d,nullptr,&s),"staging"); ctx->CopyResource(s,x.t); D3D11_MAPPED_SUBRESOURCE m; Need(ctx->Map(s,0,D3D11_MAP_READ,0,&m),"map"); std::vector<uint8_t> v((size_t)W*H*4); for(UINT y=0;y<H;y++) memcpy(&v[(size_t)y*W*4],(uint8_t*)m.pData+(size_t)y*m.RowPitch,(size_t)W*4); ctx->Unmap(s,0); s->Release(); return v; }
static void Header(ID3DBlob* b,const char* name,const char* path) { ID3DBlob* t=nullptr; D3DStripShader(b->GetBufferPointer(),b->GetBufferSize(),D3DCOMPILER_STRIP_REFLECTION_DATA|D3DCOMPILER_STRIP_DEBUG_INFO,&t); FILE* f=fopen(path,"wb"); if(!f) return; fprintf(f,"// tools/supercheck/filtercheck 가 만든다\nstatic const unsigned char %s[]={",name); auto p=(const uint8_t*)t->GetBufferPointer(); for(size_t i=0;i<t->GetBufferSize();i++) fprintf(f,"%s%u",i?",":"",p[i]); fprintf(f,"};\n"); fclose(f); }
static ID3D11Buffer* cb; static ID3D11SamplerState* smp; static Tex in, noise, out;
static void Draw1(ID3D11PixelShader* ps,const Tex& from) { D3D11_VIEWPORT v={0,0,(float)W,(float)H,0,1}; ctx->RSSetViewports(1,&v); ctx->OMSetRenderTargets(1,&out.r,nullptr); ctx->PSSetConstantBuffers(0,1,&cb); ctx->PSSetShaderResources(0,1,&from.s); ctx->PSSetSamplers(0,1,&smp); ctx->PSSetShader(ps,nullptr,0); ctx->VSSetShader(vs,nullptr,0); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); ctx->Draw(3,0); }
// 두 단계 셰이더(FILTER_PRE=<앞 단계.hlsl>, FILTER_PREFMT=<DXGI 번호>): 고친 쪽을 그리기 전에 앞 단계를 다른 그림에 그려 t1 로 준다
static ID3D11PixelShader *pre, *lean; static Tex mid;
static void Draw(ID3D11PixelShader* ps,const Tex& from)
{
    ID3D11ShaderResourceView* none=nullptr; ctx->PSSetShaderResources(1,1,&none); if(!pre || ps!=lean) { Draw1(ps,from); return; }
    const Tex keep=out; out=mid; Draw1(pre,from); out=keep; ctx->OMSetRenderTargets(1,&out.r,nullptr); ctx->PSSetShaderResources(1,1,&mid.s); Draw1(ps,from); ctx->PSSetShaderResources(1,1,&none);
}
static double Time(ID3D11PixelShader* ps,int n)
{
    D3D11_QUERY_DESC qd={D3D11_QUERY_TIMESTAMP_DISJOINT,0},qt={D3D11_QUERY_TIMESTAMP,0}; ID3D11Query *d,*a,*b; dev->CreateQuery(&qd,&d); dev->CreateQuery(&qt,&a); dev->CreateQuery(&qt,&b);
    ctx->Begin(d); Draw(ps,in); ctx->End(a); for(int i=0;i<n;i++) Draw(ps,in); ctx->End(b); ctx->End(d); ctx->Flush(); D3D11_QUERY_DATA_TIMESTAMP_DISJOINT j={}; UINT64 x=0,y=0;
    while(ctx->GetData(d,&j,sizeof(j),0)!=S_OK) Sleep(0); while(ctx->GetData(a,&x,8,0)!=S_OK) Sleep(0); while(ctx->GetData(b,&y,8,0)!=S_OK) Sleep(0); d->Release(); a->Release(); b->Release(); return j.Disjoint?-1:(double)(y-x)*1000/(double)j.Frequency/n;
}
int main(int argc,char** argv)
{
    SetConsoleOutputCP(65001); setvbuf(stdout,nullptr,_IONBF,0); if(argc==6 && !strcmp(argv[1],"bytes")) { Header(Compile(File(argv[2]),argv[3]),argv[4],argv[5]); return 0; }   // bytes <hlsl> <ps_4_0|vs_4_0> <이름> <헤더>
    if(argc<8) return 1; const int slots=atoi(argv[6]), fuzz=atoi(argv[7]);
    WNDCLASSA wc={}; wc.lpfnWndProc=DefWindowProcA; wc.lpszClassName="filtercheck"; RegisterClassA(&wc); HWND win=CreateWindowA("filtercheck","",WS_POPUP,0,0,64,64,nullptr,nullptr,nullptr,nullptr);
    DXGI_SWAP_CHAIN_DESC sd={}; sd.BufferCount=2; sd.BufferDesc.Format=DXGI_FORMAT_R8G8B8A8_UNORM; sd.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT; sd.OutputWindow=win; sd.SampleDesc.Count=1; sd.Windowed=TRUE; D3D_FEATURE_LEVEL fl=D3D_FEATURE_LEVEL_11_1;
    Need(D3D11CreateDeviceAndSwapChain(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&fl,1,D3D11_SDK_VERSION,&sd,&chain,&dev,nullptr,&ctx),"device");
    auto vb=Compile("struct O{float2 uv:TEXCOORD0;float4 p:SV_POSITION;};O main(uint i:SV_VertexID){O o;o.uv=float2((i<<1)&2,i&2);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);return o;}","vs_4_0"); dev->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),nullptr,&vs);
    const auto org=File(argv[1]); ID3D11PixelShader* ps[2]; Need(dev->CreatePixelShader(org.data(),org.size(),nullptr,&ps[0]),"원본"); auto b=Compile(File(argv[2]),"ps_4_0"); Need(dev->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&ps[1]),"고친 것"); if(strcmp(argv[3],"-")) Header(b,argv[4],argv[3]);
    lean=ps[1]; if(getenv("FILTER_PRE")) { auto pb=Compile(File(getenv("FILTER_PRE")),"ps_4_0"); Need(dev->CreatePixelShader(pb->GetBufferPointer(),pb->GetBufferSize(),nullptr,&pre),"앞 단계");
        D3D11_TEXTURE2D_DESC md={W,H,1,1,(DXGI_FORMAT)(getenv("FILTER_PREFMT")?atoi(getenv("FILTER_PREFMT")):DXGI_FORMAT_R16G16B16A16_UNORM),{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET,0,0}; Need(dev->CreateTexture2D(&md,nullptr,&mid.t),"중간 그림"); Need(dev->CreateShaderResourceView(mid.t,nullptr,&mid.s),"중간 읽기"); Need(dev->CreateRenderTargetView(mid.t,nullptr,&mid.r),"중간 쓰기"); }
    if(getenv("FILTER_ASM")) { ID3DBlob* t; D3DDisassemble(b->GetBufferPointer(),b->GetBufferSize(),0,nullptr,&t); FILE* f=fopen(getenv("FILTER_ASM"),"wb"); fwrite(t->GetBufferPointer(),1,t->GetBufferSize(),f); fclose(f); }
    { D3D11_BUFFER_DESC d={(UINT)slots*16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; dev->CreateBuffer(&d,nullptr,&cb); D3D11_SAMPLER_DESC s={D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT,D3D11_TEXTURE_ADDRESS_CLAMP,D3D11_TEXTURE_ADDRESS_CLAMP,D3D11_TEXTURE_ADDRESS_CLAMP,0,1,D3D11_COMPARISON_NEVER,{},0,D3D11_FLOAT32_MAX}; dev->CreateSamplerState(&s,&smp); }
    std::mt19937 rng(7); std::vector<uint32_t> px((size_t)W*H); for(auto& p:px) p=rng(); noise=Make(px.data()); if(strcmp(argv[5],"-")) { auto f=File(argv[5]); in=Make(f.data()); } else in=noise; out=Make(nullptr);
    std::vector<float> c((size_t)slots*4); struct Range { int at; float lo,hi; }; std::vector<Range> ranges; for(int k=8;k<argc;k++) { int at; float a,z; if(sscanf(argv[k],"%d=%f",&at,&a)==2) c[at]=a; else if(sscanf(argv[k],"%d~%f~%f",&at,&a,&z)==3) ranges.push_back({at,a,z}); }
    const auto compare=[&](const Tex& t,const char* what) { ctx->UpdateSubresource(cb,0,nullptr,c.data(),0,0); Draw(ps[0],t); const auto a=Read(out); Draw(ps[0],t); const auto a2=Read(out); Draw(ps[1],t); const auto g=Read(out); size_t bad=0,self=0; int most=0; for(size_t q=0;q<g.size();q+=4) { int d=0; for(int z=0;z<4;z++) d=std::max(d,abs(g[q+z]-a[q+z])); bad+=d>0; most=std::max(most,d); self+=memcmp(&a[q],&a2[q],4)!=0; } if(bad || self || what) printf("  %s 다른 픽셀 %zu (최대 %d), 원본끼리 %zu\n",what?what:"임의",bad,most,self); return bad; };
    // 드라이버가 자주 쓰는 셰이더를 다시 다듬는 동안(반올림이 바뀔 수 있다)에도 견주려고 재기와 대조를 섞는다
    std::vector<double> t[2]; ctx->UpdateSubresource(cb,0,nullptr,c.data(),0,0); for(int k=0;k<14;k++) { for(int i=0;i<2;i++) { const int z=k&1?1-i:i; t[z].push_back(Time(ps[z],12)); } chain->Present(0,0); } for(auto& v:t) std::sort(v.begin(),v.end());
    printf("원본 %.3fms 고친 %.3fms (%.1f%%)\n",t[0][7],t[1][7],t[1][7]/t[0][7]*100-100); compare(in,"그림"); compare(noise,"잡음 그림");
    size_t bad=0; int n=0; std::uniform_real_distribution<float> u(0,1); const auto keep=c; for(;n<fuzz;n++) { c=keep; for(auto& r:ranges) { const float x=u(rng); c[r.at]=x<0.15f?r.lo:x>0.9f?r.hi:r.lo+(r.hi-r.lo)*u(rng); } bad+=compare(n&1?noise:in,nullptr); if(n%8==0) chain->Present(0,0); } printf("임의 설정 %d판, 다른 픽셀 합 %zu\n",n,bad); return bad!=0;
}
