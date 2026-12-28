// 다음에 불릴 스크립트의 데이터를 미리 읽기 (2026-12-28)
//
// 엔진은 매 프레임 Update/LateUpdate 가 있는 스크립트를 목록 순서대로 하나씩 부른다. 하나를 부를 때마다 스크립트의 엔진 쪽 데이터(목록 고리, 종류, 부를 함수 표),
// 게임 오브젝트, C# 객체, 함수의 기계어를 처음 만지는데, 이것들은 메모리 여기저기에 흩어져 있어 대부분 캐시에 없다.
// 88개 구간 조사(편집기 재생): 본문을 뺀 "부르기"만 가벼운 구간 31us, 무거운 구간 40us 이고 그 시간의 절반 이상이 이 메모리 읽기를 기다리는 명령 몇 개에 몰려 있었다.
// 부르는 순서는 프레임마다 거의 같다. 스크립트마다 "그다음에 불린 것"을 적어 두고, 하나를 부를 때 두 번째 뒤 것의 데이터를 미리 읽기 시킨다. 읽기는 지금 본문이 도는 동안 끝난다.
//
// 하는 일은 미리 읽기(prefetch)와 우리 메모리에 적는 것뿐이라 결과가 달라질 수 없다. 틀린 주소를 미리 읽어도 아무 일이 없다(예외도 없다).
// 주소를 배울 때만 진짜로 읽는데, 그때는 엔진이 바로 그 스크립트를 부르는 중이라 모두 살아 있는 값이다. 메인 스레드에서만 부른다.
#include <windows.h>
#include <cstdint>
#include <cstring>
#include <xmmintrin.h>

const char* QuickSlot(void* method, const char** code);   // quickinvoke.cpp: 그 함수를 적어 둔 칸(없으면 null)
int walkOn;                                               // 0 끔, 1 두 번째 뒤, 2 바로 다음, 3 세 번째 뒤

namespace {
typedef unsigned long long u64;
enum { MANAGED = 0x18, OBJECT = 0x20, NODE_UPDATE = 0x70, NODE_LATE = 0x88, CACHE = 0xE0, HOLD = 0xE8, METHODS = 0xF8, STARTED = 0x125, ACTIVE = 0x47, KIND = 0x38 };
enum { Lines = 20, Count = 2048, Reach = 16 };
struct alignas(64) Rec { char* who; Rec* next; const void* hold; int which, uses, n, spare; const char* line[Lines - 1]; };
Rec table[Count]; Rec *expect, *last; int filled, resets; long long calls, hits, learned;
typedef unsigned(__cdecl* SizeOf)(void*); SizeOf sizeOf;

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline unsigned At(const char* t, int which) { return static_cast<unsigned>(((reinterpret_cast<u64>(t) >> 4) + which * 0x5bd1e995ull) * 0x9E3779B97F4A7C15ull >> 53); }
void Put(Rec& r, const char* p)
{
    if (p == nullptr) return; const char* const a = reinterpret_cast<const char*>(reinterpret_cast<u64>(p) & ~63ull);
    for (int i = 0; i < r.n; i++) if (r.line[i] == a) return; if (r.n < Lines - 1) r.line[r.n++] = a;
}
__declspec(noinline) void Fill(Rec& r)
{
    char* const t = r.who; r.n = 0; r.hold = P(t, HOLD); learned++; const int node = r.which ? NODE_LATE : NODE_UPDATE;
    Put(r, t); Put(r, t + node); Put(r, t + node + 0x17); Put(r, t + HOLD); Put(r, t + METHODS); Put(r, t + STARTED); Put(r, t + OBJECT); Put(r, P(t, HOLD)); if (P(t, CACHE)) Put(r, P(t, CACHE) + KIND); if (P(t, OBJECT)) Put(r, P(t, OBJECT) + ACTIVE);
    const char* const m = P(t, METHODS); if (m) { Put(r, m + r.which * 8); const char* code = nullptr; void* const f = P(m, r.which * 8); const char* const slot = f ? QuickSlot(f, &code) : nullptr; Put(r, slot); if (code) { Put(r, code); Put(r, code + 64); } }
    const u64 cell = *reinterpret_cast<u64*>(t + MANAGED); if (cell == 0 || (cell & 1)) return; const char* const c = reinterpret_cast<const char*>(cell); Put(r, c); char* const o = P(c, 0); if (o == nullptr) return;
    if (!sizeOf) { const HMODULE mono = GetModuleHandleW(L"mono-2.0-bdwgc.dll"); sizeOf = mono ? reinterpret_cast<SizeOf>(GetProcAddress(mono, "mono_object_get_size")) : nullptr; }
    const unsigned size = sizeOf ? sizeOf(o) : 64; for (unsigned k = 0; k < size && k < 320; k += 64) Put(r, o + k); if (size <= 320) Put(r, o + size - 1);
}
__declspec(noinline) Rec* Find(char* t, int which)
{
    unsigned i = At(t, which); for (int k = 0; k < Reach; k++, i = (i + 1) & (Count - 1)) { Rec& r = table[i]; if (r.who == t && r.which == which) return &r; if (r.who) continue;
        if (filled >= Count / 2) break; filled++; r.who = t; r.which = which; r.uses = 0; Fill(r); return &r; }
    if (resets < 8) { resets++; filled = 0; expect = last = nullptr; memset(table, 0, sizeof table); } return nullptr;   // 맵이 바뀌며 쌓인 것: 비우고 다시. 그래도 넘치면 새로 배우지 않는다
}
inline void Hint(const Rec& r) { const int n = r.n; for (int i = 0; i < n; i++) _mm_prefetch(r.line[i], _MM_HINT_T0); }
inline void HintRec(const Rec* r) { const char* const p = reinterpret_cast<const char*>(r); _mm_prefetch(p, _MM_HINT_T0); _mm_prefetch(p + 64, _MM_HINT_T0); _mm_prefetch(p + 128, _MM_HINT_T0); }
}

// 엔진이 스크립트 t 의 Update(which 0) / LateUpdate(1) 를 부르기 시작할 때
void Walk(char* t, int which)
{
    calls++; Rec* r = expect; const bool right = r != nullptr && r->who == t && r->which == which; if (right) hits++; else { r = Find(t, which); if (r == nullptr) { last = nullptr; expect = nullptr; return; } }
    if (r->hold != P(t, HOLD) || r->uses == 8) Fill(*r); if (r->uses < 9) r->uses++;                                     // 여덟 번 뒤 한 번 더: 그때는 함수가 컴파일되어 있다
    if (last != nullptr && last->next != r) last->next = r; last = r; Rec* const a = r->next; expect = a; if (a == nullptr) return;
    if (!right || walkOn == 2) Hint(*a); Rec* const b = a->next; if (b == nullptr) return; if (walkOn != 2 && (walkOn != 3 || !right)) Hint(*b);
    Rec* const c = b->next; if (c == nullptr) return; if (walkOn == 3) { Hint(*c); if (c->next) HintRec(c->next); } else HintRec(c);
}
void WalkClear() { expect = last = nullptr; filled = resets = 0; memset(table, 0, sizeof table); }

extern "C" void __stdcall sf_walk_ahead(int how) { if (how == walkOn) return; walkOn = 0; WalkClear(); walkOn = how; }
extern "C" void __stdcall sf_walk_status(long long* out, int clear) { const long long v[6] = { calls, hits, learned, filled, resets, walkOn }; memcpy(out, v, sizeof v); if (clear) calls = hits = learned = 0; }
