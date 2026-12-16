# Load Y 타일 생성·효과 적용 결과

`E:/StutterFixWork/wt-loadY`의 `claude/load-y`, 작업 시작 HEAD `a8cb086`에서 작업했다. PlayerAuto에 구간 계측과 타일·효과 상태 대조를 추가했다. 새 실험 설정 `LoadYLazyEffectSlots`의 기본값은 꺼짐이다. 이번 작업에서 게임 실행·설치·커밋은 하지 않았다.

## 기존 계측으로 정한 범위

| 기존 기록 | Arche | HELLO | DD |
| --- | ---: | ---: | ---: |
| 인수인계의 첫 `MakeLevel` | 700ms | 1,943ms | — |
| 인수인계의 첫 `ApplyEventsToFloors` | 991ms | 971ms | — |
| `aef-prof`의 실제 `AddComponent` 호출 전체 | 563.42ms / 110,047회 | — | 967.44ms / 207,862회 |
| 같은 호출 안의 계측된 `Awake` | 47.09ms | — | 90.22ms |
| `aef-prof`의 효과 `Decode` 전체 | 83.83ms | — | 191.44ms |
| `aef-hot`의 타일 `SetTrackStyle` 전체 | 10ms | — | — |
| 인수인계의 `CalculateFloorEntryTimes` | — | 9ms | — |

`aef-prof`와 `aef-hot`은 `E:/StutterFixWork/night-results`에 있는 서로 다른 실험이다. `AddComponent` 시간은 해당 구간에서 줄일 수 있는 비용을 가늠하는 기준이다. `Awake`는 그 안에 들어 있고, 두 값을 더하면 중복된다. HELLO·Lost의 세부 비용과 `LoadGcHold` 적용 뒤의 각 구간은 새 계측으로 확인해야 한다.

| 구간 | 후보와 결정 |
| --- | --- |
| 타일 오브젝트 복제 | 원본 `scrFloor.Awake`는 복제 시점의 변환을 읽고, topGlow를 복제하고, `conductor.onBeats`에 타일을 등록한다. 다음 타일로 넘어갈 때마다 `listFloors`, `nextfloor`, 좌표가 갱신된다. `InstantiateAsync`로 한 번에 미리 만든 뒤 순서대로 연결하는 방법은 이 중간 상태와 콜백 순서를 보존한다는 근거가 없어 보류했다. 비활성 복제 뒤 켜기 역시 Awake와 부모 연결의 상대 순서를 바꾼다. |
| 경로·스타일·메시 | 좌표 벡터만 비트가 같은 각도와 반지름으로 캐시할 수 있다. 누적 좌표 덧셈 순서와 999 midspin 처리는 그대로 유지해야 한다. `FloorMesh`는 이미 문자열 키로 메시를 공유한다. 키 문자열 생성 비용만 잰 뒤 원본 키를 비트 입력으로 메모하는 후보를 판단한다. Arche 스타일 10ms와 HELLO 진입 시각 9ms는 각각 0.2초보다 작아 구현을 생략했다. |
| 실제 효과 컴포넌트 추가 | 현재 설정에서 `SplitFloorEffects`가 이미 과밀한 타일을 분산한다. 효과를 미리 붙인 프리팹을 복제하면 원래 `AddComponent`의 Awake 시점에 보이는 타일, 효과 순서, 체크포인트와 등록 상태가 달라질 수 있다. 콜백과 효과의 물리적 배치를 보존하는 추가 절감 경로는 확인하지 못했다. 기존 분산을 둔 상태로 재사용 관리 비용을 줄이는 좁은 후보를 구현했다. |
| 이벤트 디코드·분기·조회 | `ApplyEvent`의 이벤트 형식 선택은 이미 컴파일된 `switch`다. Arche·DD의 기존 Decode 전체 비용이 0.2초 아래여서 같은 맵의 문자열 키나 분기 표를 추가로 바꾸지 않았다. `TypeCache`는 고급 필터의 이름→형식 조회를 이미 캐시한다. `GetFields`와 이벤트 사전 조회는 실측에서 별도로 확인한다. |

## 기본 끔 후보

