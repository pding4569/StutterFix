# 맵 열기 B 작업 결과

`E:/StutterFixWork/wt-loadB`의 `claude/load-b`에서 작업했다. 기준은 `367a215`다. 게임 실행, DLL 설치, 커밋은 0회다. Player와 PlayerAuto 빌드는 각각 오류 0개다. 새 DLL의 실제 로딩 시간과 화면은 게임에서 대조해야 한다.

## 변경 전 근거

| 구간 | Claude 측정에서 확인한 비용 |
|---|---|
| Arche GPU 장식 준비 | BC7 적용 판에서 `PrepVfx` 6,090ms. 텍스처 171개 중 38개에 주소가 없고 직접 경로 필요 60개가 한도 48개를 넘었다. 별도 1kHz 프로파일에서 `PreparePlayer` 5,670표본, `PrepareGpuLive` 4,675표본. 그 아래 `MaterialSignature` 720, `BuildLiveRun` 751, `GpuDecoCopy.TryCreate` 609표본이었다. [PrepVfx 프로파일](prof/arche-prepvfx.txt) |
| Arche 첫 곡 준비 JIT | `PlayPostfix` 1,576표본, 그중 `Patch.get_PatchMethod` 1,148표본. `GetFunctionPointer`는 전체 `ApplyEventsToFloors` 구간에서 293표본이었다. 포함 표본은 겹칠 수 있다. [ApplyEvents 프로파일](prof/arche-applyevents.txt) |
| 이미지 | HELLO 원래 기록은 712장 선해독, 메인 대기 4,488ms. Arche 별도 프로파일에서는 장식 생성 6,143표본과 `LoadImage` 1,574표본이 잡혔다. 이미지 대기를 줄여도 프리팹, Unity 텍스처 재초기화, 업로드 비용은 각각 남는다. [원래 핸드오프](load-b-20261214.md), [장식 프로파일](prof/arche-deco.txt) |

## 구현

- **GPU 장식 준비.** 압축이 계획된 게임 화면에서 정렬과 CPU 잔류 판정이 끝난 행의 실제 텍스처 및 곡 전체 이미지 변형을 모은다. 기존 배열 계획 함수로 형식·크기·VRAM 예산·직접 바인딩을 계산한다. 커버리지가 실패하면 소유 배열과 독립 렌더러, 네이티브 복사 버퍼를 만들기 전에 CPU 경로로 돌아간다. 통과한 판은 기존 자원 구성과 최종 커버리지 검사로 이어진다. 게임 화면에서 맵 상태 `-1`은 준비 진입부에서 적용하며, 새 `0 → -1` 기록은 압축을 쓰지 않은 판의 텍스처 커버리지 실패로 한정했다.
- **GPU 준비 성공 비용.** 단일 항목으로 구성하는 제품 네이티브 런에서 재질 서명 생성을 생략했다. 재질 서명이 그룹 구성에 쓰이는 경로에서는 계속 생성한다. 이미 읽은 스프라이트 정점·UV·인덱스를 재사용하며, 다시 하기에서 준비 결과의 동일성이 확인되면 같은 지문을 끝에서 다시 계산하지 않는다. AUTOTEST 로그에서 수집·표 대기·이미지 계획·GPU 준비·재사용 기록·재구성·검증 시간을 읽을 수 있다. 디스크 준비 캐시는 추가하지 않았다. 준비 결과는 살아 있는 렌더러, 스프라이트, 재질의 참조와 효과 순서에 묶여 있다.
- **JIT.** 메뉴와 레벨 선택 화면에서 메인 스레드가 기본 프레임당 2ms의 예산으로 모드·게임 함수, 다른 모드의 패치 형식, 판정 경로를 처리한다. 남은 작업은 `ApplyEventsToFloors` 뒤, 그 경로를 거치지 않았으면 `WaitForStartCo` 진입에서 처리한다. 확인한 Harmony 공유 상태 버전에서는 변경된 원본 메서드의 패치 정보만 다시 읽는다. 버전 또는 필드가 다르면 공개 Harmony API로 읽고 이미 처리한 함수는 건너뛴다. 제공된 `HarmonyResolve.Method(p)`를 연결했다. 오프라인에서 Harmony의 `FieldRefAccess`가 느린 경로로만 떨어져, 필드 메타데이터를 직접 읽도록 고쳤다. 같은 토큰과 모듈 GUID의 메서드는 기억하고 원래 getter로 복구할 수 있다.
- **이미지.** 사용자 맵 `scnGame.LoadLevel` 안의 `LevelData.Decode` 입구에서 해석된 장식·이벤트 이름을 읽어 최대 2개 작업 스레드를 시작한다. 이후 이벤트 디코드, `MakeLevel`, `ReloadAssets`와 PNG/JPG 선해독 및 원본 크기 BC7 캐시 읽기가 겹친다. 그림 후보 768개, 배치 보관량 128MiB, 파일·디코드 결과·캐시 읽기 각각 16MiB 상한을 뒀다. 실제 VRAM 형식·크기 계획과 삽입 순서는 `UpdateDecorationObjects`에서 결정한다. 그 계획과 크기·옵션·파일 시각이 맞는 해독 결과, 또는 캐시 키·캐시 파일 버전이 같은 블록만 한 번 인계한다. 준비되지 않은 항목은 기존 작업 스레드가 처리한다. 실패한 열기, 경과한 배치, 새 맵 열기, 언로드에서 결과를 놓고 작업을 닫는다.

