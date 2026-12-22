#!/usr/bin/env bash
# 플레이어용과 개발자용을 빌드해 UMM 에 바로 넣을 수 있는 zip 두 개를 dist/ 에 만든다.
#   dist/StutterFix-<버전>-player.zip    일반 배포용 (수정만, 측정/로그/단축키 없음)
#   dist/StutterFix-<버전>-developer.zip 원인 추적용 (끊김 기록, Ctrl+F5, F6~F9)
#   ./pack.sh test <번호>                테스터용 (아래)
# zip 안은 StutterFix/Info.json + StutterFix.dll 이다(UMM "Install Mod" 로 설치).
set -e
cd "$(dirname "$0")"
ver=$(grep -oE '"Version": *"[^"]+"' Info.json | grep -oE '[0-9][0-9.]*')
# 공개 저장소에 없는 묶음(게임 셰이더에서 옮긴 것). 빠지면 오류 없이 기능이 꺼진 zip 이 만들어지므로 여기서 멈춘다.
[ -f tools/gpudeco-lab/evidence/drawcollapse5/bundle/stutterfix_floorinst ] || { echo "stutterfix_floorinst 묶음이 없다: 타일 모양 장식 묶어 그리기가 빠진다. 로컬 작업 폴더에서 복사한 뒤 다시 실행" >&2; exit 1; }

