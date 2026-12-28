// StutterFix: moving tile colours (glow, blink) in one pass (2026-12-23).
// The game does this one tile at a time in managed code: scrFloor.Update -> FloorMeshRenderer.color -> Material::SetColor, about ten objects per
// tile, each found through the one before. Here many tiles are walked one level at a time so the waits for memory overlap, and the colour is stored
// where Material::SetColor stores it: the material's saved value (a node of a std::map), the block the renderer reads (SharedMaterialData) and the
// tile renderer's own managed copy. How far a tile is between its two colours is worked out by the managed side with the game's own expression.
// Anything but the plain case (block still held by the drawing side, value not there yet, keyword hashes out of date, somebody listening for changes)
// goes through the engine's Material::SetColor. Main thread only. The engine's code is checked with hashes before the first use.
#include <windows.h>
#include <intrin.h>
#include <string.h>
#include <xmmintrin.h>
#include <emmintrin.h>
#include "codeledger.h"

namespace {
typedef unsigned long long u64;
struct Range { unsigned rva, size; u64 hash; };
const Range CODE[] = {
    { 0x609700, 0x2E6, 0xF0CB612DB84B8F26ull },   // Material::SetColor
    { 0x5FC4A0, 0xD2, 0x6147FEDB498D7030ull },    // ShaderPropertySheet::SetVector
    { 0x60EB10, 0x10B, 0x54947253609A1212ull },   // Material::GetWritableSharedMaterialData
    { 0x6069C0, 0x129, 0xFEB2B1B96D35A9E2ull },   // Material::UpdateHashesOnPropertyChange
    { 0x557F0, 0x93, 0xAB0F3A2AA6231775ull },     // ShaderPropertySheet::FindPropertyIndex
    { 0x34E2A0, 0x113, 0xF0740742B9CB6992ull },   // AssetNotificationSystem::NotifyChange
    { 0x5FB7E0, 0xC5, 0xB0C03329A6A33CE6ull },    // GammaToActiveColorSpace
    { 0x60E1D0, 0x28E, 0x5EAFA3DECA184941ull },   // SharedMaterialData::SetShader
    { 0x107F20, 0xD0, 0xCE221BC150D8A564ull },    // PPtr -> object
    { 0x637A90, 0x70, 0xF1949278E90EC9C2ull },    // keywords::LocalKeywordState::IsEmpty
    { 0x12CB380, 0xC0, 0x6CD28B7099DB2C21ull },   // ReadWriteSpinLock::ReadLock
    { 0x6B1E0, 0x95, 0x9B43543EDDA7671Aull },     // SpriteRenderer.color =
    { 0x609D30, 0xDA, 0x2D3D0983986991F6ull },    // Material::SetFloat
    { 0x5FC3D0, 0xD0, 0xE79533E601AA0028ull },    // ShaderPropertySheet::SetFloat
};
enum { SET_COLOR = 0x609700, TO_ACTIVE = 0x5FB7E0, RESOLVE = 0x107F20, IS_EMPTY = 0x637A90, READ_LOCK = 0x12CB380, PAINT_SPRITE = 0x6B1E0, SET_FLOAT = 0x609D30, SPRITE_COLOR = 0x1EC, DISPATCHING = 0x2273129, LISTENERS = 0x2166680 };
typedef void(__fastcall* SetColor)(char*, int, const float*); typedef float*(__fastcall* ToActive)(float*, const float*);
char* module_; int why_[8]; int wide_ = -1;   // wide_: 1 = managed float arithmetic keeps double precision between the operations, 0 = rounds every operation
// Field offsets, filled in by the managed side in this order. T_: scrFloor, R_: FloorRenderer
enum { PTR, T_TYPE, T_ICON, T_STARTED, T_LOOK, T_SHIFT, T_SPAN, T_FROM, T_TO, R_MAT, R_COLOR, R_DRAW };

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline int I(const char* p, int o) { return *reinterpret_cast<const int*>(p + o); }
inline float F(const char* p, int o) { return *reinterpret_cast<const float*>(p + o); }
inline void Hint(const char* p) { _mm_prefetch(p, _MM_HINT_T0); }

// Color.Lerp(a, b, t)
inline void Blend(const float* a, const float* b, float t, float* o, int wide)
{
    if (t < 0) t = 0; else if (t > 1) t = 1;
    if (wide) for (int i = 0; i < 4; i++) o[i] = static_cast<float>(static_cast<double>(a[i]) + (static_cast<double>(b[i]) - static_cast<double>(a[i])) * static_cast<double>(t));
    else for (int i = 0; i < 4; i++) { const float d = b[i] - a[i]; const float m = d * t; o[i] = a[i] + m; }
}
char* Node(char* mat, int key, int map = 0x78)   // 0x78: saved colours, 0x58: saved numbers
{
    char* head = P(mat, map); char* best = head; char* at = P(head, 8);
    while (!at[0x19]) { if (I(at, 0x1C) >= key) { best = at; at = P(at, 0); } else at = P(at, 0x10); }
    return best[0x19] || key < I(best, 0x1C) || best == head ? nullptr : best;
}
// Material::UpdateHashesOnPropertyChange, for a block that asks for it (0x178, bit 0): the engine sets the shader the material already has once more, which
// does nothing when the block has it (unless branch state is still to be made), and then marks the block if the shader's lists name the property.
// Both answers depend on the shader and the property only, so they are found once per shader and batch, in the way the engine finds them.
struct Shade { int id; bool quiet, listed; char* shader; };
void Look(Shade& s, char* mat, int key)
{
    s.id = I(mat, 0x28); s.quiet = s.listed = false; s.shader = reinterpret_cast<char*(__fastcall*)(char*)>(module_ + RESOLVE)(mat + 0x28); if (!s.shader) return;
    s.quiet = reinterpret_cast<bool(__fastcall*)(char*)>(module_ + IS_EMPTY)(s.shader + 0x520);
    if (char* a = P(s.shader, 0x30))
    {
        char* lock = a + 0x580; reinterpret_cast<void(__fastcall*)(char*)>(module_ + READ_LOCK)(lock);
        for (const int* p = reinterpret_cast<const int*>(P(lock, 0x40)), *e = reinterpret_cast<const int*>(P(lock, 0x48)); p < e; p++) if (*p == key) { s.listed = true; break; }
        _InterlockedDecrement64(reinterpret_cast<volatile long long*>(lock)); if (s.listed) return;
    }
    const char* b = P(s.shader, 0x28); const int* p = reinterpret_cast<const int*>(P(b, 0x70)); for (long long i = 0, n = *reinterpret_cast<const long long*>(b + 0x80); i < n; i++) if (p[i] == key) { s.listed = true; return; }
}
int Index(const char* sheet, int key, int kind = 2)   // FindPropertyIndex(key, kind): 0 numbers, 2 colours
{
    const int* names = reinterpret_cast<const int*>(P(sheet, 0x10)); const long long from = *reinterpret_cast<const long long*>(sheet + 0x70 + 8 * kind), to = *reinterpret_cast<const long long*>(sheet + 0x78 + 8 * kind);
    static long long hints[64]; long long& hint = hints[key & 63]; if (hint >= from && hint < to && names[hint] == key) return static_cast<int>(hint);   // names of one kind are sorted and unique
    for (long long i = from; i < to; i++) if (names[i] == key) { hint = i; return static_cast<int>(i); }
    return -1;
}
enum { STEP = 32 };
struct Shades { Shade s[4]; int n; };
inline bool Quiet() { const char* sys = P(module_, LISTENERS); return !module_[DISPATCHING] && sys && I(sys, 0xB8) <= 0; }
// What a store will read, one level after the other for all of them
void Near(char* const* mat, int m, int key)
{
    const char* walk[STEP]; const char* data[STEP];
    for (int i = 0; i < m; i++) if (mat[i]) { Hint(mat[i] + 0x78); Hint(mat[i] + 0xD9); Hint(mat[i] + 0xE0); }
    for (int i = 0; i < m; i++) { walk[i] = data[i] = nullptr; if (!mat[i]) continue; walk[i] = P(mat[i], 0x78); Hint(walk[i] + 8); data[i] = P(mat[i], 0xE0); if (data[i]) { Hint(data[i]); Hint(data[i] + 0x70); Hint(data[i] + 0xB0); Hint(data[i] + 0xE0); Hint(data[i] + 0x120); Hint(data[i] + 0x178); } }
    for (int i = 0; i < m; i++) { if (walk[i]) { walk[i] = P(walk[i], 8); Hint(walk[i]); } if (data[i]) { Hint(P(data[i], 0x70)); Hint(P(data[i], 0x90)); Hint(P(data[i], 0xB0)); } }
    for (int level = 0; level < 5; level++) for (int i = 0; i < m; i++) if (walk[i]) { if (walk[i][0x19]) { walk[i] = nullptr; continue; } walk[i] = P(walk[i], I(walk[i], 0x1C) < key ? 0x10 : 0); Hint(walk[i]); }
}
// false: went through the engine's own function
inline bool Put(char* mat, const float* c, int key, bool plain, Shades& shades)
{
    char* s = P(mat, 0xE0); char* node = nullptr; int index = -1; const Shade* sh = nullptr; bool same = true;   // read here: an earlier store may have given the material another block
    if (plain && s && (s[0x178] & 1))
    {
        const int id = I(mat, 0x28); for (int k = 0; k < shades.n && k < 4; k++) if (shades.s[k].id == id) sh = &shades.s[k];
        if (!sh) { Shade& x = shades.s[shades.n++ & 3]; Look(x, mat, key); sh = &x; } if (!sh->shader) sh = nullptr; else same = P(s, 0x10) == sh->shader && (P(s, 0x160) || sh->quiet);
    }
    if (plain && s && same && I(s, 0xC) == 1 && (index = Index(s + 0x60, key)) >= 0 && (node = Node(mat, key)) != nullptr)
    {
        const unsigned char* d = reinterpret_cast<const unsigned char*>(P(s, 0x90)) + 8ll * index; const int place = (*reinterpret_cast<const int*>(d) & 0xFFFFFFF) + I(s, 0x120);
        if (place >= 0)
        {
            alignas(16) float room[4]; const float* v = c; if (d[6] & 1) v = reinterpret_cast<ToActive>(module_ + TO_ACTIVE)(room, c);
            memcpy(node + 0x20, c, 16); mat[0xD9] = 1; memcpy(P(s, 0xB0) + place, v, 16);
            if (sh) { mat[0xD8] = 1; if (sh->listed) *reinterpret_cast<int*>(s + 0x178) |= 4; } return true;
        }
    }
    why_[!plain ? (module_[DISPATCHING] ? 0 : 1) : !s ? 2 : I(s, 0xC) != 1 ? 3 : !same ? 4 : index < 0 ? 5 : !node ? 6 : 7]++;
    reinterpret_cast<SetColor>(module_ + SET_COLOR)(mat, key, c); return false;
}
}

