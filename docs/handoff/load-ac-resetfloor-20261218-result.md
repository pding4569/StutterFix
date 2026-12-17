# Load AC · 타일 초기화, 장식 효과 재사용, VFX 준비

작업 트리는 `E:/StutterFixWork/wt-loadAC`, 기준 HEAD는 `938f6d7`(`claude/load-ac`)이다. `LoadACFfx`와 `LoadACPrep`은 모두 기본값이 꺼져 있다. 게임 실행·설치·커밋 없이 작업했다. 후보별 절감 시간과 런타임 상태·픽셀 일치는 Claude 실기에 남아 있다.

## 기존 표본

`E:/StutterFixWork/night-results/ab-prof2/*-e31-0/Player.log`에서 `loadprof editor 31`의 두 번째 Play(pass 3)와 두 번째 Stop(pass 4)을 대조했다. 아래 값은 ms이며 `/`는 Play와 Stop이다. 중첩 행을 합하면 비용이 중복된다.

| 구간 | HELLO | Lost | Arche | DD |
| --- | ---: | ---: | ---: | ---: |
| `make/floor_reset` | 421 / 620 | 420 / 555 | 169 / 269 | 212 / 382 |
| `floor_reset_pose` | 5.8 / 6.1 | 5.7 / 5.5 | 1.7 / 1.6 | 2.0 / 1.9 |
| `floor_reset_scale` | 2.1 / 2.1 | 2.1 / 2.3 | 0.6 / 0.6 | 0.9 / 0.9 |
| `floor_reset_material` | 138 / 149 | 143 / 145 | 39 / 41 | 50 / 55 |
| `floor_layer` (`make` 전체) | 5.6 / 6.4 | 5.5 / 5.9 | 1.6 / 1.6 | 2.0 / 2.0 |
| `make/effect_cleanup` Stop (내부 `effect_destroy_native`) | 93 (74) | 83 (62) | 73 (34) | 76 (39) |
| Stop의 AEF 전체 | 244 | 230 | 240 | 284 |
| Play의 `aef_effect_sweep` | 248 | 349 | 498 | 1271 |
| Play의 `apply_event.MoveDecorations` (호출 수) | 25 (5,869) | 168 (28,580) | 344 (97,694) | 955 (173,348) |
| Play의 `prep_vfx` | 330 | 433 | 359 | 527 |
| `change_track_prep` / `vfx_materialize_sort` | 110 / 16 | 114 / 21 | 12 / 38 | 34 / 77 |

Stop의 AEF 비용에는 효과 정리와 타일 상태를 다시 만드는 작업이 있다. 위 Stop 로그에는 `aef_effect_sweep` 및 `apply_event.MoveDecorations` 행이 없다. `scnEditor.ResetScene`은 계측과 후보 모두에서 건드리지 않았다. 인계서의 무계측 두 번째 Play/Stop은 HELLO 1.40/0.87초, Lost 1.72/1.17초, Arche 1.85/0.89초, DD 2.28/0.86초다.

## ResetFloor와 scrFloor.Reset

