# 다 쓴 맵 이미지를 윈도우에 맡기기(Offer/Reclaim) — 제품 구현 (2026-11-30, Codex 작업 문서)

작업 위치 `E:\StutterFixWork\wt-v14prod`, 브랜치 `claude/v3-282port`. **게임 실행·설치 폴더 쓰기·git add/commit/push 금지.** 게임 시험은 Claude.
게임 디컴파일 참고 `E:\StutterFixWork\decompiled-20261124\Assembly-CSharp\` (저장소에 넣지 말 것).

## 배경 (측정, 상세 `docs/dd-vram-overcommit-research.md`)
- DD 맵: 이미지 2,739장 11.9GB. 곡 중 연속 그림이 새 이미지를 쓰면서 DXGI 사용량이 VRAM 한도(7.2GB)를 354초에 넘고,
  그리는 이미지가 시스템 RAM 에 놓여 PCIe 가 꽉 차 16~20ms.
- 다 쓴 이미지를 지우면 해결(330~415초 232→444 FPS). **지우는 대신 `IDXGIDevice2::OfferResources`(우선순위 NORMAL)로 맡겨도 같은 효과**
  (403초 11.3→2.2ms, 10초마다 점진 456 FPS, p99 2.9ms; 호출 비용 600장에 약 4ms).
- `ReclaimResources` 뒤 약 절반(2,649장 중 1,504장)은 윈도우가 버렸고, 남은 것은 되읽기 해시가 같았다(19/19).
- 시험 코드: `TexUseProbe.cs`(Offer/Reclaim), `DxgiPriority.cs`(vtable: IDXGIDevice2 = 14 Offer, 15 Reclaim; IDXGIAdapter3 14 = QueryVideoMemoryInfo). 이미 게임에서 동작 확인.
- 그림이 바뀌는 길: `ffxMoveDecorationsPlus`(decorationImage → `scrVisualDecoration.SetSprite` / `scrParticleDecoration.SetSprite`),
  `ffxCustomBackgroundPlus`(배경 그림), `scrDecoration` Setup(처음 그림), `scnGame`/`LevelData` 의 `AddTexture`.

## 만들 것 (새 파일 `ImageOffload.cs`, 설정 `Settings.ImageOffload` 기본 false)
1. **마지막 사용 시각**: 맵을 열고 효과가 준비된 뒤, 이미지 키(customSprites 키)마다 "그 그림을 지정하는 효과의 가장 늦은 시작 시각"을 만든다.
   - 시간순으로 실행되지 않는 효과(조건부 이벤트, 키 입력·판정으로 실행되는 이벤트 태그, 반복 등)가 지정하는 키는 **맡기지 않음**.
     게임 코드에서 효과가 실행되는 길을 모두 확인해 결과 문서에 근거(파일:줄)를 적는다. 확실하지 않으면 맡기지 않는 쪽.
   - 배경 이미지, 파티클, 편집기 전용 경로도 확인.
2. **조건**: 곡 재생 중 약 1초마다 DXGI CurrentUsage > Budget 일 때만 일한다. 그 외에는 아무 호출도 하지 않는다(DXGI 조회 1회/초만).
   대상: 마지막 사용 시각 < 지금 곡 시각 − 10초 이고, **지금 어떤 장식·배경·파티클도 그 그림을 쓰고 있지 않은** 것.
   (시험에서 맡긴 뒤에도 DXGI CurrentUsage 는 줄지 않았다 → "한도 아래가 될 때까지"가 아니라 대상 전부를 맡긴다.)
   한 번에 몰리지 않게 프레임당 처리 수를 제한.
3. **안전망**: 맡긴 텍스처가 다시 쓰이려는 모든 길(위 SetSprite·배경·AddTexture·Setup 등)을 막아, 맡긴 상태면 그 장을 먼저 돌려받고,
   버려졌으면 그 자리에서 다시 읽어 **같은 Texture2D 객체에** 내용을 넣은 뒤 원래 코드가 돌게 한다(끊김은 감수, 그림은 틀리면 안 됨). 횟수를 기록.
4. **되돌리기**: 다시 하기(ResetScene), 편집기 재생/편집 전환, 중간부터 재생, 메뉴로 나가기, 새 맵 열기, 설정 끄기, 모드 끄기·`Main.Unload`,
   앱 종료 전에 **모두 Reclaim** 하고 버려진 것은 다시 읽어 채운다. 맵을 버리는 경우(나가기·새 맵)는 다시 읽지 않아도 되지만 Reclaim 은 한다(맡긴 채 파괴하지 않음).
   - 다시 읽기는 원래 불러오기와 **바이트까지 같은 결과**여야 한다(큰 이미지 줄이기 한도, DXT 압축/PACL2 손실 압축, 밉맵, 포맷). 모드의 `ImagePrefetch`
     해독 길을 재사용해 작업 스레드에서 풀고 메인에서 `Graphics.CopyTexture`(또는 같은 포맷 업로드)로 기존 텍스처에 넣는 방식을 우선 검토.
     파일이 바뀌었거나 읽기에 실패하면 게임의 원래 불러오기로 대체하고 로그.
5. D3D11 이 아니거나 DXGI 인터페이스를 못 얻으면 조용히 끔(로그 1줄). 호출 실패 시 그 판에서 기능 끔 + 맡긴 것 되돌리기.
6. AUTOTEST 명령 `offload on|off|status|force|restore|verify`:
   - status: 맡긴 수/MB, 돌려받음, 버려짐, 다시 읽음(ms), 안전망 횟수, 제외 이유별 수.
   - force: 사용량 조건 무시(다른 맵 시험용). restore: 지금 모두 되돌림(다시 읽기 시간 측정).
   - verify: 맡기기 전에 표본 텍스처 해시를 저장하고, 되돌린 뒤(다시 읽은 것 포함) 비교해 다름 수 보고(진단 판 전용, 느려도 됨).
7. 설정창 토글(저사양 또는 이미지 갈래, 한국어 설명: 켜면 VRAM 이 모자라는 맵에서 다 쓴 그림을 윈도우에 맡김, 다시 할 때 잠깐 기다릴 수 있음).
8. 세 빌드 오류 0: Player, Debug, Player+AutoTestBuild=1. 결과 문서 `docs/handoff/image-offload-20261130-result.md`:
   효과 실행 길 조사 근거, 수명·되돌리기 경로표, 남은 위험, Claude 가 돌릴 명령(DD 전곡 끔/켬, 다시 하기, 편집기 중간 재생, verify).

## 하지 말 것
- 맡긴 텍스처가 그려지거나 읽히는 경로를 남기지 말 것(정의되지 않은 동작). 불확실하면 맡기지 않음.
- 끈 상태에서의 비용·패치 설치 0 (기본 꺼짐이면 아무것도 걸지 않음).
- 게임 실행, 설치 폴더 쓰기, git commit/push.
