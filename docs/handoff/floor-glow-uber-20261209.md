# 트랙 타일 + 글로우를 한 셰이더로 원본과 바이트까지 같게 — 실험실 지시서 (2026-12-09, Codex)

## 배경
- 타일 모양 오브젝트 장식은 운반 렌더러 + 원본 FloorMesh DXBC 번역 셰이더(tools/floorinst/FloorMeshCarrier.shader, SM4, float4 상수 버퍼 배열)로 묶어 Lost 0~60초 +55~70%, 게임 안 정지 화면 0바이트를 확인했다(ObjFloorBatch.cs).
- 트랙 타일(scrFloor, ADOFAI/FloorMesh)도 숨김 상한이 HELLO +19.4%. 그런데 타일 사이에 그 타일의 `topGlow`(SpriteRenderer, Sprites/Default 계열 재질)가 끼어 있다:
  topGlow.sortingOrder = floor.sortingOrder + 10 (scrFloor.UpdateGlowSortingOrder), 타일 순서는 5 간격(MoveBackBy) → 글로우가 두 칸 앞 타일과 같은 순서(동점: 셰이더 ID → 재질 ID 순).
  HELLO 30초: 보이는 글로우 38개 중 36개 알파 0.02~0.12, 60초 25/25 알파 최대 0.48, 100·150초는 거의 모두 알파 0.
- 목표: 타일과 글로우를 **원래 그리기 순서 그대로 하나의 운반 메시**에 넣고, 정점마다 종류(타일/스프라이트)를 골라 그리는 셰이더 하나로 그린다. 두 길 모두 원본 셰이더와 바이트까지 같아야 한다.

## 할 일 (tools/floorglow/ 에서만, 게임 실행·DLL 설치·커밋 금지)
1. 게임 자산에서 topGlow 가 쓰는 셰이더(이름·DXBC·상태)를 읽기만 하여 추출(UnityPy, 기존 out/asset-reader-deps, 패키지 설치 금지). 실제 topGlow 재질이 무엇인지는 게임 코드(scrFloor 프리팹)와 자산으로 확인한다(Sprites/Default 로 단정하지 말 것).
2. tools/floorinst 의 생성기(generate.py, trial11-cb-sm4 방식)를 바탕으로 **두 길 셰이더**를 만든다: 정점 속성(예: uv3.y)으로 종류를 고르고 (a) FloorMesh 원본 계산, (b) 글로우 셰이더 원본 계산. 장식/타일 값은 float4 상수 버퍼 배열(종류마다 필요한 값만).
   SM4 유지(SM5 는 바이트가 달랐다), precise·명령 순서를 원본 DXBC 대로.
3. 독립 D3D11 실험실에서 원본(타일은 원본 FloorMesh DXBC 개별 Draw, 글로우는 원본 글로우 DXBC 개별 Draw, 실제 순서대로 섞어서)과 새 셰이더(한 번 Draw)를 같은 입력으로 그려 바이트 비교. 3440x1440 R8G8B8A8, 실제 타일 메시(tools/floorinst/meshes 참고), 글로우 알파 0/0.1/0.5/1, 겹치는 배치 포함. 0바이트가 될 때까지 고친다.
   한 셰이더 안의 분기가 다른 길의 컴파일 결과를 바꾸면(레지스터 배치·명령 순서), 그 원인을 찾고 해결책(예: 분기 구조, 속성 배치, [branch]/[flatten], 별도 pass 불가 이유)을 시험한다.
4. 유니티 셰이더 파일 tools/floorglow/FloorGlowCarrier.shader 와 RESULT.md(한국어): 원본 구조, 바이트 비교 표, 실패한 시도 전부, 다음 시도.
