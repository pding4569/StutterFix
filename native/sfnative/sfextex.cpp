// 외부 텍스처(2026-12-21): 미리 푼 그림을 유니티 CPU 쪽 텍스처 메모리를 거치지 않고 D3D11 텍스처로 바로 만든다.
// 유니티가 새로 잡은 텍스처 메모리에 처음 쓸 때의 페이지 폴트(HELLO 넣기 0.8초, DD 1.4초)를 없앤다.
// 유니티는 Texture2D.CreateExternalTexture 로 이 텍스처를 쓴다(소유하지 않음: 해제는 sf_ext_release). StutterFix 자체 구현.
#include <d3d11_2.h>
#include <stdint.h>
#include <string.h>
#include <vector>
#include <mutex>
#include <condition_variable>
#include <chrono>
#include <new>
#include <unordered_map>

static ID3D11Device* g_dev = nullptr;

// res: 유니티 텍스처의 GetNativeTexturePtr (ID3D11Resource). 장치를 얻고 그 텍스처의 설명을 out[0..5] 에 쓴다:
// 형식, 쓰임새, 묶기, CPU 접근, 기타, 밉 수. 돌려주는 값: 장치 생성 플래그(실패 -1)
extern "C" __declspec(dllexport) int sf_ext_probe(void* res, int* out)
{
    if (!res || !out) return -1;
    ID3D11Resource* r = static_cast<ID3D11Resource*>(res);
    ID3D11Texture2D* t = nullptr;
    if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t))) || !t) return -1;
    D3D11_TEXTURE2D_DESC d; t->GetDesc(&d);
    out[0] = (int)d.Format; out[1] = (int)d.Usage; out[2] = (int)d.BindFlags; out[3] = (int)d.CPUAccessFlags; out[4] = (int)d.MiscFlags; out[5] = (int)d.MipLevels;
    if (!g_dev) t->GetDevice(&g_dev);
    t->Release();
    return g_dev ? (int)g_dev->GetCreationFlags() : -1;
}

// 한 장(밉 1개) 만들기. data 는 유니티 LoadRawTextureData 에 넘길 바이트 그대로, pitch = 한 줄(블록 줄) 바이트. 실패하면 nullptr
extern "C" __declspec(dllexport) void* sf_ext_create(int w, int h, int format, int bind, int misc, const void* data, int pitch)
{
    if (!g_dev || w <= 0 || h <= 0 || !data || pitch <= 0) return nullptr;
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = (UINT)w; d.Height = (UINT)h; d.MipLevels = 1; d.ArraySize = 1; d.Format = (DXGI_FORMAT)format;
    d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = (UINT)bind; d.MiscFlags = (UINT)misc;
    D3D11_SUBRESOURCE_DATA s = {}; s.pSysMem = data; s.SysMemPitch = (UINT)pitch;
    ID3D11Texture2D* t = nullptr;
    if (FAILED(g_dev->CreateTexture2D(&d, &s, &t))) return nullptr;
    return t;
}

// ── 똑같은 64KB 칸 함께 쓰기 (2026-12-22) ──
// 큰 그림은 대부분이 완전히 투명하거나 같은 색이라 64KB 칸(BC7 256x256, BC1 512x256)의 내용이 같은 곳이 많다
// (Exit p1_cyber_blur 8304x5588: 726칸 중 서로 다른 것 22칸). D3D11 tiled resource 로 같은 칸을 메모리 한 곳에 잇는다.
// 샘플링하는 값은 비트까지 같고(시험 그림 6장 픽셀 차이 0) GPU 가 읽는 메모리만 준다: 그 그림 전체가 보일 때 0.66 -> 0.23ms, 44.3 -> 1.4MB.
// 작업 스레드: 같은 칸 찾기 + 서로 다른 칸의 내용 모으기(D3D 호출 없음).
// 렌더 스레드(sf_ext_tiled_func 이벤트): 텍스처·저장소 만들기, 칸 잇기, 올리기, 쓰지 않은 것 버리기.
// 칸 텍스처에 관한 D3D 호출은 모두 렌더 스레드에서만 한다: 다른 스레드에서 CreateTexture2D(TILED) 를 부르는 동안 렌더 스레드가
// UpdateTileMappings 를 부르면 NVIDIA 드라이버 안에서 둘 다 영원히 기다렸다(2026-12-22, Exit·Arche·HELLO 열기가 멈춤).
// 게임 밖 재현(tools/TileRace): 만들기를 다른 스레드에서 하면 서로 잠가도 바로 죽고, 렌더 스레드에서만 하면 30초 동안 이상 없음.
// 칸 저장소의 수명은 D3D11 런타임이 잇기까지 세어 관리한다(문서: Operations available on tile pools). 그래서 이은 뒤 바로 놓는다.
struct TiledJob
{
    int w, h, format, bind, misc; UINT nx, ny, tw, th; long state; bool dropped;   // state: 0 아직, 1 만듦, -1 실패 (g_tlock 안에서만)
    ID3D11Texture2D* tex;
    std::vector<UINT> map;      // 칸 -> 저장소 칸
    std::vector<uint8_t> data;  // 서로 다른 칸의 내용(64KB 씩)
};
static std::mutex g_tlock;
static std::condition_variable g_tdone;
static std::vector<TiledJob*> g_tqueue;    // 렌더 스레드가 할 일: 만들기 또는(dropped) 버리기
static volatile long g_tpending = 0, g_filled = 0, g_fillFailed = 0;
static int g_tier = -1;
static volatile long g_probe = 0;         // 처음 쓸 때 해 보는 시험: 0 아직, 1 맞음, -1 다름(이 기능만 끔)

