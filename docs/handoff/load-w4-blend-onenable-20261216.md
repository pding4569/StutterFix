# Load W4 · 장식 복제 때 블렌드 효과 OnEnable 비용 (2026-12-16, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadW`, 브랜치 `claude/load-w` (W3 1ede539 위). 게임 실행·설치·커밋은 하지 말고 빌드(Player, PlayerAuto)와 문서까지만. 결과는 `docs/handoff/load-w4-blend-onenable-20261216-result.md`.
디컴파일 참고: `E:/StutterFixWork/decompiled-20261124` (읽기만, 저장소에 복사 금지).

## 배경 (Claude 실측)
- W3 setupbench Arche: visual-blend 17.5us = 스프라이트 효과 enabled=false 3.2 + sprite material getter 복제 6.5 + shader set 1.3 + new Material 5.3. W3 두 후보는 같음(decoload-v3 equal 3맵)이지만 blend_disables=0(효과가 켜진 채 들어옴), enum 은 DD 1755회뿐 → 이득 없음, 합치지 않음.
- 장식 프리팹의 `blendModeEffect`·`meshBlendModeEffect`(BlendModes.BlendModeEffect)가 켜져 있어 복제(Instantiate/InstantiateAsync)마다 `OnEnable → InitializeComponentExtension`:
  `ComponentExtension.CreateForObject`(GetComponents, Activator.CreateInstance, GetOverridedShaderProperties, OnEffectEnabled) + `SetMaterialProperties(force=true)` → `CreateBlendMaterial` 로 **장식마다 새 Material** + OnEffectMaterialCreated(렌더러 재질 바꿈?) + 키워드/프로퍼티 블록.
  그다음 Setup 의 SetBlendMode(None) 가 enabled=false → `OnDisable → RendererExtension.OnEffectDisabled → SetRendererMaterials(defaultMaterial)`, 이어서 `spriteRenderer.material` 이 그 기본 재질을 복제.
- Arche 장식 28,835개 중 거의 모두 None. 복제 비용은 장식 하나 약 73~100us (decobench: 복제 73~77us, 미리 만든 것 옮기기 44us).

## 할 일
1. **계측(먼저)**: 맵 열기 중 장식 프리팹 복제에서 BlendModeEffect.OnEnable(두 효과 각각)과 Setup 쪽 OnDisable 의 호출 수·합계 시간. 표본 방식(stride)으로 측정 비용을 낮추고, 측정 비용 자체도 기록. 자동 시험 명령(예: `blendbench <stride>|report`) 로그 키 `BLEND_BENCH ...`. 장식 프리팹에서 두 효과의 enabled 상태, ShareMaterial, componentExtension 종류도 한 번 찍기.
   추가로 OnEnable 안을 CreateForObject / SetMaterialProperties(CreateBlendMaterial 포함) / 나머지로 나눌 수 있으면 나눌 것.
2. **정확한 빠른 길 설계(기본 끔, 설정 `LoadWBlendLazy`)**: 결과가 원래와 같아야 한다. 고려할 것:
   - 가장 단순한 안: 맵 열기 범위에서 복제 전에 프리팹의 두 효과를 끈 채로 복제하고(프리팹 원상 복구 필수, 예외에도), Setup 의 SetBlendMode 가 None 이면 원래 OnDisable 이 남겼을 상태(렌더러 sharedMaterials = RendererExtension.defaultMaterial, 그 뒤 원래 .material 복제)를 재현. None 이 아니면 원래 순서대로 켜기(그때 extension/material 생성).
   - **다른 점을 전부 나열하고 각각 관측 가능한지 판정**: (a) 장식마다 만들어지던 blendMaterial 이 없음 → 렌더에 안 쓰이면 픽셀 영향 없음? 재질 ID 는 단조 증가라 남은 재질의 상대 순서는 유지되는지(Unity tie-sort = 셰이더 ID → 재질 ID). (b) 곡 중 블렌드 모드를 켜는 효과(SetBlendMode 를 부르는 이벤트, 예 ffx 장식 설정)가 오면 원래는 이미 있는 extension/blendMaterial(낮은 ID)을 재사용, 새 길은 그때 생성(높은 ID, 곡 중 비용) → 같은 블렌드 셰이더 장식 사이 그리기 순서가 바뀔 수 있음. 곡 중 블렌드 켜기가 있는 맵을 찾는 방법(맵 이벤트 스캔)과, 그런 맵에선 빠른 길을 끄는 판정. (c) componentExtensionState / ShaderFamily / OnEffectEnabled 의 정적 defaultMaterial 생성 시점(첫 생성은 원래 길로). (d) 다른 모드(Quartz 등)가 BlendModeEffect 나 프리팹을 패치하면 끔. (e) 편집기 경로, 다시 하기(ResetDecorations), ExitFix 가볍게 다시 설정, GpuDeco, DecoLoadPipeline/DecoBatch(InstantiateAsync) 와의 상호작용.
   - 판정이 불확실하면 원래 길.
3. **검증 도구**: decoload-v3 에 두 효과의 enabled, componentExtension 유무/종류, blendMaterial 유무와 (재질 행에) 상대 ID 순위, 렌더러 sharedMaterials 를 넣어 비교. 새 길에서 blendMaterial 이 없는 차이는 "렌더 비사용"으로 따로 세고 그 외 차이는 0 이어야 함. 사용 카운터(`LOADW_BLEND_USE`)와 막힌 이유를 status 로.
4. Claude 실기 절차(loadprof.py ARMJSON/ARMPRE/STEPS)를 결과 문서에: 계측, 상태 대조(arche hello dd), 시간 ABBA, framecmp 픽셀 대조, 곡 중 블렌드 켜기가 있는 맵에서 빠른 길이 꺼지는지.

막히면 관습적이지 않은 아이디어도 시도하라(예: 프리팹 사본을 따로 둬서 효과 꺼진 프리팹으로 복제). 예상 이득 상한을 계측으로 먼저 보고, 상한이 작으면(Arche 0.2초 미만) 구현 대신 그 결과만 문서로.
