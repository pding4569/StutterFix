// StutterFix: one frame of the running decoration and tile animations in one pass (2026-12-23).
// The managed loops (DecoAnim, FloorAnim) advance one record at a time: record -> decoration -> image, screen place, child -> engine objects, each found through
// the one before and each a separate trip into the engine; the easing is worked out again for every tile although hundreds of them share the same clock.
// Here each different easing of the frame is worked out once: at the first record that needs one the walk stops, the managed side fills it in with the game's own
// easing code, and the walk goes on. The records are walked in their order, with exactly the memory each kind of animation needs on its way (most of the time of
// this pass was waiting for memory: 2,600 records and their decorations do not fit in the near caches). The arithmetic and the order of the writes are those of the managed code, and the engine is written
// through its own functions. At the first record that is not the plain case (start, end, a decoration that is hidden or special) the walk stops, the managed
// code does that one, and the walk goes on after it. Main thread only.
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
    { 0xCD210, 0x30, 0x76833F6CA91B3629ull },   // Transform.position get
    { 0xCD280, 0x27, 0x6D944B491A7E0919ull },   // Transform.localPosition get
    { 0xCD2B0, 0x3C, 0x17B76C1DE60AA023ull },   // Transform.localPosition set
    { 0xCD240, 0x3C, 0xC246BAB9FDAC07F1ull },   // Transform.position set
    { 0xCD380, 0x3C, 0x4EC1DDAB9A4E968Full },   // Transform.rotation set
    { 0xCD4A0, 0x30, 0x2FF5D64EF1D19E3Eull },   // Transform.localScale get
    { 0xCD4D0, 0x3C, 0x161FDB6EDD15C70Eull },   // Transform.localScale set
    { 0x6B1E0, 0x95, 0x9B43543EDDA7671Aull },   // SpriteRenderer.color set
    { 0xB3C20, 0x28, 0x65BBEDB97A7AAECBull },   // Quaternion.Internal_FromEulerRad
};
enum { GET_POSITION = 0xCD210, GET_LOCAL = 0xCD280, SET_LOCAL = 0xCD2B0, SET_POSITION = 0xCD240, SET_ROTATION = 0xCD380, GET_SCALE = 0xCD4A0, SET_SCALE = 0xCD4D0, SET_COLOR = 0x6B1E0, EULER = 0xB3C20 };
typedef void(__fastcall* Get)(void*, float*); typedef void(__fastcall* Set)(void*, const float*); typedef void(__fastcall* Euler)(const float*, float*);
char* module_;

// Field offsets, filled in by the managed side in this order. The first block has the same meaning for both kinds of records.
enum { PTR, R_KEY, R_DUR, R_POS, R_STARTED, R_RUNNING, R_STEPPED, R_EASE, R_OVER, R_PERIOD, R_FS, R_FC, R_FL, R_VS, R_VC, R_VL, COMMON };
enum { R_DECO = COMMON, R_CS, R_CC, R_CL, D_HITBOX, D_MASKING, D_SHOWN, D_SHADE, D_STICK, D_PLACE, D_SHIFT, D_CROP, D_ANGLE, D_COLOR, D_OPACITY, D_SIZE, D_FACTOR, D_IMAGE, D_PARALLAX, D_CHILD, D_PLACING, D_SPRITE,
    P_CLAMP, P_REL, D_HOST, H_OPACITY, P_WIDE, P_HIGH, D_OFFSET, D_LINES };
enum { R_TILE = COMMON, R_MOVER, R_TCS, R_TCC, R_TCL, T_TURN, T_OPACITY, T_LOOK, T_AREA, L_MAT, L_COLOR, L_PLAIN };   // L_: the tile's renderer
enum { X = 1, Y = 2, PIVOT_X = 3, PIVOT_Y = 4, TURN = 5, SCALE_X = 7, SCALE_Y = 8, COLOR = 9, OPACITY = 10, SPREAD = 11, OFFSET_X = 12, OFFSET_Y = 13 };   // DecoAnim.Rec.Key
enum { TILE_X, TILE_Y, TILE_TURN, TILE_SCALE_X, TILE_SCALE_Y, TILE_OPACITY, TILE_COLOR };         // FloorAnim.Rec.Key
struct Ask { int ease; float to, dur, over, period, value; };
struct Frame { u64 visual, mesh; float td; int linear, wide, mask, camera, cameraAspect, dirty, touched, pairs, steps, ahead, stop, run, paint, key, asked, dead, spread, fetched, veil, veiled, room, pad; };   // run: how many records from the stop on are better left to the managed code in one go

