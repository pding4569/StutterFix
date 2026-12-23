// StutterFix: writing a colour into a material without the engine copying the whole material first (2026-12-23).
// A Material keeps its values in a reference counted block (SharedMaterialData). The frame that is being drawn still holds that block, so the
// first write of every frame makes the engine allocate a new one and copy everything (about 4.5 us, eight allocations); the old one is thrown away.
// Here the blocks the engine made are kept and used in turn: when the drawing side has let go of an older one, it is filled with the current
// values and put into the material just before the game writes. The engine then sees a block nobody else holds and writes in place.
// Why the result is the same as the engine's own copy:
//   * we keep one extra reference on every block we remember, so any write by anybody else still makes the engine copy (never touches our blocks);
//   * a block is only remembered if every field the engine's copy constructor copies is equal to the current block's (apart from the values) and every
//     field it resets is in its reset state; the values are copied before each use. Anything different: the block is given up, the engine copies.
// The engine's code is checked with hashes (sf_mat_init) before any of this runs. Main thread only.
#include <windows.h>
#include <intrin.h>
#include <string.h>
#include <xmmintrin.h>

namespace {
typedef unsigned long long u64;
struct Range { unsigned rva, size; u64 hash; };
const Range CODE[] = {
    { 0x609700, 0x2E6, 0xF0CB612DB84B8F26ull },  // Material::SetColor
    { 0x5FC4A0, 0xD2, 0x6147FEDB498D7030ull },  // ShaderPropertySheet::SetVector
    { 0x60EB10, 0x10B, 0x54947253609A1212ull },  // Material::GetWritableSharedMaterialData
    { 0x60EC80, 0xF9, 0x61EED9C8DB805F62ull },  // Material::AcquireSharedMaterialData
    { 0x6036F0, 0x490, 0xB5B43CCA39558A30ull },  // SharedMaterialData::SharedMaterialData
    { 0x5FB980, 0x183, 0x355F04C0794DD413ull },  // ShaderPropertySheet::ShaderPropertySheet
    { 0x637390, 0x170, 0x0B57DA70A4A785A0ull },  // keywords::LocalKeywordState::LocalKeywordState
    { 0x6069C0, 0x129, 0xFEB2B1B96D35A9E2ull },  // Material::UpdateHashesOnPropertyChange
    { 0x603590, 0x160, 0x7D575A3722E33A39ull },  // SharedMaterialData::SharedMaterialData
    { 0x108050, 0x324, 0xDADC7274218C9511ull },  // SharedObject<WeakPtrSharedData,1,SharedObjectFactory<WeakPtrSharedData> >::Release
    { 0x603B80, 0x192, 0xBC2BB4CFAD54804Aull },  // SharedMaterialData::`vector deleting destructor'
};
typedef void(__fastcall* Release)(void*);
Release release;
enum { BUFFERS = 4 };
struct Ring { char* mat; char* b[BUFFERS]; int n, open, hit, miss; };   // open: block whose extra reference is lent to the material during the pass, -1 none, -2 not in this pass
Ring* ring; int cap, used, freeList = -1;
long long swaps, inPlace, copies, refused, given, lost, bytes;

inline char*& P(char* p, int o) { return *reinterpret_cast<char**>(p + o); }
inline u64 Q(const char* p, int o) { return *reinterpret_cast<const u64*>(p + o); }
inline unsigned D(const char* p, int o) { return *reinterpret_cast<const unsigned*>(p + o); }
inline volatile long* Refs(char* s) { return reinterpret_cast<volatile long*>(s + 0xC); }
inline void Hold(char* s) { _InterlockedIncrement(Refs(s)); }
inline void Drop(char* s) { release(s + 8); }

// everything except the values: would a fresh copy of cur look exactly like s?
bool Alike(const char* s, const char* cur)
{
    if (Q(s, 0x10) != Q(cur, 0x10) || Q(s, 0x30) != Q(cur, 0x30) || Q(s, 0x38) != Q(cur, 0x38) || Q(cur, 0x38) > 0x80) return false;   // shader, keywords
    if (Q(s, 0x20) != Q(cur, 0x20) || Q(s, 0x28) != Q(cur, 0x28) || Q(s, 0x50) || Q(cur, 0x50)) return false;
    if (Q(s, 0x80) != Q(cur, 0x80) || Q(s, 0xA0) != Q(cur, 0xA0) || Q(s, 0xC0) != Q(cur, 0xC0)) return false;                   // property names, descriptions, bytes of values
    if (memcmp(reinterpret_cast<const void*>(Q(s, 0x70)), reinterpret_cast<const void*>(Q(cur, 0x70)), static_cast<size_t>(Q(cur, 0x80)) * 4)) return false;
    if (memcmp(reinterpret_cast<const void*>(Q(s, 0x90)), reinterpret_cast<const void*>(Q(cur, 0x90)), static_cast<size_t>(Q(cur, 0xA0)) * 8)) return false;
    if (memcmp(s + 0xD0, cur + 0xD0, 0x158 - 0xD0) || s[0x158] != cur[0x158]) return false;                                    // where each kind of value starts
    if (Q(s, 0x160) || Q(cur, 0x160) || memcmp(s + 0x168, cur + 0x168, 0x10) || D(s, 0x17C) != D(cur, 0x17C)) return false;       // branch state, hashes
    if (((D(s, 0x178) ^ D(cur, 0x178)) & 7) || (D(cur, 0x178) & 4)) return false;                                                // three flags (the engine leaves the other bits as they were)
    if (Q(s, 0x190) != Q(cur, 0x190) || memcmp(reinterpret_cast<const void*>(Q(s, 0x180)), reinterpret_cast<const void*>(Q(cur, 0x180)), static_cast<size_t>(Q(cur, 0x190)) * 4)) return false;
    const u64 a = Q(s, 0x1B0) - Q(s, 0x1A8), b = Q(cur, 0x1B0) - Q(cur, 0x1A8);
    if (s[0x1A0] != cur[0x1A0] || a != b || memcmp(reinterpret_cast<const void*>(Q(s, 0x1A8)), reinterpret_cast<const void*>(Q(cur, 0x1A8)), static_cast<size_t>(b))) return false;
    for (int o = 0x1C0; o < 0x2C0; o += 8) if (Q(s, o)) return false;                                                           // caches a copy starts without
    return !Q(s, 0x2C0) && !Q(cur, 0x2C0) && s[0x2C8] == cur[0x2C8] && s[0x2C9] == cur[0x2C9] && s[0x2CA] == cur[0x2CA] && !Q(s, 0x2E0) && !Q(cur, 0x2E0);
}
void Empty(Ring& r) { for (int i = 0; i < r.n; i++) if (i != r.open) Drop(r.b[i]); r.n = 0; r.open = -1; }
int New(char* mat)
{
    int i = freeList;
    if (i >= 0) freeList = ring[i].n;
    else
    {
        if (used == cap)
        {
            const int more = cap ? cap * 2 : 256; Ring* a = static_cast<Ring*>(HeapAlloc(GetProcessHeap(), 0, sizeof(Ring) * more)); if (!a) return -1;
            if (ring) { memcpy(a, ring, sizeof(Ring) * used); HeapFree(GetProcessHeap(), 0, ring); } ring = a; cap = more;
        }
        i = used++;
    }
    ring[i] = {}; ring[i].mat = mat; ring[i].open = -1; return i;
}
}

