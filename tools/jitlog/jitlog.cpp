// 시험 전용: Mono 가 함수를 컴파일할 때마다 이름, 시작 시각(유닉스 ms), 걸린 시간, 스레드를 적는다.
// Mono 의 공개 프로파일러 API 만 쓴다. 게임이나 모드 코드는 바꾸지 않는다. 배포판에는 들어가지 않는다.
#include <windows.h>
#include <stdio.h>
#include <string.h>

typedef void* (*Create)(void*);
typedef void (*SetBegin)(void*, void (*)(void*, void*));
typedef void (*SetDone)(void*, void (*)(void*, void*, void*));
typedef void (*SetFailed)(void*, void (*)(void*, void*));
typedef char* (*FullName)(void*, int);
typedef void (*Free)(void*);

struct Row { double at, ms, own; void* method; unsigned tid; int depth; char name[232]; };
static const int Max = 40000;
static Row* rows; static volatile LONG used; static volatile LONG on;
static FullName full_name; static Free mono_free_; static void* handle; static int prof;
static double tick;

struct Level { double from, inner; void* method; };
static thread_local Level stack[64]; static thread_local int depth;

static double Now() { LARGE_INTEGER q; QueryPerformanceCounter(&q); return q.QuadPart * tick; }
static double Unix() { FILETIME f; GetSystemTimePreciseAsFileTime(&f); return ((((unsigned long long)f.dwHighDateTime << 32) | f.dwLowDateTime) - 116444736000000000ULL) / 10000.0; }
static double shift;   // Unix = Now + shift

static void Begin(void*, void* m)
{
    if (!on || depth >= 64) { if (depth < 1000) depth++; return; }
    stack[depth].from = Now(); stack[depth].inner = 0; stack[depth].method = m; depth++;
}
static void End(void* m)
{
    if (depth <= 0) return; depth--; if (!on || depth >= 64 || stack[depth].method != m) return;
    double ms = Now() - stack[depth].from; if (depth > 0) stack[depth - 1].inner += ms;
    LONG i = InterlockedIncrement(&used) - 1; if (i >= Max) return;
    Row& r = rows[i]; r.at = stack[depth].from + shift; r.ms = ms; r.own = ms - stack[depth].inner; r.tid = GetCurrentThreadId(); r.depth = depth; r.method = m;
    char* s = full_name(m, 1); strncpy_s(r.name, s ? s : "?", _TRUNCATE); if (s) mono_free_(s);
}
static void Done(void*, void* m, void*) { End(m); }
static void Failed(void*, void* m) { End(m); }

extern "C" __declspec(dllexport) int jl_begin()
{
    HMODULE h = GetModuleHandleA("mono-2.0-bdwgc.dll"); if (!h) return -1;
    if (!handle)
    {
        Create create = (Create)GetProcAddress(h, "mono_profiler_create"); SetBegin b = (SetBegin)GetProcAddress(h, "mono_profiler_set_jit_begin_callback");
        SetDone d = (SetDone)GetProcAddress(h, "mono_profiler_set_jit_done_callback"); SetFailed f = (SetFailed)GetProcAddress(h, "mono_profiler_set_jit_failed_callback");
        full_name = (FullName)GetProcAddress(h, "mono_method_full_name"); mono_free_ = (Free)GetProcAddress(h, "mono_free");
        if (!create || !b || !d || !f || !full_name || !mono_free_) return -2;
        rows = (Row*)VirtualAlloc(0, sizeof(Row) * Max, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE); if (!rows) return -3;
        memset(rows, 0, sizeof(Row) * Max);
        LARGE_INTEGER q; QueryPerformanceFrequency(&q); tick = 1000.0 / q.QuadPart;
        handle = create(&prof); if (!handle) return -4;
        b(handle, Begin); d(handle, Done); f(handle, Failed);
    }
    shift = Unix() - Now(); used = 0; on = 1; return 0;
}
extern "C" __declspec(dllexport) int jl_end(const wchar_t* path)
{
    on = 0; if (!rows) return -1; LONG n = used < Max ? used : Max;
    FILE* f; if (_wfopen_s(&f, path, L"wb")) return -2;
    fprintf(f, "unix_ms\tms\town_ms\ttid\tdepth\tname\n");
    for (LONG i = 0; i < n; i++) fprintf(f, "%.4f\t%.4f\t%.4f\t%u\t%d\t%s\n", rows[i].at, rows[i].ms, rows[i].own, rows[i].tid, rows[i].depth, rows[i].name);
    fclose(f); return used;
}
// 래퍼(동적 함수 포함)가 아닌 것만 함수 자리를 돌려준다: 동적 함수는 이미 풀렸을 수 있다
extern "C" __declspec(dllexport) void* jl_row(int i, double* at, double* own, unsigned* tid)
{
    if (!rows || i < 0 || i >= used || i >= Max || !strncmp(rows[i].name, "(wrapper", 8)) return 0;
    *at = rows[i].at; *own = rows[i].own; *tid = rows[i].tid; return rows[i].method;
}
BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID) { return TRUE; }

