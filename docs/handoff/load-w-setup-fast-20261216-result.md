# Load W 결과

`E:/StutterFixWork/wt-loadW`의 `claude/load-w`에서 작업했다. 시작 HEAD `72616dc`는 명세에 적힌 `f73d392` 다음 커밋이며 Load W 명세를 추가한다.

| 변경 파일 | 역할 |
|---|---|
| `SetupBench.cs`, `AutoTest.cs` | 실제 맵 열기 구간 계측과 명령 등록 |
| `LoadWSetupFast.cs`, `SetupCfpFix.cs` | 후보 IL 변환, 동등성 조건, 외부 패치 검사, Harmony 라벨 접근 재사용 |
| `DecoLoadAudit.cs` | 개별 장식 편집 뒤 덤프와 이벤트 복구 |
| `StutterFix.cs`, `StutterFix.csproj` | 설정, 패치 수명, Player·PlayerAuto 빌드 연결 |

## Setup 비용 측정

`setupbench baseline`은 다음 게임 화면의 장식 로딩 단계 전체를 잰다. `setupbench 32`는 같은 단계에서 이미지 장식의 `Setup` 32회마다 한 번씩 구간을 잰다. `setupbench report`는 계측을 해제하고 실행 완료 여부를 검사한다. 기존 장식을 다시 설정할 때 태그와 히트박스 목록에 항목이 누적되므로 실제 맵 열기를 계측했다. 명령과 계측 코드는 PlayerAuto에 들어간다.

`loadprof.py` 환경 변수 예시다. 계측을 하지 않는 기준과 계측한 실행이 각각 첫 두 번의 같은 맵 열기를 거친다.

```text
DLL=E:/StutterFixWork/wt-loadW/bin/PlayerAuto/StutterFix.dll
PROBE=0
MAPS_=arche hello
ROUNDS=2
ARMS=base,sample
ARMJSON={"base":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false},"sample":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false}}
ARMPRE={"base":"setupbench baseline","sample":"setupbench 32"}
STEPS=timeout 900|game {MAP}|game {MAP}|{PRE}|game {MAP}|setupbench report|quit
```

각 실행의 `Player.log`에서 `SETUP_BENCH_TOTAL`, `SETUP_BENCH_SAMPLE`, `SETUP_BENCH_PHASE`를 읽는다. 전체 시간은 장식 로딩 메서드 합계다. `setup_us`는 여섯 연속 구간의 합계이며 `setup_less_sprite_us`는 이 합계에서 표본의 `GetOrAddSprite` 시간을 뺀 값이다. `gameObject.name`과 `Json.Deserialize`도 연속 구간에 포함된다. `GetOrAddSprite` 표본에는 성공한 캐시 적중과 새로 읽는 호출이 함께 들어간다. 새로 읽는 호출이 평균에 크게 반영되는지 ARMPRE의 간격을 31 또는 37로 바꿔 확인한다. 두 팔의 장식 로딩 합계 차이에는 샘플 검사와 타임스탬프 비용, 열기 간 변동이 포함된다.

## 후보와 동등성 근거

`LoadWSetupFast`의 기본값은 `false`다. 켠 뒤 `LoadWSetupTags`와 `LoadWSetupSpriteHits`를 따로 끌 수 있다. 두 하위 설정의 기본값은 `true`다.

| 후보 | 바뀌는 연산과 보존하는 결과 |
|---|---|
| 태그 분리와 집합 생성 | 기존 `string.Split(char[], RemoveEmptyEntries)`에 길이 1의 공백 배열을 재사용한다. 결과 문자열 배열은 원래 호출에서 나온다. 빈 태그의 최종 값은 원래와 마찬가지로 새 `HashSet<string>`에 `NO TAG` 한 개를 담으며, 여기까지 버려지는 빈 집합 생성을 줄인다. 비어 있지 않은 경우에는 원래 생성자를 그대로 호출한다. |
| 과거 태그 빼기 | 기본 비교자의 작은 집합과 배열에서만 `Except(...).ToArray()`를 기존 집합의 순서로 직접 계산한다. 비교는 원래의 기본 문자열 동등성을 쓰고, 기존 집합이 이미 중복을 제거했다. 사용자 비교자, 큰 집합과 큰 배열은 원래 LINQ 경로를 사용한다. `NO TAG`는 기존처럼 제거 목록을 계산한 뒤 채운다. |
| 태그 등록 | 기본 비교자의 `taggedDecorations`에서 `TryGetValue`로 등록할 리스트를 찾는다. 새 키와 목록은 원래 순서로 추가하며, 기존 목록에도 `Add`를 하므로 중복 등록 동작을 보존한다. 이후 게임의 `RemoveAll(Equals)`와 히트박스 등록은 그대로 호출된다. |
| 이미지 캐시 적중 | 기존 `ContainsKey`, 수정 시각 읽기(`LoadFix` 적용 시 기존 프레임 캐시), 첫 인덱서 조회와 `DateTime.Compare`를 거친다. 기본 비교자 사전에서 시각이 같을 때 그 첫 조회의 객체를 이용해 성공 상태와 `inUse`를 같은 순서로 쓰고 같은 객체를 반환한다. 첫 조회 뒤에는 `DateTime.Compare`만 거치며, 인덱서 재조회 전후에 엔진 호출이 없다. 사용자 비교자, 파일 시각 불일치, 캐시 미스는 게임의 기존 분기를 탄다. 호출 자체와 ImageOffload 접두 패치는 유지한다. |

