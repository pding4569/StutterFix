# Load G 결과 · 2026-12-14

`E:\StutterFixWork\wt-loadG`의 `claude/load-g`에 장식 이동 효과 사전 계산을 구현했다. `PreDecodeMoveDeco` 기본값은 `false`다.

## 변경

- `MoveDecoPreDecode.cs`는 현재 게임 맵의 `LevelData.LoadLevel`이 성공하면 활성 MoveDecorations의 사전 참조와 버전을 메인 스레드에서 기록한다. 최대 4개의 낮은 우선순위 워커가 이벤트 값, 사용 여부, 색상과 태그를 계산한다. 기존 `ParallelDecode`의 워커와 대기 루프는 그대로다. 효과 붙이기는 완료 표시가 있는 항목만 사용하며 워커 완료를 기다리지 않는다.
- `ffxMoveDecorationsPlus.Decode`의 캐시 적중에는 동일한 `LevelEvent` 객체, 동일한 `data`·`disabled` 객체와 일치하는 두 버전이 필요하다. 미완료, 사전 변경, 예상 밖 자료형은 원래 Decode로 진행한다. `tileSize`, `crotchet`, 장식 관리자와 효과의 태그 목록 접근은 원래 호출 시점에 처리한다. 태그는 원래 순서로 기존 목록에 추가하며 빈 태그의 `NO TAG`도 유지한다.
- 첫 효과 붙이기 뒤 추가 작업을 중단한다. 새 맵 열기, 로드 실패, 해당 게임 장면 파괴, 설정 해제 및 모드 내리기 때 캐시를 비운다. `fxsplit verify dump`의 원본 재실행 중에는 `FfxReuse.Verifying`으로 캐시를 우회한다.
- 설치된 `Assembly-CSharp`의 모듈 ID, Mono 사전의 변경 버전, 로드 시점의 관련 Harmony 패치를 확인한다. 확인 대상 게임 빌드가 바뀌거나 관련 함수에 다른 Harmony 소유자의 패치가 있으면 원래 경로를 사용한다.

## 이번 검증

| 항목 | 결과 |
|---|---|
| `dotnet build -c Release -p:Edition=Player` | 오류 0, 경고 93 |
| `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` | 오류 0, 경고 74 |
| 설치본 정적 대조 | Decode 필드 대입 41개와 순서, 데이터 키 22개, 비활성 키 19개, 태그 `AddRange` 확인 |
| Mono 및 색상 함수 확인 | 설치된 `mscorlib`에서 기존 키 덮어쓰기·삭제·Clear의 `_version` 변화 확인. `HexToColor`는 문자열 파싱과 관리형 색상 값 생성만 사용 |

게임 실행, DLL 설치, 커밋은 수행하지 않았다. 여섯 맵의 효과 일치 여부와 로딩 시간은 게임에서 확인해야 한다.

## Claude가 실행할 시험

PlayerAuto의 모드 폴더에서 `autotest.txt`에 아래 명령을 한 줄씩 넣는다. DD, Arche FULL, Lost Requiem, HELLO, PLUM, Windflower마다 동일한 차트 파일을 정해 두 시험에 쓴다.

**효과 비교**

```text
set PreDecodeMoveDeco true
ffxreuse on
fxsplit on
fxsplit profile off
fxsplit verify off
fxsplit verify dump
game <맵 파일 절대 경로>
quit
```

각 맵에서 `[Load G] pass`의 `hits > 0`을 확인한다. `[효과 재사용 검증]`의 효과 비교 수가 양수이고 불일치가 0이어야 한다. `fxsplit-candidate.tsv`와 `fxsplit-original.tsv`는 같은 실행의 쌍으로 맵별 보관한다. 에디터에서도 `game` 대신 `open <맵 파일 절대 경로>`로 열어 적중을 확인한 뒤, 캐시에 들어간 장식 이동 이벤트의 값과 속성 활성 여부를 직접 수정하고 다시 효과를 붙인다. 해당 패스의 `changed` 증가와 새 덤프의 불일치 0을 확인한다.

**cold 로딩 시간 A/B**

모드 폴더에 `startprobe-cold.txt`를 두고 맵별로 새 프로세스에서 A/B를 반복한다. 같은 이미지 캐시 조건, 그래픽 설정과 모드 목록을 사용한다. B는 첫 줄만 `set PreDecodeMoveDeco true`로 바꾼다.

```text
set PreDecodeMoveDeco false
ffxreuse on
fxsplit on
fxsplit profile off
fxsplit verify off
game <맵 파일 절대 경로>
quit
```

`[시작시간]`의 `LevelData.LoadLevel`과 `scnGame.ApplyEventsToFloors`를 각각 비교하고 `scnGame.LoadLevel` 및 전체 맵 열기 시간도 같이 기록한다. `game` 로그의 고정 2초 대기를 제외한다. B의 `kickoff_ms`, `hits`, `unpublished`, `changed`를 같이 남긴다. 덤프 회차는 성능 집계에서 제외한다.

## 남은 위험

- 워커를 기다리는 단계는 없지만, 준비 목록과 사전 버전을 기록하는 비용은 `LevelData.LoadLevel`에 포함된다. 워커의 CPU·할당 경쟁과 맵당 캐시의 메모리 증가도 실측이 필요하다. 이득은 두 로딩 단계와 전체 맵 열기 시간을 함께 보고 판정한다.
- 워커가 사전을 읽는 사이 게임 메인 스레드에서 사전이 바뀌면 로드 때 찍은 버전과 달라지므로 결과를 쓰지 않는다. 지원 범위는 확인한 게임의 사전 구현과 메인 스레드 편집 경로다. 다른 모드가 게임 스레드 밖에서 해당 사전을 직접 고치는 경우는 검증하지 않았다.
- 덤프는 기존 비교기의 참조 정규화와 필드 해시를 사용한다. 실제 게임에서 적중한 효과가 확인되고 여섯 맵 모두 불일치 0과 로딩 성능이 확인될 때까지 기본값은 꺼짐으로 둔다.
