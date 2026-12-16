# Load V · CLS 체류 중 미리 하기 결과 (2026-12-16)

작업 트리는 `E:/StutterFixWork/wt-loadV`, 브랜치는 `claude/load-v`, HEAD는 `9c2660d`였다. `71473dd` 이후 변경은 명세의 Codex 작업 규칙뿐이었다. **두 설정은 기본 꺼짐이다.** 게임 실행, 설치, 커밋, Worlds 연결, 설정 변경은 하지 않았다. 원본 디컴파일은 지정한 경로에서만 읽었다. 아래 게임 판정은 Claude에게 남아 있다.

## 구현

- `StutterFix.cs`, `StutterFix.csproj`에 `LoadVDecoPool`, `LoadVTexPre`, 컴파일 항목과 Unload 정리를 넣었다. `FastJson.Prefetch.cs`가 기존 CLS 1초 선택 지연과 1 MiB 기준을 그대로 사용한다. `cls_display`와 자동 시험 `prefetch`에서만 DOM 공개 전에 작업 스레드가 독립적인 후보 목록을 만든다. 실제 열기 요청이 오면 같은 경로라도 채우기를 멈춘다. 다른 선택, 선택 해제, 메뉴 이탈, 시간 초과, 모드 해제도 처리한다. 별도 장면 이벤트 구독은 없다.
- `DecoPool.cs`, `DecoBatch.cs`는 활성 AddDecoration 중 `prefab:`을 뺀 개수로 목표를 잡는다. CLS에서 `scrDecorationManager.instance`가 유효하면 해당 이미지 프리팹을 사용하고, 없으면 지난 열기에서 본 참조를 쓴다. 양쪽이 없으면 `prefab=missing`으로 표시한다. 첫 CLS에서 실제 관리자가 존재하는지는 게임에서 확인해야 한다.
- 비활성 DDOL 부모 하나에 최대 2,048개씩 한 요청만 진행한다. Unity 통합 예산을 요청 동안 최대 1ms로 제한하고 완료·취소 때 원래 값으로 되돌린다. 다른 코드가 바꾼 값은 덮지 않는다. 직전 프레임이 40ms를 넘으면 새 요청을 미룬다. 1ms는 전체 메뉴 프레임의 상한을 보장하지 않는다.
- 완료된 묶음만 FIFO로 사용한다. 실제로 같은 프리팹을 요청한 커스텀 게임의 이미지 복제 지점에서 `SetParent(manager, false)`로 붙인다. 복제 직후 게임이 이름을 지정한다. 기존 묶음과 선행 요청이 있으면 그쪽을 먼저 사용한다. 부족분은 기존 구간 계산과 파이프라인에 맡긴다. 남은 완료분은 다음 맵용으로 유지하며 60,000개를 넘게 요청하지 않는다. 프리팹이 달라지거나 모드를 내리면 비운다. 비활성 보관분도 `Resources.FindObjectsOfTypeAll`에 잡힐 수 있으므로 잔량이 많은 전환도 검사한다.
- `ImagePrefetch.cs`, `ImagePrefetch.Dwell.cs`, `ImagePrefetch.Early.cs`에서 실제 `Predict`의 크기·압축·캐시 미달 판단을 `Prediction.Choose`로 공유한다. 메뉴에서는 AddDecoration, AddParticle, MoveDecorations의 고유 이름과 설정을 힌트로 쓴다. 헤더 읽기와 T5 생성은 전용 저우선순위 스레드 한 개에서 순차 실행한다. 이때 압축 계획을 전역에 쓰지 않고 뒤에서 할 압축도 예약하지 않는다. 실제 `ImageNames`와 열기 계획이 최종 기준이다.
- `NativeTexCreate.cs`, `SfNative.cs`, `SystemMonitor.cs`, `VramGuard.cs`, `AssetDiskCache.cs`, `native/build-sfnative.bat`, `native/sfnative/native_texture.cpp`, `native/sfnative/sfnative.def`, `native/sfnative.dll`은 `claude/load-tm`의 `77b6983`에서 필요한 부분을 반영했다. 네이티브 DLL은 해당 커밋과 바이트가 같으며 새 내보내기 6개를 확인했다. T5에서 확인한 두 바이너리 해시만 기존 코덱 캐시 키를 공유한다. 별도 `NativeTexCreate` 설정은 만들지 않았다.
- 대상은 D3D11의 RGBA32 PNG 및 계획에 맞는 캐시 BC1·BC7이다. 캐시 미달 표시는 RGBA 경로에 반영한다. 신규 압축, RGB24·ARGB32 원본, 직접 DXT·PACL2 압축, 안전 모드, 내장 그래픽, 미지원 장치, 맵 폴더 밖 경로 등은 기존 경로를 유지한다. 투기적 입력은 그림당 64M 픽셀, PNG 파일과 압축 캐시·블록은 각각 64 MiB까지다.
- 최근 3초 이내 전용 메모리 표본을 요구한다. 시작 시 여유의 1/3과 `MaxPendingMB` 중 작은 값, T5의 추가 여유·대기량 조건을 적용한다. 표본이 끊기거나 사용량이 늘어 예산을 벗어나면 선택분을 해제한다. 실제 예측 시 표본 전에 완성된 양만 최초 사용량을 하한으로 보정한다. PDH 추정에는 드라이버 부대비용과 표본 시차가 남는다.
- 열 때 맵 경로와 NTFS 파일 식별자·시각·크기, 한도와 압축 계획을 확인한다. 일반 작업 스레드가 최종 업로드 입력을 다시 준비해 형식·크기·바이트 수·xxHash64를 대조하므로 해독 시간은 일부 중복된다. 이 경로로 기존 형태 칸, 오프로드 복원 정보와 CPU 폴백을 유지한다. 작업이 늦거나 검사가 실패하면 미리 만든 것에 대기하지 않는다.
- 스프라이트의 최종 업로드만 `CreateExternalTexture`로 받는다. 이전 T2에서 읽기 가능 상태가 관측되어, 메타데이터가 맞지 않으면 해당 장은 원래 업로드를 쓰고 그 형식의 다음 장부터 T5의 읽기 불가 빈 텍스처 + `UpdateExternalTexture`로 전환한다. 잘못된 바인딩은 채택하지 않는다. `loadr check`에서는 채택한 텍스처의 GPU 원시 읽기와 입력 해시도 대조한다. 해당 검사는 측정에서 끈다.
- 선택 교체 시 즉시 게시를 차단하고 미사용 SRV를 별도 작업에서 반환한다. 진행 중 네이티브 호출은 끝나는 대로 반환한다. Unload에서 이 작업들과 복제 요청을 정리한다. 이미 게임에 넘긴 텍스처를 도중에 파괴하면 렌더링이 깨질 수 있다. 이 참조만 T5의 수명 추적기가 Unity 파괴 감지 후 4프레임을 더 기다려 해제하고 스스로 사라진다.
- `AutoTest.cs`의 `vpool`은 프리팹 출처, 목표·완료·진행·꺼냄·원래 길, `fillWorstMs`, 텍스처 상태·예산·잔여 참조를 출력한다. `vpool measure`부터 다음 `game` 또는 `clsgame` 요청 직전까지 `menuWorstMs`, `menuSeconds`를 기록한다. 이 명령을 쓴 경우에만 game 내부의 추가 3초 기다림을 생략한다. `wait 0`도 자동 시험의 최소 0.01초와 단계 전환 프레임은 든다. 로그는 `[미리 하기] 장식 보관 꺼냄 N / 원래 길 M, 텍스처 받음 K / 버림 J`이며 J는 그 열기 시점까지 완성된 수에서 채택한 수를 뺀 값이다.