static_assert(sizeof(Ask) == 24 && sizeof(Frame) == 112, "AnimStep.cs");
inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline int I(const char* p, int o) { return *reinterpret_cast<const int*>(p + o); }
inline unsigned char B(const char* p, int o) { return *reinterpret_cast<const unsigned char*>(p + o); }
inline float F(const char* p, int o) { return *reinterpret_cast<const float*>(p + o); }
inline void W(char* p, int o, float v) { *reinterpret_cast<float*>(p + o) = v; }
inline void Hint(const char* p) { _mm_prefetch(p, _MM_HINT_T0); }
inline void Own(const char* p) { _m_prefetchw(const_cast<char*>(p)); }
// start + change * e, rounded like the managed code
inline float Mix(float start, float change, float e, int wide)
{
    if (wide) return static_cast<float>(static_cast<double>(start) + static_cast<double>(change) * static_cast<double>(e));
    const float m = change * e; return start + m;
}

// The easings of this frame, found by their exact inputs
struct Known { int ask; unsigned stamp; };
enum { TABLE = 4096, ASKS = 1024, NEED = 10 }; Known known_[TABLE]; unsigned stamp_;
inline bool Same(const Ask& a, int ease, float to, const float* t) { return a.ease == ease && !memcmp(&a.to, &to, 4) && !memcmp(&a.dur, t, 12); }
inline unsigned Slot(int ease, float to, const float* t)
{
    unsigned b[4]; memcpy(b, &to, 4); memcpy(b + 1, t, 12); unsigned h = static_cast<unsigned>(ease) * 0x9E3779B1u;
    for (int k = 0; k < 4; k++) h = (h ^ b[k]) * 0x85EBCA6Bu ^ (h >> 15); return (h ^ (h >> 13)) & (TABLE - 1);
}
inline int Find(const Ask* asks, int ease, float to, const float* t, unsigned* where)
{
    unsigned s = Slot(ease, to, t); for (int k = 0; k < 16; k++, s = (s + 1) & (TABLE - 1)) { if (known_[s].stamp != stamp_) { *where = s; return -1; } if (Same(asks[known_[s].ask], ease, to, t)) return known_[s].ask; }
    *where = TABLE; return -1;
}
struct Easing
{
    Ask* asks; Frame* f; int last;
    // false: not known. With f->stop = NEED the managed code fills in asks[f->asked - 1] and comes back to the same record; with 4 it does the record itself
    bool Value(const char* r, const int* o, float to, float dur, int linear, float* e)
    {
        const int ease = I(r, o[R_EASE]); if (ease == linear) { *e = to / dur; return true; }
        const float t[3] = { dur, F(r, o[R_OVER]), F(r, o[R_PERIOD]) }; if (last >= 0 && Same(asks[last], ease, to, t)) { *e = asks[last].value; return true; }
        unsigned w; const int k = Find(asks, ease, to, t, &w); if (k >= 0) { last = k; *e = asks[k].value; return true; }
        if (w == TABLE || f->asked == ASKS) { f->stop = 4; return false; }
        Ask& a = asks[f->asked]; a.ease = ease; a.to = to; a.dur = t[0]; a.over = t[1]; a.period = t[2]; a.value = 0; known_[w].ask = f->asked++; known_[w].stamp = stamp_; f->stop = NEED; return false;
    }
};

void Fresh(Frame* f) { if (f->asked >= 0) return; f->asked = 0; if (++stamp_ == 0) { memset(known_, 0, sizeof(known_)); stamp_ = 1; } }   // the first call of this frame

