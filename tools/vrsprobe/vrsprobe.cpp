// 시험 전용: NVIDIA D3D11 가변 셰이딩(VRS)을 게임 카메라 구간에만 걸고, 그 구간의 GPU 시간과
// 픽셀 셰이더 호출 수를 잰다. 배포에 넣지 않는다. NVAPI 헤더·라이브러리 없이 함수 번호로 부른다.
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <cstring>
#include <unordered_map>
#include <string>
#include <algorithm>
#include <vector>
#include <cstdio>
#pragma comment(lib, "d3dcompiler.lib")

struct NvViewportRate { unsigned char enable; int table[16]; };            // NV_D3D11_VIEWPORT_SHADING_RATE_DESC_V1
struct NvViewportsRate { unsigned int version; unsigned int num; NvViewportRate* viewports; };
using QueryFn = void* (__cdecl*)(unsigned);
using InitFn = int(__cdecl*)();
using SetRatesFn = int(__cdecl*)(IUnknown*, NvViewportsRate*);

static SetRatesFn setRates;
static int nvStatus = -999, setStatus = -999;
static ID3D11Device* device;
static ID3D11DeviceContext* context;

struct Slot { ID3D11Query* disjoint; ID3D11Query* t0; ID3D11Query* t1; ID3D11Query* stats; bool busy; };
static Slot slots[128];
static int next, open = -1;
static bool vrsOn;
static CRITICAL_SECTION lock;
static double sumMs, sumPs, sumPrim;
static long long sumPairs, dropped;

// ---- 내용 적응 셰이딩: 직전 프레임(필터 전)의 16x16 칸마다 이웃 픽셀 밝기 차의 최댓값으로 셰이딩 비율을 정한다 ----
struct NvSrrvDesc { unsigned int version; DXGI_FORMAT format; int dimension; UINT mipSlice; UINT firstSlice; UINT arraySize; };
using CreateSrrvFn = int(__cdecl*)(ID3D11Device*, ID3D11Resource*, NvSrrvDesc*, IUnknown**);
using SetSrrvFn = int(__cdecl*)(ID3D11DeviceContext*, IUnknown*);
static CreateSrrvFn createSrrv;
static SetSrrvFn setSrrv;
static ID3D11Texture2D* rateTex;
static ID3D11UnorderedAccessView* rateUav;
static IUnknown* rateView;
static ID3D11ComputeShader* analyze;
static ID3D11Buffer* params;
static UINT rateW, rateH, srcW, srcH;
static float thFine = 12.0f / 255, thMid = 4.0f / 255;
static int adaptStatus = -999;

// 1단: 칸(16x16) 안 이웃 픽셀 밝기 차의 최댓값. 픽셀마다 한 번만 읽는다.
// 2단: 둘레 dilate 칸까지의 최댓값으로 비율을 정한다 (직전 프레임을 쓰므로 움직임 여유).
static const char* kShader =
    "cbuffer P : register(b0) { float thFine; float thMid; uint w; uint h; uint dilate; uint3 pad; };\n"
    "Texture2D<float4> src : register(t0);\n"
    "RWTexture2D<uint> outTex : register(u0);\n"
    "groupshared uint tileMax;\n"
    "float L(uint2 p) { return dot(src.Load(int3(min(p, uint2(w-1,h-1)), 0)).rgb, float3(0.299, 0.587, 0.114)); }\n"
    "[numthreads(16,16,1)] void grad(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID, uint idx : SV_GroupIndex) {\n"
    "  if (idx == 0) tileMax = 0; GroupMemoryBarrierWithGroupSync();\n"
    "  uint2 p = gid.xy * 16 + tid.xy; float c = L(p);\n"
    "  float g = max(abs(L(p + uint2(1,0)) - c), abs(L(p + uint2(0,1)) - c));\n"
    "  InterlockedMax(tileMax, (uint)(saturate(g) * 65535)); GroupMemoryBarrierWithGroupSync();\n"
    "  if (idx == 0) outTex[gid.xy] = tileMax; }\n"
    "Texture2D<uint> grads : register(t0);\n"
    "[numthreads(8,8,1)] void pick(uint3 id : SV_DispatchThreadID) {\n"
    "  uint gw, gh; grads.GetDimensions(gw, gh); uint g = 0; int d = (int)dilate;\n"
    "  [loop] for (int y = -d; y <= d; y++) [loop] for (int x = -d; x <= d; x++)\n"
    "    g = max(g, grads.Load(int3(clamp(int2(id.xy) + int2(x, y), int2(0,0), int2(gw-1, gh-1)), 0)));\n"
    "  float v = g / 65535.0; outTex[id.xy] = v > thFine ? 0 : (v > thMid ? 1 : 2); }\n";