## 게임 밖에서 확인한 범위

1단계 양쪽 빌드와 Unity 대역 검사를 마친 다음 2단계를 붙였다. 아래 명령은 작업 트리 루트에서 실행한다.

```powershell
dotnet build StutterFix.csproj -p:Edition=Player
dotnet build StutterFix.csproj -p:Edition=Player -p:AutoTestBuild=1
dotnet run --project tools/LoadCheck -- bin/Player/StutterFix.dll
dotnet run --project tools/LoadCheck -- bin/PlayerAuto/StutterFix.dll
dotnet run --project tools/image-offload-check -- .
dotnet run --project tools/optimization/NativeImageCheck -- native/sfnative.dll
```

| 검사 | 결과 |
|---|---|
| Player / PlayerAuto | 오류 0 / 0, 경고 93 / 74 |
| LoadCheck 고정 이름 FieldRefAccess | 267 / 336곳, 불일치 0. 동적 이름 9 / 10곳은 런타임 확인 필요 |
| 내장 sfnative | 두 DLL에 T5 원본 바이트가 각 1회 포함됨. SHA-256 `31373441579b95d3707070159c34392cfc1d394cedc43fa774ac718b4c71493d` |
| PNG 복원·오프로드 / 네이티브 이미지 | 53개 통과 / 600개 차이 0 |
| 임시 검사 프로그램 | Unity 대역에서 FIFO, 취소, 예산 복구, 프리팹 불일치, 재사용, 상한, 해제 통과. T5 예약·반환 정책 12개 통과 |
| D3D11 WARP | 작업 트리의 native_texture.cpp와 기존 T2 검사 소스를 별도 컴파일. 형식 조합 12개 생성·원시 바이트·바인딩·참조 수명 통과 |

