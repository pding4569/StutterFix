// 시험 전용: 같은 텍스처의 옅은 겹 묶음을 픽셀 셰이더 한 번에 원래 순서로 합성한다.
// 게임 쪽에서 원본 겹을 끄고 표시용 스프라이트(고유 텍스처) 한 장을 같은 순서 자리에 두면,
// 그 그리기를 가로채 칸마다 사각형을 그리고 겹마다 8비트 반올림을 따라 한 값을 한 번만 쓴다.
#include <vector>

struct StackLayer { float u[4]; float v[4]; float color[4]; };
struct StackTile { UINT x, y, start, count; };

static std::vector<StackLayer> sLayers;
static std::vector<StackTile> sTiles;
static std::vector<UINT> sIndices;
static struct { float w, h, tileSize, flags; } sParams;
static void* sSpritePtr;
static int sFilter = 1, sAniso = 1;
static float sMipBias;
static bool sDirty;
static ID3D11Resource* sMarker;
static volatile long sReplaced;
static volatile long sSeen[4], sCalls[4];   // 0 DrawIndexed, 1 DrawIndexedInstanced, 2 Draw, 3 DrawInstanced
static int sStatus;

static ID3D11VertexShader* sVs;
static ID3D11PixelShader* sPs;
static ID3D11Buffer* sLayerBuf; static ID3D11ShaderResourceView* sLayerSrv;
static ID3D11Buffer* sTileBuf; static ID3D11ShaderResourceView* sTileSrv;
static ID3D11Buffer* sIndexBuf; static ID3D11ShaderResourceView* sIndexSrv;
static ID3D11Buffer* sCb;
static ID3D11ShaderResourceView* sSpriteSrv;
static ID3D11SamplerState* sSampler;
static ID3D11Texture2D* sCopy; static ID3D11ShaderResourceView* sCopySrv;
static ID3D11RasterizerState* sRs;
static ID3D11DepthStencilState* sDss;

static const char* kStackShader =
    "struct Layer { float4 u; float4 v; float4 color; };\n"
    "struct Tile { uint x; uint y; uint start; uint count; };\n"
    "cbuffer P : register(b0) { float W; float H; float TS; float Flags; };\n"
    "StructuredBuffer<Tile> Tiles : register(t0);\n"
    "StructuredBuffer<Layer> Layers : register(t1);\n"
    "StructuredBuffer<uint> Indices : register(t2);\n"
    "Texture2D<float4> Sprite : register(t3);\n"
    "Texture2D<float4> Dst : register(t4);\n"
    "SamplerState Smp : register(s0);\n"
    "struct V { float4 pos : SV_Position; nointerpolation uint2 range : R; };\n"
    "V vs(uint id : SV_VertexID) {\n"
    "  Tile t = Tiles[id / 6]; uint c = id % 6;\n"
    "  float2 q = float2(c == 1 || c == 2 || c == 4, c == 2 || c == 4 || c == 5);\n"
    "  float2 px = float2(t.x, t.y) + q * TS;\n"
    "  V o; o.pos = float4(px.x / W * 2 - 1, 1 - px.y / H * 2, 0, 1); o.range = uint2(t.start, t.count); return o; }\n"
    "float4 ps(V i) : SV_Target {\n"
    "  float2 p = i.pos.xy; float4 dst = Dst.Load(int3(p, 0));\n"
    "  uint flags = (uint)Flags; bool straight = flags & 1, quantSrc = flags & 2;\n"
    "  [loop] for (uint k = 0; k < i.range.y; k++) {\n"
    "    Layer l = Layers[Indices[i.range.x + k]];\n"
    "    float2 uv = float2(l.u.x * p.x + l.u.y * p.y + l.u.z, l.v.x * p.x + l.v.y * p.y + l.v.z);\n"
    "    if (any(uv < 0) || any(uv > 1)) continue;\n"
    "    float4 c = Sprite.SampleGrad(Smp, uv, float2(l.u.x, l.v.x), float2(l.u.y, l.v.y)) * l.color;\n"
    "    if (!straight) c.rgb *= c.a;\n"
    "    if (quantSrc) c = floor(saturate(c) * 255 + 0.5) / 255;\n"
    "    float3 rgb = (straight ? c.rgb * c.a : c.rgb) + dst.rgb * (1 - c.a);\n"
    "    dst = floor(saturate(float4(rgb, c.a + dst.a * (1 - c.a))) * 255 + 0.5) / 255;\n"
    "  }\n"
    "  return dst; }\n";