static ID3D11Texture2D* gradTex;
static ID3D11UnorderedAccessView* gradUav;
static ID3D11ShaderResourceView* gradSrv;
static ID3D11ComputeShader* pick;
static unsigned int thDilate = 1;

static bool Compile(const char* entry, ID3D11ComputeShader** out)
{
    ID3DBlob* code = nullptr; ID3DBlob* err = nullptr;
    HRESULT hr = D3DCompile(kShader, strlen(kShader), nullptr, nullptr, nullptr, entry, "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &err);
    if (err) { OutputDebugStringA(static_cast<const char*>(err->GetBufferPointer())); err->Release(); }
    if (FAILED(hr)) return false;
    hr = device->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, out);
    code->Release();
    return SUCCEEDED(hr);
}

static bool InitAdapt(ID3D11Resource* color)
{
    ID3D11Texture2D* t = nullptr;
    if (FAILED(color->QueryInterface(&t))) return false;
    D3D11_TEXTURE2D_DESC cd; t->GetDesc(&cd); t->Release();
    UINT w = (cd.Width + 15) / 16, h = (cd.Height + 15) / 16;
    srcW = cd.Width; srcH = cd.Height;
    if (!createSrrv)
    {
        HMODULE m = GetModuleHandleW(L"nvapi64.dll");
        QueryFn q = reinterpret_cast<QueryFn>(GetProcAddress(m, "nvapi_QueryInterface"));
        createSrrv = reinterpret_cast<CreateSrrvFn>(q(0x99ca2dff));
        setSrrv = reinterpret_cast<SetSrrvFn>(q(0x1b0c2f83));
        if (!createSrrv || !setSrrv) return false;
    }
    if (!analyze || !pick)
    {
        if (!Compile("grad", &analyze)) { adaptStatus = -2001; return false; }
        if (!Compile("pick", &pick)) { adaptStatus = -2002; return false; }
        D3D11_BUFFER_DESC bd = { 32, D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0 };
        if (FAILED(device->CreateBuffer(&bd, nullptr, &params))) { adaptStatus = -2003; return false; }
    }
    if (rateTex && rateW == w && rateH == h) return true;
    if (rateView) { rateView->Release(); rateView = nullptr; }
    if (rateUav) { rateUav->Release(); rateUav = nullptr; }
    if (rateTex) { rateTex->Release(); rateTex = nullptr; }
    if (gradSrv) { gradSrv->Release(); gradSrv = nullptr; }
    if (gradUav) { gradUav->Release(); gradUav = nullptr; }
    if (gradTex) { gradTex->Release(); gradTex = nullptr; }
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1; d.Format = DXGI_FORMAT_R8_UINT; d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;
    if (FAILED(device->CreateTexture2D(&d, nullptr, &rateTex))) { adaptStatus = -2004; return false; }
    if (FAILED(device->CreateUnorderedAccessView(rateTex, nullptr, &rateUav))) { adaptStatus = -2005; return false; }
    d.Format = DXGI_FORMAT_R16_UINT;
    if (FAILED(device->CreateTexture2D(&d, nullptr, &gradTex)) || FAILED(device->CreateUnorderedAccessView(gradTex, nullptr, &gradUav))
        || FAILED(device->CreateShaderResourceView(gradTex, nullptr, &gradSrv))) { adaptStatus = -2007; return false; }
    d.Format = DXGI_FORMAT_R8_UINT;
    const UINT zero[4] = {};
    context->ClearUnorderedAccessViewUint(rateUav, zero);
    NvSrrvDesc vd = {};
    vd.version = static_cast<unsigned int>(sizeof(NvSrrvDesc) | (1u << 16));
    vd.format = DXGI_FORMAT_R8_UINT;
    vd.dimension = 4;   // NV_SRRV_DIMENSION_TEXTURE2D
    adaptStatus = createSrrv(device, rateTex, &vd, &rateView);
    if (adaptStatus != 0) return false;
    rateW = w; rateH = h;
    return true;
}