// 0 = ready; otherwise 1 + index of the first engine function that differs, or 100 when neither way of rounding gives the managed results
// a, b: n colours each, t: n numbers, want: what the managed Color.Lerp gave
extern "C" int __stdcall sf_glow_init(char* module, const float* a, const float* b, const float* t, const float* want, int n)
{
    for (int i = 0; i < static_cast<int>(sizeof(CODE) / sizeof(CODE[0])); i++)
    {
        const u64 h = CodeHash(module + CODE[i].rva, CODE[i].size);
        if (h != CODE[i].hash) return i + 1;
    }
    wide_ = -1;
    for (int w = 0; w < 2 && wide_ < 0; w++)
    {
        int k = 0; for (; k < n; k++) { float o[4]; Blend(a + 4 * k, b + 4 * k, t[k], o, w); if (memcmp(o, want + 4 * k, 16)) break; }
        if (k == n) wide_ = w;
    }
    if (wide_ < 0) return 100;
    module_ = module; return 0;
}

// Which of the tiles have work this frame (the same question sf_tile_poll(late = 0) asks), split in two:
// plain ones (glow, blink, switch or rainbow on a mesh tile whose object is active): index into who, material into mat, time shift and length into shift/span, kind
// (TrackColorType, up to most) into kinds
// plain ones drawn as a sprite: the same, filled from the end of the arrays (room entries) backwards, SpriteRenderer instead of material; their number into flat
// the others: index (or ~index for a destroyed tile) into rest. Returns the number of plain mesh ones. type: class of mesh tile looks, of sprite tile looks, SpriteRenderer
extern "C" int __stdcall sf_glow_gather(const char* const* tile, const char* const* go, int n, const int* off, const char* const* type, int most, int room, int* who, const char** mat, float* shift, float* span, int* kinds, int* rest, int* restCount, int* flat)
{
    int count = 0, others = 0, sprites = 0; enum { STEP = 32 }; int at[STEP]; const char* look[STEP];
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; int k = 0;
        for (int i = 0; i < m; i++) { const char* t = tile[from + i]; Hint(t + off[PTR]); Hint(t + off[T_TYPE]); Hint(t + off[T_ICON]); Hint(t + off[T_STARTED]); }
        for (int i = 0; i < m; i++)
        {
            const char* t = tile[from + i]; if (!P(t, off[PTR])) { rest[others++] = ~(from + i); continue; }
            const int color = I(t, off[T_TYPE]), icon = I(t, off[T_ICON]); const bool moving = icon >= 19 && icon <= 22, started = t[off[T_STARTED]] != 0;
            if (color == 0 || color == 1) { if (moving || !started) rest[others++] = from + i; continue; }
            if (color < 2 || color > most || moving || !started) { rest[others++] = from + i; continue; }
            Hint(go[from + i] + 0x47); Hint(t + off[T_LOOK]); Hint(t + off[T_SHIFT]); Hint(t + off[T_SPAN]); Hint(t + off[T_FROM]); Hint(t + off[T_TO] + 15); at[k++] = from + i;
        }
        for (int j = 0; j < k; j++) { look[j] = P(tile[at[j]], off[T_LOOK]); if (look[j]) { Hint(look[j]); Hint(look[j] + off[R_MAT]); Hint(look[j] + off[R_DRAW]); Hint(look[j] + off[R_COLOR]); } }
        for (int j = 0; j < k; j++)
        {
            const char* t = tile[at[j]]; const char* x = look[j]; const unsigned char on = static_cast<unsigned char>(go[at[j]][0x47]); const char* c = x ? P(x, 0) : nullptr; const bool leaf = c && c == type[1]; const char* a = !c ? nullptr : leaf ? P(x, off[R_DRAW]) : c == type[0] ? P(x, off[R_MAT]) : nullptr; if (leaf && a && P(a, 0) != type[2]) a = nullptr;
            if (on == 0) continue;                                                        // the engine does not call scripts of inactive objects
            if (on == 0xFF || !a) { rest[others++] = at[j]; continue; }
            Hint(a + off[PTR]); const int e = leaf ? room - ++sprites : count++; who[e] = at[j]; mat[e] = a; shift[e] = F(t, off[T_SHIFT]); span[e] = F(t, off[T_SPAN]); kinds[e] = I(t, off[T_TYPE]);
        }
    }
    *restCount = others; *flat = sprites; return count;
}

