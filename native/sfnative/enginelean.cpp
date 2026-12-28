// 엔진이 매 프레임 되풀이하는 일 여덟 가지를 싸게 (2026-12-27, Unity 6000.3.25f1)
//
// 1. MonoBehaviour::IsStateMachineBehaviour: "이 스크립트가 애니메이터용인가". 답은 스크립트 종류마다 정해진 바이트 하나다. 엔진은 그 바이트를 읽으려고
//    약한 참조를 잠깐 붙잡았다 놓는다(잠금 명령 5개). Update 를 부를 때, 카메라가 메시지를 돌릴 때(카메라에 붙은 필터 수백 개 모두), 화면 필터를 부를 때마다 한다.
//    가벼운 구간 프레임당 평균 19us, 무거운 구간 27us. 이 정보는 메인 스레드에서만 없어지므로 메인 스레드에서는 붙잡지 않고 바로 읽는다. 다른 스레드는 원래 함수로 간다.
// 2. InputAxis::Update: 게임(Rewired)이 등록해 둔 조이스틱 축 수백 개를 매 프레임 다시 계산한다(프레임당 11us). 조이스틱 값이 모두 0이면 축의 결과도 0이다.
//    조이스틱 값이 모두 0이고 그 축이 원래 계산으로 이미 0이 된 뒤에는 건너뛴다. 값이 하나라도 0이 아니면 그 프레임부터 전부 원래대로 계산한다. 키·마우스 축은 늘 원래대로.
//
// 3. ShaderPropertySheet::FindPropertyIndex: 재질 값 표에서 이름 번호 찾기. 이진 탐색인데 걸음마다 어느 쪽으로 갈지 CPU 가 못 맞혀 그때마다 십수 클럭을 버린다(가벼운 구간 12us, 무거운 구간 21us, 그 밖에
//    렌더 스레드·작업 스레드에서도). 갈림길 없이 찾는다. 답은 같다.
// 4. IsInstanceValid: "이 C# 객체의 엔진 쪽 짝이 살아 있나". 객체의 칸 하나를 보는 데 GC 용 쓰기 함수를 거쳐 스택에 옮긴다. 바로 본다.
// 5. UI::Canvas::UpdateCanvasRectTransform: 화면에 붙은 캔버스마다 한 프레임에 두 번 앵커·크기·위치·배율을 화면 크기에 맞춰 다시 쓴다(가벼운 구간 16us, 무거운 구간 19us). 값이 이미 맞으면 아무것도 바뀌지 않는다.
//    지난번에 불렀을 때 아무것도 바뀌지 않았고 그때 읽은 값이 모두 그대로면 건너뛴다. 끝에 하던 "바뀜 줄 세우기"는 그대로 부른다.
//
// 6. TransformChangeDispatch::PrepareScheduling: 움직인 물체 묶음의 목록을 돌며 나눠 할 일을 적는다. 묶음마다 기다릴 작업 번호(대개 모두 같거나 0)를 해시 집합에 넣어 본다(묶음 하나 약 25ns, DD 50us).
//    번호가 바로 앞과 같으면 볼 필요가 없다. 적는 내용과 순서는 같다.
// 7. SetHierarchyFencesAndClear...: 같은 목록을 다시 돌며 묶음마다 머리에 작업 번호를 적고 목록에서 뺀다. 묶음이 메모리에 흩어져 있어 하나마다 기다린다(DD 33us). 하는 일은 그대로 두고 곧 쓸 머리를 미리 부른다.
//
// 8. ShaderVariantAnalytics: 그릴 때마다 "이 셰이더 프로그램이 불렸다"를 통계에 적는다. 횟수 +1 과, 프로그램마다 "안 쓴 변형 수"의 가장 작은 값(이진 나무에서 찾기). 나무 찾기가 가벼운 구간 7us, 무거운 구간 11us.
//    같은 프로그램에 그보다 작거나 같은 값이 이미 적혀 있으면 엔진도 아무것도 바꾸지 않으므로 그때만 건너뛴다. 통계에 남는 값은 원래와 똑같다.
//
// 끼우는 법: 2는 부르는 자리를, 8은 그 객체의 함수표를 우리 사본으로, 나머지는 함수 첫 명령을 8바이트 한 번에 바꾼다. 엔진 코드 지문이 다르면 쓰지 않는다.
#include <windows.h>
#include <intrin.h>
#include <cstdint>
#include <cstring>
#include "nearpage.h"
#include "codeledger.h"
extern int walkOn; void Walk(char* t, int which);   // walkahead.cpp

