# Load X 결과 · 2026-12-16

`E:/StutterFixWork/wt-loadX`의 `claude/load-x`에서 작업했다. 코드 기준 `147db1b` 위에 명세 커밋 `ceb2cfe`가 있었다. `LoadXOffloadPrepFast`는 기본 꺼짐이다. Player와 PlayerAuto 빌드 모두 오류 0개이며, `LoadCheck`의 고정 이름 필드 참조 불일치도 0개였다. 오프라인 이미지 오프로드 검사 53개가 통과했다. 9맵 실게임 대조와 성능 수치는 아래 실행에 남아 있다.

## 변경과 동등성 근거

| 파일 | 변경 |
|---|---|
| `ImageOffload.cs` | 한 번의 `PrepVfx` 동안 스프라이트 캐시 키에서 Entry를 직접 찾는다. 효과 순회에서 이미지 효과만 예약 집합에 담고, 제외 사유가 정해진 뒤의 `eventTag` 조회를 생략한다. 태그 하나는 그대로 쓰고, 여러 태그가 든 같은 리스트 참조의 판정은 재사용한다. 리스트가 다르면 기존 NUL 결합 키와 첫 판정 재사용 규칙을 따른다. |
| `ImageOffload.cs` | Load R의 결합 경로에서 전역 장식 배열을 한 번 순회해 `First`, 파티클 제외, 시각 장식 순서를 모은다. 동일한 전역 Renderer 검색 결과를 형변환하면서 스프라이트 렌더러와 마스크를 솎는다. |
| `AutoTest.cs` | `loadtl late`를 추가했다. 장식 생성 완료, `scnGame.Play`, `PrepVfx` 뒤의 첫 세 관리자 호출에서 게임 하위 단계와 Harmony 패치 구간을 찍는다. |
| `StutterFix.cs` | 새 설정을 추가했다. `Main.Unload`에서 기존 오프로드 해제에 이어 시간표 Harmony 훅과 씬·카메라 이벤트를 해제한다. |

- 중복 효과를 판정하는 source-event 집합은 제외된 이미지도 계속 기록한다. `First`와 `Last`의 시각 계산 및 순서, 첫 제외 사유 우선순위, 스프라이트 별칭 키, 네이티브 텍스처 핸들 등록을 유지했다. 파티클 판정에는 게임의 `GetTaggedDecorations`를 사용한다.
- 게임의 `allDecorations`는 관리자 생성·관리 목록이다. 다른 씬이나 DDOL, 프리팹에 남은 장식의 `sourceLevelEvent`가 같은 이미지 키를 참조하면 기존 계획에 영향을 줄 수 있다. 바인딩도 비활성 객체·프리팹·다른 씬까지 포함한다. 전역 검색의 타입과 범위를 유지했다. 참조한 Unity DLL에서 제네릭 `Resources.FindObjectsOfTypeAll<T>()`는 같은 비제네릭 호출 뒤 순서대로 형변환한다.
- 결합 경로에서는 배열 변환과 순회를 합쳤다. 재질 전역 검색은 유지했다. `CaptureBindings`는 객체 배열을 모으며, 실제 스프라이트·재질·프로퍼티 블록 조회는 기존 곡 중 census가 수행한다. 이 값들은 곡 중 바뀔 수 있어 기존 조회 시점과 분할 예산을 유지했다.
- `offload prepcheck`는 다음 `PrepVfx` 한 번을 예약한다. 양쪽이 공통 스프라이트 등록 직후 상태에서 각각 계획을 계산한다. 같은 Entry의 `Key`, `Plan`, `Excluded`, 비트 단위 `First/Last`와 동일 카운터·VRAM 샘플에서 생성한 전체 준비 상태 문자열을 비교한다. 선택된 계획에서만 기존 텍스처 복구를 실행한 뒤 같은 시점에 두 바인딩 배열의 참조와 순서를 비교한다. 비교가 다르면 그 회차에 기준 계획 또는 기준 바인딩을 사용한다. `loadr check`도 기존 대조를 수행한다.

## Claude 실행용 loadprof.py

아래 PowerShell은 PlayerAuto DLL을 쓰는 게임 실행용이다. `loadprof.py`가 DLL을 설치하고 종료 시 복원한다. 작업 중에는 이 스크립트를 실행하지 않았다.

