# Load AC · 타일 초기화(ResetFloor)·효과 다시 쓰기·PrepVfx (2026-12-18, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadAC` (claude/load-ac = v3 b5053e4 + Load AB 계측). 빌드(Player, PlayerAuto)와 문서까지. 게임 실행·설치·커밋 금지.
디컴파일 `E:/StutterFixWork/decompiled-20261124` (읽기만, 저장소 복사 금지). 결과 `docs/handoff/load-ac-resetfloor-20261218-result.md`.
원칙은 `docs/handoff/load-ab-editor-exit-20261218.md` 와 같다(결과 같음, 기본 끔 설정 `LoadAC*`, 사용 카운터, 외부 transpiler 만 무조건 막기, GC 꺼진 구간에서 큰 할당 금지).
추가 주의: `scnEditor.ResetScene` 은 감싸지 말 것(빈 패치만 걸어도 나간 뒤 재생 중으로 남는다, 실측). 앞 문서의 "나가기 AEF 가 효과를 다시 붙인다" 숫자는 이 때문에 틀렸다. 아래가 맞는 값이다.

## Claude 실측 (loadprof editor 31, 두 번째 재생 pass3 / 두 번째 나가기 pass4, ms)
| | HELLO (타일 14,721) | Lost (15,001) | Arche (4,139) | DD (5,318) |
|---|---|---|---|---|
| make/floor_reset 재생 / 나가기 | 421 / 620 | 420 / 555 | 169 / 269 | 212 / 382 |
| · floor_reset_material (CopyPropertiesFromMaterial) | 138 / 149 | 143 / 145 | 39 / 41 | 50 / 55 |
| · effect_cleanup (나가기, destroy_native 포함) | 93 (74) | 83 (62) | 73 (34) | 76 (39) |
| aef_effect_sweep 재생 | 248 | 349 | 498 | 1271 |
| · apply_event.MoveDecorations | 25 (5,869) | 168 (28,580) | 344 (97,694) | 955 (173,348) |
| prep_vfx 재생 | 330 (change_track_prep 110) | 433 (114) | 359 | 527 (materialize_sort 77) |
실시간(계측 없음) 두 번째 재생: HELLO 1.40, Lost 1.72, Arche 1.85, DD 2.28초. 나가기: 0.87, 1.17, 0.89, 0.86초.

## 할 일 (상한 0.1초 이상만 구현)
1. `scrLevelMaker.ResetFloor` + `scrFloor.Reset`: 타일당 28~42us 의 내역을 나눌 것(SetPositionAndRotation, localScale, CopyPropertiesFromMaterial, Reset 안의 SetSortingOrder·SetActive·스프라이트·색·topGlow 등 엔진 호출).
   그중 "엔진이 이미 같은 값"인 쓰기를 정확하게 건너뛰기. 네이티브 값을 싸게 읽는 길(EngineRead.cs: 바이트로 확인한 오프셋 읽기)이나, 모드가 마지막에 넣은 값 기억(그 사이 다른 쓰기가 없었음을 보장할 수 있을 때만)을 검토.
   transform 쓰기를 건너뛰면 hasChanged·계층 변경 알림이 달라질 수 있음 — 읽는 곳을 디컴파일에서 확인.
   CopyPropertiesFromMaterial: 재질이 지난 복사 뒤 바뀌지 않았음을 증명할 수 있는 경우(SetTrackStyle·색·텍스처 쓰기 경로 추적)만.
2. FfxReuse 로 다시 쓰는 ffxMoveDecorationsPlus 하나가 3.5~5.5us. 필드 전체 초기화 + 생성자 + Awake + 미리 계산한 Decode + SetStartTime + eventTag 등록 + plusEffects.Add 로 나눠 재고 줄일 것(초기화 뒤 바로 덮어쓰는 필드의 이중 쓰기, 태그 문자열 Split, 딕셔너리 조회).
   첫 재생의 새 AddComponent(7.1us)도 같은 내역으로.
3. PrepVfx: `materialize_sort`, `change_track_prep`, 나머지(타일마다 GetComponents 등) 내역과 줄이기.
4. 계측 명령·덤프 대조·Claude 실기 절차(safeprof.py steps)를 문서에.