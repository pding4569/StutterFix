// StutterFix: reads a few fields of many managed tile objects (scrFloor) in one pass, so the engine does not have to call
// Update/LateUpdate on every visible tile just to find out that nothing changed. Read only; Mono's collector never moves objects.
#include <windows.h>
#include <xmmintrin.h>
#include <emmintrin.h>
#include <intrin.h>

namespace {
enum { CACHED, OPACITY, OPACITY_LAST, GLOW, GLOW_LAST, COLOR, ICON, LINE, NEXT, STARTED, HOLD };
inline float F(const char* p, int o) { return *reinterpret_cast<const float*>(p + o); }
inline int I(const char* p, int o) { return *reinterpret_cast<const int*>(p + o); }
inline const char* P(const char* p, int o) { return *reinterpret_cast<const char* const*>(p + o); }
}

// late = 0: tiles whose Update can do something (moving colour, moving icon, not started yet)
// late = 1: tiles whose LateUpdate can do something (opacity or glow differs from the last frame, multi-planet line, no next tile and
//           holdLength not -1 yet: for a tile without a next one the game only stores -1 there, every frame. Free-roam tiles have no next tile.)
// out: index, or ~index for a tile the engine has destroyed. Returns how many were written.
extern "C" int __stdcall sf_tile_poll(const char* const* tile, int n, const int* off, int late, int* out)
{
    int count = 0;
    for (int i = 0; i < n; i++)
    {
        if (i + 10 < n)
        {
            const char* a = tile[i + 10]; _mm_prefetch(a + off[CACHED], _MM_HINT_T0);
            if (late) { _mm_prefetch(a + off[OPACITY], _MM_HINT_T0); _mm_prefetch(a + off[OPACITY_LAST], _MM_HINT_T0); _mm_prefetch(a + off[GLOW], _MM_HINT_T0); _mm_prefetch(a + off[LINE], _MM_HINT_T0); _mm_prefetch(a + off[NEXT], _MM_HINT_T0); }
            else { _mm_prefetch(a + off[COLOR], _MM_HINT_T0); _mm_prefetch(a + off[ICON], _MM_HINT_T0); _mm_prefetch(a + off[STARTED], _MM_HINT_T0); }
        }
        if (late && i + 5 < n) { const char* b = P(tile[i + 5], off[NEXT]); _mm_prefetch(b ? b + off[CACHED] : tile[i + 5] + off[HOLD], _MM_HINT_T0); }
        const char* t = tile[i];
        if (!P(t, off[CACHED])) { out[count++] = ~i; continue; }
        bool need;
        if (late)
        {
            // the same comparisons as the game (NaN counts as changed); anything unusual goes to the game's own function
            const char* next = P(t, off[NEXT]);
            need = F(t, off[OPACITY_LAST]) != F(t, off[OPACITY]) || F(t, off[GLOW_LAST]) != F(t, off[GLOW]) || P(t, off[LINE]) || ((!next || !P(next, off[CACHED])) && I(t, off[HOLD]) != -1);
        }
        else
        {
            const int color = I(t, off[COLOR]), icon = I(t, off[ICON]);
            need = (color != 0 && color != 1) || (icon >= 19 && icon <= 22) || !*(t + off[STARTED]);
        }
        if (need) out[count++] = i;
    }
    return count;
}

