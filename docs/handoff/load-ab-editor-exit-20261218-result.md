# Load AB · 에디터 재생과 나가기 (2026-12-18)

작업 트리는 `E:/StutterFixWork/wt-loadAB`, 시작 HEAD는 `94ab029` (`claude/load-ab`)다. 시작할 때 미커밋 변경은 없었다. 게임 실행·설치·커밋 없이 작업했다. 에디터 Play에만 적용되는 `LoadABPrepScratch`는 기본값이 꺼져 있다. 실기에서 후보 사용량, 100ms 이상 절감 여부, 상태와 픽셀 일치를 확인해야 한다.

## 기존 실측과 코드 검토

인수인계의 v3 `startprobe-cold` 표본에서 Play의 `PrepVfx`는 Arche 354ms, DD 515ms, HELLO 306ms, Lost 419ms였다. 추가로 디스크의 `night-results/play2b/*/Player.log`에서 맵 열기 중 HELLO와 Lost의 번호 그리기가 5ms와 6ms로 찍힌 표본을 확인했다. `night-results/loady-cost-31/*/Player.log`의 앞선 빌드에서는 경로 벡터 계산 추정치가 1.5–5.8ms, AEF의 이벤트 버킷 `List.Add`가 5.1–34.7ms였다. 이 `List.Add` 수치에는 이벤트 순회 본체가 빠져 있다. 같은 실행에서 `PrepFloor`는 HELLO 약 137ms, Lost 약 227ms였다. 이 값들은 당시의 전체 준비 구간 표본이며, 현재 후보의 개별 절감량은 미측정이다.

| 작업 | 확인한 동작 및 판정 |
| --- | --- |
| 나가기의 `ApplyEventsToFloors` (AEF) | `SwitchToEditMode → TogglePause → ResetScene → RemakePath(true, true)`가 정적 AEF까지 호출한다. 타일의 효과 조회·삭제·초기 각도/길이 계산 뒤 핵심 이벤트와 진입 시각을 적용한다. 색, 위치, 크기, 회전, 아이콘, 속도와 플레이어 입력 타일도 다시 만든다. |
| AEF에서 결과가 없는 이벤트 | `ApplyEvent`의 기본 분기는 `SetSpeed`, `Twirl`, `ColorTrack`, `PositionTrack`, `RepeatEvents` 같은 타입에 효과를 반환하지 않는다. 타일 시각·배치나 반복 정보는 앞선 순회에서 이미 처리한다. 반면 `MoveTrack`, `RecolorTrack`, `MoveDecorations`, 배경·카메라·소리·필터·입력 등은 편집 복귀에도 효과를 만들거나 등록한다. `ApplyEvent` 호출에는 모드와 조건·태그·반복 로직이 걸려 있으므로 무효 타입 후보는 해당 호출 비용과 `floorload` 대조를 확보한 뒤 판단한다. AEF 이벤트 호출 생략은 이번 변경에서 보류했다. |
| 효과 삭제와 재사용 | `MakeLevel.ResetFloor`와 AEF가 각각 효과를 조회한다. `FfxSplit`은 자식 호스트부터 삭제한 뒤 타일 본체를 조회한다. `FfxReuse.Destroy`는 보관 가능한 효과만 논리 목록에서 분리하고, 나머지는 `DestroyImmediate`로 보낸다. AEF 앞뒤에는 만료·체크포인트 보관·순서 사전 유지가 있다. 새 계측은 두 단계의 조회, 즉시 삭제, 자식 호스트 정리, 보관 분기 및 AEF 앞뒤 관리를 기록한다. |
| `MakeLevel` | 같은 각도라도 ResetFloor가 플레이로 바뀐 Transform과 재질을 복구하고, 묵은 효과와 상태를 비운다. 각도 갱신, 타일 색, 정렬층, 메시 갱신은 각자 상태와 후속 작업을 갖는다. 현재 값을 읽어 비교하는 비용과 각 setter의 회피 가능한 비용을 먼저 측정한다. 벡터 계산은 기존 표본상 100ms보다 작아 결과만 기록했다. |
| `PrepVfx` | 실제 DLL의 정적 메서드에서 이벤트 버킷, 타일별 반복 태그 사전·조건 태그 배열·`FindAll` 두 곳, 타일 준비, 체크포인트 또는 스크럽, 안정 정렬을 확인했다. `GetFloorConditionalEvents`는 타일이 가진 조건 집합 아홉 개를 새 목록에 담는다. 계측 대상인 타일별 `GetComponents` 호출은 AEF와 ResetFloor에 있다. 후보는 PrepVfx의 임시 컬렉션만 다룬다. 버킷 생성, `PrepFloor`, 조건 목록, 스크럽, 최종 정렬의 비용도 기록한다. |
| 동기 전환의 그 밖 | Play는 에디터 경로 그리기 후 연결선을 삭제하고 모든 번호를 숨긴다. 나가기는 장면 초기화, 선택 복원, 연결선·번호·홀드·다중 행성 그리기, 장식 클릭 영역 복원과 GC 정리를 거친다. 번호·연결선·홀드·글로우·장식·GC를 나눠 기록하고, 동기 호출 뒤 Unity에서 처리하는 메시 갱신이나 지연 삭제는 별도 확인 대상으로 남겼다. |

