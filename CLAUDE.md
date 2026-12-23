# StutterFix

얼불춤(A Dance of Fire and Ice) 초고사양 커스텀 맵의 끊김을 없애는 Unity Mod Manager 모드.
사용자 목표: **플레이 중 순간 끊김을 아예 없애는 것** (평균 FPS보다 끊김 제거가 우선). 한국어로 대화한다.

## 경로

2026-10-09부터 실제 개발·시험 경로는 `E:\StutterFixWork\StutterFix`다. C: 프로젝트 원본은 앱의 폴더 핸들 때문에 삭제 보류 중인 옛 복사본이다. 새 작업은 E:에서만 한다. 측정 기록/PerfView 캐시는 E:로 이전했고 옛 경로는 호환 junction이다. 상세·검증 근거는 `docs/storage-migration.md`.

| 무엇 | 경로 |
|---|---|
| 게임 DLL (참조) | `D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice\A Dance of Fire and Ice_Data\Managed` |
| 설치 위치 | `D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice\Mods\StutterFix\` |
| 로그 | `%USERPROFILE%\AppData\LocalLow\7th Beat Games\A Dance of Fire and Ice\Player.log` (`[StutterFix]` 접두어) |
| IL 스캐너 | `tools/ilscan` (.NET 8, System.Reflection.Metadata). 예전 `%TEMP%\ilscan` 은 윈도우 임시 파일 정리에 지워졌다(2026-10-01 무렵) |
| 원격 | GitHub `pding4569/StutterFix` |

Unity 6000.3.10f1, Mono, UMM 0.32.5, HarmonyLib, DOTween. 모드 대상은 netstandard2.1.

## 작업 순환

1. 고친다 → `.claude/hooks/build-install.sh` 훅이 자동으로 빌드하고 Mods에 복사한다.
   게임에서 **Ctrl+F5**(또는 설정창의 "모드 다시 불러오기")를 누르면 게임을 켠 채로 새 DLL이 적용된다.
   새로 게임에 무언가를 걸면(Harmony ID, 정적 이벤트, PlayerLoop, 다른 모드 감싸기) `Main.Unload`에 되돌리는 코드도 반드시 넣는다.
2. 사용자가 게임을 켜고 맵을 돌린 뒤 "됐어"라고 한다.
3. `/log` 스킬로 최근 판만 요약해 본다.
   측정 MCP `sfmeasure`(`tools/sfmeasure`)가 붙어 있으면 2~3을 직접 한다: `sf_run`/`sf_ab` 로 게임을 켜서 돌리고 요약을 받는다. A/B 는 판마다 게임을 새로 켜는 `sf_ab` 로.
4. `/ship` 은 사용자가 부를 때만: 빌드, 설치, 한국어 커밋(측정 근거 포함), 푸시.

## IL 스캐너 (디컴파일러 대신)

```bash
cd tools/ilscan && dotnet build -c Release            # 처음 한 번
bin/Release/net8.0/ILScan.exe <dll> <호출이름>          # 그 이름을 부르는 곳 전부
TYPES=scrController bin/Release/net8.0/ILScan.exe <dll> ZZZ   # 타입의 필드/메서드(서명) 목록
METHOD=scrCamera bin/Release/net8.0/ILScan.exe <dll> ZZZ     # 타입의 메서드별 호출/정적필드 목록
```
인스턴스 필드(ldfld)는 `FIELDS=1` 일 때만 나온다. 디컴파일 결과(스크래치패드)도 %TEMP% 아래라 지워질 수 있다. 제네릭 호출은 `제네릭 X::Y` 로 풀린다.

## 확정된 원인과 해결 (측정값)

| 원인 | 측정 | 해결 |
|---|---|---|
| GC 정리 | A/B 125쌍: 평균 106→124fps | 곡 중 GC 멈춤 (`GcControl`) |
| `scrTextDecoration.SetCollider`가 매번 `new TextGenerator()` | 96MB/s, 초당 3891회 | 하나를 재사용 (`TextFix`) → 할당 110MB/s→4MB/s, 6GB 한계 도달 곡당 5~7회→0회 |
| DOTween `ReorganizeActiveTweens` O(n²) | 한 프레임 382ms (4981회) | 효과 도는 동안 `isUpdateLoop=true` (`TweenFix`) |
| PACL2가 매 프레임 글자 장식 34개를 같은 내용으로 다시 넣음 (`VariableStateManager.UpdateTexts`) | 호출 경로로 확인, 모드 끄면 0회 | 같은 글자면 `SetText` 건너뛰기 (`TextFix`) |
| 편집 복귀 시 `UnloadUnusedAssets` | 매번 120ms | 건너뛰기 |
| 에디터에서 죽고 다시 하기의 장식 전체 다시 설정(`ResetDecorations`, 장식마다 `Setup` 약 45µs) | Arche 1.3~1.45초씩 | 나가기의 "안 바뀐 장식은 가볍게"(`ExitFix`)를 다시 하기의 ResetScene 시점에도. 에디터 1.36→0.87초, 게임 화면(목록에서 연 맵) 두 번째부터 1.15→0.47초 |
| 타일 색 바꾸기가 스타일을 바꾸면 `FloorMesh.UpdateAllRequired`(scrController.LateUpdate)가 처음 보는 메시를 곡 중에 만듦(하나 약 45µs) | Windflower 99.0초 1,102개 중 604개 새로 만들어 32ms (엔진 단계 LateUpdate 33ms) | 재생 준비 때 같은 키·같은 필드로 미리 만들기 (`MeshWarm`) → 곡 중 새 메시 0개, A/B 4판: 41~44ms 끊김 → 없음, 준비 +0.27초 |
| 게임이 효과음을 처음 쓸 때 `AudioManager.FindOrLoadAudioClip` 이 메인 스레드에서 `Resources.Load` + Vorbis 압축 풀기 | Windflower 곡 22.7초: sndHeldbeatStartFuse 7ms + sndHeldbeatLoopFuse 24ms 한 프레임 (PerfView: 38ms 내내 FMOD 압축 풀기) | 재생 준비 때 맵이 쓸 수 있는 소리(맵·타일·자유 이동·행성 수·ffxPlaySound·누르는 박자 소리) 미리 불러오기 (`SoundWarm`) → 곡 중 새로 불러온 소리 0개, A/B 4판: 끔 29~30ms(두 판 모두 22.7초) → 켬 없음, 준비 +56ms |
| 타일 이동 효과(`ffxMoveFloorPlus`)가 타일마다 DOTween 을 만들고 이전 것을 Kill | Lost Requiem 531.8초 효과 하나 53~55ms(타일 8,171개, 트윈 2만 개), HELLO 125.6초 길이 0 이동 22ms(타일 8,933개) | 모드가 직접 돌림 (`FloorAnim`, DecoAnim 과 같은 표 방식). 길이 0 은 ZeroTween 식으로 바로 씀. 검증: 4개 맵 진짜 DOTween 과 나란히 프레임 47만 번 다름 0, 길이 0 원래 코드 결과와 다름 0. 플레이어용: LR 56→26ms, HELLO 41→25ms, 끊김 1→0 |
| 곡 초반에 처음 쓰는 효과의 JIT (모드 함수·게임 효과 함수가 처음 불릴 때 컴파일) | HELLO 2026 5.1초: 첫 장식 이동(장식 1개) 8ms, 첫 타일 이동(타일 1개) 6ms, 프레임 42~43ms | 켤 때 `MethodHandle.GetFunctionPointer` 로 미리 컴파일 (`JitWarm`, 모드 1,848개 + 게임 효과·장식·타일·행성·지휘자 1,110개, 약 0.47초). **Mono 에서 `RuntimeHelpers.PrepareMethod` 는 아무것도 안 한다**(1,843개 23ms, 비용 그대로). 플레이어용 A/B 4판: 끔 42·43ms → 켬 끊김 없음 |
| 편집기에서 맵을 새로 열 때 지난 맵이 안 풀림 (게임: `scnEditor.Start` 가 `Application.wantsToQuit` 에 더하고 `QuitToMenu` 에서만 뺌 → 옛 편집기·옛 scnGame·옛 LevelData 가 정적 이벤트에 남음. PACL2 `_textDecorationsOnPlay` 도 옛 글자 장식 → 옛 타일·장식 관리자로 이어짐. 모드도 `ExitFix.bases`·`FfxReuse.age`·`Dormancy`·`EffectBudget`·`LoadFix` 등이 지난 맵 장식·효과를 붙잡음) | Arche 뒤 HELLO: 정리 뒤 힙 1,630MB (HELLO 만 열면 약 0.3~0.5GB), Arche 다시 열면 2,578MB | 새 편집기 시작 때 지워진 편집기 콜백을 빼고 그 옛 scnGame.levelData·옛 장식 관리자 목록을 비움(`LeakGuard`), 새 맵 파일 열 때 모드 쪽 기록을 놓음(`ExitFix.LoadLevelPrefix`). → 694MB / 1,735MB. 찾는 도구: 자동 시험 `whoholds <형식>`, `whoholdsev`(지금 맵에 없는 LevelEvent), `listtail` |
| 깨진 이미지(PNG 끝이 잘림)가 있으면 게임 `LoadTexture` 가 null 텍스처에 "성공" 상태를 돌려줘 `GetOrAddSprite` 가 null 예외 → 장식 불러오기가 멈춰 **맵이 안 열림** | ALPHA WYSI EX 장식 이동 45867번 `nevCTF/nes_leeeeeeeeeeeetterbox_2-3-5.428571pp.png` (유니티 LoadImage 도 실패). 찾은 도구: `DecoDiag`(개발자용, `decodiag.txt`) | 상태를 오류로 바꿔 없는 파일처럼 건너뜀 (`ImagePrefetch.BrokenImagePostfix`) → 맵 열림 108초, 곡 끝까지 351 FPS |
| 이미지 원본이 매우 큰 맵에서 3072 로 줄여도 VRAM 이 모자람 (자동 한도가 첫 단계 3072 만 썼음) | ALPHA WYSI EX(이미지 1520장, 원본 약 100GB, 3072 에서 약 47GB = 비어 있는 VRAM 의 7.7배): 190~193초 그리기·GPU 대기로 31~42ms 프레임 연속 | 3072 로도 비어 있는 VRAM 의 5배를 넘으면 2048/1536/1024 까지 더 줄임 (`PredictDeepRatio`). sf_ab 2쌍: FPS 214→281, 곡 중 최악 42→17ms. 곡 전체: 최악 66→26ms, 끊김 3→0, 맵 열기 108→90초 |
| 큰 이미지를 줄이는 맵의 열기: C# 줄이기 + 원본 크기 그림·풀린 원본 줄을 메모리에 다 쓰고 다시 읽음 (ALPHA Arche: PNG 2.75GB 가 풀면 737GB, 대부분 0) | WYSI ALPHA 작업 스레드 합계 줄이기 291초 / 풀기·필터 82초. Arche ALPHA 열기 487초 | 네이티브 줄이기(`sf_downscale`, 정수 합계라 C# 과 바이트까지 같음) → 필터·줄이기 한 줄씩(`sf_unfilter_downscale`) → libdeflate 1.24 를 고친 흘려 풀기(`native/sfnative/stream_template.h`, `sf_png_shrink`) → 필터 없는 줄은 제자리에서, 0 인 64바이트 덩어리·칸 건너뜀, 합계 0 인 칸은 나눗셈 없이 0. 검증: 실제 PNG 14,710장 오프라인 다름 0, 개발자용 게임 안 전부 대조 다름 0. 열기: Arche ALPHA 487→71초, WYSI 89→30초, Finale 80→25초 |
| PACL2 손실 압축이 켜진 맵에서 원본 RGBA 를 텍스처에 넣었다가 Compress 순간 DXT 로 바꿔 넣음(원본 넣기가 버려짐) | WYSI ALPHA 메인 스레드 넣기 11.5초 | 처음 16장이 원래 길로 모두 압축되면 나머지는 DXT 를 바로 넣음(`TexCompress.DirectAllowed`, LoadTexture 의 maxSideSize 가 있으면 원래 길). 넣기 11.5→3.0초, 열기 30.1→21.7초, 바로 넣은 1363장 모두 뒤이어 압축 불림 |
| 깨진 이미지를 장식마다 다시 읽음 (게임은 실패한 이미지를 기억하지 않음) | ALPHA Arche 깨진 3장을 70번, 메인 스레드 7.2초 | 이번 불러오기에서 깨졌다고 확인된 파일은 1바이트 표시로 바로 실패(`ImagePrefetch.BrokenMarker`). 73.3→66.2초. 안내창에는 "알 수 없는 오류" 대신 "깨진 파일"(`MarkBrokenResult` + 안내창 만드는 동안만 `RDString.Get` 바꿈) |
| BC7 압축기가 모드 6/5/4 뿐이라 기준(45dB) 바로 아래 그림이 원본 PNG 로 남아 열 때마다 풀기·필터 | HELLO 원본 203장, 열기 이미지 기다림 350~430ms | 기준에서 1dB 안쪽으로 떨어진 그림만 2영역 모드(1·3·7)까지 다시 압축(`ImagePrefetch.PartRetry`, 첫 압축은 예전과 바이트까지 같아 캐시 유지). HELLO 원본 203→179장, 기다림 350~430→177~188ms, 열림 9.6~9.7→9.3초. GPU 해독 대조 모든 모드 다름 0 |
| 형태 칸(ShapeCellsCpu, 투명 칸 지도)이 해독이 끝난 큰 그림을 다시 훑고, 불투명 구간에서도 줄마다 칸을 다시 봄 | Lost(VRAM 맞음, 원본 413장) 작업 스레드 3.3초 | 이미 모두 표시된 칸만 남은 줄은 건너뛰고(같은 결과), PNG 필터를 되돌린 8줄마다 캐시에 있을 때 훑음(`PngDecoder.FuseShape`). 4맵 735장 C# 계산과 다름 0. ABBA 형태 칸 시간 0.6~1.1→0.2~0.3초, 이미지 기다림 HELLO 167~236→133~159ms, Windflower 96~99→57~81, Arche 236~270→189~224 |
| 미리 풀어 둔 BC7/BC1 그림을 메인 스레드가 유니티 텍스처 메모리에 복사(TexPut) - 새 메모리 첫 쓰기 페이지 폴트가 대부분(복사를 빼도 그 비용이 Apply 로 옮겨 감) | HELLO 넣기 0.83초, DD 1.4초. 메인 스레드에서 D3D11 텍스처를 바로 만들면 드라이버 복사로 오히려 1.03/1.8초 | 작업 스레드 하나가 블록이 준비된 그림을 D3D11 `CreateTexture2D` 로 미리 만들고, 메인은 `Texture2D.CreateExternalTexture` 로 감싸 LoadTexture 결과를 바꿔 줌. 감싼 직후 렌더 스레드 이벤트로 우리 참조를 놓아 유니티가 지울 때 원래처럼 풀림(놓을 때 참조 0 된 것 0/1,669; 들고 있다가 놓는 방식은 편집기 열기 전 VRAM 2.08GB 남음 -> 넘기기 0.45GB, 원래 0.42GB) (`ExtTex`, maxSideSize 있는 호출·PNG 대조 중에는 원래 길). 대조: HELLO 532·DD 2,031·Windflower 911장 유니티 원래 길과 픽셀 다름 0. ABBA: 넣기 HELLO 0.83→0.47, DD 1.42→0.79, Windflower 0.46→0.23, Arche 0.67→0.52초, 열기 0.1~0.2초 빨라짐, FPS 같음 |
| 외부 텍스처 뒤 메인 스레드가 그림 해독을 기다림(맵 파일 읽는 동안 미리 풀기의 총량 768MB·긴 변 3072 가 모자람) | 기다림 HELLO 0.29~0.38초, DD 0.62~0.74초, Arche 0.22초 | 16GB 이상 3072MB·긴 변 8192, 남은 실제 메모리·커밋의 1/4 상한(`ImagePrefetch.BudgetNow`). 긴 변만 키우면 큰 그림이 총량을 먼저 차지해 HELLO 가 늦어짐. ABBA: 기다림 HELLO→0.01, DD→0.26~0.34, Arche→0.002초, 열기 HELLO 7.15→6.95, DD 11.15→10.85, Arche 10.95→10.7, Windflower 5.4→5.3초(Lost 같음), 최소 남은 커밋 차이 1GB 안, FPS 같음 |
| 화질 미달로 원본 RGBA 를 넣는 그림은 여전히 메인 스레드 복사(TexPut) | HELLO 열기 프레임 장식 단계의 25% | 외부 텍스처 스레드가 BC7 판정이 끝난(그만둔) RGBA 그림도 만듦. ImageOffload 기록은 바꾼 텍스처로(`RecordUpload(외부 텍스처)`). 대조: HELLO 700장(원본 168)·DD 2,734장(원본 703) 다름 0, 오프로드 다시 올리기 시험 39/39 같음. ABBA 열기 HELLO 6.95→6.6, DD 10.95→10.35, Arche 10.7→10.2~10.5, Windflower 5.3→5.15초, FPS 같음 |
| 이벤트로 바꾸기(new LevelEvent 13만 7천 개)를 한 스레드에서 | Arche 3.85초 | 작업 스레드가 미리 만들고 원래 반복문은 순서대로 받음(`ParallelDecode`, 메인 스레드 전용일 수 있는 두 값은 미리 구함). 2.5~2.9초(GC 할당 잠금으로 1.4배). 대조 6,634개 다름 0 |
| 이미지 장식 프리팹 복제가 하나 약 100us | Arche 2만 8,835개 약 4.2초 | 연달아 나오는 이미지 장식 구간을 `InstantiateAsync(프리팹, 개수, 부모)` 로(`DecoBatch`, 형제 순서 유지). 장식 단계 9.1→7.85초 |
| 고급 필터 `ResetFilters`("다른 필터 끄기")가 쓴 필터마다 `Type.GetType("이름, Assembly-CSharp-firstpass")` | 한 번 0.7ms, 효과 하나 2~18ms. HELLO 2026 35초 한 프레임 22ms | 결과 기억 (`TypeCache`) → A/B 4판: 곡 중 최악 48~55→24ms, 재생 시작 3.3~3.6→1.9초 |
| 판정 오차 막대 눈금이 사라질 때 `Image.DOColor` 로 매 프레임 눈금 그림을 다시 만듦(최대 60개) | HELLO 2026 자동 플레이 | 정점 색은 그대로 두고 CanvasRenderer 투명도만(`HitMeterFade`, 화면 투명도 같음). A/B 4판: 232·234 → 254·255 FPS (+9%) |
| "드라이버 쪽" 끊김 PLUM MEGAMIX 566초 36ms (첫 판만): 맵 연 뒤 VRAM 89%(게임 6GB). 숨어 있던 장식이 처음 보일 때 VidMm 이 밀려나 있던 그림을 다시 올리고(PageInOneAllocation) 다른 것을 내보내느라(Evict) GPU 가 멈춤 → 출력 대기열이 차서 메인 스레드가 28ms 대기(dxgkrnl SignalPresentLimitSemaphore 가 깨움). GPU 19ms 라 "게임 처리"로 잘못 분류돼 VRAM 학습이 안 걸렸다 | PerfView ThreadTime + `tools/etwstall` | 맵 연 뒤 VRAM 88%↑(절반 넘게 게임 몫)이면 다음 열기부터 한 단계 줄임, 이 이유로는 2048 까지만(`VramGuard.AfterOpen`). 3072: 36·33ms → 2048: 20·23ms |
| PLUM 곡 시작 1.5~5초 50ms 프레임 60~95개(VRAM 압축 켬, 6판 중 3판): 맵 연 뒤 전용 VRAM 7.94/8GB, 공유로 밀린 약 400MB 가 곡 시작 뒤 돌아오는 이동(램·디스크 무관). 깨끗한 판은 이동이 곡 시작 전에 끝남 | typeperf 1초 기록(공유 385→51MB) | 압축 계획에서 3072 로도 예산 초과면 미달 큰 그림을 처음부터 2048(`ImagePrefetch` 전부 압축 계획). 6/6 판 0 |
| DD 곡 10~40초 180~270 FPS·33·51초 끊김: 맵 연 뒤부터 DXGI 사용량이 예산 초과라 "예산 아래→위" 조건의 맡기기가 362초에야 켜짐 | 공유 2.4GB, 짧은 판 6+6 | 맵 연 뒤 게임 전용 80%↑ 맵(Tight)은 공유 1GB×3초면 맡기기+60초 넘게 안 쓸 그림 미리 맡기기, 돌려받기 프레임당 32MB(`ImageOffload`). 251→425 FPS |
| DD 남은 큰 멈춤(가끔 76~204ms, 맡기기 활동 없는 순간 = VidMm): 압축하고도 미달 원본 7.6GB 가 VRAM 초과 | 오프라인 BC7 화질 분포 `bc7lab/dd_census.py` | 압축하고도 넘친 맵(1단계↑)만 화질 기준 40dB(큰 그림 35), 예전 45dB 미달 표시는 뒤에서 다시 압축(사용자 승인). 437~442 FPS 끊김 0, PLUM VRAM 7.5→5.5GB |
| 곡 첫 판정 프레임 18~36ms: 판정 경로·다른 모드(Quartz) 패치 함수와 그 호출 대상·닫힌 제네릭이 처음 컴파일 | profsamp 표본(Mono 컴파일 스택) | 곡 준비 때 세션에 한 번 판정 경로·모든 Harmony 패치 함수의 IL 호출을 3단계까지 따라 컴파일(`JitWarm.PlayPostfix`, 약 1.7초). Arche 27→10, HELLO 30→21, PLUM 26→18ms |
| 맵 파일 읽기 Arche 7.4초: JSON 결과 디스크 캐시가 열 때마다 지문(SHA-256) 두 번(1.15초씩)·64MB 넘는 맵은 만들다 실패, 작은 맵도 캐시 읽기가 해석보다 느림 | 게임 안 `jsonbench <파일>`(Mono) | 캐시 끔, JSON 문자열·숫자 재사용(DefaultsGen 15). LoadLevel Arche 7.4→2.1초, DD 6.0→2.7초 |
| 일시정지 메뉴(PauseMenu.GenerateButtons)가 곡 이름을 얻으려고 맵 열기 직전 같은 맵 파일을 통째로 다시 읽고 해석(Arche 1.4초) | 맵 열기 1000Hz 표본(`profsamp`, `profincl.py`) | 이름 조회가 해석한 결과를 바로 뒤 LevelData.LoadLevel 에 넘김(글자열이 같을 때 한 번, `FastJson`). LoadLevel Arche →1.4초 |
| 곡 준비 미리 컴파일 1.87초 중 1.15초가 Harmony Patch.PatchMethod getter(GetPatchInfo 가 매번 새 Patch, getter 가 모든 어셈블리 FullName·모듈을 훑음) | 같은 표본 | 모듈 표(`HarmonyResolve`) → 0.41초. 남은 미리 컴파일은 메뉴 프레임에 2ms 씩(`JitWarm`, JitWarmBudgetMs) |
| GPU 장식: 압축한 판은 준비 약 5.5초 뒤 마지막 배열 검사(직접 60 > 48)에서 실패, 성공하는 판(Arche) 준비 9.3초 | `PREP_STAGES`(자동 시험) | 배열 검사를 비싼 준비 전에(LoadBEarlyGpuCheck, 기존 판정과 수치 같음), 단일 항목 재질 서명 생략 등(GpuDecoFastPrepare, PREP_DIGEST 같음) 9.3→8.2초 |
| 장식 그림 풀기가 장식 만들기 때 시작 | LOADB_IMAGE | LevelData.Decode 때부터 작업 스레드로(LoadBEarlyImages, 그림 바이트 해시 같음) |
| 효과 붙이기(AddComponent)가 그 오브젝트의 기존 컴포넌트 수에 비례(1000개째 27us → 8000개째 470us), 한 타일에 효과가 몰린 맵은 O(n²)(DD 20만 개 6.8초, Lost 4.5만 개 3.9초) | 게임 안 `addbench`, `fxcount` | 효과가 128개 넘게 몰린 타일의 새 타일·장식 이동/타일 색 효과를 자식 오브젝트에 50개씩(`FfxSplit`, 게임 효과 찾기는 FfxReuse 가 바꾼 호출로 같은 순서). 효과 비교 36만 개 다름 0. Lost 열기 17.6→14.0초, DD 25.1→21.0초, 곡 중 같음 |
| 장식 묶음 복제(InstantiateAsync) 대기 | Arche 묶음 대기 2.7초 | 2048개씩 나눠 다음 묶음 미리 요청(`DecoLoadPipeline`). 10맵 장식 상태 해시 같음(`decoload dump/compare`). Arche 장식 8.2→7.4초 |
| 새로 켠 게임에서 맵을 처음 열 때마다 GPU 장식 준비를 끝까지 하고 거절(G2) | Arche 2.39초, DD 1.32초, HELLO 0.74초 | 거절을 맵 파일 크기·수정 시각·모드 빌드와 함께 `gpudeco-skip.txt` 에 기억(`GpuDecoPlayer`). 두 번째 실행 준비 40ms |
| 이벤트 사전 키(propertiesInfo, JSON 문자열)가 게임 코드 글자 상수와 다른 객체라 조회마다 글자 비교 | DD 열기 표본 Decode 맨 안쪽 1위 SpanHelpers.SequenceEqual | 맵 읽기 시작에 키를 같은 사전 안에서 string.Intern(`KeyIntern`). DD 효과 붙이기 4.16→3.63초 |
| 장식 이동 효과 Decode(사전 조회 약 50번) 12만 개 | DD 효과 붙이기 표본의 68% | 맵 읽기 뒤 작업 스레드가 미리 계산, 사전 _version 이 같을 때만 씀(`MoveDecoPreDecode`). 6맵 효과 비교 다름 0. DD 3.67→3.02초, Arche 2.68→2.28초 |
| 에디터 타일 선택마다 되돌리기 상태 저장이 맵 전체(이벤트 17만 개)를 복사하고 LevelState 가 바로 버림(dataHasChanged=false) | DD 선택 650~1200ms, 표본 77% LevelData.Copy | 그 경우만 복사 대신 null(`UndoCopySkip`). 135~158ms |
| 에디터에서 다른 맵을 열면 GC 수동 상태가 남아 열기 내내 GC 없음(힙 0.4→3.8GB) → 곡 중 한계에 닿아 GC 405ms | GcControl.Resume 이 편집 GC 막기 표시만 지우고 곡 멈춤이 아니면 돌아감(3.0 줄에만, 2.8.2 없음) | 표시를 지울 때 EndEditHold 로 GC 도 되돌림 + 맵 읽기 전 주인 없는 수동 상태 켬. 곡 중 134ms→9ms |
| 사용자 BC7 캐시가 HDD(E:)라 첫 열기에서 흩어진 캐시 파일 읽기 35MB/s(SSD 250~300MB/s), Windflower 16.8초 대기 | FILE_FLAG_NO_BUFFERING 읽기 | 캐시를 D:(게임 SSD)로 옮김(설치 Settings.xml). OS 캐시가 두 번째부터 가린다 |
| 압축 캐시가 없는 큰 맵의 첫 열기가 그림을 압축 없이 모두 올림(뒤에서 압축으로 미룸) | PLUM MEGAMIX(원본 27GB): 커밋 24~28GB 증가, 빈 캐시 8판 중 4판이 시험 메모리 감시에 걸림, 끝까지 간 판은 남은 커밋 4GB·열기 78초 | 남은 실제 메모리·커밋으로 어림해 모자라면 미루지 않고 이번 열기에서 모두 압축(`ImagePrefetch.Tight`, 시험 `fitmem <실제MB> <커밋MB>`). 빈 캐시 각 1판: 모자란 만큼만 압축 = 열기 32초·남은 커밋 8GB, 모두 압축 = 36초·13GB 에 캐시도 다 만들어짐. 빈 캐시 첫 판은 그래도 끊김 2번(VRAM 이 가득 참), 캐시가 차면 0. DD 는 넉넉해 예전 그대로. 시험할 때 BC7 을 둘 다 끄면 캐시 상한이 3GB 로 내려가 캐시가 지워진다 |
| 첫 열기를 빨리 하려고 압축을 뒤로 미루면 첫 판에 VRAM 이 넘쳐 끊김(Windflower 168.8·289.0초, DD 5~8초) | 빈 캐시, 곡 끝까지 각 2판: 긴 프레임 Windflower 6·5개, DD 50·53개 | 3072 로 줄인 원본 합이 비어 있는 VRAM 을 넘으면 미루지 않고 열면서 압축(`ImagePrefetch.Tight`, 시험 `fitmem 999999 999999` = 예전처럼 미룸) → Windflower 0·0개, DD 11·15개. 열기 11.8→18.0초, 19.2→21.7초. HELLO 는 11→20초에 끊김 차이 없음(미룬 쪽은 이 PC 기록 때문에 2048 로 줄인 판). 다 들어가는 맵(Lost Requiem)은 예전처럼 미룸 |
| 맵 파일 해석이 일시정지 메뉴 이름 조회(PauseMenu.Awake) 안에서 메인 스레드로 1.1~1.4초, 이어서 이벤트 만들기를 메인이 1.1~1.3초 기다림 | 12-15 Arche·DD 열기 1000Hz 표본 | 경로를 아는 순간(LoadCustomLevel·EnterLevel·편집기 OpenLevelCo) 작업 스레드가 읽기·4갈래 해석·이벤트까지(`LevelPrefetch` 확장, Codex P). Quartz 3.0.7 의 LevelData.Decode 패치(저장 단추 새로 고침만)는 허용 목록. 8맵 LevelData 해시 같음·이벤트 대조 다름 0. Arche 18.1→17.4, DD 18.4→16.5초 |
| ImageOffload.Prepared 가 열기·다시 하기마다 Resources.FindObjectsOfTypeAll 7번(Arche 약 0.4초) 등 모드 자체 열기 비용 | 12-15 표본 | 검색 3번으로 줄이고 배경 카메라·타일 집계가 같은 렌더러 배열 공유(Codex R, `LoadR*`). 게임 안 옛/새 대조 diffs=0(렌더러 15.8만 개 순서까지). PrepVfx Arche 578→370ms(다시 하기마다 −0.2초), 열기 DD −0.75초 |
| Quartz 3.0.8-alpha-3 자동 업데이트가 scrDecoration.Setup 에 자기 변환 캐시 무효화 후처리를 걸어 ExitFix 가 "다른 모드"로 보고 가벼운 장식 재설정을 모두 끔(편집기 재생·나가기·다시 하기마다 Arche 1.2초) | 12-15 로그 `[나가기] 다른 모드가 장식 설정을 고쳐서` | 그 후처리만 허용하고 가볍게 한 장식마다 Quartz `IdleDecoTransformPatches.Invalidate` 를 직접 부름. 개발자용 비교 다름 0. 편집기 두 번째 재생부터 Arche 3.05→2.05초 |
| 맵 읽기 이벤트 만들기의 값 상자·사전 늘리기 할당, JSON 해석의 사전·목록 늘리기 | 12-15 | 이미 같은 형식인 상자 재사용·속성 수로 미리 잡은 사전(`DecodeFix.AllocLite`), 다 모은 뒤 정확한 크기(`FastJsonParser.ExactSize`). LevelData 해시 같음. DD 열기 16.85→15.75초, Arche 16.6→16.2초 |
| 편집기 들어가기: SetupHelpMenu 가 도움말 탭마다 Canvas.ForceUpdateCanvases(TMP 글리프·커닝 갱신 반복) | 12-15 표본 1.9초 | 마지막 탭에서 한 번만(`EditorHelpMenuFast`). 14.6→12.95초. **도움말 글자 폭 0.1~0.9px 다름**(글리프 추가 순서), 숨겨진 도움말 창만 |
| DD 391.8초 31ms(곡 전체를 돌 때마다). 45dB 화질 미달 그림이 원본으로 남아 맵 연 뒤 VRAM 7,003/7,949MB. 다음 열기에는 1단계(40dB)로 내려 없어지지만 **첫 판에는 끊겼다** | `VramCaps` 1단계를 준 판 2/2 없음 | 첫 열기에서 압축하는 도중에 미달 비율(표본 오차 하나를 뺀 값)로 전체를 어림해 비어 있는 VRAM 의 95% 를 넘으면 그때부터 1단계(`ImagePrefetch.NoteFitLocked`). 빈 캐시 첫 열기: DD 6,451MB, 곡 전체 2판 곡 중 25ms 넘음 0. HELLO·Windflower 는 그대로(4,525·3,306MB). 표본 오차를 빼지 않으면 HELLO 가 잘못 바뀌었다. 자동 시험은 판마다 설정을 되돌려 `VramCaps` 기억이 사라지므로 두 번째 열기 시험에는 직접 넣는다 |
| 에디터에서 한 번 나갔다 온 뒤 재생할 때 장식 클릭용 충돌 상자 끄기(Arche 28,835개 242ms, 맵 연 뒤 첫 재생은 29ms). 순서 탓이 아니다(뒤·앞·시차 먼저·보이는 것 먼저 모두 실패): Box2D `UnBufferMove` 가 상자를 뺄 때마다 "지난 물리 계산 뒤 움직인 것" 목록을 끝까지 훑고, 편집 화면은 일시정지라 2만 8천 개가 쌓여 있다 | 네이티브 스택 + 기계어(0x1096765 반복문) | 끄는 동안만 목록 길이를 0 으로 두고 끝나면 살아 있는 항목만 되돌림(`PhysMoves`, 엔진 바이트가 같을 때만). ABBA: 242→30ms, Arche 재생 준비 1,375→1,163ms, Lost 12.4→4.2ms. 끝난 뒤 목록 내용·상자 수 같음(4맵) |
| 나눠 붙인 효과를 되돌려 쓸 때 담아 둔 자식 물체를 다시 켬(`SetActive(true)`): 컴포넌트마다 엔진 등록이 다시 돈다 | DD 12만 5,578개, 재생 준비마다 145ms + 끄기 23ms | 켜지 않는다(`FfxReuse.StayOff`): 남겨 두는 종류는 유니티 메시지·코루틴이 없고 게임의 효과 찾기는 모드 목록으로 답한다. ABBA: DD 재생 준비 1,312→1,182ms, 나가기 496→480ms, Arche 1,165→1,142ms. 장식·타일 상태 차이는 끔끼리의 잡음과 같음(4맵) |
| 모드 자신의 "장식 데이터가 안 바뀌었나" 지문(`LoadFix.Fingerprint`)이 재생·나가기마다 모든 장식 이벤트 값을 다시 잼 | Arche 100~113ms 씩, DD 23ms | 값 사전이 같은 객체이고 `Dictionary._version` 이 그대로면 지난 지문(`FpCache`, 목록 같은 값이 든 이벤트는 제외, 시작 때 횟수가 정말 오르는지 점검). 2.6ms·0.7ms, 다시 잰 값과 다름 0. ABBA: Arche 재생 준비 1,139→1,044ms, 나가기 829→721ms |
| 가볍게 다시 설정(`LightOne`)이 장식마다 경로 합치기·`GetOrAddSprite`·타일링 알림·텍스처 반복 끔을 되풀이 | Arche 2만 8,828개, 한 번에 약 85ms | 한 번 도는 동안 이미지마다 한 번, 같은 태그가 이어지면 목록도 다시 안 찾음(`ImageOnce`). ABBA: Arche 재생 준비 1,060→973ms, 나가기 736→643ms, DD -20/-18ms, Windflower 장식 단계 74→58·97→81ms. 상태 대조: 이미지 장식 다름 0(Arche·DD). 타일 장식의 `scrFloor.enabled` 는 원래 Setup 이 껐다 켜며 `OnBecameInvisible` 로 잠깐 꺼지는 것이라 대조에 나오지만(보이는 타일만), 다음 프레임에 같아진다 |
| 타일 등장·사라짐 효과(`ffxFloorAppearPlus`/`DisappearPlus`)는 `ffxChangeTrack.PrepFloor` 가 직접 붙여 되돌려 쓰기에서 빠져 있었음 | Lost·HELLO 재생마다 새로 1만 9천~2만 2천 개(AddComponent 60~80ms), 나가기마다 지움 36ms | 타일마다 하나씩만 남겨 다시 씀(`FfxTrack.cs`, 쌓일 수 없음). ABBA: Lost 재생 준비 914→870ms·나가기 607→583ms, HELLO 829→794·538→513ms. 게임이 보는 효과 목록·순서·값(`ffxorder`, 4맵 최대 42만 개) 다름 0 |
| 재생 준비·나가기에서 타일마다 포털 파티클을 찾으러 자식을 세 번 훑음(`scrFloor.UpdateIconSprite`·`Reset`), 색 글자 풀기(`RDUtils.TryHexToColor`), 고급 필터 준비의 문화권 비교·`GetFields` | Lost 재생+나가기에 약 110ms | `TilePrep.cs`: 한 번 찾아 없던 타일은 `SpawnPortalParticles` 가 불릴 때까지 건너뜀, 16진수 글자만 있으면 바로 계산. ABBA: Lost 872→809ms·583→536ms, HELLO 795→729·518→470ms, DD 1,128→1,086·439→419ms. 색 글자 20만 개·속성 이름 1만 2천 개·타일 효과 목록 다름 0 |
| 다시 재생할 때 바뀌지 않은 효과까지 필드를 지우고 생성자·Awake·Decode 를 다시 함 | DD 효과 20만 개, 재생 준비마다 약 0.2초 | `FfxKeep.cs`: 장식 이동·타일 색·타일 이동은 재생돼도 풀어 둔 값이 그대로라, 이벤트 물체·값 사전의 바뀐 횟수·타일 번호·박자 길이·장면 조건이 모두 같으면 건너뜀(하나라도 다르면 원래대로, 다른 모드가 그 함수를 고치면 안 씀). ABBA 재생 준비: DD 1,112→921ms, Arche 955→860, Lost 800→770, HELLO 733→705. 이벤트를 바꾼 직후 재생을 원래 방식과 전부 비교: Lost·HELLO·Arche 다름 0(**검증 판 다음에는 효과가 새것이라 남긴 수가 0 이 된다. 비교할 판에만 Verify 를 켜고 kept 수를 함께 본다**) |
| 새 글자를 더할 때 TextMeshPro 가 글자마다 합자·자간 표를 찾는데, 엔진은 마지막에 본 글꼴 하나의 표만 들고 있어 글꼴이 바뀔 때마다 다시 풀고 버린다 | 본고딕 풀기 최대 45ms, 버리기 약 39ms. 편집기 들어가기·맵 처음 열기에 합계 약 1.2~1.6초 | `FontFeat.cs`: 글꼴마다 전체를 한 번만 받아 앞 글자별로 찾아 TMP 의 더하기 함수에 넘김. kern 표가 있는 글꼴에서 GPOS 결과가 없을 때만 원래 코드(엔진이 그때만 kern 표를 봄). 큰 표를 읽은 뒤에는 작은 글꼴을 물어 그 자리에서 버림(안 하면 곡 시작 프레임 41→85ms). 대조(`fonttest`) 152,747번 다름 0. ABBA 2판씩: 편집기 첫 프레임 2.46→1.50초, HELLO 열기 프레임 6.86→6.42초, 긴 프레임 합 HELLO 13.4→11.9초·Arche 19.4→18.2초, FPS 같음 |
| 그림을 텍스처에 넣을 때 `Texture2D.Reinitialize` 가 새 메모리를 0xCD 로 모두 채운 뒤 곧바로 덮어씀, 복사와 메모리 풀기도 메인 스레드 하나로 | 채우기 HELLO 1.1초·Arche 0.9초, 복사 0.6~1.3초, 풀기 0.2~0.5초 | `TexPut.cs`: 우리가 전부 쓰는 호출 동안만 엔진의 채우기 인자(0x48A6F9, 1바이트)를 0 으로, 크기가 정확히 같으면 여러 스레드로 복사, 큰 메모리는 다른 스레드에서 풀기. 엔진 빌드·주변 바이트가 다르면 원래대로. 바로 옆 [rsp+50h] 는 '메모리 잡기' 인자라 바꾸면 데이터가 0바이트가 된다. 대조 3,408장 9.1GB 다름 0. ABBA 2판씩 열기 프레임: HELLO 6.45→5.78초, Arche 12.2→11.7초, DD 8.3→8.0초(판마다 흔들림 큼) |
| 맵을 열 때 오브젝트를 하나씩 복제. 타일 모양 장식 프리팹은 오브젝트 85개(파티클 시스템 30개, 안 쓰는 행성 3벌)라 하나에 1.3ms, 타일은 하나씩 만든 뒤 `Floors` 밑으로 옮김 | Lost(타일 장식 1,622개) 복제 2.3초, 타일 복제·옮기기 HELLO 1.1초 | `DecoTrim.cs`: 타일 장식은 행성·말풍선 속을 비운 견본에서 복제하고, 편집기에서 종류를 바꾸거나 모드를 끌 때 채움. `DecoBatch` 는 물체·글자·파티클도 이어진 구간을 한 번에. `FloorBatch.cs`: 타일 위치를 게임과 같은 식으로 미리 구해 부모까지 주고 한 번에(위치 비트가 다르면 원래 길). 나무 전체 대조(`decotree`/`floortree`): 장식 Lost 25,186줄·wind 55,399줄, 타일 HELLO·Lost 다름 0(무작위인 첫 타일 색만). 열기 명령(2판씩): Lost 12.08→9.05초, wind 9.53→8.86초(장식만), HELLO 10.67→10.04초(타일만) |
| 묶음 복제를 기다리는 시간의 절반은 메인 스레드가 작업 스레드를 자면서 기다림, 그림 일찍 풀기는 128MB 에서 멈추고 '화질 미달(원본 사용)' 그림은 아예 안 풂 | Arche 복제 대기 1.96초, HELLO 그림 기다림 0.56초 | 타일 묶음 1024개씩 7묶음 앞까지 미리 요청(`FloorBatch.Ahead`), 장식 미리 요청을 편집기에서도(`DecoBatch.EditorPipeline`; 6·12묶음으로 깊게 하면 오히려 느림), 일찍 풀기 총량 768MB(메모리 16GB 미만이면 384/128)와 미달 그림 원본 미리 풀기(`ImagePrefetch.EarlyRejected`). 여는 프레임 2판씩: HELLO 5.14→4.94→4.79초, Arche 11.50→10.95초, DD 차이 없음. 타일·장식 나무 다름 0, 올린 그림 해시 HELLO 717장·DD 2,735장 같음 |
| 한 오브젝트에 컴포넌트가 많을수록 `AddComponent` 하나가 비싸짐(16개 3.3us, 64개 4.5us, 256개 10us). 첫 재생에 효과 DD 20만 8천 개·Arche 11만 개 | 첫 재생 준비의 약 40% | `FfxSplit` 기준 128/50 → 32/32. 2판씩 DD 준비 2.21→2.02초·나가기 495→453ms, Arche 1.69→1.54초·688→628ms(16/16 은 거의 같음). 원래 방식과 효과 39만 개 순서·필드 다름 0. 효과 오브젝트를 통째로 복제하는 것은 하나 4.2~4.7us 로 더 느려 버림 |
| 큰 맵 JSON 해석이 여러 스레드인데도 거의 안 빨라짐: Mono(Boehm)에서 작은 할당·참조 쓰기가 스레드끼리 잠금을 다툼(할당 100만 1스레드 38ms / 5스레드 195ms). 배열 경계 찾기(IndexOfAny)도 먼저 한 스레드로 4800만 글자 | DD 해석 750ms(1스레드 1.3초), 맵 열기 JSON 대기 660ms | `FastJsonTape.cs`: 작업 스레드는 할당 없이 int 테이프에 토큰만(글자열 해시·숫자 값), 경계 찾기도 다른 스레드에서 찾는 대로 넘기고, 한 스레드가 순서대로 사전·목록을 지음. `FastFloat`: 캐시에 없는 숫자를 게임 mscorlib 의 옛 NumberToDouble 과 같은 계산으로(표는 그 mscorlib 에서 읽음). 객체 모으기를 배열 두 개로. 해석 DD 750→442ms, Arche 658→351ms, 실제 맵 열기 JSON 대기 DD 660→290ms·Arche 556→222ms. 검증: 14맵 숫자 470만+무작위 300만 비트 다름 0, 14맵 결과 나무 같음, 일부러 이상한 JSON 24개(쉼표 겹침·끝 쉼표·망가진 \u·지수) 같음. 이벤트 만들기 스레드를 줄이면 더 느림(DD 640→1,020ms) |
| 편집기에서 맵을 열면 장식마다 클릭용 editorCollider(BoxCollider2D 트리거)가 켜지고, 바로 다음 FixedUpdate 에서 Box2D 넓은 단계가 겹친 쌍을 모두 모아 정렬(접촉은 0개, 같은 정적 몸) | Arche(2만 8,828개) 열기 프레임 끝 3.2초 관리 코드 없음 → 엔진 기호: `PhysicsManager2D::FixedUpdate > b2BroadPhase::UpdatePairs > std::sort`. `simulationLayers` 로 층을 빼도 그대로 | 편집 상태(재생 아님)에서만 `Physics2D.simulationMode=Script`, Play 직전·편집기 떠날 때 되돌림, autoSyncTransforms 꺼져 있거나 이미 Script 면 손대지 않음(`EditPhysRest`). 게임은 Rigidbody2D·OnTrigger/OnCollision 이 없음. Arche 열기 프레임 10.44→8.05초(2쌍), HELLO 4.6→4.45초. 검증: 장식 위치 3,204곳 편집기 질의(RaycastAll) 맞은 장식 70만 개 해시 같음, PhysicsPause 켬/끔 둘 다 재생 중 모드 원래대로, 모드 껐다 켜기 복구 |
| 게임 화면(목록에서 연 맵)의 첫 다시 하기가 장식 전체 다시 설정(게임 화면은 재생 시작에 다시 설정이 없어 비교할 값이 없었다) | Arche 첫 다시 하기 1,263ms(두 번째부터 270ms) | 맵을 연 직후 값으로 가볍게(`LoadAAPlay.GameRetry`, 에디터 첫 Play 와 같은 방법). 값은 `FinishUpdateDecorations` 끝에서 찍는다: 게임 화면 열기는 UpdateDecorationObjects → ApplyEventsToFloors(타일 옮김) → FinishUpdateDecorations(startPos 다시 계산) 순서라 앞에서 찍으면 startPos 가 달라 232/28,835개만 가볍게 됐다. 첫 다시 하기 Arche 1,263→457ms, DD 381→176, HELLO 211→140, Lost 260→228(2쌍). 검증: 개발자용 exit-verify 같은 프레임 원래 방식과 Arche 28,828·DD 6,265·HELLO 2,434개 다름 0. 트윈을 객체 대신 살아 있는지·종류로 비교(`StateDump.TweenHashMode`)하면 Lost/Windflower 첫 다시 하기도 다름 0. 두 번째 다시 하기(기존 `ExitFixObj`)의 타일 장식 `moveTweens`·`scrFloor.en` 다름(Lost 1,284/703)은 같은 프레임 비교에서만: 원래 Setup 의 ColorFloor 가 바로 끝나는 트윈을 새로 만들고 scrFloor 가 보일 때 스스로 켜진다. 3초 뒤 decotree(scrFloor 켜짐·색 포함 30,051줄)는 켬/끔 4쌍 모두 같음 |
| 편집기 첫 재생이 효과 컴포넌트를 전부 새로 붙임(두 번째부터는 FfxReuse 가 남겨 둔 것을 되돌려 씀) | Arche 11만 개·DD 20만 8천 개, AddComponent 하나 약 4us. 첫 재생 Arche 1.6초 / 두 번째 0.77초 | 맵을 연 뒤 편집 화면에서 프레임마다 3ms 씩 같은 종류를 붙여 '남겨 둔 것'으로 넣어 둠(`FfxReuse.Prepark`, `FfxPrepark.cs`). ApplyEvent 는 이벤트 종류마다 정해진 효과 하나를 붙이고, 되풀이(RepeatEvents) 태그는 같은 규칙으로 여러 번(지금 타일에서 켜면 다음 타일들에). 나눠 붙이는 타일은 꺼진 자식 물체에. 예측: Arche·DD 새로 붙임 1개(바닥 카메라), HELLO/Lost 는 다시 못 쓰는 종류(고급 필터)만. ABBA 2쌍 첫 재생 Arche 1,607→1,016ms, DD 2,204→1,153, Lost 1,353→1,104, 맵 바꾼 뒤 HELLO 1,028→939. 편집 화면 쉬는 프레임 Arche 170프레임 590ms·DD 250프레임 770ms. 검증: ffx-verify 같은 프레임 원래 방식과 Arche 110,047·DD 207,862·HELLO 30,746·Lost 45,605개 다름 0 |
| 첫 재생(에디터·게임 화면 첫 다시 하기)의 장식 값 확인(`LoadFix.DecorationFingerprint`)이 장식 값을 전부 훑음 | Arche 2만 8,835개 93ms | 장식마다 값 해시를 기억: 값 사전이 같은 객체이고 바뀐 횟수(`_version`)가 같고 값이 모두 바꿀 수 없는 것(문자열·값 형식)일 때만 지난 해시를 씀(`LoadFix.DecoFpCache`). 첫 재생 ABBA 2쌍 Arche 1,069→942ms, DD 1,161→1,132. 검증: 자동 시험 `decofp`(기억 켬/끔 두 값)가 매번 같고, `decoedit` 로 값을 바꾸면 지문이 바뀌고 그 장식 하나만 다시 계산(HELLO 는 참조 값이 있는 55개는 늘 다시 계산) |
| 미리 붙인 효과도 첫 재생에서 값을 다시 풂(`Decode`, FfxKeep 이 남기는 세 종류: 장식 이동·타일 색·타일 이동) | Arche 119ms, DD 230ms | 미리 붙일 때 값도 풂(`FfxReuse.PreparkDecode`): 재생과 같은 순서(Awake → floorID·floors·crotchet → Decode, sourceLevelEvent). 재생 때 TryKeep 이 같은 이벤트·타일·박자 길이면 다시 풀지 않음. 나눠 붙인 꺼진 물체는 그동안만 splitHosts 에 주인 타일을 넣는다(안 넣으면 Awake 가 floor 를 못 찾아 ffxMoveDecorationsPlus.floor 가 비었다: 검증에서 잡음). ABBA 2쌍 첫 재생 Arche 939→834ms(두 번째 770), DD 1,144→922(840), Lost 1,088→1,054. 남긴 값 Arche 106,290·DD 202,014개. 검증: ffx-verify Arche·DD·HELLO·Lost 다름 0, 개발자용 표본 대조(남긴 값이 다름) 0 |
| 첫 재생의 타일 재질 되돌리기(`FloorMatReset`)가 처음 보는 재질은 원래 복사(하나 약 8.7us) | Lost 140ms(두 번째 31ms) | 편집 화면 쉬는 프레임(프레임당 2ms)에 타일 재질의 목록 밖 속성을 원본과 비교(읽기만, 표본 검사와 같은 `Outside`)해 같으면 '복사한 것'으로 표시(`FloorMatReset.IdleSeed`). 재생 때 표본 검사는 그대로. ABBA 2쌍 첫 재생 HELLO 928→837ms, Lost 1,060→958. 검증: 자동 시험 `floormat verify`(빠른 길 재질을 원래 복사와 비교) 첫 재생 Lost 15,001·HELLO 14,721·Arche 4,139개 다름 0 |
| 첫 재생의 타일 메시 미리 만들기(`MeshWarm`) | HELLO 98ms·Lost 110ms(두 번째는 지문이 같아 건너뜀) | 미리 붙여 값을 푼 타일 색 효과(FfxPrepark)로 편집 화면 쉬는 프레임(2ms)에 같은 계산을 하고 그 효과 구성의 지문을 남김(`MeshWarm.Idle`). 메시 캐시는 키로만 정해지는 내용이라 미리 만든 것이 틀릴 수 없다. 편집 화면 결과가 재생 때와 같음: 타일·스타일 HELLO 38,024·Lost 29,654가지, 새 메시 1,003·1,389개, 캐시 2,154·2,632개. ABBA 2쌍 첫 재생 HELLO 821→726ms, Lost 946→861 |
| 첫 재생의 타일 등장·사라짐 효과(`ffxChangeTrack.PrepFloor` 가 타일마다 AddComponent) | HELLO·Lost 60~80ms | FfxPrepark 가 타일 효과 뒤에 같은 순서(등장, 사라짐)로 미리 붙여 FfxTrack 의 남겨 둔 것으로 둠(`FfxReuse.PreparkTrack`, 종류는 편집 화면이 넣어 둔 changeTrack 의 animationType/2). ABBA 2쌍 첫 재생 HELLO 723→658ms, Lost 854→798. 검증: `ffxorder`(게임이 보는 타일별 효과 목록·순서·값) 켬/끔 Lost 15,001·Arche 4,139·DD 5,318·HELLO 14,721줄 같음(HELLO 는 재생 4초 뒤에 찍으면 시작이 빨라진 만큼 '실행됨'이 앞선 타일 10개만 다름, 재생 직후 같음) |
| 첫 재생(열 때 기준)에서 타일 모양 오브젝트 장식은 모두 원래 `Setup`(`ExitFix.Light` 의 `!first`) | Lost 1,538개, 장식 다시 설정 145ms | 첫 재생에도 오브젝트 가벼운 길(`ExitFix.FirstObjects`). 열 때 찍는 순간 타일 장식의 렌더러 색은 아직 흰색이라(Lost 896·Windflower 476개) 편집 화면이 조용할 때 한 번, 다른 값이 모두 같은 장식만 보이는 색 기준을 다시 찍음(`OpenShownTick`). ABBA 2쌍 첫 재생 Lost 788→720ms, Windflower 330→295. 게임 화면 첫 다시 하기 장식 Lost 113→87ms. 검증: 3초 뒤 `decotree` 켬/끔 차이가 같은 설정끼리의 판마다 차이(파티클 위치) 밖에서 0줄(편집기·게임 화면, Lost 30,051·Windflower 56,982줄). 같은 프레임 exit-verify 의 `moveTweens`/`en` 차이는 기존 두 번째 재생 길과 같은 종류. 개발자용 검증 중 Lost 는 `LoadFix.VerifyOpen` 의 태그 목록 검사가 실패해 이 길을 안 탐 → `sfield LoadFix.DevVerifyOpen false` |
| 두 번째 재생부터 `MeshWarm` 이 매번 전체를 다시 훑음(새 메시 0개) | Lost 30ms, HELLO 35ms | 편집 화면으로 나가기의 효과 붙이기(색 효과 0개)가 마지막 구성 지문을 덮어서였다. 색 효과가 없는 판은 기록을 건드리지 않음 + 지문을 순서와 무관하게. ABBA 2쌍(old/new DLL) 두·세 번째 재생 Lost 689→660ms, HELLO 637→606 |
| 한 프레임에 효과 수십 개 몰림 | | 프레임당 예산으로 분산 (`EffectBudget`) |
| 켜져 있지만 화면을 안 바꾸는 필터(세기 0, 띠가 화면 밖 등)도 화면 전체를 읽고 쓴다 | 표본당 평균 Lost 1.9개, scam 2.2개, Windflower 1.4개. Lost 140초는 프레임당 8.7개 | 그리는 동안만 끄고 바로 되돌림(`FilterRest`). 유니티는 필터를 컴포넌트 차례로 부르고 `onPreCull` 에서 끈 것은 그 렌더에서 바로 빠진다. 꺼질 때 게임이 `SCMaterial` 을 지우므로 잠깐 숨긴다. 규칙은 `filterrest prove` 로 무작위 그림 바이트 대조(검은 띠 식을 √2 틀리게 읽은 것을 이 검사가 잡음). Lost +16.8%, 7777 +5.2%. 12-23 추가: 맵 12개를 12~20초마다 멈춰 '나간 그림 = 들어온 그림'인 필터를 자동으로 찾고(`filtersame`, 표본 218개) 하나씩 기계어로 증명해 12개 더함(거리 0 흐림, `Blur_Focus` 는 게임이 크기를 0.2 단위로 반올림해 0.1~0.3 이면 제자리 한 번 읽기, 유화 0, 깨진 유리 0 등). 우연히 검은 화면이라 같았던 것은 넣지 않음. 57개 규칙 570판·멈춘 화면 28곳 다름 0. 쉬기 전체 효과 Lost 150초 +30%, 222초 +9%, Arche 262초 +12%(끔 두 판 307·282) |
| `AAA_SuperComputer` 가 픽셀마다 같은 칸 난수를 다시 계산 | 7777 112초 GPU 3.65ms 중 0.71ms | 난수 610개를 프레임당 한 번 표로(`FilterLean`, `native/sfnative/superlean.hlsl`). **게임 셰이더를 바이트까지 같게 다시 쓰는 법: ps_4_0 + IEEE 엄격 + 원본의 `mad` 자리에 `mad()` + 상수는 바이트코드의 비트 그대로(역어셈블 글자는 반올림돼 있다).** 배운 재질을 들고 있지 않으면 유니티가 셰이더를 내렸다 올려 다른 객체가 된다. 7777 +16.5%, Windflower 314초 +13.6% |
| 검은 띠 필터(WideScreen 계열)가 가리는 자리까지 장면과 앞 필터들이 다 그려진다(68표본 중 띠 있음 다수, 화면의 15~42%) | Windflower 264초·HELLO 135초·7777 112초 | 띠부터 거꾸로 '이 필터가 출력 넓이를 내려면 입력의 어디까지 필요한가'를 규칙으로 구해 필터마다·장면에 가위(scissor)를 건다(`BarCut`, 네이티브 `barcut.cpp`, 기본 켬). 규칙 114개는 게임 안에서 무작위 그림 1,175판 바이트 대조 다름 0(모르는 필터는 전부 그림). 멈춘 장면 끔/켬/끔 28곳: 켬만의 차이 0. 값이 바뀐 필터만 다시 계산하고(프레임당 2~18us) 처음부터 계산한 답과 34,072프레임 대조 다름 0. ABBA 두 판: 7777 +8.9·9.0%, Windflower +3.7·11.0%, HELLO +4.3·5.3%, Lost·scam 0. 함정: WideScreen 거리식은 √2 배, FX_8bits 는 C# 에서 작은 그림을 거쳐 지역 필터가 아님 |
| 박자마다 60~80ms (28~40초 구간) | PerfView: 끊긴 60ms 동안 게임 전체 CPU 16ms, 메인 스레드는 `RenderOffscreenCameras` → `CullScene` → `ujob_wait_for`에서 잠듦. GPU도 대기. VRAM 7.0/8GB, 게임 공유메모리 599MB로 넘침 | **Steam 실행 옵션 `-force-d3d12 -force-gfx-jobs native` 제거** (D3D11). 그 구간 끊김 사라짐. 모드는 옵션이 있으면 경고만 띄운다 |
| 화면 흔들기(`ffxShakeScreenPlus` → `DOTween.Shake`)가 흔들림 위치를 시작할 때 전부 계산(길이 x 세기, 수만~31만 개) | DDONGSSADA 354~365초 효과마다 21~23ms | 난수만 같은 순서로 먼저 뽑고 위치는 쓸 때 계산 (`ShakeFast`, `sf_shake`). 진짜 DOTween 과 값 252,992개 다름 0. 같은 시각 3~4ms |
| 곡을 깨는 순간 `IsAllPurePerfect`(판정마다 Linq 로 배열 찾기)를 여러 번 | HELLO 2026 185초 10.5ms | 판정 종류마다 한 번만 묻고 목록을 훑음 (`ClearCheck`), 192가지 대조 다름 0 |
| 카메라가 한 프레임에 확 멀어져 타일 2천여 개가 켜지는 프레임에 색 나눠 칠하기까지 겹침 | HELLO 2026 140.3초 21ms | 나눠 칠하기를 화면 밖 타일 정리 뒤로 옮기고 많이 켠 프레임은 쉼(`TileCull.PaintAfter`). 타일 재질 값은 이름 대신 번호로 (`FloorIds`, 타일당 2.20→1.57us). 네 판: 21·21 → 13ms, 다른 한 판은 36ms(그래픽 쪽 멈춤) |
| (화면 오류, 2.8.2 에도 있는 코드) "프레임 속도 바꾸기" 효과(`scrCamera.UpdateCustomFrameRateScreen`)가 LateUpdate 에서 메인 카메라를 직접 그려, PostLateUpdate 의 화면 밖 타일 처리(`TileCull`)보다 앞선다. 카메라가 확 멀어진 프레임에는 새로 보일 타일이 꺼진 채 그려지고 그 그림이 다음 직접 그리기까지 남음 | 2026-12-20 검증(`tilecull-verify.txt`): HELLO 2026 172.0초 20~44개, Lost Requiem 73.2초 27~57개. 걸린 프레임은 모두 "그린 프레임 = 처리한 프레임 + 1" | 직접 그리기 바로 전에 나눠 칠하던 색을 다 칠하고 타일 처리를 먼저 한 번 함(`TileCull.BeforeManualRender`) |
| 곡 중간부터 재생할 때 `scrVfxPlus.ScrubToTime` 이 지나간 효과를 `effects.Remove` 로 하나씩 지움(효과 수의 제곱) | DD 391.8초부터(편집기): 시작 프레임 18.7·18.8초, 그중 지우기 11.8초 | 모아서 한 번에 지움(`ScrubFix`) → 7.3·7.6초, 지우기 8.5ms. 지운 효과 201,643개, 남은 10,581개를 원래 방식과 순서까지 대조 다름 0. 남은 7초는 지나간 효과를 실제로 실행하는 비용 |
| 같은 곳: 지나간 효과마다 `ffxPlusBase.ScrubToTime` 이 `eventTweens` 목록을 만듦(타일 색은 매번 모든 타일을 LINQ 로 훑고, 장식 이동은 같은 목록을 두 번 만듦) | DD 시작 프레임 7.2초 중 약 3.7초 | 같은 순서의 목록을 한 번만 직접 만듦(`ScrubLists.cs`, 타일 색은 범위 안 타일만). 시작 프레임(켬·끔 각 2번): DD 391초 7.25→3.5~3.8초, Lost 520초 2.99→1.1~1.3초, HELLO 160초 2.83→1.0~1.1초, Arche 250초 0.91→0.7~0.8초. 원래 목록과 대조 233,129번 다름 0(끊은 뒤에도 0) |
| 같은 곳: 이미 끝난 효과(끝 시각 <= 시작 지점)도 게임은 DOTween 을 만들었다가 바로 완료시킴 | DD 되감기 3.7초 중 장식 이동 1.9초 + 완료 0.6초 | 완전히 지나간 효과만 모드의 장식·타일 애니메이션 길로(`ScrubFix.PassedNow`). 진행 중인 효과는 원래 코드(Goto·pausedTweens 가 진짜 DOTween 이어야 함). 켬·끔 각 2번: DD 3.67·3.61→2.72·2.73초, HELLO 0.99→0.83, Arche 0.69→0.58, Lost 1.13·1.08→1.09·1.03. 그리기 직전 상태 대조 4개 맵: 보이는 장식·타일 다름 0(Lost 의 2개는 끈 판끼리도 다름), 안 그리는 장식은 낡은 위치 값만 다르고 다시 계산하면 같음 |
| 같은 곳: 지나간 타일 색 바꾸기가 타일마다 발광 애니메이션·대리자를 만들고(약 700바이트), 타일 이동은 애니메이션 목록을 효과마다 두 번 새로 만듦 | 쓰레기 Lost 520초 194MB, HELLO 160초 177MB (`allocwho`) | 발광은 끝값을 바로 쓰고 대리자 없이 정리(`RecolorLean`), 목록은 재사용(`ScrubLists.Floors`). 발광 대조 83만 건·목록 615만 항목 다름 0. 되감기 프레임 Lost 1,038→805, HELLO 796→704, DD 326→259ms, 나가기도 Lost 1,106→944, HELLO 867→725ms |
| 같은 곳: 화면 밖 타일 색 바꾸기가 타일마다 훅 세 번을 거침 + 완전히 지나간 효과도 이미 끝난 애니메이션까지 모아 끊음 | Lost 281ms + 114ms, HELLO 163 + 151ms | 반복문 첫머리에서 한 함수로(`RecolorFast`), 끝난 애니메이션은 목록에 안 넣음(`ScrubFix.SkipDone`). 되감기 프레임 Lost 827→632, HELLO 705→597, DD 391초 2,579→2,438ms. 목록 대조 53만 번·타일 전체 상태(`tilesig` + `sigdiff.py`) 다름 0(움직이는 색 제외) |
| 타일 초기화(`ResetFloor`)가 재생·나가기마다 모든 타일에 `CopyPropertiesFromMaterial`(하나 8.7us) | Lost 131ms 씩 두 번 | 게임이 쓰는 속성 20개만 원본 값으로 되돌림(`FloorMatReset`, 목록 밖 속성은 표본 검사, 다르면 원래 복사). 재생 준비 Lost 1,172→1,088, HELLO 980→885ms, 나가기 약 -100ms. 전체 속성 대조 15만 6천 개 다름 0 |
| 재생·나가기의 장식 다시 설정에서 타일 장식·블렌드·마스크 장식과 위치·크기·투명도만 바뀐 장식이 늘 원래 `Setup` 을 거침(타일 장식 하나 약 90us: 충돌체 켜기·점 넣기 두 번씩, 아이콘 세 번) | Lost 재생 173 + 나가기 267ms, DD 168 + 212, Windflower 212 + 184 | 같은 판단으로 가볍게(`ExitFix.Wide`·`Restore`, 타일 장식은 `ExitFixObj`), 같은 점 배열은 다시 안 넣고 충돌체는 끝에 한 번만 켬. → Lost 74 + 104, DD 70 + 146, Windflower 73 + 100, HELLO 나가기 113→52ms. 재생 준비 Lost·DD 약 -95ms, 나가기 Lost 842→668, HELLO 770→568ms. 전체 상태 대조: 새 방식을 꺼도 나는 차이(끝난 애니메이션 목록, 시차 배율이 바뀐 71개 위치) 말고 다름 0. 시차 배율이 바뀐 장식은 원래 `Setup`(위치를 옛 배율로 먼저 계산하는 순서가 결과에 남는다) |
| 옛 기능 맵(disableV15Features)의 타일링 갱신이 재질이 있는지만 보려고 `spriteRenderer.material` 을 읽어 더하기 블렌드 공유 재질을 장식마다 복제 | DD 1,634개 | 우리 공유 재질이면 복제하지 않고 답함(`FastBlend.PeekMaterial`). DD 59~87초 8바퀴 375~377 FPS 로 속도 차이는 없음(복제 방지·가벼운 다시 설정용) |
| `ImageOffload.Prepared` 가 편집기에서도(모든 이미지를 빼므로 쓸모없음) 재생마다 이벤트 계획·장면 전체 훑기 | 재생마다 DD 335ms, Lost 233ms. 기본 켬이라 모두가 냄 | 맡길 이미지가 하나도 없으면 건너뜀(`PlanSkip`). 재생 준비 DD 2.25→1.95초, Lost 1.79→1.59초 |
| 편집으로 나갈 때 미뤄 둔 타일 색(`RecolorDefer`)을 전부 적용한 뒤 게임이 모든 타일을 다시 칠함 | Lost 0.30초, DD 0.14초 | 타일을 다시 만들기(MakeLevel) 직전에 버림, 다시 안 만들면 예전처럼 적용(`TileCull.ExitHook`). 나가기 프레임(켬/끔 각 2번): Lost 1.47·1.50 / 1.73·1.74초, DD 1.37·1.43 / 1.48·1.48, HELLO 1.08·1.13 / 1.19·1.20, Arche 는 판마다 흔들려 차이 안 보임. 모든 타일의 색·재질·메시 값 대조 4개 맵: 다름은 선택된 타일(색이 계속 움직임) 1개뿐, 끈 판끼리도 같음 |
| `scrFloor.Reset` 이 타일마다 위 발광(topGlow)을 Destroy 하고 바로 같은 프리팹을 Instantiate (편집기 재생·나가기마다 타일 전부) | Lost(15,001개) 만드는 데만 매번 0.13~0.18초 | 게임이 바꾸는 값을 프리팹 값으로 되돌려 다시 씀(`GlowReuse`). 지금 보이는 것·프리팹과 모양이 다른 것은 원래대로. 켬/끔 각 2번: 재생 준비 HELLO 1.04·1.08/1.27·1.26초, Lost 1.29·1.32/1.54·1.51, DD 1.84·1.86/1.93·1.93, 나가기 HELLO 0.86·0.89/1.07·1.10, Lost 1.23·1.27/1.47·1.48, DD 1.28·1.31/1.36·1.37. 타일·발광·스크립트 상태 대조 4개 맵(재생 직후·나간 직후·2초 뒤): 끈 판끼리도 나는 차이뿐. **함정: 처음 두 번의 시험은 다시 쓴 것이 0개라 무효였다**(프리팹이 켜져 있다는 전제, 속성 블록이 없다는 전제가 틀림). 기능이 실제로 쓰인 횟수를 먼저 볼 것 |
| 나눠 붙인 효과(FfxSplit)를 편집으로 나갈 때 지우고 재생마다 다시 붙임. `ffxMoveFloorPlus` 는 Start 가 있어 되돌려 쓰기에서 빠져 있었음 | DD 재생마다 12만 5,578개, Lost 3만 6천 개 AddComponent | 다시 쓸 수 있는 종류만 모은 자식 물체를 꺼 두었다가 같은 타일·같은 종류·같은 순서로 되돌려 씀(`FfxSplit` KeepSplit). MoveTrack 의 Start 는 `targetScale`(NaN, 게임 어디서도 안 씀)일 때 아무 일도 안 해서 허용(확인한 게임 MVID 에서만). 원래 방식과 대조: DD 207,862 / Arche 110,047 / Lost 45,605 / HELLO 30,746개 모두 다름 0. 재생 준비 끔→켬(같은 판 2쌍): DD 1.85→1.47, Arche 1.53→1.43, Lost 1.30→1.19, HELLO 1.05→1.00초 |
| **(버림, 다시 하지 말 것)** GC 를 멈춘 동안 mono 쓰기 장벽 끄기(`GC_incremental` 0 → 다시 켤 때 모든 페이지를 바뀜으로 표시) | 곡 시작 Lost 1.04→0.95, HELLO 0.83→0.77초로 빨라짐 | **메모리가 깨진다.** 조금씩 치우기(점진적 GC)를 곡 중에 시작시킨 시험에서 켠 3판 모두 이상(살아 있는 트윈·배열이 비어 NullReference 8,880번 / 힙 3.3GB 에서 안 줄음 / NullReference 뒤 게임 멈춤), 끈 2판은 정상. 완전 정리 588번짜리 오래 돌리기는 통과했었다: 점진적 GC 경로를 안 돌았기 때문. GC 를 건드리는 것은 반드시 `GcControl.HardLimitMB` 를 힙 바로 아래로 낮춰 점진적 GC 를 돌려 본다 |
| 편집기에서 타일을 고르면 `InspectorTab.SetSelected` 가 이벤트 종류마다(37번) 맵의 모든 이벤트를 훑음 | DD 타일 선택 97ms | 한 번 훑어 종류별로 모음(`FloorEvents`, 목록이 바뀌면 다시) → 10ms. 대조 다름 0 |
| 편집으로 나갈 때 이미 켜진 물체 장식의 충돌 상자를 껐다 켬 | Lost 1,628개, 나가기 1.24초 | 이미 마지막 상태면 건너뜀(`LoadFix.SkipOnToggle`) → 1.10초. 겹친 장식을 클릭했을 때 잡히는 순서는 **원래도 나갈 때마다 바뀐다**: 1,628곳 모두 맨 위가 같은 깊이이고, 원래 방식 6번끼리 맨 위가 0~1,628곳 다름, 건너뛴 2번과 원래는 840~1,628곳 다름(`coltoggle shot`). 한 번 안에서 껐다 켜기를 되풀이해 비교하면 원래가 일정해 보일 수 있으니 실제 나가기로 비교한다 |
| 편집으로 나갈 때 2~3번에 한 번 모드가 일부러 하는 메모리 정리가 나가는 멈춤에 더해짐 | Lost 160, HELLO 140, Arche 310, DD 350ms | 편집 화면에서 3초 동안 키·마우스 입력이 없을 때 한 번에 치움(`GcControl.IdleClean`). 손을 떼기 전에 다시 재생하면 기준의 2.5배까지 쌓았다가 나갈 때 치움. RAM 12GB 미만은 원래대로. 쉬지 않고 연달아 재생해도 나가기 평균 DD 876→738, Arche 965→904, HELLO 871→805ms(같은 판 10번씩). 조금씩 치우기(`ExitSlices`)는 큰 힙에서 조각 하나가 40ms 넘어 버렸던 방식이니 되살리지 말 것 |
| 재생 준비 끝의 효과 정렬이 LINQ(`orderby startTime - startEffectOffset, floor.seqID`) | DD 21만 2,224개 79ms | 키를 한 번만 뽑아 두고 이미 맞는 구간을 합치는 안정 정렬(`FfxSort`) → 30ms (Arche 40→16, Lost 24→9ms). 원래 결과와 자리 비교 다름 0 |
| (버림) 재생 준비마다 새로 붙이는 타일 나타나기·사라지기 효과(`ffxChangeTrack.PrepFloor`) | 표본 64~83ms | 되돌려 쓰기를 만들어 모든 필드 다름 0 을 확인했지만 실제 시간은 Lost 1,162→1,146ms, HELLO 973→965ms 뿐이라 뺌. 되돌리는 비용(필드 기본값·생성자·Awake)이 붙이는 비용과 비슷하다 |
| 화면 밖에 꺼 둔 타일 수천 개가 한꺼번에 움직이기 시작하면 그 프레임에 모두 다시 켬(`TileCull.Pin`) | DD 202.8초 효과 11.9ms 중 켜기 7.7ms | 꺼 둔 채 표시만 하고, 그리기 전에 화면에 걸치는 것은 바로, 나머지는 프레임마다 0.7ms 씩 켬(`LazyPin`). 미룬 확인 비용은 효과 예산에서 미리 뺌(안 빼면 240.0초가 14~15→18ms 로 나빠졌음). 전체 곡 같은 실행 비교: DD 199.7초 19→13~14ms, 202.8초 23→16~20ms, 221.4초 15→11ms, 240.0초 14~15→13~14ms, Lost 528.4초 25→17ms. 평균 FPS 같음. 화면 안인데 꺼진 타일 0(HELLO·Lost·DD) |
| (이득 없음, 기본 끔) 이동 효과의 객체를 곡 준비 때 미리 만들기(`AnimPool`) | DD 장식 이동 효과 10ms 중 2~4ms 가 객체 할당 | 전체 곡 2판씩: FPS·큰 프레임 그대로, 준비 +14.5ms. 다시 켜지 말 것 |
| 처음 여는 맵의 이미지 처리(PNG 풀기·해상도 고르기·BC7 압축·캐시 쓰기·없는 캐시 파일 묻기·해시) | 빈 캐시로 DD 22.6초, PLUM 39.1초 | 결과 바이트는 그대로, 계산만 바꿈(`pngwave.h`, `psnrwave.h`, `sfbc7f.c`, `sfbc7m6.h`, `CacheWriter`, `PixelPool`, `PersistentBlobCache.Session`). DD 약 15초, PLUM 약 20초. 근거 `docs/png-rows-20261223.md` |
| 편집기에서 여는 맵 파일을 미리 읽는 중인데 메인 스레드가 또 읽고 글자 전체를 비교(`ReadLevelText`) | DD 0.17초 + 비교 0.18초, 힙 +300MB | 읽는 중이면 그 결과를 기다림. 읽기는 한 번에(`ReadWhole`, 네이티브 UTF-8, 잘못된 바이트가 있으면 원래 길), 기다릴 때 헛돌지 않음. 맵 파일 464개 글자 다름 0. ABBA: 맵 파일 단계 DD 1,486→1,353ms, Arche 1,424→1,309ms, 열기 중 힙 DD 1,400→1,097MB |
| 켜고 처음 여는 맵: 이미지 캐시 파일을 하나씩 열고, 이미지 크기를 알려고 원본 PNG 머리까지 매번 엶 | 파일 캐시를 비운 상태(`evict`)에서 한 판씩: PLUM 5.7초, DD 8.5초, HELLO 4.7초 | 이미지 크기를 `dims.idx` 에 기억(`DimsIndex`), 지난번에 읽은 파일 목록(`w*.lst`)을 여는 요청 때 다른 스레드가 미리 읽음(`WarmFiles`, HDD 는 1개·빈 메모리 3GB 남김), 압축 풀기를 네이티브 메모리에서(`sf_cache_read`), 텍스처 만들기 스레드 3개. PLUM 3.8초, DD 6.9초, HELLO 4.0초, Windflower 3.5→2.9초, Arche 11.7→11.4초, Exit 3.6→3.4초. 검증: 크기 6,531장, 풀린 내용 4,299개, 게임 안 텍스처 픽셀 6,000장 다름 0 |
| 곡 시작 때 GPU 장식 준비가 한 스레드에서 같은 것을 장식마다 다시 물음(재질 이름·키워드, 스프라이트 배열, 태그별 대상), 통과한 검사의 오류 문장도 구간마다 만듦, 끝에 메모리 정리 두 번 | Arche 준비 4,173ms(정리 654 포함), Exit 892ms, 7777 317ms | 표를 여러 코어로, 재질·스프라이트·태그마다 한 번만, 투명 여백은 먼저 GPU 에 보내고 나중에 읽음, 메모리가 넉넉하면 정리하지 않고 기준만 새로 잡음(`GcControl.CleanAfterPrepare`, 안 잡으면 첫 다시 하기에 337ms). Arche 2,278ms, Exit 485ms, 7777 약 240ms. 검증: 표 12개 맵 다름 0, `prepdigest`(준비 결과·GPU 버퍼 지문 최대 117개)로 고치기 전 DLL 과 12개 맵 비교. 매 프레임 도는 점검 순번 말고 다름 0(Lost 의 장벽 1개는 비교용 폴더에 `stutterfix_floorinst` 묶음이 없어 타일 묶기가 꺼져 있던 탓) |

## 측정에서 배운 것 (반복하지 말 것)

- **`Require(조건, "문장" + 값)` 은 조건이 맞아도 문장을 만든다.** 구간 99만 개를 도는 반복문에서 여러 코어로 나눠도 151→179ms 로 그대로였고(할당 잠금), 실패했을 때만 만들게 하자 23ms 가 됐다. 많이 도는 곳의 검사는 `if(!조건)Require(false, ...)` 로.
- **준비 코드를 고치면 `prepdigest` 로 고치기 전 DLL 과 비교한다**(자동 시험 명령, `PrepDigest.cs`). HELLO 가 43개 달랐던 것은 앞 맵들 때문에 이미지 한도가 2048 로 바뀐 탓이었다: 다르면 이미지 한도와 같은 DLL 두 번부터 확인한다. 새 작업 폴더로 빌드한 DLL 과 비교할 때는 저장소에 없는 `tools/gpudeco-lab/evidence/drawcollapse5/bundle/stutterfix_floorinst` 를 먼저 복사한다(없으면 오류 없이 기능이 빠진다. `pack.sh` 는 이제 멈춘다).
- **DOTween 흔들기·색 나눠 칠하기에서 배운 것 (2026-12-20)**: 나눠 칠하기를 프레임 뒤쪽으로 옮길 때 그 프레임에 막 생긴 조각까지 칠하면 시작 프레임이 무거워진다(161.1초 13→18ms). 새로 생긴 조각은 다음 프레임부터. 밀린 색을 카메라에서 가까운 타일부터 칠하기는 효과가 작아(1,229→1,166개) 뺐다. 성능 카운터를 50ms 마다 읽어도(약 15,600번) 멈춤이 늘지 않아, 판마다 자리가 다른 25~35ms 멈춤의 원인에서 뺐다.

- **작업 스레드의 대량 관리 힙 할당은 공짜가 아니다 (12-15)**: 해석 조각마다 이벤트를 미리 만들게 하자 메인의 이벤트 대기는 0 이 됐지만 맵 열기가 1.3~2초 느려졌다(작업 4개가 할당하는 동안 같은 시각 장면 불러오기 중인 메인이 Mono 할당 잠금에 막힘). 메인 일을 작업 스레드로 옮길 때는 할당량을 따진다. 맵 열기 내내 GC 막기(LoadHold)는 끝의 한 번 정리가 0.43초라 이득 0.
- **곡 내내 안 보이는 장식은 거의 없다 (12-15 decoever)**: 한 번이라도 그려지는 장식 Arche 99.8%·DD 97%·Lost 97%·Wind 93%·HELLO 92%·PLUM 78%(안 보이는 것 대부분 마스크). "필요할 때 만들기/안 보이는 장식 안 만들기"로는 장식 만들기를 못 줄인다.
- **Quartz 자동 업데이트를 확인한다 (12-15)**: 01:56 에 3.0.8-alpha-3 으로 바뀐 뒤 GPU 장식 준비가 "다른 모드와 겹침"으로 막히고 일부 맵 전곡 FPS 가 어제보다 낮았다(우리 빌드끼리 ABBA 는 같음). FPS 비교는 같은 Quartz 버전끼리. `Mods/Quartz/Runtime/state.json`.
- **유니티 바깥 텍스처 (12-15, Codex T)**: CreateExternalTexture 는 isReadable=True 로 보고되어 원래 텍스처와 다르다. 읽기 불가 빈 텍스처(createUninitialized, linear=원래 isDataSRGB 의 반대) + UpdateExternalTexture 는 네 형식 모두 같음(GPU 대조·장식 해시). verify 판은 기준 텍스처를 따로 만들어 장식 해시가 달라지니 해시 비교에 쓰지 않는다.

- **장식 상태 해시로 같은 맵을 한 게임에서 다시 열어 비교할 때(12-14)**: 같은 방식끼리도 다르다. 이미지 자동 해상도가 두 번째 열기에서 바뀌고(3840→3072, `ImageMaxSide 2048`·`ImageFitResolution false` 로 고정), 파티클 렌더러 경계는 시뮬레이션 시간에 따라 다르며(비교에서 뺌), DD 공용 `DefaultNullDecoration` 텍스처 반복 방식이 첫 열기 뒤 Clamp→Repeat 로 바뀐다(게임 쪽). 두 번째와 세 번째 열기끼리 비교. 원본 행: 모드 폴더 `decoload-raw.txt`.
- **기각(12-14)**: 맵 연 직후 기록으로 첫 다시 하기의 장식 다시 설정 가볍게(`FirstResetLight`, claude/load-f) — 생성 직후~첫 다시 하기 사이에 대부분 값이 바뀌어 Arche 230/28835개만 가볍게(1351→1258ms). 텍스처를 0 채우기 없이 만들기(`createUninitialized`) — 해시 같고 시간 차이 없음. `scrController.disableV15Features` 는 늘 true(게임이 안 바꿈)라 이 값으로 막는 조건은 늘 막는다.
- **Quartz 3.0.7 패치(12-14)**: ApplyEventsToFloors 뒤(visualtweaks, 타일 위 BPM 글자), UpdateDecorationObjects 앞(optimizer, DecorationPreloader.Claim). 둘 다 장식 상태 무관. "다른 모드 패치가 있으면 원래대로" 조건은 사용자 환경에서 늘 걸리니 실제 패치 내용을 보고 예외로.

- **이미지 GPU 갱신과 소유권 확대는 별도 검증(2026-10-24 round99~101).** 원래 FastMove 이미지 대입6052회(즉시1137/지연4915)의 참조·pending 불일치0이어도 이미지 블록 뒤 크기/마스크·픽셀 일치 증명은 아니다. GPU 모양/UV만 슬롯 갱신한103자산×2슬롯의 새 GPU 대조0·버퍼 교체0, 격리256×256 흰 quad/pass0의 SpriteRenderer 대조103개 RGBA차이0은 해당 범위다. 실제 정렬/카메라/연속 이미지 이벤트/복귀·FPS로 확대하지 않는다. GPU 입력 버퍼 쓰기2개는 원자적이지 않으므로 예외 시 CPU 복귀 또는 Dispose가 필요하고, native가 참조하는 mesh/VB를 SetIndices/재생성으로 바꾸지 않는다. 현재 GpuLiveSkip는 이미지 setter까지 건너뛰므로 이미지 제외 이유만 지워서 활성화하지 않는다.

- **이미지 변경 트레이스의 입력 구분(2026-10-24 round97/98).** 이미지 필드 미사용(null 메타데이터)과 사용된 빈 이름은 별개다. 빈 이름을 기록했다고 SetSprite(null)의 실제 삭제/유지 의미가 검증된 것은 아니다. 예약 시각을 정렬해서 setter 순서를 바꾸거나 같은 시각/대상을 합치지 않는다. 실제 FastMove 이미지973경계의 헤더·대상 일치가 있어도 setter 후 기하·wrapMode·LazySprite pending 결과까지 같다는 뜻은 아니다. 새 GPU 이미지 재생 연결 전 그 결과를 따로 확인한다.

- **GPU 복사 함수 하나만 보고 색상 경로를 판단하지 않는다(2026-10-24).** 네이티브 `recordEight`는 바이트 복사지만, 호출자 `GpuDecoCopy.TryCreate`의 선행 `CopyRun`이 이미 draw 색상을 UNorm8로 정규화한다. 반올림이 빠졌다는 첫 가설은 호출자 감사로 철회했다. round94는 실제2560×1440에서 원본/기존0픽셀, 공유 저장 반올림 후보425359픽셀·비반올림 후보712164픽셀 차이였다. 각 방식의 반복 캡처 자체는0이라 이 표본의 차이를 시간 잡음으로 넘기지 않는다. 정렬 키·GPU 버텍스 맵 일치만으로 그림 일치를 대신하지 않는다.

- **이벤트 표의 native 연산 대조(2026-10-24)**: C# 수식을 옮길 때 fixture에 중간 float 변수를 추가하면 Mono의 반올림 지점 자체가 달라질 수 있다. 기존 `after + (target-after)*ease` 표현식을 그대로 대조하고, live 채널의 별도 change 저장은 따로 float로 둔다. 실제 Mono 1024이벤트/덮어쓰기6/거부12·Arche 실제163511채널의 shadow 대조0은 그 범위의 근거다. 원본 그림·전곡·다른 런타임 승인으로 확대하지 않는다. Source 인스턴스ID만 신뢰하지 말고 세대/실제대상순서/모든피연산자도 검사한다. 혼합 CPU/GPU 대상은 원래 연속 구간 순서를 보존한다.

- **반복 시험은 MCP 저장 계획으로(2026-10-24)**: tools/sfmeasure/README.md의 sf_run trace API1을 우선 사용한다. 계획+설정+검사+DLL/native/번들 SHA가 같은 시험은 이유 없이 반복하지 않고, start 뒤 status의 짧은 JSON을 받는다. 원시 로그는 로컬에 유지한다. 켜 둔 사용자 게임은 건드리지 않으며 owned 정상 종료/원본존재여부9상태 복원을 검사한다. 중단 잠금을 임의로 지우지 않는다. API1마커 없는 오래된 MCP 연결에 새 trace 인자를 보내지 않는다. PASSED는 계획에 명시한 검사·종료·복원 범위이며 픽셀/물리표시FPS 전체승인으로 확대하지 않는다. 실제 서로 다른DLL reload와 관리자PM전용runner는 아직 별도다.
- **reload 뒤 자기 모듈 재작성 방지(2026-10-24)**: UMM은 새 어셈블리를 `StutterFix1` 등으로 바꾼다. TileCull 스캐너의 `== "StutterFix"` 제외는 새 사본을 놓쳐 자기 Renderer.enabled 래퍼까지 재작성할 수 있다. 실제 일반reload 대조(GPU/DecoBake끔)에서 C00000FD 스택오버플로를 얻었고, 캐시에 StutterFix1이 포함됐다. 스캔과 최종패치 경계에서 StutterFix 접두어를 모두 제외한 뒤 실제 A→B reload/새맵open/GPU재활성화 통과, own transpiler0·외부189를 양쪽 모듈에서 확인했다. 최종AV 스택에 Steam/ntdll이 나온다는 이유만으로 오버레이를 원인으로 확정하거나 우회하지 않는다. UMM이 다시 쓴 runtime token을 원본 DLL token과 바로 동일시하지 않는다.
- **종료 감사가 자기 표본을 취소한 경우(2026-10-24)**: Dispose가 지난맵 감사 참조를 놓는 것은 정상이다. 명시적Shutdown 시험의 표본도 그 경계에서 지워져0비교가 나면 통과로 쓰지 않는다. AUTOTEST 전환은 로컬표본을 보존하고 전환 뒤에만 다시 등록해384기록/12프레임1342비교 불일치0을 확인했다. 자원은 Clear 뒤 카운터0만 보지 말고 해제 전 표시한 실제47098객체ID의 생존0과 옛native token조회불가1/1을 확인한다. 물리VRAM/모든COM참조0의 증명은 아니다.

- **구운 표의 전역시각 추정은 활성화 fallback에도 쓰지 않는다(2026-10-24 round39~42)**: 전곡union270초에서 회전58개가CPU와달라315562/4953600픽셀·최대8로G1실패했다. RGB/위치 등13채널0인데회전최대562150.40625도/큰오차가master에도있어GPU입력준비의오류였다. 실제CPU Rec없는채널을table곡시각으로추정하던잔여경로를제거하고현재CPU값유지,활성native/미지원Rec장식은독립renderer에서원래CPU로남겼다. 새270초소유23545/CPUfallback2·16채널오차0·원본/GPU0픽셀,각반복/noise0·설치8/8복원이다. 한시점결과를전곡전체/다른시점/최신AUTOTEST DLL의모든호환성으로확대하지않는다. 이전좁은G2통과와실패원시는그대로보존한다.

- **GPU 예외 복귀는 정적 값 복원과 구분한다(2026-10-23 round36)**: 렌더 제출 전/뒤·효과 preflight/첫 채널 뒤 오류주입4조건에서 CPU9960/9960기록 복원, 각12프레임846~1218논리값비교 불일치0·원본미복원0. 생성순서 미관측6개는 제외하고 효과 주입은 대상1개 시드이므로 실제 대상 루프 전체/픽셀/장치 제거로 확대하지 않는다. resume 자체 실패1조건은 연속성DEGRADED·소유권해제/Dispose 뒤 contexts/slices/원본미복원0으로만 기록한다. 기존 FastMove catch도 원본전체를 재실행하지 않았다(false반환). 그 재실행 추정은 정정했다. 같은 paused 경계에서 소유CPU Rec9954→0/소스시계1726이나 전체장식/Transform/GPU비용0은 미측정이다. 연구기본끔·일반Player제외·설치8/8복원, 새상시진단0. 상세 followup-20261023.md.

- **장식 트레이스 최신 사용자 우선순위(2026-10-23)**: 이전 한정범위 G2 통과를 보존하며 전체23547개/CPU복구 확장과 구분한다. 사용자는0.5ms 숫자 맞추기보다 장식별 CPU 일을 사실상 없애는 구조를 우선하고 판단을 맡겼다. 이후0.5ms는참고·기존raw실패는그대로, 시각/정렬동일성·실제FPS/끊김·전곡/폴백안정성을우선한다. GPU소유의 CPU트윈/Transform 쓰기와 효과진행/완료·업로드/드라이버제출·Unity렌더 비용을 나눠 확인한다. 미측정 비용0 주장/숫자통과를 위한 같은G2 반복0. 최신 `docs/handoff/codex-gpudeco-followup-20261023.md`.

- **히트음/장식 복구 round30~32(2026-10-23)**: 사용자 첨부의 무음 가드32+32/겹침64 PCM수정은 업로드 예산도패딩128을포함해야한다(상한768000유지). 오프라인1178136샘플 최대합산오차1.1920928955078125e-7·가드위반0, 실제Arche615구간계산/생성버퍼72해시불일치0이나청감/리샘플러출력미확인이다. round30 마지막게임화면`stop`명령실패는원시보존·전체통과제외, round31정지/끔뒤세션/풀0을확인했다. 장식순서미관측6개에부여한임시order를다음왕복에서관측완료로오인하지않도록OrderObserved를Rec/채널/계획에전달한다. 최종round32 paused CPU12키144조건5328비교·실제GPU6키18조건666비교불일치0, 미관측주입도표식보존. 이는시드된정지검사이며전곡/정렬/픽셀전체증명이아니다. 같은DLL262초mask/all·반복0, 원본/GPU2픽셀/max2, native54/54오류0·설치8/8복원. `docs/handoff/codex-gpudeco-followup-20261023.md`가최신이다.

- **장식 GPU→CPU 복구/Harness 검토 round29c(2026-10-23)**: 원래 start/target/change/duration/float Pos/ease와 관측 생성 순서로 연구 Rec를 재등록한다. 현재값→남은시간 재시작은 쓰지 않는다. Arche3440/144 즉시 왕복/실제 GPU 재생 뒤 각각384기록·12CPU프레임·1,218논리값 비교 불일치0이나, 원래 순서 미관측6개는 제외했고 키6종·전곡·새G2는 미확인이다. paused 경계 복원11.0538/33.5471ms를 정상 프레임/표시지연으로 쓰지 않는다. 같은 DLL 픽셀 mask/all·반복0, 원본/GPU36픽셀·최대2로 완전0은 아니다. 빌드3오류0·LoadCheck277/229/277불일치0·설치8/8복원. Harness² 원본 설치/외부모델 호출0, 자체 evidence gate13검사 통과·기존round26/28의 CPU/FPS실패를 유지한다. `docs/handoff/codex-gpudeco-resume-result.md`가 최신이며 아래 round23~28은 이전 후보 근거다.

- **장식 전곡 확장 round23~26(2026-10-23, 진행 중)**: 전곡 적격 23,547개 합집합은 한 벌만 준비한다. 재생 중 계속 돌던 300초 준비 타이머는 준비 완료에서 끝내며 제한값을 늘리지 않는다. 기존 native8 전곡은 포탈308.4초·native25603/25603·오류0·종료잔량0이지만 평균83FPS라 성능 채택0이다. 정렬 순서대로512개 복사 묶음의 진단 없는 ABBA도124.421→67.547FPS·CPU0.681857ms로 실패했다. 원본 렌더러/정점/정렬 순서를 그대로 두고 복사 목적지와 source offset만 등장시각 근접성으로 재배열하는 다음 후보를 검증 중이다. 힌트를 culling 근거로 쓰지 않는다. 원시 round18b에는 fuse begin/end8개와 NewRec 진단이 있었으므로 +34.333970%를 진단 없는 일반 플레이 이득이라 하지 않는다. 여러 시각 캡처는 이름을 따로 저장하고 각 지점 뒤 clear한다(8-shot 상한을 늘리지 않는다). 값 복원 성공만으로 GPU→CPU 진행 중 애니메이션 연속성까지 증명하지 않는다. `docs/handoff/codex-gpudeco-song-result.md`.

- **GPU 뒤 CPU 시너지 round19~22(2026-10-23)**: LazySprite는 이미 구현돼 있었다. 현재 Arche238→266초 이미지 미룸+6644·적용+2091·대기3531을 확인했고 인계의219.6초를 같은 시각으로 가정하지 않는다. 새 투명 회전/크기/색은 연구 기본false·Player 제외·FieldRef추가0이다. 사전검사 활성으로 실제 fixture 대상0이면 mismatch0도 통과가 아니다. 명시적 진단에서만 캐시를 비운 뒤 실제32개·회전/크기224쌍·색160쌍 불일치0, 마지막 DLL266초 전체PNG4953600픽셀차이0을 확인했다. 색 전용 대상도 기존LazyAdd에 넣어 옵션해제/종료 때 native색을 반영한다. CPU ABBA 원시+1.103531%는끔변동4.783705%보다 작고 on2의164.360ms는 사용자가StarDesk접속을 보고했다. 원시값을 삭제/시간차감하지 않고 깨끗한 채택근거에서 제외한다. 전곡끔/켬은 재생시작연출뒤최악19/20ms·30ms초과0/0·예외0·복원8/8이나, 서로DLL/워밍업차이로인과적FPS비교가 아니다. 켬포탈처리37.627ms는 별도 보존한다. GPU round18b G2수치를 새 CPU DLL에 재사용하지 않는다. `docs/handoff/codex-gpudeco-phase-c-result.md`.

- **GPU 장식 round18b(2026-10-23)**: 복사 단독 최적화보다 제출되는 투명 렌더러가 문제였다. 같은 구간 메인 CPU7.649→7.701ms인데 렌더3.503→5.944ms, Unity draw평균 약1734→4248이었다. 두 알파가 모두 유한한 상수이고 하나가 정확히0인 대체 MeshRenderer만 쉬는 연구 후보로, 같은 DLL/native/번들에서 G1 3점 픽셀차이0·복원0·stableTrue, 라이브 끔/켬/끔3점도 차이0, G2 127.190623→170.860213FPS(+34.333970%)·관리+native상한CPU평균0.477584ms·새30ms초과0·안정성4/4·오류0. 실제3440x1440/144Hz만의 근거이며 전체곡/다른GPU/물리표시지연 미확인, 일반채택0·기본false. 긴 정지 캡처 후 연속 재생은262초 OnLandOnPortal을 받아 미완료가 됐으므로 표본마다 seek/정지를 분리한다. 준비된 자원은 Application.quitting에서도 정리하고 Dispose/Unload에서 이벤트를 해제한다(종료context0·finalizer경고0·복원8/8). `evidence/round18b-summary.json`.

- **GPU 장식 round15 bounds 가설 배제(2026-10-23)**: 정적 묶음 뒤 원본/대체 정렬 bucket 불일치0/1715였다. 렌더러별 world bounds를 다시 지정해도262초3249픽셀/max9·A/A2차이0·stableTrue로 실패했다. 이 가설을 재시험하거나 정적 후보를 통과라 하지 않는다. 마지막 완전한 동적Native8 G1은3440/144에서3시점 차이0이나 G2는127.114144→105.419011FPS(−17.067443%)·관리+native상한CPU0.509647ms다. 복사 fixture 개선을 게임FPS 개선으로 확대하지 않는다. 30분 FPS 정체 후 중단·기본false·일반채택0, 다음은 메인/렌더 CPU 시간 분리다.

- **GPU 장식 round14 나눗셈(2026-10-23)**: SM5 `t/d` 보정이 선형 이징에만 있으면 InCubic에서도 틀릴 수 있다. 실제 source 진행률0.558046638966/길이0.600000023842, 시작673.545043945→목표672.028076172에서 GPU672.324523926/CPU672.324584961이었다. 공통 몫 보정 후 같은 실패 export의 최대정점0.0122862746939→0.00409542489797px, 초과8→0. G1 기준0.01은 변경0. 기존 랩의 위상 허용 PASS는 게임의 실제 정점 기준 PASS와 달라 `Residual`에 게임과 같은 엄격 검사를 추가했다. 새 게임 판정은 별도로 확인한다. 실제값은 비교 정답이며 GPU입력에 넣지 않는다.

- **GPU 장식 round12(2026-10-23)**: 동적 개별 MeshRenderer의 G1은262/270/276초3시점 픽셀 차이0·G0 PASS이나 같은 경로G2는123.773303→84.502338FPS(−31.728138%)·CPU1.523111ms로 실패했다. 이전 묶음 G2 PASS를 합쳐 전체 통과라 하지 않는다. 작은 정적 묶음 fixture12/12가 실제 곡 정적 묶음의 실패(max7/5)를 대체하지 않는다. unreadable 정적 메시의 vertexBufferTarget을 바꾸면 기존 GPU내용이 사라지므로 변경 전 원본 버퍼 보존·GPU복원이 필요하다. round13 명령 목록 복사는 독립 바이트/상태 시험만으로 게임 성능 통과라 하지 않으며 렌더 스레드 CPU도 포함한다.

- **GPU 장식 round11(2026-10-23)**: `ObserveGpuFrame`은 `DecoAnim.UpdatePrefix`의 일시정지 조기 반환 뒤에 호출되므로 그 안에서 “마지막 일시정지 프레임”을 기록하면 갱신되지 않는다. 이전 프레임의 `Hitch.Playing`만으로 곡 종료를 추측하지 않는다. 기존 종료 콜백 사용 뒤 실제 portal 종료·재시작·다시 열기 복원 검사는0누락·0오류였다. 연구 빌드만 포함한다.
- **G0와 G1은 별개**: 262.017840초 같은 상태에서 묶음/world 정점 정답 진단2505픽셀·최대4, 개별MeshRenderer0픽셀. GPU 정점 정답을 넣어도 남는 차이를 보간 산술로 단정하지 않는다. 재질ID순/CRC순은 장면 재질 합성12조건 전체에 맞지 않았다. 마지막 G1은270초최대4로 실패, 기준3을 완화하지 않는다.
- **G2 수치 범위**: Arche2560×1440·120Hz의262→276초ABBA는125.766739→163.234243FPS(+29.791266%)·CPU평균0.453591ms로PASS. CPU최악0.887400ms이므로 모든 프레임0.5ms 이하라고 하지 않는다. 준비약6초·전환65.673/67.921ms는 평균 밖이다. 곡 전체 픽셀·3440·물리 표시 지연은 미확인. 자세한 최신 근거는`docs/handoff/codex-gpudeco-2-result.md`.

- **업로드 동일성과 기존 움직임 품질은 따로 잰다(2026-10-17)**: 소유 보간 상수 링은 기존 경로 대비60조건14,745,600픽셀 추가 차이0이지만, 같은 fixture의 기존 움직임 판정12조건 실패는 그대로다. HELLO4배 링끔/켬/끔227.355/235.638/237.590FPS·대조변동4.5015%라 개선 채택0. 완료 query로 소유 슬롯만 반환하고 기본false 유지. 디버그 레이어 미설치는 오류0으로 세지 않는다.

- **렌더 스레드 예약은 원래 스레드 객체의 핸들로 복구한다(2026-10-17)**: 네이티브 플러그인 이벤트에서 복제한 소유 핸들/세대 취소를 사용하며 관리 콜백을 큐에 남기지 않는다. 실제 mask3F→3E→3F,priority0→15→0·독립539조건/수명10조건0. MMCSS 해제는 등록 스레드에서만 가능하므로 메인에서 HANDLE만 넘겨 렌더 MMCSS가 복구된다고 가정하지 않는다. 이 시험은 FPS/끊김 개선 근거가 아니다.

- **원본 대조 검사가 스스로 긴 프레임을 만든다(2026-10-17)**: 태그 계획 전체 대조가 HELLO79.487ms·Arche142.284ms였다. 이 판의 히트맵81.17/143.31ms를 게임 성능으로 해석하지 않는다. 완주·대조는 기능 근거, FPS는 검사/캡처 없는 별도 판으로 잰다. 시험 SHA는 종료 시 bin이 아니라 실행 전 실제 설치 파일에서 기록한다.
- **빈 다음 판과 타이머 요청도 소유 상태를 구분한다(2026-10-17)**: 이전 판 히트맵을 새 포탈0건 기록으로 표시하지 않는다(수명8조건0). WinMM은 begin 성공 때만 소유, end 성공 때만 소유 해제하며 절전 API 실패와 분리한다(정책/실제18조건0, 게임 끔→켬→중복켬→끔 소유 일치). 1ms 수명 수정이며 NT0.5ms·지연 개선 근거가 아니다.

- **일반 빌드 진단 분리는 실제 메타데이터와 실행 파일로 확인한다(2026-10-17)**: 순수 진단36타입을 Player에서 제외/Developer에 포함, 필수6타입 유지·LoadCheck212잘못된 참조0이다. 자동 시험 없는 일반 DLL 시작 준비/정상 창 닫기/종료True·설치5원본 복원. EffectScan은 효과 분산의 Enter/Exit와 사용자 모니터 집계가 있어 이름만 보고 제거하지 않는다. 핫패치 합치기도 다른 모드 사이 실행 순서를 바꿀 수 있어 별도 동일성 증명이 필요하다.

- **모드의 활성 Scene만 보면 실제 맵을 놓칠 수 있다(2026-10-17)**: Arche 준비에서는 Scene필터가 장식1개만 잡았고, 현재 장식 관리자 목록은28,835개였다. 후자는 부모 깊이1·타일/장식 조상0이었다. 활성124형식의 완전히 빈 Update0·판정 글자 풀1,400/아직 문구0을7종16슬롯으로 단순화하지 않는다. 명시적 감사만 사용하며 일반 Player 제외다.
- **투명 여백 크롭은 위치 수식만으로 픽셀 동일성이 아니다**: 새 SSE2 경계/피벗23,080조건 오류0이어도 실제128×128 Sprite GPU16조건 중12조건에서 합계171픽셀이 달랐다(Point회전1~3, Bilinear9~31). 연구 managed만 유지·로딩 hook0·채택0. 네이티브 DXT 내부 layout0/1/2는 Unity TextureFormat4/5/3과 다르고 입력은 완전4×4블록이다. 잘못 넣은 회귀 도구101/600불일치는 제외, 수정한600조건0만 채택했다.
- **태그 숫자만 비관리로 옮긴 범위를 구분한다**: 기본 꺼짐 후보는 Arche97,694/HELLO5,869계획의105,797정수 번호를 원래 사전/행 참조와 대조해0차이, 해제 뒤 slice읽기False2/2다. payload392,484/30,704B이며 Unity객체/문자열/관리 Plan은 남는다. 전체 GC루트 제거/GC시간/FPS 개선을 뜻하지 않는다. 소유 스레드·해제·용량 초과는 원래 배열/사전 경로다.

- **모니터 꺼짐은 전체 작업 중단이 아니다(2026-10-17)**: 실제 화면 시험만 조건이 돌아올 때까지 미루고 독립 코드/오프라인 검증은 계속한다. 33 셰이더 예열의 실패 재시도·RT/Material/active RT 복구는 가짜 API 실패56조건 오류0이며 실제 GPU 변형100% 준비 증명이 아니다. 34 기본 꺼짐 논리0 제외는 정책85/자기 워커6조건 오류0, 마스크63→62→63·외부 변경2 유지다. IRQ/DPC/FPS 개선은 미측정이다. 32 CPU 즉시 소비 출력에 NT store, 35 DEFAULT 상수 버퍼에 무조건 NO_OVERWRITE, 36 Unity 객체 주소를 숨겨 GC 루트 제거를 주장하는 변경은 근거 없이 넣지 않는다.

- **재질 공유의 내부 정렬 반례(2026-10-17)**: 동일 layer/order/distance의 반투명3장을 재질/렌더러 생성6x6순서로 그린 GPU fixture36조건 중30조건이 공유 전후 달랐다. 명시적 order 역전 검출/실제 공유36/36 확인. 재질 값과554정렬키의 숫자가 같아도 내부 묶음 순서는 같지 않다. 재질 COW 연구 구현은 일반 Player에서 컴파일 제외하고 거부 stub만 남겼다. 아래18재질/선택 장면0픽셀/19조건 COW 통과는 이 정렬 실패를 덮지 못한다. 정렬 변경·전체 그리기 가로채기 우회0.

- **장식 렌더러 수와 실제 그리기 비용을 구분한다(2026-10-17)**: Arche86,484개는 주 그림28,828 + 이미 비활성 오브젝트 아래 선택 테두리/히트박스 각28,828이다. 추가 비활성화0. 새 기본 꺼짐 재질 COW 후보는 주 그림28,828개를18재질로 묶었으나2560x1440·120Hz 캡처 없는 끔/켬/끔의10~50초 진짜FPS435.6334/432.8567/436.3813, 손실0.64~0.81%였다. 재질 개수를 병목 확정/성능 향상으로 말하지 않는다. 원본은 캐시 참조 보존을 위해 유지하므로 RAM 감소도 아니다.
- **재질 공유에서 CRC는 동일성 증명이 아니다**: Sprites/Tile의 생성 템플릿 계보·비트 단위 속성·키워드·패스/큐를 확인하고 알 수 없는 쓰기/마스크/준비 시 네이티브 애니메이션은 제외한다. Unity get_material 복제는 공개 생성자를 안 거쳐, getter 실제 실행/렌더러 참조/중간 setter 변경 여부도 확인해야 한다. 캐시된 원본 수정·재질 읽기 전에 원본으로 분리한다. 뜨거운 Material Prefix의 __args는 배열/boxing을 만들므로 typed Prefix를 쓴다. 같은 프레임 두 맵 월드 각3,686,400픽셀 차이0은 전체 곡/후처리/다른 모드 전체 호환성 증명이 아니다.
- **입력 시각은 소프트웨어 수신→폴링만 보정한다**: 현재 게임의 비동기 입력은 이미 시각이 있어 추가 보정0. 기본 꺼짐 WM_INPUT 후보는 기존 프로세스 키보드 등록을 덮지 않고 짧은 down/up을 유지하되 두 번 눌려 모호하면 버린다. 폴링 때 게임의 DSP 시각에서 QPC 대기만 빼며 새 AudioSettings.dspTime로 위상을 바꾸지 않는다. MainStateCount.keys는 List<AnyKeyCode>다. 정책/등록 충돌26조건·원래 각도 함수와 같은 tick42조건 차이0은 실제 물리 키/판정 개선의 대용이 아니다.
- **페이지 고정은 자기 버퍼만 소유한다**: 기본 꺼짐 계산 영역1,310,720바이트 Windows VirtualLock/해제와 작업 집합204800/1413120/0→1581056/1646592/1→원본을 확인했다. Mono 계산1,048,576개 차이0. 관리 힙 전체 영구 고정이나 페이지 폴트 제거 효과는 미확인이다. 종료 Quartz ThreadAbort 경고를 SF집계오류0과 구분해 보존했다.

- 현재 설치 Unity Mono의 GC는 bdwgc이며 TryStartNoGCRegion은 실제 NotImplementedException이다. SGen nursery 환경변수를 Unity GC 최적화로 넣지 않는다. 36과제23의 비관리 숫자 버퍼1048576개(중간 영역 재사용 포함)는 엔진 값과 차이0이지만 전체 맵 메모리/GC 이득을 증명하지 않는다.

- 36과제19 맵 프로필: 현재 설치판의 FinishCustomLevelLoading은 맵 열기 직후가 아니라 재생 시작 경로에서 불린다. LoadLevel 성공 뒤 맵 키를 연결해야 재생 전 저장도 맵별로 된다. HELLO→Arche→HELLO6상태에서 전역0.11/맵0.75·0.25/해제0.11 확인. 프로필13·상위타일 집계6조건 통과는 실제 완주 히트맵/FPS 검증의 대용이 아니다.

- **36항목 17/18 검증 (2026-10-16)**: 일반 Player에서 순수 진단22타입과 테스트 메서드를 실제 메타데이터로 제외 확인, 모니터/프레임생성 등 필수6타입 유지. 새 태그 모듈은 독립 Harmony/실패 격리/해제 후 재설정으로 소유자1→0→1 확인. 모든 기존 모듈 이관을 뜻하지 않는다. 업데이트는 해당 GitHub 자산 digest와 ZIP SHA-256을 비교하고 무검증 파일은 자동 설치하지 않는다. 임시 파일 검증/원자 교체/이전 DLL·Info 복구 가짜 저장소25조건, 실제 Mono 격리 파일4조건 다름0. DLL/Info 교체 뒤 예외도 복구하며 복구 자체 실패 시 백업/복구 파일을 남긴다. 전원 손실·실제 인터넷 업데이트 시험은 미확인. 기본 꺼짐 후보·현재 엔진 검증 범위는 docs/optimization-36.md.

- **네이티브 float 대조는 실제 Mono에서도 한다 (2026-10-16, 36항목 09)**: .NET8/ISPC float 대조2,097,152개 다름0이어도 실제 Unity Mono에서는1,048,576개 중250,471개가 달랐다. 중간 곱/합의 double 반올림과 최종 float 저장 차이였다. 같은 엔진 이징을 쓴 런타임 교정1,024개 및 게임 안1,048,576개 다름0 경로만 허용하고 ABI/반올림 불일치는 기존 계산으로 돌아간다. 선형 스칼라 후보만이며 두 맵50초에서는512개 이상 실제 묶음0/0이라 FPS 이득을 주장하지 않는다.

- **36항목 감사 Phase 1 (2026-10-16)**: 현재 설치 엔진은 6000.3.21f1 알파이며 사용자가 이 설치판으로 계속하도록 확인했다. 동적 GC 예산·파서 풀·DXT/JSON DOM 디스크 캐시·로딩 업로드 예산은 기본 꺼짐 후보다. 문자열 풀 오프라인 20,017조건 오류0·반복 이벤트 할당 7,107,400→4,611,752바이트. 실제 HELLO 첫 로드 DXT저장215/JSON저장1, 재방문 DXT적중84/JSON적중1, SF오류0·정상종료2/2. 512MB LRU 전체 이미지 적중이나 LevelEvent.Decode 생략을 뜻하지 않는다. 업로드 실제16ms/64MB→원본2ms/4MB 복원. 성능 A/B·모든 픽셀·OOM 방지 효과는 확인 안 됨. 게임 최종 Texture2D.Apply는 이미(false,true)이며 게임 소유 메시 CPU 데이터는 임의 해제하지 않는다. 상세 docs/optimization-36.md.

- **게임 업데이트 직후에는 시작 로그의 설치 줄부터 본다 (2026-10-11)**: 알파 3.4(게임 DLL 10-06)에서 `ffxMoveDecorationsPlus` 클로저 이름이 `<>c__DisplayClass45_N` → `47_N` 으로 바뀌어
  `[즉시 이동 직접] 설치: 속성 블록 0개 (예상 9개)` 가 되었고 FastMove 가 전부 원래 코드로 돌아 Arche 224.5초에서 63~69ms 가 다시 생겼다(며칠 눈치채지 못함).
  `[오차 막대] … (바꾼 곳 0개)` 도 같은 업데이트로 죽어 있었다(DOColor 호출이 `ADOFAI.ErrorMeterTick.Show` 로 이동). IL 모양에 의존하는 패치는 숫자·이름을 코드에서 찾고,
  "예상 N개" 와 다르면 로그에 크게 남긴다. 시작 로그에서 `0개`/`적용 안 함`/`못 찾` 을 grep 하는 것이 업데이트 후 첫 점검이다.
- **프레임 늘리기 마감 간격 (연구 37장)**: 생성을 정확히 한 칸 뒤에 내면 제출 간격이 항상 한 칸 이상이라 무거운 구간에서 칸이 빈다. 한 칸의 70% 로 줄여 Arche 놓친 갱신 172→30.
  잠금 직전 생성, 비용만큼 앞당기기는 효과 없음(되돌림). GPU 가 한 칸을 넘는 구간은 간격으로 안 풀린다.

- **출력 시각은 "그린 시각"이 아니라 "화면에 뜰 칸"에 맞춘다 (프레임 늘리기 38-e)**: 진짜 60 FPS·165Hz 에서 출력을 4.2ms 마다(초당 247번) 내면 칸마다 가장 최근 것이 올라가 그림 시각 간격이 4.2/8.4ms 로 번갈아 "부드러운데 안 부드럽다". `DisplayClock`(DWM 칸 시각)으로 칸마다 한 번, 그 칸 시각의 그림을 그린다. h90000 고름 0.67→0.89, `FrameGenLead` 250~750µs 에서 165 갱신/s 전부 새 그림. HELLO 처럼 장면이 확 바뀌는 곡은 고름 지표가 내용에 지배되므로 단순한 h90000 으로 잰다. dupcap 덤프는 3초 뒤부터 쓰니 5초 이상 찍는다.

- **프레임 늘리기의 매끄러움은 진짜 165 FPS 대조로 잰다 (38-f)**: `tools/framegenlab/gt_compare.py` — 프레임 늘리기 끈 `fpscap 165` 진짜 연속 화면과 같은 곡 시각의 생성 화면을 맞대어 그림 시각 증가의 표준편차(측정 잡음 0.09)와 MAD 를 낸다. h90000 에서 칸 시각 맞춤 0.34, 4배 240 제출 0.55: **164Hz 화면에서 240 제출은 더 부드럽지 않다**. 장면이 통째로 바뀌는 곡은 진짜 이웃끼리도 안 닮아 이 지표가 무의미하다. 블록 탐색은 ±20(거친 격자 간격 4 → ±3 → ±1)이 통째 ±20 보다 헛맞춤·GPU 둘 다 적다.
- **GPU 가 바쁜 구간의 빈칸은 GPU 포화가 아니라 순서다 (38-h)**: 진짜 Present 는 게임 GPU 작업이 4~7ms 남은 채 나가고, 그 뒤 출력은 GPU 대기열에서 그 뒤에 선다. 창 합성은 합성마다 "끝난 것 중 최신 하나"라 sync 1 도 대기열이 아니다. 진짜 프레임 그리기 완료(이벤트 쿼리는 Present **앞**, 프레임 잠금 없이 확인)가 길면 모든 출력을 sync 1 로 고르게 내는 대기열 모드로 자동 전환. 관리자 PresentMon 에이전트는 8시간 뒤 끝난다(그 뒤는 dupcap).
- **33장 FPS 모니터 카운터 대기**: native 준비 여부만으로 출력 FPS가 유효하지 않다. 첫 표본/epoch 변경/정지 카운터는 진짜 FPS와 출력 대기 표시를 쓰고 기준값은 계속 갱신한다. 증가 구간에서만 출력 FPS로 복귀한다. 실제 게임15상태 불일치0, 일반 ZIP에는 합성고정 훅0이다. 이 시험은 모니터 입력만 고정한 것이며 테스터500Hz 환경의 native 카운터 정지 원인을 증명하지 않는다. 내보내기 보고서에 명시적 상태/카운터를 남기고 매프레임 계측은 추가하지 않는다.

- **32장 독점 전환·Present 연결 수명**: 전체 화면 전환 전에 생성 worker와 백 버퍼 참조를 렌더 이벤트 ACK로 해제하고 메인/창 스레드에서 Sleep 대기하지 않는다. 실제 스왑체인 발견 뒤 공용 vtable은 즉시 복원하고 게임 객체 전용 연결만 유지한다. 최소화 재현에서 Steam overlay 스택 반복+0xC00000FD를 확인했고 객체 전용 연결 후 같은 최소화/복귀·완주1판, 임시 진단 없는 두 맵 전환2판/완주2판 통과다. Steam 오버레이 UI끔을 DLL/Present 연결 없음으로 가정하지 않는다. 원래 Steam 연결을 호출하며 바이트 우회0이다. 정상 Resize는 참조를 먼저 놓고 다음 진짜 Present에서 새 history를 시작한다. 짧은 전환 통과를 전체 안정성으로 확대하지 않는다.

- **31장 주사율 기본과 ZIP 검증**: 새 주사율 선호true는 FrameGenOutside0의 기본꺼짐을 바꾸지 않는다. 휴식은mode9에 포함하고 기존 명시적false의2~8배는 유지한다. 실제 ZIP Settings/빈XML/기존4배XML·내장리소스를 읽어 확인한다. AutoTest 문자열 존재만으로 자동시험 빌드라고 하지 않는다(Edition은 진단타입을 양쪽에 컴파일). 실제 상수/신규시험훅과 기본꺼짐 런타임0을 검사한다. 일반PlayerAuto 완주2/2·SF오류0은 기존 DOTween775/775 오류0이나 모든 끊김0이 아니다. ZIP은 일반Debug, 완주는AutoTestRelease라는 빌드 차이도 남긴다.

- **효과 강도 입력/15장 비용 범위**: 강도 숫자 편집은 설정창에서만 처리하고 슬라이더와 같은 범위 제한·Custom/Save를 사용한다. 유효한 편집일 때만 값을 파싱하여 칸을 누르기만 했을 때 F2 반올림으로 원래 정밀값을 덮어쓰지 않는다. GUI 주입5종·XML float23개×5회 불일치0은 물리 키보드/마우스 시험을 대신하지 않는다. 일반4배 FX끔/후보6/끔 두맵6판의 추가 원본손실 HELLO0.615~1.235%/Arche2.197~2.693%는 같은4배 대비이며 보간끔 대비 손실/물리표시FPS/전체GPU·지연이 아니다. 두 상태의 누적 FX프레임이나 오래된 effect_frame으로 모든 프레임 실행을 확정하지 않는다.

- **프로젝트 이동과 폴더 핸들**: 전체34336파일을 길이/SHA256 대조한 뒤에도 부모 폴더의 이름 변경은 ChatGPT/Codex·연결 도구의 사용 때문에 막혔다. Claude 종료만으로 해결되지 않았다. OS 현재 디렉터리 변경도 다른 프로세스의 핸들을 풀지는 않는다. 강제 종료 대신 측정 기록/캐시22.079GiB만 먼저 제거하고 개발을 검증한 E:에서 이어갔다. C: 옛 복사본으로 E: 최신 작업을 덮어쓰지 않는다. 시스템 메모리 부족의 단일 원인 프로세스와 이 폴더 잠금은 별개다.

- **2026-10-09 작업 중 시스템 가상 메모리 부족**: Windows17:12:47 가상 메모리 부족 뒤17:12:50 DWM이 추가 메모리 할당 실패로 종료되어 창이 사라졌다. Git 스택 보호 페이지 실패와 NULL 쓰기 오류도 남았다. 단일 원인 프로세스/압축 최고 메모리는 확인 안 됨이다. 사용자 당시C:230MB, 재부팅뒤11.24GiB. 새시험보다 저장공간 이동/복구를 먼저 한다. Git은명령별 `-c gc.auto=0 -c pack.threads=1 -c pack.windowMemory=128m -c pack.deltaCacheSize=64m`로 자동압축/압축자원을 제한한다. `C:\SFBundle`은이미E: junction이므로실제C용량으로합산하지않는다. 이동준비/권한범위/미실행항목은 `docs/storage-migration.md`.

- **화면 효과14장 캡처의 프레임 신원과 범위**: 명시적 EOF 캡처의 FX완료 frame ID와 같은 프레임 scene 입력/출력을 남겨 후보네온 글로우2/2를 확인했다. 요청2초뒤 누적계수는 이 증거를 대신하지 못한다. 후보네온 scene 최대채널224·RGB255픽셀0은 톤상한 결과이며 원래 잘린 세부 복원/사용자 품질 승인으로 읽지 않는다. 동기 PNG·픽셀 읽기 판은 성능에서 제외한다. 기존 효과만 켰을 때 새 style uniform 설정2개를 생략하고 전체끔에서는 새 RT/코루틴을 만들지 않는다.
- **새효과+4배 시각 판정도 미해결 항목을 보존한다**: 20~23초 HELLO 기존FX끔/후보네온 새 그림70.16/68.22%, Arche62.93/68.91%였다. 같은선택원본 대비 추가왕복0/0·2/1이어도 HELLO 정지그림추가이동1/3·반대0/1·넘침1/5가 남아 품질통과라고 하지 않는다. 전역상관의 회전/확대/점무늬 한계와 제외 시각을 같이 남긴다. 후보네온은 색감/선명/글로우/비네트/톤상한을 함께 바꿔 글로우 단독 인과 대조가 아니다. 일반 FSR67/반그리기/마감휴식/새MVID reload는 기능확인이며 픽셀동일성·성능·전체곡 품질 증명이 아니다.

- **마감 저장휴식 계수의 재생전 곡시각**: 30장 managed 5~45초계수에는 재생전 conductor 캐시가 섞였다. Native CSV의 마지막 곡시간 되감기 이후만 취하고 pose가있는 source frame ID와 active schedule을 교차검사한다. Arche 실제저장310/휴식13392인데 원시계수321/14487이었다. 상대Stopwatch간격은저장gate에만쓰고 절대QPC표시정렬에는쓰지않는다. 새3440/165 대조6판의Arche손실1.27~2.38%·표시165.002FPS/최악6.149ms, HELLO3.59~3.78%·163.777FPS/12.158ms였다. 첫예상밖끊김과휴식전환움직임은별도미확인이고 설정기본false를유지한다.

- **PresentMon 종료 경고와 종료 코드를 구분한다 (연구30장)**: `--terminate_existing_session`의 정상 stderr 경고를 PowerShell Stop 정책이 `NativeCommandError`로 처리해 CSV 저장 뒤 도우미가 끝났다. 종료 명령의 경고는 파일에 남기고 실제 exit를 검사한다. 완료한 게임/QPC/CSV2판은 보존해 복구하며, 확인하지 못한 도우미 exit를0으로 만들지 않는다. 수정 뒤 새8판은finished/exit0이었다. 표시 FPS는 성공Present 제출 수가 아니라 동일 QPC창의 중복 제거한display이벤트로 계산한다.

- **순환 그림의 순번은 유효 게시에서만 넘긴다 (연구27장)**: 최종 카메라 앞에서 별도 RT를 그리면 장면이 게시되지 않는 프레임에도 콜백이 올 수 있다. 그리기 때 순번을 넘긴 첫 Arche 판은48.638964초에 사용 중인 그림 덮어쓰기 검사로 멈췄다. 유효 패킷 때만 넘기도록 고친 새 판은 잠금 균형/worker 오류를 확인했다. 잠금이 짧아졌다고 FPS 개선으로 쓰지 않는다. 실제3440 연결만 손실은 변경 전7.10%, 순환4.47%, query6.25%, 조기 그리기7.31%의 각1표본이다. 시간 간격이 큰 Arche2는 새 끔을 추가했고 새 대조 기준 손실18.56%였다. 새 최적화는 연구 전용이다.
- **GPU Draw 시간과 추가 화면 지연의 범위를 구분한다 (연구27장)**: 블록 보간의 timestamp는 합성 Draw만 재며 탐색/복사/집계 dispatch는 제외한다. 끔의 CPU 카메라 콜백과 Present를 가장 가까운 시각만으로 같은 프레임이라 하지 않는다(Unity 큐 앞서기 가능). 활성 native 목표→ETW 화면은 측정했지만 끔 추정치를 빼서 확정 추가 입력/표시 지연으로 쓰지 않는다. 짧은 시각 판의 비용 CSV는 실제 끝초로 검사하며55초 판의39초 조건을 그대로 적용하지 않는다.

- **실제 UI 스냅샷은 synthetic fixture와 별도로 경계를 확인한다 (연구27장)**: 게임 그림3장 순환은 CopyResource0장으로 현재/직전 두 장을 참조할 수 있지만 원래 백 버퍼의 UI는 불변 그림이 아니어서1장 복사를 유지한다. UI를 조기 plugin event에서 복사하고 잠금을 풀자 fixture60은 통과해도 실제 Arche4배 새 그림0/38963이었다. 중앙 게임 그림/화면 일치율은 Present 복사100%, 조기 복사22.38%로 달랐다. 픽셀 계산 fixture로 Unity 최종 화면 완료 시점을 증명하지 않는다. UI 복사는 원래 Present에 두고 별도 RT 그리기 시점을 옮기는 후보를 따로 검증한다.
- **Mono Stopwatch의 기준점을 Windows QPC라고 가정하지 않는다 (연구27장)**: 이 실행의 Camera 콜백 Stopwatch는 약51초, 같은 PresentMon/Win32 QPC는 약435천초였다. FPS 간격은 계산할 수 있어도 절대 시각으로 ETW에 붙일 수 없다. 새 비용 대조는 모두 QueryPerformanceCounter/Frequency로 통일하고 Present API 종료와0.2ms 안에서 중복 없이 맞춘다. Present→화면과 보간 목표→화면은 기준이 다르며 입력 지연으로 부르지 않는다.
- **일반/연구 FPS 표본의 범위와 계수 차이를 숨기지 않는다 (연구26장)**: 연구5~45초는 실제 카메라 콜백/QPC, 일반 비교는 자동 시험 press후 wait10→45의 Unity frame/QPC35초다. 일반 표본의 정확한 native 곡 초는 기록하지 않았다. 일반 Arche2/4배 가중 손실9.32/10.14%, 각 끔 대조 범위8.66~9.98/9.48~10.79%였다. 이를 연구11.02/11.67%와 합치거나 진단 GPU 제거만의 효과로 단정하지 않는다. 4배10% 목표는 보류이며 유리한 표본을 찾으려 반복하지 않는다.

- **일반 보간 연결은 구 native의 조용한 카메라 예측 재사용을 막는다 (연구26장)**: 새 managed는 켤 때만 블록 보간 버전 export를 확인하고, 이미 로드된 구 DLL이면 재시작 안내 후 중단한다. 일반 native는 선택한 variant3 패킷만 받는다. 기본 꺼짐에서는 runtime 정적 초기화·연결·카운터 생성0을 다시 확인했다. 일반 경로에서는 새 그림 집계 GPU dispatch/버퍼/읽기를 빼고, 같은 실제 픽셀 fixture60조건과 모니터6상태로 확인한다.

- **전체 곡 원본 스냅샷 수와 실제 카메라 완료 수를 구분한다 (연구26장)**: variant3 새 완주 네 판은 실패 Present/worker오류0이지만 Arche2/4배에는 카메라 완료 미확인24/22개가 있었다. 프레임 번호가 연속이어도 새 장면 렌더가 확인된 것은 아니다. 미확인 곡 시간 목록을 보존한다. 완주·오류0은 화면 왕복0·끊김0·전체 FPS 손실 통과의 근거가 아니며 전체 끔 대조가 없으면 그 손실률은 미확인이다.

- **프레임 생성의 고정 비용 대조는 실제 미연결 끔으로 잰다 (연구26장)**: 연구 훅을 설치한 배율0은 미연결 대조가 아니다. 끔/연결만/2/4 모두 같은 Camera.onPostRender의 QPC·프레임 번호 기록을 쓰고 캡처·반사실 예측 진단은 끈다. 연결만은 원본 화면 복사·잠금·Flush까지 유지하고 탐색·합성·추가 Present는0이다. 한 순서 대조의 단계 차이는 비용 묶음의 관측값이며 탐색만의 독립 비용이나 반복 통과 근거로 쓰지 않는다. 생성0인 연결만 판에는 생성 GPU 표본이 없어도 정상이다.

- **블록 탐색 비용은 시각 판과 캡처 없는 판을 나눠 잰다 (연구25장)**: 탐색 그림 축소·큰 블록 후보는 새 그림 비율과 원본 FPS 손실을 같이 남긴다. 카메라/행성 경계가 같아도 장식·필터 그림은 바뀔 수 있으므로 그 값만으로 지난 쌍의 이동 벡터를 재사용하지 않는다. 중간 출력이 실제 필요한 쌍만 탐색하는 후보는 현재 원본 쌍 sequence로 준비 여부를 확인한다.
- **명령 목록을 묶을 때도 GPU 상태와 픽셀을 먼저 확인한다 (연구25장)**: 지연 탐색/첫 합성은 같은 context 잠금에서 한 명령 목록으로 제출할 수 있다. 탐색 뒤 draw가 반드시 제출하게 하고 알려진 이동·정지·보호 영역·반전·UI·상태 복원을 확인한다. 탐색을 timestamp 밖으로 둔 기존 생성 GPU 시간만으로 탐색 비용이 줄었다고 판단하지 않는다. 구버전 비용 변형에 축소 표본 간격16/32px가 섞인 것을 보존했고 최종 후보는24장의2px로 복구했다.
- **보간 지연과 그림 왕복의 범위를 구분한다 (연구25장)**: 원시 CSV에는 메뉴와 곡 시간 재시작이 섞여 마지막 재생 구간만 읽는다. 전체 최대 지연에는 진짜 출력도 포함되므로 생성 출력 최대를 따로 남긴다. HELLO34.6초/Arche9.9초 확대 급변과 긴 원본 간격이 겹쳤지만 정확한 원인은 ETW 없이 확정하지 않는다. 위상 상관 왕복은 글리치·확대·여러 물체 움직임에도 생기므로 카메라 되돌림으로 단정하거나 측정 횟수에서 빼지 않는다.

- **다른 판의 영상 왕복 수만 비교하면 샘플 시점 차이가 섞인다 (연구23장)**: 실제 출력·그 출력이 선택한 원본의 항등 합성·다음 진짜 원본을 같은 GPU 명령에서 작게 저장해 비교한다. HELLO/Arche20~23초의 새 끔/2/4에서 같은 원본 대조 대비 추가 왕복·정지 그림 추가 이동·반대 방향 생성은0회였다. 독립 끔 판과 원시 왕복 수가 같다는 뜻은 아니다. 희귀 재투영은60Hz 표본에서 빠질 수 있어 재투영한 각 원본 구간의 첫 출력도 따로 저장했다. HELLO의 그 표본은 원본 그림이 실제로1.85저장px 이동하는 동안0.95px 같은 방향으로 이동했다. 대부분은 반복 출력이며 이를 부드러운 보간 성공이라고 세지 않는다.
- **이미지 확인도 자체 끊김을 만들지 않게 한다 (연구23장)**: 연구 후보는 원본 두 그림의2304개 표본을 GPU에서 비교하고396바이트만 EVENT 준비 뒤 DONOTFLUSH/DO_NOT_WAIT로 읽는다. 준비 안 됨·불확실·카메라와 그림 불일치·구간 전체 이동16실제px 초과·급변은 반복한다. 늦은 생성만 잘라 되돌림을 만들지 말고 구간 전체를 거부한다. 시각 진단은 GPU 축소 후 비동기 작은 그림 읽기로 바꿨지만 여전히 비용이 있어 성능 판에서는 끈다. native 변경 뒤 managed 내장 리소스도 다시 빌드하고 설치 전 빌드 SHA·설치 후 실제 native SHA·세 장 파일 존재를 확인한다. 누락된 진단 필드는0으로 해석하지 않는다.
- **양끝 끔 대조의 변동은 콜백 누락 범위와 다르다 (연구23장)**: Arche 끔344.23→335.30 FPS에서는4배 손실이 양끝 가중9.30~9.50%여도 첫 대조 기준10%를 넘는다. 가중치로 유리한 통과를 만들지 말고 끔 판별 원본 값과 그에 따른 손실 범위도 보존한다. 경계 결과는 새 반복 근거를 얻기 전 항상10% 이내라고 하지 않는다.

- **Tile 기준이어도 시차100이면 카메라를 따라갈 수 있다 (연구22장)**: HELLO20.127→20.133초 step.png의 현재 multiplier1/1, 장식 월드 위치=카메라 위치, 화면 중심 이동0.122px를 실제 두 프레임에서 확인했다. into·배경도 포함된다. 전체 그림에 카메라 이동을 다시 적용하면 없던 이동을 만들 수 있다. 기존 실제 원본 그림이0.043px 움직일 때 카메라 모델은36.26px였다. Arche에도 여러 시차 층이 있어 메타데이터만으로 맵 전체를 끄지 않는다. 원본 두 그림에 대한 실제 등록 오차와 그림 왕복으로 검증하고, 원본 반복과 실제 재투영 출력 수를 구분한다. 위상 상관은 ROI·신뢰도·축소 오차·장면 전환 한계를 기록한다.

- **필터 한 곳을 분리하면 뒤의 필터를 잃지 않는지 확인한다 (연구21장)**: 필터 전 그림만 쓰는 후보는 HELLO25초 Pixelisation에서 중단했다. 다른 필터는 한 번씩 실행하고 WideScreenHV 이진 테두리만 마지막으로 옮긴 연구 후보는20초 테두리49/49·28/28px를 유지했다. 이는 한 표본의 테두리 이동 수정이지 전체 흔들림 해결이 아니다. HELLO 손실4.74/5.79%라도 장식 시차·카메라 기준과 실제 이미지 이동을 대조하기 전 품질 통과로 하지 않는다. Arche 마지막 끔 대조는 사용자 조사 전환으로 설치 전 중단했으며 유리한 표본만 합산하지 않는다.

- **화면 고정 필터는 장면과 같이 옮기지 않는다 (연구20장)**: HELLO20초 WideScreenHV 한 곳의 실제 입력/출력에서 테두리0→좌우49·상하28px, 밝음→검음278,992px를 확인했다. Size0.68/Smooth0/StretchX=Y=1에서는 원래 material로 흰 그림을 그린 마스크×입력과 출력이 전체픽셀 오차0이다. 이 분해는 해당 설정·표본 근거이며 다른 필터·설정까지 일반화하지 않는다. GPU 복사는 표본에서만, 읽기는 native 종료 뒤로 분리했다. 연결은 연구·기본false이며 Main.Unload와 Finish finally에서 해제한다. 오류0은 StutterFix 집계이지 기존 DOTween 경고까지 없는 뜻이 아니다.
- **필터 테두리의 재투영 (연구19장)**: HELLO20초 원본 안의 검은 테두리49px가 생성에서51~57px로 움직이는 픽셀 근거를 얻었다. CPU 셰이더 근사와 GPU가 전체 픽셀 오차3 이내로 맞았으며 밝은 CLAMP가 BORDER로 검어진 표본은0개였다. 지연 보간만으로 화면 고정 필터 부분까지 옮기는 문제는 해결되지 않는다. 실제 카메라 rect·quad는 전체 화면이고 WideScreenHV가 활성이다. 필터 입출력 대조 전에는 필터 원인을 확정하지 않는다. 지연 진단은 실제 지난 이미지 슬롯을 저장하고 시작 전 곡 시간/되감기를 구분한다. 새2배 완주도 Arche67ms 게임 효과55.8ms·출력42.6ms가 남아 완주를 끊김 없음으로 쓰지 않는다.
- **FPS 자동 기본값 (연구 18장 후속)**: `OverlayFpsSource=-1`은 생성 켬에 출력·끔에 원본을 표시한다. 기존 수동 원본 0·출력 1·둘 다 2의 저장 값은 유지하고 생성 전환 때 덮어쓰지 않는다. 일반 빌드 6개 표시 상태와 새 기본 꺼짐 판에서 연결·생성·런타임 초기화 0을 확인했다. 읽기는 기존 4Hz 갱신 안에서만 한다.
- **재투영 가장자리 (연구 18장)**: 현재 sampler는 BORDER라 저장 그림 밖 UV가 검게 나온다. 카메라 되돌림이 0이어도 새로 드러난 화면 밖 내용까지 복원한 것은 아니다. 사용자가 본 가장자리 흔들림에서 이 문제가 차지하는 정도는 아직 확인 안 됨이며 별도 픽셀 근거 없이 원인 확정이나 품질 통과로 쓰지 않는다.
- **출력 FPS 모니터와 카메라 되돌림 (2026-10-08, 연구 18장)**: 출력 FPS는 선택 배율×원본이 아니라 성공한 native 원본/생성 Present 누적 수의 차이를 실제 시간으로 나눈다. 기존 4Hz 글자 갱신에서만 읽고 꺼짐에는 관찰 연결을 설치하지 않는다. 둘 다 표시는 같은 시간 구간의 Unity 수를 함께 쓴다. FPS·GPU·완주·정지 캡처가 좋아도 움직임 성공은 아니다. HELLO의 native 표시 상수에서 게임 shake·줌·회전 없는 단순 질주만 고르면, 예측의 다음 진짜 출력에서 뒤로 바로잡는 표본 17/147(최대 18.56px)이 남았다. 한 진짜 그림을 늦춰 이미 아는 카메라 사이를 보간하고 원래 Present도 같은 지연 시점을 쓰는 연구 후보는 0/149였다. 표시 지연·다른 움직임·필터·전체 품질을 별도 검증해야 하며 일반 빌드로 승격하지 않는다. 실제 20초 world/screen 쌍의 중앙 차이 후보 0%로 전체 UI 오분류 가설의 해당 표본 근거는 없었다. ResizeBuffers 때는 멈추고 요청을 기록하며 재연결 우회를 쌓지 않는다.

- **확대 필터와 저장 화면의 픽셀 크기 (2026-10-08, 연구 17장)**: FSR은 작은 camRT를 이미 화면 크기로 늘려 게임 출력 quad에 넣는다. 프레임 늘리기에서 그 quad를 다시 camRT 크기로 저장하면 재확대로 장면 픽셀이 달라져 장면 가장자리를 UI로 잘못 고정할 수 있다. 저장 RT를 최종 Screen 크기로 맞춘다. HELLO FSR 50%의 50초 이후 같은 원본 world/screen 쌍을 비교한 CPU 분류 근사: 차이 후보 전체 16.20→4.17%, 중앙 6.82→0%. 실제 GPU UI 마스크의 전수 검증으로 해석하지 않는다. 추가 GPU 읽기는 성능 구간 뒤에만 한다.

- **일반 빌드의 꺼짐 대조 (2026-10-08, 연구 17장)**: 꺼짐에서 Present를 세려고 연결을 설치하면 기본 꺼짐의 실제 경로를 바꾼다. 명시적 상태 명령 두 번의 Unity 프레임 번호/Stopwatch로 원본을 재고, 꺼짐 출력은 추정임을 구분한다. 활성 출력만 native 성공 누적 수를 읽는다. 비교 중 120→144Hz가 바뀐 판은 같은 해상도여도 합치지 않는다. EnumDisplaySettingsEx의 실제 활성 화면 모드 목록에 3440×1440이 없으면 현재 게임의 3440 검증은 미완료다.

- **실험 설정의 기본 꺼짐과 배율 일반화 (2026-10-08, 연구 17장)**: Mono의 `MethodHandle.GetFunctionPointer` 예열은 사용하지 않는 클래스의 정적 초기화까지 실행했다. 프레임 늘리기의 무거운 런타임과 중첩 타입은 JitWarm 대상에서 제외하고, 꺼짐 상태의 실제 `runtime_initialized=False`, native 연결 0, 생성 0을 게임에서 확인한다. 같은 출력 식 `원본 주기/(N-1)`을 다른 정수에 쓸 수 있지만 원하는 배수를 무제한 보장하지 않는다. HELLO·Arche 3/5배는 약 3.01/4.95~5.03배, 8배는 약 7.69~7.93배이며 원본 FPS 손실 10%를 넘었다. 동기 0은 활성 생성에만 적용하고, 꺼짐의 원래 동기 값을 보존한다. HalfRender가 유지한 오래된 카메라를 새 원본으로 읽으면 다음 렌더의 예측 속도가 두 배가 될 수 있어 프레임 늘리기만 중단한다. 이는 기존 흔들림의 확정 원인이 아니다. 사용자 승인으로 일반 빌드에도 기본 꺼짐으로 추가하며 계측·캡처와 큰 기록 배열·GPU 시간 쿼리는 연구 빌드에서만 켠다. 3440 게임 검증과 릴리스 승인은 별개다.

- **실제 화면 조건과 반복 비교 (2026-10-08, 연구 16장)**: `Win32_VideoController`는 어댑터마다 3440×1440을 보고했지만 실제 바탕화면 `Screen.AllScreens.Bounds`와 게임 로그는 2560×1440이었다. 드라이버 보고만으로 게임 시험 해상도를 확정하지 않는다. 끔→2배→4배→4배→2배→끔처럼 앞뒤에 대조를 두고 판마다 새로 켜며, 모든 표본을 경과 시간으로 합친다. 원본 FPS의 콜백 누락 범위는 통계적 신뢰구간이 아니다. 움직임 캡처의 생성/진짜 표본 비율은 읽기 시각에 좌우되므로 실제 출력 배율로 해석하지 않는다. 밖에서 볼 자료는 연구 브랜치의 고정 커밋 원본 링크도 남기고 실제 접근을 확인한다.

- **유니티 바깥 출력의 잠금·시계·흔들림 (2026-10-08, 연구 15장)**: offscreen camRT 렌더까지 잠그면 생성 기회 대부분이 막힌다. 첫 화면 대상 카메라의 onPreRender에서 렌더 스레드 이벤트로 잠그고 원래 Present 뒤 풀어, offscreen 렌더와 출력이 겹치게 한다. 새 원본마다 생성 시계를 다시 시작하거나 잠금을 기다리기 전 시각으로 판단해도 출력이 사라진다. 원본 출력 1회를 빼고 생성 주기를 `원본 주기/(배율-1)`로 잡아 시계를 이어 간다. 기존 방식의 '누락'은 만들었다가 버린 그림이 아니라 실행하지 못한 예정 생성 기회다. 잠금 구간·다음 원본 도착·그 밖 지연을 나누며, 그 밖을 OS 타이머 하나의 원인으로 단정하지 않는다. 카메라 값은 실제 카메라 렌더 완료 때 저장한다. 게임의 `pos+shake`를 그대로 속도로 예측하면 임의 흔들림까지 증폭한다. 흔들림을 뺀 이동만 예측하고 마지막 진짜 흔들림은 유지한다. 박자 확대는 남은 선형 진행을 끝값에서 제한하고 실제 카메라 크기로 정규화한다. 곡 시계는 재생 중에도 프레임 사이에 짧게 뒤로 갈 수 있다. 카메라 속도는 단조 증가하는 원본 프레임 시각으로 나누고 순간 이동은 지속 속도로 읽지 않는다. 모니터가 꺼지면 이 PC가 2560×1440 120Hz로 바뀔 수 있으므로 매 판 실제 화면 조건을 기록한다. 출력 제출 배율·끔 대비 증가·물리적 표시 FPS를 구분한다. 완주 뒤 다시 하기는 메뉴로 돌아갈 수 있어, 안전 시험은 배율마다 새 실행과 실제 곡 끝 로그로 확인한다.

- **유니티 바깥 출력, 공 포함 (2026-10-07, 연구 14장)**: 공·꼬리·빛·필터까지 진짜 장면 그림에 저장해 카메라로 함께 옮긴다. 공 자체의 상태는 진짜 프레임에서만 갱신된다. 게임 원래 스왑체인과 보통 Present 호출 연결을 사용하고, 렌더 시작 플러그인 이벤트부터 진짜 Present 끝까지 잠근다. 배율 설정 2/4를 실제 출력 배수로 읽지 않는다. 함수표 연결에서 그리기 호출을 하나도 못 봤다면 '위반 0회'도 안전성 근거가 아니다. 그리기 함수 가로채기·MinHook·vendor는 제거했으며 안전 확인은 맵 전체 완주와 캡처로 한정한다. 캡처는 곡 50초 이후에만 하고 성능은 5~45초에서 잰다. 카메라 완료 콜백 누락이 있으면 Unity 프레임 끝 수를 정확한 새 장면 FPS로 단정하지 않는다(Arche 전체 실행 61회, 시점·이유 미확인). 다시 하기 뒤 모니터의 경과 시간이 이어질 수 있으므로 conductor 곡 시계가 다시 시작한 구간으로 나눠 비교한다. 연구 빌드에만 넣고 원본 설치 세 파일을 복원한다.

- **게임 안 프레임 생성 2단계 (2026-10-07, 연구 13장, 실험 기본 끔)**: 실제 엔진은 6000.3.21f1이라 기존 6000.3.10f1 주소 기반 GfxProbe가 거부됐다. 연구 연결은 임시 DXGI 스왑체인의 Present 함수표에서 실제 게임 창을 찾고, 렌더 스레드에서 상태를 보존해 합성/Present(0)한다. 입력·판정·카메라·행성 로직은 매 출력마다 유지하고 무거운 장면 카메라만 2/4프레임마다 그리므로, 출력/원본 비율 2/4를 끔 대비 성능 증가로 읽지 않는다. 메인 스레드가 멈추면 이 생성도 멈춘다. camRT와 최종 화면은 방향/출력 재질 차이가 있어 직접 픽셀 차이를 UI로 잡으면 96~99%를 덮는다. Overlay AfterEverything도 UI가 이미 담겼다. 별도 RT에 게임 출력 재질을 그린 UI 없는 그림과 비교하고 진짜 프레임 UI 픽셀을 고정했다(캡처의 선택 영역 RGB 차이 0, 전체 HUD/필터 호환은 미확인). 행성의 검정/흰 바탕 합성은 8비트 흰 바탕이 가산 효과를 잘라 ARGBHalf로 바꿨다(Arche 흰 결과 최대 1.225). Unity native RT는 typeless일 수 있어 SRV에 R16G16B16A16_FLOAT를 지정한다. conductor의 곡 시계는 카운트다운에 이전 값을 갖고 음악 시작 때 0으로 돌아간다. 마지막 음악 구간의 5~45초만 비교하고, Present/Unity 번호와 2/4 간격·GPU 쿼리 전수 회수를 확인한다. 원본 관리 DLL뿐 아니라 내장 네이티브 DLL이 추출해 바꾸는 설치 sfnative.dll·Settings.xml도 바이트로 복원한다. 연구 전용 소스 사본에만 연결하고 정식 빌드·기존 테스터 ZIP은 보존한다.

- **프레임 생성 추가 실험 (2026-10-07, 연구 12장)**: 3440×1440, Present(0)+tearing, 합성 장면 원본 400 FPS의 4배는 1593.47 Present/s·원본 399.60 FPS·생성 GPU 평균 0.101ms. 200/100에서도 원본 유지. 이는 출력 제출률이며 물리적 표시 FPS·게임 GPU 비용은 확인 안 됨. GPU timestamp/disjoint는 미완료 값을 기다리지 않고 DONOTFLUSH로 회수한다. 게임 상태는 WaitForEndOfFrame 숫자 버퍼→종료 CSV; 본 카메라 post-render 프레임과 대조. UI는 layer 0/5의 Overlay Canvas와 WorldSpace 표시가 섞이므로 레이어 5만 분리하면 빠진다. Overlay 루트 14개를 임시 카메라로 옮겨 투명 UI 그림은 얻었지만 레이아웃 재계산/반올림으로 RectTransform 76개 차이가 남았다(Canvas·layer 복원 차이 0). 이 방법을 정식 기능으로 쓰지 않는다. 카메라 depth만 보고 Overlay가 항상 지난 camRT를 낸다고 단정하지 않는다(재생 표본에서는 본 카메라→Overlay). ReadPixels·PNG 저장으로 약 1초 진단 끊김이 생기므로 성능 표본에서 구분한다. 이번 코드와 측정 DLL은 정식 빌드·테스터 ZIP에 넣지 않으며 기존 ZIP을 보존한다.

- **프레임 생성 1a·0단계 (2026-10-07, `tools/framegenlab`, `docs/framegen-research.md` 11장)**: 보통 Windows 대기 타이머로는 144Hz 출력을 맞추지 못했다(5초에 404회 출력, 316칸 놓침). 고해상도 대기 타이머 뒤 2/3/4배의 관찰한 연속 표시 간격 약 6.95ms. GPU UV 변환 32카메라·512점은 CPU 계산과 허용 오차 1/255 안. DXGI 표시 통계의 관찰에서 빠진 Present 번호를 모두 드롭으로 세거나 간격 역수를 전체 표시 FPS로 단정하지 않는다. **PresentMon 검증 통과와 구분**한다(실시간 CSV 없음, DXGI ETL 오프라인 Present 파싱은 됨). 게임 입력 지연·GPU 시간은 미검증. HELLO 초반(`wait 45`, 시작 5초 제외) CPU 스크립트 단계 41.6% / 그리기 준비 48.4%, Arche 32.3% / 56.3%. 두 코어 + 부하(duty 0.65, 코어별 한 프로세스, 게임과 같은 High 프로세스 우선순위 + 부하 스레드 +2)로 HELLO 64.4 FPS: 스크립트 19.4% / 그리기 30.2% / 대기 43.5%. CPU affinity는 모든 게임 스레드를 묶어 작업 스레드 대기를 늘리므로 낮은 클럭과 같지 않다. Windows CPU job 상한 시험은 게임이 응답하지 않아 제외·제거했다. 스크립트 단계에는 그리기 준비도 섞여 순수 로직으로 건너뛸 수 있는 몫이 아니다. PlayerLoop 맨 끝→첫 표시의 바깥 시간도 합쳐 프레임 전체와 일치시켰다. 측정 전용 PlayerAuto는 소스 사본에만 연결하며 정식 빌드·테스터 ZIP에 넣지 않는다. 원본 DLL·설정 사본은 디스크에도 먼저 남겨 강제 중단 뒤 복구할 수 있게 한다. 목표는 카메라 재투영 + 행성만 다시 그리기이며, 독립 시험 ZIP을 실제 게임에 통합된 기능으로 표시하지 않는다.
- **호출이 많은 함수에 Stopwatch를 감싸면** 측정 비용이 실제 비용을 덮는다. `ColorFloor`를 범인으로 잘못 짚었다. 차단 A/B나 할당량 측정을 쓴다.
- 곡 중에는 GC가 멈춰 있어서 **힙 증가량 = 할당량**이다. 할당 추적은 이 성질로 깨끗하게 된다.
- `Time.deltaTime`은 0.333초에서 잘린다. 프레임 시간은 Stopwatch로 직접 잰다.
- **일시정지 중에는 게임 시간이 0**이다. 실시간 타이머는 `Time.unscaledDeltaTime`. 이걸 몰라서 GC가 영영 안 풀렸다.
- 곡 시작 시 Harmony 패치 수백 개는 **4초**가 걸린다. 진단 도구가 초반 끊김의 정체였다. `SlowScan`은 기본으로 꺼 둔다.
- `AccessTools.DeclaredMethod`는 오버로드가 있으면 예외를 던진다. 이름으로 `GetMethods` 해서 하나씩 감싼다. 이것 때문에 설치가 절반만 된 채 측정한 적이 있다.
- 필터는 박자마다 토글되므로 "끊긴 순간 필터가 바뀜"은 **상관이지 인과가 아니다**. 필터를 다 꺼도 끊김은 그대로였다.
- `scrController.currentState`는 이 버전에서 재생 중에도 `None`이다. 종료 감지는 실제 종료 함수(`OnLandOnPortal`, `FailAction`, `QuitToMainMenu` 등)를 가로챈다.
- 이 릴리스 빌드는 유니티 내부 계측점(Recorder)이 거의 막혀 있다(44개 중 쓸 만한 것 없음). GPU 시간은 PresentMon으로 잰다 (`MsGPUBusy`).
- 고급 필터(`ffxSetFilterAdvancedPlus`)가 길이 있는 효과에서 정수 필드를 0부터 트윈해서, `CameraFilterPack_Blur_Movie.OnRenderImage`가 그동안 매 프레임 0으로 나누기 예외를 던진다(원래 게임 버그, Windflower 60초에 약 420번). 예외만 삼키는 수정으로 A/B 4판: FPS 278/277 같음, 곡 중 최악 29~30ms 같음. **성능 영향 없음, 넣지 않았다.** 던지기 전에 막는 수정(원래 코드의 예외 직전까지만 따라 함)도 해 봤다: 예외 0번이 됐지만 Windflower 17.2초 31ms 프레임은 그대로였다. 그 프레임은 예외도 셰이더(미리 데움 93개)도 아니고 엔진 단계 바깥이다(드라이버/그래픽 메모리 쪽, PerfView 로 볼 것).
- 장식 "가볍게 다시 설정"(`ExitFix`)은 **ResetScene 시점에서만** 맞다. ResetScene 쪽을 건너뛰고 재생 준비 끝(`FinishCustomLevelLoading`)에서 재생 시작 때 찍은 값으로 가볍게 하면 그 사이 바뀐 장식 변환을 놓친다(검증: Windflower 10개, HELLO 2026 180~190개 회전·위치·크기 다름).
- **ALPHA 맵 3개 (2026-10-04, 테스터가 준 더 무거운 판, `D:\얼불춤 맵 파일\ALPHA`)**: 셋 다 깨진 PNG 가 있어 원래는 맵이 안 열렸다(위 표). 플레이어용 곡 전체:
  WYSI EX(이미지 1520장, 자동 2048) 358 FPS, 곡 중 최악 26ms, 끊김 0, 열기 90초 / Finale Destination(1288장, 2048) 430 FPS, 15ms, 끊김 0, 열기 80초 /
  Arche CDF(10442장, 자동 1024 에서도 VRAM 7.85/8GB) 323 FPS, 끊김 2(19.5초 33ms, 294.2초 92ms, 둘 다 엔진 단계 바깥 = 드라이버 쪽 VRAM, 294초는 개발자용에서 재현 안 됨), **열기 487초**.
  Arche 열기: 이미지 해독이 작업 스레드 합계 602초인데 5개가 평균 1.3개만큼만 일함(메인이 374초 기다림). D: 는 USB SSD 라 디스크 탓 아님. 원인 미확인.
  Arche 를 768 로 더 줄이면 VRAM 은 맞지만 화면이 흐려진다(사용자 결정 대기).
- **로그의 단계 시간 합이 전체와 안 맞으면 빠진 단계부터 찾는다.** ALPHA 맵 열기에서 "해독 시간"(풀기+필터 602초)만 보고 작업 스레드가 1.3개만 일한다고 잘못 읽었다. 실제로는 로그에 없던 C# 줄이기가 작업 스레드 시간의 78% 였다.
- 큰 이미지 줄이기를 바꾸면 `tools/PngCheck` 로 실제 PNG 를 원래 길과 바이트 비교한다(ALPHA 3개 + Windflower·HELLO 2026·Arche 14,710장). 줄 처리 단계별 시간은 sfnative 에 임시 계측(QueryPerformanceCounter)을 넣어 오프라인으로 잰다.
- **일반 무거운 맵 열기 나눠 보기 (플레이어용 Arche, 2026-10-05)**: 열림 약 23초 = 편집기 전환 등 + 맵 파일 읽기 약 4초(그중 이벤트로 바꾸기 3.85초 → 여러 코어 2.5~2.9초, `ParallelDecode`. 5 스레드인데 1.4배: Mono GC 할당 잠금) + 장식 만들기 2만 8,835개 8.8초(텍스처 불러오기 2.5초, Setup 약 2.0초, 나머지 약 4.2초는 프리팹 복제 - 장식 하나 약 100us, 갈수록 느려지지 않음). `InstantiateAsync(프리팹, 개수, 부모)` 로 한 번에 복제해도 100→77~98us(20%)라 넣지 않았다. 개발자용 [시작시간]의 두 번째 `ResetDecorations` 는 개발자용 검증(`LoadFix.VerifyOpen`)이다.
- **측정 중 게임을 강제로 끄면(taskkill) 비정상 종료로 세어** 연속 7번이면 모드가 안전 모드로 켜진다. 안전 모드는 이미지 줄이기도 꺼서, ALPHA 처럼 이미지 원본이 100GB 인 맵은 메모리 부족으로 다시 꺼지는 악순환이 된다. 로그 `[안정성] 안전 모드로 켬` 을 먼저 확인하고, 깨끗하게 한 번 끄면(`sf_quit`) 풀린다. 메모리 상한 감시로 끌 때도 같다.
- **모드 다시 불러오기(reload) 뒤 무거운 맵을 다시 열면** 메모리가 두 배로 올라 꺼졌다(WYSI ALPHA 19GB). 무거운 맵 A/B 는 판마다 새로 켜는 `sf_ab` 로.
- 같은 게임에서 `ImageMaxSide` 를 자동(-1)으로 되돌려도 같은 맵은 그 실행에서 정한 한도(`VramGuard.CurrentCap`)를 다시 쓴다. 한도 A/B 는 값을 둘 다 숫자로(3072/2048).
- 맵 열기는 한 프레임(100초 넘게)이라 메인 스레드 로그로는 단계가 안 보인다. 자동 시험이 열기 중 3초마다 다른 스레드에서 힙·프로세스 메모리(개발자용은 `StartProbe` 단계 이름도)를 적는다.
- **켜 둔 게임 다시 쓰기**: `sf_live`(묶음 하나, 게임 계속 켜 둠, `settings` 는 게임 안 `set` 으로 바꾸고 묶음 끝에 되돌림, `reload` 는 새 DLL 일 때만 Ctrl+F5) · `sf_ab_live`(첫 판 버림, ABBA, 실패하면 새로 켜서 그 판만) · `sf_quit`. 재시작이 필요한 설정과 최종 확인은 `sf_run`/`sf_ab`. 같은 DLL 을 다시 불러오면 Mono 가 같은 어셈블리로 여겨 패치가 깨진다(그래서 건너뜀). MCP 를 다시 붙이기 전에는 `python -c "import server as S; ..."` 로 직접 부른다. `seek <곡 초> [앞 여유=8]` 은 그 시점 조금 앞 타일부터 재생(곡 시간은 재생 시작 기준으로 로그에 찍힘).
- 자동 시험 `game <맵>` / `press` / `retry`: 커스텀 맵 목록에서 연 것처럼 게임 화면(scnGame)에서 시험한다. 게임 화면은 곡 시작과 다시 하기 뒤에 키 누름(`press`)이 필요하다.
- **개발자용에서 재현되지 않는 끊김**은 측정용 플레이어 빌드(`Main.MeasureBuild = true`, 배포 전 false)로 잰다. Windflower 94.7초 끊김은 개발자용에서 안 났고 측정용 빌드로 원인을 잡았다(엔진 단계 → 모든 LateUpdate 를 프레임마다 합쳐 재기 → `FloorMesh.UpdateAllRequired`).
- 모드 폴더에 `startprobe-cold.txt`를 두면 dev [시작시간]이 자주 불리는 함수를 감싸지 않아 단계 나눔이 정확해진다.
- **타일 이동 효과(MoveTrack, `ffxMoveFloorPlus`) 하나가 45ms** (Lost Requiem 531.9초, 타일 1.5만 개 맵). 범위 안 타일마다 DOTween 을 새로 만든다(타일당 약 3µs, 그 순간 살아 있는 트윈 2만 1천 개). 효과 하나라 몰림 나누기(`EffectBudget`)로는 못 막는다(진단: `[효과나누기] 무거운 효과`, 개발자용). 길이 0 즉시 이동(7777 타일 0~8903, 10~20ms)은 **트윈을 하나도 만들지 않는다**(위치가 이미 같아 건너뜀). 비용은 타일마다 위치·회전·크기 읽기와 비교(타일당 2.1µs, 엔진 호출). ZeroTween 대역을 타일에도 걸어 봤지만(대조 111개 다름 0) 곡 전체에서 97~6910개만 탔고 무거운 효과 시간은 그대로라 넣지 않았다. → (2) 모드가 직접 돌리기로 해결(`FloorAnim`, 위 표). (1) 나누기는 저사양 옵션(`LowFloorSplit`, 기본 끔): 1000개 넘는 효과를 가까운 타일부터 프레임 예산만큼, 늦게 만든 애니메이션은 지난 시간만큼 당겨 둠. 같은 프레임에 타일 이동이 여러 개 오면(LR 531.9초 3개) 전부 끝내 버리면 소용없어서, 다른 효과가 건드린 타일만 원래 순서대로 먼저 만든다. 거리 순 정렬은 람다 정렬이 4ms 라 지금 타일 자리에서 양쪽으로 펼치는 O(n) 으로. 남은 비용(타일당 약 2.5us)은 transform 읽기·쓰기 같은 엔진 호출이다. 처음 만든 FloorAnim 은 꺼진 DOTween 객체를 `AccessTools.CreateInstance` 로 만들어 하나 약 2us 였다(효과 하나 7천 개) → DynamicMethod 생성자 호출기로. 모드 표의 Kill 은 Harmony 패치 여러 겹을 거치지 않고 바로 처리, 끝난 진짜 DOTween 에는 Kill 을 안 부른다(DOTween Kill 은 active 가 아니면 바로 돌아옴).
- 곡 전체 조사(게임 화면 경로, 2026-10-04 밤): Timeline 6ms, Battle Against 20ms, scam 21ms, 7777 26ms, HELLO 2026 27ms, DDONGSSADA 36ms, PLUM MEGAMIX 39ms, Windflower 41ms, Arche 42ms(5.9초 효과 몰림), Lost Requiem 54ms(타일 이동). 사용자가 자는 동안 모니터가 꺼져 화면이 2560x1440 120Hz 로 바뀐 채 잰 판이 있다(FPS 비교는 같은 조건끼리). 타일 모양 미리 만들기(`MeshWarm`) 뒤: HELLO 2026 27→24ms, Windflower 41→29ms(끊김 1→0), Lost Requiem 272·283초 34ms 프레임 없어짐(531.8초 타일 이동 55ms 만 남음), PLUM MEGAMIX 526초 38ms 없어짐. 남은 것: 타일 이동 효과 하나(결정 대기), 엔진 단계 바깥(드라이버 쪽: Windflower 17·22초 29~31ms, PLUM 567초 36ms, PerfView 관리자 권한 필요).
- HELLO 2026에서 곡이 갈수록 FPS가 떨어지는 것(245→140)은 **맵 내용 탓**이다. 타일 2500에서 시작해도 첫 10초가 172 FPS, 5000에서 시작하면 145→191. 쌓이는 문제 아님. "곡이 갈수록 느려짐"은 중간 타일에서 시작(`select <타일>` + `play`)해서 가린다.
- dev 빌드 [시작시간]은 `Enum.ToObject` 같은 많이 불리는 함수까지 감싸 부풀려진다. 맵 열기·재생 시작 시간은 플레이어용+자동 시험 빌드(`-p:Edition=Player -p:AutoTestBuild=1` → `bin/PlayerAuto`)로 잰다.

- **가끔 나오는 UI 캔버스 23~28ms** (`PlayerUpdateCanvases`): PerfView(Lost Requiem, 타일 애니메이션 끔) 로 `UI::CanvasManager::WillRenderCanvases` 안의 C# 코드(절반 가까이 Mono 런타임)까지 좁히고, `Canvas.willRenderCanvases` 콜백마다 재서 **`TMPro.TMP_UpdateManager.DoRebuilds` 22.7~24ms → 판정 글자 `HitTexts/HitTextMesh(Clone)`(3글자, godoMaum SDF) 의 `TextMeshPro.Rebuild` 22.7ms** 로 잡았다. 그 프레임 힙 +2MB(보통 프레임 20KB). 처음 부른 것이 아니다(DoRebuilds 9만 번째). 판정 글자 풀은 판정 종류마다 100개(1,100개). 더 안쪽(GenerateTextMesh·UpdateFontAssetsInUpdateQueue 등)을 감싼 뒤 두 판 연속 재현 안 됨. 측정 코드는 개발자용 + 모드 폴더 `uiprobe.txt`. 타일 애니메이션 직접 처리를 켠 LR 에서는 안 보였고 HELLO 165.4초에 한 번.
- 효과 시간에 **빈 함수(`ffxSetHitsound.StartEffect`)가 7ms** 로 찍힌 적이 있다(HELLO 165.4초, 99번째 사용). 효과 자체 비용이 아니라 그 순간 다른 것(힙 늘리기 등)이 겹친 것. 효과 이름별 시간 하나만 보고 범인을 짚지 않는다.

- **화면 출력 실험 (2026-10-04, PresentMon, HELLO 2026 곡 전체, 3440x1440 165Hz, 수직동기 끔)**: 지금(전체 화면 창 + Flip) 출력은 `Composed: Flip`(윈도우가 한 번 더 합성), 프레임 시작→화면 15.8ms, present→화면 10.8ms, 209 FPS. 앞서 준비하는 프레임 2→1(`MaxQueuedFrames`)은 FPS 209→128, 시작→화면 15.8→19.1ms 로 **둘 다 나빠져** 버림. 독점 전체 화면(`ExpFullscreen=1`)은 `Hardware: Independent Flip` 이 되어 시작→화면 15.8→7.9ms, present→화면 10.8→2.7ms 로 절반이지만 FPS 209→187, 찢어짐 허용(AllowsTearing 1). 둘 다 설정 창에 없는 실험 설정이다. 관리자 PresentMon 은 `C:\Users\Public\StutterFixTrace\agent.ps1` 의 `pm <이름> <초>` 명령(분석 `pmstat.py`).

- **프레임 늘리기28장**: 재생 전 conductor가 약35초인 상태의 GPU 새 그림 계수가 곡0초 재시작 뒤에도 남아1960회가 섞였다. 곡 역행 시 GPU 계수 초기화와 최종5~45초 생성 Present 수 일치를 검사한다. 3440x1440·165Hz에서4배 성공 제출666.68/1095.70회라도 표시164.95/165.00FPS다. 주사율 맞춤은 연결·기존 잠금을 유지하며 주사율 이상에서 저장/생성을 쉬므로 전체 실행 비용0과 구분한다. 2560의 짧은 시각 신뢰도 표본74%와3440의40초 GPU 표본 비율을 해상도만의 차이라고 해석하지 않는다.

화면 효과 연구(2026-10-09)의 근거는 `docs/shader-research.md`와 `tools/effects/validation-1`에 있다. PNG LUT의 맨 위 행과 Unity texture V 방향을 같다고 가정하면 무변환 표도 RGB 최대255byte 달랐다. V를 명시적으로 뒤집은 GPU fixture는0이다. 새 패스는 camRT를 제자리에서 바꾸지 않고 별도 RT에 쓰며, 반만 그리기의 같은 원본은 지난 효과 결과를 재사용한다. 글로우 설정이 켜졌어도 맵 Bloom 때문에 쉴 수 있으므로 실제 실행 프레임을 확인해야 한다. HELLO/Arche20~23초는 모두 쉬었으며 추가 왕복1~3회가 남았다. 초반0.1~0.9초의 실제 글로우 확인47/47회는 정지에 가까운 장면·새 그림0이라 움직이는 글로우의 품질 증명이 아니다. 비용은 고정 그림의 개별 GPU timestamp와 실제 게임의 PresentMon 전체 GPU Active를 구분한다. 진단 query는 명령을 호출한 별도 판에만8칸 비동기로 쓰고 GPU대기/전체 그림 읽기를 하지 않는다.

관리자 PresentMon이 막혀도 독립 검증까지 승인 대기로 묶지 않는다(화면 효과 연구5장). 일반4배 고정 Arche 효과끔/네온/끔은307.19/301.48/304.29FPS로 네온 추가 손실0.92~1.86%였다. 이는 보간을 끈 원본 대비 전체 손실이 아니다. 뒤끔13.5초140ms 모니터 로그1회가 있어 집계 오류0과 끊김0을 구분한다. 실제 효과 실행 비율·물리적 표시 지연은 이 판에서 확인 안 됨이다.

효과 재로딩 검증은 DLL SHA뿐 아니라 MVID와 새 정적 카운터를 확인한다(화면 효과 연구7장). ResetCustomLevel은 코루틴이라 retry 직후 같은 프레임의 press가 먼저 소비될 수 있다. 첫 표본은 FrameGen 연결이 켜져도 HUD0초·콤보0인 입력 대기 화면이었고 conductor 시계는73.169초여서 제외했다. retry 뒤3초 대기·auto on·press와 PlayerControl/곡 시간/HUD를 확인한 새 판은 실제10.372초·512콤보, 끔 뒤RT/재질/coordinator/연결0이었다. 명시적 fxstate 명령의 시간/프레임 로그만 추가하며 매 프레임 새 계측0이다.

같은 네온 추가 비용도 맵마다 다르다(화면 효과 연구6·8장). HELLO4배 고정 끔/네온/끔은185.61/172.82/184.79FPS, 추가 손실6.48~6.89%였고47.1초411ms의 원인은 확인 안 됨이다. 글로우 설정켬만으로 실제 실행을 판정하지 않는다. 2초 표본 HELLO17구간·4,401프레임/Arche2구간·1,607프레임이 실행됐으나 움직이는 글로우 품질 근거는 아니다. HELLO86~89초는 실행 후보이며 Arche1.89~198.36초 실행 구간0이다.

HELLO86~89초4배 글로우끔/켬의 실제 그림 대조는 새 그림99/134·95/131, 같은 원본 대조에 없는 추가 왕복14/16회였다(화면 효과 연구9장). 켬172표본 모두 양원본의 실제 글로우 실행을 완료 FX 프레임으로 확인했으나 품질 통과 판0/2다. 카메라 각도 래핑을 풀면 범위13.06도이고 크기는약9~19.6이었다. 원본부터 점 무늬·강한 명암 변화가 있어 PSR 통과만으로 단일 이동 모델 정확성이나 원인을 확정하지 않는다. 원래 각도0~2π 범위를 그대로 회전량이라고 쓰지 않는다. 캡처는 성능에서 제외하며 방식 변경 판단은 연구9장 질문으로 남긴다.

자동 시험의 기본 명령별 제한은180초다. 긴 정상 재생 구간을 기다릴 때 `wait 260` 한 번은 시간 초과가 나므로 연구 도구에서60초 이하 여러 wait로 나누며 게임 제한을 풀지 않는다(화면 효과 연구10장). Arche Bloom끔 이벤트1개 바로 뒤가 같은 타일의 켬이어서 파일의 끔 존재만으로 실행 구간을 주장하지 않는다. 새 후반257.904~316.197초 처리13,424프레임은 모두 글로우 휴식이었다. 실제 실행0인 판을 움직이는 글로우 품질 통과로 쓰지 않는다.

완전히 보간끔인 그림 대조는 mode1 연결만과 다르다(화면 효과 연구11장). 연구 전용 Unity EndOfFrame→축소→4칸 AsyncGPUReadback으로 원래/임시 Present 연결0을 확인했다. HELLO86~89초 독립끔152장·글로우149장은 오류/누락0이고 원본에도 이동 왕복35/36회가 있다. 이전 native4배와 경로·시점이 달라 공통50Hz의114쌍/91검사 보조 집계26/26 대24/21도 품질 통과 근거가 아니다. 기존 같은 시각 추가 왕복14/16회는 유지한다. PSR 통과와 회전/확대/점 무늬 구간의 이동 정확성을 구분한다. quit는 keep을 해제해 autotest.end가 없으므로 _batch 종료 오류를 크래시로 세지 않고 명시적 rawsave 뒤 정상 종료한다. 창 안 파일 쓰기/GPU 완료 대기0이어도 캡처 CPU/GPU 비용이 있어 성능 판에서 제외한다.

전역 위상 상관의 왕복은 중심점 왕복과 다를 수 있다(화면 효과 연구12장). 저장 그림8장·15합성조건184조합에서 정수 이동 오차0.25저장px초과0/16, 알려진 왕복8/8을 확인했지만 중심 고정 확대1→1.04→1은 지표 왕복8/8이었다. 확대/회전에는 단일 전역 평행 이동 정답이 없으므로 이 중심점 기준 차이를 전체 그림 오류로 세지 않는다. 독립 점 무늬σ96은 상관 통과35쌍 중2쌍이0.25px오차를 넘었다. 강도는 실제 맵에 맞춘 값이 아니며 게임 추가 왕복14/16회의 원인으로 단정하지 않는다. 고정점 무늬/맵 혼합도 맵 층과 전역 목표를 구분한다. 결정적 입력 반복은 추가 근거로 세지 않고 임의 점 무늬에만3seed를 쓴다. 공개 NPZ입력으로 재현한 JSON292,014바이트는 정확히 같았고 보간/게임/셰이더 변경0이다.

- **프레임 늘리기29장**: 평균 FPS를 제거한 마감은 마지막 진짜 Present 완료+1/주사율이다. 새 원본이 오면 마감을 취소하며,165Hz 독립400/100FPS의 마감보다0.05ms 이상 빠른 생성0/17·0/170을 확인했다. 가장 최신 두 그림/UI를 쓰려면 원본 저장은 계속하므로 옛 평균 방식의 저장 휴식 비용과 같다고 가정하지 않는다. 실제3440/165 새 마감 손실은 HELLO4.85~5.17%·Arche7.97~8.03%였고 목표0.5~2.8%를 통과하지 않았다. 가로3440/2560=1.34375로49개 탐색 후보의 위치만 넓혀64px fixture새 그림3/3·픽셀3byte초과0을 확인했지만 곡 전체 품질 증명이 아니다. 실제 곡5~45초4배 새 그림65.95/48.97%의 범위는256GPU표본이다. 마지막 곡 시계 역행 전의 재생 대기 행을 섞으면 생성442/6개가452/9개로 부풀려지므로 분석은 마지막 역행 뒤만 한다. 제출 간격·보간 시각→제출을 물리 표시나 추가 표시 지연으로 부르지 않는다. 기본 꺼짐·stage1순환만 유지하며 query2·잠금3a/3b는 보류다.

- **29장 완주 집계**: 같은 저장 자료의5초 이후/0초 이후를 구분한다. 기본5초 집계 동일성4/4를 확인하고0초부터 재계산(재실행0), 완주4/4·worker오류0이어도Arche219.6초 원본62.39~66.36ms와44.61~47.18ms가 남는다. 전체끔 대조/물리표시/전체픽셀품질은 확인 안 됨이다. 일반끔 뒤runtime_initialized는ever-initialized 정적 표시이며 살아있는RT 개수로 읽지 않는다.
- **미리 설정 시각 도구의 적용/증거**: Preset 필드만 바꾸면 material ready=False·실행0인채 그림이 저장된다. 기존Main.ApplyConfig와 설정 원상복구를 함께 쓰고 실제ready/coordinator/frames 및각요청화면조건을 검증한다. retry의곡시작로그는1개일수있다. 요청곡20초±2.334ms는GPU캡처완료/완전히동일한그림시각의증명이아니다.2초뒤누적FX상태로캡처바로그프레임의글로우실행을확정하지않는다.8원본PNG는시각자료이며성능대조에넣지않는다(셰이더13장).

## 설정 창 디자인 (2026-10-04, `SettingsWindow.cs`)

- 사용자가 고른 방향: **Linear / Raycast** (3D·입체·행성은 해 보고 접음). 거슬렸던 것: 글자가 너무 많음, 상자·테두리가 많음, 배치·크기.
- 색: 아주 어두운 바탕 `101012`, 글자 `EEEFF1` / `8A8F98` / `5E636B`, 선은 흰색 6%, 마우스 올림 흰색 3.5%. 색은 끊긴 프레임 하나(`FF5F45`)에만.
- 배치: 오른쪽 아이콘 줄(여는 단추)은 그대로, 창 안은 `StutterFix / 페이지` 제목줄 + 긴 페이지(플레이·모니터·저사양)는 글자 탭(고른 것 밑에 가는 선). 상자 없이 목록 줄만, 줄 사이 선 없음.
- 기능 줄: 제목 13 + 설명 첫 문장 한 줄(12, 흐림) + 작은 스위치. 나머지 설명은 줄을 누르면 펼쳐진다(`SplitDesc`, '자세히'). 스위치를 누르면 켜고 끈다.
- 한글은 `P()` 가 띄어쓰기 자리에서만 줄을 바꾼다. 모서리는 작은 것 6, 창 12.
- 확인: 자동 시험 `ui <페이지>.<갈래>` + `shot <이름>` 캡처. 사용자 범위 디자인 스킬: taste-skill, redesign-skill, impeccable(바이너리 실행기 없이), emil-design-eng 등, frontend-design, ui-ux-pro-max.

## 사용자 PC

i5-9400F / RTX 4060 Ti / DDR4-2666 24GB / 3440x1440 164Hz / Windows 10 Atlas OS. 다른 모드 9개 동시 사용(Quartz, AdofaiTweaks, XPerfect 등).
`ModWatch`는 다른 모드의 **OnUpdate만** 잰다. Harmony로 게임 함수 안에 끼어든 비용은 전혀 안 잡힌다.
학교 PC에서 TextGenerator 폭주가 티 나지 않은 건 **같은 SSD를 들고 가서** 돌린 것이라 소프트웨어는 같았다. 차이는 하드웨어(더 빠른 CPU/RAM)다.
PACL2가 매 프레임 글자 34개를 다시 넣는 것은 양쪽 모두에서 일어난다.
모드 탓을 가리려면 다른 모드를 전부 끄고(게임 재시작) 같은 구간을 돌려 비교한다.

## 엔진 안쪽 보기 (PerfView)

**끊긴 프레임 하나 보기 (2026-10-05)**: 자동 시험 `trace <이름> <초>` 가 관리자 에이전트에 ThreadTime 기록을 시작시키고(에이전트가 받을 때까지 기다림), 측정용 빌드의 끊김 줄에 "시각" 이 찍힌다.
PerfView 가 만든 etlx(%TEMP%\PerfView\<이름>_*.etlx)를 `tools/etwstall` 로 본다: `EtwStall <etlx> <PID> <HH:mm:ss.fff> [앞ms] [뒤ms]` → 스레드별 잠든 구간·이유·깨운 스레드와 그 스택, CPU 샘플 스택. PID 4(System)로 돌리면 VidMm 같은 커널 작업이 보인다.
PerfView `SaveCPUStacks` 는 프로세스 이름을 못 찾거나(게임이 기록 끝 전에 꺼지면) 모든 프로세스 심볼을 서버에서 찾느라 40분 넘게 걸렸다. etwstall 은 로컬 심볼만 써서 5초. 게임 PID 는 기록 안의 것(etwstall ETW_PROCS=1)으로. Git Bash 에서 PerfView 를 부르면 `/AcceptEULA` 가 경로로 바뀐다(PowerShell 로).


C# 측정으로 안 보이는 끊김(엔진 네이티브, 드라이버, OS)은 PerfView로 본다. 도구와 결과는 `C:\Users\Public\StutterFixTrace`(한글 경로에선 PerfView 기록이 실패했다).

```
PerfView.exe /AcceptEULA /NoGui /NoView /Zip:false /Merge:true /MaxCollectSec:120 /CircularMB:3000 /KernelEvents:Default /ClrEvents:None /LogFile:...\collect.log collect ...\stall.etl   (관리자)
PerfView.exe /AcceptEULA /NoGui /LogFile:...\save.log UserCommand SaveCPUStacks ...\stall.etl "A Dance of Fire and Ice"
```
- 유니티 심볼은 PerfView가 서버에서 안 받아와서 직접 받았다:
  `https://symbolserver.unity3d.com/UnityPlayer_Win64_player_mono_x64.pdb/<GUID+Age>/UnityPlayer_Win64_player_mono_x64.pdb` → `symbols\` 캐시 구조로 둔다.
