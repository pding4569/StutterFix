# 두 배율 그리기 독립 시험

게임·창·Present 없이 제품 `sfnative.dll`의 이벤트를 직접 호출한다. 게임 실행 중에는 1분마다 종료 여부를 확인한다. `idle-build.py`는 빌드 중에도 0.1초마다 확인하고 게임이 시작되면 자기 빌드 프로세스 트리만 중단한 뒤 다시 기다린다. GPU 시험은 프레임 경계에서 게임 시작을 발견하면 종료 코드 2로 중단하고, 빌드 스크립트가 대기 후 재시도한다. 게임은 실행·종료하지 않는다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/build.ps1 -Managed -Run
```

기본 출력은 `E:\StutterFixWork\codex-ts-out`이다. `-Out`으로 바꿀 수 있다. MSVC·Windows SDK·ISPC 위치는 스크립트 앞부분에 있다. `-Incremental`은 앞서 전체 빌드한 출력에 두 배율 코드만 다시 컴파일해 연결한다. 최종 배포 확인에는 전체 빌드를 사용한다.

- `native/sfnative.dll`: 기존 네이티브 빌드 스크립트를 별도 작업 폴더로 실행한 결과
- `Player`, `Dev`, `PlayerAuto`: 새 네이티브를 실제로 내장한 세 편집판 (`-Managed`)
- `TwoScaleCheck.exe`, `check.txt`: GPU 시험 실행 파일과 결과 (`-Run`)
- `exports.txt`: 내보내기 이름·번호

`slots.c`는 설치된 SDK의 `ID3D11DeviceContextVtbl` 오프셋으로 PSSetShaderResources(8)를 포함한 13개 함수 번호를 컴파일 시 확인한다. 셰이더 9개는 fxc로 사전 컴파일하며 제품 두 배율 코드는 D3DCompile을 호출하지 않는다. 제품 DLL의 다른 기존 기능은 여전히 d3dcompiler를 사용할 수 있다.

관리 코드만 별도로 빌드할 때도 `-o`와 `-p:IntermediateOutputPath=...`를 분리하고 `-p:SfNativePath=E:\StutterFixWork\codex-ts-out\native\sfnative.dll`을 전달해야 이번 네이티브가 내장된다. 기본 경로 `native/sfnative.dll`은 기존 빌드·배포 흐름을 위해 유지했다.

GPU 시험은 원본 해상도 모드의 바이트 일치, 7종 그리기, 중간 복사 2종, 렌더 대상 왕복, 네 가지 UNORM/sRGB 형식과 홀수 크기, 정리 참조 수, 함수표 놓침 중단, 미지원 대상 우회, 자동 켜짐·휴식·8초 재측정, 보통 모드의 `maxRGBA <= 3`, 다른 장치 재연결을 확인한다. 하나라도 실패하면 종료 코드 1이다.

작은 그림 추가 시험은 mode 2 바이트 일치, 축소본 적용, 알파 가중 평균, 10개 UNORM/sRGB 형식과 typeless 자원의 sRGB 뷰, 원본 참조 미보유, SRV·리소스 주소 재사용 표식 모사, 준비/정리 순서, 슬롯 0/7 및 중간 compose·대상 전환 뒤 원본 복원, 64MiB LRU, 300프레임 만료, 2초 갱신, 한 프레임 한 장/큰 그림 두 프레임 한 장을 확인한다. `twoscale_budget.h`의 실제 내부 판단 함수에 흉내 값을 넣어 400/200/600MiB 경계와 미지원·언더플로·오버플로도 검사한다. 높이 제한을 넘는 아틀라스로 실제 할당 실패와 60초 후퇴를 확인한다.

`package/PackageCheck`는 세 관리 DLL의 내장 네이티브 SHA256, 상태 ABI(v2, 152바이트), AUTOTEST 명령 포함 범위를 따로 확인한다. `sf_ts_prepare_texture`는 준비 때 살아 있는 리소스에 수명 표식을 붙이는 제품 API이며, 곡 중 `sf_ts_texture`는 약한 주소를 역참조하지 않고 비율만 갱신한다. 렌더 큐 정리가 새 준비의 등록을 지우지 않도록 약한 등록 메타데이터(최대 8192개)는 정리 이벤트를 건너 유지한다. 원본 COM 참조는 보유하지 않는다.

다음 두 검사는 게임을 실행하지 않는다. 내장 갱신 시험은 출력 아래 시험용 DLL 복사본의 내용만 바꾸고 같은 설정으로 다시 빌드하여 새 내용이 실제로 내장되는지 확인한다.

```powershell
py -3 tools/TwoScaleCheck/guard-check.py E:/StutterFixWork/codex-ts-out
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/resource-check.ps1
```

실제 Unity 카메라·Ctrl+F5 수명 및 실제 곡의 화질·성능은 게임 시험이 필요하다. 모든 축소를 강제하는 mode 3의 홀수 크기 가장자리 오차와 색 공간을 구별하기 위해 색 공간 비교는 804×608에서 한다. 원본 모드 홀수 크기 바이트 검사와 보통 모드의 전체 화면 `maxRGBA <= 3` 기준은 유지한다.
