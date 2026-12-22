/*
 * sfnative - StutterFix native helpers (image loading on worker threads).
 *
 *   sf_unfilter_to / sf_unfilter_inplace : PNG row unfiltering (same rules and results as PngDecoder.UnfilterTo / UnfilterPtr)
 *   sf_dxt_encode_rows                    : DXT1/DXT5 block compression (same algorithm as DxtEncoder.EncodeRows)
 *   sf_downscale                          : box downscale for "shrink big images" (same boxes and rounding as PngDecoder.Downscale)
 *   sf_unfilter_downscale                 : PNG unfilter + downscale row by row (the full-size image is never written)
 *   sf_png_shrink (sfinflate.c)           : the same, fed straight from a streaming inflate (the raw rows are never written either)
 *
 * Integer code gives bit-identical results to the C# versions. The principal-axis search in the DXT colour encoder uses
 * float like the C# code; in the checks so far every block was identical, and quality is checked as well.
 * sf_dxt_encode_rows runs the ISPC version (sfdxt.ispc, one block per SIMD lane, SSE2/SSE4.1/AVX2 picked at run time);
 * sf_dxt_encode_rows_ref is the scalar version it was checked against block by block.
 * Written for StutterFix (MIT). Build: native/build-sfnative.bat
 */
#include <stdint.h>
#include <string.h>
#include <stdlib.h>
#include <malloc.h>
#include <limits.h>
#include <emmintrin.h>
#define COBJMACROS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>

#include "psnrwave.h"
#define SF_API __declspec(dllexport)

SF_API int sf_version(void) { return 1; }

#include "render_thread_capture.h"

/* Owned experimental SoA storage only. Never pass managed or driver-owned pointers to this free. */
SF_API void *sf_alloc_aligned64_v1(size_t bytes)
{
    if (!bytes || bytes > 64u * 1024u * 1024u) return NULL;
    return _aligned_malloc(bytes, 64);
}
SF_API void sf_free_aligned64_v1(void *pointer) { _aligned_free(pointer); }

extern void sf_motion_linear_ispc(const float*, const float*, const float*, const float*, float*, int, int);
SF_API int sf_motion_linear(const float *start, const float *change, const float *position,
                            const float *duration, float *output, int count, int rounding)
{
    if (!start || !change || !position || !duration || !output || count < 0 || count > 65536 || rounding < 0 || rounding > 1) return 0;
    sf_motion_linear_ispc(start, change, position, duration, output, count, rounding);
    return 1;
}

/* ---------------------------------------------------------------- downscale ---------------------------------------------------------------- */
/* PngDecoder.Downscale in C. The C# code sums in double, but every term is an integer below 2^53, so the sums are exact;
 * here they are summed as integers and only the final divisions are done in double, exactly like the C# code.
 * Box edges use the same double expressions ((int)(x * sx) etc.), so the output is byte-identical.
 * Rows are tightly packed (width * bpp). bpp 4 = RGBA (alpha-weighted colour), bpp 3 = RGB.
 * Output row y covers memory rows [y0, y1); memory row 0 is the bottom image row (Unity order), like the C# code. */

typedef struct
{
    int width, height, bpp, nw, nh, sse;
    double sx, sy;
    int* xs;            /* x0, x1 per output column */
    __m128i* acc4;      /* sse: (r*a, g*a, b*a, a) and (r, g, b, a) as 32-bit lanes per column */
    uint64_t* acc;      /* otherwise 7 sums per column */
    /* sse: only columns with a non-zero pixel are summed and written ("dirty"); the rest of the output row is 0.
     * colOf[px] = the first column whose box ends after pixel px (nw past the last box). */
    int* colOf;
    int* dlist; uint8_t* dmark; int dn;
} Shrink;

static void shrink_free(Shrink* k) { free(k->xs); if (k->acc4) _mm_free(k->acc4); free(k->acc); free(k->colOf); free(k->dlist); free(k->dmark); }

static int shrink_init(Shrink* k, int width, int height, int bpp, int nw, int nh)
{
    memset(k, 0, sizeof(*k));
    if (width <= 0 || height <= 0 || nw <= 0 || nh <= 0 || (bpp != 3 && bpp != 4)) return 0;
    k->width = width; k->height = height; k->bpp = bpp; k->nw = nw; k->nh = nh;
    k->sx = (double)width / nw; k->sy = (double)height / nh;
    /* (int) edges can make a box one pixel wider than ceil(sx); 32-bit sums are safe while box area * 255 * 255 < 2^32 */
    k->sse = bpp == 4 && (k->sx + 2.0) * (k->sy + 2.0) * 65025.0 < 4294967295.0;
    k->xs = (int*)malloc(sizeof(int) * 2 * (size_t)nw);
    if (k->sse) k->acc4 = (__m128i*)_mm_malloc(sizeof(__m128i) * 2 * (size_t)nw, 16);
    else k->acc = (uint64_t*)malloc(sizeof(uint64_t) * 7 * (size_t)nw);
    if (k->sse)
    {
        k->colOf = (int*)malloc(sizeof(int) * (size_t)width);
        k->dlist = (int*)malloc(sizeof(int) * (size_t)nw);
        k->dmark = (uint8_t*)calloc((size_t)nw, 1);
    }
    if (!k->xs || (k->sse ? !k->acc4 || !k->colOf || !k->dlist || !k->dmark : !k->acc)) { shrink_free(k); return 0; }
    for (int x = 0; x < nw; x++)
    {
        int x0 = (int)(x * k->sx), x1 = (int)((x + 1) * k->sx);
        if (x1 > width) x1 = width;
        if (x1 < x0 + 1) x1 = x0 + 1;
        k->xs[2 * x] = x0; k->xs[2 * x + 1] = x1;
    }
    if (k->sse)
    {
        memset(k->acc4, 0, sizeof(__m128i) * 2 * (size_t)nw);
        for (int px = 0, c = 0; px < width; px++)
        {
            while (c < nw && k->xs[2 * c + 1] <= px) c++;
            k->colOf[px] = c;
        }
    }
    return 1;
}

static void shrink_rows(const Shrink* k, int y, int* y0, int* y1)
{
    int a = (int)(y * k->sy), b = (int)((y + 1) * k->sy);
    if (b > k->height) b = k->height;
    if (b < a + 1) b = a + 1;
    *y0 = a; *y1 = b;
}

static void shrink_clear(Shrink* k)
{
    if (k->sse)
    {
        for (int i = 0; i < k->dn; i++)
        {
            int c = k->dlist[i];
            k->acc4[2 * c] = k->acc4[2 * c + 1] = _mm_setzero_si128();
            k->dmark[c] = 0;
        }
        k->dn = 0;
    }
    else memset(k->acc, 0, sizeof(uint64_t) * 7 * (size_t)k->nw);
}

