// 내용이 같은 재질끼리 다시 묶어 그리기 (2026-12-27)
//
// 게임은 장식·타일마다 재질 사본을 만든다. 유니티는 정렬이 끝난 그리기 목록을 앞에서부터 읽으며 "바로 앞 것과 재질 데이터의 주소가 같을 때만" 한 번에 묶어 그리므로,
// 내용이 완전히 같아도 사본이면 하나씩 그린다(무거운 구간에서 600~1,100번).
// 목록을 읽는 작업(ForwardRenderLoopJob)을 감싸서, 바로 앞 것과 내용이 같은 재질이면 그리는 동안만 앞 것의 주소를 가리키게 하고 끝나면 되돌린다.
//  - 순서: 정렬은 이미 끝났으므로 그리는 순서는 바뀌지 않는다.
//  - 값: 목록이 재질 데이터를 하나씩 붙잡고 있는 동안(참조 +1)에는 아무도 그 데이터를 고치지 못한다(쓰려면 엔진이 새로 복사한다).
//  - 스레드: 유니티는 긴 목록을 여러 작업으로 나눠 동시에 읽는다. 엔진이 "패스가 둘 이상"이라고 적어 둔 물체는 건드리지 않으므로, 고치는 칸은 목록에 한 번만 나오고 작업 하나만 읽고 쓴다.
//  - 게임의 재질 객체에는 손대지 않는다. 엔진 코드가 확인한 것과 한 바이트라도 다르면 아무것도 하지 않는다.
#include <windows.h>
#include <cstdint>
#include <cstring>
#include <intrin.h>
#include <immintrin.h>
#include "nearpage.h"

namespace
{
typedef unsigned long long u64;
typedef void(__fastcall* Job)(char*, char*);
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
    { 0x3BDED0, 0x210C, 0x9D2DAE905C0AD9AEull },  // ForwardRenderLoopJob
    { 0x3BB130, 0x400, 0xC02836B5CEFC547Eull },   // BatchRenderer::Add
    { 0x2D7B90, 0x1D0, 0xFAB0236E6A63BFCBull },   // ProcessDynamicSpriteBatchGeometryJob
    { 0x7423E0, 0xD6, 0x92ABBF145F31E814ull },    // TransformVertices
};
constexpr unsigned Many = 0x2000000, Grab = 0x4000000;  // 목록 항목의 표시: 이 물체는 패스가 둘 이상 / 화면을 읽는 패스
constexpr unsigned Lea = 0x3C0CF6, Call = 0x2D7CF1;   // StartRenderJobs 안의 lea r8,[작업] (이 작업을 부르는 곳은 여기 하나) / 스프라이트 묶음 안의 call TransformVertices
enum { PAIRS, SAME, PASS, KIND, SHEET, SHADER, LAYOUT, VALUES, EQUAL, JOBS, ITEMS, TICKS, SPRITES, RESTED, COUNT };
struct Patch { volatile LONG64* cell; LONG64 before, after; };
Job original; unsigned char* stub; Patch patch[2]; bool ready, hooked;
volatile long mode;                              // 0 그대로, 1 세기만, 3 합치기 + 쉬기(제품), 4 쉬지 않고 합치기(시험)
volatile long long total[COUNT];

struct Event { long long start, joined, end; int thread, items, first, pad; };
Event events[8192]; volatile long eventCount, tracing;   // 시험용 시간표

struct Undo { char** at; char* old; };
struct Book { Undo* a; int cap; };
thread_local Book book;

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline u64 Q(const char* p, int o) { return *reinterpret_cast<const u64*>(p + o); }
inline unsigned D(const char* p, int o) { return *reinterpret_cast<const unsigned*>(p + o); }
inline bool Mem(const char* a, const char* b, int at, u64 bytes) { return P(a, at) == P(b, at) || memcmp(P(a, at), P(b, at), static_cast<size_t>(bytes)) == 0; }