| 설정 | 기본값과 효과 |
|---|---|
| `LoadBEarlyGpuCheck` | `true`. GPU 조기 판정, 상태 `-1` 건너뛰기, 제품 네이티브 런의 재질 서명 생략을 묶는다. |
| `LoadBEarlyImages` | `true`. Decode 단계의 이미지 선해독·캐시 읽기를 제어한다. |
| `JitWarmBudgetMs` | `2`. 양수는 최대 8ms까지 프레임 예산으로 사용한다. `0`이면 시작 함수는 모드 시작 시, 판정 경로는 곡 준비 시 동기로 처리한다. `JitWarm`·`JitWarmPlay`로 각각 끌 수 있다. |

## Claude 자동 시험

PlayerAuto에서 아래 명령을 한 줄씩 사용한다. 시간 측정 판은 기존 `startprobe-cold.txt`로 굵은 단계만 계측한다. 같은 맵 경로·그래픽 설정·모드 목록으로 별도 프로세스에서 짝을 맞춘다. 첫 열기 판에서는 맵별 `GpuDecoMaps`와 VRAM 학습 상태, BC7 캐시 조건을 맞춘다. GPU 판정은 `GpuDecoMaps`를 기존 저장 경로에 기록하므로 매 판 시작 전에 같은 설정 스냅샷을 복원한다.

| 시험 | 명령과 볼 로그 |
|---|---|
| BC7 커버리지 대조 | Arche·HELLO 각각 `set LoadBEarlyGpuCheck true` → `loadb coverage shadow` → `game <맵 경로>` → `loadb status`. 한 판의 `collapsecoverage_early`와 `collapsecoverage_precheck`에서 예산, registered, planned, missing, direct_required 및 valid를 확인한다. 같은 VRAM 예산의 두 계획을 대조한다. 새 판에서 `loadb coverage apply`로 실행해 실패 이후 독립 렌더러 단계가 빠졌는지와 `PrepVfx` 실측을 확인한다. |
| 상태 `-1`과 성공 맵 | 저장 상태가 `-1`인 게임 화면에서 `game <맵 경로>` → `loadb status`; `LOADB_GPU`와 건너뛰기 로그 확인. 성공 상태 1의 준비 및 재시작은 같은 맵에서 `LoadBEarlyGpuCheck false/true` 각각 측정하고 GPU가 두 판 모두 실제로 켜졌는지 확인한다. |
| JIT | 프로세스 시작 전 설정의 `JitWarmBudgetMs`를 각각 `0`과 `2`로 맞춘다. `loadb status` → 메뉴에서 `wait 20` → `loadb status` → `game <맵 경로>` → `loadb status`. 메뉴 대기를 짧게 한 판도 돌린다. `LOADB_JIT`의 idle, fallback, max_slice_ms, fallback_ms, resolve_fast/slow와 `ApplyEventsToFloors`를 본다. |
| 이미지 시간 | `set LoadBEarlyImages false/true` 각각 `game <맵 경로>`로 Arche·HELLO를 연다. BC7 캐시가 비어 있는 조건과 채워진 조건을 각각 맞춘다. `LOADB_IMAGE`의 lead_ms, `LOADB_IMAGE_USE`의 인계 수, `LevelData.LoadLevel`, `MakeLevel`, `ReloadAssets`, 이미지 기다림, 전체 맵 열기 시간을 비교한다. |
| 이미지 결과 | 같은 이미지 설정과 캐시 스냅샷에서 `set LoadBEarlyImages false/true` 각각 `loadb audit on` → `game <맵 경로>` → `loadb audit status` → `loadb audit off`. `completed=True`, records 양수 및 동일, missed 0, hash 동일이 조건이다. 해시는 `LoadImage` 호출 순서, 경로, 성공 여부, 텍스처 형식·크기·바이트, 줄임/논리 크기를 포함한다. 유니티의 후속 합성은 별도 픽셀 판에서 본다. |
| 키 입력·다시 하기 | `game <맵 경로>` → `auto on` → `loadb start on` → `press` → `waitsongpos 5` → `loadb start status`. 이어서 `loadb start on` → `retry` → `loadb retryready` → `press` → `waitsongpos 5` → `loadb start status`. `LOADB_START`의 첫 성공 판정 타일과 시각이 같아야 비교할 수 있다. `LOADB_RETRY`는 ResetScene을 거쳐 입력 대기까지 걸린 시간이며 화면 전환을 포함한다. |

