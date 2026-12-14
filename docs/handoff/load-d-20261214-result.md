# Load D — 타일 효과 컴포넌트 분산

`E:/StutterFixWork/wt-loadD`, `claude/load-d`, 작업 시작 HEAD `1e0b416`. 분산 후보를 기본 꺼짐인 PlayerAuto에 구현했다. 이 작업에서 게임 실행, DLL 설치, 커밋은 하지 않았다. 실제 맵 로딩 단축과 플레이 결과 일치는 아직 확인하지 않았다.

## 병목과 오프라인 계산

- Lost Requiem의 6,359개 프로파일 표본 중 `Internal_AddComponentWithType_Injected` 자체가 3,892개(61.2%)였다. `FfxReuse.Add`는 inclusive 3,945개(62.0%), `ApplyEvent`는 4,285개(67.4%)였다. 두 수치는 네이티브 호출 비용을 포함한다. `MoveDecorations.Decode` 174개, 사전 `TryGetValue` 106개는 inclusive 표본이며 호출별 시간으로 환산하지 않았다. 별도로 이미 처리된 JIT 미리 컴파일은 후보 절감량에서 제외했다. [Lost 프로파일](prof/lost-applyevents.txt)
- Claude의 게임 측정에서 8,000개를 한 오브젝트에 추가한 구간 평균을 합하면 MoveFloor 1,772ms, MoveDecorations 1,485ms다. 50개씩 나눈 기존 측정 4.0–5.5µs/개를 8,000개에 적용하면 32–44ms다. 빈 MonoBehaviour도 1,000개째 25µs에서 8,000개째 343µs로 늘었다. 비활성 상태에도 기울기가 남고 8,000개 재활성화에 982ms가 들었다. Lost의 기존 cold 패스에서 GC가 네 번 발생했으나 GC 시간과 독립적인 리스트 추가 시간은 기존 자료에서 분리할 수 없다. [추가 벤치와 타일별 분포](addbench-20261214.txt), [원래 인수인계](load-d-20261214.md)
- 오프라인에서는 앞선 컴포넌트 하나당 0.045µs를 적용했다. 오브젝트별 비용은 `0.045 × n × (n−1) / 2 µs`다. 기록에 나온 상위 타일을 대상으로 루트에 128개, 자식마다 50개로 나눌 수 있다고 가정하면 기울기 항이 아래처럼 줄어든다. 고정 추가 비용, 자식 생성·삭제, 타입별 분산 가능 비율, GC는 이 계산에서 빠져 있다.

| 맵 | 계산한 타일 | 분산 전 | 분산 가정 | 차이 |
| --- | ---: | ---: | ---: | ---: |
| Lost Requiem | 4 | 3.391초 | 0.024초 | 3.368초 |
| DDONGSSADA | 4 | 1.097초 | 0.016초 | 1.081초 |
| Arche | 2 | 0.098초 | 0.003초 | 0.095초 |

기록의 맵 전체 제곱항은 각각 약 3.6초, 4.4초, 0.46초다. 실제 후보는 세 타입만 분산하며 해당 타일들의 타입별 분포가 없어 실현 가능한 절감량은 미정이다. 늦게 붙이기는 한 오브젝트에 결국 같은 수를 추가하므로 이 비용을 곡 중으로 옮긴다. 체크포인트·초기 스크럽·히트박스 이벤트도 곡 시작 전 효과를 참조하므로 생성 시점은 유지했다.

## 구현과 적용 범위

- `FfxSplit.cs`는 확인한 게임 어셈블리 MVID `fb63caec-cafd-4f16-b465-a2f54fd038b5`에서만 활성화된다. `Config.SplitFloorEffects` 기본값은 꺼짐이다. 기존 효과 재사용이 켜진 커스텀 맵 패스에서 한 타일의 등록 효과가 128개에 이른 뒤 새로 만드는 `ffxMoveFloorPlus`, `ffxMoveDecorationsPlus`, `ffxRecolorFloorPlus`만 자식당 최대 50개로 분산한다. 나머지 효과와 기존 재사용 경로는 타일에 남는다. 활성 `CallMethod`·`AddComponent` 이벤트가 들어 있는 패스에서는 분산을 건너뛴다.
- 세 타입은 자신의 오브젝트를 대상으로 동작하지 않는다. MoveFloor의 `Start`는 자체 스케일 필드만 초기화한다. 세 타입의 Awake에 들어가는 원본 `ffxPlusBase.Awake`와 `SetStartTime`에서 논리 타일을 조회한다. Decode, 등록 목록, 조건·히트박스 연결, 시작 시각 계산은 원래 호출 순서대로 돈다.
- 실제 DLL IL과 디컴파일에서 착지 `scrPlanet.MoveToNextFloor`, 시작·재시작 `scnGame`, 선택 화면 `scnCLS`, 체크포인트 `WaitForStartCo`의 효과 조회를 확인했다. 기존 `FfxReuse`의 등록 순서로 타일 효과를 합친다. 자식 검색은 타일에 속한 효과를 먼저 돌려주고 기존 자식 효과가 이어진다. 체크포인트, 히트·홀드 사운드, 필터, 버터플라이, 트랙터빔, ChangeTrack은 분산 대상에 포함하지 않아 해당 특정 타입 조회에서 원래 타일에 남는다.
- `ApplyEventsToFloors`와 `ResetFloor`의 기존 정리 지점에서 소유 자식을 삭제하고 다음 패스를 만든다. 분산 효과는 재사용 풀에 넣지 않는다. 설정을 끄면 다음 재구성부터 효과가 타일에 붙는다. 현재 맵에 분산 효과가 남아 있으면 끄기·재로딩·`vanilla` 패치 해제를 보류한다. 맵을 닫았거나 분산 없이 재구성한 다음 `Main.Unload`가 기록과 패치를 정리한다. 재생 중 컴포넌트의 정체성이나 게임 상태를 변경하는 즉시 복원은 제공하지 않는다.

