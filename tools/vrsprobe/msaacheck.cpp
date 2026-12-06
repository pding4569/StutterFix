// Standalone, no window/Present/game. Includes the actual probe to exercise its hooks and shared shaders.
// Build from a VS x64 prompt with the same SDK environment as build.cmd:
// cl /nologo /std:c++17 /EHsc /O2 /MT /W3 /WX msaacheck.cpp /link d3d11.lib dxgi.lib d3dcompiler.lib
#include <cmath>
#include <stdexcept>
#include <chrono>
#include <thread>
#include <d3d11sdklayers.h>
#include "vrsprobe.cpp"
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")

namespace MsCheck {

static void Check(HRESULT h, const char* what) { if (FAILED(h)) { char b[256]; sprintf_s(b,"%s HRESULT=%08x",what,unsigned(h)); throw std::runtime_error(b); } }
static void Require(bool v, const char* what) { if (!v) throw std::runtime_error(what); }
template<class T> static void WaitData(ID3D11Query* q, T& out)
{
    auto until = std::chrono::steady_clock::now() + std::chrono::seconds(20);
    for (;;) { HRESULT h = context->GetData(q,&out,sizeof(out),0); if (h == S_OK) return; Check(h,"GetData");
        Require(std::chrono::steady_clock::now() < until,"query timeout"); std::this_thread::yield(); }
}
static ID3DBlob* CompileCheck(const char* source, const char* entry, const char* target)
{
    ID3DBlob *b=nullptr,*e=nullptr;
    HRESULT h = D3DCompile(source,strlen(source),nullptr,nullptr,nullptr,entry,target,
        D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_WARNINGS_ARE_ERRORS,0,&b,&e);
    if (e) { fputs(static_cast<const char*>(e->GetBufferPointer()),stderr); e->Release(); }
    Check(h,entry); return b;
}
static const char* kScene = R"(
cbuffer Scene : register(b0) { float angle; float scale; float2 centre; float4 tint; float frequency; float3 pad; };
Texture2D<float4> tex : register(t0); SamplerState sm : register(s0);
struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
V vs(uint id : SV_VertexID) {
  float2 a[6] = { float2(-1,-1),float2(-1,1),float2(1,-1),float2(1,-1),float2(-1,1),float2(1,1) };
  float2 q = a[id]; V o; float c=cos(angle),s=sin(angle);
  o.p=float4(float2(q.x*c-q.y*s,q.x*s+q.y*c)*scale+centre,.5,1); o.uv=q*.5+.5; return o; }
float4 ps(V v) : SV_Target {
  float4 t=tex.Sample(sm,v.uv*frequency+centre); float4 o=t*tint; o.rgb*=o.a; return o; }
float4 bg(V v) : SV_Target { return float4(v.uv.x*.3+.05,v.uv.y*.25+.1,.15+.04*sin(v.uv.x*30),.7); }
)";
struct SceneParams { float angle,scale,cx,cy,tint[4],freq,pad[3]; };
static ID3D11VertexShader* sVs; static ID3D11PixelShader *sPs,*sBg;
static ID3D11Buffer* sCb; static ID3D11ShaderResourceView* sTex;
static ID3D11SamplerState* sSm; static ID3D11RasterizerState* sRs;
static ID3D11BlendState* sBlend; static ID3D11DepthStencilState* sDs;
static void InitScene()
{
    auto b=CompileCheck(kScene,"vs","vs_5_0"); Check(device->CreateVertexShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&sVs),"scene VS"); b->Release();
    b=CompileCheck(kScene,"ps","ps_5_0"); Check(device->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&sPs),"scene PS"); b->Release();
    b=CompileCheck(kScene,"bg","ps_5_0"); Check(device->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&sBg),"background PS"); b->Release();
    D3D11_BUFFER_DESC bd={sizeof(SceneParams),D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; Check(device->CreateBuffer(&bd,nullptr,&sCb),"scene CB");
    std::vector<unsigned char> pixels(1024*1024*4);
    for (int y=0;y<1024;y++) for (int x=0;x<1024;x++)
    {
        size_t i=(size_t(y)*1024+x)*4; double a=.5+.5*sin(x*.021)*cos(y*.017);
        double sharp=((x/8+y/8)%2) ? .9 : .1;
        pixels[i]=static_cast<unsigned char>(30+180*a); pixels[i+1]=static_cast<unsigned char>(20+200*sharp);
        pixels[i+2]=static_cast<unsigned char>(40+160*(.5+.5*sin((x+y)*.011))); pixels[i+3]=static_cast<unsigned char>(60+140*a);
    }
    D3D11_TEXTURE2D_DESC td={}; td.Width=td.Height=1024; td.MipLevels=td.ArraySize=1; td.Format=DXGI_FORMAT_R8G8B8A8_UNORM; td.SampleDesc.Count=1; td.BindFlags=D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA data={pixels.data(),4096,0}; ID3D11Texture2D* tex=nullptr;
    Check(device->CreateTexture2D(&td,&data,&tex),"pattern texture"); Check(device->CreateShaderResourceView(tex,nullptr,&sTex),"pattern SRV"); tex->Release();
    D3D11_SAMPLER_DESC sd={}; sd.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR; sd.AddressU=sd.AddressV=sd.AddressW=D3D11_TEXTURE_ADDRESS_WRAP; sd.MaxLOD=D3D11_FLOAT32_MAX;
    Check(device->CreateSamplerState(&sd,&sSm),"sampler");
    D3D11_RASTERIZER_DESC rd={}; rd.FillMode=D3D11_FILL_SOLID; rd.CullMode=D3D11_CULL_NONE; rd.DepthClipEnable=TRUE; rd.ScissorEnable=TRUE; rd.MultisampleEnable=TRUE;
    Check(device->CreateRasterizerState(&rd,&sRs),"rasterizer");
    D3D11_BLEND_DESC bl={}; auto& r=bl.RenderTarget[0]; r.BlendEnable=TRUE; r.SrcBlend=r.SrcBlendAlpha=D3D11_BLEND_ONE;
    r.DestBlend=r.DestBlendAlpha=D3D11_BLEND_INV_SRC_ALPHA; r.BlendOp=r.BlendOpAlpha=D3D11_BLEND_OP_ADD; r.RenderTargetWriteMask=15;
    Check(device->CreateBlendState(&bl,&sBlend),"blend"); D3D11_DEPTH_STENCIL_DESC dd={}; Check(device->CreateDepthStencilState(&dd,&sDs),"depth off");
    Require(MsShaders() && TwoShaders(),"probe shader creation");
}
struct Target
{
    UINT w,h; ID3D11Texture2D *color=nullptr,*depth=nullptr,*stage=nullptr,*grab=nullptr;
    ID3D11RenderTargetView* r=nullptr; ID3D11DepthStencilView* d=nullptr;
    Target(UINT width, UINT height, bool shaderReadable=false) : w(width),h(height)
    {
        D3D11_TEXTURE2D_DESC td={}; td.Width=w; td.Height=h; td.MipLevels=td.ArraySize=1; td.SampleDesc.Count=1; td.Format=DXGI_FORMAT_B8G8R8A8_UNORM; td.BindFlags=D3D11_BIND_RENDER_TARGET | (shaderReadable ? D3D11_BIND_SHADER_RESOURCE : 0);
        Check(device->CreateTexture2D(&td,nullptr,&color),"camera"); Check(device->CreateRenderTargetView(color,nullptr,&r),"camera RTV");
        td.BindFlags=0; Check(device->CreateTexture2D(&td,nullptr,&grab),"grab target");
        td.Usage=D3D11_USAGE_STAGING; td.CPUAccessFlags=D3D11_CPU_ACCESS_READ; Check(device->CreateTexture2D(&td,nullptr,&stage),"readback");
        td.Usage=D3D11_USAGE_DEFAULT; td.CPUAccessFlags=0; td.Format=DXGI_FORMAT_D24_UNORM_S8_UINT; td.BindFlags=D3D11_BIND_DEPTH_STENCIL;
        Check(device->CreateTexture2D(&td,nullptr,&depth),"camera depth"); Check(device->CreateDepthStencilView(depth,nullptr,&d),"camera DSV");
    }
    ~Target() { Drop(d);Drop(r);Drop(grab);Drop(stage);Drop(depth);Drop(color); }
    void Bind()
    {
        context->OMSetRenderTargets(1,&r,d); D3D11_VIEWPORT v={0,0,float(w),float(h),0,1}; D3D11_RECT sc={0,0,LONG(w),LONG(h)};
        context->RSSetViewports(1,&v); context->RSSetScissorRects(1,&sc);
    }
    std::vector<unsigned char> Read(ID3D11Resource* from=nullptr)
    {
        context->CopyResource(stage,from ? from : color); D3D11_MAPPED_SUBRESOURCE m={}; Check(context->Map(stage,0,D3D11_MAP_READ,0,&m),"map readback");
        std::vector<unsigned char> v(size_t(w)*h*4);
        for(UINT y=0;y<h;y++) memcpy(v.data()+size_t(y)*w*4,static_cast<unsigned char*>(m.pData)+size_t(y)*m.RowPitch,size_t(w)*4);
        context->Unmap(stage,0); return v;
    }
    std::vector<unsigned char> ReadDepth()
    {
        D3D11_TEXTURE2D_DESC td={}; depth->GetDesc(&td); td.BindFlags=0; td.Usage=D3D11_USAGE_STAGING; td.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        ID3D11Texture2D* st=nullptr; Check(device->CreateTexture2D(&td,nullptr,&st),"depth staging"); context->CopyResource(st,depth);
        D3D11_MAPPED_SUBRESOURCE m={}; Check(context->Map(st,0,D3D11_MAP_READ,0,&m),"depth read"); std::vector<unsigned char> v(size_t(w)*h*4);
        for(UINT y=0;y<h;y++)memcpy(v.data()+size_t(y)*w*4,static_cast<unsigned char*>(m.pData)+size_t(y)*m.RowPitch,size_t(w)*4);
        context->Unmap(st,0);Drop(st);return v;
    }
};
static void SceneState()
{
    context->IASetInputLayout(nullptr); context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    context->VSSetShader(sVs,nullptr,0); context->PSSetShader(sPs,nullptr,0); context->VSSetConstantBuffers(0,1,&sCb); context->PSSetConstantBuffers(0,1,&sCb);
    context->PSSetShaderResources(0,1,&sTex); context->PSSetSamplers(0,1,&sSm); context->RSSetState(sRs); context->OMSetDepthStencilState(sDs,0); context->OMSetBlendState(sBlend,nullptr,0xffffffff);
}
static void Background(Target& t)
{
    t.Bind(); SceneState(); context->ClearDepthStencilView(t.d,D3D11_CLEAR_DEPTH|D3D11_CLEAR_STENCIL,0,0);
    SceneParams p={}; p.scale=1; context->UpdateSubresource(sCb,0,nullptr,&p,0,0); context->OMSetBlendState(tOpaque,nullptr,0xffffffff);
    context->PSSetShader(sBg,nullptr,0); context->Draw(6,0); SceneState();
}
static void Layers(Target& t, int begin, int end, bool grab=false)
{
    for(int i=begin;i<end;i++)
    {
        // Rebind targets, viewport and scissors during the scene to test interception as well.
        if(i%10==0) t.Bind();
        SceneParams p={}; p.angle=.13f*float(sin(i*.7)); p.scale=1.05f+.08f*float(sin(i*.9)); p.cx=.1f*float(sin(i*.3)); p.cy=.1f*float(cos(i*.4));
        p.tint[0]=.65f+.3f*float(sin(i*.2)*.5+.5); p.tint[1]=.8f; p.tint[2]=.9f; p.tint[3]=.25f; p.freq=i%6==0 ? 5.7f : .24f;
        context->UpdateSubresource(sCb,0,nullptr,&p,0,0); context->Draw(6,0);
        if(grab && i==29) context->CopyResource(t.grab,t.color);
    }
}
static bool SameState(const SpSave& a, const SpSave& b)
{
    return a.rtv==b.rtv && a.dsv==b.dsv && a.vs==b.vs && a.ps==b.ps && a.gs==b.gs && a.hs==b.hs && a.ds==b.ds && a.cs==b.cs &&
        !memcmp(a.psSrv,b.psSrv,sizeof(a.psSrv)) && !memcmp(a.csSrv,b.csSrv,sizeof(a.csSrv)) && a.psCb==b.psCb && a.csCb==b.csCb && a.csUav==b.csUav &&
        a.psSm==b.psSm && a.csSm==b.csSm && a.il==b.il && a.topo==b.topo && a.rs==b.rs && a.bs==b.bs && a.sm==b.sm && a.dss==b.dss && a.sref==b.sref &&
        !memcmp(a.bf,b.bf,sizeof(a.bf)) && a.nvp==b.nvp && a.nsc==b.nsc && !memcmp(a.vp,b.vp,a.nvp*sizeof(a.vp[0])) && !memcmp(a.sc,b.sc,a.nsc*sizeof(a.sc[0]));
}
static void ContractTests()
{
    for(auto wh : { std::pair<UINT,UINT>{513,257}, {2561,1601} })
    {
        Target t(wh.first,wh.second); Background(t); context->ClearDepthStencilView(t.d,D3D11_CLEAR_DEPTH|D3D11_CLEAR_STENCIL,.37f,7);
        auto original=t.Read(); auto depth=t.ReadDepth(); two_msaa_set(1,4,0);
        SpSave before={},after={}; before.Get(); void** vt=*reinterpret_cast<void***>(context);
        TwoBegin(); Require(mScene,"odd scene begin"); TwoEnd(); after.Get();
        Require(SameState(before,after),"no-draw state restoration"); before.Put(); after.Put();
        Require(*reinterpret_cast<void***>(context)==vt,"vtable restoration"); Require(t.Read()==original,"2x2 to 4 samples seed roundtrip");
        Require(t.ReadDepth()==depth,"depth and unchanged stencil seed roundtrip");
        Background(t); TwoBegin(); Layers(t,0,30); MsCompose(); auto expected=t.Read(); TwoEnd();
        Background(t); LONG prior=mGrabs; TwoBegin(); Layers(t,0,60,true); TwoEnd(); Require(mGrabs==prior+1,"GrabPass intercepted");
        Require(t.Read(t.grab)==expected,"GrabPass reads composed camera");
        Background(t); TwoBegin(); Layers(t,0,2); context->OMSetRenderTargets(0,nullptr,nullptr); TwoEnd();
        Require(!mEnabled && mMisses>0 && mStatus==-104,"foreign target fail closed"); TwoBegin(); Require(!mScene && !tActive,"disabled MSAA must not enter two-scale mode");
        Require(*reinterpret_cast<void***>(context)==vt,"failure vtable restoration");
        printf("contract %ux%u seed=exact depth/stencil=exact state=exact grab=exact unsupported=disabled PASS\n",wh.first,wh.second);
    }
    Target t(512,256,true); Background(t); Layers(t,0,60); auto original=t.Read();
    Background(t); two_set(2,2.0f/255,6.0f/255,8.0f/255,1,16,2); TwoBegin(); Require(tActive,"original two-scale begin"); Layers(t,0,60); TwoEnd();
    Require(t.Read()==original,"existing two-scale full-resolution regression");
    printf("existing two-scale mode 2 full-resolution=exact PASS\n");
}
struct QFrame
{
    ID3D11Query* dj=nullptr; ID3D11Query* stamp[5]={};
    QFrame() { D3D11_QUERY_DESC d={D3D11_QUERY_TIMESTAMP_DISJOINT,0}; Check(device->CreateQuery(&d,&dj),"disjoint"); d.Query=D3D11_QUERY_TIMESTAMP; for(auto& q:stamp) Check(device->CreateQuery(&d,&q),"timestamp"); }
    ~QFrame() { Drop(dj);for(auto& q:stamp)Drop(q); }
};
struct Times { double total,seed,layers,restore; };
static Times CollectFrame(QFrame& q)
{
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj={}; WaitData(q.dj,dj); UINT64 s[5]={}; for(int i=0;i<5;i++) WaitData(q.stamp[i],s[i]);
    Require(!dj.Disjoint && dj.Frequency,"invalid timestamp sample"); double k=1000.0/double(dj.Frequency);
    return {double(s[4]-s[0])*k,double(s[2]-s[1])*k,double(s[3]-s[2])*k,double(s[4]-s[3])*k};
}
static Times Median(std::vector<Times> rows)
{
    Times out={}; auto med=[&](double Times::*p) { std::vector<double> v; for(auto r:rows)v.push_back(r.*p);std::sort(v.begin(),v.end());return (v[(v.size()-1)/2]+v[v.size()/2])*.5; };
    out.total=med(&Times::total);out.seed=med(&Times::seed);out.layers=med(&Times::layers);out.restore=med(&Times::restore);return out;
}
static Times Measure(Target& t, int mode, int frames, int sweep, FILE* raw)
{
    QFrame ring[12]; std::vector<Times> rows;
    for(int i=0;i<frames+36;i++)
    {
        if(i>=12) { Times r=CollectFrame(ring[i%12]); if(i-12>=36) { rows.push_back(r); if(raw) fprintf(raw,"%u\t%u\t%d\t%d\t%d\t%.9f\t%.9f\t%.9f\t%.9f\n",t.w,t.h,sweep,mode,i-48,r.total,r.seed,r.layers,r.restore); } }
        auto& q=ring[i%12]; context->Begin(q.dj); context->End(q.stamp[0]); Background(t); context->End(q.stamp[1]);
        if(mode>=0) { two_msaa_set(1,4,mode); TwoBegin(); Require(mScene,"MSAA begin during benchmark"); }
        context->End(q.stamp[2]); Layers(t,0,60); context->End(q.stamp[3]);
        if(mode>=0) TwoEnd(); context->End(q.stamp[4]); context->End(q.dj);
    }
    for(int i=frames+24;i<frames+36;i++) { Times r=CollectFrame(ring[i%12]); rows.push_back(r); if(raw) fprintf(raw,"%u\t%u\t%d\t%d\t%d\t%.9f\t%.9f\t%.9f\t%.9f\n",t.w,t.h,sweep,mode,i-36,r.total,r.seed,r.layers,r.restore); }
    Require(rows.size()==size_t(frames),"timestamp frame accounting"); return Median(rows);
}
static void Ppm(const std::string& path, const std::vector<unsigned char>& v, UINT w,UINT h)
{
    FILE* f=nullptr; fopen_s(&f,path.c_str(),"wb"); Require(f!=nullptr,"PPM open"); fprintf(f,"P6\n%u %u\n255\n",w,h);
    for(size_t i=0;i<v.size();i+=4) { unsigned char rgb[]={v[i+2],v[i+1],v[i]}; fwrite(rgb,1,3,f); } fclose(f);
    fopen_s(&f,(path+".bgra").c_str(),"wb");Require(f!=nullptr,"BGRA open");fwrite(v.data(),1,v.size(),f);fclose(f);
}
static std::pair<double,int> Quality(const std::vector<unsigned char>& a,const std::vector<unsigned char>& b)
{
    Require(a.size()==b.size(),"image size"); double sq=0; int mx=0;
    for(size_t i=0;i<a.size();i++) { int d=int(a[i])-int(b[i]); mx=(std::max)(mx,abs(d));if(i%4!=3)sq+=d*d; }
    return { sq ? 10*log10(255.0*255.0/(sq/(double(a.size()/4)*3))) : INFINITY, mx };
}
static void DebugMessages(ID3D11InfoQueue* info)
{
    if(!info)return; UINT64 n=info->GetNumStoredMessagesAllowedByRetrievalFilter(); int bad=0;
    for(UINT64 i=0;i<n;i++) { SIZE_T bytes=0; Check(info->GetMessage(i,nullptr,&bytes),"message size"); std::vector<char> v(bytes); auto m=reinterpret_cast<D3D11_MESSAGE*>(v.data()); Check(info->GetMessage(i,m,&bytes),"message");
        if(m->Severity<=D3D11_MESSAGE_SEVERITY_WARNING){fprintf(stderr,"D3D11: %s\n",m->pDescription);bad++;} }
    Require(bad==0,"D3D11 debug warnings/errors"); printf("debug warnings/errors=0\n");
}
int Run(int argc,char** argv)
{
    try
    {
        bool debug=false,quick=false; for(int i=1;i<argc;i++){if(!strcmp(argv[i],"--debug"))debug=true; else if(!strcmp(argv[i],"--quick"))quick=true; else throw std::runtime_error("usage: msaacheck [--quick] [--debug]");}
        D3D_FEATURE_LEVEL fl; Check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,debug?D3D11_CREATE_DEVICE_DEBUG:0,nullptr,0,D3D11_SDK_VERSION,&device,&fl,&context),"D3D11 hardware create");
        vrs_event_func(); Require(fl>=D3D_FEATURE_LEVEL_11_0,"FL11 required");
        IDXGIDevice* dx=nullptr; IDXGIAdapter* adapter=nullptr; Check(device->QueryInterface(&dx),"DXGI device"); Check(dx->GetAdapter(&adapter),"adapter"); DXGI_ADAPTER_DESC desc={}; Check(adapter->GetDesc(&desc),"adapter desc");
        printf("GPU %ls; feature %x; debug %d; no window/Present/game\n",desc.Description,unsigned(fl),debug); Drop(adapter);Drop(dx);
        ID3D11InfoQueue* info=nullptr; if(debug)Check(device->QueryInterface(&info),"info queue");
        InitScene(); ContractTests();
        FILE *raw=nullptr,*summary=nullptr; fopen_s(&raw,quick?"smoke-frames.tsv":"frames.tsv","w");fopen_s(&summary,quick?"smoke-results.tsv":"results.tsv","w"); Require(raw&&summary,"result files");
        fputs("width\theight\tsweep\tmode\tframe\ttotal_ms\tseed_ms\tlayers_ms\trestore_ms\n",raw);
        fputs("width\theight\tsweep\tmode\ttotal_ms\tseed_ms\tlayers_ms\trestore_ms\n",summary);
        for(auto wh : {std::pair<UINT,UINT>{2560,1600},{3440,1440}})
        {
            Target t(wh.first,wh.second); std::vector<Times> aggregate[3];
            // Warm the actual GPU workload for >= 3 seconds (smoke: 0.1 seconds).
            auto until=std::chrono::steady_clock::now()+std::chrono::milliseconds(quick?100:3000);
            do { Measure(t,-1,12,-1,nullptr); } while(std::chrono::steady_clock::now()<until);
            for(int sweep=0;sweep<(quick?1:4);sweep++)
            {
                for(int j=0;j<3;j++) { int mode=(sweep==1||sweep==2)?1-j:j-1; Times r=Measure(t,mode,quick?24:300,sweep,raw); aggregate[mode+1].push_back(r);
                    fprintf(summary,"%u\t%u\t%d\t%d\t%.9f\t%.9f\t%.9f\t%.9f\n",t.w,t.h,sweep,mode,r.total,r.seed,r.layers,r.restore);
                    printf("sweep %d %ux%u mode %d total %.6f seed %.6f layers %.6f restore %.6f\n",sweep,t.w,t.h,mode,r.total,r.seed,r.layers,r.restore);fflush(stdout); }
            }
            Background(t);Layers(t,0,60);auto reference=t.Read();std::string prefix="quality-"+std::to_string(t.w)+"-"; Ppm(prefix+"original.ppm",reference,t.w,t.h);
            double base=Median(aggregate[0]).total;
            for(int mode=0;mode<=1;mode++)
            {
                Background(t);two_msaa_set(1,4,mode);TwoBegin();Layers(t,0,60);TwoEnd();auto actual=t.Read(); auto q=Quality(reference,actual); Ppm(prefix+std::to_string(mode)+".ppm",actual,t.w,t.h);
                Times r=Median(aggregate[mode+1]);printf("RESULT %ux%u mode=%d original=%.6f total=%.6f speedup=%.4f PSNR_RGB=%.6f maxRGBA=%d\n",t.w,t.h,mode,base,r.total,base/r.total,q.first,q.second);
            }
            DebugMessages(info); if(info)info->ClearStoredMessages();
        }
        fclose(raw);fclose(summary);Drop(info);two_msaa_set(0,4,0); context->ClearState();context->Flush();
        printf("PASS (quality equivalence requires maxRGBA <= 3; benchmark completion does not imply equivalence)\n");return 0;
    }
    catch(const std::exception& e){fprintf(stderr,"FAIL: %s\n",e.what());return 1;}
}
} // namespace MsCheck
int main(int argc,char** argv) { return MsCheck::Run(argc,argv); }
