// StutterFix: is this decoration still exactly as the last reset left it? (2026-12-29)
//
// The game resets every decoration when a level starts playing in the editor and once more when it stops (scrDecorationManager.ResetDecorations -> scrDecoration.Setup). When nobody touched
// anything in the edit view in between, all of that writes what is already there: 28,835 of 28,835 decorations on Arche (0.24 s), and after a stop nearly all of them again.
// Right after a reset a copy is kept of everything the reset decides about an image: the whole script object, its scrParallax, the two transforms, and the sprite renderer's order, switch, picture,
// colour and material. At the next reset the copy is compared with what is there now. Sixteen decorations are walked one level at a time, so the waits for memory overlap.
// This only reads the game's memory. What to do with the answer (and the tags, tiles, images and camera, which live elsewhere) is decided in DecoKeep.cs. Main thread only.
#include <windows.h>
#include <string.h>
#include <xmmintrin.h>

namespace {
typedef unsigned long long u64;
enum { PTR, DECO_SIZE, PAR_SIZE, PAR_END, PARALLAX, PIVOT, CHILD, SPRITE, COLLIDER, BORDERS };   // filled in by the managed side in this order
struct Drawn { char* sprite; u64 order; unsigned enabled, active; unsigned look[5]; int material, count; };   // order: sorting order and layer; look: picture and colour
enum { HEAD = 16, SELF = 0x46, GO = 0x20, ON = 0x28, PARTS = 0x20, TREE = 0x28, INDEX = 0x30, LOCAL = 0x18, SR_ORDER = 0x1B4, SR_ON = 0x1BC, SR_LOOK = 0x1E8, SR_MATERIALS = 0x140, SR_COUNT = 0x150 };
const float NONE[12] = {};
inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline void Hint(const char* p) { _mm_prefetch(p, _MM_HINT_T0); }
inline void Lines(const char* p, int size) { for (int i = 0; i < size; i += 64) Hint(p + i); Hint(p + size - 1); }
}