/* add one input row to the column sums. SSE2: two pixels per step as 16-bit lanes; every product fits in 16 bits (255*255). */
static void shrink_add(Shrink* k, const uint8_t* row)
{
    const int* xs = k->xs; int nw = k->nw;
    if (k->sse)
    {
        const __m128i zero = _mm_setzero_si128();
        const __m128i keep = _mm_set_epi16(0, -1, -1, -1, 0, -1, -1, -1);   /* a a a _ | a a a _ */
        const __m128i ones = _mm_set_epi16(1, 0, 0, 0, 1, 0, 0, 0);         /* lane 3 of each pixel: a * 1 */
        int width = k->width, next = 0;   /* next: first column not summed yet for this row */
        for (int b = 0; b < width; b += 16)
        {
            /* a block of 16 pixels (64 bytes) with only zero bytes adds nothing (mostly-empty images) */
            int be = b + 16 < width ? b + 16 : width;
            const uint8_t* q = row + (size_t)b * 4; const uint8_t* qe = row + (size_t)be * 4;
            __m128i o = zero;
            for (; q + 16 <= qe; q += 16) o = _mm_or_si128(o, _mm_loadu_si128((const __m128i*)q));
            for (; q < qe; q += 4) o = _mm_or_si128(o, _mm_cvtsi32_si128(*(const int*)q));
            if (_mm_movemask_epi8(_mm_cmpeq_epi8(o, zero)) == 0xFFFF) continue;
            int x = k->colOf[b];
            if (x < next) x = next;
            for (; x < nw && xs[2 * x] < be; x++)
            {
                const uint8_t* p = row + (size_t)xs[2 * x] * 4;
                const uint8_t* e = row + (size_t)xs[2 * x + 1] * 4;
                __m128i sw = zero, su = zero;
                for (; p + 8 <= e; p += 8)
                {
                    __m128i v = _mm_unpacklo_epi8(_mm_loadl_epi64((const __m128i*)p), zero);            /* r0 g0 b0 a0 r1 g1 b1 a1 */
                    __m128i al = _mm_shufflehi_epi16(_mm_shufflelo_epi16(v, 0xFF), 0xFF);                /* a0 x4, a1 x4 */
                    __m128i w = _mm_mullo_epi16(v, _mm_or_si128(_mm_and_si128(al, keep), ones));
                    sw = _mm_add_epi32(sw, _mm_add_epi32(_mm_unpacklo_epi16(w, zero), _mm_unpackhi_epi16(w, zero)));
                    su = _mm_add_epi32(su, _mm_add_epi32(_mm_unpacklo_epi16(v, zero), _mm_unpackhi_epi16(v, zero)));
                }
                if (p < e)
                {
                    __m128i v = _mm_unpacklo_epi8(_mm_cvtsi32_si128(*(const int*)p), zero);
                    __m128i al = _mm_shufflelo_epi16(v, 0xFF);
                    __m128i w = _mm_mullo_epi16(v, _mm_or_si128(_mm_and_si128(al, keep), ones));
                    sw = _mm_add_epi32(sw, _mm_unpacklo_epi16(w, zero));
                    su = _mm_add_epi32(su, _mm_unpacklo_epi16(v, zero));
                }
                if (_mm_movemask_epi8(_mm_cmpeq_epi8(su, zero)) == 0xFFFF) continue;   /* every pixel 0 (alpha too): nothing to add */
                __m128i* A = k->acc4 + 2 * (size_t)x;
                A[0] = _mm_add_epi32(A[0], sw); A[1] = _mm_add_epi32(A[1], su);
                if (!k->dmark[x]) { k->dmark[x] = 1; k->dlist[k->dn++] = x; }
            }
            next = x;
        }
        return;
    }
    uint64_t* A = k->acc;
    if (k->bpp == 4)
    {
        for (int x = 0; x < nw; x++, A += 7)
        {
            const uint8_t* p = row + (size_t)xs[2 * x] * 4;
            const uint8_t* e = row + (size_t)xs[2 * x + 1] * 4;
            uint64_t r = 0, g = 0, b = 0, a = 0, ur = 0, ug = 0, ub = 0;
            for (; p < e; p += 4)
            {
                uint32_t al = p[3];
                r += p[0] * al; g += p[1] * al; b += p[2] * al; a += al;
                ur += p[0]; ug += p[1]; ub += p[2];
            }
            A[0] += r; A[1] += g; A[2] += b; A[3] += a; A[4] += ur; A[5] += ug; A[6] += ub;
        }
    }
    else
    {
        for (int x = 0; x < nw; x++, A += 7)
        {
            const uint8_t* p = row + (size_t)xs[2 * x] * 3;
            const uint8_t* e = row + (size_t)xs[2 * x + 1] * 3;
            uint64_t r = 0, g = 0, b = 0;
            for (; p < e; p += 3) { r += p[0]; g += p[1]; b += p[2]; }
            A[0] += r; A[1] += g; A[2] += b;
        }
    }
}

/* write one output row from the sums (rows = y1 - y0). Same divisions and rounding as the C# code. */
static void shrink_pixel(const Shrink* k, int x, int rows, uint8_t* q);
static void shrink_out(const Shrink* k, int rows, uint8_t* q)
{
    if (k->sse)
    {
        /* columns without a non-zero pixel have all sums 0, and the divisions give 0, 0, 0, 0 for them */
        memset(q, 0, (size_t)k->nw * 4);
        for (int i = 0; i < k->dn; i++) shrink_pixel(k, k->dlist[i], rows, q + (size_t)k->dlist[i] * 4);
        return;
    }
    for (int x = 0; x < k->nw; x++) shrink_pixel(k, x, rows, q + (size_t)x * k->bpp);
}

/* one output pixel from its column's sums. Same divisions and rounding as the C# code. */
static void shrink_pixel(const Shrink* k, int x, int rows, uint8_t* q)
{
    const int* xs = k->xs; int bpp = k->bpp;
    {
        double n = (double)((int64_t)(xs[2 * x + 1] - xs[2 * x]) * rows);
        uint64_t s[7];
        if (k->sse)
        {
            uint32_t w4[4], u4[4];
            _mm_storeu_si128((__m128i*)w4, k->acc4[2 * x]); _mm_storeu_si128((__m128i*)u4, k->acc4[2 * x + 1]);
            s[0] = w4[0]; s[1] = w4[1]; s[2] = w4[2]; s[3] = w4[3]; s[4] = u4[0]; s[5] = u4[1]; s[6] = u4[2];
        }
        else memcpy(s, k->acc + 7 * (size_t)x, sizeof(s));
        if (bpp == 4)
        {
            double a = (double)s[3];
            if (a > 0) { q[0] = (uint8_t)(int)((double)s[0] / a + 0.5); q[1] = (uint8_t)(int)((double)s[1] / a + 0.5); q[2] = (uint8_t)(int)((double)s[2] / a + 0.5); }
            else { q[0] = (uint8_t)(int)((double)s[4] / n + 0.5); q[1] = (uint8_t)(int)((double)s[5] / n + 0.5); q[2] = (uint8_t)(int)((double)s[6] / n + 0.5); }
            q[3] = (uint8_t)(int)(a / n + 0.5);
        }
        else { q[0] = (uint8_t)(int)((double)s[0] / n + 0.5); q[1] = (uint8_t)(int)((double)s[1] / n + 0.5); q[2] = (uint8_t)(int)((double)s[2] / n + 0.5); }
    }
}

