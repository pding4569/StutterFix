// 화면을 읽는 패스가 있는 그리기 목록도 여러 작업으로 나누기 (2026-12-27)
//
// 유니티는 정렬된 그리기 목록을 여러 작업으로 나눠 명령을 만든다. 그런데 화면을 읽는 패스(GrabPass, 게임의 혼합 모드 장식이 쓴다)가 하나라도 있으면 목록 전체를 작업 하나로 만든다.
// 그 작업 하나가 2ms 넘게 걸리는 구간에서는 메인 스레드가 끝나기를 기다린다(HELLO 185초: 1,306개, 2.2ms, 기다림 1.5ms).
// 하나로 두는 이유는 상태 두 가지다. 둘 다 지키면서 나눈다.
//  1. 이름 없는 화면 읽기: 물체마다 다시 읽고, 읽은 그림을 "작업별 상태"에 넣는다. 명령은 작업 순서대로 재생되므로 읽는 시점은 그대로다. 뒤 작업이 앞에서 읽은 그림을 쓸 수 있도록,
//     자르는 자리 앞에 화면 읽기가 있었으면 뒤 작업의 상태에도 같은 그림을 엔진 함수로 넣어 준다(원래 한 작업이었을 때 그 자리에 있던 상태와 같다).
//  2. 이름 있는 화면 읽기: 한 프레임에 맨 처음 것만 읽는다. 작업이 나뉘면 누가 처음인지 정해지지 않으므로 하나라도 있으면 원래대로 작업 하나로 둔다.
//  - 자르는 자리: 앞뒤가 원래도 한 번에 묶이지 않는 곳에서만 자른다(Apart). 그래야 묶음과 꼭짓점 계산이 바뀌지 않는다.
//  - 언제 정하는가: 엔진은 목록 정렬도 작업으로 하고 그리기 작업만 그 끝을 기다린다. 메인 스레드가 목록을 볼 때는 아직 정렬 중일 수 있다(처음에는 메인에서 잘랐는데, 곡 밖에서 센 수가 프레임마다 달라 알게 됐다).
//    그래서 메인은 작업마다 목표 자리만 적어 두고, 정렬이 끝난 뒤 가장 먼저 시작한 작업 하나가 경계를 모두 계산한다. 나머지는 그 끝(몇 us)을 기다린다. 그 전에는 어느 작업도 목록을 고치지 않는다.
//  - 엔진 코드가 확인한 것과 한 바이트라도 다르면 아무것도 하지 않는다. 고치는 코드는 메인 스레드만 지나가는 곳이고, 고치는 것도 메인 스레드에서 한다.
#include <windows.h>
#include <intrin.h>
#include <cstdint>
#include <cstring>
#include "grabcut.h"
#include "nearpage.h"

