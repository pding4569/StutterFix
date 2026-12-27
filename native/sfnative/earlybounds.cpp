// 움직인 렌더러의 행렬·상자 계산(RendererUpdateManager::UpdateAll)을 앞당겨 맡긴다.
// 엔진은 LateUpdate 뒤 캔버스·소리 단계를 다 끝낸 다음에야 이 일을 여러 코어에 나눠 주고, 메인 스레드는 그 자리에서 끝나기를 기다린다.
// LateUpdate 가 끝나자마자 스프라이트·메시·스프라이트 마스크 것을 같은 엔진 함수로 맡겨 두고, 엔진이 이 결과를 쓰기 바로 전(UpdateAll 첫머리)에 마무리한다.
// 그사이에 다시 움직인 것은 원래 UpdateAll 이 원래 자리에서 한 번 더 계산하므로 마지막 값은 같다.
// 맡겨 둔 동안 렌더러·물체·부품 목록이 바뀔 수 있는 엔진 함수(장면에 넣기·빼기, 지우기, 부품 붙이기·떼기)에 들어가면 먼저 마무리한다. 변환을 읽거나 쓰는 쪽은 엔진이 스스로 기다린다.
#include <windows.h>
#include <intrin.h>
#include <cstdint>
#include <cstring>
#include <cmath>
#include "nearpage.h"
#include "codeledger.h"

