// 화면을 읽는 패스가 있는 그리기 목록도 여러 작업으로 나누기 (2026-12-27)
//
// 유니티는 정렬된 그리기 목록을 여러 작업으로 나눠 명령을 만든다. 그런데 화면을 읽는 패스(GrabPass, 게임의 혼합 모드 장식이 쓴다)가 하나라도 있으면 목록 전체를 작업 하나로 만든다.
// 그 작업 하나가 2ms 넘게 걸리는 구간에서는 메인 스레드가 끝나기를 기다린다(HELLO 185초: 1,306개, 2.2ms, 기다림 1.5ms).
// 하나로 두는 이유는 상태 두 가지다. 둘 다 지키면서 나눈다.
//  1. 이름 없는 화면 읽기: 물체마다 다시 읽고, 읽은 그림을 "작업별 상태"에 넣는다. 명령은 작업 순서대로 재생되므로 읽는 시점은 그대로다. 뒤 작업이 앞에서 읽은 그림을 쓸 수 있도록,
//     자르는 자리 앞에 화면 읽기가 있었으면 뒤 작업의 상태에도 같은 그림을 엔진 함수로 넣어 준다(원래 한 작업이었을 때 그 자리에 있던 상태와 같다).
//  2. 이름 있는 화면 읽기: 한 프레임에 맨 처음 것만 읽는다. 작업이 나뉘면 누가 처음인지 정해지지 않으므로 하나라도 있으면 원래대로 작업 하나로 둔다.
//  - 자르는 자리: 앞뒤가 원래도 한 번에 묶이지 않는 곳에서만 자른다(Apart). 그래야 묶음과 꼭짓점 계산이 바뀌지 않는다.
//  - 엔진 코드가 확인한 것과 한 바이트라도 다르면 아무것도 하지 않는다. 고치는 코드는 메인 스레드만 지나가는 곳이고, 고치는 것도 메인 스레드에서 한다.
#include <windows.h>
#include <cstdint>
#include <cstring>
#include "nearpage.h"

namespace
{
typedef unsigned long long u64;
typedef void(__fastcall* Start)(char* loop, void* fence, u64 a, u64 b, char* context);
typedef void(__fastcall* Execute)(char* device, int count, void* job, char** jobs, char* loop, void* fence);
typedef void(__fastcall* CopyTexture)(char* sheet, const unsigned* name, const char* from);
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
    { 0x3C07E0, 0x5D2, 0 },                       // StartRenderJobs (재질 묶기가 lea 하나를 고치므로 그 4바이트는 0 으로 보고 센다)
    { 0x6527C0, 0x328, 0x894FC19EA71B7CA0ull },   // Pass::ApplyPass
    { 0x5FBD50, 0xB5, 0xFF6DCEFC05EA19F8ull },    // CopyTextureWithAuxiliaryPropertiesFrom
    { 0x65B5B0, 0x400, 0x0BCFB0E7F7DCFADAull },   // GrabPasses::Add
    { 0x5F4360, 0x400, 0x70B4B366278C7178ull },   // ApplyMaterialPass
};
constexpr u64 StartHash = 0x883200D49C082336ull;
constexpr unsigned Lea = 0x3C0CF6, CallStart = 0x3C102D, CallExecute = 0x3C0D11, GrabName = 0x216FF28, SpriteOne = 0x2D72B0;
constexpr unsigned Grab = 0x4000000, HasGrab = 0x10, Small = 200;
enum { LISTS, SPLIT, NAMED, EXTRA, SHORT, JOBS, ITEMS, GRABS, FIRST, STUCK, GIVEN, COUNT };
long long total[COUNT]; long mode; bool ready, hooked, active; u64 firstGrab;
Start start; CopyTexture copyTexture; const unsigned* grabName; unsigned char* stub; unsigned char* engine;

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline u64 Q(const char* p, int o) { return *reinterpret_cast<const u64*>(p + o); }
inline unsigned& D(char* p, int o) { return *reinterpret_cast<unsigned*>(p + o); }

