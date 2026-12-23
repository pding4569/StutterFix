// StutterFix: the start of a decoration effect on decorations the GPU path draws, all targets in one pass (2026-12-23).
// An effect writes the same few channels for every decoration of its tags. The managed loop looks each one up in a dictionary and then goes through the
// channel, anchor, source and slice arrays one decoration at a time, and nearly all of its time is waiting for memory: Arche 219.6 s moves and colours 14,269
// decorations in one effect (11.4 ms) and 8,691 in the next (6.9 ms). Here the decoration is found by its address in a table, and the memory of the next
// sixteen is on its way before they are written. The values, the order of the writes and the dirty marks are those of the managed code
// (ApplyGpuLiveEffectToTarget, PropagateEffectToSlices, MarkEffectDirty). It stops at the first decoration the GPU path does not own. Main thread only.
#include <windows.h>
#include <intrin.h>
#include <string.h>
#include <xmmintrin.h>

namespace {
typedef unsigned long long u64;
typedef unsigned char u8;
struct Channel { float start, change, end; int source; };
struct Anchor { float hi, lo, duration, start, end, target, over, period; unsigned ease, scale, clock, valid; };
struct Slice { const int* item; Channel* channels; Anchor* anchors; u8* dirty; int *first, *end; u8* alpha; int* pending; int blocks, alphas, count, min, max, track; };
struct Call
{
    void* const* items; const u8* fallback; Channel* master; Anchor* anchor; int *source, *old, *found; long long *order, *engine; u8* observed; Slice* slice; long long next;
    int from, to, start, channels, slices, fallbacks, masters, slot, moved, stamps, orders; float duration, over, period; unsigned ease;
    int c[16]; float raw[16]; int stamp[16], stampOrder[16];
};
static_assert(sizeof(void*) == 8 && sizeof(Channel) == 16 && sizeof(Anchor) == 48 && sizeof(Slice) == 88 && sizeof(Call) == 416, "the managed side has the same sizes");
struct Entry { const void* key; int master, pad; };
Entry* table_; unsigned mask_, room_;

inline unsigned Hash(const void* p) { return (unsigned)((reinterpret_cast<u64>(p) >> 4) * 0x9E3779B97F4A7C15ull >> 40); }
inline void Fetch(const void* p) { _mm_prefetch(static_cast<const char*>(p), _MM_HINT_T0); }
inline int Find(const void* p)
{
    for (unsigned h = Hash(p) & mask_;; h = (h + 1) & mask_) { if (table_[h].key == p) return table_[h].master; if (!table_[h].key) return -1; }
}
inline bool Finite(float v) { return v - v == 0; }
// GpuDecoAlphaPolicy.Hidden
inline bool Hidden(const Channel& a, const Channel& b) { return Finite(a.end) && Finite(b.end) && ((a.source < 0 && a.end <= 0) || (b.source < 0 && b.end <= 0)); }
inline void Write(Channel& l, Anchor& a, float start, float change, float end, float target, const Call* f, int source)
{
    l.start = start; l.change = change; l.end = end; l.source = source; a.valid = 1; a.hi = 0; a.lo = 0; a.start = start; a.end = end; a.target = target; a.scale = 0;
    if (source >= 0) { a.clock = (unsigned)source; a.duration = f->duration; a.over = f->over; a.period = f->period; a.ease = f->ease; }
    else { a.clock = 0; a.duration = 0; a.over = 0; a.period = 0; a.ease = 1; }
}
}

// decos[i] is the decoration of master i. The managed dictionary keeps the objects alive while the table is in use.
extern "C" __declspec(dllexport) int __stdcall sf_fx_map(void* const* decos, int n)
{
    unsigned need = 64; while (need < (unsigned)n * 4) need *= 2;
    if (need > room_) { if (table_) VirtualFree(table_, 0, MEM_RELEASE); table_ = static_cast<Entry*>(VirtualAlloc(nullptr, need * sizeof(Entry), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE)); room_ = table_ ? need : 0; if (!table_) return -2; }
    else memset(table_, 0, need * sizeof(Entry));
    mask_ = need - 1;
    for (int i = 0; i < n; i++)
    {
        if (!decos[i]) return -3; unsigned h = Hash(decos[i]) & mask_; while (table_[h].key) { if (table_[h].key == decos[i]) return -4; h = (h + 1) & mask_; }
        table_[h].key = decos[i]; table_[h].master = i;
    }
    return 0;
}