- `ResetFloor`는 월드 위치·회전, 로컬 스케일, 효과 즉시 정리, 재질 복사, `scrFloor.Reset` 순이다. `Reset`은 관리 필드와 목록을 초기화하고 아이콘/외곽선 스프라이트를 정리한다. 묵은 글로우와 포털의 삭제를 예약한 뒤 `Awake`에서 새 `topGlow`를 만들고 `Start`에서 정렬, 활성 상태, 아이콘, `_UV2Offset`과 커스텀 월드 재질을 설정한다. 새 글로우 생성, 예약 삭제와 계층 순회는 현재 상태와 개체 생명주기를 바꾼다.
- 읽기 전용 디컴파일의 게임 C#에서 `hasChanged` 직접 참조는 찾지 못했다. 모드의 `ObjFloorBatch`는 실제로 이 플래그를 읽고 지운다. 게임 관리 코드 검색만으로 Unity 내부의 알림, 콜라이더와 자식 계층에 대한 영향을 배제할 수 없다. 기존 `EngineRead`의 `TryLocalPosition`은 월드 자세나 스케일의 동등성을 증명하지 못한다. 위치·회전·스케일 쓰기 합은 네 맵의 전환당 기존 표본에서 9ms 미만이다.
- `EngineRead.SortOrder`는 검증된 네이티브 정렬값을 읽지만, `scrFloor.SetSortingOrder`는 외곽선·아이콘·글로우와 가짜 타일의 레이어도 갱신한다. `activeInHierarchy`는 `SetActive` 입력에 대응하는 `activeSelf`와 다른 값이다. 정렬 쓰기와 활성화는 `Reset` 내 세부 호출로 계측한다. 스프라이트 setter의 엔진 코드는 기존 ID가 같으면 조기에 돌아온다(`SpriteRenderer::SetSprite`, RVA `0x4D7A70`). 관리 코드에서 이 호출을 한 번 더 검사하는 절감 상한은 확보하지 못했다.
- `CopyPropertiesFromMaterial`의 100ms 이상 표본은 HELLO·Lost에 있다. 복사 대상은 이후 `Start`에서 `_UV2Offset`이 바뀌고 커스텀 월드 재질로 교체될 수도 있다. `SetTrackStyle`은 `_MainTex`, `_TileTex`, `_PerlinTex`, `_ShadowColor`, 플로트와 플래그에 쓰고, 타일 색·플래시·아이콘 경로에도 별도 쓰기가 있다. 재질 참조나 직전 복사 기록으로 전체 네이티브 상태를 증명할 수 없고 CRC도 충돌이 가능하다. 복사는 유지했다. 현재 증거에서 안전성과 100ms 상한을 함께 충족한 타일 쓰기 생략은 없다.

## 기본값이 꺼진 후보

| 설정 | 변경과 적용 범위 |
| --- | --- |
| `LoadACFfx` | 에디터 Play/Stop의 기존 FfxReuse AEF 패스에서 장식 이동 효과의 초기화와 조회를 줄인다. 첫 호출·분기 앞에서 생성자가 상수로 덮는 필드만 선행 0 초기화에서 뺀다. 나머지 필드, 생성자, `enabled`, `Awake`, 기존 `PreDecodeMoveDeco`와 `SetStartTime`은 순서를 유지한다. 현재 타일의 슬롯을 재사용하고 `ffxMoveDecorationsPlus`의 대기열과 소비 위치를 슬롯에 둔다. 컴포넌트 선택·논리 순서, 체크포인트 보호와 대기열 만료는 FfxReuse 규칙을 따른다. `eventTag.Split(" ")` 결과만 패스 안에서 재사용한다. 키는 최대 256개, 문자열은 최대 128자다. 빈 토큰과 중복을 포함한 분리 결과, 실시간 태그 사전 조회, 태그별 장식 등록과 등록 순서를 유지한다. 첫 Play의 새 `AddComponent`는 원래 경로를 쓰며 행의 신규 생성 수와 시간을 따로 읽는다. |
| `LoadACPrep` | 에디터 Play의 정적 `PrepVfx`에서 조건 집합 아홉 개를 담는 임시 목록 한 개를 타일마다 비워 쓴다. 아홉 집합의 소유권·순서는 그대로다. 길이가 8 또는 9인 조건 배열의 플래그가 전부 꺼진 경우 빈 검사 루프를 지나간다. 다른 길이와 참인 조건은 원래 루프를 사용한다. 이벤트 그룹, 배경 효과 생성, 수동·히트·체크포인트 분기, `PrepVfx`와 최종 안정 정렬 호출을 보존한다. 조회의 타일별 목록 생성만 3.5–12.3ms였으므로 전체 `vfx_floor_schedule`과 무계측 Play에서 함께 확인해야 한다. |

