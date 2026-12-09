# 타일 모양 오브젝트 장식 한 번에 그리기 — ADOFAI/FloorMesh 인스턴싱 셰이더 (2026-12-09, Codex 지시서)

## 왜
Lost Requiem 41~62초: 타일 모양 오브젝트 장식(AddObject objectType=Floor, `scrObjectDecoration.floor` 의 MeshRenderer "Floor")이 화면에 957개 보이고,
각자 재질 사본(ADOFAI/FloorMesh)이라 957번 따로 그린다. 이 장식만 숨기면 프레임 5.2ms → 2.0ms (메인 5.05→1.88, 렌더 스레드 3.25→0.66, GPU 3.75→0.95).
자동 시험 `objdeco` 집계(곡 44초): 보이는 957개 모두 **같은 메시 1종**, 정렬 키 1종, 9초 동안 움직임 1개.
속성 중 다른 것은 `_Color`(4값) `_IconColor`(2) `_Alpha`(2) `_UV2Offset`(957개 모두 다름) 뿐. 나머지는 모두 같음:
_Active=1 _IconFlipped=0 _AbsoluteInset=1 _Sprite=0 _TileScale=10 _PerlinScale=0.36 _PerlinStrength=1.12 _ShadowTune=1 _Tint=(1,1,1,1)
_CommentColor=0 _IconAngle=0 _IconScale=1 _Flash=0 _FlashColor=0 _TextureRatio=1 _ShadowColor=0 _Inset=0 PixelSnap=0, 텍스처 _TileTex/_MainTex/_PerlinTex/_IconTex/_IconOutlineTex 같음, 키워드 같음.
목표: 이 장식들을 **한 번의 인스턴싱 그리기**로, 화면은 바이트까지 같게.