// ObjFloorBatch: which members of a batch need a look this frame. When the managed loop has gone through a member without finding anything left
// to do, it marks it: 1 = outside the view and not drawn, 2 = well inside the view and drawn. As long as nothing the loop looks at has changed,
// going through it again does nothing, so it is left out here:
//   both: the renderer still exists (its managed object still points at the same engine object) and the transform's "changed" bit is clear
//   1: its circle is still outside the view
//   2: its circle is still well inside the view of the only camera, the renderer is enabled and hidden (forceRenderingOff), its object is active,
//      its sorting order and layer are the batch's. Colours, alpha, style: the hooks that report such a change clear the mark.
// Everything else, and anything near the edge, is returned, in order. *inside: how many of kind 2 were left out. Read only; engine memory is
// read only after the managed renderer has been checked.
struct BatchView { float cx, cy, cs, sn, hw, hh, hw0, hh0; int cached, bit, order, layer; };
extern "C" int __stdcall sf_batch_quiet(const char* const* look, const char* const* native, const char* const* trans, const char* const* object,
    const float* x, const float* y, const float* rad, const unsigned char* mark, int n, const BatchView* v, int* out, int* inside)
{
    enum { STEP = 32, HIERARCHY = 0x28, INDEX = 0x30, BUSY = 0, CHANGED = 0x48, HIDDEN = 0x138, ORDER = 0x1B4, LAYER = 0x1B6, ENABLED = 0x1BC, ACTIVE = 0x47 };
    const float hw = v->hw + 0.01f, hh = v->hh + 0.01f, hw0 = v->hw0 - 0.01f, hh0 = v->hh0 - 0.01f; int count = 0, in = 0;
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; bool need[STEP]; const char* at[STEP];
        for (int k = 0; k < m; k++)
        {
            const int i = from + k; at[k] = nullptr; need[k] = true; if (!mark[i]) continue;
            const float dx = x[i] - v->cx, dy = y[i] - v->cy, lx = dx * v->cs + dy * v->sn, ly = -dx * v->sn + dy * v->cs, r = rad[i];
            if (mark[i] == 1) { if (!(lx > hw + r || lx < -hw - r || ly > hh + r || ly < -hh - r)) continue; }
            else
            {
                if (!(lx + r < hw0 && r - lx < hw0 && ly + r < hh0 && r - ly < hh0)) continue;
                _mm_prefetch(native[i] + HIDDEN, _MM_HINT_T0); _mm_prefetch(native[i] + ORDER, _MM_HINT_T0); _mm_prefetch(native[i] + ENABLED, _MM_HINT_T0); _mm_prefetch(object[i] + ACTIVE, _MM_HINT_T0);
            }
            need[k] = false; _mm_prefetch(look[i] + v->cached, _MM_HINT_T0); _mm_prefetch(trans[i] + HIERARCHY, _MM_HINT_T0); _mm_prefetch(trans[i] + INDEX, _MM_HINT_T0);
        }
        for (int k = 0; k < m; k++) if (!need[k])
        {
            const int i = from + k; if (P(look[i], v->cached) != native[i]) { need[k] = true; continue; }
            at[k] = P(trans[i], HIERARCHY); if (!at[k]) { need[k] = true; continue; }
            _mm_prefetch(at[k], _MM_HINT_T0); _mm_prefetch(at[k] + CHANGED, _MM_HINT_T0);
        }
        for (int k = 0; k < m; k++) if (!need[k])
        {
            if (P(at[k], BUSY)) { need[k] = true; continue; }
            at[k] = P(at[k], CHANGED) + 8ull * *reinterpret_cast<const unsigned*>(trans[from + k] + INDEX); _mm_prefetch(at[k], _MM_HINT_T0);
        }
        for (int k = 0; k < m; k++)
        {
            const int i = from + k; bool look_at = need[k] || (*reinterpret_cast<const unsigned long long*>(at[k]) >> v->bit & 1);
            if (!look_at && mark[i] != 1)
            {
                const char* r = native[i]; const unsigned char active = static_cast<unsigned char>(object[i][ACTIVE]);
                look_at = !r[ENABLED] || !r[HIDDEN] || !active || active == 0xFF
                    || *reinterpret_cast<const short*>(r + ORDER) != v->order || *reinterpret_cast<const short*>(r + LAYER) != v->layer;
                if (!look_at) in++;
            }
            if (look_at) out[count++] = i;
        }
    }
    *inside = in; return count;
}

// brings memory that is about to be used into the cache, many lines at once; a hint only, bad addresses are harmless
extern "C" void __stdcall sf_prefetch(const char* const* at, int n)
{
    for (int i = 0; i < n; i++) _mm_prefetch(at[i], _MM_HINT_T0);
}

