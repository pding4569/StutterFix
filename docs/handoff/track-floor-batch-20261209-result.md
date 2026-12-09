# TrackFloorBatch 구현 결과 — 2026-12-09

## 완료 범위와 검증 상태

- 작업 폴더는 `E:/StutterFixWork/wt-trackbatch`만 사용했다. 다른 worktree를 열거나 수정하지 않았다.
- 게임 실행, DLL 설치, Unity 번들 빌드, 커밋은 하지 않았다.
- `TrackFloorBatch` 설정을 추가했고 기본값은 `false`다. `Main.ApplyConfig`와 일반 설정 적용 경로에 연결했다.
- 최종 지정 빌드: `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` — **오류 0개, 경고 71개**, 종료 코드 0. 출력은 `bin/PlayerAuto/StutterFix.dll`이다. 빌드 로그에서 새 TrackFloorBatch 파일의 경고는 없었다.
- CPU 순서/구간 정책 검사: **530,034개 조건 통과**. 게임 화면 일치나 FPS 검증을 뜻하지 않는다.
- 게임 내 `framecmp threshold 0` 검증과 실제 활성 그룹 수, 성능, 보임 알림의 Unity 실측은 아직 미검증이다. 배포·기본 켬으로 승격할 근거는 없다.

**현재 산출 DLL의 런타임 선행 조건:** 기존 `stutterfix_floorinst.manifest`의 Assets에는 `FloorMeshCarrier.shader`만 있다. `FloorGlowCarrier.shader`를 포함한 번들은 Claude가 만들어야 한다. 기존 번들 바이너리/매니페스트는 수정하지 않았다. 새 셰이더가 없거나 지원되지 않으면 원래 렌더러를 유지하고 `FloorGlowCarrier missing/unsupported; original renderers`를 기록한다. 따라서 현재 DLL을 그대로 설치해 얻은 동일 화면은 새 운반 경로의 검증이 될 수 없다.

## 구현

### 운반 메시와 정렬

`TrackFloorBatch.cs`에서 `scrLevelMaker.listFloors`의 FloorMesh 렌더러와 `topGlow`를 모은다. 메시 종류별로 따로 그리지 않고, 각 타일의 원래 정점·색·UV·UV2·삼각형과 각 sprite의 원래 정점·UV·삼각형을 그대로 이어 붙인다. 행렬을 CPU에서 정점에 미리 곱하지 않는다. `uv3.x`는 종류별 칸, `uv3.y`는 타일 0/글로우 1이다.

정렬 키는 `(SortingLayer 실제 값, sortingOrder, 실행 중 shader instance ID, material instance ID)` 오름차순이다. 셰이더 ID 36/436 같은 관측값을 하드코딩하지 않았다. 순서 정책은 `TrackFloorBatchPolicy.cs`로 분리해 오프라인 검사에서도 실제 코드를 사용한다.

약 512개 draw, 즉 보통 타일 약 256개마다 연속 구간을 만든다. 같은 `sortingLayer/sortingOrder` 동점 집합은 구간 경계에서 쪼개지 않는다. 종류별 최대 1023칸을 넘으면 거절한다. 셰이더·재질까지 같은 미확정 동점, 서로 다른 정렬 층/게임 층/z, 다른 타일 상수, 다른 glow texture가 한 구간에 섞여도 거절한다.

운반 렌더러는 구간 최저 sortingOrder를 사용한다. 구간 내부 원본 순서는 index buffer가 보존한다. 구간 양 끝을 포함한 범위에 보이고 출력이 있을 수 있는 외부 렌더러가 있으면 전체 구간을 원래 경로로 주차한다. 이 보수적인 경계 처리 덕분에 기존 장식 운반기의 ±2e-4 z 이동을 새 경로에 추가하지 않아도 된다. 활성 구간들끼리는 순서 범위가 분리되고, 외부 draw는 구간 전체 앞이나 뒤에만 남는다. 거리 정렬이 xy에도 의존하는 카메라는 지원하지 않고 주차한다.

### 기존 ObjFloorBatch 구조 재사용