픽셀 대조는 성능 판과 별도로 시행한다. GPU 켜짐을 확인한 성공 맵에서 A/B 각각 동일한 곡 시각에 멈추고 `framecmp mask none` → `framecmp grab A` → `framecmp save A`를 쓴다. B에서는 저장 이름을 바꾼다. 동일 상태의 반복 캡처로 잡음 0을 먼저 확인하고, 기준/변경 PNG 전체 픽셀을 비교해 `maxRGBA <= 3`인지 확인한다. 이미지 변형이나 겹침이 실제로 보이는 시점을 포함한다. [캡처 명령과 검사 범위](codex-framecmp-20261021-result.md)

## 검증과 남은 확인

| 오프라인 확인 | 결과 |
|---|---|
| `dotnet build -c Release -p:Edition=Player` | 오류 0, 경고 94, `bin/Player/StutterFix.dll` |
| `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` | 오류 0, 경고 75, `bin/PlayerAuto/StutterFix.dll` |
| `tools/LoadCheck` | Player 261곳·PlayerAuto 328곳, 이름이 고정된 FieldRef 불일치 0. 동적 이름은 각각 8·9곳이다. |
| 기존 검사 | GPU 이미지 타임라인 20개, ImageOffload 53개 통과. |
| 임시 .NET 검사 | Harmony 메서드 대조 및 메모 적중 6/6, 합성 PNG 원본 바이트·행 순서·축소, 다른 크기 계획/파일 시각 거부, 해독 결과의 1회 인계, BC7 캐시 키·바이트 인계 및 같은 키에서 교체된 캐시 거부를 확인했다. |

- GPU 사전 검사는 정확한 소유 목록을 얻기 위해 CPU 수집·정렬까지 수행한다. 프로파일의 실패 비용 5.5초 전부를 절감한 것으로 집계하지 않았다. VRAM 모니터 값이 준비 중 달라지면 앞뒤 계획의 예산도 달라질 수 있으므로 shadow 판의 예산을 함께 확인한다. 기존 `-1`은 맵 경로 단위라 맵 파일이나 그래픽 설정을 바꾼 뒤에는 그 기록을 지운 표본으로 다시 확인해야 한다.
- 프레임 예산은 메서드 단위로 확인한다. 단일 JIT·리플렉션·정적 초기화로 2ms를 넘길 수 있다. 초기 메뉴 프레임과 곡의 첫 판정에서 실기 대기와 프레임을 확인해야 한다.
- 선해독은 메인 로딩과 CPU·디스크를 공유한다. 다음 단계에서 바뀌는 VRAM 정책에 대해서는 실제 판의 결정을 사용하므로 정책이 바뀐 항목과 축소 BC7 캐시 키는 기존 경로에서 처리한다. PACL2·저사양 DXT 압축 판은 압축 완료 시점에 따라 기존 업로드 경로가 갈리므로 선해독 결과를 인계하지 않는다. 순서가 다른 이미지 요청은 기존 준비 상태에 따라 원래 게임 해독으로 갈 수 있어 실기 해시 대조가 필요하다. 총 시간 절감은 미측정이다. 키 입력부터 첫 성공 판정까지 계측만 추가했다.
