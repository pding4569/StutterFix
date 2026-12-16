# Load W2 결과

`E:/StutterFixWork/wt-loadW`의 `claude/load-w`에서 시작 HEAD `481d840`을 기준으로 작업했다. 게임 참조 DLL과 제공된 디컴파일 원본 DLL의 SHA-256이 같았다.

| 파일 | 변경 |
|---|---|
| `SetupBench.cs` | 장식 Setup과 GetOrAddSprite 본문을 같은 표본에서 계측 |
| `LoadWSetupFast.cs`, `StutterFix.cs` | 후보별 설정과 실행 횟수, 외부 transpiler 검사, Harmony 패치 해제 |
| `LoadFix.cs`, `SetupCfpFix.cs` | 기존 프레임 시각 캐시와 카메라 필터 수집 경로에 선택적 가속 추가 |
| `DecoLoadAudit.cs` | 장식 상태와 함께 스프라이트 캐시, 마스크·타일링 갱신 큐, 활성 콜라이더 연결을 덤프 |

## 디컴파일 및 측정 구간

| 원본 위치 | 실행 순서와 로그 |
|---|---|
| `scrDecoration.Setup` L599–617 | 이미지 키 검사, 디렉터리·경로 결합, `GetOrAddSprite`, 타일·크롭·스무딩, 블렌드·마스크 키 읽기 순서다. `image-path-directory-combine`, `GetOrAddSprite`, `image-file-prep-less-sprite`, `image-tile-crop-values`, `image-blend-mask-values`를 기록한다. 기존 `SetupCfpFix`가 두 경로 계산을 이미 기억한다. |
| `TextureManager.GetOrAddSprite` L220–248 | `ContainsKey` 뒤에 파일 시각을 읽는다. 키가 있으면 인덱서와 `DateTime.Compare`를 거친다. 시각이 같으면 성공 상태, `inUse`, 반환 객체를 설정한다. `sprite-hit-before-file-time`, `sprite-hit-file-time-{cache,disk,uncached}`, `sprite-hit-after-file-time`이 이 경계를 따른다. `disk`는 LoadFix의 프레임 캐시 미스, `uncached`는 캐시 카운터가 움직이지 않은 표본이다. `sprite-wrapper-and-hooks`는 Setup의 호출 시간에서 메서드 본문을 뺀 값이며 ImageOffload 등 접두·후처리와 계측 비용이 섞인다. |
| `scrDecoration.Setup` L658–854 | `gameObjectName`은 이미지 키에서 리치 태그를 걷어낸다. 이름 읽기·쓰기와 JSON 역직렬화는 별도 표본이다. 이미지 분기의 사전 조회를 `visual-sprite-table`에서 측정한다. 이후 블렌드, 스프라이트·타일·텍스처 스케일, 마스크, 히트박스 이벤트 값, 실제 콜라이더 갱신을 각각 기록한다. `GetOrAddSprite`는 앞의 `image-input`에 포함되므로 `visual-hitbox`에는 별도 차감이 필요 없다. |
| `scrVisualDecoration.UpdateHitbox` L272–314, `scrDecorationManager.CreateDecoration` L218–310 | 스프라이트가 없으면 반환한다. 스프라이트가 있으면 히트박스를 끈 경우에도 활성 참조를 비우고 세 콜라이더를 끈 뒤 박스 회전과 게임 오브젝트 상태를 설정한다. 매니저는 Setup이 끝난 뒤 다시 호출한다. 이 두 호출 사이에는 공통 출력과 Setup 후처리가 실행된다. 두 호출을 보존했고 `visual-hitbox-update`는 Setup 안의 호출만 잰다. |
| `scrDecoration.Setup` L917–943 | 위치·스케일, 깊이·패럴랙스, 색·투명도·가시성·회전, 마스크 갱신 플래그·필터 수집·편집기 콜라이더로 나눴다. `output-cfp-call`은 일반 빌드에서 설치하는 `SetupCfpFix.Cfp` 호출을 따로 잰다. |

`setupbench 32`는 다음 플레이어 맵 열기에서 이미지 장식 Setup 32회당 한 번을 잰다. 기본 구간과 호출별 표본은 겹칠 수 있다. `SETUP_BENCH_SAMPLE setup_less_sprite_us`만 Setup 합계에서 외부 호출 시간을 뺀다. `setupbench baseline`은 장식 로딩 메서드 전체 시간만 기록한다. 샘플을 잰 판과 기준 판의 `SETUP_BENCH_TOTAL ms` 차이로 계측 비용을 확인한다.