- `ObjFloorBatch.LoadTrackShader()`로 동일 AssetBundle 객체를 공유한다. 같은 번들을 두 번 `LoadFromMemory`하지 않는다. `Main.Unload`는 트랙 운반기를 먼저 정리한 뒤 장식 운반기와 번들을 정리한다.
- `ObjFloorBatch.ConstKeyFast`의 상수 해시와 기존 게임 함수 후처리 경로를 공유한다. `Touch`, `PropTouch`, `Intrude`, `BlockVis`가 새 운반기로도 전달된다. 색 setter/`SetIconColor`, 스타일·아이콘·정렬·메시 변경 경로를 새로 복제 설치하지 않았다.
- `FloorMatrices/FloorProps`는 각각 `float4[4092]`, `GlowMatrices`는 `float4[4092]`, `GlowProps`는 `float4[3069]`다. 바뀐 칸 범위만 전송한다. 보이지 않는 칸은 기존 운반기처럼 행렬을 0으로 만든다.
- 주차·활성화·원본 `forceRenderingOff` 복원·상수 변경 시 반환·DEV/AUTOTEST 감사 구조를 따른다.
- 두 종류 운반 렌더러가 새로 생길 때 서로의 외부 렌더러 검사에도 알린다.

### 보임 알림 — ‘추가(오전)’ 대응

로컬 게임 DLL을 읽기 전용으로 디컴파일/IL 검사했다. `scrFloor.Start`가 타일과 glow의 `isVisible`을 읽고, `OnBecameInvisible`이 `topGlow.isVisible`을 읽는 것을 확인했다. 해당 어셈블리의 `scrFloor`에서 getter를 호출하는 메서드는 이 두 곳이었다. `OnBecameVisible`은 실제 게임 함수를 그대로 호출하므로 holdLength에 따른 다음/이전 타일 켜기도 보존한다.

원래 렌더러를 숨기는 동안 기존 `BlockVis` 앞 패치로 Unity의 타일 보임 알림을 막는다. 설치 시 이 필수 패치가 실제로 등록됐는지도 확인하며, 없으면 새 기능을 활성화하지 않는다. 각 렌더러가 원래 보였을지는 해당 층을 그리는 카메라 절두체와 bounds로 계산한다. 깊숙이 안/멀리 밖은 bounds를 감싼 구로 빠르게 판정하고 가장자리만 정확한 AABB 검사를 한다. glow의 flip이 비대칭 pivot의 bounds를 옮기는 경우도 공간 구간의 보수적인 bounds가 덮는다.

타일·glow의 논리 보임을 먼저 확정한 다음, 타일 보임이 바뀐 경우에만 게임 원래 알림을 부른다. `scrFloor.Start/OnBecameInvisible`의 getter를 `TrackFloorBatch.IsVisible`로 바꿔 숨긴 glow의 실제 `isVisible=false`를 잘못 읽지 않게 했다. 타일 GO에 있는 원래 콜백을 glow 전이마다 중복 호출하지 않는다. 원본 glow GO에 별도 보임 콜백 스크립트가 있으면 그 glow는 후보에서 제외한다.

주차하는 프레임에는 Unity가 아직 숨김 상태의 `isVisible`을 가지고 있을 수 있다. 그 프레임까지 논리 보임과 알림 차단을 유지하고 원래 함수를 통해 상태를 넘긴다. 정리할 때도 이 알림을 처리한 뒤 원본 소유권과 자원을 놓는다. 이 구현의 게임 내 일치 여부는 아래 `viscmp` 및 장시간 재생으로 확인해야 한다.

### 외부 draw와 출력 0

맵 열기 끝에 inactive 객체까지 포함한 렌더러 표를 한 번 만든다. 구간 내부와 **양 끝 동점**에 해당하는 외부 렌더러 참조를 저장한다. 기존 정렬/깊이/LightUp 등의 후처리는 새로 들어오거나 순서를 옮긴 렌더러도 표에 반영한다. 그 프레임의 enabled/active/forceRenderingOff, 층·순서와 절두체 판정으로 외부 draw를 확인한다.

