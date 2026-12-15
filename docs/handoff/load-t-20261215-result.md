# load-t 작업 결과

작업 위치는 `E:/StutterFixWork/wt-loadT`, 브랜치는 `claude/load-t`다. `NativeTexCreate` 기본값은 `false`다. 네이티브와 관리 DLL을 작업 폴더에서 빌드했다. 게임 안 검증은 아래 자동 시험으로 이어서 실행할 수 있다.

## 구현

- `ImagePrefetch` 작업 스레드가 준비한 바이트로 `sfnative`가 초기 데이터 포함 D3D11 텍스처와 SRV를 만든다. Unity 텍스처의 `GetNativeTexturePtr()`에서 장치를 얻고 `SINGLETHREADED` 장치를 거른다. 원래 Unity 업로드로 만든 작은 텍스처에서 리소스 DXGI 형식, Unity `graphicsFormat`, 샘플러 기본값을 읽는다. 메인 스레드는 준비가 끝난 장식 스프라이트에 `CreateExternalTexture`를 호출한다.
- `TextureManager.GetOrAddSprite`에서 실제 `LoadTexture`를 호출하는 구간과 `LoadTexture`의 생성·`LoadImage` 구간만 연결했다. 파일 존재 확인, 로드 상태, 이름, Repeat 설정, 크기 보정과 형태 데이터 등록은 기존 처리를 사용한다. 외부 래퍼의 형식·크기·밉 수·읽기 가능 여부가 예상과 다르면 그 배치의 해당 형식을 중단하고 원래 업로드로 진행한다.
- BC7·BC1은 디스크 캐시와 작업 스레드에서 완료한 압축을 지원한다. DXT5·DXT1은 PACL2가 비활성이고 저사양 압축 옵션의 기존 직접 업로드 조건을 충족한 경우에만 적용한다. RGBA32는 ImageOffload가 맡길 수 있는 PNG를 제외한다. 편집기, 내부·번들 맵, `AddTexture` 및 별도 `ShrinkImage`가 필요한 경우, 안전 모드, PACL2 손실 압축은 기존 업로드를 사용한다. 메인 스레드가 마친 BC7 압축도 기존 업로드로 처리한다.
- 준비 중인 네이티브 GPU 페이로드는 배치당 128 MiB로 제한한다. 인계 또는 포기 전까지 원본 CPU 바이트를 보유한다. 사용하지 않은 SRV와 배치 장치 참조는 중단·종료 때 정리한다. 사용된 SRV는 게임의 텍스처가 파괴된 것을 확인한 뒤 최소 4프레임 후 해제한다. 게임이 보유한 텍스처가 모드 언로드 뒤 살아 있으면 수명 추적기가 그 자원만 계속 추적하고, 모두 해제되면 자신도 제거한다.

## 호환 경로

| 경로 | 코드에서 확인한 동작 |
| --- | --- |
| `TextureManager.CustomSprite`, `CustomTexture`, `UnloadSprite`, `scnGame.OnDestroy` | 장식 스프라이트의 생성은 FullRect다. 게임의 Dispose가 텍스처를 Destroy한다. `OnDestroy`에서 전체 홀더를 비운다. `AddTexture`를 쓰는 `CustomTexture`는 기존 생성 경로다. |
| `ImagePrefetch.FreePreviousLevel`, `TransitionFix`, `VramGuard`, `LeakGuard` | 맵 전환과 한도 변경은 기존 `UnloadSprite` 및 재캐시 경로를 사용한다. VRAM 한도와 축소/패딩 계획은 기존대로 적용한다. LeakGuard의 CFR 버퍼와 에디터 정리는 외부 장식 텍스처를 직접 소유하거나 수정하지 않는다. |
| `ImageOffload.Prepared`, `RecordUpload`, 복원 경로 | 맡기기·복원은 PNG 출처가 있는 읽기 불가 RGBA32를 대상으로 한다. 그 후보는 기존 업로드에 남긴다. BC 계열은 복원 대상 형식에서 제외된다. |
| `GpuDecoDrawCollapseRenderer` | 공통 크기로 모은 배열과 동일 크기 배열 모두 `Graphics.CopyTexture`의 영역 복사를 사용한다. 큰 소스는 2D 텍스처를 직접 샘플링한다. |
| `GpuDecoImageArrayReuse` | 이미지 교체 시 2D 소스를 임대 슬라이스로 복사한다. 참조 배열도 같은 영역 복사를 사용한다. 스크래치와 마커 복사는 배열에서 시작한다. |
| `DecoRender` | 밉 샘플용 2D→2D 복사를 사용한다. 외부 장식 텍스처는 밉이 1개다. |

