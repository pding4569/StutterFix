"""Write the Korean handoff from completed offline evidence, without touching game files."""
from pathlib import Path
import json
import sys

repo = Path(__file__).resolve().parents[2]
evidence = repo / "out/bc7-partition-20261221"
if len(sys.argv) > 1:
    evidence = Path(sys.argv[1]).resolve()


def load(name):
    return json.loads((evidence / name).read_text(encoding="utf-8-sig"))


all_data = load("all4-unity/summary.json")
maps = all_data["Maps"]
assert all_data["Images"] == 3980, "Full corpus is not complete"
assert all(m["RawWorse"] == m["VisibleWorse"] == m["GpuDifferent"] == m["ReferenceDifferent"] == 0 for m in maps)
gpu = load("selftest-final/synthetic-gpu.json")
assert gpu["CpuOracleDifferent"] == 0 and all(r["DifferentBytes"] == r["ControlDifferent"] == 0 for r in gpu["Runs"])
cache = load("selftest-final/cache-selftest.json")
assert cache["Passed"]
builds = load("builds.json")
assert all(b["ExitCode"] == 0 for b in builds)
real = load("real-verify/real-full-verification.json")
assert len(real) >= 3 and all(x["CReferenceDifferent"] == 0 for x in real)
sample4, sample8 = load("candidate4/summary.json"), load("candidate8/summary.json")
manifest = load("final-inputs.json")
blocks = sum(m["Blocks"] for m in maps)
old_seconds = sum(m["OldSeconds"] for m in maps)
new_seconds = sum(m["NewSeconds"] for m in maps)
links = "../../out/bc7-partition-20261221"
lines = [
    "# BC7 두 영역 모드 1·3·7 구현 결과 (2026-12-21)",
    "",
    f"요청한 구현·오프라인 검증·전체 PNG 측정과 세 종류 C# 빌드를 마쳤다. 정상 PNG 3,980장, {blocks:,}블록에서 기존 대비 원래 RGBA 오차와 알파를 곱한 PSNR 오차가 증가한 블록은 모두 **0개**다. 실제 이미지 전체의 GPU/CPU 해독 차이도 **0바이트**다. 커밋, 게임 실행, Mods 설치는 하지 않았다.",
    "",
    "## 구현과 선택 규칙",
    "",
    "- 모드 1: RGB 6비트 끝점, 영역마다 공유 p비트, 3비트 색인. 모드 3: RGB 7비트 끝점, 끝점마다 p비트, 2비트 색인. 둘 다 모든 알파가 255인 블록에 사용한다.",
    "- 모드 7: RGBA 5비트 끝점, 끝점마다 p비트, 2비트 색인. 알파가 포함된 블록에 사용한다.",
    "- `sfbc7_partition.h`에 나눔 64개·anchor 표와 C/ISPC 공용 계산을 뒀다. 영역별 공분산에서 주축을 빠르게 추정해 64개를 순위화하고, 상위 **4개**만 주축 초기화·양자화·최소제곱 2회로 정밀 평가한다. p비트 공유·끝점 반전·anchor의 최상위 색인 비트 생략을 각 모드에 맞췄다.",
    "- 기존 6 → 5 → 4(index selector 0/1) 선택 순서를 보존했다. 새 후보는 원래 RGBA 제곱 오차 합이 **엄격히 작을 때**만 바꾼다. 알파를 곱한 RGB+알파 오차가 기존 승자보다 커지는 후보는 제외한다. 이 안전 조건을 만족하는 후보 중 RGBA 오차가 가장 작은 것을 고르며, 동률이면 앞선 결과를 유지한다. 따라서 raw 오차와 PSNR 오차 모두 기준 결과보다 커지지 않는다. 알파 블록에서는 raw 오차만의 무조건 최소값보다 보수적인 선택이다.",
    "- `sf_bc7_encode_rows2_c`와 `sf_bc7_encode_rows3`의 기존 ABI는 유지했다. 정밀 후보 수 0..8과 ISA별 직접 실행용 진단 export를 추가했다. 후보 수 0의 출력은 변경 전 DLL과 일치했다. ISPC 빌드의 `--opt=disable-fma`를 유지한다.",
    "- 공용 블록 디코더가 모드 1·3·4·5·6·7을 처리한다. 모드를 비트스트림의 첫 1비트로 판별하도록 고쳤다. 기존의 payload 상위 비트를 모드 비트로 오인할 가능성을 제거했다. `sf_bc7_psnr100`도 같은 디코더를 사용하며 새 모드를 정확히 평가한다.",
    "",
    "명세: [Microsoft BC7 Format](https://learn.microsoft.com/en-us/windows/win32/direct3d11/bc7-format), [BC7 Format Mode Reference](https://learn.microsoft.com/en-us/windows/win32/direct3d11/bc7-format-mode-reference). 표·비트 배치·보간 규칙을 확인하고 직접 구현했다. 외부 구현 코드나 인터넷 파일은 가져오지 않았다.",
    "",
    "## 전체 화질 결과",
    "",
    "하위 폴더의 PNG 중 1,048,576픽셀 이상을 전부 측정했다. PNG 서명이 아닌 파일은 제외했다. WIC의 RGBA8·straight alpha를 `PngDecoder`와 같은 아래 줄 우선 순서로 뒤집은 뒤, 4의 배수가 아닌 159장은 제품 코드와 같이 끝 픽셀을 반복해 채웠다. 입력은 layout 0이다. 기준 DLL은 작업 시작 전 `native/sfnative.dll`이고 HEAD의 DLL과 동일하다. 초기 WIC 행 방향을 반영하지 않은 `all4/`의 중간 측정은 폐기했고, 이 문서에는 수정 후 전체를 다시 측정한 `all4-unity/` 결과만 썼다.",
    "",
    "아래 통과 수는 실제 제품의 `Bc7PsnrOf`처럼 **알파가 0이 아닌 픽셀 수**를 분모로 한다. 오차는 `Σ(R·A−R′·A′)² + (A−A′)²·255²`이며, dB 기준 45·40·35는 변경하지 않았다. 전체 픽셀을 분모로 한 보조 PSNR도 그림별 JSON에 있다. 인계문서의 맵 전체 수치는 이번 1MP 이상 부분집합과 모집단이 다르다.",
    "",
    "| 맵 | 측정 그림 | 45dB 기존 → 새 | 40dB 기존 → 새 | 35dB 기존 → 새 |",
    "|---|---:|---:|---:|---:|",
]
for m in maps:
    lines.append(f"| {m['Map']} | {m['Images']:,} | {m['Old45']:,} → {m['New45']:,} | {m['Old40']:,} → {m['New40']:,} | {m['Old35']:,} → {m['New35']:,} |")
