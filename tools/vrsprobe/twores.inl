// Shared verbatim by the offline checker: no game shader source or data.
static const char* kMsHalf = R"(
cbuffer M : register(b0) { uint mw; uint mh; uint restoreMode; uint unused; };
Texture2D<float4> original : register(t0);
Texture2DMS<float4,4> samples : register(t1);
Texture2DMS<float,4> depths : register(t2);
Texture2D<float> originalDepth : register(t3);
struct Output { float4 color : SV_Target; float depth : SV_Depth; };
static const int2 quadrant[4] = { int2(0,0), int2(1,0), int2(0,1), int2(1,1) };
static const float2 samplePos[4] = { float2(.375,.125), float2(.875,.375), float2(.125,.625), float2(.625,.875) };
float4 vs(uint id : SV_VertexID) : SV_Position { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1); }
Output seed(float4 p : SV_Position, uint i : SV_SampleIndex) {
  int2 xy = min(int2(p.xy)*2 + quadrant[i], int2(mw,mh)-1); Output o;
  o.color = original.Load(int3(xy,0)); o.depth = originalDepth.Load(int3(xy,0)); return o; }
float4 tap(int2 p, uint i) { return samples.Load(clamp(p, 0, int2((mw+1)/2,(mh+1)/2)-1), i); }
Output restore(float4 p : SV_Position) {
  uint2 xy = uint2(p.xy); uint i = (xy.x & 1) + 2*(xy.y & 1);
  Output o; o.depth = depths.Load(int2(xy/2),i);
  if (restoreMode == 0) { o.color = tap(int2(xy/2),i); return o; }
  // Nearest phase, bilinear translation of that sample plane to the output pixel centre.
  float2 q = p.xy * .5 - samplePos[i]; int2 b = int2(floor(q)); float2 f = frac(q);
  o.color = lerp(lerp(tap(b,i),tap(b+int2(1,0),i),f.x),lerp(tap(b+int2(0,1),i),tap(b+1,i),f.x),f.y); return o; }
)";

#ifndef MSAACHECK_SHADER_ONLY
#include <cmath>
// 시험 전용: 두 배율 그리기. 장면 카메라의 모든 그리기를 (1) 원래 해상도, (2) 1/S 축소본 두 곳에 그리되,
// 축소본을 늘린 것과 구분되지 않는 8x8 칸은 원래 해상도 쪽 깊이를 가장 가까운 값으로 막아 계층 깊이(HiZ)가 통째로 버리게 한다.
// 층이 수십 겹이면 원래 해상도 비용은 "세밀한 칸의 비율", 나머지는 1/S^2 가 된다. 칸은 직전 프레임의 실제 오차로 정한다.
// (masklab: 2x2 단위로 버리면 래스터 속도에 막혀 이득 0, 8x8 단위는 면적에 비례해 준다.)

static const char* kTwo = R"(
cbuffer P : register(b0) { uint W; uint H; uint Y0; uint S; float tErr; float tUp; float tTime; uint mode; uint frame; uint probe; uint dilate; uint AH; uint filt; float strong; uint2 pad0; };
Texture2D<float4> atlas : register(t0);
Texture2D<uint> cls : register(t1);
Texture2D<float4> prevLow : register(t2);
Texture2D<uint> rawIn : register(t3);
SamplerState lin : register(s0);
static const float2 LS = float2(W, H) / S;
uint2 Tiles() { return uint2((W+7)/8, (H+7)/8); }
float4 LowLin(float2 l) { return atlas.SampleLevel(lin, (clamp(l, 0.5, LS - 0.5) + float2(0, Y0)) / float2(W, AH), 0); }
// 늘리기: 0 = 선형, 1 = Catmull-Rom (선형 5번), 2 = 선형과 Catmull-Rom 을 이웃 범위로 제한 (고리 무늬 막기)
float4 Low(float2 px) {
  float2 l = px / S; if (filt == 0) return LowLin(l);
  float2 c = floor(l - 0.5) + 0.5, f = l - c;
  float2 w0 = f * (-0.5 + f * (1 - 0.5 * f)), w1 = 1 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f), w12 = w1 + w2, o = w2 / w12;
  float4 m = LowLin(c + o);
  float4 r = m * w12.x * w12.y + LowLin(float2(c.x - 1, c.y + o.y)) * w0.x * w12.y + LowLin(float2(c.x + 2, c.y + o.y)) * w3.x * w12.y
    + LowLin(float2(c.x + o.x, c.y - 1)) * w12.x * w0.y + LowLin(float2(c.x + o.x, c.y + 2)) * w12.x * w3.y;
  r /= w12.x * w12.y + (w0.x + w3.x) * w12.y + w12.x * (w0.y + w3.y);
  if (filt == 2) { float4 a = LowLin(c), b = LowLin(c + float2(1,0)), d = LowLin(c + float2(0,1)), e = LowLin(c + 1); float4 lo = min(min(a,b),min(d,e)), hi = max(max(a,b),max(d,e)); r = clamp(r, lo - (hi-lo)*0.25 - 1.0/255, hi + (hi-lo)*0.25 + 1.0/255); }
  return saturate(r); }
float4 LowPx(int2 l) { return atlas.Load(int3(clamp(l, 0, int2(LS) - 1) + int2(0, Y0), 0)); }
float M(float3 v) { v = abs(v); return max(v.r, max(v.g, v.b)); }

float4 vs(uint id : SV_VertexID) : SV_Position { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 1, 1); }
void mask(float4 p : SV_Position) { if (cls.Load(int3(int2(p.xy) >> 3, 0)) != 0) discard; }
// 앞 카메라까지의 그림을 축소본 자리에 (src = 원래 camRT, S x S 상자 평균)
float4 shrink(float4 p : SV_Position) : SV_Target {
  float2 o = (p.xy - float2(0, Y0)) * S; float4 s = 0; float d = S * 0.25;
  s += atlas.SampleLevel(lin, (o + float2(-d,-d)) / float2(W,H), 0); s += atlas.SampleLevel(lin, (o + float2(d,-d)) / float2(W,H), 0);
  s += atlas.SampleLevel(lin, (o + float2(-d,d)) / float2(W,H), 0); s += atlas.SampleLevel(lin, (o + float2(d,d)) / float2(W,H), 0); return s * 0.25; }
float4 compose(float4 p : SV_Position) : SV_Target {
  uint c = cls.Load(int3(int2(p.xy) >> 3, 0));
  float4 v = c != 0 ? atlas.Load(int3(p.xy, 0)) : Low(p.xy);
  if (mode == 1 && c != 0) v.rgb = lerp(v.rgb, float3(1,0,0), 0.4);
  return v; }

RWTexture2D<uint> outC : register(u0);
groupshared uint gErr;
// 칸 종류: 1 = 원래 해상도, 0 = 축소본
[numthreads(8,8,1)] void pick(uint3 g : SV_GroupID, uint3 t : SV_GroupThreadID, uint i : SV_GroupIndex) {
  if (i == 0) gErr = 0; GroupMemoryBarrierWithGroupSync();
  int2 tile = g.xy; uint c = cls.Load(int3(tile, 0));
  int2 p = tile * 8 + t.xy;
  if (c != 0) { if (all(p < int2(W,H))) InterlockedMax(gErr, (uint)(65535 * saturate(M(atlas.Load(int3(p,0)).rgb - Low(p + 0.5).rgb)))); }
  GroupMemoryBarrierWithGroupSync();
  if (i == 0) {
    int n = 8 / S; float e = 0, tm = 0; int2 l0 = tile * n;
    [loop] for (int y = 0; y < n; y++) [loop] for (int x = 0; x < n; x++) {
      int2 l = l0 + int2(x,y); float3 v = LowPx(l).rgb;
      e = max(e, M(v * 2 - LowPx(l-int2(1,0)).rgb - LowPx(l+int2(1,0)).rgb)); e = max(e, M(v * 2 - LowPx(l-int2(0,1)).rgb - LowPx(l+int2(0,1)).rgb));
      tm = max(tm, M(v - prevLow.Load(int3(clamp(l, 0, int2(LS)-1), 0)).rgb)); }
    uint r;
    if (c != 0) r = gErr / 65535.0 > tErr ? (gErr / 65535.0 > tErr * strong ? 5 : 1) : 0; else r = (e > tUp || tm > tTime) ? 5 : 0;   // 4 = 이웃까지 넓힐 만큼 큰 오차
    if (probe != 0 && ((uint)(tile.x * 7 + tile.y * 13) + frame) % probe == 0) r |= 2;      // 차례대로 다시 확인
    outC[tile] = r; } }
[numthreads(8,8,1)] void spread(uint3 id : SV_DispatchThreadID) {
  int d = dilate; int2 mx = int2(Tiles()) - 1; uint r = rawIn.Load(int3(id.xy,0)) != 0 ? 1 : 0;
  [loop] for (int y = -d; y <= d; y++) [loop] for (int x = -d; x <= d; x++) r |= rawIn.Load(int3(clamp(int2(id.xy) + int2(x,y), 0, mx), 0)) & 4;
  r = r != 0 ? 1 : 0; outC[id.xy] = mode == 2 ? 1 : (mode == 3 ? 0 : r); }
