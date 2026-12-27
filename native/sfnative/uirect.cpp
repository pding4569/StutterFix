// UI 요소의 위치·크기를 읽을 때마다 아래 요소를 모두 훑던 것 줄이기 (2026-12-27, Unity 6000.3.25f1)
//
// RectTransform 의 값(rect, anchoredPosition, sizeDelta ...)을 읽거나 쓸 때마다 엔진은 먼저 "누가 Transform 을 직접 움직였는가"를 본다
// (UI::RectTransform::UpdateAnchorPositionIfTransformChanged). 그 요소부터 아래 요소 전부의 표시를 하나씩 보고 지운다. 바뀐 것이 없어도 그렇다.
// 캔버스 뿌리 하나에 여섯 번, 캔버스 10개, 한 프레임에 두 번이라 가벼운 구간에서도 프레임당 약 19us 였다(12개 맵 평균, 편집기 재생).
//
// 엔진은 계층마다 "아래에 바뀐 것이 있을 수 있는 시스템" 표시를 합쳐 둔다(계층+0x40). 엔진의 정리 작업(GetAndClearTransformsJob)도 이 표시가 없으면 그 계층을 보지 않고,
// 계층을 처음부터 끝까지 지웠을 때 이 표시를 끈다. 여기서도 똑같이 한다.
//  1. 표시가 꺼져 있으면 아래에 바뀐 것이 없다. 훑지 않는다.
//  2. 켜져 있고 훑을 양이 계층의 1/4 이상이면 표시 배열을 한 번에 본다(연속된 메모리). 하나도 없으면 합친 표시를 끄고 끝낸다. 있으면 원래 함수를 그대로 부른다.
// 원래 함수가 끝에서 부르는 "바뀜 줄 세우기"는 그대로 부른다. 두 함수의 코드가 기억한 지문과 다르면 걸지 않는다.
// 바꾸는 법: 16바이트로 맞춰진 함수 첫머리 8바이트를 한 번에 바꾼다(앞 5바이트가 jmp).
#include <windows.h>
#include <malloc.h>
#include <cstdint>
#include <cstring>
#include <emmintrin.h>
#include "nearpage.h"
#include "codeledger.h"

typedef unsigned long long u64;
namespace {
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
{ 0x66E580, 0x207, 0x5C954C9BC9054D86ull },   // UI::RectTransform::UpdateAnchorPositionIfTransformChanged
{ 0x674BD0, 0x9C, 0x554E4069C390D5F9ull },    // TransformChangeDispatch::QueueTransformChangeIfHasChanged
};
const unsigned Nesting = 0x2273238, System = 0x21702F8, Dispatch = 0x2273230;
typedef void (__fastcall* Check)(char*, unsigned char);
typedef void (__fastcall* Queue)(char*, char*);

char* P(const char* p, int at) { return *reinterpret_cast<char* const*>(p + at); }
int I(const char* p, int at) { return *reinterpret_cast<const int*>(p + at); }
u64& Q(char* p, int at) { return *reinterpret_cast<u64*>(p + at); }

const int* nesting; const int* systemIndex; char* const* dispatch; Check original; Queue queue;
unsigned char* stub; volatile LONG64* cell; LONG64 before, after; bool ready, hooked; int mode;
enum { CALLS, QUIET, SWEPT, PASSED, NODES, WRONG, CHECKED, COUNT }; long long total[COUNT];

// 표시 배열 전체에서 이 시스템의 표시가 하나라도 있는가
bool Any(const u64* mark, int n, u64 bit)
{
    const __m128i want = _mm_set1_epi64x(static_cast<long long>(bit)); int i = 0;
    for (; i + 16 <= n; i += 16)
    {
        const __m128i* p = reinterpret_cast<const __m128i*>(mark + i); __m128i a = _mm_loadu_si128(p);
        for (int k = 1; k < 8; k++) a = _mm_or_si128(a, _mm_loadu_si128(p + k));
        if (_mm_movemask_epi8(_mm_cmpeq_epi8(_mm_and_si128(a, want), _mm_setzero_si128())) != 0xFFFF) return true;
    }
    for (; i < n; i++) if (mark[i] & bit) return true;
    return false;
}

