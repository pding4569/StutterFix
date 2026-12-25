// 멈춤 기록 (2026-12-25): 한 프레임이 아주 오래 끝나지 않을 때 모든 스레드가 지금 어디에 있는지 읽는다.
// 대상 스레드는 레지스터와 스택을 복사하는 동안만 멈춘다(그 사이 메모리 할당·잠금 없음: 멈춘 스레드가 힙 잠금을 쥐고 있어도 막히지 않는다).
// 풀이는 복사본에서 한다. 스택 안을 가리키는 레지스터는 복사본 주소로 옮긴다.
#include <windows.h>
#include <tlhelp32.h>
#include <psapi.h>
#include <cstdint>
#include <cstring>

namespace
{
    typedef LONG(NTAPI* QueryThread)(HANDLE, int, void*, ULONG, ULONG*);
    struct Basic { LONG status; void* teb; void* pid; void* tid; ULONG_PTR affinity; LONG priority, basePriority; };
    const size_t Keep = 512 * 1024, Pad = 64 * 1024;

    // 복사본 [copy, copy+size) 은 원래 [lo, lo+size)
    int Walk(CONTEXT& c, uint64_t lo, size_t size, uint8_t* copy, uint64_t* pcs, int cap)
    {
        const int64_t delta = (int64_t)(uintptr_t)copy - (int64_t)lo; const uint64_t clo = (uint64_t)(uintptr_t)copy, chi = clo + size;
        auto move = [&] { DWORD64* r = &c.Rax; for (int i = 0; i < 16; i++) if (r[i] >= lo && r[i] < lo + size) r[i] = (DWORD64)((int64_t)r[i] + delta); };
        int n = 0; move();
        while (n < cap && c.Rip > 0xFFFF && c.Rip < 0x7FFFFFFF0000ull)
        {
            pcs[n++] = c.Rip; if (c.Rsp < clo || c.Rsp + 8 > chi) break;
            DWORD64 base = 0; PRUNTIME_FUNCTION f = RtlLookupFunctionEntry(c.Rip, &base, nullptr); const DWORD64 before = c.Rsp;
            if (f)
            {
                const uint8_t* info = reinterpret_cast<const uint8_t*>(base + f->UnwindData); const int reg = info[3] & 15;   // 틀 레지스터를 쓰는 함수면 그 값이 복사본 안일 때만
                if (reg) { const DWORD64 v = (&c.Rax)[reg]; if (v < clo || v >= chi) break; }
                void* handler = nullptr; DWORD64 frame = 0; RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, c.Rip, f, &c, &handler, &frame, nullptr);
            }
            else { c.Rip = *reinterpret_cast<DWORD64*>(c.Rsp); c.Rsp += 8; }
            move(); if (c.Rsp <= before || c.Rsp > chi) break;
        }
        return n;
    }
}

// out: 스레드마다 [스레드 번호][자리 수 n][주소 n개]. 첫 스레드(first)를 맨 앞에. 돌려주는 값은 쓴 칸 수
extern "C" __declspec(dllexport) int sf_threads_where(uint64_t* out, int cap, uint32_t first, int depth)
{
    if (!out || cap < 8 || depth < 1) return 0;
    HMODULE nt = GetModuleHandleW(L"ntdll.dll"); if (!nt) return 0;
    const FARPROC raw = GetProcAddress(nt, "NtQueryInformationThread"); if (!raw) return 0;
    const QueryThread query = reinterpret_cast<QueryThread>(reinterpret_cast<void*>(raw));
    uint8_t* room = static_cast<uint8_t*>(VirtualAlloc(nullptr, Keep + 2 * Pad, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)); if (!room) return 0;
    uint8_t* copy = room + Pad; memset(room, 0, Keep + 2 * Pad); DWORD ids[512]; int count = 0, used = 0; const DWORD me = GetCurrentThreadId(), pid = GetCurrentProcessId();
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap != INVALID_HANDLE_VALUE)
    {
        THREADENTRY32 e = {}; e.dwSize = sizeof(e); if (first != me) ids[count++] = first;   // 부른 스레드는 읽지 않는다(자기를 멈추면 아무도 풀어 주지 못한다)
        for (BOOL ok = Thread32First(snap, &e); ok && count < 512; ok = Thread32Next(snap, &e)) if (e.th32OwnerProcessID == pid && e.th32ThreadID != me && e.th32ThreadID != first) ids[count++] = e.th32ThreadID;
        CloseHandle(snap);
    }
    for (int i = 0; i < count && used + 2 + depth <= cap; i++)
    {
        HANDLE t = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION, FALSE, ids[i]); if (!t) continue;
        Basic b = {}; alignas(16) CONTEXT c = {}; c.ContextFlags = CONTEXT_FULL; uint64_t lo = 0; size_t size = 0;
        if (query(t, 0, &b, sizeof(b), nullptr) == 0 && b.teb)
        {
            const uint64_t top = *reinterpret_cast<uint64_t*>(static_cast<uint8_t*>(b.teb) + 8);   // 스택의 높은 쪽 끝
            if (SuspendThread(t) != (DWORD)-1)
            {
                if (GetThreadContext(t, &c) && c.Rsp < top) { lo = c.Rsp & ~15ull; size = (size_t)(top - lo); if (size > Keep) size = Keep; memcpy(copy, reinterpret_cast<void*>(lo), size); }
                ResumeThread(t);
            }
        }
        CloseHandle(t); if (!size) continue;
        const int n = Walk(c, lo, size, copy, out + used + 2, depth); out[used] = ids[i]; out[used + 1] = (uint64_t)n; used += 2 + n;
    }
    VirtualFree(room, 0, MEM_RELEASE); return used;
}

// 주소가 든 모듈 이름과 그 안의 자리. 모듈이 아니면(JIT 코드) 0. 로더 잠금을 쓰지 않는다
extern "C" __declspec(dllexport) int sf_where_name(uint64_t pc, wchar_t* name, int cap, uint64_t* offset)
{
    MEMORY_BASIC_INFORMATION m = {}; if (!name || cap < 32 || !VirtualQuery(reinterpret_cast<void*>(pc), &m, sizeof(m)) || m.Type != MEM_IMAGE) return 0;
    wchar_t path[1024]; const DWORD n = K32GetMappedFileNameW(GetCurrentProcess(), m.AllocationBase, path, 1024); if (!n) return 0;
    const wchar_t* s = path; for (DWORD i = 0; i < n; i++) if (path[i] == L'\\') s = path + i + 1;
    int k = 0; for (; s[k] && k < cap - 1; k++) name[k] = s[k];
    name[k] = 0; if (offset) *offset = pc - reinterpret_cast<uint64_t>(m.AllocationBase); return k;
}
