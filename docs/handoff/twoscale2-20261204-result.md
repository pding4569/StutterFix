# 두 배율 그리기 2차 구현·독립 시험 결과

작업 폴더: `E:\StutterFixWork\wt-v14prod`, 확인한 기준 HEAD `6e08894`, 브랜치 `claude/v3-282port`.

1번은 Claude 구현을 확인만 했다. 2번 작은 그림, 2.5 비디오 메모리 검사, 3번 빌드·시험·보고를 구현했다. 최종 전체 네이티브 빌드, Player/Dev/PlayerAuto 빌드, 패키지 검사, 독립 GPU 시험과 내장 리소스 증분 갱신 시험이 모두 종료 코드 0으로 완료됐다. 아래 시험 범위에 한정한 결과다. 실제 곡의 FPS·화질 개선은 측정하지 않았다.

게임 실행·조작·종료, 설치, 커밋·푸시는 하지 않았다. `TwoResProbe.cs`, `tools/vrsprobe`, 저장소의 `native/sfnative.dll`은 변경하지 않았다. `bin/PlayerAuto`에 출력하지 않았고, 모든 새 빌드 출력은 `E:\StutterFixWork\codex-ts-out` 아래에 뒀다. 기존 미추적 파일은 보존했다.

## 1번 확인

- `pick`: 원래 칸은 `tErr` 초과 시 1, 세 배 초과 시 1|4. 축소본은 굴곡·시간 변화 초과 시 1|4. probe는 2.
- `spread`: 자기 칸의 비영 값과 이웃의 4 비트만 확장한다.
- 네 프레임 판정 이력은 `old & 5`와 확장 전 `tRaw → tHistory` 복사로 4 비트를 보존한다.
- 관리 코드 설정은 보통 `3/9/8`, 속도 우선 `5/15/12`, strong 3, probe 32, dilate 1이다. 이 규칙과 설정은 수정하지 않았다.

## 구현

### 비디오 메모리

렌더 스레드에서 최대 1초에 한 번 Adapter3의 LOCAL 예산을 읽는다. 큰 자원 생성 전에는 필요한 크기+400MiB 여유를 요구한다. 필요량은 아틀라스, 최대 8바이트 깊이, 이전 축소본, 작은 그림 64MiB 예약분을 보수적으로 포함한다.

켜짐 또는 큰 자원 보유 중 여유가 200MiB 미만이면 즉시 쉬고 아틀라스·깊이·이전 축소본·작은 그림을 반환한다. 이후 진입에는 600MiB 이상과 필요량+400MiB 조건을 모두 적용한다. Adapter3/조회 미지원이면 기존 방식으로 진행한다. 강제 켬도 이 검사를 우회하지 않는다. 활성화 직전 할당 실패는 부분 생성한 큰 자원을 반환하고 60초 물러나며, 다음 프레임의 카메라 초기화가 이 후퇴를 취소하지 않게 했다.

새 이유 번호는 11=진입 예산 부족, 12=메모리 압박 뒤 회복 대기다. `twoscale status`에 여유 MiB(-1=확인 불가), 작은 그림 수·MiB, 회복 대기 값을 추가했다. 상태 ABI는 v2, 152바이트다.

### 작은 그림과 수명

- 축소본에서만 슬롯 0~7의 SRV를 1/4 그림으로 바꾼다. RGBA/BGRA/BC1/BC3/BC7 UNORM·sRGB, 단일 밉·배열·샘플, 두 축 512 이상, RTV/UAV/DSV 바인드 없음, 비율 0.6 이상을 확인한다. typeless 자원은 해당 typed SRV의 색 공간을 따른다.
- 첫 축소와 이후 모든 밉을 알파 가중 평균으로 만든다. sRGB SRV에서 선형화해 읽고 sRGB RTV로 다시 인코딩한다. 제품에서 실시간 셰이더 컴파일을 하지 않는다.
- 한 프레임 한 장, 원본 2048² 초과는 두 프레임 한 장으로 제한한다. 밉의 픽셀 바이트 합계 64MiB를 넘기기 전에 LRU를 반환한다. 미사용 300프레임 만료, 사용 중 약 2초 간격 갱신, 기존 30초 휴식 반환 경로와 정리 이벤트에도 연결했다.
- 원본 SRV·리소스는 캐시에 AddRef하지 않는다. 작은 그림을 묶는 draw 동안만 원본 슬롯을 임시로 보호하고, draw가 돌아오기 전에 복원·해제한다. 따라서 장면 끝, 중간 compose, 다른 대상 전환뿐 아니라 draw 직후의 PSGetShaderResources도 원본을 본다. 뷰포트의 번갈아 그리기는 유지했다.
- SRV와 리소스 각각에 PrivateData 수명 표식을 사용한다. 비율 API는 오래된 포인터를 역참조하지 않는다. 이를 위해 준비 시점의 살아 있는 포인터에만 표식을 붙이는 제품 API `sf_ts_prepare_texture`를 추가했다. `sf_ts_texture`는 그 등록의 비율만 갱신하며, 0 이하·비유한 값은 후보에서 제외한다.
- 준비는 메인 스레드, 정리는 렌더 큐에서 실행되므로 약한 등록 메타데이터는 정리 이벤트를 건너 유지한다. 이미 끝난 새 준비의 등록을 이전 정리가 지우지 않게 하기 위한 것이다. 최대 8192개이며 COM 참조는 없다. 작은 그림 GPU 자원은 정리 때 모두 반환한다. 재생 준비 때마다 새 표식을 붙이므로 주소 재사용을 구분한다.

