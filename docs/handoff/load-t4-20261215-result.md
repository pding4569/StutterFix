# load-t4 결과

`E:/StutterFixWork/wt-loadT`의 `claude/load-t`에서 기존 ShellUpdate 변경을 이어 작업했다. `NativeTexCreate` 기본값은 꺼져 있다. Player 및 PlayerAuto Release 빌드 오류 0. 로컬 예산 정책 검사 12개와 `image-offload-check`의 오프라인 검사 53개를 통과했다. `LoadCheck`의 고정 이름 필드는 각각 262개와 330개 모두 일치했다. 기존 네이티브 DLL의 `sf_nt_*` 내보내기 6개를 확인했다. 게임 실행, DLL 설치, 커밋은 수행 범위 밖이었다. 이번 변경의 게임 성능, GPU 동등성, 실제 VRAM과 반복 해제는 아래 시험에서 확인한다.

## 바뀐 경로와 판단 근거

- **Windflower.** 이전 두 B판은 `created=0 wrapped=0 budget_miss=0`이었다. 맵의 `decorations`와 `MoveDecorations`에 나오는 고유 이미지 이름을 읽어 PNG 헤더를 조사했다. 8비트 RGBA 851개와 팔레트 25개가 기존 RGBA32 디코더 조건에 맞았다. 이 두 분류의 원본 RGBA 크기 합은 약 8,110MiB다. 실제 게임 로딩에는 크기 한도, 화질 판정, 캐시, 순서가 추가로 적용된다. 기존 코드에서 `ImageOffload`가 켜져 있으면 이 PNG 경로는 예산 검사에 도달하기 전에 제외됐다. 같은 자료만으로 압축 캐시가 0건이었던 세부 이유까지는 확정할 수 없다. 이제 네이티브 RGBA32 텍스처에도 기존 PNG 복원 기록을 등록한다. RGB24와 ARGB32 원본은 기존 업로드 경로를 쓰며 `excluded_raw`에 집계된다. [이전 측정](load-t3-timing-1215.txt)
- **대기열.** 게임의 GPU 전용 메모리 용량과 기존 모니터의 PDH 사용량을 사용한다. 최근 3초 안에 측정된 여유에서 512MiB 또는 GPU 용량의 1/8 중 큰 값을 남긴다. 대기열 상한은 남은 여유의 절반과 `MaxPendingMB` 중 작은 값이다. 새 표본이 오면 대기 중인 바이트도 여유에서 빼고, 이후 네이티브 예약과 추적 가능한 Unity 업로드를 함께 차감한다. 표본이 없거나 여유가 부족하면 Unity 경로로 간다. 이 값은 입장 한도 추정치다. 실제 DXGI 프로세스 예산, 드라이버 리소스 부대 비용, 다른 코드의 동시 할당은 실맵에서 확인한다.
- **메인 스레드 대기.** RGBA32, BC7·BC1 및 캐시 DXT는 CPU 결과를 먼저 공개한다. 메인이 먼저 가져가면 기존 CPU 결과로 올리고 작업 스레드의 입력 버퍼는 GPU 호출이 끝날 때까지 보호한다. 새로 인코딩한 저사양 옵션 DXT는 기존 압축 경로의 블록 인계를 유지하며, 메인이 이미 요청한 항목은 추가 GPU 작업을 시작하지 않는다. 예산 경로에서 이미지 크기만 한 관리 배열을 새로 만들지 않는다.
- **계측.** `NATIVETEX_TIMING`의 `stage_ms/calls`는 Unity 생성, 재초기화, CPU 원시 복사, 메타데이터 등록, 파일명 추출, 이름 대입, 게임 `Apply`, 반복 모드 대입, `CustomSprite` 생성이다. `NATIVETEX_OPEN`은 네이티브 래퍼의 생성·Apply·바인딩·검사, 채택 바이트, 늦은 준비, 예산 거절, 정리 후 `pending_bytes`를 기록한다. `put_ms`는 기존 넣기 구간을 따르므로 게임 `Apply`와 스프라이트 생성은 별도 열로 읽는다. `load_texture_ms`에는 여러 단계가 이미 포함되어 있고 `create_worker_ms`는 작업 스레드들의 합계다.

## Claude 실행 순서

```powershell
dotnet build -c Release -p:Edition=Player
dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1
```

PlayerAuto로 D3D11 메뉴에서 시작한다. 아래 `game` 경로는 `D:/얼불춤 맵 파일/`을 붙인다. 각 경로가 로컬에 있는 것을 확인했다.

| 맵 | 상대 경로 |
|---|---|
| Windflower | `Windflower/Windflower.adofai` |
| DD | `DDONGSSADA3302 asansis remake/level.adofai` |
| Arche | `Arche/[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai` |
| HELLO | `HELLO (BPM) 2026/level.adofai` |
| ALPHA WYSI EX | `ALPHA/S30_WYSI EX/ALPHA.adofai` |

