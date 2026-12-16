# Load X: 곡 시작 직전 두 비용 (결과 완전히 같게)

## 근거 (12-16, 자동 시험 `loadtl` 시간표, 플레이어용+자동 시험)
1. ImageOffload.Prepared (scnGame.PrepVfx 후처리, 곡 시작 직전 한 프레임):
   - Arche 258ms = 스프라이트 2 / 효과 훑기 21 / 이벤트 훑기 27 / Resources.FindObjectsOfTypeAll<scrDecoration> 93 / ApplyDecorationPlan 15 / 제외 2 / CaptureBindings 91.
   - DD 367ms = 스프라이트 6 / 효과 훑기 175 / 이벤트 훑기 69 / FindObjectsOfTypeAll 87 / Apply 4 / 제외 2 / CaptureBindings 23.
   - 오프로드는 곡 중 DXGI 사용량이 예산을 넘으면 어느 맵에서든 켜질 수 있어 준비를 건너뛰거나 곡 중으로 미룰 수 없다(곡 중 끊김).
2. 맵을 다 만든 첫 프레임의 scrDecorationManager.LateUpdate 124ms (Arche, 다음 프레임부터 약 5ms). 원인 미확인
   (첫 호출 JIT? 모든 장식 첫 위치 계산? 우리 모드 TightLate/DecoAnim/Quartz 패치?).

## 할 일
1. Prepared 를 같은 결과로 빠르게. 후보:
   - FindObjectsOfTypeAll(객체 136만 개 훑기) 대신 장식 관리자의 목록 등 이미 아는 목록. 프리팹 자산·DDOL·비활성 장식이 결과에 영향을 주는지
     코드로 따지고, 자동 시험 대조(아래)로 같음을 보인다.
   - 효과 훑기: ffxMoveDecorationsPlus 마다 string.Join(targetTags) 와 LINQ, TryGet("eventTag") 사전 조회 등. 같은 targetTags 배열 참조는 한 번만.
   - CaptureBindings: 무엇을 모으는지 보고 중복 엔진 호출(GetComponent, sharedMaterial 등) 줄이기.
2. 첫 프레임 scrDecorationManager.LateUpdate 124ms 의 정체를 찾는다(측정 도구는 loadtl 에 Mark 추가 또는 차단 A/B). 줄일 수 있으면 같은 결과로.
   곡 중 비용을 늘리면 안 된다(끊김 없는 것이 최우선).

## 검증 (필수)
- 새 설정 LoadXOffloadPrepFast(기본 꺼짐). 자동 시험에서 켬/끔 두 길을 같은 맵에서 모두 계산해 비교하는 명령(예: `offload prepcheck`):
  entries 의 Excluded 사유·Key·Plan·First/Last, bindings 내용·순서, Status() 문자열이 같은지. 9맵(arche hello wind plum dd lost s7777 timeline exit).
- 기존 `loadr check` 대조와 `offload keys` 가 끔과 같음.
- 시간: loadtl 시간표의 ImageOffload.Prepared 시작/끝 (STEPS 예: `timeout 300|wait 12|loadtl|game {MAP}|wait 3|quit`).

## Codex 작업 규칙
- 작업 폴더 E:/StutterFixWork/wt-loadX (브랜치 claude/load-x, 147db1b). 게임 실행·DLL 설치·커밋 금지(Claude 가 한다). 토큰 아껴라.
- 빌드 Player / PlayerAuto(`-p:Edition=Player -p:AutoTestBuild=1`) 오류 0. Main.Unload 에서 해제.
- 결과 docs/handoff/load-x-offload-prep-20261216-result.md: 바꾼 파일, 동등성 근거, Claude 가 돌릴 loadprof.py STEPS/ARMJSON.
- 게임 원본 디컴파일 E:/StutterFixWork/decompiled-20261124 는 읽기만, 저장소로 복사 금지.
- 중간에 멈추지 말 것.
