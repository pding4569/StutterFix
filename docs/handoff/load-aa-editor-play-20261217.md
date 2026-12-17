# Load AA · 에디터 재생 시작 (첫 Play) 빠르게 (2026-12-17, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadAA` (claude/load-aa, v3 e855043). 빌드(Player, PlayerAuto)와 문서까지. 게임 실행·설치·커밋 금지.
디컴파일 `E:/StutterFixWork/decompiled-20261124` (읽기만). 결과 `docs/handoff/load-aa-editor-play-20261217-result.md`.
원칙: 결과가 원래와 같아야 함(장식 decoload, 타일·효과 floorload(claude/load-y 의 FloorLoadAudit 를 가져와도 됨), 화면 framecmp+hideplanets).
기본 끔 설정 `LoadAAPlay*`. 외부 패치는 외부 transpiler 만 막고 prefix/postfix 는 중간 상태를 읽는지 판단해 근거와 함께 허용. 사용 카운터 필수
(W/W5 에서 Quartz·FastBlend·GpuDeco 무조건 막기 때문에 사용 0 이 반복됨). 이미 기본 켬인 기능(PreDecodeMoveDeco, ExitFix, FfxReuse, LoadGcHold 등)을 끄거나 이름을 바꾸지 말 것.

## Claude 실측 (startprobe-cold, 에디터 open → play, v3 기본 설정)
Arche: Play → 곡 시작 2.81초 = scnEditor.Play 2732: RemakePath 123, scnGame.Play 2460 = FinishCustomLevelLoading 2444
  (ApplyEventsToFloors 1016, scrDecorationManager.ResetDecorations 1034, PrepVfx 386), 그 밖 349.
HELLO: 1.61초 = RemakePath 460 (MakeLevel 451), FinishCustomLevelLoading 1003 (AEF 578, ResetDecorations 108, PrepVfx 315), 그 밖 575.
나가기(stop)는 이미 ExitFix 로 "안 바뀐 장식 가볍게"(Arche 28,826/28,835, 402ms). 재시작 로그 "재생 준비 장식 다시 설정: 건너뜀 1번".

## 할 일 (상한 먼저 계측, 0.15초 미만 항목은 결과만)
1. 첫 Play 의 ResetDecorations: 맵 열기(UpdateDecorationObjects) 직후 상태에서 편집 없이 Play 하면 장식은 Setup 직후 상태 그대로다.
   ExitFix 가 쓰는 "기준(bases)"을 열기 직후에 기록해 첫 Play 에서도 가볍게 처리할 수 있는지. 에디터 편집(장식 이벤트 바꾸기·되돌리기·
   붙여넣기·삭제·장식 패널 조작)을 모두 감지해 그 장식은 원래대로. ExitFix 의 기존 주의(재생 준비 끝 시점에서 하면 틀림 — CLAUDE.md "ResetScene 시점에서만 맞다")를 지킬 것.
2. Play 의 RemakePath(HELLO 0.45초): 열기 이후 타일 관련 편집이 없으면 같은 결과인지, 건너뛰거나 재사용할 수 있는지.
3. Play 의 ApplyEventsToFloors(Arche 1.0초): 첫 Play 는 효과를 새로 붙인다(FfxReuse 는 두 번째부터). 열기 중에 미리(예: 열기 직후 남는 프레임들에서
   예산 나눠) 효과를 만들어 두고 첫 Play 에서 재사용할 수 있는지. 편집 감지 필수.
4. PrepVfx(0.3~0.4초)가 매 Play 마다 같은 일을 반복하는지, 결과를 기억할 수 있는지.
5. 계측 명령, 상태 대조 도구, Claude 실기 절차(loadprof.py ARMJSON/ARMPRE/STEPS: 에디터 open→play→stop→play, 편집 뒤 play 음성 대조 포함)를 문서에.
막히면 관습적이지 않은 방법도 시도.