`obj/dwell-check`에서 실제 FastJsonParser와 DwellHint를 연결해 읽은 장식 후보 / 고유 이름은 arche 28828/301, hello 2426/719, wind 5603/1080, plum 2138/4089, dd 6284/2781, lost 1399/416, s7777 474/181, timeline 593/171, exit 3483/615였다. 후보는 실제 생성·채택 건수와 다를 수 있다. 이 검사는 Unity 장면, GPU 드라이버, 실제 게임의 동등성이나 성능을 판정하지 않는다.

## Claude 실행 순서

`E:/StutterFixWork/loadprof.py`를 읽어 `{MAP}`, `{PRE}`, `ARMS`, `ROUNDS` 처리를 확인했다. 아래 명령은 Claude가 **게임 잠금을 확보할 수 있는 상태에서** 실행한다. 모두 같은 PowerShell 세션, 작업 트리 루트 기준이다. 게임 측정 중에는 빌드와 다른 작업을 멈춘다. `loadprof.py`는 회차마다 게임을 새로 켜며 `finally`에서 고정된 두 복원 파일로 덮어쓴다. 시작 전에 설치 파일의 원본을 따로 보존한다. 기존 probe 표지가 있는 세션은 섞지 않는다.

```powershell
$ErrorActionPreference = 'Stop'
$mod = 'D:/SteamLibrary/steamapps/common/A Dance of Fire and Ice/Mods/StutterFix'
$runner = 'E:/StutterFixWork/loadprof.py'
$root = 'E:/StutterFixWork/night-results/loadV-' + (Get-Date -Format yyyyMMdd-HHmmss)
$hot = Join-Path $mod 'startprobe-hot.txt'
$cold = Join-Path $mod 'startprobe-cold.txt'
if ((Test-Path $hot) -or (Test-Path $cold)) { throw '기존 probe 표지 확인' }
New-Item -ItemType Directory -Path $root | Out-Null
$files = 'StutterFix.dll','sfnative.dll'
foreach ($f in $files) { Copy-Item -LiteralPath (Join-Path $mod $f) -Destination $root }
$env:DLL = (Resolve-Path bin/PlayerAuto/StutterFix.dll).Path
$env:PROBE = '0'
$env:ARMDLL = '{}'
$env:ARMPRE = '{}'
$env:ARMJSON = '{"a":{"LoadVDecoPool":false,"LoadVTexPre":false},"p":{"LoadVDecoPool":true,"LoadVTexPre":false},"t":{"LoadVDecoPool":false,"LoadVTexPre":true},"b":{"LoadVDecoPool":true,"LoadVTexPre":true}}'
$seed = 'D:/얼불춤 맵 파일/6. Link0 - eLadia/level.adofai'
$warm = "timeout 900|auto on|wait 12|game $seed|wait 12"
function Invoke-LoadVRun([string]$name) {
    $env:OUT = Join-Path $root $name
    try {
        py -3 $runner
        if ($LASTEXITCODE) { throw "loadprof failed $name" }
    } finally {
        foreach ($f in $files) {
            $backup = Join-Path $root $f
            $installed = Join-Path $mod $f
            Copy-Item -LiteralPath $backup -Destination $installed -Force
            if ((Get-FileHash $installed).Hash -ne (Get-FileHash $backup).Hash) { throw "복원 실패 $f" }
        }
    }
}
```

