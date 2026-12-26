// 엔진 코드에서 32비트 상대 주소로 닿는 곳에 읽고 쓸 수 있는 4096바이트를 잡는다. 못 잡으면 nullptr
#pragma once
#include <windows.h>
#include <cstdint>
inline unsigned char* NearPage(uint64_t at)
{
    SYSTEM_INFO si; GetSystemInfo(&si); const uint64_t step = si.dwAllocationGranularity, reach = 0x70000000, low = at > reach ? at - reach : step, high = at + reach;
    const auto take = [](uint64_t a) { return static_cast<unsigned char*>(VirtualAlloc(reinterpret_cast<void*>(a), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)); };
    MEMORY_BASIC_INFORMATION m;
    for (uint64_t a = (at / step + 1) * step; a < high;)
    {
        if (!VirtualQuery(reinterpret_cast<void*>(a), &m, sizeof(m))) break;
        const uint64_t base = (reinterpret_cast<uint64_t>(m.BaseAddress) + step - 1) / step * step, next = reinterpret_cast<uint64_t>(m.BaseAddress) + m.RegionSize, t = base > a ? base : a;
        if (m.State == MEM_FREE && t + 4096 <= next) if (unsigned char* const p = take(t)) return p;
        a = next > a ? (next + step - 1) / step * step : a + step;
    }
    for (uint64_t a = at / step * step; a > low;)
    {
        a -= step; if (!VirtualQuery(reinterpret_cast<void*>(a), &m, sizeof(m))) break;
        if (m.State == MEM_FREE) { if (unsigned char* const p = take(a)) return p; continue; }
        const uint64_t b = reinterpret_cast<uint64_t>(m.AllocationBase) / step * step; if (b < a) a = b;
    }
    return nullptr;
}
