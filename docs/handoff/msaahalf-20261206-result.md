# 반 해상도 4x MSAA 상한 시험 결과 (2026-12-06)

작업 폴더 `E:\StutterFixWork\wt-v14prod`, 브랜치 `claude/v3-282port`.
게임 실행·설치본 교체·커밋·푸시는 하지 않았다. 기존 미추적 파일은 보존했다.

## 판정

AUTOTEST 전용 `two msaa on [4] [0|1]`, `two msaa off`, `two msaa status`를 구현했다.
실제 가로채기 코드를 포함하는 독립 D3D11 시험에서 복사·복원 포함 약 **1.79~1.87배** 빨랐다.
하지만 **maxRGBA 24~27로 동등성 기준 `maxRGBA <= 3` 실패**다. 제품 적용 또는 게임 화질 통과를 뜻하지 않는다.
게임 성능과 일시정지 화면 비교는 Claude가 이어서 해야 한다.

## 바꾼 파일

| 파일 | 내용 |
|---|---|
| `tools/vrsprobe/twores.inl` | 반 크기(올림) 표준 4x 색·깊이 RT, 장면 시작/끝 분기, 단일 그리기 가로채기, viewport/scissor 절반 변환, GrabPass 전 복원, 실패 시 끄기, 누적 통계와 마지막 유효 timestamp |
| `TwoResProbe.cs` | MSAA 명령, 본 카메라 이벤트 연결, PNG 저장, 해제 때 렌더 스레드 정리 이벤트 |
| `tools/vrsprobe/msaacheck.cpp` (새 파일) | 창·Present 없는 독립 합성 장면, 실제 플러그인 경로 검증, 2개 해상도 반복 측정·이미지 출력 |
| 이 결과 문서 (새 파일) | 수치·검증 범위·다음 명령 |

`TwoScale.cs`, 제품 네이티브 소스·DLL 및 프로젝트 설정은 변경하지 않았다.
새 게임 디컴파일 코드나 게임 셰이더 데이터는 추가하지 않았다. 시험 셰이더와 텍스처는 이 시험에서 만든 것이다.

## 구현 세부

- 기존 400/401 이벤트와 immediate context 개인 함수표 복사본 수명을 재사용한다. 본 카메라에만 연결하며, 기존 두 배율처럼 그리기를 두 번 하지 않는다.
- 색 RT 형식은 camRT의 RTV 형식을 유지한다. 깊이는 원래 DSV와 같은 형식의 4x 뷰를 사용하며, 읽기 가능한 typeless 저장소로 만든다.
- 앞 카메라의 색뿐 아니라 **기존 깊이도 보존**한다. 별도 전체 해상도 색·깊이 입력 복사본에서 `SV_SampleIndex` 입력 셰이더로 2x2를 네 샘플에 나누어 쓴다. 깊이는 `SV_Depth`로 쓰고, 마지막 복원에서도 camRT 깊이에 되돌린다. 따라서 깊이 clear=0을 가정하지 않는다.
- MSAA 표준 위치 `(-2,-6),(6,-2),(-6,2),(2,6)/16`에 대해 샘플 0/1/2/3을 좌상/우상/좌하/우하에 대응시킨다. 되돌리기 0은 그대로 Load한다.
- 되돌리기 1은 출력 픽셀에 가장 가까운 샘플 위상을 골라, 그 위상의 이웃 4개 값을 bilinear 보간하여 위치 차이를 보정한다. 모든 샘플을 평균하는 resolve와 다르다. 깊이는 보간하지 않는다. 이 방식은 가장자리도 부드럽게 만들 수 있다.
- viewport는 원래 좌표·크기의 정확히 절반, scissor는 왼쪽/위 floor, 오른쪽/아래 ceil이다. 장면 안 재설정도 가로챈다. 홀수 크기는 끝 화소를 clamp한다.
- `CopyResource`/`CopySubresourceRegion`이 원래 camRT 색·깊이를 읽으면 먼저 복원한다. 이후 그리기는 계속 MSAA RT에 쌓는다.
- 다른 대상/MRT, 간접 그리기/DrawAuto, UAV 대상, command list, ClearState, 스텐실 사용, 부분 sample mask 등 지원하지 않는 경로를 만나면 현재까지 복원하고 놓침을 세며 모드를 끈다. 그 프레임을 원래대로 다시 그렸다는 뜻은 아니다.
- 끈 뒤 원래 두 배율 모드로 잘못 진입하지 않도록 별도 선택 상태를 둔다. 해제 시 함수표·대상을 복구하고 색·깊이 작업 자원 및 카메라 참조를 해제한다.
- 공유 상태 저장의 PS SRV 범위를 3개에서 4개로 늘렸다. 새 깊이 입력 슬롯까지 보존하기 위한 변경이다.