// Material::SetColor/SetFloat walk a std::map<int, value> (red-black tree) of the material: four loads that each depend on the one before,
// all of them cache misses, once per tile. Here the same walk is done for many materials side by side, so the waits overlap.
// Layout (checked against the engine's machine code by the managed side): material + tree -> head; head + 8 -> root;
// node: left +0, right +0x10, is_nil +0x19, key +0x1C. object[i] is the managed Material; other[i] is any object whose first line is about to be read.
extern "C" void __stdcall sf_prefetch_materials(const char* const* object, const char* const* other, int n, int cached, int tree, int key)
{
    const char* at[64];
    for (int from = 0; from < n; from += 64)
    {
        const int m = n - from < 64 ? n - from : 64;
        for (int i = 0; i < m; i++) { _mm_prefetch(object[from + i] + cached, _MM_HINT_T0); _mm_prefetch(other[from + i], _MM_HINT_T0); _mm_prefetch(other[from + i] + 64, _MM_HINT_T0); }
        for (int i = 0; i < m; i++) { at[i] = P(object[from + i], cached); if (at[i]) { _mm_prefetch(at[i] + tree, _MM_HINT_T0); _mm_prefetch(at[i] + 0xE0, _MM_HINT_T0); } }
        for (int i = 0; i < m; i++) if (at[i]) { const char* head = P(at[i], tree); at[i] = head; _mm_prefetch(head + 8, _MM_HINT_T0); }
        for (int i = 0; i < m; i++) if (at[i]) { at[i] = P(at[i], 8); _mm_prefetch(at[i], _MM_HINT_T0); }
        for (int level = 0; level < 5; level++)
            for (int i = 0; i < m; i++) if (at[i])
            {
                if (at[i][0x19]) { at[i] = nullptr; continue; }
                at[i] = P(at[i], I(at[i], 0x1C) < key ? 0x10 : 0); _mm_prefetch(at[i], _MM_HINT_T0);
            }
    }
}

// The decoration loop follows six or seven objects per decoration, each found through the one before, and the engine's worker threads touch the
// transform arrays every frame, so nearly every step waits for memory (2026-12-23 DD 281 s: 330 us of the 548 us in Transform::SetPosition sat on three loads).
// Here a batch of decorations is walked one level at a time so that the waits overlap. Hints only: nothing is written.
// o: 0 Object.m_CachedPtr, 1 Entry.D, 2 Entry.Pivot, 3 Entry.LastFrame, 4 scrDecoration.parallax, 5 count of decoration offsets, 6 count of parallax offsets, then both lists.
// Engine layout (checked by the managed side): Transform +0x28 hierarchy, +0x30 index; hierarchy +0x18 local TRS (48 bytes each), +0x28 depth, +0x48 changed, +0x50 interest, +0x70 next.
extern "C" void __stdcall sf_prefetch_decos(const char* const* entry, int n, const int* o, int frame)
{
    const char *d[32], *t[32]; if (n > 32) n = 32; const int nd = o[5], np = o[6]; const int *od = o + 7, *op = od + nd;
    for (int i = 0; i < n; i++) if (entry[i]) { _mm_prefetch(entry[i] + 16, _MM_HINT_T0); _mm_prefetch(entry[i] + 80, _MM_HINT_T0); }
    for (int i = 0; i < n; i++)
    {
        d[i] = t[i] = nullptr; if (!entry[i]) continue; d[i] = P(entry[i], o[1]); if (!d[i]) continue;
        for (int k = 0; k < nd; k++) _mm_prefetch(d[i] + od[k], _MM_HINT_T0);
        if (I(entry[i], o[3]) < frame - 1) continue;   // not drawn last frame: the loop will most likely stop at the decoration itself
        t[i] = P(entry[i], o[2]); if (t[i]) _mm_prefetch(t[i] + o[0], _MM_HINT_T0);
    }
    for (int i = 0; i < n; i++) if (t[i])
    {
        t[i] = P(t[i], o[0]); const char* p = P(d[i], o[4]); if (p) for (int k = 0; k < np; k++) _mm_prefetch(p + op[k], _MM_HINT_T0);
        if (t[i]) { _mm_prefetch(t[i] + 0x28, _MM_HINT_T0); _mm_prefetch(t[i] + 0x40, _MM_HINT_T0); }
    }
    int at[32];
    for (int i = 0; i < n; i++) if (t[i]) { at[i] = I(t[i], 0x30); t[i] = P(t[i], 0x28); if (t[i]) { _mm_prefetch(t[i], _MM_HINT_T0); _mm_prefetch(t[i] + 0x40, _MM_HINT_T0); } }
    for (int i = 0; i < n; i++) if (t[i])
    {
        const char *h = t[i], *trs = P(h, 0x18), *changed = P(h, 0x48), *want = P(h, 0x50), *depth = P(h, 0x28), *next = P(h, 0x70); const long long k = at[i];
        _m_prefetchw(const_cast<char*>(trs + 48 * k)); _m_prefetchw(const_cast<char*>(trs + 48 * k + 40)); _m_prefetchw(const_cast<char*>(changed + 8 * k));
        _mm_prefetch(want + 8 * k, _MM_HINT_T0); _mm_prefetch(depth + 4 * k, _MM_HINT_T0); _mm_prefetch(next + 4 * k, _MM_HINT_T0);
    }
}