// 밉 없는 그림의 1/4 축소본 (투명한 화소의 색이 번지지 않게 알파로 무게)
Texture2D<float4> big : register(t0);
RWTexture2D<float4> smallOut : register(u0);
[numthreads(8,8,1)] void reduce(uint3 id : SV_DispatchThreadID) {
  uint bw, bh, sw, sh; big.GetDimensions(bw, bh); smallOut.GetDimensions(sw, sh); if (any(id.xy >= uint2(sw, sh))) return;
  uint2 a = id.xy * uint2(bw, bh) / uint2(sw, sh), b = max((id.xy + 1) * uint2(bw, bh) / uint2(sw, sh), a + 1); float4 t = 0; float3 plain = 0; float n = 0;
  [loop] for (uint y = a.y; y < b.y; y++) [loop] for (uint x = a.x; x < b.x; x++) { float4 v = big.Load(int3(x,y,0)); t += float4(v.rgb * v.a, v.a); plain += v.rgb; n++; }
  smallOut[id.xy] = t.a > 0 ? float4(t.rgb / t.a, t.a / n) : float4(plain / n, 0); }
// 확인용(mode 4): 원래 해상도 쪽을 막지 않고 다 그려 두고, 축소본으로 채운 칸의 화소마다 정답과의 차이(0~255, 채널 최대)를 센다
RWByteAddressBuffer hist : register(u0);
[numthreads(8,8,1)] void verify(uint3 id : SV_DispatchThreadID) {
  if (any(id.xy >= uint2(W,H))) return;
  if (cls.Load(int3(id.xy >> 3, 0)) != 0) { hist.InterlockedAdd(1024, 1); return; }
  float3 a = atlas.Load(int3(id.xy,0)).rgb, b = floor(Low(id.xy + 0.5).rgb * 255 + 0.5) / 255;
  hist.InterlockedAdd(4 * (uint)(M(a - b) * 255 + 0.5), 1); }
)";

struct TwoParams { UINT W, H, Y0, S; float tErr, tUp, tTime; UINT mode, frame, probe, dilate, AH, filt; float strong; UINT pad0[2]; };
static TwoParams tp = { 0, 0, 0, 4, 2.0f / 255, 6.0f / 255, 8.0f / 255, 0, 0, 16, 1, 0 };
static int tStatus = -999, tCounts[2], tSceneCount, tDrawCount, tGrabCount, tRebindCount, tForeign;
static ID3D11VertexShader* tVs; static ID3D11PixelShader *tMask, *tShrink, *tCompose; static ID3D11ComputeShader *tPick, *tSpread;
static ID3D11Texture2D *tAtlas, *tDepth, *tCls, *tRaw, *tPrev, *tStage; static ID3D11RenderTargetView* tAtlasR; static ID3D11DepthStencilView* tDepthV;
static ID3D11ShaderResourceView *tAtlasS, *tClsS, *tRawS, *tPrevS, *tCamS; static ID3D11UnorderedAccessView *tClsU, *tRawU;
static ID3D11Buffer* tCb; static ID3D11SamplerState* tLin;
static ID3D11DepthStencilState *tDsWrite, *tDsOff; static ID3D11BlendState *tNoColor, *tOpaque; static ID3D11RasterizerState* tRs;
static ID3D11Resource* tCam; static ID3D11RenderTargetView* tCamR; static ID3D11DepthStencilView* tCamD; static UINT tSNow; static int tLost;

template <class T> static void Drop(T*& p) { if (p) { p->Release(); p = nullptr; } }

static ID3DBlob* TwoCompile(const char* entry, const char* target)
{
    ID3DBlob *code = nullptr, *err = nullptr;
    HRESULT hr = D3DCompile(kTwo, strlen(kTwo), nullptr, nullptr, nullptr, entry, target, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &err);
    if (err)
    {
        if (FAILED(hr)) { FILE* f = nullptr; fopen_s(&f, "E:/StutterFixWork/vrsprobe/twores-error.txt", "w"); if (f) { fputs(entry, f); fputs("\n", f); fputs(static_cast<const char*>(err->GetBufferPointer()), f); fclose(f); } }
        err->Release();
    }
    return SUCCEEDED(hr) ? code : nullptr;
}

// 확인용 되읽기
static ID3D11ComputeShader* tVerify; static ID3D11Buffer* tHist; static ID3D11UnorderedAccessView* tHistU;
static ID3D11Buffer* tRead[8]; static double tReadSong[8]; static bool tReadBusy[8]; static int tReadNext, tVerifyDrop; static FILE* tVerifyFile; static volatile double tSong;

static void TwoVerifyCollect(bool wait)
{
    for (int i = 0; i < 8; i++)
    {
        int k = (tReadNext + i) % 8; if (!tReadBusy[k]) continue;
        D3D11_MAPPED_SUBRESOURCE m; HRESULT h = context->Map(tRead[k], 0, D3D11_MAP_READ, wait ? 0 : D3D11_MAP_FLAG_DO_NOT_WAIT, &m);
        if (FAILED(h)) return;
        const UINT* v = static_cast<const UINT*>(m.pData); double sq = 0; UINT n = 0, o8 = 0, o16 = 0, o32 = 0, mx = 0;
        for (UINT e = 0; e < 256; e++) { if (v[e]) mx = e; n += v[e]; sq += static_cast<double>(v[e]) * e * e; if (e > 8) o8 += v[e]; if (e > 16) o16 += v[e]; if (e > 32) o32 += v[e]; }
        if (tVerifyFile) fprintf(tVerifyFile, "%.4f\t%u\t%u\t%.6f\t%u\t%u\t%u\t%u\n", tReadSong[k], v[256], n, sq / (tp.W * static_cast<double>(tp.H)), o8, o16, o32, mx);
        context->Unmap(tRead[k], 0); tReadBusy[k] = false;
    }
}

// ---- 축소본에서 쓸 작은 그림 ----
struct SmallTex { UINT id; ID3D11ShaderResourceView* low; ID3D11Resource* res; int state; UINT used; };   // state 0 만들 차례, 1 있음, 2 안 씀
static std::unordered_map<ID3D11ShaderResourceView*, SmallTex> tSmall; static std::unordered_map<ID3D11Resource*, float> tRatio;   // 그림 -> 화소당 텍셀(가장 크게 늘린 곳)
static std::vector<ID3D11ShaderResourceView*> tSmallQueue; static ID3D11ComputeShader* tReduce; static UINT tSmallId; static bool tSmallOn; static int tSmallMade; static double tSmallBytes;
static ID3D11ShaderResourceView *tSlot[8], *tSlotLow[8]; static CRITICAL_SECTION tSmallLock;
static const GUID kSmallTag = { 0x7b0f6a11, 0x2d1e, 0x4c55, { 0x9a, 0x31, 0x5f, 0x10, 0x52, 0x46, 0x77, 0x01 } };

static ID3D11ShaderResourceView* SmallFor(ID3D11ShaderResourceView* v)
{
    if (!v || !tSmallOn) return nullptr;
    UINT tag = 0, size = sizeof(tag); auto it = tSmall.find(v);
    if (it != tSmall.end() && it->second.state == 2 && (tp.frame - it->second.used) < 240) return nullptr;
    bool known = SUCCEEDED(v->GetPrivateData(kSmallTag, &size, &tag)) && it != tSmall.end() && it->second.id == tag;
    if (known && it->second.state == 1) { it->second.used = tp.frame; return it->second.low; }
    if (known && it->second.state == 0) return nullptr;
    if (it != tSmall.end()) { Drop(it->second.low); tSmall.erase(it); }
    SmallTex t = { ++tSmallId, nullptr, nullptr, 2, tp.frame };
    D3D11_SHADER_RESOURCE_VIEW_DESC d; v->GetDesc(&d); ID3D11Resource* res = nullptr; v->GetResource(&res);
    if (d.ViewDimension == D3D11_SRV_DIMENSION_TEXTURE2D && d.Texture2D.MostDetailedMip == 0)
    {
        ID3D11Texture2D* x = nullptr; D3D11_TEXTURE2D_DESC xd = {}; if (SUCCEEDED(res->QueryInterface(&x))) { x->GetDesc(&xd); x->Release(); }
        EnterCriticalSection(&tSmallLock); auto r = tRatio.find(res); bool ok = r != tRatio.end() && r->second >= 0.6f; LeaveCriticalSection(&tSmallLock);
        if (ok && xd.MipLevels == 1 && xd.Width >= 256 && xd.Height >= 256 && xd.SampleDesc.Count == 1 && !(xd.BindFlags & (D3D11_BIND_RENDER_TARGET | D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_DEPTH_STENCIL))) { t.state = 0; t.res = res; tSmallQueue.push_back(v); v->AddRef(); }
    }
    res->Release(); v->SetPrivateData(kSmallTag, sizeof(t.id), &t.id); tSmall[v] = t;
    return nullptr;
}