// Material::GetColor for the rainbow tiles (their next colour comes from the present one). known[i] = 0: ask the engine
extern "C" void __stdcall sf_glow_now(char* const* object, const int* kinds, int n, int ptr, int key, float (*color)[4], unsigned char* known)
{
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; char* mat[STEP]; int any = 0;
        for (int i = 0; i < m; i++) { known[from + i] = 0; mat[i] = kinds[from + i] == 5 ? P(object[from + i], ptr) : nullptr; any |= mat[i] != nullptr; }
        if (!any) continue; Near(mat, m, key);
        for (int i = 0; i < m; i++)
        {
            const char* s = mat[i] ? P(mat[i], 0xE0) : nullptr; const int index = s ? Index(s + 0x60, key) : -1; if (index < 0) continue;
            const unsigned char* d = reinterpret_cast<const unsigned char*>(P(s, 0x90)) + 8ll * index; const int place = (*reinterpret_cast<const int*>(d) & 0xFFFFFFF) + I(s, 0x120); if (place < 0 || d[6] & 1) continue;
            memcpy(color[from + i], P(s, 0xB0) + place, 16); known[from + i] = 1;
        }
    }
}

// amount[i]: how far tile[who[i]] is between its two colours; for switch and rainbow (kinds >= 4) the colour itself is in given. Returns how many went through the engine's own function; done[i] = 0 for a tile that was not touched.
extern "C" int __stdcall sf_glow_apply(char* const* tile, const int* who, char* const* object, const float* amount, const int* kinds, const float (*given)[4], int n, const int* off, int key, unsigned char* done)
{
    int slow = 0; const bool plain = Quiet(); Shades shades; shades.n = 0;
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; char* mat[STEP];
        for (int i = 0; i < m; i++) mat[i] = P(object[from + i], off[PTR]);
        Near(mat, m, key);
        for (int i = 0; i < m; i++)
        {
            done[from + i] = 0; char* t = tile[who[from + i]]; char* look = P(t, off[T_LOOK]); const float a = amount[from + i]; if (!mat[i] || a != a) continue;
            alignas(16) float c[4]; if (kinds[from + i] >= 4) memcpy(c, given[from + i], 16); else Blend(reinterpret_cast<const float*>(t + off[T_FROM]), reinterpret_cast<const float*>(t + off[T_TO]), a, c, wide_); if (c[0] != c[0] || c[1] != c[1] || c[2] != c[2] || c[3] != c[3]) continue;
            done[from + i] = 1; if (!Put(mat[i], c, key, plain, shades)) slow++; memcpy(look + off[R_COLOR], c, 16);
        }
    }
    return slow;
}

