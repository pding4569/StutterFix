# 장식 ROP 독립 실험 결과 — 2026-12-09

## 판정

**독립 D3D11에서 실제 GpuDeco vert/frag 경로의 추가 비용은 재현했다. 게임에서 차감으로 구한 2.675배와, 진단 모드 전환 후 약 16% 느려진 채 남는 현상은 재현하지 못했다.** 대신 비용을 줄이는 두 경로를 출력 동일성까지 확인했다. 같은 정점 경로에서 일반형 PS를 단순화하면 단일 텍스처 조건에서 **10.1868 → 8.1295ms, 20.2% 감소**했다. 같은 전체 셰이더에서 배열 대신 원본 개별 Texture2D로 샘플하면 원본 크기 조건에서 **9.5068 → 7.8828ms, 17.1% 감소**했다. 모두 전체 화면 RGBA의 차이 0 byte다.

추가 비용의 실험상 원인은 **일반형 셰이더와 Texture2DArray 샘플 경로의 조합**으로 좁혀졌다. 단순한 인스턴싱 호출 자체, LEqual 깊이 시험, Draw 개수, Blend One/InvSrcAlpha 식만으로 설명되지 않는다. 하드웨어 ROP stall·텍스처 캐시·실제 레지스터 점유율 중 어느 카운터가 지배적인지는 이 실험이 계측하지 않았으므로 단정하지 않는다. 게임의 2.675배를 이 결과로 해결했다고 주장하지 않는다.

## 무엇을 실제 조건에 맞췄는가

- RTX 4060 Ti 8GB, 드라이버 610.88, D3D11 하드웨어 장치. 게임과 Unity Editor는 실행하지 않았다. 스왑 체인·Present 없이 GPU timestamp/disjoint 쿼리로 측정했다.
- 3440×1440 R8G8B8A8_UNORM RT, D32_FLOAT 깊이, MSAA 1, One/InvSrcAlpha, ZWrite Off, Cull Off. 깊이 없음/LEqual/다른 z를 분리했다.
- HELLO 원본 PNG 651개 중 1024²/1920×1080/2000²/2048² 각 12장, 총 48장. 크기별 알파 0 비율 양끝과 중간을 섞었다. 원본 크기 보존이 기본이며, 같은 크기끼리 만든 4개 배열은 패딩이 없다. 배열과 개별 텍스처 내용은 GPU 복사로 일치시켰다. 입력은 [manifest](assets/manifest.json)에 있다.
- GpuDecoBatch 첫 Pass의 실제 vert/frag 본문을 추출한 [actual.hlsl](actual.hlsl)을 사용했다. Unity 변환은 이미 클립 좌표인 입력에 맞춰 항등식으로 대체했다. 60-byte 정점, ByteAddressBuffer, StructuredBuffer 깊이 순위, 4개 배열 및 최대 48개 직접 텍스처, 두 샘플러, discard·진단 분기를 보존했다. 데이터는 CS에서 raw UAV로 복사한 결과를 VS가 읽는다. 실제 애니메이션 CS 전체를 재현한 것은 아니다.
- 제품의 GlobalVerts 경로는 단순 DrawIndexedInstanced가 아니라 합쳐진 메시와 정점 번호를 통한 raw buffer 읽기다. 이를 별도 `actual_merged`로 구현했고, instanced 버전과도 비교했다. 제품 근거는 `GpuDecoDrawCollapseRenderer.cs::BuildDrawCollapseSpans()`의 GlobalVerts 메시 생성 부분이다.
- 원본식 경로는 장식마다 텍스처를 바꾸고 DrawIndexed한다. 단순 셰이더의 instanced/merged 경로는 같은 수식을 쓰되, 여러 개별 텍스처 선택에는 SM5에서 필요한 분기 선택이 추가된다. **정말 같은 PS의 Draw 대 instancing**은 `--same`의 `sprite_draw`/`sprite_inst_same`로 따로 검증했다.
- 설치된 게임의 sharedassets4.assets 및 unity_builtin_extra를 읽기만 하여 원본 Sprites/Tile·Default PS를 추출했다. 두 원본의 SHA256은 `ee0947e1156c9b650fa9b0e080ead3408e065cac457f314131311a50375a431b`로 같았다. PS4 `sample`을 쓰며 discard가 없다. 이 원본 DXBC 자체도 실행했다. 예전 `out/deco-alpha-discard-20261125`의 DXBC는 discard가 추가된 후보라 원본으로 쓰지 않았다.

원본 PNG 48개와 지정된 shader의 SHA256을 종료 시 다시 검사해 모두 유지됨을 확인했다. 원본 파일, DLL, 제품 소스는 이 작업에서 수정하지 않았다. 실행한 빌드는 이 폴더의 C++ exe뿐이고 커밋하지 않았다. 작업 도중 `GpuHide.cs`의 외부 변경이 관측되어 보존했다. 이는 본 실험에서 편집한 파일이 아니다.

## 측정과 검증

본 측정 14개 실행 묶음, **285개 변형/층수 조건, 72,720개 유효 GPU 프레임**이다. 첫 묶음과 추가 재현 조건은 조건당 240프레임, 최종 원본/크기/Blend/잔류 대조군은 300프레임이다. 예비 12프레임 실행은 본 결론 표에 포함하지 않았다. 각 조건 전에 24회 워밍업하고, 원시 프레임·P10/P90·주파수·disjoint를 모두 저장했다. 본 측정의 disjoint는 전부 0이다. 중앙값은 정렬한 표본의 n/2 인덱스 값(짝수 표본의 위쪽 중앙값)이다. 전체 frame 인덱스·개수, 같은 장면의 PS 호출 수, 모든 입력 해시를 [verification.json](raw/verification.json)에서 검증했다.

