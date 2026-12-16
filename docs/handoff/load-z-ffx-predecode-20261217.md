# Load Z · 효과 Decode 미리 계산 (MoveDecorations 등) (2026-12-17, Claude → Codex)

작업 트리 `E:/StutterFixWork/wt-loadY` (claude/load-y, Load Y 위). 빌드(Player, PlayerAuto)와 문서까지. 게임 실행·설치·커밋 금지.
디컴파일 `E:/StutterFixWork/decompiled-20261124` (읽기만, 복사 금지). 결과 `docs/handoff/load-z-ffx-predecode-20261217-result.md`.
결과가 원래와 비트까지 같아야 한다. 기본 끔 설정 `LoadZPreDecode`. 외부 패치는 외부 transpiler 만 막고 prefix/postfix 는 근거와 함께 허용(사용 카운터 필수).

## Claude 실측 (Load Y loadprof sample 31, 계측 비용으로 부풀었음 — 상대 비율로 볼 것)
AEF: Arche event.MoveDecorations 97,694회 est 2,487ms, effect_decode 110,046회 1,534ms, effect_add 796ms, event_lookup 2,679,431회 610ms, event_disabled_lookup 1,897,719회 226ms.
DD: MoveDecorations 173,348회 4,226ms, decode 2,857ms, add 1,346ms, lookup 4.9M 1,164ms, disabled 3.5M 406ms, RecolorTrack 344ms.
Lost: MoveDecorations 28,580 683ms, decode 651ms. HELLO: decode 283ms, MoveTrack 197ms, MoveDecorations 145ms.
(무계측 AEF 전체: Arche ≈1.0초, HELLO ≈1.0초)

## 아이디어
`ffxMoveDecorationsPlus.Decode(LevelEvent)` 는 Unity API 없이 이벤트 사전 값 약 26개 + disabled 사전 + GetColor(문자열 해석) + tag Split 이다.
곱하는 값 tileSize(ADOBase.controller.tileSize), crotchet, decManager(scnGame.suitableDecManager) 만 실행 시점 값이다.
→ 맵 파일 읽기의 작업 스레드(ParallelDecode 가 LevelEvent 를 만든 직후, 또는 별도 작업 스레드)에서 이벤트별로 원시 값(곱하기 전)을 구조체로 미리 계산해 두고,
  Decode prefix 에서 그 이벤트의 계산값이 있으면 원래와 **같은 연산 순서·같은 피연산자**로 필드를 채우고 원래 Decode 를 건너뛴다. 없으면 원래 Decode.
- 정확성: Vector2 * float, /100f, (Vector2) 캐스트, (DecPlacementType) 캐스트, GetFloat/GetInt/GetBool/GetString/GetColor 의 정확한 의미(디컴파일 확인)를 그대로. targetTags.AddRange 순서.
- LevelEvent 가 Decode 전에 바뀌는 경로(에디터 편집, 다른 모드)가 있으면 미리 계산이 낡는다 → 이벤트 사전의 버전/참조 확인이나, 맵 열기 첫 AEF 에서만 쓰기.
- 비용이 큰 다른 효과(RecolorTrack, MoveTrack, SetFilterAdvanced, ffxPlusBase 공통 Decode 부분)도 같은 방식이 이득이면 포함(상한 0.1초 미만이면 제외).
- event_lookup/event_disabled_lookup 자체를 줄이는 다른 정확한 방법(예: LevelEvent 의 사전을 키 순번 배열로 보는 읽기 전용 뷰)도 검토.
## 검증 도구
Load Y 의 `floorload dump/compare aef` 가 효과 컴포넌트의 이 필드들(위 26개 + Used 플래그 + targetTags + ease + duration)을 모두 포함하는지 확인하고 없으면 추가.
사용 카운터 `LOADZ_USE`, 막힌 이유. Claude 실기 절차(상태 A/B 4맵, 시간 ABBA, 에디터 경로, 다시 하기)를 문서에.
막히면 관습적이지 않은 방법도 시도.
