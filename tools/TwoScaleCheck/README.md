# 두 배율 그리기 독립 시험

게임·창·Present 없이 제품 `sfnative.dll`의 이벤트를 직접 호출한다. 게임 실행 중에는 1분마다 종료 여부를 확인한다. 시험 도중 게임이 시작되면 실패 종료한다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/build.ps1 -Managed -Run
```

기본 출력은 `E:\StutterFixWork\codex-ts-out`이다. `-Out`으로 바꿀 수 있다. MSVC·Windows SDK·ISPC 위치는 스크립트 앞부분에 있다. `-Incremental`은 앞서 전체 빌드한 출력에 두 배율 코드만 다시 컴파일해 연결한다. 최종 배포 확인에는 전체 빌드를 사용한다.

- `native/sfnative.dll`: 기존 네이티브 빌드 스크립트를 별도 작업 폴더로 실행한 결과
- `Player`, `Dev`, `PlayerAuto`: 새 네이티브를 실제로 내장한 세 편집판 (`-Managed`)
- `TwoScaleCheck.exe`, `check.txt`: GPU 시험 실행 파일과 결과 (`-Run`)
- `exports.txt`: 내보내기 이름·번호

`slots.c`는 설치된 SDK의 `ID3D11DeviceContextVtbl` 오프셋으로 가로채는 12개 함수 번호를 컴파일 시 확인한다. 셰이더 8개는 fxc로 사전 컴파일하며 제품 두 배율 코드는 D3DCompile을 호출하지 않는다. 제품 DLL의 다른 기존 기능은 여전히 d3dcompiler를 사용할 수 있다.

관리 코드만 별도로 빌드할 때도 `-o`와 `-p:IntermediateOutputPath=...`를 분리하고 `-p:SfNativePath=E:\StutterFixWork\codex-ts-out\native\sfnative.dll`을 전달해야 이번 네이티브가 내장된다. 기본 경로 `native/sfnative.dll`은 기존 빌드·배포 흐름을 위해 유지했다.

GPU 시험은 원본 해상도 모드의 바이트 일치, 7종 그리기, 중간 복사 2종, 렌더 대상 왕복, 네 가지 UNORM/sRGB 형식과 홀수 크기, 정리 참조 수, 함수표 놓침 중단, 미지원 대상 우회, 자동 켜짐·휴식·8초 재측정, 보통 모드의 `maxRGBA <= 3`, 다른 장치 재연결을 확인한다. 하나라도 실패하면 종료 코드 1이다.

`package/PackageCheck`는 세 관리 DLL의 내장 네이티브 SHA256, 상태 ABI(128바이트), AUTOTEST 명령 포함 범위를 따로 확인한다. 실제 Unity 카메라·Ctrl+F5 수명 및 실제 곡의 화질·성능은 게임 시험이 필요하다.