## 후보와 계측 구현

`LoadABPrepScratch.cs`는 같은 Play의 `PrepVfx` 안에서 반복 태그 사전, 조건 태그 문자열 배열, 필터 결과 리스트를 타일마다 초기화해 다시 쓴다. 두 `FindAll`은 원래 predicate로 입력 순서대로 검사하고, 각각의 결과 열거가 끝난 다음 리스트를 비운다. 큰 타일의 사전과 리스트는 다음 사용 때 교체한다. 조건 태그 배열은 길이와 초기값을 유지한다. 이벤트 버킷, `PrepFloor`, 배경 효과 생성과 호출 순서, 조건·수동·체크포인트 효과의 등록, VFX 안정 정렬과 예외 전파는 기존 경로를 쓴다. 열기·나가기·재시작은 후보 대상 밖이다.

지원 DLL의 MVID는 `fb63caec-cafd-4f16-b465-a2f54fd038b5`다. `PrepVfx`에서 사전 생성 한 곳, 문자열 배열 한 곳, `FindAll` 두 곳이 확인될 때만 바꾼다. 외부 `PrepVfx` transpiler가 있으면 차단한다. 해당 함수의 prefix/postfix는 같은 입력과 같은 완료 상태를 보는 호출 경계에 있으므로 허용한다. `FindAll` 자체의 훅은 입력이나 임시 검색 결과에 접근할 수 있어 차단한다. `loadabprep status`에서 `sites=True`, `loadabprep used`에서 `floors>0`, `filters=2*floors`, `block=-`를 확인한다. 기능을 끈 팔은 `runs=0 floors=0`이다.

`loadprof editor 31`은 AUTOTEST에서 다음 Play와 나가기부터 계측한다. 전환 전체와 저빈도 구간은 전수, 타일·이벤트 호출은 표본 계측으로 기록한다. `editor 0`은 호출 수만 기록하고 `editor 1`은 전수 계측한다. 계측은 전환당 고정된 종류의 집계만 보관하며 이벤트나 타일마다 로그·스냅샷을 만들지 않는다.

- `LOADAB_PASS`의 `ms`는 동기 전환의 경과 시간이다. `alloc_bytes`는 같은 스레드의 관리 할당량이다. `unmeasured_ms`는 전수 측정한 최상위 호출의 `top_ms` 합을 뺀 값이다. 이미 포함된 하위 구간을 다시 빼면 중복 계산된다.
- `LOADAB_COST`의 `region=make/aef/prep_vfx`에서 같은 이름의 호출을 분리한다. `aef_initial_group`, `aef_cleanup_and_angle`, `aef_effect_sweep`는 구간 실측이며 각각 첫 그룹 생성, 효과 정리와 각도 계산, 반복·조건 목록과 마지막 효과 적용 루프를 포함한다. `effect_query`, `effect_cleanup`, `effect_destroy_native`, `split_cleanup`은 그 안에서 일부가 겹친다. `reuse_prefix`와 `reuse_finalize`는 AEF 범위에서 읽는다. 효과 보관의 간접 추정에는 `effect_cleanup`에서 그 안의 네이티브 즉시 삭제를 구분하고, 기존 `[효과 재사용]`의 개수를 함께 읽는다.
- `floor_reset_pose`, `floor_reset_scale`, `floor_reset_material`, `floor_angle`, `floor_layer`, `mesh_update`의 시간과 호출 수를 확인한다. `draw_number`는 번호 그리기 메서드 전체다. `play_number_set_active`와 `play_destroy_connector`는 Play 본문에 있는 호출만 센다. `draw_offsets`에는 편집기의 연결선 삭제·재생성이 포함된다. `exit_gc`와 `ResetDecorations`를 읽고 필요하면 기존 GC 로그와 대조한다. 전환 밖의 첫 메시 플러시는 기존 `loadprof sample 31` 실행에서 `MESH` 행을 확인한다.
- 표본 비중이 작은 행의 `ms`는 추정치다. `LOADAB_HOOK`의 `callsites`와 `windows`, `loadprof report`의 실패 수를 확인한다. `NA`, 누락 또는 실패는 0ms로 계산하지 않는다. 100ms 미만의 구간은 수치만 기록한다.