void __fastcall Quick(char* t, unsigned char notify)
{
    char* h; if (*nesting > 1 || (h = P(t, 0x28)) == nullptr) return;                  // 원래 함수도 바로 돌아온다
    if (mode == 0 || Q(h, 0)) { original(t, notify); return; }                         // 돌고 있는 작업이 있으면 원래대로 기다린다
    const u64 bit = 1ull << (*systemIndex & 63); total[CALLS]++;
    if (!(Q(h, 0x40) & bit))
    {
        total[QUIET]++;
        if (mode == 2) { total[CHECKED]++; if (Any(reinterpret_cast<u64*>(P(h, 0x48)), I(h, 0x10), bit)) total[WRONG]++; }
        queue(*dispatch, h); return;
    }
    // 원래 함수가 훑기 시작하는 자리: 표시가 있는 조상을 따라 올라간 곳
    const int* const parent = reinterpret_cast<const int*>(P(h, 0x20)); u64* const mark = reinterpret_cast<u64*>(P(h, 0x48)); int at = I(t, 0x30);
    while (parent[at] >= 0 && (mark[parent[at]] & bit)) at = parent[at];
    const int below = reinterpret_cast<const int*>(P(h, 0x28))[at], all = I(h, 0x10);
    if (below * 4LL >= all && !Any(mark, all, bit)) { total[SWEPT]++; Q(h, 0x40) &= ~bit; queue(*dispatch, h); return; }
    total[PASSED]++; total[NODES] += below; original(t, notify);
}
bool Swap(bool on)
{
    DWORD old; void* const at = const_cast<LONG64*>(cell); if (!VirtualProtect(at, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = on ? before : after, want = on ? after : before; const bool ok = InterlockedCompareExchange64(cell, want, have) == have;
    VirtualProtect(at, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), at, 8); return ok;
}
}

// how: 0 끔(함수를 원래대로), 1 켬, 2 켬 + 대조. 돌려주는 값 0 = 됨, 음수 = 안 함. 메인 스레드에서만 부른다
extern "C" int __stdcall sf_rect_mode(char* module, int how)
{
    if (how == 0) { mode = 0; if (!hooked) return 0; hooked = false; return Swap(false) ? 0 : -9; }
    if (!ready)
    {
        for (const Code& c : CODE)
        {
            const u64 h = CodeHash(module + c.rva, c.size);
            if (h != c.hash) return -1 - static_cast<int>(&c - CODE);
        }
        unsigned char* const at = reinterpret_cast<unsigned char*>(module) + CODE[0].rva; if (reinterpret_cast<uintptr_t>(at) & 7) return -4; if (CodeTaken(at, 8)) return -10;
        nesting = reinterpret_cast<const int*>(module + Nesting); systemIndex = reinterpret_cast<const int*>(module + System); dispatch = reinterpret_cast<char* const*>(module + Dispatch); queue = reinterpret_cast<Queue>(module + CODE[1].rva);
        if (*systemIndex < 0 || *systemIndex > 63 || *dispatch == nullptr) return -5;
        if (!stub) stub = NearPage(reinterpret_cast<uint64_t>(at)); if (!stub) return -6;
        // 0: 우리 함수로. 32: 원래 함수의 첫 두 명령(mov rax,rsp / push r12)을 하고 그 뒤로
        memset(stub, 0xCC, 4096); const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const Check q = Quick; const unsigned char* const rest = at + 5;
        memcpy(stub, jump, 6); memcpy(stub + 6, &q, 8); memcpy(stub + 32, at, 5); memcpy(stub + 37, jump, 6); memcpy(stub + 43, &rest, 8);
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -7; FlushInstructionCache(GetCurrentProcess(), stub, 4096);
        original = reinterpret_cast<Check>(stub + 32); const long long gap = stub - (at + 5); if (gap > INT32_MAX || gap < INT32_MIN) return -8;
        unsigned char word[8]; memcpy(word, at, 8); memcpy(&before, word, 8); word[0] = 0xE9; const int d = static_cast<int>(gap); memcpy(word + 1, &d, 4); memcpy(&after, word, 8);
        cell = reinterpret_cast<volatile LONG64*>(at); CodeNote(at, &before, &after, 8); ready = true;
    }
    if (!hooked) { if (!Swap(true)) return -9; hooked = true; } mode = how; return 0;
}
extern "C" void __stdcall sf_rect_status(long long* out, int clear) { for (int i = 0; i < COUNT; i++) { out[i] = total[i]; if (clear) total[i] = 0; } }

