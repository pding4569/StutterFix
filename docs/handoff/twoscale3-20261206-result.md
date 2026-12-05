# 두 배율 그리기 3차 결과 (2026-12-06)

작업 폴더: `E:\StutterFixWork\wt-v14prod`  
브랜치: `claude/v3-282port`  
기준 HEAD: `ec7783e60e94d2351e2caadaf06d7cb4b2e8a4fb`

독립 GPU 검사와 패키지/ABI/SHA256 검사는 통과했다. 지정한 PlayerAuto 빌드는 성공했으나 **경고 71개, 오류 0개**여서 작업서의 “경고 오류 없이” 조건은 충족하지 못했다. 게임은 실행하지 않았고, 커밋·푸시도 하지 않았다.

## 변경 내용

Claude가 미리 수정한 네 파일의 변경을 보존했다. 작은 그림 비활성화, 준비 패치 생략, 30초 뒤 큰 그림 반환 제거, 자동 진입 시 기존 아틀라스 요구를 확인했다.

추가로 다음을 보완했다.

- `native/sfnative/twoscale.cpp`
  - 데우기 중에도 `pick`/`spread`를 실행하되 끝에서 분류 두 장을 모두 1로 되돌린다. 첫 프레임의 분류 결과가 두 번째 데우기의 출력을 바꾸지 않는다.
  - 데우기 프레임은 분류 readback과 `Estimate`를 생략한다. 쿼리 kind 3은 `samples`, T0/T1, trial/baseline 집계에서도 제외한다. `enabledScenes`에도 포함하지 않는다.
  - 큰 그림 해제 시 남은 데우기 횟수를 지운다. 첫 생성 실패에는 `AllocationFailed()`의 60초 후퇴를 적용한다.
  - 같은 카메라의 설정 변경으로 자원을 정리해도 첫 준비 기회를 소비했다는 상태를 유지한다. force 0으로 시작한 붙기도 나중에 자동 모드로 바뀌었다고 큰 그림을 만들지 않는다.
  - 곡 중 `BigInit()`은 force 1에서만 허용한다. 메모리 압박/할당 실패 뒤 자동 모드는 다음 붙기까지 쉰다. force 1도 메모리 예산을 확인한다.
  - 셰이더/기본 카메라 자원 초기화 실패도 별도 상태로 기억하여, 60초 후 자동 초기화를 재시도하지 않는다. 정리/새 붙기 또는 시험용 force 1이 복구 경계다.
- `TwoScale.cs`
  - 같은 카메라·RT·크기에서 화질만 바뀌면 `Configure()`만 호출한다. 이전처럼 `Detach()`와 재연결을 거쳐 곡 중 큰 그림을 새로 만들지 않는다.
  - 기존 `SmallImages=false`와 준비 패치 생략을 유지했다.
- `tools/TwoScaleCheck/check.cpp`
  - 작은 그림의 생성·LRU·갱신 기대를 비활성 상태 검사로 바꿨다. 두 내보내기의 존재, 슬롯 0/7 복원, `smallCount=0`, `smallMB=0`, 원본 리소스 최종 참조 0을 검사한다.
  - 첫 Begin, 데우기 두 프레임, 실제 31.1초 자원 유지, force/설정/놓침, 시작 예산 부족, 메모리 압박, 할당 실패 후 재생성 금지 검사를 추가했다.
  - 메모리/할당 주입은 독립 검사 프로세스의 COM 함수표 항목을 일시 교체하고 범위 종료 시 복원한다. 제품에 시험 시계나 시험 내보내기는 추가하지 않았다.
- 통과한 `E:\StutterFixWork\codex-ts-out\native\sfnative.dll`을 저장소 `native/sfnative.dll`로 복사했다.

상태 구조체와 내보내기 ABI는 변경하지 않았다. 작업 시작 전의 다른 미추적 파일은 보존했다. 저장소에 새로 만든 파일은 요청된 이 결과 문서뿐이다.

## 검사 결과

GPU: NVIDIA GeForce RTX 4060 Ti. 창/Present/게임 없이 제품 DLL의 실제 렌더 이벤트를 호출했다.