namespace
{
typedef unsigned long long u64;
struct Code { unsigned rva, size; u64 hash; };
const Code CODE[] = {   // UnityPlayer 6000.3.25f1
{ 0x431F00, 0x2BB, 0x013030858680912Full },   // RendererUpdateManager::UpdateAll
{ 0x674660, 0x4F0, 0xE55D7DFC3A7B0BA0ull },   // TransformChangeDispatch::ScheduleGetAndClearChangedBatchGroup
{ 0x570880, 0x100, 0xB81279C92CC59460ull },   // ujob_wait_for
{ 0x4CED80, 0x160, 0xEEF9B6DEC4262704ull },   // MeshRenderer::PrepareDispatchUpdate
{ 0x4CF060, 0x3F9, 0x58C8C02FD2A77598ull },   // MeshRenderer::FinalizeUpdate
{ 0x4710F0, 0x70, 0x995FCD1191BA9266ull },    // DefaultPrepareDispatchBoundsUpdate
{ 0x471170, 0x50, 0x2193AB4D20850A74ull },    // DefaultFinalizeBoundsUpdateJob
{ 0x31C240, 0x195, 0xA3B9FFA72E96B372ull },   // RendererScene::AddRenderer
{ 0x31C5C0, 0x230, 0xFF968DD4307A008Cull },   // RendererScene::RemoveRenderer
{ 0x59A260, 0x260, 0x42B30AA93CBB817Full },   // DestroyObjectHighLevel_Internal
{ 0x2FDB20, 0xF0, 0x864D47220C60A85Bull },    // GameObject::FinalizeAddComponentInternal
{ 0x2FDC20, 0x90, 0xAE9236D56E8CAF70ull },    // GameObject::AddComponentInternal
{ 0x2FDCC0, 0x4C0, 0x8A2BEB3972B11258ull },   // GameObject::RemoveComponentAtIndex
{ 0x2FE260, 0xA0, 0x8B001EA870D60E6Eull },    // GameObject::ReplaceTransformComponentInternal
{ 0x4D6AF0, 0x3D3, 0x6993D6ACA6AE8C43ull },   // SpriteRendererTransformChangedJob
{ 0x4CF460, 0x470, 0x3AACAC72D9D5AE5Full },   // MeshRenderer::DispatchUpdate
{ 0x11453C0, 0x39E, 0x4D52A827AE538624ull },  // SpriteMaskRendererTransformChangedJob
};
const unsigned Manager = 0x2272AB0, Dispatch = 0x2273230, Jobs = 0x2272FB8, Scene = 0x2166280, Names = 0x1DEA0E0, RowSize = 0x48, FRAME = 0x5A8;
const int KINDS = 3, Rows[KINDS] = { 1, 3, 9 }, Doors = 7;                       // 메시, 스프라이트, 스프라이트 마스크
const unsigned Work[KINDS] = { 0x4CF460, 0x4D6AF0, 0x11453C0 };
const struct { unsigned rva; int keep; } Door[Doors] = { { 0x31C240, 5 }, { 0x31C5C0, 6 }, { 0x59A260, 9 }, { 0x2FDB20, 5 }, { 0x2FDC20, 5 }, { 0x2FDCC0, 5 }, { 0x2FE260, 5 } };

struct Fence { u64 id, more; };
typedef void* (__fastcall* Begin)(char* scene); typedef void(__fastcall* End)(void* data, Fence* f); typedef void(__fastcall* Every)(char* manager, char* scene); typedef void(__fastcall* Wait)(char* system, u64 id, int how);
// 엔진 구조(UpdateAll 이 스택에 만드는 것과 같은 모양)
struct Part { u64 who; void *work, *clean, *data; u64 zero; const char* name; Fence done; }; struct Group { Part* list; u64 label, count, room, who; Fence all; u64 busy; };
static_assert(sizeof(Part) == 0x40 && sizeof(Group) == 0x40, "layout");
struct Row { unsigned char on, pad[15]; int bit, pad2; u64 who; Begin begin; void* one; End end; void *work, *clean; }; static_assert(sizeof(Row) == RowSize, "layout");
typedef void(__fastcall* Schedule)(u64* dispatch, Group* g);

struct Patch { volatile LONG64* cell; LONG64 before, after; bool on; }; Patch patch[Doors + 1];
char *base, *const *manager, *const *dispatch, *const *jobs, *const *scene; unsigned char* stub; Schedule schedule; Every every; Wait wait; DWORD owner; bool ready, open; int mode;
volatile unsigned char pending; Part parts[KINDS]; End ends[KINDS]; int count; Fence all;
enum { GOES, SENT, AT_PLACE, BY_GUARD, GO_TICKS, END_TICKS, CHECKED, WRONG, HELD_TICKS, COUNT }; long long total[COUNT]; long long sentAt;
long long Now() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
char* P(const char* p, u64 o) { return *reinterpret_cast<char* const*>(p + o); }

void Finish(int why)
{
    const long long a = Now(); pending = 0; total[HELD_TICKS] += a - sentAt;
    for (int i = 0; i < count; i++) { Fence f = parts[i].done; ends[i](parts[i].data, &f); }
    if (all.id) wait(P(*jobs, 0x20), all.id, 1); all = Fence{}; count = 0; total[why]++; total[END_TICKS] += Now() - a;
}
void __fastcall Guard() { if (pending && GetCurrentThreadId() == owner) Finish(BY_GUARD); }
void __fastcall Skip(void*, const void*, unsigned) {}   // 일부러 틀리게: 표시만 지우고 계산하지 않는다

// LateUpdate 바로 뒤. 플레이어 루프가 C# 을 거치지 않고 바로 부른다
void Go()
{
    if (!open || GetCurrentThreadId() != owner) return; if (pending) Finish(BY_GUARD);
    u64* const d = reinterpret_cast<u64*>(*dispatch); char *const m = *manager, *const s = *scene; if (!d || !m || !s || !*jobs || d[3] == 0) return; total[GOES]++;
    const long long a = Now(); Group g = {}; const int frame = *reinterpret_cast<const int*>(m + FRAME);
    for (int k = 0; k < KINDS; k++)
    {
        const Row& r = *reinterpret_cast<const Row*>(m + Rows[k] * RowSize); if (!r.on || (d[0] & r.who) == 0) continue;
        Part& p = parts[count]; p = Part{}; char* const data = static_cast<char*>(r.begin(s)); *reinterpret_cast<int*>(data + 8) = frame; *reinterpret_cast<u64*>(data + 0x10) = 1ull << r.bit;
        p.who = r.who; p.work = mode == 3 ? reinterpret_cast<void*>(&Skip) : r.work; p.clean = r.clean; p.data = data; p.name = P(base, Names + static_cast<unsigned>(Rows[k]) * 8ull); g.who |= r.who; ends[count++] = r.end;
    }
    if (count == 0) return; g.list = parts; g.label = 1; g.count = static_cast<u64>(count); g.room = static_cast<u64>(count) << 1 | 1;
    schedule(d, &g); all = g.all; sentAt = Now(); pending = 1; total[SENT]++; total[GO_TICKS] += sentAt - a; if (mode == 3) Finish(BY_GUARD);
}
typedef void (*Step)(); const Step step = Go;

// 시험: UpdateAll 이 끝난 자리에서, 장면의 모든 렌더러가 지금 변환으로 계산한 값을 갖고 있는지 본다
struct User { char* boxes; int frame, pad; u64 bit; char** list; volatile long n, pad2; char spare[64]; }; struct Item { char* h; unsigned at, pad; u64 who; }; typedef void(__fastcall* WorkFn)(User*, const Item*, unsigned); char* later[16];
void Check()
{
    char *const s = *scene, *const m = *manager; const char* const nodes = P(s, 0x88); const u64 n = *reinterpret_cast<const u64*>(s + 0x98); char* const boxes = P(s, 0xA8); User u = {}; u.boxes = boxes; u.frame = *reinterpret_cast<const int*>(m + FRAME); u.list = later;
    for (u64 i = 0; i < n; i++)
    {
        char* const node = P(nodes, i * 24); if (!node) continue; char* const r = node - 0x28; const int kind = *reinterpret_cast<const int*>(r + 0x118) & 0x3F; int k = 0; while (k < KINDS && Rows[k] != kind) k++; if (k == KINDS || *reinterpret_cast<const int*>(r + 0x198) != static_cast<int>(i)) continue;
        if (*reinterpret_cast<const short*>(r + 0xEA) != 0) continue; const char* const object = P(r, 0x20); const char* const pose = P(P(object, 0x20), 8); Item v = {}; v.h = P(pose, 0x28); v.at = *reinterpret_cast<const unsigned*>(pose + 0x30); v.who = ~0ull;
        char body[0xB8], box[24]; memcpy(body, r + 0x30, sizeof body); const int seen = *reinterpret_cast<const int*>(r + 0x1AC); memcpy(box, boxes + i * 24, 24); u.n = 0;
        reinterpret_cast<WorkFn>(base + Work[k])(&u, &v, 1);
        const bool same = memcmp(body, r + 0x30, 0x40) == 0 && memcmp(body + 0x80, r + 0xB0, 24) == 0 && body[0xB4] == r[0xE4] && memcmp(box, boxes + i * 24, 24) == 0;
        memcpy(r + 0x30, body, sizeof body); *reinterpret_cast<int*>(r + 0x1AC) = seen; memcpy(boxes + i * 24, box, 24); total[CHECKED]++; if (!same) total[WRONG]++;
    }
}
void __fastcall All(char* m, char* s) { if (pending && GetCurrentThreadId() == owner) Finish(AT_PLACE); every(m, s); if (mode >= 2 && GetCurrentThreadId() == owner && s == *scene) Check(); }

bool Swap(Patch& p, bool on)
{
    DWORD old; void* const to = const_cast<LONG64*>(p.cell); if (!VirtualProtect(to, 8, PAGE_EXECUTE_READWRITE, &old)) return false;
    const LONG64 have = on ? p.before : p.after, want = on ? p.after : p.before; const bool ok = InterlockedCompareExchange64(p.cell, want, have) == have;
    VirtualProtect(to, 8, old, &old); FlushInstructionCache(GetCurrentProcess(), to, 8); if (ok) p.on = on; return ok;
}
bool Aim(Patch& p, unsigned char* where, const unsigned char* to)
{
    const long long gap = to - (where + 5); if ((reinterpret_cast<uintptr_t>(where) & 7) != 0 || gap > INT32_MAX || gap < INT32_MIN) return false;
    unsigned char b[8]; memcpy(b, where, 8); memcpy(&p.before, b, 8); b[0] = 0xE9; const int d = static_cast<int>(gap); memcpy(b + 1, &d, 4); memcpy(&p.after, b, 8); p.cell = reinterpret_cast<volatile LONG64*>(where); CodeNote(where, &p.before, &p.after, 8); return true;
}
void Put4(unsigned char* at, long long v) { const int d = static_cast<int>(v); memcpy(at, &d, 4); }
void Jump(unsigned char* s, const void* to) { const unsigned char j[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; memcpy(s, j, 6); memcpy(s + 6, &to, 8); }

// 막는 문: 맡겨 둔 일이 있을 때만 Slow 를 부르고, 아니면 바로 원래 첫 명령 + 그 뒤로 간다. 인자 레지스터는 그대로 둔다
bool Build()
{
    memset(stub, 0xCC, 4096); unsigned char* const slow = stub + 0x800;
    const unsigned char save[] = { 0x50, 0x51, 0x52, 0x41, 0x50, 0x41, 0x51, 0x41, 0x52, 0x41, 0x53,          // push rax rcx rdx r8 r9 r10 r11
        0x48, 0x81, 0xEC, 0x88, 0, 0, 0,                                                                      // sub rsp, 88h
        0x0F, 0x11, 0x44, 0x24, 0x20, 0x0F, 0x11, 0x4C, 0x24, 0x30, 0x0F, 0x11, 0x54, 0x24, 0x40, 0x0F, 0x11, 0x5C, 0x24, 0x50, 0x0F, 0x11, 0x64, 0x24, 0x60, 0x0F, 0x11, 0x6C, 0x24, 0x70,   // movups [rsp+20h..70h], xmm0..5
        0x48, 0xB8 };                                                                                         // mov rax, imm64
    const unsigned char back[] = { 0xFF, 0xD0,                                                                // call rax
        0x0F, 0x10, 0x44, 0x24, 0x20, 0x0F, 0x10, 0x4C, 0x24, 0x30, 0x0F, 0x10, 0x54, 0x24, 0x40, 0x0F, 0x10, 0x5C, 0x24, 0x50, 0x0F, 0x10, 0x64, 0x24, 0x60, 0x0F, 0x10, 0x6C, 0x24, 0x70,
        0x48, 0x81, 0xC4, 0x88, 0, 0, 0, 0x41, 0x5B, 0x41, 0x5A, 0x41, 0x59, 0x41, 0x58, 0x5A, 0x59, 0x58, 0xC3 };
    void(__fastcall* const g)() = Guard; memcpy(slow, save, sizeof save); memcpy(slow + sizeof save, &g, 8); memcpy(slow + sizeof save + 8, back, sizeof back);
    for (int i = 0; i < Doors; i++)
    {
        unsigned char *const s = stub + i * 64, *const where = reinterpret_cast<unsigned char*>(base) + Door[i].rva; const volatile unsigned char* const flag = &pending; const int keep = Door[i].keep;
        s[0] = 0x48; s[1] = 0xB8; memcpy(s + 2, &flag, 8); s[10] = 0x80; s[11] = 0x38; s[12] = 0; s[13] = 0x74; s[14] = 5; s[15] = 0xE8; Put4(s + 16, slow - (s + 20));   // mov rax, &pending; cmp byte [rax], 0; je +5; call Slow
        memcpy(s + 20, where, static_cast<size_t>(keep)); if (keep == 9) { int d; memcpy(&d, where + 5, 4); const long long to = (where + 9 + d) - (s + 29); if (to > INT32_MAX || to < INT32_MIN) return false; Put4(s + 25, to); }   // test rcx, rcx; je rel32
        Jump(s + 20 + keep, where + keep); if (!Aim(patch[i], where, s)) return false;
    }
    unsigned char *const s = stub + Doors * 64, *const where = reinterpret_cast<unsigned char*>(base) + 0x431F00; const Every mine = All; Jump(s, reinterpret_cast<const void*>(mine)); memcpy(s + 32, where, 5); Jump(s + 37, where + 5); every = reinterpret_cast<Every>(s + 32); return Aim(patch[Doors], where, s);
}
}

// how: 0 끔, 1 켬, 2 켬 + 끝난 자리에서 장면 전체 대조, 3 일부러 틀리게, 4 앞당기지 않고 대조만. 상태를 돌려준다(음수 = 안 함). 메인 스레드에서만 부른다
extern "C" int __stdcall sf_early_bounds(char* module, int how)
{
    if (pending && GetCurrentThreadId() == owner) Finish(BY_GUARD); open = false;
    if (how == 0) { mode = 0; bool ok = true; for (int i = Doors; i >= 0; i--) if (patch[i].on) ok &= Swap(patch[i], false); return ok ? 0 : -39; }
    if (!ready)
    {
        for (const Code& c : CODE) { const u64 h = CodeHash(module + c.rva, c.size); if (h != c.hash) return -1 - static_cast<int>(&c - CODE); }
        base = module; manager = reinterpret_cast<char* const*>(module + Manager); dispatch = reinterpret_cast<char* const*>(module + Dispatch); jobs = reinterpret_cast<char* const*>(module + Jobs); scene = reinterpret_cast<char* const*>(module + Scene); if (!*manager || !*dispatch || !*jobs || !*scene) return -30;
        for (int k = 0; k < KINDS; k++) { const Row& r = *reinterpret_cast<const Row*>(*manager + Rows[k] * RowSize); if (!r.on || r.bit < 0 || r.bit > 63 || r.who == 0 || r.begin != reinterpret_cast<Begin>(module + (k == 0 ? 0x4CED80 : 0x4710F0)) || r.clean != module + (k == 0 ? 0x60F10 : 0x471170) || !r.end || !r.work) return -31 - k; }
        schedule = reinterpret_cast<Schedule>(module + 0x674660); wait = reinterpret_cast<Wait>(module + 0x570880);
        for (const auto& d : Door) if (CodeTaken(module + d.rva, 16)) return -35; if (CodeTaken(module + 0x431F00, 16)) return -35;
        if (!stub) stub = NearPage(reinterpret_cast<uint64_t>(module + 0x431F00)); if (!stub) return -36; if (!Build()) return -37;
        DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -38; FlushInstructionCache(GetCurrentProcess(), stub, 4096); owner = GetCurrentThreadId(); ready = true;
    }
    for (int i = 0; i <= Doors; i++) if (!patch[i].on && !Swap(patch[i], true)) { for (int j = 0; j < i; j++) Swap(patch[j], false); mode = 0; return -39; }
    mode = how; open = how != 4; return 1;
}
extern "C" const void* __stdcall sf_early_entry() { return &step; }   // PlayerLoopSystem.updateFunction 에 넣을 값(함수 주소가 든 칸의 주소)
extern "C" void __stdcall sf_early_status(long long* out, int clear) { memcpy(out, total, sizeof total); if (clear) memset(total, 0, sizeof total); }