// 장면 사이에 몇 장씩 만든다
static void SmallBuild()
{
    int n = 0;
    while (!tSmallQueue.empty() && n++ < 4)
    {
        ID3D11ShaderResourceView* v = tSmallQueue.back(); tSmallQueue.pop_back(); auto it = tSmall.find(v);
        if (it != tSmall.end() && it->second.state == 0)
        {
            D3D11_TEXTURE2D_DESC d; static_cast<ID3D11Texture2D*>(it->second.res)->GetDesc(&d); D3D11_TEXTURE2D_DESC o = {};
            o.Width = (d.Width + 3) / 4; o.Height = (d.Height + 3) / 4; o.MipLevels = 0; o.ArraySize = 1; o.Format = DXGI_FORMAT_R8G8B8A8_UNORM; o.SampleDesc.Count = 1; o.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_RENDER_TARGET; o.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
            ID3D11Texture2D* t = nullptr; ID3D11UnorderedAccessView* u = nullptr; ID3D11ShaderResourceView* s = nullptr; it->second.state = 2;
            if (SUCCEEDED(device->CreateTexture2D(&o, nullptr, &t)) && SUCCEEDED(device->CreateUnorderedAccessView(t, nullptr, &u)) && SUCCEEDED(device->CreateShaderResourceView(t, nullptr, &s)))
            {
                ID3D11UnorderedAccessView* nu = nullptr; ID3D11ShaderResourceView* ns = nullptr;
                context->CSSetShader(tReduce, nullptr, 0); context->CSSetShaderResources(0, 1, &v); context->CSSetUnorderedAccessViews(0, 1, &u, nullptr); context->Dispatch((o.Width + 7) / 8, (o.Height + 7) / 8, 1);
                context->CSSetUnorderedAccessViews(0, 1, &nu, nullptr); context->CSSetShaderResources(0, 1, &ns); context->GenerateMips(s);
                it->second.low = s; s->AddRef(); it->second.state = 1; it->second.used = tp.frame; tSmallMade++; tSmallBytes += o.Width * 4.0 * o.Height * 1.333;
            }
            Drop(s); Drop(u); Drop(t);
        }
        v->Release();
    }
}

static bool TwoShaders()
{
    if (tVs) return true;
    ID3DBlob* b;
    if (!(b = TwoCompile("mask", "ps_5_0"))) { tStatus = -2; return false; } device->CreatePixelShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tMask); b->Release();
    if (!(b = TwoCompile("shrink", "ps_5_0"))) { tStatus = -3; return false; } device->CreatePixelShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tShrink); b->Release();
    if (!(b = TwoCompile("compose", "ps_5_0"))) { tStatus = -4; return false; } device->CreatePixelShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tCompose); b->Release();
    if (!(b = TwoCompile("pick", "cs_5_0"))) { tStatus = -5; return false; } device->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tPick); b->Release();
    if (!(b = TwoCompile("spread", "cs_5_0"))) { tStatus = -6; return false; } device->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tSpread); b->Release();
    if (!(b = TwoCompile("reduce", "cs_5_0"))) { tStatus = -8; return false; } device->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tReduce); b->Release();
    if (!(b = TwoCompile("verify", "cs_5_0"))) { tStatus = -7; return false; } device->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tVerify); b->Release();
    D3D11_BUFFER_DESC hb = { 1028, D3D11_USAGE_DEFAULT, D3D11_BIND_UNORDERED_ACCESS, 0, D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS, 0 }; device->CreateBuffer(&hb, nullptr, &tHist);
    D3D11_UNORDERED_ACCESS_VIEW_DESC hu = {}; hu.Format = DXGI_FORMAT_R32_TYPELESS; hu.ViewDimension = D3D11_UAV_DIMENSION_BUFFER; hu.Buffer.NumElements = 257; hu.Buffer.Flags = D3D11_BUFFER_UAV_FLAG_RAW; device->CreateUnorderedAccessView(tHist, &hu, &tHistU);
    D3D11_BUFFER_DESC hs = { 1028, D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, 0, 0 }; for (auto& r : tRead) device->CreateBuffer(&hs, nullptr, &r);
    D3D11_BUFFER_DESC bd = { sizeof(TwoParams), D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0 };
    device->CreateBuffer(&bd, nullptr, &tCb);
    D3D11_DEPTH_STENCIL_DESC dd = {}; dd.DepthEnable = TRUE; dd.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL; dd.DepthFunc = D3D11_COMPARISON_ALWAYS;
    device->CreateDepthStencilState(&dd, &tDsWrite);
    dd.DepthEnable = FALSE; dd.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO; device->CreateDepthStencilState(&dd, &tDsOff);
    D3D11_BLEND_DESC bl = {}; bl.RenderTarget[0].SrcBlend = bl.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
    bl.RenderTarget[0].DestBlend = bl.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_ZERO; bl.RenderTarget[0].BlendOp = bl.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
    device->CreateBlendState(&bl, &tNoColor); bl.RenderTarget[0].RenderTargetWriteMask = 15; device->CreateBlendState(&bl, &tOpaque);
    D3D11_RASTERIZER_DESC rd = {}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; device->CreateRasterizerState(&rd, &tRs);
    D3D11_SAMPLER_DESC sd = {}; sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT; sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
    device->CreateSamplerState(&sd, &tLin);
    if (!(b = TwoCompile("vs", "vs_5_0"))) { tStatus = -1; return false; } device->CreateVertexShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &tVs); b->Release();
    return true;
}

static bool TwoInit(ID3D11RenderTargetView* rtv, ID3D11DepthStencilView* dsv)
{
    if (!TwoShaders()) return false;
    ID3D11Resource* res = nullptr; rtv->GetResource(&res); ID3D11Texture2D* t = nullptr; res->QueryInterface(&t);
    D3D11_TEXTURE2D_DESC cd; t->GetDesc(&cd); t->Release();
    D3D11_RENDER_TARGET_VIEW_DESC rd; rtv->GetDesc(&rd); D3D11_DEPTH_STENCIL_VIEW_DESC dd; dsv->GetDesc(&dd);
    bool same = tAtlas && tCam == res && tp.W == cd.Width && tp.H == cd.Height && tSNow == tp.S;
    if (same) { res->Release(); return true; }
    Drop(tAtlasS); Drop(tAtlasR); Drop(tAtlas); Drop(tDepthV); Drop(tDepth); Drop(tClsU); Drop(tClsS); Drop(tCls); Drop(tRawU); Drop(tRawS); Drop(tRaw); Drop(tPrevS); Drop(tPrev); Drop(tStage); Drop(tCamS);
    tCam = res; res->Release(); tSNow = tp.S;   // 게임이 들고 있는 동안만 비교·사용
    tp.W = cd.Width; tp.H = cd.Height; tp.Y0 = ((cd.Height + 63) & ~63u) + 64; tp.AH = tp.Y0 + (cd.Height + tp.S - 1) / tp.S;
    D3D11_TEXTURE2D_DESC d = {}; d.MipLevels = d.ArraySize = 1; d.SampleDesc.Count = 1; d.Width = tp.W; d.Height = tp.AH; d.Format = rd.Format; d.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    HRESULT h = device->CreateTexture2D(&d, nullptr, &tAtlas); if (FAILED(h)) { tStatus = -10; return false; }
    h = device->CreateRenderTargetView(tAtlas, nullptr, &tAtlasR); h |= device->CreateShaderResourceView(tAtlas, nullptr, &tAtlasS);
    d.Format = dd.Format; d.BindFlags = D3D11_BIND_DEPTH_STENCIL; h |= device->CreateTexture2D(&d, nullptr, &tDepth); if (FAILED(h)) { tStatus = -11; Drop(tAtlas); return false; }
    h |= device->CreateDepthStencilView(tDepth, nullptr, &tDepthV);
    d.Format = rd.Format; d.BindFlags = D3D11_BIND_SHADER_RESOURCE; d.Width = tp.W / tp.S; d.Height = tp.H / tp.S; h |= device->CreateTexture2D(&d, nullptr, &tPrev); h |= device->CreateShaderResourceView(tPrev, nullptr, &tPrevS);
    d.Width = (tp.W + 7) / 8; d.Height = (tp.H + 7) / 8; d.Format = DXGI_FORMAT_R8_UINT; d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;
    h |= device->CreateTexture2D(&d, nullptr, &tCls); h |= device->CreateTexture2D(&d, nullptr, &tRaw);
    h |= device->CreateShaderResourceView(tCls, nullptr, &tClsS); h |= device->CreateUnorderedAccessView(tCls, nullptr, &tClsU); h |= device->CreateShaderResourceView(tRaw, nullptr, &tRawS); h |= device->CreateUnorderedAccessView(tRaw, nullptr, &tRawU);
    d.Usage = D3D11_USAGE_STAGING; d.BindFlags = 0; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ; h |= device->CreateTexture2D(&d, nullptr, &tStage);
    D3D11_SHADER_RESOURCE_VIEW_DESC sd = {}; sd.Format = rd.Format; sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1; h |= device->CreateShaderResourceView(tCam, &sd, &tCamS);
    if (FAILED(h)) { tStatus = -12; Drop(tAtlas); return false; }
    const UINT one[4] = { 1, 1, 1, 1 }; context->ClearUnorderedAccessViewUint(tClsU, one);
    tStatus = 0;
    return true;
}