| 검사 | 결과 및 근거 |
| --- | --- |
| 작은 그림 비활성 | 통과. 내보내기 `sf_ts_texture`/`sf_ts_prepare_texture` 존재, count/MB 0, 원본 참조 0. UNORM 및 BGRA sRGB 입력 검사. |
| 첫 자동 Begin의 선할당 | 통과. 배율 2/4 × RGBA/BGRA UNORM/sRGB 네 형식의 8조건 모두 `resources=42`, force 0 대조군은 35. 아틀라스·깊이·이전 축소본과 뷰 7개 차이. |
| 데우기 출력 바이트 일치 | 통과. 803×607, 8조건 × 2프레임의 최종 출력과 두 중간 복사 모두 `mismatch=0`, `maxRGBA=0`. 첫 프레임 뒤 300ms를 두어 Estimate가 끼어들던 경로도 확인. |
| 데우기 측정 제외 | 통과. 두 쿼리 회수 뒤 `samples=0`, T0/T1=0, `enabledScenes=0`, `fullRatio=1`. 함수표 복원 확인. |
| 31초 이상 쉬기 | 통과. 실제 31.1초 대기 후 자원 수 유지. 제품 Clock 변경 없음. |
| 데우기 중 놓침 | 통과. missed 1, reason 6. 설정 변경과 force 1로도 같은 세션 재시작 안 함. |
| force 0/1 및 설정 변경 | 통과. force 0→자동, 데우기 중 배율 변경으로 자동 아틀라스 생성 횟수 증가 없음. force 1에서는 곡 중 생성/복구 허용. |
| 시작 시 예산 부족 | 통과. 100MB 여유를 주입하여 reason 11, 아틀라스 생성 시도 0. force 1도 예산 우회 안 함. 여유 회복 뒤 자동 켜기 조건을 충족해도 생성 시도 0 유지. |
| 데우기 중 메모리 압박 | 통과. 첫 데우기 뒤 100MB 여유를 주입하면 reason 12, 큰 그림 해제. 여유 회복 후 자동 진입 조건을 충족해도 아틀라스 생성 횟수 유지. force 1 복구 확인. |
| 할당 실패 후 자동 재생성 금지 | 통과. 첫 자동 아틀라스 생성에 E_OUTOFMEMORY 주입, reason 9 및 약 60초 후퇴. 실패 주입을 해제하고 실제 60.2초 기다린 뒤 자동 진입 조건을 충족해도 생성 횟수 유지. force 1 복구 확인. |
| 실제 할당 거절 및 정리 | 통과. 16×13200 카메라로 높이 16384를 넘는 아틀라스 생성 거절, 60초 후퇴와 정리 확인. |
| 기존 가로채기·복사 | 통과. scenes 2, draws 140, copies 4, missed 0. 간접 그리기/다른 대상 왕복/놓침 중단/미지원 대상도 통과. |
| 보통 모드 화질 | 통과. 2560×1600 부드러운 합성 장면 `maxRGBA=1`, MSE 0.0051235, PSNR_RGBA 71.0351dB. 기존 기준 3 유지. |
| 자동 planner | 통과. 부드러운 장면 활성화, 8초 뒤 재측정 쉼 정확히 6프레임, 세밀한 장면 reason 3으로 쉼. |
| 정리·장치 변경·재연결 | 통과. resources/cameraRefs 0, 카메라 참조 전후 1/1, 함수표 복원. 재연결 출력 바이트 일치. |
| C++ 컴파일 | 통과. 제품/독립 검사기 `/W4 /WX`. 전체 네이티브 빌드에는 수정하지 않은 ISPC 코드의 Performance Warning이 출력됨. |
| 관리 패키지 3종 | 통과. Player/Dev/PlayerAuto 내장 네이티브 해시 일치. NativeStatus 152바이트 및 필드 오프셋 확인. AUTOTEST 명령은 PlayerAuto에만 존재. 빌드 경고는 아래 참고. |
| 지정 PlayerAuto 빌드 | 성공, 오류 0 / 경고 71. **경고 0 조건 미충족**. |
| 최종 저장소 DLL의 내장 네이티브 | 통과. 아래 SHA256 세 값 일치. |
| diff 공백 검사 | `git diff --check` 통과. |

메모리 회복 세 경우의 마지막 관찰값은 다음과 같다. T0/frame 값은 이 합성 검사에서 조건 도달을 확인하는 용도다.

| 경우 | reason | fullRatio | T0(ms) | frameMs | 아틀라스 누적 생성 시도 |
| --- | --- | --- | --- | --- | --- |
| 시작 예산 부족 후 | 11 | 0 | 37.4774 | 3.1063 | 0 |
| 데우기 중 압박 후 | 12 | 0 | 16.3548 | 3.4997 | 4 |
| 할당 실패 60.2초 후 | 11 | 0 | 3.0121 | 3.8662 | 6 |

각 경우 자동 진입 조건 도달 전후에 생성 시도가 증가하지 않음을 검사했다. 표의 누적 값에는 앞선 force 1 및 새 붙기의 생성도 포함된다.

## 실행 명령과 증거 파일