// 표본 측정기(ProfSamp)의 정지~재개 구간. 관리 코드로 하면 정지한 동안 처음 지나는 호출 하나가 Mono 의 컴파일 잠금을 기다리다
// 그 잠금을 쥔 채 멈춘 메인 스레드와 교착한다(2026-12-24 게임 시작 표본). 여기서는 관리 코드를 한 번도 부르지 않는다.
struct Range { unsigned long long start, end; };
// Mono 의 GC 가 세상을 멈추는 순간과 겹치면 서로를 멈춰 세운다(메인: SuspendThread(표본 스레드), 표본: SuspendThread(메인)). 2026-12-24 에 한 번 났다.
// GC 가 모르는 네이티브 스레드가 200ms 넘게 멈춰 있는 메인을 풀어 준다. 그 표본은 버린다(-3).
static volatile LONG64 sampleBegan; static volatile HANDLE sampleTarget; static volatile LONG guardStarted;
static DWORD WINAPI SampleGuard(void*)
{
    for (;;)
    {
        Sleep(20); LONG64 at = sampleBegan;
        if (at && (LONG64)GetTickCount64() - at > 200 && InterlockedCompareExchange64(&sampleBegan, 0, at) == at) ResumeThread(sampleTarget);
    }
}

extern "C" __declspec(dllexport) int prof_sample(HANDLE thread, const Range* images, int count, unsigned long long* out, int depth, long long* stamp, long long* unwound)
{
    alignas(16) CONTEXT c; c.ContextFlags = CONTEXT_FULL; int d = 0;
    if (InterlockedCompareExchange(&guardStarted, 1, 0) == 0) CreateThread(nullptr, 0, SampleGuard, nullptr, 0, nullptr);
    sampleTarget = thread; LONG64 mine = (LONG64)GetTickCount64(); InterlockedExchange64(&sampleBegan, mine);
    if (SuspendThread(thread) == (DWORD)-1) { InterlockedExchange64(&sampleBegan, 0); return -1; }
    if (!GetThreadContext(thread, &c)) d = -2;
    else
    {
        LARGE_INTEGER q; QueryPerformanceCounter(&q); *stamp = q.QuadPart;
        unsigned long long first = c.Rsp;
        __try
        {
            while (d < depth)
            {
                unsigned long long pc = c.Rip, sp = c.Rsp;
                if (pc < 0x10000 || sp < first || sp - first >= (1ULL << 20) || (sp & 7)) break;
                out[d++] = pc; bool image = false;
                for (int i = 0; i < count; i++) if (pc >= images[i].start && pc < images[i].end) { image = true; break; }
                if (image)
                {
                    DWORD64 base; PRUNTIME_FUNCTION f = RtlLookupFunctionEntry(pc, &base, nullptr);
                    if (f) { void* data; DWORD64 frame; RtlVirtualUnwind(0, base, pc, f, &c, &data, &frame, nullptr); ++*unwound; }
                    else { c.Rip = *(unsigned long long*)sp; c.Rsp = sp + 8; }
                }
                else
                {
                    unsigned long long bp = c.Rbp;
                    if (bp < sp || bp - first >= (1ULL << 20) - 16 || (bp & 7)) break;
                    c.Rip = *(unsigned long long*)(bp + 8); c.Rsp = bp + 16; c.Rbp = *(unsigned long long*)bp;
                }
                if (c.Rsp <= sp) break;
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) { }
    }
    if (InterlockedCompareExchange64(&sampleBegan, 0, mine) != mine) return -3;   // 이미 풀렸다
    ResumeThread(thread);
    return d;
}