// list: the decorations, store: one row of `stride` bytes per place in the list, mark: one byte per place.
// mode 0 keeps the rows whose mark is not 0. mode 1 answers in mark: 0 different, 1 the same, 2 the same but standing elsewhere (the camera moved); +4 the editor's click box is off.
// why: how many failed at which step. Returns how many rows were kept / are the same.
extern "C" int __stdcall sf_keep_decos(char* const* list, char* store, int stride, int n, const int* o, unsigned char* mark, int mode, int* why)
{
    enum { N = 16 }; const int size = o[DECO_SIZE], psize = o[PAR_SIZE], end = o[PAR_END]; const int atPar = HEAD + ((size + 15) & ~15), atChild = atPar + ((psize + 15) & ~15), atPivot = atChild + 48, atFrame = atPivot + 48, atDrawn = atFrame + 48;
    if (stride < atDrawn + static_cast<int>(sizeof(Drawn)) || size < 64 || psize < end + 8) return -1;
    int same = 0;
    for (int from = 0; from < n; from += N)
    {
        const int m = n - from < N ? n - from : N; char *deco[N], *par[N], *part[N][4], *mat[N], *box[N]; const float* local[N][3]; bool good[N];   // part: pivot, child, sprite, click box (engine objects); box: the selection frame, whose place only a reset is sure to write
        for (int i = from + N; i < from + 2 * N && i < n; i++) if (list[i] && (mode || mark[i])) { Lines(list[i], size); if (mode) Lines(store + static_cast<size_t>(stride) * i, stride); }
        for (int i = 0; i < m; i++)
        {
            char* d = deco[i] = list[from + i]; const char* row = store + static_cast<size_t>(stride) * (from + i);
            good[i] = d && (mode ? *reinterpret_cast<char* const*>(row) == d : mark[from + i] != 0) && P(d, o[PTR]); if (!good[i]) continue;
            par[i] = P(d, o[PARALLAX]); if (!par[i]) { good[i] = false; continue; }
            Lines(par[i], psize); for (int k = 0; k < 4; k++) { part[i][k] = P(d, o[PIVOT + k]); if (part[i][k]) Hint(part[i][k] + o[PTR]); else if (k < 3) good[i] = false; }
            box[i] = P(d, o[BORDERS]); if (box[i]) Hint(box[i] + o[PTR]);
        }
        for (int i = 0; i < m; i++) if (good[i])
        {
            if (box[i]) { box[i] = P(box[i], o[PTR]); if (box[i]) Hint(box[i] + PARTS); }
            for (int k = 0; k < 4; k++) if (part[i][k]) { part[i][k] = P(part[i][k], o[PTR]); if (!part[i][k]) { if (k < 3) good[i] = false; } else if (k < 2 || k == 3) Hint(part[i][k] + GO); }
            if (good[i]) { const char* s = part[i][2]; Hint(s + SR_MATERIALS); Hint(s + SR_COUNT); Hint(s + SR_ORDER); Hint(s + SR_LOOK); Hint(s + SR_LOOK + 19); Hint(s + GO); }
        }
        for (int i = 0; i < m; i++) if (good[i])
        {
            if (box[i]) { box[i] = P(box[i], PARTS); if (box[i]) Hint(box[i]); }
            for (int k = 0; k < 2; k++) Hint(P(part[i][k], TREE)); Hint(P(part[i][2], GO) + SELF); mat[i] = P(part[i][2], SR_MATERIALS); if (mat[i]) Hint(mat[i]); if (part[i][3]) Hint(P(part[i][3], GO) + SELF);
        }
        for (int i = 0; i < m; i++) if (good[i] && box[i]) { box[i] = P(box[i], 8); if (box[i]) Hint(box[i] + TREE); }   // the first part of any object is its transform
        for (int i = 0; i < m; i++) if (good[i]) for (int k = 0; k < 3; k++)
        {
            const char* t = k < 2 ? part[i][k] : box[i]; if (!t) { local[i][k] = NONE; continue; }
            const char* h = P(t, TREE); if (!h || *reinterpret_cast<const u64*>(h) != 0) { good[i] = false; why[5]++; break; }   // a job may be writing here
            local[i][k] = reinterpret_cast<const float*>(P(h, LOCAL) + static_cast<size_t>(*reinterpret_cast<const unsigned*>(t + INDEX)) * 48); Hint(reinterpret_cast<const char*>(local[i][k])); Hint(reinterpret_cast<const char*>(local[i][k]) + 47);
        }
        for (int i = 0; i < m; i++)
        {
            char* row = store + static_cast<size_t>(stride) * (from + i); unsigned char& out = mark[from + i];
            if (!mode && !out) continue;
            if (!good[i]) { if (!mode) *reinterpret_cast<char**>(row) = nullptr; else why[0]++; out = 0; continue; }
            const char* s = part[i][2]; Drawn now; memset(&now, 0, sizeof now);
            now.sprite = part[i][2]; memcpy(&now.order, s + SR_ORDER, 4); now.enabled = *reinterpret_cast<const unsigned char*>(s + SR_ON); now.active = *reinterpret_cast<const unsigned char*>(P(s, GO) + SELF);
            memcpy(now.look, s + SR_LOOK, 20); now.count = *reinterpret_cast<const int*>(s + SR_COUNT); now.material = now.count > 0 && mat[i] ? *reinterpret_cast<const int*>(mat[i]) : 0;
            if (!mode)
            {
                *reinterpret_cast<char**>(row) = deco[i]; memcpy(row + HEAD, deco[i], size); memcpy(row + atPar, par[i], psize);
                memcpy(row + atChild, local[i][1], 48); memcpy(row + atPivot, local[i][0], 48); memcpy(row + atFrame, local[i][2], 48); memcpy(row + atDrawn, &now, sizeof now); same++; continue;
            }
            out = 0;
            if (memcmp(row + HEAD + 16, deco[i] + 16, size - 16) != 0) { why[1]++; continue; }                                             // the first 16 bytes belong to the runtime
            const char* q = row + atPar; if (memcmp(q + 16, par[i] + 16, end - 16) != 0 || memcmp(q + end + 8, par[i] + end + 8, psize - end - 8) != 0) { why[2]++; continue; }
            if (memcmp(row + atChild, local[i][1], 48) != 0) { why[3]++; continue; }
            if (memcmp(row + atFrame, local[i][2], 48) != 0) { why[6]++; continue; }
            if (memcmp(row + atDrawn, &now, sizeof now) != 0) { why[4]++; continue; }
            const bool still = memcmp(q + end, par[i] + end, 8) == 0 && memcmp(row + atPivot, local[i][0], 48) == 0;
            const char* c = part[i][3]; const bool click = !c || (*reinterpret_cast<const unsigned char*>(c + ON) && *reinterpret_cast<const unsigned char*>(P(c, GO) + SELF));
            out = static_cast<unsigned char>((still ? 1 : 2) | (click ? 0 : 4)); same++;
        }
    }
    return same;
}
