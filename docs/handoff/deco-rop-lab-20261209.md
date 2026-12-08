# 장식 섞기 비용 실험실 (2026-12-09) — Codex 지시서

## 목표
GPU 장식(GpuDeco)이 같은 장식을 원본 유니티 스프라이트보다 GPU 에서 2.7배 비싸게 그리는 이유를 **독립 D3D11 실험실에서 재현하고 원인을 찾는다.**
"원인 미확인"으로 끝내지 않는다. 재현이 안 되면 재현될 때까지 실제 조건(아래)을 하나씩 더 가깝게 맞춘다.
게임 실행·DLL 설치·제품 코드 변경·커밋은 하지 않는다(Claude 담당). 새 폴더 `tools/roplab/` 안에서만 작업한다.

## 이미 아는 숫자 (wt-m4 docs/direct-renderer/22-remove-work-plan.md 근거 5, HELLO 50초 정지, 3440, 메인 카메라 GPU)
| 상태 | 카메라 GPU |
|---|---|
| GpuDeco 끔(원본 SpriteRenderer, Sprites/Default·Sprites/Tile) | 5.36ms |
| GpuDeco 켬 | 6.70ms (픽셀 셰이더 실행 수 8.93억·삼각형 29,660 = 끔과 같음) |
| GpuDeco 픽셀 전부 discard | 4.56ms → 원본 장식 몫 0.80ms, GpuDeco 장식 몫 2.14ms |
| 4픽셀 중 1개만 섞고 나머지 discard | 8.18 (더 느림) |
| discard 코드 제거 | 8.74 |
| 텍스처 안 읽고 단색 / 단순 셰이더 | 8.11 / 8.02 |
| sfdebug/sfflat 를 한 번 바꾸면 그 뒤 보통 모드가 6.70→7.78 로 느려진 채 남음 | (드라이버 쪽 상태?) |
그 밖: RTX 4060 Ti 는 출력이 (0,0,0,0) 인 One/InvSrcAlpha 섞기를 이미 거의 공짜로 처리한다(장식 알파 0 discard 이득 0, memory deco-alpha-zero-blend-free).
camRT = 3440x1440 ARGB32(R8G8B8A8_UNorm), 깊이 32. 원본 스프라이트는 장식마다 따로 그리기 호출(재질 복제), GpuDeco 는 구간마다 인스턴스 한 번에 수백~수천 개.

## 실제 셰이더
- GpuDeco: `tools/gpudeco-lab/GpuDecoBatch.shader` (Blend [_SrcBlend]=One [_DstBlend]=InvSrcAlpha, ZTest LEqual, ZWrite Off, Cull Off, frag 첫 줄 discard 조건, Texture2DArray 4장 + 직접 텍스처 최대 48장 분기, `_SfDepthRank` StructuredBuffer, 정점 셰이더가 계산 셰이더 결과 버퍼를 읽음). 이 frag/vert 를 HLSL 로 옮겨 그대로 쓰는 변형을 반드시 포함.
- 원본: Unity 내장 Sprites/Default(정점색 × 텍스처, rgb*=a, Blend One OneMinusSrcAlpha, ZWrite Off, Cull Off, ZTest LEqual). 장식마다 따로 Draw.

## 실험실
- C++ D3D11 단독 실행 파일(기존 `tools/blendlab/build.bat` 의 MSVC/SDK 경로 방식 참고), 하드웨어 어댑터만. GPU 시간은 timestamp + disjoint 쿼리로 변형마다 수백 프레임 중앙값. 렌더 대상 3440x1440 R8G8B8A8_UNORM + D32 깊이(바인딩 여부는 변형).
- 장면: 실제 장식 이미지로 겹침을 재현한다. `D:/얼불춤 맵 파일/HELLO (BPM) 2026/` 아래 PNG 중 큰 것 30~80장(알파 0 영역이 많은 것과 적은 것 섞기), 화면 대부분을 덮는 크기로 겹쳐 배치(층 30/60/120). 원본 파일은 읽기만.
- 변형(각각 단독으로 하나씩 바꿔 원인 분리):
  1. 원본식: 장식마다 Draw, 텍스처 개별, Sprites/Default 식 셰이더
  2. 같은 셰이더, 인스턴스 한 번 그리기(인스턴스 데이터 StructuredBuffer)
  3. 2 + Texture2DArray(원본 크기 그대로 패딩 없이 같은 크기끼리) / 패딩 있는 배열
  4. 2 + frag discard(알파 0 · 조건)
  5. 2 + 깊이 버퍼 바인딩·ZTest LEqual / 깊이 없음 / 인스턴스마다 다른 z
  6. GpuDecoBatch frag 그대로(큰 분기 셰이더, 레지스터 수·점유율 영향) / 같은 일을 하는 작은 셰이더
  7. 보간값 개수(정점 출력 4개 대 12개)
  8. 인스턴스 한 번 대신 64/256개씩 끊어 그리기
  9. 셰이더 출력이 정확히 0 인지(알파 0 텍셀에서 rgb·a 모두 0.0) 대 아주 작은 값
  10. 그 밖에 재현에 필요한 것(셰이더 바꾼 뒤 느려진 채 남는 현상 재현 시도 포함)
- 각 변형의 GPU ms, 픽셀 수(파이프라인 통계 PSInvocations), 출력 이미지가 변형 1 과 바이트까지 같은지(같아야 하는 변형만) 기록.

## 결과
`tools/roplab/RESULT.md`: 표(변형·층수·GPU ms·원본 대비 배수·이미지 같음 여부), 재현 여부, 원인 판정과 근거, 게임의 GpuDeco 에 적용할 구체적 수정(파일·함수 수준). 재현 안 된 경우 무엇을 더 맞춰야 하는지와 시도한 것 전부.
빌드/실행 명령은 README.md 에. 측정은 다른 무거운 프로그램이 없을 때 한 번에 돌리고 원시 출력 파일도 남긴다.
