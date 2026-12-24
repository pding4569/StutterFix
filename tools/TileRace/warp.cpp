// 칸 함께 쓰기를 소프트웨어 그래픽(WARP)과 하드웨어에서 같은 방식으로 만들어 그린다: 죽는지, 픽셀이 같은지. warp <warp|hw> <장수> <선택: hold barrier rgba bc1 frames=N split>
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <cstdio>
#include <vector>
#include <string>
#include <cstring>
#include <cstdlib>
#define CK(x) do{HRESULT h_=(x);if(FAILED(h_)){printf("FAIL %s 0x%08lx line %d\n",#x,(unsigned long)h_,__LINE__);return 1;}}while(0)
static const char* SRC="Texture2D t:register(t0);SamplerState s:register(s0);cbuffer C:register(b0){float4 r;};struct V{float4 p:SV_Position;float2 u:TEXCOORD0;};V vs(uint i:SV_VertexID){V o;float2 c=float2(i&1,i>>1);o.p=float4(c*2-1,0,1);o.p.y=-o.p.y;o.u=c*r.xy+r.zw;return o;}float4 ps(V v):SV_Target{float4 c=t.Sample(s,v.u);c.rgb*=c.a;return c;}";
static LONG WINAPI Bad(EXCEPTION_POINTERS* e){printf("죽음 0x%08lx 주소 %p 읽으려던 곳 %p\n",e->ExceptionRecord->ExceptionCode,e->ExceptionRecord->ExceptionAddress,e->ExceptionRecord->NumberParameters>1?(void*)e->ExceptionRecord->ExceptionInformation[1]:0);fflush(stdout);TerminateProcess(GetCurrentProcess(),9);return 0;}
int main(int c0_,char** v){
    SetConsoleOutputCP(65001);SetUnhandledExceptionFilter(Bad);std::string o;for(int i=3;i<c0_;i++)o+=std::string(" ")+v[i]+" ";auto has=[&](const char* k){return o.find(std::string(" ")+k+" ")!=std::string::npos;};
    int count=atoi(v[2]),frames=60;for(int i=3;i<c0_;i++)if(!strncmp(v[i],"frames=",7))frames=atoi(v[i]+7);
    ID3D11Device* d0;ID3D11DeviceContext* x0;D3D_FEATURE_LEVEL fl=D3D_FEATURE_LEVEL_11_1,got;CK(D3D11CreateDevice(0,!strcmp(v[1],"warp")?D3D_DRIVER_TYPE_WARP:D3D_DRIVER_TYPE_HARDWARE,0,0,&fl,1,D3D11_SDK_VERSION,&d0,&got,&x0));
    ID3D11Device2* d;CK(d0->QueryInterface(&d));ID3D11DeviceContext2* c;CK(x0->QueryInterface(&c));D3D11_FEATURE_DATA_D3D11_OPTIONS1 o1{};d->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS1,&o1,sizeof o1);
    bool rgba=has("rgba"),bc1=has("bc1");DXGI_FORMAT F=rgba?DXGI_FORMAT_R8G8B8A8_UNORM:bc1?DXGI_FORMAT_BC1_UNORM:DXGI_FORMAT_BC7_UNORM;UINT bb=rgba?4:bc1?8:16,px=rgba?1:4;
    std::vector<ID3D11Texture2D*> plain,tiled;std::vector<ID3D11ShaderResourceView*> sv[2];std::vector<ID3D11Buffer*> keep;UINT shared=0,total=0;srand(7);
    for(int k=0;k<count;k++){
        UINT W=(512+rand()%2500)/4*4,H=(512+rand()%2000)/4*4;
        D3D11_TEXTURE2D_DESC td{};td.Width=W;td.Height=H;td.MipLevels=1;td.ArraySize=1;td.Format=F;td.SampleDesc.Count=1;td.Usage=D3D11_USAGE_DEFAULT;td.BindFlags=D3D11_BIND_SHADER_RESOURCE;td.MiscFlags=D3D11_RESOURCE_MISC_TILED;
        ID3D11Texture2D* t;CK(d->CreateTexture2D(&td,0,&t));UINT nt=0,ns=1;D3D11_PACKED_MIP_DESC pm{};D3D11_TILE_SHAPE ts{};D3D11_SUBRESOURCE_TILING st{};d->GetResourceTiling(t,&nt,&pm,&ts,&ns,0,&st);
        UINT TB=ts.WidthInTexels/px*bb,TR=ts.HeightInTexels/px,pitch=W/px*bb,rows=H/px,u=has("split")?nt:(nt+2)/3;if(!u)u=1;
        std::vector<std::vector<uint8_t>> data;   // BC7 은 모드 6
        std::vector<UINT> map(nt),fl2(nt,D3D11_TILE_RANGE_REUSE_SINGLE_TILE),cnt(nt,1);// 모드와 같은 규칙: 덮는 크기가 같은 칸끼리만 잇는다(loose 면 아무 칸끼리나)
        {auto cov=[&](UINT i){UINT tx=i%st.WidthInTiles,ty=i/st.WidthInTiles,cb=pitch-tx*TB<TB?pitch-tx*TB:TB,cr=rows-ty*TR<TR?rows-ty*TR:TR;return cb<<16|cr;};std::vector<UINT> own;data.clear();
        for(UINT i=0;i<nt;i++){std::vector<UINT> can;if(!has("split"))for(UINT q=0;q<own.size();q++)if(has("loose")||cov(own[q])==cov(i))can.push_back(q);if(can.size()>=1&&(rand()%3||can.size()>8))map[i]=can[rand()%can.size()];else{map[i]=(UINT)own.size();own.push_back(i);data.emplace_back(65536);for(auto& b:data.back())b=(uint8_t)rand();if(!rgba&&!bc1)for(size_t b=0;b<65536;b+=16)data.back()[b]=0x40;}}
        u=(UINT)own.size();shared+=nt-u;total+=nt;}
        std::vector<uint8_t> flat((size_t)pitch*rows);for(UINT i=0;i<nt;i++){UINT tx=i%st.WidthInTiles,ty=i/st.WidthInTiles,cb=pitch-tx*TB<TB?pitch-tx*TB:TB,cr=rows-ty*TR<TR?rows-ty*TR:TR;for(UINT y=0;y<cr;y++)memcpy(&flat[((size_t)ty*TR+y)*pitch+tx*TB],&data[map[i]][(size_t)y*TB],cb);}
        td.MiscFlags=0;D3D11_SUBRESOURCE_DATA sd{flat.data(),pitch,0};ID3D11Texture2D* p;CK(d->CreateTexture2D(&td,&sd,&p));plain.push_back(p);
        D3D11_BUFFER_DESC pd{};pd.ByteWidth=u*65536;pd.Usage=D3D11_USAGE_DEFAULT;pd.MiscFlags=D3D11_RESOURCE_MISC_TILE_POOL;ID3D11Buffer* pool;CK(d->CreateBuffer(&pd,0,&pool));
        D3D11_TILED_RESOURCE_COORDINATE at{};D3D11_TILE_REGION_SIZE all{};all.NumTiles=nt;all.bUseBox=TRUE;all.Width=st.WidthInTiles;all.Height=(UINT16)st.HeightInTiles;all.Depth=1;
        CK(c->UpdateTileMappings(t,1,&at,&all,pool,nt,fl2.data(),map.data(),cnt.data(),0));
        std::vector<char> done(u);for(UINT i=0;i<nt;i++){if(done[map[i]])continue;done[map[i]]=1;at.X=i%st.WidthInTiles;at.Y=i/st.WidthInTiles;D3D11_TILE_REGION_SIZE one{};one.NumTiles=1;c->UpdateTiles(t,&at,&one,data[map[i]].data(),0);}
        if(has("barrier"))c->TiledResourceBarrier(t,t);if(has("hold"))keep.push_back(pool);else pool->Release();tiled.push_back(t);
        ID3D11ShaderResourceView* a;CK(d->CreateShaderResourceView(p,0,&a));sv[0].push_back(a);CK(d->CreateShaderResourceView(t,0,&a));sv[1].push_back(a);
    }
    const UINT RW=1280,RH=800;D3D11_TEXTURE2D_DESC rd{};rd.Width=RW;rd.Height=RH;rd.MipLevels=1;rd.ArraySize=1;rd.Format=DXGI_FORMAT_R8G8B8A8_UNORM;rd.SampleDesc.Count=1;rd.BindFlags=D3D11_BIND_RENDER_TARGET;ID3D11Texture2D *rt,*stg;CK(d->CreateTexture2D(&rd,0,&rt));ID3D11RenderTargetView* rtv;CK(d->CreateRenderTargetView(rt,0,&rtv));rd.BindFlags=0;rd.Usage=D3D11_USAGE_STAGING;rd.CPUAccessFlags=D3D11_CPU_ACCESS_READ;CK(d->CreateTexture2D(&rd,0,&stg));
    ID3DBlob *vb,*pb,*e;CK(D3DCompile(SRC,strlen(SRC),0,0,0,"vs","vs_5_0",0,0,&vb,&e));CK(D3DCompile(SRC,strlen(SRC),0,0,0,"ps","ps_5_0",0,0,&pb,&e));ID3D11VertexShader* vs;ID3D11PixelShader* ps;CK(d->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),0,&vs));CK(d->CreatePixelShader(pb->GetBufferPointer(),pb->GetBufferSize(),0,&ps));
    D3D11_SAMPLER_DESC smp{};smp.Filter=D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;smp.AddressU=smp.AddressV=smp.AddressW=has("wrap")?D3D11_TEXTURE_ADDRESS_WRAP:D3D11_TEXTURE_ADDRESS_CLAMP;smp.MaxLOD=100;ID3D11SamplerState* ss;CK(d->CreateSamplerState(&smp,&ss));D3D11_BUFFER_DESC cbd{16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0};ID3D11Buffer* cb;CK(d->CreateBuffer(&cbd,0,&cb));
    D3D11_VIEWPORT vp{0,0,(float)RW,(float)RH,0,1};c->RSSetViewports(1,&vp);c->VSSetShader(vs,0,0);c->PSSetShader(ps,0,0);c->VSSetConstantBuffers(0,1,&cb);c->PSSetSamplers(0,1,&ss);c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);c->OMSetRenderTargets(1,&rtv,0);
    size_t diff=0;std::vector<uint8_t> img[2];
    for(int f=0;f<frames;f++)for(int k=0;k<2;k++){
        int i=f%count;float s=0.3f+(f*37%100)/50.f,u[4]={s,s,(f*13%50)/100.f-0.2f,(f*29%50)/100.f-0.2f};c->UpdateSubresource(cb,0,0,u,0,0);c->PSSetShaderResources(0,1,&sv[k][i]);c->Draw(4,0);
        c->CopyResource(stg,rt);D3D11_MAPPED_SUBRESOURCE m;CK(c->Map(stg,0,D3D11_MAP_READ,0,&m));img[k].resize(RW*RH*4);for(UINT y=0;y<RH;y++)memcpy(&img[k][(size_t)y*RW*4],(uint8_t*)m.pData+(size_t)y*m.RowPitch,RW*4);c->Unmap(stg,0);
        if(k)for(size_t q=0;q<img[0].size();q+=4)if(memcmp(&img[0][q],&img[1][q],4))diff++;}
    printf("%s tier %d, 텍스처 %d장(칸 %u 중 함께 쓰는 것 %u), 그림 %d번:%s 다른 픽셀 %zu, 장치 0x%08lx\n",v[1],(int)o1.TiledResourcesTier,count,total,shared,frames,o.c_str(),diff,(unsigned long)d->GetDeviceRemovedReason());return 0;}
