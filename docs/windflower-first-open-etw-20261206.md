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

## 가설 시험 (2026-12-07, 전부 기각)

Windflower 곡 전체, 캡 3072 첫 열기, 같은 세션 연속 판. 기준(끔)은 168.79초 49~63ms(4판 중 3판)·289.0초 64~92ms 로 재현됐다. 마크 서버 켜짐.

| 시험 | 판 | 168.79초 | 289.0초 | 결론 |
|---|---|---|---|---|
| 곡 시작 때 장식 이미지 422장(원본 약 3.9GB) 한 번씩 작은 화면에 그리기 | 켬 2·끔 2 | 49·49 / 58 | 90·86 / 64·70 | 효과 없음(289.0초는 오히려 큼, 오차 범위) |
| 위 + 타일 메시 2,901개 `UploadMeshData` | 켬 2·끔 2 | 50·63 / 58 | 91·80 / 76·92 | 효과 없음 |
| 맵에서 필터 이벤트(SetFilter/SetFilterAdvanced 1,143개) 제거 | 1 | 52 | 84 | 필터 원인 아님 (평균 FPS 420→512) |
| 맵에서 Bloom 이벤트 111개 제거 | 1 | 48 | 63 | Bloom 원인 아님 |
| 맵에서 288.3초 `s-1-2_tr1` 장식 이벤트 4개 제거 | 1 | 53 | 70 | 그 장식 원인 아님 |

- 맵 이벤트를 어떻게 지워도 두 끊김은 같은 곡 시각(±0.01초)에 나온다. 맵 이벤트가 새 자원을 만드는 문제가 아니라, **그 시각에 처음 화면에 들어오는/다시 그려지는 자원**(카메라 이동·확대로 오래 안 쓴 큰 텍스처가 돌아옴 등)이라는 쪽이 남는다. 이미지를 곡 시작에 미리 그려도 소용없었던 것은, 작업 집합이 VRAM(8GB)을 넘어 곡 시작에 올려 둔 것이 그 시각 전에 다시 밀려나기 때문으로 보인다(가설).
- ETW 깊은 스택(`ETW_DEPTH=45`)으로 289.0초 렌더 스레드의 `CreateAllocation`이 **D3D11 버퍼 만들기**(`GfxDeviceWorker::RunCommand → InitializeBufferInternal → BufferD3D11::Initialize → CreateBuffer`)임을 확인했다. 168.8초에는 그런 할당 표본이 없다. 곡 중 가장 큰 동적 그리기(최고 기록 갱신) 때 버퍼가 새로 만들어지는 것일 수 있으나 확인 안 됨.
- 기준 판의 곡 중 평균 FPS 는 약 412~423(이전 추적 판 335는 ETW 부하).
- 실험 코드(TexWarm)는 효과가 없어 저장소에 넣지 않았다. `tools/etwstall/Program.cs` 에는 `ETW_DEPTH` 환경 변수만 추가.
- 남은 지렛대: 첫 열기 한도(2048) 정책(사용자 결정), 또는 화면에서 작게 그려지는 이미지만 더 줄이는 밀도 기반 한도(구현·품질 검증이 큰 작업).