lines += ["", "그림별 dB 변화 분포(변화 없음은 1e-9dB 미만, 무오차는 99dB 표기):", "", "| 맵 | 변화 없음 | 0~0.1dB | 0.1~1dB | 1~3dB | 3dB 이상 | 중앙값 / P90 / 최대 |", "|---|---:|---:|---:|---:|---:|---:|"]
for m in maps:
    d = m["DeltaDb"]
    lines.append(f"| {m['Map']} | {d['Unchanged']:,} | {d['UpToPointOne']:,} | {d['PointOneToOne']:,} | {d['OneToThree']:,} | {d['ThreeOrMore']:,} | {d['Median']:.3f} / {d['P90']:.3f} / {d['Max']:.3f}dB |")
lines += ["", "## 단일 스레드 압축 속도", "", "CPU는 Intel Core i5-9400F(6 논리 프로세서), GPU는 NVIDIA GeForce RTX 4060 Ti다. PNG 해독·PSNR 계산·C/GPU 대조·파일 저장은 압축 타이머 밖이다. 기존/새 압축 순서는 그림마다 교대했다. 이미지당 1회 측정으로 운영체제·주파수·열 상태의 영향은 남는다.", "", "| 맵 | 기존 초 / MPix/s | 새 초 / MPix/s | 시간 배율 |", "|---|---:|---:|---:|"]
for m in maps:
    lines.append(f"| {m['Map']} | {m['OldSeconds']:.3f} / {m['OldMPixPerSecond']:.2f} | {m['NewSeconds']:.3f} / {m['NewMPixPerSecond']:.2f} | {m['TimeRatio']:.2f}배 |")