// Material::SetFloat, the plain case as in Put; false: went through the engine's own function
static bool PutNumber(char* mat, float v, int key, bool plain, Shades& shades)
{
    char* s = P(mat, 0xE0); char* node = nullptr; int index = -1; const Shade* sh = nullptr; bool same = true;
    if (plain && s && (s[0x178] & 1))
    {
        const int id = I(mat, 0x28); for (int k = 0; k < shades.n && k < 4; k++) if (shades.s[k].id == id) sh = &shades.s[k];
        if (!sh) { Shade& x = shades.s[shades.n++ & 3]; Look(x, mat, key); sh = &x; } if (!sh->shader) sh = nullptr; else same = P(s, 0x10) == sh->shader && (P(s, 0x160) || sh->quiet);
    }
    if (plain && s && same && I(s, 0xC) == 1 && (index = Index(s + 0x60, key, 0)) >= 0 && (node = Node(mat, key, 0x58)) != nullptr)
    {
        const unsigned char* d = reinterpret_cast<const unsigned char*>(P(s, 0x90)) + 8ll * index; const int place = (*reinterpret_cast<const int*>(d) & 0xFFFFFFF) + I(s, 0x110);
        if (place >= 0 && !(d[6] & 1))
        {
            memcpy(node + 0x20, &v, 4); mat[0xD9] = 1; memcpy(P(s, 0xB0) + place, &v, 4);
            if (sh) { mat[0xD8] = 1; if (sh->listed) *reinterpret_cast<int*>(s + 0x178) |= 4; } return true;
        }
    }
    reinterpret_cast<void(__fastcall*)(char*, int, float)>(module_ + SET_FLOAT)(mat, key, v); return false;
}