## 후보별 동등성 조건

`LoadWSetupFast=false`가 기본값이다. 하위 설정은 모두 기본값이 `true`다. W2 후보는 플레이어 화면의 사용자 맵 장식 재생성 범위에서 적용한다. 그 밖의 입력에서는 원래 동작을 사용한다. 기존 W 태그·스프라이트 후보는 편집기에서도 기존 조건으로 동작한다.

| 설정 | 보존하는 결과와 조건 |
|---|---|
| `LoadWSetupNames` | `RDUtils.RemoveRichTags`의 유일한 제거 경로는 `<`를 만날 때 열린다. `<`가 없는 문자열은 원래와 같은 문자열 참조를 반환하고 문자 배열 할당을 생략한다. `null`과 `<`가 있는 문자열은 깨졌거나 중첩된 태그를 포함해 원래 메서드 본문에서 처리한다. 가상 이름 게터, 이름 쓰기, Harmony 접두·후처리도 유지한다. |
| `LoadWSetupFileTimes` | `GetOrAddSprite`에서만 같은 열기, 같은 Unity 프레임, 같은 ordinal 경로의 직전 조회 시각을 재사용한다. `WindowGhost.Tick`, 프레임 번호 확인, 기존 `TimeHits/TimeMisses`, 최초 파일 조회와 변경 감지 순서를 유지한다. `LoadCache=false`, 다른 프레임·경로, 수정 시각 불일치, 누락 파일, 잘못된 경로에 기존 의미를 적용한다. 디스크 재검사는 기존 LoadFix와 같은 프레임 경계에서 이뤄진다. 연속 경로가 없는 경우 단축 적중도 없으므로 해당 맵의 카운터와 시간을 함께 본다. |
| `LoadWSetupMaskDepth` | `scrVisualDecoration.SetMaskingDepth(int?, int?)`의 기존 정렬 순서 두 값은 깊이 인수가 비었을 때만 쓰인다. 두 값이 있고 SpriteMask가 살아 있을 때 그 읽기와 기본값 대입만 건너뛴다. 깊이 교환, 레이어 ID 계산, 두 정렬 순서, `isCustomRangeActive` 쓰기는 게임 코드에서 실행한다. 한 인수라도 비어 있거나 마스크 컴포넌트가 유효하지 않으면 원래 분기를 탄다. |
| `LoadWSetupFilterList` | 배열을 할당하는 `GetComponents<MonoBehaviour>()` 대신 같은 객체의 순서 있는 List 오버로드에 임시 버퍼를 넘긴다. 기존과 같은 형식 이름 검사로 같은 순서의 배열을 만들고 버퍼 내 컴포넌트 참조를 비운다. 누락된 스크립트의 null 처리도 기존 `GetType()`와 같다. |

Setup에 외부 transpiler가 있으면 모든 후보가 원래 경로를 쓴다. GetOrAddSprite, 리치 태그 제거, 마스크 깊이 본문에 외부 transpiler가 있으면 관련 후보가 꺼진다. 일반 접두·후처리는 실행한다. 패치 재생성 시 열기 범위의 기존 승인이 무효화되며, 설정 해제와 `Main.Unload`에서 W 전용 패치를 제거한다. 계측은 `setupbench report`와 Unload에서 해제한다.

`decoload-v2`는 장식 이름·계층·활성 상태, 색·정렬·재질·프로퍼티 블록·마스크, 콜라이더 상태와 활성 콜라이더의 장식 매핑, 필터 캐시와 갱신 큐, 키별 스프라이트 객체 상태·수정 시각·`inUse`를 비교한다. 화면 픽셀은 Load W 검증 문서의 Arche·HELLO 캡처 절차로 확인한다.

## Claude 실기 확인용 loadprof.py

각 시험의 `OUT`은 새 디렉터리로 지정한다. 같은 Quartz·이미지 설정으로 양쪽을 실행한다. 공통 환경 변수는 아래와 같다.

```text
DLL=E:/StutterFixWork/wt-loadW/bin/PlayerAuto/StutterFix.dll
PROBE=0
MAPS_=arche
```

### 표본 및 계측 비용

```text
ROUNDS=2
ARMS=base,sample
ARMJSON={"base":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false},"sample":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false}}
ARMPRE={"base":"setupbench baseline","sample":"setupbench 32"}
STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|{PRE}|game {MAP}|setupbench report|quit
```

