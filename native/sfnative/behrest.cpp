// StutterFix: scripts that have nothing to do this frame are not called by the engine (2026-12-23).
// The engine keeps one linked list per callback; every entry costs about 0.4 us a frame even when the script returns at once.
// Taking a script off a list here is exactly what the engine does itself when a script is disabled (MonoBehaviour::RemoveNodesFromLists: the
// neighbours are joined and both pointers of the entry are cleared), but only for one callback and without OnDisable. Putting it back calls the
// engine's own function. The engine clears or re-adds entries when an object is disabled, destroyed or enabled again, whatever we did before.
// The engine's code is checked with hashes (sf_beh_init) before any of this runs. Main thread only. The engine's walk moves the entries one by one
// from a private list back to the shared one and allows scripts to leave either list meanwhile (scripts that switch others off do just that).
#include <windows.h>
#include <intrin.h>
#include <string.h>
#include <xmmintrin.h>

namespace {
typedef unsigned long long u64;
struct Range { unsigned rva, size; u64 hash; };
const Range CODE[] = {
    { 0x77CBE0, 0x30E, 0x8BB83506B003517Bull },  // MonoBehaviour::AddToManager
    { 0x779700, 0x113, 0x56BC02CA0F344D6Eull },  // MonoBehaviour::RemoveNodesFromLists
    { 0x779820, 0x1A8, 0x9CA4C39B80E8041Cull },  // MonoBehaviour::RemoveFromManager
    { 0x3DF6C0, 0x1DA, 0x5053EB70AD73573Aull },  // BaseBehaviourManager::AddBehaviour
    { 0x3DF8A0, 0x0A7, 0xBD467B3F1789FEAAull },  // BaseBehaviourManager::IntegrateLists
    { 0x7DFAD0, 0x0C0, 0x722FB28A2F334F51ull },  // SerializableManagedRef::GetExecutionOrder
};
enum { UPDATE = 0x70, GUI = 0xB8, ORDER = 0xD0, INLIST = 0x129, MANAGER = 0x21DFD88, IMGUI_MODULE = 0x2272F50 };   // offsets in MonoBehaviour, then two globals
typedef int(__fastcall* Order)(void*); typedef void(__fastcall* Add)(void*, void*, int); typedef void(__fastcall* AddGui)(void*, void*);
char* module_;

inline char*& P(char* p, int o) { return *reinterpret_cast<char**>(p + o); }
inline char* C(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline unsigned D(const char* p, int o) { return *reinterpret_cast<const unsigned*>(p + o); }
inline unsigned char B(const char* p, int o) { return *reinterpret_cast<const unsigned char*>(p + o); }
inline void Hint(const char* p) { _mm_prefetch(p, _MM_HINT_T0); }
inline bool Linked(char* b, int node) { return P(b, node) != nullptr; }
inline void Unlink(char* b, int node)
{
    char *prev = P(b, node), *next = P(b, node + 8); P(prev, 8) = next; P(next, 0) = prev; P(b, node) = nullptr; P(b, node + 8) = nullptr;
}
inline int Node(int which) { return which ? GUI : UPDATE; }

// One script of a poll. false: nothing to do for it now.
// There are two polls a frame: 0 = from our own script that stands in the update list right before the first of them (the ones the game calls before
// scrController), 1 = after the whole update list. place says which one a script belongs to, 2 = to neither (the engine keeps it). The engine puts a
// script that is switched on again at the end of its list, so once one has been off it belongs to poll 1.
// seen: 0 = the engine calls it (or it is switched off), 1 = the engine has it and will have called it once by the next poll, 2 = ours,
//       3 = found on the list when the map's scripts were collected: the engine calls it once more after the next poll 0
inline bool Ours(char* b, unsigned char& seen, unsigned char& place, int which)
{
    if (!B(b, INLIST)) { seen = 0; place = 1; return false; }            // switched off or its object is inactive: the engine would not call it either
    if (place != which) return false;
    if (!Linked(b, UPDATE)) { if (seen == 2) return true; seen = 0; return false; }
    if (which == 0)
    {
        if (seen == 3) { seen = 1; return false; }
        if (seen == 1) { Unlink(b, UPDATE); seen = 2; return true; }     // its turn would have come right after this poll: ours from this frame on
        seen = 0; place = 1; return false;                               // off and on again since the last poll: it stands at the end now
    }
    if (seen == 1) { Unlink(b, UPDATE); seen = 2; return false; }        // the engine called it a moment ago; from the next frame on it is ours
    seen = 1; return false;                                              // new on the list: one full round by the engine first (Start, first Update)
}

// long tiles: handled when the first of them is called, by the rules of poll 1
inline bool Ours(char* b, unsigned char& seen) { unsigned char place = 1; return Ours(b, seen, place, 1); }

// Most entries of a map are switched off (DD: 119 of 1,874 on). Those are looked at every 16th frame only; one that is switched on meanwhile stays with the engine until then.
inline int Next(const unsigned char* seen, int& at, int n, int turn, int* pick)
{
    int k = 0; while (at < n && k < 16) { if (seen[at] || ((at >> 4) & 15) == (turn & 15)) pick[k++] = at; at++; } return k;
}
}

extern "C" int __stdcall sf_beh_init(char* module)
{
    for (int i = 0; i < static_cast<int>(sizeof(CODE) / sizeof(CODE[0])); i++)
    {
        u64 h = 0xCBF29CE484222325ull; const unsigned char* p = reinterpret_cast<unsigned char*>(module) + CODE[i].rva; for (unsigned k = 0; k < CODE[i].size; k++) h = (h ^ p[k]) * 0x100000001B3ull;
        if (h != CODE[i].hash) return i + 1;
    }
    module_ = module; return 0;
}
extern "C" int __stdcall sf_beh_off(char* behaviour, int which) { if (!module_ || !behaviour || !Linked(behaviour, Node(which))) return 0; Unlink(behaviour, Node(which)); return 1; }
extern "C" int __stdcall sf_beh_on(char* behaviour, int which)
{
    if (!module_ || !behaviour || !B(behaviour, INLIST) || Linked(behaviour, Node(which))) return 0;
    if (which) { char* gui = C(module_, IMGUI_MODULE); if (!gui) return 0; reinterpret_cast<AddGui>(C(C(gui, 0), 0x10))(gui, behaviour + GUI); return 1; }
    const int order = reinterpret_cast<Order>(module_ + 0x7DFAD0)(behaviour + ORDER); reinterpret_cast<Add>(module_ + 0x3DF6C0)(C(module_, MANAGER), behaviour + UPDATE, order); return 1;
}

// 1 while the engine calls the script's Update (it stands on an update list), 0 when it is switched off
extern "C" int __stdcall sf_beh_listed(char* behaviour) { return module_ && behaviour && B(behaviour, INLIST) && Linked(behaviour, UPDATE) ? 1 : 0; }

// Our own script to the place right before another one in the update list. Outside the engine's walk only.
extern "C" int __stdcall sf_beh_move_before(char* behaviour, char* target)
{
    if (!module_ || !behaviour || !target || behaviour == target || !B(behaviour, INLIST) || !Linked(behaviour, UPDATE) || !Linked(target, UPDATE)) return 0;
    Unlink(behaviour, UPDATE); char *b = behaviour + UPDATE, *next = target + UPDATE, *prev = P(next, 0); P(b, 0) = prev; P(b, 8) = next; P(prev, 8) = b; P(next, 0) = b; return 1;
}

// Back into the update list right behind another script, so that the order stays what it was.
extern "C" int __stdcall sf_beh_on_after(char* behaviour, char* after)
{
    if (!module_ || !behaviour || !after || !B(behaviour, INLIST) || Linked(behaviour, UPDATE) || !Linked(after, UPDATE)) return 0;
    char *b = behaviour + UPDATE, *prev = after + UPDATE, *next = P(prev, 8); P(b, 0) = prev; P(b, 8) = next; P(prev, 8) = b; P(next, 0) = b; return 1;
}

// Where scripts stand in the engine's update order: place[i] = position of behaviour[i] over all lists, -1 = not on a list. Returns the number of entries.
extern "C" int __stdcall sf_beh_places(char* const* behaviour, int n, int* place)
{
    for (int i = 0; i < n; i++) place[i] = -1; if (!module_ || n <= 0) return -1; char* head = C(C(module_, MANAGER), 8); int at = 0;
    int size = 64; while (size < n * 2) size *= 2; int* slot = static_cast<int*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, size * sizeof(int))); if (!slot) return -1;   // open addressing, index + 1
    const auto spot = [&](const char* b) { int s = static_cast<int>((reinterpret_cast<u64>(b) >> 4) * 0x9E3779B97F4A7C15ull >> 40) & (size - 1); while (slot[s] && behaviour[slot[s] - 1] != b) s = (s + 1) & (size - 1); return s; };
    for (int i = 0; i < n; i++) if (behaviour[i]) slot[spot(behaviour[i])] = i + 1;
    for (char* k = C(head, 0); k != head && at < 1000000;)
    {
        for (int l = 0x28; l <= 0x30; l += 8) { char* list = C(k, l); if (list) for (char* e = C(list, 8); e != list && at < 1000000; e = C(e, 8), at++) if (const int i = slot[spot(e - UPDATE)]) place[i - 1] = at; }
        char* r = C(k, 0x10);                                            // next key of the engine's std::map
        if (!B(r, 0x19)) { k = r; while (!B(C(k, 0), 0x19)) k = C(k, 0); }
        else { char* up = C(k, 8); while (!B(up, 0x19) && k == C(up, 0x10)) { k = up; up = C(up, 8); } k = up; }
    }
    HeapFree(GetProcessHeap(), 0, slot); return at;
}

