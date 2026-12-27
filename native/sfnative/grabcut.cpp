// 화면 읽기(GrabPass)의 복사를 필요한 자리만 (2026-12-27)
//
// 혼합 모드 장식은 그리기 전에 화면을 읽는다. 엔진은 그때마다 화면 전체를 다른 그림으로 복사한다(GfxDeviceD3D11Base::GrabIntoRenderTexture -> CopySubresourceRegion, 2560x1600 이면 16MB).
// scam 은 한 프레임에 스물다섯 번이다. 복사를 모두 빼 본 상한: scam 180초 +16%, Lost 142초 +15%, DD 52초 +15%, 7777 132초 +11%.
//
// 왜 일부만 복사해도 그림이 같은가
//  - 이름 없는 화면 읽기의 그림(_GrabTexture)을 쓰는 셰이더는 게임 전체에 Hidden/BlendModes 의 Grab, GrabMasked 다섯뿐이다(셰이더 자료의 이름 표를 모두 훑음. 나머지 둘은 이름 있는 읽기를 쓰는 파티클 셰이더).
//    그 픽셀 프로그램은 모두 화면 자리(clip.xy / clip.w)를 그대로 나눈 좌표 한 점만 읽는다(변형 전부를 흐름 추적으로 확인). 그러므로 물체가 덮는 자리 밖의 내용은 결과에 들어가지 않는다.
//  - 어떤 읽기를 누가 쓰는지는 정렬된 목록에서 정해진다: 그 읽기 다음부터 다음 읽기 전까지 있는, 패스가 여러 개인 물체들이다. 그 자리를 모두 합친 사각형을 복사한다. 아무도 없으면 복사하지 않는다(다음 읽기가 덮어쓴다).
//  - 자리는 엔진이 화면 밖 판정에 쓰는 경계 상자를, 셰이더가 받을 바로 그 행렬로 옮겨 구하고 사방으로 두 픽셀 넓힌다(픽셀 맞춤 변형은 반 픽셀까지 움직인다).
//  - 자리는 읽은 그림 전체를 0~1 로 본 값이다. 카메라가 화면 일부에만 그려서 복사하는 상자와 그림의 크기가 다르면 화면 전체를 복사한다.
//  - 스프라이트가 아니거나, 셰이더 이름이 다르거나, 이름 있는 읽기가 섞이거나, 계산이 이상하면 화면 전체를 복사한다(원래대로).
//
// 자리를 넘기는 길: 그리기 작업이 자기 몫의 목록을 그리기 직전에(정렬이 끝난 뒤다. grabsplit.cpp 의 Entered) 자리들을 계산해 적고, 어디 적었는지를 자기 명령 흐름 맨 앞에 표식으로 넣는다.
// 명령은 순서대로 재생되므로 표식 다음의 읽기들은 그 작업의 것이고 순서도 같다.
// 다음 표식이 왔을 때 넘긴 수의 일부만 왔으면 그 뒤로는 끝까지 원래대로 한다. 넘긴 자리를 다 쓴 뒤의 읽기는 화면 전체를 복사한다.
//
// 복사 함수는 렌더 스레드만 지나간다. 고치는 일도 렌더 스레드에서(플러그인 사건으로) 하므로 실행 중인 코드와 겹치지 않는다. 한 번 고치면 되돌리지 않고, 끄면 원래 호출을 그대로 넘긴다.
#include <windows.h>
#include <d3d11.h>
#include <intrin.h>
#include <cmath>
#include <cstdint>
#include <cstring>
#include "grabcut.h"
#include "nearpage.h"

