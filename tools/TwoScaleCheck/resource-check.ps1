param([string]$Out='E:/StutterFixWork/codex-ts-out')
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
$Out=(Resolve-Path $Out).Path
$fixture=Join-Path $Out 'resource-fixture'
New-Item -ItemType Directory -Force "$fixture/native" | Out-Null
Copy-Item -LiteralPath "$Out/native/sfnative.dll" -Destination "$fixture/native/sfnative.dll" -Force
$argsBuild=@('build',"$repo/StutterFix.csproj",'-c','Release','-p:Edition=Player','-o',"$fixture/Player",
    "-p:SfNativePath=$fixture/native/sfnative.dll","-p:IntermediateOutputPath=$fixture/obj/Player/","-p:MSBuildProjectExtensionsPath=$fixture/restore/")
& py -3 "$PSScriptRoot/idle-build.py" -- dotnet @argsBuild *> "$fixture/first-build.txt"
if($LASTEXITCODE) { throw '첫 내장 시험 빌드 실패' }
& py -3 "$PSScriptRoot/idle-build.py" -- dotnet "$Out/package-bin/PackageCheck.dll" $fixture Player
if($LASTEXITCODE) { throw '첫 내장 SHA256 실패' }
$first=(Get-FileHash "$fixture/Player/StutterFix.dll").Hash
# 제품 DLL은 건드리지 않는다. 시험용 복사본의 PE 뒤에만 표식을 붙인다.
$f=[IO.File]::Open("$fixture/native/sfnative.dll",[IO.FileMode]::Append,[IO.FileAccess]::Write)
try { $marker=[Text.Encoding]::ASCII.GetBytes('two-scale-resource-only-change'); $f.Write($marker,0,$marker.Length) }
finally { $f.Dispose() }
& py -3 "$PSScriptRoot/idle-build.py" -- dotnet @argsBuild *> "$fixture/second-build.txt"
if($LASTEXITCODE) { throw '두 번째 내장 시험 빌드 실패' }
& py -3 "$PSScriptRoot/idle-build.py" -- dotnet "$Out/package-bin/PackageCheck.dll" $fixture Player
if($LASTEXITCODE) { throw 'DLL 내용만 바뀐 뒤 내장 SHA256 실패' }
$second=(Get-FileHash "$fixture/Player/StutterFix.dll").Hash
if($first -eq $second) { throw 'DLL만 바뀌었는데 관리 어셈블리가 재생성되지 않음' }
Write-Output "PASS native-resource-only incremental rebuild first=$first second=$second"