SF_API int sf_downscale(const uint8_t* s0, int width, int height, int bpp, uint8_t* d0, int nw, int nh)
{
    Shrink k;
    if (s0 && d0 && bpp == 4 && nw > 0 && nh > 0 && width > 0 && (width == nw * 2 && height == nh * 2 || width == nw * 4 && height == nh * 4) && pr_has_avx2()) { pk_downscale(s0, width, nw, nh, width / nw, d0); return 1; }
    if (!s0 || !d0 || !shrink_init(&k, width, height, bpp, nw, nh)) return 0;
    size_t srow = (size_t)width * bpp;
    for (int y = 0; y < nh; y++)
    {
        int y0, y1; shrink_rows(&k, y, &y0, &y1);
        shrink_clear(&k);
        for (int yy = y0; yy < y1; yy++) shrink_add(&k, s0 + (size_t)yy * srow);
        shrink_out(&k, y1 - y0, d0 + (size_t)y * nw * bpp);
    }
    shrink_free(&k);
    return 1;
}

static int unfilter(uint8_t* d, const uint8_t* s, const uint8_t* p, int n, int bpp, int filter);

static int all_zero(const uint8_t* p, size_t n)
{
    size_t i = 0;
    for (; i + 64 <= n; i += 64)
    {
        __m128i v = _mm_or_si128(_mm_or_si128(_mm_loadu_si128((const __m128i*)(p + i)), _mm_loadu_si128((const __m128i*)(p + i + 16))),
                                 _mm_or_si128(_mm_loadu_si128((const __m128i*)(p + i + 32)), _mm_loadu_si128((const __m128i*)(p + i + 48))));
        if (_mm_movemask_epi8(_mm_cmpeq_epi8(v, _mm_setzero_si128())) != 0xFFFF) return 0;
    }
    for (; i < n; i++) if (p[i]) return 0;
    return 1;
}

/* PNG raw rows (filter byte + width*bpp, top row first, as libdeflate gives them) -> unfilter -> downscale, one row at a time.
 * Same result as unfiltering the whole image into Unity order (bottom row first) and then sf_downscale, but the full-size
 * image is never written: only two rows and the column sums stay in cache. Returns 0 on a bad filter byte or bad input.
 * Blank rows (all bytes 0) add nothing to the sums and are skipped. When the row above is blank and this row's filtered bytes are
 * all 0, every filter type (None/Sub/Up/Average/Paeth of zeros) gives a blank row, so it is not even unfiltered.
 * (Images on very large maps are often mostly transparent: ALPHA maps unpack to 268x their file size.) */
typedef struct SfFused
{
    Shrink k;
    uint8_t *rows, *zero, *cur, *d0;
    const uint8_t* prev;   /* the row above, unfiltered: zero, one of the two own rows, or (filter None) the caller's bytes */
    int n, bpp, height, nw, iy, cy, y0, y1, added, prevOutside;   /* added: a non-blank row went into the current output row */
} SfFused;

static void fused_out_row(SfFused* f)
{
    uint8_t* q = f->d0 + (size_t)f->cy * f->nw * f->bpp;
    if (!f->added) memset(q, 0, (size_t)f->nw * f->bpp);   /* only blank rows: every sum is 0, so every pixel is 0 */
    else shrink_out(&f->k, f->y1 - f->y0, q);
    f->added = 0;
    if (--f->cy >= 0) shrink_rows(&f->k, f->cy, &f->y0, &f->y1);
}

SfFused* sf_fused_begin(int width, int height, int bpp, uint8_t* d0, int nw, int nh)
{
    SfFused* f = (SfFused*)calloc(1, sizeof(SfFused));
    if (!f || !d0) { free(f); return NULL; }
    if (!shrink_init(&f->k, width, height, bpp, nw, nh)) { free(f); return NULL; }
    f->n = width * bpp; f->bpp = bpp; f->height = height; f->nw = nw; f->d0 = d0;
    f->rows = (uint8_t*)malloc((size_t)f->n * 3);
    if (!f->rows) { shrink_free(&f->k); free(f); return NULL; }
    f->zero = f->rows + 2 * (size_t)f->n; memset(f->zero, 0, (size_t)f->n);
    f->cur = f->rows; f->prev = f->zero;
    f->cy = nh - 1;
    shrink_rows(&f->k, f->cy, &f->y0, &f->y1);
    return f;
}

/* one PNG row: src = filter byte + width*bpp bytes, rows in image order (top first).
 * Filter None rows are read where they are (no copy). On the ALPHA Arche map half of the 44 million rows are blank and almost
 * all of the rest (22 million rows, 389 GB) are filter None. */
int sf_fused_row(SfFused* f, const uint8_t* src)
{
    int n = f->n, filter = src[0], blank;
    const uint8_t* row;
    if (f->iy >= f->height || filter > 4) return 0;
    if (filter == 0) { row = src + 1; blank = all_zero(row, (size_t)n); }
    else if (f->prev == f->zero && all_zero(src + 1, (size_t)n)) { row = f->zero; blank = 1; }
    else
    {
        uint8_t* d = f->cur;   /* never the row above (cur and prev are kept apart) */
        if (!unfilter(d, src + 1, f->prev, n, f->bpp, filter)) return 0;
        row = d; blank = all_zero(d, (size_t)n);
        f->cur = d == f->rows ? f->rows + n : f->rows;
    }
    int m = f->height - 1 - f->iy++;          /* memory row (Unity order): visited from the top of memory down */
    while (f->cy >= 0 && m < f->y0) fused_out_row(f);   /* below the current output row's range: that row is complete */
    if (f->cy >= 0 && m < f->y1)
    {
        if (!blank)
        {
            if (!f->added) { shrink_clear(&f->k); f->added = 1; }
            shrink_add(&f->k, row);
        }
    }
    f->prev = blank ? f->zero : row;
    f->prevOutside = !blank && filter == 0;
    return 1;
}

/* the caller's bytes are about to change: keep a copy of the row above if it is still read in place */
void sf_fused_detach(SfFused* f)
{
    if (!f->prevOutside) return;
    memcpy(f->cur, f->prev, (size_t)f->n);
    f->prev = f->cur;
    f->cur = f->cur == f->rows ? f->rows + f->n : f->rows;
    f->prevOutside = 0;
}

int sf_fused_end(SfFused* f, int ok)
{
    if (!f) return 0;
    if (ok && f->iy == f->height) while (f->cy >= 0) fused_out_row(f);
    else ok = 0;
    free(f->rows); shrink_free(&f->k); free(f);
    return ok;
}

SF_API int sf_unfilter_downscale(const uint8_t* raw, int width, int height, int bpp, uint8_t* d0, int nw, int nh)
{
    if (!raw) return 0;
    SfFused* f = sf_fused_begin(width, height, bpp, d0, nw, nh);
    if (!f) return 0;
    size_t row = 1 + (size_t)width * bpp;
    int ok = 1;
    for (int iy = 0; iy < height && ok; iy++) ok = sf_fused_row(f, raw + (size_t)iy * row);
    return sf_fused_end(f, ok);
}