static int TiledTier()
{
    if (g_tier >= 0) return g_tier;
    int tier = 0; ID3D11Device2* d2 = nullptr;
    if (SUCCEEDED(g_dev->QueryInterface(__uuidof(ID3D11Device2), reinterpret_cast<void**>(&d2))) && d2)
    {
        D3D11_FEATURE_DATA_D3D11_OPTIONS1 o = {};
        if (SUCCEEDED(d2->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS1, &o, sizeof(o)))) tier = (int)o.TiledResourcesTier;
        d2->Release();
    }
    // 소프트웨어 그래픽(WARP, 드라이버가 없거나 가상 PC)은 할 수 있다고 하지만 압축 텍스처를 칸으로 읽으면 죽는다
    // (tools/TileRace/warp.cpp: 칸을 합치지 않은 표준 쓰임에서도, 저장소를 잡고 있어도 같은 자리. 윈도우 10 19041)
    IDXGIDevice* xd = nullptr; IDXGIAdapter* xa = nullptr;
    if (tier && SUCCEEDED(g_dev->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&xd))) && xd)
    {
        if (SUCCEEDED(xd->GetAdapter(&xa)) && xa) { DXGI_ADAPTER_DESC ad = {}; if (SUCCEEDED(xa->GetDesc(&ad)) && ad.VendorId == 0x1414) tier = 0; xa->Release(); }
        xd->Release();
    }
    return g_tier = tier;
}

static uint64_t HashTile(const uint8_t* p, size_t pitch, UINT bytes, UINT rows)
{
    uint64_t a = 0x9E3779B97F4A7C15ull, b = 0xC2B2AE3D27D4EB4Full, c = 0x165667B19E3779F9ull, d = 0x27D4EB2F165667C5ull;
    for (UINT y = 0; y < rows; y++, p += pitch)
    {
        UINT i = 0;
        for (; i + 32 <= bytes; i += 32)
        {
            uint64_t v[4]; memcpy(v, p + i, 32);
            a = (a ^ v[0]) * 0xFF51AFD7ED558CCDull; a ^= a >> 32;
            b = (b ^ v[1]) * 0xC4CEB9FE1A85EC53ull; b ^= b >> 32;
            c = (c ^ v[2]) * 0x9FB21C651E98DF25ull; c ^= c >> 32;
            d = (d ^ v[3]) * 0xD6E8FEB86659FD93ull; d ^= d >> 32;
        }
        for (; i + 8 <= bytes; i += 8) { uint64_t v; memcpy(&v, p + i, 8); a = (a ^ v) * 0xFF51AFD7ED558CCDull; a ^= a >> 32; }
    }
    uint64_t h = a ^ (b << 17 | b >> 47) ^ (c << 31 | c >> 33) ^ (d << 47 | d >> 17);
    h ^= ((uint64_t)bytes << 32) | rows; h *= 0xFF51AFD7ED558CCDull; return h ^ (h >> 29);
}