### 형식 프로브

```text
keep
timeout 90
wait 4
nativetex status
nativetex probe shell
```

네 형식 모두 `metadata_equal=True array_diff=0 sampled_diff=0`과 최종 `result=pass`를 확인한다. RGBA32의 `raw_diff=0 refill_diff=0`은 외부 리소스의 원시 바이트 일치와 GPU 복사로 내용을 바꾼 뒤 복원하는 경로를 확인한다. 마지막 `live=0 live_bytes=0`, 형식별 `old_alive=False new_alive=False final_srv_refs=0`도 확인한다.

### 실맵 GPU 검증과 별도 상태 해시

```text
keep
timeout 1200
set ImagePrefetch true
set ImageOffload true
set LowCompressImages false
set NativeTexCreate true
wait 4
nativetex status
nativetex verify on
game D:/얼불춤 맵 파일/Windflower/Windflower.adofai
nativetex check
nativetex verify off
nativetex close
```

DD, Arche, HELLO에도 반복한다. `exports=True factory=True sprite=True`, `checked=wrapped > 0`, `images_different=0 bytes_different=0 errors=0`을 확인한다. Windflower에서는 `rgba32 > 0`을 확인하고 `wrapped_bytes`, `late`, `budget_no_sample`, `budget_pressure_or_oversize`를 남긴다. 알림 없이 예산 문제로 후보가 줄었는지 볼 때는 `budget_miss_bytes`와 `pending_peak_bytes`도 함께 기록한다.

장식 및 입력 해시는 새 판에서 `nativetex verify off` 상태로 A/B를 연다. 다음은 Windflower A다. B는 `NativeTexCreate true`, 라벨 `loadt4-wind-b`로 바꾸고 B의 `decoload check` 다음에 `decoload compare loadt4-wind-a loadt4-wind-b`를 실행한다. 다른 세 맵도 라벨을 바꿔 반복한다. 같은 캐시와 모드 설정을 사용한다.

```text
keep
timeout 1200
set ImagePrefetch true
set ImageOffload true
set LowCompressImages false
set NativeTexCreate false
wait 4
nativetex verify off
loadb audit on
decoload dump loadt4-wind-a
game D:/얼불춤 맵 파일/Windflower/Windflower.adofai
decoload check
loadb audit status
nativetex close
loadb audit off
```

`DECOLOAD_COMPARE equal`, 양쪽 `LOADB_IMAGE_AUDIT completed=True missed=0`, 동일한 양수 `records`와 동일 해시가 기준이다. GPU 검증 중에는 기준 텍스처가 추가로 생성되어 이전 시험에서 장식 덤프 해시에 영향이 있었다.

### 성능과 메모리

같은 디스크 캐시를 예열한 뒤 맵마다 새 프로세스로 A/B/B/A를 돌린다. 상태 해시 판에서 `loadb audit`와 `decoload check/compare`를 빼고 `decoload time <판별 라벨>`을 사용한다. 두 판 모두 `nativetex timing on`을 맵 열기 전에 넣는다. `put_ms`, 맵 전체 열기, 메인의 해독·압축 기다림, 단계별 밀리초, 네이티브 채택 바이트를 같이 비교한다. `put_ms` 감소가 기다림으로 옮겨갔는지도 확인한다.

Windflower 및 ALPHA에서 같은 프로세스로 세 번씩 열고 닫는다. 각 반복에서 열기 전 `nativetex memory before`, 열린 뒤 `nativetex memory open`, `nativetex close`, `nativetex memory drained` 순서로 기록한다. 같은 맵 A와 B의 전용·공유 VRAM 및 프로세스 메모리를 비교한다. `NATIVETEX_OPEN pending_bytes=0`과 닫은 뒤 매번 `live=0 live_bytes=0`을 확인한다. ALPHA에서는 기존 자동 크기·압축 설정을 사용한다.

### ImageOffload와 함께 복원 확인

DD를 위와 같은 설정으로 열되 `set GpuDeco 0`, `auto on`, `offload verify`를 열기 전에 추가한다. 텍스처 비교는 끈 상태로 `press`, `wait 380`, `offload status`, `offload restore`, `offload status`, `nativetex close`를 실행한다. 여유가 충분한 판에서는 재생이 시작된 뒤 `offload force`로 사용량 문턱을 넘겨 같은 시험을 할 수 있다. `failed=False`, `external_offered > 0`, 복원 후 `offered=0`, `external_verified > 0`, `different=0`을 확인한다. `external_refilled > 0`까지 나온 판은 실제 폐기 뒤 외부 리소스에 다시 올리는 경로를 실증한다. 재생 중 경로와 자동 복원 경계의 기존 시험은 이전 결과 문서에 있다. [ImageOffload 시험 절차](image-offload-20261130-result.md)