/* ---------------------------------------------------------------- PNG unfilter ---------------------------------------------------------------- */

static __m128i abs16(__m128i v) { __m128i m = _mm_srai_epi16(v, 15); return _mm_sub_epi16(_mm_xor_si128(v, m), m); }
/* x <= y for signed 16-bit lanes: all ones where true */
static __m128i le16(__m128i x, __m128i y) { return _mm_xor_si128(_mm_cmpgt_epi16(x, y), _mm_set1_epi16(-1)); }
static __m128i sel(__m128i m, __m128i a, __m128i b) { return _mm_or_si128(_mm_and_si128(m, a), _mm_andnot_si128(m, b)); }

static __m128i load4(const uint8_t* p) { int v; memcpy(&v, p, 4); return _mm_cvtsi32_si128(v); }
static __m128i load3(const uint8_t* p) { int v = p[0] | (p[1] << 8) | (p[2] << 16); return _mm_cvtsi32_si128(v); }
static void store4(uint8_t* d, __m128i v) { int x = _mm_cvtsi128_si32(v); memcpy(d, &x, 4); }
static void store3(uint8_t* d, __m128i v) { int x = _mm_cvtsi128_si32(v); d[0] = (uint8_t)x; d[1] = (uint8_t)(x >> 8); d[2] = (uint8_t)(x >> 16); }

/* d = output row, s = filtered row, p = previous output row (all n bytes). d may equal s (in place). */
static int unfilter(uint8_t* d, const uint8_t* s, const uint8_t* p, int n, int bpp, int filter)
{
    int i;
    switch (filter)
    {
    case 0:
        if (d != s) memmove(d, s, (size_t)n);
        return 1;
    case 1:
        for (i = 0; i < bpp && i < n; i++) d[i] = s[i];
        if (bpp == 4 && (n & 3) == 0)
        {
            __m128i a = load4(d);
            for (i = 4; i < n; i += 4) { a = _mm_add_epi8(load4(s + i), a); store4(d + i, a); }
        }
        else
            for (i = bpp; i < n; i++) d[i] = (uint8_t)(s[i] + d[i - bpp]);
        return 1;
    case 2:
        for (i = 0; i + 16 <= n; i += 16)
            _mm_storeu_si128((__m128i*)(d + i), _mm_add_epi8(_mm_loadu_si128((const __m128i*)(s + i)), _mm_loadu_si128((const __m128i*)(p + i))));
        for (; i < n; i++) d[i] = (uint8_t)(s[i] + p[i]);
        return 1;
    case 3:
        if ((bpp == 4 && (n & 3) == 0) || (bpp == 3 && n % 3 == 0))
        {
            __m128i z = _mm_setzero_si128(), a = z, m = _mm_set1_epi16(0xFF);
            for (i = 0; i < n; i += bpp)
            {
                __m128i b = _mm_unpacklo_epi8(bpp == 4 ? load4(p + i) : load3(p + i), z);
                __m128i x = _mm_unpacklo_epi8(bpp == 4 ? load4(s + i) : load3(s + i), z);
                __m128i o = _mm_and_si128(_mm_add_epi16(x, _mm_srli_epi16(_mm_add_epi16(a, b), 1)), m);
                __m128i packed = _mm_packus_epi16(o, o);
                if (bpp == 4) store4(d + i, packed); else store3(d + i, packed);
                a = o;
            }
            return 1;
        }
        for (i = 0; i < bpp && i < n; i++) d[i] = (uint8_t)(s[i] + (p[i] >> 1));
        for (i = bpp; i < n; i++) d[i] = (uint8_t)(s[i] + ((d[i - bpp] + p[i]) >> 1));
        return 1;
    case 4:
        if ((bpp == 4 && (n & 3) == 0) || (bpp == 3 && n % 3 == 0))
        {
            /* a = left (output), b = up, c = up-left. First pixel: a = c = 0, which gives prediction b like the scalar rule. */
            __m128i z = _mm_setzero_si128(), a = z, c = z, m = _mm_set1_epi16(0xFF);
            for (i = 0; i < n; i += bpp)
            {
                __m128i b = _mm_unpacklo_epi8(bpp == 4 ? load4(p + i) : load3(p + i), z);
                __m128i x = _mm_unpacklo_epi8(bpp == 4 ? load4(s + i) : load3(s + i), z);
                __m128i pa = abs16(_mm_sub_epi16(b, c));
                __m128i pb = abs16(_mm_sub_epi16(a, c));
                __m128i pc = abs16(_mm_sub_epi16(_mm_add_epi16(a, b), _mm_add_epi16(c, c)));
                __m128i useA = _mm_and_si128(le16(pa, pb), le16(pa, pc));
                __m128i pred = sel(useA, a, sel(le16(pb, pc), b, c));
                __m128i o = _mm_and_si128(_mm_add_epi16(x, pred), m);
                __m128i packed = _mm_packus_epi16(o, o);
                if (bpp == 4) store4(d + i, packed); else store3(d + i, packed);
                a = o; c = b;
            }
            return 1;
        }
        for (i = 0; i < bpp && i < n; i++) d[i] = (uint8_t)(s[i] + p[i]);
        for (i = bpp; i < n; i++)
        {
            int a = d[i - bpp], b = p[i], cc = p[i - bpp];
            int pa = b - cc, pb = a - cc, pc = pa + pb;
            pa = pa < 0 ? -pa : pa; pb = pb < 0 ? -pb : pb; pc = pc < 0 ? -pc : pc;
            d[i] = (uint8_t)(s[i] + ((pa <= pb && pa <= pc) ? a : (pb <= pc ? b : cc)));
        }
        return 1;
    default:
        return 0;
    }
}

SF_API int sf_unfilter_to(uint8_t* d, const uint8_t* s, const uint8_t* p, int n, int bpp, int filter) { return unfilter(d, s, p, n, bpp, filter); }
SF_API int sf_unfilter_inplace(uint8_t* c, const uint8_t* p, int n, int bpp, int filter) { return unfilter(c, c, p, n, bpp, filter); }

/* ---------------------------------------------------------------- DXT ---------------------------------------------------------------- */

static uint8_t O5a[256], O5b[256], O6a[256], O6b[256];
static volatile int tablesReady;

static void opt_table(uint8_t* ta, uint8_t* tb, int bits)
{
    int n = 1 << bits, v, a, b;
    for (v = 0; v < 256; v++)
    {
        int best = 0x7FFFFFFF;
        for (a = 0; a < n; a++)
            for (b = 0; b < n; b++)
            {
                int xa = bits == 5 ? (a << 3) | (a >> 2) : (a << 2) | (a >> 4), xb = bits == 5 ? (b << 3) | (b >> 2) : (b << 2) | (b >> 4);
                int d1 = (2 * xa + xb) / 3 - v, d2 = xa - xb;
                int e = (d1 < 0 ? -d1 : d1) * 100 + (d2 < 0 ? -d2 : d2) * 3;
                if (e < best) { best = e; ta[v] = (uint8_t)a; tb[v] = (uint8_t)b; }
            }
    }
}

