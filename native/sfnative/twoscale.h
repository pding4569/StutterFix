#pragma once
#include <stdint.h>

// 이벤트 0=시작, 1=끝, 2=정리. data는 camRT의 ID3D11Texture2D*이다.
// 정리는 반드시 즉시 컨텍스트를 소유하는 렌더 스레드에서 실행한다.
// 정리 data가 null이 아니면 관리 코드가 AddRef한 카메라 참조 하나도 함께 놓는다.
struct SfTsStatus {
    int32_t version, enabled, reason, mode;
    double fullRatio, t0, t1, frameMs, enabledRatio;
    uint64_t scenes, draws, missed, copies, enabledScenes, samples, transitions;
    uint32_t resources, cameraRefs, cooldown, highFrames;
};
#ifdef __cplusplus
static_assert(sizeof(SfTsStatus)==128,"관리 코드와 네이티브 상태 ABI");
#endif
extern "C" {
void* __stdcall sf_ts_event();
void __stdcall sf_ts_config(int s, float err, float up, float time, int dilate, int probe, int mode, int force);
void __stdcall sf_ts_status(SfTsStatus* out);
}
