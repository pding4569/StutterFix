// 엔진이 C# 함수를 부를 때마다 드는 준비를 한 번만 (2026-12-27, Unity 6000.3.25f1 의 mono-2.0-bdwgc)
//
// 엔진은 Update, LateUpdate, 카메라 콜백, 화면 필터까지 C# 함수를 모두 mono_runtime_invoke 로 부른다. 그 안에서 매번
//   함수 -> 부르는 껍데기를 해시표에서 찾고(잠금 명령 4개), 클래스가 초기화됐는지 보고, 0x2A8 바이트 스택을 쓰는 큰 함수를 지난다.
// 프로파일(편집기 재생, 12맵): 이 준비에만 가벼운 구간 프레임당 평균 42us(프레임의 3.6%), 무거운 구간 55us. 맵 내용과 상관없이 늘 든다.
// 답은 함수마다 하나로 정해지고 다시 바뀌지 않는다: 껍데기와 코드 주소는 처음 부를 때 만들어 표에 넣은 뒤 그대로고(동적 함수만 지워질 수 있다),
// 클래스 초기화는 한 번 되면 끝이다. 그래서 처음에는 원래 함수로 부르고, mono 의 표에서 그 답을 읽어 우리 표에 적는다. 다음부터는 껍데기를 바로 부른다.
// 델리게이트(플레이어 루프에 건 C# 콜백, 프레임당 40개쯤)는 한 가지가 더 있다. 엔진이 부르면 매번 "처음 부르는 델리게이트" 길(mono_delegate_trampoline)로 들어가 부를 주소를 다시 푼다.
// 그 길은 끝에서 푼 주소를 델리게이트의 invoke_impl 에 적고 그리로 뛴다. C# 끼리 부를 때는 늘 그 자리를 바로 쓴다. 우리도 그렇게 한다(처음 부를 때는 그 자리에 원래 길의 주소가 들어 있다).
// 원래 길로 보내는 것: 동적 함수, 감싸는 함수, 문자열 생성자, 인자를 복사해야 하는 함수(dyn call), 정적이 아닌데 객체가 없는 호출, 예외 자리를 안 준 호출, 프로파일러가 켜진 때.
//
// 끼우는 법: UnityPlayer 는 이 함수를 전역 포인터 하나로 부른다. 그 8바이트만 바꾼다. mono 와 엔진의 코드는 고치지 않는다. 코드 지문이 하나라도 다르면 쓰지 않는다.
#include <windows.h>
#include <cstdint>
#include <cstring>

typedef unsigned long long u64;
namespace {
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
{ 0x1C89F0, 0x259, 0x5C4F1DD03BC421ACull },   // mono_runtime_invoke
{ 0x1C88D0, 0x11D, 0xCE8F08AB6FC1FF88ull },   // do_runtime_invoke
{ 0x2862C0, 0x9E0, 0x669275096F7C3FCFull },   // mono_jit_runtime_invoke
{ 0x8A240, 0x168, 0x1ECF693346A982D2ull },    // mono_conc_hashtable_lookup
{ 0x1C3500, 0x95, 0x5B4649113097851Dull },    // mono_runtime_class_init_full (앞)
{ 0x37FED0, 0xAA9, 0xD70AC92F76BFEA25ull },   // mono_delegate_trampoline (끝에서 invoke_impl 에 적는다)
};
const unsigned Pointer = 0x2273808;                                                                  // UnityPlayer: mono_runtime_invoke 를 담은 전역
const unsigned NoExec = 0x73FE14, Profiler = 0xA009D8, Callback = 0x742E88, Interpreter = 0xA00764, LlvmOnly = 0x73F264;   // mono 의 전역
typedef void* (__fastcall* Invoke)(void* method, void* obj, void** params, void** exc);
typedef void* (__fastcall* Shell)(void* obj, void** params, void** exc, void* code);
typedef char* (__fastcall* Lookup)(void* table, void* key);
typedef char* (__fastcall* Domain)(); typedef void* (__fastcall* ClassOf)(void*); typedef const char* (__fastcall* NameOf)(void*); typedef int (__fastcall* IsDelegate)(void*);

