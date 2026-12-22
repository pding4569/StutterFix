// 움직임 흐림(UnityStandardAssets CameraMotionBlur, Reconstruction)의 단계별 GPU 비용과, 군더더기 읽기를 뺀 셰이더의 결과 비교.
// 원본 바이트코드는 이 PC 에서 뽑은 파일(저장소에 없음). blurcheck <폴더> [너비] [높이]
#define NOMINMAX
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include "../../native/sfnative/blurlean_shader_bytes.h"
#include <cstdio>
#include <cfloat>
#include <cstring>
#include <string>
#include <vector>
#include <random>
#include <algorithm>
#include <cmath>
#pragma comment(lib,"d3d11.lib")
#pragma comment(lib,"d3dcompiler.lib")
static ID3D11Device* dev; static ID3D11DeviceContext* ctx;
struct Tex { ID3D11Texture2D* t=nullptr; ID3D11ShaderResourceView* s=nullptr; ID3D11RenderTargetView* r=nullptr; UINT w=0,h=0; };
static Tex Make(UINT w,UINT h,DXGI_FORMAT f,const void* data,UINT pitch)
{
    Tex x; x.w=w; x.h=h; D3D11_TEXTURE2D_DESC d={w,h,1,1,f,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET,0,0}; D3D11_SUBRESOURCE_DATA i={data,pitch,0};
    if(FAILED(dev->CreateTexture2D(&d,data?&i:nullptr,&x.t)) || FAILED(dev->CreateShaderResourceView(x.t,nullptr,&x.s)) || FAILED(dev->CreateRenderTargetView(x.t,nullptr,&x.r))) { printf("tex fail\n"); exit(1); }
    return x;
}
static std::vector<uint8_t> Read(const Tex& x,UINT bytes)
{
    D3D11_TEXTURE2D_DESC d; x.t->GetDesc(&d); d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; ID3D11Texture2D* s; dev->CreateTexture2D(&d,nullptr,&s); ctx->CopyResource(s,x.t); D3D11_MAPPED_SUBRESOURCE m; ctx->Map(s,0,D3D11_MAP_READ,0,&m);
    std::vector<uint8_t> v(static_cast<size_t>(d.Width)*d.Height*bytes); for(UINT y=0;y<d.Height;y++) memcpy(v.data()+static_cast<size_t>(y)*d.Width*bytes,static_cast<uint8_t*>(m.pData)+static_cast<size_t>(y)*m.RowPitch,d.Width*bytes);
    ctx->Unmap(s,0); s->Release(); return v;
}
static ID3DBlob* Compile(const std::string& src,const char* target) { ID3DBlob *b=nullptr,*e=nullptr; if(FAILED(D3DCompile(src.data(),src.size(),nullptr,nullptr,nullptr,"main",target,D3DCOMPILE_OPTIMIZATION_LEVEL3|D3DCOMPILE_IEEE_STRICTNESS,0,&b,&e))) { printf("compile: %s\n",e?static_cast<char*>(e->GetBufferPointer()):"?"); exit(1); } return b; }
static std::vector<uint8_t> File(const std::string& p) { std::vector<uint8_t> v; FILE* f=nullptr; if(fopen_s(&f,p.c_str(),"rb") || !f) { printf("없음 %s\n",p.c_str()); exit(1); } fseek(f,0,SEEK_END); v.resize(static_cast<size_t>(ftell(f))); fseek(f,0,SEEK_SET); if(fread(v.data(),1,v.size(),f)!=v.size()) v.clear(); fclose(f); return v; }
static ID3D11PixelShader* Ps(const std::vector<uint8_t>& b) { ID3D11PixelShader* p=nullptr; if(FAILED(dev->CreatePixelShader(b.data(),b.size(),nullptr,&p))) { printf("ps fail\n"); exit(1); } return p; }
static ID3D11PixelShader* Hlsl(const std::string& s) { auto b=Compile(s,"ps_4_0"); ID3D11PixelShader* p=nullptr; if(FAILED(dev->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&p))) { printf("ps fail\n"); exit(1); } b->Release(); return p; }
static ID3D11Buffer* Cb(const std::vector<float>& v) { D3D11_BUFFER_DESC d={static_cast<UINT>(v.size()*4),D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; D3D11_SUBRESOURCE_DATA i={v.data(),0,0}; ID3D11Buffer* b=nullptr; dev->CreateBuffer(&d,&i,&b); return b; }
static ID3D11VertexShader* vs;
struct Pass { ID3D11PixelShader* ps; std::vector<ID3D11ShaderResourceView*> srv; std::vector<ID3D11SamplerState*> smp; ID3D11Buffer *cb0,*cb1; const Tex* to; };
static void Draw(const Pass& p)
{
    ID3D11ShaderResourceView* none[8]={}; ctx->PSSetShaderResources(0,8,none); D3D11_VIEWPORT v={0,0,static_cast<float>(p.to->w),static_cast<float>(p.to->h),0,1}; ctx->OMSetRenderTargets(1,&p.to->r,nullptr); ctx->RSSetViewports(1,&v);
    ID3D11Buffer* c[2]={p.cb0,p.cb1}; ctx->PSSetConstantBuffers(0,2,c); ctx->PSSetShaderResources(0,static_cast<UINT>(p.srv.size()),p.srv.data()); ctx->PSSetSamplers(0,static_cast<UINT>(p.smp.size()),p.smp.data());
    ctx->PSSetShader(p.ps,nullptr,0); ctx->VSSetShader(vs,nullptr,0); ctx->IASetInputLayout(nullptr); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP); ctx->Draw(4,0);
}
// 같은 그리기 n 번의 GPU 시간(ms, 한 번 몫)
static double Time(const Pass& p,int n)
{
    D3D11_QUERY_DESC qd={D3D11_QUERY_TIMESTAMP_DISJOINT,0},qt={D3D11_QUERY_TIMESTAMP,0}; ID3D11Query *d,*a,*b; dev->CreateQuery(&qd,&d); dev->CreateQuery(&qt,&a); dev->CreateQuery(&qt,&b);
    ctx->Begin(d); Draw(p); ctx->End(a); for(int i=0;i<n;i++) Draw(p); ctx->End(b); ctx->End(d); ctx->Flush();
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT j={}; UINT64 x=0,y=0; while(ctx->GetData(d,&j,sizeof(j),0)!=S_OK) Sleep(0); while(ctx->GetData(a,&x,8,0)!=S_OK) Sleep(0); while(ctx->GetData(b,&y,8,0)!=S_OK) Sleep(0);
    d->Release(); a->Release(); b->Release(); return j.Disjoint?-1:static_cast<double>(y-x)*1000/static_cast<double>(j.Frequency)/n;
}
// 재구성 단계의 변형: native/sfnative/blurlean.hlsl 을 그대로 읽어 매크로만 바꾼다
static std::string source, variants; static IDXGISwapChain* chain; static std::string Recon(int depth,int speed,const char* loop) { return std::string("#define DEPTH ")+(depth?"1":"0")+"\n#define SPEED "+(speed?"1":"0")+"\n#define LOOP "+loop+"\n"+source; }
// 게임에서 저장한 입력(-t0..-t4, 상수, 샘플러)으로 원본과 변형을 다시 그려 게임이 낸 그림과 견준다
static int Replay(const std::string& at,const std::string& dir)
{
    auto raw=[&](const std::string& n,uint32_t h[4]) { auto v=File(at+n+".bin"); memcpy(h,v.data(),16); return std::vector<uint8_t>(v.begin()+16,v.end()); };
    auto text=File(at+"-info.txt"); std::string s(text.begin(),text.end()); std::vector<ID3D11ShaderResourceView*> srv; std::vector<ID3D11SamplerState*> smp; std::vector<uint32_t> cb[2]={std::vector<uint32_t>(88),std::vector<uint32_t>(88)}; UINT W=0,H=0;
    for(size_t p0=0;p0<s.size();)
    {
        size_t e=s.find('\n',p0); if(e==std::string::npos) e=s.size(); std::string l=s.substr(p0,e-p0); p0=e+1; int i,f,dim,mip,lv,si,fl,au,av; float bias,lo,hi; UINT an; unsigned j,x,y,z,w;
        if(sscanf_s(l.c_str(),"t%d format %d dim %d mip %d+%d | s%d filter %d addr %d %d bias %f lod %f..%f aniso %u",&i,&f,&dim,&mip,&lv,&si,&fl,&au,&av,&bias,&lo,&hi,&an)>=9)
        {
            uint32_t h[4]; auto v=raw("-t"+std::to_string(i),h); D3D11_TEXTURE2D_DESC d={h[0],h[1],1,1,static_cast<DXGI_FORMAT>(h[2]),{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE,0,0}; if(f==46 || f==41 || f==21 || f==55) d.BindFlags|=0; D3D11_SUBRESOURCE_DATA q={v.data(),h[3],0}; ID3D11Texture2D* t=nullptr; ID3D11ShaderResourceView* r=nullptr;
            D3D11_SHADER_RESOURCE_VIEW_DESC sd={}; sd.Format=static_cast<DXGI_FORMAT>(f); sd.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels=1; if(FAILED(dev->CreateTexture2D(&d,&q,&t)) || FAILED(dev->CreateShaderResourceView(t,&sd,&r))) { printf("t%d 만들기 실패 (형식 %u/%d)\n",i,h[2],f); return 1; } srv.push_back(r); if(i==1) { W=h[0]; H=h[1]; }
            D3D11_SAMPLER_DESC k={static_cast<D3D11_FILTER>(fl),static_cast<D3D11_TEXTURE_ADDRESS_MODE>(au),static_cast<D3D11_TEXTURE_ADDRESS_MODE>(av),D3D11_TEXTURE_ADDRESS_CLAMP,bias,std::max(1u,std::min(16u,an)),D3D11_COMPARISON_NEVER,{},-FLT_MAX,FLT_MAX}; ID3D11SamplerState* c=nullptr; dev->CreateSamplerState(&k,&c); smp.push_back(c);
            size_t kinds=0; if(i==3) { for(size_t y0=0;y0<h[1];y0++) for(size_t x0=0;x0+4<=static_cast<size_t>(h[0])*4;x0+=4) if(memcmp(&v[y0*h[3]+x0],v.data(),4)) kinds++; uint32_t first; memcpy(&first,v.data(),4); printf("깊이 그림 첫 값 %08x, 다른 칸 %zu\n",first,kinds); }
        }
        else if(sscanf_s(l.c_str(),"cb%d %u %x %x %x %x",&i,&j,&x,&y,&z,&w)==6 && j<22) { cb[i][j*4]=x; cb[i][j*4+1]=y; cb[i][j*4+2]=z; cb[i][j*4+3]=w; }
        else printf("%s\n",l.c_str());
    }
    auto F=[&](int c,int i,int k) { float f; memcpy(&f,&cb[c][i*4+k],4); return f; }; printf("흔들기 %g 속도배 %g 최대 %g 부드러운 깊이 %g | 깊이 상수 %g %g | 칸 크기 y %g\n",F(0,18,0),F(0,18,1),F(0,18,3),F(0,21,0),F(1,7,0),F(1,7,1),F(0,3,1));
    auto C=[&](std::vector<uint32_t>& v) { std::vector<float> f(88); memcpy(f.data(),v.data(),352); return Cb(f); }; ID3D11Buffer *c0=C(cb[0]),*c1=C(cb[1]); uint32_t h[4]; auto rows=[&](std::vector<uint8_t> v) { std::vector<uint8_t> o(static_cast<size_t>(W)*H*4); for(UINT y=0;y<H;y++) memcpy(&o[static_cast<size_t>(y)*W*4],&v[static_cast<size_t>(y)*h[3]],W*4); return o; }; auto game=rows(raw("-game",h)), lean=rows(raw("-lean",h)); Tex out=Make(W,H,DXGI_FORMAT_R8G8B8A8_UNORM,nullptr,0);
    auto count=[&](const std::vector<uint8_t>& a,const std::vector<uint8_t>& b0) { size_t n=0,first=0; for(size_t i=0;i<a.size();i+=4) if(memcmp(&a[i],&b0[i],4)) { if(!n) first=i/4; n++; } char t[200]; if(n) sprintf_s(t,"%zu개 (첫 자리 %zu,%zu: %02x%02x%02x%02x / %02x%02x%02x%02x)",n,first%W,first/W,a[first*4],a[first*4+1],a[first*4+2],a[first*4+3],b0[first*4],b0[first*4+1],b0[first*4+2],b0[first*4+3]); else strcpy_s(t,"0개"); return std::string(t); };
    // 꼭짓점 방식: 두 셰이더가 정말 같은 셈이면 UV 의 아래 비트가 어떻든 결과가 같아야 한다. 게임의 배치를 모르므로 여러 가지로 확인한다
    if(const char* e=getenv("BLUR_VARIANTS")) variants=e;
    const char* kinds[]={"o.uv=float2(i&1,i>>1);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);",   // 띠
        "o.uv=float2(i>>1,i&1);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);",                      // 대각선 반대
        "o.uv=float2(i==1?2:0,i==2?2:0);if(i==3)o.uv=0;o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);",   // 큰 삼각형 하나
        "o.uv=float2(i&1,i>>1);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1)*3;",                    // w=3 (원근 나눗셈)
        "o.uv=float2(i&1,i>>1);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1)*0.7;",
        "o.uv=float2(i&1,1-(i>>1));o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);"};                 // 위아래 순서 반대
    for(int kind=0;kind<6;kind++)
    {
        auto vb=Compile(std::string("struct O{float4 p:SV_POSITION;float2 uv:TEXCOORD0;};O main(uint i:SV_VertexID){O o;")+kinds[kind]+"return o;}","vs_4_0"); dev->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),nullptr,&vs);
        auto go=[&](ID3D11PixelShader* q) { ID3D11RasterizerState* rs; D3D11_RASTERIZER_DESC rd={D3D11_FILL_SOLID,D3D11_CULL_NONE,0,0,0,0,1,0,0,0}; dev->CreateRasterizerState(&rd,&rs); ctx->RSSetState(rs); rs->Release(); Draw(Pass{q,srv,smp,c0,c1,&out}); return Read(out,4); };
        auto a=go(Ps(File(dir+"CameraMotionBlur-4.ps"))), f=go(Hlsl(Recon(1,1,"loop"))), n=go(Hlsl(Recon(0,1,"loop"))), u=go(Ps(std::vector<uint8_t>(blur_lean,blur_lean+sizeof(blur_lean))));
        printf("꼭짓점 %d | 원본 바이트코드 대 게임 그림 %s\n    대 게임 안 줄인 것 %s\n    다시 쓴 것(깊이 읽음) %s\n    깊이 뺌 %s\n    넣을 바이트 %s\n",kind,count(a,game).c_str(),count(a,lean).c_str(),count(a,f).c_str(),count(a,n).c_str(),count(a,u).c_str());
        for(size_t s0=0;s0<variants.size();) { size_t e=variants.find(';',s0); if(e==std::string::npos) e=variants.size(); auto name=variants.substr(s0,e-s0); s0=e+1; auto t=File(name); auto g=go(Hlsl(std::string(t.begin(),t.end()))); printf("    %s %s\n",name.substr(name.find_last_of('/')+1).c_str(),count(a,g).c_str()); }
    }
    if(getenv("BLUR_PRESENT"))
    {
        HWND w=CreateWindowA("STATIC","blurcheck",WS_POPUP|WS_VISIBLE,0,0,64,64,nullptr,nullptr,nullptr,nullptr); IDXGIDevice* dd; IDXGIAdapter* ad; IDXGIFactory* fa; dev->QueryInterface(IID_PPV_ARGS(&dd)); dd->GetAdapter(&ad); ad->GetParent(IID_PPV_ARGS(&fa));
        DXGI_SWAP_CHAIN_DESC sd={{64,64,{0,0},DXGI_FORMAT_R8G8B8A8_UNORM},{1,0},DXGI_USAGE_RENDER_TARGET_OUTPUT,2,w,TRUE,DXGI_SWAP_EFFECT_DISCARD,0}; if(FAILED(fa->CreateSwapChain(dev,&sd,&chain))) printf("스왑체인 실패\n");
    }
    // 드라이버가 자주 쓰는 셰이더를 다시 번역해 결과가 바뀌는지: 같은 그리기를 여러 초 되풀이하며 처음 원본 그림과 견준다(게임과 같은 큰 삼각형)
    {
        auto vb=Compile(std::string("struct O{float4 p:SV_POSITION;float2 uv:TEXCOORD0;};O main(uint i:SV_VertexID){O o;")+kinds[2]+"return o;}","vs_4_0"); dev->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),nullptr,&vs);
        std::vector<std::pair<std::string,ID3D11PixelShader*>> all={{"원본",Ps(File(dir+"CameraMotionBlur-4.ps"))},{"넣을 바이트(풀어 씀)",Ps(std::vector<uint8_t>(blur_lean,blur_lean+sizeof(blur_lean)))},{"깊이 뺌(반복문)",Hlsl(Recon(0,1,"loop"))}};
        for(size_t s0=0;s0<variants.size();) { size_t e=variants.find(';',s0); if(e==std::string::npos) e=variants.size(); auto name=variants.substr(s0,e-s0); s0=e+1; auto t=File(name); all.push_back({name.substr(name.find_last_of('/')+1),Hlsl(std::string(t.begin(),t.end()))}); }
        auto bad=[](const std::vector<uint8_t>& a,const std::vector<uint8_t>& c) { size_t n=0; for(size_t i=0;i<a.size();i+=4) if(memcmp(&a[i],&c[i],4)) n++; return n; };
        for(auto& [name,ps]:all) { std::string line; int done=0; for(int to:{1,1000,5000}) { while(done<to) { Draw(Pass{ps,srv,smp,c0,c1,&out}); if(chain) { done++; chain->Present(0,0); } else if(++done%50==0) { ctx->Flush(); Sleep(15); } } auto g=Read(out,4); line+=" | "+std::to_string(to)+"번째: 게임 원본과 "+std::to_string(bad(game,g))+"개, 게임 안 줄인 것과 "+std::to_string(bad(lean,g))+"개"; } printf("되풀이 %s:%s\n",name.c_str(),line.c_str()); }
    }
    printf("게임 안: 원본 대 줄인 것 %s\n",count(game,lean).c_str()); return 0;
}
int main(int argc,char** argv)
{
    setvbuf(stdout,nullptr,_IONBF,0); const std::string dir=argc>1?argv[1]:"E:/StutterFixWork/shaderlab/blur/"; const UINT W=argc>2?atoi(argv[2]):2560,H=argc>3?atoi(argv[3]):1440;
    D3D_FEATURE_LEVEL fl=getenv("BLUR_FL111")?D3D_FEATURE_LEVEL_11_1:D3D_FEATURE_LEVEL_11_0; if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&fl,1,D3D11_SDK_VERSION,&dev,nullptr,&ctx))) { printf("device\n"); return 1; }
    auto vb=Compile("struct O{float4 p:SV_POSITION;float2 uv:TEXCOORD0;};O main(uint i:SV_VertexID){O o;o.uv=float2(i&1,i>>1);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);return o;}","vs_4_0"); dev->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),nullptr,&vs);
    { auto f=File("E:/StutterFixWork/wt-v14prod/native/sfnative/blurlean.hlsl"); source.assign(f.begin(),f.end()); } if(argc>2 && !strcmp(argv[1],"replay")) return Replay(argv[2],"E:/StutterFixWork/shaderlab/blur/");
    auto smp=[&](D3D11_FILTER f,D3D11_TEXTURE_ADDRESS_MODE m) { D3D11_SAMPLER_DESC d={f,m,m,m,0,1,D3D11_COMPARISON_NEVER,{},0,D3D11_FLOAT32_MAX}; ID3D11SamplerState* s; dev->CreateSamplerState(&d,&s); return s; };
    ID3D11SamplerState *point=smp(D3D11_FILTER_MIN_MAG_MIP_POINT,D3D11_TEXTURE_ADDRESS_CLAMP), *smooth=smp(D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT,D3D11_TEXTURE_ADDRESS_CLAMP), *wrap=smp(D3D11_FILTER_MIN_MAG_MIP_POINT,D3D11_TEXTURE_ADDRESS_WRAP);
    std::mt19937 rng(7); std::vector<uint32_t> px(static_cast<size_t>(W)*H);
    for(UINT y=0;y<H;y++) for(UINT x=0;x<W;x++) { uint32_t r=rng(); int g=static_cast<int>(127+90*sin(x*0.013)*cos(y*0.017)+((x/40+y/40)&1)*30); px[static_cast<size_t>(y)*W+x]=0xff000000u|(g<<16)|(std::min(255,g+static_cast<int>(r&7))<<8)|((x*7+y*3)&255); }
    std::vector<uint32_t> nz(64*64); for(auto& n:nz) { uint32_t r=rng()&255; n=0xff000000u|r<<16|r<<8|r; } std::vector<float> zero(static_cast<size_t>(W)*H,0.f);
    Tex src=Make(W,H,DXGI_FORMAT_R8G8B8A8_UNORM,px.data(),W*4), depth=Make(W,H,DXGI_FORMAT_R32_FLOAT,zero.data(),W*4), noise=Make(64,64,DXGI_FORMAT_R8G8B8A8_UNORM,nz.data(),256), vel=Make(W,H,DXGI_FORMAT_R16G16_FLOAT,nullptr,0);
    const UINT r=8, tw=(W+r-1)/r, th=(H+r-1)/r; const float R=static_cast<float>(W/tw); Tex tile=Make(tw,th,DXGI_FORMAT_R16G16_FLOAT,nullptr,0), nb=Make(tw,th,DXGI_FORMAT_R16G16_FLOAT,nullptr,0), out=Make(W,H,DXGI_FORMAT_R8G8B8A8_UNORM,nullptr,0);
    ID3D11PixelShader *p0=Ps(File(dir+"CameraMotionBlur-0.ps")), *p2=Ps(File(dir+"CameraMotionBlur-2.ps")), *p3=Ps(File(dir+"CameraMotionBlur-3.ps")), *p4=Ps(File(dir+"CameraMotionBlur-4.ps"));
    ID3D11PixelShader *full=Hlsl(Recon(1,1,"loop")), *nod=Hlsl(Recon(0,1,"loop")), *nodu=Ps(std::vector<uint8_t>(blur_lean,blur_lean+sizeof(blur_lean))), *none=Hlsl(Recon(0,0,"unroll")), *copy=Hlsl("Texture2D t:register(t1);SamplerState s:register(s0);float4 main(float4 p:SV_POSITION,float2 uv:TEXCOORD0):SV_Target{return t.SampleLevel(s,uv,0);}");
    struct Move { const char* name; float zoom,rot,dx,dy; } moves[]={{"옆으로",1,0,0.004f,0.002f},{"확대",1.004f,0,0.001f,0},{"회전",1,0.004f,0.001f,0.001f},{"거의 멈춤",1,0,1e-5f,0},{"멈춤",1,0,0,0}};
    for(auto& m:moves)
    {
        // 지금 화면 좌표(-1..1) -> 지난 화면 좌표. 직교 카메라라 깊이와 무관
        std::vector<float> a(22*4,0.f), z(8*4,0.f); auto V=[&](std::vector<float>& c,int i,float x,float y,float zz,float w) { c[i*4]=x; c[i*4+1]=y; c[i*4+2]=zz; c[i*4+3]=w; };
        const float cs=cosf(m.rot)*m.zoom, sn=sinf(m.rot)*m.zoom, as=static_cast<float>(W)/H;
        V(a,3,1.f/W,1.f/H,static_cast<float>(W),static_cast<float>(H)); V(a,14,cs,sn*as,0,0); V(a,15,-sn/as,cs,0,0); V(a,16,0,0,1,0); V(a,17,m.dx,m.dy,0,1); V(a,18,0.05f,0.375f,1,R); V(a,21,0.005f,0,0,0);
        V(z,7,-1+1000/0.3f,1,0,0); ID3D11Buffer *c0=Cb(a), *c1=Cb(z);
        auto tb=[&](UINT w,UINT h) { std::vector<float> t(16,0.f); t[8]=R; t[12]=1.f/w; t[13]=1.f/h; t[14]=static_cast<float>(w); t[15]=static_cast<float>(h); return Cb(t); }; ID3D11Buffer *ct=tb(W,H), *cn=tb(tw,th);
        Pass P0={p0,{depth.s},{point},c0,c1,&vel}, P2={p2,{vel.s},{point},ct,c1,&tile}, P3={p3,{tile.s},{point},cn,c1,&nb}; std::vector<ID3D11ShaderResourceView*> sr={nb.s,src.s,vel.s,depth.s,noise.s}; std::vector<ID3D11SamplerState*> sm={smooth,point,point,point,wrap};
        auto P=[&](ID3D11PixelShader* s) { return Pass{s,sr,sm,c0,c1,&out}; }; Draw(P0); Draw(P2); Draw(P3); Draw(P(p4)); auto want=Read(out,4);
        auto diff=[&](ID3D11PixelShader* s) { Draw(P(s)); auto g=Read(out,4); size_t n=0; int most=0; for(size_t i=0;i<g.size();i+=4) { int d=0; for(int k=0;k<4;k++) d=std::max(d,abs(g[i+k]-want[i+k])); if(d) n++; most=std::max(most,d); } char b[64]; sprintf_s(b,"%zu개 최대 %d",n,most); return std::string(b); };
        std::vector<uint8_t> v=Read(vel,4); size_t kinds=0; uint32_t first; memcpy(&first,v.data(),4); for(size_t i=0;i<v.size();i+=4) { uint32_t q; memcpy(&q,v.data()+i,4); if(q!=first) kinds++; }
        const Pass all[]={P0,P2,P3,P(p4),P(full),P(nod),P(none),P(copy),P(nodu)}; double best[9]; std::vector<double> s[9];
        for(int round=0;round<5;round++) for(int k=0;k<9;k++) { int i=round&1?8-k:k; s[i].push_back(Time(all[i],i==2?40:20)); } for(int i=0;i<9;i++) { std::sort(s[i].begin(),s[i].end()); best[i]=s[i][2]; }
        Draw(P0); Draw(P2); Draw(P3);
        printf("%s: 속도 %.3f 타일 %.3f 이웃 %.3f 재구성 %.3f = %.3fms | 첫 자리와 다른 속도 %.2f%%\n",m.name,best[0],best[1],best[2],best[3],best[0]+best[1]+best[2]+best[3],100.0*kinds/(v.size()/4));
        printf("    다시 쓴 것 %.3f(다름 %s) 깊이 뺌 %.3f(다름 %s) 넣을 바이트 %.3f(다름 %s) 속도도 뺌 %.3f(다름 %s) 복사 %.3f(다름 %s)\n",best[4],diff(full).c_str(),best[5],diff(nod).c_str(),best[8],diff(nodu).c_str(),best[6],diff(none).c_str(),best[7],diff(copy).c_str());
    }
    return 0;
}