게임 MVID `fb63caec-cafd-4f16-b465-a2f54fd038b5`, 대상 호출 자리 개수, 외부 transpiler를 확인한다. 일반 AEF/ApplyEvent/Prep 경계의 prefix/postfix는 유지한다. 생성자 prefix는 초기화 전 필드를 읽을 수 있어 Ffx 후보를 차단한다. `String.Split` 자체의 콜백은 생략된 호출이나 반환 배열을 관찰할 수 있다. 비공개 조건 조회의 콜백은 임시 목록을 보관·교체할 수 있다. 각각 해당 후보만 차단한다. 상태 변화는 `LOADAC_BLOCK`, 실행 사용량은 `LOADAC_FFX`, `LOADAC_PREP` 및 `loadac status`로 확인한다. 기존 기본 설정 및 Load AB 설정은 그대로 읽는다.

Prep의 정렬 상한은 77ms여서 구현 대상에서 뺐다. `change_track_prep`는 HELLO와 Lost에서 100ms를 넘지만 `ColorFloor`가 타일 필드·색 트윈을 갱신하고 `SetTrackStyle`이 재질·메시에 쓰며 등장/퇴장 효과도 붙인다. 색·스타일·컴포넌트 생성의 비용을 따로 재도록 했다. 타일마다 있는 `GetComponents<ffxPlusBase>`는 `make/aef`의 효과 정리 호출이다. 명시적 `PrepFloor` 본문에는 `GetComponents` 호출이 없다.

## 계측 읽는 법

- `loadprof editor 0`은 호출 수, `loadprof editor 31`은 표본 시간, `loadprof editor 1`은 전수 계측이다. `LOADAC_HOOK`, `LOADAB_HOOK`, `loadprof report`의 `failed_hooks`를 확인한다. `LOADAB_COST.ms`는 표본 환산값이다. 31에서 행이 누락되거나 `NA`인 경우 `0`의 호출 수와 재실행을 대조한다. 기존 로그에서 `alloc_bytes=0`이 나왔으므로 이 값만으로 관리 할당이 없었다고 결론 내릴 수 없다.
- `make/floor_reset_body` 아래 `floor_reset_awake`, `floor_reset_start`, `floor_awake_glow_instantiate`, `floor_reset_children`, `floor_reset_destroy_deferred`, `floor_reset_sprite`, `floor_start_set_active`, `floor_start_sort_order`를 읽는다. 예약된 삭제의 실제 처리 시간은 `floor_reset_destroy_deferred`에 포함되지 않는다. `floor_start_sort_order`는 Start와 정렬 보조 함수의 네이티브 setter 호출을 센다.
- 효과 행은 `move_ffx_zero_fields`, `move_ffx_ctor`, `move_ffx_awake`, `move_ffx_decode`, `move_ffx_start_time`, `move_ffx_append`다. `move_ffx_add_component`는 새 효과의 네이티브 생성·생성자·Unity Awake가 포함된 시간이며 `move_ffx_awake`와 겹친다. `ffx_event_tag_split`, `ffx_event_tag_lookup`, `ffx_event_tag_register`는 전체 타입을 센다. `move_ffx_decode`는 기존 선계산 prefix 경로를 포함한다. `[효과 재사용]`과 기존 선계산 로그를 같이 읽어 첫 Play의 새 생성과 두 번째 Play의 재사용을 구분한다.
- `prep_vfx` 아래 `vfx_floor_schedule`은 조건 집합 조회·초기화와 각 효과의 등록·준비를 포함한다. 그 안의 `vfx_conditional_lookup`, `vfx_effect_append`, `vfx_effect_prep`를 다시 더하지 않는다. `change_track_color`, `change_track_style`, `change_track_add_component`는 `change_track_prep` 내부다. 나머지에는 이벤트 그룹, `FindAll`, 배경 분기, 스크럽과 최종 정렬이 있다.

## Claude 실기 절차

아래 명령은 실기 담당자용이다. `safeprof.py`가 DLL을 교체하고 게임을 실행한다. 시작 전에 현재 설치 파일과 `RESTORE`의 복원본 및 스팀 DLL 상태를 확인하고, 회차 뒤 `RESTORED`와 파일 해시를 대조한다. `STEP_FAIL`, `MEMKILL`, `NO_LOG`와 `pausestate`의 Stop 뒤 `playMode=True`는 실패로 기록한다. 작업 이름과 덤프 접두사는 이전 회차와 겹치지 않게 한다.