// ---------- 글자 (TextMeshProUGUI.InternalUpdate) ----------
// 켜진 글자마다 매 프레임 세계 크기(lossyScale.y)를 구해 지난 값과 견준다(43개, 13us). 그 값은 자기부터 뿌리까지의 회전·크기만으로 정해진다.
// 지난번에 원래 함수를 부른 뒤의 회전·크기, 글자의 지난 크기 값, 첫 글자가 모두 그대로면 원래 함수도 아무 일을 하지 않는다. 하나라도 다르면 원래 함수를 부른다.
namespace {
const int Deep = 12; struct Text { char* obj; char* array; u64 first; unsigned scale; int depth; float v[Deep][8]; }; Text* texts; int textCap;
enum { TEXT_CACHED, TEXT_RECT, TEXT_CHANGED, TEXT_LEGACY, TEXT_ENV, TEXT_SCALE, TEXT_ARRAY };
bool ahead = true; inline void Get(const void* p) { _mm_prefetch(static_cast<const char*>(p), _MM_HINT_T0); }
// 뿌리까지 훑으며 적거나(write) 견준다. 못 읽으면 false
bool Walk(Text& r, char* rect, bool write)
{
    char* const h = P(rect, 0x28); if (h == nullptr || Q(h, 0)) return false;
    const float* const trs = reinterpret_cast<const float*>(P(h, 0x18)); const int* const parent = reinterpret_cast<const int*>(P(h, 0x20)); int n = 0;
    for (int at = I(rect, 0x30); at >= 0; at = parent[at], n++)
    {
        if (n >= Deep || (!write && n >= r.depth)) return false; const float* const f = trs + at * 12LL + 4;
        if (write) memcpy(r.v[n], f, 32); else if (memcmp(r.v[n], f, 28)) return false;
    }
    if (write) r.depth = n; return n == r.depth;
}
}
// 부를 글자의 번호를 out 에 적고 그 수를 돌려준다. list: TextMeshProUGUI 객체 주소의 배열
extern "C" int __stdcall sf_text_look(char* const* list, int n, long long kind, const int* off, int* out)
{
    if (n > textCap) { const int cap = n + 64; Text* const t = static_cast<Text*>(_aligned_malloc(sizeof(Text) * cap, 64)); if (!t) return -1; memset(static_cast<void*>(t), 0, sizeof(Text) * cap); if (texts) { memcpy(static_cast<void*>(t), texts, sizeof(Text) * textCap); _aligned_free(texts); } texts = t; textCap = cap; }
    // 글자마다 객체 -> 문자 배열·RectTransform -> 계층을 차례로 따라가며 기다리지 않도록 단계별로 한꺼번에 부른다. 견주는 일은 아래에서 그대로 한다
    if (ahead) for (int from = 0; from < n; from += 16)
    {
        const int k = n - from < 16 ? n - from : 16; char* const* const l = list + from; char* r[16]; const Text* const t = texts + from;
        for (int i = 0; i < k; i++) { Get(&t[i]); Get(t[i].v[1]); Get(t[i].v[3]); if (l[i]) for (int f = TEXT_RECT; f <= TEXT_ARRAY; f++) Get(l[i] + off[f]); }
        for (int i = 0; i < k; i++) { r[i] = l[i] ? P(l[i], off[TEXT_RECT]) : nullptr; if (r[i]) Get(r[i] + off[TEXT_CACHED]); if (l[i]) if (const char* const a = P(l[i], off[TEXT_ARRAY])) Get(a + 0x20); }
        for (int i = 0; i < k; i++) { r[i] = r[i] ? P(r[i], off[TEXT_CACHED]) : nullptr; if (r[i]) Get(r[i] + 0x28); }
        for (int i = 0; i < k; i++) if (r[i]) { const char* const h = P(r[i], 0x28); if (!h) { r[i] = nullptr; continue; } Get(h); }
        for (int i = 0; i < k; i++) if (r[i]) { const char* const h = P(r[i], 0x28); const long long at = I(r[i], 0x30); Get(P(h, 0x20) + at * 4); Get(P(h, 0x18) + at * 48 + 16); Get(P(h, 0x18) + at * 48 + 43); }
    }
    int left = 0;
    for (int i = 0; i < n; i++)
    {
        char* const o = list[i]; Text& r = texts[i]; bool same = o != nullptr && r.obj == o && !o[off[TEXT_CHANGED]] && !o[off[TEXT_LEGACY]] && !o[off[TEXT_ENV]] && *reinterpret_cast<unsigned*>(o + off[TEXT_SCALE]) == r.scale;
        if (same) { char* const a = P(o, off[TEXT_ARRAY]); same = a == r.array && a != nullptr && *reinterpret_cast<u64*>(a + 0x20) == r.first; }
        if (same) { char* const w = P(o, off[TEXT_RECT]); char* const rect = w ? P(w, off[TEXT_CACHED]) : nullptr; same = rect != nullptr && Walk(r, rect, false); }
        if (!same) out[left++] = i;
    }
    (void)kind; return left;
}
// 원래 함수를 부른 뒤: 지금 상태를 적는다
extern "C" void __stdcall sf_text_note(char* o, int i, long long kind, const int* off)
{
    if (i < 0 || i >= textCap) return; Text& r = texts[i]; r.obj = nullptr; if (o == nullptr || *reinterpret_cast<long long*>(o) != kind || o[off[TEXT_CHANGED]] || o[off[TEXT_LEGACY]] || o[off[TEXT_ENV]]) return;
    char* const a = P(o, off[TEXT_ARRAY]); char* const w = P(o, off[TEXT_RECT]); char* const rect = w ? P(w, off[TEXT_CACHED]) : nullptr;
    if (a == nullptr || *reinterpret_cast<long long*>(a + 0x18) <= 0 || rect == nullptr || !Walk(r, rect, true)) return;
    r.array = a; r.first = *reinterpret_cast<u64*>(a + 0x20); r.scale = *reinterpret_cast<unsigned*>(o + off[TEXT_SCALE]); r.obj = o;
}
extern "C" void __stdcall sf_text_clear() { if (texts) memset(static_cast<void*>(texts), 0, sizeof(Text) * textCap); }
extern "C" void __stdcall sf_text_ahead(int on) { ahead = on != 0; }