`LoadCache`, `LevelPrefetch`, `ImagePrefetch`, `DecoBatch`, `DecoLoadPipeline`, `LoadROffload`는 켜고 `JsonSnapshot`은 끈 상태를 양쪽에서 맞춘다. 텍스처 후크는 설치 시 정하므로 `LoadVTexPre`는 시작 설정으로 지정한다. `a`는 모두 끔, `p`는 보관만, `t`는 텍스처만, `b`는 둘 다 켬이다. seed를 먼저 여는 것은 지난 프리팹 참조가 있는 조건을 재현하기 위해서다. seed와 목표 맵의 로그를 분리한다. 첫 열기 조건은 `$warm`을 `'timeout 900|auto on|wait 12'`로 바꾸어 별도 OUT에서 반복한다.

### 1. 장식과 GPU 상태

먼저 `a,p`의 9맵을 비교한다. 통과 후 `a,b`와 원인 분리용 `a,t`를 반복한다. 각 `Player.log`에서 같은 맵의 `DECOLOAD_HASH`와 개수를 맞춘다. `summary.txt`에는 세부 로그가 빠진다.

```powershell
$env:MAPS_ = 'arche hello wind plum dd lost s7777 timeline exit'
$env:ROUNDS = '1'
$env:ARMS = 'a,p'
$env:ARMPRE = '{"a":"decoload dump va","p":"decoload dump vp","t":"decoload dump vt","b":"decoload dump vb"}'
$env:STEPS = "$warm|loadr check|{PRE}|vpool measure|prefetch {MAP}|wait 5|game {MAP}|decoload check|vpool|loadr status|offload keys|press|waitsongpos 5|offload keys|loadr status|quit"
Invoke-LoadVRun 'state-ap'
```

같은 맵의 두 덤프를 만든 직후에는 `decoload compare va vp`로 행 단위 대조도 가능하다. 파일명은 맵마다 재사용된다. `offload.sprites`, `offload.masks`, `offload.materials`, `offload.renderers`, `offload.visuals`와 나머지 비교에서 양수 표본과 `diffs=0`을 확인한다. 텍스처 채택이 있으면 `dwell.gpu`의 `n=taken`, `diffs=0`도 필요하다. GPU 읽기 오류도 차이로 센다. `N=0` 또는 `K=0`은 해당 기능의 동등성을 보인 회차로 세지 않는다. DD·PLUM은 실제 offload가 일어난 구간에서도 keys를 대조한다. 선택 교체·취소는 `prefetch {MAP}|wait 2|vpool|prefetch D:/얼불춤 맵 파일/HELLO (BPM) 2026/level.adofai|wait 2|vpool`로 보고, 다음 열기와 메뉴 복귀 후 `retiring`, `leases`, `vram`을 확인한다.

### 2. 같은 시각 픽셀 비교

후보 설정으로 시작해 한 프로세스에서 A와 후보를 두 번 연다. 먼저 `p`, 이후 `b`로 진행한다. 첫 대조는 입력 대기 장면이다. 두 번째는 양쪽 `game {MAP}|pause`를 모두 `game {MAP}|press|waitsongpos 5|pause`로 바꾸고 OUT을 분리한다.

