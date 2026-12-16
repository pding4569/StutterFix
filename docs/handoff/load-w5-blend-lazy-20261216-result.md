# Load W5 장식 블렌드 초기화 결과

`E:/StutterFixWork/wt-loadW`의 `claude/load-w`에서 `58539f8`을 기준으로 작업했다. `LoadWBlendLazy` 기본값은 `false`다. 커스텀 맵의 게임 화면과 편집기에서 전체 이미지 장식을 만들 때 적용한다. 게임 실행·설치·커밋은 하지 않았다. 실기 상태 대조, 픽셀, 시간은 아래 절차로 확인해야 한다.

## W4 기록과 구현 결정

`E:/StutterFixWork/night-results/w4bench`의 Arche와 dd 원시 로그는 프리팹의 스프라이트·메쉬 모두 `share=False`, `extension=none`, `material=False`를 기록한다. 메쉬 자식은 `active_self=False`였다. Arche의 원래 콜백 추정은 스프라이트 Awake 606.566ms, OnEnable 236.328ms, Setup OnDisable 62.628ms이고 dd의 합은 205.695ms다. 이 판의 `CreateBlendMaterial` 후크는 표본 0회였다. 비공유 프리팹에서 원본 IL의 강제 생성 경로가 존재하므로 그 표본으로 실제 Unity 재질 할당 수를 판정할 수 없다. 별도로 W3의 기존 dd `decoload-w3-off.tsv`에는 `Hidden/BlendModes/SpritesDefault/Grab`이 8,039개 재질 행에 기록되어 있다. 새 `blendbench`는 콜백 앞뒤의 `blendMaterial` 참조 변화와 비공유 표본을 함께 기록한다.

이미지 프리팹마다 앞선 정상 복제의 Awake에서 계산한 값을 사용한다. 묶음 복제는 활성화마다 새 표본을 얻는다. 동기 복제는 같은 프리팹을 연속으로 복제하는 동안 표본을 사용하며 다른 종류의 프리팹을 만들거나 표본에 비-None setter가 호출되면 다시 잰다. 프리팹 사본을 만드는 방법은 사본 자체의 콜백과 추가 Unity 객체가 생성 순서에 들어오므로 채택하지 않았다.

| 원본이 남기는 상태 | W5 동작 |
| --- | --- |
| `ComponentExtension.CreateForObject`가 고른 extension과 `ComponentExtensionState` | 첫 `Awake`를 실행하고 정확히 게임의 `SpriteRendererExtension`인 경우만 사용한다. `SetBlendMode` 진입 직전에 새 extension을 붙이고, 각 효과에 이미 있는 `ComponentExtensionState`에 그 복제의 `SpriteRenderer`와 표본으로부터 복사한 `ShaderProperties`를 연결한다. 배열과 내용은 장식별로 갖는다. 기존 `IsComponentExtensionValid`가 자기 `GameObject`를 확인한다. |
| `ShaderFamily`, `isMaterialDirty`, 나머지 효과 필드 | 실제 `Awake` 결과의 패밀리를 기록한다. 재질 초기화를 마친 상태인 `isMaterialDirty=false`를 설치한다. 마스크·오버레이·샘플링 플래그 등 프리팹 직렬화 필드는 복제된 값 그대로 둔다. 비-None setter와 이후 Unity `Update`는 게임의 BlendMode 및 dirty 처리에 맡긴다. |
| `RendererExtension<SpriteRenderer>.defaultMaterial` | 각 구간의 첫 원본 Awake가 `Shader.Find("Sprites/Default")`와 기본 재질의 최초 생성 여부를 결정한다. 생성이 정상임을 확인하고, `None` 분기에서 원래 `OnDisable`이 현재 기본 재질로 기존 `sharedMaterials` 슬롯을 채운다. 그 뒤 원래 `.material` 게터가 그 기본 재질에서 인스턴스를 얻고 타일 셰이더를 설정한다. 메쉬의 기본 재질 초기화와 setter의 `meshRendererMat` 생성·할당은 원래 경로다. |
| 공유 재질, 목록, 키워드 | 공유 프리팹이면 원본 표본의 `SharedMaterials.GetSharedFor`로 정확한 참조와 목록 삽입 시점을 얻는다. 실제 생성 시 원래 `OnEffectMaterialCreated`가 호출된다. 이어지는 동일 프리팹은 그 참조를 사용한다. 같은 프리팹 값으로 반복하던 블렌드 키워드, Grab 점 샘플링과 셰이더 프로퍼티 설정을 표본이 먼저 적용한다. |
| 비공유 재질과 ID 순위 | 원래 `Awake`의 자리에 게임 `CreateBlendMaterial`을 한 번 호출하며 해당 복제가 소유할 참조를 얻는다. 같은 셰이더에서 표본의 값·키워드·렌더 큐를 `CopyPropertiesFromMaterial`로 옮긴다. `None`이 된 뒤에도 이 개별 `blendMaterial`은 효과에 남는다. 가속 대상에서 Unity 재질 생성 수와 순서를 바꾸지 않는 설계다. 실제 ID 순위는 `decoload-v3`로 비교한다. [Unity Material.CopyPropertiesFromMaterial](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/Material.CopyPropertiesFromMaterial.html) |
| `MaterialPropertyBlock` | 이 게임 DLL의 `SpriteRendererExtension`은 `ComponentExtension.GetPropertyBlock`의 `null` 반환과 빈 `SetPropertyBlock`을 상속한다. 비공유 경로도 블록을 사용하지 않는다. 이 스프라이트 경로의 오버레이·마스크 값은 재질에 남고, 기존 렌더러 블록은 건드리지 않는다. 원래 `OnDisable`의 코드는 슬롯을 채우는 일만 한다. 진단은 슬롯 재할당 뒤의 렌더러 전체 블록과 슬롯별 블록을 읽는다. [Unity Renderer.GetPropertyBlock](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/Renderer.GetPropertyBlock.html) |
| 초기 모드가 비-None인 이미지 | `Awake` 결과에 해당하는 extension과 원래 공유 또는 개별 재질을 설치해 렌더러에 적용한다. 복제 때 보류한 OnEnable 초기화 본체를 한 번 실행해 그 재질을 재사용하게 하고, 원래 `SetBlendMode`를 진행한다. 따라서 SetSprite가 읽는 초기 재질과 나중의 BlendMode 갱신을 상태·픽셀로 함께 대조해야 한다. |
| 나중에 블렌드를 켜기, 편집, 다시 하기 | 맵 열기가 끝나면 보류 기록이 사라진다. 이미 초기화한 유효한 extension이 있으므로 `None`에서 다시 활성화할 때 원래 OnEnable이 처음부터 존재하던 extension을 사용한다. `ResetDecorations`는 기존 인스턴스의 Setup을 실행한다. W5는 재설정 진입 횟수만 기록하고 해당 Setup과 setter에서 복제 작업을 보류하지 않는다. |

