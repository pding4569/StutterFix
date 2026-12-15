# load-t2 결과

`E:/StutterFixWork/wt-loadT`, `claude/load-t`. 이전 게임 로그에서 단순 `CreateExternalTexture`는 네 형식 모두 `isReadable=True`였다. 호출 직후 SRV 참조 수는 RGBA32·BC7이 2, DXT1·DXT5가 1이었다. 이 수치는 이번 교체 경로의 소유권 판정에 재사용하지 않았다.

## 구현과 확인 범위

- **ShellUpdate.** 작업 스레드가 최종 바이트로 D3D11 텍스처와 SRV를 만든다. 메인 스레드는 최종 크기·형식·단일 밉에 두 초기화 생략 플래그를 설정하는 `createUninitialized: true`로 Unity 텍스처를 만들고, `Apply(false, true)` 후 `UpdateExternalTexture`를 호출한다. 기존 장식 로드 지점에서 채택되면 메인 스레드의 `Reinitialize`와 `LoadRawTextureData`를 건너뛴다. 형식별 첫 채택에서 Unity가 반환한 네이티브 포인터를 SRV의 리소스와 대조한다. 매 채택에서 크기·형식·색 공간·밉·`isReadable=False`를 검사한다. 실패하면 그 배치의 해당 형식을 원래 업로드로 돌린다.
- **ExternalApply.** `CreateExternalTexture` 직후 `Apply(false, true)`를 호출하는 비교 후보다. 읽기 불가 전환, 리소스 유지, 바이트 보존을 모두 검증해야 한다. AUTOTEST의 `mode external`로 선택한다. 일반 빌드의 경로는 ShellUpdate이고 `NativeTexCreate` 기본값은 꺼져 있다.
- **수명.** 모드가 가진 생성 참조는 한 개다. Unity가 SRV를 빌려 쓰는 형식은 이 참조로 살아 있고, Unity가 추가 참조를 획득한 형식은 Unity가 자기 참조를 해제한다. 모드는 두 경우 모두 Unity 텍스처 파괴 감지 뒤 최소 4프레임 후 자기 참조 한 개를 해제한다. COM 반환값은 형식·단계별로 기록한다. 호출 직후 관측한 값에는 렌더 스레드의 임시 참조가 섞일 수 있다. [Microsoft IUnknown::AddRef](https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iunknown-addref)
- **교체 판정.** Probe는 D3D11 private-data 감시자를 기존 리소스와 새 리소스에 붙인다. 감시자는 리소스의 수명을 연장하지 않는다. 교체 텍스처가 살아 있는 동안 기존 리소스가 파괴되고, 텍스처와 모드 참조를 정리한 뒤 새 리소스도 파괴되는지 본다. Unity는 `UpdateExternalTexture`를 외부 래퍼에 대해 설명하며 일반 Unity 텍스처 교체 동작은 게임에서 판정해야 한다. [Microsoft SetPrivateDataInterface](https://learn.microsoft.com/en-us/windows/win32/api/d3d11/nf-d3d11-id3d11devicechild-setprivatedatainterface) · [Unity 6000.3 UpdateExternalTexture](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/texture2d/updateexternaltexture)

MSVC·ISPC 네이티브 빌드, Player 및 PlayerAuto 빌드 오류 0. 두 관리 DLL의 내장 네이티브 바이트가 `native/sfnative.dll`과 일치한다. 별도 D3D11 WARP 프로세스에서 네 형식의 typeless·UNorm·sRGB 12개에 대해 작업 스레드 생성, staging 원시 바이트, 리소스 식별, 감시자와 대여·추가 참조 해제를 확인했다. 게임 실행·DLL 설치·커밋은 하지 않았다. Unity 교체의 성공 여부와 로딩 시간 개선은 아래 시험이 필요하다.

## Claude 게임 시험

`bin/PlayerAuto/StutterFix.dll`을 사용한다. 메뉴에서 각 probe를 별도 묶음으로 돌린다. 형식 실패도 참조와 메모리를 정리한 뒤 묶음을 실패 처리하므로 두 번째 후보는 별도로 실행한다.

```text
keep
timeout 90
wait 4
nativetex status
nativetex probe shell
```

```text
keep
timeout 90
wait 4
nativetex probe external
```

- 네 형식 각각 `metadata_equal=True raw_diff=0 array_diff=0 sampled_diff=0`. `phase=live`에는 `bound=True old_alive=False new_alive=True`. ShellUpdate에서 `old_present=True`이면 실제 기존 리소스의 파괴를 관측한 것이다. `old_present=False`면 교체 전에 감시할 네이티브 포인터가 없었던 경우다.
- `before_bind → after_bind → before_destroy → destroyed → before_release → released`의 실제 형식별 SRV 수를 남긴다. 마지막에는 `final_srv_refs=0 old_alive=False new_alive=False`와 `live=0 live_bytes=0`을 확인한다. 리소스의 COM 반환값과 리소스 파괴 감시값은 별도로 해석한다.
- `NATIVETEX_ACCOUNTING`의 페이로드 크기와 두 Unity 객체의 추정 바이트를 대조한다. 시작·live·drained의 Unity 텍스처 집계와 PDH 전용·공유 VRAM도 본다. Unity 집계 0과 PDH `-1`은 해당 값의 증거로 사용할 수 없다. Probe는 기존 포인터 확인을 위해 교체 전에 렌더 스레드를 동기화하므로 실맵 성능은 별도 측정한다.

### 실맵 A/B

Arche, DDONGSSADA, HELLO 2026에 같은 설정·예열된 디스크 캐시를 사용한다. `<맵>`에는 전체 `.adofai` 경로를, 라벨에는 맵별 고유 이름을 넣는다. Probe를 통과한 후보를 B에 지정한다.

```text
keep
timeout 600
set NativeTexCreate false
loadb audit on
decoload dump loadt2-arche-a
game <맵>
decoload check
loadb audit status
nativetex close
loadb audit off
```

```text
keep
timeout 600
nativetex mode shell
set NativeTexCreate true
loadb audit on
nativetex verify on
decoload dump loadt2-arche-b
game <맵>
nativetex check
decoload check
loadb audit status
decoload compare loadt2-arche-a loadt2-arche-b
nativetex verify off
nativetex close
loadb audit off
```

ExternalApply는 B의 첫 모드 명령을 `nativetex mode external`로 바꾼다. `NATIVETEX_VERIFY checked`와 `NATIVETEX_OPEN wrapped`가 같은 양수이고 차이와 오류는 0이어야 한다. 양쪽 `LOADB_IMAGE_AUDIT` 완료·기록 수·해시와 `DECOLOAD_COMPARE equal`을 확인한다. 실맵에서 채택 0장인 형식은 미검증으로 남긴다. RGBA32를 따로 볼 때는 양쪽 `ImageOffload=false`, DXT를 따로 볼 때는 PACL2 비활성 상태에서 양쪽 `LowCompressImages=true`와 예열 DXT 캐시를 쓴다. GpuDeco 배열을 켠 판에서도 초기 복사와 재생 중 이미지 교체를 대조한다.

성능은 새 프로세스에서 같은 캐시로 ABBA를 수행한다. 각 판에 `keep`, `timeout 600`, 모드·옵션 설정, `decoload time <라벨>`, `game <맵>`, `nativetex close`만 사용한다. `NATIVETEX_OPEN`의 `ctor_ms apply_ms update_ms binding_check_ms wrap_main_ms`, 이미지 로그의 넣기·기다림, 전체 열기 시간을 대조한다. 특히 초기화 플래그는 생성 단계에 적용된다. `Apply`가 빈 텍스처 업로드 비용을 남기는지 실측으로 판정한다. [Unity 6000.3 Apply](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/texture2d/apply)

VRAM은 예열 메뉴에서 `nativetex memory menu-0`을 찍고, 검증 읽기를 끈 상태에서 `game <맵> → wait 4 → nativetex memory open-1 → nativetex close → nativetex memory menu-1`을 3회 반복한다. A/B 모두 집계한다. B의 메뉴 표본에서 `live=0 live_bytes=0`과 `released_srv_nonzero` 증가 0을 확인한다. 열린 상태의 Unity 텍스처 바이트와 실제 전용·공유 VRAM을 A와 대조하고, 메뉴 표본에서 반복 증가 여부를 확인한다. 합성 probe와 맵 A/B 결과가 확보될 때까지 기본값은 꺼 둔다.