// The 16-byte pieces of an object that are needed, in order: objects start at multiples of 16, so the cache lines they fall in are known only per object
struct Pieces
{
    int n, at[28];
    void Add(int off, int size)
    {
        for (int p = off & ~15; p < off + size; p += 16) { int k = 0; while (k < n && at[k] < p) k++; if ((k < n && at[k] == p) || n == 28) continue; for (int j = n++; j > k; j--) at[j] = at[j - 1]; at[k] = p; }
    }
    template <bool OWN> void Fetch(const char* q) const
    {
        u64 last = 0; for (int k = 0; k < n; k++) { const u64 a = reinterpret_cast<u64>(q + at[k]) >> 6; if (a == last) continue; last = a; if (OWN) Own(q + at[k]); else Hint(q + at[k]); }
    }
};
enum { PAINT = 1, SIZE = 2, ANGLE = 4, PLACE = 8, WIDTH = 16, SHOVE = 32, KINDS = 64 };
Pieces deco_[KINDS], decoRec_, decoRecColor_, tileRec_, tileRecColor_, tile_[2]; const int *decoFor_, *tileFor_;   // which fields they were made from
void Records(const int* o, int size, int colorFrom, Pieces* all, Pieces* color)
{
    all->n = color->n = 0; const int four[] = { R_KEY, R_DUR, R_POS, R_EASE, R_OVER, R_PERIOD, R_FS, R_FC, R_FL }, one[] = { R_STARTED, R_RUNNING, R_STEPPED };
    for (int x : four) all->Add(o[x], 4); for (int x : one) all->Add(o[x], 1); for (int x = R_VS; x <= R_VL; x++) all->Add(o[x], size); for (int x = 0; x < 3; x++) color->Add(o[colorFrom + x], 16);
}
void DecoPieces(const int* o)
{
    if (decoFor_ == o) return; decoFor_ = o; Records(o, 8, R_CS, &decoRec_, &decoRecColor_); decoRec_.Add(o[R_DECO], 8);
    for (int kind = 0; kind < KINDS; kind++)
    {
        Pieces& p = deco_[kind]; p.n = 0; if (kind & (PLACE | WIDTH)) p.Add(o[D_PARALLAX], 8); if (!(kind & ~WIDTH)) continue;
        p.Add(0, 8); p.Add(o[PTR], 8); p.Add(o[D_SHOWN], 1); p.Add(o[D_SHADE], 16); if (kind & SHOVE) p.Add(o[D_OFFSET], 8); if (kind & (SIZE | ANGLE | PLACE | SHOVE)) { p.Add(o[D_HITBOX], 4); p.Add(o[D_MASKING], 4); }
        if (kind & PAINT) { p.Add(o[D_STICK], 1); p.Add(o[D_COLOR], 16); p.Add(o[D_OPACITY], 4); p.Add(o[D_SPRITE], 8); } if (kind & SIZE) p.Add(o[D_SIZE], 8); if (kind & ANGLE) p.Add(o[D_ANGLE], 4);
        if (kind & PLACE) { p.Add(o[D_PLACE], 8); p.Add(o[D_SHIFT], 8); p.Add(o[D_CROP], 8); p.Add(o[D_FACTOR], 4); p.Add(o[D_IMAGE], 8); p.Add(o[D_CHILD], 8); p.Add(o[D_PLACING], 4); }
    }
}
void TilePieces(const int* o)
{
    if (tileFor_ == o) return; tileFor_ = o; Records(o, 12, R_TCS, &tileRec_, &tileRecColor_); tileRec_.Add(o[R_TILE], 8); tileRec_.Add(o[R_MOVER], 8);
    tile_[0].n = tile_[1].n = 0; tile_[0].Add(o[T_TURN], 12); tile_[0].Add(o[T_OPACITY], 4); tile_[1].Add(o[T_LOOK], 8); tile_[1].Add(o[T_AREA], 8);
}
inline int Kind(int key) { static const unsigned char kind[14] = { 0, PLACE, PLACE, PLACE, PLACE, ANGLE, 0, SIZE, SIZE, PAINT, PAINT, WIDTH, SHOVE, SHOVE }; return static_cast<unsigned>(key) < 14 ? kind[key] : 0; }
// The records of this block and the next one: the next ones are then here when their turn comes
inline void Come(char* const* item, int i, int n, int block, Frame* f, const Pieces& rec) { int j = f->fetched > i ? f->fetched : i; const int end = n - i < 2 * block ? n : i + 2 * block; for (; j < end; j++) if (item[j]) rec.Fetch<false>(item[j]); f->fetched = j; }

void Trees(const char** t, int n)   // t: engine transforms whose first lines are on their way
{
    int at[64];
    for (int i = 0; i < n; i++) if (t[i]) { at[i] = I(t[i], 0x30); t[i] = P(t[i], 0x28); if (t[i]) { Hint(t[i]); Hint(t[i] + 0x40); } }
    for (int i = 0; i < n; i++) if (t[i])
    {
        const char* h = t[i]; const long long k = at[i]; Own(P(h, 0x18) + 48 * k); Own(P(h, 0x18) + 48 * k + 47); Hint(P(h, 0x20) + 4 * k); Hint(P(h, 0x28) + 4 * k); Own(P(h, 0x48) + 8 * k); Hint(P(h, 0x50) + 8 * k);
        if (P(h, 0x68)) Hint(P(h, 0x68) + k);
    }
}
}