struct SpSave
{
    ID3D11RenderTargetView* rtv; ID3D11DepthStencilView* dsv; ID3D11VertexShader* vs; ID3D11PixelShader* ps; ID3D11GeometryShader* gs; ID3D11HullShader* hs; ID3D11DomainShader* ds; ID3D11ComputeShader* cs;
    ID3D11ShaderResourceView *psSrv[4], *csSrv[4]; ID3D11Buffer *psCb, *csCb; ID3D11UnorderedAccessView* csUav; ID3D11SamplerState *psSm, *csSm; ID3D11InputLayout* il; D3D11_PRIMITIVE_TOPOLOGY topo;
    ID3D11RasterizerState* rs; ID3D11BlendState* bs; float bf[4]; UINT sm; ID3D11DepthStencilState* dss; UINT sref; UINT nvp, nsc; D3D11_VIEWPORT vp[16]; D3D11_RECT sc[16];
    void Get()
    {
        ID3D11DeviceContext* c = context; c->OMGetRenderTargets(1, &rtv, &dsv); c->VSGetShader(&vs, nullptr, nullptr); c->PSGetShader(&ps, nullptr, nullptr); c->GSGetShader(&gs, nullptr, nullptr);
        c->HSGetShader(&hs, nullptr, nullptr); c->DSGetShader(&ds, nullptr, nullptr); c->CSGetShader(&cs, nullptr, nullptr); c->PSGetShaderResources(0, 4, psSrv); c->CSGetShaderResources(0, 4, csSrv);
        c->PSGetConstantBuffers(0, 1, &psCb); c->CSGetConstantBuffers(0, 1, &csCb); c->CSGetUnorderedAccessViews(0, 1, &csUav); c->PSGetSamplers(0, 1, &psSm); c->CSGetSamplers(0, 1, &csSm); c->IAGetInputLayout(&il); c->IAGetPrimitiveTopology(&topo);
        c->RSGetState(&rs); c->OMGetBlendState(&bs, bf, &sm); c->OMGetDepthStencilState(&dss, &sref); nvp = nsc = 16; c->RSGetViewports(&nvp, vp); c->RSGetScissorRects(&nsc, sc);
    }
    void Put()
    {
        ID3D11DeviceContext* c = context; ID3D11UnorderedAccessView* nu = nullptr; c->CSSetUnorderedAccessViews(0, 1, &nu, nullptr); ID3D11ShaderResourceView* ns[4] = {}; c->PSSetShaderResources(0, 4, ns); c->CSSetShaderResources(0, 4, ns);
        c->OMSetRenderTargets(1, &rtv, dsv); c->VSSetShader(vs, nullptr, 0); c->PSSetShader(ps, nullptr, 0); c->GSSetShader(gs, nullptr, 0); c->HSSetShader(hs, nullptr, 0); c->DSSetShader(ds, nullptr, 0); c->CSSetShader(cs, nullptr, 0);
        c->PSSetShaderResources(0, 4, psSrv); c->CSSetShaderResources(0, 4, csSrv); c->PSSetConstantBuffers(0, 1, &psCb); c->CSSetConstantBuffers(0, 1, &csCb); c->CSSetUnorderedAccessViews(0, 1, &csUav, nullptr);
        c->PSSetSamplers(0, 1, &psSm); c->CSSetSamplers(0, 1, &csSm); c->IASetInputLayout(il); c->IASetPrimitiveTopology(topo); c->RSSetState(rs); c->OMSetBlendState(bs, bf, sm); c->OMSetDepthStencilState(dss, sref); if (nvp) c->RSSetViewports(nvp, vp); if (nsc) c->RSSetScissorRects(nsc, sc);
        Drop(rtv); Drop(dsv); Drop(vs); Drop(ps); Drop(gs); Drop(hs); Drop(ds); Drop(cs); for (auto& x : psSrv) Drop(x); for (auto& x : csSrv) Drop(x); Drop(psCb); Drop(csCb); Drop(csUav); Drop(il); Drop(psSm); Drop(csSm); Drop(rs); Drop(bs); Drop(dss);
    }
};


static void TwoPass(ID3D11PixelShader* ps, float x, float y, float w, float h)
{
    ID3D11DeviceContext* c = context; D3D11_VIEWPORT v = { x, y, w, h, 0, 1 };
    c->RSSetViewports(1, &v); c->IASetInputLayout(nullptr); c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); c->RSSetState(tRs);
    c->VSSetShader(tVs, nullptr, 0); c->GSSetShader(nullptr, nullptr, 0); c->HSSetShader(nullptr, nullptr, 0); c->DSSetShader(nullptr, nullptr, 0); c->PSSetShader(ps, nullptr, 0);
    c->PSSetConstantBuffers(0, 1, &tCb); c->PSSetSamplers(0, 1, &tLin); c->Draw(3, 0);
}

// ---- 그리기 가로채기 (장면 구간에서만) ----
static void** tOrig; static void* tMine[160];
static bool tActive, tBusy, tBound;     // 장면 중, 우리 자신의 그리기 중, 지금 대상이 아틀라스인가
static bool tVpKnown, tAtLow; static UINT tNvp, tNsc; static D3D11_VIEWPORT tVp[16], tLowVp[16]; static D3D11_RECT tSc[16], tLowSc[16];
typedef void(STDMETHODCALLTYPE* PfSrv)(ID3D11DeviceContext*, UINT, UINT, ID3D11ShaderResourceView* const*);
typedef void(STDMETHODCALLTYPE* PfVp)(ID3D11DeviceContext*, UINT, const D3D11_VIEWPORT*);
typedef void(STDMETHODCALLTYPE* PfSc)(ID3D11DeviceContext*, UINT, const D3D11_RECT*);
typedef void(STDMETHODCALLTYPE* PfRt)(ID3D11DeviceContext*, UINT, ID3D11RenderTargetView* const*, ID3D11DepthStencilView*);

static void TwoSide(ID3D11DeviceContext* c, bool low)
{
    if (!tVpKnown)
    {
        tNvp = tNsc = 16; c->RSGetViewports(&tNvp, tVp); c->RSGetScissorRects(&tNsc, tSc);
        float k = 1.0f / tp.S;
        for (UINT i = 0; i < tNvp; i++) { tLowVp[i] = tVp[i]; tLowVp[i].TopLeftX *= k; tLowVp[i].TopLeftY = tVp[i].TopLeftY * k + tp.Y0; tLowVp[i].Width *= k; tLowVp[i].Height *= k; }
        for (UINT i = 0; i < tNsc; i++) { tLowSc[i].left = tSc[i].left / (LONG)tp.S; tLowSc[i].top = tSc[i].top / (LONG)tp.S + tp.Y0; tLowSc[i].right = (tSc[i].right + tp.S - 1) / tp.S; tLowSc[i].bottom = (tSc[i].bottom + tp.S - 1) / tp.S + tp.Y0; }
        // 시험: 6/7 = 화면을 1x1 화소로 줄여 그리기 호출 자체의 비용만 (7 은 한쪽만), 8 = 장면 그리기를 건너뜀
        if (tp.mode == 6 || tp.mode == 7) { for (UINT i = 0; i < tNvp; i++) { tVp[i].Width = tVp[i].Height = 1; tLowVp[i].Width = tLowVp[i].Height = 1; } reinterpret_cast<PfVp>(tOrig[44])(c, tNvp, tVp); }
        tVpKnown = true; tAtLow = false;
    }
    if (low == tAtLow) return;
    reinterpret_cast<PfVp>(tOrig[44])(c, tNvp, low ? tLowVp : tVp);
    if (tNsc) reinterpret_cast<PfSc>(tOrig[45])(c, tNsc, low ? tLowSc : tSc);
    tAtLow = low;
    if (tSmallOn) for (UINT i = 0; i < 8; i++) if (tSlotLow[i]) reinterpret_cast<PfSrv>(tOrig[8])(c, i, 1, low ? &tSlotLow[i] : &tSlot[i]);
}
static void STDMETHODCALLTYPE TwoPsResources(ID3D11DeviceContext* c, UINT start, UINT n, ID3D11ShaderResourceView* const* v)
{
    reinterpret_cast<PfSrv>(tOrig[8])(c, start, n, v);
    if (!tActive || tBusy || !tSmallOn) return;
    for (UINT i = start; i < start + n && i < 8; i++)
    {
        tSlot[i] = v[i - start]; tSlotLow[i] = SmallFor(tSlot[i]);
        if (tSlotLow[i] && tVpKnown && tAtLow) reinterpret_cast<PfSrv>(tOrig[8])(c, i, 1, &tSlotLow[i]);
    }
}
// 번갈아 그려 뷰포트 바꾸기를 그리기마다 한 번으로 (각 쪽의 그리기 순서는 그대로)
#define TWO_DRAW(CALL) \
    if (!tActive || tBusy || !tBound) { CALL; return; } \
    tDrawCount++; if (tp.mode == 8) return; if (tp.mode == 7) { TwoSide(c, false); CALL; return; } { TwoSide(c, tAtLow && tVpKnown); CALL; TwoSide(c, !tAtLow); CALL; }