// blockBytes: 블록(압축) 하나의 바이트(BC7·DXT5 16, BC1 8), 4 이면 압축 안 한 RGBA32(칸 128x128 픽셀). out[0] 모든 칸, out[1] 서로 다른 칸.
// 어느 스레드에서나. 합쳐서 minSave 칸 넘게 줄지 않거나 장치가 못 하면 nullptr(호출한 쪽이 보통 텍스처를 만든다).
// 돌려준 것은 sf_ext_tiled_take 또는 sf_ext_tiled_drop 으로 한 번 끝낸다.
extern "C" __declspec(dllexport) void* sf_ext_tiled_prepare(int w, int h, int format, int bind, int misc, const void* data, int pitch, int blockBytes, int minSave, int* out)
{
    if (!g_dev || !data || !out || (blockBytes != 4 && blockBytes != 8 && blockBytes != 16)) return nullptr;
    out[0] = out[1] = 0;
    const bool raw = blockBytes == 4;
    if (raw ? pitch != w * 4 : (w & 3) || (h & 3) || pitch != w / 4 * blockBytes) return nullptr;
    const UINT TB = raw ? 512 : 1024, TR = raw ? 128 : 64, tw = TB / (UINT)blockBytes * (raw ? 1 : 4), th = raw ? 128 : 256;   // 칸 한 줄 바이트, 칸의 블록 줄 수, 칸의 픽셀 크기
    if ((UINT)w < tw || (UINT)h < th || TiledTier() < 2 || g_probe < 0) return nullptr;
    const UINT rows = raw ? (UINT)h : (UINT)h / 4, nx = ((UINT)pitch + TB - 1) / TB, ny = (rows + TR - 1) / TR, n = nx * ny;
    if (n < 2 || (int)n <= minSave || nx > 0xFFFF || ny > 0xFFFF) return nullptr;
    const uint8_t* src = static_cast<const uint8_t*>(data);
    TiledJob* job = nullptr;
    try
    {
        std::vector<UINT> map(n), first; std::unordered_multimap<uint64_t, UINT> seen; seen.reserve(n);
        for (UINT i = 0; i < n; i++)
        {
            const UINT tx = i % nx, ty = i / nx;
            const UINT cb = (UINT)pitch - tx * TB < TB ? (UINT)pitch - tx * TB : TB, cr = rows - ty * TR < TR ? rows - ty * TR : TR;
            const uint8_t* p = src + (size_t)ty * TR * pitch + tx * TB;
            const uint64_t hv = HashTile(p, (size_t)pitch, cb, cr);
            UINT found = 0xFFFFFFFFu;
            auto range = seen.equal_range(hv);
            for (auto it = range.first; it != range.second && found == 0xFFFFFFFFu; ++it)
            {
                // 해시가 같아도 크기와 내용을 끝까지 비교한다. 크기가 다른 칸(가장자리의 잘린 칸과 안쪽 칸)을 이으면 내용이 같아도 틀린 픽셀이 나온다(tools/TileRace/warp.cpp loose)
                const UINT j = first[it->second], jx = j % nx, jy = j / nx;
                const UINT jb = (UINT)pitch - jx * TB < TB ? (UINT)pitch - jx * TB : TB, jr = rows - jy * TR < TR ? rows - jy * TR : TR;
                if (jb != cb || jr != cr) continue;
                const uint8_t* q = src + (size_t)jy * TR * pitch + jx * TB; bool same = true;
                for (UINT y = 0; y < cr && same; y++) same = memcmp(p + (size_t)y * pitch, q + (size_t)y * pitch, cb) == 0;
                if (same) found = it->second;
            }
            if (found == 0xFFFFFFFFu) { found = (UINT)first.size(); first.push_back(i); seen.emplace(hv, found); }
            map[i] = found;
        }
        const UINT u = (UINT)first.size(); out[0] = (int)n; out[1] = (int)u;
        if ((int)(n - u) < minSave) return nullptr;
        job = new TiledJob(); job->w = w; job->h = h; job->format = format; job->bind = bind; job->misc = misc; job->nx = nx; job->ny = ny; job->tw = tw; job->th = th;
        job->state = 0; job->dropped = false; job->tex = nullptr;
        job->data.assign((size_t)u * 65536, 0);
        for (UINT k = 0; k < u; k++)
        {
            const UINT i = first[k], tx = i % nx, ty = i / nx;
            const UINT cb = (UINT)pitch - tx * TB < TB ? (UINT)pitch - tx * TB : TB, cr = rows - ty * TR < TR ? rows - ty * TR : TR;
            for (UINT y = 0; y < cr; y++) memcpy(&job->data[(size_t)k * 65536 + (size_t)y * TB], src + ((size_t)ty * TR + y) * pitch + tx * TB, cb);
        }
        job->map.swap(map);
        std::lock_guard<std::mutex> g(g_tlock); g_tqueue.push_back(job); InterlockedIncrement(&g_tpending);
        return job;
    }
    catch (...) { delete job; return nullptr; }
}

