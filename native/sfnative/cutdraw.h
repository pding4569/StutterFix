#pragma once
#include <stdint.h>

// 필요한 칸만 그리기. 이벤트 0=장면 시작, 1=장면 끝, 2=정리, 3=방금 그린 셰이더 기억. data 는 ID3D11Texture2D*(0, 3 에서 필요)
struct SfCutStatus {
    uint64_t scenes, draws, cut, rects, skipped, clear, pixels, grids;   // clear: 색 알파가 0 이라 건너뜀(skipped 에 포함)
    uint64_t why[9];   // 통째로 그린 이유: 0 모르는 셰이더/여러 장, 1 상태, 2 버퍼, 3 색인, 4 표 준비 중, 5 표 못 씀, 6 꽉 찬 그림, 7 기하, 8 줄어드는 것이 적음
    double setupUs; uint32_t pictures, waiting, shaders, hot; uint64_t full, warm, idle, behind, rejected;   // 자른 장면, 그림만 살핀 장면, 손대지 않은 장면, GPU 가 밀려 있던 장면
};
#ifdef __cplusplus
static_assert(sizeof(SfCutStatus)==200,"관리 코드와 네이티브 상태 ABI");
#endif
extern "C" {
void* __stdcall sf_cut_event();
void __stdcall sf_cut_config(int mode, int cell, int merge, int most);
void __stdcall sf_cut_status(SfCutStatus* out);
}
