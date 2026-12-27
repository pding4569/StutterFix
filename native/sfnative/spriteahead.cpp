// 움직인 렌더러(스프라이트·메시·마스크)의 화면 상자 다시 구하기: 필요한 메모리를 16개씩 미리 부른다 (2026-12-27, Unity 6000.3.25f1)
//
// 엔진은 프레임마다 움직인 렌더러의 행렬과 월드 상자를 다시 구한다(RendererUpdateManager::UpdateAll -> 렌더러 종류마다 일 하나, 여러 코어).
// DD 281초에서 메인 스레드가 여기서 프레임당 0.36ms 를 쓴다. 하나마다 계층 -> 물체 -> 부품 목록 -> 렌더러 -> 상자 자리를 차례로 따라가는데, 장식이 수천 개라 단계마다 캐시에 없어 기다린다.
// 계산은 엔진의 원래 함수가 그대로 한다. 우리는 목록을 16개씩 나눠 넘기고, 넘기기 전에 그 16개가 읽을 곳을 단계별로 한꺼번에 부른다. 원래 함수는 목록을 차례로 돌 뿐이고
// 받은 값(상자 배열, 프레임 번호)을 바꾸지 않으므로 나눠 불러도 결과가 같다(메시는 차례대로 덧붙이는 목록이 하나 있는데, 나눠도 차례가 같다).
// 하나에 드는 시간(번갈아 6번): DD 380 -> 234ns, scam 325 -> 185ns, Windflower 250~306 -> 180~205ns. 메시 scam 374 -> 266ns, 마스크 PLUM 251 -> 226ns.
//
// 끼우는 법: 엔진은 이 함수를 렌더러 종류 등록표의 함수 자리(줄마다 0x48, +0x38)로 부른다. 그 값만 바꾼다. 엔진 코드는 고치지 않는다. 코드 지문이 다른 종류는 걸지 않는다.
#include <windows.h>
#include <xmmintrin.h>
#include <cstdint>
#include <cstdlib>
#include <cstring>

typedef unsigned long long u64;
namespace {
struct Code { unsigned rva, size; u64 hash; };
const int KINDS = 3; const Code CODE[KINDS] = {
{ 0x4D6AF0, 0x3D3, 0x6993D6ACA6AE8C43ull },    // SpriteRendererTransformChangedJob
{ 0x4CF460, 0x470, 0x3AACAC72D9D5AE5Full },    // MeshRenderer::DispatchUpdate
{ 0x11453C0, 0x39E, 0x4D52A827AE538624ull },   // SpriteMaskRendererTransformChangedJob
};
const unsigned Manager = 0x2272AB0, TypeFirst = 0x2158C20, TypeCount = 0x2158C24, Rows = 20, RowSize = 0x48;

struct Item { char* hierarchy; unsigned index, pad; u64 mask; };          // 엔진이 넘기는 "움직인 것" 하나
struct User { char* boxes; int frame; };
typedef void (__fastcall* Job)(User*, const Item*, unsigned);
Job original[KINDS]; struct Place { void** at; int kind; }; Place places[2 * Rows]; int count; const unsigned *typeFirst, *typeCount; bool on, timing, twice, broken; volatile LONG64 total[3 + 2 * KINDS];   // 부른 수, 종류마다 렌더러 수·걸린 시간(재기를 켰을 때), 견준 수, 다른 수

inline void Get(const void* p) { _mm_prefetch(static_cast<const char*>(p), _MM_HINT_T0); }
inline char* At(const char* p) { return *reinterpret_cast<char* const*>(p); }

void Fetch(const User* u, const Item* v, unsigned n)
{
    char *pose[16], *object[16], *parts[16], *part[16];   // 변환 -> 물체 -> 부품 목록 -> 렌더러
    for (unsigned i = 0; i < n; i++) { Get(v[i].hierarchy); Get(v[i].hierarchy + 0x40); }
    for (unsigned i = 0; i < n; i++)
    {
        const char* const h = v[i].hierarchy; const u64 k = v[i].index; const char* const local = At(h + 0x18) + k * 48;
        Get(At(h + 0x30) + k * 8); Get(local); Get(local + 47); Get(At(h + 0x20) + k * 4); Get(At(h + 0x68) + k);
    }
    for (unsigned i = 0; i < n; i++) { pose[i] = At(At(v[i].hierarchy + 0x30) + static_cast<u64>(v[i].index) * 8); Get(pose[i] + 0x20); }
    for (unsigned i = 0; i < n; i++) { object[i] = At(pose[i] + 0x20); Get(object[i] + 0x20); Get(object[i] + 0x30); }
    for (unsigned i = 0; i < n; i++) { parts[i] = At(object[i] + 0x20); Get(parts[i]); }
    const unsigned first = *typeFirst, kinds = *typeCount;
    for (unsigned i = 0; i < n; i++)
    {
        part[i] = nullptr; const char* const end = parts[i] + (*reinterpret_cast<const u64*>(object[i] + 0x30) << 4);
        for (const char* p = parts[i]; p != end; p += 16) if (*reinterpret_cast<const unsigned*>(p) - first < kinds) { part[i] = At(p + 8); break; }
        if (part[i]) { Get(part[i] + 0x30); Get(part[i] + 0x70); Get(part[i] + 0xB0); Get(part[i] + 0xF0); Get(part[i] + 0x118); Get(part[i] + 0x198); Get(part[i] + 0x1AC); }
    }
    for (unsigned i = 0; i < n; i++) if (part[i]) { const int slot = *reinterpret_cast<const int*>(part[i] + 0x198); if (slot != -1) { const char* const b = u->boxes + static_cast<long long>(slot) * 24; Get(b); Get(b + 23); } }
}
// 시험: 같은 처음 상태에서 한 번에 넘긴 것과 16개씩 넘긴 것을 견준다. 렌더러의 행렬·상자·표시(0x30~0xE7, 0x1AC)와 상자 배열을 모두 본다
struct State { char body[0xB8]; int frame; char box[24]; };
char* PartOf(const Item& v) { char* const o = At(At(At(v.hierarchy + 0x30) + static_cast<u64>(v.index) * 8) + 0x20); const char* p = At(o + 0x20); const char* const end = p + (*reinterpret_cast<const u64*>(o + 0x30) << 4); for (; p != end; p += 16) if (*reinterpret_cast<const unsigned*>(p) - *typeFirst < *typeCount) return At(p + 8); return nullptr; }
void Keep(const User* u, char* r, State& s, bool put)
{
    const int slot = *reinterpret_cast<const int*>(r + 0x198); char* const box = slot == -1 ? nullptr : u->boxes + static_cast<long long>(slot) * 24;
    if (put) { memcpy(r + 0x30, s.body, sizeof(s.body)); memcpy(r + 0x1AC, &s.frame, 4); if (box) memcpy(box, s.box, 24); }
    else { memcpy(s.body, r + 0x30, sizeof(s.body)); memcpy(&s.frame, r + 0x1AC, 4); memset(s.box, 0, 24); if (box) memcpy(s.box, box, 24); }
}
void Twice(Job job, User* u, const Item* v, unsigned n)
{
    State* const s = static_cast<State*>(malloc(sizeof(State) * 3 * n)); if (!s) { job(u, v, n); return; } long long bad = 0; memset(s, 0, sizeof(State) * 3 * n);
    for (unsigned i = 0; i < n; i++) if (char* const r = PartOf(v[i])) Keep(u, r, s[i], false);
    job(u, v, n); for (unsigned i = 0; i < n; i++) if (char* const r = PartOf(v[i])) Keep(u, r, s[n + i], false);
    for (unsigned i = n; i-- > 0;) if (char* const r = PartOf(v[i])) Keep(u, r, s[i], true);
    for (unsigned i = broken ? 16 : 0; i < n; i += 16) { const unsigned k = n - i < 16 ? n - i : 16; if (on) Fetch(u, v + i, k); job(u, v + i, k); }
    for (unsigned i = 0; i < n; i++) if (char* const r = PartOf(v[i])) { Keep(u, r, s[2 * n + i], false); if (memcmp(&s[n + i], &s[2 * n + i], sizeof(State))) bad++; }
    InterlockedAdd64(&total[1 + 2 * KINDS], n); InterlockedAdd64(&total[2 + 2 * KINDS], bad); free(s);
}
template<int K> void __fastcall Ahead(User* u, const Item* v, unsigned n)
{
    LARGE_INTEGER a = {}, b; if (timing) QueryPerformanceCounter(&a);
    if (twice && K != 1) Twice(original[K], u, v, n); else if (!on) original[K](u, v, n); else for (unsigned i = 0; i < n; i += 16) { const unsigned k = n - i < 16 ? n - i : 16; Fetch(u, v + i, k); original[K](u, v + i, k); }
    InterlockedAdd64(&total[0], 1); InterlockedAdd64(&total[1 + 2 * K], n); if (timing) { QueryPerformanceCounter(&b); InterlockedAdd64(&total[2 + 2 * K], b.QuadPart - a.QuadPart); }
}
void* const OURS[KINDS] = { reinterpret_cast<void*>(&Ahead<0>), reinterpret_cast<void*>(&Ahead<1>), reinterpret_cast<void*>(&Ahead<2>) };
}