// scrFloor.LateUpdate for tiles whose opacity or glow is not that of the last frame, in the plain case: a mesh tile whose place nobody needs (no multi-planet line), without
// extra planets. The game sets the material's alpha, the icon's colour and the colour of two sprites, each through several managed and engine layers (1.7 us a tile).
// done[i]: 0 = left to the game's function, 1 = only the glow, 2 = opacity. place and scale of the last frame must be 0: then nothing reads the transform (FloorLateFix).
enum { A_NEXT, A_LINE, A_OPACITY, A_OPACITY_LAST, A_GLOW, A_GLOW_LAST, A_HOLD, A_PLANETS, A_COUNT, A_TOP, A_EDGE, A_EDGED, A_FAKE, A_PLACE, A_SCALE, A_TWEEN, A_FADING, A_GLOWING };
extern "C" int __stdcall sf_glow_fade(char* const* tile, const char* const* go, int n, const int* off, const int* o, const char* type, int paused, int alpha, int icon, unsigned char* done)
{
    int count = 0; const bool plain = Quiet(); Shades one, two; one.n = two.n = 0; typedef void(__fastcall* Paint)(char*, const float*); const Paint sprite = reinterpret_cast<Paint>(module_ + PAINT_SPRITE);
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; char *mat[STEP], *top[STEP], *edge[STEP];
        for (int i = 0; i < m; i++)
        {
            char* t = tile[from + i]; const char* x = P(t, off[T_LOOK]); done[from + i] = 0; mat[i] = nullptr; const char* list = P(t, o[A_PLANETS]);
            if (!go[from + i] || go[from + i][0x47] != 1 || !P(t, off[PTR]) || !x || P(x, 0) != type || P(t, o[A_LINE]) || !list || I(list, o[A_COUNT]) != 0) continue;
            const char* next = P(t, o[A_NEXT]); if ((!next || !P(next, off[PTR])) && I(t, o[A_HOLD]) != -1) continue;
            if (F(t, o[A_PLACE]) != 0 || F(t, o[A_PLACE] + 4) != 0 || F(t, o[A_PLACE] + 8) != 0 || F(t, o[A_SCALE]) != 0 || F(t, o[A_SCALE] + 4) != 0 || F(t, o[A_SCALE] + 8) != 0) continue;
            const char* a = P(x, off[R_MAT]); top[i] = P(t, o[A_TOP]); edge[i] = P(t, o[A_EDGE]); if (!a || !top[i]) continue; mat[i] = P(a, off[PTR]); top[i] = P(top[i], off[PTR]); edge[i] = edge[i] ? P(edge[i], off[PTR]) : nullptr;
            if (!mat[i] || !top[i]) { mat[i] = nullptr; continue; }
            Hint(mat[i] + 0x58); _m_prefetchw(top[i] + SPRITE_COLOR); if (edge[i]) _m_prefetchw(edge[i] + SPRITE_COLOR);
        }
        Near(mat, m, icon);
        for (int i = 0; i < m; i++)
        {
            if (!mat[i]) continue; char* t = tile[from + i]; const float now = F(t, o[A_OPACITY]), glow = F(t, o[A_GLOW]); if (now != now || glow != glow) continue;
            const bool fading = F(t, o[A_OPACITY_LAST]) != now, glowing = F(t, o[A_GLOW_LAST]) != glow, fake = t[o[A_FAKE]] != 0;
            if (fading) { PutNumber(mat[i], now, alpha, plain, one); if (!paused) { alignas(16) const float c[4] = { 1, 1, 1, now }; Put(mat[i], c, icon, plain, two); } }
            if (fading ? !fake : glowing)
            {
                alignas(16) const float c[4] = { 1, 1, 1, wide_ ? static_cast<float>(static_cast<double>(now) * static_cast<double>(glow) * static_cast<double>(0.8f)) : now * glow * 0.8f };
                if (memcmp(top[i] + SPRITE_COLOR, c, 16)) sprite(top[i], c);
            }
            if (fading && edge[i]) { alignas(16) const float c[4] = { 1, 1, 1, t[o[A_EDGED]] ? now : 0.0f }; if (memcmp(edge[i] + SPRITE_COLOR, c, 16)) sprite(edge[i], c); }
            t[o[A_TWEEN]] = 0; t[o[A_FADING]] = fading; t[o[A_GLOWING]] = glowing; memcpy(t + o[A_OPACITY_LAST], &now, 4); memcpy(t + o[A_GLOW_LAST], &glow, 4); done[from + i] = fading ? 2 : 1; count++;
        }
    }
    return count;
}