`LoadYLazyEffectSlots=true`는 재사용이 켜진 커스텀 맵의 효과 적용에서 타일별 재사용 사전 두 개를 늦게 만든다. 종류별 목록 사전은 처음 보관할 때, 종류별 소비 위치 사전은 처음 실제로 재사용할 때 만든다. 효과 재사용·신규 추가·Awake·Decode·효과 순서·분산 오브젝트 등록은 기존 코드 순서대로 실행된다. 기존 사전 조회 횟수와 빈 사전에 대한 할당을 줄이는 실험이며, 네이티브 추가 563–967ms가 후보의 예상 절감량을 뜻하지 않는다. 후보가 건드리는 구간의 독립적인 0.2초 상한은 실기에서 확인해야 한다.

`LOADY_USE`의 `used`는 지연 초기화 슬롯 수다. `saved_pool_dicts`와 `saved_cursor_dicts`는 해당 패스가 끝날 때까지 만들지 않은 각 사전 수다. 켬 팔은 `enabled=True used>0 block=- ok=True`여야 한다. `slots`, `fresh`, `reused`도 양쪽에서 비교한다.

가드는 정적 `ApplyEventsToFloors`, `ApplyEvent`, 내부 코어 이벤트 함수, `ResetFloor`의 **외부 transpiler**만 확인한다. 이 함수들의 외부 prefix·postfix·finalizer는 타일·효과를 읽어도 기존의 Unity 호출, 공개 필드 및 효과 등록 순서를 그대로 관찰하므로 허용한다. Quartz의 해당 종류 패치만으로 차단하지 않는다. 바뀌는 중간 상태는 StutterFix 전용 슬롯의 빈 사전 초기화 여부다. 이 내부 필드를 직접 리플렉션으로 읽는 호환성은 확인 범위 밖이다. 차단 시 `block=transpiler:<함수>:<소유자>`가 남고 `used=0`이다. 안전 모드, 비커스텀 또는 효과 재사용이 꺼진 경우의 사유도 기록한다.

## Claude 실기 절차

아래 PowerShell은 실기 담당자가 사용한다. `loadprof.py`는 게임 설치 위치의 DLL을 교체하고 게임을 실행하며, 종료 시 스크립트에 지정된 복원본을 적용한다. 같은 모드 조합·그래픽 설정·캐시 조건을 사용하고 각 실험에 새 `OUT`을 지정한다. 전체 `Player.log`에 있는 `LOADY_*`를 읽는다. `summary.txt`의 필터에는 모든 진단 행이 들어가지 않는다.

### 1. 먼저 비용 상한 확인

```powershell
$env:DLL = 'E:/StutterFixWork/wt-loadY/bin/PlayerAuto/StutterFix.dll'
$env:MAPS_ = 'hello arche lost dd'
$env:ARMS = 'base'
$env:ARMJSON = '{"base":{"LoadGcHold":true,"LoadYLazyEffectSlots":false}}'
$env:ARMPRE = '{}'
$env:ROUNDS = '2'
$env:PROBE = '0'
$env:OUT = 'E:/StutterFixWork/night-results/loady-cost-31'
$env:STEPS = 'timeout 900|wait 12|loadprof sample 31|game {MAP}|loadprof report|loadprof off|quit'
py -3 E:/StutterFixWork/loadprof.py
```

별도 `OUT`에서 `sample 127`과 `count`로 각각 반복한다. 맵별 첫 열기는 각 독립 실행의 첫 `game`이다. 편집기 비교는 `game`을 `open`으로 바꾼다. `fxsplit profile on`과 새 계측은 서로 다른 시험에서 사용한다.