// 렌더 스레드에서만
static ID3D11Texture2D* MakeTiled(ID3D11Device2* d2, ID3D11DeviceContext2* c, TiledJob* job)
{
    const UINT n = (UINT)job->map.size(), u = (UINT)(job->data.size() / 65536);
    std::vector<UINT> flags(n, D3D11_TILE_RANGE_REUSE_SINGLE_TILE), count(n, 1); std::vector<char> done(u, 0);
    ID3D11Texture2D* tex = nullptr; ID3D11Buffer* pool = nullptr;
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = (UINT)job->w; d.Height = (UINT)job->h; d.MipLevels = 1; d.ArraySize = 1; d.Format = (DXGI_FORMAT)job->format;
    d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = (UINT)job->bind; d.MiscFlags = (UINT)job->misc | D3D11_RESOURCE_MISC_TILED;
    if (FAILED(d2->CreateTexture2D(&d, nullptr, &tex)) || !tex) return nullptr;
    // 장치가 말하는 칸 배치가 우리가 센 것과 같을 때만
    UINT total = 0, subs = 1; D3D11_PACKED_MIP_DESC pm = {}; D3D11_TILE_SHAPE ts = {}; D3D11_SUBRESOURCE_TILING st = {};
    d2->GetResourceTiling(tex, &total, &pm, &ts, &subs, 0, &st);
    bool ok = total == n && pm.NumPackedMips == 0 && subs == 1 && ts.WidthInTexels == job->tw && ts.HeightInTexels == job->th && st.WidthInTiles == job->nx
        && st.HeightInTiles == job->ny && st.StartTileIndexInOverallResource == 0;
    if (ok)
    {
        D3D11_BUFFER_DESC b = {}; b.ByteWidth = u * 65536; b.Usage = D3D11_USAGE_DEFAULT; b.MiscFlags = D3D11_RESOURCE_MISC_TILE_POOL;
        ok = SUCCEEDED(d2->CreateBuffer(&b, nullptr, &pool)) && pool;
    }
    if (ok)
    {
        D3D11_TILED_RESOURCE_COORDINATE at = {}; D3D11_TILE_REGION_SIZE all = {};
        all.NumTiles = n; all.bUseBox = TRUE; all.Width = job->nx; all.Height = (UINT16)job->ny; all.Depth = 1;
        ok = SUCCEEDED(c->UpdateTileMappings(tex, 1, &at, &all, pool, n, flags.data(), job->map.data(), count.data(), 0));
        for (UINT i = 0; ok && i < n; i++)
        {
            const UINT k = job->map[i]; if (done[k]) continue;
            done[k] = 1; at.X = i % job->nx; at.Y = i / job->nx;
            D3D11_TILE_REGION_SIZE one = {}; one.NumTiles = 1;
            c->UpdateTiles(tex, &at, &one, &job->data[(size_t)k * 65536], 0);
        }
    }
    if (pool) pool->Release();
    if (!ok) { tex->Release(); return nullptr; }
    return tex;
}

