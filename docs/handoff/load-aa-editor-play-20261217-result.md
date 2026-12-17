# Load AA 에디터 첫 재생 결과

작업 트리 `E:/StutterFixWork/wt-loadAA`, 브랜치 `claude/load-aa`, 시작 HEAD `23bf40b`다. 장식 후보 `LoadAAPlayDecorations`는 기본값이 `false`다. Player와 PlayerAuto를 빌드했다. 게임 실행·설치·커밋은 하지 않았다. 후보의 실기 사용량, 순절감과 화면 일치는 아래 절차에서 확인해야 한다.

## 기존 실측과 구현 범위

| 첫 Play 구간 | Arche | HELLO | 이번 작업 |
| --- | ---: | ---: | --- |
| 버튼 → 곡 시작 | 2,810ms | 1,610ms | Claude 인수인계의 `startprobe-cold` 표본 |
| `ResetDecorations` | 1,034ms | 108ms | Arche의 장식 재설정 후보 구현. HELLO의 108ms는 기록만 남김 |
| `RemakePath` | 123ms | 460ms (`MakeLevel` 451ms) | Arche의 123ms는 기록만 남김. HELLO의 타일 재사용 경로 검토 |
| `ApplyEventsToFloors` | 1,016ms | 578ms | 미리 생성·재사용 검토와 세부 계측 추가 |
| `PrepVfx` | 386ms | 315ms | 준비 결과 재사용 검토와 세부 계측 추가 |

각 함수 시간은 해당 호출 전체를 없앨 때의 상한이다. 절감량에는 `LOADAA_OPEN`의 기준 수집 비용과 `LOADAA_PLAY_DECO`의 지문 검사 비용도 반영한다. `scnGame.Play`와 내부 `FinishCustomLevelLoading`, 인스턴스 AEF와 정적 AEF, 두 `PrepVfx` 호출 시간은 포함 관계다. 같은 행이나 단계를 중복 합산하지 않는다. [Claude 인수인계](load-aa-editor-play-20261217.md)

`night-results/loady-cost-31`의 게임 화면 첫 열기 표본에서 경로 벡터 계산 추정치는 Arche 1.48ms, HELLO 5.43ms였다. `PrepFloor`는 각각 15.41ms와 137.14ms, `PrepVfx`의 효과 추가는 6.55ms와 95.35ms였다. 이 항목들은 별도 최적화 없이 수치만 남겼다. `night-results/aef-prof`의 Arche 효과 추가는 110,047회에 563.42ms였고, 그 안의 `Awake`는 47.09ms였다. 같은 실행의 `Decode`는 83.83ms였다. 이 보조 수치는 첫 Play 측정값과 분리해서 해석한다.

## 장식 후보

- 파일 열기에서 안쪽 `scnGame.UpdateDecorationObjects(true)`가 정상 생성과 기존 `LoadFix` 지문 기록을 마치면, 바깥 `scnEditor.UpdateDecorationObjects`의 finalizer에서 `ExitFix` 기준을 수집한다. `isLoading` 범위의 정상 열기만 기준을 만들 수 있다.
- 첫 `scnEditor.Play` 중 `FinishCustomLevelLoading`이 직접 부르는 `ResetDecorations`에서만 그 기준을 소비한다. 같은 함수의 다른 호출인 `ReloadAssets`와 `ResetScene`은 기존 흐름을 따른다. 나가기와 재시작의 기준은 기존대로 원래 재설정 직후에 수집한다. 맵 재로드, 메뉴 복귀와 모드 해제에서 열기 기준을 해제한다.
- 이벤트 수정·붙여넣기·삭제 때의 `SaveState(dataHasChanged=true)`, Undo/Redo와 장식 패널의 개별 갱신·재생성은 열기 기준을 무효화한다. 선택만 하는 `SaveState(dataHasChanged=false)`는 허용한다. 편집 훅을 우회한 값이나 순서 변경은 Play 시점의 장식 이벤트 지문으로 다시 확인한다. 편집을 확인한 경우 맵 전체가 기존 경로로 돌아가도록 보수적으로 결정했다. 참조가 바뀌거나 `Setup`·깊이·히트박스 변경이 표시된 개별 장식도 원본 `Setup`으로 돌아간다.
- 빠른 경로는 기존 `ExitFix` 절차를 쓴다. 장식·이벤트·타일·스프라이트 참조와 장식 상태를 확인하고, 이미지 조회, 타일 기준의 위치 재계산, 태그 순서, 샘플링, 캐시 알림, 색·보임·충돌 상자 갱신을 다시 수행한다. 블렌드·마스크·히트박스·타일 고정·행성 추적·추가 컴포넌트의 원본 `Setup`을 보존한다. 기존 기본 설정인 `PreDecodeMoveDeco`, `ExitFix`, `FfxReuse`, `LoadGcHold`는 그대로 사용한다.

