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

## 추가 확인 (2026-12-07)

- **168.8초 프레임**(같은 etlx, 기록 168,823ms, 33ms 프레임): 289.0초와 같은 모양. 렌더 스레드가 `Present` 안 `nvwgf2umx!SleepEx` 에서 대기(11개)하고, System(PID 4)에 VidMm 페이징 표본이 있다. 다만 `D3DKMTCreateAllocation` 은 없다. 즉 새 그래픽 메모리 할당이 아니라 이미 있는 자원이 다시 올라오는 쪽일 수 있다(표본 한 프레임, 단정 아님). 결과 파일: `night-results/wftrace/h168all.txt`, `h168sys.txt`(E: 작업 폴더, 저장소 밖).
- **맵 쪽 단서**(맵 이벤트 계산은 근사, 타일 시각 오차 있음): 288.3초(타일 1307)에 `s-1-2_tr1` 장식 2개(`lightleak1_SurberHD.png` 2048², Overlay 블렌드, 크기 300배)가 처음 보이게 된다. 289.0초 끊김은 그 약 0.7초 뒤다. 168.8초 근처에는 새로 시작하는 장식 이벤트가 없다. 인과는 확인 안 됨.
- **짧은 재현 시도 실패**: 에디터에서 곡 284초 앞 8초부터 재생(`seek 284 8`, 맵 연 직후, 구 snap-ts 빌드)하면 289초 부근 최악 프레임 25ms 로 289.0초 끊김(84~102ms)이 재현되지 않았다. 곡 전체를 돈 뒤의 VRAM 상태가 필요해 보이며 짧은 구간 시험으로는 이 끊김을 가릴 수 없다. 이 판의 장식 준비는 `GPU 장식 준비 예외`(구 빌드)로 실패한 상태라 비교 근거로도 약하다.
- 다음 후보: 현재 빌드로 곡 전체 판에서, 처음 보이는 블렌드 장식 이미지를 미리 한 번 그려 보는 개발용 실험(끊김이 사라지는지). 효과가 없으면 첫 열기 한도(2048) 정책이 유일한 해법이다.