void __fastcall Started(char* loop, void* fence, u64 a, u64 b, char* context)
{
    unsigned& flags = D(loop, 0x320); if (!mode || !(flags & HasGrab)) { start(loop, fence, a, b, context); return; }
    char* const list = P(loop, 0xE8); const u64 items = Q(loop, 0xF8); char* const queue = P(P(loop, 0x10), 0xD88); u64 grabs = 0, first = items; bool named = false;
    for (u64 i = 0; i < items; i++)
    {
        char* const e = list + i * 32; if (!(D(e, 0xC) & Grab)) continue;
        if (!grabs++) first = i;
        if (D(P(e, 0), 0x548) != 0xFFFFFFFFu) { named = true; break; }
    }
    total[LISTS]++; total[ITEMS] += items; total[GRABS] += grabs; total[FIRST] += first;
    const int why = named ? NAMED : D(queue, 0x1008C) ? EXTRA : items < Small || !grabs ? SHORT : SPLIT; total[why]++;
    if (why != SPLIT || mode == 1) { start(loop, fence, a, b, context); return; }
    firstGrab = first; active = true; flags &= ~HasGrab; start(loop, fence, a, b, context); flags |= HasGrab; active = false;
}

// 목록에서 이웃한 두 항목이 어떤 경우에도 한 번에 묶이지 않는가. 엔진은 둘 다 묶을 수 있는 종류이고 패스·그림(속성 표 해시)·재질 데이터 주소가 모두 같을 때만 묶고, 재질 묶기(drawjoin)는 스프라이트에 한해 주소 대신 내용을 본다.
struct Item { const char* material; unsigned sheet; bool sprite, batchable; };
Item Read(char* loop, char* queue, u64 i)
{
    char* const e = P(loop, 0xE8) + i * 32; char* const o = P(loop, 0x88) + static_cast<int>(D(e, 8)) * 0x38ll; char* const node = P(queue, 0) + D(o, 0xC) * 0x1B0ll; const int slot = *reinterpret_cast<const unsigned short*>(o + 0x1C) >> 1;
    char* const sheet = D(node, 0x128) & 1 ? P(node, 0x120) + slot * 16ll : node + 0x120;
    return { P(P(node, 0x170) + slot * 16ll, 0), D(sheet, 8) >> 1, P(node, 0x180) == reinterpret_cast<char*>(engine) + SpriteOne, (D(node, 0x198) & 1) != 0 };
}
bool Apart(char* loop, char* queue, u64 i)
{
    char* const e = P(loop, 0xE8) + i * 32; if (P(e, 0) != P(e, -32)) return true;
    const Item a = Read(loop, queue, i - 1), b = Read(loop, queue, i);
    return !a.batchable || !b.batchable || a.sheet != b.sheet || (a.material != b.material && !(a.sprite && b.sprite));
}

void Cut(char* loop, char** jobs, int count)
{
    char* const queue = P(P(loop, 0x10), 0xD88); const u64 items = Q(loop, 0xF8), reach = D(jobs[0], 0x18C) / 2; const auto edge = [&](u64 i) { return Apart(loop, queue, i); };
    const char* grabbed = nullptr; const char* const cells = P(loop, 0x1F0); const u64 bytes = (static_cast<u64>(D(loop, 0x1F8)) + 8) * 3;   // 화면 읽기 표: 24바이트 칸(+0 해시, +0x10 내용)
    for (u64 at = 0; at < bytes; at += 24) if (*reinterpret_cast<const unsigned*>(cells + at) < 0xFFFFFFFEu && (P(cells + at, 0x10)[0x14C] & 1)) { grabbed = P(cells + at, 0x10); break; }
    u64 before = 0; total[JOBS] += count;
    for (int k = 1; k < count; k++)
    {
        const u64 aim = D(jobs[k], 0x188); u64 at = before;
        if (grabbed) for (u64 d = 0; d <= reach; d++)
        {
            if (aim + d < items && edge(aim + d)) { at = aim + d; break; }
            if (aim > before + d && edge(aim - d)) { at = aim - d; break; }
        }
        if (at == before) total[STUCK]++;   // 자를 자리가 없으면 앞 작업을 비우고 이 작업이 이어서 맡는다
        D(jobs[k - 1], 0x18C) = static_cast<unsigned>(at); D(jobs[k], 0x188) = static_cast<unsigned>(at); before = at;
        if (grabbed && at > firstGrab) { copyTexture(jobs[k] + 0x28, grabName, grabbed); total[GIVEN]++; }
    }
}