sprite가 null이면 geometry가 없으므로 출력 0이다. 색 알파 0 판정은 외부 MPB와 키워드가 없는 `Sprites/Default`에만 적용하며, `SpriteRenderer.color.a == 0` 또는 재질 `_Color.a == 0`인 경우만 제외한다. 알 수 없는 셰이더·MPB·음수 알파 등을 0이라고 추측하지 않는다. 다른 종류 렌더러는 출력이 있을 수 있는 것으로 취급한다. 이 판정은 지시서의 알파<=0보다 보수적이며, 덜 묶일 수는 있지만 미확정 draw를 건너뛰지 않는다.

### 매 프레임 비용, 공존, 정리

전체 15,000 타일에 대한 순회는 Build/census 시점에만 한다. 매 프레임에는 구간 bounds를 검사하고, 화면과 겹치는 유효 구간의 구성원만 확인한다. 구간 bounds가 넓으면 실제 보이는 수보다 더 많은 구성원을 검사할 수 있다. 주차 구간의 재시도는 15프레임 간격이고, 보이는 draw 48개 이상에서 활성화하며 24개 미만이 30프레임 넘게 이어지면 주차한다. `checked/frames`, `active/retired`, 주차 횟수를 진단에 남긴다. 이 구조의 실제 CPU 이득은 아직 측정하지 않았다.

`TileCull`의 실제 renderer.enabled를 그대로 따른다. 해당 기능의 want 상태나 설정은 바꾸지 않는다. `RecolorDefer`가 flush하며 쓰는 스타일·메시·가상 color setter는 공유 후처리/화면 진입 재검증으로 확인한다. `ColorFast`의 forceRenderingOff 경로는 오브젝트 장식용 sprite 경로다. `FloorLateFix`와 게임 `LateUpdate`가 쓰는 알파, 색·아이콘 색·UV2Offset 및 `_Flash`, glow 색·재질 색·flip·sprite·enabled는 화면을 걸치는 구간에서 확인한다. `hasChanged`를 다른 기능과 빼앗아 쓰지 않고, 현재 원본 행렬도 대조한다.

게임의 트랙 이동/등장/사라짐·회전 경로는 실제 대상 타일이 속한 구간만 반환한다. `FloorAnim`이 원래 게임 TweenFloor를 우회하는 경로도 기존 TileCull pin 알림 지점에서 새 운반기에 전달한다. PinTileCull 진단 설정이 꺼져 있으면 TileCull을 추가로 pin하지 않는다. 불투명도 전용 빠른 경로는 공간을 바꾸지 않으므로 유지한다. 원래 스크립트와 애니메이션은 계속 실행된다.

상수·메시·sprite·순서·위치가 변해 구간의 전제가 깨지면 그 구간은 현재 곡에서 제외한다. 구간 안에 원본 하나만 복귀시키면 교차 순서 문제가 생길 수 있으므로 장식 운반기의 단일 ejection을 그대로 적용하지 않았다. 안전한 전체 구간 반환을 택했다. 자동 재구성은 하지 않으며 진단용 `rebuild`를 제공한다.

DEV/AUTOTEST에서는 가시 구성원을 순환하며 재질 CRC/상수 키 및 원본 메시의 정점·색·UV·UV2·삼각형 해시도 감사한다. 놓친 변경이 보이면 auditMiss를 올리고 구간을 반환한다. 감사는 게임 전체의 매 프레임 정확성 증명이 아니다.

`ForgetLevel`, 새 맵 열기, MakeLevel/ResetScene/편집 복귀, scene unload, controller 변경, 설정 끔, Main.Unload에서 원본 렌더러와 버퍼·mesh·material을 정리한다. 곡 종료 시 `[트랙 묶기] 곡 끝` 요약을 기록한다.

## 번들 준비 — Claude 수행

실제 소스는 `tools/gpudeco-lab/GpuDecoDrawCollapseProbe.cs`이며, `prepare.ps1`이 지시서의 `project/Assets/Editor` 위치로 복사한다. 두 파일을 함께 갱신했다. `CollapseBundle`은 `stutterfix_floorinst`에 두 셰이더를 넣고, 번들을 다시 열어 두 asset과 isSupported를 확인한다. 현재 ignored project 폴더에도 수정한 Editor 소스와 두 셰이더를 복사해 두었다.

