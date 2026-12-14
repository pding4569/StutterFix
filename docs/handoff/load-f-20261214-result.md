# Load F 결과 · 첫 재생 준비의 장식 리셋

`E:/StutterFixWork/wt-loadF` · `claude/load-f` · 기준 `25244ff`

게임 화면과 에디터의 첫 장식 리셋에 `ExitFix.Light`를 연결했다. `Settings.xml`의 `FirstResetLight`로 켜며 `LoadCache=true`가 필요하다. 8개 맵의 게임 검증과 시간 측정이 남아 있어 기본값은 `false`로 두었다.

## 변경과 경로 확인

- 성공한 `scnGame.LoadLevel` 뒤 첫 `UpdateDecorationObjects(true)`에서, 원본과 후처리가 성공한 경우에만 장식 상태를 기록한다. 가장 늦은 finalizer에서 기록하므로 `DecoBatch`의 묶음 복제 및 `DecoLoadPipeline`의 남은 복제 정리와 `ImagePrefetch`의 로딩 후처리를 지난다. 프리로드 전용 호출, 원본 생략, 예외와 저화질 조기 반환은 기록 대상에서 뺀다.
- 게임 화면은 `ResetCustomLevel` → `ResetScene`의 리셋에서 쓴다. 에디터는 `Play` 중 `LoadFix`가 원본 실행을 허용한 첫 리셋에서 쓴다. `ReloadAssets` 리셋을 건너뛰면 `FinishCustomLevelLoading` 안의 실제 리셋에서 생성 직후 기록을 소비한다. 이후 리셋은 기존 `ExitFix` 경로를 따른다. 새 맵 열기, 장식 목록 재생성, 해당 장면 파괴, 설정 끄기, `Main.Unload`에서 기록을 폐기한다.
- `ApplyEventsToFloors`는 타일과 효과를 준비하고, `FinishUpdateDecorations`는 배치 기준과 위치를 다시 계산한다. `PrepVfx`와 체크포인트 스크럽은 효과 실행으로 장식 상태를 바꿀 수 있다. 첫 리셋에서는 같은 프레임의 캐시를 쓰지 않고 이벤트와 목록 지문을 다시 계산한다. 장식별 필드, 타일·스프라이트 참조, `Setup`·깊이·마스크 깊이·히트박스 호출 기록과 크롭·렌더러 정렬 상태를 비교한다. 가벼운 경로에서도 현재 타일과 카메라로 배치·위치·회전·크기를 다시 계산한다.
- `SceneReset`에서 `DecoDetach`가 분리 장식을 되붙이고 GPU 장식의 전환 훅이 소유권을 내려놓는다. GPU 장식 소유권이 남았거나 타일 크기·이벤트 지문이 바뀌었거나 관련 외부 Harmony 패치가 있으면 원래 리셋을 사용한다. `ImageOffload`는 재생·재시작 경계에서 재계획하고, 가벼운 경로도 이미지 사용 확인을 호출한다. 이미지가 교체됐거나 장식 상태가 달라지면 해당 장식은 `Setup`으로 보낸다.
- `exit-verify.txt`를 DEV와 PlayerAuto에서 읽는다. DEV에서 첫 리셋을 비교할 때는 `LoadFix.VerifyOpen`의 진단용 리셋 두 번이 생성 직후 상태를 미리 바꾸지 않게 한다. 첫 리셋의 적용 수는 `[첫 재생]`, 비교 결과는 `[첫 재생 검증]`에 남긴다.

## 이번 작업에서 확인한 것

| 검사 | 결과 |
| --- | --- |
| `dotnet build -c Release -p:Edition=Player` | 오류 0, 경고 93 |
| `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` | 오류 0, 경고 74 |
| `git diff --check` | 통과 |
| 추가 DEV 빌드 `dotnet build -c Release` | `AutoTest.cs` 심볼 오류 8개. 변경한 소스 3개를 HEAD 버전으로 바꾼 컴파일에서도 같은 오류 8개 재현 |

게임 실행, DLL 설치, 커밋 없이 확인했다. 첫 리셋의 실게임 상태 차이와 시간은 미측정이다.

## Claude가 실행할 명령

