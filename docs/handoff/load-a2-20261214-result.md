# Arche 장식 생성 후보와 검증 명령 (2026-12-14)

작업은 `E:/StutterFixWork/wt-loadA`의 `claude/load-a`에서 했다. Player와 PlayerAuto Release 빌드가 각각 오류 0개로 통과했다. Arche에서 줄어든 시간과 장식 상태 일치는 실측 대기 중이다. 새 설정 `DecoLoadBlend`, `DecoLoadPipeline`은 둘 다 기본 `false`다.

## 바꾼 것과 근거

- `DecoLoadBlend`는 장식 생성 중 `BlendModeEffect.SetMaterialProperties`에서 같은 리소스의 셰이더 탐색 결과를 재사용한다. 게임 내장 Sprite/Mesh 확장에서는 재사용 가능한 재질 슬롯 목록으로 기존 배열 할당을 줄인다. 참조 Unity DLL의 IL에서 `SetSharedMaterials(List<Material>)`와 `sharedMaterials` setter가 같은 엔진 `SetMaterialArray`에 도달하는 것을 확인했다. 패치 대상 게임 DLL의 호출 위치는 셰이더 존재 확인 1개, 조회 2개, 재질 설정 1개다. 개수가 다르면 게임 경로를 사용한다.
- 장식별 재질 생성과 소유권은 유지한다. `scrVisualDecoration`은 `SetBlendMode`, `SetSprite`, 반복·색·텍스처 설정에서 재질을 직접 수정한다. 초기 값이 같아도 공유 재질에 쓰면 다른 장식의 값이 바뀔 수 있다. `CreateWithShader` 자체를 줄였다는 근거는 없다.
- `DecoLoadPipeline`은 기존 `DecoBatch`가 묶던 이미지 구간을 최대 2,048개씩 나눈다. 한 묶음의 활성화가 끝나면 같은 구간의 다음 묶음을 미리 요청한다. 현재 장식들의 `Setup`과 다음 묶음의 복제 준비를 겹치는 경로다. 활성화는 기존 순회가 해당 묶음에 도달할 때 허용한다. 텍스트 등 다른 프리팹을 가로질러 미리 요청하지 않는다. Unity의 활성화 게이트는 메인 스레드 통합과 `Awake`를 보류한다. [Unity AsyncInstantiateOperation](https://docs.unity3d.com/ja/current/ScriptReference/AsyncInstantiateOperation.html)
- 재로딩 메서드가 끝나거나 `Main.Unload`가 호출되면 남은 복제 요청을 취소하고 사용하지 않은 복제본과 셰이더·슬롯 참조를 정리한다. `DecoBatch=false`는 비교용 동기 복제 경로를 선택한다. 기본 `DecoBatch=true`는 기존 묶음 복제를 사용한다. `ImagePrefetch`의 텍스처 처리에는 변경이 없다.
- 기존 표본에서 `DecoBatch.Instantiate` 2,469/7,370, `scrDecoration.Setup` 3,495/7,370, `Material.CreateWithShader` 326/7,370이다. `InitializeComponentExtension` 807, `Awake` 616, `SetMaterialProperties` 545 표본은 호출 관계가 겹치므로 더해서 절감량으로 볼 수 없다. [기존 프로파일](prof/arche-deco.txt)
- 디스크의 Arche FULL 장식 배열은 28,835개였다. 이미지 28,828개와 텍스트 7개였고, 이미지에 명시 `blendMode`나 `prefab:`가 없었다. 파일 순서상 이미지 구간은 8개, 최장 22,938개이며 2,048개 한도라면 20묶음이다. 게임의 실제 생성 수·스킵·대기는 아래 로그로 확인해야 한다.

## Claude가 돌릴 상태 비교

`bin/PlayerAuto/StutterFix.dll`에서 `autotest.txt`에 아래 명령을 사용한다. `game` 인수는 장식 28,835개가 들어 있는 FULL 맵의 실제 경로다. 동일 설정·이미지 캐시 상태를 유지하고 AutoTest의 `set`으로 세 설정만 전환한다. 각 `decoload check`가 성공해야 다음 단계로 진행한다. `decoload compare`는 첫 불일치 행을 보여 주고 시험을 실패시킨다.

```text
timeout 600
set DecoBatch false
set DecoLoadBlend false
set DecoLoadPipeline false
decoload dump sync-a
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
decoload check
decoload dump sync-b
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
decoload check
decoload compare sync-a sync-b
set DecoBatch true
decoload dump batch
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
decoload check
decoload compare sync-a batch
set DecoLoadBlend true
decoload dump blend
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
decoload check
decoload compare batch blend
set DecoLoadBlend false
set DecoLoadPipeline true
decoload dump pipeline
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
decoload check
decoload compare batch pipeline
set DecoLoadBlend true
decoload dump combined
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
decoload check
decoload compare sync-a combined
quit
```

출력은 모드 폴더의 `decoload-*.tsv`와 `DECOLOAD_HASH` 로그다. 초기 생성 메서드 반환 시점에 매니저 장식 목록 순서, 전체 자식 계층·형제 순서, 변환, 장식 및 블렌드 스크립트 필드, 렌더러 상태, 재질 슬롯과 공유 관계, 셰이더 속성 및 키워드, 선언된 속성의 프로퍼티 블록, 태그·텍스처·히트박스 역색인을 기록한다. SHA-256으로 행과 전체 파일을 비교한다. `list` 행 번호는 매니저 장식 인덱스, `sibling` 행 번호는 매니저 직속 자식 인덱스다.

## 속도와 남은 위험

- 시간 시험에서는 `decoload dump <이름>`을 `decoload time <이름>`으로 바꾸고 `compare`를 뺀다. `DecoBatch=true`를 고정하고 기본 묶음, Blend 단독, Pipeline 단독, 둘 다 켠 조합을 캐시 조건별로 교차 반복한다. `DECOLOAD_TIME`의 `count`, `ms`, `wait_ms`, `batches`, `ahead`, `ready`, `leftovers`, `blend_hits`, `blend_writes`를 확인한다. 후보가 실행된 회차에서 `blend_hits`·`blend_writes` 또는 `ahead`가 0이면 해당 경로의 절감 근거로 쓰기 어렵다. `wait_ms`에는 메인 스레드 통합도 들어갈 수 있으므로 워커 대기나 GPU 대기로 해석하지 않는다. 기존 `startprobe-cold.txt` 계측을 함께 쓰면 전체 맵 열기에서 해당 구간을 다시 확인할 수 있다.
- 메인 스레드 통합의 비중이 높거나 복제 준비가 텍스처 워커와 경쟁하면 복제 요청 수 증가로 느려질 수 있다. 배치 단위 변경은 이미 활성화된 형제 수를 바꿀 수 있다. 전체 장식 해시와 대기·전체 시간이 함께 통과할 때까지 기본값을 유지한다.
- 덤프는 텍스처 참조와 메타데이터, 선언된 셰이더 속성, 생성 직후 상태를 비교한다. 텍스처 픽셀, 셰이더 미선언 블록 값, 이후 `Start`와 곡 진행, 타 모드 콜백 순서는 별도 검증 범위다. Arche의 기본 블렌드에 더해 명시 블렌드·마스크·메시 반복이 있는 맵에서도 검증할 가치가 있다.

## 빌드

```powershell
dotnet build -c Release -p:Edition=Player
dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1
```

Player 경고 93개, PlayerAuto 경고 74개다. 두 빌드 모두 오류는 0개다. IL에서 `DecoLoadAudit`가 PlayerAuto에만 들어간 것도 확인했다. 게임 실행, DLL 설치, 커밋은 하지 않았다.