## Claude가 게임에서 실행할 시험

1. **cold 성능 A/B.** PlayerAuto에서 기존 `startprobe-cold.txt`를 쓰고 같은 맵마다 새 프로세스에서 아래를 돌린다. A에서 `fxsplit off`, B에서 `fxsplit on`만 바꾼다. Lost Requiem, DDONGSSADA, Arche에서 `[시작시간]`의 `ApplyEventsToFloors`, `[효과 재사용]`의 fresh/reused, `[효과 분산]`의 moved/hosts, 같은 구간의 GC와 착지 프레임을 수집한다. `game` 로그의 고정 2초 대기는 비교에서 뺀다.

   ```text
   fxsplit off
   fxsplit profile off
   ffxreuse on
   auto on
   game <맵 파일 절대 경로>
   fxsplit status
   fxsplit audit
   press
   waitend <곡 길이보다 큰 초>
   fxsplit audit
   quit
   ```

2. **비용 분해.** 별도 A/B에서 `fxsplit profile on`을 `game` 전에 넣는다. `add_ms`는 fresh `AddComponent` 전체, `awake_ms`는 그 안에서 계측한 Awake 합, `decode_ms`와 `list_ms`는 `ApplyEvent`의 Decode와 `plusEffects.Add` 합이다. `add_ms - awake_ms`에는 생성자·엔진·계측 오버헤드가 함께 남는다. 세대별 GC 횟수는 겹칠 수 있으며 시간을 뜻하지 않는다. Dictionary 비용에는 별도 래퍼를 두지 않았으므로 기존 샘플을 참고한다. 처리량 판정에는 계측을 끈 1번을 쓴다.
3. **효과 덤프.** 별도 새 프로세스에서 `fxsplit on`, `ffxreuse on`, `fxsplit verify dump`, `game <경로>`를 실행한다. 모드 폴더의 `fxsplit-candidate.tsv`와 `fxsplit-original.tsv`에 모든 타일의 효과 종류·순번·필드별 해시가 생성된다. `[효과 분산]`에서 moved > 0이고 `[효과 재사용 검증]`에서 비교 효과 수 > 0, 불일치 0이어야 한다. 덤프는 다음 한 패스에서만 찍고, 내부에서 같은 프레임에 원래 적용 경로를 다시 실행하므로 이 판을 시간·완주 측정에 쓰지 않는다. 해시는 기존 비교기의 참조 정규화와 깊이 제한을 따른다.
4. **재생·수명.** 덤프를 끈 별도 판에서 처음부터 완주, 곡 중 `retry`, 실제 체크포인트 재시작, 에디터 `open <경로>` → `select <타일>` → `play` → `stop` → `play`를 A/B로 비교한다. `fxsplit audit`에서 분산판은 effects > 0, max_host_effects ≤ 50, bad_owner/bad_lookup/bad_order = 0을 확인한다. 설정을 끄고 같은 맵을 다시 열거나 맵을 닫은 뒤에는 live_hosts = 0을 확인한다. 이전 맵 효과가 재생되거나 다음 편집·재생에서 자식이 누적되는지, 화면·판정·이벤트 순서와 착지 프레임 지연이 달라지는지 확인한다. `fxcount`는 루트의 물리 컴포넌트 수만 보여주며 자식 수는 `fxsplit audit`에서 확인한다.

## 검증과 남은 위험

- `dotnet build -c Release -p:Edition=Player`와 `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1` 모두 오류 0개였다. 빌드된 DLL의 IL에서 `SplitCommand`가 PlayerAuto에만 있는 것도 확인했다. 추가로 확인한 기본 DEV 빌드는 `AutoTest.cs`에서 오류 8개가 났으며, 시작 HEAD의 소스로 다시 빌드해 같은 8개 오류를 재현했다.
- 게임 DLL은 읽기 전용으로 조사했다. 제네릭 효과 조회는 `GetComponent` 7곳, `GetComponents` 8곳, `TryGetComponent`와 `GetComponentsInChildren` 각 1곳을 확인했다. 세 분산 타입을 직접 조회하는 별도 제네릭 호출은 없었다.
- 분산은 네이티브 오브젝트와 자식 Transform을 더 만든다. 콜드 이득이 있더라도 재시작에서 자식을 다시 만들고, 곡 중 효과 목록을 합치는 배열 비용이 늘 수 있다. 플러그인이 Unity API를 직접 호출해 타일의 물리 컴포넌트나 자식 계층을 보면 다른 결과를 볼 수 있다. 실제 Unity 콜백, 전체 곡의 화면·판정, 타 모드 호환성은 PlayerAuto 시험에서 확인해야 한다.
