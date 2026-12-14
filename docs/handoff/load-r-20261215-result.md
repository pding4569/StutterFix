# Load R 결과 · 2026-12-15

`E:/StutterFixWork/wt-loadR`, `claude/load-r`. Player와 PlayerAuto Release 빌드, 오프로드 PNG 재생 검사와 DecoBake 계약 검사를 통과했다. 실게임의 목록·픽셀·소요 시간 판정은 아래 명령으로 남겨 두었다.

## 변경

| 설정 | 기본값 | 바뀐 경로 |
|---|---|---|
| `LoadROffload` | false | `Prepared` 전역 검색 7회 → 3회. 전체 `scrDecoration`에서 파티클·시각 장식, 전체 `Renderer`에서 스프라이트 렌더러·마스크를 꺼낸다. `Material`은 별도로 검색한다. |
| `LoadRSceneRenderers` | true | 같은 장식 로딩 종료 호출에서 배경 카메라가 찾은 `Renderer` 배열을 타일 장식 census에서 사용한다. 두 소비자의 Unity 검색 범위는 비활성 포함, 정렬 없음이다. 배경 검색이 생략되거나 기존 타일 묶음이 철거되면 census가 직접 검색한다. |
| `LoadRObjCensus` | true | 타일 장식의 Floor 판정을 enum으로 한다. census 한 번 안에서 렌더러의 ID와 셰이더 참조를 한 번 얻고, 셰이더 ID별 FloorMesh 여부를 재사용한다. 행과 키의 저장 형식은 동일하다. |
| `LoadRDecoSetup` | true | `SetupPostfix`에서 초기 배치 판정에 필요한 네 enum 이름을 바로 넘긴다. 다른 값은 기존 공통 판정기의 미지원 분기로 간다. |
| `LoadRPredict` | true | `Predict`의 PNG/JPEG 헤더 버퍼를 예측 한 번 동안 재사용한다. 압축 보류를 판정할 때 BC7 키와 캐시 길이를 이미지마다 한 번 얻어 캐시 유무와 낮춘 기준 미달을 판정한다. |
| `LoadREarlyDims` | false | 기존 이미지 선행 작업이 완료해 둔 헤더의 가로·세로를 사용할 수 있다. 맵과 경로가 맞고 소스 길이·UTC 수정 시각이 같을 때만 읽는다. 작업 완료를 기다리지 않는다. |

오프로드에서 장식 매니저 목록만 쓰면 로드된 프리팹과 다른 장면 객체가 빠진다. 그래서 `Resources` 검색 범위를 보존했다. 새 재질, 렌더러, 스프라이트 바인딩과 pending 스프라이트가 다시 하기 전까지 생길 수 있어 각 `PrepVfx`에서 다시 수집한다. 맡기기 예산, 최초·최종 사용 시각 정책, 곡 중 0.75ms 분할, 버려진 이미지 복구 시점은 기존 경로를 공유한다. 하위 타입의 열거 순서는 Unity에서 실증해야 하므로 이 설정은 기본 꺼짐이다. 새 작업 스레드나 곡 중 전체 검색은 추가하지 않았다.

Arche의 타일 후보 부족으로 census를 건너뛰는 분기는 이미 이 브랜치에 있었다. 따라서 렌더러 검색 공유의 실측 대상은 실제 타일 census가 도는 Lost Requiem 같은 맵이다.

## Claude가 돌릴 동일 게임 대조

PlayerAuto로 아래 명령을 실행한다. 먼저 Arche FULL, DDONGSSADA, PLUM, Lost Requiem에서 각각 진행한다. `game`에는 실제 .adofai 절대 경로를 넣는다.

```text
timeout 600
set ImageOffload true
set LoadROffload true
set LoadRSceneRenderers true
set LoadRObjCensus true
set LoadRDecoSetup true
set LoadRPredict true
set LoadREarlyDims true
loadr check
loadb start on
auto on
game <맵 파일 절대 경로>
loadr status
offload keys
press
waitsongpos 5
retry
loadb retryready
loadr status
offload keys
loadr off
```