void __fastcall Executed(char* device, int count, void* job, char** jobs, char* loop, void* fence)
{
    if (active)
    {
        if (count > 1) Cut(loop, jobs, count);
        for (int k = 0; k < count; k++) jobs[k][0x20] = 1;   // 원래 값(화면 읽기 있음)으로 되돌려 둔다
    }
    (*reinterpret_cast<Execute*>(P(device, 0) + 0xA88))(device, count, job, jobs, loop, fence);
}

bool Write(unsigned char* at, const unsigned char* bytes, int n)
{
    DWORD old; if (!VirtualProtect(at, n, PAGE_EXECUTE_READWRITE, &old)) return false;
    memcpy(at, bytes, n); VirtualProtect(at, n, old, &old); FlushInstructionCache(GetCurrentProcess(), at, n); return true;
}
const unsigned char StartBytes[5] = { 0xE8, 0xAE, 0xF7, 0xFF, 0xFF }, ExecuteBytes[6] = { 0xFF, 0x90, 0x88, 0x0A, 0, 0 };
bool Aim(unsigned char* at, const unsigned char* to, int size)
{
    const long long gap = to - (at + 5); if (gap > INT32_MAX || gap < INT32_MIN) return false;
    unsigned char b[6] = { 0xE8, 0, 0, 0, 0, 0x90 }; const int d = static_cast<int>(gap); memcpy(b + 1, &d, 4); return Write(at, b, size);
}
}

// 0 = 켤 수 있음, 음수 = 안 함
extern "C" int __stdcall sf_split_hook(char* module, int on)
{
    if (!on)
    {
        mode = 0; if (!hooked) return 0; hooked = false;
        const bool a = Write(engine + CallStart, StartBytes, 5), b = Write(engine + CallExecute, ExecuteBytes, 6); return a && b ? 0 : -9;
    }
    if (hooked) return 0;
    engine = reinterpret_cast<unsigned char*>(module);
    if (memcmp(engine + CallStart, StartBytes, 5) || memcmp(engine + CallExecute, ExecuteBytes, 6)) return -11;
    if (!ready)
    {
        for (const Code& c : CODE)
        {
            u64 h = 0xCBF29CE484222325ull; const unsigned char* const p = engine + c.rva;
            for (unsigned k = 0; k < c.size; k++) h = (h ^ (c.rva + k >= Lea + 3 && c.rva + k < Lea + 7 ? 0 : p[k])) * 0x100000001B3ull;
            if (h != (c.hash ? c.hash : StartHash)) return -1 - static_cast<int>(&c - CODE);
        }
        stub = NearPage(reinterpret_cast<uint64_t>(engine + CallExecute)); if (!stub) return -6;
        start = reinterpret_cast<Start>(engine + CODE[0].rva); copyTexture = reinterpret_cast<CopyTexture>(engine + CODE[2].rva); grabName = reinterpret_cast<const unsigned*>(engine + GrabName);
        memset(stub, 0xCC, 4096); const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const Start s = Started; const Execute e = Executed;
        memcpy(stub, jump, 6); memcpy(stub + 6, &s, 8); memcpy(stub + 32, jump, 6); memcpy(stub + 38, &e, 8);
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -7;
        FlushInstructionCache(GetCurrentProcess(), stub, 4096); ready = true;
    }
    if (!Aim(engine + CallExecute, stub + 32, 6)) return -8;
    if (!Aim(engine + CallStart, stub, 5)) { Write(engine + CallExecute, ExecuteBytes, 6); return -8; }
    hooked = true; return 0;
}
extern "C" void __stdcall sf_split_mode(int m) { mode = m; }   // 0 그대로, 1 세기만, 2 나누기
extern "C" void __stdcall sf_split_status(long long* out, int clear) { for (int i = 0; i < COUNT; i++) { out[i] = total[i]; if (clear) total[i] = 0; } }
