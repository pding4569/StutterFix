// Offline BC7 hardware oracle and WIC PNG loading. No window, game, or external libraries.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstdint>
#include <cstdio>
using Microsoft::WRL::ComPtr;
static ComPtr<ID3D11Device> device;
static ComPtr<ID3D11DeviceContext> context;
static ComPtr<ID3D11ComputeShader> shader;
static char adapter[256];
#define API extern "C" __declspec(dllexport)
#define CHECK(call) do { HRESULT hr_=(call); if(FAILED(hr_))return (int)hr_; } while(0)
API const char* bc7lab_adapter() {return adapter;}
API int bc7lab_init(int forceWarp)
{
    context.Reset();shader.Reset();device.Reset();
    D3D_FEATURE_LEVEL levels[]={D3D_FEATURE_LEVEL_11_0}, level;
    HRESULT hr=D3D11CreateDevice(nullptr,forceWarp?D3D_DRIVER_TYPE_WARP:D3D_DRIVER_TYPE_HARDWARE,nullptr,0,levels,1,D3D11_SDK_VERSION,&device,&level,&context);
    if(FAILED(hr)&&!forceWarp) hr=D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_WARP,nullptr,0,levels,1,D3D11_SDK_VERSION,&device,&level,&context);
    if(FAILED(hr))return (int)hr;
    ComPtr<IDXGIDevice> dxgi;ComPtr<IDXGIAdapter> gpu;
    CHECK(device.As(&dxgi));CHECK(dxgi->GetAdapter(&gpu));DXGI_ADAPTER_DESC desc{};CHECK(gpu->GetDesc(&desc));
    WideCharToMultiByte(CP_UTF8,0,desc.Description,-1,adapter,sizeof adapter,nullptr,nullptr);
    const char code[]="Texture2D<float4> src:register(t0);RWTexture2D<uint4> dst:register(u0);[numthreads(8,8,1)]void main(uint3 p:SV_DispatchThreadID){uint w,h;dst.GetDimensions(w,h);if(p.x<w&&p.y<h)dst[p.xy]=(uint4)round(saturate(src.Load(int3(p.xy,0)))*255.0);}";
    ComPtr<ID3DBlob> blob,errors;
    CHECK(D3DCompile(code,sizeof(code)-1,nullptr,nullptr,nullptr,"main","cs_5_0",D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&blob,&errors));
    CHECK(device->CreateComputeShader(blob->GetBufferPointer(),blob->GetBufferSize(),nullptr,&shader));
    return 0;
}
// rgbaControl=0: BC7_UNORM. =1: RGBA8_UNORM control through precisely the same shader/readback.
API int bc7lab_gpu(const uint8_t* src,int w,int h,int rgbaControl,const uint8_t* expected,int64_t* different,int* maxDelta)
{
    if(!device||w<=0||h<=0||w>16384||h>16384)return E_INVALIDARG;
    D3D11_TEXTURE2D_DESC td{};td.Width=w;td.Height=h;td.MipLevels=1;td.ArraySize=1;td.SampleDesc.Count=1;
    td.Format=rgbaControl?DXGI_FORMAT_R8G8B8A8_UNORM:DXGI_FORMAT_BC7_UNORM;td.Usage=D3D11_USAGE_IMMUTABLE;td.BindFlags=D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA data{};data.pSysMem=src;data.SysMemPitch=rgbaControl?w*4:((w+3)/4)*16;
    ComPtr<ID3D11Texture2D> input,output,staging;ComPtr<ID3D11ShaderResourceView> srv;ComPtr<ID3D11UnorderedAccessView> uav;
    CHECK(device->CreateTexture2D(&td,&data,&input));CHECK(device->CreateShaderResourceView(input.Get(),nullptr,&srv));
    td.Format=DXGI_FORMAT_R8G8B8A8_UINT;td.Usage=D3D11_USAGE_DEFAULT;td.BindFlags=D3D11_BIND_UNORDERED_ACCESS;
    CHECK(device->CreateTexture2D(&td,nullptr,&output));CHECK(device->CreateUnorderedAccessView(output.Get(),nullptr,&uav));
    td.Usage=D3D11_USAGE_STAGING;td.BindFlags=0;td.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    CHECK(device->CreateTexture2D(&td,nullptr,&staging));
    ID3D11ShaderResourceView* sr=srv.Get();ID3D11UnorderedAccessView* ua=uav.Get();
    context->CSSetShader(shader.Get(),nullptr,0);context->CSSetShaderResources(0,1,&sr);context->CSSetUnorderedAccessViews(0,1,&ua,nullptr);
    context->Dispatch((w+7)/8,(h+7)/8,1);
    sr=nullptr;ua=nullptr;context->CSSetShaderResources(0,1,&sr);context->CSSetUnorderedAccessViews(0,1,&ua,nullptr);
    context->CopyResource(staging.Get(),output.Get());D3D11_MAPPED_SUBRESOURCE map{};
    CHECK(context->Map(staging.Get(),0,D3D11_MAP_READ,0,&map));
    *different=0;*maxDelta=0;
    for(int y=0;y<h;y++)for(int x=0;x<w*4;x++) {
        int d=(int)((const uint8_t*)map.pData)[(size_t)y*map.RowPitch+x]-(int)expected[(size_t)y*w*4+x];d=d<0?-d:d;
        if(d){(*different)++;*maxDelta=std::max(*maxDelta,d);}
    }
    context->Unmap(staging.Get(),0);return 0;
}
API int bc7lab_png(const wchar_t* file,int* w,int* h,uint8_t* rgba,int capacity)
{
    struct Apartment {
        HRESULT result=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
        ~Apartment(){if(SUCCEEDED(result))CoUninitialize();}
    } apartment;
    if(FAILED(apartment.result)&&apartment.result!=RPC_E_CHANGED_MODE)return (int)apartment.result;
    ComPtr<IWICImagingFactory> factory;ComPtr<IWICBitmapDecoder> decoder;ComPtr<IWICBitmapFrameDecode> frame;ComPtr<IWICFormatConverter> convert;
    CHECK(CoCreateInstance(CLSID_WICImagingFactory,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&factory)));
    CHECK(factory->CreateDecoderFromFilename(file,nullptr,GENERIC_READ,WICDecodeMetadataCacheOnDemand,&decoder));
    CHECK(decoder->GetFrame(0,&frame));UINT width,height;CHECK(frame->GetSize(&width,&height));*w=(int)width;*h=(int)height;
    if(!rgba)return 0;
    if((uint64_t)width*height*4>(uint64_t)capacity)return E_INVALIDARG;
    CHECK(factory->CreateFormatConverter(&convert));
    CHECK(convert->Initialize(frame.Get(),GUID_WICPixelFormat32bppRGBA,WICBitmapDitherTypeNone,nullptr,0,WICBitmapPaletteTypeCustom));
    CHECK(convert->CopyPixels(nullptr,width*4,capacity,rgba));return 0;
}