extern "C" int __stdcall sf_step_init(char* module)
{
    for (int i = 0; i < static_cast<int>(sizeof(CODE) / sizeof(CODE[0])); i++)
    {
        const u64 h = CodeHash(module + CODE[i].rva, CODE[i].size);
        if (h != CODE[i].hash) return i + 1;
    }
    module_ = module; return 0;
}

// Lists the easings the coming walk needs, each once. Returns how many (value is for the managed side to fill in).
// The decorations (as sf_step_decos listed them) that are not visible now: LateUpdate has not placed those
extern "C" int __stdcall sf_step_unseen(char* const* deco, int n, const int* o, int* out)
{
    o++; int k = 0; for (int i = 0; i < n; i++)
    {
        if (i + 12 < n) { Hint(deco[i + 12] + o[D_SHOWN]); Hint(deco[i + 12] + o[D_SHADE] + 12); Hint(deco[i + 12] + o[PTR]); }
        const char* d = deco[i]; if (P(d, o[PTR]) && (!B(d, o[D_SHOWN]) || F(d, o[D_SHADE] + 12) == 0.0f)) out[k++] = i;
    }
    return k;
}

// Decorations. Returns the place of the first record left to the managed code, n when there is none. touched: decorations whose place, angle or size changed (LateUpdate
// puts them into the engine). dead: places of the records that have ended.
// A decoration that is not shown only gets its values (f->veil & 2): the managed side puts them into the engine at the moment it is shown. Those are listed from the end of
// touched (f->room places long) towards the front. f->veil & 1: the shift of the image inside the decoration and the parallax offset too; & 4: colours that stay at alpha 0.
extern "C" int __stdcall sf_step_decos(char* const* item, int from, int n, const int* o, Ask* asks, Frame* f, char** touched, int* dead)
{
    enum { BLOCK = 48 }; if (!module_) return from; o++; DecoPieces(o); Fresh(f);
    const float td = f->td; const int wide = f->wide; const Set color = reinterpret_cast<Set>(module_ + SET_COLOR); Easing easing = { asks, f, -1 }; const char *before = nullptr, *veiled = nullptr;
    int i = from, moved = f->touched;
    for (; i < n; )
    {
        if (i >= f->ahead)
        {
            const int m = n - i < BLOCK ? n - i : BLOCK; const char *d[BLOCK], *c[BLOCK], *s[BLOCK]; int g[BLOCK], at[BLOCK], k = 0; f->ahead = i + m; Come(item, i, n, BLOCK, f, decoRec_);
            for (int j = 0; j < m; j++)
            {
                const char* r = item[i + j]; if (!r) continue; const char* q = P(r, o[R_DECO]); const int key = I(r, o[R_KEY]), kind = Kind(key); if (key == COLOR) decoRecColor_.Fetch<false>(r); if (!q) continue;
                if (k && d[k - 1] == q) g[k - 1] |= kind; else { d[k] = q; g[k++] = kind; }
            }
            for (int j = 0; j < k; j++) deco_[g[j]].Fetch<true>(d[j]);
            for (int j = 0; j < k; j++)
            {
                c[j] = g[j] & PLACE ? P(d[j], o[D_CHILD]) : nullptr; s[j] = g[j] & PAINT ? P(d[j], o[D_SPRITE]) : nullptr; if (c[j]) Hint(c[j] + o[PTR]); if (s[j]) Hint(s[j] + o[PTR]);
                if (g[j] & (PLACE | WIDTH)) if (const char* p = P(d[j], o[D_PARALLAX])) { if (g[j] & PLACE) { Own(p + o[P_REL]); Hint(p + o[PTR]); } if (g[j] & WIDTH) Own(p + o[P_WIDE]); }
            }
            for (int j = 0; j < k; j++) { if (c[j]) { c[j] = P(c[j], o[PTR]); if (c[j]) Hint(c[j] + 0x28); } if (s[j]) { s[j] = P(s[j], o[PTR]); if (s[j]) { Own(s[j] + 0x1EC); Hint(s[j] + 0x138); Hint(s[j] + 0xC); } } }
            for (int j = 0; j < k; j++) if (c[j]) { at[j] = I(c[j], 0x30); c[j] = P(c[j], 0x28); if (c[j]) Hint(c[j]); }
            for (int j = 0; j < k; j++) if (c[j]) Hint(P(c[j], 0x18) + 48 * static_cast<long long>(at[j]));
        }
        char* r = item[i]; if (!B(r, o[R_RUNNING])) { f->dirty = 1; dead[f->dead++] = i; i++; continue; }
        if (!B(r, o[R_STARTED])) { f->stop = 1; break; }
        const float dur = F(r, o[R_DUR]), to = F(r, o[R_POS]) + td; if (!(to < dur)) { f->stop = 2; break; }
        char* d = P(r, o[R_DECO]); const int key = I(r, o[R_KEY]); float e;
        if (key == SPREAD)   // how far it follows the camera: only a number, for hidden ones too
        {
            char* p = d && f->spread ? P(d, o[D_PARALLAX]) : nullptr; if (!p) { f->stop = 9; break; } if (!easing.Value(r, o, to, dur, f->linear, &e)) break;
            const float w = Mix(F(r, o[R_VS]), F(r, o[R_VC]), e, wide), h = Mix(F(r, o[R_VS] + 4), F(r, o[R_VC] + 4), e, wide);
            W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; W(r, o[R_VL], w); W(r, o[R_VL] + 4, h); W(p, o[P_WIDE], w); W(p, o[P_HIGH], h); i++; f->steps++; continue;
        }
        if (!d || *reinterpret_cast<const u64*>(d) != f->visual || !P(d, o[PTR])) { f->stop = 3; break; }
        const bool shown = B(d, o[D_SHOWN]) != 0; const float seen = F(d, o[D_SHADE] + 12); bool faint = false;
        if (!shown || !(seen > 0.0f))
        {
            const bool paint = key == COLOR || key == OPACITY; const char *sprite = P(d, o[D_SPRITE]), *p = P(d, o[D_PARALLAX]); sprite = sprite ? P(sprite, o[PTR]) : nullptr;
            const bool off = sprite && B(sprite, 0x138); if (!(f->veil & (paint ? 4 : 2)) || !sprite || (shown && !off) || (paint ? seen < 0.0f || off != (seen == 0.0f) : off != (seen <= 0.0f)) || !(paint || (I(d, o[D_HITBOX]) == 0 && I(d, o[D_MASKING]) != f->mask && p && P(p, o[PTR])))) { f->stop = 3; break; }
            if (!paint)
            {
                if (key == SPREAD || key < X || key > OFFSET_Y) { f->stop = 9; break; } if (!easing.Value(r, o, to, dur, f->linear, &e)) break;
                if (key == SCALE_X || key == SCALE_Y)
                {
                    const int k = key == SCALE_X ? 0 : 4; float v[2]; memcpy(v, d + o[D_SIZE], 8); v[k >> 2] = Mix(F(r, o[R_VS] + k), F(r, o[R_VC] + k), e, wide); memcpy(r + o[R_VL], v, 8); memcpy(d + o[D_SIZE], v, 8);
                }
                else
                {
                    const float v = Mix(F(r, o[R_FS]), F(r, o[R_FC]), e, wide); W(r, o[R_FL], v);
                    W(d, key == TURN ? o[D_ANGLE] : key <= Y ? o[D_PLACE] + 4 * (key - X) : key <= PIVOT_Y ? o[D_SHIFT] + 4 * (key - PIVOT_X) : o[D_OFFSET] + 4 * (key - OFFSET_X), v);
                }
                W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; if (d != veiled) { touched[f->room - 1 - f->veiled++] = d; veiled = d; } i++; f->steps++; continue;
            }
            faint = off;
        }
        if (!easing.Value(r, o, to, dur, f->linear, &e)) break;
        if (key == COLOR || key == OPACITY)
        {
            float under = 1.0f; if (B(d, o[D_STICK])) { const char* host = P(d, o[D_HOST]); if (!host) { f->stop = 5; break; } under = F(host, o[H_OPACITY]); }   // stuck to a tile: its opacity counts too
            alignas(16) float c[4]; float opacity;
            if (key == COLOR) { for (int k = 0; k < 4; k++) c[k] = Mix(F(r, o[R_CS] + 4 * k), F(r, o[R_CC] + 4 * k), e, wide); opacity = F(d, o[D_OPACITY]); }
            else { memcpy(c, d + o[D_COLOR], 16); opacity = Mix(F(r, o[R_FS]), F(r, o[R_FC]), e, wide); }
            const float a = wide ? static_cast<float>(static_cast<double>(c[3]) * static_cast<double>(opacity) * static_cast<double>(under)) : c[3] * opacity * under; char* sprite = P(d, o[D_SPRITE]); sprite = sprite ? P(sprite, o[PTR]) : nullptr; if (faint ? a != 0.0f || !sprite || !B(sprite, 0x138) : !(a > 0.0f) || !sprite || B(sprite, 0x138)) { f->stop = 5; break; }
            W(r, o[R_POS], to); r[o[R_STEPPED]] = 1;
            if (key == COLOR) { memcpy(r + o[R_CL], c, 16); memcpy(d + o[D_COLOR], c, 16); } else { W(r, o[R_FL], opacity); W(d, o[D_OPACITY], opacity); }
            c[3] = a; memcpy(d + o[D_SHADE], c, 16); color(sprite, c); i++; f->steps++; continue;
        }
        if (I(d, o[D_HITBOX]) != 0 || I(d, o[D_MASKING]) == f->mask) { f->stop = 6; break; }
        if (key == SCALE_X || key == SCALE_Y)
        {
            const int k = key == SCALE_X ? 0 : 4; float v[2]; memcpy(v, d + o[D_SIZE], 8); v[k >> 2] = Mix(F(r, o[R_VS] + k), F(r, o[R_VC] + k), e, wide);
            W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; memcpy(r + o[R_VL], v, 8); memcpy(d + o[D_SIZE], v, 8);
        }
        else if (key == TURN) { const float v = Mix(F(r, o[R_FS]), F(r, o[R_FC]), e, wide); W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; W(r, o[R_FL], v); W(d, o[D_ANGLE], v); }
        else if ((key == OFFSET_X || key == OFFSET_Y) && f->veil & 1) { const float v = Mix(F(r, o[R_FS]), F(r, o[R_FC]), e, wide); W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; W(r, o[R_FL], v); W(d, o[D_OFFSET] + 4 * (key - OFFSET_X), v); }
        else if (key == X || key == Y || ((key == PIVOT_X || key == PIVOT_Y) && f->veil & 1))
        {
            const int even = key <= Y ? X : PIVOT_X; float place[2], move[2], *const v = even == X ? place : move; memcpy(place, d + o[D_PLACE], 8); memcpy(move, d + o[D_SHIFT], 8); const float first = Mix(F(r, o[R_FS]), F(r, o[R_FC]), e, wide); v[key - even] = first; char* q = nullptr; float to2 = 0;
            if (key == even && i + 1 < n)
            {
                q = item[i + 1]; if (I(q, o[R_KEY]) != even + 1 || !B(q, o[R_RUNNING]) || P(q, o[R_DECO]) != d) q = nullptr;
                else { const float dur2 = F(q, o[R_DUR]); to2 = F(q, o[R_POS]) + td; float e2; if (!B(q, o[R_STARTED]) || !(to2 < dur2)) { f->stop = 2; break; } if (!easing.Value(q, o, to2, dur2, f->linear, &e2)) break; v[1] = Mix(F(q, o[R_FS]), F(q, o[R_FC]), e2, wide); }
            }
            // SetPosition: the image's own shift inside the decoration, the place on the screen; the place in the world is LateUpdate's
            const int placing = I(d, o[D_PLACING]); char *p = P(d, o[D_PARALLAX]), *child = P(d, o[D_CHILD]); child = child ? P(child, o[PTR]) : nullptr; if (placing == f->cameraAspect || !p || !P(p, o[PTR]) || !child) { f->stop = 7; break; }
            const char* tree = P(child, 0x28); if (!tree) { f->stop = 7; break; }
            if (*reinterpret_cast<const u64*>(tree)) { float waited[3]; reinterpret_cast<Get>(module_ + GET_LOCAL)(child, waited); }   // work of the last frame still noted there: the engine's own read waits for it and clears the note
            const float *now = reinterpret_cast<const float*>(P(tree, 0x18) + 48 * static_cast<long long>(I(child, 0x30))), factor = F(d, o[D_FACTOR]); bool same = now[2] == 0.0f; float rel[2], inside[3] = {};
            for (int k = 0; k < 2; k++)
            {
                const float shift = move[k], all = shift + F(d, o[D_CROP] + 4 * k), scale = factor * F(d, o[D_IMAGE] + 4 * k), want = all / scale; same = same && now[k] == want; inside[k] = want;
                const float sum = place[k] + shift, part = sum / 20.0f; rel[k] = part + 0.5f;
            }
            if (!same) { if (!(f->veil & 1)) { f->stop = 8; break; } reinterpret_cast<Set>(module_ + SET_LOCAL)(child, inside); }
            W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; W(r, o[R_FL], first); if (q) { W(q, o[R_POS], to2); q[o[R_STEPPED]] = 1; W(q, o[R_FL], v[1]); i++; f->pairs++; f->steps++; }
            memcpy(d + (even == X ? o[D_PLACE] : o[D_SHIFT]), v, 8); p[o[P_CLAMP]] = placing == f->camera; memcpy(p + o[P_REL], rel, 8);
        }
        else { f->stop = 9; break; }
        if (d != before) { touched[moved++] = d; before = d; }
        i++; f->steps++;
    }
    f->run = 1; f->touched = moved; if (i < n && f->stop == NEED) return i;
    if (i < n) for (int j = i + 1; j < f->ahead; j++, f->run++)
    {
        const char* r = item[j]; const int key = I(r, o[R_KEY]); if (key == X || key == Y || key == TURN || (key >= SCALE_X && key <= SPREAD) || (f->veil & 1 && Kind(key)))
        { const char* d = P(r, o[R_DECO]); if (B(r, o[R_STARTED]) && B(r, o[R_RUNNING]) && d && *reinterpret_cast<const u64*>(d) == f->visual && ((B(d, o[D_SHOWN]) && F(d, o[D_SHADE] + 12) > 0.0f) || (f->veil & 2 && key != SPREAD && (f->veil & 4 || (key != COLOR && key != OPACITY)))) && F(r, o[R_POS]) + td < F(r, o[R_DUR])) break; }
    }
    return i;
}