// 그림에 쓰이는 모든 내용이 같은가. EQUAL 이 아니면 처음 다른 종류를 돌려준다.
int Compare(const char* a, const char* b)
{
    if (Q(a, 0x10) != Q(b, 0x10) || Q(a, 0x30) != Q(b, 0x30) || Q(a, 0x38) != Q(b, 0x38) || Q(a, 0x38) > 0x80 || Q(a, 0x20) != Q(b, 0x20) || Q(a, 0x28) != Q(b, 0x28)) return SHADER;
    if (Q(a, 0x50) || Q(b, 0x50) || Q(a, 0x160) || Q(b, 0x160) || memcmp(a + 0x168, b + 0x168, 0x10)) return SHADER;
    if (Q(a, 0x80) != Q(b, 0x80) || Q(a, 0xA0) != Q(b, 0xA0) || Q(a, 0xC0) != Q(b, 0xC0) || memcmp(a + 0xD0, b + 0xD0, 0x158 - 0xD0) || a[0x158] != b[0x158]) return LAYOUT;
    if (((D(a, 0x178) ^ D(b, 0x178)) & 7) || (D(a, 0x178) & 4) || a[0x1A0] != b[0x1A0] || memcmp(a + 0x2C8, b + 0x2C8, 3) || Q(a, 0x2E0) || Q(b, 0x2E0)) return LAYOUT;
    const u64 more = Q(a, 0x1B0) - Q(a, 0x1A8);
    if (Q(a, 0x190) != Q(b, 0x190) || more != Q(b, 0x1B0) - Q(b, 0x1A8)) return LAYOUT;
    if (!Mem(a, b, 0x70, Q(a, 0x80) * 4) || !Mem(a, b, 0x90, Q(a, 0xA0) * 8) || !Mem(a, b, 0x180, Q(a, 0x190) * 4) || !Mem(a, b, 0x1A8, more)) return LAYOUT;
    return Mem(a, b, 0xB0, Q(a, 0xC0)) ? EQUAL : VALUES;
}

// 스프라이트만 묶는다. 엔진은 묶음의 꼭짓점을 CPU 에서 옮겨 놓고 그리는데, 스프라이트는 원래도 그렇게 묶이는 종류라 결과가 같다(다른 메시는 셰이더가 행렬을 따로 쓰는 경우가 있어 다를 수 있다).
constexpr unsigned SpriteOne = 0x2D72B0, SpriteMany = 0x2D89A0; const char* engine;
// 쉬기: 묶이는 것이 적은 장면에서는 비교하는 시간이 더 크다. 작업 16개마다 셈해 보고, 손해면 다음 작업 160개는 그대로 둔다.
constexpr long Look = 16, Rest = 160; volatile long restLeft; volatile long long windowJobs, windowJoined, windowTicks; long long perSecond;
void Weigh(long long joined, long long ticks)
{
    const long long j = _InterlockedExchangeAdd64(&windowJoined, joined) + joined, t = _InterlockedExchangeAdd64(&windowTicks, ticks) + ticks;
    if (_InterlockedIncrement64(&windowJobs) < Look) return;
    windowJobs = 0; windowJoined = 0; windowTicks = 0;
    if (j * perSecond < t * 1000000) restLeft = Rest;   // 묶은 그리기 하나가 작업 스레드에서만 1us 넘게 아낀다(실측 1.4us, 렌더 스레드는 별도로 2.6us)
}

// 묶을 때의 꼭짓점 계산. 하나씩 그릴 때는 셰이더가 y*M1 → fma(x, M0) → fma(z, M2) → +M3 로 옮기고, 묶어 그릴 때는 엔진이 CPU 에서 곱셈마다 반올림하며 옮긴다.
// 마지막 자리가 달라 몇백 픽셀이 1~7 만큼 달라졌다(HELLO 50초). 원래 혼자 그려지던 것을 묶을 때는 CPU 도 셰이더와 같은 식으로 옮긴다. 원래 묶이던 것은 엔진 계산 그대로 둔다.
// 표시: 행렬의 안 쓰는 칸(+0xC, 늘 0)에 -0.0 을 넣는다. 혼자 그려지더라도 값이 같다.
typedef u64(__fastcall* Move)(char*, const float*, char*, u64, u64, u64, unsigned, unsigned, char*);
Move moveOriginal; volatile long mathKind = 1; bool fused; constexpr unsigned Alone = 0x80000000u;
u64 __fastcall Moved(char* to, const float* m, char* src, u64 skip, u64 count, u64 channel, unsigned flags, unsigned color, char* other, const char* job)
{
    const u64 r = moveOriginal(to, m, src, skip, count, channel, flags, color, other);
    if (D(reinterpret_cast<const char*>(m), 0xC) != Alone || !mathKind) return r;
    const unsigned stride = D(job, 0x1D10), step = static_cast<unsigned>(channel >> 48) & 0xFF; const char* v = (other ? other : src) + step * skip;
    const float fx = flags & 0x200 ? -1.0f : 1.0f, fy = flags & 0x400 ? -1.0f : 1.0f;
    if (fused && mathKind == 1)
    {
        const __m128 a = _mm_mul_ps(_mm_loadu_ps(m), _mm_set1_ps(fx)), b = _mm_mul_ps(_mm_loadu_ps(m + 4), _mm_set1_ps(fy)), c = _mm_loadu_ps(m + 8), d = _mm_loadu_ps(m + 12);
        for (u64 i = 0; i < count; i++, to += stride, v += step)
        {
            const float* const p = reinterpret_cast<const float*>(v); __m128 t = _mm_mul_ps(_mm_set1_ps(p[1]), b);
            t = _mm_fmadd_ps(a, _mm_set1_ps(p[0]), t); t = _mm_fmadd_ps(c, _mm_set1_ps(p[2]), t); t = _mm_add_ps(t, d);
            _mm_storel_pi(reinterpret_cast<__m64*>(to), t); _mm_store_ss(reinterpret_cast<float*>(to + 8), _mm_movehl_ps(t, t));
        }
        return r;
    }
    for (u64 i = 0; i < count; i++, to += stride, v += step)
    {
        const float* const p = reinterpret_cast<const float*>(v); float* const o = reinterpret_cast<float*>(to);
        for (int k = 0; k < 3; k++)
        {
            const double x = p[0] * fx, y = p[1] * fy, z = p[2];
            if (mathKind == 3) { float t = static_cast<float>(y * m[4 + k] + m[12 + k]); t = static_cast<float>(x * m[k] + t); o[k] = static_cast<float>(z * m[8 + k] + t); continue; }   // (시험) 옮김을 먼저 더하는 순서
            float t = static_cast<float>(y * m[4 + k]); t = static_cast<float>(x * m[k] + t); t = static_cast<float>(z * m[8 + k] + t); o[k] = t + m[12 + k];
        }
    }
    return r;
}