// test builds: what the function above leaves behind for one tile
extern "C" void __stdcall sf_glow_fadepeek(char* mat, char* top, char* edge, int alpha, int icon, int* out)
{
    memset(out, 0, 80); char* s = P(mat, 0xE0); const char* a = Node(mat, alpha, 0x58); if (a) memcpy(out, a + 0x20, 4); const char* b = Node(mat, icon); if (b) memcpy(out + 1, b + 0x20, 16);
    const int x = s ? Index(s + 0x60, alpha, 0) : -1, y = s ? Index(s + 0x60, icon) : -1;
    if (x >= 0) memcpy(out + 5, P(s, 0xB0) + (I(P(s, 0x90) + 8ll * x, 0) & 0xFFFFFFF) + I(s, 0x110), 4); if (y >= 0) memcpy(out + 6, P(s, 0xB0) + (I(P(s, 0x90) + 8ll * y, 0) & 0xFFFFFFF) + I(s, 0x120), 16);
    if (top) memcpy(out + 10, top + SPRITE_COLOR, 16); if (edge) memcpy(out + 14, edge + SPRITE_COLOR, 16); out[18] = mat[0xD8] | mat[0xD9] << 8; out[19] = s ? I(s, 0x178) : 0;
}

// The same for tiles drawn as a sprite. now: only read the present colour of the rainbow ones into given
extern "C" void __stdcall sf_glow_flat(char* const* tile, const int* who, char* const* object, const float* amount, const int* kinds, float (*given)[4], int n, const int* off, int now, unsigned char* done)
{
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; char* s[STEP];
        for (int i = 0; i < m; i++) { s[i] = P(object[from + i], off[PTR]); if (s[i]) _m_prefetchw(s[i] + SPRITE_COLOR); }
        if (now) { for (int i = 0; i < m; i++) if (s[i] && kinds[from + i] == 5) memcpy(given[from + i], s[i] + SPRITE_COLOR, 16); continue; }
        for (int i = 0; i < m; i++)
        {
            done[from + i] = 0; const char* t = tile[who[from + i]]; const float a = amount[from + i]; if (!s[i] || a != a) continue;
            alignas(16) float c[4]; if (kinds[from + i] >= 4) memcpy(c, given[from + i], 16); else Blend(reinterpret_cast<const float*>(t + off[T_FROM]), reinterpret_cast<const float*>(t + off[T_TO]), a, c, wide_); if (c[0] != c[0] || c[1] != c[1] || c[2] != c[2] || c[3] != c[3]) continue;
            done[from + i] = 1; if (memcmp(s[i] + SPRITE_COLOR, c, 16)) reinterpret_cast<void(__fastcall*)(char*, const float*)>(module_ + PAINT_SPRITE)(s[i], c);
        }
    }
}