// 0 = the engine is the one this was written for; otherwise 1 + index of the first function that differs
extern "C" int __stdcall sf_mat_init(char* module)
{
    for (int i = 0; i < static_cast<int>(sizeof(CODE) / sizeof(CODE[0])); i++)
    {
        u64 h = 0xCBF29CE484222325ull; const unsigned char* p = reinterpret_cast<unsigned char*>(module) + CODE[i].rva; for (unsigned k = 0; k < CODE[i].size; k++) h = (h ^ p[k]) * 0x100000001B3ull;
        if (h != CODE[i].hash) return i + 1;
    }
    release = reinterpret_cast<Release>(module + 0x108050); return 0;
}

// before the game writes: object[i] is the managed Material, slot[i] what this function returned for it before (0 = nothing yet, -1 = leave it alone)
// Blocks of one ring were compared field by field when they joined. Since then nobody could write to them (the extra reference), and during the pass
// the game only sets a colour that is already there, so here only the sizes are looked at again. check: compare everything every time (test builds).
extern "C" void __stdcall sf_mat_ready(char* const* object, int* slot, int n, int cached, int check)
{
    enum { NONE, LEND, TURN, SKIP };
    for (int from = 0; from < n; from += 32)
    {
        const int m = n - from < 32 ? n - from : 32; char* mat[32]; char* cur[32]; char* to[32]; int act[32], pick[32];
        for (int i = 0; i < m; i++) { mat[i] = nullptr; const int s = slot[from + i]; if (s < 0) continue; mat[i] = P(object[from + i], cached); if (mat[i]) _mm_prefetch(mat[i] + 0xE0, _MM_HINT_T0); if (s) _mm_prefetch(reinterpret_cast<char*>(&ring[s - 1]), _MM_HINT_T0); }
        for (int i = 0; i < m; i++)
        {
            cur[i] = mat[i] ? P(mat[i], 0xE0) : nullptr; const int s = slot[from + i]; if (cur[i]) _mm_prefetch(cur[i], _MM_HINT_T0);
            if (s > 0) { const Ring& r = ring[s - 1]; for (int k = 0; k < r.n; k++) _mm_prefetch(r.b[k], _MM_HINT_T0); }
        }
        for (int i = 0; i < m; i++)
        {
            int& s = slot[from + i]; act[i] = SKIP; if (s < 0) continue;
            if (s && (!mat[i] || ring[s - 1].mat != mat[i])) { Ring& r = ring[s - 1]; Empty(r); if (mat[i]) r.mat = mat[i]; r.hit = r.miss = 0; } if (s) ring[s - 1].open = -2; if (!cur[i]) continue;
            if (!s) { if (*Refs(cur[i]) <= 1) { inPlace++; continue; } s = New(mat[i]) + 1; if (!s) continue; }
            Ring& r = ring[s - 1]; r.open = -1; int at = -1; for (int k = 0; k < r.n; k++) if (r.b[k] == cur[i]) at = k;
            if (at < 0)
            {
                if (r.n) { r.miss++; lost++; Empty(r); }                                           // somebody else wrote and the engine copied
                if (r.miss >= 8 && r.miss * 2 > r.hit) { r.open = -2; given++; continue; }          // happens all the time for this material: leave it to the engine
                if (*Refs(cur[i]) <= 1) { inPlace++; r.open = -2; continue; }
                Hold(cur[i]); r.b[0] = cur[i]; r.n = 1; copies++; continue;
            }
            pick[i] = at; if (*Refs(cur[i]) == 2) { act[i] = LEND; continue; }                     // the material and us: nobody is drawing with it
            int spare = -1; for (int k = 0; k < r.n; k++) if (k != at && *Refs(r.b[k]) == 1) { spare = k; break; }
            if (spare < 0) { if (r.n == BUFFERS) Empty(r); copies++; continue; }
            act[i] = TURN; pick[i] = spare; to[i] = r.b[spare];
            for (int o = 0x80; o <= 0x140; o += o == 0x80 ? 0x40 : 0x80) { _mm_prefetch(to[i] + o, _MM_HINT_T0); _mm_prefetch(cur[i] + o, _MM_HINT_T0); }
        }
        for (int i = 0; i < m; i++) if (act[i] == TURN) for (int o = 0, e = static_cast<int>(Q(cur[i], 0xC0)); o < e; o += 64) { _mm_prefetch(P(to[i], 0xB0) + o, _MM_HINT_T0); _mm_prefetch(P(cur[i], 0xB0) + o, _MM_HINT_T0); }
        for (int i = 0; i < m; i++)
        {
            if (act[i] == SKIP) continue; Ring& r = ring[slot[from + i] - 1];
            if (act[i] == LEND) { _InterlockedDecrement(Refs(cur[i])); r.open = pick[i]; inPlace++; continue; }
            char* t = to[i]; const char* c = cur[i]; bytes = Q(c, 0xC0);
            if (Q(t, 0x10) != Q(c, 0x10) || Q(t, 0x80) != Q(c, 0x80) || Q(t, 0xA0) != Q(c, 0xA0) || Q(t, 0xC0) != Q(c, 0xC0) || ((D(t, 0x178) ^ D(c, 0x178)) & 7) || (D(c, 0x178) & 4) || (check && !Alike(t, c))) { refused++; Empty(r); continue; }
            memcpy(P(t, 0xB0), reinterpret_cast<const void*>(Q(c, 0xB0)), static_cast<size_t>(bytes));
            P(mat[i], 0xE0) = t; _InterlockedDecrement(Refs(cur[i])); r.open = pick[i]; r.hit++; swaps++;       // our reference on t becomes the material's, the material's on the old one goes away (ours stays)
        }
    }
}