`DecoBatch`의 동기 복제와 비동기 활성화 범위에서 이미지 스프라이트만 보류한다. 활성화 전 사전 요청, 메쉬·텍스트·파티클·오브젝트 등 다른 복제, 편집기 개별 장식 삽입, `UpdateDecorationObjects(false)`는 게임 경로를 사용한다. 남은 묶음 복제를 지울 때 이미 보류한 효과라면 원래 `OnDisable` 전에 상태를 복구한다. 맵 열기를 끝내거나 예외로 빠져나올 때 살아 있는 보류 효과도 복구하며 `Main.Unload`와 설정 해제에서 W5 Harmony 후크를 제거한다.

맵 진입 시 `BlendModeEffect`, `ComponentExtension` 계열, `SharedMaterials`, 셰이더·복제·Setup·setter 경로를 점검한다. 외부 prefix·postfix·transpiler·finalizer가 있으면 원래 경로를 사용한다. W4에서 관측한 Quartz `CreateDecoration`/`Setup` 패치도 해당한다. `FastBlend`가 활성 상태거나 `DecoLoadBlend`, `LoadWSetupFast`, `GpuDeco` 제품 경로가 켜져 있는 조합은 실기 대조 전까지 차단한다. `blendMode` 키를 가진 맵 액션과 중첩 `realEvents`, 알 수 없는 초기 모드, 검증 범위 밖의 프리팹 및 컴포넌트도 차단한다. `scrLockToCamera`는 현재 게임 DLL에서 Awake에 카메라·변환을 읽고 LateUpdate에 변환을 쓰는 것을 확인해 허용했다.

## 판정에 사용할 로그

