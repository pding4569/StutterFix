# Load W2 · Setup 안쪽 큰 덩어리 줄이기 (2026-12-16)

## 지금까지 (Claude 실기 측정, claude/load-w 4fe69ee)
- Load W 빠른 길(태그·스프라이트 캐시 적중)은 이제 실제로 돈다(Arche 28,835개 모두, DECOLOAD_COMPARE equal). 그런데 장식 불러오기 5918→5913ms 로 **효과 없음**. 태그 단계가 5.2us 뿐이라서다.
- 이전 게이트는 Dormancy 후처리·Quartz `SetupInvalidatePatch` 후처리에 막혀 9맵 모두 0회였다. 지금은 다른 모드의 transpiler 만 막는다(앞/뒤 패치는 같은 입력·최종 상태를 본다).
- `setupbench 32` Arche(PlayerAuto, Quartz 3.0.8 켬, ImageMaxSide 2048):
  - Setup 72.0us/장식 (스프라이트 뺀 것 54.0)
  - image-input 21.05 / general-input 4.68 / placement-components-floor 1.36 / tags-sprite-selection 5.19 / visual-hitbox 32.50 / common-output 7.21
  - GetOrAddSprite 17.99 (거의 모두 캐시 적중인데도 18us) / gameObject.name 0.39 / Json.Deserialize 0회
  - 28,828 이미지 장식 × 72us ≈ 2.07초. 열기 전체 약 12.7초 중 이것이 가장 큰 단일 덩어리다.

## 할 일
1. `setupbench` 를 한 단계 더 쪼갠다: image-input(21us), GetOrAddSprite 캐시 적중 경로(18us: 파일 시각 읽기/LoadFix 프레임 캐시, 사전 조회, 문자열 경로 만들기 등 어디인지), visual-hitbox 에서 GetOrAddSprite 를 뺀 14.5us, common-output 7.2us. 각 하위 구간 이름을 로그에 남긴다. 측정 비용이 측정값을 덮지 않게 표본 간격(32)은 유지하고, 하위 구간은 엔진 호출 단위(예: 한 번의 transform/renderer/material 호출 묶음)로 자른다.
2. 디컴파일(E:/StutterFixWork/decompiled-20261124, 읽기만)로 각 구간이 실제로 하는 일을 적고, **결과가 바이트·상태까지 같은** 빠른 길 후보를 구현한다. 예시(확인해서 맞는 것만):
   - 같은 장식에 같은 값을 여러 번 쓰는 엔진 setter(색·정렬·재질·마스크 등) 중 새로 만든 프리팹 기본값과 같은 것 건너뛰기 — 단, 새 장식이 확실히 기본 상태일 때만(풀 재사용·편집기 재설정 경로는 원래 길).
   - 캐시 적중인데도 매번 하는 파일 시각 읽기/경로 결합/문자열 정규화를 열기 한 번 동안 기억.
   - LevelEvent 에서 같은 키를 여러 번 읽는 사전 조회·형변환 줄이기.
   - 히트박스: 히트박스가 꺼진 장식이면 만들지 않는 원래 분기가 있는지 확인, 콜라이더 설정 반복 줄이기.
3. 후보마다 `LoadWSetupFast` 아래 bool 을 따로 둔다(기본 true, 상위 LoadWSetupFast 는 기본 false). 다른 모드 transpiler 가 있으면 끈다(지금 게이트 그대로). Main.Unload 해제.
4. 결과 문서 `docs/handoff/load-w2-setup-deep-20261216-result.md`: 바꾼 파일, 후보별 동등성 근거, Claude 가 돌릴 loadprof STEPS/ARMJSON (아래 기존 형식 재사용).

## Claude 가 돌릴 형식 (참고)
- 쪼갠 측정: `ARMS=sample`, `ARMPRE={"sample":"setupbench 32"}`, `STEPS=timeout 900|wait 12|game {MAP}|game {MAP}|{PRE}|game {MAP}|setupbench report|quit`
- 동등성: `STEPS=timeout 900|wait 12|game {MAP}|decoload dump w-off|game {MAP}|decoload check|set LoadWSetupFast true|decoload dump w-on|game {MAP}|decoload check|setupfast both|decoload compare w-off w-on|quit` (새 후보도 `setupfast` 가 사용 횟수 > 0 을 확인하게 넓힐 것)
- DECOLOAD 덤프가 새 후보가 바꾸는 상태(색·정렬·재질·마스크·콜라이더 등)를 다 담는지 확인하고, 빠졌으면 덤프에 더한다.

## Codex 작업 규칙
- 작업 폴더 E:/StutterFixWork/wt-loadW (브랜치 claude/load-w). 게임 실행·DLL 설치·커밋 금지(Claude 가 한다). 토큰 아껴라.
- 빌드 Player / PlayerAuto(`-p:Edition=Player -p:AutoTestBuild=1`) 오류 0.
- 게임 원본 디컴파일은 읽기만, 저장소로 복사 금지.
- 중간에 멈추지 말 것. 막히면 다른 방법을 시도하고 문서에 적는다. 막히면 평범하지 않은 아이디어도 빨리 시험한다.