static bool StackCompile(const char* entry, const char* target, ID3DBlob** out)
{
    ID3DBlob* err = nullptr;
    HRESULT hr = D3DCompile(kStackShader, strlen(kStackShader), nullptr, nullptr, nullptr, entry, target, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, out, &err);
    if (err) { OutputDebugStringA(static_cast<const char*>(err->GetBufferPointer())); err->Release(); }
    return SUCCEEDED(hr);
}

template <class T> static bool StackBuffer(const std::vector<T>& data, ID3D11Buffer** buf, ID3D11ShaderResourceView** srv)
{
    if (*srv) { (*srv)->Release(); *srv = nullptr; }
    if (*buf) { (*buf)->Release(); *buf = nullptr; }
    if (data.empty()) return false;
    D3D11_BUFFER_DESC d = {};
    d.ByteWidth = static_cast<UINT>(data.size() * sizeof(T)); d.Usage = D3D11_USAGE_IMMUTABLE;
    d.BindFlags = D3D11_BIND_SHADER_RESOURCE; d.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED; d.StructureByteStride = sizeof(T);
    D3D11_SUBRESOURCE_DATA init = { data.data(), 0, 0 };
    return SUCCEEDED(device->CreateBuffer(&d, &init, buf)) && SUCCEEDED(device->CreateShaderResourceView(*buf, nullptr, srv));
}

static DXGI_FORMAT Typed(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
    case DXGI_FORMAT_BC1_TYPELESS: return DXGI_FORMAT_BC1_UNORM;
    case DXGI_FORMAT_BC2_TYPELESS: return DXGI_FORMAT_BC2_UNORM;
    case DXGI_FORMAT_BC3_TYPELESS: return DXGI_FORMAT_BC3_UNORM;
    case DXGI_FORMAT_BC7_TYPELESS: return DXGI_FORMAT_BC7_UNORM;
    default: return f;
    }
}

static bool StackPrepare()
{
    if (!sVs)
    {
        ID3DBlob* b = nullptr;
        if (!StackCompile("vs", "vs_5_0", &b)) { sStatus = -3001; return false; }
        device->CreateVertexShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &sVs); b->Release();
        if (!StackCompile("ps", "ps_5_0", &b)) { sStatus = -3002; return false; }
        device->CreatePixelShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &sPs); b->Release();
        D3D11_BUFFER_DESC cd = { sizeof(sParams), D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0 };
        device->CreateBuffer(&cd, nullptr, &sCb);
        D3D11_RASTERIZER_DESC rd = {}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; rd.DepthClipEnable = TRUE;
        device->CreateRasterizerState(&rd, &sRs);
        D3D11_DEPTH_STENCIL_DESC dd = {}; dd.DepthEnable = FALSE; dd.StencilEnable = FALSE;
        device->CreateDepthStencilState(&dd, &sDss);
    }
    if (sDirty)
    {
        EnterCriticalSection(&lock);
        bool ok = StackBuffer(sLayers, &sLayerBuf, &sLayerSrv) && StackBuffer(sTiles, &sTileBuf, &sTileSrv) && StackBuffer(sIndices, &sIndexBuf, &sIndexSrv);
        sDirty = false;
        LeaveCriticalSection(&lock);
        if (!ok) { sStatus = -3003; return false; }
        if (sSpriteSrv) { sSpriteSrv->Release(); sSpriteSrv = nullptr; }
        ID3D11Texture2D* t = nullptr;
        if (!sSpritePtr || FAILED(static_cast<ID3D11Resource*>(sSpritePtr)->QueryInterface(&t))) { sStatus = -3004; return false; }
        D3D11_TEXTURE2D_DESC td; t->GetDesc(&td);
        D3D11_SHADER_RESOURCE_VIEW_DESC sd = {}; sd.Format = Typed(td.Format); sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = td.MipLevels;
        HRESULT hr = device->CreateShaderResourceView(t, &sd, &sSpriteSrv); t->Release();
        if (FAILED(hr)) { sStatus = -3005; return false; }
        if (sSampler) { sSampler->Release(); sSampler = nullptr; }
        D3D11_SAMPLER_DESC s = {};
        s.Filter = sAniso > 1 ? D3D11_FILTER_ANISOTROPIC : sFilter == 2 ? D3D11_FILTER_MIN_MAG_MIP_LINEAR : sFilter == 1 ? D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT : D3D11_FILTER_MIN_MAG_MIP_POINT;
        s.AddressU = s.AddressV = s.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        s.MaxAnisotropy = sAniso > 1 ? sAniso : 1; s.MipLODBias = sMipBias; s.MaxLOD = D3D11_FLOAT32_MAX;
        s.ComparisonFunc = D3D11_COMPARISON_NEVER;
        device->CreateSamplerState(&s, &sSampler);
    }
    return sLayerSrv && sTileSrv && sIndexSrv && sSpriteSrv && sSampler;
}

