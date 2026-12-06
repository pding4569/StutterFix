# Windflower 첫 열기 끊김의 ETW 기록 (2026-12-06)

조건: 이미지 한도 3072(첫 열기), TwoScale 끔, 마크 서버 켜짐, 관리자 PerfView ThreadTime 기록 345초(`wftrace1`).
같은 끊김(곡 168.8초 33~58ms, 289.0초 51~102ms)은 서버를 켜기 전(11-30, 12-01)의 기록에도 있다 → 서버 탓이 아님.

## 289.0초 프레임 (약 100ms)
- 메인 스레드: `GfxDeviceClient::WaitForPendingPresent` 에서 98ms 잠듦(`BeginFrame` ← `RenderOffscreenCameras`). 모드 코드 없음.
- 깬 쪽은 렌더 스레드(`GfxDeviceWorker::RunCommand` → `ReleaseSemaphore`).
- 렌더 스레드: 289.0857초 `d3d11!NDXGI::CDevice::AllocateCB` → `D3DKMTCreateAllocation`(그래픽 메모리 새로 잡기) 뒤,
  289.097~289.196초 동안 `dxgi!Present → FlipPresentToDWM → nvwgf2umx!(SleepEx 반복)` 로 약 100ms 자면서 기다림.
- System(PID 4) VidMm 작업 스레드 표본: `VIDMM_GLOBAL::EvictTemporaryAllocations → ReleaseTemporaryResource → ResetBackingStore`,
  `PageInOneAllocation → FindResourcesForOneAllocation → ReserveResource`, `MmProbeAndLockPages`(빈 페이지 0 채우기 폴트) 가 창 안에 95표본.
- 해석: VRAM 이 넘친 상태(맵 연 뒤 93~96%)에서 새 할당·처음 보이는 그림이 오면 VidMm 이 내보내기·다시 올리기를 하느라 GPU/Present 가 기다린다.
  PLUM 566초와 같은 종류(`VramGuard.cs`). 한도 2048 에서 168.8초가 사라지고 289.0초가 줄어드는 것과 맞는다.
- 한계: 기록 하나, 한 프레임. 곡 시각이 항상 같은 이유(처음 보이는 장식 묶음인지)는 확인 안 됨. 기록 중 ETW 부하로 다른 끊김 36번.
  `vgk.sys`(보안 드라이버) CPU 표본 18개가 같은 창에 있었으나 인과는 확인 안 됨.

## 쓴 도구
`C:\Users\Public\StutterFixTrace\agent.ps1`(관리자) + 자동 시험 `trace <이름> <초>` + `tools/etwstall`(`ETW_LOCAL=1`, PID 21832 게임 / PID 4 System).
etl→etlx 변환 약 6분, 디스크 etl 0.7GB + etlx 2.3GB + kernel 3GB.
