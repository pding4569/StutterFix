// StutterFix: the per-frame placement of ordinary image decorations in one pass (scrDecoration.LogicUpdate -> UpdatePosition, 2026-12-23).
// TightLate did this one decoration at a time in managed code; with 1,500 decorations most of its time went to waiting for memory (about a dozen
// cache lines each) and to entering the engine three times per decoration. Here sixteen decorations are walked one level at a time, so the waits
// overlap, the formula is the same sequence of single-precision operations, and the values are stored by the engine's own functions (SetGlobalT,
// SetGlobalR, SetLocalS), exactly the ones Transform.position / rotation / localScale end up in. The two things around them are done per batch:
// the wait for transform jobs (a hierarchy with a pending one takes the ordinary way in) and the note in the engine's change queue.
// Masks (drawn as sprites) are placed by the same formula, and so are decorations that follow the camera's turn, zoom or place on the screen, visible texts, particles and
// tile shapes; the part of particles and tile shapes that is not a transform is left as the managed code put it, as long as what it was made from is unchanged.
// Particles whose size follows the camera get their two inner transforms here too, and planet shapes only need their (unchanging) box compared (2026-12-24).
// Images that stick to a tile take its place, turn, size and opacity too (2026-12-27): the engine's own getters on the tile, and its colour setter only when the colour really changes.
// Pieces of an effect that wait with size 0 (before they appear, after they are gone) cover no pixel wherever they stand. While the engine already holds such a size, their place
// and turn are not worked out at all (2026-12-28, DD 281 s: 1,830 of 2,400 per frame). It must have been so in the frame before too, and nobody may have set the size since (poked).
// A decoration that is anything but the plain case is left alone and its place in the list is returned; the managed code handles it as before.
// Main thread only. The engine's code is checked with hashes before the first use.
#include <windows.h>
#include <intrin.h>
#include <xmmintrin.h>
#include <string.h>
#include "codeledger.h"