// BlendModeEffect.Update: if (isMaterialDirty) SetMaterialProperties(). o: 0 Object.m_CachedPtr, 1 isMaterialDirty.
// hit: index of an effect whose Update has to run now, or ~index of one that no longer exists.
extern "C" int __stdcall sf_beh_blend(char* const* effect, unsigned char* seen, unsigned char* place, int which, int n, const int* o, int* hit)
{
    static int turns[2]; const int turn = turns[which & 1]++; int got = 0, at = 0, pick[16]; char* b[16];
    while (const int k = Next(seen, at, n, turn, pick))
    {
        for (int j = 0; j < k; j++) { Hint(effect[pick[j]] + o[0]); Hint(effect[pick[j]] + o[1]); }
        for (int j = 0; j < k; j++) { char* p = b[j] = C(effect[pick[j]], o[0]); if (p) { Hint(p + UPDATE); Hint(p + INLIST); } }
        for (int j = 0; j < k; j++) { const int i = pick[j]; if (!b[j]) hit[got++] = ~i; else if (Ours(b[j], seen[i], place[i], which) && B(effect[i], o[1])) hit[got++] = i; }
    }
    return got;
}

// scrParticleDecoration.Update writes two values into the particle system; ParticleFix remembers what it wrote last (state).
// Nothing to do when both are still the same bits, nothing waits to be started (autoPlay) and the low-end pause has not touched the system.
// force: the editor has just paused or resumed, every Update shows or hides its frame.
// o: 0 Object.m_CachedPtr, 1 scale, 2 autoPlay, 3 simulationSpeed, 4 particleSystem | state: 5 Ps, 6 HasScale, 7 HasSpeed, 8 CullSet, 9 Scale, 10 Speed
extern "C" int __stdcall sf_beh_particle(char* const* deco, char* const* state, unsigned char* seen, unsigned char* place, int which, int n, const int* o, float pitch, int force, int* hit)
{
    static int turns[2]; const int turn = turns[which & 1]++; int got = 0, at = 0, pick[16]; char* b[16];
    while (const int c = Next(seen, at, n, turn, pick))
    {
        for (int j = 0; j < c; j++) { const int i = pick[j]; for (int k = 0; k < 5; k++) Hint(deco[i] + o[k]); if (state[i]) { Hint(state[i] + o[5]); Hint(state[i] + o[9]); } }
        for (int j = 0; j < c; j++) { char* p = b[j] = C(deco[pick[j]], o[0]); if (p) { Hint(p + UPDATE); Hint(p + INLIST); } }
        for (int j = 0; j < c; j++)
        {
            const int i = pick[j]; if (!b[j]) { hit[got++] = ~i; continue; } if (!Ours(b[j], seen[i], place[i], which)) continue;
            const char *d = deco[i], *s = state[i]; float speed = *reinterpret_cast<const float*>(d + o[3]) * pitch; unsigned bits; memcpy(&bits, &speed, 4);
            const bool idle = !force && s && !B(d, o[2]) && C(s, o[5]) == C(d, o[4]) && B(s, o[6]) && B(s, o[7]) && !B(s, o[8]) && D(s, o[9]) == D(d, o[1]) && D(s, o[9] + 4) == D(d, o[1] + 4) && D(s, o[9] + 8) == 0 && D(s, o[10]) == bits;
            if (!idle) hit[got++] = i;
        }
    }
    return got;
}

