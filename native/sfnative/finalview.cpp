// 화면에 마지막 그림을 붙이는 카메라 대신 그 사각형만 (2026-12-28, Unity 6000.3.25f1)
//
// 게임은 모든 것을 camRT 에 그린 뒤 OverlayCam 이라는 카메라로 사각형 하나를 화면에 그린다. 카메라 하나를 그리는 데는 장면 전체의 보임 검사,
// 그릴 목록 만들기, 정렬이 따라온다(88개 구간 평균 가벼운 프레임 1,154us 가운데 47us). 화면 카메라 차례가 시작되는 자리에서 관리 코드의 한 함수를 부르고,
// 그 함수가 사각형을 바로 그린다. 카메라를 끄고 켜는 것과 그림은 FinalView.cs 가 맡는다. 메인 스레드에서만 불린다.
#include <windows.h>
#include <cstdint>
#include <cstring>
#include "nearpage.h"
#include "codeledger.h"
namespace {
enum { AT = 0x37F490, LENGTH = 0x7E3, HEAD = 7 };   // RenderManager::RenderCameras. 처음 두 명령: mov rax, rsp / mov [rax+20h], r9
const unsigned long long HASH = 0x0C64CB632AB3659Aull;
typedef void(__stdcall* Draw)(); typedef unsigned char(__fastcall* Render)(void*, int, void*, void*);
unsigned char* stub; Render original; volatile LONG64* cell; LONG64 before, after; bool on; Draw draw;
unsigned char __fastcall Ours(void* self, int display, void* a, void* b) { if (display == 0 && draw) draw(); return original(self, display, a, b); }   // 원래 함수가 마지막에 돌아간다(레지스터에 남는 값까지 원래대로)
bool Swap(bool to)
{
    DWORD old; void* const p = const_cast<LONG64*>(cell); if (!VirtualProtect(p, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = to ? before : after, want = to ? after : before; const bool ok = InterlockedCompareExchange64(cell, want, have) == have;
    VirtualProtect(p, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), p, 8); if (ok) on = to; return ok;
}
}
// call 이 0 이면 뗀다. 0 = 됨, 음수 = 안 함
extern "C" int __stdcall sf_final_view(char* module, Draw call)
{
    if (!call) { draw = nullptr; return !on || Swap(false) ? 0 : -29; }
    if (!cell)
    {
        unsigned char* const at = reinterpret_cast<unsigned char*>(module) + AT; if (CodeHash(module + AT, LENGTH) != HASH) return -1; if (reinterpret_cast<uintptr_t>(at) & 7) return -24; if (CodeTaken(at, 8)) return -28;
        if (!stub) stub = NearPage(reinterpret_cast<uint64_t>(at)); if (!stub) return -26; memset(stub, 0xCC, 4096);
        const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const Render ours = &Ours; const unsigned char* const rest = at + HEAD;
        memcpy(stub, jump, 6); memcpy(stub + 6, &ours, 8); memcpy(stub + 32, at, HEAD); memcpy(stub + 32 + HEAD, jump, 6); memcpy(stub + 38 + HEAD, &rest, 8); original = reinterpret_cast<Render>(stub + 32);
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -27; FlushInstructionCache(GetCurrentProcess(), stub, 4096);
        const long long gap = stub - (at + 5); if (gap > INT32_MAX || gap < INT32_MIN) return -25; unsigned char b[8]; memcpy(b, at, 8); memcpy(&before, b, 8); b[0] = 0xE9; const int d = static_cast<int>(gap); memcpy(b + 1, &d, 4); memcpy(&after, b, 8);
        CodeNote(at, &before, &after, 8); cell = reinterpret_cast<volatile LONG64*>(at);
    }
    draw = call; if (!on && !Swap(true)) { draw = nullptr; return -29; } return 0;
}