static void STDMETHODCALLTYPE TwoDrawIndexed(ID3D11DeviceContext* c, UINT n, UINT s, INT b) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT)>(tOrig[12]); TWO_DRAW(f(c, n, s, b)) }
static void STDMETHODCALLTYPE TwoDraw(ID3D11DeviceContext* c, UINT n, UINT s) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT)>(tOrig[13]); TWO_DRAW(f(c, n, s)) }
static void STDMETHODCALLTYPE TwoDrawIndexedInstanced(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, INT b, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT)>(tOrig[20]); TWO_DRAW(f(c, n, i, s, b, si)) }
static void STDMETHODCALLTYPE TwoDrawInstanced(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT)>(tOrig[21]); TWO_DRAW(f(c, n, i, s, si)) }
static void STDMETHODCALLTYPE TwoViewports(ID3D11DeviceContext* c, UINT n, const D3D11_VIEWPORT* v) { if (tActive && !tBusy) { if (tVpKnown && tAtLow) TwoSide(c, false); tVpKnown = false; } reinterpret_cast<PfVp>(tOrig[44])(c, n, v); }
static void STDMETHODCALLTYPE TwoScissors(ID3D11DeviceContext* c, UINT n, const D3D11_RECT* r) { if (tActive && !tBusy) { if (tVpKnown && tAtLow) TwoSide(c, false); tVpKnown = false; } reinterpret_cast<PfSc>(tOrig[45])(c, n, r); }
static void STDMETHODCALLTYPE TwoTargets(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView* const* r, ID3D11DepthStencilView* d)
{
    auto f = reinterpret_cast<PfRt>(tOrig[33]);
    if (tActive && !tBusy)
    {
        if (tVpKnown && tAtLow) TwoSide(c, false);
        bool ours = false;
        if (n >= 1 && r && r[0]) { ID3D11Resource* res = nullptr; r[0]->GetResource(&res); ours = res == tCam; res->Release(); }
        tBound = ours; tVpKnown = false;
        if (ours) { tRebindCount++; f(c, 1, &tAtlasR, tDepthV); return; }
        tForeign++;
    }
    f(c, n, r, d);
}
static void TwoCompose();
// MSAA mode has its own single-draw path, but shares the scene event and private vtable lifetime.
static volatile LONG mEnabled, mSelected;
static bool mScene;
static void MsBegin();
static void MsEnd();
static void MsInstall();
static void MsRelease();
static void STDMETHODCALLTYPE TwoCopyRegion(ID3D11DeviceContext* c, ID3D11Resource* d, UINT ds, UINT x, UINT y, UINT z, ID3D11Resource* s, UINT ss, const D3D11_BOX* b)
{ if (tActive && !tBusy && s == tCam) { tGrabCount++; TwoCompose(); } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, UINT, UINT, UINT, ID3D11Resource*, UINT, const D3D11_BOX*)>(tOrig[46])(c, d, ds, x, y, z, s, ss, b); }
static void STDMETHODCALLTYPE TwoCopy(ID3D11DeviceContext* c, ID3D11Resource* d, ID3D11Resource* s)
{ if (tActive && !tBusy && s == tCam) { tGrabCount++; TwoCompose(); } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, ID3D11Resource*)>(tOrig[47])(c, d, s); }

static void TwoHook(bool on)
{
    void*** object = reinterpret_cast<void***>(context);
    if (!on) { if (tOrig && *object == tMine) *object = tOrig; tOrig = nullptr; return; }
    if (*object != tMine) tOrig = *object;
    memcpy(tMine, tOrig, sizeof(tMine));
    tMine[12] = reinterpret_cast<void*>(&TwoDrawIndexed); tMine[13] = reinterpret_cast<void*>(&TwoDraw); tMine[20] = reinterpret_cast<void*>(&TwoDrawIndexedInstanced); tMine[21] = reinterpret_cast<void*>(&TwoDrawInstanced);
    tMine[8] = reinterpret_cast<void*>(&TwoPsResources); tMine[33] = reinterpret_cast<void*>(&TwoTargets); tMine[44] = reinterpret_cast<void*>(&TwoViewports); tMine[45] = reinterpret_cast<void*>(&TwoScissors);
    tMine[46] = reinterpret_cast<void*>(&TwoCopyRegion); tMine[47] = reinterpret_cast<void*>(&TwoCopy);
    if (mScene) MsInstall();
    *object = tMine;
}

// 아틀라스 -> camRT. 장면 중간(GrabPass)에도 부른다
static void TwoCompose()
{
    tBusy = true;
    if (tVpKnown && tAtLow) TwoSide(context, false);
    SpSave s = {}; s.Get(); ID3D11DeviceContext* c = context;
    c->OMSetRenderTargets(1, &tCamR, nullptr); c->OMSetBlendState(tOpaque, nullptr, 0xffffffff); c->OMSetDepthStencilState(tDsOff, 0);
    ID3D11ShaderResourceView* f[3] = { tAtlasS, tClsS, nullptr }; c->PSSetShaderResources(0, 3, f);
    TwoPass(tCompose, 0, 0, static_cast<float>(tp.W), static_cast<float>(tp.H));
    s.Put(); tBusy = false;
}

static void TwoBegin()
{
    if (InterlockedCompareExchange(&mSelected, 0, 0)) { if (InterlockedCompareExchange(&mEnabled, 0, 0)) MsBegin(); return; }
    ID3D11RenderTargetView* rtv = nullptr; ID3D11DepthStencilView* dsv = nullptr; context->OMGetRenderTargets(1, &rtv, &dsv);
    if (!rtv || !dsv) { tStatus = -20; Drop(rtv); Drop(dsv); return; }
    if (TwoInit(rtv, dsv))
    {
        ID3D11DeviceContext* c = context; SpSave s = {}; s.Get();
        tp.frame++; c->UpdateSubresource(tCb, 0, nullptr, &tp, 0, 0);
        c->OMSetRenderTargets(0, nullptr, nullptr);
        if (tSmallOn) SmallBuild();
        c->CopySubresourceRegion(tAtlas, 0, 0, 0, 0, tCam, 0, nullptr);
        c->ClearDepthStencilView(tDepthV, D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0);
        c->OMSetRenderTargets(1, &tAtlasR, tDepthV);
        c->OMSetBlendState(tOpaque, nullptr, 0xffffffff); c->OMSetDepthStencilState(tDsOff, 0);
        c->PSSetShaderResources(0, 1, &tCamS); TwoPass(tShrink, 0, static_cast<float>(tp.Y0), static_cast<float>(tp.W) / tp.S, static_cast<float>(tp.H) / tp.S);
        c->OMSetBlendState(tNoColor, nullptr, 0xffffffff); c->OMSetDepthStencilState(tDsWrite, 0);
        ID3D11ShaderResourceView* m[3] = { nullptr, tClsS, nullptr }; c->PSSetShaderResources(0, 3, m); if (tp.mode != 4) TwoPass(tMask, 0, 0, static_cast<float>(tp.W), static_cast<float>(tp.H));
        Drop(tCamR); tCamR = rtv; tCamR->AddRef(); Drop(tCamD); tCamD = dsv; tCamD->AddRef();
        s.Put();
        c->OMSetRenderTargets(1, &tAtlasR, tDepthV);
        tVpKnown = false; tAtLow = false; tBound = true; tBusy = false; tActive = true; tSceneCount++;
        TwoHook(true);
        memset(tSlot, 0, sizeof(tSlot)); memset(tSlotLow, 0, sizeof(tSlotLow));
        if (tSmallOn) { ID3D11ShaderResourceView* cur[8]; c->PSGetShaderResources(0, 8, cur); for (UINT i = 0; i < 8; i++) { tSlot[i] = cur[i]; tSlotLow[i] = SmallFor(cur[i]); if (cur[i]) cur[i]->Release(); } }
    }
    Drop(rtv); Drop(dsv);
}

static void TwoEnd()
{
    if (mScene) { MsEnd(); if (!InterlockedCompareExchange(&mEnabled,0,0)) MsRelease(); return; }
    if (InterlockedCompareExchange(&mSelected,0,0)) { if (!InterlockedCompareExchange(&mEnabled,0,0)) MsRelease(); return; }
    if (!tActive) return;
    if (tVpKnown && tAtLow) TwoSide(context, false);
    if (*reinterpret_cast<void***>(context) != tMine) tLost++;   // 장면 중에 런타임이 표를 바꿔 일부 그리기를 놓쳤다
    bool bound = tBound; tActive = false; TwoHook(false);
    ID3D11DeviceContext* c = context; SpSave s = {}; s.Get();
    // 보통은 아틀라스가 걸려 있다. 원래 대상으로 돌려놓을 준비
    c->OMSetRenderTargets(1, &tCamR, nullptr); c->OMSetBlendState(tOpaque, nullptr, 0xffffffff); c->OMSetDepthStencilState(tDsOff, 0);
    ID3D11ShaderResourceView* f[3] = { tAtlasS, tClsS, nullptr }; c->PSSetShaderResources(0, 3, f);
    TwoPass(tCompose, 0, 0, static_cast<float>(tp.W), static_cast<float>(tp.H));
    c->OMSetRenderTargets(0, nullptr, nullptr);
    ID3D11UnorderedAccessView* nu = nullptr; ID3D11ShaderResourceView* ns[4] = {}; c->PSSetShaderResources(0, 3, ns);
    c->CSSetConstantBuffers(0, 1, &tCb); c->CSSetSamplers(0, 1, &tLin);
    ID3D11ShaderResourceView* a[4] = { tAtlasS, tClsS, tPrevS, nullptr };
    if (tp.mode == 4 && tVerifyFile)
    {
        TwoVerifyCollect(false);
        if (!tReadBusy[tReadNext])
        {
            const UINT z[4] = {}; c->ClearUnorderedAccessViewUint(tHistU, z); c->CSSetShader(tVerify, nullptr, 0); c->CSSetUnorderedAccessViews(0, 1, &tHistU, nullptr); c->CSSetShaderResources(0, 4, a); c->Dispatch((tp.W + 7) / 8, (tp.H + 7) / 8, 1);
            c->CSSetUnorderedAccessViews(0, 1, &nu, nullptr); c->CopyResource(tRead[tReadNext], tHist); tReadSong[tReadNext] = tSong; tReadBusy[tReadNext] = true; tReadNext = (tReadNext + 1) % 8;
        }
        else tVerifyDrop++;
    }
    c->CSSetShader(tPick, nullptr, 0); c->CSSetUnorderedAccessViews(0, 1, &tRawU, nullptr); c->CSSetShaderResources(0, 4, a); c->Dispatch((tp.W + 7) / 8, (tp.H + 7) / 8, 1); c->CSSetUnorderedAccessViews(0, 1, &nu, nullptr);
    ID3D11ShaderResourceView* d[4] = { nullptr, nullptr, nullptr, tRawS }; c->CSSetShaderResources(0, 4, d);
    c->CSSetShader(tSpread, nullptr, 0); c->CSSetUnorderedAccessViews(0, 1, &tClsU, nullptr); c->Dispatch((tp.W / 8 + 8) / 8, (tp.H / 8 + 8) / 8, 1); c->CSSetUnorderedAccessViews(0, 1, &nu, nullptr);
    c->CSSetShaderResources(0, 4, ns);
    D3D11_BOX b = { 0, tp.Y0, 0, tp.W / tp.S, tp.Y0 + tp.H / tp.S, 1 }; c->CopySubresourceRegion(tPrev, 0, 0, 0, 0, tAtlas, 0, &b);
    s.Put();
    if (bound) c->OMSetRenderTargets(1, &tCamR, tCamD);   // 유니티가 걸어 둔 줄 아는 대상으로
}