### 패치 호환성과 사용 판정

| 범위 | 판단 |
| --- | --- |
| `FinishCustomLevelLoading`, `ResetDecorations`, 에디터·게임의 장식 생성 진입점과 생략되는 setter | 외부 transpiler는 원본의 호출 지점이나 내부 순서를 바꿀 수 있으므로 소유자와 메서드를 기록하고 후보를 사용하지 않는다. |
| `ResetDecorations`의 prefix·postfix·finalizer | 메서드의 원본 본문 안에서 빠른 경로로 분기한다. 바깥 Harmony 훅과 `__runOriginal`의 의미를 유지한다. 훅은 원래 호출 경계에서 이전 상태 또는 완료 상태를 볼 수 있다. |
| Quartz 이미지 프리로드·생성 완료와 `SetPlacementType` | 프리로드 prefix와 생성 완료 훅은 원래 열기에서 돈다. `SetPlacementType` 호출도 유지하므로 해당 위치 무효화 훅이 계속 돈다. 생략되는 `Setup`의 Quartz `SetupInvalidatePatch`는 `Invalidate(scrDecoration)`을 직접 호출한다. |
| `FastBlend`, `GpuDeco` | 설정이 켜졌다는 이유로 차단하지 않는다. 후보의 블렌드 없는 장식은 효과가 꺼져 있고 원래 셰이더·재질을 쓰는 경우만 포함한다. `FastBlend`의 활성 효과와 GPU 장식의 첫 `Setup` 수집 및 `PrepVfx` 준비는 원래 시점에 실행된다. 제품 GPU 경로는 기존 `ExitFix`에서도 살아 있는 장식의 첫 수집을 유지한다. |
| 생략되는 `Setup`·setter의 다른 외부 콜백 | `SetDepth` 같은 호출을 생략할 때 외부 훅도 빠진다. 빠른 경로에서 같은 시점에 필요한 상태나 부작용을 재현할 근거가 없는 콜백은 `bypassed_callback`으로 기록하고 원래대로 처리한다. |

`LOADAA_OPEN captured=True`와 `LOADAA_PLAY_DECO used>0 block=-`를 모두 확인한다. `loadaaplay used`는 실제 사용이 없으면 시험을 실패시킨다. 편집 음성 대조에서는 `used=0`이며 `loadaaplay fallback`이 편집 사유를 확인한다. `loadaaplay status`의 `finish_site`와 `reset_body`가 둘 다 `True`여야 한다. 같은 열기의 `stop → play`에서 첫 Play 카운터가 증가하면 기준 수명 오류다. `open_baseline_lost`, `reset_body_not_run`, `transpiler:<함수>:<소유자>`는 사용 승인 증거로 쓰지 않는다.

## 타일 경로·효과 준비 판정

| 항목 | 디컴파일 및 IL에서 확인한 차이와 결정 |
| --- | --- |
| `RemakePath` | 열기는 `RemakePath(true, true)`로 효과까지 적용한다. Play는 `RemakePath(false, true)`로 효과가 적용된 편집 타일을 `ResetFloor`에서 초기화한다. `ResetFloor`는 변환과 재질을 돌리고 효과를 제거하며, 경로 구성은 `onBeats`와 타일 연결을 갱신한다. 재생 시작 타일의 방향·속도는 AEF 전에 `scnGame.Play`가 읽는다. 같은 각도 배열이어도 이 지점의 상태가 다르므로 전체 건너뛰기·타일 재사용은 도입하지 않았다. 순수 경로 벡터 계산은 기존 표본에서 6ms 미만이었다. |
| `ApplyEventsToFloors` | 열기의 AEF는 `ReloadAssets(force:true, reloadDecorations:false)`와 새 장식의 `UpdateDecorationObjects`보다 앞선다. Play의 AEF는 새 장식의 히트박스 이벤트 연결을 비우고 다시 붙이며, 현재 피치·배속과 타일 진입 시각으로 효과를 초기화한다. 편집 프레임에 AEF를 한 번 더 부르는 방법은 편집 중에 보이는 타일·태그·효과와 콜백 순서를 바꾼다. 분리된 호스트는 `ResetFloor`에서 제거되고, 기존 `FfxReuse`가 보존할 수 있는 일반 효과는 이미 재사용 대상이다. 별도 호스트에서 미리 생성할 경우 `Awake`의 타일·카메라·컨트롤러 참조와 등록 순서를 보존해야 한다. 새 사전 생성이나 AEF 건너뛰기는 도입하지 않았다. |
| `PrepVfx` | 매번 타일 준비, 현재 변환의 시작 위치 기록, 배경 효과 추가, 조건·입력 효과 등록, 스크럽 또는 체크포인트 처리, 최종 슬롯 정렬을 한다. `ScrubToTime`이 예약 목록을 직접 바꾸고 효과는 AEF에서 다시 만들어질 수 있다. 이전 예약 목록이나 효과 참조를 재사용할 근거가 없다. 이벤트 분류와 최종 정렬은 별도로 측정할 수 있게 했으며, 분류·정렬의 독립 비용은 아직 확인하지 못했다. 기존에 켜진 `LoadROffload`·`LoadXOffloadPrepFast`는 유지했다. |