// 드라이버마다 칸을 제대로 잇는지 한 번 해 본다(렌더 스레드, 맵을 여는 동안 몇 ms): 무작위 내용의 칸을 섞어 이은 텍스처를 보통 텍스처로 복사해 읽고,
// 우리가 넣은 것과 한 바이트라도 다르면 이 기능을 쓰지 않는다(모두 보통 텍스처로).
static bool ProbeFormat(ID3D11Device2* d2, ID3D11DeviceContext2* c, DXGI_FORMAT format, UINT w, UINT h, UINT blockBytes)
{
    TiledJob job; const bool raw = blockBytes == 4; const UINT TB = raw ? 512 : 1024, TR = raw ? 128 : 64, px = raw ? 1 : 4;
    job.w = (int)w; job.h = (int)h; job.format = (int)format; job.bind = D3D11_BIND_SHADER_RESOURCE; job.misc = 0; job.tw = TB / blockBytes * px; job.th = TR * px; job.state = 0; job.dropped = false; job.tex = nullptr;
    const UINT pitch = w / px * blockBytes, rows = h / px, n = (job.nx = (pitch + TB - 1) / TB) * (job.ny = (rows + TR - 1) / TR), u = 3;
    if (pitch % TB || rows % TR || n < 6) return false;
    job.data.resize(u * 65536); uint32_t r = 2463534242u; for (size_t i = 0; i < job.data.size(); i += 4) { r ^= r << 13; r ^= r >> 17; r ^= r << 5; memcpy(&job.data[i], &r, 4); }
    job.map.resize(n); for (UINT i = 0; i < n; i++) job.map[i] = i < u ? u - 1 - i : (i * 7 + i / job.nx) % u;
    ID3D11Texture2D* t = MakeTiled(d2, c, &job); if (!t) return false;
    D3D11_TEXTURE2D_DESC d = {}; d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1; d.Format = format; d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_STAGING; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ID3D11Texture2D* s = nullptr; bool ok = SUCCEEDED(d2->CreateTexture2D(&d, nullptr, &s)) && s;
    if (ok)
    {
        c->CopyResource(s, t); D3D11_MAPPED_SUBRESOURCE m = {}; ok = SUCCEEDED(c->Map(s, 0, D3D11_MAP_READ, 0, &m));
        if (ok)
        {
            for (UINT i = 0; ok && i < n; i++) for (UINT y = 0; y < TR && ok; y++)
                ok = memcmp(static_cast<uint8_t*>(m.pData) + (size_t)(i / job.nx * TR + y) * m.RowPitch + (size_t)(i % job.nx) * TB, &job.data[(size_t)job.map[i] * 65536 + (size_t)y * TB], TB) == 0;
            c->Unmap(s, 0);
        }
        s->Release();
    }
    t->Release(); return ok;
}
static bool Probe(ID3D11Device2* d2, ID3D11DeviceContext2* c)
{
    try { return ProbeFormat(d2, c, DXGI_FORMAT_BC7_UNORM, 1024, 512, 16) && ProbeFormat(d2, c, DXGI_FORMAT_BC1_UNORM, 1536, 512, 8) && ProbeFormat(d2, c, DXGI_FORMAT_R8G8B8A8_UNORM, 512, 256, 4); }
    catch (...) { return false; }
}
extern "C" __declspec(dllexport) int sf_ext_tiled_probe() { return (int)g_probe; }

static void __stdcall ext_tiled_event(int)
{
    std::vector<TiledJob*> todo;
    { std::lock_guard<std::mutex> g(g_tlock); todo.swap(g_tqueue); g_tpending = 0; }
    if (todo.empty()) return;
    ID3D11Device2* d2 = nullptr; ID3D11DeviceContext* c0 = nullptr; ID3D11DeviceContext2* c = nullptr;
    g_dev->QueryInterface(__uuidof(ID3D11Device2), reinterpret_cast<void**>(&d2)); g_dev->GetImmediateContext(&c0);
    if (c0) c0->QueryInterface(__uuidof(ID3D11DeviceContext2), reinterpret_cast<void**>(&c));
    if (!g_probe && d2 && c) g_probe = Probe(d2, c) ? 1 : -1;
    for (TiledJob* job : todo)
    {
        bool dropped; { std::lock_guard<std::mutex> g(g_tlock); dropped = job->dropped; }
        ID3D11Texture2D* tex = nullptr;
        if (!dropped)
        {
            if (d2 && c && g_probe > 0) { try { tex = MakeTiled(d2, c, job); } catch (...) { tex = nullptr; } }
            InterlockedIncrement(tex ? &g_filled : &g_fillFailed);
            std::lock_guard<std::mutex> g(g_tlock);
            dropped = job->dropped;   // 만드는 사이에 버려졌으면 여기서 정리
            if (!dropped) { job->tex = tex; job->state = tex ? 1 : -1; std::vector<uint8_t>().swap(job->data); }
        }
        else tex = job->tex;
        if (dropped) { if (tex) tex->Release(); delete job; } else g_tdone.notify_all();
    }
    if (c) c->Release();
    if (c0) c0->Release();
    if (d2) d2->Release();
}
extern "C" __declspec(dllexport) void* sf_ext_tiled_func() { return reinterpret_cast<void*>(&ext_tiled_event); }
// 렌더 스레드 이벤트를 기다리는 일의 수
extern "C" __declspec(dllexport) int sf_ext_tiled_pending() { return (int)g_tpending; }
extern "C" __declspec(dllexport) int sf_ext_tiled_count(int failed) { return (int)(failed ? g_fillFailed : g_filled); }
static void DropLocked(TiledJob* job) { job->dropped = true; if (job->state != 0) { g_tqueue.push_back(job); InterlockedIncrement(&g_tpending); } }
// 메인 스레드: 만들어진 텍스처를 받는다(참조 하나를 넘김). waitMs 안에 끝나지 않거나 실패하면 nullptr. 어느 쪽이든 job 은 더 쓰지 않는다
extern "C" __declspec(dllexport) void* sf_ext_tiled_take(void* p, int waitMs, int* state)
{
    TiledJob* job = static_cast<TiledJob*>(p); if (!job) return nullptr;
    std::unique_lock<std::mutex> g(g_tlock);
    if (job->state == 0 && waitMs > 0) g_tdone.wait_for(g, std::chrono::milliseconds(waitMs), [job] { return job->state != 0; });
    if (state) *state = (int)job->state;
    if (job->state == 0) { DropLocked(job); return nullptr; }
    ID3D11Texture2D* t = job->tex; delete job; return t;
}
// 아직이면 0, 끝났으면 1/-1
extern "C" __declspec(dllexport) int sf_ext_tiled_state(void* p) { std::lock_guard<std::mutex> g(g_tlock); return p ? (int)static_cast<TiledJob*>(p)->state : -1; }
// 쓰지 않을 것: 렌더 스레드가 버린다(이벤트를 한 번 더 넣어야 한다)
extern "C" __declspec(dllexport) void sf_ext_tiled_drop(void* p) { if (!p) return; std::lock_guard<std::mutex> g(g_tlock); DropLocked(static_cast<TiledJob*>(p)); }