`scnGame.UpdateDecorationObjects`의 장식 로딩과 `scnEditor.UpdateDecorationObject`의 개별 편집에서 적용한다. 활성 범위 시작마다 패치 목록을 점검하고, 원본 래퍼 재생성 시 범위의 승인 상태를 무효화한다. 알려진 StutterFix 패치 형식만 허용한다. Quartz를 포함해 `Setup`에 다른 패치가 있으면 두 후보를 끄고, `GetOrAddSprite`에 다른 패치가 있으면 이미지 후보를 끈다. 게임 IL 패턴을 확인한 위치에서만 명령을 바꾼다. 설정을 끄거나 모드를 내리면 전용 Harmony ID의 모든 패치를 떼며, 계측 패치도 배치 종료와 `Main.Unload`에서 해제한다.

`LevelEvent` 읽기, 이름 쓰기, 컴포넌트 역직렬화와 추가, 재질·마스크·정렬 설정은 계측과 실기 상태 대조 후 검토할 대상으로 남겼다. 이미지가 같아도 사전 재조회와 무관한 스프라이트 설정은 샘플링, 래핑, 콜라이더에 영향을 준다. 기존 SetupCfpFix 경로 기억, ExitFix와 DecoBake의 실행 순서를 그대로 사용한다.

## Claude 검증용 loadprof.py

위에서 지정한 `DLL`과 `PROBE=0`을 유지한다. `OUT`은 시험별 새 디렉터리로 지정한다. `loadprof.py`가 저장한 전체 `Player.log`의 `DECOLOAD_*`, `LOADW_SETUP_*`와 `framecmp` 출력을 검사한다.

### 9개 맵의 장식 상태

둘째 열기를 끔, 셋째 열기를 켬으로 비교한다. 세 팔에서 태그, 캐시 적중, 두 후보 결합을 각각 확인한다. `DECOLOAD_COMPARE equal`과 일치하는 `DECOLOAD_HASH` 두 줄이 필요하다. `setupfast`가 실제 경로의 실행을 검사한다.

```text
MAPS_=arche hello wind plum dd lost s7777 timeline exit
ROUNDS=1
ARMS=tags,sprites,both
ARMJSON={"tags":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false,"LoadWSetupTags":true,"LoadWSetupSpriteHits":false},"sprites":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false,"LoadWSetupTags":false,"LoadWSetupSpriteHits":true},"both":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false,"LoadWSetupTags":true,"LoadWSetupSpriteHits":true}}
ARMPRE={"tags":"setupfast tags","sprites":"setupfast sprites","both":"setupfast both"}
STEPS=timeout 900|game {MAP}|decoload dump w-off|game {MAP}|decoload check|set LoadWSetupFast true|decoload dump w-on|game {MAP}|decoload check|{PRE}|decoload compare w-off w-on|quit
```

가속을 확인하는 판에서는 `LOADW_SETUP_GATE`를 확인한다. Quartz Setup 패치가 걸린 환경으로 호환성을 따로 검증할 때는 `ARMS=both`, `ARMPRE={"both":"setupfast fallback"}`을 적용하고 로그에서 `setup_block=Setup/<Quartz 소유자>`와 사용 횟수 0을 확인한다. 다른 모드의 Setup 패치가 양쪽에서 계속 실행되므로 같은 모드 조합 안에서 해시를 비교한다.