`TwoScale.cs`는 ApplyEventsToFloors/ResetDecorations 준비 시 이미지 장식의 포인터를 모은다. 글자·파티클 등 다른 장식 종류는 제외한다. 켜진 재생 경로는 한 프레임 장식 48개를 살펴 보이는 SpriteRenderer의 비율 최솟값을 그림별로 모으고, 한 바퀴마다 전송한다. 반복 배율과 lossyScale 계산은 지시한 식을 따른다. 리스트·사전 삽입과 포인터 취득은 준비 경로에만 있다.

카메라 포인터도 준비/비재생 시에만 얻도록 바꿨다. 재생 도중 카메라 RT가 바뀌면 다음 준비까지 연결을 보류한다. 곡 중 새로운 그림을 발견해도 포인터를 동기 취득하지 않는다. 관리 코드의 실제 Unity 할당량은 별도로 프로파일하지 않았다.

### 빌드와 게임 대기

`StutterFix.csproj`의 CoreCompile 추가 입력에 `$(SfNativePath)`를 넣었다. 네이티브만 다시 빌드한 경우에도 내장 파일이 갱신된다.

빌드 스크립트는 게임 실행 중 1분마다 기다린다. `idle-build.py`는 빌드 도중에도 0.1초마다 확인하며, 게임이 시작되면 자신이 시작한 빌드 프로세스 트리만 중단하고 종료 후 재시도한다. GPU 시험은 매 프레임 직전에 확인하고 게임이 시작되면 종료 코드 2로 중단하여 대기 후 재시도한다. 빌드 자식 프로세스 출력도 명시적으로 전달해 검사 로그가 비지 않게 했다.

## 시험 결과

장치: NVIDIA GeForce RTX 4060 Ti, 창·Present 없는 D3D11 하드웨어 장치. 디버그 레이어 생성은 성공하지 않아 `debug=0`으로 실행했다.

| 검사 | 최종 결과 |
|---|---|
| 작은 그림 사용 mode 2 | 803×607, 바이트 불일치 0, maxRGBA 0 |
| 원본/중간 CopyResource·CopySubresourceRegion/대상 왕복 | 모두 바이트 불일치 0 |
| 작은 그림 축소본 적용·알파 가중 | 원본 모드 일치 유지, 강제 축소 결과 변화와 투명 빨강 제외 확인 |
| 10개 UNORM/sRGB 형식 색 공간 | 804×608, 모두 maxRGBA 0; 각 형식 mode 2 바이트 일치 |
| typeless+sRGB, 후보 제외, 비율 0.6 경계 | 통과 |
| 동시 후보 생성 제한 | 보통 한 프레임 한 장, 4096² 두 프레임 한 장 통과 |
| 64MiB LRU | 4096² 원본의 SRV 16개 중 작은 그림 12개, 63.999985MiB; 재생성도 한도 유지 |
| SRV·리소스 주소 재사용 | 동일 주소에서 PrivateData를 없애는 모사 통과; 옛 ratio 재송신만으로 재허용하지 않고 새 준비 필요 |
| 준비 등록 뒤 렌더 큐 정리 | 새 준비 등록 보존 통과 |
| 2초 갱신·300프레임 만료 | 원본 내용 갱신 반영, 만료 뒤 작은 그림 0개 |
| 원본 참조·슬롯 복원 | 캐시 활성 상태에서도 원본 Release 결과 0; 슬롯 0/7은 draw·장면 끝에 원본 |
| 정리·장치 재연결 | resources=0, cameraRefs=0, 카메라 참조 전후 1/1, 함수표 복원 |
| 메모리 판단 내부 함수 | 미지원, 필요량+400, 200 압박, 600 회복, underflow/overflow 경계 통과 |
| 실제 아틀라스 할당 실패 | 유효한 16×13200 카메라/높이 제한 초과 아틀라스, 60초 후퇴 및 정리 통과 |
| 기존 독립 시험 | 7종 그리기, 함수표 놓침 중단, 미지원 대상, 홀수 크기·4형식, 자동 켬/휴식/8초 재측정 모두 통과 |
| 보통 모드 전체 화면 | maxRGBA=1, MSE=0.0051299, PSNR_RGBA=71.0297dB; 기준 maxRGBA≤3 유지 |
| 빌드 보호 장치 | CPU 전용 가상 게임 상태로 대기·자기 트리 중단·재시도·공백 경로·무관한 프로세스 보존 통과 |
| DLL만 바꾼 증분 내장 | 시험용 복사본에만 바이트 추가 후 동일 빌드 설정으로 재빌드, 새 SHA256 내장 확인 |