static void TwoCount()
{
    if (!tCls) return;
    context->CopyResource(tStage, tCls); D3D11_MAPPED_SUBRESOURCE m;
    if (FAILED(context->Map(tStage, 0, D3D11_MAP_READ, 0, &m))) return;
    int n[2] = {}; UINT tw = (tp.W + 7) / 8, th = (tp.H + 7) / 8;
    for (UINT y = 0; y < th; y++) { const unsigned char* p = static_cast<const unsigned char*>(m.pData) + y * m.RowPitch; for (UINT x = 0; x < tw; x++) n[p[x] & 1]++; }
    context->Unmap(tStage, 0); memcpy(tCounts, n, sizeof(n));
}

extern "C" __declspec(dllexport) void __stdcall two_set(int s, float tErr, float tUp, float tTime, int dilate, int probe, int mode) { InterlockedExchange(&mSelected,0); tp.S = s; tp.tErr = tErr; tp.tUp = tUp; tp.tTime = tTime; tp.dilate = dilate; tp.probe = probe; tp.mode = mode; }
extern "C" __declspec(dllexport) void __stdcall two_status(int* o) { o[0] = tStatus; o[1] = tSceneCount; o[2] = tDrawCount; o[3] = tGrabCount; o[4] = tRebindCount; o[5] = tForeign; o[6] = tCounts[0]; o[7] = tCounts[1]; o[8] = tLost; tLost = 0; tSceneCount = tDrawCount = tGrabCount = tRebindCount = tForeign = 0; }

extern "C" __declspec(dllexport) void __stdcall two_small(int on) { tSmallOn = on != 0; }
extern "C" __declspec(dllexport) void __stdcall two_ratio(void* tex, float r) { EnterCriticalSection(&tSmallLock); tRatio[static_cast<ID3D11Resource*>(tex)] = r; LeaveCriticalSection(&tSmallLock); }
extern "C" __declspec(dllexport) int __stdcall two_small_status(double* mb) { *mb = tSmallBytes / 1048576.0; return tSmallMade; }
extern "C" __declspec(dllexport) void __stdcall two_filter(int f, float strong) { tp.filt = f; tp.strong = strong; }
extern "C" __declspec(dllexport) void __stdcall two_song(double t) { tSong = t; }
// 렌더 스레드가 쉬는 동안만 부른다 (자동 시험)
extern "C" __declspec(dllexport) int __stdcall two_verify(const char* path) { if (tVerifyFile) { FILE* f = tVerifyFile; tVerifyFile = nullptr; fclose(f); } int d = tVerifyDrop; tVerifyDrop = 0; if (path && *path) { fopen_s(&tVerifyFile, path, "w"); if (tVerifyFile) fputs("song\tfull\tlow\tmse\tover8\tover16\tover32\tmax\n", tVerifyFile); } return d; }

// ---- Half size, standard 4x MSAA; AUTOTEST plugin only ----
static volatile LONG mRequestedMode, mScenes, mDraws, mGrabs, mMisses, mStatus, mGpuPairs;
static UINT mW, mH, mMode; static DXGI_FORMAT mColorFmt, mDepthFmt;
static bool mFailed, mScaled;
static ID3D11Resource *mCam, *mCamDepth;
static ID3D11RenderTargetView* mCamR;
static ID3D11DepthStencilView* mCamD;
static ID3D11Texture2D *mColor, *mDepth, *mInput, *mInputDepth;
static ID3D11RenderTargetView* mR;
static ID3D11DepthStencilView* mD;
static ID3D11ShaderResourceView *mS, *mInputS, *mDepthS, *mInputDepthS;
static ID3D11VertexShader* mVs;
static ID3D11PixelShader *mSeed, *mRestore;
static ID3D11Buffer* mCb;
static ID3D11RasterizerState* mRs;
static UINT mNvp, mNsc; static D3D11_VIEWPORT mVp[16]; static D3D11_RECT mSc[16];
static Slot mQueries[8]; static int mNext, mOpen = -1; static double mLastMs;
static void MsRelease()
{
    Drop(mInputS); Drop(mInput); Drop(mS); Drop(mR); Drop(mD); Drop(mColor); Drop(mDepthS); Drop(mDepth); Drop(mInputDepthS); Drop(mInputDepth);
    Drop(mCamR); Drop(mCamD); Drop(mCam); Drop(mCamDepth);
}