static void StackDraw(ID3D11DeviceContext* c)
{
    if (!StackPrepare()) return;
    ID3D11RenderTargetView* rtv = nullptr; ID3D11DepthStencilView* dsv = nullptr;
    c->OMGetRenderTargets(1, &rtv, &dsv);
    if (!rtv) { if (dsv) dsv->Release(); sStatus = -3010; return; }
    ID3D11Resource* res = nullptr; rtv->GetResource(&res);
    ID3D11Texture2D* rt = nullptr; res->QueryInterface(&rt);
    D3D11_TEXTURE2D_DESC rd; rt->GetDesc(&rd);
    D3D11_TEXTURE2D_DESC have = {};
    if (sCopy) sCopy->GetDesc(&have);
    if (!sCopy || have.Width != rd.Width || have.Height != rd.Height || have.Format != rd.Format)
    {
        if (sCopySrv) { sCopySrv->Release(); sCopySrv = nullptr; }
        if (sCopy) { sCopy->Release(); sCopy = nullptr; }
        D3D11_TEXTURE2D_DESC d = rd; d.BindFlags = D3D11_BIND_SHADER_RESOURCE; d.MiscFlags = 0; d.MipLevels = 1;
        if (FAILED(device->CreateTexture2D(&d, nullptr, &sCopy))) { sStatus = -3011; }
        D3D11_SHADER_RESOURCE_VIEW_DESC sd = {}; sd.Format = Typed(rd.Format); sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
        if (sCopy && FAILED(device->CreateShaderResourceView(sCopy, &sd, &sCopySrv))) { sStatus = -3012; }
    }
    if (sCopy && sCopySrv && rd.SampleDesc.Count == 1)
    {
        c->CopySubresourceRegion(sCopy, 0, 0, 0, 0, res, 0, nullptr);
        // 상태 저장
        D3D11_PRIMITIVE_TOPOLOGY topo; c->IAGetPrimitiveTopology(&topo);
        ID3D11InputLayout* il; c->IAGetInputLayout(&il);
        ID3D11VertexShader* vs; c->VSGetShader(&vs, nullptr, nullptr);
        ID3D11PixelShader* ps; c->PSGetShader(&ps, nullptr, nullptr);
        ID3D11ShaderResourceView* vsr[1]; c->VSGetShaderResources(0, 1, vsr);
        ID3D11ShaderResourceView* psr[5]; c->PSGetShaderResources(0, 5, psr);
        ID3D11SamplerState* smp; c->PSGetSamplers(0, 1, &smp);
        ID3D11Buffer* vcb; c->VSGetConstantBuffers(0, 1, &vcb);
        ID3D11Buffer* pcb; c->PSGetConstantBuffers(0, 1, &pcb);
        ID3D11RasterizerState* rs; c->RSGetState(&rs);
        ID3D11BlendState* bs; FLOAT bf[4]; UINT mask; c->OMGetBlendState(&bs, bf, &mask);
        ID3D11DepthStencilState* dss; UINT sref; c->OMGetDepthStencilState(&dss, &sref);

        sParams.w = static_cast<float>(rd.Width); sParams.h = static_cast<float>(rd.Height);
        c->UpdateSubresource(sCb, 0, nullptr, &sParams, 0, 0);
        c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        c->IASetInputLayout(nullptr);
        c->VSSetShader(sVs, nullptr, 0); c->PSSetShader(sPs, nullptr, 0);
        c->VSSetShaderResources(0, 1, &sTileSrv);
        ID3D11ShaderResourceView* mine[5] = { sTileSrv, sLayerSrv, sIndexSrv, sSpriteSrv, sCopySrv };
        c->PSSetShaderResources(0, 5, mine);
        c->PSSetSamplers(0, 1, &sSampler);
        c->VSSetConstantBuffers(0, 1, &sCb); c->PSSetConstantBuffers(0, 1, &sCb);
        c->RSSetState(sRs);
        c->OMSetBlendState(nullptr, nullptr, 0xffffffff);
        c->OMSetDepthStencilState(sDss, 0);
        c->Draw(static_cast<UINT>(sTiles.size() * 6), 0);

        ID3D11ShaderResourceView* none[5] = {};
        c->PSSetShaderResources(0, 5, none);
        c->IASetPrimitiveTopology(topo); c->IASetInputLayout(il);
        c->VSSetShader(vs, nullptr, 0); c->PSSetShader(ps, nullptr, 0);
        c->VSSetShaderResources(0, 1, vsr); c->PSSetShaderResources(0, 5, psr);
        c->PSSetSamplers(0, 1, &smp);
        c->VSSetConstantBuffers(0, 1, &vcb); c->PSSetConstantBuffers(0, 1, &pcb);
        c->RSSetState(rs); c->OMSetBlendState(bs, bf, mask); c->OMSetDepthStencilState(dss, sref);
        if (il) il->Release(); if (vs) vs->Release(); if (ps) ps->Release(); if (vsr[0]) vsr[0]->Release();
        for (auto* p : psr) if (p) p->Release();
        if (smp) smp->Release(); if (vcb) vcb->Release(); if (pcb) pcb->Release(); if (rs) rs->Release(); if (bs) bs->Release(); if (dss) dss->Release();
        InterlockedIncrement(&sReplaced);
    }
    rt->Release(); res->Release(); rtv->Release(); if (dsv) dsv->Release();
}

