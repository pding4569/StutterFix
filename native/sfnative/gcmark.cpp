// GC 쓰기 장벽의 "이미 표시됨" 건너뛰기 (2026-12-25)
//
// C# 이 참조를 저장할 때마다 mono 가 GC_dirty_inner 를 불러 그 4KB 쪽의 "바뀜" 비트를 켠다. 원래 코드는 비트가 이미 켜져 있어도
// 매번 prefetchw + lock cmpxchg 로 다시 쓴다. 표는 모든 스레드가 같이 쓰고 2MB 힙이 캐시 줄 하나라, 여러 스레드가 물체를 만들면 서로 밀어낸다
// (DD 이벤트 만들기: 작업 스레드 시간의 33%. 플레이 중 메인 스레드의 1.9~3.1%).
// 먼저 읽어 보고 켜져 있으면 바로 돌아간다. 표의 내용은 언제나 원래와 같다.
// 안전: 표를 베끼고 지우는 곳은 GC_stopped_mark 하나이고 모든 스레드를 멈춘 사이(GC_stop_world ~ GC_start_world)다. 저장은 장벽보다 앞에 끝나 있으므로
// "켜진 것을 보고 돌아간" 실행은 원래 코드에서 그 스레드가 조금 빨랐던 실행과 같다(지우기 전 표에 그 쪽이 들어 있고, 훑기는 그 뒤에 한다).
// 바꾸는 법: 8바이트 칸 안에 든 5바이트 명령(prefetchw) 하나를 같은 길이의 jmp 로 한 번에 바꾼다. 다른 스레드는 둘 중 하나만 본다.
#include <windows.h>
#include <cstdint>
#include <cstring>

namespace
{
    // mov r8,rcx / lea r9,[표] / shr r8,12 / and r8d,1FFFFF / mov edx,r8d / shr rdx,6 / and r8d,3F / prefetchw [r9+rdx*8]
    // L: mov rax,[r9+rdx*8] / mov rcx,rax / bts rcx,r8 / lock cmpxchg [r9+rdx*8],rcx / jne L / ret
    const uint8_t Head[] = { 0x4C,0x8B,0xC1,0x4C,0x8D,0x0D };
    const uint8_t Tail[] = { 0x49,0xC1,0xE8,0x0C,0x41,0x81,0xE0,0xFF,0xFF,0x1F,0x00,0x41,0x8B,0xD0,0x48,0xC1,0xEA,0x06,0x41,0x83,0xE0,0x3F,
        0x41,0x0F,0x0D,0x0C,0xD1,0x49,0x8B,0x04,0xD1,0x48,0x8B,0xC8,0x4C,0x0F,0xAB,0xC1,0xF0,0x49,0x0F,0xB1,0x0C,0xD1,0x75,0xED,0xC3 };
    constexpr size_t TailAt = sizeof(Head) + 4, Whole = TailAt + sizeof(Tail), Swap = 0x20;   // Swap: prefetchw 자리
    // L: mov rax,[r9+rdx*8] / T: bt rax,r8 / jc R / mov rcx,rax / bts rcx,r8 / lock cmpxchg [r9+rdx*8],rcx / jne T(rax 에 새 값) / R: ret
    const uint8_t Stub[] = { 0x49,0x8B,0x04,0xD1, 0x4C,0x0F,0xA3,0xC0, 0x72,0x0F, 0x48,0x8B,0xC8, 0x4C,0x0F,0xAB,0xC1, 0xF0,0x49,0x0F,0xB1,0x0C,0xD1, 0x75,0xEB, 0xC3 };

    uint8_t* place; uint8_t* stub; int64_t before, after; bool on;

    bool Same(const uint8_t* p) { return memcmp(p, Head, sizeof(Head)) == 0 && memcmp(p + TailAt, Tail, sizeof(Tail)) == 0; }

    int Find()
    {
        const auto base = reinterpret_cast<uint8_t*>(GetModuleHandleW(L"mono-2.0-bdwgc.dll")); if (!base) return -1;
        const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + reinterpret_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew);
        const auto s = IMAGE_FIRST_SECTION(nt); uint8_t* hit = nullptr; int hits = 0;
        if (nt->OptionalHeader.SizeOfImage > 0x4D63F0 + 4096 && Same(base + 0x4D63F0)) { hit = base + 0x4D63F0; hits = 1; }   // 지금 게임(유니티 6000.3.25f1)의 자리
        for (int i = 0; hits == 0 && i < nt->FileHeader.NumberOfSections; i++)
        {
            if (!(s[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) || s[i].Misc.VirtualSize < Whole) continue;
            const uint8_t* p = base + s[i].VirtualAddress; const uint8_t* const end = p + s[i].Misc.VirtualSize - Whole;
            for (; p <= end; p += 16) if (*p == Head[0] && Same(p)) { hit = const_cast<uint8_t*>(p); hits++; }   // 함수 시작은 16 의 배수
        }
        if (hits != 1) return hits ? -3 : -2;
        place = hit + Swap; return (reinterpret_cast<uintptr_t>(place) & 7) <= 3 ? 0 : -4;
    }

