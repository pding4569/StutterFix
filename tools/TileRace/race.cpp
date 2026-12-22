// 칸 텍스처 만들기(작업 스레드)와 칸 잇기(렌더 스레드)를 동시에 돌려 드라이버 교착을 재현한다.
// race.exe <방식> <초>: 0 잠금 없음, 1 칸 관련 호출만 서로 잠금, 2 칸 텍스처 만들기도 렌더 스레드에서
#define NOMINMAX
#include <windows.h>
#include <d3d11_2.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstdlib>
#include <vector>
#include <thread>
#include <mutex>
#include <atomic>
#include <deque>
using Microsoft::WRL::ComPtr;
struct J{ComPtr<ID3D11Texture2D> t;ComPtr<ID3D11Buffer> p;UINT n,nx,ny;};
int main(int c,char** v){
    int mode=atoi(v[1]);double secs=atof(v[2]);ComPtr<ID3D11Device> d0;ComPtr<ID3D11DeviceContext> x0;D3D_FEATURE_LEVEL fl=D3D_FEATURE_LEVEL_11_1;
    if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&fl,1,D3D11_SDK_VERSION,&d0,nullptr,&x0)))return 1;ComPtr<ID3D11DeviceContext2> x;x0.As(&x);
    std::mutex q,drv;std::deque<J> jobs;std::atomic<bool> stop{false};std::atomic<long> made{0},plain{0},filled{0};std::vector<char> px(4096*2048,3);std::vector<char> tile(65536,5);
    auto make=[&](J& j,UINT w,UINT h)->bool{D3D11_TEXTURE2D_DESC td{};td.Width=w;td.Height=h;td.MipLevels=1;td.ArraySize=1;td.Format=DXGI_FORMAT_BC7_UNORM;td.SampleDesc.Count=1;td.BindFlags=D3D11_BIND_SHADER_RESOURCE;td.MiscFlags=D3D11_RESOURCE_MISC_TILED;
        if(FAILED(d0->CreateTexture2D(&td,nullptr,&j.t)))return false;j.nx=(w+255)/256;j.ny=(h+255)/256;j.n=j.nx*j.ny;D3D11_BUFFER_DESC b{};b.ByteWidth=65536*8;b.MiscFlags=D3D11_RESOURCE_MISC_TILE_POOL;return SUCCEEDED(d0->CreateBuffer(&b,nullptr,&j.p));};
    std::thread worker([&]{unsigned r=1;while(!stop){r=r*1103515245+12345;UINT w=1024+(r>>16)%16*256,h=1024+(r>>20)%16*256;J j;
        if(mode==2){j.nx=w;j.ny=h;j.n=0;}else if(mode==1||mode==3){std::lock_guard<std::mutex> g(drv);if(!make(j,w,h))continue;}else if(!make(j,w,h))continue;
        made++;{std::lock_guard<std::mutex> g(q);jobs.push_back(j);}while(!stop){{std::lock_guard<std::mutex> g(q);if(jobs.size()<8)break;}SwitchToThread();}}});
    auto pl=[&]{while(!stop){D3D11_TEXTURE2D_DESC td{};td.Width=2048;td.Height=2048;td.MipLevels=1;td.ArraySize=1;td.Format=DXGI_FORMAT_BC7_UNORM;td.SampleDesc.Count=1;td.BindFlags=D3D11_BIND_SHADER_RESOURCE;D3D11_SUBRESOURCE_DATA s{px.data(),2048*4,0};ComPtr<ID3D11Texture2D> t;if(SUCCEEDED(d0->CreateTexture2D(&td,&s,&t)))plain++;}};std::thread other(pl),other2(pl),other3(pl);
    std::thread render([&]{while(!stop){J j;{std::lock_guard<std::mutex> g(q);if(!jobs.empty()){j=jobs.front();jobs.pop_front();}}if(!j.nx){SwitchToThread();continue;}
        if(mode==2){UINT w=j.nx,h=j.ny;if(!make(j,w,h))continue;}
        std::vector<UINT> f(j.n,D3D11_TILE_RANGE_REUSE_SINGLE_TILE),o(j.n),cn(j.n,1);for(UINT i=0;i<j.n;i++)o[i]=i%8;D3D11_TILED_RESOURCE_COORDINATE a{};D3D11_TILE_REGION_SIZE all{};all.NumTiles=j.n;all.bUseBox=TRUE;all.Width=j.nx;all.Height=(UINT16)j.ny;all.Depth=1;
        std::unique_lock<std::mutex> g3(drv,std::defer_lock);if(mode==3)g3.lock();
        {std::unique_lock<std::mutex> g(drv,std::defer_lock);if(mode==1)g.lock();x->UpdateTileMappings(j.t.Get(),1,&a,&all,j.p.Get(),j.n,f.data(),o.data(),cn.data(),0);}
        for(UINT i=0;i<8;i++){a.X=i%j.nx;a.Y=i/j.nx;D3D11_TILE_REGION_SIZE one{};one.NumTiles=1;x->UpdateTiles(j.t.Get(),&a,&one,tile.data(),0);}
        filled++;if((filled&7)==0)x->Flush();if(mode==3){j.t.Reset();j.p.Reset();}}});
    long last=-1;int still=0;double t=0;while(t<secs){Sleep(500);t+=0.5;long n=filled;if(n==last)still++;else still=0;last=n;if(still>=8){printf("mode %d: STUCK after %.1f s, filled %ld made %ld plain %ld\n",mode,t-4,n,(long)made,(long)plain);fflush(stdout);TerminateProcess(GetCurrentProcess(),3);}}
    printf("mode %d: ok %.0f s, filled %ld made %ld plain %ld removed 0x%08lx\n",mode,secs,(long)filled,(long)made,(long)plain,(unsigned long)d0->GetDeviceRemovedReason());fflush(stdout);TerminateProcess(GetCurrentProcess(),0);}