// Which of these renderers can draw at all right now (component enabled and object active)? Writes their indices. Read only.
// obj: managed Renderer objects. clear (may be null): for a sprite, the id of its first material when that material draws nothing at colour alpha 0, else 0;
// such a sprite is left out while its alpha is 0 and the material is still the same one.
// o: 0 Object.m_CachedPtr, 1 Renderer enabled byte, 2 Component -> GameObject, 3 GameObject activeInHierarchy byte (0xFF = not computed yet, counted as on),
//    4 SpriteRenderer colour alpha, 5 material count, 6 material id array.
extern "C" int __stdcall sf_renderers_on(const char* const* obj, int n, const int* o, const int* clear, int* out)
{
    int k = 0;
    for (int from = 0; from < n; from += 16)
    {
        const char *at[16], *mat[16]; const char* const* b = obj + from; const int* cl = clear ? clear + from : nullptr; const int c = n - from < 16 ? n - from : 16;
        for (int i = 0; i < c; i++) _mm_prefetch(b[i] + o[0], _MM_HINT_T0);
        for (int i = 0; i < c; i++) { at[i] = P(b[i], o[0]); if (!at[i]) continue; _mm_prefetch(at[i] + o[1], _MM_HINT_T0); if (cl && cl[i]) { _mm_prefetch(at[i] + o[4], _MM_HINT_T0); _mm_prefetch(at[i] + o[5], _MM_HINT_T0); } }
        for (int i = 0; i < c; i++)
        {
            mat[i] = nullptr; if (!at[i]) continue; if (!at[i][o[1]]) { at[i] = nullptr; continue; }
            if (cl && cl[i] && F(at[i], o[4]) == 0.0f && I(at[i], o[5]) > 0) { mat[i] = P(at[i], o[6]); _mm_prefetch(mat[i], _MM_HINT_T0); } else _mm_prefetch(at[i] + o[2], _MM_HINT_T0);
        }
        for (int i = 0; i < c; i++) if (at[i]) { if (mat[i] && I(mat[i], 0) == cl[i]) { at[i] = nullptr; continue; } at[i] = P(at[i], o[2]); _mm_prefetch(at[i] + o[3], _MM_HINT_T0); }
        for (int i = 0; i < c; i++) if (at[i] && at[i][o[3]]) out[k++] = from + i;
    }
    return k;
}

// The same for the running decoration animations (DecoAnim): record -> decoration -> the child transform (position) or the sprite renderer (colour) -> engine object -> local TRS.
// o: 0 Object.m_CachedPtr, 1 Rec.D, 2 Rec.Key, 3 childTransform, 4 spriteRenderer, 5 parallax, 6 count of record offsets, 7 count of decoration offsets, then both lists.
extern "C" void __stdcall sf_prefetch_recs(const char* const* rec, int n, const int* o)
{
    const char *d[32], *t[32]; char what[32]; if (n > 32) n = 32; const int nr = o[6], nd = o[7]; const int *fr = o + 8, *fd = fr + nr;
    for (int i = 0; i < n; i++) if (rec[i]) for (int k = 0; k < nr; k++) _mm_prefetch(rec[i] + fr[k], _MM_HINT_T0);
    for (int i = 0; i < n; i++)
    {
        d[i] = t[i] = nullptr; what[i] = 0; if (!rec[i]) continue; d[i] = P(rec[i], o[1]); if (!d[i]) continue; const int key = I(rec[i], o[2]);
        what[i] = key == 1 || key == 2 ? 1 : key == 9 || key == 10 ? 2 : 0; for (int k = 0; k < nd; k++) _mm_prefetch(d[i] + fd[k], _MM_HINT_T0);
    }
    for (int i = 0; i < n; i++) if (what[i])
    {
        t[i] = P(d[i], what[i] == 1 ? o[3] : o[4]); if (t[i]) _mm_prefetch(t[i] + o[0], _MM_HINT_T0);
        if (what[i] == 1) { const char* p = P(d[i], o[5]); if (p) _mm_prefetch(p + o[0], _MM_HINT_T0); }
    }
    for (int i = 0; i < n; i++) if (t[i])
    {
        t[i] = P(t[i], o[0]); if (!t[i]) continue; _mm_prefetch(t[i] + 0x28, _MM_HINT_T0);
        if (what[i] == 2) { _mm_prefetch(t[i] + 0x138, _MM_HINT_T0); _m_prefetchw(const_cast<char*>(t[i] + 0x1EC)); t[i] = nullptr; }
    }
    int at[32];
    for (int i = 0; i < n; i++) if (t[i]) { at[i] = I(t[i], 0x30); t[i] = P(t[i], 0x28); if (t[i]) _mm_prefetch(t[i], _MM_HINT_T0); }
    for (int i = 0; i < n; i++) if (t[i]) { const char* trs = P(t[i], 0x18); _mm_prefetch(trs + 48 * static_cast<long long>(at[i]), _MM_HINT_T0); }
}