- `LOADW_BLEND_USE`의 `used`는 `None`에 적용된 수다. `samples`, `deferred_awake`, `deferred_enable`, `private_materials`, `replay_non_none`, `recovered`, `reset_calls`를 함께 본다. `last_used`에는 적용된 마지막 장식의 관리자 목록 인덱스가 남는다. `block`에 차단 원인이 남는다. 실기 양성 대조에서 `used>0`과 `block=-`를 요구한다. 렌더러 교체 설정·외부 패치·액션 차단 대조는 `used=0`과 해당 원인을 요구한다.
- `decoload-v3`의 `blend` 행은 enabled, 확장 타입, 유효성, 상태와 그 공유 관계, 셰이더 패밀리, dirty와 효과 재질 참조를 담는다. `blend-slots`는 렌더러 슬롯 해시, `blend-mpb`는 렌더러 전체 및 슬롯별 프로퍼티 블록 해시, `blend-globals`는 종류별 정적 기본 재질과 공유 목록이다. `blend-material-rank`는 일반 재질 행의 상대 순위로 연결한다. `material-unused`의 행 순서와 `lowerStrict`는 비활성·비공유 전용 재질까지 포함한 상대 순서를 복원할 수 있게 한다. MPB는 셰이더에 선언된 프로퍼티와 블렌드 오버레이·스텐실 키를 검사한다. Unity API로 열거할 수 없는 임의의 블록 키는 범위 밖이다.
- `decoload compare`로 모든 행이 같아야 한다. `compareblend`의 생략 규칙은 W5 합격 판정에 쓰지 않는다. 새 덤프 형식은 `decoload-v3`를 사용하므로 비교할 양쪽 파일은 같은 W5 DLL에서 새로 얻는다.
- `blendbench`의 콜백 수에는 실제로 Unity가 부른 얇은 래퍼도 포함된다. `extension_calls_sample`과 `properties_calls_sample`이 얼마나 줄었는지, `BUDGET`에서 슬라이스 전체 추정 시간이 얼마나 남는지 확인한다. 개별 Unity 재질 생성과 원래 OnDisable 비용은 남는다. `replay_non_none`의 비용은 열기 총시간에 포함되며 복제 콜백 수치에서 읽을 수 없다. 켬/끔 순절감은 계측을 끈 ABBA에서 판정한다.

## Claude 실기 절차

다음은 실기 담당자가 별도로 실행할 절차다. `loadprof.py`는 DLL 교체와 게임 실행을 수행한다. 측정마다 새 `OUT`을 지정한다. 덤프 TSV는 설치 위치에 남으므로 덮어쓰기 전에 양쪽 파일을 해당 실험 폴더에 보관한다. `LOADW_BLEND_USE`, `BLEND_BENCH`, `DECOLOAD_*`는 `OUT`의 전체 `Player.log`에서 확인한다. 양성 대조에서는 Quartz 외부 최적화 패치가 빠졌는지 로그로 확인한다.

```text
DLL=E:/StutterFixWork/wt-loadW/bin/PlayerAuto/StutterFix.dll
PROBE=0
MAPS_=arche hello dd
ARMS=off,on
ARMJSON={"off":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWBlendLazy":false,"LoadWSetupFast":false,"FastBlend":false,"DecoLoadBlend":false,"GpuDeco":0,"DecoBatch":true,"DecoLoadPipeline":true},"on":{"ImageMaxSide":2048,"ImageFitResolution":false,"LoadWBlendLazy":false,"LoadWSetupFast":false,"FastBlend":false,"DecoLoadBlend":false,"GpuDeco":0,"DecoBatch":true,"DecoLoadPipeline":true}}
ARMPRE={"off":"wait 0","on":"set LoadWBlendLazy true"}
```

1. **상태 A/A와 A/B.** `ROUNDS=1`에서 아래 `STEPS`를 쓴다. `off` 팔로 덤프 안정성을 먼저 확인한 뒤 `on` 팔이 엄격 일치하는지 본다. `game`을 `open`으로 모두 바꿔 편집기에서도 반복한다. 이어 두 팔의 `DecoBatch`와 `DecoLoadPipeline`을 함께 `false`로 바꿔 동기를 확인한다. 설정은 초기 블렌드가 `None`인 Arche와 비-None이 섞인 HELLO·dd 모두에서 검증한다. 액션에 `blendMode`가 실제 존재하는 맵을 확보하면 목록에 추가해 차단과 엄격 일치를 확인한다.

   ```text
   STEPS=timeout 900|wait 12|game {MAP}|decoload dump w5-a|game {MAP}|decoload check|{PRE}|decoload dump w5-b|game {MAP}|decoload check|blendbench status|decoload compare w5-a w5-b|quit
   ```

2. **첫 열기와 다시 하기.** 새 게임 첫 로드 전에 `ARMPRE`에서 각 팔에 다른 `decoload dump w5-cold-off` 또는 `decoload dump w5-cold-on`을 무장하고 `STEPS=timeout 900|wait 12|{PRE}|game {MAP}|decoload check|blendbench status|quit`로 얻는다. `on` 팔의 무장 앞에 `set LoadWBlendLazy true|`를 넣는다. 맵을 하나씩 실행하여 별도 자동 시험에서 `decoload compare w5-cold-off w5-cold-on`으로 대조한다. 같은 맵의 W5 A/A도 동일 절차로 얻어 최초 재질 순위의 변동을 확인한다. 재설정은 상태 절차의 `decoload check` 다음 양쪽에 각각 `decoload reset w5-reset-a`와 `decoload reset w5-reset-b`를 넣고 리셋 덤프끼리도 대조한다. 실제 `press|wait 8|retry|wait 3|blendbench status`를 따로 실행해 같은 장식을 다시 만들지 않는 판에서 `used`가 증가하지 않는지 확인한다.