/* Must be called once before sf_dxt_encode_rows (from one thread). */
SF_API void sf_dxt_init(void)
{
    if (tablesReady) return;
    opt_table(O5a, O5b, 5); opt_table(O6a, O6b, 6);
    tablesReady = 1;
}

static int to565(int r, int g, int b) { return (((r * 31 + 127) / 255) << 11) | (((g * 63 + 127) / 255) << 5) | ((b * 31 + 127) / 255); }
static void expand(int c, int* r, int* g, int* b)
{
    int r5 = (c >> 11) & 31, g6 = (c >> 5) & 63, b5 = c & 31;
    *r = (r5 << 3) | (r5 >> 2); *g = (g6 << 2) | (g6 >> 4); *b = (b5 << 3) | (b5 >> 2);
}

static int match(const uint8_t* p, int c0, int c1, uint32_t* idxOut)
{
    int r0, g0, b0, r1, g1, b1, i;
    expand(c0, &r0, &g0, &b0); expand(c1, &r1, &g1, &b1);
    int dr = r0 - r1, dg = g0 - g1, db = b0 - b1;
    int len2 = dr * dr + dg * dg + db * db;
    int r2 = (2 * r0 + r1) / 3, g2 = (2 * g0 + g1) / 3, b2 = (2 * b0 + b1) / 3;
    int r3 = (r0 + 2 * r1) / 3, g3 = (g0 + 2 * g1) / 3, b3 = (b0 + 2 * b1) / 3;
    uint32_t idx = 0; int total = 0;
    const uint8_t* q = p + 60;
    /* C#: s = (dot * 6 + len2) / (2 * len2) (truncating), then only s <= 0 / 1 / 2 / >= 3 matter.
       With x = dot * 6 + len2 and y = 2 * len2 > 0 that is exactly: x < y, x < 2y, x < 3y (no division). */
    int y1 = 2 * len2, y2 = 4 * len2, y3 = 6 * len2;
    for (i = 15; i >= 0; i--, q -= 4)
    {
        int r = q[0], g = q[1], b = q[2], s = 3, er, eg, eb; uint32_t best;
        if (len2 > 0)
        {
            int x = ((r - r1) * dr + (g - g1) * dg + (b - b1) * db) * 6 + len2;
            s = x < y1 ? 0 : x < y2 ? 1 : x < y3 ? 2 : 3;
        }
        if (s <= 0) { best = 1; er = r - r1; eg = g - g1; eb = b - b1; }
        else if (s == 1) { best = 3; er = r - r3; eg = g - g3; eb = b - b3; }
        else if (s == 2) { best = 2; er = r - r2; eg = g - g2; eb = b - b2; }
        else { best = 0; er = r - r0; eg = g - g0; eb = b - b0; }
        total += er * er + eg * eg + eb * eb;
        idx = (idx << 2) | best;
    }
    *idxOut = idx;
    return total;
}

static int divr(int n, int d)
{
    int q;
    if (d < 0) { n = -n; d = -d; }
    q = n >= 0 ? (n + d / 2) / d : -((-n + d / 2) / d);
    return q < 0 ? 0 : q > 255 ? 255 : q;
}

static int refine(const uint8_t* p, uint32_t idx, int* c0, int* c1)
{
    int aa = 0, bb = 0, ab = 0, axr = 0, axg = 0, axb = 0, bxr = 0, bxg = 0, bxb = 0, i, det;
    for (i = 0; i < 16; i++)
    {
        int k = (int)((idx >> (2 * i)) & 3);
        int a = k == 0 ? 3 : k == 1 ? 0 : k == 2 ? 2 : 1, b = 3 - a;
        int r = p[i * 4], g = p[i * 4 + 1], bl = p[i * 4 + 2];
        aa += a * a; bb += b * b; ab += a * b;
        axr += a * r; axg += a * g; axb += a * bl;
        bxr += b * r; bxg += b * g; bxb += b * bl;
    }
    det = aa * bb - ab * ab;
    *c0 = *c1 = 0;
    if (det == 0) return 0;
    *c0 = to565(divr(3 * (axr * bb - bxr * ab), det), divr(3 * (axg * bb - bxg * ab), det), divr(3 * (axb * bb - bxb * ab), det));
    *c1 = to565(divr(3 * (bxr * aa - axr * ab), det), divr(3 * (bxg * aa - axg * ab), det), divr(3 * (bxb * aa - axb * ab), det));
    return 1;
}

static void put_color(uint8_t* dst, int c0, int c1, uint32_t idx)
{
    if (c0 < c1) { int t = c0; c0 = c1; c1 = t; idx ^= 0x55555555u; }
    else if (c0 == c1) idx = 0;
    dst[0] = (uint8_t)c0; dst[1] = (uint8_t)(c0 >> 8); dst[2] = (uint8_t)c1; dst[3] = (uint8_t)(c1 >> 8);
    dst[4] = (uint8_t)idx; dst[5] = (uint8_t)(idx >> 8); dst[6] = (uint8_t)(idx >> 16); dst[7] = (uint8_t)(idx >> 24);
}

enum { NearSolid = 12, SolidMaxRange = 48, RefinePasses = 1 };