static void MsCollect()
{
    for (int i=0; i<8; i++) { auto& s = mQueries[(mNext+i)%8]; if (s.busy)
    {
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj = {}; UINT64 a = 0, b = 0;
        if (context->GetData(s.disjoint, &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            context->GetData(s.t0, &a, sizeof(a), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK ||
            context->GetData(s.t1, &b, sizeof(b), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) continue;
        s.busy = false;
        if (!dj.Disjoint && dj.Frequency)
        {
            EnterCriticalSection(&lock); mLastMs = 1000.0 * double(b-a) / double(dj.Frequency); mGpuPairs++; LeaveCriticalSection(&lock);
        }
    } }
}
static bool MsShaders()
{
    if (mVs && mSeed && mRestore && mCb && mRs) return true;
    const char* entries[] = { "vs", "seed", "restore" };
    for (int i = 0; i < 3; i++)
    {
        ID3DBlob *b = nullptr, *err = nullptr;
        HRESULT h = D3DCompile(kMsHalf, strlen(kMsHalf), nullptr, nullptr, nullptr, entries[i], i ? "ps_5_0" : "vs_5_0",
            D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_WARNINGS_ARE_ERRORS, 0, &b, &err);
        if (err) { OutputDebugStringA(static_cast<const char*>(err->GetBufferPointer())); err->Release(); }
        if (FAILED(h)) return false;
        if (!i) { Drop(mVs); h = device->CreateVertexShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &mVs); }
        else { auto& ps = i == 1 ? mSeed : mRestore; Drop(ps); h = device->CreatePixelShader(b->GetBufferPointer(), b->GetBufferSize(), nullptr, &ps); }
        b->Release(); if (FAILED(h)) return false;
    }
    Drop(mCb); Drop(mRs);
    D3D11_BUFFER_DESC bd = { 16, D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER, 0, 0, 0 };
    D3D11_RASTERIZER_DESC rd = {}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; rd.DepthClipEnable = TRUE; rd.MultisampleEnable = TRUE;
    return SUCCEEDED(device->CreateBuffer(&bd, nullptr, &mCb)) && SUCCEEDED(device->CreateRasterizerState(&rd, &mRs));
}
static int mInitWhy; static volatile LONG mStencilSets;
static bool MsInit(ID3D11RenderTargetView* r, ID3D11DepthStencilView* d)
{
    mInitWhy = 1; if (!MsShaders() || !TwoShaders()) return false;
    mInitWhy = 2;
    ID3D11Resource *cr = nullptr, *dr = nullptr; ID3D11Texture2D *ct = nullptr, *dt = nullptr;
    r->GetResource(&cr); d->GetResource(&dr);
    HRESULT hr = cr->QueryInterface(&ct); hr |= dr->QueryInterface(&dt);
    D3D11_TEXTURE2D_DESC cd = {}, dd = {}; if (ct) ct->GetDesc(&cd); if (dt) dt->GetDesc(&dd);
    Drop(ct); Drop(dt); Drop(cr); Drop(dr);
    D3D11_RENDER_TARGET_VIEW_DESC rv = {}; r->GetDesc(&rv); D3D11_DEPTH_STENCIL_VIEW_DESC dv = {}; d->GetDesc(&dv);
    if (FAILED(hr) || cd.SampleDesc.Count != 1 || dd.SampleDesc.Count != 1 || cd.ArraySize != 1 || cd.MipLevels != 1 ||
        dd.ArraySize != 1 || cd.Width != dd.Width || cd.Height != dd.Height || rv.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D ||
        dv.ViewDimension != D3D11_DSV_DIMENSION_TEXTURE2D || dv.Flags || dv.Texture2D.MipSlice || rv.Texture2D.MipSlice) return false;
    UINT cq = 0, dq = 0; mInitWhy = 3;
    DXGI_FORMAT depthStorage, depthRead;
    switch (dv.Format)
    {
    case DXGI_FORMAT_D24_UNORM_S8_UINT: depthStorage = DXGI_FORMAT_R24G8_TYPELESS; depthRead = DXGI_FORMAT_R24_UNORM_X8_TYPELESS; break;
    case DXGI_FORMAT_D32_FLOAT: depthStorage = DXGI_FORMAT_R32_TYPELESS; depthRead = DXGI_FORMAT_R32_FLOAT; break;
    case DXGI_FORMAT_D16_UNORM: depthStorage = DXGI_FORMAT_R16_TYPELESS; depthRead = DXGI_FORMAT_R16_UNORM; break;
    case DXGI_FORMAT_D32_FLOAT_S8X24_UINT: depthStorage = DXGI_FORMAT_R32G8X24_TYPELESS; depthRead = DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS; break;
    default: return false;
    }
    mInitWhy = 4;
    if (FAILED(device->CheckMultisampleQualityLevels(rv.Format, 4, &cq)) || !cq ||
        FAILED(device->CheckMultisampleQualityLevels(dv.Format, 4, &dq)) || !dq) return false;
    if (mColor && cd.Width == mW && cd.Height == mH && rv.Format == mColorFmt && dv.Format == mDepthFmt) return true;
    Drop(mInputS); Drop(mInput); Drop(mS); Drop(mR); Drop(mD); Drop(mColor); Drop(mDepthS); Drop(mDepth); Drop(mInputDepthS); Drop(mInputDepth);
    mW = cd.Width; mH = cd.Height; mColorFmt = rv.Format; mDepthFmt = dv.Format;
    D3D11_TEXTURE2D_DESC o = {}; o.Width = (mW+1)/2; o.Height = (mH+1)/2; o.ArraySize = o.MipLevels = 1;
    o.Format = rv.Format; o.SampleDesc.Count = 4; o.SampleDesc.Quality = D3D11_STANDARD_MULTISAMPLE_PATTERN; o.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    hr = device->CreateTexture2D(&o, nullptr, &mColor);
    if (SUCCEEDED(hr)) hr = device->CreateRenderTargetView(mColor, nullptr, &mR);
    if (SUCCEEDED(hr)) hr = device->CreateShaderResourceView(mColor, nullptr, &mS);
    o.Format = depthStorage; o.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;
    if (SUCCEEDED(hr)) hr = device->CreateTexture2D(&o, nullptr, &mDepth);
    D3D11_DEPTH_STENCIL_VIEW_DESC mDv = {}; mDv.Format = dv.Format; mDv.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2DMS;
    if (SUCCEEDED(hr)) hr = device->CreateDepthStencilView(mDepth, &mDv, &mD);
    D3D11_SHADER_RESOURCE_VIEW_DESC mSv = {}; mSv.Format = depthRead; mSv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DMS;
    if (SUCCEEDED(hr)) hr = device->CreateShaderResourceView(mDepth, &mSv, &mDepthS);
    // A separate input also supports camRTs lacking BIND_SHADER_RESOURCE and avoids an RTV/SRV hazard.
    o.Width = mW; o.Height = mH; o.Format = rv.Format; o.SampleDesc.Count = 1; o.SampleDesc.Quality = 0; o.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    if (SUCCEEDED(hr)) hr = device->CreateTexture2D(&o, nullptr, &mInput);
    if (SUCCEEDED(hr)) hr = device->CreateShaderResourceView(mInput, nullptr, &mInputS);
    o.Format = depthStorage;
    if (SUCCEEDED(hr)) hr = device->CreateTexture2D(&o, nullptr, &mInputDepth);
    mSv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; mSv.Texture2D.MipLevels = 1;
    if (SUCCEEDED(hr)) hr = device->CreateShaderResourceView(mInputDepth, &mSv, &mInputDepthS);
    if (FAILED(hr)) { mInitWhy = 5; Drop(mColor); return false; }
    return true;
}
static void MsPass(ID3D11PixelShader* ps, UINT w, UINT h)
{
    auto c = context; D3D11_VIEWPORT v = { 0, 0, float(w), float(h), 0, 1 };
    c->RSSetViewports(1, &v); c->RSSetState(mRs); c->OMSetBlendState(tOpaque, nullptr, 0xffffffff); c->OMSetDepthStencilState(tDsWrite, 0);
    c->IASetInputLayout(nullptr); c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    c->VSSetShader(mVs, nullptr, 0); c->GSSetShader(nullptr, nullptr, 0); c->HSSetShader(nullptr, nullptr, 0); c->DSSetShader(nullptr, nullptr, 0);
    c->PSSetShader(ps, nullptr, 0); c->PSSetConstantBuffers(0, 1, &mCb); c->Draw(3, 0);
}
static void MsCompose()
{
    tBusy = true; SpSave s = {}; s.Get();
    context->OMSetRenderTargets(1, &mCamR, mCamD);
    ID3D11ShaderResourceView* src[4] = { nullptr, mS, mDepthS, nullptr }; context->PSSetShaderResources(0, 4, src);
    MsPass(mRestore, mW, mH); s.Put(); tBusy = false;
}
static void MsScale(bool low)
{
    if (mScaled == low) return;
    D3D11_VIEWPORT v[16]; D3D11_RECT r[16]; memcpy(v, mVp, sizeof(v)); memcpy(r, mSc, sizeof(r));
    if (low)
    {
        for (UINT i=0; i<mNvp; i++) { v[i].TopLeftX *= .5f; v[i].TopLeftY *= .5f; v[i].Width *= .5f; v[i].Height *= .5f; }
        for (UINT i=0; i<mNsc; i++) { r[i].left = LONG(floor(r[i].left*.5)); r[i].top = LONG(floor(r[i].top*.5)); r[i].right = LONG(ceil(r[i].right*.5)); r[i].bottom = LONG(ceil(r[i].bottom*.5)); }
    }
    reinterpret_cast<PfVp>(tOrig[44])(context, mNvp, v); reinterpret_cast<PfSc>(tOrig[45])(context, mNsc, r); mScaled = low;
}
static void MsFail(int why)
{
    if (mFailed) return;
    MsCompose(); MsScale(false); reinterpret_cast<PfRt>(tOrig[33])(context, 1, &mCamR, mCamD);
    mFailed = true; InterlockedIncrement(&mMisses); InterlockedExchange(&mStatus, why); InterlockedExchange(&mEnabled, 0);
}
static void STDMETHODCALLTYPE MsVp(ID3D11DeviceContext* c, UINT n, const D3D11_VIEWPORT* v)
{
    if (tBusy || mFailed) { reinterpret_cast<PfVp>(tOrig[44])(c,n,v); return; }
    mNvp = n; if (n) memcpy(mVp,v,n*sizeof(*v)); mScaled = false; MsScale(true);
}
static void STDMETHODCALLTYPE MsSc(ID3D11DeviceContext* c, UINT n, const D3D11_RECT* r)
{
    if (tBusy || mFailed) { reinterpret_cast<PfSc>(tOrig[45])(c,n,r); return; }
    mNsc = n; if (n) memcpy(mSc,r,n*sizeof(*r)); mScaled = false; MsScale(true);
}
static void STDMETHODCALLTYPE MsTargets(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView* const* r, ID3D11DepthStencilView* d)
{
    auto f = reinterpret_cast<PfRt>(tOrig[33]); if (tBusy || mFailed) { f(c,n,r,d); return; }
    ID3D11Resource* res = nullptr; if (n == 1 && r && r[0]) r[0]->GetResource(&res);
    bool ok = res == mCam && r[0] == mCamR && d == mCamD; Drop(res);
    if (!ok) { MsFail(-104); f(c,n,r,d); return; }
    f(c,1,&mR,mD);
}
#define MS_DRAW(CALL) if (!tBusy && !mFailed) InterlockedIncrement(&mDraws); CALL;
static void STDMETHODCALLTYPE MsDi(ID3D11DeviceContext* c, UINT n, UINT s, INT b) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,INT)>(tOrig[12]); MS_DRAW(f(c,n,s,b)) }
static void STDMETHODCALLTYPE MsDr(ID3D11DeviceContext* c, UINT n, UINT s) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT)>(tOrig[13]); MS_DRAW(f(c,n,s)) }
static void STDMETHODCALLTYPE MsDii(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, INT b, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,UINT,INT,UINT)>(tOrig[20]); MS_DRAW(f(c,n,i,s,b,si)) }
static void STDMETHODCALLTYPE MsDri(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,UINT,UINT,UINT)>(tOrig[21]); MS_DRAW(f(c,n,i,s,si)) }
static void STDMETHODCALLTYPE MsAuto(ID3D11DeviceContext* c) { if (!tBusy) MsFail(-105); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*)>(tOrig[38])(c); }
static void STDMETHODCALLTYPE MsIndirectI(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT o) { if (!tBusy) MsFail(-105); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,UINT)>(tOrig[39])(c,b,o); }
static void STDMETHODCALLTYPE MsIndirect(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT o) { if (!tBusy) MsFail(-105); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,UINT)>(tOrig[40])(c,b,o); }
static void STDMETHODCALLTYPE MsCopyRegion(ID3D11DeviceContext* c, ID3D11Resource* d, UINT ds, UINT x, UINT y, UINT z, ID3D11Resource* s, UINT ss, const D3D11_BOX* b)
{
    if (!tBusy && !mFailed) { if (d == mCam || d == mCamDepth) MsFail(-106); else if (s == mCam || s == mCamDepth) { InterlockedIncrement(&mGrabs); MsCompose(); } }
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Resource*,UINT,UINT,UINT,UINT,ID3D11Resource*,UINT,const D3D11_BOX*)>(tOrig[46])(c,d,ds,x,y,z,s,ss,b);
}
static void STDMETHODCALLTYPE MsCopy(ID3D11DeviceContext* c, ID3D11Resource* d, ID3D11Resource* s)
{
    if (!tBusy && !mFailed) { if (d == mCam || d == mCamDepth) MsFail(-106); else if (s == mCam || s == mCamDepth) { InterlockedIncrement(&mGrabs); MsCompose(); } }
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Resource*,ID3D11Resource*)>(tOrig[47])(c,d,s);
}
static void STDMETHODCALLTYPE MsClearRt(ID3D11DeviceContext* c, ID3D11RenderTargetView* r, const FLOAT* color)
{
    if (!tBusy && !mFailed && r == mCamR) r = mR;
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11RenderTargetView*,const FLOAT*)>(tOrig[50])(c,r,color);
}
static void STDMETHODCALLTYPE MsClearDepth(ID3D11DeviceContext* c, ID3D11DepthStencilView* d, UINT f, FLOAT z, UINT8 s)
{
    if (!tBusy && !mFailed && d == mCamD) d = mD;
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11DepthStencilView*,UINT,FLOAT,UINT8)>(tOrig[53])(c,d,f,z,s);
}
static void STDMETHODCALLTYPE MsUavTargets(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView* const* r, ID3D11DepthStencilView* d, UINT start, UINT count, ID3D11UnorderedAccessView* const* u, const UINT* initial)
{
    if (!tBusy) MsFail(-107);
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,UINT,ID3D11RenderTargetView* const*,ID3D11DepthStencilView*,UINT,UINT,ID3D11UnorderedAccessView* const*,const UINT*)>(tOrig[34])(c,n,r,d,start,count,u,initial);
}
static void STDMETHODCALLTYPE MsCommands(ID3D11DeviceContext* c, ID3D11CommandList* list, BOOL restore)
{
    if (!tBusy) MsFail(-108);
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11CommandList*,BOOL)>(tOrig[58])(c,list,restore);
}
static void STDMETHODCALLTYPE MsClearState(ID3D11DeviceContext* c)
{
    if (!tBusy) MsFail(-109);
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*)>(tOrig[110])(c);
}
static bool MsStencil(ID3D11DepthStencilState* s)
{
    D3D11_DEPTH_STENCIL_DESC d = {}; if (s) s->GetDesc(&d); return d.StencilEnable != FALSE;
}
static void STDMETHODCALLTYPE MsDepthState(ID3D11DeviceContext* c, ID3D11DepthStencilState* s, UINT ref)
{
    if (!tBusy && !mFailed && MsStencil(s)) InterlockedIncrement(&mStencilSets); // 스텐실은 0 으로 비운 채 시작한다(카메라 시작 때 0 이라고 가정).
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11DepthStencilState*,UINT)>(tOrig[36])(c,s,ref);
}
static void STDMETHODCALLTYPE MsBlendState(ID3D11DeviceContext* c, ID3D11BlendState* s, const FLOAT* f, UINT mask)
{
    if (!tBusy && !mFailed && mask != 0 && mask != 0xffffffff) MsFail(-112);
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11BlendState*,const FLOAT*,UINT)>(tOrig[35])(c,s,f,mask);
}
static void MsInstall()
{
    tMine[12] = reinterpret_cast<void*>(&MsDi); tMine[13] = reinterpret_cast<void*>(&MsDr); tMine[20] = reinterpret_cast<void*>(&MsDii); tMine[21] = reinterpret_cast<void*>(&MsDri);
    tMine[33] = reinterpret_cast<void*>(&MsTargets); tMine[34] = reinterpret_cast<void*>(&MsUavTargets);
    tMine[36] = reinterpret_cast<void*>(&MsDepthState);
    tMine[35] = reinterpret_cast<void*>(&MsBlendState);
    tMine[38] = reinterpret_cast<void*>(&MsAuto); tMine[39] = reinterpret_cast<void*>(&MsIndirectI); tMine[40] = reinterpret_cast<void*>(&MsIndirect);
    tMine[44] = reinterpret_cast<void*>(&MsVp); tMine[45] = reinterpret_cast<void*>(&MsSc);
    tMine[46] = reinterpret_cast<void*>(&MsCopyRegion); tMine[47] = reinterpret_cast<void*>(&MsCopy);
    tMine[50] = reinterpret_cast<void*>(&MsClearRt); tMine[53] = reinterpret_cast<void*>(&MsClearDepth); tMine[58] = reinterpret_cast<void*>(&MsCommands); tMine[110] = reinterpret_cast<void*>(&MsClearState);
}
static void MsBegin()
{
    MsCollect(); if (mScene) return;
    ID3D11RenderTargetView* rt[8] = {}; ID3D11DepthStencilView* ds = nullptr; context->OMGetRenderTargets(8, rt, &ds);
    bool one = rt[0] && ds; for (int i=1; i<8; i++) if (rt[i]) one = false;
    ID3D11DepthStencilState* depthState = nullptr; UINT stencilRef = 0; context->OMGetDepthStencilState(&depthState,&stencilRef);
    Drop(depthState); // 장면 시작 때 남아 있는 상태는 보지 않는다(장면 안에서 다시 설정됨).
    ID3D11BlendState* blendState = nullptr; FLOAT blendFactor[4]; UINT sampleMask = 0; context->OMGetBlendState(&blendState,blendFactor,&sampleMask); Drop(blendState);

    int why = !(rt[0] && ds) ? -1011 : 0; if (rt[0] && ds) { for (int i=1;i<8;i++) if (rt[i]) why = -1012; }
    bool ok = one && MsInit(rt[0],ds);
    if (one && !ok) why = -1020 - mInitWhy; else if (!one && why == 0) why = -1013;
    if (ok)
    {
        Drop(mCamR); Drop(mCamD); Drop(mCam); Drop(mCamDepth); mCamR = rt[0]; mCamR->AddRef(); mCamD = ds; mCamD->AddRef(); rt[0]->GetResource(&mCam); ds->GetResource(&mCamDepth);
        mMode = UINT(InterlockedCompareExchange(&mRequestedMode,0,0)); UINT p[4] = { mW,mH,mMode,0 }; context->UpdateSubresource(mCb,0,nullptr,p,0,0);
        auto& q = mQueries[mNext]; mOpen = -1;
        if (!q.busy && Make(q)) { context->Begin(q.disjoint); context->End(q.t0); mOpen = mNext; mNext = (mNext+1)%8; }
        SpSave saved = {}; saved.Get(); context->OMSetRenderTargets(0,nullptr,nullptr);
        context->CopyResource(mInput,mCam); context->CopyResource(mInputDepth,mCamDepth); context->ClearDepthStencilView(mD,D3D11_CLEAR_STENCIL,0,0); context->OMSetRenderTargets(1,&mR,mD);
        ID3D11ShaderResourceView* src[4] = { mInputS,nullptr,nullptr,mInputDepthS }; context->PSSetShaderResources(0,4,src); MsPass(mSeed,(mW+1)/2,(mH+1)/2);
        saved.Put(); context->OMSetRenderTargets(1,&mR,mD);
        mNvp = mNsc = 16; context->RSGetViewports(&mNvp,mVp); context->RSGetScissorRects(&mNsc,mSc);
        mFailed = mScaled = false; mScene = true; TwoHook(true); MsScale(true); InterlockedIncrement(&mScenes); InterlockedExchange(&mStatus,0);
    }
    else { InterlockedIncrement(&mMisses); InterlockedExchange(&mStatus,why); InterlockedExchange(&mEnabled,0); }
    for (auto& r : rt) Drop(r); Drop(ds);
}
static void MsEnd()
{
    bool lost = *reinterpret_cast<void***>(context) != tMine;
    if (!mFailed) MsCompose();
    MsScale(false); TwoHook(false);
    if (!mFailed) context->OMSetRenderTargets(1,&mCamR,mCamD);
    if (lost) { InterlockedIncrement(&mMisses); InterlockedExchange(&mEnabled,0); InterlockedExchange(&mStatus,-110); }
    mScene = false;
    if (mOpen >= 0) { auto& q = mQueries[mOpen]; context->End(q.t1); context->End(q.disjoint); q.busy = true; mOpen = -1; }
}
extern "C" __declspec(dllexport) void __stdcall two_msaa_set(int on, int samples, int mode)
{
    InterlockedExchange(&mSelected,1);
    InterlockedExchange(&mRequestedMode,mode);
    InterlockedExchange(&mEnabled,on && samples == 4 && (mode == 0 || mode == 1));
}
extern "C" __declspec(dllexport) void __stdcall two_msaa_status(int* o, double* ms)
{
    o[0] = InterlockedCompareExchange(&mEnabled,0,0); o[1] = InterlockedCompareExchange(&mStatus,0,0);
    o[2] = InterlockedCompareExchange(&mScenes,0,0); o[3] = InterlockedCompareExchange(&mDraws,0,0); o[4] = InterlockedCompareExchange(&mGrabs,0,0); o[5] = InterlockedCompareExchange(&mMisses,0,0);
    EnterCriticalSection(&lock); o[6] = mGpuPairs; *ms = mLastMs; LeaveCriticalSection(&lock);
}
#endif // MSAACHECK_SHADER_ONLY
