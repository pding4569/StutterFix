# Load W4 장식 복제의 블렌드 초기화 계측

`E:/StutterFixWork/wt-loadW`의 `claude/load-w`에서 작업했다. PlayerAuto에 스프라이트·메쉬 효과의 콜백 계측과 `decoload-v3` 대조를 추가했다. 실제 콜백 시간과 픽셀은 게임 실행이 필요한 항목이다. Arche에서 절약할 수 있는 비용이 200ms에 이르는지 확인할 때까지 `LoadWBlendLazy` 설정과 로딩 동작 변경은 보류했다. 게임 실행·설치·커밋은 하지 않았다.

## 원본 동작과 기존 측정값

- 현재 게임 DLL에서 `BlendModeEffect.Awake`와 `OnEnable`은 모두 `InitializeComponentExtension`을 호출한다. 첫 호출에서 extension이 없으면 `CreateForObject`와 `SetMaterialProperties(forceCreateMaterial: true)`로 간다. 둘째 호출에서는 유효한 extension을 재사용한다. 켜진 오브젝트의 컴포넌트만 꺼도 `Awake`는 실행된다. `SetMaterialProperties` 첫 조건인 `enabled`에서 돌아오므로 extension·기본 재질·셰이더 패밀리 초기화까지 없어지지는 않는다. [Unity Awake 문서](https://docs.unity3d.com/kr/6000.0/ScriptReference/MonoBehaviour.Awake.html)
- 기존 `decobench` 로그에서 `sprite` 자식은 켜져 있고 메쉬 `renderer` 자식은 꺼져 있었다. 이 상태라면 메쉬의 복제 시점 `Awake`와 `OnEnable`이 0회일 수 있다. `Setup`에서 자식이 활성화되며 처음 실행되는 콜백도 따로 센다. 두 효과의 enabled·ShareMaterial·extension은 실기 프리팹 행에서 확인한다.
- `SetBlendMode(None)`은 스프라이트, 메쉬 순으로 `enabled=false`를 설정한다. 기존 활성 효과의 `OnDisable`은 extension이 가리키는 렌더러의 슬롯을 종류별 정적 `defaultMaterial`로 채운다. 바로 뒤에서 `.material`로 스프라이트 재질을 복제하고 타일 셰이더를 지정한다. 메쉬는 `meshRendererMat`을 처음 필요할 때 만들고 슬롯에 할당한다. 기본 재질을 채우는 시점과 슬롯 수가 같아야 한다.
- 기존 Arche 수치에서 스프라이트 `enabled=false` 구간은 장식당 약 3.2µs다. 28,835개에 곱하면 약 92ms이며 setter와 콜백이 함께 든 추정치다. 200ms를 채우려면 28,835개 기준으로 장식당 약 6.94µs의 순절감이 필요하다. 기존 묶음 복제 73–80µs 및 보관에서 옮기기 44µs는 전체 프리팹 비용이다. 이 값으로 블렌드 초기화의 절감 상한을 정할 수 없다.

## 계측과 상태 대조

- `blendbench baseline`은 다음 플레이어 커스텀 맵의 전체 `UpdateDecorationObjects(true)` 시간만 잰다. `count`는 콜백 경계를 켜고 전체 호출 수를 센다. `31` 같은 stride는 단계·역할·콜백별 첫 호출과 그 뒤 매 31번째 호출을 잰다. `report`는 기록을 확인하고 계측 패치를 제거한다. 자동 시험 종료와 모드 해제 때도 제거한다.
- `BLEND_BENCH PREFAB`은 계측한 열기마다 두 효과의 프리팹 상태를 한 번씩 찍는다. `CALLBACK`은 `Clone`과 `Setup` 각각에서 `Sprite`·`Mesh`의 `Awake`·`Enable`·`Disable`을 구분한다. 직접 `Instantiate`와 `DecoBatch.Instantiate`의 실제 호출 범위 안에서 복제 콜백을 분류한다. 비동기 묶음의 `clone_requests`는 복제 호출 지점에 들어간 횟수이므로 콜백 수와 일치할 필요가 없다. 기존 장식 정리 등 범위 밖 콜백은 `other_callbacks`로 센다. 이미지 초기화가 복제/Setup 범위 밖에서 발견되거나 소유자 확인 실패, 중첩, 원본 생략이 감지되면 해당 기록은 `ok=False`다.
- `CALLBACK`의 `sample_ms`는 표본의 합, `est_ms`는 그 합에 `calls / samples`를 곱한 추정치다. `extension_est_ms`는 `CreateForObject`, `properties_est_ms`는 `SetMaterialProperties`, `new_est_ms`는 그 안의 `CreateBlendMaterial`이다. `rest_est_ms`는 콜백 시간에서 extension과 properties만 뺀 값이다. `new_est_ms`를 합에 다시 더하면 중복된다. `BUDGET`의 `callback_est_ms`는 두 효과의 복제 Awake/OnEnable과 Setup OnDisable을 전부 없앤다고 가정한 최대치의 추정이다. extension과 OnDisable을 유지하는 설계에서는 `clone_properties_est_ms`가 더 가까운 추정이다. 두 값 모두 대상이 아닌 장식과 첫 초기화 비용까지 포함하며 경과 시간의 순절감은 별도 A/B로 잰다.
- 전체 시간은 `TOTAL ms`에서 기준·호출 수 전용·표본을 비교한다. 타임스탬프 연속 호출의 중간값은 `clock_pair_median_ns`에 기록한다. 이 값에는 Harmony 호출 및 분류 비용이 포함되지 않으므로 전체 계측 비용은 `count − baseline`, `sample − count`로 확인한다. 묶음 크기와 고정 stride가 맞물릴 수 있어 31과 127을 각각 사용한다. 빈 구간은 `calls=0`; 호출은 있는데 세부 호출 표본이 없으면 IL 인라인이나 다른 패치도 확인한다.
- `decoload-v3`의 `blend` 행은 장식 인덱스와 스프라이트/메쉬 역할, extension 종류, enabled·ShareMaterial·렌더러 슬롯 및 참조된 재질 상태를 대조한다. 일반 `material` 행은 현재 관측된 ID의 상대 순위를 유지한다. 비활성·비공유 효과만 참조하고, 효과 생성 재질의 hideFlags를 가지며, 다른 효과·프리팹·로드된 렌더러 슬롯·기존 스냅숏에서 참조되지 않는 재질을 `material-unused` 행에 기록한다. 그 행의 순서와 일반 재질 중 그 ID보다 작은 재질 수를 함께 보존한다. 이 분류는 덤프 시점의 참조 관측이다. 곡 중 사용 가능성이나 GPU 내부의 참조는 별도 검증 대상이다.
- `decoload compare`는 모든 행을 엄격히 대조한다. `decoload compareblend`는 기준에만 있는 `material-unused` 행을 `unused_blend_removed`로 보고한 뒤 남은 행을 비교한다. extension·직렬화된 상태·렌더러 슬롯·프로퍼티 블록·재질 해시·남은 재질 상대 순서가 바뀌면 실패한다. `blendbench status`의 `LOADW_BLEND_USE used=0`은 현재 빌드에 가속 분기가 없다는 뜻이다. `block`과 `BLEND_BENCH PATCH`로 이벤트 키, 외부 패치, 알 수 없는 초기 모드, 커스텀 컴포넌트, 계측 대기 여부를 확인할 수 있다.

## 상한을 확인한 뒤 적용할 설계

`LoadWBlendLazy`는 기본 `false`로 두고, 커스텀 맵 전체 열기에서 검증된 이미지 `None` 장식만 대상으로 삼는다. 먼저 `Awake`·`OnEnable`·`CreateForObject`·`OnEffectEnabled`·셰이더 패밀리 결정과 원래 `OnDisable`을 유지하는 안을 시험한다. 두 초기화에서 일시적으로 사용되는 재질만 생략한다. 원본의 `SetMaterialProperties` 진입 검사를 통과하고, 재질을 만들 수 있는 분기에 도달했으며, 그 사이 렌더러 슬롯을 읽거나 효과를 사용하는 코드가 없다는 것을 확인한 경우에만 성공 후 `isMaterialDirty`까지 원본과 같게 둔다. `SetBlendMode`의 기존 setter 순서, `.material` 읽기, 셰이더 쓰기와 메쉬 재질 생성·할당은 유지한다. 다음 차이와 적용 조건을 검사한다.

| 차이 또는 경로 | 관측점과 처리 |
| --- | --- |
| 임시 blend 재질과 정렬 | 로딩 중 참조가 끊기는 재질만 생략 후보로 둔다. Unity ID의 단조성은 전제하지 않는다. 현재 그려지는 재질과 셰이더의 순서가 유지되는지 `material` 행과 픽셀을 모두 대조한다. `OnEffectMaterialCreated`와 `SetRenderMaterial`을 생략하면 복제와 Setup 사이의 렌더러 슬롯을 읽는 코드도 영향을 받는다. Unity 콜백, `Setup`의 컴포넌트 추가, 렌더 준비 모듈을 포함해 중간 참조를 배제할 수 없으면 원래 분기로 간다. |
| 곡 중 블렌드 켜기 | 원본이 낮은 ID의 기존 blend 재질을 재사용할 때 지연 생성은 새 ID와 곡 중 비용을 유발한다. 같은 블렌드 셰이더의 겹친 장식순서와 픽셀이 달라질 수 있다. 원본 `AddDecoration`의 모드, 전체 액션·반복·조건의 블렌드 설정과 모드 제공 이벤트를 열기 전에 검사한다. 동적 변경이 알려졌거나 미확인인 맵에서는 맵 전체를 원래 경로로 돌린다. 알려진 활성화 판에서는 `watch`로 원본 호출과 시점을 먼저 확인한다. |
| 최초 생성·내부 상태 | 스프라이트와 메쉬의 정적 기본 재질은 종류별 첫 호출을 원본으로 통과시킨다. `ComponentExtensionState.ExtendedComponent`와 ShaderProperties, `ShaderFamily`, `isMaterialDirty`를 대조한다. 메쉬의 기본 extension 후보에는 `MeshRendererVisualDecoExtension`도 있다. 타입·초기화 상태가 예상과 다르거나 ShareMaterial이 켜져 있으면 원본을 사용한다. 공유재질·프로퍼티 블록 경로는 생성과 할당에 별도 효과가 있다. |
| 프리팹 enabled 변경 또는 사본 | 효과를 끄거나 꺼진 사본을 쓰면 활성 자식의 `Awake`에서 extension을 만들지만 `OnDisable`로 슬롯을 되돌리는 경로가 사라진다. 이 안을 시험한다면 프리팹을 정확한 위치에서 복제해 두 효과만 변경하고, 원본을 바꾸는 경우에는 두 플래그와 콜백으로 바뀐 재질 상태를 예외 때도 복구해야 한다. 비동기 복제의 프리팹 캡처와 활성화 시점, 사본의 `Awake`·직렬화·추가 ID까지 비교할 수 있어야 한다. 복제 대상 사본이 없으면 원본을 그대로 사용한다. |
| 외부 패치와 스크립트 | Quartz를 포함해 효과·프리팹·복제·Setup·extension·렌더러 재질 쓰기 경로에 외부 패치가 있거나 등록된 커스텀 컴포넌트의 동작을 모르면 원래 경로다. Arche 원본에는 `scrLockToCamera`가 있는 장식 228개가 있다. 원본의 해당 컴포넌트는 변환을 갱신한다. 이 빌드의 상태 검사는 커스텀 컴포넌트를 보수적으로 표시하며 이 타입에 대한 예외를 두지 않았다. 실기에서 이 지점과 다른 모드의 전후처리를 확인한 뒤 해당 타입만 허용하는 방안을 검토한다. |
| 편집기·다시 하기·ExitFix | 편집기와 `UpdateDecorationObjects(false)`는 원래 경로다. `ResetDecorations`, ExitFix의 가벼운 재설정, 플레이 시작과 재시작은 복제 범위를 벗어난다. 초기 `None` 상태를 그대로 재설정하고 사용 수가 늘지 않는지 확인한다. |
| GpuDeco·FastBlend·DecoLoadBlend | 각 경로는 준비·후처리에서 렌더러와 재질을 읽거나 쓴다. 특히 `FastBlend`는 `SetMaterialProperties` 후처리로 재질을 바꿀 수 있다. 이들 경로를 포함한 검증을 통과하기 전에는 해당 조합에서 원래 경로를 쓴다. |
| DecoBatch·DecoLoadPipeline | 동기 복제부터 검증한다. 한 비동기 묶음에는 `None`과 다른 모드가 섞일 수 있고 대기 호출 전에 사전 요청이 나간다. 묶음 전체의 대상 이벤트를 확정하고 취소·남은 복제 정리·실패 시 상태가 검증되기 전까지 묶음 경로는 원래 방식이다. |

`Assembly-CSharp.dll`의 `scrVisualDecoration.SetBlendMode` 직접 호출자는 `scrDecoration.Setup` 한 곳이었다. 이는 현재 게임 DLL에서 확인한 결과이며 외부 코드의 리플렉션, Harmony와 커스텀 이벤트는 별도로 본다. `loadprof.py`에 등록된 13개 맵의 원본 이벤트 행에서 액션의 `blendMode`를 찾지 못했다. HELLO와 dd에는 각각 초기 모드가 `None` 외인 이미지 장식 행이 180개, 1,755개 있었다. Arche 이미지 28,828행에서는 `blendMode` 키가 생략돼 있어 실기에서는 디코더가 채운 기본값을 `initial_none`으로 확인한다. 초기 모드가 있는 맵은 동적 활성화 양성 대조로 쓸 수 없다.

## Claude 실기 절차

`E:/StutterFixWork/loadprof.py`는 `DLL`을 설치하고 게임을 실행하므로 아래 명령은 실기 담당자가 사용한다. 각 실행에 새 `OUT`을 지정하고 같은 모드 조합과 이미지 설정을 유지한다. `BLEND_BENCH`, `LOADW_BLEND_USE`, `DECOLOAD_*`는 `summary.txt` 대신 저장된 전체 `Player.log`에서 찾는다.

```text
DLL=E:/StutterFixWork/wt-loadW/bin/PlayerAuto/StutterFix.dll
PROBE=0
```

### 현재 빌드에서 계측 및 상한 판정

```text
MAPS_=arche hello dd
ROUNDS=2
ARMS=base,sample
ARMJSON={"base":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false},"sample":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false}}
ARMPRE={"base":"blendbench baseline","sample":"blendbench 31"}
STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|{PRE}|game {MAP}|blendbench report|blendbench status|quit
```

`ARMPRE`의 sample을 각각 `blendbench count`, `blendbench 127`로 바꾸고 새 `OUT`에서 반복한다. `loadprof.py`는 둘째 라운드의 팔 순서를 뒤집어 ABBA로 돈다. `TOTAL`의 `ok=True`, `BUDGET valid=True`, count와 sample의 호출 수 일치, 두 stride의 추정치가 같은 결론을 지지하는지 확인한다. 스프라이트의 켜진 복제에서 Awake/OnEnable이 0이거나, 활성 효과를 끄는 `None` Setup에서 OnDisable이 0이면 상한 판정을 멈추고 후킹과 프리팹 상태부터 확인한다. `ARMJSON` 양쪽에 `"DecoBatch":false,"DecoLoadPipeline":false`를 함께 추가해 동기로 재측정한다. 기본 재질이 아직 없을 때의 콜백도 보기 위해 첫 `game` 전에 `{PRE}`를 실행하는 별도 판을 남긴다. 기존 로딩 총시간과 상태를 비교할 때에는 진단 덤프를 시간 측정과 분리한다.

Arche의 넓은 추정 상한이 200ms보다 작으면 W4를 계측 결과로 마무리한다. extension과 OnDisable을 유지할 설계의 상한은 `clone_properties_est_ms`로 따로 판단한다. 상한이 문턱에 가깝거나, 표본 구간과 호출 수가 불안정하면 추가 반복으로 판정한다.

### 현재 빌드에서 상태 덤프 A/A

```text
MAPS_=arche hello dd
ROUNDS=1
ARMS=base
ARMJSON={"base":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false}}
ARMPRE={"base":"wait 0"}
STEPS=timeout 900|wait 12|game {MAP}|decoload dump w4-a|game {MAP}|decoload check|{PRE}|decoload dump w4-b|game {MAP}|decoload check|blendbench status|decoload compare w4-a w4-b|quit
```

`DECOLOAD_COMPARE equal`을 확인하고 다음 맵을 열기 전에 두 TSV를 보관한다. 엄격한 A/A부터 다르면 `blend`, `material`, `material-unused`, `sibling` 중 어디서 시작하는지 확인한다. 이 대조의 실패로 추정 상한을 보정하지 않는다.

### 후보를 만든 뒤의 상태, 시간, 픽셀

아래 `LoadWBlendLazy`를 사용하는 예시는 후속 후보 빌드용이다. 현재 빌드에서는 위 A/A와 계측을 실행한다.

- 상태 A/B는 위 A/A에서 `ARMJSON`의 base에 `"LoadWBlendLazy":false,"DecoBatch":false,"DecoLoadPipeline":false,"FastBlend":false,"DecoLoadBlend":false,"GpuDeco":0`을 추가하고 `ARMPRE={"base":"set LoadWBlendLazy true"}`로 바꾼다. 마지막을 `decoload compareblend w4-a w4-b`로 대체한다. 실행 경로의 `LOADW_BLEND_USE`가 양수이고 그 밖의 상태 차이가 0이어야 한다. 외부 패치가 없는 조합을 양성 대조로 삼고 Quartz 등 차단 경로에서는 사용 0과 `decoload compare` 엄격 일치를 확인한다.
- 시간은 다음처럼 양팔의 같은 번째 열기에서 잰다. 예상 제외 맵과 실제 사용 맵을 로그로 구분한다. `DECOLOAD_TIME`의 `ms`, `wait_ms`, `count`와 전체 맵 열기 시간을 본다.

```text
MAPS_=arche hello dd
ROUNDS=4
ARMS=off,on
ARMJSON={"off":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false,"LoadWBlendLazy":false,"DecoBatch":false,"DecoLoadPipeline":false,"FastBlend":false,"DecoLoadBlend":false,"GpuDeco":0},"on":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false,"LoadWBlendLazy":false,"DecoBatch":false,"DecoLoadPipeline":false,"FastBlend":false,"DecoLoadBlend":false,"GpuDeco":0}}
ARMPRE={"off":"wait 0","on":"set LoadWBlendLazy true"}
STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|{PRE}|decoload time w4-warm|game {MAP}|decoload check|blendbench status|quit
```

- 픽셀은 후보 A/B 시간 설정으로 `MAPS_=arche hello dd`, `ROUNDS=1`을 적용한다. 같은 장면에서 반복 캡처가 먼저 차이 0이어야 한다. `off`의 연속 재열기와 `on`의 기준 대비 모두 픽셀 차이 0을 요구한다. 곡 중 캡처는 같은 타일·곡 시각·카메라를 로그로 맞춘 판으로 추가한다.

```text
STEPS=timeout 900|auto off|game {MAP}|game {MAP}|pause|framecmp filters on|framecmp ui exclude|framecmp mask none|framecmp grab a|framecmp grab a2|framecmp assertzero a a2|resume|{PRE}|game {MAP}|blendbench status|pause|framecmp grab b|framecmp grab b2|framecmp assertzero b b2|framecmp assertpixels a b|framecmp save a|framecmp save b|resume|quit
```

### 곡 중 블렌드 활성화 양성 대조

곡 도중 이미지 장식의 `None`을 다른 블렌드 값으로 바꾸는 모드나 이벤트가 확인된 맵을 사용한다. 해당 맵을 `loadprof.py`의 맵 목록에 등록하고 `MAPS_`를 그 키로 바꾼다. `watch`는 이미 열린 맵에서 `SetBlendMode`의 비-None 호출을 세고, 효과가 꺼진 상태에서 켜기 요청이 들어온 경우 호출자 스택을 최대 8회 기록한다. 게임·모드가 setter 밖에서 효과 필드를 직접 쓰는 경우에는 해당 경로도 별도 추적한다.

```text
ROUNDS=1
ARMS=base
ARMJSON={"base":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadCache":true,"LoadWSetupFast":false}}
ARMPRE={"base":"wait 0"}
STEPS=timeout 900|auto on|game {MAP}|blendbench status|blendbench watch|press|wait 30|blendbench watchreport|quit
```

`wait 30`은 실제 활성화 시점 이후까지 연장한다. `WATCH_ENABLE`의 호출자가 곡 중 변경을 실행했고 `WATCH non_none_from_disabled`가 양수인지 확인한다. 후보 빌드에서는 맵 열기 **전** `{PRE}`에 `set LoadWBlendLazy true`를 넣고, `LOADW_BLEND_USE`의 사용 0과 해당 동적 이벤트 차단 사유를 확인한다. 초기 모드만 다른 HELLO·dd와 무관한 액션에 임의의 키를 붙인 맵은 동적 활성화 검증으로 세지 않는다.

## 오프라인 확인

- Release Player 빌드는 오류 0개·경고 93개, Release PlayerAuto 빌드는 오류 0개·경고 74개였다. 결과 DLL은 각각 `bin/Player/StutterFix.dll`, `bin/PlayerAuto/StutterFix.dll`이다.
- `LoadCheck`에서 고정 필드 참조 Player 268곳, PlayerAuto 337곳의 불일치가 0이었다. `BlendBench` 형식이 PlayerAuto에만 존재함을 확인했다.
- 게임 DLL의 IL에서 Awake/OnEnable 초기화 호출, Setup의 SetBlendMode 호출과 CreateDecoration의 Instantiate 호출을 읽었다. 게임 참조 DLL과 디컴파일에 쓴 DLL의 SHA-256이 같았다. 디컴파일 자료는 읽기 전용으로 참고했다.
- 실제 Unity·StutterFix 메서드 참조를 사용한 오프라인 IL 변환에서 호출이 하나인 동기·묶음 경로는 각각 계측 래퍼로 연결했고, 같은 호출이 둘이면 두 명령을 유지했다.
- 실제 빌드의 덤프 비교 함수에 오프라인 입력 10건을 넣어 엄격 A/A, 렌더에 미사용인 재질만 제거된 경우와 실패 분기를 확인했다. 추가된 재질, 남은 재질의 순위·내용, extension, 일반 재질 또는 종료 행이 바뀌는 경우를 검출했다. Unity에서 Harmony 훅이 실제로 연결되는지, 콜백 시간과 게임의 상태 덤프·픽셀은 위 실기 절차에 남아 있다.