static void Analyze()
{
    ID3D11RenderTargetView* rtv = nullptr; ID3D11DepthStencilView* dsv = nullptr;
    context->OMGetRenderTargets(1, &rtv, &dsv);
    if (!rtv) { if (dsv) dsv->Release(); return; }
    D3D11_RENDER_TARGET_VIEW_DESC rd; rtv->GetDesc(&rd);
    ID3D11Resource* res = nullptr; rtv->GetResource(&res);
    static ID3D11Resource* srvFor; static ID3D11ShaderResourceView* srv;
    if (res != srvFor)
    {
        if (srv) { srv->Release(); srv = nullptr; }
        D3D11_SHADER_RESOURCE_VIEW_DESC sd = {};
        sd.Format = rd.Format; sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
        if (FAILED(device->CreateShaderResourceView(res, &sd, &srv))) { adaptStatus = -2006; srv = nullptr; }
        srvFor = res;
    }
    if (srv)
    {
        ID3D11ComputeShader* oldCs = nullptr; ID3D11ShaderResourceView* oldSrv = nullptr; ID3D11UnorderedAccessView* oldUav = nullptr; ID3D11Buffer* oldCb = nullptr;
        context->CSGetShader(&oldCs, nullptr, nullptr);
        context->CSGetShaderResources(0, 1, &oldSrv);
        context->CSGetUnorderedAccessViews(0, 1, &oldUav);
        context->CSGetConstantBuffers(0, 1, &oldCb);
        context->OMSetRenderTargets(0, nullptr, nullptr);
        struct { float a, b; UINT w, h, d, pad[3]; } c = { thFine, thMid, srcW, srcH, thDilate, {} };
        context->UpdateSubresource(params, 0, nullptr, &c, 0, 0);
        context->CSSetConstantBuffers(0, 1, &params);
        context->CSSetShader(analyze, nullptr, 0);
        context->CSSetShaderResources(0, 1, &srv);
        context->CSSetUnorderedAccessViews(0, 1, &gradUav, nullptr);
        context->Dispatch(rateW, rateH, 1);
        ID3D11ShaderResourceView* noSrv = nullptr; ID3D11UnorderedAccessView* noUav = nullptr;
        context->CSSetUnorderedAccessViews(0, 1, &noUav, nullptr);
        context->CSSetShaderResources(0, 1, &noSrv);
        context->CSSetShader(pick, nullptr, 0);
        context->CSSetShaderResources(0, 1, &gradSrv);
        context->CSSetUnorderedAccessViews(0, 1, &rateUav, nullptr);
        context->Dispatch((rateW + 7) / 8, (rateH + 7) / 8, 1);
        context->CSSetUnorderedAccessViews(0, 1, &noUav, nullptr);
        context->CSSetShaderResources(0, 1, &oldSrv);
        context->CSSetUnorderedAccessViews(0, 1, &oldUav, nullptr);
        context->CSSetShader(oldCs, nullptr, 0);
        context->CSSetConstantBuffers(0, 1, &oldCb);
        context->OMSetRenderTargets(1, &rtv, dsv);
        if (oldCs) oldCs->Release(); if (oldSrv) oldSrv->Release(); if (oldUav) oldUav->Release(); if (oldCb) oldCb->Release();
    }
    res->Release(); rtv->Release(); if (dsv) dsv->Release();
}