같은 worktree에서 다음 순서로 준비한다. 이번 작업에서는 아래 Unity 명령을 실행하지 않았다.

```powershell
Set-Location E:/StutterFixWork/wt-trackbatch
powershell -NoProfile -File tools/gpudeco-lab/prepare.ps1
# Unity 6000.3.10f1: project=tools/gpudeco-lab/project, executeMethod=GpuDecoLab.CollapseBundle
# 예: 해당 Unity.exe에 -batchmode -quit -force-d3d11 -projectPath <위 절대 경로> -executeMethod GpuDecoLab.CollapseBundle -logFile <이 worktree 내부 로그 경로>
# 결과 bundle manifest에 두 Assets/Shaders/*Carrier.shader가 들어 있는지 확인한다.
dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1
```

번들을 만든 **뒤에** C#을 다시 빌드해야 새 EmbeddedResource가 DLL에 들어간다. DLL 설치와 게임 실행은 후속 검증 담당자가 수행한다.

## 오프라인 확인 근거

```powershell
dotnet run --project tools/optimization/TrackFloorBatchCheck -c Release
# TrackFloorBatchCheck PASS checks=530034 scope=CPU_order_and_interval_boundaries game_pixels=UNTESTED
dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1
# 경고 71개 / 오류 0개
git diff --check
```

검사는 15,000 타일+15,000 glow의 독립 LINQ 기준 정렬과 운반 구간을 펼친 순서를 비교했다. shader ID의 두 가지 선후관계, 음수 material ID, +10 동점, 1/2/3/255/256/511/512 draw 경계와 끝점/내부 외부 draw를 포함한다. 한 동점 집합이 너무 크면 경계를 쪼개지 않고 admission에서 거절할 수 있는지도 확인했다.

읽기 전용 ILScan에서 현재 게임의 이동 대상 메서드가 `<StartEffect>g__TweenFloor|17_0(scrFloor, ref ...DisplayClass...)`임을 확인했다. 설치 코드는 직접/중첩 형식과 static local function까지 찾아 패치하며, `scrFloor target` 경로를 찾지 못하면 활성화를 거절한다.

제공된 기존 랩 증거 `tools/floorglow/trial3-branch-full-results.csv`의 240행과 `trial4-unity-controls-results.csv`의 12행이 모두 diff_bytes=0임을 읽어 확인했다. 이 GPU 실험을 이번에 다시 실행한 것은 아니며, 해당 합성 장면의 결과를 실제 게임 장면의 일치로 확대하지 않는다.

로컬 확인 로그는 `tools/optimization/out/trackbatch/{build.txt,policy-check.txt,move-hooks.txt,isvisible-callers.txt}`에 있다. 생성 project/cache와 이 로그 폴더는 기존 ignore 규칙을 따른다.

## 게임에서 확인할 명령

AutoTest 명령이며, 이번 작업에서는 실행하지 않았다. `set`은 묶음 종료 시 설정을 원래 값으로 돌린다. `trackbatch on/off` 직접 명령도 있지만, 재현 묶음에서는 `set TrackFloorBatch true/false`를 권장한다.

| 명령 | 용도 |
|---|---|
| `trackbatch` | enabled, groups, active, retired, draw/glow 수, 감사·쓰기·주차·보임 카운터 |
| `trackbatch detail` | 구간 순서 범위, 활성/제외 사유, 외부 렌더러 수, 실제 shader ID |
| `trackbatch check` | 활성 구간의 pose/props/const/숨김 불일치 |
| `trackbatch park` | 원본 경로를 유지하는 진단 주차 |
| `trackbatch run` | 진단 주차 해제; 15프레임 재시도 시간을 둔다 |
| `trackbatch viscmp` | 고정 장면에서 주차 후 2프레임 이상 지난 뒤 논리 보임과 실제 Unity 보임 대조 |
| `trackbatch rebuild` | 현재 장면 기준으로 다시 만들기. 일반 성능 근거와 분리할 것 |
| `floorcensus` | 원본 주차 상태의 타일/외부 렌더러 분포. 활성 운반 중에는 원본이 숨겨져 원래 의미와 다르다 |