// scrHoldRenderer.Update (long tiles) writes material values that depend only on the numbers gathered here (HoldFix.cs lists them). When every one of
// them has the same bits as at the call that wrote the values last (rec.Valid), there is nothing to do. World positions are compared through what they
// are made of: the tile's own local transform and those of all its parents; most tiles share one parent, so parents are kept in a small table.
// o: 0 Object.m_CachedPtr | hold: 1 startFloor, 2 headFloor, 3 tailFloor, 4 extendAlp, 5 hit, 6 unfilling, 7 touchColor | floor: 8 extendAnim, 9 nextfloor,
// 10 showHoldTiming, 11 radiusScale, 12 exitangle, 13 holdOpacity, 14 holdCompletionEased, 15 opacity, 16 freeroam | rec: 17 Valid, 18 Head, 19 Tail, 20..22 StartT HeadT TailT, 23 HeadRT, 24 TailRT
namespace {
struct Hold { float s[14]; int up[3]; float at[3][12]; float w[2]; };
struct Parent { char* h; int index, epoch, pass; float at[6][12]; };
Parent parents[16]; int parentCount, epochs, pass_;

inline float F(const char* p, int o) { return *reinterpret_cast<const float*>(p + o); }
// local transform of a Transform, 0 while the engine is busy with it or has not prepared it
inline float* Local(char* t, char*& h, int& index)
{
    if (!t || !P(t, 0x38)) return nullptr; h = P(t, 0x28); if (!h || P(h, 0)) return nullptr; index = static_cast<int>(D(t, 0x30)); return reinterpret_cast<float*>(P(h, 0x18)) + 12LL * index;
}
// a number that changes whenever anything above the transform changes; -1 = cannot tell
int Above(char* h, int index)
{
    const int* up = reinterpret_cast<const int*>(P(h, 0x20)); int at = up[index]; if (at < 0) return 0; Parent* p = nullptr;
    for (int i = 0; i < parentCount; i++) if (parents[i].h == h && parents[i].index == at) { p = &parents[i]; break; }
    if (p && p->pass == pass_) return p->epoch;
    if (!p) { if (parentCount == 16) return -1; p = &parents[parentCount++]; p->h = h; p->index = at; p->epoch = -1; memset(p->at, 0, sizeof(p->at)); }
    float now[6][12] = {}; int k = 0; for (int i = at; i >= 0; i = up[i]) { if (k == 6) { p->pass = pass_; return p->epoch = -1; } memcpy(now[k++], reinterpret_cast<float*>(P(h, 0x18)) + 12LL * i, 48); }
    if (p->epoch < 0 || memcmp(now, p->at, sizeof(now))) { memcpy(p->at, now, sizeof(now)); p->epoch = ++epochs; } p->pass = pass_; return p->epoch;
}
bool Gather(char* d, char* r, const int* o, float tile, Hold& w)
{
    if (B(d, o[5]) || B(d, o[6])) return false; char *start = P(d, o[1]), *head = P(d, o[2]), *tail = P(d, o[3]); if (!start || !P(start, o[0]) || B(start, o[10])) return false;
    float alp = F(d, o[4]); if (F(start, o[8]) == 0.0f) { tail = start; alp = 0.0f; } else { char* next = P(start, o[9]); if (next && P(next, o[0]) && F(next, o[8]) > 0.0f) { tail = next; alp = F(next, o[8]); } }
    if (!head || !tail || !P(head, o[0]) || !P(tail, o[0]) || B(tail, o[16]) || !B(r, o[17]) || P(r, o[18]) != head || P(r, o[19]) != tail) return false;
    w.s[0] = tile; w.s[1] = F(start, o[11]); w.s[2] = F(tail, o[11]); memcpy(w.s + 3, start + o[12], 8); w.s[5] = F(head, o[15]); w.s[6] = F(tail, o[15]); w.s[7] = F(start, o[13]); w.s[8] = alp; w.s[9] = F(start, o[14]); memcpy(w.s + 10, d + o[7], 16);
    for (int i = 0; i < 5; i++)
    {
        char *t = P(r, o[20 + i]), *h = nullptr; int index = 0; float* at = t ? Local(P(t, o[0]), h, index) : nullptr; if (!at) return false;
        if (i < 3) { memcpy(w.at[i], at, 48); w.at[i][3] = w.at[i][11] = 0; if ((w.up[i] = Above(h, index)) < 0) return false; } else w.w[i - 3] = at[8];
    }
    return true;
}
}
extern "C" int __stdcall sf_beh_hold_size() { return static_cast<int>(sizeof(Hold)); }
extern "C" void __stdcall sf_beh_hold_start() { parentCount = 0; }
extern "C" int __stdcall sf_beh_hold(char* const* hold, char* const* rec, unsigned char* seen, Hold* last, int n, const int* o, float tile, int* hit)
{
    int got = 0; pass_++; if (parentCount == 16) parentCount = 0;          // tables full of old parents: start over (every hold is looked at once by the game)
    for (int from = 0; from < n; from += 16)
    {
        const int to = from + 16 < n ? from + 16 : n; char* b[16];
        for (int i = from; i < to; i++) { Hint(hold[i] + o[0]); Hint(hold[i] + o[1]); Hint(hold[i] + o[7]); Hint(rec[i] + o[17]); Hint(rec[i] + o[20]); for (int k = 0; k < static_cast<int>(sizeof(Hold)); k += 64) Hint(reinterpret_cast<char*>(last + i) + k); }
        for (int i = from; i < to; i++)
        {
            char* p = b[i - from] = C(hold[i], o[0]); if (p) { Hint(p + UPDATE); Hint(p + INLIST); }
            for (int k = 1; k <= 3; k++) if (char* f = P(hold[i], o[k])) { Hint(f + o[0]); Hint(f + o[8]); Hint(f + o[11]); Hint(f + o[13]); Hint(f + o[15]); }
            for (int k = 20; k < 25; k++) if (char* t = P(rec[i], o[k])) Hint(t + o[0]);
        }
        for (int i = from; i < to; i++) for (int k = 20; k < 25; k++) if (char* t = P(rec[i], o[k])) if (char* e = P(t, o[0])) Hint(e + 0x28);
        for (int i = from; i < to; i++) for (int k = 20; k < 25; k++) if (char* t = P(rec[i], o[k])) { char* h; int index; if (float* at = Local(P(t, o[0]), h, index)) Hint(reinterpret_cast<char*>(at)); }
        for (int i = from; i < to; i++)
        {
            // switched off and on again: its place in the engine's order is a new one, so it stays with the engine
            if (!b[i - from]) { hit[got++] = ~i; continue; } if (seen[i] == 2 && (!B(b[i - from], INLIST) || Linked(b[i - from], UPDATE))) seen[i] = 3;
            if (seen[i] == 3 || !Ours(b[i - from], seen[i])) { last[i].up[0] = -1; continue; }
            Hold now; const bool whole = Gather(hold[i], rec[i], o, tile, now); if (whole && !memcmp(&now, &last[i], sizeof(now))) continue;
            hit[got++] = i; if (whole) last[i] = now; else last[i].up[0] = -1;
        }
    }
    return got;
}
