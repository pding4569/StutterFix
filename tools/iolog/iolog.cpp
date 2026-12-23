// 시험 전용: 게임 프로세스가 부르는 Windows 파일 함수(열기·읽기·쓰기·닫기·지우기…)를 적는다. 메인 스레드는 전부, 다른 스레드는 1ms 넘은 것만.
// 이미 불러온 모듈의 가져오기 표(IAT)를 바꿔 원래 함수를 그대로 부르고 시간과 부른 C# 함수만 남긴다. 파일 내용은 읽지 않는다. 배포판에는 들어가지 않는다.
#include <windows.h>
#include <psapi.h>
#include <stdio.h>
#include <string.h>
#pragma comment(lib, "psapi.lib")

struct Row { double at, ms; const char* what; unsigned tid; long long bytes; wchar_t path[140]; char stack[420]; };
static const int Max = 60000;
static Row* rows; static volatile LONG used, on; static unsigned mainTid; static double tick, shift;
typedef int (*WalkCb)(void* method, int native, int il, int managed, void* data);
typedef void (*Walk)(WalkCb, void*); typedef char* (*FullName)(void*, int); typedef void (*Free)(void*);
static Walk walk; static FullName full_name; static Free mfree;
static thread_local int inside;

static double Now() { LARGE_INTEGER q; QueryPerformanceCounter(&q); return q.QuadPart * tick; }
static double Unix() { FILETIME f; GetSystemTimePreciseAsFileTime(&f); return ((((unsigned long long)f.dwHighDateTime << 32) | f.dwLowDateTime) - 116444736000000000ULL) / 10000.0; }