게임 밖에서는 MSVC·ISPC로 `native/sfnative.dll`을 다시 빌드했다. 별도 D3D11 WARP 프로세스에서 RGBA32·BC1·DXT5·BC7의 typeless·UNorm·sRGB 리소스 12개를 작업 스레드에서 생성했다. 각 리소스를 staging으로 복사한 바이트 차이는 0이었고 SRV의 최종 Release 반환값은 모두 0이었다. 잘못된 페이로드 크기와 `SINGLETHREADED` 장치도 거부됐다.

`dotnet build -c Release -p:Edition=Player`와 `dotnet build -c Release -p:Edition=Player -p:AutoTestBuild=1`은 오류 0이다. 출력은 `bin/Player/StutterFix.dll`과 `bin/PlayerAuto/StutterFix.dll`이다. 두 DLL에 내장된 `sfnative.dll`의 SHA-256이 빌드한 파일과 같다. 게임 DLL의 원본 IL을 읽어 두 트랜스파일러가 각각 의도한 호출 한 곳을 교체하고 `Apply`, 이름, 반복 모드, 축소 호출을 보존하는 것도 확인했다. 게임 실행, Mods 폴더 설치, 커밋은 하지 않았다.

## 게임 자동 시험

`bin/PlayerAuto/StutterFix.dll`로 실행한다. 예시의 `<맵 전체 경로>`를 실제 `.adofai` 경로로 바꾼다. `keep`을 써야 다음 명령 묶음까지 게임이 남는다.

### 1. 형식·배열 복사·COM 수명

```text
keep
nativetex status
nativetex probe
wait 4
nativetex memory probe-end
```

상태에서 `exports=True factory=True sprite=True`를 확인한다. `NATIVETEX_PROBE`는 각 형식에서 `metadata_equal=True raw_diff=0 array_diff=0 sampled_diff=0`이어야 한다. 원래 경로와 외부 경로에서 읽기 가능한 배열과 GPU 전용 배열에 각각 복사한다. 두 슬라이스를 각각 원본과 대조하므로 복사가 둘 다 무시된 경우도 걸린다.

`NATIVETEX_REF`에서 같은 형식의 `before_wrap → wrapped → before_destroy → destroyed → before_release → released`를 본다. Unity의 추가 참조 여부는 단계별 SRV와 리소스 수를 대조해 판단한다. `released srv_refs=0`, `live=0 live_bytes=0`을 확인한다. 리소스의 COM 반환값은 진단용이다. WARP에서는 SRV가 리소스를 정상적으로 사용할 때도 리소스의 외부 참조 수가 0으로 보였다.

### 2. 실제 맵의 바이트와 장식 상태

Arche, DDONGSSADA, HELLO 2026을 같은 설정과 충분히 예열된 같은 디스크 캐시로 각각 실행한다. 각 맵에 대해 아래 A/B를 실행한다. `arche`는 맵별 고유 라벨로 바꾼다.

```text
keep
timeout 600
set NativeTexCreate false
loadb audit on
decoload dump loadt-arche-a
game <맵 전체 경로>
decoload check
loadb audit status
loadb audit off
nativetex close
```

```text
keep
timeout 600
set NativeTexCreate true
loadb audit on
nativetex verify on
decoload dump loadt-arche-b
game <맵 전체 경로>
nativetex check
nativetex status
decoload check
loadb audit status
decoload compare loadt-arche-a loadt-arche-b
nativetex verify off
loadb audit off
nativetex close
```