PowerShell에서 실행한다. `loadprof.py`가 PlayerAuto DLL을 시험에 사용하고 `MAPS`의 실제 경로로 맵을 연다. 스크립트의 고정 DLL 복원값과 작업 전 파일이 다를 수 있어 아래 명령은 작업 전 DLL 두 개와 마커를 따로 보관해 되돌린다.

```powershell
Set-Location 'E:/StutterFixWork/wt-loadF'
dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1
if ($LASTEXITCODE -ne 0) { throw 'PlayerAuto 빌드 실패' }

$ErrorActionPreference = 'Stop'
$modDir = 'D:/SteamLibrary/steamapps/common/A Dance of Fire and Ice/Mods/StutterFix'
$resultDir = 'E:/StutterFixWork/night-results/load-f-20261214'
$verifyFlag = Join-Path $modDir 'exit-verify.txt'
$backup = Join-Path ([IO.Path]::GetTempPath()) ('load-f-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $backup | Out-Null
$restore = 'StutterFix.dll', 'sfnative.dll', 'exit-verify.txt', 'startprobe-cold.txt'
foreach ($name in $restore) {
    $path = Join-Path $modDir $name
    if (Test-Path -LiteralPath $path) { Copy-Item -LiteralPath $path -Destination $backup }
}

$env:DLL = (Resolve-Path 'bin/PlayerAuto/StutterFix.dll').Path
$env:MAPS_ = 'arche wind dd hello lost exit s7777 plum'
$env:PROBE = '1'
try {
    foreach ($mode in 'verify', 'timing') {
        if ($mode -eq 'verify') {
            [IO.File]::WriteAllText($verifyFlag, '')
            $env:ROUNDS = '1'
            $env:ARMS = 'on'
        } else {
            Remove-Item -LiteralPath $verifyFlag
            $env:ROUNDS = '2'
            $env:ARMS = 'off,on'
        }
        $env:ARMJSON = '{"off":{"LoadCache":true,"FirstResetLight":false},"on":{"LoadCache":true,"FirstResetLight":true}}'
        foreach ($route in 'game', 'editor') {
            $env:OUT = Join-Path $resultDir "$mode-$route"
            $env:STEPS = if ($route -eq 'game') {
                'timeout 900|auto on|game {MAP}|press|wait 8|quit'
            } else {
                'timeout 900|auto on|open {MAP}|play|wait 8|quit'
            }
            py -3 'E:/StutterFixWork/loadprof.py'
            if ($LASTEXITCODE -ne 0) { throw "측정 실패 ($mode/$route)" }
        }
    }
} finally {
    foreach ($name in $restore) {
        $saved = Join-Path $backup $name
        $path = Join-Path $modDir $name
        if (Test-Path -LiteralPath $saved) { Copy-Item -LiteralPath $saved -Destination $path -Force }
        elseif (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
}
Get-ChildItem -LiteralPath $resultDir -Filter Player.log -File -Recurse |
    Select-String -Pattern '\[첫 재생( 검증)?\]|\[시작시간\].*(UpdateDecorationObjects|ResetScene|ResetDecorations)'
```

- 검증은 8개 맵의 두 경로에서 각각 `[첫 재생 검증]`이 찍히고, 가볍게 한 장식이 1개 이상이며 `다른 것 0개 | 매니저 같음`이어야 통과다. 첫 입력 뒤 리셋이 없는 판, 경량화 0개, 원래 경로로 돌아간 판과 로그 누락은 적용 여부를 따로 확인한다.
- 시간은 검증 마커를 뺀 A/B에서 첫 `ResetDecorations`와 상위 재생 준비 구간을 비교한다. 열기 구간의 `UpdateDecorationObjects`와 `생성 직후 기록`도 함께 확인한다. 인수인계의 비교점은 Arche 첫 리셋 1351ms와 DD 333ms다.

## 남은 위험