struct Frames { char* out; int left, count; };
static int OnFrame(void* m, int, int, int, void* d)
{
    Frames& f = *(Frames*)d; if (!m) return 0; char* s = full_name(m, 0); if (!s) return 0;
    if (!strstr(s, "System.IO.") && !strstr(s, "(wrapper"))
    { int n = _snprintf_s(f.out, f.left, _TRUNCATE, "%s < ", s); if (n > 0) { f.out += n; f.left -= n; } f.count++; }
    mfree(s); return f.count >= 5 || f.left < 40;
}
static const int Slots = 4096; static struct { HANDLE h; wchar_t path[140]; } table[Slots];
static void Remember(HANDLE h, const wchar_t* p) { auto& s = table[((size_t)h >> 2) % Slots]; s.h = h; wcsncpy_s(s.path, p, _TRUNCATE); }
static const wchar_t* PathOf(HANDLE h)
{
    auto& s = table[((size_t)h >> 2) % Slots]; if (s.h == h) return s.path;
    wchar_t b[400]; DWORD t = GetFileType(h); if (t != FILE_TYPE_DISK) wcscpy_s(b, t == FILE_TYPE_PIPE ? L"(파이프)" : L"(파일 아님)");
    else if (!GetFinalPathNameByHandleW(h, b, 400, 0)) wcscpy_s(b, L"?");
    Remember(h, b); return s.path;
}
static void Note(const char* what, double from, const wchar_t* path, long long bytes)
{
    double ms = Now() - from; unsigned tid = GetCurrentThreadId(); if (!on || inside || (tid != mainTid && ms < 1)) return; inside = 1; DWORD keep = GetLastError();
    LONG i = InterlockedIncrement(&used) - 1;
    if (i < Max)
    {
        Row& r = rows[i]; r.at = from + shift; r.ms = ms; r.what = what; r.tid = tid; r.bytes = bytes; r.stack[0] = 0;
        size_t n = path ? wcslen(path) : 0; wcsncpy_s(r.path, path ? path + (n > 138 ? n - 138 : 0) : L"", _TRUNCATE);
        if (tid == mainTid && walk) { Frames f = { r.stack, (int)sizeof r.stack, 0 }; walk(OnFrame, &f); }
    }
    SetLastError(keep); inside = 0;
}
#define TIMED(call, what, path, bytes) double from = Now(); auto r = call; Note(what, from, path, bytes); return r
static decltype(&CreateFileW) oCreateFileW; static decltype(&CreateFileA) oCreateFileA; static decltype(&CreateFile2) oCreateFile2; static decltype(&WriteFile) oWriteFile; static decltype(&ReadFile) oReadFile; static decltype(&CloseHandle) oCloseHandle;
static decltype(&FlushFileBuffers) oFlushFileBuffers; static decltype(&DeleteFileW) oDeleteFileW; static decltype(&MoveFileExW) oMoveFileExW; static decltype(&CopyFileW) oCopyFileW; static decltype(&ReplaceFileW) oReplaceFileW;
static decltype(&GetFileAttributesW) oGetFileAttributesW; static decltype(&GetFileAttributesExW) oGetFileAttributesExW; static decltype(&FindFirstFileW) oFindFirstFileW; static decltype(&FindFirstFileExW) oFindFirstFileExW; static decltype(&SetEndOfFile) oSetEndOfFile;
static HANDLE WINAPI hCreateFileW(LPCWSTR p, DWORD a, DWORD s, LPSECURITY_ATTRIBUTES q, DWORD d, DWORD f, HANDLE t) { double from = Now(); HANDLE h = oCreateFileW(p, a, s, q, d, f, t); if (h != INVALID_HANDLE_VALUE && p) Remember(h, p); Note(a & GENERIC_WRITE ? "open-w" : "open", from, p, 0); return h; }
static HANDLE WINAPI hCreateFileA(LPCSTR p, DWORD a, DWORD s, LPSECURITY_ATTRIBUTES q, DWORD d, DWORD f, HANDLE t) { double from = Now(); HANDLE h = oCreateFileA(p, a, s, q, d, f, t); wchar_t b[400] = L""; if (p) MultiByteToWideChar(CP_ACP, 0, p, -1, b, 400); if (h != INVALID_HANDLE_VALUE) Remember(h, b); Note("openA", from, b, 0); return h; }
static HANDLE WINAPI hCreateFile2(LPCWSTR p, DWORD a, DWORD s, DWORD d, LPCREATEFILE2_EXTENDED_PARAMETERS e) { double from = Now(); HANDLE h = oCreateFile2(p, a, s, d, e); if (h != INVALID_HANDLE_VALUE && p) Remember(h, p); Note("open2", from, p, 0); return h; }
static BOOL WINAPI hWriteFile(HANDLE h, LPCVOID b, DWORD n, LPDWORD w, LPOVERLAPPED o) { TIMED(oWriteFile(h, b, n, w, o), "write", PathOf(h), n); }
static BOOL WINAPI hReadFile(HANDLE h, LPVOID b, DWORD n, LPDWORD w, LPOVERLAPPED o) { TIMED(oReadFile(h, b, n, w, o), "read", PathOf(h), n); }
static BOOL WINAPI hCloseHandle(HANDLE h) { auto& s = table[((size_t)h >> 2) % Slots]; if (s.h != h) return oCloseHandle(h); s.h = 0; TIMED(oCloseHandle(h), "close", s.path, 0); }
static BOOL WINAPI hFlushFileBuffers(HANDLE h) { TIMED(oFlushFileBuffers(h), "flush", PathOf(h), 0); }
static BOOL WINAPI hDeleteFileW(LPCWSTR p) { TIMED(oDeleteFileW(p), "delete", p, 0); }
static BOOL WINAPI hMoveFileExW(LPCWSTR p, LPCWSTR q, DWORD f) { TIMED(oMoveFileExW(p, q, f), "move", q, 0); }
static BOOL WINAPI hCopyFileW(LPCWSTR p, LPCWSTR q, BOOL f) { TIMED(oCopyFileW(p, q, f), "copy", q, 0); }
static BOOL WINAPI hReplaceFileW(LPCWSTR p, LPCWSTR q, LPCWSTR b, DWORD f, LPVOID x, LPVOID y) { TIMED(oReplaceFileW(p, q, b, f, x, y), "replace", p, 0); }
static DWORD WINAPI hGetFileAttributesW(LPCWSTR p) { TIMED(oGetFileAttributesW(p), "attr", p, 0); }
static BOOL WINAPI hGetFileAttributesExW(LPCWSTR p, GET_FILEEX_INFO_LEVELS l, LPVOID x) { TIMED(oGetFileAttributesExW(p, l, x), "attrex", p, 0); }
static HANDLE WINAPI hFindFirstFileW(LPCWSTR p, LPWIN32_FIND_DATAW d) { TIMED(oFindFirstFileW(p, d), "find", p, 0); }
static HANDLE WINAPI hFindFirstFileExW(LPCWSTR p, FINDEX_INFO_LEVELS l, LPVOID d, FINDEX_SEARCH_OPS s, LPVOID x, DWORD f) { TIMED(oFindFirstFileExW(p, l, d, s, x, f), "findex", p, 0); }
static BOOL WINAPI hSetEndOfFile(HANDLE h) { TIMED(oSetEndOfFile(h), "setend", PathOf(h), 0); }

struct Hook { const char* name; void* mine; void** real; };
#define H(n) { #n, (void*)h##n, (void**)&o##n }
static Hook hooks[] = { H(CreateFileW), H(CreateFileA), H(CreateFile2), H(WriteFile), H(ReadFile), H(CloseHandle), H(FlushFileBuffers), H(DeleteFileW), H(MoveFileExW), H(CopyFileW), H(ReplaceFileW), H(GetFileAttributesW), H(GetFileAttributesExW), H(FindFirstFileW), H(FindFirstFileExW), H(SetEndOfFile) };
struct Slot { void** at; void* old; }; static Slot patched[4096]; static int patches;

