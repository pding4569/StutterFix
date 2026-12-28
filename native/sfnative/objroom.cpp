// 엔진의 "살아 있는 물체" 표를 곡 중에 다시 만들지 않게 (2026-12-28)
//
// 유니티는 모든 물체(게임 오브젝트, 컴포넌트, 재질, 텍스처...)를 번호 -> 주소 해시표 하나에 적는다. 물체를 새로 만들 때마다 빈칸이 줄고(지운 칸은 빈칸으로 안 돌아온다),
// 빈칸이 다하면 그 자리에서 표 전체를 새로 만든다. 장식이 많은 맵은 이 표가 수십 MB 라 한 번에 수십 ms 다: DD 편집기 재생 13.9초 26ms(장식 하나의 재질을 만들다가 걸림).
// 맵을 연 뒤와 재생 준비 때 빈칸이 모자라면 엔진의 같은 함수(resize)를 같은 잠금 안에서 미리 부른다. 표의 내용은 같고 자리만 넓어진다.
#include <windows.h>
#include <cstdint>
#include "codeledger.h"

namespace {
enum { TABLE = 0x2272910, RESIZE = 0x2FBD50, LOCK = 0x2F9DF0, UNLOCK = 0x2FA040 };
struct Print { unsigned at, size; unsigned long long hash; };
const Print prints[] = { { 0x2FBD50, 0x183, 0xA6D97C15DB44C549ull }, { 0x2FBF50, 0x103, 0xA79A01236861F1D9ull }, { 0x2F9DF0, 0x1D0, 0x498E86D2F902C1C0ull }, { 0x2FA040, 0x9B, 0x5E337F9550E26A1Cull } };
struct Table { void* cells; unsigned mask, count, room; };   // mask = (칸 수 - 1) * 8, room = 다시 만들기까지 남은 새 칸
int known = 1;   // 1 아직, 0 맞음, 음수 안 씀
inline unsigned Limit(unsigned cells) { return cells * 2 / 3; }
}

// 렌더러의 관리 객체 배열에서 게임오브젝트의 층을 한 번에 읽는다: [관리+0x10] = 렌더러, [렌더러+0x20] = 게임오브젝트, [+0x40] = 층 (EngineRead.MoreOk 가 바이트로 확인)
// 하나에 캐시에 없는 줄 셋이라 앞의 것을 미리 읽는다. 모르는 것(null)은 -1.
extern "C" int __stdcall sf_object_layers(char* const* objects, int n, int* layers)
{
    constexpr int A = 24; int bad = 0;
    for (int i = 0; i < n + 2 * A; i++)
    {
        if (i < n && objects[i] != nullptr) _mm_prefetch(objects[i] + 0x10, _MM_HINT_T0);
        const int j = i - A; if (j >= 0 && j < n && objects[j] != nullptr) { char* c = *reinterpret_cast<char**>(objects[j] + 0x10); if (c != nullptr) _mm_prefetch(c + 0x20, _MM_HINT_T0); }
    }
    for (int i = 0; i < n + A; i++)
    {
        if (i < n && objects[i] != nullptr) { char* c = *reinterpret_cast<char**>(objects[i] + 0x10); if (c != nullptr) _mm_prefetch(*reinterpret_cast<char**>(c + 0x20) + 0x40, _MM_HINT_T0); }
        const int j = i - A; if (j < 0 || j >= n) continue;
        char* c = objects[j] != nullptr ? *reinterpret_cast<char**>(objects[j] + 0x10) : nullptr; char* g = c != nullptr ? *reinterpret_cast<char**>(c + 0x20) : nullptr;
        if (g == nullptr) { layers[j] = -1; bad++; } else layers[j] = *reinterpret_cast<int*>(g + 0x40);
    }
    return bad;
}

// want: 적어도 이만큼은 비어 있게(0 = 보기만). out: 칸 수, 쓰는 수, 빈칸(전), 빈칸(후), 걸린 us
extern "C" int __stdcall sf_object_room(char* base, int want, long long* out)
{
    if (known > 0)
    {
        known = 0; for (int i = 0; i < static_cast<int>(sizeof prints / sizeof prints[0]); i++) if (CodeHash(base + prints[i].at, prints[i].size) != prints[i].hash) { known = -2 - i; break; }
        if (known == 0 && base + 0x2FBF5F + *reinterpret_cast<int*>(base + 0x2FBF5B) != base + TABLE) known = -10;
    }
    if (known < 0) return known;
    Table* const t = *reinterpret_cast<Table**>(base + TABLE); if (t == nullptr) return -20;
    const unsigned cells = (t->mask >> 3) + 1; if ((cells & (cells - 1)) != 0 || cells > (1u << 26) || t->count > cells) return -21;
    out[0] = cells; out[1] = t->count; out[2] = out[3] = t->room; out[4] = 0;
    if (want <= 0 || t->room >= static_cast<unsigned>(want) || cells < 1024) return 0;
    LARGE_INTEGER a, b, f; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&a);
    unsigned next = cells; while (Limit(next) < t->count + static_cast<unsigned>(want) && next < (1u << 25)) next *= 2;
    reinterpret_cast<void(__fastcall*)()>(base + LOCK)();
    reinterpret_cast<void(__fastcall*)(Table*, unsigned)>(base + RESIZE)(t, (next - 1) * 8);
    reinterpret_cast<void(__fastcall*)()>(base + UNLOCK)();
    QueryPerformanceCounter(&b); out[0] = (t->mask >> 3) + 1; out[1] = t->count; out[3] = t->room; out[4] = (b.QuadPart - a.QuadPart) * 1000000 / f.QuadPart;
    return 1;
}
