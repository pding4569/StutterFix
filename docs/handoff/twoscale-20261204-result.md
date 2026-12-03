# 두 배율 그리기 제품 이식 결과

작업 폴더: `E:\StutterFixWork\wt-v14prod`. 게임 실행·조작·종료, 설치, 커밋·푸시는 하지 않았다. `TwoResProbe.cs`, `tools/vrsprobe`는 읽기만 했으며, 해당 경로의 동시 변경은 Claude 작업이다.

구현, 전체 네이티브·세 편집판 빌드, 패키지 검사, 최종 제품 DLL의 독립 GPU 시험을 모두 마쳤다. 최종 독립 시험 종료 코드 0, `PASS TwoScaleCheck`.

## 구현

- `native/sfnative/twoscale.cpp`, `twoscale_core.inl`, `twoscale.h`: 렌더 이벤트 0 시작 / 1 끝 / 2 정리, 설정·상태 API, 장치·카메라 수명, 대상 검사, 장면 구간 한정 함수표 복제, 일반·인스턴스·간접·DrawAuto 7종, GrabPass 복사, 자동 켜짐·휴식·물러나기·재측정.
- `native/sfnative/twoscale.hlsl`, `twoscale_shader_bytes.h`: 시제품 아틀라스·깊이 마스크·합성·판정 규칙을 이식했다. fxc 사전 컴파일 8개, 제품 TwoScale 코드의 런타임 D3DCompile 호출 없음.
- `native/sfnative/sfnative.def`: 기존 번호를 보존하고 `sf_ts_event @75`, `sf_ts_config @76`, `sf_ts_status @77` 추가.
- `native/build-sfnative.bat`: TwoScale 컴파일·연결, 선택적 다섯 번째 인자로 네이티브 작업·출력 폴더 분리.
- `native/sfnative.dll`: 최종 독립 시험과 해시가 같은 DLL로 갱신했다. 기본 `dotnet build`도 새 내보내기를 포함한다.
- `TwoScale.cs`: 본 카메라 CommandBuffer 두 개, 재생·D3D11·안전 모드·FrameGen·HalfRender 검사, 카메라/RT 교체와 Unload 정리. 매 프레임 관리 힙 할당 없이 참조를 비교한다. 기록된 이벤트가 오래된 RT를 가리켜도 유효하도록 AddRef하고, 정리 이벤트에서 렌더 스레드가 그 참조를 놓는다.
- `StutterFix.cs`, `SettingsWindow.cs`, `Resilience.cs`: 기본 꺼짐 설정, 화질/속도 우선, 저사양 > 게임의 한국어 항목, Tick·Unload·오류 분류 연결.
- `SfNative.cs`, `AutoTest.cs`, `StutterFix.csproj`: 내보내기 유무 검사, AUTOTEST 전용 `twoscale status|force on|force off|force auto|mode <0..4>`, 모든 편집판 소스 포함과 `SfNativePath` 빌드 옵션.
- `tools/TwoScaleCheck`: 실제 제품 DLL을 쓰는 창 없는 D3D11 시험, SDK 함수표 번호 확인, 패키지 SHA256·ABI·명령 포함 범위 검사, 재현 스크립트와 설명.

원래 해상도 칸 검사를 4프레임에 나눌 때 **확장 전 판정 이력**을 별도 보존한다. 확장한 분류를 그대로 이력으로 쓰면 검사에서 해제한 칸을 이웃 칸이 다시 켜므로 전체가 원래 해상도에 고착된다. 16프레임 재확인으로 그린 칸은 다음 판정에서 실제 오차를 확인한다.

## 빌드와 패키징

출력은 `E:\StutterFixWork\codex-ts-out`이다. 요청 문자열의 `C:\Program Files\Git\StutterFixWork\codex-ts-out`는 폴더 생성 권한이 없어 이 경로로 분리했다. `bin\PlayerAuto`를 사용하지 않았다. 관리 빌드는 `-o`, 중간 폴더, 복원 폴더를 편집판별로 분리했다. 저장소의 `native/sfnative.dll`은 다른 작업의 변경이 없음을 확인하고, 최종 통과 DLL로 원자적으로 교체했다. 앞 파일은 출력 폴더 `native/before-twoscale.dll`에 보관했다.

|최종 전체 빌드|오류|경고|
|---|---:|---:|
|Player|0|74|
|개발자|0|95|
|PlayerAuto|0|71|

네이티브는 기존 전체 빌드 스크립트로 성공했다. 새 C++와 시험은 `/W4 /WX`, 셰이더 8개와 SDK 함수표 12개 확인도 성공했다. 기존 ISPC 성능 경고는 남아 있다.

