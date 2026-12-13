# Load E 결과 · Arche GPU 장식 준비

`E:/StutterFixWork/wt-loadE` · `claude/load-e` · 기준 `d406d48`

GPU 장식 준비에서 불필요한 재질 비교, 반복 할당, 네이티브 복사 재등록을 줄였다. `GpuDecoFastPrepare`는 실게임 대조 전까지 기본 `false`다. Player와 PlayerAuto 빌드는 모두 오류 0개다. 게임 실행, DLL 설치, 커밋 없이 작업했으므로 성공 판의 개선 시간, 실제 픽셀 차이, FPS는 아직 미측정이다.

## 기존 측정과 작업 순서

[인수인계](load-e-20261214.md)의 Arche FULL 28,835장식 성공 판은 GPU 장식 켬에서 맵 열기 29.0·28.7초, `PrepVfx` 9,459·9,223ms, 곡 0.5~67초 806·815 FPS였다. GPU 장식 끔은 각각 19.6·19.7초, 595·594ms, 750·749 FPS였다. 두 쪽 모두 끊김 0회였다. 닫고 새로 연 첫 준비와 같은 장면에서 다시 할 때의 준비 재사용은 별도로 잰다.

[실패 판 1000Hz 프로파일](prof/arche-prepvfx.txt)은 38.6~45.0초의 6,336표본이다. 포괄 표본은 호출 관계상 겹친다. 표본 수를 더하거나 성공 판 9초에 비례시켜 새 절감 시간으로 사용하지 않는다.

| 구간 | 표본 | 판단 |
| --- | ---: | --- |
| `GpuDecoPlayer.Prepared` / `PrepareGpuLive` | 5,695 / 4,675 | 모드 준비 안에서 큰 구간을 먼저 줄임 |
| `BuildLiveRun` / `MaterialSignature` | 751 / 720 | 독립 렌더러 초기화의 임시 할당, 단일 항목에서 쓰이지 않는 재질 서명 제거 |
| `LiveGpuReason` / `BlockCensus.Read` | 760 / 515 | 유효 속성 블록만 확인하고 셰이더 속성 ID 재사용 |
| `sf_deco_copy_create8masked` | 466 자체 표본 | 폴백이 있는 성공 판에서 최종 순서로 한 번만 등록 |
| `Collect` / 컴파일 결과 대기 | 689 / 251 | 수집과 CPU 표 굽기를 따로 측정 |
| `PrepareDrawCollapse` | 157 | 압축 판은 배열 검사에서 탈락하므로 성공 판의 배열 생성·복사 비용은 별도 측정 필요 |

## 변경

- 제품의 단일 장식 독립 렌더러는 재질 서명 문자열을 만들지 않는다. 다중 항목 묶음과 연구용 RenderMerge는 서명을 계속 쓴다. 재질 목록, 정점 초기화 배열, 인덱스 배열, `MaterialPropertyBlock`을 준비 중 재사용한다. 각 독립 렌더러의 메시와 버퍼, 정렬 키, 색·UV 초기값은 기존과 같다.
- 속성 블록의 슬롯 0 우선순위, 기본값 판정, 사용자 정의 속성 및 미확인 블록 거절을 유지한다. 빠른 경로는 입장 결과를 구하는 데 필요한 유효 블록만 읽는다. 전체 속성 통계는 기존 경로에서 수집한다.
- 통합 구간에서 독립 렌더러로 남을 장식이 확정되면 기존 등장 시점 순서를 유지하며 폴백 항목을 앞에 배치한다. 최초 네이티브 등록을 그 시점에 한 번 수행한다. 폴백이 없는 성공 판은 원래부터 등록 1회였다. 다시 하기와 동적 재계획의 재등록은 기존처럼 동작한다.
- `Main.Unload`는 기존 `GpuDecoPlayer.Shutdown` → `ReleasePlayerLevel` → `DisposeGpuLive` 경로로 정리한다. 새 훅·작업 스레드·장기 보관 캐시는 없다. 이 설정을 바꾼 뒤 다음 준비에서는 이전 설정으로 만든 준비 결과를 재사용하지 않는다.
- PlayerAuto의 `PREP_STAGES` 한 줄에 수집, 굽기 결과 대기·게시, 이미지 계획, 장식 입장, 렌더러 훑기, 정렬·제외, GPU 버퍼 데이터 작성·업로드, 독립 메시, 배열 계획·검사·생성·복사 제출, 통합 구간, 네이티브 등록, 사전 검증, 준비 뒤 GC를 남긴다. 실패 시 이미 밟은 구간과 정리 시간도 남긴다. `PREP_BAKE worker_compile_ms`는 작업 스레드의 `DecoBakeCore.Compile` 경과 시간이다. 이 값은 메인 스레드의 대기와 겹칠 수 있다. 그래픽 API 시간은 호출 경과 시간이고 GPU 완료 시각은 포함하지 않는다. 기존 후보 반복문의 Stopwatch 호출을 제거했다.

