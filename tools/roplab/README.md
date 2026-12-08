# 장식 ROP 독립 실험실

게임/Unity 실행, DLL 설치, 제품 코드 수정 없이 실행하는 C++ D3D11 하드웨어 실험실이다. 모든 입력 복사본, 실행 파일, 셰이더, 결과는 이 폴더 안에 둔다. 원본 PNG 및 설치된 게임 에셋은 읽기만 한다.

## 빌드와 실행

저장소 루트의 PowerShell에서:

```powershell
& tools/roplab/build.bat
Push-Location tools/roplab
cmd /d /c ".\roplab.exe --samples 240 --run repeat > raw/repeat.log 2>&1"
Pop-Location
```

MSVC `14.44.35207`와 SDK `10.0.26100.0`의 위치는 `build.bat`에 명시되어 있다. Release `/O2 /MT`, D3D11/SM5, 스왑 체인 없는 오프스크린 렌더링이다. 소프트웨어 어댑터는 사용하지 않는다. 게임 프로세스를 시작하거나 종료하는 코드가 없다.

처음부터 입력을 다시 준비할 때만 다음을 실행한다. 기존 실측을 검토할 때는 제공된 입력·셰이더와 해시를 그대로 사용한다.

```powershell
py -3 tools/roplab/prepare.py
py -3 tools/roplab/prepare_shader.py
py -3 tools/roplab/prepare_scaled.py
py -3.12 tools/roplab/extract_original.py
```

`prepare.py`는 HELLO의 1024²/1920×1080/2000²/2048² 이미지에서 크기별 12개, 총 48개를 선택한다. 알파 0 비율로 정렬해 균등 표본을 뽑는다. 기본 실험은 리사이즈 없이 원본 크기를 보존한다. `assets256`, `assets1024`는 별도 텍스처 크기 대조군이다. 원본 PNG를 덮어쓰지 않는다. Python 3.15는 Pillow, 3.12는 기존 `out/asset-reader-deps`의 UnityPy/lz4를 사용한다.

`actual.hlsl`은 지정된 `GpuDecoBatch.shader` 첫 Pass의 vert/frag 본문을 유지한다. Unity include와 pragma만 제거하고, 클립 좌표를 직접 입력하므로 Unity 변환을 항등식으로 대체했다. `LabVS`가 실제 vert를 호출한다. `actual_lean.hlsl`은 이 실험에서 비교한 별도 축소 후보이므로 실제 전체 frag와 구분한다. 준비 스크립트로 원본 셰이더를 갱신하면 축소 후보도 재검토해야 한다. `refine.py`, `extend.py`, `finish_controls.py`, `add_rop_controls.py`, `add_sticky_control.py`는 이번 개발 과정의 일회성 수정 기록이며 재실행하지 않는다.

## 측정 명령

한 번에 GPU 실험 프로세스 하나만 실행한다.

```powershell
Push-Location tools/roplab
# 30/60/120층, 전체 변형. 이번 최초 측정은 raw/main_*.csv에 보존.
cmd /d /c ".\roplab.exe --samples 240 --run repeat_main > raw/repeat_main.log 2>&1"
# 약 8.94억 PS 호출, 32,384개 삼각형, 알파 및 전환 조건 등 순차 실행
& .\run_refinements.ps1
# 설치된 원본 PS, 1024/256 크기, 동일 셰이더 인스턴싱 대조군
& .\run_controls.ps1
# 개별 재실행 예
cmd /d /c ".\roplab.exe --samples 300 --layers 253 --grid 8 --filter focus --run custom_dense > raw/custom_dense.log 2>&1"
# Blend만 비활성화한 진단군. 의도적으로 출력이 바뀐다.
cmd /d /c ".\roplab.exe --samples 300 --layers 253 --filter rop --run custom_rop > raw/custom_rop.log 2>&1"
# 첫 actual 설정 뒤에는 scene/CS 업로드, PS/자원 재바인딩 없이 진단 상수만 전환
cmd /d /c ".\roplab.exe --samples 300 --layers 253 --sticky --run custom_sticky > raw/custom_sticky.log 2>&1"
Pop-Location
```

`--run` 이름을 바꾸면 기존 원시 출력을 보존한다. 위 두 suite 스크립트는 자기 이름의 결과 파일을 덮어쓴다. 최초 기록은 `main` 240프레임, refinement 240프레임, controls 300프레임이다. `--filter focus/compare`는 선택된 변형 집합, 그 외 문자열은 변형 이름 포함 검색이다. 항상 `sprite_draw` 기준 이미지를 먼저 만든다. `--same`에서는 원본·인스턴싱 모두 같은 이미지 0을 사용하고, 같은 단순 PS를 쓰는 `sprite_inst_same`도 포함한다. 기본 실행은 30/60/120층, `--layers`로 임의 층수를 지정한다. `--grid 8`은 각 층을 64개 사각형으로 분할한다. `--layout 1`은 더 넓은 겹침, `3`은 알파 0/0.015/1 혼합, `4`는 정점 알파 전부 0이다.

## 측정 범위와 파일

- RT 3440×1440 `R8G8B8A8_UNORM`, 단일 샘플, 깊이 `D32_FLOAT`, One/InvSrcAlpha, ZWrite Off, Cull Off. 깊이 바인딩 및 LEqual은 변형으로 분리한다.
- 변형당 24회 워밍업 후 timestamp/disjoint 쿼리 12세트를 순환한다. clear는 GPU 시간 구간 밖이다. GPU 구간은 Draw와 필요한 상수 갱신을 포함하며 파일 읽기/컴파일/리드백/PS 통계 쿼리는 제외한다.
- `raw/*_frames.csv`: 매 프레임 timestamp ms/주파수/disjoint. `*_results.csv`: 중앙값, P10/P90, 유효 프레임 수, PS/IA/VS 통계, 기준 대비 다른 바이트 수 및 최대 차이.
- PSInvocations는 완료된 섞기 수가 아니라 픽셀 셰이더 호출 수다. 출력은 전체 3440×1440 RGBA의 모든 바이트를 비교한다. 의도적으로 바뀌는 quarter/flat/discard-all도 차이를 숨기지 않는다.
- `shaders/*.asm`: 컴파일러 DXBC disassembly. `dcl_temps`/TempRegisterCount는 하드웨어의 실제 레지스터 할당이나 점유율 계측값이 아니다.
- `assets/manifest.json`, `shader-source.json`, `raw/original_shader_manifest.json`: 입력 출처/해시. 이전 alpha-discard 후보 DXBC는 `unity_*` disassembly이고 원본으로 사용하지 않았다. 설치 에셋에서 다시 추출한 원본은 `original_*`다.
- `raw/main_source.cpp`, `raw/main_lab.hlsl`, `raw/main_roplab.exe`: 첫 본 측정 당시 버전. 이 exe는 런타임 HLSL을 컴파일하므로 현재 lab.hlsl과 혼합해 실행하지 않는다. 이후 비교군은 최종 소스로 빌드한다.
- `RESULT.md`: 한국어 판정, 전수 표, 한계, 실제 제품 파일/함수 수준의 다음 수정 및 검증.

`--debug`는 D3D11 디버그 레이어 생성도 시험한다. 이번 PC에서는 `DXGI_ERROR_SDK_COMPONENT_MISSING(0x887A002D)`로 실패했으므로 디버그 레이어 통과로 해석하면 안 된다. 이 SDK 구성요소는 설치하지 않았다.
