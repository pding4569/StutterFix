// 소리 엔진 갱신을 프레임마다가 아니라 3ms 마다 (2026-12-27, Unity 6000.3.25f1)
//
// 엔진은 매 프레임 AudioManager::Update 를 부른다(가벼운 구간 12개 맵 평균 프레임당 50us). 하는 일은 소리마다 볼륨·높이·위치를 채널에 넣고, 끝난 소리를 정리하고,
// 믹서 장면 전환을 계산하는 것이다. 소리는 다른 스레드가 512~1024 표본(10~21ms) 덩어리로 섞으므로 1초에 1,000번 돌려도 들리는 것은 같다.
// 3ms 보다 긴 프레임(333 FPS 아래)에서는 예전처럼 매 프레임 돈다. 즉 높은 FPS 에서도 333 FPS 로 할 때와 같은 간격이다.
//
// 소리의 시작은 늦추지 않는다: AudioSource.Play / PlayScheduled 는 "시작을 기다리는 소리" 줄(관리자+0xA0)에 들어가고 이 함수가 꺼내 시작 시각을 넣는다(ProcessScheduledSources).
// 줄이 비어 있지 않으면 간격과 상관없이 바로 돌린다. 장치를 다시 여는 요청(+0x385)이 있어도 그렇다.
// 게임이 읽는 음악 시계(AudioSettings.dspTime, GetDSPTime)는 이 함수가 아니라 섞는 스레드의 시계를 그 자리에서 읽는다.
//
// 바꾸는 법: AudioModule::Update 안의 부르는 자리 하나. 두 함수의 코드가 기억한 지문과 다르면 걸지 않는다.
#include <windows.h>
#include <cstdint>
#include <cstring>
#include "nearpage.h"

typedef unsigned long long u64;
namespace {
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
{ 0xC10E00, 0x30, 0x546198F3E081D15Bull },   // AudioModule::Update
{ 0xC325E0, 0x290, 0xE49F20848B4E49CDull },  // AudioManager::Update
};
const unsigned Site = 0xC10E0B, Cell = 0xC10E08;
typedef void (__fastcall* Update)(char*);

Update original; unsigned char* stub; volatile LONG64* cell; LONG64 before, after; bool ready, hooked; long long gap, last, total[3];   // 돎, 쉼, 기다리는 소리가 있어 바로 돎

void __fastcall Step(char* m)
{
    LARGE_INTEGER now; QueryPerformanceCounter(&now);
    if (now.QuadPart - last < gap && now.QuadPart >= last)
    {
        const bool waiting = m != nullptr && *reinterpret_cast<char**>(m + 0xA8) != m + 0xA0, reopen = m != nullptr && m[0x385] != 0;
        if (!waiting && !reopen) { total[1]++; return; }
        total[2]++;
    }
    last = now.QuadPart; total[0]++; original(m);
}
bool Swap(bool on)
{
    DWORD old; void* const at = const_cast<LONG64*>(cell); if (!VirtualProtect(at, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = on ? before : after, want = on ? after : before; const bool ok = InterlockedCompareExchange64(cell, want, have) == have;
    VirtualProtect(at, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), at, 8); return ok;
}
}

// microseconds: 0 = 원래대로. 돌려주는 값 0 = 됨, 음수 = 안 함. 메인 스레드에서만 부른다
extern "C" int __stdcall sf_audio_rest(char* module, int microseconds)
{
    if (microseconds <= 0) { if (!hooked) return 0; hooked = false; return Swap(false) ? 0 : -9; }
    LARGE_INTEGER f; QueryPerformanceFrequency(&f); gap = f.QuadPart * microseconds / 1000000;
    if (!ready)
    {
        for (const Code& c : CODE)
        {
            u64 h = 0xCBF29CE484222325ull; const unsigned char* const p = reinterpret_cast<unsigned char*>(module) + c.rva;
            for (unsigned k = 0; k < c.size; k++) h = (h ^ p[k]) * 0x100000001B3ull;
            if (h != c.hash) return -1 - static_cast<int>(&c - CODE);
        }
        unsigned char* const at = reinterpret_cast<unsigned char*>(module) + Site; int away; memcpy(&away, at + 1, 4);
        if (at[0] != 0xE8 || at + 5 + away != reinterpret_cast<unsigned char*>(module) + CODE[1].rva) return -3;
        cell = reinterpret_cast<volatile LONG64*>(module + Cell); if (reinterpret_cast<uintptr_t>(module + Cell) & 7) return -4;
        if (!stub) stub = NearPage(reinterpret_cast<uint64_t>(at)); if (!stub) return -6;
        memset(stub, 0xCC, 4096); const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const Update s = Step; memcpy(stub, jump, 6); memcpy(stub + 6, &s, 8);
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -7; FlushInstructionCache(GetCurrentProcess(), stub, 4096);
        const long long to = stub - (at + 5); if (to > INT32_MAX || to < INT32_MIN) return -8; const int d = static_cast<int>(to);
        original = reinterpret_cast<Update>(module + CODE[1].rva); unsigned char word[8]; memcpy(word, module + Cell, 8); memcpy(&before, word, 8); memcpy(word + (Site - Cell) + 1, &d, 4); memcpy(&after, word, 8); ready = true;
    }
    if (!hooked) { if (!Swap(true)) return -9; hooked = true; } return 0;
}
extern "C" void __stdcall sf_audio_status(long long* out, int clear) { for (int i = 0; i < 3; i++) { out[i] = total[i]; if (clear) total[i] = 0; } }