static void encode_color(const uint8_t* p, uint8_t* dst)
{
    int sr = 0, sg = 0, sb = 0, srr = 0, srg = 0, srb = 0, sgg = 0, sgb = 0, sbb = 0;
    int minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0, i, it, pass;
    for (i = 0; i < 64; i += 4)
    {
        int r = p[i], g = p[i + 1], b = p[i + 2];
        sr += r; sg += g; sb += b;
        srr += r * r; srg += r * g; srb += r * b; sgg += g * g; sgb += g * b; sbb += b * b;
        if (r < minR) minR = r; if (r > maxR) maxR = r; if (g < minG) minG = g; if (g > maxG) maxG = g; if (b < minB) minB = b; if (b > maxB) maxB = b;
    }
    if (minR == maxR && minG == maxG && minB == maxB)
    {
        int c0 = (O5a[minR] << 11) | (O6a[minG] << 5) | O5a[minB], c1 = (O5b[minR] << 11) | (O6b[minG] << 5) | O5b[minB];
        put_color(dst, c0, c1, 0xAAAAAAAAu);
        return;
    }
    int range = (maxR - minR) + (maxG - minG) + (maxB - minB);
    if (range <= NearSolid)
    {
        int ar0 = (sr + 8) >> 4, ag0 = (sg + 8) >> 4, ab0 = (sb + 8) >> 4;
        int n0 = (O5a[ar0] << 11) | (O6a[ag0] << 5) | O5a[ab0], n1 = (O5b[ar0] << 11) | (O6b[ag0] << 5) | O5b[ab0];
        uint32_t nidx; match(p, n0, n1, &nidx);
        put_color(dst, n0, n1, nidx);
        return;
    }
    float crr = (float)(16 * srr - sr * sr), crg = (float)(16 * srg - sr * sg), crb = (float)(16 * srb - sr * sb);
    float cgg = (float)(16 * sgg - sg * sg), cgb = (float)(16 * sgb - sg * sb), cbb = (float)(16 * sbb - sb * sb);
    float vr = (float)(maxR - minR), vg = (float)(maxG - minG), vb = (float)(maxB - minB);
    for (it = 0; it < 4; it++)
    {
        float nr = vr * crr + vg * crg + vb * crb, ng = vr * crg + vg * cgg + vb * cgb, nb = vr * crb + vg * cgb + vb * cbb;
        float anr = nr < 0 ? -nr : nr, ang = ng < 0 ? -ng : ng, anb = nb < 0 ? -nb : nb;
        float m = anr > ang ? anr : ang; if (anb > m) m = anb;
        if (m < 1e-6f) break;
        vr = nr / m; vg = ng / m; vb = nb / m;
    }
    int ar = (int)(vr * 256), ag = (int)(vg * 256), ab = (int)(vb * 256);
    int lo = 0x7FFFFFFF, hi = (int)0x80000000, li = 0, hiI = 0;
    for (i = 0; i < 16; i++)
    {
        int d = p[i * 4] * ar + p[i * 4 + 1] * ag + p[i * 4 + 2] * ab;
        if (d < lo) { lo = d; li = i; }
        if (d > hi) { hi = d; hiI = i; }
    }
    int c0 = to565(p[hiI * 4], p[hiI * 4 + 1], p[hiI * 4 + 2]);
    int c1 = to565(p[li * 4], p[li * 4 + 1], p[li * 4 + 2]);
    uint32_t idx; int err = match(p, c0, c1, &idx);
    if (range <= SolidMaxRange)
    {
        int ar2 = (sr + 8) >> 4, ag2 = (sg + 8) >> 4, ab2 = (sb + 8) >> 4;
        int s0 = (O5a[ar2] << 11) | (O6a[ag2] << 5) | O5a[ab2], s1 = (O5b[ar2] << 11) | (O6b[ag2] << 5) | O5b[ab2];
        uint32_t sidx; int serr = match(p, s0, s1, &sidx);
        if (serr < err) { c0 = s0; c1 = s1; idx = sidx; err = serr; }
    }
    for (pass = 0; pass < RefinePasses; pass++)
    {
        int n0, n1; uint32_t nidx; int nerr;
        if (!refine(p, idx, &n0, &n1)) break;
        nerr = match(p, n0, n1, &nidx);
        if (nerr >= err) break;
        c0 = n0; c1 = n1; idx = nidx; err = nerr;
    }
    put_color(dst, c0, c1, idx);
}

static int alpha_try(const uint8_t* p, int max, int min, uint64_t* bitsOut)
{
    uint64_t bits = 0; int range = max - min, total = 0, i;
    if (range <= 0) { for (i = 3; i < 64; i += 4) total += (p[i] - max) * (p[i] - max); *bitsOut = 0; return total; }
    /* C#: s = ((max - a) * 14 + range) / (2 * range) (truncating), clamped to 0..7. x < 0 always ends at 0 after the clamp,
       and for x >= 0 truncation is floor, so s = number of k in 1..7 with k * y <= x. */
    int y = 2 * range;
    for (i = 15; i >= 0; i--)
    {
        int a = p[i * 4 + 3];
        int x = (max - a) * 14 + range, s = 0;
        if (x >= y) { s = x / y; if (s > 7) s = 7; }
        int v = ((7 - s) * max + s * min) / 7;
        int best = s == 0 ? 0 : s == 7 ? 1 : s + 1;
        total += (a - v) * (a - v);
        bits = (bits << 3) | (uint64_t)best;
    }
    *bitsOut = bits;
    return total;
}

static void encode_alpha(const uint8_t* p, uint8_t* dst)
{
    int min = 255, max = 0, i, k;
    for (i = 3; i < 64; i += 4) { int a = p[i]; if (a < min) min = a; if (a > max) max = a; }
    uint64_t bits; int e1 = alpha_try(p, max, min, &bits);
    int inset = (max - min) >> 5;
    if (inset > 0)
    {
        uint64_t b2; int e2 = alpha_try(p, max - inset, min + inset, &b2);
        if (e2 < e1) { bits = b2; max -= inset; min += inset; }
    }
    dst[0] = (uint8_t)max; dst[1] = (uint8_t)min;
    if (max == min) bits = 0;
    for (k = 0; k < 6; k++) dst[2 + k] = (uint8_t)(bits >> (8 * k));
}

/* The same encoder in ISPC (sfdxt.ispc): one block per SIMD lane, SSE2 / SSE4 / AVX2 picked at run time. */
extern void sf_dxt_rows_ispc(const uint8_t* src, int w, int h, int layout, int dxt5, uint8_t* dst, int by0, int by1,
                             const uint8_t* o5a, const uint8_t* o5b, const uint8_t* o6a, const uint8_t* o6b);

/* layout: 0 = RGBA32, 1 = ARGB32, 2 = RGB24. Compresses block rows by0..by1-1; dst is the start of the whole output. */
SF_API void sf_dxt_encode_rows(const uint8_t* src, int w, int h, int layout, int dxt5, uint8_t* dst, int by0, int by1)
{
    sf_dxt_rows_ispc(src, w, h, layout, dxt5, dst, by0, by1, O5a, O5b, O6a, O6b);
}

/* Scalar reference (the encoder before ISPC). Kept for the block-by-block comparison in the test harness. */
SF_API void sf_dxt_encode_rows_ref(const uint8_t* src, int w, int h, int layout, int dxt5, uint8_t* dst, int by0, int by1)
{
    int bpp = layout == 2 ? 3 : 4;
    int ro = layout == 1 ? 1 : 0, go = ro + 1, bo = ro + 2, ao = layout == 1 ? 0 : 3;
    uint8_t blk[64];
    int bw = w / 4, by, bx, y, x;
    long long rowStride = (long long)w * bpp;
    (void)h;
    dst += (long long)by0 * bw * (dxt5 ? 16 : 8);
    for (by = by0; by < by1; by++)
        for (bx = 0; bx < bw; bx++)
        {
            for (y = 0; y < 4; y++)
            {
                const uint8_t* s = src + (long long)(by * 4 + y) * rowStride + (long long)bx * 4 * bpp;
                uint8_t* d = blk + y * 16;
                for (x = 0; x < 4; x++, s += bpp, d += 4) { d[0] = s[ro]; d[1] = s[go]; d[2] = s[bo]; d[3] = bpp == 4 ? s[ao] : 255; }
            }
            if (dxt5) { encode_alpha(blk, dst); dst += 8; }
            encode_color(blk, dst); dst += 8;
        }
}