## Claude 실기 절차

아래 절차는 **Claude 실기 담당자용**이다. `loadprof.py`는 설치 DLL을 교체하고 게임을 실행한 뒤 정해진 복원본을 복사한다. 담당자는 실행 전 설치본 해시와 복원 파일이 일치하는지 확인하고, 실행 뒤 `RESTORED`와 실제 해시를 대조한다. 같은 그래픽 옵션·모드 조합·이미지 캐시 조건을 쓰고 각 실행에 고유한 `OUT`을 준다. 상세 행은 `summary.txt` 대신 각 실험의 `Player.log`에서 읽는다.

### 1. 상한 계측과 첫 Play 시간 ABBA

```powershell
$env:DLL = 'E:/StutterFixWork/wt-loadAA/bin/PlayerAuto/StutterFix.dll'
$env:MAPS_ = 'arche hello dd'
$env:ROUNDS = '4'
$env:PROBE = '1'
$env:ARMS = 'off,on'
$env:ARMJSON = '{"off":{"LoadAAPlayDecorations":false},"on":{"LoadAAPlayDecorations":true}}'
$env:ARMPRE = '{"off":"loadaaplay status","on":"loadaaplay status"}'
$env:OUT = 'E:/StutterFixWork/night-results/loadaa-time'
$env:STEPS = 'timeout 900|wait 12|auto on|{PRE}|open {MAP}|play|waitsongpos 1|stop|play|waitsongpos 1|stop|loadaaplay status|quit'
py -3 E:/StutterFixWork/loadprof.py
```

먼저 두 팔의 첫 `scnEditor.Play`와 내부 4개 구간, `[재시작 시간] Play → 곡 시작`을 확인한다. 첫 `open` 소요, `LOADAA_OPEN`, 첫 Play의 사용량과 Play 최장 프레임을 함께 적는다. 둘째 Play·stop은 기존 경로의 회귀 대조다. `open` 자동 시험의 고정 대기 2초는 맵 열기 실시간에서 제외한다. 새 프로세스의 ABBA에서 첫 Play가 줄고, 열린 뒤 준비에 옮겨 간 비용을 합해도 이득이 남는지 확인한다.

세부 상한은 별도 실행에서 `ARMS=off`, `ROUNDS=1`, `PROBE=0`을 쓰고, `ARMPRE={"off":"loadprof sample 31"}`, `STEPS=timeout 900|wait 12|auto on|open {MAP}|{PRE}|play|waitsongpos 1|stop|play|waitsongpos 1|stop|loadprof report|loadprof off|quit`로 바꾼다. `LOADY_PASS editor_play=True` 행만 모아 `MAKE`의 `floor_reset`·`path_vector`, `AEF`의 `effect_decode`·`effect_slot`, `PREP_VFX`의 `change_track_prep`·`vfx_reset`·`vfx_scrub`·`vfx_materialize_sort`를 각각 본다. `vfx_materialize_sort`에는 LINQ 열거와 실제 정렬이 함께 들어간다. 호출이 1회인 항목의 표본이 없으면 한 맵에서 `sample 1`로 확인한다. 계측 경비를 구분하려면 `count`와 계측을 끈 실행도 함께 본다.