샘플별 실행과 MSAA 대상 제약은 [Microsoft HLSL 보간 설명](https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-struct), [DXGI_SAMPLE_DESC](https://learn.microsoft.com/en-us/windows/win32/api/dxgicommon/ns-dxgicommon-dxgi_sample_desc)를 참고했다.

## 빌드·기능 확인

| 확인 | 결과 |
|---|---|
| `tools/vrsprobe/build.cmd` | 종료 0, C++ 컴파일 경고 0 |
| 독립 시험 `/std:c++17 /EHsc /O2 /MT /W3 /WX` | 종료 0, 경고 0. 포함한 플러그인 소스 전체에도 적용 |
| MSAA HLSL | 최적화 + warnings-as-errors로 컴파일·장치 생성 통과 |
| DLL 내보내기 | `two_msaa_set`, `two_msaa_status` 확인 |
| `dotnet build StutterFix.csproj -p:Edition=Player -p:AutoTestBuild=1 --no-restore -v:minimal` | 오류 0. 변경 파일 경고 없음. 기존 파일·참조 충돌 경고 71개는 남음 |
| 513x257, 2561x1601, 그리기 없는 되돌리기 0 | 색 전체 바이트 일치, D24 깊이(.37)·기존 스텐실(7) 전체 바이트 일치 |
| 같은 두 홀수 해상도 | 함수표·대상·저장한 파이프라인 상태·viewport/scissor 복구 일치 |
| 30층 뒤 GrabPass, 이후 30층 | 중간 복원한 예상 색과 GrabPass 복사본 전체 바이트 일치, 복사 가로채기 증가 확인 |
| 장면 중 대상 해제 | 놓침 증가, 자동 끄기, 함수표 복구, 다음 장면에서 두 배율로 오진입하지 않음 |
| 기존 두 배율 mode 2, 512x256 | 60층 원래 해상도 결과와 전체 색 바이트 일치 |
| `git diff --check` | 통과 |
| D3D11 디버그 레이어 | **미검증**: 장치 생성 `0x887a002d` (SDK component missing). 일반 하드웨어 경로로 시험 |

첫 `build.cmd` 호출은 환경의 PATH에 `vswhere.exe`가 없어 안내 오류가 있었지만 컴파일은 됐다.
최종 호출은 프로세스 PATH에 `C:\Program Files (x86)\Microsoft Visual Studio\Installer`만 덧붙여 안내 오류도 없이 끝났다. 스크립트는 수정하지 않았다.

## 독립 시험

NVIDIA GeForce RTX 4060 Ti 8GB, 드라이버 610.88, D3D11 FL11_0 하드웨어.
`msaacheck.cpp`는 `vrsprobe.cpp`를 직접 포함한다. 복원 셰이더만 흉내 낸 별도 경로가 아니라 **같은 MsBegin/End, 함수표 가로채기, GrabPass 처리**를 실행한다.

- B8G8R8A8_UNORM, 60개 겹친 반투명 사각형. 각 층은 별도 Draw 1번이며 위치·회전·크기를 조금씩 다르게 둔다. premultiplied `ONE/INV_SRC_ALPHA` 블렌드다.
- 직접 만든 1024² 단일 밉 텍스처에 사인 무늬·체커·알파 변화를 넣었다. 10층은 높은 빈도, 50층은 낮은 빈도로 같은 텍스처를 읽는다. 장면의 깊이 테스트는 꺼져 있고, 색·깊이 입력 복사/복원 비용은 모두 포함한다.
- 각 해상도에서 실제 GPU 작업으로 3초 이상 예열. 각 조건에서 추가 36프레임 예열 후 유효 timestamp/disjoint 300프레임, 12프레임 링으로 명령을 공급한다.
- 정방향/역방향/역방향/정방향의 4 sweep. 조건 순서는 `원본, 0, 1` / `1, 0, 원본` / `1, 0, 원본` / `원본, 0, 1`이다.
- 아래 값은 각 sweep의 중앙값 4개에 다시 중앙값을 취했다. 총합은 직접 timestamp로 잰 구간이며, 하위 구간 중앙값의 합이 아니다. 초기 자원 생성·디스크 기록·CPU 읽기는 측정 구간 밖이다.
- PSNR은 선형 UNorm 바이트의 RGB, maxRGBA는 알파 포함 4채널 전체다. 화면 전체를 비교하며 마스크는 없다.

| 해상도 | 되돌리기 | 원본 GPU ms | MSAA 전체 ms | 원본/시험 | RGB PSNR dB | maxRGBA | 오차 3 초과 화소 |
|---|---:|---:|---:|---:|---:|---:|---:|
| 2560x1600 | 0 | 2.982912 | 1.668592 | 1.7877x | 39.177904 | 27 | 1,586,207 |
| 2560x1600 | 1 | 2.982912 | 1.667072 | 1.7893x | 40.039618 | 24 | 1,566,537 |
| 3440x1440 | 0 | 3.315712 | 1.776640 | 1.8663x | 39.160050 | 27 | 1,924,435 |
| 3440x1440 | 1 | 3.315712 | 1.775360 | 1.8676x | 40.044392 | 24 | 1,866,037 |

| 해상도 | 되돌리기 | 색·깊이 복사/심기 ms | 60층 ms | 색·깊이 복원 ms | sweep 전체 ms 범위 |
|---|---:|---:|---:|---:|---|
| 2560x1600 | 0 | 0.214016 | 1.272832 | 0.140288 | 1.666560~1.670144 |
| 2560x1600 | 1 | 0.214016 | 1.270784 | 0.140288 | 1.661952~1.668096 |
| 3440x1440 | 0 | 0.256000 | 1.303040 | 0.168960 | 1.774592~1.778688 |
| 3440x1440 | 1 | 0.256000 | 1.302272 | 0.168960 | 1.771520~1.777664 |

원본 sweep 범위는 각각 2.867200~2.983936ms, 3.214336~3.316736ms였다. 클럭·전력을 고정하거나 기록하지 않았으므로 이 흔들림의 원인은 확정하지 않는다.
복원 0/1의 시간 차이는 작아 우열을 주장하지 않는다. 복원 1은 PSNR을 약 0.86~0.88dB 개선했으나 동등성은 해결하지 못했다. 두 조건 모두 max alpha는 3이었다.

초기 색만 보존한 smoke에서는 약 1.98/2.17배(복원 0)가 나왔지만, 기존 깊이를 보존하지 않아 최종 구현에서 제외했다. 최종 표는 색·깊이 보존 비용을 포함한다.
기존 masklab의 조건 C(2.38배)와는 합성 장면·입력 복사·깊이 복원이 달라 직접 같은 배수가 나와야 하는 시험이 아니다.
이번에는 구현이 막히지 않아 NVAPI 샘플 위치 변경, 2x MSAA, 일부 층만 적용하는 변형은 시도하지 않았다.

## 자료와 재현

저장소 밖 `E:\StutterFixWork\vrsprobe\msaahalf-20261206\`에 다음 자료를 남겼다.

- `build-check.ps1`, `checker-build.log`, `native-build.log`, `autotest-build.log`
- `msaacheck.exe`, `run.log`, `frames.tsv`, `results.tsv`
- `quality-2560-{original,0,1}.ppm`, `quality-3440-{original,0,1}.ppm`
- 같은 이름 뒤 `.bgra`를 붙인 알파 포함 원시 이미지(행 간 패딩 없이 BGRA8)
- `validate.py`, `validation.json`: 7,200프레임·24그룹·그룹당 300프레임/번호 중복 검사, 중앙값과 화질 독립 재계산, 소스·실행 파일 SHA256
- `debug-smoke.log`: 디버그 레이어를 사용할 수 없었던 기록. `smoke-*`는 정식 결과와 구별한다.

원시값에서 중앙값을 다시 계산한 최대 차이는 `2.22e-16ms`였다. 원시 BGRA에서 PSNR·maxRGBA도 다시 계산했다.

```powershell
cd E:\StutterFixWork\vrsprobe\msaahalf-20261206
.\build-check.ps1
.\msaacheck.exe
py -3 .\validate.py
```

컴파일러·SDK 경로는 `build-check.ps1`에 명시했다. 실행은 현재 폴더의 정식 결과를 덮어쓴다. 짧은 확인은 `--quick`, 디버그 레이어가 준비된 환경은 `--quick --debug`다.
게임용 네이티브 결과물은 `E:\StutterFixWork\vrsprobe\vrsprobe.dll`, 관리 결과물은 `bin\PlayerAuto\StutterFix.dll`이다. 게임 설치본에는 복사하지 않았다.

## Claude가 게임에서 할 순서 (아직 실행하지 않음)

`two msaa status`는 DLL 로드 이후의 **누적** 장면/그리기/GrabPass/놓침을 반환한다. 읽어도 초기화하지 않는다. 구간별 값은 시작과 끝의 차이를 쓴다.
GPU ms는 가장 최근에 회수된 유효한 본 카메라 timestamp 1개의 값이다. 첫 결과가 나오기 전에는 timestamp 수가 0이다. 프레임 평균이나 순수 GPU 실행 시간으로 읽지 않는다.

기존 제품 TwoScale과 다른 VRS/장면 가로채기 시험은 함께 켜지 않는다. AutoTest의 `set TwoScale false`는 묶음 끝에 원래 설정으로 복구된다.
게임을 다시 켜 새 시험 DLL을 로드한 뒤 다음을 사용한다. `game` 인자는 맵 파일 전체 경로여야 한다.
**현재 `seek`는 에디터에서만 지원**하므로 작업서의 `game Arche → seek 262`를 그대로 실행하면 실패한다. 게임 화면에서는 아래처럼 곡 시각까지 기다린다.

```text
timeout 450
auto on
set TwoScale false
game D:\얼불춤 맵 파일\Arche\[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai
press
waitsongpos 262 400
two msaa on 4 0
wait 1
two msaa status
wait 14
two msaa status
two msaa off
wait 0.2
```

같은 시작 조건에서 복원 1도 새 판으로 반복한다. `waitsongpos`가 기본 단계 제한 180초에 걸리지 않도록 `timeout 450`을 넣었다.
빠른 에디터 시험은 `open <같은 맵 전체 경로> → seek 262 → two msaa on 4 0 → wait 14 → two msaa status → two msaa off → stop`이다. `seek` 자체가 재생을 시작하므로 여기서는 `press`를 쓰지 않는다.

화질은 원하는 시각에서 `pause`한 뒤 아래 순서로 저장한다. `two verify`의 PNG는 요청한 프레임 끝 화면이고 자동 원본 대조가 아니다. 먼저 원본 A/A가 안정적인지 확인한다.

```text
pause
two msaa off
wait 0.2
two verify E:/StutterFixWork/vrsprobe/msaahalf-20261206/game-a0.png
wait 0.2
two verify E:/StutterFixWork/vrsprobe/msaahalf-20261206/game-a1.png
wait 0.2
two msaa on 4 0
wait 0.2
two verify E:/StutterFixWork/vrsprobe/msaahalf-20261206/game-ms0.png
wait 0.2
two msaa status
two msaa on 4 1
wait 0.2
two verify E:/StutterFixWork/vrsprobe/msaahalf-20261206/game-ms1.png
wait 0.2
two msaa status
two msaa off
wait 0.2
two verify E:/StutterFixWork/vrsprobe/msaahalf-20261206/game-restored.png
wait 0.2
resume
```

`.png`를 지정하면 모드를 끈 상태에서도 화면을 저장한다. PNG가 아닌 기존 `two verify <통계 파일>` 경로는 두 배율용으로 유지했다.

## 한계와 다음 판정

- **게임 미실행**. 게임 셰이더/GrabPass의 모든 종류, 자연 재생 FPS, 곡 전체, 물리 화면, 각 맵 화질은 미검증이다.
- D3D11 debug layer의 경고/오류 0은 주장할 수 없다. 일반 경로의 바이트 검사·상태 복구 검사는 통과했다.
- 스텐실 사용은 지원하지 않는다. 원래 스텐실 값은 바꾸지 않지만, MSAA 쪽으로 스텐실을 옮겨 그리는 기능은 없어 사용을 발견하면 끈다.
- 미지원 API 검출은 위에 열거한 가로채기 범위 안이다. D3D11.1 이후의 다른 copy/clear 함수, 직접 SRV 읽기, 런타임의 함수표 교체 등을 모두 완전히 잡았다는 보장은 없다. 함수표 교체는 장면 종료 검사에서도 실패로 센다.
- `-101`은 시작 조건/형식/자원/초기 상태 부적합, `-104`는 다른 대상/MRT, `-105`는 간접 그리기 등, `-106`은 원래 대상으로 쓰는 복사, `-107`은 UAV 대상, `-108`은 command list, `-109`는 ClearState, `-110`은 함수표 교체, `-111`은 스텐실, `-112`는 부분 sample mask다.
- 카메라 중간에 실패하면 그 프레임에 이미 근사해서 그린 부분이 남는다. 다시 그려 완전한 원본 프레임으로 돌릴 수 없다. 이후 모드는 꺼지므로 놓침이 1 이상 증가한 구간을 유효한 성능 비교로 취급하지 않는다.
- 추가 GPU 메모리는 32bit 색/깊이일 때 약 `16 * W * H` 바이트, 2560x1600에서 62.5MiB, 3440x1440에서 약 75.6MiB다(할당 단위 등 제외). 첫 on의 자원 생성이나 메모리 압박에 따른 끊김은 미측정이다. 제품판의 메모리 보호/예열 정책은 넣지 않았다.
- 이번 합성 시험은 속도 이득이 있지만 화질 기준은 불합격이다. 다음에는 게임에서 `켜짐 1 / 상태 0 / 놓침 차이 0 / 유효 timestamp 증가`를 먼저 확인하고, 원본 A/A·복구·A/B의 전체 화면 픽셀 차이를 각각 판정한다.

## 게임 결과 (Claude, 2026-12-06, 마크 서버 켜짐)

처음 판은 장면 시작 때 남아 있던 스텐실 상태 때문에 바로 꺼졌다(상태 -101 → 세분화해 -1013). 시작 때 남은 상태 검사를 빼고
MSAA 깊이의 스텐실을 0 으로 비운 뒤 시작하게 바꿨다(장면 안 스텐실 설정은 세기만 함). 그 뒤 Arche 에서 놓침 0, GrabPass 0 으로 계속 켜졌다.

Arche 262~276초, 판마다 새로 켬, 끔/0/1/1/0/끔:

| | FPS (두 판) | 카메라 구간 GPU ms |
|---|---|---|
| 끔 | 334.4 / 331.0 → 332.7 | 2.10 |
| 되돌리기 0 | 368.0 / 417.1 → 392.6 (+18%) | 1.27 |
| 되돌리기 1 | 465.1 / 413.1 → 438.9 (+32%) | 1.21 |

같은 설정 판끼리 흔들림이 크다(368 대 417). 일시정지 화면 화질(원본 두 장이 같은 픽셀 99.6% 에서만, 2560x1600):

| 곡 초 | 되돌리기 0 | 되돌리기 1 |
|---|---|---|
| 230 | 38.2dB, 8 넘게 다름 0.40% | 36.8dB, 0.61% |
| 265 | 48.9dB, 0.26% | 48.8dB, 0.27% |
| 300 | 45.1dB, 0.37% | 44.7dB, 0.46% |

판정: 두 배율 그리기(같은 구간 +31%, 움직임 중앙값 54.8dB)보다 화질이 낮고 속도는 비슷하다. 단독으로는 쓰지 않는다.
캡처: `E:\StutterFixWork\vrsprobe\msaahalf-20261206\game\` (a0/a1 원본, m0/m1 MSAA).
