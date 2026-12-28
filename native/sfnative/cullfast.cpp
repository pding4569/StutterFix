// 엔진의 "카메라 안에 있나" 검사를 8개씩 (2026-12-28, Unity 6000.3.25f1)
//
// 카메라마다 살아 있는 그림 물체 전부(수천~만 개)를 작업 여러 개로 나눠 하나씩 검사한다. 메인 스레드도 그 일을 나눠 하고 끝나길 기다린다
// (88개 구간 평균 프레임당 40us 기다림, 그 안의 절반이 이 검사). 안쪽 계산을 cullwide.cpp 로 바꾼다. 고르는 물체와 차례는 같다.
// 작업 스레드에서도 불리므로 상태를 두지 않는다. 엔진 코드 지문이 다르거나 CPU 에 AVX2 가 없으면 쓰지 않는다.
#include <windows.h>
#include <intrin.h>
#include <cstdint>
#include <cstring>
#include "nearpage.h"
#include "codeledger.h"
extern int cullOrder[256][8];
extern "C" int CullWide(const float* box, const float* plane, int planes, int* list, int n);
namespace {
struct Code { unsigned rva, size; unsigned long long hash; };
const Code CODE[] = {
    { 0x3A4750, 0xC8, 0x0A681EF119F669EDull },   // CullObjectsWithoutUmbra
    { 0x3F5CD0, 0x184, 0x0D5B4091FC575E26ull },   // IntersectAABBPlaneBoundsOptimized
    { 0x3F5B20, 0x1AA, 0x7B3126C353419617ull },   // PrepareOptimizedPlanes
};
enum { PLANE_AT = 0x1C, PLANE_COUNT = 0xBC, Most = 10, Room = 16384 };
struct List { int* at; int count; }; typedef void(__fastcall* Cull)(const char* params, const float* boxes, List* list);
unsigned char* stub; Cull original; volatile LONG64* cell; LONG64 before, after; bool on; volatile int mode; volatile LONG64 total[4]; thread_local int* spare;   // 부름, 물체, 대조, 다름(시험)

void __fastcall Quick(const char* params, const float* boxes, List* list)
{
    const int planes = *reinterpret_cast<const int*>(params + PLANE_COUNT), n = list->count, how = mode;
    if (static_cast<unsigned>(planes) > Most) { original(params, boxes, list); return; }
    if (how < 2) { if (n > 0) list->count = CullWide(boxes, reinterpret_cast<const float*>(params + PLANE_AT), planes, list->at, n); return; }
    InterlockedIncrement64(&total[0]); InterlockedAdd64(&total[1], n); if (n <= 0 || n > Room) { original(params, boxes, list); return; }
    if (!spare) spare = static_cast<int*>(HeapAlloc(GetProcessHeap(), 0, Room * 4)); if (!spare) { original(params, boxes, list); return; }
    memcpy(spare, list->at, static_cast<size_t>(n) * 4); int k = CullWide(boxes, reinterpret_cast<const float*>(params + PLANE_AT), planes, spare, n); if (how == 3 && k > 0) spare[k - 1] ^= 1;
    original(params, boxes, list); InterlockedIncrement64(&total[2]); if (k != list->count || memcmp(spare, list->at, static_cast<size_t>(k) * 4) != 0) InterlockedIncrement64(&total[3]);
}
bool Swap(bool to)
{
    DWORD old; void* const p = const_cast<LONG64*>(cell); if (!VirtualProtect(p, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = to ? before : after, want = to ? after : before; const bool ok = InterlockedCompareExchange64(cell, want, have) == have;
    VirtualProtect(p, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), p, 8); if (ok) on = to; return ok;
}
}
// how: 0 끔, 1 켬, 2 켬 + 원래 함수와 대조, 3 일부러 틀리게 대조. 0 = 됨, 음수 = 안 함
int CullMode(char* module, int how)
{
    if (how == 0) { mode = 0; return !on || Swap(false) ? 0 : -29; }
    if (!cell)
    {
        int id[4]; __cpuid(id, 0); if (id[0] < 7) return -30; __cpuid(id, 1); if ((id[2] >> 27 & 1) == 0 || (id[2] >> 23 & 1) == 0 || (_xgetbv(0) & 6) != 6) return -30; __cpuidex(id, 7, 0); if ((id[1] >> 5 & 1) == 0) return -30;
        for (const Code& c : CODE) if (CodeHash(module + c.rva, c.size) != c.hash) return -1 - static_cast<int>(&c - CODE);
        unsigned char* const at = reinterpret_cast<unsigned char*>(module) + CODE[0].rva; if (reinterpret_cast<uintptr_t>(at) & 7) return -24; if (CodeTaken(at, 8)) return -28;
        for (int m = 0; m < 256; m++) { int k = 0; for (int i = 0; i < 8; i++) if (m >> i & 1) cullOrder[m][k++] = i; while (k < 8) cullOrder[m][k++] = 0; }
        if (!stub) stub = NearPage(reinterpret_cast<uint64_t>(at)); if (!stub) return -26; memset(stub, 0xCC, 4096);
        const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const Cull ours = &Quick; const unsigned char* const rest = at + 5;   // 첫 명령 5바이트: mov [rsp+10h], rbx
        memcpy(stub, jump, 6); memcpy(stub + 6, &ours, 8); memcpy(stub + 32, at, 5); memcpy(stub + 37, jump, 6); memcpy(stub + 43, &rest, 8); original = reinterpret_cast<Cull>(stub + 32);
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -27; FlushInstructionCache(GetCurrentProcess(), stub, 4096);
        const long long gap = stub - (at + 5); if (gap > INT32_MAX || gap < INT32_MIN) return -25; unsigned char b[8]; memcpy(b, at, 8); memcpy(&before, b, 8); b[0] = 0xE9; const int d = static_cast<int>(gap); memcpy(b + 1, &d, 4); memcpy(&after, b, 8);
        CodeNote(at, &before, &after, 8); cell = reinterpret_cast<volatile LONG64*>(at);
    }
    mode = how; if (!on && !Swap(true)) { mode = 0; return -29; } return 0;
}
void CullStatus(long long* out, int clear) { for (int i = 0; i < 4; i++) out[i] = clear ? InterlockedExchange64(&total[i], 0) : total[i]; }
