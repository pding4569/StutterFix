// 화면에 그릴 목록 만들기(스프라이트·메시): 필요한 메모리를 16개씩 미리 부른다 (2026-12-27, Unity 6000.3.25f1)
//
// 엔진은 카메라마다 보이는 렌더러를 하나씩 "그릴 것"(432바이트)으로 옮겨 적는다(ExecuteRenderQueue -> 렌더러 종류마다 함수 하나, 여러 코어 + 메인 스레드).
// 하나마다 목록 -> 렌더러(640바이트) -> 재질 번호 -> 엔진 전체 물체 표 -> 재질 -> 재질 값, 스프라이트 -> 메시를 차례로 따라간다. 장식이 수천 개라 단계마다 캐시에 없어 기다린다
// (무거운 구간 메인 스레드 평균 96us, Windflower 271us. 그 밖에 다른 코어에서도).
// 옮겨 적는 일은 엔진의 원래 함수가 그대로 한다. 원래 함수는 "여기까지"(+0x38)를 보고 차례로 돌며 돌던 자리(+0x10)와 적은 수(+8)를 남긴다. 우리는 그 끝을 16개씩 끊어 넘기고, 넘기기 전에 그 16개가 읽을 곳을 단계별로 한꺼번에 부른다.
// 종류가 다른 렌더러를 만나면 원래 함수가 일찍 돌아온다. 그때는 끝을 되돌리고 엔진에게 그대로 돌려준다.
//
// 끼우는 법: 엔진은 이 함수를 종류 표(gRenderNodeCallbacks)의 함수 자리로 부른다. 그 값만 바꾼다. 엔진 코드는 고치지 않는다. 코드 지문이 다르면 걸지 않는다.
#include <windows.h>
#include <intrin.h>
#include <xmmintrin.h>
#include <cstdint>
#include "codeledger.h"

typedef unsigned long long u64;
namespace {
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
{ 0x2DA450, 0x2FA, 0x8DFB7D0E06BB84BEull },   // PrepareSpriteRenderNodes<1>
{ 0x4D2810, 0x5C1, 0x8DC85478EB9C96B9ull },     // PrepareMeshRenderNodes<1>
{ 0x381390, 0x318, 0x074A0E2EB682B91Dull },   // ExecuteRenderQueue
{ 0x110130, 0x9D, 0xE5471F4382447468ull },    // 물체 표에서 찾기(번호 -> 물체)
{ 0x47DDC0, 0x13, 0x558D8CBBC2692152ull },    // Renderer::GetMaterial
};
const int KINDS = 2; const unsigned Place[KINDS] = { 0x2204620, 0x22045D0 }, Objects = 0x2272910; const int Most = 16;
typedef void (__fastcall* Prepare)(char*);
Prepare original[KINDS]; char* const* objects; bool ready, on, timing; int step = Most, installed; volatile LONG64 total[1 + 2 * KINDS];
// 이 스레드가 어디까지 불러 두었나(종류가 번갈아 나오면 같은 자리를 다시 부르지 않게)
struct Done { const char* job; const int* items; int last, until; }; thread_local Done done;

inline void Get(const void* p) { _mm_prefetch(static_cast<const char*>(p), _MM_HINT_T0); }
inline char* At(const char* p, int at) { return *reinterpret_cast<char* const*>(p + at); }
inline int I(const char* p, int at) { return *reinterpret_cast<const int*>(p + at); }