lines += ["", f"압축 시간 합계는 **{old_seconds:.3f} → {new_seconds:.3f}초, {new_seconds/old_seconds:.2f}배**다. 이는 처음 여는 맵에서 새로 압축하는 작업 비용이다. 전체 맵 로딩 시간이나 FPS의 배율을 의미하지 않는다. 기존 통과 캐시는 재압축하지 않는다.", "", "맵마다 파일명 정렬에서 고르게 고른 6장, 총 18장으로 후보 수를 비교했다. 동일한 최종 DLL과 입력을 사용한 별도 측정이다.", "", "| 후보 수 | 표본 그림 | 45dB 통과 | 40dB 통과 | 35dB 통과 | 새 압축 시간 합 |", "|---|---:|---:|---:|---:|---:|"]
for s in (sample4, sample8):
    lines.append(f"| {s['Candidates']} | {s['Images']} | {sum(m['New45'] for m in s['Maps'])} | {sum(m['New40'] for m in s['Maps'])} | {sum(m['New35'] for m in s['Maps'])} | {sum(m['NewSeconds'] for m in s['Maps']):.3f}초 |")
lines += ["", "후보 4개를 기본값으로 선택했다. 8개는 일부 그림의 dB를 더 높이지만 표본에서의 기준 통과 수와 추가 시간도 함께 고려했다. 이 18장 실험은 후보 수의 전역 최적성을 증명하지 않는다. 전체 3,980장은 후보 4개로 측정했다.", "", "## 블록·GPU·C/ISPC 검증", "", "| 맵 | 전체 블록 | RGBA 오차 증가 | PSNR 오차 증가 | GPU 다른 바이트 |", "|---|---:|---:|---:|---:|"]
for m in maps:
    lines.append(f"| {m['Map']} | {m['Blocks']:,} | {m['RawWorse']} | {m['VisibleWorse']} | {m['GpuDifferent']} |")
lines += ["", "모드별 실제 선택 수:", "", "| 맵 | 모드 1 | 모드 3 | 모드 4 | 모드 5 | 모드 6 | 모드 7 |", "|---|---:|---:|---:|---:|---:|---:|"]
for m in maps:
    lines.append("| " + m["Map"] + " | " + " | ".join(f"{m['Modes'][i]:,}" for i in (1, 3, 4, 5, 6, 7)) + " |")