static bool IsMarker(ID3D11DeviceContext* c, int kind)
{
    if (!sMarker) return false;
    InterlockedIncrement(&sCalls[kind]);
    ID3D11ShaderResourceView* srv[4] = {}; c->PSGetShaderResources(0, 4, srv);
    bool hit = false;
    for (auto* v : srv)
    {
        if (!v) continue;
        ID3D11Resource* r = nullptr; v->GetResource(&r);
        hit = hit || r == sMarker;
        if (r) r->Release(); v->Release();
    }
    if (hit) InterlockedIncrement(&sSeen[kind]);
    return hit;
}

using DrawIndexedFn = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT);
using DrawIndexedInstancedFn = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT);
using DrawFn = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT);
using DrawInstancedFn = void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT);
static thread_local bool sInside;

static void** sOrig;            // 런타임이 계속 고쳐 쓰는 원본 함수표
static void* sMine[160];         // 객체가 가리키게 할 복사본
#define REAL(type, slot) reinterpret_cast<type>(sOrig[slot])

static void STDMETHODCALLTYPE HookDrawIndexed(ID3D11DeviceContext* c, UINT n, UINT start, INT base)
{
    if (!sInside && IsMarker(c, 0)) { sInside = true; StackDraw(c); sInside = false; return; }
    REAL(DrawIndexedFn, 12)(c, n, start, base);
}
static void STDMETHODCALLTYPE HookDrawIndexedInstanced(ID3D11DeviceContext* c, UINT n, UINT inst, UINT start, INT base, UINT si)
{
    if (!sInside && IsMarker(c, 1)) { sInside = true; StackDraw(c); sInside = false; return; }
    REAL(DrawIndexedInstancedFn, 20)(c, n, inst, start, base, si);
}
static void STDMETHODCALLTYPE HookDraw(ID3D11DeviceContext* c, UINT n, UINT start)
{
    if (!sInside && IsMarker(c, 2)) { sInside = true; StackDraw(c); sInside = false; return; }
    REAL(DrawFn, 13)(c, n, start);
}
static void STDMETHODCALLTYPE HookDrawInstanced(ID3D11DeviceContext* c, UINT n, UINT inst, UINT start, UINT si)
{
    if (!sInside && IsMarker(c, 3)) { sInside = true; StackDraw(c); sInside = false; return; }
    REAL(DrawInstancedFn, 21)(c, n, inst, start, si);
}

