// StutterFix: does a tile's material already hold these values? (2026-12-29)
// When the editor starts or stops a play it writes about 45 material properties for every tile, most of them more than once and most of them the value
// that is already there. The managed side keeps the last value written to each property while the pass runs, and asks here at the end which of
// them differ from what the engine has. This file only reads engine memory: what differs is written by the managed side with Unity's own functions.
// Read are the property names (sorted within a kind), their places and the value block of the material's SharedMaterialData, the data the renderer
// draws with. The engine's code that lays them out is checked with hashes before the first use.
#include <windows.h>
#include <string.h>
#include <xmmintrin.h>
#include "codeledger.h"

namespace {
typedef unsigned long long u64;
struct Range { unsigned rva, size; u64 hash; };
const Range CODE[] = {
    { 0x5FC4A0, 0xD2, 0x6147FEDB498D7030ull },    // ShaderPropertySheet::SetVector
    { 0x557F0, 0x93, 0xAB0F3A2AA6231775ull },     // ShaderPropertySheet::FindPropertyIndex
    { 0x5FB7E0, 0xC5, 0xB0C03329A6A33CE6ull },    // GammaToActiveColorSpace
    { 0x60EB10, 0x10B, 0x54947253609A1212ull },   // Material::GetWritableSharedMaterialData
    { 0x5FC3D0, 0xD0, 0xE79533E601AA0028ull },    // ShaderPropertySheet::SetFloat
    { 0x5FCA80, 0x7E, 0x9F9D5F897DEE94FEull },                    // ShaderPropertySheet::GetOrCreateTextureProperty
    { 0x37B9F0, 0x3B, 0x72244CF39445C214ull },                    // ShaderLab::TexEnv::SetTextureInfo, the part that stores the texture
};
char* module_ = nullptr; typedef float*(__fastcall* ToActive)(float*, const float*);
inline char* P(const char* p, int o) { return *reinterpret_cast<char* const*>(p + o); }
inline int I(const char* p, int o) { return *reinterpret_cast<const int*>(p + o); }
inline void Hint(const char* p) { _mm_prefetch(p, _MM_HINT_T0); }
enum { SHARED = 0xE0, SHEET = 0x60, STEP = 16, MOST = 32 };
const int ENGINE_KIND[3] = { 0, 2, 4 }, BASE[3] = { 0xB0, 0xC0, 0xD0 }, SIZE_OF[3] = { 4, 16, 8 };   // numbers, vectors, textures
long long hints_[MOST];

// Where the value of a property is, or null; sheet: ShaderPropertySheet
inline const char* Find(const char* sheet, int key, int kind, long long& hint, unsigned char& flags)
{
    const int* names = reinterpret_cast<const int*>(P(sheet, 0x10)); const int k = ENGINE_KIND[kind];
    const long long from = *reinterpret_cast<const long long*>(sheet + 0x70 + 8 * k), to = *reinterpret_cast<const long long*>(sheet + 0x78 + 8 * k);
    long long at = hint;
    if (at < from || at >= to || names[at] != key) { for (at = from; at < to && names[at] != key; at++) {} if (at >= to) return nullptr; hint = at; }
    const char* d = P(sheet, 0x30) + 8 * at; const int place = (I(d, 0) & 0xFFFFFFF) + I(sheet, BASE[kind]); if (place < 0) return nullptr;
    flags = static_cast<unsigned char>(d[6]); return P(sheet, 0x50) + place;
}
}

// 0 = ready, otherwise 1 + index of the first engine function that differs. seen: the hashes found
extern "C" int __stdcall sf_sheet_init(char* module, u64* seen)
{
    int bad = 0;
    for (int i = 0; i < static_cast<int>(sizeof(CODE) / sizeof(CODE[0])); i++) { seen[i] = CodeHash(module + CODE[i].rva, CODE[i].size); if (seen[i] != CODE[i].hash && !bad) bad = i + 1; }
    if (!bad) module_ = module; return bad;
}