- `NATIVETEX_OPEN wrapped>0`을 확인한다. 후보 판의 `NATIVETEX_VERIFY checked`가 그 판의 `wrapped`와 같고 `bytes>0 images_different=0 bytes_different=0 errors=0`이어야 한다. 비교는 실제로 채택된 텍스처를 같은 페이로드의 원래 Unity 업로드로 다시 만든 뒤 양쪽 GPU에서 읽어 수행한다.
- 두 판의 `LOADB_IMAGE_AUDIT`는 `completed=True records>0 missed=0` 및 같은 기록 수·해시를 요구한다. 업로드 입력 바이트와 `LoadTexture` 반환 직전의 텍스처 속성·축소 메타데이터를 해시에 넣는다. 이전 DLL의 해시와는 계산 시점과 항목이 다르다. 장식은 `DECOLOAD_COMPARE equal`을 확인한다.
- 기본 설정 판에 RGBA32 또는 DXT5 채택이 없다면, 해당 형식의 실제 맵 검증을 따로 한다. RGBA32는 두 판에 `set ImageOffload false`를 적용한다. DXT5는 PACL2 비활성 상태에서 두 판에 `set LowCompressImages true`를 적용하고 DXT 캐시를 예열한다. 지원 형식 중 하나가 0장이어도 그 형식의 실맵 검증을 통과한 것으로 세지 않는다.
- GPU 장식 배열을 실제로 쓰는 설정의 판도 대조한다. 초기 배열 업로드, 재생 중 이미지 교체와 임대 슬라이스 복사, 큰 이미지의 직접 샘플링을 확인한다. 위 합성 배열 시험은 전체 GpuDeco 재생 결과 검증과 별개다.

### 3. 반복 열기·닫기와 시간

```text
keep
timeout 600
set NativeTexCreate true
wait 4
nativetex memory menu-0
game <맵 전체 경로>
nativetex memory open-1
nativetex close
nativetex memory menu-1
game <맵 전체 경로>
nativetex memory open-2
nativetex close
nativetex memory menu-2
game <맵 전체 경로>
nativetex memory open-3
nativetex close
nativetex memory menu-3
```

`nativetex close`는 게임의 메뉴 복귀를 쓰고, 메뉴가 안정된 뒤 외부 텍스처 추적이 0이 될 때까지 기다린다. 반복 뒤 `live`와 `live_bytes`가 0이고 `released_srv_nonzero`가 늘지 않아야 한다. 같은 순서를 옵션 끔으로도 반복해 첫 실행의 캐시 증가와 전용·공유 VRAM, private bytes, working set의 반복 증가를 구분한다. PDH가 `-1`이면 해당 카운터의 표본을 다시 확보한다. DD와 PLUM은 `ImageOffload=true`로 곡을 재생해 기존 맡기기·복원 로그도 대조한다.

성능은 각 판 새 프로세스, 같은 예열 캐시로 ABBA를 실행한다. `nativetex verify`, `loadb audit`, `decoload dump`를 끄고 `decoload time <라벨>`만 사용할 수 있다. 맵 열기 시간과 이미지 로그의 `텍스처 불러오기`, `넣기`, `기다림`을 본다. `NATIVETEX_OPEN`에는 세팅 시간, 작업 스레드 생성 시간 합계, 메인 스레드 래핑 시간, 채택·실패·예산 제한 수가 있다. 작업 스레드 합계는 메인 스레드 시간과 겹친다.

## 남은 판정

실제 Unity D3D11에서 `CreateExternalTexture`가 읽기 불가로 돌아오는지, 샘플링·복사·원시 읽기가 같은지, Destroy 뒤 Unity의 COM 참조가 빠지는지, 맵 반복 시 메모리 증가가 없는지, 실제 열기 시간이 줄어드는지는 아직 측정하지 않았다. 기기에서 압축 포맷의 raw readback을 지원하지 않으면 검증이 오류로 끝난다. 카운터를 성공으로 해석하지 말고 해당 기기에서 원시 바이트 대조를 확보한 뒤 켠다. 소스 업로드 바이트의 일치만으로 게임 안 판정을 마치지 않는다.

Unity의 D3D11 외부 텍스처 포인터 규약과 Microsoft의 장치 스레딩 규약을 참고했다. [Unity CreateExternalTexture](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Texture2D.CreateExternalTexture.html) · [Microsoft D3D11 장치 스레딩](https://learn.microsoft.com/en-us/windows/win32/direct3d11/overviews-direct3d-11-devices-intro)