// Tiles one effect is about to move (FloorAnim.Run): tile -> transform, renderer, table of tweens -> engine transform, entries -> transform arrays, tweens -> records.
// o: 0 Object.m_CachedPtr, 1 thisTransform, 2 floorRenderer, 3 moveTweens, 4 Dictionary._buckets, 5 _entries, 6 _count, 7 Tween.id, 8 count of tile offsets, 9 record offsets, then the lists. place: 0 = opacity only.
static void Arrays(const char** t, int n)   // t: engine transforms whose +0x28 line is on its way
{
    int at[32];
    for (int i = 0; i < n; i++) if (t[i]) { at[i] = I(t[i], 0x30); t[i] = P(t[i], 0x28); if (t[i]) { _mm_prefetch(t[i], _MM_HINT_T0); _mm_prefetch(t[i] + 0x40, _MM_HINT_T0); } }
    for (int i = 0; i < n; i++) if (t[i])
    {
        const char *h = t[i], *trs = P(h, 0x18); const long long k = at[i]; _m_prefetchw(const_cast<char*>(trs + 48 * k)); _m_prefetchw(const_cast<char*>(trs + 48 * k + 40)); _m_prefetchw(const_cast<char*>(P(h, 0x48) + 8 * k));
        _mm_prefetch(P(h, 0x20) + 4 * k, _MM_HINT_T0); _mm_prefetch(P(h, 0x50) + 8 * k, _MM_HINT_T0); _mm_prefetch(P(h, 0x28) + 4 * k, _MM_HINT_T0); _mm_prefetch(P(h, 0x70) + 4 * k, _MM_HINT_T0);
    }
}
// Asks for the memory that a loop over n objects is about to read: the fields at own[] of every object, then the field at `then` of what its via[] references point to. Reads references only.
extern "C" void __stdcall sf_ahead(const char* const* p, int n, const int* own, int owns, const int* via, int vias, int then)
{
    for (int i = 0; i < n; i++) if (p[i]) for (int k = 0; k < owns; k++) _mm_prefetch(p[i] + own[k], _MM_HINT_T0);
    for (int i = 0; i < n; i++) if (p[i]) for (int k = 0; k < vias; k++) { const char* q = P(p[i], via[k]); if (q) _mm_prefetch(q + then, _MM_HINT_T0); }
}
// The same for objects that hang together: every node is a reference at `at` inside the node `from` (-1: the object itself), and `lines` of it are asked for (-1: everything up to line[0]).
// All n objects take one step at a time, so the waits for one step overlap. Reads references only.
struct Step { int from, at, lines, line[4]; };
extern "C" void __stdcall sf_walk(const char* const* p, int n, const Step* step, int count)
{
    enum { MANY = 16, DEEP = 24 }; const char* v[DEEP][MANY]; if (n > MANY || count > DEEP) return;
    for (int k = 0; k < count; k++)
    {
        const Step& s = step[k];
        for (int i = 0; i < n; i++)
        {
            const char* q = s.from < 0 ? p[i] : v[s.from][i]; if (q && s.from >= 0) q = P(q, s.at); v[k][i] = q; if (!q) continue;
            if (s.lines < 0) for (int o = 0; o < s.line[0]; o += 64) _mm_prefetch(q + o, _MM_HINT_T0); else for (int l = 0; l < s.lines; l++) _mm_prefetch(q + s.line[l], _MM_HINT_T0);
        }
    }
}
extern "C" void __stdcall sf_prefetch_floors(const char* const* floor, int n, const int* o, int place)
{
    const char *d[32], *e[32], *t[32], *w[192]; int many = 0; if (n > 32) n = 32; const int nf = o[8], nr = o[9]; const int *ff = o + 10, *fr = ff + nf;
    for (int i = 0; i < n; i++) if (floor[i]) for (int k = 0; k < nf; k++) _mm_prefetch(floor[i] + ff[k], _MM_HINT_T0);
    for (int i = 0; i < n; i++)
    {
        d[i] = t[i] = nullptr; if (!floor[i]) continue; d[i] = P(floor[i], o[3]); if (d[i]) { _mm_prefetch(d[i] + 16, _MM_HINT_T0); _mm_prefetch(d[i] + 72, _MM_HINT_T0); }
        const char* r = P(floor[i], o[2]); if (r) _mm_prefetch(r + o[0], _MM_HINT_T0); if (place) { t[i] = P(floor[i], o[1]); if (t[i]) _mm_prefetch(t[i] + o[0], _MM_HINT_T0); }
    }
    for (int i = 0; i < n; i++)
    {
        if (t[i]) { t[i] = P(t[i], o[0]); if (t[i]) { _mm_prefetch(t[i] + 0x28, _MM_HINT_T0); _mm_prefetch(t[i] + 0x40, _MM_HINT_T0); } }
        e[i] = nullptr; if (!d[i]) continue; int c = I(d[i], o[6]); if (!c) continue; if (c > 10) c = 10; const char* b = P(d[i], o[4]); e[i] = P(d[i], o[5]); if (b) _mm_prefetch(b + 0x20, _MM_HINT_T0);
        if (e[i]) for (int at = 0x18; at < 0x20 + 24 * c; at += 64) _mm_prefetch(e[i] + at, _MM_HINT_T0);
    }
    Arrays(t, n);
    for (int i = 0; i < n; i++) if (e[i]) { int c = I(d[i], o[6]); if (c > 10) c = 10; for (int k = 0; k < c && many < 192; k++) { const char* v = P(e[i] + 0x20 + 24 * k, 16); if (v) { w[many++] = v; _mm_prefetch(v, _MM_HINT_T0); _mm_prefetch(v + o[7], _MM_HINT_T0); } } }
    for (int i = 0; i < many; i++) { const char* r = P(w[i], o[7]); if (r) for (int k = 0; k < nr; k++) _mm_prefetch(r + fr[k], _MM_HINT_T0); }
}
// Running tile animations (FloorAnim.Step). o: 0 Object.m_CachedPtr, 1 Rec.T, 2 Rec.F, 3 count of record offsets, 4 tile offsets, then the lists.
extern "C" void __stdcall sf_prefetch_floorrecs(const char* const* rec, int n, const int* o)
{
    const char* t[32]; if (n > 32) n = 32; const int nr = o[3], nf = o[4]; const int *fr = o + 5, *ff = fr + nr;
    for (int i = 0; i < n; i++) if (rec[i]) for (int k = 0; k < nr; k++) _mm_prefetch(rec[i] + fr[k], _MM_HINT_T0);
    for (int i = 0; i < n; i++) { t[i] = nullptr; if (!rec[i]) continue; t[i] = P(rec[i], o[1]); if (t[i]) _mm_prefetch(t[i] + o[0], _MM_HINT_T0); const char* f = P(rec[i], o[2]); if (f) for (int k = 0; k < nf; k++) _mm_prefetch(f + ff[k], _MM_HINT_T0); }
    for (int i = 0; i < n; i++) if (t[i]) { t[i] = P(t[i], o[0]); if (t[i]) { _mm_prefetch(t[i] + 0x28, _MM_HINT_T0); _mm_prefetch(t[i] + 0x40, _MM_HINT_T0); } }
    Arrays(t, n);
}

