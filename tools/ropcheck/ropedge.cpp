// GPU 가 실수를 8비트 색으로 바꾸는 규칙 확인: 0~1 의 모든 float 를 색 하나씩 써서, 규칙대로 미리 반올림한 값과 견준다
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <cstdio>
#include <cstring>
#include <string>
#pragma comment(lib,"d3d11.lib")
#pragma comment(lib,"d3dcompiler.lib")
static const UINT N=4096;
int main(int argc,char** argv)
{
    SetConsoleOutputCP(65001); setvbuf(stdout,nullptr,_IONBF,0); const bool warp=argc>1 && !strcmp(argv[1],"warp"); ID3D11Device* dev; ID3D11DeviceContext* ctx; D3D_FEATURE_LEVEL fl=D3D_FEATURE_LEVEL_11_0;
    if(FAILED(D3D11CreateDevice(nullptr,warp?D3D_DRIVER_TYPE_WARP:D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&fl,1,D3D11_SDK_VERSION,&dev,nullptr,&ctx))) return 1;
    const auto comp=[&](const std::string& s,const char* t) { ID3DBlob *b=nullptr,*e=nullptr; if(FAILED(D3DCompile(s.data(),s.size(),"r",nullptr,nullptr,"main",t,D3DCOMPILE_OPTIMIZATION_LEVEL3|D3DCOMPILE_IEEE_STRICTNESS,0,&b,&e))) { printf("%s\n",(char*)e->GetBufferPointer()); exit(1); } return b; };
    auto vb=comp("float4 main(uint i:SV_VertexID):SV_POSITION{float2 u=float2((i<<1)&2,i&2);return float4(u.x*2-1,1-u.y*2,0,1);}","vs_4_0"); ID3D11VertexShader* vs; dev->CreateVertexShader(vb->GetBufferPointer(),vb->GetBufferSize(),nullptr,&vs);
    const std::string head="cbuffer C:register(b0){uint first;uint3 z;} float4 F(float4 p){uint i=first+((uint)p.y*4096+(uint)p.x)*4;return asfloat(uint4(i,i+1,i+2,i+3));}\n";
    const char* rule[]={"float4 Q(float4 f){return floor(f*255+0.5);}",
        "float4 H(float4 f){float4 c=asfloat((asuint(f)&0x7f800000)+(13u<<23));return (f+c)-c;} float4 Q(float4 f){return floor(H(f)*255+0.5);}"};
    D3D11_TEXTURE2D_DESC d={N,N,1,1,DXGI_FORMAT_R8G8B8A8_UNORM,{1,0},D3D11_USAGE_DEFAULT,D3D11_BIND_RENDER_TARGET,0,0}; ID3D11Texture2D *t,*s; dev->CreateTexture2D(&d,nullptr,&t); ID3D11RenderTargetView* r; dev->CreateRenderTargetView(t,nullptr,&r); d.Usage=D3D11_USAGE_STAGING; d.BindFlags=0; d.CPUAccessFlags=D3D11_CPU_ACCESS_READ; dev->CreateTexture2D(&d,nullptr,&s);
    ID3D11Buffer* cb; D3D11_BUFFER_DESC bd={16,D3D11_USAGE_DEFAULT,D3D11_BIND_CONSTANT_BUFFER,0,0,0}; dev->CreateBuffer(&bd,nullptr,&cb); D3D11_VIEWPORT v={0,0,(float)N,(float)N,0,1}; ctx->RSSetViewports(1,&v); ctx->VSSetShader(vs,nullptr,0); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); ctx->PSSetConstantBuffers(0,1,&cb); ctx->OMSetRenderTargets(1,&r,nullptr);
    ID3D11PixelShader* ps[3]; { auto b=comp(head+"float4 main(float4 p:SV_Position):SV_Target{return F(p);}","ps_4_0"); dev->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&ps[0]); } for(int k=0;k<2;k++) { auto b=comp(head+rule[k]+"float4 main(float4 p:SV_Position):SV_Target{return Q(F(p))/255;}","ps_4_0"); dev->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),nullptr,&ps[1+k]); }
    // 경계 재기: k 와 k+1 사이가 바뀌는 float 를 찾는다(단조라고 보고, 바뀌는 자리가 하나인지도 센다)
    FILE* fo=fopen(warp?"edges-warp.txt":"edges.txt","w"); std::string got; D3D11_MAPPED_SUBRESOURCE m; unsigned odd=0;
    for(int k=0;k<255;k++)
    {
        const float mid=(k+0.5f)/255; UINT b; memcpy(&b,&mid,4); const UINT n=N*N*4, at=b-n/2; const UINT c[4]={at,0,0,0}; ctx->UpdateSubresource(cb,0,nullptr,c,0,0); ctx->PSSetShader(ps[0],nullptr,0); ctx->Draw(3,0); ctx->CopyResource(s,t); ctx->Map(s,0,D3D11_MAP_READ,0,&m); got.resize(n); for(UINT y=0;y<N;y++) memcpy(&got[(size_t)y*N*4],(char*)m.pData+(size_t)y*m.RowPitch,N*4); ctx->Unmap(s,0);
        // 중간에서 가까운 바뀜을 찾는다
        long lo=-1; unsigned changes=0; for(UINT i=1;i<n;i++) if((unsigned char)got[i]!=(unsigned char)got[i-1] && ((unsigned char)got[i-1]==k || (unsigned char)got[i]==k+1)) { if(labs((long)i-(long)n/2)<labs(lo-(long)n/2) || lo<0) lo=(long)i; if((unsigned char)got[i-1]<=k && (unsigned char)got[i]>k) changes++; else if((unsigned char)got[i-1]>k && (unsigned char)got[i]<=k) odd++; }
        const UINT e=at+(UINT)lo; float f; memcpy(&f,&e,4); fprintf(fo,"%d %08x %.10g %.7f %u\n",k,e,f,(double)f*255-k,changes);
    }
    fclose(fo); printf("거꾸로 바뀐 자리 %u\n",odd); }