namespace {
typedef unsigned long long u64;
struct Range { unsigned rva, size; u64 hash; };
const Range CODE[] = {
    { 0x5A920, 0x1D5, 0x4668869763A19E4Bull },   // InverseTransformPosition
    { 0x5AB00, 0x12F, 0xF42413E9EF8956C7ull },   // SetGlobalT
    { 0x5AC30, 0x115, 0x86D3856613C2DC41ull },   // InverseTransformRotation
    { 0x5AD50, 0x156, 0xDDF0D8BCE29A5A9Full },   // SetGlobalR
    { 0x5A410, 0x12F, 0x2743D0995DE537F0ull },   // SetLocalR
    { 0x5A540, 0x24F, 0xBDBA70B67281FAFBull },   // SetLocalS
    { 0x676BB0, 0x9D, 0xDC6C763C6A11D389ull },   // TransformHandle::SetPosition
    { 0x676F60, 0x94, 0x9F331A0A80486042ull },   // TransformHandle::SetRotation
    { 0x677360, 0xA0, 0x41319830416507EFull },   // TransformHandle::SetLocalScale
    { 0x674BD0, 0x9C, 0x554E4069C390D5F9ull },   // TransformChangeDispatch::QueueTransformChangeIfHasChanged
    { 0xCD240, 0x3C, 0xC246BAB9FDAC07F1ull },    // Transform.position =
    { 0xCD380, 0x3C, 0x4EC1DDAB9A4E968Full },    // Transform.rotation =
    { 0xCD4D0, 0x3C, 0x161FDB6EDD15C70Eull },    // Transform.localScale =
    { 0xB3C20, 0x28, 0x65BBEDB97A7AAECBull },    // Quaternion.Internal_FromEulerRad
    { 0x341D90, 0x29E, 0x7623251C4AEA2391ull },  // Camera::ScreenToWorldPoint
    { 0xCD210, 0x30, 0x76833F6CA91B3629ull },    // Transform.position
    { 0xCD330, 0x30, 0x74AB8359776F11DDull },    // Transform.rotation
    { 0xCD4A0, 0x30, 0x2FF5D64EF1D19E3Eull },    // Transform.localScale
    { 0xB3C50, 0x28, 0x4BDC464C6EE3D8B7ull },    // Quaternion.Internal_ToEulerRad
    { 0x6B1E0, 0x95, 0x9B43543EDDA7671Aull },    // SpriteRenderer.color =
};
enum { SET_T = 0x5AB00, SET_R = 0x5AD50, SET_S = 0x5A540, QUEUE = 0x674BD0, SET_POSITION = 0xCD240, EULER = 0xB3C20, TO_WORLD = 0x341D90, GET_POSITION = 0xCD210, GET_ROTATION = 0xCD330, GET_SIZE = 0xCD4A0, TO_EULER = 0xB3C50, SET_COLOR = 0x6B1E0, SPRITE_COLOR = 0x1EC, SPRITE_OFF = 0x138, DISPATCH = 0x2273230 };
struct Access { char* hierarchy; int index, pad; };
typedef bool(__fastcall* SetPlace)(const Access*, const float*); typedef bool(__fastcall* SetSize)(const Access*, const float*, u64);
typedef void(__fastcall* Queue)(void*, char*); typedef void(__fastcall* SetWhole)(char*, const float*); typedef void(__fastcall* Euler)(const float*, float*); typedef void(__fastcall* Read)(char*, float*); typedef void*(__fastcall* ToWorld)(void*, float*, const float*, int);
char* module_;

struct Slot { char* deco; int mark, angle; float turn[4], made[4]; char* key; int epoch, full; };   // mark: 4 * ownership version + 1 (the GPU places it) + 2 (managed code only); angle: bits of the angle that turn belongs to
// made/key/epoch/full: what the managed part of a particle (its size, the camera scale) or of a tile shape (outline, version of the outlines) was made from
struct Frame { u64 type, camera, parent; int parentIndex, detached, mark, mask; float x, y; int done, owned; u64 text, object, particle, look, view; float zoom, turn, rx, ry, rw, rh, tile; int epoch, general, touched, wide, floorKind, planetKind, sizes, editor, stick, frame, held, below; const u64* poked; };   // type: vtable pointer of scrVisualDecoration; parent: hierarchy of the decoration manager
static_assert(sizeof(Frame) == 184, "LateBatch.Frame");
// Field offsets, filled in by the managed side in this order.
enum { PTR, HITBOX, MASKING, MESH_ON, SHOWN, ALPHA, PLANET, STICK, LOCK_ROT, LOCK_SCALE, PARALLAX, PIVOT, PLACE, ANGLE, EXTENT, FACTOR, IMAGE, SHIFT, START_ROT,
    P_INITED, P_DECO, P_OWNER, P_PIVOT, P_CAMERA, P_CLAMP, P_KEEP_X, P_KEEP_Y, P_START, P_CAM, P_MX, P_MY, P_END, P_REL, D_TEXT, TEXT_A, D_KIND, D_FLOOR, FLOOR_A, FLOOR_LOOK, LOOK_MESH, MESH_KEY, D_BORDER, D_PLANET, D_SYSTEM, D_INNER, D_GIZMO, S_SYSTEM, S_INNER, S_LOCAL, S_HAS_LOCAL, S_GIZMO, S_HAS_EDITOR, D_TILE, D_ORIGIN, D_COLOR, D_OPACITY, D_SPRITE, LINES_D, LINES_P, LINES };

inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline int I(const char* p, int o) { return *reinterpret_cast<const int*>(p + o); }
inline unsigned char B(const char* p, int o) { return *reinterpret_cast<const unsigned char*>(p + o); }
inline float F(const char* p, int o) { return *reinterpret_cast<const float*>(p + o); }
inline void W(char* p, int o, float v) { *reinterpret_cast<float*>(p + o) = v; }
inline void Hint(const char* p) { _mm_prefetch(p, _MM_HINT_T0); }
inline void Own(const char* p) { _m_prefetchw(const_cast<char*>(p)); }
}

