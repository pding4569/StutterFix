// CameraFilterPack_AAA_SuperComputer 원본 기계어(이 PC 에서 뽑은 파일, 저장소에 없음)와 native/sfnative/superlean.hlsl 의 결과·GPU 시간 비교.
// supercheck <원본.ps> [너비 높이]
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
// 네이티브에 넣을 바이트. 다르면 파일을 다시 쓴다
static void Header(ID3DBlob* b,const char* name,const char* mode) { ID3DBlob* t=nullptr; D3DStripShader(b->GetBufferPointer(),b->GetBufferSize(),D3DCOMPILER_STRIP_REFLECTION_DATA|D3DCOMPILER_STRIP_DEBUG_INFO,&t); FILE* f=fopen("native/sfnative/superlean_shader_bytes.h",mode); if(!f) return; if(*mode=='w') fprintf(f,"// tools/supercheck 가 superlean.hlsl 에서 만든다\n"); fprintf(f,"static const unsigned char %s[]={",name); auto p=(const uint8_t*)t->GetBufferPointer(); for(size_t i=0;i<t->GetBufferSize();i++) fprintf(f,"%s%u",i?",":"",p[i]); fprintf(f,"};\n"); fclose(f); }
struct Tex { ID3D11Texture2D* t; ID3D11ShaderResourceView* s; ID3D11RenderTargetView* r; };
static UINT W=2560,H=1600;
static Tex Make(const void* data) { Tex x={}; D3D11_TEXTURE2D_DESC d={W,H,1,1,DXGI_FORMAT_R8G8B8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_RENDER_TARGET,0,0}; D3D11_SUBRESOURCE_DATA i={data,W*4,0}; Need(dev->CreateTexture2D(&d,data?&i:nullptr,&x.t),"tex"); dev->CreateShaderResourceView(x.t,nullptr,&x.s); dev->CreateRenderTargetView(x.t,nullptr,&x.r); return x; }
static std::vector<uint8_t> Read(const Tex& x) { D3D11_TEXTURE2D_DESC d; x.t->GetDesc(&d); d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; ID3D11Texture2D* s; Need(dev->CreateTexture2D(&d,nullptr,&s),"staging"); ctx->CopyResource(s,x.t); D3D11_MAPPED_SUBRESOURCE m; Need(ctx->Map(s,0,D3D11_MAP_READ,0,&m),"map"); std::vector<uint8_t> v((size_t)W*H*4); for(UINT y=0;y<H;y++) memcpy(&v[(size_t)y*W*4],(uint8_t*)m.pData+(size_t)y*m.RowPitch,(size_t)W*4); ctx->Unmap(s,0); s->Release(); return v; }
static ID3D11Buffer *cb, *tab, *tabCb; static ID3D11ShaderResourceView* tabS; static ID3D11UnorderedAccessView* tabU; static ID3D11ComputeShader* cs; static ID3D11SamplerState* smp; static Tex in, out;
struct Way { const char* name; ID3D11PixelShader* ps; int kind; };   // kind: -1 원본, 0 버퍼 표, 1 상수 버퍼 표
static void Draw(const Way& w)
{
    if(w.kind>=0)
    {
        ID3D11UnorderedAccessView* nu=nullptr; ID3D11ShaderResourceView* ns=nullptr; ctx->PSSetShaderResources(1,1,&ns); ctx->CSSetShader(cs,nullptr,0); ctx->CSSetConstantBuffers(0,1,&cb); ctx->CSSetUnorderedAccessViews(0,1,&tabU,nullptr); ctx->Dispatch(10,1,1); ctx->CSSetUnorderedAccessViews(0,1,&nu,nullptr);
        if(w.kind==1) { ctx->CopyResource(tabCb,tab); ctx->PSSetConstantBuffers(1,1,&tabCb); } else ctx->PSSetShaderResources(1,1,&tabS);
    }
    D3D11_VIEWPORT v={0,0,(float)W,(float)H,0,1}; ctx->RSSetViewports(1,&v); ctx->OMSetRenderTargets(1,&out.r,nullptr); ctx->PSSetConstantBuffers(0,1,&cb); ctx->PSSetShaderResources(0,1,&in.s); ctx->PSSetSamplers(0,1,&smp); ctx->PSSetShader(w.ps,nullptr,0); ctx->VSSetShader(vs,nullptr,0); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); ctx->Draw(3,0);
}
static double Time(const Way& w,int n)
{
    D3D11_QUERY_DESC qd={D3D11_QUERY_TIMESTAMP_DISJOINT,0},qt={D3D11_QUERY_TIMESTAMP,0}; ID3D11Query *d,*a,*b; dev->CreateQuery(&qd,&d); dev->CreateQuery(&qt,&a); dev->CreateQuery(&qt,&b);
    ctx->Begin(d); Draw(w); ctx->End(a); for(int i=0;i<n;i++) Draw(w); ctx->End(b); ctx->End(d); ctx->Flush(); D3D11_QUERY_DATA_TIMESTAMP_DISJOINT j={}; UINT64 x=0,y=0;
    while(ctx->GetData(d,&j,sizeof(j),0)!=S_OK) Sleep(0); while(ctx->GetData(a,&x,8,0)!=S_OK) Sleep(0); while(ctx->GetData(b,&y,8,0)!=S_OK) Sleep(0); d->Release(); a->Release(); b->Release(); return j.Disjoint?-1:(double)(y-x)*1000/(double)j.Frequency/n;
}
int main(int argc,char** argv)
{
    SetConsoleOutputCP(65001); setvbuf(stdout,nullptr,_IONBF,0); if(argc<2) return 1; if(argc>3) { W=atoi(argv[2]); H=atoi(argv[3]); }
    WNDCLASSA wc={}; wc.lpfnWndProc=DefWindowProcA; wc.lpszClassName="supercheck"; RegisterClassA(&wc); HWND win=CreateWindowA("supercheck","",WS_POPUP,0,0,64,64,nullptr,nullptr,nullptr,nullptr);
    DXGI_SWAP_CHAIN_DESC sd={}; sd.BufferCount=2; sd.BufferDesc.Format=DXGI_FORMAT_R8G8B8A8_UNORM; sd.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT; sd.OutputWindow=win; sd.SampleDesc.Count=1; sd.Windowed=TRUE; D3D_FEATURE_LEVEL fl=D3D_FEATURE_LEVEL_11_1;
    Need(D3D11CreateDeviceAndSwapChain(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&fl,1,D3D11_SDK_VERSION,&sd,&chain,&dev,nullptr,&ctx),"device");
    auto vb=Compile("struct O{float2 uv:TEXCOORD0;float4 p:SV_POSITION;};O main(uint i:SV_VertexID){O o;o.uv=float2((i<<1)&2,i&2);o.p=float4(o.uv.x*2-1,1-o.uv.y*2,0,1);return o;}","vs_4_0"); dev->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),nullptr,&vs);
    const auto src=File("native/sfnative/superlean.hlsl"), org=File(argv[1]); ID3D11PixelShader* ps0; Need(dev->CreatePixelShader(org.data(),org.size(),nullptr,&ps0),"원본"); std::vector<Way> ways={{"원본",ps0,-1}};
    const char* names[]={"버퍼 표","버퍼 표+자르기","상수 표","상수 표+자르기","표 없음"}; for(int k=getenv("SUPER_ALL")?0:2;k<5;k++) { auto b=Compile("#define KIND "+std::to_string(k/2)+"\n#define CUT "+std::to_string(k&1)+"\n"+src,"ps_4_0"); if(k==3) Header(b,"super_lean","wb"); if(getenv("SUPER_ASM") && k==atoi(getenv("SUPER_ASM"))) { ID3DBlob* t; D3DDisassemble(b->GetBufferPointer(),b->GetBufferSize(),0,nullptr,&t); FILE* f=fopen("E:/StutterFixWork/supercheck/lean.asm","wb"); fwrite(t->GetBufferPointer(),1,t->GetBufferSize(),f); fclose(f); } ID3D11PixelShader* p; Need(dev->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&p),"ps"); ways.push_back({names[k],p,k==4?-1:k/2}); }
    { auto b=Compile("#define TABLE_CS\n"+src,"cs_5_0"); Header(b,"super_table","ab"); Need(dev->CreateComputeShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&cs),"cs"); }
    { D3D11_BUFFER_DESC d={610*16,D3D11_USAGE_DEFAULT,D3D11_BIND_UNORDERED_ACCESS|D3D11_BIND_SHADER_RESOURCE,0,0,0}; Need(dev->CreateBuffer(&d,nullptr,&tab),"표"); d.BindFlags=D3D11_BIND_CONSTANT_BUFFER; Need(dev->CreateBuffer(&d,nullptr,&tabCb),"상수 표");
      D3D11_SHADER_RESOURCE_VIEW_DESC s={}; s.Format=DXGI_FORMAT_R32G32B32A32_FLOAT; s.ViewDimension=D3D11_SRV_DIMENSION_BUFFER; s.Buffer.NumElements=610; Need(dev->CreateShaderResourceView(tab,&s,&tabS),"srv"); D3D11_UNORDERED_ACCESS_VIEW_DESC u={}; u.Format=DXGI_FORMAT_R32G32B32A32_FLOAT; u.ViewDimension=D3D11_UAV_DIMENSION_BUFFER; u.Buffer.NumElements=610; Need(dev->CreateUnorderedAccessView(tab,&u,&tabU),"uav"); }
    { D3D11_BUFFER_DESC d={160,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; dev->CreateBuffer(&d,nullptr,&cb); D3D11_SAMPLER_DESC s={D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT,D3D11_TEXTURE_ADDRESS_CLAMP,D3D11_TEXTURE_ADDRESS_CLAMP,D3D11_TEXTURE_ADDRESS_CLAMP,0,1,D3D11_COMPARISON_NEVER,{},0,D3D11_FLOAT32_MAX}; dev->CreateSamplerState(&s,&smp); }
    std::mt19937 rng(7); std::vector<uint32_t> px((size_t)W*H); for(UINT y=0;y<H;y++) for(UINT x=0;x<W;x++) { uint32_t r=rng(); int g=(int)(127+90*sin(x*0.013)*cos(y*0.017)); px[(size_t)y*W+x]=(x/64+y/64)&1?r|0xff000000u:0xff000000u|(uint32_t)(g<<16|g<<8|g); } in=Make(px.data()); out=Make(nullptr);
    struct Set { const char* name; float formula,shape,jitter,color[3],alpha,cx,cy,radius,spot; } sets[]={{"7777 (0.15)",10,1,1,{0,0.2f,1},0.15f,0,0,0.77f,2.5f},{"기본",10,1,1,{0,0.2f,1},1,0,0,0.77f,2.5f},{"Windflower 314",5,1,1,{0.2745f,0.2745f,0.2745f},0.01f,0,0,0,0},{"scam",0.96f,1,1,{0.3765f,0.3765f,0.3765f},0.15f,0.5f,0.5f,0.04f,0.02f},{"치우침",10,1,1,{0.06f,0,0},1,2,2,0.77f,2.5f}};
    for(auto& s:sets)
    {
        std::vector<size_t> bad(ways.size()),two(ways.size()); int most=0; std::vector<std::vector<double>> t(ways.size());
        for(int k=0;k<12;k++)
        {
            float c[40]={}; c[8]=k*8.3337f+0.0123f*k*k; c[16]=s.formula; c[17]=s.shape; c[18]=s.jitter; c[20]=s.color[0]; c[21]=s.color[1]; c[22]=s.color[2]; c[23]=1; c[24]=s.alpha; c[25]=s.cx; c[26]=s.cy; c[27]=s.radius; c[28]=s.spot; c[36]=c[37]=1; ctx->UpdateSubresource(cb,0,nullptr,c,0,0);
            Draw(ways[0]); const auto want=Read(out);
            for(size_t i=0;i<ways.size();i++) { Draw(ways[i]); const auto g=Read(out); for(size_t q=0;q<g.size();q+=4) { int d=0; for(int z=0;z<4;z++) d=std::max(d,abs(g[q+z]-want[q+z])); if(d) bad[i]++; if(d>1) two[i]++; most=std::max(most,d); } }
            for(size_t i=0;i<ways.size();i++) { const size_t z=k&1?ways.size()-1-i:i; t[z].push_back(Time(ways[z],12)); } chain->Present(0,0);
        }
        printf("== %s (가장 큰 차이 %d)\n",s.name,most); for(size_t i=0;i<ways.size();i++) { std::sort(t[i].begin(),t[i].end()); printf("   %.3fms  다른 픽셀 %zu (2 이상 %zu) / 12장  %s\n",t[i][t[i].size()/2],bad[i],two[i],ways[i].name); }
    }
    return 0;
}