```powershell
$env:DLL = 'E:/StutterFixWork/wt-loadX/bin/PlayerAuto/StutterFix.dll'
$env:MAPS_ = 'arche hello wind plum dd lost s7777 timeline exit'
$env:PROBE = '0'
$env:ARMS = 'base,fast'
$env:ARMJSON = '{"base":{"LoadROffload":true,"LoadXOffloadPrepFast":false},"fast":{"LoadROffload":true,"LoadXOffloadPrepFast":true}}'
$env:ROUNDS = '1'
$env:OUT = 'E:/StutterFixWork/night-results/loadx-prepcheck'
$env:STEPS = 'timeout 600|wait 12|loadr check|offload prepcheck|game {MAP}|offload prepcheck status|loadr status|offload keys|quit'
py -3 E:/StutterFixWork/loadprof.py

$env:OUT = 'E:/StutterFixWork/night-results/loadx-preptime'
$env:ROUNDS = '2'
$env:STEPS = 'timeout 600|wait 12|loadtl|game {MAP}|wait 3|quit'
py -3 E:/StutterFixWork/loadprof.py
```

- 각 맵·각 arm의 `Player.log`에서 `[offload prepcheck] PASS`, `indexed=True`, `entryDiffs=0`, `statusEqual=True`, 바인딩 다섯 종류의 차이 0 및 배열 길이를 확인한다. `loadr status`의 `diffs`와 기존 `offload.*` 줄을 확인하고, `offload keys`의 `eligibleKeys` 및 `offeredKeys` 개수와 SHA-256을 arm끼리 대조한다. 실제 맡김 동등성은 DD·PLUM의 별도 재생에서 같은 곡 시각과 압력 조건으로, 맡김 수가 양수인 표본을 확인한다.
- 시간 판은 `> ImageOffload.Prepared`에서 `< ImageOffload.Prepared`까지의 차이를 본다. 이중 계산과 상세 계측을 끈 회차다. 스크립트가 라운드마다 arm 순서를 뒤집는다.

## 첫 LateUpdate

기존 `E:/StutterFixWork/night-results/loadtl6/arche-def-0/Player.log`에서 프레임 +57의 관리자 호출은 123.6ms, +58은 4.4ms였다. `PrepVfx`와 `ImageOffload.Prepared`는 +59였다. +57에 TightLate가 Quartz의 `scrDecoration.UpdatePosition` 패치를 감지해 원래 장식 순회를 택한 로그가 있다. 이 로그는 실행 경로를 보여주며 Quartz의 시간 비중은 후속 측정이 필요하다.

```powershell
$env:MAPS_ = 'arche dd'
$env:ARMS = 'base,fast'
$env:ROUNDS = '1'
$env:OUT = 'E:/StutterFixWork/night-results/loadx-late'
$env:STEPS = 'timeout 600|wait 12|loadtl late|game {MAP}|wait 3|quit'
py -3 E:/StutterFixWork/loadprof.py
```

- `after=Play` 또는 `after=FinishUpdateDecorations`의 `call=1`부터 본다. 타일링, 전체 마스크 캐시 갱신, 장식별 마스크 캐시 갱신, `TightLate.List`·호환성 검사, 패치별 시작/끝을 대조한다. 장식별 마스크 캐시 끝에서 `CheckUpdateFrameRateScreen` 시작까지는 게임 장식 순회와 그 안의 모드 작업을 포함한다. 중첩 구간은 한 번만 센다. `original=False`인 호출은 다른 패치가 원래 본문을 건너뛴 표본이다.
- 게임 코드는 타일링 대상 키와 장식별 마스크 갱신 목록을 사용 후 비운다. 첫 호출만 긴 현상을 설명할 수 있는 후보이므로 해당 구간부터 확인한다. JIT 가설은 같은 설정에서 `JitWarm`과 `JitWarmPlay`만 함께 끈 arm을 추가해 본다. 준비 비용과 전체 프레임도 함께 본다. 상세 계측은 콜백 종료 타임스탬프를 찍은 뒤 하위 구간을 출력한다.
- 124ms의 하위 원인과 변환 경로의 절감량은 실게임에서 확인해야 한다. 마스크·타일링·장식 위치 갱신의 실행 순서는 그대로 뒀다.
