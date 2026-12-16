# Load W3 · 장식 Setup 의 재질 만들기 비용 (2026-12-16)

## W2 실기 결과 (Claude, claude/load-w fd2aa2f, Arche, Quartz 3.0.8 켬)
- W2 후보 4개 모두 실제로 돈다: names 28,835 / file_time_hits 26,832 / mask_depth 28,828 / filter_lists 28,835, DECOLOAD_COMPARE equal (57,978줄). 그러나 장식 불러오기 5913→5922ms, **효과 없음**.
- 세부 setupbench(32개마다 900 표본, us/장식):
  - GetOrAddSprite 17.5 = 적중 본문 0.85 (894표본) + **놓침 2,424us × 6표본**(새 이미지 불러오기). 즉 "스프라이트 18us"는 Setup 비용이 아니라 이미지 304장 불러오기다. 파일 시각·경로는 이미 싸다.
  - **visual-blend 16.17** (가장 큼), visual-sprite-tile-size 6.93, visual-mask 4.77, tags 5.12, general-input 4.61, output 합 7.7, visual-hitbox-update 2.41.
- 결론: Setup 72us 중 이미지 불러오기 몫(약 17us)을 빼면 큰 것은 visual-blend 하나다.

## visual-blend 가 하는 일 (scrVisualDecoration.SetBlendMode, 디컴파일 L450~)
blendMode == None(대부분) 이면:
1. `blendModeEffect.enabled = false; meshBlendModeEffect.enabled = false;` (OnDisable 콜백)
2. `spriteRenderer.material.shader = scrDecorationManager.tileShader;` → `.material` 게터가 공유 재질을 복제해 **장식마다 새 Material** 을 만들고 셰이더를 바꾼다.
3. `meshRendererMat ??= new Material(visualDecoShader){HideAndDontSave}` → **장식마다 두 번째 새 Material**, `meshRenderer.material = ...`.
아니면 Enum.Parse<BlendMode>(blendMode.ToString()) + BlendModeEffect 설정.

## 할 일
1. setupbench 에 visual-blend 하위 구간(enabled 두 개, material 게터 복제, shader 쓰기, new Material, meshRenderer.material 쓰기, None 아닌 분기의 Enum.Parse)을 더한다.
2. **결과가 완전히 같은** 빠른 길을 찾는다. 주의(실측된 함정):
   - Unity 그리기 동점 정렬은 셰이더 ID → **재질 ID(인스턴스 ID)** 순이다. 재질을 나중에 만들거나(지연), 공유하거나, 만드는 순서를 바꾸면 같은 정렬값 장식의 그리기 순서가 바뀌어 픽셀이 달라질 수 있다. 재질 인스턴스 ID 의 **상대 순서**와 장식별 재질 객체 수를 지키는 후보만 허용한다(또는 순서가 안 바뀌는 것을 덤프로 증명).
   - 게임/다른 모드가 나중에 `spriteRenderer.material`/`sharedMaterial`/`meshRendererMat` 를 장식마다 바꾸므로 공유 재질로 바꾸지 않는다.
   - 후보 예: (a) 같은 셰이더·같은 원본 재질에서 복제할 때 `.material` 게터 대신 더 싼 생성(예: `new Material(source)` + `renderer.material = m`, 또는 `Object.Instantiate` 묶음)이 실제로 같은 상태(이름 "(Instance)" 접미 포함, 키워드, renderQueue, 속성)를 만드는지 측정·비교. (b) `blendModeEffect.enabled=false` 가 이미 false 일 때(프리팹 기본) 콜백 비용 건너뛰기 — 상태가 같을 때만. (c) 여러 장식의 재질을 한 번에 미리 같은 순서로 만들어 두고 Setup 순서대로 나눠 주기(인스턴스 ID 순서 보존 확인).
   - Enum.Parse<BlendMode>(x.ToString()) 는 값→값 표로 바꿀 수 있다(이름이 같은 값끼리, 없는 이름은 원래 길).
3. 후보마다 `LoadWSetupFast` 아래 bool(기본 true). 다른 모드 transpiler 가 있으면 끔. Main.Unload 해제.
4. `decoload` 덤프에 재질 인스턴스 ID 상대 순서(장식 순서대로 재질 ID 의 순위), 재질 이름, 셰이더, renderQueue, 키워드, 속성 해시를 넣어 켬/끔 비교가 이 차이를 잡게 한다.
5. 결과 문서 `docs/handoff/load-w3-setup-material-20261216-result.md`: 바꾼 파일, 동등성 근거, Claude 가 돌릴 loadprof STEPS/ARMJSON(W2 문서 형식 재사용), 픽셀 대조 절차(Load W 문서의 framecmp).

## Codex 작업 규칙
- 작업 폴더 E:/StutterFixWork/wt-loadW (브랜치 claude/load-w). 게임 실행·DLL 설치·커밋 금지. 토큰 아껴라(사용량이 빠듯하다: 문서·로그를 길게 다시 읽지 말 것).
- 빌드 Player / PlayerAuto 오류 0. 디컴파일은 읽기만, 저장소로 복사 금지.
- 중간에 멈추지 말 것. 막히면 다른 방법을 시도하고 문서에 적는다.