```powershell
$work = 'E:/StutterFixWork'
$dll = "$work/wt-loadAC/bin/PlayerAuto/StutterFix.dll"
$utf8 = [System.Text.UTF8Encoding]::new($false)
$base = @{ LoadACFfx = $false; LoadACPrep = $false; LoadABPrepScratch = $false }
$ffx = @{ LoadACFfx = $true; LoadACPrep = $false; LoadABPrepScratch = $false }
$prep = @{ LoadACFfx = $false; LoadACPrep = $true; LoadABPrepScratch = $false }
$both = @{ LoadACFfx = $true; LoadACPrep = $true; LoadABPrepScratch = $false }
$allMaps = @('hello', 'lost', 'arche', 'dd')
function Invoke-LoadACJob($job) {
    $json = Join-Path $env:TEMP ($job.name + '.json')
    [System.IO.File]::WriteAllText($json, (ConvertTo-Json -InputObject @($job) -Depth 8), $utf8)
    py -3 "$work/safeprof.py" $json
}

# 1. 상한과 호출 수. 필요하면 이름과 editor 값을 바꿔 0 또는 1도 실행한다.
Invoke-LoadACJob @{
    name = 'loadac-cost-31'; dll = $dll; maps = $allMaps; arms = @{ base = $base }; rounds = 1
    steps = 'timeout 900|wait 12|auto on|open {MAP}|select 0|loadprof editor 31|play|waitsongpos 1|stop|pausestate|play|waitsongpos 1|stop|pausestate|loadprof report|loadprof off|quit'
}

# 2. 실시간. 동일 PlayerAuto의 각 설정을 새 프로세스에서 실행하며, 두 번째 라운드는 팔 순서가 뒤집힌다.
Invoke-LoadACJob @{
    name = 'loadac-time'; dll = $dll; maps = $allMaps; rounds = 2
    arms = [ordered]@{ base = $base; ffx = $ffx; prep = $prep; both = $both }
    steps = 'timeout 900|wait 12|auto on|open {MAP}|select 0|play|waitsongpos 1|stop|pausestate|play|waitsongpos 1|stop|pausestate|loadac status|quit'
}
```

실시간은 `[전환] 에디터 재생 시작`, `[전환] 편집으로 나가기`, GC 및 후보 사용량을 첫째/둘째 전환에 맞춰 비교한다. `LOADAC_FFX reset_pass`가 0이면 그 회차에서 재사용 초기화 개선을 검증할 수 없다. `tag_hits_total=0`이면 해당 맵의 태그 캐시는 적중하지 않았다. `LOADAC_PREP floor_pass`, `empty_pass`는 두 작업에 각각 대응한다. 100ms는 해당 후보의 반복 절감 시간에서 판단한다. 전체 행의 상한을 후보 절감량으로 환산하지 않는다.

