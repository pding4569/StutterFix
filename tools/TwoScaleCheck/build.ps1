param([string]$Out='E:/StutterFixWork/codex-ts-out', [switch]$Run, [switch]$Incremental, [switch]$Managed)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/../..").Path
New-Item -ItemType Directory -Force $Out | Out-Null
$Out=(Resolve-Path $Out).Path
$msvc='C:/Program Files/Microsoft Visual Studio/2022/Community/VC/Tools/MSVC/14.44.35207'
$sdki='C:/SFBundle/winsdk/microsoft.windows.sdk.cpp/c/Include/10.0.26100.0'
$sdkl='C:/SFBundle/winsdk/microsoft.windows.sdk.cpp.x64/c'
$fxc='C:/SFBundle/winsdk/microsoft.windows.sdk.cpp/c/bin/10.0.26100.0/x64/fxc.exe'
$oldInclude=$env:INCLUDE; $oldLib=$env:LIB; $oldPath=$env:PATH
function Wait-Game {
    while(Get-Process -Name 'A Dance of Fire and Ice' -ErrorAction SilentlyContinue) {
        Write-Output '게임 실행 중: 빌드/GPU 시험을 하지 않고 1분 뒤 다시 확인'
        Start-Sleep -Seconds 60
    }
}
function Invoke-IdleBuild([string]$Tool, [string[]]$Arguments) {
    & py -3 "$PSScriptRoot/idle-build.py" -- $Tool @Arguments
    if($LASTEXITCODE) { throw "빌드 명령 실패($LASTEXITCODE): $Tool" }
}
try {
    Wait-Game
    $env:INCLUDE="$msvc/include;$sdki/ucrt;$sdki/um;$sdki/shared;$sdki/winrt"
    $env:LIB="$msvc/lib/x64;$sdkl/ucrt/x64;$sdkl/um/x64"
    $env:PATH="$msvc/bin/Hostx64/x64;$oldPath"
    # SDK 함수표 선언 자체로 번호를 검증한다. 추측한 번호를 재사용하지 않는다.
    Invoke-IdleBuild 'cl.exe' @('/nologo','/c','/W4','/WX','/utf-8',"$PSScriptRoot/slots.c","/Fo$Out/slots.obj")
    if($LASTEXITCODE) { throw '함수표 번호 확인 실패' }
    $header="// tools/TwoScaleCheck/build.ps1로 fxc 사전 컴파일한 바이트.`n#pragma once`n"
    foreach($entry in @('vs','mask','shrink','compose','pick','spread','estimate','estimateShrink','smallReduce')) {
        Wait-Game
        $stage=if($entry -eq 'vs') {'vs'} elseif($entry -in @('pick','spread','estimate')) {'cs'} else {'ps'}
        Invoke-IdleBuild $fxc @('/nologo','/O3','/T',"${stage}_5_0",'/E',$entry,'/Fh',"$Out/$entry.h",'/Vn',"ts_$entry","$repo/native/sfnative/twoscale.hlsl")
        if($LASTEXITCODE) { throw "셰이더 컴파일 실패: $entry" }
        $chunk=[IO.File]::ReadAllText("$Out/$entry.h")
        if($entry -eq 'smallReduce') { $chunk=[regex]::Replace($chunk,'[ \t]+(\r?\n)','$1') }
        $header+=$chunk+"`n"
    }
    [IO.File]::WriteAllText("$repo/native/sfnative/twoscale_shader_bytes.h",$header,(New-Object Text.UTF8Encoding($false)))
    if($Incremental) {
        Wait-Game
        Push-Location "$Out/native"
        try {
            Invoke-IdleBuild 'cl.exe' @('/nologo','/c','/std:c++17','/EHsc','/O2','/MT','/Brepro','/W4','/WX','/utf-8',"$repo/native/sfnative/twoscale.cpp")
            if($LASTEXITCODE) { throw '두 배율 컴파일 실패' }
            Invoke-IdleBuild 'link.exe' @('/nologo','/DLL','/LTCG','/Brepro',"/DEF:$repo/native/sfnative/sfnative.def",'/OUT:sfnative.dll','sfnative.obj','sfinflate.obj','cpu_features.obj','utils.obj','sfdxt.obj','sfdxt_sse2.obj','sfdxt_sse4.obj','sfdxt_avx2.obj','sfmotion.obj','sfmotion_sse2.obj','sfmotion_sse4.obj','sfmotion_avx2.obj','sfmotion_avx512skx.obj','framegen.obj','decobatch.obj','offer.obj','direct_tracks.obj','direct_renderer.obj','dr2.obj','twoscale.obj','d3d11.lib','dxgi.lib','d3dcompiler.lib','user32.lib')
        } finally { Pop-Location }
    } else {
        Wait-Game
        Invoke-IdleBuild "$repo/native/build-sfnative.bat" @($msvc,$sdki,$sdkl,'C:/SFBundle/tools/ispc-v1.31.0-windows/bin',"$Out/native")
    }
    if($LASTEXITCODE) { throw '네이티브 빌드 실패' }
    if($Managed) {
        foreach($edition in @('Player','Dev','PlayerAuto')) {
            Wait-Game
            $props=@()
            if($edition -ne 'Dev') { $props+='-p:Edition=Player' }
            if($edition -eq 'PlayerAuto') { $props+='-p:AutoTestBuild=1' }
            Invoke-IdleBuild 'dotnet' (@('build',"$repo/StutterFix.csproj",'-c','Release')+$props+@('-o',"$Out/$edition","-p:SfNativePath=$Out/native/sfnative.dll","-p:IntermediateOutputPath=$Out/obj/$edition/","-p:MSBuildProjectExtensionsPath=$Out/obj/restore-$edition/")) *> "$Out/build-$edition.txt"
            if($LASTEXITCODE) { throw "관리 코드 빌드 실패: $edition" }
        }
        Wait-Game
        Invoke-IdleBuild 'dotnet' @('run','--project',"$PSScriptRoot/package/PackageCheck.csproj","-p:OutputPath=$Out/package-bin/","-p:IntermediateOutputPath=$Out/package-obj/","-p:MSBuildProjectExtensionsPath=$Out/package-restore/",'--',$Out)
        if($LASTEXITCODE) { throw '패키지 검사 실패' }
    }
    Push-Location $Out
    try {
        Wait-Game
        Invoke-IdleBuild 'cl.exe' @('/nologo','/std:c++17','/EHsc','/O2','/MT','/W4','/WX','/utf-8',"$PSScriptRoot/check.cpp",'/Fe:TwoScaleCheck.exe','d3d11.lib','d3dcompiler.lib','dxgi.lib')
        if($LASTEXITCODE) { throw '독립 시험 빌드 실패' }
        & dumpbin.exe /nologo /exports "$Out/native/sfnative.dll" | Set-Content -Encoding UTF8 "$Out/exports.txt"
        if($Run) {
            do {
                Wait-Game
                $ErrorActionPreference='Continue'
                try { & "$Out/TwoScaleCheck.exe" "$Out/native/sfnative.dll" 2>&1 | Tee-Object "$Out/check.txt"; $testExit=$LASTEXITCODE }
                finally { $ErrorActionPreference='Stop' }
                if($testExit -eq 2) { Write-Output '게임 시작으로 독립 시험 중단: 1분 뒤 재확인'; Start-Sleep -Seconds 60 }
                elseif($testExit) { throw '독립 시험 실패' }
            } while($testExit -eq 2)
        }
    } finally { Pop-Location }
} finally { $env:INCLUDE=$oldInclude; $env:LIB=$oldLib; $env:PATH=$oldPath }
