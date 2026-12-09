# 트랙 타일 + 글로우 묶어 그리기(TrackFloorBatch) 구현 지시서 (2026-12-09, Codex)

## 목표
트랙 타일(scrLevelMaker.listFloors 의 scrFloor, FloorMeshRenderer, ADOFAI/FloorMesh)과 각 타일의 topGlow(SpriteRenderer, Sprites/Default)를
원래 그리기 순서 그대로 운반 렌더러로 묶어 그린다. 화면은 원래와 바이트까지 같아야 한다(게임 안 framecmp threshold 0 으로 Claude 가 확인).
숨김 상한: HELLO 50~80초 +19.4%(3.69 -> 3.10ms). 게임 실행·DLL 설치·커밋은 하지 말고 빌드(`dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1`)까지 오류 0.

## 이미 있는 것(그대로 참고·재사용)
- `ObjFloorBatch.cs`: 타일 모양 오브젝트 장식 묶기. 운반 렌더러(메시 N 복사, uv3.x 칸 번호), 상수 버퍼 배열(FloorMatrices/FloorProps, float4[4092]),
  동점 규칙(셰이더 ID -> 재질 인스턴스 ID 오름차순, 거리 ±2e-4 로 다른 렌더러와 순서 맞춤), 열기 끝 렌더러 표(census), 매 프레임 확인
  (화면 안만, hasChanged, 알파·번쩍임 읽기, set_color·SetIconColor 후처리, 상수 변경 후처리 29곳, DEV/AUTOTEST 해시 감사), 주차/켜기, 하나 빼기. 이 구조를 따른다.
- 셰이더: `tools/floorglow/FloorGlowCarrier.shader`(Codex 실험실 240조건 0바이트, uv3.x 종류별 인덱스, uv3.y 0=타일 1=글로우, 상수 버퍼 FloorMatrices/FloorProps/GlowMatrices/GlowProps, _GlowTex).
  유니티 묶음은 `tools/gpudeco-lab/project/Assets/Editor/GpuDecoDrawCollapseProbe.cs` 의 CollapseBundle 이 `stutterfix_floorinst` 를 만든다 → 같은 묶음에 FloorGlowCarrier.shader 를 추가(Assets/Shaders 에 복사). 묶음 빌드는 Claude 가 한다.
- 진단: `ObjCensus.Floors()`(floorcensus).

## 확인된 사실
- topGlow.sortingOrder = floor.sortingOrder + 10 (scrFloor.UpdateGlowSortingOrder), outlineSprite = +1 (SetSortingOrder), 아이콘(UpdateIconSortingOrder) 따로. 타일 순서 5 간격(MoveBackBy).
- 같은 순서 동점(글로우 k 와 타일 k-2): 유니티 규칙 셰이더 ID 오름차순 -> 재질 ID 오름차순(memory unity-tie-sort-rule). 게임 안에서 실제 셰이더 ID 를 읽어 정한다.
- HELLO: 보이는 타일 125~787개, 메시 47~263종, 상수 1종(대략), 끼어드는 보이는 렌더러는 topGlow 뿐(30초 38개 중 36개 알파>0, 150초 163개 모두 알파 0).
- TileCull(StutterFix)이 화면 밖 타일 렌더러를 끈다. RecolorDefer/ColorFast/FloorAnim/FloorLateFix 등 StutterFix 의 타일 기능과 공존해야 한다(그 기능들이 쓰는 경로: floorRenderer.color 가상 setter, transform, forceRenderingOff 등 — 코드로 확인).

## 설계(제안, 더 나은 안이 있으면 근거와 함께)
1. 곡 시작(첫 재생 프레임, ObjFloorBatch 와 같은 시점)에 트랙 타일을 정렬 순서로 늘어놓고 연속 구간(예: 256 타일)마다 "덩어리" 운반 렌더러를 만든다. 덩어리 메시는 각 타일 메시 + 그 글로우 사각형을 원래 그리기 순서(동점 규칙 포함)로 이어 붙인다.
2. 덩어리 안 순서 범위에 다른 렌더러(아이콘·외곽선·포털·장식 등, 묶음 밖)가 있으면: 그 렌더러가 보이고 출력이 0 이 아니면 그 덩어리는 주차(원래 렌더러). 출력 0 판정은 SpriteRenderer 색 알파·재질 _Color 알파·sprite null.
3. 운반 렌더러의 sortingLayer/Order 와 bounds z 로 다른 렌더러와의 순서를 원래대로(경계 동점 처리 포함).
4. 매 프레임: 화면 안 타일·글로우만 확인(켜짐, 위치 hasChanged, 타일 알파·번쩍임·색·아이콘 색·노이즈, 글로우 색·flip·sprite·enabled). 상수(스타일·텍스처·키워드 등)가 바뀌거나 타일이 다른 덩어리 범위로 순서를 옮기면 그 덩어리를 주차/재구성.
5. 덩어리별 주차: 화면 안 타일이 적으면 주차(ObjFloorBatch 와 같은 원리).
6. 설정 `TrackFloorBatch`(기본 끔), Main.Unload/ForgetLevel/장면 바뀜 정리, 진단 명령 `trackbatch`(상태), 곡 끝 요약 로그.
7. 성능: 매 프레임 비용을 화면 안 타일 수에 비례하게(전체 15000 타일을 매 프레임 훑지 말 것).

## 결과
`docs/handoff/track-floor-batch-20261209-result.md`(한국어): 구현 요약, 정확성 근거(순서·동점·출력 0 판정), 알려진 한계, Claude 가 게임에서 확인할 명령 목록(화면 비교 시점·맵).

## 추가(오전): 꼭 지켜야 할 것 — 보임 알림
- 원래 렌더러를 숨기면(forceRenderingOff) 유니티가 OnBecameInvisible 을 보내 scrFloor 가 스스로 꺼지고(글로우도 안 보일 때) 색·알파 갱신이 멈춘다.
  ObjFloorBatch 에서 Lost 290초 12% 화면 차이의 원인이었다. 해결(ObjFloorBatch.cs 그대로 재사용): 묶음 타일의 유니티 보임 알림은 앞 패치로 막고(BlockVis),
  원래 렌더러가 보였을지(경계 상자 대 이 층을 그리는 카메라 절두체, 화면 깊숙이 안/멀리 밖은 빠른 판정) 계산해 바뀔 때 게임 원래 OnBecameVisible/OnBecameInvisible 을 부른다(CallVis).
  OnBecameVisible 은 nextfloor/prevfloor 도 켠다(holdLength). topGlow 는 숨기지 않으면 원래대로 돈다; 글로우를 운반에 넣으면 글로우 렌더러의 보임도 같은 방식으로 흉내 내야 한다(OnBecameInvisible 이 topGlow.isVisible 을 읽는다!).
- 정직한 숨김 상한(스크립트는 돌게): HELLO 50~80초 +16.3% (3.67 -> 3.16ms).
- 타일은 정렬 순서가 타일마다 달라 동점은 글로우(+10)와 두 칸 앞 타일 사이에만 생긴다: 셰이더 ID 오름차순(실행 중 실제 ID 를 읽을 것, Sprites/Default 36 < FloorMesh 436 이었다), 그다음 재질 ID.
- 작업 폴더: E:/StutterFixWork/wt-trackbatch (이 브랜치의 git worktree). 빌드는 거기서. wt-v14prod 는 건드리지 말 것.
