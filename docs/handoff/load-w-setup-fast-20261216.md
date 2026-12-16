# Load W: 장식 Setup 빠르게 (결과 완전히 같게)

## 근거 (12-16, Arche FULL, 플레이어용+자동 시험, startprobe-hot)
- scrDecoration.Setup 28,835번 3,315ms. 그중 TextureManager.GetOrAddSprite 29,136번 2,024ms(그중 LoadTexture 301번 1,767ms = 텍스처 넣기, 이건 대상 아님).
- 남는 Setup 자체 약 1.29초(장식당 약 45us) + GetOrAddSprite 캐시 적중 약 0.25초(호출당 약 9us).
- 이미 있는 것: SetupCfpFix(Path 기억 LoadBSetupPathMemo), ExitFix(다시 하기 때 가벼운 Setup), DecoBake 등. 겹치지 않게.

## 할 일
1. 어디서 45us 가 드는지 잰다. 호출이 많은 함수를 Stopwatch 로 감싸면 측정 비용이 덮으므로(CLAUDE.md), 방법 예:
   - 자동 시험 명령 `setupbench <n>`: 열린 맵의 이미지 장식에 Setup 을 다시 n 번 돌리고(편집기도 같은 함수를 다시 부름),
     IL 에 구간 표시를 넣은 복사본(Harmony transpiler 로 문장 경계에 QPC 누적)과 원래 것을 나눠 잰다. 구간별 us/장식 출력.
   - 또는 구간을 하나씩 건너뛰는 차단 A/B (결과가 달라지니 측정 전용).
2. 비싼 구간마다 결과가 바이트까지 같은 더 싼 방법을 만든다(설정 하나, 기본 꺼짐 LoadWSetupFast). 예상 후보:
   LevelEvent 인덱서·Get<T> 박싱, string.Split/HashSet/Except, gameObject.name 대입, taggedDecorations,
   Json.Deserialize("components"), 하위 클래스(scrVisualDecoration 등)의 스프라이트·재질·마스킹·정렬 설정 엔진 호출 중복,
   GetOrAddSprite 캐시 적중 경로.
   이미 같은 값인 엔진 속성을 다시 쓰는 호출을 건너뛰는 식이면, 쓰기 전 값이 언제나 같다는 근거를 결과 문서에 적는다
   (FloorFix 사고: "인자가 같으면 결과도 같다" 가정이 틀렸던 적 있음).
3. 다른 모드(Quartz 3.0.8-alpha-3 의 Setup 패치 등)가 같은 함수를 고치면 원래 길로(ExitFix 의 allowlist 방식 참고).

## 검증 (필수)
- decoload 해시(장식 상태 행 덤프) 켬/끔 같음: arche hello wind plum dd lost s7777 timeline exit.
  (같은 모드도 두 번째 열기에서 달라지는 함정: ImageMaxSide 2048 + ImageFitResolution false 고정, 2·3번째 열기 비교. 메모리 문서 참고)
- 편집기 경로(에디터에서 장식 고치기→Setup 다시)도 같은지: 자동 시험에 편집기 열기 + 장식 하나 값 바꾸기 + 덤프가 있으면 사용.
- 그림: framecmp 켬/끔 같은 시각 픽셀 같음(Arche·HELLO).

## Codex 작업 규칙
- 작업 폴더 E:/StutterFixWork/wt-loadW (브랜치 claude/load-w, f73d392). 게임 실행·DLL 설치·커밋 금지(Claude 가 한다). 토큰 아껴라.
- 빌드 Player / PlayerAuto(`-p:Edition=Player -p:AutoTestBuild=1`) 오류 0. Main.Unload 에서 패치 해제.
- 1단계 측정 도구를 먼저 만들고, Claude 가 돌릴 명령을 결과 문서에 적은 뒤, 2단계 후보 구현까지 한다(측정 숫자가 없으니 후보마다 따로 켤 수 있게 설정을 나눠도 된다: LoadWSetupFast 아래 세부 bool).
- 결과 docs/handoff/load-w-setup-fast-20261216-result.md: 바꾼 파일, 각 후보의 동등성 근거, Claude 가 돌릴 loadprof.py 단계 문자열(STEPS/ARMJSON).
- 게임 원본 디컴파일 E:/StutterFixWork/decompiled-20261124 는 읽기만, 저장소로 복사 금지.
- 중간에 멈추지 말 것. 막히면 다른 방법을 시도하고 문서에 적는다.