- `LOADY_PASS`의 `MAKE`, `AEF`, 첫 비어 있지 않은 `MESH`, `PREP_VFX`를 본다. `gc0`은 횟수다. `LOADY_PROFILE failed_hooks`와 `LOADY_HOOK`을 확인하고, 복제가 있는 맵에서 `floor_clone`이나 새 효과가 있는 맵에서 `effect_add`가 없으면 해당 계측 결과를 사용하지 않는다.
- `MAKE`의 `path_and_clone`, `floor_clone`, `floor_awake`, `path_vector`, `floor_reset`, `floor_angle`, `floor_visual`을 확인한다. `AEF`에서는 `core_events`, `event_bucket_add`, `event.<형식>`, `event_lookup`, `event_disabled_lookup`, `effect_add`, `effect_slot`, `effect_awake`, `effect_decode`, `effect_start_time`, `floor_style`, `floor_entry_times`, `mesh_warm`을 본다. `MESH`는 메시 선택·생성, `PREP_VFX`는 고급 필터의 형식 조회와 필드 열거를 확인하는 데 쓴다. 직접 후킹한 조회와 호출 지점 래퍼가 계측 범위이며 Dictionary 내부의 모든 호출을 포괄하지 않는다.
- 각 행의 `calls`는 같은 항목이 중첩될 때 가장 바깥 호출을 센다. `est_ms`는 `sampled_ms × calls / samples`이고 포함 시간이다. 복제 안의 Awake, 종류별 이벤트 안의 Add·Decode, 메시 갱신 안의 생성은 더하지 않는다. 낮은 호출 수나 긴 꼬리가 있는 항목은 표본 수를 늘리거나 한 맵만 `sample 1`로 재측정한다. `sample 1`의 후킹 비용도 포함되므로 `count` 실행과 무계측 기록을 함께 확인한다.
- 같은 입력의 큰 맵에서 해당 구간 전체가 일관되게 0.2초 미만이면 수치만 남긴다. 새 사전 후보는 `effect_slot`과 `reuse_finalize`를 우선 확인하고, 후보 PASS 로그와 시간을 함께 본다. 둘의 포함 범위 밖에 있는 종류 조회 비용까지 정량화해야 하면 아래 A/B의 실제 절감으로 판단한다.

### 2. 상태 A/A와 A/B

`floorload dump <이름>`은 다음 커스텀 맵의 MakeLevel 직후와 같은 목록의 전체 AEF 직후를 예약한다. `floorload now <이름>`은 현재 타일을 읽는다. `LOADY_DUMP`에서 기대한 단계가 나왔는지 확인한다. 파일은 `Mods/StutterFix/floorload-<이름>-<단계>.tsv`에 남는다. 다른 실험에 같은 이름을 쓸 때는 먼저 이전 덤프를 보관한다.

```powershell
$env:ROUNDS = '1'
$env:OUT = 'E:/StutterFixWork/night-results/loady-state'
$env:STEPS = 'timeout 900|wait 12|floorload dump a|game {MAP}|floorload status|floorload dump a2|game {MAP}|floorload status|floorload compare a a2 make|floorload compare a a2 aef|set LoadYLazyEffectSlots true|floorload dump b|game {MAP}|floorload status|floorload compare a2 b make|floorload compare a2 b aef|floorload off|quit'
py -3 E:/StutterFixWork/loadprof.py
```

맵마다 A/A와 A/B 모두 `LOADY_COMPARE differences=0`인지 본다. 각 덤프는 타일 순서, 변환, 경로·타이밍 필드, 해당 목록의 자유 이동 타일, 렌더러·공유 재질 슬롯, 주요 셰이더 값과 프로퍼티 블록, 읽을 수 있는 메시와 충돌 경로, 논리 효과 순서와 필드 해시를 담는다. `plusEffects` 및 판정·체크포인트 목록에는 효과의 타일·순번 참조를 기록한다. Steam/Unity가 새로 붙인 인스턴스 ID는 사용하지 않는다. 일부 자산은 이름·크기, 씬 객체는 계층 경로로 기록한다. 런타임 포인터, 깊이 8을 넘는 관리 객체, 읽을 수 없는 메시, 열거 대상 밖의 셰이더 값에는 대조 한계가 있다. `depth_limited`와 `unreadable_meshes`를 확인한다. Shader `_UV2Offset`처럼 게임이 무작위로 만든 값 때문에 A/A가 먼저 실패하면 어떤 타일과 단계가 흔들렸는지 보고한다.

같은 절차를 편집기 `open`과 이미 쓰던 타일의 다시 만들기에 반복한다. 새 프로세스 첫 열기를 대조할 때는 `MAPS_`를 한 맵으로 두고 켬·끔 팔 각각에서 고유한 이름으로 덤프를 예약한다. 예를 들어 `ARMS=off,on`, `ARMPRE={"off":"floorload dump cold-a","on":"floorload dump cold-b"}`와 `STEPS=timeout 900|wait 12|{PRE}|game {MAP}|floorload status|quit`를 쓴다. 팔 설정은 아래 시간 시험과 같다. 같은 DLL에서 켬·끔과 끔·끔 덤프를 얻고 이후 자동 시험에서 `floorload compare cold-a cold-b make`와 `floorload compare cold-a cold-b aef`를 실행한다. 다음 맵도 실행하기 전에 결과 파일을 옮긴다. Quartz를 켠 조합에서 `used>0`인지 확인하고, 외부 transpiler가 실제 있는 조합의 음성 대조는 해당 소유자가 기록된 `used=0`으로 판정한다.