```powershell
$env:MAPS_ = 'arche hello plum'
$env:ARMS = 'p'
$env:ROUNDS = '1'
$env:ARMPRE = '{"p":"set LoadVDecoPool true","b":"set LoadVDecoPool true|set LoadVTexPre true"}'
$env:STEPS = "$warm|set LoadVDecoPool false|set LoadVTexPre false|vpool measure|prefetch {MAP}|wait 5|game {MAP}|pause|songpos|framecmp mask none|framecmp ui exclude|framecmp noise A A2|framecmp assertzero A A2 png|resume|{PRE}|wait 12|game $seed|wait 12|vpool measure|prefetch {MAP}|wait 5|game {MAP}|pause|songpos|framecmp noise B B2|framecmp assertzero B B2 png|framecmp diff A B 0 png|framecmp assertpixels A B|resume|quit"
Invoke-LoadVRun 'pixels-p'
```

`waitsongpos`는 목표를 처음 넘은 프레임에서 풀린다. `songpos`가 다르면 같은 시각의 증거에서 제외한다. 각 쌍의 정지 노이즈가 0이고, 가리지 않은 A/B 전체에서 `changed=0`, 모든 RGBA 최대 차이 0이어야 한다. 실패하면 다음 회차에서 덮어쓰기 전에 모드의 `framecmp` PNG를 별도 보존한다. 인스턴스 생성 순서가 달라져 셰이더·재질 정렬 동점이 깨지는지 본다. 입력 대기 장면만으로 완주를 판정하지 않는다.

### 3. 메뉴 최악 프레임과 열기 ABBA

한 호출에 한 맵, `ARMS=a,p`, `ROUNDS=2`로 두 라운드를 이어 돌리면 `a,p,p,a`다. 같은 측정 세션에서만 비교한다. 각 점은 별도 게임 프로세스다. `a,b`와 `a,t`도 같은 순서로 각각 별도 출력 경로에 기록한다. 최초 캐시 생성과 캐시가 찬 회차를 섞지 않는다. 우선 계측 없는 벽시계를 보고, 단계 합계는 별도 hot 회차에서 수집한다.

```powershell
$env:ARMPRE = '{}'
$env:ARMS = 'a,p'
$env:ROUNDS = '2'
$env:MAPS_ = 'arche'
foreach ($n in 0,2,5) {
    $env:STEPS = "$warm|vpool measure|prefetch {MAP}|wait $n|game {MAP}|vpool|wait 2|quit"
    Invoke-LoadVRun "sim-$env:MAPS_-$env:ARMS-$n"
}
```

실제 CLS는 `문서/A Dance of Fire and Ice/Worlds`에 시험용 연결을 하나만 만든다. HELLO 폴더에서 `level.adofai` 한 개를 확인했다. Arche 폴더에는 다른 난이도도 있어 디렉터리를 그대로 연결하면 FULL이 아닌 파일이 먼저 잡힐 수 있다. FULL은 선택한 파일만 `main.adofai`로 연결하고 리소스가 같은 상대경로로 보이는 별도 시험 폴더를 사용한다. 반드시 `[cls] 고름`의 실제 경로와 파일 크기를 확인한다. 같은 키 자동 선택으로 체류 시간이 늘지 않도록 목록이 안정될 때까지 LevelPrefetch를 잠시 끈다.

```powershell
$worlds = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'A Dance of Fire and Ice/Worlds'
$link = Join-Path $worlds 'SFLoadVHello'
$target = 'D:\얼불춤 맵 파일\HELLO (BPM) 2026'
if (!(Test-Path -LiteralPath $worlds) -or (Test-Path -LiteralPath $link)) { throw 'Worlds 경로 또는 기존 연결 확인' }
$env:MAPS_ = 'hello'
New-Item -ItemType Junction -Path $link -Target $target -ErrorAction Stop | Out-Null
try {
    foreach ($n in 0,2,5) {
        $env:STEPS = "$warm|set LevelPrefetch false|cls|wait 12|set LevelPrefetch true|vpool measure|clsshow SFLoadVHello|wait $n|clsgame|vpool|wait 2|quit"
        Invoke-LoadVRun "cls-hello-$env:ARMS-$n"
    }
} finally {
    $j = Get-Item -LiteralPath $link -Force
    if ($j.LinkType -eq 'Junction' -and $j.Target -contains $target) { [IO.Directory]::Delete($link, $false) }
    if (Test-Path -LiteralPath $link) { throw '시험 연결 확인 필요' }
}
```

