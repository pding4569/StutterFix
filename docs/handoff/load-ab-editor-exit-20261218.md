# Load AB · 에디터 나가기/재생의 타일·효과 다시 만들기 (2026-12-18, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadAB` (claude/load-ab, v3 최신). 빌드(Player, PlayerAuto)와 문서까지. 게임 실행·설치·커밋 금지.
디컴파일 `E:/StutterFixWork/decompiled-20261124` (읽기만, 저장소 복사 금지). 결과 `docs/handoff/load-ab-editor-exit-20261218-result.md`.

원칙
- 결과가 원래와 같아야 한다. 덤프 도구는 이미 있다: `floorload dump/play/now`(타일·효과), `decoload`(장식), `framecmp`(픽셀). 비교는 Claude 가 파일로 한다(`E:/StutterFixWork/tsvcmp.py`).
- 새 후보는 설정 `LoadAB*` 기본 끔, 사용 카운터와 막힌 이유 로그 필수. 다른 모드는 **transpiler 만** 무조건 막고 prefix/postfix 는 중간 상태를 읽는지 판단해 허용(근거를 주석으로).
- 이미 기본 켬인 기능(PreDecodeMoveDeco, ExitFix, FfxReuse, FfxSplit, LoadGcHold, LoadWBlendLazy, LoadAAPlayDecorations, GcQuickClean, PlayCollidersEarly)을 끄거나 이름을 바꾸지 말 것.
- 자동 GC 가 꺼진 구간(맵 열기·재생 준비)에서 크게 할당하는 진단을 넣지 말 것(덤프가 가상 메모리 47GB 를 쓴 사고가 있었다).

## Claude 실측 (startprobe-cold, v3 기본 설정)
| | Arche | DD | HELLO | Lost |
|---|---|---|---|---|
| 나가기 scnEditor.SwitchToEditMode (정리 GC 빼고 로그) | 910~1004 | 866~971 | 862~1000 | — |
| · RemakePath MakeLevel | 291 | 399 | 655 | 676 |
| · RemakePath ApplyEventsToFloors (편집 화면용) | 551 | 1208 | 408 | 486 |
| · ResetDecorations | 508(안의 정리 포함) | 228 | 83 | 181 |
| 재생 RemakePath MakeLevel | 116 | 150 | 441 | 430 |
| 재생 ApplyEventsToFloors (첫 재생) | 990 | 1627 | 581 | 689 |
| 재생 PrepVfx | 354 | 515 | 306 | 419 |
두 번째 재생부터는 FfxReuse 로 AEF 가 줄어 전체가 Arche 1.87초, DD 2.29초, HELLO 1.40초다. (괄호 값은 계측 비용 포함)

## 할 일 (먼저 구간 계측으로 상한을 보고, 0.1초 미만이면 결과만)
1. 나가기의 ApplyEventsToFloors: 편집 화면에서는 어떤 이벤트가 실제로 무엇을 만드는가? 재생 때의 효과를 치우는 비용(ResetFloor, Destroy, 컴포넌트 목록 조회), FfxReuse 보관 비용,
   이벤트 순회 비용을 나눌 것. 편집 화면에서 아무 결과도 남기지 않는 이벤트 형식을 건너뛸 수 있는지(디컴파일 근거 + floorload 같음).
2. MakeLevel(HELLO 14,721타일 0.44~0.66초, 타일당 30~45us): ResetFloor/각도/레이어/메시 갱신 중 "이미 같은 값"인 쓰기를 건너뛸 수 있는지. 나가기·재생은 타일 목록이 그대로인 경우가 대부분이다.
3. PrepVfx 0.3~0.5초: 타일마다 GetComponents, FindAll 클로저, array2 = new string[9], Dictionary 생성, 정렬. 할당과 엔진 호출을 줄이는 정확한 방법.
4. 재생/나가기 프레임 안의 나머지(로그 "그 밖" Arche 0.34초, HELLO 0.56초, Lost 0.61초)가 무엇인지 계측. HELLO·Lost 처럼 타일이 많은 맵에서 크다: editorNumText SetActive, floorConnectorGOs Destroy, DrawFloorNums 등이 의심된다.
5. 계측 명령과 Claude 실기 절차(safeprof.py 의 steps 문자열)를 문서에. 막히면 관습적이지 않은 방법도 시도.