```powershell
# 3. 상태. 첫 시도는 한 맵과 한 단계로 메모리 여유를 본 뒤 나머지로 확대한다.
$statePre = @{}
foreach ($arm in @('a', 'a2', 'b')) {
    $play = "ac-{MK}-$arm-play"
    $exit = "ac-{MK}-$arm-exit"
    $used = if ($arm -eq 'b') { '|loadac used ffx|loadac used prep' } else { '' }
    $statePre[$arm] = "floorload play $play|decoload play $play|play$used|floorload status|decoload check|waitsongpos 1|floorload dump $exit|stop|pausestate|floorload status|floorload now $exit|decoload now $exit"
}
Invoke-LoadACJob @{
    name = 'loadac-state'; dll = $dll; maps = @('arche'); rounds = 1
    arms = [ordered]@{ a = $base; a2 = $base; b = $both }; pre = $statePre
    steps = 'timeout 900|wait 12|auto on|open {MAP}|select 0|play|waitsongpos 1|stop|pausestate|{PRE}|quit'
}
foreach ($pair in @(@('a', 'a2'), @('a2', 'b'))) {
    $left = "ac-arche-$($pair[0])"
    $right = "ac-arche-$($pair[1])"
    py -3 "$work/tsvcmp.py" floorload "$left-play" "$right-play" make aef prep
    py -3 "$work/tsvcmp.py" floorload "$left-exit" "$right-exit" make aef now
    py -3 "$work/tsvcmp.py" decoload "$left-play" "$right-play"
    py -3 "$work/tsvcmp.py" decoload "$left-exit" "$right-exit"
}

# 4. 같은 시점의 픽셀. 캡처마다 맵을 새로 열고 두 번째 Play에 캡처한다.
Invoke-LoadACJob @{
    name = 'loadac-pixel'; dll = $dll; maps = @('arche'); arms = @{ base = $base }; rounds = 1
    steps = 'timeout 900|wait 12|auto on|framecmp filters on|framecmp ui exclude|framecmp mask none|open {MAP}|select 0|play|waitsongpos 1|stop|playpaused|hideplanets|songpos|framecmp grab a|framecmp grab a1|framecmp assertzero a a1|resume|stop|open {MAP}|select 0|play|waitsongpos 1|stop|playpaused|hideplanets|songpos|framecmp grab a2|resume|stop|set LoadACFfx true|set LoadACPrep true|open {MAP}|select 0|play|waitsongpos 1|stop|playpaused|loadac used ffx|loadac used prep|hideplanets|songpos|framecmp grab b|framecmp grab b1|framecmp assertzero b b1|framecmp diff a a2 0 png|framecmp diff a2 b 0 png|resume|stop|pausestate|quit'
}
```

덤프는 구간 계측과 별도 실행한다. 메모리가 빠듯하면 `floorload`와 `decoload`를 다른 실행에서 수집하고, Play와 Stop도 분리한다. `floorload status`가 `waiting=-`여도 `LOADY_DUMP_ERROR`와 실제 파일의 존재를 확인한다. A/A에서 일치한 단계부터 A/B를 읽고, 차이가 있으면 후보를 각각 단독 실행해 좁힌다. 0번 외의 시작 타일, 반복·조건 태그, 배경, 히트박스 태그, 체크포인트가 있는 맵도 포함한다. 픽셀은 A/A 안정성, 곡 시각·카메라 일치를 먼저 확인하고 A/B에 `maxRGBA <= 3`을 적용한다. 1–3 차이는 PNG와 위치를 기록한다. Stop 화면은 같은 선택과 카메라에서 별도로 캡처한다.

## 이번 검증 결과

| 확인 | 결과 |
| --- | --- |
| `dotnet build StutterFix.csproj -c Release --no-restore -p:Edition=Player -t:Rebuild` | 오류 0, 경고 93. `bin/Player/StutterFix.dll` |
| 위 명령에 `-p:AutoTestBuild=1` 추가 | 오류 0, 경고 74. `bin/PlayerAuto/StutterFix.dll` |
| `tools/LoadCheck` | Player 274곳, PlayerAuto 343곳 확인, 양쪽 불일치 0. 실행 중 필드 이름을 정하는 곳은 각각 9곳과 10곳이다. |
| `tools/LogCheck` | 27개 검사 통과. |
| 게임 DLL과 후보의 오프라인 IL 대조 | MVID와 후보 교체 위치를 확인했다. Reset/Prep/효과 계측의 호출 자리를 확인했으며 `Decode`는 호출부에서 감싸 기존 선계산의 패치 검사에 걸리지 않게 했다. |
| 오프라인 동작 대조 | 생성자가 앞에서 덮는 필드 11개를 확인했다. 기존 초기화와 후보 초기화 후 관리 필드가 일치했다. 빈 토큰·중복·한글 태그, 캐시 256개 한도, 조건 플래그, 임시 목록 표시와 초기화를 확인했다. |
| 문서 | PowerShell 코드 블록 두 개의 구문과 `git diff --check`를 확인했다. |

Unity 안의 Harmony 패치 적용, 실시간 절감, 맵별 상태 및 화면 동등성은 위 실기 절차로 확인한다.