- 검증기는 같은 프레임에서 가벼운 경로 뒤에 원래 `Setup`을 수행해서 `StateDump`가 읽는 장식과 매니저 상태를 비교한다. 이 순서에서만 볼 수 있는 값과 첫 리셋 전후의 시간 이동은 위 두 실게임 시험에서 확인해야 한다.
- 장식 데이터 지문은 해시 비교다. 미확인 장식 제어 코드의 직접 쓰기, GPU 소유권과 이미지 복구의 조합은 게임에서 확인해야 한다. 타일 교체, 장식 편집 또는 호환성 조건 때문에 원래 `Setup` 비율이 높으면 절감이 작고, 생성 직후 기록 비용이 전체 이득을 줄일 수 있다.

## Claude 게임 검증 1차 (12-14 오후) — 아직 한 번도 가볍게 되지 않음
Claude 가 고친 것(이 작업 폴더에 반영됨, 커밋 안 함):
1. CaptureFirstBase 조건 `ctrl.disableV15Features` 가 반대였다. scrController.disableV15Features 는 생성자에서 true 이고 게임 어디서도 바꾸지 않는다(Dormancy.cs 주석, IL 검색) → 늘 막혔다. `!ctrl.disableV15Features` 로 바꿈.
2. ForeignFirstReset 이 Quartz 3.0.7 패치 두 개로 늘 막았다(사용자 환경에 Quartz 있음). 장식과 무관함을 확인하고 예외로 넣음:
   ApplyEventsToFloors <- quartz.feature.visualtweaks (뒤 패치: 타일 위 BPM 글자), UpdateDecorationObjects <- quartz.feature.optimizer (앞 패치: DecorationPreloader.Claim, 미리 불러온 그림 넘김).
3. AUTOTEST 진단 로그 `[첫 재생] (시험) ...` 추가.
그 뒤 8맵 결과(night-results/loadf-verify4-*):
- 기록은 찍힘: "[첫 재생] 장식 28835개 생성 직후 기록 141ms" 등.
- 게임 화면(`game <맵>` → `press`): 그 뒤 첫 ResetDecorations 에서 ResetPrefix 의 `(시험) 리셋:` 로그(Enabled/haveBase 판단 직전, __runOriginal 검사 뒤)가 **한 번도 안 찍힘**.
  즉 다른 앞 패치가 __runOriginal 을 false 로 만들었거나(LoadFix 의 두 번 리셋 건너뛰기 등) 다른 경로로 리셋한다. 단계 시간에는 scrController.ResetCustomLevel(코루틴) → scnGame.ResetScene → scrDecorationManager.ResetDecorations 1351ms(Arche)/333ms(DD) 가 찍힌다.
  또 canLight 의 게임 화면 조건이 GameRestartReset(=TransitionFix.InRestartGame && SceneReset.Resetting) 뿐인데 맵을 연 직후 첫 재생 준비가 InRestartGame 인지 확인 필요.
- 에디터(`open` → `play`): 리셋은 오지만 전부 "[첫 재생] 장식 다시 설정 원래대로 (장식 렌더러 또는 타일 크기가 바뀜)". 생성 직후와 재생 사이에 렌더러/타일 크기 조건이 바뀐다(모드 자체의 Dormancy/DecoDetach/ImageOffload 등이 렌더러를 끄는지, 에디터 tileSize 가 바뀌는지) — 원인 찾기.

## Claude 게임 검증 2차 — 기각 (합치지 않음)
- 1차 진단의 "게임 화면 리셋 로그 없음"은 Claude 시험 단계 실수(다시 하기 없이 끝냄). 첫 리셋은 첫 '다시 하기'.
- Light() 의 첫 리셋 조건에도 `ADOBase.controller.disableV15Features`(늘 true)가 막는 쪽으로 있었음 -> `!` 로 고침.
- 고친 뒤 게임 화면 `game -> press -> wait 5 -> retry`: 검증 통과(다른 것 0개, 매니저 같음)지만
  Arche 28,835개 중 230개만 가볍게(1258ms, 원래 1351ms), DD 6,314개 중 537개(304ms, 원래 333ms).
  생성 직후와 첫 다시 하기 사이에 대부분 장식 값이 바뀜(배치 기준·위치 재계산 등). 기준을 늦게 찍으면 CLAUDE.md 의 실패 방식과 같음.
- 이득 약 0.03~0.1초라 FirstResetLight 는 기본 꺼짐 그대로, 본선에 합치지 않음.
