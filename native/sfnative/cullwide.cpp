// CullObjectsWithoutUmbra 의 안쪽을 물체 8개씩 (2026-12-28). 이 파일만 AVX2 로 짓는다. 부르기 전에 cullfast.cpp 가 CPU 를 확인한다.
// 엔진: 물체 하나마다 면 네 장씩 ((면.x*중심.x + 면.d) + 면.y*중심.y) + 면.z*중심.z 와 (|면.x|*반.x + |면.y|*반.y) + |면.z|*반.z 를 더해 0보다 작은 면이 하나라도 있으면 뺀다.
// 여기: 같은 식을 같은 차례로, 면 한 장에 물체 8개씩. 그래서 합의 비트가 같고 고르는 물체도 같다(면의 빈칸은 엔진이 마지막 면으로 채우므로 결과와 무관하다).
#include <immintrin.h>
alignas(32) int cullOrder[256][8];
extern "C" int CullWide(const float* box, const float* plane, int planes, int* list, int n)
{
    __m256 p[10][4], a[10][3]; const __m256 off = _mm256_set1_ps(-0.0f), zero = _mm256_setzero_ps(); const __m256i six = _mm256_setr_epi32(-1, -1, -1, -1, -1, -1, 0, 0);
    for (int k = 0; k < planes; k++) for (int j = 0; j < 4; j++) { p[k][j] = _mm256_broadcast_ss(plane + 4 * k + j); if (j < 3) a[k][j] = _mm256_andnot_ps(off, p[k][j]); }
    int kept = 0;
    for (int from = 0; from < n; from += 8)
    {
        const int m = n - from < 8 ? n - from : 8; __m256 r[8]; for (int i = 0; i < 8; i++) r[i] = i < m ? _mm256_maskload_ps(box + 6LL * list[from + i], six) : zero;
        const __m256 t0 = _mm256_unpacklo_ps(r[0], r[1]), t1 = _mm256_unpackhi_ps(r[0], r[1]), t2 = _mm256_unpacklo_ps(r[2], r[3]), t3 = _mm256_unpackhi_ps(r[2], r[3]);
        const __m256 t4 = _mm256_unpacklo_ps(r[4], r[5]), t5 = _mm256_unpackhi_ps(r[4], r[5]), t6 = _mm256_unpacklo_ps(r[6], r[7]), t7 = _mm256_unpackhi_ps(r[6], r[7]);
        const __m256 u0 = _mm256_shuffle_ps(t0, t2, 0x44), u1 = _mm256_shuffle_ps(t0, t2, 0xEE), u2 = _mm256_shuffle_ps(t1, t3, 0x44), u3 = _mm256_shuffle_ps(t1, t3, 0xEE);
        const __m256 v0 = _mm256_shuffle_ps(t4, t6, 0x44), v1 = _mm256_shuffle_ps(t4, t6, 0xEE), v2 = _mm256_shuffle_ps(t5, t7, 0x44), v3 = _mm256_shuffle_ps(t5, t7, 0xEE);
        const __m256 cx = _mm256_permute2f128_ps(u0, v0, 0x20), ey = _mm256_permute2f128_ps(u0, v0, 0x31), cy = _mm256_permute2f128_ps(u1, v1, 0x20), ez = _mm256_permute2f128_ps(u1, v1, 0x31), cz = _mm256_permute2f128_ps(u2, v2, 0x20), ex = _mm256_permute2f128_ps(u3, v3, 0x20);
        __m256 out = zero;
        for (int k = 0; k < planes; k++)
        {
            const __m256 at = _mm256_add_ps(_mm256_mul_ps(p[k][2], cz), _mm256_add_ps(_mm256_add_ps(_mm256_mul_ps(p[k][0], cx), p[k][3]), _mm256_mul_ps(p[k][1], cy)));
            const __m256 half = _mm256_add_ps(_mm256_add_ps(_mm256_mul_ps(a[k][0], ex), _mm256_mul_ps(a[k][1], ey)), _mm256_mul_ps(a[k][2], ez));
            out = _mm256_or_ps(out, _mm256_cmp_ps(_mm256_add_ps(half, at), zero, _CMP_LT_OS));
        }
        const unsigned in = ~static_cast<unsigned>(_mm256_movemask_ps(out)) & (1u << m) - 1u;
        if (m == 8)
        {
            const __m256i ids = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(list + from));   // 쓰는 자리는 늘 읽은 자리보다 뒤가 아니다
            _mm256_storeu_si256(reinterpret_cast<__m256i*>(list + kept), _mm256_permutevar8x32_epi32(ids, _mm256_load_si256(reinterpret_cast<const __m256i*>(cullOrder[in])))); kept += static_cast<int>(_mm_popcnt_u32(in));
        }
        else for (int i = 0; i < m; i++) if (in >> i & 1) list[kept++] = list[from + i];
    }
    _mm256_zeroupper(); return kept;
}