### 3. 계측 없이 시간 ABBA

```powershell
$env:MAPS_ = 'hello arche lost dd'
$env:PROBE = '1'
$env:ROUNDS = '4'
$env:ARMS = 'off,on'
$env:ARMPRE = '{}'
$env:ARMJSON = '{"off":{"LoadGcHold":true,"LoadYLazyEffectSlots":false},"on":{"LoadGcHold":true,"LoadYLazyEffectSlots":true}}'
$env:OUT = 'E:/StutterFixWork/night-results/loady-time'
$env:STEPS = 'timeout 900|wait 12|game {MAP}|quit'
py -3 E:/StutterFixWork/loadprof.py
```

팔마다 새 프로세스를 사용한다. `loadprof.py`가 홀수 라운드의 팔 순서를 뒤집는다. `startprobe-cold`의 바깥/안쪽 AEF를 중복 합산하지 말고 안쪽 네 인수 패스를 비교한다. 맵 열기 시간, 세대 0 GC 횟수와 `LOADY_USE`를 같이 기록한다. `game` 자동 시험 로그에는 열림 판정 뒤 고정 대기가 있으므로 그 대기를 절감으로 계산하지 않는다. 타일 덤프와 세부 후킹을 켠 실행은 시간 표에서 제외한다.

### 4. 픽셀

```powershell
$env:PROBE = '0'
$env:ROUNDS = '1'
$env:ARMS = 'base'
$env:ARMJSON = '{"base":{"LoadGcHold":true,"LoadYLazyEffectSlots":false}}'
$env:OUT = 'E:/StutterFixWork/night-results/loady-pixel'
$env:STEPS = 'timeout 900|wait 12|auto off|game {MAP}|pause|framecmp filters on|framecmp ui exclude|framecmp mask none|framecmp grab a|framecmp grab a2|framecmp assertzero a a2|resume|set LoadYLazyEffectSlots true|game {MAP}|pause|framecmp grab b|framecmp grab b2|framecmp assertzero b b2|framecmp assertpixels a b|framecmp save a|framecmp save b|resume|quit'
py -3 E:/StutterFixWork/loadprof.py
```

동일 상태 반복 캡처와 후보 캡처에서 모두 픽셀 차이 0을 요구한다. `framecmp assertpixels`는 이 작업 트리에서 `maxRGBA <= 3`보다 엄격한 0 기준이다. 시작 화면 외에도 같은 곡 시각과 카메라를 고정해 타일·효과가 보이는 지점에서 비교한다. 같은 팔을 다시 열어도 픽셀이 달라지면 교차 팔 차이를 후보 탓으로 확정하지 않고 A/A 잡음과 상태 덤프를 증거로 남긴다.

## 정적 검증

| 항목 | 결과 |
| --- | --- |
| `dotnet build StutterFix.csproj -c Release --no-restore -p:Edition=Player` | 오류 0, 경고 93. `bin/Player/StutterFix.dll` |
| `dotnet build StutterFix.csproj -c Release --no-restore -p:Edition=Player -p:AutoTestBuild=1` | 오류 0, 경고 74. `bin/PlayerAuto/StutterFix.dll` |
| 기존 `LoadCheck` | Player 274곳, PlayerAuto 343곳에서 필드 참조 불일치 0. 동적 이름은 각각 9곳·10곳이다. |
| 참조 DLL 및 원본 IL | 외부 디컴파일 DLL과 빌드 참조 `Assembly-CSharp.dll`의 SHA-256이 `4D4C6BE5661097A114456F8D35921274018E478AA8B267133BC258BE3C0C69A4`로 일치했다. `ILScan`에서 타일 복제의 제네릭 `Instantiate`, 코어 이벤트 및 `AddComponent`, 필터의 `GetType` 및 `GetFields` 호출을 확인했다. 디컴파일 자료는 외부 경로에서 읽었다. |
| 임시 .NET 검사 | 슬롯의 기본 경로는 빈 사전 두 개를 만들고 후보는 이를 미룬다. 후보에서도 효과 순서 목록은 즉시 생성된다. 합성 덤프 행의 첫 차이 위치를 확인했고 정적 AEF 후크가 네 인수 오버로드를 고르는 것을 확인했다. |

실제 게임의 후크 사용량, 후보 절감, 타일·효과 덤프 일치 및 픽셀 일치는 실기 검증이 남아 있다.
