# BC7 오프라인 검증·측정

게임·Unity·Mods 설치 없이 Windows에서 실행하는 .NET 8 도구다. 외부 패키지는 사용하지 않는다. PNG는 Windows WIC로 **비선형 변환 없이 RGBA8, 비곱셈 알파**로 읽고, `PngDecoder`와 같은 **아래 줄 우선 저장 순서**로 뒤집는다. 그 뒤 가로·세로가 4의 배수가 아니면 `ImagePrefetch.PlanFit`과 같이 끝 픽셀을 반복해 채운다.

## 빌드

저장소 루트 PowerShell에서 실행한다. MSVC·SDK·ISPC 경로는 설치 위치에 맞춘다.

```powershell
$msvc = 'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Tools\MSVC\14.44.35207'
$sdki = 'C:\SFBundle\winsdk\microsoft.windows.sdk.cpp\c\Include\10.0.26100.0'
$sdkl = 'C:\SFBundle\winsdk\microsoft.windows.sdk.cpp.x64\c'
$ispc = 'C:\SFBundle\tools\ispc-v1.31.0-windows\bin'
$evidence = 'E:\StutterFixWork\wt-v14prod\out\bc7-partition-20261221'
New-Item -ItemType Directory -Force $evidence
# 이 작업의 기존 DLL은 이미 $evidence/sfnative-before.dll에 보관했다. 덮어쓰지 않는다.
& native/build-sfnative.bat $msvc $sdki $sdkl $ispc
& tools/Bc7Lab/build-gpu.bat $msvc $sdki $sdkl $evidence
dotnet build tools/Bc7Lab/Bc7Lab.csproj -c Release
```

`selftest`는 C와 ISPC(SSE2·SSE4·AVX2 및 자동 선택), RGBA/ARGB/RGB, 홀수 크기, 행 분할, 오차 합, PSNR, 기존 DLL의 바이트 일치, 캐시 호환을 확인한다. 합성 블록 36,864개는 모드 1·3·7, 나눔 64개, 모든 p비트 조합, 끝점·색인 극값 및 임의 값을 포함한다. 합성 기대 픽셀과 CPU 디코더를 대조한 다음 하드웨어 D3D11과 WARP를 각각 사용한다.

```powershell
dotnet tools/Bc7Lab/bin/Release/net8.0/Bc7Lab.dll selftest `
  native/sfnative.dll "$evidence/sfnative-before.dll" $evidence "$evidence/selftest-final"
```

## 실제 PNG 측정

```powershell
dotnet tools/Bc7Lab/bin/Release/net8.0/Bc7Lab.dll bench `
  native/sfnative.dll "$evidence/sfnative-before.dll" $evidence "$evidence/all4-unity" 4 0 `
  'D:/얼불춤 맵 파일/HELLO (BPM) 2026/' `
  'D:/얼불춤 맵 파일/DDONGSSADA3302 asansis remake/' `
  'D:/얼불춤 맵 파일/Windflower/'
```

마지막 두 숫자는 정밀 후보 수(0..8), **맵당** 표본 수다. 표본 수 0이면 1,048,576픽셀 이상인 모든 정상 PNG를 처리한다. 양수이면 파일명 정렬에서 등간격으로 고른다. `.png` 확장자라도 PNG 서명이 아니면 `excluded.json`에 남긴다. 해독·검증 실패는 기록 후 실패 코드로 종료한다.

- 압축은 한 스레드에서 실행한다. 측정 구간에는 PNG 해독, PSNR, C 대조, GPU 해독, 파일 쓰기를 포함하지 않는다. 기존/새 압축 순서를 그림마다 교대로 바꾼다.
- `OldDb/NewDb`: 실제 제품처럼 **알파가 0이 아닌 픽셀 수**로 나눈 PSNR. 알파를 곱한 RGB와 알파 자체의 오차를 사용한다. `OldAllDb/NewAllDb`는 채운 이미지의 전체 픽셀을 분모로 한 보조 값이다.
- 모든 이미지의 모든 블록에서 기존 대비 원래 RGBA 오차와 PSNR 오차가 증가하는지 검사한다. 새 압축기의 반환 오차 합도 디코더에서 다시 계산한 값과 대조한다.
- 모든 새 압축 이미지 전체를 D3D11 BC7_UNORM → compute shader → RGBA8_UINT → staging readback으로 해독해 CPU 디코더와 바이트 비교한다. 첫 이미지에는 RGBA8_UNORM 대조군도 같은 셰이더를 통과시킨다. 합성 테스트에도 전체 대조군이 있다.
- 실제 이미지마다 결정적으로 고른 블록 행 하나는 C로도 압축해 바이트 대조한다. 모든 실제 이미지 전체를 C로 압축하는 검증은 아니다. 전체 C 비교는 `selftest`의 다양한 합성 이미지에서 수행한다.
- `summary.json`은 맵별 통과 수·분포·초·MPix/s·악화 블록·모드 수를 담는다. `images.jsonl`은 그림별 상세 결과이며, 같은 출력 디렉터리로 다시 실행하면 기록된 파일을 건너뛴다. **입력·코드·DLL·후보 수를 바꿀 때는 새 디렉터리를 사용한다.**
- 시간은 벽시계 단일 측정이다. 운영체제·CPU 동작 주파수·열 상태 영향이 있다. 게임 로딩 시간이나 실제 재생 FPS를 나타내지 않는다.

`verify` 명령은 출력 디렉터리 뒤에 PNG 경로를 받는다. 해당 그림 전체를 제품 C/ISPC API와 SSE2·SSE4·AVX2에서 압축해 바이트 비교하고, 하드웨어·WARP·RGBA 대조군까지 검사한다. 후보 수는 제품 기본값인 4개다.

전체 측정 프로세스가 끝난 뒤 `powershell -NoProfile -File tools/Bc7Lab/finish.ps1`를 실행하면 최종 네이티브·도구 재빌드, 합성/캐시 검사, 맵별 실제 그림 전체 비교, 4/8 후보 표본 실험, 요청된 세 C# 빌드, 빌드 서버 종료와 한국어 결과 문서 생성을 순서대로 수행한다. 입력 디렉터리와 도구 버전은 이번 작업 환경 기준이다. 게임 실행·커밋·Mods 복사는 포함하지 않는다.

기준 DLL은 변경 전 `native/sfnative.dll`이며 SHA-256은 `696E3608209708D2864DF974D4D26B505A0DC1D7F6879F75DDD261C30C6D7106`이다.

명세: [Microsoft BC7 Format](https://learn.microsoft.com/en-us/windows/win32/direct3d11/bc7-format), [BC7 Format Mode Reference](https://learn.microsoft.com/en-us/windows/win32/direct3d11/bc7-format-mode-reference). 구현 코드를 가져오거나 인터넷 파일을 내려받지 않았다.