// Tiles
int glow_paint(char* const* look, const float (*color)[4], int n, int ptr, int material, int cached, int unselected, int key);   // tileglow.cpp

// touched: records whose tile was painted
extern "C" int __stdcall sf_step_tiles(char* const* item, int from, int n, const int* o, Ask* asks, Frame* f, int* touched, int* dead)
{
    alignas(16) float color[32][4]; char* paint[32]; int paints = 0;   // colours are stored together; nothing in between reads them, and none is left when the managed code goes on
    enum { BLOCK = 32 }; if (!module_) return from; o++; TilePieces(o); Fresh(f);
    const float td = f->td; const int wide = f->wide; Easing easing = { asks, f, -1 }; int i = from;
    const Get getPosition = reinterpret_cast<Get>(module_ + GET_POSITION), getScale = reinterpret_cast<Get>(module_ + GET_SCALE);
    const Set setPosition = reinterpret_cast<Set>(module_ + SET_POSITION), setRotation = reinterpret_cast<Set>(module_ + SET_ROTATION), setScale = reinterpret_cast<Set>(module_ + SET_SCALE);
    for (; i < n; i++)
    {
        if (i >= f->ahead)
        {
            const int m = n - i < BLOCK ? n - i : BLOCK; const char *t[BLOCK]; int k = 0; f->ahead = i + m; const char* was = nullptr; Come(item, i, n, BLOCK, f, tileRec_);
            for (int j = 0; j < m; j++) if (const char* r = item[i + j])
            {
                const char *q = P(r, o[R_MOVER]), *tile = P(r, o[R_TILE]); const int key = I(r, o[R_KEY]); if (key == TILE_COLOR) { tileRecColor_.Fetch<true>(r); if (tile) tile_[1].Fetch<false>(tile); continue; }
                if (tile && (key == TILE_TURN || key == TILE_OPACITY)) tile_[0].Fetch<true>(tile); if (key == TILE_OPACITY || !q || q == was) continue; was = t[k++] = q; Hint(q + o[PTR]); }
            for (int j = 0; j < k; j++) { t[j] = P(t[j], o[PTR]); if (t[j]) { Hint(t[j] + 8); Hint(t[j] + 0x38); } }
            Trees(t, k); k = 0;
            for (int j = 0; j < m; j++) if (item[i + j] && I(item[i + j], o[R_KEY]) == TILE_COLOR) { const char* tile = P(item[i + j], o[R_TILE]); const char* look = tile ? P(tile, o[T_LOOK]) : nullptr; if (!look) continue; t[k++] = look; Hint(look); Own(look + o[L_MAT]); Own(look + o[L_COLOR]); Own(look + o[L_COLOR] + 15); Own(look + o[L_PLAIN]); Own(look + o[L_PLAIN] + 15); }
            for (int j = 0; j < k; j++) if (const char* x = P(t[j], o[L_MAT])) Hint(x + o[PTR]);
        }
        char* r = item[i]; if (!B(r, o[R_RUNNING])) { f->dirty = 1; dead[f->dead++] = i; continue; }
        if (!B(r, o[R_STARTED])) { f->stop = 1; break; }
        const float dur = F(r, o[R_DUR]), to = F(r, o[R_POS]) + td; if (!(to < dur)) { f->stop = 2; break; }
        if (I(r, o[R_KEY]) == TILE_COLOR)
        {
            const char* tile = P(r, o[R_TILE]); char* look = tile && f->paint ? P(tile, o[T_LOOK]) : nullptr; const char* object = look && *reinterpret_cast<const u64*>(look) == f->mesh ? P(look, o[L_MAT]) : nullptr;
            if (!object || !P(object, o[PTR]) || P(tile, o[T_AREA])) { f->stop = 3; break; }
            float a; if (!easing.Value(r, o, to, dur, f->linear, &a)) break;
            float* c = color[paints]; for (int k = 0; k < 4; k++) c[k] = Mix(F(r, o[R_TCS] + 4 * k), F(r, o[R_TCC] + 4 * k), a, wide); if (c[0] != c[0] || c[1] != c[1] || c[2] != c[2] || c[3] != c[3]) { f->stop = 5; break; }
            W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; f->steps++; memcpy(r + o[R_TCL], c, 16); touched[f->touched++] = i; paint[paints++] = look;
            if (paints == 32) { glow_paint(paint, color, paints, o[PTR], o[L_MAT], o[L_COLOR], o[L_PLAIN], f->key); paints = 0; } continue;
        }
        const int key = I(r, o[R_KEY]); char *mover = P(r, o[R_MOVER]), *tile = P(r, o[R_TILE]); char* t = mover ? P(mover, o[PTR]) : nullptr; float e;
        if (!tile || (key != TILE_OPACITY && !t) || key < 0 || key > TILE_OPACITY) { f->stop = 3; break; } if (!easing.Value(r, o, to, dur, f->linear, &e)) break;
        W(r, o[R_POS], to); r[o[R_STEPPED]] = 1; f->steps++;
        if (key == TILE_SCALE_X || key == TILE_SCALE_Y)
        {
            const int k = key == TILE_SCALE_X ? 0 : 1; float s[3]; getScale(t, s); s[k] = Mix(F(r, o[R_VS] + 4 * k), F(r, o[R_VC] + 4 * k), e, wide); memcpy(r + o[R_VL], s, 12); setScale(t, s); continue;
        }
        const float v = Mix(F(r, o[R_FS]), F(r, o[R_FC]), e, wide); W(r, o[R_FL], v);
        if (key == TILE_OPACITY) { W(tile, o[T_OPACITY], v); continue; }
        if (key == TILE_TURN)
        {
            float a[3]; alignas(16) float q[4]; W(tile, o[T_TURN] + 8, v); for (int k = 0; k < 3; k++) a[k] = F(tile, o[T_TURN] + 4 * k) * 0.0174532924f;
            reinterpret_cast<Euler>(module_ + EULER)(a, q); setRotation(t, q); continue;
        }
        float p[3]; getPosition(t, p); p[key == TILE_X ? 0 : 1] = v; setPosition(t, p);
    }
    if (paints) glow_paint(paint, color, paints, o[PTR], o[L_MAT], o[L_COLOR], o[L_PLAIN], f->key);
    f->run = 1; if (i < n && f->stop != NEED) for (int j = i + 1; j < f->ahead; j++, f->run++) { const char* r = item[j]; if (!B(r, o[R_RUNNING]) || (B(r, o[R_STARTED]) && F(r, o[R_POS]) + td < F(r, o[R_DUR]))) break; }   // many start or end together
    return i;
}