효과 추가는 위의 `loadprof` 대신 `ARMPRE={"off":"fxsplit profile on"}`을 쓰고, 마지막 두 `loadprof` 명령을 `fxsplit profile off`로 바꾼 별도 실행에서 잰다. 첫 Play와 둘째 Play의 새로 붙인 수, 재사용 수, `add_ms`·`awake_ms`·`decode_ms`를 기록한다. 네이티브 효과 추가 계측의 `awake_ms`는 `add_ms`에 포함된다. 측정된 구간 전체가 150ms 미만인 항목은 수치만 남긴다.

### 2. 장식·타일·효과 상태 A/A와 A/B

```powershell
$env:MAPS_ = 'arche'
$env:ROUNDS = '1'
$env:PROBE = '0'
$env:ARMS = 'a,a2,b'
$env:ARMJSON = '{"a":{"LoadAAPlayDecorations":false},"a2":{"LoadAAPlayDecorations":false},"b":{"LoadAAPlayDecorations":true}}'
$env:ARMPRE = '{"a":"decoload play a|floorload play a|play","a2":"decoload play a2|floorload play a2|play","b":"decoload play b|floorload play b|play|loadaaplay used"}'
$env:OUT = 'E:/StutterFixWork/night-results/loadaa-state-arche'
$env:STEPS = 'timeout 900|wait 12|auto on|open {MAP}|{PRE}|decoload check|floorload status|waitsongpos 1|stop|quit'
py -3 E:/StutterFixWork/loadprof.py
```

`decoload play`는 재설정이 끝나고 `PrepVfx`가 시작하기 전에 덤프한다. `floorload play`는 다음 Play의 `make`, `aef`, `prep` 세 덤프를 남긴다. 마지막 덤프는 조건·체크포인트 목록과 최종 VFX 예약 순서도 담는다. `LOADY_DUMP_STATUS waiting=-`와 3개 `LOADY_DUMP`를 각각 확인한 뒤 같은 맵을 위한 비교 실행의 `STEPS`를 아래처럼 구성한다. 비교 실행은 맵을 열 필요가 없으며 덤프는 `Mods/StutterFix`에 남는다.

```powershell
$env:ARMS = 'a'
$env:ARMPRE = '{}'
$env:OUT = 'E:/StutterFixWork/night-results/loadaa-state-arche-compare'
$env:STEPS = 'timeout 900|wait 12|decoload compare a a2|floorload compare a a2 make|floorload compare a a2 aef|floorload compare a a2 prep|decoload compare a2 b|floorload compare a2 b make|floorload compare a2 b aef|floorload compare a2 b prep|quit'
py -3 E:/StutterFixWork/loadprof.py
```

HELLO·DD에서도 한 맵씩 반복한다. 파일은 다음 맵 전에 보관한다. 끔끼리의 덤프가 먼저 같아야 하며, 이후 켬·끔도 `DECOLOAD_COMPARE equal`과 `LOADY_COMPARE differences=0`을 요구한다. 읽을 수 없는 메시나 깊이 제한에 걸린 값은 `unreadable_meshes`와 `depth_limited`로 남는다. A/A부터 달라지면 타일 번호와 첫 차이 필드를 남기고 후보의 동등성 판정을 보류한다.

### 3. 편집 음성 대조

상태 시험과 같은 DLL에서 맵 하나를 고르고 아래 팔로 실행한다. `editplay`는 에디터의 `SaveState`를 호출한 뒤 표본 장식의 태그를 메모리에서만 바꾼다. Play 다음에 `stop`과 실제 `Undo`를 호출한다. `save` 단계는 두지 않는다.

```powershell
$env:ARMS = 'off,on'
$env:ARMJSON = '{"off":{"LoadAAPlayDecorations":false},"on":{"LoadAAPlayDecorations":true}}'
$env:ARMPRE = '{"off":"decoload editplay edit-a|decoload play edit-play-a|play","on":"decoload editplay edit-b|decoload play edit-play-b|play|loadaaplay fallback"}'
$env:OUT = 'E:/StutterFixWork/night-results/loadaa-edit'
$env:STEPS = 'timeout 900|wait 12|auto on|open {MAP}|{PRE}|decoload check|waitsongpos 1|stop|loadaaplay undo|quit'
py -3 E:/StutterFixWork/loadprof.py
```