- 결과 XML에서 메인 스레드(CPU 가장 많은 Thread)의 샘플 사이가 크게 벌어진 곳 = 무언가를 기다리며 잠든 곳이다.
  그 순간 게임 전체 CPU가 거의 0이면 원인은 게임 바깥(드라이버, VRAM 이동, OS)이다.
- 끊김 로그의 실제 시각과 기록 시작 시각을 빼서 위치를 맞춘다.
- VRAM 확인: `Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory` (게임의 SharedUsage가 0보다 크면 VRAM이 넘친 것).

## D3D12 곡 중 멈춤 (조사 기록)

- ThreadTime 기록(CSwitch/ReadyThread, `tracerpt`로 CSV 변환)으로 확인: 멈춘 60~70ms 동안 **메인 스레드가 커널 대기(이유 0, Executive)**,
  하드웨어 인터럽트(스레드 0)가 깨움. 작업 스레드 6개는 메인 스레드를 기다림(이유 37).
- 잠들기 직전 스택: `RenderOffscreenCameras → ParticleSystemGeometryJob::ScheduleJobs → DynamicVBOBufferManager::AcquireExclusive
  → D3D12DynamicVBOScratchMemory::Reserve → GfxDeviceD3D12::ReserveScratchMemorySlow → CreateCommittedResource
  → dxgkrnl CreateAllocation → dxgmms2 VidMm CommitLocalBackingStore`. 곡 중 초당 5~9번 새 그래픽 메모리를 잡는다.