namespace
{
typedef unsigned long long u64;
constexpr unsigned Call = 0x92C0E1, DeviceNow = 0x701050, SpriteOne = 0x2D72B0; const unsigned char CallBytes[6] = { 0xFF, 0x90, 0x70, 0x01, 0, 0 };
constexpr int ViewProjection = 0x165C, Marker = 0x858, Name = 0xA0; constexpr unsigned Grab = 0x4000000, Many = 0x2000000;
const struct { unsigned rva, size; u64 hash; } CODE[] = {
    { 0x92BCE0, 0x71C, 0xCC1A5190DEAF1BD5ull },   // GfxDeviceD3D11Base::GrabIntoRenderTexture
    { DeviceNow, 0x20, 0x0AF3584F969A98F8ull },   // GetGfxDevice
    { 0xA1BA40, 0x80, 0x45A5D7EF787D94E5ull },    // GfxDeviceClient::UpdateViewProjectionMatrix
    { 0xA2A630, 0x14C, 0x946967261B7D6628ull },   // GfxDeviceClient::InsertCustomMarkerCallback
    { 0x707870, 0x3B, 0x09CE877B70CD42A2ull },    // GfxDevice::InsertCustomMarkerCallback
    { 0x13902A0, 0x1B, 0x4D383729140CE724ull },   // Shader::GetName
};
enum { COPIES, FULL, KEPT, NONE, WHOLE, LISTS, NAMED, OTHER, STRANGE, LOST, USERS, SILENT, EXTRA, LOSTTURN, LOSTCOUNT, MERGED, PARTLY, COUNT };   // 복사, 원래 픽셀, 복사한 픽셀, 쓰는 물체 없음, 화면 전체, 목록, 이름 있음, 스프라이트 아님, 모르는 셰이더, 수가 안 맞음, 쓰는 물체 수, 복사로 오지 않은 목록, 자리 없는 복사, 처음 안 맞은 수 둘, 합친 읽기, 화면 일부만 읽는 복사
struct Area { float x0, y0, x1, y1; };   // 화면을 0~1 로 본 자리(왼쪽 위가 0). x0 > x1 이면 비었음
constexpr int Areas = 127, Plans = 512; struct Plan { int count, id, pad[2]; Area area[Areas]; };   // count 가 -1 이면 몇 번 읽을지 모른다(화면 전체로 한다)
Plan plans[Plans]; volatile long nextPlan;
unsigned char* engine; unsigned char* stub; volatile long mode, state, broken; long long total[COUNT];
const Plan* now; int turn;   // 렌더 스레드만 쓴다
typedef char* (__fastcall* GetDevice)(); typedef void(__fastcall* Insert)(char* device, void* callback, int id); typedef const char* (__fastcall* GetName)(const char* shader);

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline u64 Q(const char* p, int o) { return *reinterpret_cast<const u64*>(p + o); }
inline unsigned& D(char* p, int o) { return *reinterpret_cast<unsigned*>(p + o); }
inline unsigned D(const char* p, int o) { return *reinterpret_cast<const unsigned*>(p + o); }

bool Known(const char* shader)
{
    static const char* const NAMES[] = { "Hidden/BlendModes/SpritesDefault/Grab", "Hidden/BlendModes/SpritesDefault/GrabMasked", "Hidden/BlendModes/VisualDeco/Grab", "Hidden/BlendModes/UnlitTransparent/Grab", "Hidden/BlendModes/UnlitTransparent/GrabMasked" };
    if (!shader) return false;
    const char* s = (*reinterpret_cast<GetName*>(P(shader, 0) + Name))(shader); if (static_cast<unsigned char>(s[0x1F]) >= 0x40) s = P(s, 0);
    for (const char* n : NAMES) if (!strcmp(s, n)) return true;
    return false;
}

// 물체 하나의 경계 상자가 화면에서 차지하는 자리를 더한다. 확실하지 않으면 화면 전체
void Add(Area& a, const char* loop, const char* queue, const char* entry, const float* m, const char*& shader, bool& known, long long* t)
{
    const char* const o = P(loop, 0x88) + static_cast<int>(D(entry, 8)) * 0x38ll; const char* const node = P(queue, 0) + D(o, 0xC) * 0x1B0ll; const int slot = *reinterpret_cast<const unsigned short*>(o + 0x1C) >> 1;
    const Area whole = { 0, 0, 1, 1 }; t[USERS]++;
    if (P(node, 0x180) != reinterpret_cast<char*>(engine) + SpriteOne) { t[OTHER]++; a = whole; return; }
    const char* const material = P(P(node, 0x170) + slot * 16ll, 0); const char* const s = material ? P(material, 0x10) : nullptr;
    if (s != shader) { shader = s; known = Known(s); }
    if (!known) { t[STRANGE]++; a = whole; return; }
    const float* const c = reinterpret_cast<const float*>(node + 0x80); const float* const e = reinterpret_cast<const float*>(node + 0x8C);
    for (int k = 0; k < 8; k++)
    {
        const float x = c[0] + (k & 1 ? e[0] : -e[0]), y = c[1] + (k & 2 ? e[1] : -e[1]), z = c[2] + (k & 4 ? e[2] : -e[2]);
        const float w = m[3] * x + m[7] * y + m[11] * z + m[15], u = (m[0] * x + m[4] * y + m[8] * z + m[12]) / w * 0.5f + 0.5f, v = 0.5f - (m[1] * x + m[5] * y + m[9] * z + m[13]) / w * 0.5f;
        if (!(w > 1e-6f) || !(u > -1e6f && u < 1e6f) || !(v > -1e6f && v < 1e6f)) { a = whole; return; }
        if (u < a.x0) a.x0 = u; if (u > a.x1) a.x1 = u; if (v < a.y0) a.y0 = v; if (v > a.y1) a.y1 = v;
    }
}

int trail[256][2]; int trailAt;   // 시험용: 목록마다 넘긴 수와 실제 복사 수
void __stdcall Begin(int id)   // 렌더 스레드: 이 목록의 차례
{
    if (now && trailAt < 256) { trail[trailAt][0] = now->count; trail[trailAt++][1] = turn; }
    if (now && now->count >= 0 && turn != now->count)
    {
        if (!turn) total[SILENT]++;                                  // 이 목록의 읽기는 하나도 이 길로 오지 않았다: 형식이 다른 화면은 엔진이 복사 대신 그려서 옮긴다
        else if (turn > now->count) total[EXTRA] += turn - now->count;   // 자리를 주지 않은 복사(화면 전체로 했다)
        else { if (!total[LOST]++) { total[LOSTTURN] = turn; total[LOSTCOUNT] = now->count; } broken = 1; }   // 일부만 왔다: 어느 자리가 누구 것인지 믿을 수 없다
    }
    now = &plans[id % Plans]; turn = 0; if (now->id != id) { broken = 2; now = nullptr; }   // 렌더 스레드가 오백 작업이나 뒤처졌다: 있을 수 없지만, 그러면 그만둔다
}

void STDMETHODCALLTYPE Copy(ID3D11DeviceContext* c, ID3D11Resource* to, UINT toSub, UINT x, UINT y, UINT z, ID3D11Resource* from, UINT fromSub, const D3D11_BOX* box)
{
    const long m = mode; const Area* a = nullptr; if (now && turn < now->count && turn < Areas) a = &now->area[turn]; turn++;
    if (!m || broken || !box) { c->CopySubresourceRegion(to, toSub, x, y, z, from, fromSub, box); return; }
    const int w = static_cast<int>(box->right - box->left), h = static_cast<int>(box->bottom - box->top); const long long all = static_cast<long long>(w) * h; total[COPIES]++; total[FULL] += all;
    if (m == 2) return;   // 상한 시험: 그림이 틀린다
    int x0 = 0, y0 = 0, x1 = w, y1 = h;
    if (a)
    {
        D3D11_RESOURCE_DIMENSION kind; to->GetType(&kind); D3D11_TEXTURE2D_DESC d = {}; if (kind == D3D11_RESOURCE_DIMENSION_TEXTURE2D) static_cast<ID3D11Texture2D*>(to)->GetDesc(&d);
        if (x || y || toSub || d.Width != static_cast<UINT>(w) || d.Height != static_cast<UINT>(h)) { a = nullptr; total[PARTLY]++; }
    }
    if (a)
    {
        if (a->x0 > a->x1) { total[NONE]++; x1 = 0; }
        else
        {
            const auto in = [](float t, int n, int d) { const float p = t * n; return p < -8.0f ? 0 : p > n + 8.0f ? n : (d < 0 ? static_cast<int>(floorf(p)) - 2 : static_cast<int>(ceilf(p)) + 2); };
            x0 = in(a->x0, w, -1); x1 = in(a->x1, w, 1); y0 = in(a->y0, h, -1); y1 = in(a->y1, h, 1); if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0; if (x1 > w) x1 = w; if (y1 > h) y1 = h;
        }
    }
    if (m == 5 && a && x1 - x0 > 64 && y1 - y0 > 64) { x0 += 24; y0 += 24; x1 -= 24; y1 -= 24; }   // 일부러 틀리게: 검사가 틀린 자리를 잡아내는지 본다
    const bool empty = x0 >= x1 || y0 >= y1; const long long part = empty ? 0 : static_cast<long long>(x1 - x0) * (y1 - y0); total[KEPT] += part; if (part == all) total[WHOLE]++;
    if (m == 1) { c->CopySubresourceRegion(to, toSub, x, y, z, from, fromSub, box); return; }   // 세기만
    if (m >= 4 && part != all)   // 검사: 복사하지 않은 자리를 눈에 띄는 색으로 칠한다. 그 자리를 읽는 픽셀이 있으면 화면이 달라진다
    {
        ID3D11Device* d = nullptr; c->GetDevice(&d); ID3D11Texture2D* t = nullptr; to->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t));
        if (d && t)
        {
            D3D11_TEXTURE2D_DESC desc; t->GetDesc(&desc); D3D11_RENDER_TARGET_VIEW_DESC v = {}; v.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D; v.Texture2D.MipSlice = toSub;
            v.Format = desc.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS ? DXGI_FORMAT_R8G8B8A8_UNORM : desc.Format == DXGI_FORMAT_B8G8R8A8_TYPELESS ? DXGI_FORMAT_B8G8R8A8_UNORM : desc.Format == DXGI_FORMAT_R16G16B16A16_TYPELESS ? DXGI_FORMAT_R16G16B16A16_FLOAT : desc.Format;
            ID3D11RenderTargetView* r = nullptr; const float loud[4] = { 1.0f, 0.0f, 1.0f, 1.0f }; if (SUCCEEDED(d->CreateRenderTargetView(t, &v, &r))) { c->ClearRenderTargetView(r, loud); r->Release(); } else broken = 3;
        }
        if (t) t->Release(); if (d) d->Release();
    }
    if (empty) return;
    const D3D11_BOX b = { box->left + x0, box->top + y0, box->front, box->left + x1, box->top + y1, box->back };
    c->CopySubresourceRegion(to, toSub, x + x0, y + y0, z, from, fromSub, &b);
}

