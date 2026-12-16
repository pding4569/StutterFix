# Load W3 · 장식 블렌드 설정 계측 및 후보 (2026-12-16)

작업 트리 `E:/StutterFixWork/wt-loadW`, 브랜치 `claude/load-w`. 전체 `LoadWSetupFast`의 기본값은 `false`이고 W3의 세부 설정 두 개는 기본값이 `true`다.

| 파일 | 변경 |
| --- | --- |
| `LoadWSetupFast.cs`, `StutterFix.cs` | `LoadWSetupBlendDisable`과 `LoadWSetupBlendEnum`을 추가했다. 커스텀 맵의 플레이어 전체 장식 재로딩 범위에서 적용한다. `Setup` 또는 `SetBlendMode`의 외부 transpiler와 예상 IL 불일치 시 해당 경로를 우회하며, `Main.Unload`의 기존 `LoadWSetupFast.Uninstall`이 W3 패치도 해제한다. |
| `SetupBench.cs` | 표본 이미지의 `SetBlendMode` 안에서 효과 `enabled` 두 곳, 스프라이트 `.material` 읽기, 셰이더 쓰기, 메쉬 `new Material`, 메쉬 `.material` 할당, 열거값 문자열 변환과 파싱을 각각 잰다. `report`에서 표본 수와 분기별 호출 수를 대조한다. |
| `DecoLoadAudit.cs` | `decoload-v3`에서 장식·형제 순서대로 참조된 고유 재질에 대한 `material` 행을 추가했다. 열은 자산 번호, 관측된 ID의 오름차순 순위(0부터), 이름, 셰이더, renderQueue, 정렬된 키워드, 셰이더 속성 SHA-256이다. 자산 번호는 장식 행의 직렬화에 포함된다. 공유 슬롯과 `meshRendererMat` 필드를 읽으며 `.material`을 읽을 때 생기는 복제를 피한다. 기존 장식 행의 재질 상태 해시는 hideFlags, 패스, 텍스처와 프로퍼티 블록도 비교한다. |

## 동등성 근거

- **BlendDisable**은 끄기 요청이고 대상 컴포넌트가 살아 있으며 `enabled`가 이미 `false`일 때 setter를 생략한다. 활성 상태에서 끌 때의 `OnDisable`은 원래 setter로 실행한다. 켜기와 null·파괴된 컴포넌트도 원래 setter로 간다. 두 효과를 검사하는 순서는 원본과 같다. `enabled` 읽기 비용을 포함한 순효과는 실기 측정이 필요하다.
- **BlendEnum**은 실제 게임 열거형에서 `ToString()` 이름이 대상 열거형에 정의된 값만 표에 넣는다. 테이블 밖 값과 범위 밖 호출은 `Enum.Parse<BlendMode>(value.ToString())`을 실행하므로 숫자 문자열과 예외 동작을 보존한다.
- 스프라이트 `.material` 읽기와 셰이더 쓰기, 메쉬 재질의 null 검사·생성·할당은 원본 명령 순서로 실행된다. 각 장식의 재질 소유권과 생성 순서를 보존하기 위해 생성 위치를 유지했다. `new Material(source)`, `Instantiate`, 사전 생성과 공유 방식은 Unity에서 원본 게터와 같은 복제 상태 및 ID 순위를 입증할 수 없어 후보에서 제외했다. 네이티브 비용과 실제 ID 순위는 아래 실기 대조로 확인한다.

## Claude 실기 확인용 loadprof.py

각 시험의 `OUT`을 새 디렉터리로 지정한다. 모든 팔에 같은 Quartz 3.0.8 및 이미지 설정을 적용한다. `loadprof.py`가 보관한 전체 `Player.log`를 읽는다.

```text
DLL=E:/StutterFixWork/wt-loadW/bin/PlayerAuto/StutterFix.dll
PROBE=0
```

### 표본 및 계측 비용

```text
MAPS_=arche hello
ROUNDS=2
ARMS=base,sample
ARMJSON={"base":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false},"sample":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false}}
ARMPRE={"base":"setupbench baseline","sample":"setupbench 32"}
STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|{PRE}|game {MAP}|setupbench report|quit
```

`SETUP_BENCH_TOTAL`에서 계측 비용을 확인하고 `SETUP_BENCH_PHASE visual-blend-*`의 `samples`와 `us_per_call`을 읽는다. 두 enabled 구간은 매 표본, material 읽기·셰이더 쓰기·메쉬 할당은 `None` 표본, 생성은 처음 메쉬 재질이 필요한 `None` 표본, 파싱은 `None` 외 표본이다. `visual-blend` 총량과 대조할 때 각 하위 평균에 `하위 표본 수 / 전체 표본 수`를 곱한다. 스프라이트 getter에는 원본의 복제와 기존 인스턴스 반환이 모두 포함된다. 파싱 표본이 성기면 HELLO나 dd에서 `setupbench 2`로 재측정하고 해당 판의 계측 비용을 별도로 기록한다.