bool Keep(Book& log, int& used, char** at, char* want)
{
    if (used == log.cap)
    {
        const int more = log.cap ? log.cap * 2 : 1024; Undo* a = static_cast<Undo*>(HeapAlloc(GetProcessHeap(), 0, sizeof(Undo) * more)); if (!a) return false;
        if (log.a) { memcpy(a, log.a, sizeof(Undo) * used); HeapFree(GetProcessHeap(), 0, log.a); } log.a = a; log.cap = more;
    }
    log.a[used++] = { at, *at }; *at = want; return true;
}
bool Mark(Book& log, int& used, char* node)
{
    char** const at = reinterpret_cast<char**>(node + 8); return Keep(log, used, at, reinterpret_cast<char*>(reinterpret_cast<u64>(*at) | 0x8000000000000000ull));
}

void __fastcall Wrapped(char* job, char* user)
{
    const long m = mode;
    char* const ctx = user ? P(user, 0x10) : nullptr; char* const queue = ctx ? P(ctx, 0xD88) : nullptr;
    LARGE_INTEGER t0, t1, t2; bool idle = !m || !queue;
    if (m == 3 && !idle && restLeft > 0) { _InterlockedDecrement(&restLeft); _InterlockedIncrement64(&total[RESTED]); idle = true; }
    if (idle)
    {
        if (!tracing || !queue) { original(job, user); return; }
        QueryPerformanceCounter(&t0); const int a = static_cast<int>(D(job, 0x188)), b = static_cast<int>(D(job, 0x18C)); original(job, user); QueryPerformanceCounter(&t2);
        const long k = _InterlockedIncrement(&eventCount) - 1; if (k < 8192) events[k] = { t0.QuadPart, t0.QuadPart, t2.QuadPart, static_cast<int>(GetCurrentThreadId()), b - a, a, 0 };
        return;
    }
    QueryPerformanceCounter(&t0);
    const char* const pass = P(user, 0xE8); const char* const object = P(user, 0x88); char* const nodes = P(queue, 0);
    const char* const one = engine + SpriteOne; const char* const many = engine + SpriteMany;
    const unsigned from = D(job, 0x188), to = D(job, 0x18C); long long n[COUNT] = {}; int undo = 0, joined = 0; Book& log = book;
    char* lastNode = nullptr; char* last = nullptr; char* lastOwn = nullptr; const char* lastPass = nullptr; unsigned lastSheet = 0; bool alone = false, grouped = false;   // 앞 것이 원래 그 앞 것과 안 묶이던 것인가 / 이번에 그 앞 것과 새로 묶었는가
    const auto item = [&](unsigned i) { return object + static_cast<int>(D(pass + static_cast<size_t>(i) * 32, 8)) * 0x38ll; };
    const auto leave = [&] { if (last && alone && grouped) Mark(log, undo, lastNode); last = nullptr; alone = grouped = false; };
    for (unsigned i = from; i < to; i++)
    {
        if (i + 12 < to) _mm_prefetch(item(i + 12), _MM_HINT_T0);
        if (i + 8 < to)
        {
            const char* const d = nodes + D(item(i + 8), 0xC) * 0x1B0ll; _mm_prefetch(d, _MM_HINT_T0); _mm_prefetch(d + 0x100, _MM_HINT_T0); _mm_prefetch(d + 0x140, _MM_HINT_T0); _mm_prefetch(d + 0x180, _MM_HINT_T0);
        }
        if (i + 4 < to)
        {
            const char* const o = item(i + 4); const char* const d = nodes + D(o, 0xC) * 0x1B0ll;
            if (P(d, 0x180) == one)
            {
                const char* const s = *reinterpret_cast<char* const*>(P(d, 0x170) + (*reinterpret_cast<const unsigned short*>(o + 0x1C) >> 1) * 16ll);
                _mm_prefetch(s, _MM_HINT_T0); _mm_prefetch(s + 0x40, _MM_HINT_T0); _mm_prefetch(s + 0x80, _MM_HINT_T0); _mm_prefetch(s + 0x180, _MM_HINT_T0);
            }
        }
        const char* const e = pass + static_cast<size_t>(i) * 32; const char* const o = item(i); char* const node = nodes + D(o, 0xC) * 0x1B0ll;
        const bool sprite = P(node, 0x180) == one && P(node, 0x188) == many && (D(node, 0x198) & 1) && D(node, 0xC) == 0 && !(D(e, 0xC) & (Many | Grab));
        if (!sprite) { leave(); continue; }
        n[SPRITES]++; const int slot = *reinterpret_cast<const unsigned short*>(o + 0x1C) >> 1;
        char** const at = reinterpret_cast<char**>(P(node, 0x170) + slot * 16ll); char* const s = *at;
        const char* const sheet = D(node, 0x128) & 1 ? P(node, 0x120) + slot * 16ll : node + 0x120; const unsigned h = D(sheet, 8) >> 1;
        char* use = s; bool own = false, join = false;   // own: 원래도 앞 것과 묶이던 것, join: 이번에 새로 묶는 것
        if (last)
        {
            n[PAIRS]++; int r;
            if (P(e, 0) != lastPass) r = PASS;
            else if (D(node, 0x198) != D(lastNode, 0x198) || D(node, 0x19C) != D(lastNode, 0x19C)) r = KIND;
            else if (h != lastSheet) r = SHEET;
            else if (s == lastOwn) { r = SAME; own = true; }
            else r = s == last ? static_cast<int>(EQUAL) : Compare(last, s);
            n[r]++; join = r == EQUAL;
            if (m >= 2)
            {
                if (alone && !own && (grouped || join)) Mark(log, undo, lastNode);   // 앞 것은 원래 혼자 그려졌는데 이번에 묶였다
                if ((join || own) && s != last) { if (Keep(log, undo, at, last)) { use = last; joined++; } else join = own = false; }
            }
        }
        alone = !own; grouped = join; last = use; lastOwn = s; lastNode = node; lastPass = P(e, 0); lastSheet = h;
    }
    leave();
    QueryPerformanceCounter(&t1); n[JOBS] = 1; n[ITEMS] = to > from ? to - from : 0; n[TICKS] = t1.QuadPart - t0.QuadPart;
    if (m == 3) Weigh(joined, n[TICKS]);
    for (int i = 0; i < COUNT; i++) if (n[i]) _InterlockedExchangeAdd64(&total[i], n[i]);
    original(job, user);
    while (undo > 0) { undo--; *log.a[undo].at = log.a[undo].old; }
    if (tracing)
    {
        QueryPerformanceCounter(&t2); const long k = _InterlockedIncrement(&eventCount) - 1;
        if (k < 8192) events[k] = { t0.QuadPart, t1.QuadPart, t2.QuadPart, static_cast<int>(GetCurrentThreadId()), static_cast<int>(to - from), static_cast<int>(from), 0 };
    }
}

