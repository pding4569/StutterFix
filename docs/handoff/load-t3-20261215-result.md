# load-t3 결과

`E:/StutterFixWork/wt-loadT`, `claude/load-t`. [12월 15일 게임 로그](load-t2-probe-1215.txt)에서 ShellUpdate는 네 형식 모두 새 리소스에 바인딩됐고, 기존 리소스가 파괴됐으며 마지막 SRV 참조 수가 0이었다. RGBA32의 세 비교는 차이 0이었다. DXT1·DXT5·BC7은 GPU 직접 읽기 단계에서 실패했다. 모든 형식에서 `isReadable=True`였던 ExternalApply와 해당 AUTOTEST 선택지를 제거했다. `NativeTexCreate` 기본값은 꺼져 있다.

Probe와 실맵 `nativetex verify on`은 원래 업로드 순서(`Reinitialize → LoadRawTextureData → Apply(false, true)`)로 만든 기준 텍스처와 ShellUpdate 텍스처를 각각 같은 크기의 선형 RGBA8 RenderTexture에 그린 뒤 GPU에서 읽는다. 실맵 RGBA32는 기존 원시 바이트 비교를 쓴다. Probe는 RGBA32 원시 바이트 비교도 남겼으며, 네 형식 모두 읽기 가능 및 GPU 전용 배열에 각각 복사한 슬라이스를 2D 텍스처로 꺼내 기준 이미지와 비교한다. 다른 내용으로 초기화한 복사용 텍스처를 써서 복사가 빠져도 비교가 실패하도록 했다. 압축 형식의 `raw_diff=na`는 GPU에서 샘플링한 RGBA8 값에 대해 동등성을 판정한다는 뜻이다. 압축 블록 자체는 A/B의 업로드 입력 해시로 대조한다. [Unity Blit](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/graphics/blit) · [Unity CopyTexture](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/graphics/copytexture)

Player 및 PlayerAuto Release 빌드 오류 0. AUTOTEST 명령·설정·맵 경로를 코드와 파일에서 확인했다. 이번 작업 범위는 소스 수정과 로컬 빌드까지다. 이 빌드의 GPU 결과와 실맵 채택 수·시간은 아래 시험에서 확인한다.

## Claude 실행 순서

`bin/PlayerAuto/StutterFix.dll` 빌드로 D3D11 게임의 메뉴에서 각 블록을 별도 AUTOTEST 묶음으로 실행한다. A/B는 같은 맵·옵션·예열된 디스크 캐시를 사용한다.

```text
keep
timeout 90
wait 4
nativetex status
nativetex probe shell
```

Probe 통과 기준은 네 형식 모두 `metadata_equal=True array_diff=0 sampled_diff=0`, RGBA32는 추가로 `raw_diff=0`이다. `phase=live`의 `bound=True old_present=True old_alive=False new_alive=True`, `phase=drained`의 `old_alive=False new_alive=False final_srv_refs=0`, 최종 `live=0 live_bytes=0`을 확인한다.

### 실맵 A

```text
keep
timeout 900
set ImagePrefetch true
set LowCompressImages false
set NativeTexCreate false
loadb audit on
decoload dump loadt3-dd-a
game D:/얼불춤 맵 파일/DDONGSSADA3302 asansis remake/level.adofai
decoload check
loadb audit status
nativetex close
loadb audit off
```

### 실맵 B

```text
keep
timeout 900
set ImagePrefetch true
set LowCompressImages false
set NativeTexCreate true
nativetex status
loadb audit on
nativetex verify on
decoload dump loadt3-dd-b
game D:/얼불춤 맵 파일/DDONGSSADA3302 asansis remake/level.adofai
nativetex check
decoload check
loadb audit status
decoload compare loadt3-dd-a loadt3-dd-b
nativetex verify off
nativetex close
loadb audit off
```

- B 시작 시 `exports=True factory=True sprite=True`. `NATIVETEX_VERIFY result=pass completed=True`와 `checked=wrapped > 0`, `images_different=0 bytes_different=0 errors=0`을 확인한다. `rgba32/bc1/dxt5/bc7`이 0인 형식은 해당 맵에서 미검증이다.
- 양쪽 `LOADB_IMAGE_AUDIT`의 `completed=True missed=0`과 동일한 양수 `records` 및 동일 해시, `DECOLOAD_COMPARE equal`, B의 `NATIVETEX_CLOSE`에서 `live=0 live_bytes=0`을 확인한다.
- Arche와 HELLO 2026도 양쪽 `game` 줄을 아래 경로로 바꾸고 라벨의 `dd`를 각각 `arche`, `hello`로 바꿔 반복한다.
  - `D:/얼불춤 맵 파일/Arche/[𝐃𝐎 𝐍𝐎𝐓 𝐎𝐏𝐄𝐍 𝐓𝐇𝐈𝐒 𝐀𝐓 𝐇𝐎𝐌𝐄] FULL.adofai`
  - `D:/얼불춤 맵 파일/HELLO (BPM) 2026/level.adofai`
- DXT 실맵 검증은 PACL2를 끄고 양쪽 `set LowCompressImages true`로 바꾼 뒤 예열된 DXT 캐시로 반복한다. RGBA32 채택이 필요하면 별도 판에서 양쪽에 `set ImageOffload false`를 추가한다. 조합별로 덤프 라벨을 바꾼다.

성능 ABBA는 매 판 새 프로세스에서 같은 캐시로 진행한다. `decoload dump <라벨>`을 `decoload time <라벨>`으로 바꾸고 `loadb audit`, `nativetex verify/check`, `decoload compare` 줄을 뺀다. 전체 열기, `DECOLOAD_TIME`, `NATIVETEX_OPEN`의 `ctor_ms apply_ms update_ms binding_check_ms wrap_main_ms`를 기록한다. VRAM과 반복 정리는 같은 판에서 `nativetex memory <라벨>`을 열기 전·열린 상태·`nativetex close` 직후에 찍어 비교한다.
