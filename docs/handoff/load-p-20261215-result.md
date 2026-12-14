# load-p 결과

작업 폴더는 `E:/StutterFixWork/wt-loadP`, 브랜치는 `claude/load-p`, 기준 HEAD는 `25f5c94`다. 게임 실행, DLL 설치, 커밋은 하지 않았다.

## 바꾼 것

- `LevelPrefetch`가 켜져 있으면 1 MiB 이상 로컬 차트의 읽기, JSON 해석, 이벤트 생성을 작업 스레드에서 이어서 시작한다. `scnCLS.DisplayLevel`은 기존 1초 지연을 유지한다. `EnterLevel`과 `LoadCustomLevel`은 즉시 시작하고, `LoadCustomWorld`는 첫 서브맵을 예측한 뒤 씬 전환 전에 실제 인덱스의 경로를 확인한다. `scnGame.LoadLevel`에도 직접 열기 경로가 있다.
- 편집기의 경로 지정 열기는 `OpenLevelCo` 진입에서 시작한다. 파일 대화상자는 `MoveNext` 안의 `PickFile` 반환 직후, 첫 `yield` 전에 시작한다. ZIP은 압축을 푼 후 실제 맵 경로가 정해진 시점부터 시작한다.
- 로컬 NTFS에서 파일 ID·볼륨 ID·길이·생성/쓰기/변경 시각이 일치하고 게임 기본 파일 읽기를 그대로 쓰는 경우, 곡 이름 조회와 본 로드는 작업 스레드가 읽은 글자열을 받는다. 빠른 읽기를 확인할 수 없으면 게임이 원래 방식으로 다시 읽고, 경로와 글자열이 정확히 일치할 때만 준비된 DOM을 받는다. 맵 전환, 설정 불일치, 실패, 로드 종료, 모드 내리기에서 준비 상태를 폐기한다. 모드를 내릴 때 작업 종료를 기다린다. [Windows 파일 정보](https://learn.microsoft.com/en-us/windows/desktop/api/winbase/nf-winbase-getfileinformationbyhandleex), [로컬 볼륨 경로 판별](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfinalpathnamebyhandlew)
- `actions`와 `decorations`의 최상위 객체 배열을 이스케이프와 중첩 경계에 맞춰 나눈 뒤 최대 4개 작업에서 같은 파서로 해석한다. 섞인 원소, 잘린 범위, 해석 실패는 순차 해석으로 돌아간다. 같은 문자열·숫자 풀 설정을 각 조각에 적용한다. 풀 범위는 조각마다 독립적이므로 조각을 가로지르는 객체 참조 재사용은 순차 파서와 다를 수 있다.
- 이벤트는 기존 `ParallelDecode` 생성자 치환을 사용한다. 이벤트 표의 키 intern을 먼저 끝내고, 그 표와 Pro/DLC 값을 캡처한다. 받는 시점에 실제 조건과 DOM 참조를 확인한다. 입력 사전을 수정할 수 있는 이벤트, 실제 씬 상태가 필요한 구형 `components` 이벤트, 작업 중 예외가 난 이벤트는 게임 생성자가 원래 자리에서 처리한다. 최신 버전의 `components` 변환 생략은 `Decode` 대상이 현재 `scnGame.levelData`일 때만 채택한다. 이벤트 채택이 불가능하면 로드 시점 병렬 생성 또는 순차 생성으로 돌아간다.

## 여기서 확인한 것

- `dotnet build -c Release -p:Edition=Player`와 `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` 모두 오류 0.
- `LoadCheck`의 이름이 고정된 `FieldRefAccess`는 Player 262곳과 AUTOTEST 330곳 모두 불일치 0. 런타임에 이름을 결정하는 9곳과 10곳은 이 검사 범위 밖이다.
- `dotnet run --project tools/optimization/JsonPoolCheck/JsonPoolCheck.csproj -c Release` 20,033개 검사에서 오류 0. 중첩, 이스케이프, 중복 키, 혼합 배열 폴백, 풀 설정 및 취소를 포함한다.
- 설치된 `Assembly-CSharp-firstpass.dll`의 원래 JSON 파서를 .NET 8 콘솔에서 호출했다. Arche, DD, HELLO 2026의 전체 DOM에서 순차 파서와 1·2·4 작업 파서가 원래 결과와 같았다. 자료형, 키 및 배열 순서, 값, `Single` 비트를 비교했다.
- 같은 콘솔의 한 번 측정에서 Arche는 1·2·4 작업이 983 / 685 / 900ms, DD는 3,006 / 1,515 / 680ms, HELLO 2026은 207 / 205 / 130ms였다. 2·4 작업에서는 각 차트가 각각 17·33조각으로 나뉘었다. 실행 순서와 GC가 섞인 .NET 8 결과이므로 Unity Mono의 작업 수 선택 근거는 아래 `jsonbench`를 사용한다.
- NTFS 파일 검증을 콘솔에서 시험했다. 그대로 둔 파일은 일치했다. 길이를 유지한 덮어쓰기 뒤 수정 시각을 원복한 파일, 같은 경로에 놓은 대체 파일, 쓰기 핸들이 열려 있는 파일은 모두 거부했다. 디컴파일 원본 `Assembly-CSharp.dll`과 설치 게임의 해당 DLL SHA-256도 동일했다.

## Claude가 돌릴 명령

측정용 DLL은 `bin/PlayerAuto/StutterFix.dll`이다. 아래 `<Arche>`, `<DD>`는 전체 경로로 바꾼다. DD는 `D:/얼불춤 맵 파일/DDONGSSADA3302 asansis remake/level.adofai`를 썼다. Arche는 `D:/얼불춤 맵 파일/Arche` 아래 파일명 끝이 ` FULL.adofai`인 42,350,829바이트 파일을 썼다.

1. `jsonbench orig <Arche>`와 `jsonbench orig <DD>`를 실행한다. `orig`는 4 MiB 이상에서도 원래 MiniJSON과 비교한다. `배경 1/2/4코어`의 시간, 조각 수, `대조 같음`을 확인한다. 순서와 GC 영향을 보려면 반복한다.
2. 각 맵에 대해 아래 묶음을 새 게임에서 실행한다. `false`와 `true`에 같은 나머지 설정을 사용한다. 편집기도 `game`을 `open`으로 바꿔 같은 비교를 한다. `set` 값은 자동 시험 묶음이 끝나면 복원된다.

   ```text
   timeout 300
   set LevelPrefetch false
   loadp audit on
   game <Arche>
   loadp hash
   loadp status
   ```

   `LOADP_TITLE`의 `total_ms`, `read_ms`, `json_wait_ms`, `json_main_ms`와 `LOADP`의 `load_ms`, `read_ms`, `json_wait_ms`, `json_main_ms`, `event_wait_ms`를 비교한다. `read_hit`, `dom_hit`, `event_hit`와 `chunks`로 실제 경로를 확인한다. `LOADP`의 `load_ms`는 `LevelData.LoadLevel` 구간이다. 씬 진입, 장식, 이미지까지 포함한 전체는 자동 시험의 맵 열림 시간이나 기존 프로파일을 쓴다. 같은 진입 방식에서 `loadp hash`의 `sha256`이 같아야 한다.
3. 시간 측정과 다른 판에서 로드 명령 바로 앞에 `loadp evcheck on`을 넣는다. 원래 이벤트가 만들어질 자리에서 준비된 이벤트를 다시 생성해 표본 대조를 한다. 로그에 대조 개수와 `다름 0개`가 있어야 한다. 완전 순차 비교가 필요하면 기준 판에서만 `sfield ParallelDecode.Enabled false`를 쓰고, 같은 게임을 재사용할 경우 `true`로 되돌린다.
4. 파일 대화상자로 직접 큰 맵을 열어서 `entry=editor_pick`을 확인한다. 경로 지정 열기는 `editor_path` 또는 실제 경로를 정하는 `editor_resolved`에서 시작할 수 있다. 맵 선택 화면에서 큰 맵에 1초 머문 뒤 열기와 곧바로 열기를 각각 확인한다. 월드에 `sub1.adofai`가 있으면 첫 시도와 메인으로 건너뛰기를 둘 다 확인한다. `prefetch <경로>`와 `prefetch status`로 준비 여부를 따로 확인할 수 있다.

## 남은 검증과 위험

- 실제 Unity Mono에서 후크 채택, 이벤트 대조, 직렬화 해시, 메인 스레드 대기 시간 개선을 아직 확인하지 않았다. 경로를 얻는 순간과 소비 시점이 가까운 편집기, 준비 전에 이름을 읽는 월드에서는 남은 작업만큼 기다릴 수 있다. 비선택 서브맵의 곡 이름은 기존 조회 경로를 쓴다.
- Arche는 차트 버전 11이어서 `components`의 예전 카메라 속성 변환이 필요하면 원래 자리에서 처리한다. DD는 버전 13이다. 두 맵의 `event_hit`과 기존 `[맵 파일 읽기] 이벤트 …/…개`를 같이 봐야 채택 비율을 알 수 있다. 이벤트 정보 표나 Pro/DLC가 씬 진입 중 바뀌거나 관련 함수에 타 모드 패치가 있으면 준비된 이벤트의 채택률이 낮아질 수 있다.
- 준비가 씬 로딩과 겹치면 Mono 할당 잠금과 GC도 겹친다. 이전 상태 대비 최대 힙과 맵 열기 전체 시간이 좋아졌는지 함께 잰다. 문제가 생기면 `LevelPrefetch=false`로 되돌릴 수 있다.