세 관리 DLL에 내장된 네이티브 SHA256은 모두 `54227FD3830A3177455F337E5804ACE885E7242D166E216BF8F51988C9CCD663`로 실제 시험 DLL 및 저장소 DLL과 같다. 상태 구조는 네이티브/관리 코드 모두 128바이트이며 주요 필드 오프셋도 일치했다. 자동 시험 명령은 PlayerAuto에만 있다.

최종 관리 DLL의 LoadCheck: Player 261곳 / 개발자 323곳 / PlayerAuto 328곳, 이름이 고정된 FieldRef 불일치 모두 0. 동적 필드 이름 7 / 7 / 8곳은 이 검사 범위 밖이다.

## 독립 GPU 시험

최종판: RTX 4060 Ti, D3D11 하드웨어, 창·Present 없음. 게임 종료를 1분 간격으로 기다렸다. 시험 도중 게임 시작을 감지한 앞선 시도는 중단하고 통과로 세지 않았다. 카메라 포인터 고정 참조를 정리 이벤트에서 놓는 것과, 다른 camRT가 들어오면 이전 카메라 참조가 0이 되는 검사도 최종판에 포함한다.

|검사|최종 결과|
|---|---|
|2560×1600 RGBA8, 모두 원래|16,384,000바이트 중 불일치 0, maxRGBA 0|
|중간 CopyResource / CopySubresourceRegion|각 16,384,000바이트 중 불일치 0|
|다른 대상 왕복, 7종 그리기|최종 불일치 0, 2장면·140회 그리기·4회 복사·놓침 0|
|함수표를 장면 중 원래 표로 교체|놓침 1회 기록 후 같은 세션 재활성화 차단|
|깊이 없음 / 부분 뷰포트 / 다른 camRT|모두 원래 경로로 우회|
|803×607, RGBA8/BGRA8 UNORM 및 sRGB 4형식|각 1,949,684바이트 중 불일치 0|
|정리·크기 변경·재연결|자원 0, 카메라 참조 0, 텍스처 참조 1→1, 함수표 복원|
|부드러운 80층 자동 켜짐|원래 칸 6.25%, T0 3.0177ms, T1 0.6902ms|
|보통 모드 화질|최대 RGBA 차이 1/255, RGBA MSE 0.0051230, PSNR 71.0355dB|
|8초 후 재측정|정확히 6프레임 쉼, T0 5.5219ms, T1 1.3056ms|
|세밀한 장면 전환|원래 칸 100%, 이유 3으로 휴식, 재시도 4초|
|다른 D3D11 장치 재연결|16,384,000바이트 중 불일치 0|

시간 수치는 해당 합성 장면의 timestamp 중앙값이다. 재측정 전후 절대 시간 변화는 GPU 클럭·시스템 부하 영향을 포함하므로, 게임 FPS나 전곡 이득으로 환산하지 않는다. 디버그 레이어 요청은 성공하지 않아 `debug=0` 하드웨어 장치로 시험했다. D3D11 디버그 메시지 검사는 미실시다.

## 재현과 남은 범위

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/TwoScaleCheck/build.ps1 -Managed -Run
```

핵심 증거: `out/twoscale-delivery-build-run.txt`(전체 빌드 및 게임 시작으로 중단된 첫 실행), `out/twoscale-delivery-check.txt`(같은 최종 DLL의 완료된 재시험), 출력 폴더의 `check.txt`, `exports.txt`, `build-Player.txt`, `build-Dev.txt`, `build-PlayerAuto.txt`, `out/twoscale-*-loadcheck.txt`. 패키지 검사는 빌드 기록에 SHA256을 출력한다.

실제 Unity 본 카메라, 게임·에디터 재생, FrameGen/HalfRender 전환, Ctrl+F5, 네이티브 구버전 안내의 실제 게임 동작은 게임 실행 금지에 따라 미검증이다. 관리 코드의 프레임별 무할당은 구조상 유지하며 실제 Unity 할당 프로파일은 측정하지 않았다. 독립 시험은 시제품처럼 reversed-Z, 깊이·스텐실 clear 0, 장식 깊이 쓰기 없음 조건을 쓴다. 기존 깊이/스텐실 내용에 의존하는 효과, UAV/MRT를 장면 중 바꾸는 특수 그리기, 실제 곡의 움직임·GrabPass·카메라 조합은 별도 게임 확인이 필요하다. 30초 큰 자원 반환과 4→8→16→최대60초 연속 물러나기는 구현했으나 장시간 GPU 시나리오로 끝까지 검증하지 않았다.

원본 모드는 바이트 일치, 보통 모드는 이 시험에서 `maxRGBA <= 3`을 유지했다. 속도 우선과 실제 곡 전체의 화질·성능은 이 결과로 보장하지 않는다. 기능 기본값은 꺼짐이다.