// how: 0 원래 함수로 되돌림, 1 켬, 2 거쳐 가지만 미리 부르지 않음(시험), +4 시간 재기(시험), +8 두 번 계산해 견주기(시험, 메시는 덧붙이는 목록이 있어 뺌), +16 견주기를 일부러 틀리게. 돌려주는 값: 바꾼 자리 수, 음수면 안 걸었음. 메인 스레드에서만 부른다(이 일은 메인 스레드가 끝까지 기다린다)
extern "C" int __stdcall sf_sprite_ahead(char* module, int how)
{
    const int mode = how & 3; timing = (how & 4) != 0; twice = (how & 8) != 0; broken = (how & 16) != 0; on = mode == 1;
    if (mode == 0) { for (int i = 0; i < count; i++) if (*places[i].at == OURS[places[i].kind]) *places[i].at = reinterpret_cast<void*>(original[places[i].kind]); count = 0; return 0; }
    if (count) return count;
    char* const m = At(module + Manager); if (!m) return -8; typeFirst = reinterpret_cast<unsigned*>(module + TypeFirst); typeCount = reinterpret_cast<unsigned*>(module + TypeCount);
    for (int kind = 0; kind < KINDS; kind++)
    {
        const Code& c = CODE[kind]; u64 h = 0xCBF29CE484222325ull; const unsigned char* const p = reinterpret_cast<unsigned char*>(module) + c.rva;
        for (unsigned k = 0; k < c.size; k++) h = (h ^ p[k]) * 0x100000001B3ull;
        if (h != c.hash) continue; original[kind] = reinterpret_cast<Job>(module + c.rva);
        for (unsigned r = 0; r < Rows; r++) for (unsigned at = 0x38; at <= 0x40; at += 8)
        {
            void** const q = reinterpret_cast<void**>(m + r * RowSize + at); if (*q == reinterpret_cast<void*>(original[kind])) { places[count++] = { q, kind }; *q = OURS[kind]; }
        }
    }
    return count ? count : -9;
}
extern "C" void __stdcall sf_sprite_ahead_status(long long* out, int clear) { for (int i = 0; i < 3 + 2 * KINDS; i++) out[i] = clear ? InterlockedExchange64(&total[i], 0) : total[i]; }