int Room(uint64_t at)
{
    if (!stub) stub = NearPage(at);
    if (!stub) return -5;
    memset(stub, 0xCC, 4096); const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; memcpy(stub, jump, 6); const Job w = Wrapped; memcpy(stub + 6, &w, 8);
    // 열 번째 인자 자리(부르는 쪽 틀의 안 쓰는 칸)에 작업 주소(r14)를 넣고 넘어간다
    const unsigned char pass[5] = { 0x4C, 0x89, 0x74, 0x24, 0x50 }; memcpy(stub + 32, pass, 5); memcpy(stub + 37, jump, 6); const void* const t = reinterpret_cast<const void*>(&Moved); memcpy(stub + 43, &t, 8);
    DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -6;
    FlushInstructionCache(GetCurrentProcess(), stub, 4096); return 0;
}
}

// 명령 끝 4바이트(상대 주소)를 한 번에 바꿔 쓸 준비. at 은 그 4바이트의 자리
static int Aim(Patch& p, unsigned char* at, const unsigned char* to)
{
    const long long gap = to - (at + 4); if (gap > INT32_MAX || gap < INT32_MIN) return -7;
    const auto spot = reinterpret_cast<uintptr_t>(at); if ((spot & 7) > 4) return -4;
    unsigned char word[8]; memcpy(word, reinterpret_cast<void*>(spot & ~static_cast<uintptr_t>(7)), 8); memcpy(&p.before, word, 8);
    const int d = static_cast<int>(gap); memcpy(word + (spot & 7), &d, 4); memcpy(&p.after, word, 8); p.cell = reinterpret_cast<volatile LONG64*>(spot & ~static_cast<uintptr_t>(7)); return 0;
}
static bool Swap(const Patch& p, bool on)
{
    DWORD old; void* const at = const_cast<LONG64*>(p.cell); if (!VirtualProtect(at, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = on ? p.before : p.after, want = on ? p.after : p.before; const bool ok = InterlockedCompareExchange64(p.cell, want, have) == have;
    VirtualProtect(at, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), at, 8); return ok;
}

// 0 = 켤 수 있음(고리를 걸었거나 이미 걸려 있음), 음수 = 안 함
extern "C" int __stdcall sf_join_hook(char* module, int on)
{
    if (!on) { mode = 0; if (!hooked) return 0; hooked = false; const bool a = Swap(patch[0], false), b = Swap(patch[1], false); return a && b ? 0 : -9; }
    if (hooked) return 0;
    if (!ready)
    {
        for (const Code& c : CODE)
        {
            u64 h = 0xCBF29CE484222325ull; const unsigned char* p = reinterpret_cast<unsigned char*>(module) + c.rva;
            for (unsigned k = 0; k < c.size; k++) h = (h ^ p[k]) * 0x100000001B3ull;
            if (h != c.hash) return -1 - static_cast<int>(&c - CODE);
        }
        unsigned char* const at = reinterpret_cast<unsigned char*>(module) + Lea; int rel; memcpy(&rel, at + 3, 4);
        if (at[0] != 0x4C || at[1] != 0x8D || at[2] != 0x05 || at + 7 + rel != reinterpret_cast<unsigned char*>(module) + CODE[0].rva) return -11;
        original = reinterpret_cast<Job>(module + CODE[0].rva); moveOriginal = reinterpret_cast<Move>(module + CODE[3].rva); engine = module; LARGE_INTEGER f; QueryPerformanceFrequency(&f); perSecond = f.QuadPart;
        int id[4]; __cpuid(id, 1); fused = (id[2] >> 12 & 1) && (id[2] >> 27 & 1) && (_xgetbv(0) & 6) == 6;
        int c = Room(reinterpret_cast<uint64_t>(at)); if (!c) c = Aim(patch[0], at + 3, stub); if (!c) c = Aim(patch[1], reinterpret_cast<unsigned char*>(module) + Call + 1, stub + 32);
        if (c) return c;
        ready = true;
    }
    if (!Swap(patch[1], true)) return -9;
    if (!Swap(patch[0], true)) { Swap(patch[1], false); return -10; }
    hooked = true; return 0;
}
extern "C" void __stdcall sf_join_math(int kind) { mathKind = kind; }   // 시험: 0 엔진 계산, 1 FMA(제품), 2 배정밀도로 흉내, 3 옮김 먼저
extern "C" void __stdcall sf_join_mode(int m) { restLeft = 0; windowJobs = 0; windowJoined = 0; windowTicks = 0; mode = m; }
extern "C" void __stdcall sf_join_status(long long* out, int clear) { for (int i = 0; i < COUNT; i++) out[i] = clear ? _InterlockedExchange64(&total[i], 0) : total[i]; }
extern "C" int __stdcall sf_join_trace(int on, long long* out, int max)
{
    if (on) { eventCount = 0; tracing = 1; return 0; }
    tracing = 0; int n = eventCount < 8192 ? eventCount : 8192; if (n > max) n = max;
    for (int i = 0; i < n; i++) { const Event& e = events[i]; long long* o = out + i * 6; o[0] = e.start; o[1] = e.joined; o[2] = e.end; o[3] = e.thread; o[4] = e.items; o[5] = e.first; }
    return n;
}
