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