// scrFloor.SetColor for up to 32 mesh tiles (animstep.cpp): look = tile renderers with a living material, color = 16-byte aligned. ptr, mat, cached, plain: field offsets
int glow_paint(char* const* look, const float (*color)[4], int n, int ptr, int material, int cached, int unselected, int key)
{
    char* mat[STEP]; if (n > STEP) return -1; for (int i = 0; i < n; i++) mat[i] = P(P(look[i], material), ptr);
    Near(mat, n, key); int slow = 0; const bool plain = Quiet(); Shades shades; shades.n = 0;
    for (int i = 0; i < n; i++) { if (!Put(mat[i], color[i], key, plain, shades)) slow++; memcpy(look[i] + cached, color[i], 16); memcpy(look[i] + unselected, color[i], 16); }
    return slow;
}

// why a write went through the engine: change tracking on, somebody listens, no block, block shared, hashes out of date, no such value, not saved, odd place
extern "C" void __stdcall sf_glow_why(int* out) { memcpy(out, why_, sizeof(why_)); }

// test builds: everything a colour write leaves behind (saved value, value for drawing, the flags next to them)
extern "C" void __stdcall sf_glow_peek(char* mat, int key, int* out)
{
    memset(out, 0, 48); char* node = Node(mat, key); if (node) memcpy(out, node + 0x20, 16); char* s = P(mat, 0xE0); const int i = s ? Index(s + 0x60, key) : -1;
    if (i >= 0) memcpy(out + 4, P(s, 0xB0) + (I(P(s, 0x90) + 8ll * i, 0) & 0xFFFFFFF) + I(s, 0x120), 16);
    out[8] = I(mat, 0xD8); out[9] = s ? I(s, 0x178) : 0; out[10] = s ? I(s, 0xC) : 0; out[11] = I(mat, 0xC);
}
