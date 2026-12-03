#pragma once
#include <stdint.h>
// GPU/COM과 분리한 판단. 알 수 없는 예산은 기존 동작을 유지한다.
namespace tsbudget {
constexpr uint64_t MB=1024ull*1024;
inline uint64_t Free(uint64_t budget,uint64_t usage) { return budget>usage?budget-usage:0; }
inline bool Pressure(bool known,uint64_t free,bool holding) { return known && holding && free<200*MB; }
inline bool CanStart(bool known,uint64_t free,uint64_t needed,bool recovering) {
    return !known || ((!recovering || free>=600*MB) && free>=needed && free-needed>=400*MB);
}
}