// after the game wrote: take the extra reference again, and remember a block the engine made in between
extern "C" void __stdcall sf_mat_seal(char* const* object, const int* slot, int n, int cached)
{
    for (int i = 0; i < n; i++)
    {
        if (slot[i] <= 0) continue; Ring& r = ring[slot[i] - 1]; if (r.open == -2) { r.open = -1; continue; }
        char* mat = P(object[i], cached); char* cur = mat ? P(mat, 0xE0) : nullptr;
        if (r.open >= 0 && r.b[r.open] != cur) { r.b[r.open] = r.b[--r.n]; lost++; }                 // the lent block left with the material's reference
        if (cur)
        {
            int at = -1; for (int k = 0; k < r.n; k++) if (r.b[k] == cur) at = k;
            if (at >= 0) { if (r.open == at) Hold(cur); }
            else if (r.n && r.n < BUFFERS)
            {
                for (int k = r.n - 1; k >= 0; k--) if (!Alike(r.b[k], cur)) { refused++; Drop(r.b[k]); r.b[k] = r.b[--r.n]; } else r.b[k][0x2F0] = 1;   // as in a fresh copy (streamed textures only)
                Hold(cur); r.b[r.n++] = cur;
            }
        }
        r.open = -1;
    }
}

extern "C" void __stdcall sf_mat_drop(int slot) { if (slot <= 0 || slot > used) return; Ring& r = ring[slot - 1]; Empty(r); r.mat = nullptr; r.n = freeList; freeList = slot - 1; }

extern "C" void __stdcall sf_mat_status(long long* out) { out[0] = swaps; out[1] = inPlace; out[2] = copies; out[3] = refused; out[4] = given; out[5] = lost; int live = 0; for (int i = freeList; i >= 0; i = ring[i].n) live++; out[6] = used - live; out[7] = bytes; }