int Install()
{
    if (memcmp(engine + Call, CallBytes, 6)) return -11;
    for (const auto& c : CODE) { u64 h = 0xCBF29CE484222325ull; for (unsigned k = 0; k < c.size; k++) h = (h ^ engine[c.rva + k]) * 0x100000001B3ull; if (h != c.hash) return -1 - static_cast<int>(&c - CODE); }
    stub = NearPage(reinterpret_cast<uint64_t>(engine + Call)); if (!stub) return -20;
    memset(stub, 0xCC, 4096); const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const auto to = &Copy; memcpy(stub, jump, 6); memcpy(stub + 6, &to, 8);
    DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -21;
    FlushInstructionCache(GetCurrentProcess(), stub, 4096);
    const long long gap = stub - (engine + Call + 5); if (gap > INT32_MAX || gap < INT32_MIN) return -22;
    unsigned char b[6] = { 0xE8, 0, 0, 0, 0, 0x90 }; const int d = static_cast<int>(gap); memcpy(b + 1, &d, 4);
    if (!VirtualProtect(engine + Call, 6, PAGE_EXECUTE_READWRITE, &old)) return -23;
    memcpy(engine + Call, b, 6); VirtualProtect(engine + Call, 6, old, &old); FlushInstructionCache(GetCurrentProcess(), engine + Call, 6); return 1;
}
void __stdcall Event(int) { if (state == 0 && engine) state = Install(); }   // 렌더 스레드에서 불린다
}