// The record of a texture property (texture and its kind) of one material, -1 when there is none
extern "C" long long __stdcall sf_sheet_texture(const char* object, int key)
{
    const char* mat = module_ && object ? P(object, 0x10) : nullptr; const char* s = mat ? P(mat, SHARED) : nullptr; if (!s) return -1;
    long long hint = -1; unsigned char flags = 0; const char* v = Find(s + SHEET, key, 2, hint, flags); return v ? *reinterpret_cast<const long long*>(v) : -1;
}

// object: managed Material per row (null: none). A row: which properties were written (bit per slot), the pass they were written in, then the values at off[slot].
// kind: 0 number, 1 vector, 2 texture (the row holds a number of the table; known[slot * most + number] is the record it leaves in a material, -1: not known).
// differ[row]: the properties the material does not hold. Returns the number of rows with any
extern "C" int __stdcall sf_sheet_differ(const char* const* object, const char* rows, int stride, int n, int pass, const int* key, const int* kind, const int* off, int slots, const long long* known, int most, unsigned* differ)
{
    int count = 0; if (slots > MOST) return -1;
    for (int from = 0; from < n; from += STEP)
    {
        const int m = n - from < STEP ? n - from : STEP; const char* at[STEP]; const char* row[STEP];
        for (int i = 0; i < m; i++) { row[i] = rows + static_cast<long long>(stride) * (from + i); Hint(row[i]); Hint(row[i] + 64); Hint(row[i] + 128); if (object[from + i]) Hint(object[from + i] + 0x10); }
        for (int i = 0; i < m; i++) { differ[from + i] = 0; at[i] = object[from + i] && I(row[i], 4) == pass && I(row[i], 0) ? P(object[from + i], 0x10) : nullptr; if (at[i]) Hint(at[i] + SHARED); }
        for (int i = 0; i < m; i++) if (at[i]) { at[i] = P(at[i], SHARED); if (!at[i]) { differ[from + i] = static_cast<unsigned>(I(row[i], 0)); count++; continue; } Hint(at[i] + SHEET); Hint(at[i] + SHEET + 0x40); Hint(at[i] + SHEET + 0x80); Hint(at[i] + SHEET + 0xC0); }
        for (int i = 0; i < m; i++) if (at[i])
        {
            const char* s = at[i] + SHEET; const int* names = reinterpret_cast<const int*>(P(s, 0x10)); const char* d = P(s, 0x30); const char* v = P(s, 0x50); const long long all = *reinterpret_cast<const long long*>(s + 0x98);
            for (long long b = 0; b < all * 4 && b < 512; b += 64) Hint(reinterpret_cast<const char*>(names) + b);
            for (long long b = 0; b < all * 8 && b < 1024; b += 64) Hint(d + b);
            for (int b = 0; b < 640; b += 64) Hint(v + b);
        }
        for (int i = 0; i < m; i++) if (at[i])
        {
            const char* sheet = at[i] + SHEET; const unsigned set = static_cast<unsigned>(I(row[i], 0)); unsigned bad = 0;
            for (int k = 0; k < slots; k++)
            {
                if (!(set >> k & 1)) continue; unsigned char flags = 0; const char* have = Find(sheet, key[k], kind[k], hints_[k], flags); const char* want = row[i] + off[k]; alignas(16) float room[4]; long long record;
                if (!have) { bad |= 1u << k; continue; }
                if (kind[k] == 0) { if (flags & 1) { bad |= 1u << k; continue; } }
                else if (kind[k] == 1) { if (flags & 1) want = reinterpret_cast<const char*>(reinterpret_cast<ToActive>(module_ + 0x5FB7E0)(room, reinterpret_cast<const float*>(want))); }
                else { const int t = I(want, 0); record = t >= 0 && t < most ? known[k * most + t] : -1; if (record == -1) { bad |= 1u << k; continue; } want = reinterpret_cast<const char*>(&record); }
                if (memcmp(have, want, SIZE_OF[kind[k]])) bad |= 1u << k;
            }
            differ[from + i] = bad; if (bad) count++;
        }
    }
    return count;
}