## 할 일 (tools/floorinst/ 에서만. 게임 실행·DLL 설치·커밋 금지)
1. 설치된 게임 자산에서 `ADOFAI/FloorMesh` 셰이더를 읽기만 하여 추출(UnityPy, 기존 `out/asset-reader-deps` 사용, 패키지 설치 금지).
   패스·키워드 변형·D3D11 DXBC(정점/픽셀)·상수 버퍼 배치·텍스처/샘플러 바인딩·블렌드/깊이/컬 상태·Queue 를 모두 기록.
   게임 경로: `D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice\A Dance of Fire and Ice_Data\` (sharedassets*.assets, resources.assets 등).
2. DXBC 를 디스어셈블(Windows SDK d3dcompiler 의 D3DDisassemble)하여 **같은 계산을 하는 HLSL** 을 작성한다. 이름은 `StutterFix/FloorMeshInst`.
   - 같은 패스/상태/Queue. 인스턴스마다 `_Color _IconColor _Alpha _UV2Offset` 와 오브젝트→월드 행렬을 받는다(UNITY_INSTANCING_BUFFER 또는 StructuredBuffer + SV_InstanceID; Unity 6000.3.10f1 built-in, D3D11).
   - 같은 장식 묶음에서 상수였던 나머지 속성은 재질 값으로.
   - 원래 셰이더의 부동소수 연산 순서를 그대로 따라 결과 비트가 같게(곱셈·더하기 순서, saturate, half/float 정밀도까지).
3. 독립 D3D11 실험실(`tools/roplab` 의 방식 참고, 같은 MSVC/SDK 빌드 방식)에서 **원본 DXBC** 와 **새 HLSL 컴파일 결과** 를 같은 입력으로 그려 바이트 비교:
   - 실제 게임 메시(가능하면 FloorMesh 가 만든 바닥 메시와 같은 정점: 게임 코드 `FloorMesh`/`scrFloor` 의 메시 생성 참고, 또는 자산에 있으면 그것), 실제 텍스처들, 위 속성 값들,
     _UV2Offset 여러 값, _Color 4종(아무 값 범위 포함), _Alpha 0/중간/1, 화면 3440x1440 R8G8B8A8, 여러 위치·회전·크기 행렬.
   - 원본(개별 Draw, 재질 상수) 대 새 셰이더(인스턴싱 한 번) — 모든 픽셀 0 byte 차이가 합격. 차이가 나면 원인을 찾아 고칠 때까지 반복(포기 결론 금지).
   - GPU 시간도 같이 재서 남긴다(957개 기준).
4. Unity 셰이더 파일(`tools/floorinst/FloorMeshInst.shader`)과, 현재 GpuDeco 묶음 빌드 방식(`tools/gpudeco-lab/project`, `GpuDecoLab.CollapseBundle`)에 넣을 수 있게 프로젝트 `Assets/Shaders/` 에 복사할 파일을 준비(빌드는 Claude 가 함). Unity 라이선스는 지금 살아 있으니 필요하면 `E:\Unity\Editor\6000.3.10f1\Editor\Unity.exe -batchmode` 로 컴파일 확인까지 해도 된다(게임은 실행하지 말 것).
5. 결과 `tools/floorinst/RESULT.md`(한국어): 원본 셰이더 구조 요약, 새 셰이더, 바이트 비교 표, GPU 시간, 남은 차이와 다음 시도.

## C# 연결(참고, Claude 가 할 일)
곡 재생 중 타일 오브젝트 장식 중 "같은 메시·같은 상수 속성·같은 정렬 키"인 묶음을 찾아 원래 렌더러는 forceRenderingOff, 같은 카메라·층에서 Graphics.RenderMeshInstanced(또는 명령 버퍼)로 그린다.
값이 바뀌면(색·알파·위치) 인스턴스 버퍼의 그 칸만 고친다. 정렬·겹침 순서가 원래와 같은지 게임 안 픽셀 비교로 확인.

## Claude 결과 정리 (2026-12-09 저녁, ObjFloorBatch, claude/v3-282port 18da326)
- **290초 이음매 원인**: 유니티 동점 순서가 장면 구성에 따라 바뀐다. 두 장식만 남기면 43/43 쌍이 재질 ID 오름차순이지만 전체 장면에서는 같은 쌍이 뒤집힌다(`objbatchdbg tiecap` → `park` → `tieprobe`).
  → 화면 안·알파>0 장식끼리 경계 원이 겹치고 색·아이콘 색·알파·노이즈가 다르면 그 프레임은 원래 렌더러(`ConflictCount`, 칸이 바뀐 프레임만 검사, 30프레임 뒤 재시도).
- framecmp threshold 0 (일시정지, 묶음 켬 → park 대조): 10/25/44/55초(켜짐) 0바이트, 290초(충돌로 원래) 0바이트. 100~250/320초는 장식이 화면 밖이라 원래 렌더러(비교 무의미).
  Lost 에서 묶음이 실제로 켜지는 곳은 0~65초뿐(290~300초는 충돌).
- ABBA(판마다 새로 켬, 같은 곡 시각 3초 구간 18개, 2쌍): Lost 8~62초 **+25.6%**(18/18 구간), 판 평균 4.46~4.93ms 대 5.64~6.31ms.
  HELLO 50~80초(후보 없음) +0.12%(5/10) = 켜 두기만 한 비용 없음.
- 곡 전체(켬): 평균 355 FPS, 곡 시작 뒤 최악 43ms(대부분 '게임 바깥'). 같은 날 끔 판은 Minecraft 서버 부하(java 1.7코어)로 끊김 102번이라 비교 불가.
- 다른 맵 훑기(scam, Exit, Battle Against, HELLO 2024, COFFEE RUN, HALL): 묶음 후보 거의 없음(COFFEE RUN 66개 하나). 사실상 Lost 같은 맵 전용.
- 기본값: 아직 끔(`ObjFloorBatch=false`). 정확성·무손해 근거는 위와 같음 → 켜기는 사용자 결정.

### 이어서 (같은 밤)
- 알파·번쩍임 알림(커밋 2e…): Lost 12~60초 ABBA +10.0%(16/16), 0바이트(25/44초), 감사 불일치 0.
- 기각: 위치 바뀜 확인을 읽기 전용 변환 잡으로(TransformAccessArray.ScheduleReadOnly): +0.23%(9/16) → 되돌림(patches/objfloorbatch-posejob-noGain.txt).
- 상한(화면 정확성 아님): 묶음 장식 957개의 scrFloor 스크립트를 끄면 Lost 3.65→2.73ms(-25%). 같은 실험을 HELLO 트랙 타일에 하면 0%(원래 켜진 scrFloor 가 적음).
  → 장식 타일 scrFloor 를 '할 일 없을 때 쉬게' 하면 Lost 앞부분이 더 빨라질 수 있지만, 같은 프레임 안 실행 순서(알파를 쓰는 쪽과 LateUpdate 순서)를 지키기 어려워 보류. 진단 명령: objbatchdbg scriptsoff, floorscriptsoff(+objbatchdbg blockvis).