3. **시간 ABBA.** `ROUNDS=4`, `ARMS=off,on`을 사용한다. `loadprof.py`는 홀수 번째 라운드의 팔 순서를 뒤집는다. `DECOLOAD_TIME ms`, `wait_ms`, 배치 수, 전체 맵 열기 시간과 사용 카운터를 비교한다. 별도 `OUT`에서 `{PRE}` 뒤에 `blendbench 31` 또는 `blendbench 127`을 넣고 `blendbench report`를 `decoload check` 뒤에 넣어 전체 콜백과 연산 표본을 확인한다. `ok=True`여야 한다. 계측 없는 시간과 표본 시간은 같은 표에 합산하지 않는다.

   ```text
   STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|{PRE}|decoload time w5-warm|game {MAP}|decoload check|blendbench status|quit
   ```

4. **픽셀.** `ROUNDS=1`에서 같은 장면의 반복 캡처부터 차이 0을 확인한다. 켬/끔 픽셀도 `framecmp assertpixels`에서 차이 0이어야 한다. 곡 중에는 같은 타일·곡 시각·카메라의 장면을 추가로 고정해 비교한다.

   ```text
   STEPS=timeout 900|auto off|game {MAP}|game {MAP}|pause|framecmp filters on|framecmp ui exclude|framecmp mask none|framecmp grab a|framecmp grab a2|framecmp assertzero a a2|resume|{PRE}|game {MAP}|blendbench status|pause|framecmp grab b|framecmp grab b2|framecmp assertzero b b2|framecmp assertpixels a b|framecmp save a|framecmp save b|resume|quit
   ```

5. **곡 중 활성화.** 우선 `blendbench toggle lastnone Multiply`로 직접 setter를 호출한다. 두 팔에서 로그의 동일 장식 번호를 확인한다. 켬 팔의 `last_used`와 다르면 그 번호를 두 팔에 명시해 실제 보류 대상의 전환을 확인한다. 픽셀 대조에서는 화면에 들어오는 장식 번호와 곡 시각을 맞춘다. 토글 뒤 한 프레임 이상 지나 같은 시점에서 `decoload now`와 `framecmp`를 찍고, `blendbench toggle <번호> None`으로 복구한다. 아래 절차는 호출 증거를 얻는 예다. `non_none_from_disabled` 증가와 원래 extension 유효성을 확인한다. 실제 액션으로 전환하는 맵을 확보하면 `toggle` 없이 그 시점까지 재생해 `watch` 호출자와 차단을 확인한다.

   ```text
   STEPS=timeout 900|wait 12|auto on|{PRE}|game {MAP}|blendbench status|blendbench watch|press|wait 3|blendbench toggle lastnone Multiply|wait 0.2|blendbench watchreport|retry|quit
   ```

## 정적 검증

`E:/StutterFixWork/decompiled-20261124/Assembly-CSharp.dll`과 빌드가 참조한 게임 DLL의 SHA-256은 모두 `4D4C6BE5661097A114456F8D35921274018E478AA8B267133BC258BE3C0C69A4`였다. 디컴파일 자료는 외부 경로에서 읽었다. `ILScan`에서 `Awake`와 `OnEnable`의 `InitializeComponentExtension` 호출 및 `OnDisable`의 extension 호출을 확인했다. 정적 검증은 Unity에 설치하거나 실행하지 않고 수행했다.

| 항목 | 결과 |
| --- | --- |
| `dotnet build StutterFix.csproj --no-restore -p:Edition=Player` | 성공, 오류 0, 경고 93. `bin/Player/StutterFix.dll` |
| `dotnet build StutterFix.csproj --no-restore -p:Edition=Player -p:AutoTestBuild=1` | 성공, 오류 0, 경고 74. `bin/PlayerAuto/StutterFix.dll` |
| 기존 `tools/LoadCheck` | Player 이름 기반 필드 참조 274건, PlayerAuto 343건에서 불일치 0. 동적 참조는 각각 9건과 10건이다. |
| 임시 .NET 정적 검사 | Awake와 OnEnable 본체가 `ldarg.0`, `call InitializeComponentExtension`, `ret`임을 확인했다. 기본 MPB getter의 `null`, setter와 `OnEffectMaterialCreated`의 빈 본체, 기본 재질 필드의 형식·정적 선언도 확인했다. 합성 행에서 `decoload`의 엄격 비교기가 동일 입력을 통과시키고 블렌드 행과 비공유 재질 행의 변경을 각각 거부했다. |

실제 맵의 상태 차이 0, 생성된 재질의 상대 ID 순서, 블렌드 전환 픽셀, 콜백 및 전체 열기 시간은 실기 미검증이다.