- `loadr check`는 같은 로딩 호출에서 양쪽을 읽는다. `offload.*`의 타입별 객체 집합과 필요한 순서, 텍스처별 최초 사용 시각·제외 사유와 최종 제외 표, `objfloor.floor-members`·`objfloor.census`의 행·키·순서, 초기 배치 제외 사유, 헤더 결과·BC7 캐시 판정을 확인한다. `diffs=0`과 각 비교의 양수 표본을 함께 본다. `early=0`이면 선행 헤더 적중이 확인되지 않은 회차다. `bgcam.shared-renderers`와 `shared=True`는 공유 경로가 실제 실행된 회차에 나온다.
- DD·PLUM은 `press` 뒤 기존 압력 조건에서 실제 맡기기가 일어나는 구간까지 별도로 재생한다. 같은 프로세스에서 `LoadROffload=false`와 `true`로 맵을 다시 열고, 같은 곡 시각과 압력 조건에서 `offload keys`를 남긴다. `prepared`, `excluded`, `offered`와 `eligibleKeys`·`offeredKeys`의 개수와 SHA-256을 대조한다. 두 해시는 각각 제외를 통과한 이미지와 그 시점에 실제로 맡겨진 이미지 집합을 기록한다. 양쪽이 0장인 회차는 Arche의 회귀 검사로는 유효하고, DD·PLUM 실제 맡김의 동등성 근거로는 부족하다.
- 첫 열기와 이후 열기의 이미지 형식·해상도·캐시 상태가 다를 수 있다. 비교 회차에서 이미지 설정과 캐시를 맞추고 `[offload] active/census/offered`의 곡 시각도 기록한다. 효과 차이가 생기면 `loadr check`에서 양쪽 목록 순서와 원인을 먼저 확인한다.

## 시간 판과 남은 조사

- 별도 회차에서 `loadr check`를 `loadr time`으로 바꾸고 양쪽을 교차 반복한다. 기준 판은 위 Load R 설정 여섯 개를 `false`로 둔다. 후보는 한 설정씩 바꾸고, 마지막에 함께 켜서 전체 효과를 확인한다. `loadr time`은 이중 검색을 끈다.
- `[loadr] time offload.prepared`, `bgcam.scan`, `objfloor.build-now`와 `objfloor.census`, `image.predict`를 보고 `loadr status`의 기존 `setupMs`도 기록한다. `startprobe-cold.txt`의 전체 맵 열기와 `LOADB_RETRY retry_to_ready_ms`를 나란히 비교한다. 고정 2초를 포함한 `game` 로그는 그대로 전체 시간으로 쓰지 않는다. 곡 진입과 33ms 이상 긴 프레임도 확인한다.
- `FlashSkip.FindNow`는 맵 프리팹과 다른 장면에 있을 수 있는 비활성 `scrFlash`까지 찾는다. 카메라의 세 렌더러 참조만으로 이 집합을 재구성할 근거가 없어 원래 검색을 사용한다.
- `SpriteAlphaMaskUtils.RefreshMaskCache`의 호출자는 `scrDecorationManager.LateUpdate`다. `scrDecoration.Setup`이 갱신 플래그를 올린다. 게임이 비활성 마스크까지 찾고 태그별 목록의 순서를 후속 마스크 합성에 사용한다. 매니저의 장식 목록으로 같은 범위와 순서를 재현할 근거가 없어 호출과 게임 플래그를 그대로 사용한다.
- 선행 헤더는 같은 길이·수정 시각을 보존하는 파일 교체를 구별할 수 없다. `LoadREarlyDims`는 이 때문에 기본 꺼짐이다. BC7 쓰기나 퇴출이 동시에 일어나면 연속된 캐시 대조 읽기가 서로 다른 파일 상태를 볼 수 있다. 안정된 캐시로 다시 비교한다.

## 빌드 및 범위

- `dotnet build -c Release -p:Edition=Player` 및 `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` 오류 0개. 기존 경고는 각각 93개와 74개다. `LoadRAudit`는 PlayerAuto DLL에서만 확인했다.
- `tools/image-offload-check` 53개 통과. `tools/decobake-contract-check` 통과. 두 검사 모두 오프라인이며 Unity의 열거·렌더링이나 DXGI 실제 맡김 타이밍을 확인하지 않는다.
- 게임 실행, 설치 폴더 DLL 교체, 커밋은 없었다.