## Claude 실기 절차

아래는 실기 담당자용이다. `safeprof.py`는 DLL을 교체하고 게임을 실행한다. 실행 전 현재 설치 DLL 해시와 스크립트 `RESTORE`의 복원본 해시를 확인하고, 종료 뒤 `RESTORED`와 실제 해시를 대조한다. 실행마다 새 `name`을 써서 기존 로그와 덤프 이름을 재사용하지 않는다. 맵별 비교에는 동일 설정·모드·캐시·선택 타일을 쓴다. 덤프와 화면 캡처 실행은 성능 표본에서 제외한다.

```powershell
$work = 'E:/StutterFixWork'
$dll = "$work/wt-loadAB/bin/PlayerAuto/StutterFix.dll"
$utf8 = [System.Text.UTF8Encoding]::new($false)
function Invoke-LoadABJob($job) {
    $json = Join-Path $env:TEMP ($job.name + '.json')
    [System.IO.File]::WriteAllText($json, (ConvertTo-Json -InputObject @($job) -Depth 8), $utf8)
    py -3 "$work/safeprof.py" $json
}

# 1. 구간 상한. 같은 맵에서 editor 0, 31, 필요한 경우 1을 각각 실행한다.
Invoke-LoadABJob @{
    name = 'loadab-cost-31'
    dll = $dll
    maps = @('arche', 'dd', 'hello', 'lost')
    arms = @{ off = @{ LoadABPrepScratch = $false } }
    pre = @{ off = 'loadprof editor 31' }
    steps = 'timeout 900|wait 12|auto on|open {MAP}|select 0|{PRE}|play|waitsongpos 1|stop|play|waitsongpos 1|stop|loadprof report|loadprof off|quit'
    rounds = 1
}

# 2. 실시간 ABBA. 각 팔은 새 프로세스에서 시작하며 계측/덤프를 걸지 않는다.
Invoke-LoadABJob @{
    name = 'loadab-time'
    dll = $dll
    maps = @('arche', 'dd', 'hello', 'lost')
    arms = [ordered]@{ off = @{ LoadABPrepScratch = $false }; on = @{ LoadABPrepScratch = $true } }
    steps = 'timeout 900|wait 12|auto on|open {MAP}|select 0|play|waitsongpos 1|stop|play|waitsongpos 1|stop|loadabprep status|quit'
    rounds = 2
}
```

실시간은 첫째/둘째 Play, 첫째/둘째 stop, GC 시간과 후보 사용을 비교한다. `LOADAB_PASS`의 할당량 비교가 필요하면 별도 A/B 계측 실행에서 `editor 0`을 쓴다. 후보가 바꾸는 두 `FindAll` 호출의 비용은 OFF 팔에서 확인한다. 시작 구간 전체 시간이 필요하면 별도 실행에 `touch = @('startprobe-cold.txt')`를 추가할 수 있다. 실행기는 해당 파일을 만들고 지우므로 기존 마커가 있는 환경에서는 그 설정을 유지한 채 측정한다.

```powershell
# 3. 상태 대조. 먼저 작은 한 맵에서 메모리 여유와 덤프 완료를 확인한다.
Invoke-LoadABJob @{
    name = 'loadab-state'
    dll = $dll
    maps = @('hello')
    arms = [ordered]@{
        a  = @{ LoadABPrepScratch = $false }
        a2 = @{ LoadABPrepScratch = $false }
        b  = @{ LoadABPrepScratch = $true }
    }
    pre = @{
        a  = 'floorload play ab-{MK}-a-play|decoload play ab-{MK}-a-play|play|decoload check|floorload status|waitsongpos 1|floorload dump ab-{MK}-a-exit|stop|floorload status|floorload now ab-{MK}-a-exit|decoload now ab-{MK}-a-exit'
        a2 = 'floorload play ab-{MK}-a2-play|decoload play ab-{MK}-a2-play|play|decoload check|floorload status|waitsongpos 1|floorload dump ab-{MK}-a2-exit|stop|floorload status|floorload now ab-{MK}-a2-exit|decoload now ab-{MK}-a2-exit'
        b  = 'floorload play ab-{MK}-b-play|decoload play ab-{MK}-b-play|play|loadabprep used|decoload check|floorload status|waitsongpos 1|floorload dump ab-{MK}-b-exit|stop|floorload status|floorload now ab-{MK}-b-exit|decoload now ab-{MK}-b-exit'
    }
    steps = 'timeout 900|wait 12|auto on|open {MAP}|select 0|{PRE}|quit'
    rounds = 1
}
py -3 "$work/tsvcmp.py" floorload ab-hello-a-play ab-hello-a2-play make aef prep
py -3 "$work/tsvcmp.py" floorload ab-hello-a2-play ab-hello-b-play make aef prep
py -3 "$work/tsvcmp.py" floorload ab-hello-a-exit ab-hello-a2-exit make aef now
py -3 "$work/tsvcmp.py" floorload ab-hello-a2-exit ab-hello-b-exit make aef now
py -3 "$work/tsvcmp.py" decoload ab-hello-a-play ab-hello-a2-play
py -3 "$work/tsvcmp.py" decoload ab-hello-a2-play ab-hello-b-play
py -3 "$work/tsvcmp.py" decoload ab-hello-a-exit ab-hello-a2-exit
py -3 "$work/tsvcmp.py" decoload ab-hello-a2-exit ab-hello-b-exit
```