lines += [
    "",
    f"- 합성 블록 **{gpu['Blocks']:,}개**: 모드 1은 4,096개, 3·7은 각각 16,384개. 64개 나눔 × 모든 p비트 조합 × 끝점·색인 극값/난수 변형 16종이다. 별도 기대 픽셀과 CPU 디코더 차이 0. 하드웨어와 WARP 각각 **다른 바이트 0, 최대 채널 차이 0**, RGBA 대조군도 0이다.",
    "- 실제 그림 3,980장 전체를 D3D11 하드웨어 장치의 BC7_UNORM 텍스처로 만들고 compute shader `Load`로 RGBA8_UINT에 쓴 뒤 staging readback으로 대조했다. 필터링·블렌딩·sRGB 변환은 없다. 첫 실제 그림과 합성 그림의 RGBA8_UNORM 대조군도 같은 셰이더에서 차이 0이다. 하드웨어 생성 실패 시 WARP로 대체하는 도구지만 이번 전체 측정은 RTX 장치였다.",
    "- 합성 이미지 4종 크기 × layout 0/1/2 × 후보 0/1/4/8에서 C와 ISPC 자동 선택·SSE2·SSE4·AVX2의 출력과 오차 합이 일치했다. 제품 ABI 두 함수, 행 분할, 홀수 크기, PSNR도 확인했다.",
    f"- 전체 실제 그림에서는 그림마다 결정적으로 고른 블록 행 하나를 C와 비교해 차이 0이었다. 추가로 실제 그림 {len(real)}장의 **전체 블록**을 C 및 ISA별 결과와 비교했고, 하드웨어·WARP에서도 각각 차이 0이었다. 전체 3,980장을 모두 C로 압축한 검증은 아니다. 상세 파일은 `real-full-verification.json`에 있다.",
    "- 모든 실제 그림에서 압축기의 반환 오차 합이 CPU 디코더로 다시 계산한 값과 같았다. `sf_bc7_psnr100`은 합성 이미지와 추가 실제 그림 전체에서 독립 dB 계산과 0.01dB 이내로 일치했다.",
    "",
    "## 캐시 변경",
    "",
    "기존 키가 `bc7-v3/<sfnative 전체 SHA-256>`이어서 DLL을 바꾸면 통과 캐시까지 모두 빗나갔다. BC7만 전환 직전 해시를 `Bc7Codec` 상수로 고정해 **동일한 기존 키**를 계속 사용한다. side별 키 구분과 기존 BC7·BC1 raw/RLE 성공 payload는 보존한다. DXT 키의 기존 해시 정책은 유지한다.",
    "",
    "미달 표시에만 `Bc7EncoderRevision=1`, magic `0x3B434253`을 넣었다. payload는 일반 미달 44바이트, 낮은 기준 미달 48바이트이고 캐시 머리 104바이트를 합친 파일 크기는 각각 148·152바이트다. 이전 140·132바이트 표시는 planner의 `HasBc7`·`KnownReject`·길이 판별·Early preload에서 미스로 취급하고, 실제 `UnpackBc7`에서도 거부해 새 압축기로 다시 시도한다. 판 번호를 올리면 미달 길이도 바뀌며 성공 캐시 키는 그대로 남는다. 같은 판의 일반 미달도 낮아진 dB 기준에서는 재시도한다.",
    "",
    f"실제 `AssetDiskCache.cs`와 `PersistentBlobCache.cs`를 도구에 연결해 {len(cache['Cases'])}종의 격리 검사를 통과했다. 기존 키 일치, DLL 해시와 BC7 키 분리, side 구분, raw/RLE 통과 payload 수용, 두 옛 미달의 무효화, 두 새 미달의 수용, 잘못된 판 번호 거부를 확인했다. 사용자 캐시에는 손대지 않았다. 이 샌드박스에서 `File.Replace`가 접근 거부되어 기존 파일 교체 자체는 검사하지 않았으며, 사례별 새 파일로 판독·분류를 검증했다. 교체 코드는 기존 `PersistentBlobCache.Write` 그대로다.",
    "",
    "## 변경 파일과 빌드",
    "",
    "| 파일 | 변경 |",
    "|---|---|",
    "| `native/sfnative/sfbc7_partition.h` (신규) | 나눔/anchor, 공용 추정·끝점 맞추기·오차 |",
    "| `native/sfnative/sfbc7.c` | 새 모드 선택·패킹, 공용 디코더와 PSNR |",
    "| `native/sfnative/sfbc7.ispc` | 같은 계산의 SIMD 경로, 레인별 anchor 패킹 |",
    "| `native/sfnative/sfnative.def` | 오프라인 후보 수·ISA 진단 export |",
    "| `native/sfnative.dll` | ISPC 포함 재빌드 산출물 |",
    "| `AssetDiskCache.cs` | 성공 키 보존, 미달 표시 판 번호·크기 |",
    "| `ImagePrefetch.Early.cs`, `ImagePrefetch.cs` | 옛 미달 Early 제외와 낮은 기준 재시도 주석 |",
    "| `SfNative.cs`, `Bc7GpuCheck.cs` | 기존 ABI 유지, 디코더·검사 결과에 새 모드 표시 |",
    "| `tools/Bc7Lab/` (신규) | .NET 도구, WIC/D3D11 helper, 캐시 검사, 재현 설명, 보고서 생성 |",
    "| 이 결과 문서 | 한국어 인계 |",
    "",
    "| 명령 | 종료 코드 |",
    "|---|---:|",
]
for b in builds:
    lines.append(f"| `{b['Command']}` | {b['ExitCode']} |")