static void Patch(HMODULE m)
{
    BYTE* b = (BYTE*)m; auto dos = (IMAGE_DOS_HEADER*)b; if (dos->e_magic != IMAGE_DOS_SIGNATURE) return; auto nt = (IMAGE_NT_HEADERS*)(b + dos->e_lfanew);
    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT]; if (!dir.VirtualAddress) return;
    for (auto d = (IMAGE_IMPORT_DESCRIPTOR*)(b + dir.VirtualAddress); d->Name; d++)
    {
        const char* dll = (const char*)(b + d->Name); if ((_strnicmp(dll, "kernel32", 8) && _strnicmp(dll, "api-ms-win-core", 15)) || !d->OriginalFirstThunk) continue;
        auto n = (IMAGE_THUNK_DATA*)(b + d->OriginalFirstThunk); auto t = (IMAGE_THUNK_DATA*)(b + d->FirstThunk);
        for (; n->u1.AddressOfData; n++, t++)
        {
            if (IMAGE_SNAP_BY_ORDINAL(n->u1.Ordinal)) continue; const char* f = ((IMAGE_IMPORT_BY_NAME*)(b + n->u1.AddressOfData))->Name;
            for (auto& h : hooks) if (!strcmp(f, h.name) && patches < 4096)
            {
                DWORD old; void** at = (void**)&t->u1.Function; if (*at == h.mine || !VirtualProtect(at, 8, PAGE_READWRITE, &old)) break;
                patched[patches].at = at; patched[patches++].old = *at; InterlockedExchangePointer(at, h.mine); VirtualProtect(at, 8, old, &old); break;
            }
        }
    }
}
extern "C" __declspec(dllexport) int io_begin()
{
    if (!rows)
    {
        rows = (Row*)VirtualAlloc(0, sizeof(Row) * Max, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE); if (!rows) return -1; memset(rows, 0, sizeof(Row) * Max);
        LARGE_INTEGER q; QueryPerformanceFrequency(&q); tick = 1000.0 / q.QuadPart; mainTid = GetCurrentThreadId();
        HMODULE m = GetModuleHandleA("mono-2.0-bdwgc.dll"); if (m) { walk = (Walk)GetProcAddress(m, "mono_stack_walk_no_il"); full_name = (FullName)GetProcAddress(m, "mono_method_full_name"); mfree = (Free)GetProcAddress(m, "mono_free"); if (!full_name || !mfree) walk = 0; }
        HMODULE k = GetModuleHandleA("kernel32.dll"); for (auto& h : hooks) { *h.real = (void*)GetProcAddress(k, h.name); if (!*h.real) return -2; }
        HMODULE mods[1024]; DWORD need = 0, n; wchar_t win[MAX_PATH], path[MAX_PATH]; GetWindowsDirectoryW(win, MAX_PATH); HMODULE self; GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&io_begin, &self);
        if (!EnumProcessModules(GetCurrentProcess(), mods, sizeof mods, &need)) return -3;
        n = need / sizeof(HMODULE); if (n > 1024) n = 1024;
        for (DWORD i = 0; i < n; i++)
        {   // 게임 폴더의 모듈과 C 실행 라이브러리만(Windows 자체 모듈은 그대로)
            if (mods[i] == self || !GetModuleFileNameW(mods[i], path, MAX_PATH)) continue; const wchar_t* leaf = wcsrchr(path, L'\\'); leaf = leaf ? leaf + 1 : path;
            if (_wcsnicmp(path, win, wcslen(win)) || !_wcsicmp(leaf, L"ucrtbase.dll") || !_wcsnicmp(leaf, L"msvc", 4)) Patch(mods[i]);
        }
    }
    shift = Unix() - Now(); used = 0; on = 1; return patches;
}
extern "C" __declspec(dllexport) int io_end(const wchar_t* path)
{
    on = 0; if (!rows) return -1; inside = 1; LONG n = used < Max ? used : Max; FILE* f; if (_wfopen_s(&f, path, L"wb")) { inside = 0; return -2; }
    fprintf(f, "unix_ms\tms\tmain\twhat\tbytes\tpath\tstack\n"); char p[600];
    for (LONG i = 0; i < n; i++) { Row& r = rows[i]; WideCharToMultiByte(CP_UTF8, 0, r.path, -1, p, sizeof p, 0, 0); fprintf(f, "%.3f\t%.4f\t%d\t%s\t%lld\t%s\t%s\n", r.at, r.ms, r.tid == mainTid, r.what, r.bytes, p, r.stack); }
    fclose(f); inside = 0; return used;
}
BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID) { return TRUE; }
