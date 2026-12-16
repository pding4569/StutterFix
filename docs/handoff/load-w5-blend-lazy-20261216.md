# Load W5 · 장식 블렌드 효과 늦게 초기화 (LoadWBlendLazy) (2026-12-16, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadW` (claude/load-w, W4 b85e0ed 위). 빌드(Player, PlayerAuto)와 문서까지. 게임 실행·설치·커밋 금지.
디컴파일 참고 `E:/StutterFixWork/decompiled-20261124` (읽기만, 저장소 복사 금지). 결과 `docs/handoff/load-w5-blend-lazy-20261216-result.md`.

## Claude 실측 (W4 blendbench 31, PlayerAuto, 2048, LoadWSetupFast 끔)
Arche (장식 28,828): Clone Sprite Awake 607ms (extension 235 + SetMaterialProperties 355, new Material 0회 = 공유 재질), Clone Sprite OnEnable 236ms (properties 226),
Setup Sprite OnDisable 63ms. 합 905ms. Mesh 효과 콜백 0회. DD (6,284): 142+51+13 = 206ms.
→ 상한 Arche ≈0.9초, DD ≈0.2초. 구현한다.

## 목표
맵 열기 범위에서 장식 프리팹 복제 때 BlendModeEffect.Awake/OnEnable 의 일(ComponentExtension.CreateForObject, SetMaterialProperties, SharedMaterials.GetSharedFor, 키워드, MaterialPropertyBlock Get/Set)을
건너뛰고, Setup 의 SetBlendMode 시점에 **원래 Awake→OnEnable→(None 이면)OnDisable 를 거친 것과 관측 가능한 상태가 같게** 만든다. 설정 `LoadWBlendLazy` (기본 끔).

## 요구
1. 원래 순서에서 남는 상태를 전부 나열하고 각각 재현 방법을 문서에: 렌더러 sharedMaterials(OnEffectDisabled 의 SetRendererMaterials(defaultMaterial)), 렌더러 MaterialPropertyBlock(SetMaterialProperties 가 넣은 값이 OnDisable 뒤에도 남는지), сomponentExtension 객체와 state(ExtendedComponent, ShaderProperties), ShaderFamily, blendMaterial(공유 재질 참조), SharedMaterials 목록에 재질이 처음 생기는 시점(OnEffectMaterialCreated 포함), RendererExtension.defaultMaterial 정적 생성 시점, Shader.Find 등.
   - None 이 아닌 장식: 원래 순서대로 실행(Awake 와 같은 초기화를 Setup 직전에 한 번 + 원래 setter) 하되 결과가 같은지 대조.
   - 늦게 만든 공유 재질/기본 재질이 생기는 순서가 원래와 달라 재질 ID 상대 순서가 바뀌는지 확인(맵 열기 첫 장식에서 원래 길로 한 번 돌려 공유·기본 재질을 먼저 만들게 하는 것도 방법).
   - sprite.material 게터가 복제하는 재질(Setup 의 SetBlendMode(None))의 원본이 같아야 함.
2. 곡 중/편집 중 나중에 블렌드를 켜는 경우: 늦게 만든 extension 이 원래와 같은 동작을 하도록(IsComponentExtensionValid 경로 포함). 맵 이벤트로 블렌드를 켜는 게 있으면 그 맵은 빠른 길을 끄는 판정도 고려.
3. 범위: 커스텀 맵 열기(게임 화면·편집기 모두)와 다시 하기 ResetDecorations. 범위 밖·외부 패치(BlendModeEffect/ComponentExtension/SharedMaterials/scrVisualDecoration.SetBlendMode 의 외부 prefix·postfix·transpiler) 있으면 원래 길. Main.Unload 에서 해제.
4. 검증 도구: decoload-v3 에 효과 enabled, extension 유무·종류·state 요약, ShaderFamily, blendMaterial 참조(재질 행 순위), 렌더러 sharedMaterials·property block 해시. 끔/켬 `decoload compare` 엄격 일치(차이 0)여야 함. 사용 카운터 `LOADW_BLEND_USE`, 막힌 이유.
   blendbench 로 켬에서 Awake/OnEnable 콜백 비용이 거의 0이 되는지.
5. Claude 실기 절차(loadprof.py ARMJSON/ARMPRE/STEPS): 상태 대조 arche hello dd (+블렌드 켜는 맵이 있으면), 시간 ABBA, framecmp 픽셀, 곡 중 블렌드 켜기.

막히면 관습적이지 않은 방법도 시도(예: 프리팹 사본의 효과 컴포넌트 상태를 미리 초기화해 복제 시 직렬화로 복사되게 하기, Awake 를 표본 하나로 계산해 결과를 복사).