이번에는 성공 경로에서 결과를 보존하며 건너뛸 수 있는 작업을 우선했다. 디스크 캐시는 동일 맵이라도 스프라이트, 머티리얼, VRAM 예산 및 폴백 배치를 다시 확정해야 한다. 곡 중 준비·전환은 Unity 작업의 프레임 비용과 CPU→GPU 인수 프레임의 픽셀 검증이 필요해 보류했다. 압축 판의 `collapsecoverage_precheck` 실패 조기 탐지는 Load B 범위다.

## 오프라인 검증

| 검사 | 결과 |
| --- | --- |
| `dotnet build -c Release -p:Edition=Player` | 오류 0, 경고 93 |
| `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` | 오류 0, 경고 74 |
| `LoadCheck` | Player 261곳, PlayerAuto 328곳 확인. 불일치 0. 동적 필드 이름 8·9곳은 실행 확인 대상 |
| `DecoBakeContractCheck` / `GpuDecoImagePlanCheck` | 굽기 계약 통과. 이미지 계획 20개 통과 |
| `DrawCollapseCheck` / `FrameCompareCheck` | 통합 정책 397개, 비교 도구 58개 통과 |
| `AlphaCheck`의 복사 마스크 부분 | 일반·순열 각 10,000회 통과. 전체 fixture는 변경 전 소스와 동일한 알파 정책 기대값(`unsafe hidden alpha`)에서 중단되어 복사 마스크 부분만 오프라인에서 따로 실행 |
| `DrawCollapseLabCheck` | 기존 프로젝트에 빠진 `GPUDECO_FIXTURE`를 빌드 인자로 보충해 컴파일 오류 0 |
| `GpuDecoPlayerCheck` | 기준 `d406d48`부터 `SplitByOrder`가 `static bool`인데 이 검사가 `const`를 요구한다. 이번 실행은 해당 어설션에서 중단. `LoadCheck`는 독립적으로 통과 |

랩 빌드 재현은 `dotnet build tools/optimization/DrawCollapseLabCheck/DrawCollapseLabCheck.csproj -c Release '-p:DefineConstants=UNITY_EDITOR%3BDECOBAKE_FIXTURE%3BGPUDECO_FIXTURE'`로 한다.

## Claude 게임 시험

같은 PlayerAuto DLL, 같은 Arche FULL 파일, 같은 해상도·주사율·이미지 설정을 쓴다. `GpuDeco=1`을 양쪽에 적용하고 `GpuDecoMaps`의 Arche 경로는 값 `1`로 고정해 VRAM 압축을 건너뛴다. 이 시험에서 바꿀 값은 `GpuDecoFastPrepare` 하나다. `PrepVfx` 전체 시간이 필요하면 양쪽에 같은 `startprobe-cold.txt` 조건을 적용하고 `[시작시간] scnGame.PrepVfx`도 수집한다. `PREP_STAGES total_ms`는 GPU 장식 postfix 범위다.