아래 지정 명령은 종료 코드 0, 마지막 `PASS TwoScaleCheck`로 끝났다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/build.ps1 -Managed -Run
```

이 실행 중 관리 코드의 화질 변경 재연결 문제를 추가 발견하여 `Tick()`을 수정했다. 네이티브/검사기 소스는 그대로 유지했고, GPU 검사 완료 후 DLL을 복사하고 최종 관리 코드를 다음과 같이 다시 빌드했다.

```powershell
dotnet build StutterFix.csproj -c Release -p:Edition=Player -p:AutoTestBuild=1
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/build.ps1 -Managed -Incremental
```

두 명령도 종료 코드 0이다. 두 번째 명령은 GPU 재실행 없이 관리 패키지 세 종류와 ABI/내장 해시를 다시 확인했다. 갱신된 네이티브 해시도 GPU 검사를 통과한 해시와 같다.

증거 폴더: `E:\StutterFixWork\codex-ts-out`

- `twoscale3-final-build-run.txt`: 전체 빌드·독립 GPU 검사 로그.
- `check.txt`: 최종 GPU 검사 로그, 마지막 `PASS TwoScaleCheck`.
- `twoscale3-final-player-build.txt`: 지정 최종 PlayerAuto 빌드 로그.
- `twoscale3-managed-refresh.txt`: 최종 관리 코드 3종 재빌드 및 패키지 검사.
- `build-Player.txt` / `build-Dev.txt` / `build-PlayerAuto.txt`: 최종 각 빌드 로그. 경고 74 / 95 / 71개, 오류 모두 0개.
- `exports.txt`: 네이티브 내보내기 목록.
- `twoscale3-final-package.json`: 저장소 최종 산출물에서 직접 추출한 해시 및 게임 미실행 확인.

초기 시험기 검증에서는 mode 3의 분류 안정화 대기를 보완했고, COM vptr 교체 방식에서 DXGI 접근위반이 발생하여 함수표 항목 교체·복원 방식으로 바꿨다. 이 수정 뒤 최종 독립 검사는 정상 종료했다. `twoscale3-build-run.txt` 등 초기 시도 로그는 최종 판정 근거로 사용하지 않는다.

## SHA256

다음 세 값은 모두 같다.

1. `E:\StutterFixWork\codex-ts-out\native\sfnative.dll`
2. `E:\StutterFixWork\wt-v14prod\native\sfnative.dll`
3. `E:\StutterFixWork\wt-v14prod\bin\PlayerAuto\StutterFix.dll`의 `StutterFix.sfnative.dll` 리소스

```text
AF68A53CE5457C5AC819AA4CD210E683A430233F64871A9F6DC7DFEA029B6CA5
```

최종 `bin\PlayerAuto\StutterFix.dll` 자체의 SHA256:

```text
8662E9BBFEBED8C036644B012B1C244991AA0E5F6AC391488FF61762F45346CE
```

## 생략한 검사와 남은 위험

- D3D11 디버그 장치 생성에 실패하여 일반 장치(`debug=0`)로 검사했다. 따라서 InfoQueue 기반 경고/오류 검사는 생략됐다. 디버그 레이어 경고 0개를 확인한 결과로 해석하면 안 된다.
- 게임 실행 금지에 따라 Windflower 전체 곡, 21.3초/316.2초 끊김 재현, 실제 화면/Present, 실제 Unity에서 화질 변경 및 카메라 교체는 검사하지 않았다. 관리 코드 변경은 경로 검토·빌드로 확인했고 네이티브의 같은 카메라 설정 변경은 독립 검사로 확인했다.
- 메모리 압박은 예산 조회값 주입, 할당 실패는 E_OUTOFMEMORY 주입과 크기 제한 거절로 검증했다. 실제 시스템 VRAM 고갈·장치 제거·각 셰이더/기본 카메라 초기화 단계의 개별 실패 주입은 수행하지 않았다. 초기화 실패 기억 경로는 코드 검토 범위다.
- 화질 변경으로 큰 그림이 해제되면 자동 모드는 다음 붙기까지 쉰다. 실제 다른 카메라/RT로 새로 붙거나 정리 이벤트 뒤 다시 붙으면 준비를 다시 할 수 있다. 이 경계가 모든 실제 곡 수명과 일치하는지는 게임 검증이 필요하다.
- 최초 GPU 사용 비용을 첫 두 Begin으로 옮긴 동작을 확인했다. 실제 게임에서 이 시점이 반드시 카운트다운 안인지, 드라이버의 모든 최초 비용을 두 프레임에 끝내는지는 확인하지 않았다.
- 화질 증거는 합성 장면 범위다. 모든 맵/장식/셰이더의 시각적 동일성이나 전체 곡 성능 개선을 입증하지 않는다.
- 최종 관리 빌드의 71개 경고는 수정 범위 밖 파일의 CS0618/CS0219/CS0169/CS0649/CS0414 및 참조 버전 충돌 MSB3277 등이다. `TwoScale.cs` 경고는 없었다. 경고를 숨기거나 허용 파일 밖을 수정하지 않았다. 경고 0 조건은 별도 정리가 필요하다.

마지막 확인 시 게임 프로세스는 없었고, 게임 설치 폴더에는 산출물을 복사하지 않았다.
