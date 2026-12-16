# Load V: 맵 고르는 동안 미리 하기 (CLS dwell preload)

목표: 사용자가 커스텀 맵 목록(CLS)에서 맵을 고른 뒤 열기를 누르기까지의 쉬는 시간에, 맵 열기의 메인 스레드 일 중
"맵 내용과 무관하거나 미리 알 수 있는 것"을 해 둔다. 결과(장면 상태·그림)는 원래와 완전히 같아야 한다.

## 근거 (12-16, Arche FULL, 플레이어용+자동 시험)
- 장식 만들기 5.4초 = Setup 3.3초(그중 텍스처 불러오기 1.77초) + 프리팹 복제 약 2.1초(장식당 72us, DecoBatch 파이프라인).
- decobench: 미리 복제해 둔 것을 꺼진 DontDestroyOnLoad 보관 부모에서 SetParent(부모, false) 로 옮기면 44us (Awake 포함).
  -> 보관이 다 차 있으면 Arche 약 0.8초, DD 약 0.18초.
- 텍스처 넣기("넣기 1466ms", 301장 중 RGBA 175장). T5(claude/load-tm 77b6983, 네이티브 CreateTexture2D 전용 스레드)는
  열기 도중에는 드라이버 직렬화로 이득 ≤0.4초였지만, 목록에서 쉬는 동안에는 메인 스레드와 겹칠 필요가 없다.
- 미리 해석(FastJson.Prefetch, entry=cls_display)은 이미 있다: 같은 파일 비교로 FULL 14.4→13.6초.

## 할 일
1. 장식 보관(DecoPool, 기본 꺼짐 설정 하나):
   - cls_display 미리 해석이 끝나 장식 수(AddDecoration 중 이미지·prefab: 아닌 것)를 알면, 이미지 장식 프리팹을
     InstantiateAsync(프리팹, 2048씩, 꺼진 DDOL 보관 부모) 로 프레임마다 조금씩 채운다(메뉴 프레임 예산 지킬 것).
   - 프리팹 참조를 CLS 장면에서 얻을 수 있는지 먼저 확인(scrDecorationManager.instance 가 없으면 지난 열기 때 기억한 참조).
   - DecoBatch.Instantiate 에서 이미지 장식 구간을 만들 때 보관에 완료된 것이 있으면 순서대로 꺼내 SetParent(관리자, false).
     형제 순서·이름·로컬 변환·켜짐 상태가 원래와 같아야 한다. 모자라면 남은 수만 원래 길.
   - 다른 맵을 고르거나 메뉴를 나가면 남는 것은 다음 열기에 쓰고, 상한(예: 6만 개)을 넘으면 지운다. Main.Unload 에서 모두 지운다.
2. 텍스처 미리 만들기(2단계, 1이 검증된 뒤):
   - cls_display 에서 ImagePrefetch 계획(Predict/ImageNames, VRAM 맞춤 압축 계획)을 미리 세우고, 작업 스레드 풀기 +
     T5 네이티브 만들기로 텍스처를 만들어 둔다. 열 때 같은 계획이면 받아 쓰고(CreateExternalTexture), 다르면 버린다.
   - VRAM: 고른 맵이 바뀌면 바로 놓는다. 미리 만든 양이 비어 있는 VRAM 의 일정 비율을 넘지 않게.

## 검증 (필수)
- 장식 상태: loadr check 의 offload 대조(스프라이트·마스크·재질·렌더러·visuals) 다름 0, decoload 해시 같음(9맵).
- 그림: framecmp 로 켬/끔 같은 시각 프레임 픽셀 같음(Arche·HELLO·PLUM 최소). 정렬 동점 규칙(셰이더 ID, 재질 ID) 주의:
  보관한 장식은 인스턴스 ID 가 맵의 다른 오브젝트보다 먼저 생긴다.
- 열기 시간: 실제 CLS 경로(Worlds 에 임시 연결, `cls|clsshow|wait N|clsgame`, 끝나면 연결 지움)와
  `prefetch {MAP}|wait N|game {MAP}` 흉내로 N=0,2,5초 각각 ABBA. 메뉴 프레임 최악 시간도 같이 적는다.
- 곡 전체 끊김: 켬/끔 같은 맵 완주에서 끊김 수·최악 프레임 같거나 좋아야 한다.

## 주의
- 측정 중 빌드·다른 작업 금지. 같은 세션 ABBA 만 비교. 시험 뒤 설치 DLL 복원.
- 열기 전 `wait 10~15` 를 꼭 둔다(없으면 메뉴 장면 패치 0.7초+가 열기 안에 섞인다).
- profsamp 는 네이티브 시간을 못 잡는다(복제가 0.1% 로 보였다). 단계 시간은 startprobe-hot.txt 합계로.

## Codex 작업 규칙 (12-16)
- 작업 폴더 E:/StutterFixWork/wt-loadV (브랜치 claude/load-v, 71473dd 기준). 게임 실행·DLL 설치·커밋 금지(Claude 가 한다).
- 빌드: Player 와 PlayerAuto(`-p:Edition=Player -p:AutoTestBuild=1`) 둘 다 오류 0. 새 설정은 기본 꺼짐(LoadVDecoPool, LoadVTexPre).
- 1단계(장식 보관)를 먼저 끝내고, 2단계는 claude/load-tm 77b6983 의 T5 코드를 가져와(cherry-pick 또는 필요한 부분만) 붙인다.
- 자동 시험 명령이 필요하면 AutoTest.cs 에 넣는다(예: `vpool` 상태 출력, 보관 수·꺼낸 수·원래 길 수·채우는 데 쓴 메뉴 프레임 최악 ms).
  로그 한 줄: `[미리 하기] 장식 보관 꺼냄 N / 원래 길 M, 텍스처 받음 K / 버림 J`.
- Main.Unload 에서 보관 부모·텍스처·이벤트 모두 해제.
- 결과는 docs/handoff/load-v-cls-dwell-20261216-result.md: 바꾼 파일, 설계, Claude 가 돌릴 검증·측정 명령(loadprof.py 단계 문자열 그대로)을 적는다.
- 중간에 멈추지 말 것. 막히면 다른 방법을 시도하고 결과 문서에 적는다.