- 공유 메모리 590MB는 넘침이 아니라 D3D12 업로드 힙(원래 시스템 램). 곡 내내 변하지 않았고 복사 엔진도 0%였다.
- 유니티 숨은 옵션(엔진 기계어로 단위 확인): `-d3d12-min-scratch-memory <바이트, 4MiB 올림>`,
  `-d3d12-min-client-scratch-memory <바이트, 1MiB 올림>`, `-d3d12-scratch-release-delay <프레임>`.
  세 개 다 넣어도(64MB/256MB/30000) 해결되지 않았고 프레임이 떨어졌다. 쓰지 않는다.
- `-force-gfx-jobs` 값: off / split / legacy / native. 지원 안 되는 조합은 "is not supported ... Reverting" 로그 후 되돌린다.
- 결과: D3D12+native → 28~40초와 127~130초 멈춤 / D3D12만 → 28~40초 멈춤 / D3D11 → 28~40초 깨끗하나 프레임 140.

## 지운 것: 같은 타일 스타일 건너뛰기 (FloorFix)

타일마다 SetTrackStyle 의 마지막 인자를 기억해 두고 같으면 건너뛰었다(48% 건너뜀).
그런데 **타일 색이 이상해졌고**, legacy 그래픽 작업과 함께 쓰면 125~130초에 1초 간격으로
유니티 루프 바깥에서 60~75ms 멈춤이 생겼다(켬 160번 / 끔 94번, 같은 세션 비교).
"인자가 같으면 결과도 같다"는 가정이 틀렸다. 다른 코드가 그사이 같은 재질 값을 바꾼다. 다시 만들지 않는다.