추가 단계 계측은 `$env:PROBE='0'`을 유지하고 다음처럼 한다. `PROBE=1`은 runner가 cold 표지를 만들기 때문에 hot 시험으로 쓰지 않는다.

```powershell
$env:MAPS_ = 'arche'
New-Item -ItemType File -Path $hot -ErrorAction Stop | Out-Null
try {
    $env:STEPS = "$warm|loadb start on|vpool measure|prefetch {MAP}|wait 5|game {MAP}|vpool|press|wait 8|quit"
    Invoke-LoadVRun "hot-arche-$env:ARMS-5"
} finally { Remove-Item -LiteralPath $hot }
```

각 회차의 두 번째 `게임 화면 맵 열림`은 2초 대기를 포함한다. 동일하게 빼거나 포함했다고 표기한다. `[시작시간]`, `[이미지]`의 단계 합계, 넣기·기다림, `menuSeconds`, `menuWorstMs`, `fillWorstMs`, N/M/K/J를 같이 적는다. 중첩 단계와 작업 스레드 합계를 벽시계에 더하지 않는다. `profsamp` 단독으로 네이티브 복제 시간을 판정하지 않는다.

### 4. 완주

```powershell
$env:MAPS_ = 'arche'
$env:ARMS = 'a,p'
$env:ROUNDS = '2'
$env:STEPS = "$warm|vpool measure|prefetch {MAP}|wait 5|game {MAP}|vpool|press|waitend 1050|vpool|quit"
Invoke-LoadVRun "full-$env:MAPS_-$env:ARMS"
```

`hello`, `plum`도 맵별로 반복하고 `a,b`도 같은 조건으로 확인한다. runner 제한은 회차당 20분이다. `곡이 끝나지 않음`, `시간 초과`, `단계 실패`, `ERR`, `DECOLOAD_ERROR`가 있으면 회차를 제외한다. `곡 끝남`과 `[곡]` 요약이 있는 완주끼리 끊김 수와 최악 프레임이 모두 같거나 좋아야 한다. 시험 후 설치 DLL 두 개의 해시와 설정 복원, 임시 연결 및 probe 표지 제거를 확인한다.

## Claude 게임 측정 (12-16 11시, 기각)

Arche FULL, eLadia 를 먼저 열고(지난 프리팹 참조) `prefetch|wait 5|game`, 판마다 새로 켬, 같은 세션 ABBA.

| | 끔(a) | 둘 다 켬(b) |
|---|---|---|
| 열기(2초 포함) | 13.0 / 13.1 / 13.4(cold probe) | 14.5 / 14.5 / 15.2(cold probe) |
| 장식 꺼냄 / 원래 길 | 0 / 28828 | 28828 / 0 |
| 장식 만들기(이미지 로그) | 5340·5389ms | 5233·5176ms |
| UpdateDecorationObjects(cold) | 6212ms | 6158ms |
| 텍스처 받음/버림, 넣기, 기다림 | 0, 1481~1487ms, 2~29ms | 105/3, 1124~1146ms, 467~486ms |
| 장면 전환 에셋 정리 | 481~492ms | 634~640ms (보관 100만 객체) |
| 채우는 동안 최악 프레임 | - | 80~82ms, 끊김 14~15번 |

- 보관 꺼냄으로 줄어든 장식 시간은 0.05~0.2초뿐(기존 DecoLoadPipeline 이 복제를 이미 겹쳐서 메인 스레드 몫이 작음).
- 텍스처는 넣기 -0.35초를 대조용 다시 준비 기다림 +0.47초가 지움.
- 계측 단계 바깥에서 약 1.5~1.8초가 늘었고(장면 전환 쪽 추정, 원인 미확인), 채우기 중 80ms 끊김.
- 결론: 기각. 기본 꺼짐 그대로, claude/v3-282port 에 합치지 않음.
