# ImageOffload 구현 결과 — 2026-11-30 인계 작업

작업 위치: `E:\StutterFixWork\wt-v14prod`
브랜치/기준 HEAD: `claude/v3-282port` / `60caf65b44dbba5fe32dc5175263dd390c40dae1`

## 결과와 적용 범위

`Settings.ImageOffload` 기본 false, 설정창 토글, 독립 Harmony 소유자 `StutterFix.ImageOffload`, NORMAL Offer/Reclaim, 현재 참조 검사, 재사용 안전망, 수명 복원, AUTOTEST 명령을 구현했다. 게임 실행·설치 폴더 쓰기·git add/commit/push는 하지 않았다. 설치된 게임 DLL은 **읽기만** 해서 참조 및 해시를 확인했다.

안전하게 복원할 수 있다고 입증한 것만 맡긴다는 요청에 따라 다음 범위로 제한했다.

- 외부 PNG, RGBA32, 밉맵 1개, CPU 읽기 불가인 맵 `customSprites` 텍스처만 후보다. 이미지 로딩 경로를 추적하지 못한 것, 동일 객체의 여러 키 별칭도 제외한다.
- **DXT/PACL2 손실 압축, RGB24/ARGB32/JPG, 밉맵, 배경, 파티클, 편집기, 번들/공식/CLS/freeroam, GPU 장식 설정이 0이 아닌 판은 맡기지 않는다.** 편집기 중간 재생은 복원·제외 경로 검증 대상이다.
- 시간표 밖 실행, 조건부/입력/충돌 태그, 반복, 원본 이벤트 없는 효과, 유효하지 않은 시각, 외부 모드의 이미지 setter 패치가 있는 판도 제외한다.
- 압축·축소 설정을 재현한다고 가정하지 않는다. 기존 `ImagePrefetch`의 PNG 해독/축소 길로 다시 만든 결과가 **실제 GPU 원시 바이트의 SHA-256과 일치한 장**만 맡긴다. 다른 로더/축소/압축 경로 때문에 다르면 제외한다.

이는 제한된 범위의 구현이며 게임에서 기능·성능·픽셀 동등성을 승인한 결과가 아니다. DD의 효과 수치도 이번 구현으로 재측정하지 않았다.

## 게임 코드 조사 근거