    int Room()
    {
        SYSTEM_INFO si; GetSystemInfo(&si); const uint64_t step = si.dwAllocationGranularity, at = reinterpret_cast<uint64_t>(place), reach = 0x70000000;
        const uint64_t low = at > reach ? at - reach : step, high = at + reach;
        for (uint64_t a = (at / step + 1) * step; a < high;)   // 위로, 없으면 아래로
        {
            MEMORY_BASIC_INFORMATION m; if (!VirtualQuery(reinterpret_cast<void*>(a), &m, sizeof(m))) break;
            const uint64_t from = (reinterpret_cast<uint64_t>(m.BaseAddress) + step - 1) / step * step, next = reinterpret_cast<uint64_t>(m.BaseAddress) + m.RegionSize;
            const uint64_t t = from > a ? from : a;
            if (m.State == MEM_FREE && t + 4096 <= next && (stub = static_cast<uint8_t*>(VirtualAlloc(reinterpret_cast<void*>(t), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))) != nullptr) break;
            a = next > a ? (next + step - 1) / step * step : a + step;
        }
        for (uint64_t a = at / step * step; !stub && a > low;)
        {
            MEMORY_BASIC_INFORMATION m; a -= step; if (!VirtualQuery(reinterpret_cast<void*>(a), &m, sizeof(m))) break;
            if (m.State == MEM_FREE) { stub = static_cast<uint8_t*>(VirtualAlloc(reinterpret_cast<void*>(a), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)); continue; }
            const uint64_t b = reinterpret_cast<uint64_t>(m.AllocationBase) / step * step; if (b < a) a = b;
        }
        if (!stub) return -5;
        memset(stub, 0xCC, 4096); memcpy(stub, Stub, sizeof(Stub));
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) { VirtualFree(stub, 0, MEM_RELEASE); stub = nullptr; return -6; }
        FlushInstructionCache(GetCurrentProcess(), stub, 4096);
        const int64_t gap = stub - (place + 5); if (gap > INT32_MAX || gap < INT32_MIN) { VirtualFree(stub, 0, MEM_RELEASE); stub = nullptr; return -7; }
        uint8_t word[8]; const size_t shift = at & 7; memcpy(word, place - shift, 8); memcpy(&before, word, 8);
        const int32_t rel = static_cast<int32_t>(gap); word[shift] = 0xE9; memcpy(word + shift + 1, &rel, 4); memcpy(&after, word, 8);
        return 0;
    }
}

// 1 켬/꺼짐 됨, 0 이미 그 상태, 음수 = 안 바꿈(-1 mono 없음, -2 다른 코드, -3 여러 곳, -4 자리 안 맞음, -5~-7 메모리, -8 보호, -9 그 사이 바뀜)
extern "C" __declspec(dllexport) int sf_gcmark(int want)
{
    if ((want != 0) == on) return 0;
    if (!place) { const int r = Find(); if (r) { place = nullptr; return r; } }
    if (!stub) { const int r = Room(); if (r) return r; }   // 한 번 잡은 자리는 놓지 않는다(다른 스레드가 그 안에 있을 수 있다)
    auto cell = reinterpret_cast<volatile LONG64*>(reinterpret_cast<uintptr_t>(place) & ~static_cast<uintptr_t>(7));
    DWORD old; if (!VirtualProtect(const_cast<LONG64*>(cell), 8, PAGE_EXECUTE_READWRITE, &old)) return -8;
    const LONG64 from = want ? before : after, to = want ? after : before;
    const bool ok = InterlockedCompareExchange64(cell, to, from) == from;
    VirtualProtect(const_cast<LONG64*>(cell), 8, old, &old); FlushInstructionCache(GetCurrentProcess(), const_cast<LONG64*>(cell), 8); FlushProcessWriteBuffers();
    if (!ok) return -9;
    on = want != 0; return 1;
}