/* ---------------------------------------------------------------- keep presenting during long freezes ----------------------------------------------------------------
 * When the game's main thread is stuck in one frame for several seconds (editor Play on a big level, level load), nothing is presented.
 * After a present gap of more than about 5 seconds the game stayed for the whole run in a state where every frame waited ~1.7 ms for the
 * swap chain's frame latency object (Arche about 200 instead of 320 FPS); a later gap of 1 second (but not 0.5 s) cleared it again.
 * The mod asks Unity's render thread (idle during the freeze) to present every 0.5 s with GL.IssuePluginEvent, so the gap never grows.
 * eventId = sync interval | (DXGI_PRESENT flags << 4). The mod uses sync 1 + DXGI_PRESENT_DO_NOT_SEQUENCE (0x2): "present a frame from the
 * current buffer" - the frame already on screen is shown again, no buffer is flipped, so nothing visible changes.
 * sf_present_event runs on Unity's render thread (UnityRenderingEvent signature). IDXGISwapChain::Present is vtable slot 8. */
static void* volatile g_swapchain;
static volatile long g_presents, g_presentFails, g_lastHr, g_rebinds;
SF_API void sf_set_swapchain(void* sc) { g_swapchain = sc; }

/* Flip-model Present unbinds the swap chain's back buffer from the immediate context. Unity does not know about this extra present,
 * so the render target bindings are read before and put back after if Present changed them (Unity's state cache stays true). */
static void __stdcall present_event(int eventId)
{
    static const GUID iidDevice = { 0xdb6f6ddb, 0xac77, 0x4e88, { 0x82, 0x53, 0x81, 0x9d, 0xf9, 0xbb, 0xf1, 0x40 } };   /* IID_ID3D11Device */
    IDXGISwapChain* sc = (IDXGISwapChain*)g_swapchain;
    ID3D11Device* dev = NULL;
    ID3D11DeviceContext* ctx = NULL;
    ID3D11RenderTargetView *before[8] = { 0 }, *after[8] = { 0 };
    ID3D11DepthStencilView *dsvBefore = NULL, *dsvAfter = NULL;
    HRESULT hr;
    int i, n = 0, changed = 0;
    if (!sc) return;
    if (SUCCEEDED(IDXGISwapChain_GetDevice(sc, &iidDevice, (void**)&dev)) && dev) ID3D11Device_GetImmediateContext(dev, &ctx);
    if (ctx) ID3D11DeviceContext_OMGetRenderTargets(ctx, 8, before, &dsvBefore);
    hr = IDXGISwapChain_Present(sc, (UINT)eventId & 0xF, (UINT)eventId >> 4);
    g_lastHr = hr;
    if (FAILED(hr)) g_presentFails++; else g_presents++;
    if (ctx)
    {
        ID3D11DeviceContext_OMGetRenderTargets(ctx, 8, after, &dsvAfter);
        for (i = 0; i < 8; i++) { if (before[i]) n = i + 1; if (before[i] != after[i]) changed = 1; }
        if (dsvBefore != dsvAfter) changed = 1;
        if (changed) { ID3D11DeviceContext_OMSetRenderTargets(ctx, (UINT)n, before, dsvBefore); g_rebinds++; }
        for (i = 0; i < 8; i++) { if (before[i]) ID3D11RenderTargetView_Release(before[i]); if (after[i]) ID3D11RenderTargetView_Release(after[i]); }
        if (dsvBefore) ID3D11DepthStencilView_Release(dsvBefore);
        if (dsvAfter) ID3D11DepthStencilView_Release(dsvAfter);
        ID3D11DeviceContext_Release(ctx);
    }
    if (dev) ID3D11Device_Release(dev);
}
SF_API void* sf_present_event_ptr(void) { return (void*)present_event; }
SF_API long sf_present_count(void) { return g_presents; }
SF_API long sf_present_fail_count(void) { return g_presentFails; }
SF_API long sf_present_last_hr(void) { return g_lastHr; }
SF_API long sf_present_rebind_count(void) { return g_rebinds; }

/* xxHash64, seed 0 (ImageOffloadHash.Compute 와 같은 값) */
static __forceinline uint64_t xx_round(uint64_t v, uint64_t x) { return _rotl64(v + x * 14029467366897019727ull, 31) * 11400714785074694791ull; }
uint64_t sf_xxh64(const uint8_t* p, int64_t n)
{
    const uint64_t P1 = 11400714785074694791ull, P2 = 14029467366897019727ull, P3 = 1609587929392839161ull, P4 = 9650029242287828579ull, P5 = 2870177450012600261ull;
    const uint8_t* end = p + n; uint64_t h, x; uint32_t y;
    if (n >= 32)
    {
        uint64_t a = P1 + P2, b = P2, c = 0, d = 0 - P1; const uint8_t* limit = end - 32;
        do { a = xx_round(a, *(const uint64_t*)p); b = xx_round(b, *(const uint64_t*)(p + 8)); c = xx_round(c, *(const uint64_t*)(p + 16)); d = xx_round(d, *(const uint64_t*)(p + 24)); p += 32; } while (p <= limit);
        h = _rotl64(a, 1) + _rotl64(b, 7) + _rotl64(c, 12) + _rotl64(d, 18);
        h = (h ^ xx_round(0, a)) * P1 + P4; h = (h ^ xx_round(0, b)) * P1 + P4; h = (h ^ xx_round(0, c)) * P1 + P4; h = (h ^ xx_round(0, d)) * P1 + P4;
    }
    else h = P5;
    h += (uint64_t)n;
    for (; end - p >= 8; p += 8) { memcpy(&x, p, 8); h ^= xx_round(0, x); h = _rotl64(h, 27) * P1 + P4; }
    if (end - p >= 4) { memcpy(&y, p, 4); h ^= y * P1; h = _rotl64(h, 23) * P2 + P3; p += 4; }
    for (; p < end; p++) { h ^= *p * P5; h = _rotl64(h, 11) * P1; }
    h ^= h >> 33; h *= P2; h ^= h >> 29; h *= P3; return h ^ (h >> 32);
}

/* 맵 파일 글자: UTF-8 -> UTF-16. sf_utf8_units 는 올바른 UTF-8 일 때의 UTF-16 칸 수, sf_utf8_decode 는 엄격하게 검사하며 바꾸고 칸 수를 돌려준다.
 * 잘못된 바이트가 하나라도 있으면 -1 (부르는 쪽이 원래 StreamReader 로 읽는다: 대체 글자 규칙을 따라 하지 않는다). */
/* One entry of the managed PersistentBlobCache (magic, size, 64 byte key, checksum, 24 reserved bytes, payload), read whole into a buffer the caller
   keeps per thread. Returns the payload length (payload at *buf + 104), -2 when the file does not exist, -1 for anything PersistentBlobCache.TryRead rejects. */