다음 비교 실행에서 `decoload compare edit-play-a edit-play-b`를 확인한다. `editplay → loadaaplay undo → play`로 되돌리기를 첫 Play 전에 한 경우도 확인한다. 수동 대조는 맵을 매번 다시 열고 장식 이동·복제/붙여넣기·삭제·패널 값 변경, 타일 각도 또는 BPM 변경을 하나씩 한 뒤 Play한다. 켬 팔의 편집 사례에서 원본 경로의 사용 사유와 끔 팔의 상태를 확인한다. 장식 편집 없는 단순 선택은 별도 양성 대조다.

### 4. 정지 화면 픽셀 대조

아래 실행은 같은 프로세스에서 새로 열어 A/A와 A/B를 구성한다. `playpaused`는 `Play` 호출이 돌아온 프레임에 일시정지한다. 행성·꼬리를 숨기고 필터를 포함하며 UI를 제외한다. 같은 타일 번호와 화면 설정으로 비교한다. `hideplanets`는 진단 프로세스의 렌더러 상태를 바꾸므로 비교 뒤 종료한다.

```powershell
$env:MAPS_ = 'arche'
$env:ROUNDS = '1'
$env:PROBE = '0'
$env:ARMS = 'off'
$env:ARMJSON = '{"off":{"LoadAAPlayDecorations":false}}'
$env:ARMPRE = '{}'
$env:OUT = 'E:/StutterFixWork/night-results/loadaa-pixel-arche'
$env:STEPS = 'timeout 900|wait 12|auto off|framecmp filters on|framecmp ui exclude|framecmp mask none|open {MAP}|select 0|playpaused|hideplanets|songpos|framecmp grab a|framecmp grab a1|framecmp assertzero a a1|resume|stop|open {MAP}|select 0|playpaused|hideplanets|songpos|framecmp grab a2|framecmp assertpixels a a2|resume|stop|set LoadAAPlayDecorations true|open {MAP}|select 0|playpaused|loadaaplay used|hideplanets|songpos|framecmp grab b|framecmp grab b1|framecmp assertzero b b1|framecmp diff a2 b 0 png|framecmp assertpixels a2 b|resume|stop|quit'
py -3 E:/StutterFixWork/loadprof.py
```

`songpos`와 카메라·체크포인트를 비교하고, 행성을 숨긴 전체 화면에서 `maxRGBA <= 3`을 문턱값으로 삼는다. 위 `assertpixels` 명령은 차이 0을 요구하는 더 엄격한 점검이다. `maxRGBA`가 1–3이라도 차이 위치와 PNG를 보존한다. A/A가 흔들리면 A/B 판정을 보류한다. 첫 화면에 이어 움직임이 있는 다른 타일 번호에서도 같은 절차를 반복한다. 정지 캡처의 일치는 곡 전체 재생 중의 동등성까지 입증하지 않는다.

## 정적 검증

| 항목 | 결과 |
| --- | --- |
| `dotnet build StutterFix.csproj -c Release --no-restore -p:Edition=Player` | 오류 0, 경고 93. `bin/Player/StutterFix.dll` |
| 위 명령에 `-p:AutoTestBuild=1` 추가 | 오류 0, 경고 74. `bin/PlayerAuto/StutterFix.dll` |
| `LoadCheck` | Player 274곳, PlayerAuto 343곳의 필드 참조 불일치 0. 실행 중 이름을 정하는 곳은 각각 9곳과 10곳 |
| 원본 입력 | 디컴파일 DLL과 빌드 참조 DLL의 SHA-256 일치. `4D4C6BE5661097A114456F8D35921274018E478AA8B267133BC258BE3C0C69A4` |

빌드에는 기존 참조 DLL 버전 충돌과 미사용 필드 경고가 남는다. `ILScan`으로 `ResetDecorations` 직접 호출이 `ReloadAssets`, `FinishCustomLevelLoading`, `ResetScene`에 한 곳씩 있는 것을 확인했다. 별도 오프라인 IL 검사에서 `FinishCustomLevelLoading`의 호출이 `callvirt` 한 곳, `ResetDecorations`의 `Setup` 호출이 한 곳, 재설정 함수 입구가 예외 처리 구간 밖, 정적 `PrepVfx`의 `ToList` 호출이 한 곳임을 확인했다. 디스크의 Quartz `3.0.8-alpha-11` DLL에서 두 무효화 postfix가 같은 `Invalidate`를 부르고 이미지 로드 prefix가 `Claim`을 부르는 것도 확인했다. 실제 Harmony 패치 활성, 사용량, 맵별 시간 및 픽셀 동등성은 이번 정적 검증 범위 밖이다.