`SETUP_BENCH_TOTAL`, `SETUP_BENCH_SAMPLE`, `SETUP_BENCH_PHASE`를 읽는다. 스프라이트 적중 본문 표본 수와 캐시·디스크·비캐시 표본 수를 함께 확인한다.

### 상태 일치와 후보 실행

```text
ROUNDS=1
ARMS=aa,ab
ARMJSON={"aa":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false},"ab":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false,"LoadWSetupTags":true,"LoadWSetupSpriteHits":true,"LoadWSetupNames":true,"LoadWSetupFileTimes":true,"LoadWSetupMaskDepth":true,"LoadWSetupFilterList":true}}
ARMPRE={"aa":"wait 0","ab":"set LoadWSetupFast true"}
STEPS=timeout 900|wait 12|game {MAP}|decoload dump w-off|game {MAP}|decoload check|{PRE}|decoload dump w-on|game {MAP}|decoload check|setupfast configured|decoload compare w-off w-on|quit
```

Arche에서 `ARMS=ab`로 좁히면 `STEPS`의 `setupfast configured`를 `setupfast both`로 바꿔 기존 태그·스프라이트 경로와 W2 네 후보의 사용 횟수가 모두 양수인지 검사할 수 있다. 위 비교를 `MAPS_=arche hello wind plum dd lost s7777 timeline exit`로 확대할 때 후보를 탈 입력이 없는 맵에서는 `setupfast status`로 횟수를 남기고 `DECOLOAD_COMPARE equal`을 별도로 확인한다. Setup에 외부 transpiler를 설치한 판은 `ab`에서 `setupfast fallback`으로 모든 후보가 우회되는지 확인한다.

### W1 대비 W2 로딩 시간

```text
ROUNDS=4
ARMS=w1,w2
ARMJSON={"w1":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupTags":true,"LoadWSetupSpriteHits":true,"LoadWSetupNames":false,"LoadWSetupFileTimes":false,"LoadWSetupMaskDepth":false,"LoadWSetupFilterList":false},"w2":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupTags":true,"LoadWSetupSpriteHits":true,"LoadWSetupNames":true,"LoadWSetupFileTimes":true,"LoadWSetupMaskDepth":true,"LoadWSetupFilterList":true}}
STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|setupfast reset|decoload time warm|game {MAP}|decoload check|setupfast configured|quit
```

`DECOLOAD_TIME`의 `ms`, `wait_ms`, `count`를 같은 번째 열기끼리 비교한다. 기존 W 효과와 분리해 후보 하나를 확인할 때는 `w1`의 W2 설정 중 하나씩만 켠 팔을 추가한다. 개별 편집은 Load W 편집 대조의 `setupfast both`를 `setupfast edit`로 바꾸면 기존 경로의 실행과 W2 카운터 0을 함께 확인한다.

## 확인한 결과

- `dotnet build -c Release -p:Edition=Player`와 `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` 모두 오류 0개. `LoadCheck`에서 이름이 고정된 필드 참조는 Player 268개, PlayerAuto 337개였고 불일치는 0개였다. 실행 중에 이름을 정하는 참조는 각각 9개, 10개다.
- 게임 DLL의 IL을 직접 읽어 W2 끔·켬 Setup 계측, GetOrAddSprite 원본·LoadFix·W2 계측, 이름과 마스크 변환을 확인했다. 기존 태그 위치 5곳 및 스프라이트 적중 1곳, 새 이름·파일 시각·마스크 변환 각각 1곳이 맞았다. 리치 태그 제거는 실제 원본과 변환 함수의 문자열 2,009건이 일치했고, 최근 파일 시각은 같은 경로·프레임, 대소문자 차이, 프레임 변경, 다른 경로의 네 경우를 확인했다.
- Windows .NET에서 게임의 Unity 내부 호출과 UMM의 Mono용 패치 메타데이터 및 필드 참조 초기화가 막혔다. 임시 DLL에서 메타데이터 검사를 우회하고 Unity 호출을 같은 시그니처의 스텁으로 대체해 변환된 분기와 스택을 JIT에 검증했다. 임시 검증 프로세스가 출력 DLL을 잠근 뒤 그 프로세스를 종료하고, 이후에는 빌드 출력의 임시 복사본으로 검사했다.
- 실제 Unity의 패치 설치·해제, 모드 호환성, 필터 목록과 전체 장식 상태, 열기 시간 및 픽셀 대조는 위 실기 판에서 확인한다. 게임 실행·DLL 설치·커밋은 Claude 담당이다.