// Diagnostic only: how much of a small private buffer survived in the cache since the last call. Returns the average time per line in 1/100 ns.
// The lines are visited in a random order through pointers, so neither the prefetcher nor out-of-order execution hides a miss.
extern "C" int __stdcall sf_cache_probe(int lines, unsigned int* slow)
{
    static char* base; static int have; static LARGE_INTEGER f;
    if (have != lines)
    {
        if (base) VirtualFree(base, 0, MEM_RELEASE);
        base = static_cast<char*>(VirtualAlloc(nullptr, static_cast<size_t>(lines) * 64, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)); if (!base) { have = 0; return -1; }
        int* order = new int[lines]; for (int i = 0; i < lines; i++) order[i] = i; unsigned r = 12345;
        for (int i = lines - 1; i > 0; i--) { r = r * 1664525u + 1013904223u; const int j = static_cast<int>((r >> 8) % static_cast<unsigned>(i)); const int t = order[i]; order[i] = order[j]; order[j] = t; }   // one cycle through all lines
        for (int i = 0; i < lines; i++) *reinterpret_cast<char**>(base + static_cast<size_t>(order[i]) * 64) = base + static_cast<size_t>(order[(i + 1) % lines]) * 64;
        delete[] order; have = lines; QueryPerformanceFrequency(&f); return -1;
    }
    char* p = base; unsigned int aux; unsigned many = 0; LARGE_INTEGER a, b; QueryPerformanceCounter(&a); unsigned long long last = __rdtscp(&aux);
    for (int i = 0; i < lines; i++) { p = *reinterpret_cast<char**>(p); if (slow) { _mm_lfence(); const unsigned long long now = __rdtscp(&aux); if (now - last > 200) many++; last = now; } }
    QueryPerformanceCounter(&b); if (slow) *slow = many; static volatile char* keep; keep = p;
    return static_cast<int>((b.QuadPart - a.QuadPart) * 100000000000ll / f.QuadPart / lines);
}