static bool InitNv()
{
    if (setRates) return true;
    HMODULE m = LoadLibraryExW(L"nvapi64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!m) { nvStatus = -1000; return false; }
    QueryFn q = reinterpret_cast<QueryFn>(GetProcAddress(m, "nvapi_QueryInterface"));
    if (!q) { nvStatus = -1001; return false; }
    InitFn init = reinterpret_cast<InitFn>(q(0x0150e828));
    nvStatus = init ? init() : -1002;
    if (nvStatus != 0) return false;
    setRates = reinterpret_cast<SetRatesFn>(q(0x34f7938f));
    return setRates != nullptr;
}

static void SetRate(int rate, bool adaptive = false)   // rate: NV_PIXEL_SHADING_RATE, 0 = 끔
{
    NvViewportRate v[16] = {};
    for (int i = 0; i < 16; i++)
    {
        v[i].enable = rate != 0 || adaptive;
        for (int k = 0; k < 16; k++) v[i].table[k] = rate != 0 ? rate : 5;   // 5 = 픽셀마다 1번
        if (adaptive) { v[i].table[0] = 5; v[i].table[1] = 8; v[i].table[2] = 11; }
    }
    NvViewportsRate d;
    d.version = static_cast<unsigned int>(sizeof(NvViewportsRate) | (1u << 16));
    d.num = 16;
    d.viewports = v;
    setStatus = setRates(context, &d);
}

static void Collect(Slot& s)
{
    if (!s.busy) return;
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj;
    UINT64 a, b;
    D3D11_QUERY_DATA_PIPELINE_STATISTICS ps;
    if (context->GetData(s.disjoint, &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return;
    if (context->GetData(s.t0, &a, sizeof(a), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return;
    if (context->GetData(s.t1, &b, sizeof(b), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return;
    if (context->GetData(s.stats, &ps, sizeof(ps), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return;
    s.busy = false;
    if (dj.Disjoint || dj.Frequency == 0) return;
    EnterCriticalSection(&lock);
    sumMs += 1000.0 * static_cast<double>(b - a) / static_cast<double>(dj.Frequency);
    sumPs += static_cast<double>(ps.PSInvocations);
    sumPrim += static_cast<double>(ps.CPrimitives);
    sumPairs++;
    LeaveCriticalSection(&lock);
}

static bool Make(Slot& s)
{
    if (s.disjoint) return true;
    D3D11_QUERY_DESC d = {};
    d.Query = D3D11_QUERY_TIMESTAMP_DISJOINT; if (FAILED(device->CreateQuery(&d, &s.disjoint))) return false;
    d.Query = D3D11_QUERY_TIMESTAMP; if (FAILED(device->CreateQuery(&d, &s.t0)) || FAILED(device->CreateQuery(&d, &s.t1))) return false;
    d.Query = D3D11_QUERY_PIPELINE_STATISTICS; return SUCCEEDED(device->CreateQuery(&d, &s.stats));
}

#include "stackblend.inl"
#include "twores.inl"
#include "callstat.inl"
#include "bracket.inl"

static void OpenSlot()
{
    Slot& s = slots[next];
    open = -1;
    if (!s.busy && Make(s))
    {
        context->Begin(s.disjoint); context->End(s.t0); context->Begin(s.stats);
        open = next; next = (next + 1) % 128;
    }
    else dropped++;
}

static void CloseSlot()
{
    if (open < 0) return;
    Slot& s = slots[open];
    context->End(s.stats); context->End(s.t1); context->End(s.disjoint);
    s.busy = true; open = -1;
}

static void __stdcall Event(int id, void* data)
{
    if (!context)
    {
        if (!data) return;
        static_cast<ID3D11Resource*>(data)->GetDevice(&device);
        if (!device) return;
        device->GetImmediateContext(&context);
    }
    for (Slot& s : slots) Collect(s);
    if (id != 300 && id != 301) StackKeep();
    if (id == 300 || id == 301) { StackHook(id == 300, static_cast<ID3D11Resource*>(data)); return; }
    if (id >= 100 && id < 200)
    {
        int rate = id == 101 ? 8 : id == 102 ? 11 : id == 103 ? 6 : 0;   // 2x2, 4x4, 2x1
        vrsOn = false;
        if (rate != 0 && InitNv()) { SetRate(rate); vrsOn = true; }
        if (id == 110 && data && InitNv() && InitAdapt(static_cast<ID3D11Resource*>(data)))
        {
            setSrrv(context, rateView);
            SetRate(0, true); vrsOn = true;
        }
        OpenSlot();
    }
    else if (id == 200 || id == 201)
    {
        if (vrsOn) { SetRate(0); if (setSrrv) setSrrv(context, nullptr); vrsOn = false; }
        if (id == 201 && analyze && pick && rateUav) Analyze();   // 분석 비용도 GPU 시간에 포함
        CloseSlot();
    }
    // 두 배율 그리기: 400 = 본 카메라 시작, 401 = 본 카메라 끝, 402/404 = 다른 카메라 끝/시작(재기만), 403 = 칸 세기
    else if (id == 400) { OpenSlot(); TwoBegin(); }
    else if (id == 401) { TwoEnd(); CloseSlot(); }
    else if (id == 402) CloseSlot();
    else if (id == 404) OpenSlot();
    else if (id == 410) CallStat(true);
    else if (id == 411) CallStat(false);
    else if (id == 403) TwoCount();
    else if (id == 430) BkBegin();
    else if (id == 431) BkEnd();
}

extern "C" __declspec(dllexport) void* __stdcall vrs_event_func()
{
    static bool ready = false;
    if (!ready) { InitializeCriticalSection(&lock); InitializeCriticalSection(&tSmallLock); ready = true; }
    return reinterpret_cast<void*>(&Event);
}

extern "C" __declspec(dllexport) void __stdcall vrs_thresholds(float fine, float mid, int dilate) { thFine = fine; thMid = mid; thDilate = static_cast<unsigned int>(dilate); }
extern "C" __declspec(dllexport) int __stdcall vrs_adapt_status() { return adaptStatus; }

extern "C" __declspec(dllexport) void __stdcall vrs_read(double* out6)
{
    EnterCriticalSection(&lock);
    out6[0] = sumMs; out6[1] = sumPs; out6[2] = static_cast<double>(sumPairs);
    out6[3] = nvStatus; out6[4] = setStatus; out6[5] = sumPrim;
    sumMs = sumPs = sumPrim = 0; sumPairs = 0;
    LeaveCriticalSection(&lock);
}