extern "C" __declspec(dllexport) void sf_ext_release(void* t)
{
    if (t) static_cast<IUnknown*>(t)->Release();
}

// 참조 수 보기(시험용): AddRef 뒤 Release 가 돌려주는 값
extern "C" __declspec(dllexport) int sf_ext_refs(void* t)
{
    if (!t) return -1;
    IUnknown* u = static_cast<IUnknown*>(t);
    u->AddRef();
    return (int)u->Release();
}

// 렌더 스레드에서 놓기: 메인 스레드가 묶음 번호를 붙여 넣고(sf_ext_queue), 같은 번호의 플러그인 이벤트가 렌더 스레드에서
// 그 번호 이하를 놓는다. 유니티가 지운 텍스처의 렌더 스레드 삭제 명령(그 프레임 끝에 들어감) 뒤에 이벤트가 실행되도록,
// 메인 스레드는 지운 다음 프레임부터만 넣는다.
struct ExtPending { int batch; IUnknown* tex; };
static std::mutex g_qlock;
static std::vector<ExtPending> g_queue;
static volatile long g_releasedOnRender = 0, g_zeroOnRender = 0;

extern "C" __declspec(dllexport) void sf_ext_queue(void* t, int batch)
{
    if (!t) return;
    std::lock_guard<std::mutex> g(g_qlock);
    g_queue.push_back({ batch, static_cast<IUnknown*>(t) });
}

static void __stdcall ext_release_event(int batch)
{
    std::vector<IUnknown*> todo;
    {
        std::lock_guard<std::mutex> g(g_qlock);
        size_t k = 0;
        for (size_t i = 0; i < g_queue.size(); i++)
        {
            if (g_queue[i].batch <= batch) todo.push_back(g_queue[i].tex);
            else g_queue[k++] = g_queue[i];
        }
        g_queue.resize(k);
    }
    for (IUnknown* u : todo) { if (u->Release() == 0) InterlockedIncrement(&g_zeroOnRender); InterlockedIncrement(&g_releasedOnRender); }
}

extern "C" __declspec(dllexport) void* sf_ext_release_func() { return reinterpret_cast<void*>(&ext_release_event); }
extern "C" __declspec(dllexport) int sf_ext_released_count() { return (int)g_releasedOnRender; }

// 놓았을 때 참조가 0 이 된 수(유니티가 참조를 잡지 않았다는 뜻: 0 이어야 한다)
extern "C" __declspec(dllexport) int sf_ext_zero_count() { return (int)g_zeroOnRender; }