// Camera filters: which of the components on one GameObject are enabled, read in one pass (99 filters on the camera are 200 cache misses one by one).
// list: the engine's component pointers as they were when we scanned (n of them); any difference returns 0 so the caller scans again before a pointer is used.
// pick: index of our filter for each list entry, 0xff for components that are not filters. managed: the C# objects.
// word/first: the settings our rules read, as offsets in the C# object (first[k]..first[k+1] belong to filter k, bit 30 marks a one byte value). last keeps their previous values.
// bits: enabled (in: previous, out: now), then which filters changed (switched on or off, or a setting differs).
// Returns 2 when nothing at all changed since the previous call (the caller keeps its previous answer), otherwise 1.
extern "C" int __stdcall sf_filter_poll(const char* go, const char* const* list, const unsigned char* pick, int n, const char* const* managed, const int* word, const int* first, int* last, unsigned long long* bits)
{
    if (*reinterpret_cast<const int*>(go + 0x30) != n) return 0; const char* const* e = *reinterpret_cast<const char* const* const*>(go + 0x20);
    for (int i = 0; i < n; i++) { if (e[2 * i + 1] != list[i]) return 0; } for (int i = 0; i < n; i++) if (pick[i] != 0xff) _mm_prefetch(list[i] + 0x28, _MM_HINT_T0);
    unsigned long long now[2] = {}; int on[128], count = 0;
    for (int i = 0; i < n; i++)
    {
        const int k = pick[i]; if (k == 0xff || !list[i][0x28]) continue; now[k >> 6] |= 1ull << (k & 63); on[count++] = k; const char* m = managed[k]; for (int j = 0; j < 4; j++) _mm_prefetch(m + 64 * j, _MM_HINT_T0);
    }
    unsigned long long diff[2] = { now[0] ^ bits[0], now[1] ^ bits[1] }; bits[0] = now[0]; bits[1] = now[1];
    for (int i = 0; i < count; i++)
    {
        const char* m = managed[on[i]]; int changed = 0;
        for (int j = first[on[i]]; j < first[on[i] + 1]; j++) { const int o = word[j] & 0x3fffffff; const int v = word[j] >> 30 ? static_cast<unsigned char>(m[o]) : *reinterpret_cast<const int*>(m + o); changed |= v ^ last[j]; last[j] = v; }
        if (changed) diff[on[i] >> 6] |= 1ull << (on[i] & 63);
    }
    bits[2] = diff[0]; bits[3] = diff[1]; return diff[0] | diff[1] ? 1 : 2;
}