lines += [
    "",
    "세 C# 빌드를 끝낸 뒤 `dotnet build-server shutdown`까지 실행했다. 빌드는 저장소의 bin/obj/native 안에서만 수행했고 Mods로 복사하지 않았다. 게임 코드 디컴파일 파일은 수정하거나 저장소에 추가하지 않았다.",
    "",
    "## 증거와 재현",
    "",
    f"- [실행 방법](../../tools/Bc7Lab/README.md), [전체 요약]({links}/all4-unity/summary.json), [그림별 dB·시간·오차·모드]({links}/all4-unity/images.jsonl), [제외 파일]({links}/all4-unity/excluded.json)",
    f"- [합성 GPU 검사]({links}/selftest-final/synthetic-gpu.json), [C/ISPC 검사]({links}/selftest-final/encoder-selftest.json), [입력 행 방향·패딩 검사]({links}/selftest-final/input-layout-selftest.json), [캐시 검사]({links}/selftest-final/cache-selftest.json), [실제 그림 전체 C/ISA/WARP 검사]({links}/real-verify/real-full-verification.json)",
    f"- [후보 4개]({links}/candidate4/summary.json), [후보 8개]({links}/candidate8/summary.json), [빌드 결과]({links}/builds.json), [최종 입력 해시]({links}/final-inputs.json)",
    f"- 기준 HEAD: `{manifest['head']}`. 기준 DLL SHA-256: `{manifest['baselineDllSha256']}`.",
    f"- 최종 DLL SHA-256: `{manifest['hashes']['native/sfnative.dll']}`. 전체 측정 DLL과 최종 DLL의 해시 일치 여부: **{manifest['benchmarkDllMatchesFinal']}**.",
    "",
    "## 남은 범위와 위험",
    "",
    "- 새로 압축할 때 비용이 증가한다. 측정은 캐시 없는 압축 전체를 끝까지 수행한 결과이며, 게임의 probe/조기 중단/작업 스레드 스케줄링까지 재현한 로딩 측정이 아니다. 전체 이미지 기준의 통과 수이므로 실제 표본 probe가 같은 수를 채택한다고 검증한 것은 아니다.",
    "- 후보 수 비교는 18장 표본이며, 모드 0·2의 3영역 실험은 하지 않았다. 모든 BC7 입력의 최적 화질을 보장하지 않는다.",
    "- 새 미달 표시는 다시 압축해야 하므로 첫 한 번은 추가 작업이 생긴다. 유지하는 기존 성공 키는 전환 직전 DLL 해시로 만든 캐시다. 그보다 오래된 여러 해시의 캐시를 검색하거나 이관하지 않는다.",
    "- 게임 안 로딩·자연 재생·화면 비교·실사용 캐시 교체는 실행하지 않았다. Claude의 후속 게임 검증·측정·커밋 범위로 남긴다.",
]
destination = repo / "docs/handoff/bc7-partition-modes-20261221-result.md"
destination.write_text("\n".join(lines) + "\n", encoding="utf-8")
print(destination)