void Fetch(const char* c, int at, int n)
{
    const int* const items = reinterpret_cast<const int*>(At(c, 0x30)) + at; const char* const scene = At(c, 0x50); const char *r[Most], *mats[Most], *entry[Most], *mesh[Most]; int id[Most];
    for (int i = 0; i < n; i++) Get(scene + items[i] * 24LL);
    for (int i = 0; i < n; i++)
    {
        const char* const b = At(scene + items[i] * 24LL, 0); r[i] = b ? b - 0x28 : nullptr; if (!b) continue;
        Get(r[i] + 8); for (int o = 0x30; o <= 0x270; o += 64) Get(r[i] + o);
    }
    for (int i = 0; i < n; i++)
    {
        mats[i] = mesh[i] = nullptr; if (!r[i]) continue; const int kind = I(r[i], 0x118) & 0x3F;
        if (I(r[i], 0x150) > 0) { mats[i] = At(r[i], 0x140); Get(mats[i]); } if (const char* const sheet = At(r[i], 0x130)) { Get(sheet + 0xC); Get(sheet + 0xF0); }
        if (kind == 3)
        {
            const char* s = At(r[i], 0x1C8); if (!s) continue; Get(s + 0x50); Get(s + 0x100); Get(s + 0x1C8); if (const char* const t = At(r[i], 0x208)) { Get(t + 0xC); Get(t + 0xF0); }
            if (I(r[i], 0x238)) { s = At(r[i], 0x228); if (!s) continue; Get(s + 0xA8); s -= 0x58; } Get(s + 0xC0); Get(s + 0xF0); mesh[i] = s + 0xC0;
        }
        else if (kind == 1) { const char* const m = At(r[i], 0x1C0); if (!m) continue; Get(m + 0x28); Get(m + 0x84); Get(m + 0x144); mesh[i] = m + 0x28; }
    }
    const char* const set = *objects; const char* const base = set ? At(set, 0) : nullptr; const unsigned mask = set ? static_cast<unsigned>(I(set, 8)) : 0;
    for (int i = 0; i < n; i++)
    {
        entry[i] = nullptr; if (mats[i] && base) { id[i] = I(mats[i], 0); if (id[i]) { entry[i] = base + (static_cast<unsigned>(id[i]) * 0x9E3779B1u & mask) * 3ull; Get(entry[i]); Get(entry[i] + 23); } }
        if (mesh[i]) if (const char* const m = At(mesh[i], 0)) { Get(m); Get(m + 0x78); Get(m + 0xB8); Get(m + 0xE0); Get(m + 0x1A0); }
    }
    for (int i = 0; i < n; i++) if (entry[i]) { const char* const m = I(entry[i], 8) == id[i] ? At(entry[i], 0x10) : nullptr; entry[i] = m; if (m) { Get(m + 0x2C); Get(m + 0xD8); Get(m + 0xE0); } }
    for (int i = 0; i < n; i++) if (entry[i]) if (const char* const s = At(entry[i], 0xE0)) { Get(s + 0xC); Get(s + 0x178); Get(s + 0x2F0); }
}
template<int K> void __fastcall Ahead(char* c)
{
    int& at = *reinterpret_cast<int*>(c + 0x10); int& end = *reinterpret_cast<int*>(c + 0x38); const int last = end, from = at; LARGE_INTEGER a = {}, b; if (timing) QueryPerformanceCounter(&a);
    if (!on) original[K](c);
    else
    {
        Done& d = done; const int* const items = reinterpret_cast<const int*>(At(c, 0x30)); if (d.job != c || d.items != items || at < d.last || at == 0) { d.job = c; d.items = items; d.until = at; }
        while (at < last)
        {
            if (at >= d.until) { const int n = last - at < step ? last - at : step; Fetch(c, at, n); d.until = at + n; }
            const int stop = d.until < last ? d.until : last; end = stop; original[K](c); end = last; if (at < stop) break;
        }
        d.last = at;
    }
    if (timing) { QueryPerformanceCounter(&b); InterlockedAdd64(&total[2 + 2 * K], b.QuadPart - a.QuadPart); } InterlockedIncrement64(&total[0]); InterlockedAdd64(&total[1 + 2 * K], at - from);
}
void* const OURS[KINDS] = { reinterpret_cast<void*>(&Ahead<0>), reinterpret_cast<void*>(&Ahead<1>) };
}

// how: 0 원래 함수로 되돌림, 1 켬, 2 거쳐 가지만 미리 부르지 않음(시험), +4 시간 재기(시험), +8 여덟 개씩(시험). 돌려주는 값: 바꾼 자리 수, 음수면 안 걸었음. 메인 스레드에서
extern "C" int __stdcall sf_node_ahead(char* module, int how)
{
    timing = (how & 4) != 0; step = how & 8 ? 8 : Most; on = (how & 3) == 1; void* volatile* const table[KINDS] = { reinterpret_cast<void* volatile*>(module + Place[0]), reinterpret_cast<void* volatile*>(module + Place[1]) };
    if ((how & 3) == 0) { for (int k = 0; k < KINDS; k++) if (original[k] && *table[k] == OURS[k]) *table[k] = reinterpret_cast<void*>(original[k]); installed = 0; return 0; }
    if (installed) return installed;
    if (!ready)
    {
        for (const Code& c : CODE)
        {
            const u64 h = CodeHash(module + c.rva, c.size);
            if (h != c.hash) return -1 - static_cast<int>(&c - CODE);
        }
        objects = reinterpret_cast<char* const*>(module + Objects); for (int k = 0; k < KINDS; k++) original[k] = reinterpret_cast<Prepare>(module + CODE[k].rva); ready = true;
    }
    for (int k = 0; k < KINDS; k++) if (*table[k] == reinterpret_cast<void*>(original[k])) { *table[k] = OURS[k]; installed++; }
    return installed ? installed : -9;
}
extern "C" void __stdcall sf_node_ahead_status(long long* out, int clear) { for (int i = 0; i < 1 + 2 * KINDS; i++) out[i] = clear ? InterlockedExchange64(&total[i], 0) : total[i]; }
