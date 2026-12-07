# 3.0.0 알파 1 출시 전 검사 (2026-12-08 새벽)

바꾸지 않은 플레이어 ZIP(`./pack.sh alpha 1`)을 빈 모드 폴더에 새로 깔고(기본 설정), 별도 도우미 모드
`tools/ReleaseCheck`(자동 플레이 → 곡 끝 → 정상 종료)로 12맵을 끝까지 돌렸다. 스크립트 `E:\StutterFixWork\alpha_check.py`
(원래 모드 폴더는 게임 폴더 밖으로 옮겨 두고 끝나면 되돌림, UMM Params 복원). 화면은 모니터가 꺼진 1024x768 60Hz,
마인크래프트 서버(java, 개인 메모리 약 6GB)가 함께 돌았다.

## 결과: 12/12 완주, 크래시 0, 모드 오류 0, 정상 종료

| 맵 | UMM 창 열림(첫 검사) | UMM 창 닫음 |
|---|---|---|
| HELLO | 255 FPS, 최악 40ms | 337 FPS, 35ms |
| Windflower | 319, 143ms@278.6 | 460, 71ms@293.3 (첫 열기 VRAM, 알려진 것) |
| Arche | 378, 131ms@6.2 | 603, 133ms@6.3 → 아래 수정 |
| 7777 | 326, 164ms@243.6 | 467, 17ms |
| DD | 290, 238ms@142.4 | 407, 40ms@397.7 (VRAM 넘침 구간, 알려진 것) |
| Exit | 361, 116ms@201.6 | 553, 19ms |
| scam | 332, 19ms | 484, 13ms |
| eLadia | 444, 16ms | 760, 11ms |
| Timeline | 410, 20ms | 646, 11ms |
| Flower Rocket | 454, 17ms | 786, 11ms |
| PLUM | 331, **1323ms@526.4** | 549, 219ms@10.4 (곡 시작, 알려진 것), 끊김 58 |
| Lost Requiem | 302, 184ms@321.0 | 409, 26ms |

## 찾은 것

1. **UMM 창이 열린 채 곡을 하면 FPS 가 약 35% 낮고 곡 중 힙이 계속 쌓인다.** UMM 은 `ShowOnStart=1`(기본)이라
   게임을 켜면 창이 열려 있다. 7777 같은 DLL·설정 대조: 열림 308 FPS·곡 끝 힙 4751MB / 닫음 468 FPS·1074MB
   (도우미가 곡 끝에 `GC.GetTotalMemory` 기록). 프레임당 약 64~80KB 쓰레기 → 곡 중에는 GC 를 멈춰 두므로 곡 200~320초쯤
   6GB 한계에서 점진적 GC 한 번(130~240ms, 입력 틈). PLUM 은 같은 쌓임(게임 개인 메모리 곡 중 +5.3GB)이 시스템 RAM 을
   다 써(남은 메모리 7~42MB, 페이지 읽기 초당 2~5만) 0.5~1.3초 멈춤이 됐다.
   - 이분 탐색(11-22 06:17 없음 → 11-23 09:38 있음)이 짚은 범위는 원인이 아니라 FPS 가 오른 지점이다(같은 쓰레기라도
     프레임이 많으면 곡 안에 한계에 닿는다). 2.8.2·rc 도 같은 길이면 FPS 가 낮아 7777 안에 닿지 않았을 뿐이다.
   - 대응(사용자 결정 대기): 곡 시작 때 UMM 창이 열려 있으면 닫고 곡 끝에 다시 열기 / 안내만 / GC 한계 낮추기.
2. **Arche 곡 시작 무렵 133~140ms 와 104ms(모드 탓, 고침)**: 맵을 연 지 3초 뒤 `BgCamSkip.Rescan` 의
   `FindObjectsByType<Renderer>` 전체 훑기(장식 2.9만 개, 136 표본), 그 뒤 `FlashSkip.Find` 의 `FindObjectsByType<scrFlash>`
   (모든 MonoBehaviour 를 훑음, 104 표본)가 따로 된 프레임이었다. 사용자가 맵을 열고 몇 초 안에 누르면 카운트다운·곡 초반에
   보인다. 둘 다 장식을 다 만든 직후의 맵 열기 프레임 안(ImagePrefetch.End)에서 하도록 옮겼다(BgCamSkip.ScanNow, FlashSkip.FindNow).
   검증(도우미 + 자동 시험 상태 기록, 이전 빌드 대 새 빌드): Arche·7777·HELLO 모두 찾은 대상 같음(l10=20 l11=2 flash=2 videos=1,
   번쩍임 사각형 4), 곡 중·곡 끝 건너뛴 비율도 프레임 수 차이 안에서 같음. Arche 6.2초 136ms 사라짐.
   남은 Arche 6.4초 약 100~107ms 는 메인 스레드가 이전 프레임 출력을 기다린 것(GfxDeviceClient::WaitForPendingPresent,
   렌더 스레드·GPU 쪽, 맵 열기 직후 첫 그리기)이라 따로 본다(이전 빌드에도 있음).
3. **2.8.x 에서 올라오는 설정(12세대)**: 2.8.2 방식 설정(DefaultsGen 3, MaxQueuedFrames 0)으로 켜면 DefaultsGen 12,
   MaxQueuedFrames 4, 자동 해상도 켬·목표 0 으로 바뀌고 게임 로그 "앞서 준비하는 프레임 4" 확인.
4. 측정 주의: 이 PC 의 사용자 설정에는 예전 시험에서 켠 값(TagIndex·PhysicsPause·MoveEpsilon·DecoFastCompact·스레드 2)이
   남아 있어 지금까지의 측정이 새 사용자 기본과 달랐다. PLUM 할당량은 이 차이와 상관없었다(초당 약 2MB).
   자동 시험(AUTOTEST)이 켜진 판은 UMM 창을 닫으므로 도우미만 쓴 판보다 FPS 가 높다(7777 451 대 322).

## 남은 것 (알려진 문제)
- Windflower·PLUM·DD 의 VRAM 끊김(첫 열기 한도, 넘침 구간), PLUM 곡 10.4초 219ms.
- 도구: `alpha_check.py` 환경 변수 REUSE(지난 새 설치 폴더 재사용)·SETTINGS·DLL·HELPER_OPT=closeumm·AUTOTEST_STEPS·OUTDIR·TAG,
  `memlog.ps1`(남은 메모리·게임/서버 메모리·페이지 읽기 1초마다).