### 상태 일치와 후보 실행 확인

```text
MAPS_=arche hello dd
ROUNDS=1
ARMS=aa,disable,enum,both
ARMJSON={"aa":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false},"disable":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false},"enum":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false},"both":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false}}
ARMPRE={"aa":"wait 0","disable":"set LoadWSetupBlendDisable true","enum":"set LoadWSetupBlendEnum true","both":"set LoadWSetupBlendDisable true|set LoadWSetupBlendEnum true"}
STEPS=timeout 900|wait 12|game {MAP}|decoload dump w3-off|game {MAP}|decoload check|{PRE}|setupfast reset|decoload dump w3-on|game {MAP}|decoload check|setupfast status|decoload compare w3-off w3-on|quit
```

`aa`에서 `DECOLOAD_COMPARE equal`로 연속 재열기의 순위가 안정적인지 먼저 확인한다. 다른 팔에서도 같은 결과가 필요하다. `LOADW_SETUP_PATCH`는 활성 설정대로 `blend_disable=2`, `blend_enum=1`을 기록하고 `LOADW_SETUP_USE`는 `blend_disables`, `blend_enums`를 별도로 기록한다. 끈 후보는 0이어야 한다. Arche에서 disable, HELLO·dd에서 enum 카운터가 양수인 판을 확보한다. Arche에서 enum이 0이면 `None` 외 브랜치의 검증으로 세지 않는다. `Setup` 외부 transpiler 판은 `setupfast fallback`을 사용한다. `SetBlendMode`에만 외부 transpiler가 있으면 `setupfast status`에서 `blend_block`과 W3 두 카운터 0을 확인한다. 차이가 난 경우 한 맵과 한 팔로 좁혀 재실행한다. `Mods/StutterFix/decoload-w3-off.tsv`와 `decoload-w3-on.tsv`는 이후 팔에서 덮이므로 해당 실행 직후 `material` 행을 보관한다.

### W2 대비 W3 로딩 시간

```text
MAPS_=arche hello dd
ROUNDS=4
ARMS=w2,disable,enum,both
ARMJSON={"w2":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":false},"disable":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":true,"LoadWSetupBlendEnum":false},"enum":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":false,"LoadWSetupBlendEnum":true},"both":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":true,"LoadWSetupBlendDisable":true,"LoadWSetupBlendEnum":true}}
STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|setupfast reset|decoload time warm|game {MAP}|decoload check|setupfast status|quit
```

같은 맵과 같은 번째 열기의 `DECOLOAD_TIME`에서 `ms`, `wait_ms`, `count`를 비교한다. 후보별 하위 구간의 변화가 필요하면 이 ARMJSON으로 `setupbench 32`를 별도 실행한다.

### Arche·HELLO 픽셀 대조

상태 대조의 `ARMJSON`, `ARMPRE`, `ARMS`를 적용한다. Load W와 같은 입력 대기 시각에서 캡처한다.

```text
MAPS_=arche hello
ROUNDS=1
STEPS=timeout 900|auto off|game {MAP}|game {MAP}|pause|framecmp filters on|framecmp ui exclude|framecmp mask none|framecmp grab a|framecmp grab a2|framecmp assertzero a a2|resume|{PRE}|setupfast reset|game {MAP}|setupfast status|pause|framecmp grab b|framecmp grab b2|framecmp assertzero b b2|framecmp assertpixels a b|framecmp save a|framecmp save b|resume|quit
```

`aa`의 재열기와 각 장면의 반복 캡처가 먼저 차이 0이어야 한다. 후보도 `framecmp assertpixels`에서 차이 0을 통과해야 한다. PNG를 보관할 때는 `MAPS_`를 하나씩 지정한다. 곡 중 장면을 추가할 때는 타일·곡 시각과 카메라 상태를 맞춘다.

## 확인 결과

- `dotnet build -c Release -p:Edition=Player` 오류 0개, 경고 93개. `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` 오류 0개, 경고 74개. `LoadCheck`는 Player 268개와 PlayerAuto 337개의 고정 필드 참조에서 불일치 0개를 확인했다.
- 게임 참조 DLL의 `SetBlendMode` IL을 읽어 끔, disable, enum, 둘 다에서 예상 변환 위치와 원래 재질 연산 순서를 확인했다. Unity 호출을 스텁으로 바꾼 오프라인 검사에서 네 조합 모두 7개 계측 지점과 분기가 맞았다. 정의된 값과 미정의 숫자를 포함한 열거값 변환 36건이 원본과 일치했다. 재질 순위 행은 절대 ID가 달라도 상대 순서가 같으면 일치했고, 순서를 뒤집으면 차이를 잡았다.
- 게임 실행·DLL 설치·커밋 없이 작업했다. 실제 `OnDisable` 동작, 재질 ID 순위·속성·픽셀 일치, 실기 시간은 위 절차에서 확인할 항목이다.