static void StackPatch(void** slot, void* value)
{
    DWORD old; VirtualProtect(slot, sizeof(void*), PAGE_EXECUTE_READWRITE, &old);
    *slot = value;
    VirtualProtect(slot, sizeof(void*), old, &old);
}

static volatile long sRehooks;

// D3D11 런타임이 함수표를 중간에 바꿔 쓰므로 객체는 복사본을 가리키게 하고, 호출은 원본 표의 지금 값으로 넘긴다.
// 그리기 네 칸만 우리 것이고, 나머지 칸은 카메라 이벤트마다 원본에서 다시 베껴 온다.
static void StackKeep()
{
    if (!sMarker) return;
    void*** object = reinterpret_cast<void***>(context);
    if (*object != sMine)
    {
        if (sOrig) InterlockedIncrement(&sRehooks);   // 런타임이 객체의 표 포인터 자체를 바꿨다
        sOrig = *object;
    }
    memcpy(sMine, sOrig, sizeof(sMine));
    sMine[12] = reinterpret_cast<void*>(&HookDrawIndexed);
    sMine[20] = reinterpret_cast<void*>(&HookDrawIndexedInstanced);
    sMine[13] = reinterpret_cast<void*>(&HookDraw);
    sMine[21] = reinterpret_cast<void*>(&HookDrawInstanced);
    *object = sMine;
}

static void StackHook(bool on, ID3D11Resource* marker)
{
    sMarker = on ? marker : nullptr;
    if (on) { StackKeep(); return; }
    void*** object = reinterpret_cast<void***>(context);
    if (sOrig && *object == sMine) *object = sOrig;
    sOrig = nullptr;
}

extern "C" __declspec(dllexport) void __stdcall stack_upload(const float* layers, int layerCount, const UINT* tiles, int tileCount,
    const UINT* indices, int indexCount, float tileSize, void* spritePtr, int filter, int aniso, float mipBias, int flags)
{
    EnterCriticalSection(&lock);
    sLayers.assign(reinterpret_cast<const StackLayer*>(layers), reinterpret_cast<const StackLayer*>(layers) + layerCount);
    sTiles.assign(reinterpret_cast<const StackTile*>(tiles), reinterpret_cast<const StackTile*>(tiles) + tileCount);
    sIndices.assign(indices, indices + indexCount);
    sParams.tileSize = tileSize; sParams.flags = static_cast<float>(flags);
    sSpritePtr = spritePtr; sFilter = filter; sAniso = aniso; sMipBias = mipBias;
    sDirty = true; sStatus = 0;
    LeaveCriticalSection(&lock);
}

extern "C" __declspec(dllexport) void __stdcall stack_status(int* replaced, int* status)
{
    *replaced = static_cast<int>(InterlockedExchange(&sReplaced, 0));
    *status = sStatus;
}

extern "C" __declspec(dllexport) void __stdcall stack_counts(int* out8)
{
    out8[8] = static_cast<int>(InterlockedExchange(&sRehooks, 0));
    for (int i = 0; i < 4; i++) { out8[i] = static_cast<int>(InterlockedExchange(&sCalls[i], 0)); out8[4 + i] = static_cast<int>(InterlockedExchange(&sSeen[i], 0)); }
}
