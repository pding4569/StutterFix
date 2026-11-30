# 2.8.3 핫픽스 후보: Quartz 3.0 알파-5 장식 미리 불러오기 (2026-11-30)

## 무엇이 바뀌었나
Quartz 런타임이 2026-11-30 07:34 자동 업데이트(3.0.0-alpha-4 → 3.0.0-alpha-5, 알파 채널)되며 최적화에 '장식 병렬 불러오기'(`ParallelDecorationLoading`, 기본 켬)가 생겼다.
맵을 열기 전 장식 이미지를 UnityWebRequest 로 원본 크기·밉맵 전체로 불러와 게임 이미지 칸(`imgHolder.customSprites`)에 넣는다.
그러면 이 모드의 이미지 미리 풀기가 0장이 되어 큰 이미지 줄이기·깨진 이미지 건너뛰기가 빠진다.

## 고침
이 모드의 이미지 미리 풀기가 켜져 있으면 Quartz `DecorationPreloader.ShouldPreload` 를 false 로 (Harmony `StutterFix.QuartzPreload`).
어셈블리 로드 뒤 찾고(Quartz 는 런타임 DLL 을 따로 불러옴), Main.Unload 에서 푼다. Quartz 설정 파일·다른 기능은 그대로.

## 측정 (2.8.2 소스에서 이 고침만 뺀 빌드 vs 넣은 빌드, PlayerAuto, 곡 전체, 2560x1600 144Hz)
| 맵 | 2.8.2 | 핫픽스 후보 |
|---|---|---|
| HELLO (BPM) 2026 | 맵 열기 20초, 271 FPS, 끊김 30번, 시작 연출 뒤 최악 288ms | 12초, 282 FPS, 끊김 0번, 23ms |
| PLUM MEGAMIX | 맵 열기 51초, 433 FPS, 끊김 71번, 최악 1006ms | 39초, 447 FPS, 끊김 26번, 188ms |
- 게임 화면(HELLO·Windflower·PLUM)과 편집기(HELLO) 모두 "Quartz 미리 불러오기 대신" 로그, 오류 0.
- 작업 브랜치(claude/v3-282port) 같은 고침의 다른 맵: HELLO 339→352 FPS(2쌍), Exit 539→558, Windflower·Lost·Arche 차이 작음.

## 공개 전에 남은 것
버전 2.8.3 올리기, 일반 빌드 ZIP, 릴리스 체크리스트(2.8.2 때 docs 의 '올릴 때 체크리스트').
