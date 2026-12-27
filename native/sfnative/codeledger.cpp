#include "codeledger.h"
#include <windows.h>

namespace {
struct Byte { const unsigned char* at; unsigned char first, now; };
const unsigned Most = 1024; Byte list[Most]; unsigned count; SRWLOCK lock = SRWLOCK_INIT;
}

void CodeNote(const void* at, const void* before, const void* after, unsigned n)
{
    const unsigned char *const p = static_cast<const unsigned char*>(at), *const b = static_cast<const unsigned char*>(before), *const a = static_cast<const unsigned char*>(after); AcquireSRWLockExclusive(&lock);
    for (unsigned i = 0; i < n; i++)
    {
        if (a[i] == b[i]) continue; unsigned char first = b[i]; bool known = false;   // 한 자리에 여러 값을 쓰는 기능이 있다(보통 / 대조용): 값마다 한 줄
        for (unsigned k = 0; k < count; k++) if (list[k].at == p + i) { first = list[k].first; if (list[k].now == a[i]) known = true; }
        if (!known && first != a[i] && count < Most) list[count++] = { p + i, first, a[i] };
    }
    ReleaseSRWLockExclusive(&lock);
}
unsigned long long CodeHash(const void* at, unsigned n, const void* skip, unsigned skipped)
{
    const unsigned char *const p = static_cast<const unsigned char*>(at), *const s = static_cast<const unsigned char*>(skip); Byte near_[128]; unsigned c = 0; AcquireSRWLockShared(&lock);
    for (unsigned k = 0; k < count && c < 128; k++) if (list[k].at >= p && list[k].at < p + n) near_[c++] = list[k];
    ReleaseSRWLockShared(&lock); unsigned long long h = 0xCBF29CE484222325ull;
    for (unsigned i = 0; i < n; i++) { unsigned char v = p[i]; for (unsigned k = 0; k < c; k++) if (near_[k].at == p + i && near_[k].now == p[i]) v = near_[k].first; if (s && p + i >= s && p + i < s + skipped) v = 0; h = (h ^ v) * 0x100000001B3ull; }
    return h;
}
bool CodeTaken(const void* at, unsigned n)
{
    const unsigned char* const p = static_cast<const unsigned char*>(at); bool taken = false; AcquireSRWLockShared(&lock);
    for (unsigned k = 0; k < count; k++) if (list[k].at >= p && list[k].at < p + n && list[k].now != list[k].first && *list[k].at == list[k].now) taken = true;
    ReleaseSRWLockShared(&lock); return taken;
}
