// 64KB 칸 함께 쓰기(D3D11 tiled resource) 시험: 같은 BC7 그림을 보통 텍스처와 칸을 합친 텍스처로 6번 그려 GPU 시간과 픽셀을 비교한다.
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <cstdio>
#include <vector>
#include <unordered_map>
#include <string>
#include <cstdint>
#include <cstring>
#include <algorithm>
using Microsoft::WRL::ComPtr;
#define CK(x) do{HRESULT h_=(x);if(FAILED(h_)){printf("FAIL %s 0x%08lx line %d\n",#x,(unsigned long)h_,__LINE__);return 1;}}while(0)
static const char* SRC=R"(
Texture2D t:register(t0);SamplerState s:register(s0);cbuffer C:register(b0){float4 r;};
struct V{float4 p:SV_Position;float2 u:TEXCOORD0;};
V vs(uint i:SV_VertexID){V o;float2 c=float2(i&1,i>>1);o.p=float4(c*2-1,0,1);o.p.y=-o.p.y;o.u=c*r.xy+r.zw;return o;}
float4 ps(V v):SV_Target{float4 c=t.Sample(s,v.u);c.rgb*=c.a;return c;}
)";
int main(int argc,char** argv){
    // 입력: 블록 파일(폭 4바이트, 높이 4바이트, BC7 블록)
    FILE* f=fopen(argv[1],"rb");if(!f){printf("no input\n");return 1;}
    uint32_t W,H;fread(&W,4,1,f);fread(&H,4,1,f);UINT bw=W/4,bh=H/4;std::vector<uint8_t> blk((size_t)bw*bh*16);fread(blk.data(),1,blk.size(),f);fclose(f);
    int draws=argc>2?atoi(argv[2]):6;float scale=argc>3?(float)atof(argv[3]):1.0f;
    ComPtr<ID3D11Device> d0;ComPtr<ID3D11DeviceContext> c0;D3D_FEATURE_LEVEL fl=D3D_FEATURE_LEVEL_11_1,got;
    CK(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&fl,1,D3D11_SDK_VERSION,&d0,&got,&c0));
    ComPtr<ID3D11Device2> d;CK(d0.As(&d));ComPtr<ID3D11DeviceContext2> c;CK(c0.As(&c));
    D3D11_FEATURE_DATA_D3D11_OPTIONS1 o1{};CK(d->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS1,&o1,sizeof o1));printf("tiled tier %d, image %ux%u\n",(int)o1.TiledResourcesTier,W,H);
    // 보통 텍스처
    D3D11_TEXTURE2D_DESC td{};td.Width=W;td.Height=H;td.MipLevels=1;td.ArraySize=1;td.Format=DXGI_FORMAT_BC7_UNORM;td.SampleDesc.Count=1;td.Usage=D3D11_USAGE_DEFAULT;td.BindFlags=D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA sd{blk.data(),bw*16,0};ComPtr<ID3D11Texture2D> plain;CK(d->CreateTexture2D(&td,&sd,&plain));
    // 칸을 합친 텍스처
    td.MiscFlags=D3D11_RESOURCE_MISC_TILED;ComPtr<ID3D11Texture2D> tiled;CK(d->CreateTexture2D(&td,nullptr,&tiled));
    UINT nt=0;D3D11_PACKED_MIP_DESC pm{};D3D11_TILE_SHAPE ts{};UINT ns=1;D3D11_SUBRESOURCE_TILING st{};d->GetResourceTiling(tiled.Get(),&nt,&pm,&ts,&ns,0,&st);
    printf("tiles %u (%ux%u), shape %ux%u, packed mips %u\n",nt,st.WidthInTiles,st.HeightInTiles,ts.WidthInTexels,ts.HeightInTexels,pm.NumPackedMips);
    LARGE_INTEGER q0,q1,qf;QueryPerformanceFrequency(&qf);QueryPerformanceCounter(&q0);
    UINT TW=ts.WidthInTexels/4,TH=ts.HeightInTexels/4;std::unordered_map<std::string,UINT> uniq;std::vector<UINT> map(nt);std::vector<std::vector<uint8_t>> data;
    for(UINT ty=0;ty<st.HeightInTiles;ty++)for(UINT tx=0;tx<st.WidthInTiles;tx++){
        std::vector<uint8_t> tile(65536,0);UINT cw=std::min(TW,bw-tx*TW),ch=std::min(TH,bh-ty*TH);
        for(UINT y=0;y<ch;y++)memcpy(&tile[(size_t)y*TW*16],&blk[((size_t)(ty*TH+y)*bw+tx*TW)*16],cw*16);
        // 가장자리 칸의 남는 자리는 쓰이지 않는다: 첫 블록으로 채워 합쳐지기 쉽게
        for(UINT y=0;y<TH;y++)for(UINT x=(y<ch?cw:0);x<TW;x++)memcpy(&tile[((size_t)y*TW+x)*16],&tile[0],16);
        std::string k((char*)tile.data(),65536);auto it=uniq.find(k);if(it==uniq.end()){UINT id=(UINT)data.size();uniq.emplace(k,id);data.push_back(std::move(tile));map[ty*st.WidthInTiles+tx]=id;}else map[ty*st.WidthInTiles+tx]=it->second;}
    D3D11_BUFFER_DESC pd{};pd.ByteWidth=(UINT)data.size()*65536;pd.Usage=D3D11_USAGE_DEFAULT;pd.MiscFlags=D3D11_RESOURCE_MISC_TILE_POOL;ComPtr<ID3D11Buffer> pool;CK(d->CreateBuffer(&pd,nullptr,&pool));
    std::vector<UINT> fl2(nt,D3D11_TILE_RANGE_REUSE_SINGLE_TILE),cnt(nt,1);
    D3D11_TILED_RESOURCE_COORDINATE zero{};D3D11_TILE_REGION_SIZE all{};all.NumTiles=nt;all.bUseBox=TRUE;all.Width=st.WidthInTiles;all.Height=(UINT16)st.HeightInTiles;all.Depth=1;
    CK(c->UpdateTileMappings(tiled.Get(),1,&zero,&all,pool.Get(),nt,fl2.data(),map.data(),cnt.data(),0));
    std::vector<char> done(data.size(),0);
    for(UINT i=0;i<nt;i++){if(done[map[i]])continue;done[map[i]]=1;D3D11_TILED_RESOURCE_COORDINATE co{};co.X=i%st.WidthInTiles;co.Y=i/st.WidthInTiles;D3D11_TILE_REGION_SIZE one{};one.NumTiles=1;c->UpdateTiles(tiled.Get(),&co,&one,data[map[i]].data(),0);}
    c->TiledResourceBarrier(tiled.Get(),tiled.Get());QueryPerformanceCounter(&q1);
    printf("unique tiles %zu / %u, memory %.1f -> %.1f MB, build %.2f ms\n",data.size(),nt,blk.size()/1048576.0,data.size()/16.0,(q1.QuadPart-q0.QuadPart)*1000.0/qf.QuadPart);
    ComPtr<ID3D11Texture2D> ident;CK(d->CreateTexture2D(&td,nullptr,&ident));pd.ByteWidth=nt*65536;ComPtr<ID3D11Buffer> pool2;CK(d->CreateBuffer(&pd,nullptr,&pool2));
    std::vector<UINT> idm(nt);for(UINT i=0;i<nt;i++)idm[i]=i;std::vector<UINT> fl0(nt,0);
    CK(c->UpdateTileMappings(ident.Get(),1,&zero,&all,pool2.Get(),nt,fl0.data(),idm.data(),cnt.data(),0));
    for(UINT i=0;i<nt;i++){D3D11_TILED_RESOURCE_COORDINATE co{};co.X=i%st.WidthInTiles;co.Y=i/st.WidthInTiles;D3D11_TILE_REGION_SIZE one{};one.NumTiles=1;c->UpdateTiles(ident.Get(),&co,&one,data[map[i]].data(),0);}
    // CPU 비용(렌더 스레드 몫): 칸 지정 + 칸 올리기만 다시 잰다
    {ComPtr<ID3D11Texture2D> t3;CK(d->CreateTexture2D(&td,nullptr,&t3));pd.ByteWidth=(UINT)data.size()*65536;LARGE_INTEGER a0,a1,a2,a3;QueryPerformanceCounter(&a0);ComPtr<ID3D11Buffer> p3;CK(d->CreateBuffer(&pd,nullptr,&p3));QueryPerformanceCounter(&a1);
     CK(c->UpdateTileMappings(t3.Get(),1,&zero,&all,p3.Get(),nt,fl2.data(),map.data(),cnt.data(),0));QueryPerformanceCounter(&a2);std::vector<char> dn(data.size(),0);
     for(UINT i=0;i<nt;i++){if(dn[map[i]])continue;dn[map[i]]=1;D3D11_TILED_RESOURCE_COORDINATE co{};co.X=i%st.WidthInTiles;co.Y=i/st.WidthInTiles;D3D11_TILE_REGION_SIZE one{};one.NumTiles=1;c->UpdateTiles(t3.Get(),&co,&one,data[map[i]].data(),0);}QueryPerformanceCounter(&a3);
     printf("cpu: pool %.2f ms, map %.2f ms, upload %.2f ms\n",(a1.QuadPart-a0.QuadPart)*1000.0/qf.QuadPart,(a2.QuadPart-a1.QuadPart)*1000.0/qf.QuadPart,(a3.QuadPart-a2.QuadPart)*1000.0/qf.QuadPart);}
    // 그리기
    D3D11_TEXTURE2D_DESC rd{};rd.Width=2560;rd.Height=1600;rd.MipLevels=1;rd.ArraySize=1;rd.Format=DXGI_FORMAT_R8G8B8A8_UNORM;rd.SampleDesc.Count=1;rd.BindFlags=D3D11_BIND_RENDER_TARGET;ComPtr<ID3D11Texture2D> rt;CK(d->CreateTexture2D(&rd,nullptr,&rt));ComPtr<ID3D11RenderTargetView> rtv;CK(d->CreateRenderTargetView(rt.Get(),nullptr,&rtv));
    rd.BindFlags=0;rd.Usage=D3D11_USAGE_STAGING;rd.CPUAccessFlags=D3D11_CPU_ACCESS_READ;ComPtr<ID3D11Texture2D> stg;CK(d->CreateTexture2D(&rd,nullptr,&stg));
    ComPtr<ID3DBlob> vb,pb,e;CK(D3DCompile(SRC,strlen(SRC),0,0,0,"vs","vs_5_0",0,0,&vb,&e));CK(D3DCompile(SRC,strlen(SRC),0,0,0,"ps","ps_5_0",0,0,&pb,&e));
    ComPtr<ID3D11VertexShader> vs;ComPtr<ID3D11PixelShader> ps;CK(d->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),0,&vs));CK(d->CreatePixelShader(pb->GetBufferPointer(),pb->GetBufferSize(),0,&ps));
    D3D11_SAMPLER_DESC smp{};smp.Filter=D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;smp.AddressU=smp.AddressV=smp.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP;smp.MaxLOD=100;ComPtr<ID3D11SamplerState> ss;CK(d->CreateSamplerState(&smp,&ss));
    D3D11_BLEND_DESC bd{};bd.RenderTarget[0]={TRUE,D3D11_BLEND_ONE,D3D11_BLEND_INV_SRC_ALPHA,D3D11_BLEND_OP_ADD,D3D11_BLEND_ONE,D3D11_BLEND_INV_SRC_ALPHA,D3D11_BLEND_OP_ADD,15};ComPtr<ID3D11BlendState> bs;CK(d->CreateBlendState(&bd,&bs));
    D3D11_BUFFER_DESC cbd{16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0};ComPtr<ID3D11Buffer> cb;CK(d->CreateBuffer(&cbd,nullptr,&cb));
    ComPtr<ID3D11ShaderResourceView> sv[3];CK(d->CreateShaderResourceView(plain.Get(),nullptr,&sv[0]));CK(d->CreateShaderResourceView(tiled.Get(),nullptr,&sv[1]));CK(d->CreateShaderResourceView(ident.Get(),nullptr,&sv[2]));
    D3D11_VIEWPORT vp{0,0,2560,1600,0,1};c->RSSetViewports(1,&vp);c->VSSetShader(vs.Get(),0,0);c->PSSetShader(ps.Get(),0,0);c->VSSetConstantBuffers(0,1,cb.GetAddressOf());c->PSSetSamplers(0,1,ss.GetAddressOf());c->OMSetBlendState(bs.Get(),nullptr,~0u);c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);c->OMSetRenderTargets(1,rtv.GetAddressOf(),nullptr);
    std::vector<uint8_t> img[3];
    auto frame=[&](int k){float bg[4]={0.2f,0.3f,0.4f,1};c->ClearRenderTargetView(rtv.Get(),bg);c->PSSetShaderResources(0,1,sv[k].GetAddressOf());
        for(int i=0;i<draws;i++){float u[4]={scale,scale,(1-scale)*0.5f+i*0.0031f,(1-scale)*0.5f+i*0.0017f};c->UpdateSubresource(cb.Get(),0,nullptr,u,0,0);c->Draw(4,0);}};
    // GPU 를 쉬지 않게 하고 보통/합침을 번갈아 그린다(클럭이 내려가면 값이 몇 배로 흔들린다)
    const int N=200;D3D11_QUERY_DESC qd{D3D11_QUERY_TIMESTAMP_DISJOINT,0};ComPtr<ID3D11Query> dj;CK(d->CreateQuery(&qd,&dj));qd.Query=D3D11_QUERY_TIMESTAMP;
    std::vector<ComPtr<ID3D11Query>> q(3*N+1);for(auto& x:q)CK(d->CreateQuery(&qd,&x));
    LARGE_INTEGER s0,s1;QueryPerformanceCounter(&s0);int wf=0;do{frame(wf++%3);if((wf&15)==0)c->Flush();QueryPerformanceCounter(&s1);}while((s1.QuadPart-s0.QuadPart)<qf.QuadPart*3/2 && wf<20000);
    for(int round=0;round<2;round++){
        for(int n=0;n<300;n++)frame(n%3);
        c->Begin(dj.Get());c->End(q[0].Get());for(int n=0;n<3*N;n++){frame(n%3);c->End(q[n+1].Get());}c->End(dj.Get());
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT j;while(c->GetData(dj.Get(),&j,sizeof j,0)!=S_OK);std::vector<UINT64> t(3*N+1);for(int n=0;n<=3*N;n++)while(c->GetData(q[n].Get(),&t[n],8,0)!=S_OK);
        std::vector<double> m[3];for(int n=0;n<3*N;n++)m[n%3].push_back((t[n+1]-t[n])*1000.0/j.Frequency);for(auto& v:m)std::sort(v.begin(),v.end());
        printf("round %d disjoint=%d plain %.4f ms  merged %.4f ms  split %.4f ms\n",round,(int)j.Disjoint,m[0][N/2],m[1][N/2],m[2][N/2]);}
    for(int k=0;k<2;k++){frame(k);c->CopyResource(stg.Get(),rt.Get());D3D11_MAPPED_SUBRESOURCE m;CK(c->Map(stg.Get(),0,D3D11_MAP_READ,0,&m));img[k].resize(2560*1600*4);for(int y=0;y<1600;y++)memcpy(&img[k][(size_t)y*2560*4],(uint8_t*)m.pData+(size_t)y*m.RowPitch,2560*4);c->Unmap(stg.Get(),0);}
    size_t diff=0,lit=0;for(size_t i=0;i<img[0].size();i+=4){if(memcmp(&img[0][i],&img[1][i],4))diff++;if(memcmp(&img[0][i],&img[0][0],4))lit++;}
    printf("pixels different %zu, drawn pixels %zu, removed 0x%08lx\n",diff,lit,(unsigned long)d->GetDeviceRemovedReason());return 0;}