// Returns how many targets were done, from f->from on.
extern "C" __declspec(dllexport) int __stdcall sf_fx_set(Call* f)
{
    f->moved = 0; if (!table_ || f->channels <= 0) return 0;
    const int n = f->channels; unsigned mask = 0; bool origin = false; int lines[2][16], count[2] = { 0, 0 };   // the cache lines of one decoration in the channel and the anchor arrays
    for (int k = 0; k < n; k++)
    {
        const int c = f->c[k]; if (c < 0 || c > 15) return 0; mask |= 1u << c; if (c < 2) origin = true;
        const int at[2] = { (int)(((reinterpret_cast<u64>(f->master) & 63) + c * 16) & ~63ull), (int)(((reinterpret_cast<u64>(f->anchor) & 63) + c * 48) & ~63ull) };
        for (int w = 0; w < 2; w++) { bool have = false; for (int q = 0; q < count[w]; q++) have |= lines[w][q] == at[w]; if (!have) lines[w][count[w]++] = at[w]; }
        if (c * 48 % 64 > 16) { const int next = at[1] + 64; bool have = false; for (int q = 0; q < count[1]; q++) have |= lines[1][q] == next; if (!have && count[1] < 16) lines[1][count[1]++] = next; }
    }
    unsigned long low, high; _BitScanForward(&low, mask); _BitScanReverse(&high, mask); const bool alpha = (mask & 0xC00) != 0;
    char *const channelBase = reinterpret_cast<char*>(reinterpret_cast<u64>(f->master) & ~63ull), *const anchorBase = reinterpret_cast<char*>(reinterpret_cast<u64>(f->anchor) & ~63ull);
    int done = 0;
    for (int i = f->from; i < f->to;)
    {
        const int e = i + 16 < f->to ? i + 16 : f->to; int m[16], own = 0;
        for (int j = i; j < e; j++) { const char* d = static_cast<const char*>(f->items[j]); if (!d) break; Fetch(table_ + (Hash(d) & mask_)); if (origin) Fetch(d + f->start); }
        for (int j = i; j < e; j++, own++)
        {
            const void* d = f->items[j]; if (!d) break; const int x = Find(d); if (x < 0 || x >= f->masters || (x < f->fallbacks && f->fallback[x])) break; m[own] = x;
            for (int q = 0; q < count[0]; q++) Fetch(channelBase + (long long)x * 256 + lines[0][q]);
            for (int q = 0; q < count[1]; q++) Fetch(anchorBase + (long long)x * 768 + lines[1][q]);
            Fetch(f->source + (long long)x * 16 + low); for (int s = 0; s < f->slices; s++) Fetch(f->slice[s].item + x);
            if (f->slot >= 0) { Fetch(f->order + (long long)x * 16); Fetch(f->order + (long long)x * 16 + 8); }
        }
        for (int s = 0; s < f->slices; s++)
        {
            const Slice& v = f->slice[s];
            for (int j = 0; j < own; j++) { const int at = v.item[m[j]]; if (at < 0) continue; const Channel* l = v.channels + (long long)at * 16; for (unsigned c = low & ~3u; c <= high; c += 4) Fetch(l + c); if (alpha && at < v.alphas) Fetch(v.alpha + at); }
        }
        for (int j = 0; j < own; j++)
        {
            const int x = m[j]; const long long base = (long long)x * 16; const float* place = reinterpret_cast<const float*>(static_cast<const char*>(f->items[i + j]) + f->start);
            for (int k = 0; k < n; k++)
            {
                const int c = f->c[k]; const long long at = base + c; Channel& l = f->master[at]; const float target = c < 2 ? place[c] + f->raw[k] : f->raw[k];
                const int was = f->source[at]; f->old[done * n + k] = was; if (was >= 0) f->moved++;
                if (f->slot >= 0) { const float from = l.end; Write(l, f->anchor[at], from, target - from, target, target, f, f->slot); f->source[at] = f->slot; }
                else { Write(l, f->anchor[at], target, 0, target, target, f, -1); f->source[at] = -1; }
            }
            for (int s = 0; s < f->slices; s++)
            {
                Slice& v = f->slice[s]; const int item = v.item[x]; if (item < 0) continue; const long long to = (long long)item * 16; const bool hid = alpha && Hidden(v.channels[to + 10], v.channels[to + 11]);
                for (int k = 0; k < n; k++) { const int c = f->c[k]; v.channels[to + c] = f->master[base + c]; if (v.anchors) v.anchors[to + c] = f->anchor[base + c]; }
                const int start = item * 16 + (int)low, end = item * 16 + (int)high + 1, b = start >> 8;
                // track 2: all the visibility update reads from the channels is Hidden, so an item that stays as it was has nothing to update
                if (v.track && alpha && !v.alpha[item] && (v.track == 1 || Hidden(v.channels[to + 10], v.channels[to + 11]) != hid)) { v.alpha[item] = 1; v.pending[v.count++] = item; }
                if ((unsigned)b >= (unsigned)v.blocks) continue;
                if (!v.dirty[b]) { v.first[b] = start; v.end[b] = end; }
                else { if (start < v.first[b]) v.first[b] = start; if (end > v.end[b]) v.end[b] = end; }
                v.dirty[b] = 1; if (b < v.min) v.min = b; if (b > v.max) v.max = b;
            }
            if (f->slot >= 0)
            {
                for (int k = 0; k < f->stamps; k++) { const long long at = base + f->stamp[k]; f->order[at] = f->next + 1 + f->stampOrder[k]; f->engine[at] = 0; f->observed[at] = 1; }
                f->next += f->orders;
            }
            f->found[done++] = x;
        }
        i += own; if (own < e - (i - own)) break;
    }
    return done;
}
