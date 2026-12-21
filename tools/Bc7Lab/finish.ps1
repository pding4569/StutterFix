# Run only after the full single-threaded benchmark has exited, to avoid timing interference.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
Set-Location -LiteralPath $repo
$evidence = Join-Path $repo 'out/bc7-partition-20261221'
$msvc = 'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Tools\MSVC\14.44.35207'
$sdki = 'C:\SFBundle\winsdk\microsoft.windows.sdk.cpp\c\Include\10.0.26100.0'
$sdkl = 'C:\SFBundle\winsdk\microsoft.windows.sdk.cpp.x64\c'
$ispc = 'C:\SFBundle\tools\ispc-v1.31.0-windows\bin'
$baseline = Join-Path $evidence 'sfnative-before.dll'
if (!(Test-Path -LiteralPath $baseline)) { throw 'The saved pre-change DLL is required.' }
$summary = Get-Content -LiteralPath (Join-Path $evidence 'all4-unity/summary.json') -Raw | ConvertFrom-Json
if ($summary.Images -ne 3980) { throw 'The complete benchmark must finish before this script.' }
$steps = New-Object 'System.Collections.Generic.List[object]'
function Run-Step([string]$name, [string]$program, [string[]]$arguments) {
    Write-Output ('Running ' + $name)
    $log = Join-Path $evidence ($name + '.log')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $ErrorActionPreference = 'Continue' # ISPC emits ordinary compiler warnings to stderr.
    & $program @arguments *> $log
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $timer.Stop()
    $shown = @($arguments | ForEach-Object { if ($_ -match '\s') { "'"+$_.Replace("'","''")+"'" } else { $_ } })
    $steps.Add([pscustomobject]@{Name=$name; Command=($program+' '+($shown -join ' '));ExitCode=$code;Seconds=$timer.Elapsed.TotalSeconds;Log=$log})
    $steps | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'builds.json') -Encoding UTF8
    if ($code -ne 0) { Get-Content -LiteralPath $log -Tail 30; throw ($name + ' failed with code ' + $code) }
}
Run-Step 'native-final-build' (Join-Path $repo 'native/build-sfnative.bat') @($msvc,$sdki,$sdkl,$ispc)
Run-Step 'gpu-final-build' (Join-Path $PSScriptRoot 'build-gpu.bat') @($msvc,$sdki,$sdkl,$evidence)
Run-Step 'lab-final-build' 'dotnet' @('build','tools/Bc7Lab/Bc7Lab.csproj','-c','Release','--nologo')
$lab = Join-Path $PSScriptRoot 'bin/Release/net8.0/Bc7Lab.dll'
Run-Step 'selftest-final-run' 'dotnet' @($lab,'selftest','native/sfnative.dll',$baseline,$evidence,(Join-Path $evidence 'selftest-final'))

$leaves = @('HELLO (BPM) 2026','DDONGSSADA3302 asansis remake','Windflower')
$roots = foreach ($leaf in $leaves) {
    $found = @(Get-ChildItem -LiteralPath 'D:\' -Directory | ForEach-Object { Join-Path $_.FullName $leaf } | Where-Object { Test-Path -LiteralPath $_ -PathType Container -ErrorAction SilentlyContinue })
    if ($found.Count -ne 1) { throw ('Expected exactly one input directory: ' + $leaf) }
    $found[0]
}
$rows = @(Get-Content -LiteralPath (Join-Path $evidence 'all4-unity/images.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
$verifyFiles = foreach ($map in $leaves) {
    $eligible = @($rows | Where-Object { $_.Map -eq $map })
    $chosen = $eligible | Sort-Object @{Expression={ [int](!(($_.Modes[1] -gt 0) -and ($_.Modes[3] -gt 0) -and ($_.Modes[7] -gt 0))) }},@{Expression={$_.PaddedW*$_.PaddedH}} | Select-Object -First 1
    $chosen.File
}
$verifyFiles | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'full-verify-files.json') -Encoding UTF8
Run-Step 'real-final-verify' 'dotnet' (@($lab,'verify','native/sfnative.dll',$baseline,$evidence,(Join-Path $evidence 'real-verify')) + $verifyFiles)
foreach ($k in @(4,8)) {
    Run-Step ('candidate'+$k+'-run') 'dotnet' (@($lab,'bench','native/sfnative.dll',$baseline,$evidence,(Join-Path $evidence ('candidate'+$k)),[string]$k,'6') + $roots)
}
Run-Step 'player-release-build' 'dotnet' @('build','-c','Release','-p:Edition=Player')
Run-Step 'dev-debug-build' 'dotnet' @('build','-c','Debug')
Run-Step 'player-autotest-build' 'dotnet' @('build','-c','Release','-p:Edition=Player','-p:AutoTestBuild=1')
Run-Step 'build-server-shutdown' 'dotnet' @('build-server','shutdown')

$initial = Get-Content -LiteralPath (Join-Path $evidence 'run-inputs.json') -Raw | ConvertFrom-Json
$hashes = [ordered]@{}
$files = @('native/sfnative.dll','native/sfnative/sfbc7.c','native/sfnative/sfbc7.ispc','native/sfnative/sfbc7_partition.h','native/sfnative/sfnative.def','AssetDiskCache.cs','ImagePrefetch.cs','ImagePrefetch.Early.cs','SfNative.cs','Bc7GpuCheck.cs')
$files += @(Get-ChildItem -LiteralPath $PSScriptRoot -File | ForEach-Object { 'tools/Bc7Lab/'+$_.Name })
foreach ($file in $files) { $hashes[$file]=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() }
$final = [ordered]@{
    head=$initial.head;baselineDllSha256=$initial.baselineDllSha256;baselineMatchesHEAD=$initial.baselineMatchesHEAD;
    benchmarkDllSha256=$initial.hashes.'native/sfnative.dll';
    benchmarkDllMatchesFinal=($initial.hashes.'native/sfnative.dll' -eq $hashes['native/sfnative.dll']);
    cpu=(Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString).ProcessorNameString;
    logicalProcessors=$env:NUMBER_OF_PROCESSORS;hashes=$hashes
}
$final | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $evidence 'final-inputs.json') -Encoding UTF8
& py -3 (Join-Path $PSScriptRoot 'write-report.py')
if ($LASTEXITCODE -ne 0) { throw 'Report generation failed' }
Write-Output 'Offline implementation, validation, builds, and Korean report complete.'