HELLO의 원하는 시점에 도착한 뒤 아래 묶음을 반복한다. 예시는 50초다. `open` 인자는 실제 맵의 `.adofai` 경로로 치환한다.

```text
keep
set TrackFloorBatch true
open <HELLO 맵의 .adofai 절대 경로>
auto on
play
waitsongpos 50 120
pause
framecmp mask none
trackbatch
trackbatch detail
trackbatch park
wait 0.2
floorcensus
trackbatch viscmp
framecmp noise A N
framecmp assertzero A N
trackbatch run
wait 1
trackbatch detail
trackbatch check
framecmp grab B
framecmp diff A B 0 png
framecmp assertpixels A B
trackbatch park
wait 0.2
trackbatch viscmp
framecmp grab A2
framecmp assertzero A A2 png
trackbatch run
resume
```

`mask none`으로 화면 전체, threshold 0, changed=0 및 maxRGBA 모든 채널 0을 요구한다. `assertzero`는 noise/원본 복귀 상태에도 적용한다. 원본/운반 비교는 의도적으로 renderer 소유권이 달라지므로 `assertpixels`를 사용한다. B에서 **active>0인지 반드시 확인**한다. groups=0/active=0이거나 모두 retired이면 동일 화면이어도 운반 경로 통과로 세지 않는다. 그런 경우 detail의 거절/주차 사유를 우선 기록한다. 진단 rebuild로 따로 셰이더를 격리 확인할 수 있지만, 그 결과를 처음부터 계속 재생한 경로의 근거로 바꾸지 않는다.

확인할 맵·시점:

- **HELLO:** 30, 50, 60, 70, 80, 125.6, 150초. 50~80초는 원래 숨김 상한 측정 구간, 30초는 실제 비영 glow, 150초는 glow 알파 0 및 불필요한 외부 draw 오판 여부를 확인한다.
- **Lost Requiem:** 41/50/62초, 280/290/300초, 531.8초. 특히 290초는 타일 스크립트·알파·보임 알림 퇴행을 확인하고, ObjFloorBatch와 동시 켬도 따로 확인한다.
- **Windflower 99초**, **1KXYZO의 크기 변경 구간:** 스타일/메시 교체와 공간 변경 직전에 관련 구간만 원본으로 반환하는지 확인한다. 나머지 타일이 사라지지 않아야 한다.
- HELLO를 끝까지 재생하고 에디터 복귀→다시 재생→다른 맵 열기를 반복한다. 새 맵의 groups/retired 상태가 이전 곡을 물려받지 않고, 설정 끔/Unload 뒤 원본 forceRenderingOff가 복원돼야 한다.
- TileCull/RecolorDefer/ColorFast/FloorAnim/FloorLateFix의 평소 설정 조합 및 진단용 끔 조합에서 같은 화면 절차를 수행한다. 모든 조합의 실측 완료를 이번 결과로 주장하지 않는다.

성능은 동일 설정·동일 맵을 새로 열어 `TrackFloorBatch false/true` 별도 재생으로 비교한다. 50~80초의 프레임 시간, 끊김, active/retired와 checked/frames를 함께 기록한다. framecmp의 정지 장면이나 `rebuild` 직후만으로 성능 이득을 주장하지 않는다. +16.3%는 지시서의 정직한 숨김 상한이며 이번 구현의 측정값이 아니다.

## 남은 한계

- D3D11, 같은 층을 그리는 단일 평행 직교 카메라, 같은 z/타일 상수/glow texture인 정적 구간만 합친다. 원근·기울어진 카메라·사용자 정렬 축·다중 해당 카메라는 원본 경로다.
- MPB, sprite mask, SortingGroup, 키워드, 다른 sprite draw mode 등 미지원 상태는 후보 제외/구간 반환이다. 일치 전제를 좁힌 만큼 실측 가능한 이득이 상한보다 작거나 없을 수 있다.
- 위치·상수·sprite·메시·정렬 변경 후 구간을 자동 재구성하지 않는다. 실제 맵에서 많은 구간이 제외되면 효율이 감소한다. `detail`로 원인을 먼저 확인해야 한다.
- 모든 임의 모드가 직접 생성한 렌더러나 native setter로 수행한 변경을 포괄적으로 가로채지는 않는다. 게임의 확인한 생성/정렬/이동 경로와 공유 후처리를 사용한다. 기존 census 밖에서 이 경로를 거치지 않고 들어오는 외부 draw, 직접 변경된 shader/mesh/SortingGroup 등에 대한 일반적인 무조건 일치 보증은 없다.
- DEV/AUTOTEST 감사가 늦게 잡는 변경도 가능하다. 감사 오류 0, 짧은 정지 장면 0픽셀만으로 곡 전체·모든 맵 정확성을 확정하지 않는다.