**맵 열기·FPS.** 아래 묶음에서 `<Arche FULL 절대 경로>`를 바꾼다. 같은 세션에서 `false → true → true → false`로 네 번 새로 연다. `dropscan end`가 같은 CSV를 덮어쓰므로 판마다 수집본을 보관한다. 한 묶음에서 네 판을 돌릴 때는 프레임 기록을 네 판에 걸쳐 한 번만 열고, 막판에 한 번 저장한 뒤 곡 시계 리셋 경계로 나눠도 된다.

```text
set GpuDeco 1
set GpuDecoFastPrepare false
game <Arche FULL 절대 경로>
auto on
dropscan begin
press
waitsongpos 67 110
dropscan end
gpudeco live state
```

`게임 화면 맵 열림`의 고정 대기 2초를 두 쪽에 똑같이 적용한다. 판마다 `PREP_STAGES ready=True`, `DRAWCOLLAPSE_PREPARED`, `live_state active=True` 및 `native_errors=0`을 확인한다. `native_copy_*`와 `native_fallback_*`를 같이 본다. FPS는 CSV의 실제 재생 0.5~67초 구간, 끊김은 동일한 기준으로 비교하고 `press` 직후와 다시 할 때의 긴 프레임도 남긴다. 전곡과 후반 구간은 같은 경로로 별도 확인한다.

**표·배치·픽셀.** 성능 판과 별도로 각 `game` 직후 `press` 전에 `gpudeco prep digest`를 실행한다. `table`과 `layout`, `owned`, `fallback`, `spans`를 비교한다. 같은 설정으로 다시 열었을 때도 먼저 일치하는지 확인한다. `layout`은 장식 순서·기하·주소, 배열 형식·크기 및 통합 구간의 CPU 준비 결과를 읽는다. 배열 픽셀이나 GPU 버퍼를 읽는 명령은 아니다.

같은 자동 시험 묶음에서 초기 장면과 95.8·262·270초를 포함한 대표 장면을 비교한다. GPU 장식이 실제 활성인지 확인하고 `pause` → `framecmp filters on` → `framecmp ui include` → `framecmp mask none` → `framecmp noise A N` → `resume`으로 대조를 만든다. 다른 설정으로 다시 열어 같은 곡 상태에서 `pause` → `framecmp grab B` → `framecmp diff A B 3 png` → `resume` 순서로 비교한다. 각 지점에서 동작 상태와 곡 시각이 맞는 경우에만 채점하고, `maxRGBA <= 3`과 3 초과 픽셀 0을 확인한다. 같은 설정의 반복 캡처부터 흔들리는 지점은 성공으로 세지 않는다. 필요하면 별도 정지 판에서 `gpudeco drawcollapse dumpverts`를 써서 정점과 구간을 확인한다.

**다시 하기·정리.** `retry` 뒤 키 대기와 재생을 확인한다. `gpudeco light prepreuse verify`는 별도 판에서만 사용한다. 폴백 장식이 있는 성공 판에서 `gpudeco resources mark` → `set GpuDeco 0` → `wait 1` → `gpudeco resources clean`으로 Unity 자원과 네이티브 토큰 해제를 확인한다. 실제 `Main.Unload`·재로드는 별도 판에서 같은 자원 검사를 적용한다. 압축 실패 판에서 CPU 경로로 정상 복귀하는지도 별도로 확인한다.

## 남은 위험

- 공유 준비 배열, 블록 ID 조회, 네이티브 등록 순서 변경은 실제 Unity/Mono/D3D11에서 같은 결과가 나오는지 확인해야 한다. `prep digest` 일치만으로 실제 장면의 정렬·블렌딩·픽셀과 전곡 FPS를 판정할 수 없다.
- 독립 메시/렌더러의 엔진 객체 생성과 배열 복사는 남아 있다. 성공 판에서 가장 큰 단계와 실제 절감량은 새 `PREP_STAGES`를 받은 뒤 확정할 수 있다.
- 설치 파일·런타임 설정·제공받은 인수인계와 프로파일은 변경하지 않았다.