struct Slot { void* volatile method; Shell call; void* code; long long still; };                      // still: 1 정적(객체가 없어도 된다), 2 델리게이트의 Invoke
const int Slots = 8192, Reach = 16; alignas(64) Slot table[Slots]; int filled;
Invoke original; Lookup lookup; Domain domain; ClassOf classOf; NameOf nameOf; IsDelegate isDelegate; char* home; const u64* profiler; void* volatile* cell; DWORD owner; bool ready, on; int mode;
long long fast, slow, learned, refused, checked, wrong, ahead; const int Impl = 0x18;   // MonoDelegate.invoke_impl

inline unsigned At(void* m) { return static_cast<unsigned>((reinterpret_cast<u64>(m) >> 3) * 0x9E3779B97F4A7C15ull >> 51); }
char* P(const char* p, int at) { return *reinterpret_cast<char* const*>(p + at); }
char* Find(void* method) { char* const d = domain(); if (d == nullptr || d != home) return nullptr; return lookup(P(P(d, 0x1D8), 0x48), method); }   // domain -> jit 정보 -> runtime_invoke_hash
// 그대로 바로 불러도 되는 상태인가
bool Plain(const char* info) { const char* const vt = P(info, 0x18); return P(info, 0x20) == nullptr && *reinterpret_cast<const int*>(info + 0x3C) == 0 && P(info, 0x10) && P(info, 8) && vt && vt[0x2D] != 0; }

__declspec(noinline) void Learn(void* method)
{
    if (GetCurrentThreadId() != owner || filled > Slots / 2) return; char* const info = Find(method); if (info == nullptr) return;
    const unsigned bits = *reinterpret_cast<const unsigned*>(static_cast<char*>(method) + 0x20); const bool plain = (bits & 0x2FC) == 0 && Plain(info);   // 감싸는 함수 0x7C, 문자열 생성자 0x80, 동적 0x200
    if (!plain && P(info, 0x20) == nullptr && (bits & 0x2FC) == 0) return;                             // 아직 클래스 초기화 전 같은 것: 다음에 다시 본다
    unsigned i = At(method); for (int k = 0; k < Reach; k++, i = (i + 1) & (Slots - 1))
    {
        Slot& s = table[i]; if (s.method == method) return; if (s.method != nullptr) continue;
        s.call = plain ? reinterpret_cast<Shell>(P(info, 0x10)) : nullptr; s.code = P(info, 8); s.still = (*static_cast<unsigned char*>(method) & 0x10) ? 1 : isDelegate(classOf(method)) && strcmp(nameOf(method), "Invoke") == 0 ? 2 : 0;
        MemoryBarrier(); s.method = method; filled++; (plain ? learned : refused)++; return;
    }
}
__declspec(noinline) void* Slow(void* method, void* obj, void** params, void** exc, bool learn)
{
    slow++; void* const r = original(method, obj, params, exc); if (learn && on && exc != nullptr) Learn(method); return r;
}
__declspec(noinline) void Check(void* method, const Slot& s)
{
    checked++; char* const info = Find(method); if (info == nullptr) { if (GetCurrentThreadId() == owner) wrong++; return; }
    if (!Plain(info) || P(info, 0x10) != reinterpret_cast<char*>(s.call) || P(info, 8) != static_cast<char*>(s.code) + (mode == 3 ? 1 : 0) || ((*static_cast<unsigned char*>(method) & 0x10) != 0) != (s.still == 1)) wrong++;
}
void* __fastcall Quick(void* method, void* obj, void** params, void** exc)
{
    unsigned i = At(method); if (exc == nullptr || *profiler != 0) return Slow(method, obj, params, exc, false);
    for (int k = 0; k < Reach; k++, i = (i + 1) & (Slots - 1))
    {
        const Slot& s = table[i]; void* const m = s.method;
        if (m == method)
        {
            if (s.call == nullptr || (obj == nullptr && s.still == 0)) return Slow(method, obj, params, exc, false);
            if (mode >= 2) Check(method, s);
            fast++; *exc = nullptr; if (s.still != 2) return s.call(obj, params, exc, s.code);
            void* const at = P(static_cast<const char*>(obj), Impl); ahead++; if (mode < 2) return s.call(obj, params, exc, at ? at : s.code);
            void* const r = s.call(obj, params, exc, s.code); if (at != s.code) { checked++; if (P(static_cast<const char*>(obj), Impl) != static_cast<char*>(at) + (mode == 3 ? 1 : 0)) wrong++; } return r;   // 대조: 원래 길이 다시 푼 주소가 적혀 있던 것과 같은가
        }
        if (m == nullptr) break;
    }
    return Slow(method, obj, params, exc, true);
}
}