# 테스터용: ./pack.sh test <번호>  ->  dist/StutterFix-<마지막 릴리스>.<번호>-tester.zip
#   DLL 은 플레이어용 그대로, Info.json 의 이름과 버전만 바꾼다(UMM 목록에 "테스터 x.y.z.n" 으로 보임).
#   버전을 마지막 릴리스(repository.json) 뒤에 번호를 붙인 것으로 해서, 다음 정식 릴리스가 나오면 자동 업데이트로 넘어가고
#   그 전에는 지금 정식판으로 되돌아가지 않는다(Updater.Newer: 2.4.7 < 2.4.7.1 < 2.4.8).
if [ "$1" = "test" ]; then
  n="${2:?테스터 번호를 준다: ./pack.sh test 1}"
  base=$(grep -oE '"Version": *"[^"]+"' repository.json | head -1 | grep -oE '[0-9][0-9.]*')
  tver="$base.$n"
  dotnet build -v q --nologo -c Debug -p:Edition=Player
  dotnet build tools/LoadCheck -v q --nologo -c Release -o tools/LoadCheck/bin
  tools/LoadCheck/bin/LoadCheck.exe bin/Player/StutterFix.dll
  rm -rf dist/tester && mkdir -p dist/tester/StutterFix
  cp bin/Player/StutterFix.dll dist/tester/StutterFix/
  cp effects/license.txt dist/tester/StutterFix/effects-LICENSE.txt
  sed -e "s/\"Version\": *\"[^\"]*\"/\"Version\": \"$tver\"/" \
      -e "s/\"DisplayName\": *\"Stutter Fix\"/\"DisplayName\": \"Stutter Fix (테스터 $tver)\"/" Info.json > dist/tester/StutterFix/Info.json
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File zip.ps1 -Version "$tver" -Editions tester
  ls -la dist/*-tester.zip
  exit 0
fi

# 알파용: ./pack.sh alpha <번호> [다음 정식 버전=3.0.0]  ->  dist/StutterFix-<정식 바로 아래>.<번호>-player/developer.zip
#   버전은 다음 정식보다 낮게(3.0.0 알파 1 = 2.99.1): 정식이 나오면 알파 사용자도 자동으로 받고, 그 전 2.8.x 핫픽스로는 내려가지 않는다.
#   Info.json 에 "Channel": "alpha" 를 넣어 알파 사용자만 프리릴리스를 확인한다(Updater.Alpha). 일반 사용자는 releases/latest
#   (프리릴리스 제외)만 보므로 알파를 받지 않는다. GitHub 에는 태그 v<버전> 의 "프리릴리스"로 올린다.
if [ "$1" = "alpha" ]; then
  n="${2:?알파 번호를 준다: ./pack.sh alpha 1}"
  target="${3:-3.0.0}"
  IFS=. read -r tma tmi tpa <<< "$target"
  if [ "$tpa" != "0" ]; then echo "다음 정식 버전은 x.y.0 이어야 한다"; exit 1; fi
  if [ "$tmi" = "0" ]; then aver="$((tma-1)).99.$n"; else aver="$tma.$((tmi-1)).99.$n"; fi
  label="$target 알파 $n"
  dotnet build -v q --nologo -c Debug
  dotnet build -v q --nologo -c Debug -p:Edition=Player
  dotnet build tools/LoadCheck -v q --nologo -c Release -o tools/LoadCheck/bin
  tools/LoadCheck/bin/LoadCheck.exe bin/Debug/StutterFix.dll
  tools/LoadCheck/bin/LoadCheck.exe bin/Player/StutterFix.dll
  rm -rf dist/player dist/developer && mkdir -p dist/player/StutterFix dist/developer/StutterFix
  cp bin/Player/StutterFix.dll dist/player/StutterFix/
  cp bin/Debug/StutterFix.dll dist/developer/StutterFix/
  cp effects/license.txt dist/player/StutterFix/effects-LICENSE.txt
  cp effects/license.txt dist/developer/StutterFix/effects-LICENSE.txt
  for e in player developer; do
    suffix=""; [ "$e" = "developer" ] && suffix=" · 개발자용"
    sed -e "s/\"Version\": *\"[^\"]*\"/\"Version\": \"$aver\"/" \
        -e "s/\"DisplayName\": *\"Stutter Fix\"/\"DisplayName\": \"Stutter Fix ($label$suffix)\",\n  \"Channel\": \"alpha\"/" Info.json > dist/$e/StutterFix/Info.json
    grep -q '"Channel": "alpha"' dist/$e/StutterFix/Info.json || { echo "Info.json 에 Channel 을 못 넣음"; exit 1; }
  done
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File zip.ps1 -Version "$aver"
  ls -la dist/StutterFix-$aver-*.zip
  exit 0
fi

dotnet build -v q --nologo -c Debug
dotnet build -v q --nologo -c Debug -p:Edition=Player

# 불러오기 미리 확인: 게임 필드를 잘못 적은 FieldRefAccess 가 있으면 모드 전체가 안 켜지므로 여기서 멈춘다
dotnet build tools/LoadCheck -v q --nologo -c Release -o tools/LoadCheck/bin
tools/LoadCheck/bin/LoadCheck.exe bin/Debug/StutterFix.dll
tools/LoadCheck/bin/LoadCheck.exe bin/Player/StutterFix.dll

# 게임 버전 호환 미리 확인 (CompatCheck): 지금 설치된 게임과, 있으면 안정판 사본(E:\StutterFixWork\gamerefs\stable-*)에 대해
# 우리 DLL 이 쓰는 게임 필드·메서드가 다 있는지 본다. 없는 것이 있으면 경고만 하고(알려진 try/catch 안 항목 제외) 멈추지 않는다 -
# 직접 참조는 그 게임 버전에서 JIT 때 MissingFieldException 으로 DecoAnim 등을 통째로 꺼 버린다(2026-10-20 안정판 croppedPivotOffset).
compat_check() {
  local dll="$1" mdir="$2" label="$3"
  [ -d "$mdir" ] || return 0
  local out; out=$(tools/CompatCheck/bin/CompatCheck.exe "$dll" "$mdir" 2>&1) || true
  echo "[CompatCheck $label] $(echo "$out" | head -1)"
  echo "$out" | tail -n +2 | grep -v "ffxChangeTrack.floor" | grep -E "FIELD|METHOD|TYPE|CTOR" | sed 's/^/  경고 /' || true
}
dotnet build tools/CompatCheck -v q --nologo -c Release -o tools/CompatCheck/bin
compat_check bin/Player/StutterFix.dll "/d/SteamLibrary/steamapps/common/A Dance of Fire and Ice/A Dance of Fire and Ice_Data/Managed" "설치된 게임"
for d in /e/StutterFixWork/gamerefs/stable-*; do compat_check bin/Player/StutterFix.dll "$d" "$(basename "$d")"; done

rm -rf dist && mkdir -p dist/player/StutterFix dist/developer/StutterFix
cp bin/Player/StutterFix.dll Info.json dist/player/StutterFix/
cp bin/Debug/StutterFix.dll dist/developer/StutterFix/
cp effects/license.txt dist/player/StutterFix/effects-LICENSE.txt
cp effects/license.txt dist/developer/StutterFix/effects-LICENSE.txt
sed 's/"DisplayName": *"Stutter Fix"/"DisplayName": "Stutter Fix (개발자용)"/' Info.json > dist/developer/StutterFix/Info.json

powershell.exe -NoProfile -ExecutionPolicy Bypass -File zip.ps1 -Version "$ver"
ls -la dist/*.zip