int64_t sf_cache_read(const wchar_t* path, const char* key, uint8_t** buf, int64_t* cap, int64_t maximum)
{
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, NULL);
    LARGE_INTEGER size; int64_t got = 0, n; uint8_t* b; uint64_t h, sum;
    if (f == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_FILE_NOT_FOUND ? -2 : -1;
    if (!GetFileSizeEx(f, &size) || size.QuadPart < 104 || size.QuadPart > maximum + 104) { CloseHandle(f); return -1; }
    if (*cap < size.QuadPart)
    {
        int64_t want = (size.QuadPart + size.QuadPart / 4 + 65535) & ~65535LL;
        if (*buf) VirtualFree(*buf, 0, MEM_RELEASE);
        *buf = (uint8_t*)VirtualAlloc(NULL, (SIZE_T)want, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE); *cap = *buf ? want : 0;
        if (!*buf) { CloseHandle(f); return -1; }
    }
    b = *buf;
    while (got < size.QuadPart)
    {
        DWORD r = 0, ask = (DWORD)(size.QuadPart - got > (32 << 20) ? (32 << 20) : size.QuadPart - got);
        if (!ReadFile(f, b + got, ask, &r, NULL) || r == 0) { CloseHandle(f); return -1; }
        got += r;
    }
    CloseHandle(f);
    n = size.QuadPart - 104;
    if (*(uint32_t*)b != 0x32434653u || *(int32_t*)(b + 4) != n || memcmp(b + 8, key, 64) != 0) return -1;
    {
        const uint8_t* p = b + 104; int64_t i = 0;
        h = 0x9E3779B97F4A7C15ull ^ (uint64_t)n;
        for (; i + 8 <= n; i += 8) { h = (h ^ *(const uint64_t*)(p + i)) * 0xFF51AFD7ED558CCDull; h ^= h >> 29; }
        for (; i < n; i++) h = (h ^ p[i]) * 0x100000001B3ull;
        h ^= h >> 32; h *= 0xC4CEB9FE1A85EC53ull; h ^= h >> 29;
    }
    memcpy(&sum, b + 72, 8);
    return h == sum ? n : -1;
}
void sf_cache_free(uint8_t* buf) { if (buf) VirtualFree(buf, 0, MEM_RELEASE); }

/* Expands the block runs AssetDiskCache.Rle writes (control byte n: n < 128 = n + 1 literal blocks, n >= 128 = next block n - 127 times).
   bs is 16 or 8 (0: plain copy). Returns 1 only when the input ends exactly at count bytes of output. */
int sf_unrle(const uint8_t* s, int64_t len, uint8_t* d, int64_t count, int bs)
{
    const uint8_t* e = s + len; uint8_t* o = d; uint8_t* end = d + count;
    if (bs == 0) { if (len != count) return 0; memcpy(d, s, (size_t)count); return 1; }
    while (s < e)
    {
        int n = *s++;
        if (n >= 128)
        {
            int64_t l = (int64_t)(n - 127) * bs, k = 0; __m128i v;
            if (e - s < bs || end - o < l) return 0;
            if (bs == 16) v = _mm_loadu_si128((const __m128i*)s); else { v = _mm_loadl_epi64((const __m128i*)s); v = _mm_unpacklo_epi64(v, v); }
            for (; k + 64 <= l; k += 64) { _mm_storeu_si128((__m128i*)(o + k), v); _mm_storeu_si128((__m128i*)(o + k + 16), v); _mm_storeu_si128((__m128i*)(o + k + 32), v); _mm_storeu_si128((__m128i*)(o + k + 48), v); }
            for (; k + 16 <= l; k += 16) _mm_storeu_si128((__m128i*)(o + k), v);
            if (k < l) _mm_storel_epi64((__m128i*)(o + k), v);
            o += l; s += bs;
        }
        else
        {
            int64_t l = (int64_t)(n + 1) * bs, k = 0;
            if (e - s < l || end - o < l) return 0;
            for (; k + 16 <= l; k += 16) _mm_storeu_si128((__m128i*)(o + k), _mm_loadu_si128((const __m128i*)(s + k)));
            if (k < l) _mm_storel_epi64((__m128i*)(o + k), _mm_loadl_epi64((const __m128i*)(s + k)));
            o += l; s += l;
        }
    }
    return o == end;
}

int64_t sf_utf8_units(const uint8_t* p, int64_t n)
{
    int64_t i = 0, c = 0; const __m128i cont = _mm_set1_epi8(-65), four = _mm_set1_epi8((char)0xF0), z = _mm_setzero_si128(); __m128i sum = z;
    while (i + 16 <= n)
    {
        __m128i acc = z; int64_t e = i + 16 * 100 <= n ? i + 16 * 100 : n - 15;   /* 바이트 칸 합계가 넘치지 않게 100번(최대 200)씩 */
        for (; i < e; i += 16)
        {
            __m128i v = _mm_loadu_si128((const __m128i*)(p + i));
            acc = _mm_sub_epi8(acc, _mm_cmpgt_epi8(v, cont)); acc = _mm_sub_epi8(acc, _mm_cmpeq_epi8(_mm_and_si128(v, four), four));
        }
        sum = _mm_add_epi64(sum, _mm_sad_epu8(acc, z));
    }
    { int64_t t[2]; _mm_storeu_si128((__m128i*)t, sum); c = t[0] + t[1]; }
    for (; i < n; i++) c += ((int8_t)p[i] > -65) + (p[i] >= 0xF0);
    return c;
}
int64_t sf_utf8_decode(const uint8_t* p, int64_t n, uint16_t* d, int64_t cap)
{
    const uint8_t* e = p + n; uint16_t* d0 = d, * de = d + cap; const __m128i z = _mm_setzero_si128();
    while (p < e)
    {
        while (e - p >= 16 && de - d >= 16)
        {
            __m128i v = _mm_loadu_si128((const __m128i*)p); int m = _mm_movemask_epi8(v);
            _mm_storeu_si128((__m128i*)d, _mm_unpacklo_epi8(v, z)); _mm_storeu_si128((__m128i*)(d + 8), _mm_unpackhi_epi8(v, z));
            if (m) { unsigned long k; _BitScanForward(&k, (unsigned long)m); p += k; d += k; break; }
            p += 16; d += 16;
        }
        if (p >= e) break;
        {
            unsigned a = *p;
            if (a < 0x80) { if (d >= de) return -1; *d++ = (uint16_t)a; p++; }
            else if (a < 0xC2) return -1;
            else if (a < 0xE0) { if (e - p < 2 || (p[1] & 0xC0) != 0x80 || d >= de) return -1; *d++ = (uint16_t)((a & 31) << 6 | (p[1] & 63)); p += 2; }
            else if (a < 0xF0)
            {
                unsigned u; if (e - p < 3 || (p[1] & 0xC0) != 0x80 || (p[2] & 0xC0) != 0x80 || d >= de) return -1;
                u = (a & 15) << 12 | (p[1] & 63) << 6 | (p[2] & 63); if (u < 0x800 || (u >= 0xD800 && u < 0xE000)) return -1; *d++ = (uint16_t)u; p += 3;
            }
            else
            {
                unsigned u; if (a > 0xF4 || e - p < 4 || (p[1] & 0xC0) != 0x80 || (p[2] & 0xC0) != 0x80 || (p[3] & 0xC0) != 0x80 || de - d < 2) return -1;
                u = (a & 7) << 18 | (p[1] & 63) << 12 | (p[2] & 63) << 6 | (p[3] & 63); if (u < 0x10000 || u > 0x10FFFF) return -1;
                u -= 0x10000; *d++ = (uint16_t)(0xD800 | u >> 10); *d++ = (uint16_t)(0xDC00 | (u & 1023)); p += 4;
            }
        }
    }
    return d - d0;
}