// 그 함수를 적어 둔 칸과 그 기계어 주소(walkahead.cpp)
const char* QuickSlot(void* method, const char** code)
{
    unsigned i = At(method); for (int k = 0; k < Reach; k++, i = (i + 1) & (Slots - 1)) { const Slot& s = table[i]; if (s.method == method) { *code = static_cast<const char*>(s.code); return reinterpret_cast<const char*>(&s); } if (s.method == nullptr) break; } return nullptr;
}

// how: 0 끔, 1 켬, 2 켬 + 부를 때마다 mono 의 표와 대조, 3 일부러 틀리게 대조. 돌려주는 값 0 = 됨, 음수 = 안 함. 메인 스레드에서만 부른다
extern "C" int __stdcall sf_quick_invoke(char* module, int how)
{
    if (how == 0) { mode = 0; if (!on) return 0; on = false; return InterlockedCompareExchangePointer(cell, reinterpret_cast<void*>(original), reinterpret_cast<void*>(&Quick)) == reinterpret_cast<void*>(&Quick) ? 0 : -9; }
    if (!ready)
    {
        char* const mono = reinterpret_cast<char*>(GetModuleHandleW(L"mono-2.0-bdwgc.dll")); if (mono == nullptr || module == nullptr) return -1;
        const IMAGE_NT_HEADERS* const nt = reinterpret_cast<IMAGE_NT_HEADERS*>(mono + reinterpret_cast<IMAGE_DOS_HEADER*>(mono)->e_lfanew); if (nt->OptionalHeader.SizeOfImage < 0xA00A00) return -2;
        for (const Code& c : CODE)
        {
            u64 h = 0xCBF29CE484222325ull; const unsigned char* const p = reinterpret_cast<unsigned char*>(mono) + c.rva; for (unsigned k = 0; k < c.size; k++) h = (h ^ p[k]) * 0x100000001B3ull;
            if (h != c.hash) return -10 - static_cast<int>(&c - CODE);
        }
        original = reinterpret_cast<Invoke>(mono + CODE[0].rva); lookup = reinterpret_cast<Lookup>(mono + CODE[3].rva); domain = reinterpret_cast<Domain>(GetProcAddress(reinterpret_cast<HMODULE>(mono), "mono_domain_get"));
        cell = reinterpret_cast<void* volatile*>(module + Pointer); profiler = reinterpret_cast<const u64*>(mono + Profiler);
        const HMODULE lib = reinterpret_cast<HMODULE>(mono); classOf = reinterpret_cast<ClassOf>(GetProcAddress(lib, "mono_method_get_class")); nameOf = reinterpret_cast<NameOf>(GetProcAddress(lib, "mono_method_get_name")); isDelegate = reinterpret_cast<IsDelegate>(GetProcAddress(lib, "mono_class_is_delegate"));
        if (classOf == nullptr || nameOf == nullptr || isDelegate == nullptr || domain == nullptr || (home = domain()) == nullptr || *reinterpret_cast<int*>(mono + NoExec) || *reinterpret_cast<int*>(mono + Interpreter) || *reinterpret_cast<int*>(mono + LlvmOnly)) return -3;
        if (*reinterpret_cast<char**>(mono + Callback) != mono + CODE[2].rva) return -4;
        owner = GetCurrentThreadId(); ready = true;
    }
    if (!on) { on = true; if (InterlockedCompareExchangePointer(cell, reinterpret_cast<void*>(&Quick), reinterpret_cast<void*>(original)) != reinterpret_cast<void*>(original)) { on = false; return -5; } }   // 다른 것이 이미 바꿔 놓았으면 물러난다
    mode = how; return 0;
}
extern "C" void __stdcall sf_quick_invoke_status(long long* out, int clear)
{
    const long long v[7] = { fast, slow, learned, refused, checked, wrong, ahead }; memcpy(out, v, sizeof v); if (clear) fast = slow = checked = wrong = ahead = 0;
}