아래 `파일:줄`은 모두 `E:\StutterFixWork\decompiled-20261124\Assembly-CSharp\` 아래다. 디컴파일 소스는 저장소에 복사하지 않았다.

디컴파일 원본 `E:\StutterFixWork\decompiled-20261124\Assembly-CSharp.dll`과 빌드가 참조하는 설치 폴더의 `Assembly-CSharp.dll` SHA-256이 같았다:

`4D4C6BE5661097A114456F8D35921274018E478AA8B267133BC258BE3C0C69A4`

전체 디컴파일에서 `StartEffect`, `StartEffectWithOffset`, `ScrubToTime`, `DoFFX`, `customSprites`, `GetOrAddSprite`, `AddTexture`, `SetSprite`, `SetCustomBG`를 검색하고, 호출부와 래퍼를 읽었다. 이미지 변경 소비자는 아래 두 효과와 초기 설정/로더 경로였다.

### 효과 실행 길

| 실행 길 | 디컴파일 근거 | 처리 |
|---|---|---|
| 일반 시간표 | `scrVfxPlus.cs:181`, `:183`, `:217`, `:223` — 재생 시작·일시정지 검사 후 `startTime - startEffectOffset` 순으로 시작 | 준비가 끝난 `effects`에 속한 효과만 허용. 키마다 가장 늦은 시작 시각을 계산. 음수 오프셋으로 늦어지는 경우까지 보수적으로 포함 |
| 준비/정렬 | `scnGame.cs:1790`, `:1803`, `:1812`, `:1816`, `:1818`, `:1820`, `:1840` — 조건부 목록/수동 실행 분리, PrepVfx 후 정렬 | `PrepVfx` 마지막 postfix에서 조사. `floor.plusEffects` 전체와 최종 시간표의 양쪽을 확인 |
| 반복(Beat/Floor) | `scnGame.cs:971`, `:1024`, `:1044`, `:1055` — 태그로 반복 횟수·간격을 정하고 ApplyEvent로 효과 생성 | eventTag가 있으면 이미지 제외. 동일 sourceLevelEvent를 가진 여러 효과도 제외하여 빈 태그 반복까지 보수적으로 차단 |
| 조건부 판정 | `scnGame.cs:993`, `:1000`, `:1070`, `:1081`, `:1799`; `scrPlanet.cs:805`, `:812`, `:924` | conditionalInfo의 true, 태그, 시간표 외 효과가 지정하는 키 제외. early/late/perfect/barely/miss 포함 |
| 실패 | `scrController.cs:643`, `:647` — conditionalFloor.lossEffects 실행 | 위 조건부 키 제외 |
| 체크포인트 | `scnGame.cs:1829`, `:1832`, `:1834`, `:1835` — 이전 바닥의 onCheckpointEffects를 다시 시간표에 넣음 | 조건부 키는 다시 시간표에 들어와도 계속 제외 |
| 키 입력 press/release·방향 입력 | `ffxSetInputEventPlus.cs:19`, `:28`, `:32`, `:34`, `:36`, `:42`; `scrPlayer.cs:677`, `:685`, `:687` | 입력 태그 효과는 runManually가 되며 지연 실행될 수 있음. 해당 키 제외 |
| 장식 충돌 이벤트 | `scrDecoration.cs:458`, `:460`; `scnGame.cs:1356`, `:1365`, `:1371`, `:1374` | 충돌 태그/runManually 효과의 키 제외 |
| 타일 착지/runOnHit | `scrPlanet.cs:1186`, `:1191`, `:1199`, `:1201`, `:1374`, `:1378`; `scrController.cs:1388`, `:1392` | runOnHit 또는 시간표 밖 이미지 효과는 제외 |
| 자유 이동/커스텀 선택 화면 | `scrPlanet.cs:1186`, `:1191`; `scnCLS.cs:1167` — 일반 runOnHit 제한 없이 DoFFX 실행 | freeroam/CLS 전체 제외 |
| 오프셋 예약 래퍼 | `ffxPlusBase.cs:98`, `:100`, `:105`, `:107`, `:111` — DOTween DelayedCall 후 StartEffect | 호출 원인이 조건부/수동이면 제외. 최종 이미지 소비자에도 복원 안전망 |
| 편집기·중간 시작·되감기/스크럽 | `scrVfxPlus.cs:260`, `:269`; `ffxPlusBase.cs:123`, `:129`; `scnGame.cs:1825`; `scrController.cs:1420`, `:2531`; `scrPlanet.cs:1382` | 스크럽/재생 전환 전에 전량 복원하고 계획 무효화. 편집기는 맡기기 전체 제외 |
| 메뉴 전용 실행 | `scnLevelSelect.cs:452`는 ffxMenuFoolSwirl, `:1085`는 WorldSelectorTile; `scrButterfliesOnFail.cs:12`는 ffxButterflyCircle | 맵 이미지 지정 경로 아님. 메뉴/공식/CLS에서는 맡기지 않음 |
| 효과 내부 직접 호출 | `ffxFloorDisappear_ZeroBehind.cs:9`는 공식 저품질 타일 소멸; `ffxCameraPlus.cs:94`, `:96`는 카메라; `ffxSetOptionsIcons.cs:23`, `:33`는 옵션 아이콘 | MoveDecorations/CustomBackground로 전파되는 경로가 아님 |
| 정적 효과 도우미 | `ffxFlashSprite.cs:15`, `ffxFadeIn.cs:20`, `ffxSpriteScale.cs:19` 및 Plus 래퍼 | 기존 객체의 활성화/색/스케일 변경. 기존 참조는 비활성·비가시 상태도 검사하므로 이미지 수명 종료로 오인하지 않음 |

### 이미지 지정·읽기·파괴 길

| 소비자 | 디컴파일 근거 | 보호 |
|---|---|---|
| MoveDecorations의 시각 장식 | `ffxMoveDecorationsPlus.cs:118`, `:392`, `:395`, `:409`, `:440`, `:441` | StartEffect 앞과 SetSprite 두 오버로드 앞에서 해당 텍스처 복원 |
| 파티클 이미지 변경 | `ffxMoveDecorationsPlus.cs:384`, `:388`; `scrParticleDecoration.cs:93`, `:95` | 파티클 초기 이미지 및 해당 태그의 대상에 파티클이 있는 이미지 변경 키는 영구 제외. SetSprite 안전망도 설치 |
| 커스텀 배경 효과 | `ffxCustomBackgroundPlus.cs:48`, `:54`, `:57`, `:65` | 배경 키 제외. SetCustomBG 앞 안전망 |
| 배경 초기/루프 스프라이트 | `scrCustomBackgroundSprite.cs:201`, `:204`, `:207`, `:212`; `scnGame.cs:1912`, `:1948`, `:1969`, `:1983` | baseSprite 제외. 표시/루프 SpriteRenderer도 현재 참조 검사에 포함 |
| 장식 초기화 | `scrDecoration.cs:553`, `:605`, `:652`, `:782`, `:801`, `:805`, `:905`, `:908` | Setup 전에 전량 복원·계획 무효화. GetOrAddSprite 캐시 접근도 보호 |
| Sprite/마스크 공유 | `scrVisualDecoration.cs:206`, `:227` — SpriteRenderer/SpriteMask/SpriteAlphaMask에 함께 대입 | 시각 장식·Unity SpriteMask·재질의 모든 텍스처 속성을 검사. 비활성/비가시도 제외하지 않음 |
| 필터/메시가 직접 읽는 텍스처 | `scrVisualDecoration.cs:88`, `:135`, `:154`, `:166`, `:187` — sprite.texture를 Blit/알파 마스크/메시 재질에 사용 | UpdateShader 앞 복원. 일반 재질뿐 아니라 renderer 전역/슬롯별 MPB 텍스처도 검사 |
| 맵 배경/타일 이미지 AddTexture | `scnGame.cs:426`, `:1540`; `ADOFAI/LevelData.cs:256`; `TextureManager.cs:185` | customTextures 자체는 후보가 아님. customSprites와 객체를 공유하면 제외. AddTexture의 기존 캐시 접근 앞 복원 |
| 이미지 생성·캐시 교체 | `TextureManager.cs:117`, `:185`, `:220`, `:229`, `:233`, `:239`, `:244` | LoadTexture 결과에서 경로 추적. GetOrAddSprite/AddTexture가 기존 텍스처를 보거나 교체하기 전에 복원 |
| 원래 이미지 설정 | `TextureManager.cs:117`, `:155`, `:165`, `:171`, `:211`, `:239` | 최초 축소·포맷·압축을 추측하지 않고 재해독 결과와 GPU 원시 바이트가 같은지 개별 확인 |
| 편집기 파일 선택 | `ADOFAI.LevelEditor.Controls/PropertyControl_File.cs:149` | 편집기 전체 제외 및 로더/Setup 안전망 |
| 메뉴 포털/썸네일 | `scnCLS.cs:1240`, `:1557`, `:1564`, `:2168` | customTextures/CLS는 후보 아님 |
| 파괴 | `TextureManager.cs:32`, `:40`, `:74`, `:82`, `:273`, `:295`, `:304`, `:320`, `:322`; `scnGame.cs:2273`, `:2275` | 두 CustomTexture/CustomSprite.Dispose 앞에서 Reclaim. 폐기 직전에는 버려진 내용을 다시 읽지 않아도 됨 |

모드 내부도 확인했다. `FastMove.cs:604`의 ImageBlock은 캐시된 메서드 대리자와 `LazySprite.Defer`를 쓴다. 게임 setter 패치에만 기대지 않고 ImageBlock/Defer에도 안전망을 설치했다. `LazySprite`의 미적용 pending 텍스처도 현재 참조로 센다. `ExitFix`의 가벼운 초기화는 편집 전환 앞 전량 복원으로 보호한다. 별도 GPU 텍스처 묶음을 가진 경로는 분석을 낙관하지 않고 `GpuDeco != 0` 전체 제외로 처리했다.

## 맡기기·복원 동작

1. 다음 `PrepVfx`부터 계획을 만든다. 초기 이미지 마지막 시각은 최소 0, 효과 이미지는 가장 늦은 시작/실행 문턱을 사용한다. 마지막 시각이 `곡 시각 - 10`보다 **엄격히 작아야** 한다.
2. 일반 게임의 PlayerControl 재생 중 약 1초마다 local `QueryVideoMemoryInfo`를 1회 호출한다. Budget > 0 및 CurrentUsage > Budget일 때만 후보를 검사한다. 예산 아래에서는 새 Offer/이미지 증명 작업을 시작하지 않고 대기 작업을 보류한다. 이미 요청한 readback의 결과 수집과 수명 경계 복원은 별도다.
3. 비활성 스프라이트/마스크, 파티클·배경 재질, 전체 재질 텍스처 속성, renderer 전역/슬롯 MPB, LazySprite pending까지 참조를 검사한다. 이미지를 쓰는 참조가 하나라도 있으면 맡기지 않는다.
4. 한 번에 증명 작업 1개, 프레임당 Offer 최대 1개. 작업 스레드에서 파일 읽기/PNG 해독/축소, 메인에서 원시 AsyncGPUReadback 결과와 SHA-256 비교. readback은 완료 콜백에서 해시를 보관하여 PNG 작업을 기다리는 동안 결과 유효기간이 지나지 않게 한다. 재질 참조·규격·네이티브 포인터를 다시 확인한 뒤 프레임 끝에 NORMAL Offer한다. readback 완료로 앞선 GPU 사용 완료도 확인한다. CurrentUsage가 줄 때까지라는 종료 조건은 쓰지 않는다.
5. 맡기는 동안 원본 PNG 바이트를 보관한다. 원시 픽셀은 네이티브 메모리이며 성공·제외·취소·실패 모두 명시적으로 해제한다. GPU 비교도 큰 관리 byte[]를 만들지 않는다. 보관한 PNG의 RAM 비용은 `sourceMB`에 표시한다.
6. Reclaim 후 보존된 것은 그대로 둔다. 버려진 것은 작업 스레드에서 다시 해독하고 SHA-256을 확인한 후, 같은 graphicsFormat의 임시 Texture2D에서 **기존 Texture2D 객체로 CopyTexture**한다. 목적지 GPU 원시 바이트도 확인한 뒤 소비자를 진행시킨다. 원래의 Sprite/CustomSprite/Texture2D 참조를 교체하지 않는다.
7. 파일 변경/읽기 실패 시 로그를 남기고 원래 게임 LoadTexture로 시도한다. 이 결과도 원래 해시와 같아야 채택한다. 다르거나 파일이 없어 실패하면 보관해 둔 원래 PNG로 복원한다. 바뀐 그림을 몰래 채택하지 않는다.
8. Reclaim 성공 여부와 내용 채움 필요 여부는 별도 보관한다. 채움 실패 뒤 재시도에서 두 번째 Reclaim의 결과로 첫 번째 폐기 사실을 잊지 않는다. 복원을 완료할 수 없으면 사용/파괴/안전망 제거를 진행시키지 않고 예외를 전파한다. 실패한 판은 추가 Offer를 중지한다.

## 수명·되돌리기 경로표

| 경계 | 처리 |
|---|---|
| 다시 하기/ResetScene | scrController.Restart/ResetCustomLevel, scnGame.ResetScene 앞에서 전량 Reclaim+내용 복원, 계획 무효화 |
| 편집기 재생/편집 전환·중간 시작 | scnEditor.Play/SwitchToEditMode 및 ScrubToTime 앞에서 동일 처리. 편집기에서는 후보 전부 제외 |
| 맵 열기/효과 또는 장식 재준비 | LoadCustomLevel, scnEditor.OpenLevel 두 오버로드, ApplyEventsToFloors, UpdateDecorationObjects, Setup 앞에서 복원. PrepVfx에서 새 계획 |
| 메뉴/새 씬 | QuitToMainMenu, scnEditor.QuitToMenu, scnGame.OnDestroy 앞에서 복원. activeSceneChanged도 보조 경계 |
| 개별 이미지 캐시 폐기 | CustomSprite/CustomTexture.Dispose 앞 Reclaim, 폐기된 내용은 다시 채우지 않음 |
| 설정 끄기 | 전량 복원 성공 뒤 전용 후크/runner/씬 구독/COM 장치 해제 |
| 모드 끄기·Main.Unload | Main.UninstallAll의 best-effort 정리 및 공통 Harmony 제거 **이전**에 Shutdown. 복원 실패를 Try로 삼키지 않음 |
| 앱 종료 | scrController.OnApplicationQuit 앞 및 Application.quitting에서 전량 복원 |
| 뒤로 가는 곡 시각 | 감지하면 복원·계획 무효화. 같은 계획으로 계속 맡기지 않음 |
| D3D11/readback/copy 미지원 | 전용 후크/runner를 설치하지 않고 1줄 로그. 기본 꺼짐일 때 전용 패치·씬 구독·매 프레임 호출 없음 |
| DXGI 인터페이스/호출 실패 | 해당 판 추가 Offer 중지 및 기존 lease 복원 시도. 실패 lease/안전망을 버리지 않음 |

## 빌드·오프라인 검증

최종 로그 및 아티팩트 해시는 `out/image-offload-evidence.json`을 기준으로 한다.

| 검사 | 결과 | 로그 |
|---|---|---|
| Player Release | 오류 0, 경고 69 | `out/image-offload-player-build.txt` |
| Debug | 오류 0, 경고 90 | `out/image-offload-debug-build.txt` |
| Player Release + AutoTestBuild=1 | 오류 0, 경고 66 | `out/image-offload-autotest-build.txt` |
| 오프라인 계약 검사 | 70개 PASS | `out/image-offload-offline-check.txt` |
| git diff --check | 통과 | 공백 오류 없음. csproj의 LF/CRLF 안내는 별도 |

재현:

```powershell
dotnet build StutterFix.csproj -c Release -p:Edition=Player
dotnet build StutterFix.csproj -c Debug
dotnet build StutterFix.csproj -c Release -p:Edition=Player -p:AutoTestBuild=1
dotnet run --project tools/image-offload-check/ImageOffloadCheck.csproj -c Release -- .
py -3 tools/image-offload-check/write-evidence.py
```

오프라인 검사는 게임/Unity를 실행하거나 게임 어셈블리를 로드하지 않는다. 실제 공용 PNG 재해독 코드와 기존 PNG/native decoder를 사용하여 다섯 필터·상하 방향·축소·네이티브/관리 결과 일치·손상/규격/비허용 포맷 거부·파일 삭제 후 frozen source 복원·픽셀 메모리 해제를 검사했다. DXGI는 가짜 COM vtable로 NORMAL=2, Offer 14/Reclaim 15/Budget 14, 구조체 크기, BOOL 폐기 결과, HRESULT 실패, 부분 초기화와 참조 해제를 검사했다. 이것은 실제 드라이버·Harmony 설치·수명 전환의 런타임 통과 증거가 아니다.

## Claude가 실행할 시험

여기서는 아래 명령을 실행하지 않았다. `<DD.adofai>`는 실제 DD 경로로 바꾼다. `set` 설정은 자동 시험 묶음 끝에 원래 값으로 복원된다. 두 성능 판은 각각 새 게임 실행으로 시작한다. 검증 판의 GPU readback/해시 비용은 성능 수치에 섞지 않는다.

### DD 전곡 끔/켬

공통:

```text
timeout 1200
auto on
set GpuDeco 0
set ImageOffload false
game <DD.adofai>
press
waitsong
offload status
quit
```

켬 판은 위의 `set ImageOffload false`만 `set ImageOffload true`로 바꾸고, `quit` 앞에 `offload restore`, `offload status`를 추가한다. 평균 FPS, p99/p99.9/최악, 18ms 초과 수, 330~415초 프레임 기록을 기존 도구로 비교한다. CurrentUsage/Budget, offered/MB/sourceMB, 제외 이유, 안전망 횟수도 확인한다. **offered=0인 판은 기능 검증 성공으로 세지 않는다.**

### verify·복원·다시 하기(별도 진단 판)

```text
timeout 1200
auto on
set GpuDeco 0
set ImageOffload true
offload verify
game <DD.adofai>
press
wait 380
offload status
offload restore
offload status
retry
wait 15
offload status
offload off
quit
```

`verify`는 **맡기기 전에** 켜는 진단 모드다. 이후 맡긴 각 장의 해시를 저장하고, restore/safety 복원 때 보존·폐기 양쪽을 GPU로 비교한다. 기대: restore 후 offered=0, verified>0, different=0. reloaded>0이면 실제 폐기 후 채우기까지 시험한 것이다. 버려진 장이 없는 판은 폐기 복원 통과 증거가 아니다. `restoreMs`는 전량 복원 시간, `reloadMs`는 누적 내용 채움 시간이다.

VRAM을 넘지 않는 비교 맵은 위 판에서 재생 시작 **뒤** `offload force`로 사용량 문턱만 무시한다. 마지막 사용·현재 참조·시간표·포맷·편집기/GPU 제외는 무시하지 않는다. `offload restore`는 복원 뒤 계획도 정지시킨다. 다시 시험하려면 retry/다음 PrepVfx가 필요하다.

다시 하기 경계 자체의 자동 복원을 보려면 별도 판에서 `wait 380` 뒤 명시적 restore 없이 `retry`하고 status를 확인한다. 같은 방식으로 설정 끄기/모드 끄기·reload/메뉴·새 맵 열기를 시험하여 경계 직전의 offered>0이 남지 않는지 확인한다. 폐기 복원 지연과 예외 로그도 기록한다.

### 편집기 중간 재생

```text
timeout 1200
auto on
set GpuDeco 0
set ImageOffload true
offload verify
open <DD.adofai>
seek 380 8
play
wait 15
offload force
wait 3
offload status
stop
seek 160 8
play
wait 10
offload status
stop
offload off
quit
```

기대값은 editor 제외와 offered=0이다. 편집기 이미지는 이번 범위에서 맡기지 않으므로 이 판만으로 폐기 복원을 입증할 수 없다. 실제 Reclaim 경계는 위 일반 게임 판에서 offered>0인 상태로 확인한다.

추가로 조건부/입력/충돌/반복/파티클/배경 이미지가 있는 맵에서 해당 키 제외와 그림을 확인한다. 같은 장을 재사용하는 안전망 시험은 순서 밖 경로를 허용하도록 정책을 느슨하게 만들어 하지 않는다. 제어된 시험 후 별도 fixture나 실제 재진입으로 검증한다.

## 남은 위험·승인 조건

- 실제 DXGI Offer/Reclaim, Unity 동일 객체 업로드, Harmony 후크 조합, 앱 종료·UMM unload, 완곡 화면 대조는 **미실행**이다. 설치된 DLL은 이번 빌드로 교체하지 않았다.
- 프레임당 1장 제한이 있어도 참조 전수 조사, GPU readback/해시, PNG 재해독에 비용이 있다. DD의 이미지 증가 속도를 따라가는지와 최악 프레임을 실제로 재야 한다. 기존 probe의 454 FPS를 제품 성능으로 인용하면 안 된다.
- 맡긴 PNG의 압축 원본을 RAM에 보관한다. 원시 11.9GB 사본을 유지하지는 않지만 PNG 원본 합계에 따른 RAM/GC 압력은 남는다. sourceMB 및 전체 프로세스 RAM을 함께 기록해야 한다.
- DXT/PACL2/다른 포맷·편집기·GPU 장식과 병용하는 대상 확대는 이번 코드가 보장하지 않는다. 제외를 해제하려면 실제 최초 바이트와 복원 경로를 추가로 입증해야 한다.
- 파일이 바뀌면 동일 객체의 원래 픽셀을 우선 복원한다. 변경한 이미지를 새로 적용하는 것은 원래 게임의 다음 캐시 갱신/맵 다시 열기에서 처리한다.
- 장치 제거처럼 Reclaim 자체가 영구 실패하면 엔진/프로세스 종료를 애플리케이션 콜백이 끝까지 막는다고 보장할 수 없다. 코드는 lease를 잊고 안전망을 풀어 버리는 성공 경로로 진행하지 않는다.
- 조사 범위는 위 SHA-256의 게임 코드와 저장소의 확인한 모드 경로다. 이후 게임 업데이트나 외부 모드의 새로운 직접 GPU/텍스처 접근을 검증한 것으로 확대 해석하지 않는다. 다른 텍스처 파괴/교체 진단과 섞을 때는 먼저 `offload restore`한다.

출시 판단은 세 빌드/오프라인 검사만으로 하지 않는다. Claude의 DD 끔/켬 완주, 실제 폐기 포함 different=0, offered>0 상태의 수명 경계 복원, 비대상 맵에서 무효과·무오작동 확인이 다음 단계다.
