# Load Y · 타일 만들기(MakeLevel)와 효과 적용(ApplyEventsToFloors) (2026-12-17, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadY` (claude/load-y, v3 e855043). 빌드(Player, PlayerAuto)와 문서까지. 게임 실행·설치·커밋 금지.
디컴파일 참고 `E:/StutterFixWork/decompiled-20261124` (읽기만, 저장소 복사 금지). 결과 `docs/handoff/load-y-makelevel-aef-20261217-result.md`.
모델 규칙: 결과가 원래와 같아야 한다(상태 대조 + 픽셀). 빠른 길은 기본 끔 설정으로, 외부 패치는 **외부 transpiler 만** 막고 prefix/postfix 는
그것이 중간 상태를 읽는지 판단해 허용 여부를 문서에 적는다(지난 W/W5 에서 Quartz postfix 때문에 사용 0 이 반복됨 — 사용 카운터 필수).

## Claude 실측 (메뉴에서 처음 열기, startprobe-cold, v3 기본 설정)
| | Arche (장식 28,835) | HELLO (타일 많음, 장식 2,531) |
|---|---|---|
| scrLevelMaker.MakeLevel | 700ms (GC 1) | 1,943ms (GC 4) |
| scnGame.ApplyEventsToFloors | 991ms | 971ms (CalculateFloorEntryTimes 9ms) |
| UpdateDecorationObjects | 6,006ms | 5,457ms (이미지) |
GC 는 이제 LoadGcHold 로 열기 중 막힌다(MakeLevel 의 GC 비용은 이미 빠짐). 남은 순수 비용을 본다.

## 할 일
1. 계측: MakeLevel 과 ApplyEventsToFloors 안을 구간별로(표본 방식 가능) — 타일 오브젝트 복제, 타일 Setup/스타일/메시, 경로 계산,
   효과 컴포넌트 붙이기(ffx* AddComponent), 이벤트별 처리, LevelEvent 사전 조회, Reflection 등. 자동 시험 명령으로 켜고 `LOADY_*` 로그.
   HELLO·Arche·Lost·DD 에서 Claude 가 돌릴 loadprof 절차를 문서에.
2. 비용 큰 구간마다 정확한 빠른 길 후보(기본 끔)와 대조 도구(타일·효과 컴포넌트 상태 덤프 비교: 기존 tilesig/decoload 를 참고해 floor 쪽 덤프 `floorload dump/compare`).
   예: 같은 효과 컴포넌트 타입 목록 캐시, AddComponent 대신 프리팹 미리 구성, 이벤트 타입별 분기 표, 문자열 키 조회 줄이기, 타일 메시 공유.
3. 막히면 관습적이지 않은 방법도 시도(관찰 가능한 상태가 같다는 것을 덤프로 증명할 수 있으면).
4. 상한을 먼저 계측으로 보고, 0.2초 미만이면 구현 대신 결과만.