타이밍 판은 `decoload dump` 두 곳을 `decoload time`으로 바꾸고 `decoload compare` 단계를 뺀 뒤 `ROUNDS=4`로 돌린다. `DECOLOAD_TIME`의 `ms`, `wait_ms`, `count`를 확인한다. 열기 순서에 따른 차이는 끔 상태로 2·3회째를 재는 대조와 함께 판단한다. 두 번째·세 번째 열기 간 성능 편향이 크면 같은 번째 열기에 Off/On을 배정한 별도 프로세스 대조로 확인한다.

### 편집기 경로

위 `both` 팔에서 `ARMS=both`, `MAPS_=arche hello`를 쓰고 아래 `STEPS`를 적용한다. `decoload edit`는 로딩된 이미지 한 개의 태그를 바꾸고 실제 `scnEditor.UpdateDecorationObject`를 호출한다. 변경 상태에서 장식·형제·태그 인덱스를 덤프한 뒤 이벤트 원래 값을 같은 경로로 복구한다. `DECOLOAD_EDIT`의 장식 인덱스가 두 판에서 같은지 확인한다.

```text
STEPS=timeout 900|open {MAP}|open {MAP}|decoload edit edit-off|set LoadWSetupFast true|open {MAP}|setupfast reset|decoload edit edit-on|setupfast both|decoload compare edit-off edit-on|quit
```

### Arche·HELLO 화면

입력 대기 장면에서 같은 시각의 화면을 캡처한다. 마스크 없이 필터를 켠 장면을 사용한다. 각 장면 내부의 반복 캡처와 끔/끔 재열기 `aa`에서 픽셀 차이 0을 먼저 확인한다. `ab`에서는 `setupfast both`와 `assertpixels`를 모두 통과해야 한다. 곡 중 시각을 추가로 검사할 때에는 같은 타일·곡 시각과 카메라 상태를 로그에서 맞춘다.

```text
MAPS_=arche hello
ROUNDS=1
ARMS=aa,ab
ARMJSON={"aa":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false},"ab":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWSetupFast":false,"LoadWSetupTags":true,"LoadWSetupSpriteHits":true}}
ARMPRE={"aa":"wait 0","ab":"set LoadWSetupFast true"}
STEPS=timeout 900|auto off|game {MAP}|game {MAP}|pause|framecmp filters on|framecmp ui exclude|framecmp mask none|framecmp grab a|framecmp grab a2|framecmp assertzero a a2|resume|{PRE}|game {MAP}|setupfast configured|pause|framecmp grab b|framecmp grab b2|framecmp assertzero b b2|framecmp assertpixels a b|framecmp save a|framecmp save b|resume|quit
```

PNG도 보관하려면 `MAPS_`를 맵 하나씩 지정한다. 캡처 이름과 저장 경로가 두 맵에서 같다.

## 확인한 결과

- Player 빌드 `dotnet build -c Release -p:Edition=Player` 오류 0개, 경고 93개. PlayerAuto 빌드 `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` 오류 0개, 경고 74개.
- `LoadCheck`에서 이름이 고정된 필드 참조 Player 268개, PlayerAuto 337개를 검사해 불일치 0개를 확인했다. 실행 중 이름이 정해지는 참조는 각각 9개, 10개다.
- 게임 참조 DLL과 제공된 원본 DLL의 SHA-256이 같았다. UMM Harmony의 IL 판독기를 .NET 8에서 직접 호출했을 때 `MethodAccessException`이 발생해, 별도 IL 판독과 실제 변환 함수를 조합해 태그 변환 5곳, 이미지 캐시 적중 변환 1곳, 계측 구간 9곳의 패턴과 분기 대상을 확인했다.
- 오프라인 대조에서 태그 차집합 22,050건, 새 태그 집합 105건과 태그 목록에 중복을 추가하는 순서가 일치했다. 추출하고 다시 생성한 이미지 적중 IL에서 활성 범위, 만료된 범위, 사용자 비교자 각각의 반환 객체·성공 상태·`inUse`가 일치했다. 활성 범위와 기본 비교자가 맞을 때에만 빠른 분기를 탔다.

실제 Unity/Mono의 Harmony 설치와 Quartz 우회, Setup 시간, 9개 맵 상태 해시, 편집기 덤프, Arche·HELLO 픽셀 일치는 Claude의 실기 검증 대상으로 남아 있다. `LoadWSetupFast`는 기본 꺼짐이다.