bool GrabWanted() { return mode && state == 1 && !broken; }
void GrabMatrix(float* out) { memcpy(out, reinterpret_cast<GetDevice>(engine + DeviceNow)() + ViewProjection, 64); }

// 작업 스레드: 자기 몫 [from, to) 를 그리기 직전. 표식은 이 작업의 명령 흐름 맨 앞에 들어간다
void GrabPlan(char* loop, char* job, const float* m)
{
    char* const list = P(loop, 0xE8); const u64 items = Q(loop, 0xF8), from = D(job, 0x188), to = D(job, 0x18C); if (from >= to) return;
    const char* const queue = P(P(loop, 0x10), 0xD88); char* const device = reinterpret_cast<GetDevice>(engine + DeviceNow)();
    const int id = static_cast<int>(_InterlockedIncrement(&nextPlan) & 0x7FFFFFFF); Plan& p = plans[id % Plans]; const Area none = { 1e9f, 1e9f, -1e9f, -1e9f }; long long t[COUNT] = {}; t[LISTS] = 1;
    bool strange = false; for (u64 i = from; i < to; i++) { const char* const e = list + i * 32; if ((D(e, 0xC) & Grab) && (D(P(e, 0), 0x548) != 0xFFFFFFFFu || (D(e, 0xC) & 0xFF00))) strange = true; }
    int n = 0; bool known = false; const char* shader = nullptr; u64 at = from; bool after = false;   // after: 바로 앞에 남긴 것이 읽기인가
    if (strange) t[NAMED]++;
    else for (u64 i = from; i < items; i++)
    {
        char* const e = list + i * 32; const unsigned f = D(e, 0xC);
        if (i >= to)   // 뒤 작업의 몫. 거기서 다시 읽기 전까지의 물체는 여기서 마지막으로 읽은 것을 쓴다(읽기만 한다. 뒤 작업은 자기 첫 읽기보다 앞은 고치지 않는다)
        {
            if (f & Grab) break;
            if ((f & Many) && n && n <= Areas) Add(p.area[n - 1], loop, queue, e, m, shader, known, t);
            continue;
        }
        if (f & Grab)
        {
            // 읽기가 잇달아 있으면(같은 자리에 겹친 장식들은 읽기, 읽기, 그리기, 그리기로 정렬된다) 사이에 그린 것이 없어 화면이 같다. 첫 읽기만 남기고 목록에서 뺀다.
            // 그러면 남은 읽기는 모두 그리기 다음에 오므로 엔진이 패스가 바뀐 것으로 보아 정확히 한 번씩 읽는다(잇단 읽기를 그냥 두면 마지막으로 그린 것의 그림이 우연히 같을 때 건너뛰기도 해서 수를 알 수 없다).
            if (after) { t[MERGED]++; continue; }
            if (n < Areas) p.area[n] = none; n++; after = true;
        }
        else { after = false; if ((f & Many) && n && n <= Areas) Add(p.area[n - 1], loop, queue, e, m, shader, known, t); }
        if (at != i) memcpy(list + at * 32, e, 32); at++;
    }
    if (!strange) D(job, 0x18C) = static_cast<unsigned>(at);
    p.count = strange ? -1 : n; p.id = id;
    for (int i = 0; i < COUNT; i++) if (t[i]) _InterlockedExchangeAdd64(&total[i], t[i]);
    (*reinterpret_cast<Insert*>(P(device, 0) + Marker))(device, reinterpret_cast<void*>(&Begin), id);
}

extern "C" void* __stdcall sf_grab_event(char* module) { engine = reinterpret_cast<unsigned char*>(module); return reinterpret_cast<void*>(&Event); }
extern "C" int __stdcall sf_grab_mode(int m) { mode = m; return state == 1 && broken ? -30 - broken : state; }   // 0 그대로, 1 세기, 2 안 함(상한 시험), 3 필요한 자리만, 4 검사, 5 일부러 틀리게. 돌려주는 값: 0 아직, 1 연결됨, 음수 안 함
extern "C" void __stdcall sf_grab_status(long long* out, int clear) { for (int i = 0; i < COUNT; i++) { out[i] = total[i]; if (clear) total[i] = 0; } }
extern "C" int __stdcall sf_grab_trail(int* out, int clear) { const int n = trailAt; memcpy(out, trail, sizeof(trail)); if (clear) trailAt = 0; return n; }   // 시험용