최종 전체 네이티브와 세 관리 DLL의 내장 네이티브 SHA256:

`933F04413D3D5A30C79AC8BEEAEE241562F3EFAB4D9F6DB743D8DBB1664A37EA`

Player/Dev/PlayerAuto 빌드 오류는 각각 0개다. 기존 경고 74/95/71개와 ISPC 성능 경고는 남아 있다. 네이티브 두 배율 C++ 및 독립 검사 컴파일은 `/W4 /WX`로 통과했다. 패키지 검사는 세 편집판의 내장 SHA256, 152바이트 ABI, PlayerAuto만 AUTOTEST 명령 포함을 확인했다.

## 근거와 재현

- [최종 전체 빌드·패키지·GPU 시험](../../../codex-ts-out/twoscale2-final.txt): 종료 코드 0, `PASS TwoScaleCheck`.
- [GPU 결과](../../../codex-ts-out/check.txt), [내보내기](../../../codex-ts-out/exports.txt).
- [Player 빌드](../../../codex-ts-out/build-Player.txt), [Dev 빌드](../../../codex-ts-out/build-Dev.txt), [PlayerAuto 빌드](../../../codex-ts-out/build-PlayerAuto.txt).
- [DLL 내용만 변경한 내장 시험](../../../codex-ts-out/twoscale2-resource-check.txt), 시험 출력 `resource-fixture/first-build.txt`, `second-build.txt`. 시험 복사본의 수정 후 네이티브 SHA256은 `E173D7CABD9852A60E067C63EA49B78C0B2B6FB2285A9864CF806F76D0EEE5DE`이며 제품 DLL은 변경하지 않았다.
- [빌드 보호 장치 시험](../../../codex-ts-out/twoscale2-guard-check.txt). 실제 게임을 시작한 시험이 아니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/build.ps1 -Managed -Run
py -3 tools/TwoScaleCheck/guard-check.py E:/StutterFixWork/codex-ts-out
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/resource-check.ps1
```

관리 코드만 별도로 빌드할 때도 `-p:SfNativePath=E:/StutterFixWork/codex-ts-out/native/sfnative.dll`과 외부 출력/중간 경로를 전달해야 한다. 저장소 기본 네이티브 파일을 이번 결과로 덮어쓰지 않았다.

## 확인 한계

실제 DD·Windflower 재생, FPS, VRAM 압박 상황의 게임 동작, Unity 준비 패치 실행 순서, 실제 관리 할당 프로파일, 에디터/카메라/장치 재생성·Ctrl+F5는 게임 실행 금지에 따라 미검증이다. 메모리 경계는 제품 내부 함수의 흉내 값으로 확인했으며 실제 VRAM을 인위적으로 고갈시키지 않았다. 30초 휴식 반환은 구현 경로를 확인했으나 별도의 30초 GPU 시나리오로 측정하지 않았다. D3D11 디버그 메시지 검사는 미실시다.

추가 시험 도중 강제 전체 축소인 mode 3의 803×607 sRGB 대상에서 전체 화면 maxRGBA=25를 관측했다. 첫 픽셀·중앙은 같았고 804×608에서는 10형식 모두 차이 0이었다. 색 공간 검사는 4로 나누어지는 크기에서 분리했고, 홀수 크기의 원본 모드 바이트 검사와 보통 모드 전체 화면 기준은 유지했다. 이 강제 축소 진단의 오차 원인과 실제 곡 영향은 확정하지 않았으며, 화질 통과 결과에 포함하지 않았다.

독립 시험의 보통 모드 maxRGBA≤3와 원본 모드 바이트 일치를 실제 모든 곡·효과의 화질 보장이나 FPS 이득으로 확대하지 않는다. 기능 기본값은 기존처럼 꺼짐이다.