`STEP_FAIL`·`MEMKILL`·덤프 파일 누락·A/A 차이가 있으면 해당 A/B는 보류한다. `floorload status`는 각 요청 뒤 `waiting=-`여야 하고, `LOADY_DUMP`에 요청한 단계가 모두 있어야 한다. 정지 시점이 다른 경우 나가기 덤프를 같은 타일과 진행 지점에서 다시 캡처한다. 네 맵을 모두 확인하고, 반복 이벤트·조건 태그·수동 효과·체크포인트·배경 이미지가 있는 맵에서 0번 외의 재생 시작점도 대조한다.

```powershell
# 4. 정지 화면 픽셀 대조. 같은 프로세스에서 열기를 반복해 A/A와 A/B를 잡는다.
Invoke-LoadABJob @{
    name = 'loadab-pixel-hello'
    dll = $dll
    maps = @('hello')
    arms = @{ off = @{ LoadABPrepScratch = $false } }
    steps = 'timeout 900|wait 12|auto off|framecmp filters on|framecmp ui exclude|framecmp mask none|open {MAP}|select 0|playpaused|hideplanets|songpos|framecmp grab a|framecmp grab a1|framecmp assertzero a a1|resume|stop|open {MAP}|select 0|playpaused|hideplanets|songpos|framecmp grab a2|resume|stop|set LoadABPrepScratch true|open {MAP}|select 0|playpaused|loadabprep used|hideplanets|songpos|framecmp grab b|framecmp grab b1|framecmp assertzero b b1|framecmp diff a a2 0 png|framecmp diff a2 b 0 png|resume|stop|quit'
    rounds = 1
}
```

`songpos`와 카메라 상태가 맞을 때 A/A 안정성을 확인한 뒤 A/B의 `maxRGBA <= 3`을 적용한다. 값이 1–3이면 차이 위치와 PNG를 남긴다. 나가기 화면은 `stop` 직후 동일 선택·카메라 상태에서 별도 캡처한다. 번호와 연결선 확인에는 같은 UI 표시 옵션을 사용한다. 정지 화면 비교로 확인되는 범위는 캡처한 시점이다.

## 빌드와 검증

| 검증 | 결과 |
| --- | --- |
| `dotnet build StutterFix.csproj -c Release --no-restore -p:Edition=Player -t:Rebuild` | 오류 0, 경고 93. 산출물은 `bin/Player/StutterFix.dll`. |
| 위 명령에 `-p:AutoTestBuild=1` 추가 | 오류 0, 경고 74. 산출물은 `bin/PlayerAuto/StutterFix.dll`. 경고는 두 빌드 모두 기존 참조·필드 경고다. |
| `tools/LoadCheck` | Player 274곳과 PlayerAuto 343곳 확인, 불일치 0. 실행 중 필드 이름을 정하는 자리는 각각 9곳과 10곳이다. |
| 실제 게임 DLL의 오프라인 IL 대조 | `PrepVfx`의 후보 교체 4곳과 일치하지 않는 IL의 원본 유지, AEF와 Prep의 계측 구간, Play의 번호 숨김·연결선 삭제, ResetFloor의 엔진 호출 계측 위치를 확인했다. |
| 오프라인 임시 컬렉션 검사 | 사전·조건 배열·필터 결과 초기화, 큰 사전 교체, 후보 범위 밖에서 독립 객체를 생성하는 동작을 확인했다. 임시 러너에서 소스와 게임 DLL의 IL을 검사했다. 실제 Harmony 활성화는 Unity에서 확인해야 한다. |
| 문서와 작업 트리 | PowerShell 예제 세 블록을 파서로 확인했고 `git diff --check`를 통과했다. HEAD는 `94ab029`다. |

맵별 상태·픽셀 일치와 절감 시간은 미검증이다. 현재 `LoadABPrepScratch` 기본값은 꺼짐이다.