extern "C" int __stdcall sf_late_init(char* module)
{
    for (int i = 0; i < static_cast<int>(sizeof(CODE) / sizeof(CODE[0])); i++)
    {
        const u64 h = CodeHash(module + CODE[i].rva, CODE[i].size);
        if (h != CODE[i].hash) return i + 1;
    }
    module_ = module; return 0;
}

// list: the decorations, slot: one record per place in the list (kept between frames). Returns how many places were left to the managed code (rest, ascending).
// a sprite that is kept from being drawn (forceRenderingOff)
inline bool Unseen(const char* sprite, int ptr) { const char* q = sprite ? P(sprite, ptr) : nullptr; return q && B(q, SPRITE_OFF) != 0; }

extern "C" int __stdcall sf_late_decos(char* const* list, Slot* slot, int n, const int* o, Frame* f, int* rest)
{
    enum { N = 16 }; if (!module_ || (reinterpret_cast<size_t>(slot) & 15)) return -1;
    const SetPlace setT = reinterpret_cast<SetPlace>(module_ + SET_T), setR = reinterpret_cast<SetPlace>(module_ + SET_R); const SetSize setS = reinterpret_cast<SetSize>(module_ + SET_S);
    const Queue queue = reinterpret_cast<Queue>(module_ + QUEUE); void* dispatch = *reinterpret_cast<void**>(module_ + DISPATCH); char* const shared = reinterpret_cast<char*>(f->parent);
    const int nd = o[LINES_D], np = o[LINES_P]; const int *od = o + LINES, *op = od + nd; int left = 0, done = 0, owned = 0, touched = 0, held = 0; bool moved = false;
    const bool general = f->general != 0; enum { SPOTS = 8 }; float relX[SPOTS], relY[SPOTS], atX[SPOTS], atY[SPOTS]; int spots = 0, nextSpot = 0;
    for (int i = 0; i < N && i < n; i++) if (list[i]) for (int k = 0; k < nd; k++) Hint(list[i] + od[k]);
    for (int from = 0; from < n; from += N)
    {
        const int m = n - from < N ? n - from : N; char *deco[N], *para[N], *pivot[N], *tree[N], *host[N]; int at[N]; unsigned char state[N], kind[N], nil[N];   // state: 0 = managed, 1 = ours, 2 = nothing to do
        for (int i = from + N; i < from + 2 * N && i < n; i++) if (list[i]) for (int k = 0; k < nd; k++) Hint(list[i] + od[k]);   // the next batch meanwhile
        for (int i = 0; i < m; i++)
        {
            const char* d = deco[i] = list[from + i]; Slot& s = slot[from + i]; state[i] = nil[i] = 0;
            if (!d || s.deco != d || (s.mark & ~3) != f->mark || s.mark & 2) continue;
            if (s.mark & 1) { state[i] = 2; owned++; continue; }
            const u64 v = *reinterpret_cast<const u64*>(d); kind[i] = 0;
            if (v != f->type)
            {
                if (!general || I(d, o[HITBOX]) != 0 || !P(d, o[PTR]) || P(d, o[PLANET]) || B(d, o[STICK])) continue;
                if (v == f->text)
                {
                    const char* text = P(d, o[D_TEXT]); if (!text) continue;
                    if (!B(d, o[SHOWN]) || F(text, o[TEXT_A]) == 0.0f) { state[i] = 2; owned++; continue; }      // not visible: the game does nothing with it either
                    kind[i] = 1;
                }
                else if (v == f->object)
                {
                    if (I(d, o[D_KIND]) == f->planetKind)
                    {
                        // made: the transform that holds the size of the box, and that size. A planet counts as visible at any alpha
                        const char* look = P(d, o[D_PLANET]); if (!B(d, o[SHOWN]) || s.full != 2 || !look || look != s.key || !P(look, o[PTR])) continue;
                        kind[i] = 4; Hint(*reinterpret_cast<char* const*>(s.made) + 0x28);
                    }
                    else
                    {
                    const char* tile = P(d, o[D_FLOOR]); if (!B(d, o[SHOWN]) || I(d, o[D_KIND]) != f->floorKind || !s.full || !tile || F(tile, o[FLOOR_A]) == 0.0f) continue;
                    const char* look = P(tile, o[FLOOR_LOOK]); const char* mesh = look && *reinterpret_cast<const u64*>(look) == f->look ? P(look, o[LOOK_MESH]) : nullptr; if (!mesh) continue;
                    const char* key = P(mesh, o[MESH_KEY]); if (key && (key != s.key || s.epoch != f->epoch)) continue; kind[i] = 2;
                    }
                }
                else if (v == f->particle) { if (!B(d, o[SHOWN]) || !s.full) continue; kind[i] = 3; if (s.key) { Own(s.key + o[S_LOCAL]); Hint(P(d, o[D_INNER]) + o[PTR]); } }
                else continue;
            }
            else if (I(d, o[HITBOX]) != 0 || B(d, o[MESH_ON]) || !B(d, o[SHOWN]) || (F(d, o[ALPHA]) == 0.0f && I(d, o[MASKING]) != f->mask) ||   // a mask counts as visible at any alpha
                 (f->below && F(d, o[ALPHA]) < 0.0f && I(d, o[MASKING]) != f->mask && !B(d, o[STICK]) && Unseen(P(d, o[D_SPRITE]), o[PTR])) ||   // drawn by nobody although the game calls it visible: put to sleep by the managed side
                 P(d, o[PLANET]) || (!general && (B(d, o[LOCK_ROT]) || B(d, o[LOCK_SCALE])))) continue;
            else if (B(d, o[STICK]))
            {
                host[i] = P(d, o[D_TILE]); const char* sprite = P(d, o[D_SPRITE]); if (!f->stick || !host[i] || !sprite || I(d, o[MASKING]) == f->mask) continue;
                kind[i] = 5; Hint(host[i] + o[PTR]); Hint(host[i] + o[FLOOR_A]); Hint(sprite + o[PTR]); Hint(d + o[D_ORIGIN]); Hint(d + o[D_COLOR]); Hint(d + o[D_OPACITY]);
            }
            if (f->poked && kind[i] <= 1 && (kind[i] == 1 || I(d, o[MASKING]) != f->mask))
            {
                const float factor = F(d, o[FACTOR]);
                if (F(d, o[EXTENT]) * (factor * F(d, o[IMAGE])) == 0.0f || F(d, o[EXTENT] + 4) * (factor * F(d, o[IMAGE] + 4)) == 0.0f)
                {
                    const u64 spot = (reinterpret_cast<u64>(d) >> 4) * 0x9E3779B97F4A7C15ull >> 54;
                    if ((s.epoch == f->frame - 1 || s.epoch == f->frame) && !(f->poked[spot >> 6] >> (spot & 63) & 1)) { s.epoch = f->frame; state[i] = 2; done++; held++; continue; }
                    nil[i] = 1;
                }
            }
            para[i] = P(d, o[PARALLAX]); pivot[i] = P(d, o[PIVOT]); if (!para[i] || !pivot[i]) continue;
            for (int k = 0; k < np; k++) Own(para[i] + op[k]); Hint(pivot[i] + o[PTR]); state[i] = 1;
        }
        for (int i = 0; i < m; i++) if (state[i] == 1)
        {
            const char* p = para[i];
            if (!B(p, o[P_INITED]) || !B(p, o[P_DECO]) || P(p, o[P_OWNER]) != deco[i] || P(p, o[P_PIVOT]) != pivot[i] || P(p, o[P_CAMERA]) != reinterpret_cast<char*>(f->camera)
                || (!general && (B(p, o[P_CLAMP]) || B(p, o[P_KEEP_X]) || B(p, o[P_KEEP_Y])))) { state[i] = 0; continue; }
            pivot[i] = P(pivot[i], o[PTR]); if (!pivot[i]) { state[i] = 0; continue; }
            Hint(pivot[i] + 0x28);
            if (kind[i] == 5) { host[i] = P(host[i], o[PTR]); if (!host[i]) { state[i] = 0; continue; } Hint(host[i] + 0x20); const char* q = P(P(deco[i], o[D_SPRITE]), o[PTR]); if (q) { Hint(q + SPRITE_COLOR); Hint(q + SPRITE_OFF); } }
            if (kind[i] == 3) { const char* q = P(deco[i], o[D_INNER]); if (q && P(q, o[PTR])) Hint(P(q, o[PTR]) + 0x28); }
            else if (kind[i] == 4) { const char* q = *reinterpret_cast<char* const*>(slot[from + i].made); const char* h = P(q, 0x28); if (h) Hint(P(h, 0x18) + 48 * static_cast<long long>(I(q, 0x30)) + 32); }
        }
        for (int i = 0; i < m; i++) if (state[i] == 1) { tree[i] = P(pivot[i], 0x28); at[i] = I(pivot[i], 0x30); if (!tree[i]) { state[i] = 0; continue; } if (tree[i] != shared) { Hint(tree[i]); Hint(tree[i] + 0x40); } if (kind[i] == 5) { host[i] = P(host[i], 0x20); Hint(host[i] + 0x20); } }
        for (int i = 0; i < m; i++) if (state[i] == 1)
        {
            const char* h = tree[i]; const long long k = at[i]; if (h != shared && !(f->detached && k == 0)) { state[i] = 0; continue; }
            if (kind[i] == 5) { host[i] = P(host[i], 0x20); Hint(host[i] + 8); }   // the components of the tile's object, its transform first
            const char* trs = P(h, 0x18) + 48 * k; Own(trs); Own(trs + 47); Own(P(h, 0x48) + 8 * k); Hint(P(h, 0x50) + 8 * k); Hint(P(h, 0x28) + 4 * k); Hint(P(h, 0x70) + 4 * k); Hint(P(h, 0x68) + k); Hint(P(h, 0x20) + 4 * k);
        }
        for (int i = 0; i < m; i++)
        {
            if (state[i] == 2) continue;
            if (state[i] == 1 && tree[i] == shared && I(P(shared, 0x20), 4 * at[i]) != f->parentIndex) state[i] = 0;   // not directly under the manager
            if (state[i] == 0) { rest[left++] = from + i; continue; }
            const char* d = deco[i]; char* p = para[i]; Slot& s = slot[from + i];
            const float ix = F(d, o[IMAGE]), iy = F(d, o[IMAGE] + 4), factor = F(d, o[FACTOR]); float cx = factor * ix, cy = factor * iy; if (B(d, o[LOCK_SCALE])) { cx = f->zoom * cx; cy = f->zoom * cy; }
            const char *inner = nullptr, *gizmo = nullptr;
            if (kind[i] == 3)
            {
                const float now[4] = { F(d, o[EXTENT]), F(d, o[EXTENT] + 4), cx, cy };
                if (memcmp(now, s.made, 16))
                {
                    // Only the camera scale may differ: then nothing but the inner transform (and the editor's gizmo) changes. ParticleFix remembers what they hold, so its record is kept up to date
                    const char *system = P(d, o[D_SYSTEM]), *q = P(d, o[D_INNER]), *g = P(d, o[D_GIZMO]); bool fine = f->sizes && s.key && !memcmp(now, s.made, 8) && system && q && P(system, o[PTR]) && P(s.key, o[S_SYSTEM]) == system && P(s.key, o[S_INNER]) == q && B(s.key, o[S_HAS_LOCAL]);
                    if (fine) { inner = P(q, o[PTR]); fine = inner && P(inner, 0x28) == tree[i]; }
                    if (fine && f->editor) { fine = B(s.key, o[S_HAS_EDITOR]) != 0; gizmo = g ? P(g, o[PTR]) : nullptr; if (gizmo && P(gizmo, 0x28) != tree[i]) fine = false; }
                    if (!fine) { rest[left++] = from + i; continue; }
                }
            }
            else if (kind[i] == 4)
            {
                const char* q = *reinterpret_cast<char* const*>(s.made); const char* h = P(q, 0x28);
                if (!h || memcmp(P(h, 0x18) + 48 * static_cast<long long>(I(q, 0x30)) + 32, s.made + 2, 8)) { rest[left++] = from + i; continue; }   // the size of the planet's box changes: managed
            }
            float tileX = 0, tileY = 0, tileTurn = 0, wideX = 1, wideY = 1; alignas(16) float paint[4] = {}; char* sprite = nullptr;
            if (kind[i] == 5)
            {
                // scrDecoration.stickToFloor: the tile's place counts from where it was, its angle and size are added on, its opacity multiplies the colour
                char* t = P(host[i], 8); alignas(16) float spot[4], turn[4], big[4]; reinterpret_cast<Read>(module_ + GET_POSITION)(t, spot); reinterpret_cast<Read>(module_ + GET_ROTATION)(t, turn); reinterpret_cast<Read>(module_ + GET_SIZE)(t, big);
                if (!s.full || memcmp(turn, s.made, 16))
                {
                    alignas(16) float e[4]; reinterpret_cast<Euler>(module_ + TO_EULER)(turn, e); float z = e[2] * 57.29578f; const float top = z - 359.99427f;   // Quaternion.eulerAngles
                    if ((top > -0.001f && top < 0.001f) || z != z) { rest[left++] = from + i; continue; }   // at the edge the rounding of the managed comparison would matter
                    if (z < -0.005729578f) z = z + 360.0f; else if (top > 0) z = z - 360.0f;
                    memcpy(s.made, turn, 16); memcpy(&s.epoch, &z, 4); s.full = 1;
                }
                memcpy(&tileTurn, &s.epoch, 4); tileX = spot[0] - F(d, o[D_ORIGIN]); tileY = spot[1] - F(d, o[D_ORIGIN] + 4); wideX = big[0]; wideY = big[1];
                const float own = F(d, o[D_COLOR] + 12), opacity = F(d, o[D_OPACITY]), under = F(P(d, o[D_TILE]), o[FLOOR_A]); memcpy(paint, d + o[D_COLOR], 12);
                paint[3] = f->wide ? static_cast<float>(static_cast<double>(own) * static_cast<double>(opacity) * static_cast<double>(under)) : own * opacity * under;
                sprite = P(P(d, o[D_SPRITE]), o[PTR]); if (!sprite || !(paint[3] > 0.0f) || !(F(d, o[ALPHA]) > 0.0f) || B(sprite, SPRITE_OFF)) { rest[left++] = from + i; continue; }   // appears or disappears: managed
                if (!memcmp(paint, d + o[ALPHA] - 12, 16) && !memcmp(paint, sprite + SPRITE_COLOR, 16)) sprite = nullptr;
            }
            // UpdatePosition -> SetNewStartPosition -> SetTrans (none of the locks, no planet to follow): every line is one rounding per component, as in the managed code
            float px = F(d, o[PLACE]) + 0.0f, py = F(d, o[PLACE] + 4) + 0.0f; if (kind[i] == 5) { px = px + tileX; py = py + tileY; }
            W(p, o[P_START], px); W(p, o[P_START] + 4, py); W(p, o[P_CAM], px); W(p, o[P_CAM] + 4, py); W(p, o[P_CAM] + 8, 0.0f);
            const float dx = f->x - px, dy = f->y - py; const float sx = dx * F(p, o[P_MX]), sy = dy * F(p, o[P_MY]); float ux = sx + px, uy = sy + py;
            if (B(p, o[P_CLAMP]))
            {
                const float x = F(p, o[P_REL]), y = F(p, o[P_REL] + 4);
                int spot = 0; while (spot < spots && !(relX[spot] == x && relY[spot] == y)) spot++;
                if (spot == spots) { spot = nextSpot; nextSpot = (nextSpot + 1) % SPOTS; if (spots < SPOTS) spots++; const float vx = f->rw * x, vy = f->rh * y; alignas(16) const float from2[4] = { f->rx + vx, f->ry + vy, 0.0f, 0.0f }; alignas(16) float to[4]; reinterpret_cast<ToWorld>(module_ + TO_WORLD)(reinterpret_cast<void*>(f->view), to, from2, 2); atX[spot] = to[0]; atY[spot] = to[1]; relX[spot] = x; relY[spot] = y; }
                ux = atX[spot]; uy = atY[spot];
            }
            else { if (B(p, o[P_KEEP_X])) ux = px; if (B(p, o[P_KEEP_Y])) uy = py; }
            const float ax = F(d, o[SHIFT]) * cx, ay = F(d, o[SHIFT] + 4) * cy; const float bx = ax / ix, by = ay / iy; const float rx = ux + bx, ry = uy + by;
            W(p, o[P_END], rx); W(p, o[P_END] + 4, ry);
            float angle = F(d, o[START_ROT]) + F(d, o[ANGLE]);
            if (kind[i] == 5 || B(d, o[LOCK_ROT])) { const float more = kind[i] == 5 ? tileTurn : f->turn; angle = f->wide ? static_cast<float>(static_cast<double>(F(d, o[START_ROT])) + static_cast<double>(F(d, o[ANGLE])) + static_cast<double>(more)) : angle + more; }
            const int bits = _mm_cvtsi128_si32(_mm_castps_si128(_mm_set_ss(angle)));
            if (bits != s.angle || angle != angle) { alignas(16) const float e[4] = { 0.0f, 0.0f, angle * 0.0174532924f, 0.0f }; reinterpret_cast<Euler>(module_ + EULER)(e, s.turn); s.angle = bits; }
            // the engine compares these with aligned loads
            alignas(16) const float place[4] = { rx, ry, 0.0f, 0.0f }; alignas(16) float size[4] = { F(d, o[EXTENT]) * cx, F(d, o[EXTENT] + 4) * cy, 1.0f, 0.0f }; if (kind[i] == 5) { size[0] = size[0] * wideX; size[1] = size[1] * wideY; } const Access a = { tree[i], at[i], 0 }; bool changed = false;
            if (*reinterpret_cast<void**>(tree[i])) reinterpret_cast<SetWhole>(module_ + SET_POSITION)(pivot[i], place);   // waits for the job and clears the mark
            else changed = setT(&a, place);
            changed |= setR(&a, s.turn); if (kind[i] != 3) changed |= setS(&a, size, 0); done++;
            if (nil[i]) s.epoch = f->frame;   // the engine holds the size 0 from here on
            if (inner)
            {
                alignas(16) const float in[4] = { cx, cy, 0.0f, 0.0f }; const Access b = { tree[i], I(inner, 0x30), 0 }; changed |= setS(&b, in, 0); W(s.key, o[S_LOCAL], cx); W(s.key, o[S_LOCAL] + 4, cy); W(s.key, o[S_LOCAL] + 8, 0.0f);
                if (f->editor)
                {
                    alignas(16) const float out[4] = { 1.0f / cx, 1.0f / cy, 0.0f, 0.0f }; if (gizmo) { const Access c = { tree[i], I(gizmo, 0x30), 0 }; changed |= setS(&c, out, 0); }
                    W(s.key, o[S_GIZMO], out[0]); W(s.key, o[S_GIZMO] + 4, out[1]); W(s.key, o[S_GIZMO] + 8, 0.0f);
                }
                s.made[2] = cx; s.made[3] = cy;
            }
            if (sprite) { memcpy(const_cast<char*>(d) + o[ALPHA] - 12, paint, 16); reinterpret_cast<SetWhole>(module_ + SET_COLOR)(sprite, paint); }
            if (kind[i] == 4) { char* b = const_cast<char*>(d) + o[D_BORDER]; W(b, 0, 1.0f); W(b, 4, 1.0f); }
            if (kind[i] == 2) { char* b = const_cast<char*>(d) + o[D_BORDER]; W(b, 0, f->tile); W(b, 4, 1.0f); if (changed) rest[n - 1 - touched++] = from + i; }   // from the end of the list: objects that moved
            if (changed) { if (tree[i] == shared) moved = true; else queue(dispatch, tree[i]); }
        }
    }
    if (moved) queue(dispatch, shared);
    f->done = done; f->owned = owned; f->touched = touched; f->held = held; return left;
}