typedef unsigned long long u64;
namespace {
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {
{ 0x778E60, 0xB9, 0xD171C24570409628ull },   // MonoBehaviour::IsStateMachineBehaviour
{ 0x561F30, 0x20B, 0xEF758BD0F1A83C8Cull },  // InputManager::ProcessInput
{ 0x55E1D0, 0x550, 0xCA2AE86C8588D1A6ull },  // InputAxis::Update
{ 0x557F0, 0x93, 0xAB0F3A2AA6231775ull },    // ShaderPropertySheet::FindPropertyIndex
{ 0x7793C0, 0x4A, 0x959E0DB9F73FA23Full },   // IsInstanceValid
{ 0xE44A10, 0x630, 0x635752D3B5770543ull },  // UI::Canvas::UpdateCanvasRectTransform
{ 0xE38B20, 0x7B, 0x8BE3C754434377CEull },   // UI::CanvasManager::GetDisplaySize
{ 0x3E04E0, 0x479, 0x6A59856A43FA3CDEull },  // SetGlobalMatrixLossy
{ 0x5A790, 0x186, 0x813761B95A4A88B8ull },   // SetLocalTR
{ 0x5A540, 0x24F, 0xBDBA70B67281FAFBull },   // SetLocalS
{ 0xE477F0, 0x28C, 0x66FA4E493A900C7Full },  // UI::Canvas::UpdateDistanceToCamera
{ 0x674BD0, 0x9C, 0x554E4069C390D5F9ull },   // TransformChangeDispatch::QueueTransformChangeIfHasChanged
{ 0x6752C0, 0x572, 0x081C4C9F12BDE964ull },  // TransformChangeDispatch::PrepareScheduling
{ 0x675960, 0xE5, 0x1F107BE4BAA15167ull },   // TransformChangeDispatch::SetHierarchyFencesAndClearConservativeCombinedSystemChanged
{ 0x679C80, 0x3F, 0x5A2BFB8A82B622DCull },   // 나눌 일 목록 크기 정하기
{ 0x56A6C0, 0x80, 0x0913AF4A1B0293F3ull },   // ScheduleMultiDependencyJob
{ 0x1135E0, 0x19, 0x5679D0547CE57B2Full },   // 큰 묶음 목록 늘리기
};
const unsigned CallAt = 0x562113, Manager = 0x2203A48;
enum { SCRIPT_CACHE = 0xE0, SCRIPT_HOLD = 0xE8, HOLD_USES = 8, CACHE_KIND = 0x38 };                                      // MonoBehaviour 의 약한 참조(대상, 세는 칸)
enum { AXES = 0x20, AXES_COUNT = 0x30, STICKS = 0xC0, STICKS_COUNT = 0xD0, STICK_SIZE = 0x20, STICK_VALUES = 0x10, AXIS_SIZE = 0xB8, AXIS_KIND = 0x94, AXIS_VALUE = 0x98, AXIS_RAW = 0x9C, KIND_STICK = 2 };
typedef unsigned char(__fastcall* Kind)(char*); typedef void(__fastcall* Axis)(char*); typedef int(__fastcall* Find)(const char*, int, int); typedef void(__fastcall* Rect)(char*, unsigned char); typedef float*(__fastcall* Size)(char*, float*, int); typedef void(__fastcall* Queue)(char*, char*);

struct Patch { volatile LONG64* cell; LONG64 before, after; bool on; }; const int Items = 7, Stats = 7; Patch patch[Items + 2]; unsigned char* stub; Kind kind, valid; Axis axis; Find find; Rect rect; Size size; Queue queue; char* const* manager; char* const* canvases; char* const* dispatch; const unsigned* rectType; const int* uiSystem; DWORD owner; bool ready; int mode[Items + 1];
enum { KIND_CALLS, KIND_CHECKED, KIND_WRONG, AXIS_CALLS, AXIS_SKIPPED, AXIS_CHECKED, AXIS_WRONG, FIND_CHECKED, FIND_WRONG, VALID_CHECKED, VALID_WRONG, RECT_CALLS, RECT_SKIPPED, RECT_CHECKED, RECT_WRONG, PREP_CALLS, PREP_CHECKED, PREP_WRONG, FENCE_CALLS, FENCE_CHECKED, FENCE_WRONG, STATS_CALLS, STATS_SKIPPED, STATS_CHECKED, STATS_WRONG, COUNT }; long long total[COUNT];
const int Most = 2048; unsigned char rest[Most]; char* first; u64 axes; int at; bool quiet;

char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
int& I(char* p, int o) { return *reinterpret_cast<int*>(p + o); }

void* fromUpdate;   // CallUpdateMethod 안에서 부른 자리의 다음 주소
inline unsigned char Read(const char* t)
{
    const char* const hold = P(t, SCRIPT_HOLD); if (hold == nullptr || *reinterpret_cast<const volatile int*>(hold + HOLD_USES) == 0) return 0;
    const char* const cache = P(t, SCRIPT_CACHE); return cache ? static_cast<unsigned char>(cache[CACHE_KIND]) : static_cast<unsigned char>(0);
}
__declspec(noinline) unsigned char KindCheck(char* t)
{
    const unsigned char a = Read(t), b = kind(t); total[KIND_CHECKED]++; if (a != (mode[0] == 3 ? b ^ 1 : b)) total[KIND_WRONG]++; return b;
}
unsigned char __fastcall QuickKind(char* t, int which)   // which: CallUpdateMethod 이 부를 때만 뜻이 있다(0 Update, 1 LateUpdate)
{
    if (__readgsdword(0x48) != owner) return kind(t); total[KIND_CALLS]++; if (walkOn && _ReturnAddress() == fromUpdate) Walk(t, which & 1); if (mode[0] >= 2) return KindCheck(t); return Read(t);
}

// 모든 조이스틱의 모든 축 값이 0인가(비트까지)
bool Quiet(const char* m)
{
    const char* const s = P(m, STICKS); const u64 n = *reinterpret_cast<const u64*>(m + STICKS_COUNT); if (n > 64) return false; int any = 0;
    for (u64 i = 0; i < n; i++) { const char* const e = s + i * STICK_SIZE; const int* const v = reinterpret_cast<const int*>(P(e, 0)); const u64 c = *reinterpret_cast<const u64*>(e + STICK_VALUES); if (c > 256) return false; for (u64 k = 0; k < c; k++) any |= v[k]; }
    return any == 0;
}
void __fastcall QuickAxis(char* a)
{
    char* const m = *manager; const u64 n = *reinterpret_cast<u64*>(m + AXES_COUNT);
    if (a == P(m, AXES)) { at = 0; quiet = Quiet(m); if (!quiet || a != first || n != axes) { memset(rest, 0, sizeof rest); first = a; axes = n; } } else at++;
    total[AXIS_CALLS]++; const bool known = at < Most && first != nullptr && a == first + static_cast<long long>(at) * AXIS_SIZE && n == axes;
    if (known && quiet && rest[at])
    {
        if (mode[1] < 2) { total[AXIS_SKIPPED]++; return; }
        const int v = I(a, AXIS_VALUE), r = I(a, AXIS_RAW); axis(a); total[AXIS_CHECKED]++; if (I(a, AXIS_VALUE) != v || I(a, AXIS_RAW) != r || mode[1] == 3) total[AXIS_WRONG]++; return;
    }
    axis(a); if (known && quiet) rest[at] = I(a, AXIS_KIND) == KIND_STICK && I(a, AXIS_VALUE) == 0 && I(a, AXIS_RAW) == 0;
}
// 엔진은 링크 때 최적화로 만들어져, 부르는 쪽이 "이 함수는 xmm1~4 와 rdx 를 안 건드린다"고 믿는 자리가 있다(FindPropertyIndex 를 부르는 484곳 가운데 여러 곳, abicheck.py). 그래서 원래 함수가 바꾸는 레지스터만 쓰는 기계어로 넣는다.
//  FindCode(rcx 표, edx 이름, r8d 형식): 이름 = 표+0x10 의 정렬된 정수, 형식의 자리 [표+0x70+형식*8, +0x78+형식*8). 남은 개수가 1이 될 때까지 절반 앞의 이름이 작으면 앞으로(cmovl). 마지막 하나가 같으면 자리, 아니면 -1
const unsigned char FindCode[] = { 0x4D, 0x63, 0xC0, 0x48, 0x8B, 0x41, 0x10, 0x4E, 0x8B, 0x54, 0xC1, 0x70, 0x4E, 0x8B, 0x44, 0xC1, 0x78, 0x4D, 0x2B, 0xC2, 0x7E, 0x34, 0x4E, 0x8D, 0x0C, 0x90, 0x49, 0x83, 0xF8, 0x01, 0x74, 0x1A, 0x4D, 0x8B, 0xD8, 0x49, 0xD1, 0xEB, 0x4B, 0x8D, 0x0C, 0x99, 0x39, 0x51, 0xFC, 0x4C, 0x0F, 0x4C, 0xC9, 0x4D, 0x2B, 0xC3, 0x49, 0x83, 0xF8, 0x01, 0x75, 0xE6, 0x41, 0x39, 0x11, 0x75, 0x0B, 0x4C, 0x2B, 0xC8, 0x49, 0xC1, 0xE9, 0x02, 0x41, 0x8B, 0xC1, 0xC3, 0xB8, 0xFF, 0xFF, 0xFF, 0xFF, 0xC3 };
//  FindCheck: 휘발성 레지스터를 지키고 바로 뒤 8바이트에 적힌 대조 함수를 부른다
const unsigned char FindCheck[] = { 0x48, 0x81, 0xEC, 0x98, 0x00, 0x00, 0x00, 0x48, 0x89, 0x94, 0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x11, 0x44, 0x24, 0x20, 0x0F, 0x11, 0x4C, 0x24, 0x30, 0x0F, 0x11, 0x54, 0x24, 0x40, 0x0F, 0x11, 0x5C, 0x24, 0x50, 0x0F, 0x11, 0x64, 0x24, 0x60, 0x0F, 0x11, 0x6C, 0x24, 0x70, 0xFF, 0x15, 0x2E, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x94, 0x24, 0x80, 0x00, 0x00, 0x00, 0x0F, 0x10, 0x44, 0x24, 0x20, 0x0F, 0x10, 0x4C, 0x24, 0x30, 0x0F, 0x10, 0x54, 0x24, 0x40, 0x0F, 0x10, 0x5C, 0x24, 0x50, 0x0F, 0x10, 0x64, 0x24, 0x60, 0x0F, 0x10, 0x6C, 0x24, 0x70, 0x48, 0x81, 0xC4, 0x98, 0x00, 0x00, 0x00, 0xC3 };
//  ValidCode(rcx 객체): 객체가 있고 +0x10(엔진 쪽 짝) 이 0 이 아닌가
const unsigned char ValidCode[] = { 0x48, 0x85, 0xC9, 0x74, 0x09, 0x48, 0x83, 0x79, 0x10, 0x00, 0x0F, 0x95, 0xC0, 0xC3, 0x32, 0xC0, 0xC3 };
typedef int(__fastcall* FindFast)(const char*, int, int); FindFast quickFind; Kind quickValid;
int __fastcall CheckFind(const char* sheet, int name, int type)
{
    const int a = quickFind(sheet, name, type), b = find(sheet, name, type); InterlockedIncrement64(&total[FIND_CHECKED]); if (a != (mode[2] == 3 ? b + 1 : b)) InterlockedIncrement64(&total[FIND_WRONG]); return b;
}
unsigned char __fastcall CheckValid(char* o) { const unsigned char a = quickValid(o), b = valid(o); InterlockedIncrement64(&total[VALID_CHECKED]); if (a != (mode[3] == 3 ? b ^ 1 : b)) InterlockedIncrement64(&total[VALID_WRONG]); return b; }

// 화면에 붙은 뿌리 캔버스 하나가 읽는 값 전부
struct Seen { char *canvas, *go, *list, *t, *h, *nested; long long nestedCount; int at, display; unsigned scale, distance; float w, tall; unsigned rect[10], trs[12]; };
struct Memo { Seen seen; bool still; }; const int Canvases = 128; Memo memo[Canvases]; int memos, next;
bool Look(char* c, Seen& s)
{
    memset(&s, 0, sizeof s); if (I(c, 0x30) != 0 || P(c, 0x238) != nullptr || c[0x29] == 0) return false; s.canvas = c; s.go = P(c, 0x20); s.list = P(s.go, 0x20); s.t = P(s.list, 8); if (static_cast<unsigned>(I(s.list, 0)) - rectType[0] >= rectType[1]) return false;
    s.h = P(s.t, 0x28); s.at = I(s.t, 0x30); if (s.h == nullptr || P(s.h, 0) != nullptr || reinterpret_cast<const int*>(P(s.h, 0x20))[s.at] >= 0 || *reinterpret_cast<const u64*>(s.h + 0x40) >> (*uiSystem & 63) & 1) return false;   // 도는 작업, 부모 있음, 누가 Transform 을 직접 움직임: 원래대로
    s.nested = P(c, 0x2A8); s.nestedCount = *reinterpret_cast<long long*>(c + 0x2B8); s.display = c[0x25A]; s.scale = static_cast<unsigned>(I(c, 0x244)); s.distance = static_cast<unsigned>(I(c, 0x280)); float wh[2]; const float* const g = size(*canvases, wh, s.display); s.w = g[0]; s.tall = g[1];
    memcpy(s.rect, s.t + 0xC8, sizeof s.rect); memcpy(s.trs, P(s.h, 0x18) + s.at * 48LL, sizeof s.trs); return true;
}
bool AllNested(char* c, int deep) { char** const l = reinterpret_cast<char**>(P(c, 0x2A8)); const long long n = *reinterpret_cast<long long*>(c + 0x2B8); if (deep > 8) return false; for (long long i = 0; i < n; i++) if (P(l[i], 0x238) == nullptr || !AllNested(l[i], deep + 1)) return false; return true; }
void __fastcall QuickRect(char* c, unsigned char align)
{
    Seen now; if (GetCurrentThreadId() != owner || !Look(c, now)) { rect(c, align); return; } total[RECT_CALLS]++;
    int k = next < memos && memo[next].seen.canvas == c ? next : -1; if (k < 0) for (int i = 0; i < memos; i++) if (memo[i].seen.canvas == c) { k = i; break; }
    if (k >= 0) next = k + 1; const bool same = k >= 0 && memo[k].still && memcmp(&memo[k].seen, &now, sizeof now) == 0;
    if (same && mode[4] < 2) { total[RECT_SKIPPED]++; queue(*dispatch, now.h); return; }
    const u64 mask = *reinterpret_cast<u64*>(now.h + 0x40), mark = reinterpret_cast<u64*>(P(now.h, 0x48))[now.at]; rect(c, align); Seen after; const bool ok = Look(c, after), still = ok && memcmp(&now, &after, sizeof now) == 0 && mask == *reinterpret_cast<u64*>(now.h + 0x40) && mark == reinterpret_cast<u64*>(P(now.h, 0x48))[now.at];
    if (same) { total[RECT_CHECKED]++; if (!still || mode[4] == 3) total[RECT_WRONG]++; }
    if (k < 0) { if (memos == Canvases) { memos = 0; next = 0; } k = memos++; next = k + 1; } memo[k].still = still && AllNested(c, 0); if (ok) memo[k].seen = after; else { memo[k].still = false; memo[k].seen.canvas = c; }
}
bool Swap(Patch& p, bool on)
{
    DWORD old; void* const to = const_cast<LONG64*>(p.cell); if (!VirtualProtect(to, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = on ? p.before : p.after, want = on ? p.after : p.before; const bool ok = InterlockedCompareExchange64(p.cell, want, have) == have;
    VirtualProtect(to, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), to, 8); if (ok) p.on = on; return ok;
}
// at 의 명령(op 한 바이트 + 상대 주소)이 to 로 가게 하는 8바이트를 만든다
bool Aim(Patch& p, unsigned char* where, unsigned char op, const unsigned char* to)
{
    unsigned char* const word = reinterpret_cast<unsigned char*>(reinterpret_cast<uintptr_t>(where) & ~static_cast<uintptr_t>(7)); const size_t in = static_cast<size_t>(where - word); const long long gap = to - (where + 5);
    if (in > 3 || gap > INT32_MAX || gap < INT32_MIN) return false; unsigned char b[8]; memcpy(b, word, 8); memcpy(&p.before, b, 8); b[in] = op; const int d = static_cast<int>(gap); memcpy(b + in + 1, &d, 4); memcpy(&p.after, b, 8); CodeNote(word, &p.before, &p.after, 8); p.cell = reinterpret_cast<volatile LONG64*>(word); return true;
}

// 함수 첫머리 갈아 끼우기: slot 번째 칸(64바이트)에 우리 함수로 가는 길과 원래 함수로 가는 길(첫 명령 keep 바이트 + 그 뒤로)을 놓는다
void* Door(int slot, unsigned char* where, int keep, const void* ours)
{
    unsigned char* const s = stub + slot * 64; const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const unsigned char* const after = where + keep;
    memcpy(s, jump, 6); memcpy(s + 6, &ours, 8); memcpy(s + 32, where, static_cast<size_t>(keep)); memcpy(s + 32 + keep, jump, 6); memcpy(s + 38 + keep, &after, 8); return s + 32;
}

// 6·7. 움직인 물체 묶음의 목록(TransformChangeDispatch +8, 하나 40바이트, 개수 +0x18)
struct Fence { u64 id, more; }; struct Changed { char* h; u64 who; int nodes, moved; Fence wait; }; struct Block { char* h; int from, pad; }; static_assert(sizeof(Changed) == 40 && sizeof(Block) == 16, "layout");
const int Split = 0x2000, Waits = 64, H_PLACE = 0x38, ALSO = 0xAA8 / 8;
typedef void(__fastcall* Prepare)(u64* d, Fence* out, u64* blocks, u64* big, int* moved, u64 who); typedef void(__fastcall* Clear)(u64* d, const Fence* f, u64 who); typedef void(__fastcall* Resize)(u64* list, u64 n); typedef void(__fastcall* Grow)(u64* list); typedef void(__fastcall* Join)(Fence* out, const Fence* f, int n, int priority);
Prepare prepare; Clear clearFences; Resize resizeBlocks; Grow growBig; Join join; char* const* jobs;

// 끝난 작업인가(엔진과 같은 판정)
inline bool Over(u64 id)
{
    const char* const j = *jobs; const unsigned turn = static_cast<unsigned>(id >> 32), slot = static_cast<unsigned>(id); if (j == nullptr || id == 0 || turn == 0 || slot >= 0x1000) return true;
    return *reinterpret_cast<const volatile unsigned*>(P(P(j, 0x20), 8) + slot * 64ull) != turn;
}
struct Sum { int blocks, moved, waits; Fence wait[Waits]; };
bool Gather(const Changed* e, int n, u64 who, Sum& s)
{
    u64 seen[Waits], last = 0; int known = 0; s.blocks = s.moved = s.waits = 0;
    for (int i = 0; i < n; i++)
    {
        if ((e[i].who & who) == 0) continue; s.moved += e[i].moved; s.blocks += (e[i].nodes + Split - 1) / Split; const u64 id = e[i].wait.id; if (id == last) continue;
        last = id; int k = 0; while (k < known && seen[k] != id) k++; if (k < known) continue; if (known == Waits) return false; seen[known++] = id; if (!Over(id)) s.wait[s.waits++] = e[i].wait;
    }
    return true;
}
void __fastcall QuickPrepare(u64* d, Fence* out, u64* blocks, u64* big, int* moved, u64 who)
{
    const int n = static_cast<int>(d[3]); if ((d[0] & who) == 0 || d[3] == 0) { out->id = 0; *reinterpret_cast<int*>(&out->more) = 0; *moved = 0; return; }
    Sum s; const Changed* const e = reinterpret_cast<const Changed*>(d[1]); if (!Gather(e, n, who, s)) { prepare(d, out, blocks, big, moved, who); return; }
    out->id = 0; *reinterpret_cast<int*>(&out->more) = 0; *moved = s.moved; resizeBlocks(blocks, static_cast<u64>(static_cast<long long>(s.blocks))); Block* b = reinterpret_cast<Block*>(blocks[0]);
    for (int i = 0; i < n; i++)
    {
        if ((e[i].who & who) == 0) continue; const int k = (e[i].nodes + Split - 1) / Split; for (int j = 0; j < k; j++, b++) { b->h = e[i].h; b->from = j * Split; }
        if (k > 1) { const u64 m = big[2] + 1; if (m > big[3] >> 1) growBig(big); big[2] = m; reinterpret_cast<char**>(big[0])[m - 1] = e[i].h; }
    }
    if (s.waits) join(out, s.wait, s.waits, 2);
}
void __fastcall QuickClear(u64* d, const Fence* f, u64 who)
{
    const u64 left = ~(who | d[ALSO]); Changed* const e = reinterpret_cast<Changed*>(d[1]); u64 n = d[3], i = 0; const Fence now = *f;
    while (i < n)
    {
        Changed& x = e[i]; const u64 w = x.who; if ((w & who) == 0) { i++; continue; } if (i + 8 < n) { _m_prefetchw(e[i + 8].h); _m_prefetchw(e[n - 8].h); }
        char* const h = x.h; *reinterpret_cast<Fence*>(h) = now; x.wait = now; if (w & left) { x.who = w & left; i++; continue; }
        I(e[n - 1].h, H_PLACE) = static_cast<int>(i); I(h, H_PLACE) = -1; n--; d[3] = n; x = e[n];
    }
    d[0] &= left;
}
const int Many = 16384; Changed copy[Many]; Block listed[Many * 2]; alignas(64) char heads[Many][64]; char* real[Many]; u64 shadow[ALSO + 1];
__declspec(noinline) void __fastcall CheckPrepare(u64* d, Fence* out, u64* blocks, u64* big, int* moved, u64 who)
{
    total[PREP_CALLS]++; const int how = mode[5], n = static_cast<int>(d[3]); if (how < 2) { QuickPrepare(d, out, blocks, big, moved, who); return; }
    if (GetCurrentThreadId() != owner || n > Many) { prepare(d, out, blocks, big, moved, who); return; }
    const Changed* const e = reinterpret_cast<const Changed*>(d[1]); Sum s = {}; const bool some = (d[0] & who) != 0 && n > 0, ok = some && Gather(e, n, who, s) && s.blocks <= Many * 2; int k = 0, large = 0; const u64 before = big[2];
    if (ok) { for (int i = 0; i < n; i++) if (e[i].who & who) { const int m = (e[i].nodes + Split - 1) / Split; for (int j = 0; j < m; j++, k++) { listed[k].h = e[i].h; listed[k].from = j * Split; } if (m > 1) real[large++] = e[i].h; } }
    prepare(d, out, blocks, big, moved, who); if (some && !ok) return; total[PREP_CHECKED]++; if (!some) { if (*moved != 0 || out->id != 0 || how == 3) total[PREP_WRONG]++; return; }
    const Block* const b = reinterpret_cast<const Block*>(blocks[0]); bool same = *moved == s.moved + (how == 3 ? 1 : 0) && blocks[2] == static_cast<u64>(k) && k == s.blocks && big[2] - before == static_cast<u64>(large) && (s.waits != 0 || out->id == 0);
    for (int i = 0; same && i < k; i++) same = b[i].h == listed[i].h && b[i].from == listed[i].from; for (int i = 0; same && i < large; i++) same = reinterpret_cast<char**>(big[0])[before + static_cast<u64>(i)] == real[i]; if (!same) total[PREP_WRONG]++;
}
__declspec(noinline) void __fastcall CheckClear(u64* d, const Fence* f, u64 who)
{
    total[FENCE_CALLS]++; const int how = mode[6], n = static_cast<int>(d[3]); if (how < 2) { QuickClear(d, f, who); return; } if (GetCurrentThreadId() != owner || n > Many) { clearFences(d, f, who); return; }
    Changed* const e = reinterpret_cast<Changed*>(d[1]); shadow[0] = d[0]; shadow[1] = reinterpret_cast<u64>(copy); shadow[3] = d[3]; shadow[ALSO] = d[ALSO];
    for (int i = 0; i < n; i++) { real[i] = e[i].h; copy[i] = e[i]; copy[i].h = heads[i]; memcpy(heads[i], real[i], 64); }
    QuickClear(shadow, f, who); clearFences(d, f, who); total[FENCE_CHECKED]++; bool same = d[0] == shadow[0] && d[3] + (how == 3 ? 1 : 0) == shadow[3];
    for (int i = 0; same && i < static_cast<int>(d[3]); i++) { copy[i].h = real[(copy[i].h - heads[0]) / 64]; same = memcmp(&copy[i], &e[i], sizeof(Changed)) == 0; }
    for (int i = 0; same && i < n; i++) same = memcmp(heads[i], real[i], 16) == 0 && I(heads[i], H_PLACE) == I(real[i], H_PLACE); if (!same) total[FENCE_WRONG]++;
}

// 8. 셰이더 통계. 기록은 스레드마다 따로다(엔진의 스레드 변수). 나무: 기록 +0x40 머리, +0x48 개수, 마디 +0 왼쪽 +0x10 오른쪽 +0x19 끝 +0x20 번호 +0x28 값
const Code STATS_CODE[] = {
{ 0x110A7F0, 0x17, 0xD1FA983DCC23AB83ull },   // SumUpVariantsRequested
{ 0x110A880, 0x3E, 0x1CC9F9DB06C3D145ull },   // SumUpVariantsUnused
{ 0x11084E0, 0x177, 0x83E0F7F18B511902ull },  // RawEventData::SumUpVariantsUnused
{ 0x11087E0, 0x1F5, 0xF5A047FDF1DF8F5Aull },  // GetOrCreateRawEventData
};
const unsigned StatsAt = 0x2272ED0, StatsTable = 0x1F18370; const int Slots = 1024, Entries = 8;
typedef void(__fastcall* Unused)(char*, int, int, long long); typedef char*(__fastcall* Raw)(char*);
struct Note { long long key, least; }; struct Book { const char* who; char* raw; u64 size; Note note[Slots]; }; thread_local Book* book;   // 스레드마다 하나, 처음 쓸 때 만든다
Unused unused; Raw raw; const void* table[Entries + 1]; char* statsOf; volatile LONG64 statsBefore; bool statsOn;
__declspec(noinline) Book* Open(char* o)
{
    if (!book) book = static_cast<Book*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(Book))); if (book) { book->raw = raw(o); book->who = o; book->size = ~0ull; } return book;
}
inline u64& Leaves(const Book& b) { return *reinterpret_cast<u64*>(b.raw + 0x48); }
__declspec(noinline) bool Least(const char* r, long long key, long long* value) { const char* n = P(P(r, 0x40), 8); while (n[0x19] == 0) { const long long k = *reinterpret_cast<const long long*>(n + 0x20); if (k == key) { *value = *reinterpret_cast<const long long*>(n + 0x28); return true; } n = P(n, k < key ? 0x10 : 0); } return false; }
void __fastcall QuickRequested(char* o, long long n) { const Book* b = book; if (!b || b->who != o) b = Open(o); *reinterpret_cast<long long*>(b ? b->raw : raw(o)) += n; }
void __fastcall QuickUnused(char* o, int kindOf, int program, long long v)
{
    Book* const own = book && book->who == o ? book : Open(o); if (!own) { unused(o, kindOf, program, v); return; } Book& b = *own; const bool mine = __readgsdword(0x48) == owner; if (mine) total[STATS_CALLS]++;
    const unsigned c = static_cast<unsigned>(kindOf) * 100u + static_cast<unsigned>(program); const long long key = static_cast<int>(c); if (Leaves(b) != b.size) { memset(b.note, 0x80, sizeof b.note); b.size = Leaves(b); }   // 표가 비워졌거나 처음
    Note& e = b.note[c * 0x9E3779B1u >> 22];
    if (e.key == key && e.least <= v)
    {
        if (mine) total[STATS_SKIPPED]++; if (mode[Stats] < 2) return; long long have = 0; const bool found = Least(b.raw, key, &have); const u64 was = Leaves(b); unused(o, kindOf, program, v); long long now = 0; const bool still = Least(b.raw, key, &now);
        InterlockedIncrement64(&total[STATS_CHECKED]); if (!found || !still || have > v || have != now || was != Leaves(b) || raw(o) != b.raw || mode[Stats] == 3) InterlockedIncrement64(&total[STATS_WRONG]); return;
    }
    unused(o, kindOf, program, v); b.size = Leaves(b); if (e.key != key || v < e.least) { e.key = key; e.least = v; }
}
int StatsMode(char* module, int how)
{
    if (how == 0) { mode[Stats] = 0; if (statsOn) { statsOn = false; if (InterlockedCompareExchange64(reinterpret_cast<volatile LONG64*>(statsOf), statsBefore, reinterpret_cast<LONG64>(table + 1)) != reinterpret_cast<LONG64>(table + 1)) return -29; } return 0; }
    if (statsOn) { mode[Stats] = how; return 0; }
    for (const Code& c : STATS_CODE) { const u64 h = CodeHash(module + c.rva, c.size); if (h != c.hash) return -40 - static_cast<int>(&c - STATS_CODE); }
    char* const o = *reinterpret_cast<char* const*>(module + StatsAt); const char* const real2 = module + StatsTable; if (o == nullptr || P(o, 0) != real2 || P(real2, 0) != module + 0x110A7F0 || P(real2, 32) != module + 0x110A880) return -45;
    unused = reinterpret_cast<Unused>(module + 0x110A880); raw = reinterpret_cast<Raw>(module + 0x11087E0); memcpy(table, real2 - 8, sizeof table); table[1] = reinterpret_cast<const void*>(&QuickRequested); table[5] = reinterpret_cast<const void*>(&QuickUnused);
    owner = GetCurrentThreadId(); statsOf = o; statsBefore = reinterpret_cast<LONG64>(real2); mode[Stats] = how; if (InterlockedCompareExchange64(reinterpret_cast<volatile LONG64*>(o), reinterpret_cast<LONG64>(table + 1), statsBefore) != statsBefore) { mode[Stats] = 0; return -29; }
    statsOn = true; return 0;
}
}