PSInvocations는 섞은 픽셀 수가 아니라 픽셀 셰이더가 호출된 수다. 통계 쿼리와 리드백은 GPU 시간 구간 밖에서 실행했다. 정의는 [Microsoft PS 통계 문서](https://learn.microsoft.com/en-us/windows/win32/api/d3d11/ns-d3d11-d3d11_query_data_pipeline_statistics), timestamp 판정은 [Microsoft disjoint 문서](https://learn.microsoft.com/en-us/windows/win32/api/d3d11/ns-d3d11-d3d11_query_data_timestamp_disjoint)를 따른다.

시작 전 GPU는 0%, 약 190MiB였고, 실험은 순차 실행했다. 측정 도중 샘플은 P0/100%와 2670MHz, 후반에는 2625MHz/74°C가 관측됐다. 종료 후에는 P8/0%/190MiB로 돌아왔다. 별도 GPU 부하 프로그램이나 게임을 시작하지 않았지만 기존 Java·wallpaper·Claude 프로세스는 종료하지 않았다. 각 조건 내 P10/P90 및 시작/끝 원본 반복을 남겼다. 일부 단순 셰이더의 프레임에는 두 속도 구간이 보이므로 작은 차이를 안정적인 개선으로 승격하지 않는다. 전 구간 GPU 클록/다른 프로세스의 GPU 사용을 연속 추적한 것은 아니다.

디버그 레이어 생성은 `0x887A002D DXGI_ERROR_SDK_COMPONENT_MISSING`로 실패했다. [validation.log](raw/validation.log)에 남겼고 구성요소를 설치하지 않았다. 따라서 D3D 디버그 레이어 통과를 주장하지 않는다. 실제 HLSL의 LOD 합성 조기 반환에 있는 미초기화 출력 경고도 보존했다. 이 실험에서 LOD 모드는 0이다.

## 핵심 비교

아래 배수는 같은 실행/층수의 `sprite_draw` 중앙값 대비다. 게임의 카메라 차감 배수와는 구분한다.

| 실행 / 변형 | 층 | GPU ms | 원본 대비 | PS 호출 | 삼각형 | 바이트 같음 |
|---|---:|---:|---:|---:|---:|---|
| original_native / `sprite_draw` | 253 | 7.3974 | 1.000× | 894,478,642 | 506 | 예 |
| original_native / `builtin_draw` | 253 | 7.3974 | 1.000× | 894,478,642 | 506 | 예 |
| original_native / `direct_inst` | 253 | 6.5372 | 0.884× | 894,478,642 | 506 | 예 |
| original_native / `native_array` | 253 | 7.8305 | 1.059× | 894,478,642 | 506 | 예 |
| original_native / `actual_lean_alpha` | 253 | 8.5381 | 1.154× | 894,478,642 | 506 | 예 |
| original_native / `actual_merged` | 253 | 9.5068 | 1.285× | 894,478,642 | 506 | 예 |
| original_native / `actual_direct` | 253 | 7.8828 | 1.066× | 894,478,642 | 506 | 예 |
| original_native / `sprite_repeat` | 253 | 7.4998 | 1.014× | 894,478,642 | 506 | 예 |

실제 원본 DXBC와 실험실 PS의 출력은 같고, 이 조건에서 시간도 7.3974ms로 같았다. 따라서 원본 `Sample` 대 실험실 `SampleLevel(0)` 차이가 이번 추가 비용의 원인은 아니다. mips는 한 단계이며, 다른 밉/anisotropy 조건까지 일반화하지 않는다.

같은 텍스처·같은 PS의 API만 바꾼 대조군:

| 실행 / 변형 | 층 | GPU ms | 원본 대비 | PS 호출 | 삼각형 | 바이트 같음 |
|---|---:|---:|---:|---:|---:|---|
| same_exact / `sprite_draw` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `builtin_draw` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `sprite_inst_same` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `direct_inst` | 253 | 7.4598 | 1.005× | 894,478,642 | 506 | 예 |
| same_exact / `native_array` | 253 | 7.7189 | 1.039× | 894,478,642 | 506 | 예 |
| same_exact / `actual_lean_alpha` | 253 | 8.1295 | 1.095× | 894,478,642 | 506 | 예 |
| same_exact / `actual_merged` | 253 | 10.1868 | 1.372× | 894,478,642 | 506 | 예 |
| same_exact / `actual_direct` | 253 | 8.0261 | 1.081× | 894,478,642 | 506 | 예 |
| same_exact / `sprite_repeat` | 253 | 7.4732 | 1.006× | 894,478,642 | 506 | 예 |

`sprite_draw`와 `sprite_inst_same`의 시간은 같고 이미지도 같다. 인스턴싱 API 자체가 2.7배 느리다는 가설은 이 조건에서 기각된다. 반대로 동일 텍스처에서도 전체 actual PS는 축소 PS보다 느리므로, 여러 텍스처 사이의 선택 다양성만이 원인인 것도 아니다.

Blend만 끈 대조군(그림 변경은 의도됨):

| 실행 / 변형 | 층 | GPU ms | 원본 대비 | PS 호출 | 삼각형 | 바이트 같음 |
|---|---:|---:|---:|---:|---:|---|
| rop_native / `sprite_draw` | 253 | 7.3933 | 1.000× | 894,478,642 | 506 | 예 |
| rop_native / `sprite_noblend` | 253 | 7.5438 | 1.020× | 894,478,642 | 506 | 아니오 (17,549,440 byte, 최대 255) |
| rop_native / `flat` | 253 | 7.4179 | 1.003× | 894,478,642 | 506 | 아니오 (13,161,141 byte, 최대 204) |
| rop_native / `flat_noblend` | 253 | 7.4353 | 1.006× | 894,478,642 | 506 | 아니오 (17,548,677 byte, 최대 245) |
| rop_native / `actual_merged` | 253 | 9.3870 | 1.270× | 894,478,642 | 506 | 예 |
| rop_native / `actual_noblend` | 253 | 9.4003 | 1.271× | 894,478,642 | 506 | 아니오 (17,546,464 byte, 최대 255) |
| rop_native / `actual_direct` | 253 | 7.7537 | 1.049× | 894,478,642 | 506 | 예 |
| rop_native / `actual_direct_noblend` | 253 | 7.7619 | 1.050× | 894,478,642 | 506 | 아니오 (17,546,464 byte, 최대 255) |

Blend off로 actual의 추가 비용이 사라지지 않았다. 따라서 소스/대상 섞기 식이나 대상 읽기 비용 하나에 원인을 돌릴 수 없다. 다만 Blend off도 색 출력·RT 쓰기를 유지하므로 ROP의 색 출력 처리량까지 제거한 시험은 아니다. 이 결과로 ROP가 전혀 관계없다고 결론내리지 않는다.

## 요구 변형별 판정

1. **개별 Draw 대 instanced/merged:** 동일 PS의 단일 텍스처 대조군은 동률. 큰 PS의 instanced/merged도 비슷했다. 제품의 실제 merged 경로를 포함했다.
2. **배열과 패딩:** 원본 크기별 배열은 이미지 0 byte 차이. 실제 전체 PS에서 배열→직접 Texture2D로 바꾸면 약 17% 감소했다. 이는 이 입력의 선택·샘플 경로 차이이며, 모든 게임 장식에 직접 텍스처를 강제해도 된다는 뜻은 아니다. 패딩 배열은 아래와 같이 바이트 동일성에 실패했다.
3. **discard:** `actual_no_discard`는 출력이 같으면서 main 120층에서 4.3919→5.0504ms로 약 15.0% 느려졌다. 4픽셀 중 1개만 남기는 actual_quarter도 더 빨라지지 않았다. 이 정성적 증상은 게임과 같은 방향이다. 모든 discard 제거가 이득이라는 가설은 기각한다.
4. **깊이:** 바인딩 제거, LEqual, 항목마다 다른 z로 큰 차이를 재현하지 못했다. ZWrite Off이고 깊이에는 1만 있으므로 실제 깊이 가림을 시험한 것은 아니다. 이 조건의 PS 호출 수는 같다.
5. **큰/작은 PS:** NO_DIRECT_TEXTURES나 DIRECT_FEW만으로는 뚜렷한 개선이 없었다. 실제 VS를 유지하고 일반 선형 샘플/보통 섞기만 남긴 별도 lean PS는 개선됐다. 기능을 제거한 범위를 정확히 제한한 후보가 필요하다.
6. **보간 4 대 12:** 8개 float4를 더하고 PS가 실제로 사용하도록 한 `varyings12`는 main 120층에서 3.5707→4.7616ms. 출력은 같다. 추가 부하는 보간/입력 전달과 그것을 소비하는 연산의 합이므로 보간기만의 시간이라고 단정하지 않는다.
7. **64/256개 분할:** 30/60/120층에서 256은 원래 한 Draw다. 그래서 253층×64세분면으로 16,192개 quad, 32,384개 삼각형을 만든 추가 실행에서도 분할했다. `dense_mesh`의 actual 통짜 9.9625ms, 64개씩 9.9082ms, 256개씩 9.9625ms였다. 큰 개선이 없어 단순 분할을 수정안으로 채택하지 않는다.
8. **정확한 0 대 1e-6:** 정점 알파 전부 0인 장면에서도 tiny 출력과 정상 출력의 최종 RGBA8는 같았다. 작은 출력이 때로 더 느리지만 2.7배를 만들지 못했다. 원시 P10/P90가 넓은 조건도 있어 그 차이를 전부 ROP zero shortcut으로 귀속하지 않는다. 텍셀 알파 0와 최종 알파 0를 구분했다.
9. **모드 전환 잔류:** 같은 shader object에서 flat/no-discard/quarter 전환 후 normal로 되돌렸다. main 120층 actual 4.3919ms, 복원 후 4.4964ms. 추가 `sticky_constants`에서는 첫 actual 설정 이후 scene/CS 업로드와 PS/자원/Blend 재바인딩을 생략하고 같은 actual shader object의 진단 상수만 바꿨다. 시작 9.3870ms, flat 복원 9.3891ms, quarter 복원 9.4607ms, 두 번째 flat 복원 9.4597ms, no-discard 복원 9.4996ms로 16% 잔류는 없었고 복원 이미지도 모두 0 byte였다. clear/워밍업/통계·리드백은 계속 수행했다. 실제 모드 전환을 포함하지 않은 단순 끝 반복은 워밍업/드리프트 확인용으로만 쓴다.
10. **레지스터/점유율:** DXBC TempRegisterCount는 sprite 1, direct 2, actual 4, lean 3. actual 544 instructions 대 lean 30/32였지만 이것은 DXBC의 정적 수이며 동적으로 전부 실행되는 명령 수가 아니다. 실제 GPU 레지스터 할당/SM occupancy를 측정한 값도 아니다. 큰 branch 개수→점유율 저하라는 단일 설명은 증명하지 않았다.

## 이미지 검증

원본 크기 배열, direct, instanced/merged, 깊이 변화, lean, 원본 DXBC, 단일 텍스처, 세분 메시의 의미상 동일 조건은 모두 기준 대비 **0 byte 차이**였다. 60층 [기준](images/main_sprite_draw.png)과 [actual merged](images/main_actual_merged.png)도 원본 해상도 전체가 같다.

![60층 전체 RGBA가 같은 두 출력](images/comparison.png)

패딩 배열만 30/60/120층에서 각각 **40,761/743/9,591 byte가 다르고 최대 채널 차이 2**다. UV 스케일과 half-texel clamp가 추가되는 경로이며, 정확한 원인은 더 분리하지 않았으므로 제품의 바이트 동일 대체안으로 승인하지 않는다. `maxRGBA <= 3`에 들어간다는 이유로 이번의 **바이트 동일성 요구**를 완화하지 않았다. flat/quarter/discard-all/Blend off는 그림이 달라지는 진단이며 최적화 후보로 계산하지 않는다.

## 2.675배 재현에 남은 차이와 다음 시도

게임 수치는 **전체 카메라** 5.36/6.70ms에서, GpuDeco를 discard하는 다른 조건의 4.56ms를 각각 뺀 `(6.70−4.56)/(5.36−4.56)=2.675`다. 전체 카메라 비율은 1.25배다. 이번 실험은 장식만의 패스 시간이다. **전체 카메라의 8.93억 PS 호출을 장식만으로 채운 8.9448억 호출은 작업량의 상한을 맞춘 대조군이지, HELLO 50초의 장식 패킷을 복원한 것이 아니다.** 실제 장식의 PS 호출 수, 비장식 Draw와의 실행 중첩, 공통 4.56ms의 내용이 필요하다. GPU 파이프라인의 서로 다른 조건을 차감한 값은 독립 패스 비용과 자동으로 같아지지 않는다.

재현이 안 된 뒤 실제에 가깝게 바꾸어 실행한 것은 다음 전부다. 단순 반복 계획으로 남긴 것이 아니라 raw CSV가 존재한다.

| 시도 | 실제에 더 가깝게 바꾼 점 | 결과 |
|---|---|---|
| main | 원본 이미지 48장, 30/60/120층, 전체 실제 vert/frag, merged 포함 | 추가 비용·no-discard 악화·quarter 비효율 관측, 2.675배 없음 |
| match_ps | 253층, 894,478,642 PS 호출 | 실제 배열 PS 약 1.28배 |
| dense_mesh | 같은 PS 수, 삼각형 32,384개(게임 29,660개에 근접) | 64/256 분할로 해결 안 됨 |
| alpha_mix | 정점 알파 0/0.015/1 혼합 | 2.675배 없음 |
| zero_alpha | 정점 알파 전부 0, 1e-6 출력과 비교 | 이미지 동일, 게임의 큰 배수 없음 |
| same_texture | 같은 원본 이미지 하나로 주소/텍스처 선택 다양성 제거 | 일반형 PS의 추가 비용이 남음 |
| full_screen | 화면 덮임 증가, 1,113,858,144 PS 호출 | 2.675배 없음 |
| original_native | 설치된 원본 DXBC·implicit Sample 그대로 | 단순 기준 PS와 이미지/시간 동일 |
| cache1024/cache256 | Unity 로딩 크기/작은 이미지 조건 대조 | 실제 PS 추가 비용이 남음 |
| same_exact | 완전히 같은 단순 PS로 개별 Draw/instancing 비교 | 시간·이미지 동일 |
| rop_native/rop_cache256 | 같은 PS/자원/기하, Blend만 비활성화 | 일반형 actual의 추가 비용 유지 |
| sticky_constants | actual 사이의 scene/CS 업로드와 PS/자원 재바인딩 생략, 진단 상수만 전환 | flat/quarter/no-discard 복원 후 16% 잔류 없음, 복원 이미지 동일 |

다음에는 아래 순서로 진행한다. 필요한 입력과 성공/실패 판정까지 명시한다.

1. **HELLO 50초의 실제 D3D 패킷을 오프라인 재생한다.** `_CollapseVerts` 완성 raw bytes, index buffer, 원본 SpriteRenderer 정점/색/UV, 모든 상수 버퍼, 실제 사용 texture subresource의 크기/형식/BC 블록, SRV/sampler, blend/depth/raster/viewport/scissor, RT와 초기 depth/색, draw 순서를 함께 가져온다. 각각 해시를 남긴다. 파일 이름이나 PNG만으로 이를 대체하지 않는다. 이번에 살핀 입력 폴더에는 이 50초 완성 D3D 패킷이 없었다. 새 게임 캡처는 이번 사용자 지시상 금지라 실행하지 않았다.
2. **카메라 전체와 장식 범위의 timestamp를 함께 비교한다.** 비장식 Draw를 그대로 재생한 A(원본), B(actual), C(discard)에서 5.36/6.70/4.56ms 관계와 장식 PS 호출 수를 검증한다. 그 뒤 장식만 떼어 같은 A/B/C를 비교해 차감 배수와 독립 패스 배수의 차이를 분리한다. 이때 삼각형 수만 같고 실제 primitive/coverage/order가 다른 합성 장면은 대체 증거로 쓰지 않는다.
3. **실제 자원 형식을 한 축씩 맞춘다.** 이번은 RGBA8, linear clamp, 보통 premultiplied blend, 단일 mip다. 실제 패킷이 BC1/BC3 또는 SRGB이면 바이트를 그대로 사용한 native-2D/native-array/padded-array A/B를 추가한다. 반복/point sampling/additive/특수 blend는 별도 범주로 나누고 순서를 유지한다. 1024/256 리사이즈 대조는 BC/SRGB 재현을 대신하지 않는다.
4. **독립 roplab 프로세스만 GPU 프로파일러로 캡처한다.** ROP color/export 처리량, L2/texture 요청·미스, SM 활성 warp/실제 레지스터·stall을 full/lean/direct에서 비교한다. Blend off만으로 색 출력 병목을 지웠다고 가정하지 않는다. 이 작업에서는 프로파일러 설치나 게임 주입을 하지 않았다.
5. **잔류 현상은 실제 packet·카메라의 다른 Draw와 함께 A→flat→A, A→quarter→A를 반복한다.** 240프레임 창을 전환 직전/직후 여러 개 두고, 중간 scene upload/새 shader object 생성 없이 측정한다. 전환 시 PS/상수/리소스 바인딩 해시와 GPU clocks를 연속 저장한다. `sticky_constants`로 변형 사이의 정적 scene/CS 갱신을 없앤 독립 시험까지 실행했으므로, 다음에는 실제 카메라의 다른 Draw와 전환 주기를 맞춘다. fresh process A와도 비교해 프로세스/드라이버 캐시 수명을 분리한다.
6. **패딩 이미지 차이는 별도 실험으로 정리한다.** 1920×1080과 2000² 각각 한 장, 고정 UV grid, texel-centre/edge 샘플을 읽어 native/padded의 Sample 결과부터 비교한다. 샘플 값이 같고 최종 출력만 다른지 분리한 뒤, 0 byte일 때만 제품 후보로 올린다.

## 제품 적용 후보 — 수정하지 않고 제안만 남김

1. `tools/gpudeco-lab/generate-drawcollapse-shader.py`의 일반 Pass `frag` 생성과 `GpuDecoBatch.shader`: 진단 분기를 기본 배포 PS에서 분리하고, **일반 linear/clamp/normal premultiplied** 전용 keyword/pass를 만든다. 실험의 `actual_lean_alpha`는 실제 VS와 UV region 계산을 유지하되 debug/LOD 합성/point 선택/특수 blend를 제외한 후보다. 텍셀 알파 0 discard는 유지한 후보에서도 이득이 있었다. 해당 기능을 쓰는 구간에는 기존 full PS를 유지해야 한다. 기존 NO_DIRECT_TEXTURES만 켜는 제안은 이번 결과가 뒷받침하지 않는다.
2. `GpuDecoDrawCollapseRenderer.cs::BuildDrawCollapseSpans()`에서 구간의 sampling/wrap/blend/LOD 조건으로 lean 가능 여부를 결정하고 material key에 포함한다. `BindCollapseTextures()`는 기존 주소·레이어·정렬을 보존한다. 실제 shader/material ordering이 바뀌지 않는지 검사해야 한다. `GpuDecoSingleArray.cs::RequireSingleTileFlags()`처럼 조건이 증명되지 않으면 원래 경로로 남기는 형태가 적합하다.
3. 같은 파일의 `PrepareDrawCollapse()`/`BindCollapseTextures()`에서 큰 원본 텍스처를 배열로 재복사하지 않는 기존 direct 정책을 유지한다. 이번 direct 경로가 빠르다는 이유로 48개 한계를 넘거나 draw 순서를 재정렬하지 않는다. 원본 크기 배열 대 direct의 이득은 실제 50초 packet에서 다시 확인해야 한다. 바이트가 다른 padded 경로는 채택하지 않는다.
4. 단순 64/256 분할, depth 제거, 모든 discard 제거, SF_SIMPLE 전역 강제는 채택 근거가 없다. 최종 변경 전 전체 화면 byte compare, 실제 기능별 샘플링/혼합 검증, 정지 장면과 자연 재생, 상태 복원을 각각 통과해야 한다. 실험실의 0 byte는 게임 전체 픽셀 검증을 대신하지 않는다.

## 전수 측정 표

각 변형의 의미는 [README](README.md)와 [main.cpp](main.cpp)에 있으며, P10/P90·정확한 실행 옵션·프레임별 숫자는 [all_results.csv](raw/all_results.csv), `raw/*_frames.csv`, `raw/*_commands.json`에 있다. 아래는 모든 본 측정 결과다. `아니오`를 누락하거나 허용값으로 치환하지 않았다.

| 실행 / 변형 | 층 | GPU ms | 원본 대비 | PS 호출 | 삼각형 | 바이트 같음 |
|---|---:|---:|---:|---:|---:|---|
| main / `sprite_draw` | 30 | 0.6922 | 1.000× | 106,066,689 | 60 | 예 |
| main / `sprite_depth` | 30 | 0.8724 | 1.260× | 106,066,689 | 60 | 예 |
| main / `direct_inst` | 30 | 0.7547 | 1.090× | 106,066,689 | 60 | 예 |
| main / `direct_merged` | 30 | 0.7506 | 1.084× | 106,066,689 | 60 | 예 |
| main / `direct_split1` | 30 | 0.8755 | 1.265× | 106,066,689 | 60 | 예 |
| main / `direct_split64` | 30 | 0.7516 | 1.086× | 106,066,689 | 60 | 예 |
| main / `direct_split256` | 30 | 0.8714 | 1.259× | 106,066,689 | 60 | 예 |
| main / `native_array` | 30 | 0.9482 | 1.370× | 106,066,689 | 60 | 예 |
| main / `padded_array` | 30 | 0.8960 | 1.294× | 106,066,689 | 60 | 아니오 (40,761 byte, 최대 2) |
| main / `alpha_discard` | 30 | 0.7844 | 1.133× | 106,066,689 | 60 | 예 |
| main / `conditional_discard` | 30 | 0.8755 | 1.265× | 106,066,689 | 60 | 예 |
| main / `depth_bound` | 30 | 0.8724 | 1.260× | 106,066,689 | 60 | 예 |
| main / `depth_vary` | 30 | 0.8714 | 1.259× | 106,066,689 | 60 | 예 |
| main / `varyings12` | 30 | 1.1633 | 1.680× | 106,066,689 | 60 | 예 |
| main / `tiny_zero` | 30 | 0.8847 | 1.278× | 106,066,689 | 60 | 예 |
| main / `quarter` | 30 | 0.9073 | 1.311× | 106,066,689 | 60 | 아니오 (9,780,441 byte, 최대 213) |
| main / `flat` | 30 | 0.8806 | 1.272× | 106,066,689 | 60 | 아니오 (13,092,813 byte, 최대 202) |
| main / `actual_inst` | 30 | 1.0752 | 1.553× | 106,066,689 | 60 | 예 |
| main / `actual_merged` | 30 | 1.0742 | 1.552× | 106,066,689 | 60 | 예 |
| main / `actual_direct` | 30 | 0.8940 | 1.291× | 106,066,689 | 60 | 예 |
| main / `actual_small` | 30 | 1.0650 | 1.538× | 106,066,689 | 60 | 예 |
| main / `actual_few` | 30 | 1.0639 | 1.537× | 106,066,689 | 60 | 예 |
| main / `actual_no_discard` | 30 | 1.1971 | 1.729× | 106,066,689 | 60 | 예 |
| main / `actual_no_depth` | 30 | 1.0742 | 1.552× | 106,066,689 | 60 | 예 |
| main / `actual_vary_depth` | 30 | 1.0783 | 1.558× | 106,066,689 | 60 | 예 |
| main / `actual_split1` | 30 | 1.0772 | 1.556× | 106,066,689 | 60 | 예 |
| main / `actual_split64` | 30 | 1.0762 | 1.555× | 106,066,689 | 60 | 예 |
| main / `actual_split256` | 30 | 1.0803 | 1.561× | 106,066,689 | 60 | 예 |
| main / `actual_discard_all` | 30 | 0.4332 | 0.626× | 106,066,689 | 60 | 아니오 (13,040,644 byte, 최대 213) |
| main / `actual_discard_after` | 30 | 0.9462 | 1.367× | 106,066,689 | 60 | 아니오 (13,040,644 byte, 최대 213) |
| main / `actual_quarter` | 30 | 1.0967 | 1.584× | 106,066,689 | 60 | 아니오 (9,780,441 byte, 최대 213) |
| main / `actual_flat` | 30 | 0.8806 | 1.272× | 106,066,689 | 60 | 아니오 (13,109,373 byte, 최대 242) |
| main / `actual_after_flat` | 30 | 1.0967 | 1.584× | 106,066,689 | 60 | 예 |
| main / `actual_after_no_discard` | 30 | 1.2145 | 1.754× | 106,066,689 | 60 | 예 |
| main / `actual_after_restore` | 30 | 1.0792 | 1.559× | 106,066,689 | 60 | 예 |
| main / `sprite_draw` | 60 | 1.7684 | 1.000× | 212,132,139 | 120 | 예 |
| main / `sprite_depth` | 60 | 1.7684 | 1.000× | 212,132,139 | 120 | 예 |
| main / `direct_inst` | 60 | 1.7766 | 1.005× | 212,132,139 | 120 | 예 |
| main / `direct_merged` | 60 | 1.7766 | 1.005× | 212,132,139 | 120 | 예 |
| main / `direct_split1` | 60 | 1.7848 | 1.009× | 212,132,139 | 120 | 예 |
| main / `direct_split64` | 60 | 1.7715 | 1.002× | 212,132,139 | 120 | 예 |
| main / `direct_split256` | 60 | 1.7848 | 1.009× | 212,132,139 | 120 | 예 |
| main / `native_array` | 60 | 1.9538 | 1.105× | 212,132,139 | 120 | 예 |
| main / `padded_array` | 60 | 1.8237 | 1.031× | 212,132,139 | 120 | 아니오 (743 byte, 최대 1) |
| main / `alpha_discard` | 60 | 1.5800 | 0.893× | 212,132,139 | 120 | 예 |
| main / `conditional_discard` | 60 | 1.7797 | 1.006× | 212,132,139 | 120 | 예 |
| main / `depth_bound` | 60 | 1.7848 | 1.009× | 212,132,139 | 120 | 예 |
| main / `depth_vary` | 60 | 1.7766 | 1.005× | 212,132,139 | 120 | 예 |
| main / `varyings12` | 60 | 2.3716 | 1.341× | 212,132,139 | 120 | 예 |
| main / `tiny_zero` | 60 | 1.7869 | 1.010× | 212,132,139 | 120 | 예 |
| main / `quarter` | 60 | 1.8289 | 1.034× | 212,132,139 | 120 | 아니오 (9,820,341 byte, 최대 214) |
| main / `flat` | 60 | 1.7623 | 0.997× | 212,132,139 | 120 | 아니오 (13,156,808 byte, 최대 205) |
| main / `actual_inst` | 60 | 2.2170 | 1.254× | 212,132,139 | 120 | 예 |
| main / `actual_merged` | 60 | 2.2252 | 1.258× | 212,132,139 | 120 | 예 |
| main / `actual_direct` | 60 | 1.7807 | 1.007× | 212,132,139 | 120 | 예 |
| main / `actual_small` | 60 | 2.1944 | 1.241× | 212,132,139 | 120 | 예 |
| main / `actual_few` | 60 | 2.2047 | 1.247× | 212,132,139 | 120 | 예 |
| main / `actual_no_discard` | 60 | 2.5078 | 1.418× | 212,132,139 | 120 | 예 |
| main / `actual_no_depth` | 60 | 2.2364 | 1.265× | 212,132,139 | 120 | 예 |
| main / `actual_vary_depth` | 60 | 2.2252 | 1.258× | 212,132,139 | 120 | 예 |
| main / `actual_split1` | 60 | 2.2252 | 1.258× | 212,132,139 | 120 | 예 |
| main / `actual_split64` | 60 | 2.2262 | 1.259× | 212,132,139 | 120 | 예 |
| main / `actual_split256` | 60 | 2.2354 | 1.264× | 212,132,139 | 120 | 예 |
| main / `actual_discard_all` | 60 | 0.8673 | 0.490× | 212,132,139 | 120 | 아니오 (13,093,673 byte, 최대 214) |
| main / `actual_discard_after` | 60 | 1.9743 | 1.116× | 212,132,139 | 120 | 아니오 (13,093,673 byte, 최대 214) |
| main / `actual_quarter` | 60 | 2.2559 | 1.276× | 212,132,139 | 120 | 아니오 (9,820,341 byte, 최대 214) |
| main / `actual_flat` | 60 | 1.7623 | 0.997× | 212,132,139 | 120 | 아니오 (12,890,156 byte, 최대 229) |
| main / `actual_after_flat` | 60 | 2.2262 | 1.259× | 212,132,139 | 120 | 예 |
| main / `actual_after_no_discard` | 60 | 2.5088 | 1.419× | 212,132,139 | 120 | 예 |
| main / `actual_after_restore` | 60 | 2.2313 | 1.262× | 212,132,139 | 120 | 예 |
| main / `sprite_draw` | 120 | 3.5389 | 1.000× | 424,259,805 | 240 | 예 |
| main / `sprite_depth` | 120 | 3.5379 | 1.000× | 424,259,805 | 240 | 예 |
| main / `direct_inst` | 120 | 3.5707 | 1.009× | 424,259,805 | 240 | 예 |
| main / `direct_merged` | 120 | 3.6045 | 1.019× | 424,259,805 | 240 | 예 |
| main / `direct_split1` | 120 | 3.6106 | 1.020× | 424,259,805 | 240 | 예 |
| main / `direct_split64` | 120 | 3.5994 | 1.017× | 424,259,805 | 240 | 예 |
| main / `direct_split256` | 120 | 3.5942 | 1.016× | 424,259,805 | 240 | 예 |
| main / `native_array` | 120 | 3.9404 | 1.113× | 424,259,805 | 240 | 예 |
| main / `padded_array` | 120 | 3.6536 | 1.032× | 424,259,805 | 240 | 아니오 (9,591 byte, 최대 2) |
| main / `alpha_discard` | 120 | 3.2133 | 0.908× | 424,259,805 | 240 | 예 |
| main / `conditional_discard` | 120 | 3.5748 | 1.010× | 424,259,805 | 240 | 예 |
| main / `depth_bound` | 120 | 3.6096 | 1.020× | 424,259,805 | 240 | 예 |
| main / `depth_vary` | 120 | 3.5932 | 1.015× | 424,259,805 | 240 | 예 |
| main / `varyings12` | 120 | 4.7616 | 1.345× | 424,259,805 | 240 | 예 |
| main / `tiny_zero` | 120 | 3.6178 | 1.022× | 424,259,805 | 240 | 예 |
| main / `quarter` | 120 | 3.7386 | 1.056× | 424,259,805 | 240 | 아니오 (9,847,056 byte, 최대 211) |
| main / `flat` | 120 | 3.5267 | 0.997× | 424,259,805 | 240 | 아니오 (13,058,693 byte, 최대 202) |
| main / `actual_inst` | 120 | 4.3786 | 1.237× | 424,259,805 | 240 | 예 |
| main / `actual_merged` | 120 | 4.3919 | 1.241× | 424,259,805 | 240 | 예 |
| main / `actual_direct` | 120 | 3.7028 | 1.046× | 424,259,805 | 240 | 예 |
| main / `actual_small` | 120 | 4.4524 | 1.258× | 424,259,805 | 240 | 예 |
| main / `actual_few` | 120 | 4.4544 | 1.259× | 424,259,805 | 240 | 예 |
| main / `actual_no_discard` | 120 | 5.0504 | 1.427× | 424,259,805 | 240 | 예 |
| main / `actual_no_depth` | 120 | 4.4954 | 1.270× | 424,259,805 | 240 | 예 |
| main / `actual_vary_depth` | 120 | 4.4954 | 1.270× | 424,259,805 | 240 | 예 |
| main / `actual_split1` | 120 | 4.5548 | 1.287× | 424,259,805 | 240 | 예 |
| main / `actual_split64` | 120 | 4.4954 | 1.270× | 424,259,805 | 240 | 예 |
| main / `actual_split256` | 120 | 4.4974 | 1.271× | 424,259,805 | 240 | 예 |
| main / `actual_discard_all` | 120 | 1.7347 | 0.490× | 424,259,805 | 240 | 아니오 (13,129,312 byte, 최대 211) |
| main / `actual_discard_after` | 120 | 3.9700 | 1.122× | 424,259,805 | 240 | 아니오 (13,129,312 byte, 최대 211) |
| main / `actual_quarter` | 120 | 4.5844 | 1.295× | 424,259,805 | 240 | 아니오 (9,847,056 byte, 최대 211) |
| main / `actual_flat` | 120 | 3.5267 | 0.997× | 424,259,805 | 240 | 아니오 (13,156,992 byte, 최대 241) |
| main / `actual_after_flat` | 120 | 4.4954 | 1.270× | 424,259,805 | 240 | 예 |
| main / `actual_after_no_discard` | 120 | 5.0381 | 1.424× | 424,259,805 | 240 | 예 |
| main / `actual_after_restore` | 120 | 4.4964 | 1.271× | 424,259,805 | 240 | 예 |
| match_ps / `sprite_draw` | 253 | 7.3964 | 1.000× | 894,478,642 | 506 | 예 |
| match_ps / `sprite_depth` | 253 | 7.4527 | 1.008× | 894,478,642 | 506 | 예 |
| match_ps / `direct_inst` | 253 | 6.4993 | 0.879× | 894,478,642 | 506 | 예 |
| match_ps / `direct_merged` | 253 | 7.5305 | 1.018× | 894,478,642 | 506 | 예 |
| match_ps / `native_array` | 253 | 8.2657 | 1.118× | 894,478,642 | 506 | 예 |
| match_ps / `tiny_zero` | 253 | 7.6646 | 1.036× | 894,478,642 | 506 | 예 |
| match_ps / `actual_mixed` | 253 | 8.3026 | 1.123× | 894,478,642 | 506 | 예 |
| match_ps / `actual_lean` | 253 | 8.3958 | 1.135× | 894,478,642 | 506 | 예 |
| match_ps / `actual_lean_alpha` | 253 | 8.4869 | 1.147× | 894,478,642 | 506 | 예 |
| match_ps / `actual_merged` | 253 | 9.4597 | 1.279× | 894,478,642 | 506 | 예 |
| match_ps / `actual_direct` | 253 | 7.8356 | 1.059× | 894,478,642 | 506 | 예 |
| match_ps / `actual_no_discard` | 253 | 10.6557 | 1.441× | 894,478,642 | 506 | 예 |
| match_ps / `actual_split64` | 253 | 9.5017 | 1.285× | 894,478,642 | 506 | 예 |
| match_ps / `actual_split256` | 253 | 9.5017 | 1.285× | 894,478,642 | 506 | 예 |
| match_ps / `actual_quarter` | 253 | 9.6256 | 1.301× | 894,478,642 | 506 | 아니오 (9,869,241 byte, 최대 214) |
| match_ps / `actual_flat` | 253 | 7.4353 | 1.005× | 894,478,642 | 506 | 아니오 (12,746,582 byte, 최대 248) |
| match_ps / `actual_after_flat` | 253 | 9.5355 | 1.289× | 894,478,642 | 506 | 예 |
| match_ps / `actual_after_restore` | 253 | 9.5283 | 1.288× | 894,478,642 | 506 | 예 |
| dense_mesh / `sprite_draw` | 253 | 7.7773 | 1.000× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `sprite_depth` | 253 | 7.7916 | 1.002× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `direct_inst` | 253 | 6.8547 | 0.881× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `direct_merged` | 253 | 6.8946 | 0.887× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `native_array` | 253 | 8.2473 | 1.060× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `tiny_zero` | 253 | 8.1152 | 1.043× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_mixed` | 253 | 8.6897 | 1.117× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_lean` | 253 | 8.7654 | 1.127× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_lean_alpha` | 253 | 8.8054 | 1.132× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_merged` | 253 | 9.9625 | 1.281× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_direct` | 253 | 8.2422 | 1.060× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_no_discard` | 253 | 11.2056 | 1.441× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_split64` | 253 | 9.9082 | 1.274× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_split256` | 253 | 9.9625 | 1.281× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_quarter` | 253 | 10.1663 | 1.307× | 894,478,642 | 32,384 | 아니오 (9,869,242 byte, 최대 214) |
| dense_mesh / `actual_flat` | 253 | 8.2043 | 1.055× | 894,478,642 | 32,384 | 아니오 (12,746,552 byte, 최대 248) |
| dense_mesh / `actual_after_flat` | 253 | 9.9594 | 1.281× | 894,478,642 | 32,384 | 예 |
| dense_mesh / `actual_after_restore` | 253 | 9.9604 | 1.281× | 894,478,642 | 32,384 | 예 |
| alpha_mix / `sprite_draw` | 253 | 7.4107 | 1.000× | 894,478,642 | 506 | 예 |
| alpha_mix / `sprite_depth` | 253 | 7.4445 | 1.005× | 894,478,642 | 506 | 예 |
| alpha_mix / `direct_inst` | 253 | 6.3150 | 0.852× | 894,478,642 | 506 | 예 |
| alpha_mix / `direct_merged` | 253 | 7.5377 | 1.017× | 894,478,642 | 506 | 예 |
| alpha_mix / `native_array` | 253 | 7.7967 | 1.052× | 894,478,642 | 506 | 예 |
| alpha_mix / `tiny_zero` | 253 | 7.5786 | 1.023× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_mixed` | 253 | 8.2964 | 1.120× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_lean` | 253 | 8.3610 | 1.128× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_lean_alpha` | 253 | 8.4070 | 1.134× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_merged` | 253 | 9.4351 | 1.273× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_direct` | 253 | 7.7558 | 1.047× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_no_discard` | 253 | 10.5810 | 1.428× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_split64` | 253 | 9.4392 | 1.274× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_split256` | 253 | 9.4392 | 1.274× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_quarter` | 253 | 9.5293 | 1.286× | 894,478,642 | 506 | 아니오 (9,818,276 byte, 최대 214) |
| alpha_mix / `actual_flat` | 253 | 7.3646 | 0.994× | 894,478,642 | 506 | 아니오 (13,132,654 byte, 최대 254) |
| alpha_mix / `actual_after_flat` | 253 | 9.4341 | 1.273× | 894,478,642 | 506 | 예 |
| alpha_mix / `actual_after_restore` | 253 | 9.4423 | 1.274× | 894,478,642 | 506 | 예 |
| zero_alpha / `sprite_draw` | 253 | 7.3124 | 1.000× | 894,478,642 | 506 | 예 |
| zero_alpha / `sprite_depth` | 253 | 7.3789 | 1.009× | 894,478,642 | 506 | 예 |
| zero_alpha / `direct_inst` | 253 | 6.1184 | 0.837× | 894,478,642 | 506 | 예 |
| zero_alpha / `direct_merged` | 253 | 7.4332 | 1.017× | 894,478,642 | 506 | 예 |
| zero_alpha / `native_array` | 253 | 8.1910 | 1.120× | 894,478,642 | 506 | 예 |
| zero_alpha / `tiny_zero` | 253 | 7.4793 | 1.023× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_mixed` | 253 | 8.1900 | 1.120× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_lean` | 253 | 8.2770 | 1.132× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_lean_alpha` | 253 | 8.3180 | 1.138× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_merged` | 253 | 9.3481 | 1.278× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_direct` | 253 | 7.6493 | 1.046× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_no_discard` | 253 | 10.4847 | 1.434× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_split64` | 253 | 9.3501 | 1.279× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_split256` | 253 | 9.3512 | 1.279× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_quarter` | 253 | 9.3553 | 1.279× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_flat` | 253 | 7.2909 | 0.997× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_after_flat` | 253 | 9.3061 | 1.273× | 894,478,642 | 506 | 예 |
| zero_alpha / `actual_after_restore` | 253 | 9.3174 | 1.274× | 894,478,642 | 506 | 예 |
| same_texture / `sprite_draw` | 253 | 7.4598 | 1.000× | 894,478,642 | 506 | 예 |
| same_texture / `sprite_depth` | 253 | 7.4732 | 1.002× | 894,478,642 | 506 | 예 |
| same_texture / `direct_inst` | 253 | 7.4721 | 1.002× | 894,478,642 | 506 | 예 |
| same_texture / `direct_merged` | 253 | 7.4732 | 1.002× | 894,478,642 | 506 | 예 |
| same_texture / `native_array` | 253 | 7.7292 | 1.036× | 894,478,642 | 506 | 예 |
| same_texture / `tiny_zero` | 253 | 7.5141 | 1.007× | 894,478,642 | 506 | 예 |
| same_texture / `actual_mixed` | 253 | 10.1857 | 1.365× | 894,478,642 | 506 | 예 |
| same_texture / `actual_lean` | 253 | 8.0835 | 1.084× | 894,478,642 | 506 | 예 |
| same_texture / `actual_lean_alpha` | 253 | 8.0845 | 1.084× | 894,478,642 | 506 | 예 |
| same_texture / `actual_merged` | 253 | 10.1868 | 1.366× | 894,478,642 | 506 | 예 |
| same_texture / `actual_direct` | 253 | 8.0538 | 1.080× | 894,478,642 | 506 | 예 |
| same_texture / `actual_no_discard` | 253 | 10.2431 | 1.373× | 894,478,642 | 506 | 예 |
| same_texture / `actual_split64` | 253 | 10.1868 | 1.366× | 894,478,642 | 506 | 예 |
| same_texture / `actual_split256` | 253 | 10.1868 | 1.366× | 894,478,642 | 506 | 예 |
| same_texture / `actual_quarter` | 253 | 10.3035 | 1.381× | 894,478,642 | 506 | 아니오 (9,871,560 byte, 최대 214) |
| same_texture / `actual_flat` | 253 | 7.4353 | 0.997× | 894,478,642 | 506 | 아니오 (12,548,928 byte, 최대 118) |
| same_texture / `actual_after_flat` | 253 | 10.1837 | 1.365× | 894,478,642 | 506 | 예 |
| same_texture / `actual_after_restore` | 253 | 10.1745 | 1.364× | 894,478,642 | 506 | 예 |
| full_screen / `sprite_draw` | 253 | 9.2140 | 1.000× | 1,113,858,144 | 506 | 예 |
| full_screen / `sprite_depth` | 253 | 9.2539 | 1.004× | 1,113,858,144 | 506 | 예 |
| full_screen / `direct_inst` | 253 | 8.0691 | 0.876× | 1,113,858,144 | 506 | 예 |
| full_screen / `direct_merged` | 253 | 9.3737 | 1.017× | 1,113,858,144 | 506 | 예 |
| full_screen / `native_array` | 253 | 10.2953 | 1.117× | 1,113,858,144 | 506 | 예 |
| full_screen / `tiny_zero` | 253 | 9.4566 | 1.026× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_mixed` | 253 | 10.3045 | 1.118× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_lean` | 253 | 10.4397 | 1.133× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_lean_alpha` | 253 | 10.3793 | 1.126× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_merged` | 253 | 11.7852 | 1.279× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_direct` | 253 | 9.6461 | 1.047× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_no_discard` | 253 | 13.2383 | 1.437× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_split64` | 253 | 11.7811 | 1.279× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_split256` | 253 | 11.7955 | 1.280× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_quarter` | 253 | 11.9378 | 1.296× | 1,113,858,144 | 506 | 아니오 (11,145,494 byte, 최대 214) |
| full_screen / `actual_flat` | 253 | 9.2928 | 1.009× | 1,113,858,144 | 506 | 아니오 (14,351,899 byte, 최대 234) |
| full_screen / `actual_after_flat` | 253 | 11.7780 | 1.278× | 1,113,858,144 | 506 | 예 |
| full_screen / `actual_after_restore` | 253 | 11.7791 | 1.278× | 1,113,858,144 | 506 | 예 |
| original_native / `sprite_draw` | 253 | 7.3974 | 1.000× | 894,478,642 | 506 | 예 |
| original_native / `builtin_draw` | 253 | 7.3974 | 1.000× | 894,478,642 | 506 | 예 |
| original_native / `implicit_draw` | 253 | 7.3984 | 1.000× | 894,478,642 | 506 | 예 |
| original_native / `direct_inst` | 253 | 6.5372 | 0.884× | 894,478,642 | 506 | 예 |
| original_native / `native_array` | 253 | 7.8305 | 1.059× | 894,478,642 | 506 | 예 |
| original_native / `actual_lean_alpha` | 253 | 8.5381 | 1.154× | 894,478,642 | 506 | 예 |
| original_native / `actual_merged` | 253 | 9.5068 | 1.285× | 894,478,642 | 506 | 예 |
| original_native / `actual_direct` | 253 | 7.8828 | 1.066× | 894,478,642 | 506 | 예 |
| original_native / `actual_after_restore` | 253 | 9.5877 | 1.296× | 894,478,642 | 506 | 예 |
| original_native / `sprite_repeat` | 253 | 7.4998 | 1.014× | 894,478,642 | 506 | 예 |
| cache1024 / `sprite_draw` | 253 | 7.3636 | 1.000× | 894,478,642 | 506 | 예 |
| cache1024 / `builtin_draw` | 253 | 7.3646 | 1.000× | 894,478,642 | 506 | 예 |
| cache1024 / `implicit_draw` | 253 | 7.3646 | 1.000× | 894,478,642 | 506 | 예 |
| cache1024 / `direct_inst` | 253 | 5.8839 | 0.799× | 894,478,642 | 506 | 예 |
| cache1024 / `native_array` | 253 | 8.0507 | 1.093× | 894,478,642 | 506 | 예 |
| cache1024 / `actual_lean_alpha` | 253 | 8.0589 | 1.094× | 894,478,642 | 506 | 예 |
| cache1024 / `actual_merged` | 253 | 8.9416 | 1.214× | 894,478,642 | 506 | 예 |
| cache1024 / `actual_direct` | 253 | 6.9018 | 0.937× | 894,478,642 | 506 | 예 |
| cache1024 / `actual_after_restore` | 253 | 8.9887 | 1.221× | 894,478,642 | 506 | 예 |
| cache1024 / `sprite_repeat` | 253 | 7.3738 | 1.001× | 894,478,642 | 506 | 예 |
| cache256 / `sprite_draw` | 253 | 7.3288 | 1.000× | 894,478,642 | 506 | 예 |
| cache256 / `builtin_draw` | 253 | 7.3288 | 1.000× | 894,478,642 | 506 | 예 |
| cache256 / `implicit_draw` | 253 | 7.3636 | 1.005× | 894,478,642 | 506 | 예 |
| cache256 / `direct_inst` | 253 | 6.0273 | 0.822× | 894,478,642 | 506 | 예 |
| cache256 / `native_array` | 253 | 7.9555 | 1.086× | 894,478,642 | 506 | 예 |
| cache256 / `actual_lean_alpha` | 253 | 7.9616 | 1.086× | 894,478,642 | 506 | 예 |
| cache256 / `actual_merged` | 253 | 8.8832 | 1.212× | 894,478,642 | 506 | 예 |
| cache256 / `actual_direct` | 253 | 6.6406 | 0.906× | 894,478,642 | 506 | 예 |
| cache256 / `actual_after_restore` | 253 | 8.8822 | 1.212× | 894,478,642 | 506 | 예 |
| cache256 / `sprite_repeat` | 253 | 7.3738 | 1.006× | 894,478,642 | 506 | 예 |
| same_exact / `sprite_draw` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `builtin_draw` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `implicit_draw` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `sprite_inst_same` | 253 | 7.4260 | 1.000× | 894,478,642 | 506 | 예 |
| same_exact / `direct_inst` | 253 | 7.4598 | 1.005× | 894,478,642 | 506 | 예 |
| same_exact / `native_array` | 253 | 7.7189 | 1.039× | 894,478,642 | 506 | 예 |
| same_exact / `actual_lean_alpha` | 253 | 8.1295 | 1.095× | 894,478,642 | 506 | 예 |
| same_exact / `actual_merged` | 253 | 10.1868 | 1.372× | 894,478,642 | 506 | 예 |
| same_exact / `actual_direct` | 253 | 8.0261 | 1.081× | 894,478,642 | 506 | 예 |
| same_exact / `actual_after_restore` | 253 | 10.1868 | 1.372× | 894,478,642 | 506 | 예 |
| same_exact / `sprite_repeat` | 253 | 7.4732 | 1.006× | 894,478,642 | 506 | 예 |
| rop_native / `sprite_draw` | 253 | 7.3933 | 1.000× | 894,478,642 | 506 | 예 |
| rop_native / `flat` | 253 | 7.4179 | 1.003× | 894,478,642 | 506 | 아니오 (13,161,141 byte, 최대 204) |
| rop_native / `actual_merged` | 253 | 9.3870 | 1.270× | 894,478,642 | 506 | 예 |
| rop_native / `actual_direct` | 253 | 7.7537 | 1.049× | 894,478,642 | 506 | 예 |
| rop_native / `actual_after_restore` | 253 | 9.4597 | 1.280× | 894,478,642 | 506 | 예 |
| rop_native / `sprite_repeat` | 253 | 7.4568 | 1.009× | 894,478,642 | 506 | 예 |
| rop_native / `sprite_noblend` | 253 | 7.5438 | 1.020× | 894,478,642 | 506 | 아니오 (17,549,440 byte, 최대 255) |
| rop_native / `flat_noblend` | 253 | 7.4353 | 1.006× | 894,478,642 | 506 | 아니오 (17,548,677 byte, 최대 245) |
| rop_native / `actual_noblend` | 253 | 9.4003 | 1.271× | 894,478,642 | 506 | 아니오 (17,546,464 byte, 최대 255) |
| rop_native / `actual_direct_noblend` | 253 | 7.7619 | 1.050× | 894,478,642 | 506 | 아니오 (17,546,464 byte, 최대 255) |
| rop_cache256 / `sprite_draw` | 253 | 7.3288 | 1.000× | 894,478,642 | 506 | 예 |
| rop_cache256 / `flat` | 253 | 7.4230 | 1.013× | 894,478,642 | 506 | 아니오 (13,161,085 byte, 최대 204) |
| rop_cache256 / `actual_merged` | 253 | 8.7839 | 1.199× | 894,478,642 | 506 | 예 |
| rop_cache256 / `actual_direct` | 253 | 6.5935 | 0.900× | 894,478,642 | 506 | 예 |
| rop_cache256 / `actual_after_restore` | 253 | 8.8320 | 1.205× | 894,478,642 | 506 | 예 |
| rop_cache256 / `sprite_repeat` | 253 | 7.3708 | 1.006× | 894,478,642 | 506 | 예 |
| rop_cache256 / `sprite_noblend` | 253 | 7.4383 | 1.015× | 894,478,642 | 506 | 아니오 (17,549,440 byte, 최대 255) |
| rop_cache256 / `flat_noblend` | 253 | 7.4353 | 1.015× | 894,478,642 | 506 | 아니오 (17,549,349 byte, 최대 245) |
| rop_cache256 / `actual_noblend` | 253 | 8.7337 | 1.192× | 894,478,642 | 506 | 아니오 (17,546,464 byte, 최대 255) |
| rop_cache256 / `actual_direct_noblend` | 253 | 6.5526 | 0.894× | 894,478,642 | 506 | 아니오 (17,546,464 byte, 최대 255) |
| sticky_constants / `sprite_draw` | 253 | 7.3933 | 1.000× | 894,478,642 | 506 | 예 |
| sticky_constants / `actual_merged` | 253 | 9.3870 | 1.270× | 894,478,642 | 506 | 예 |
| sticky_constants / `actual_flat_first` | 253 | 7.4322 | 1.005× | 894,478,642 | 506 | 아니오 (12,746,582 byte, 최대 248) |
| sticky_constants / `actual_restore1` | 253 | 9.3891 | 1.270× | 894,478,642 | 506 | 예 |
| sticky_constants / `actual_quarter` | 253 | 9.5048 | 1.286× | 894,478,642 | 506 | 아니오 (9,869,241 byte, 최대 214) |
| sticky_constants / `actual_restore2` | 253 | 9.4607 | 1.280× | 894,478,642 | 506 | 예 |
| sticky_constants / `actual_flat_second` | 253 | 7.4353 | 1.006× | 894,478,642 | 506 | 아니오 (12,746,582 byte, 최대 248) |
| sticky_constants / `actual_restore3` | 253 | 9.4597 | 1.280× | 894,478,642 | 506 | 예 |
| sticky_constants / `actual_no_discard` | 253 | 10.6537 | 1.441× | 894,478,642 | 506 | 예 |
| sticky_constants / `actual_restore4` | 253 | 9.4996 | 1.285× | 894,478,642 | 506 | 예 |
| sticky_constants / `sprite_repeat` | 253 | 7.4557 | 1.008× | 894,478,642 | 506 | 예 |

## 실패·보존 상태

- 최초 링크의 `IID_ID3D11ShaderReflection` 미해결은 dxguid.lib 추가로 수정했다. 첫 preview에서 after_flat 이름이 flat 조건에 다시 걸리는 실험실 버그를 발견해 **본 main 실행 전** 수정했다. 그 12프레임 smoke 값은 결론에 포함하지 않았다.
- refinement의 최초 cmd 호출에서 현재 폴더 exe 검색에 실패했고 `.\roplab.exe`로 바꾸어 전체 순차 실행을 완료했다. 실패/성공 상태를 `raw/refinement_status.txt`에 모두 보존했다.
- 디버그 레이어는 구성요소 누락으로 실패한 채이며, 기본 하드웨어 실행은 완료했다. 실패를 성공으로 치환하지 않았다.
- 게임 실행·DLL 설치·제품 코드 편집·커밋·기존 변경 복원/삭제는 하지 않았다. 모든 새 파일은 `tools/roplab/` 안에 있다. 측정 프로세스는 종료됐고 마지막 GPU 사용률은 0%였다.