후속 우선순위는 번들 갱신 → 실제 active 확인 → HELLO 50~80초 threshold 0 → Lost 290초 보임/알파 → 원본 복귀/맵 전환 → 같은 구간 성능 비교다.

## Claude 게임 측정 (2026-12-09 오후, HELLO 2026, 2560x1600, GpuDeco 0)

고친 것 (이 커밋):
- 후보 0개 원인 3가지: 맵 열기 끝에는 타일 메시가 아직 없음(첫 재생 프레임에 만듦), SpriteRenderer 의 내부 속성 블록(_MainTex 만)은 허용(GlowBlockOk), 글로우 GO 의 `ToggleVisible`(보이면 scrFloor 켬)도 알림을 막고 흉내(BlockToggle/NotifyGlow).
- 묶음 0개 원인: 타일 층 9 / 글로우 층 14 가 다름(한 카메라가 두 층을 같이 그릴 때만), 아이콘(텍스처·각도·크기·뒤집기)이 타일마다 다름 → 칸별 값(uv2Offset.w = 묶음 안 아이콘 텍스처 0~7, alphaPad.yzw)으로. 셰이더 생성기 tools/floorglow/generate.py 를 고침(로컬, 게임 유래라 커밋 안 함). 열쇠 440종 → 16종.
- 곡 중 트랙 스타일 바꾸기(SetTrackStyle: 메시·재질 열쇠가 바뀜)로 22묶음 중 14~20 은퇴 → 바뀜이 8프레임 멈추면 그 묶음만 다시 만듦(Rebuild, 열쇠 바뀌는 곳에서 끊는 Chunk). 타일 이동(ffxMoveFloorPlus)은 은퇴 대신 칸 행렬·범위 갱신(z 같을 때).
- 매 프레임 비용: 끼어들기 처리 2.43ms → 0.2ms (이분 탐색, 자식 캐시, 순서 안 바꾸는 장식 후처리 제외), 구조 검사는 후처리·감사로, 매 프레임 읽기는 글로우 색 + 타일 _Alpha/_Flash 만.

측정 (HELLO 50~80초, 한 판씩):
| 상태 | FPS | 메인 ms |
|---|---|---|
| 끔 | 294.2 | 2.99 |
| 켰다가 끔(패치만 남음) | 292.3 | 3.03 |
| 켬 + 모두 주차(park) | 242.8 | 3.97 |
| 켬 | 233.3 | 4.22 (Sync 0.50) |

- 켜진 묶음은 대부분 3~5개(57~70개 중): 화면 안 타일이 묶음마다 적다.
- 다시 만들기 1번 평균 5.9ms, 최대 18ms (그 자체로 끊김). 곡 30초에 13번.
- **주차 상태도 1ms 느린 원인 후보**: 켜진 scrFloor 가 끔보다 많다(50초: 941 대 795), 그래서 TileCull 이 관리에서 빼 렌더러 켜짐도 1301 대 1046. 보임 흉내 → 원래 알림 넘겨주기에서 scrFloor 가 꺼지지 않고 남는 경로가 있다(미확정). `trackbatch floors` 로 셀 수 있다.
- 화면 비교: 묶음 1개만 켜진 47초에 1600픽셀(최대 62) 차이, 일시정지 중 자체 변화(약 200~1000픽셀)와 섞여 판정 보류.

결론: 지금 형태로는 손해. 기본 끔 유지. 다음에 할 것: scrFloor 켜짐 수가 끔과 같아지게 넘겨주기 고치기 → 주차 상태 = 끔 FPS 확인 → 켬 이득 재기(상한 +12.5~16%).