namespace
{
typedef unsigned long long u64;
typedef void(__fastcall* Start)(char* loop, void* fence, u64 a, u64 b, char* context);
typedef void(__fastcall* Execute)(char* device, int count, void* job, char** jobs, char* loop, void* fence);   // job 은 작업 함수: 우리 것을 넣고 원래 것(재질 묶기를 거칠 수도 있다)은 그 안에서 부른다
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
enum { LISTS, SPLIT, NAMED, EXTRA, SHORT, JOBS, ITEMS, STUCK, GIVEN, ODD, COUNT };
long long total[COUNT]; long mode; bool ready, hooked;
Start start; CopyTexture copyTexture; const unsigned* grabName; unsigned char* stub; unsigned char* engine;
typedef void(__fastcall* Job)(char* job, char* loop);

// 메인 스레드가 목록마다 적어 두는 것. 작업의 "화면 읽기 있음" 칸(엔진은 0 아니면 1)에 번호 + 2 를 넣어 작업이 찾아온다
constexpr int Most = 16, Lists = 128;
struct List { char* loop; Job next; const char* grabbed; u64 items, first; int count; bool split, cut; volatile long stage; char* job[Most]; u64 aim[Most], border[Most + 1]; float matrix[16]; };
List lists[Lists]; int nextList; List* open;

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline u64 Q(const char* p, int o) { return *reinterpret_cast<const u64*>(p + o); }
inline unsigned& D(char* p, int o) { return *reinterpret_cast<unsigned*>(p + o); }

// 목록에서 이웃한 두 항목이 어떤 경우에도 한 번에 묶이지 않는가. 엔진은 둘 다 묶을 수 있는 종류이고 패스·그림(속성 표 해시)·재질 데이터 주소가 모두 같을 때만 묶고, 재질 묶기(drawjoin)는 스프라이트에 한해 주소 대신 내용을 본다.
struct Item { const char* material; unsigned sheet; bool sprite, batchable; };
Item Read(char* loop, char* queue, u64 i)
{
    char* const e = P(loop, 0xE8) + i * 32; char* const o = P(loop, 0x88) + static_cast<int>(D(e, 8)) * 0x38ll; char* const node = P(queue, 0) + D(o, 0xC) * 0x1B0ll; const int slot = *reinterpret_cast<const unsigned short*>(o + 0x1C) >> 1;
    char* const sheet = D(node, 0x128) & 1 ? P(node, 0x120) + slot * 16ll : node + 0x120; const bool sprite = P(node, 0x180) == reinterpret_cast<char*>(engine) + SpriteOne;
    return { sprite ? nullptr : P(P(node, 0x170) + slot * 16ll, 0), D(sheet, 8) >> 1, sprite, (D(node, 0x198) & 1) != 0 };
}
bool Apart(char* loop, char* queue, u64 i)
{
    char* const e = P(loop, 0xE8) + i * 32; const bool g = (D(e, 0xC) & Grab) != 0, h = (D(e - 32, 0xC) & Grab) != 0;
    if (g != h) return true; if (g) return false;   // 읽기와 그리기는 패스가 다르다. 잇단 읽기 사이는 자르지 않는다(하나로 합칠 수 있으므로)
    if (P(e, 0) != P(e, -32)) return true;
    const Item a = Read(loop, queue, i - 1), b = Read(loop, queue, i);
    return !a.batchable || !b.batchable || a.sheet != b.sheet || (!a.sprite && !b.sprite && a.material != b.material);
}
// 경계: 목표에서 가까운 자를 자리, 없으면 앞 경계와 같다(그 앞 작업은 빈다). 찾는 폭이 목표 사이의 절반보다 좁아 순서가 뒤집히지 않는다
void Measure(List& l, char* queue)
{
    const char* const list = P(l.loop, 0xE8); l.first = 0; while (l.first < l.items && !(*reinterpret_cast<const unsigned*>(list + l.first * 32 + 0xC) & Grab)) l.first++;
    const u64 reach = (l.aim[1] - l.aim[0] - 1) / 2; l.border[0] = 0; l.border[l.count] = l.items;
    for (int k = 1; k < l.count; k++)
    {
        u64 at = l.border[k - 1];
        for (u64 d = 0; d <= reach; d++)
        {
            if (l.aim[k] + d < l.items && Apart(l.loop, queue, l.aim[k] + d)) { at = l.aim[k] + d; break; }
            if (l.aim[k] > d && Apart(l.loop, queue, l.aim[k] - d)) { at = l.aim[k] - d; break; }
        }
        if (at == l.border[k - 1]) total[STUCK]++;
        l.border[k] = at;
    }
}

void __fastcall Entered(char* job, char* loop)   // 작업 스레드: 정렬이 끝난 뒤
{
    List& l = lists[static_cast<unsigned char>(job[0x20]) - 2]; job[0x20] = 1;
    if (l.split)
    {
        if (!_InterlockedCompareExchange(&l.stage, 1, 0)) { Measure(l, P(P(loop, 0x10), 0xD88)); _InterlockedExchange(&l.stage, 2); }
        for (int n = 0; l.stage != 2; n++) if (n < 2000) YieldProcessor(); else SwitchToThread();
        int k = 0; while (l.job[k] != job) k++;
        const u64 from = l.border[k], to = l.border[k + 1]; D(job, 0x188) = static_cast<unsigned>(from); D(job, 0x18C) = static_cast<unsigned>(to);
        if (from > l.first && from < to) { copyTexture(job + 0x28, grabName, l.grabbed); _InterlockedIncrement64(&total[GIVEN]); }   // 앞에서 화면을 읽었으면, 원래 한 작업이었을 때 이 자리에 있던 그림을 넣어 준다
    }
    if (l.cut) GrabPlan(loop, job, l.matrix);
    l.next(job, loop);
}

void __fastcall Started(char* loop, void* fence, u64 a, u64 b, char* context)
{
    unsigned& flags = D(loop, 0x320); const bool cut = GrabWanted(); if (!(flags & HasGrab) || (!mode && !cut)) { start(loop, fence, a, b, context); return; }
    const u64 items = Q(loop, 0xF8); char* const queue = P(P(loop, 0x10), 0xD88);
    const char* grabbed = nullptr; bool named = false; const char* const cells = P(loop, 0x1F0); const u64 bytes = (static_cast<u64>(D(loop, 0x1F8)) + 8) * 3;   // 화면 읽기 표: 24바이트 칸(+0 해시, +0x10 내용)
    for (u64 at = 0; at < bytes; at += 24) if (*reinterpret_cast<const unsigned*>(cells + at) < 0xFFFFFFFEu) { if (P(cells + at, 0x10)[0x14C] & 1) grabbed = P(cells + at, 0x10); else named = true; }
    const int why = named || !grabbed ? NAMED : D(queue, 0x1008C) ? EXTRA : items < Small ? SHORT : SPLIT; total[LISTS]++; total[ITEMS] += items; total[why]++;
    const bool split = why == SPLIT && mode == 2;
    if (why == NAMED || why == EXTRA || (!split && !cut)) { start(loop, fence, a, b, context); return; }
    List& l = lists[nextList]; l.loop = loop; l.grabbed = grabbed; l.items = items; l.split = split; l.cut = cut; l.count = 0; l.stage = 0; if (cut) GrabMatrix(l.matrix);
    open = &l; if (split) flags &= ~HasGrab;
    start(loop, fence, a, b, context);
    if (split) flags |= HasGrab; open = nullptr;
}

void __fastcall Executed(char* device, int count, void* job, char** jobs, char* loop, void* fence)
{
    if (open && open->loop == loop)
    {
        List& l = *open; open = nullptr; bool fine = count <= Most;
        for (int k = 0; fine && k < count; k++) { l.job[k] = jobs[k]; l.aim[k] = D(jobs[k], 0x188); if (l.aim[k] >= l.items || (k ? l.aim[k] <= l.aim[k - 1] : l.aim[k] != 0) || (k && l.aim[k] - l.aim[k - 1] < l.aim[1])) fine = false; }
        if (count == 1) l.split = false;
        if (fine)
        {
            l.count = count; l.next = reinterpret_cast<Job>(job); if (l.split) total[JOBS] += count;
            for (int k = 0; k < count; k++) jobs[k][0x20] = static_cast<char>(nextList + 2);
            nextList = (nextList + 1) % Lists; job = reinterpret_cast<void*>(&Entered);
        }
        else for (int k = (total[ODD]++, 0); k < count; k++) { jobs[k][0x20] = 1; D(jobs[k], 0x188) = 0; D(jobs[k], 0x18C) = k == count - 1 ? static_cast<unsigned>(l.items) : 0; }   // 생각과 다른 나눔: 마지막 작업 하나에 모두 맡긴다(원래와 같다)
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