// what: 0 스크립트 종류 확인, 1 조이스틱 축, 2 재질 이름 찾기, 3 짝이 살아 있나, 4 캔버스 사각형, 5 움직인 묶음 나누기, 6 움직인 묶음 정리, 7 셰이더 통계. how: 0 끔, 1 켬, 2 켬 + 원래 함수와 대조, 3 일부러 틀리게 대조. 0 = 됨, 음수 = 안 함. 메인 스레드에서만 부른다
int CullMode(char* module, int how); void CullStatus(long long* out, int clear);   // 8. 화면 안 검사(cullfast.cpp)
extern "C" int __stdcall sf_engine_lean(char* module, int what, int how)
{
    if (what == 8) return CullMode(module, how);
    if (what == Stats) return StatsMode(module, how); if (what < 0 || what >= Items) return -20; const int spare = what == 2 ? Items : what == 3 ? Items + 1 : -1;   // 2·3 의 대조판은 다른 길
    if (how == 0) { mode[what] = 0; if (spare > 0 && patch[spare].on && !Swap(patch[spare], false)) return -29; return !patch[what].on || Swap(patch[what], false) ? 0 : -29; }
    if (!ready)
    {
        for (const Code& c : CODE)
        {
            const u64 h = CodeHash(module + c.rva, c.size);
            if (h != c.hash) return -1 - static_cast<int>(&c - CODE);
        }
        unsigned char* const base = reinterpret_cast<unsigned char*>(module); manager = reinterpret_cast<char* const*>(module + Manager); canvases = reinterpret_cast<char* const*>(module + 0x2295D28); dispatch = reinterpret_cast<char* const*>(module + 0x2273230); uiSystem = reinterpret_cast<const int*>(module + 0x21702F8); rectType = reinterpret_cast<const unsigned*>(module + 0x2156AD0);
        axis = reinterpret_cast<Axis>(module + 0x55E1D0); size = reinterpret_cast<Size>(module + 0xE38B20); queue = reinterpret_cast<Queue>(module + 0x674BD0); if (*manager == nullptr || *canvases == nullptr || *dispatch == nullptr) return -25;
        const unsigned mine[] = { 0x778E60, CallAt, 0x557F0, 0x7793C0, 0xE44A10, 0x6752C0, 0x675960 }; for (const unsigned at_ : mine) if (CodeTaken(module + at_, 8)) return -28;
        if (!stub) stub = NearPage(reinterpret_cast<uint64_t>(base + CallAt)); if (!stub) return -26; memset(stub, 0xCC, 4096);
        fromUpdate = base + 0x779C74; kind = reinterpret_cast<Kind>(Door(0, base + 0x778E60, 5, reinterpret_cast<const void*>(&QuickKind))); Door(1, base + 0x55E1D0, 4, reinterpret_cast<const void*>(&QuickAxis)); find = reinterpret_cast<Find>(Door(2, base + 0x557F0, 5, reinterpret_cast<const void*>(&CheckFind)));
        valid = reinterpret_cast<Kind>(Door(3, base + 0x7793C0, 7, reinterpret_cast<const void*>(&CheckValid)));
        memcpy(stub + 512, FindCode, sizeof FindCode); const FindFast c = CheckFind; memcpy(stub + 640, FindCheck, sizeof FindCheck); memcpy(stub + 640 + sizeof FindCheck, &c, 8); memcpy(stub + 768, ValidCode, sizeof ValidCode); quickFind = reinterpret_cast<FindFast>(stub + 512); quickValid = reinterpret_cast<Kind>(stub + 768);
        rect = reinterpret_cast<Rect>(Door(4, base + 0xE44A10, 5, reinterpret_cast<const void*>(&QuickRect)));
        resizeBlocks = reinterpret_cast<Resize>(module + 0x679C80); growBig = reinterpret_cast<Grow>(module + 0x1135E0); join = reinterpret_cast<Join>(module + 0x56A6C0); jobs = reinterpret_cast<char* const*>(module + 0x2272FB8);
        prepare = reinterpret_cast<Prepare>(Door(5, base + 0x6752C0, 7, reinterpret_cast<const void*>(&CheckPrepare))); clearFences = reinterpret_cast<Clear>(Door(6, base + 0x675960, 5, reinterpret_cast<const void*>(&CheckClear)));
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -27; FlushInstructionCache(GetCurrentProcess(), stub, 4096);
        if (!Aim(patch[0], base + 0x778E60, 0xE9, stub) || !Aim(patch[1], base + CallAt, 0xE8, stub + 64) || !Aim(patch[2], base + 0x557F0, 0xE9, stub + 512) || !Aim(patch[Items], base + 0x557F0, 0xE9, stub + 640) || !Aim(patch[3], base + 0x7793C0, 0xE9, stub + 768) || !Aim(patch[Items + 1], base + 0x7793C0, 0xE9, stub + 192) || !Aim(patch[4], base + 0xE44A10, 0xE9, stub + 256) || !Aim(patch[5], base + 0x6752C0, 0xE9, stub + 320) || !Aim(patch[6], base + 0x675960, 0xE9, stub + 384)) return -28; owner = GetCurrentThreadId(); ready = true;
    }
    if (what == 1 && !patch[1].on) first = nullptr; if (what == 4 && !patch[4].on) memos = next = 0;
    Patch& want = spare > 0 && how >= 2 ? patch[spare] : patch[what]; if (spare > 0) { Patch& other = how >= 2 ? patch[what] : patch[spare]; if (other.on && !Swap(other, false)) return -29; }
    mode[what] = how; if (!want.on && !Swap(want, true)) { mode[what] = 0; return -29; } return 0;
}
extern "C" void __stdcall sf_engine_lean_status(long long* out, int clear) { memcpy(out, total, sizeof total); CullStatus(out + sizeof total / 8, clear); if (clear) memset(total, 0, sizeof total); }
