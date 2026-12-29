@echo off
rem Builds native\sfnative.dll from native\sfnative\sfnative.c + sfdxt.ispc (StutterFix's own code: PNG unfilter + DXT encoder, x64, static CRT).
rem sfinflate.c adds a streaming copy of libdeflate 1.24's decompressor (native\sfnative\libdeflate, MIT; stream_template.h is
rem generated from its decompress_template.h) that decodes big PNGs straight into the downscaler.
rem Same toolchain as build-libdeflate.bat, plus the Intel ISPC compiler for the DXT encoder:
rem   ISPC https://github.com/ispc/ispc v1.31.0 (ispc-v1.31.0-windows.zip, BSD-3-Clause)
rem   Targets SSE2 / SSE4.1 / AVX2 in one DLL; the ISPC dispatcher picks the best one for the CPU at run time.
rem   --opt=disable-fma keeps the float rounding of the C code, so the output is byte-identical to the scalar encoder.
rem /Brepro makes the output identical on every build.
rem framegen.cpp adds the default-OFF experimental output worker; no setup or hooks until enabled.
rem Usage:   build-sfnative.bat MSVC_DIR SDK_INCLUDE_DIR SDK_X64_LIB_DIR ISPC_BIN_DIR
rem Example: build-sfnative.bat "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Tools\MSVC\14.44.35207" C:\SFBundle\winsdk\microsoft.windows.sdk.cpp\c\Include\10.0.26100.0 C:\SFBundle\winsdk\microsoft.windows.sdk.cpp.x64\c C:\SFBundle\tools\ispc-v1.31.0-windows\bin
rem (ASCII only: cmd reads .bat files in the console code page)
setlocal
set "MSVC=%~1"
set "SDKI=%~2"
set "SDKL=%~3"
set "PATH=%MSVC%\bin\Hostx64\x64;%~4;%PATH%"
set "INCLUDE=%MSVC%\include;%SDKI%\ucrt;%SDKI%\um;%SDKI%\shared;%SDKI%\winrt"
set "LIB=%MSVC%\lib\x64;%SDKL%\ucrt\x64;%SDKL%\um\x64"
set "OUT=%TEMP%\sfnative_build"
if not "%~5"=="" set "OUT=%~5"
if not exist "%OUT%" mkdir "%OUT%"
cd /d "%OUT%"
ispc "%~dp0sfnative\sfdxt.ispc" -O2 --arch=x86-64 --target-os=windows --target=sse2-i32x4,sse4.1-i32x4,avx2-i32x8 --opt=disable-fma -o sfdxt.obj
if errorlevel 1 exit /b 1
ispc "%~dp0sfnative\sfbc7.ispc" -O2 --arch=x86-64 --target-os=windows --target=sse2-i32x4,sse4.1-i32x4,avx2-i32x8 --opt=disable-fma -o sfbc7i.obj
if errorlevel 1 exit /b 1
ispc "%~dp0sfnative\sfbc7f.ispc" -O2 --arch=x86-64 --target-os=windows --target=avx2-i16x16 --opt=disable-fma -o sfbc7fi.obj
if errorlevel 1 exit /b 1
ispc "%~dp0sfnative\sfmotion.ispc" -O2 --arch=x86-64 --target-os=windows --target=sse2-i32x4,sse4.1-i32x4,avx2-i32x8,avx512skx-x16 --opt=disable-fma -o sfmotion.obj
if errorlevel 1 exit /b 1
cl /nologo /c /O2 /GL /MT /Brepro /W3 "%~dp0sfnative\sfnative.c" "%~dp0sfnative\sfbc7.c" "%~dp0sfnative\sfbc7f.c" "%~dp0sfnative\sfshape.c" "%~dp0sfnative\sfshake.c" "%~dp0sfnative\sfinflate.c" "%~dp0sfnative\libdeflate\lib\x86\cpu_features.c" "%~dp0sfnative\libdeflate\lib\utils.c"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /EHsc /O2 /MT /Brepro /W4 /WX "%~dp0sfnative\framegen.cpp"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /EHsc /O2 /fp:strict /MT /Brepro /W4 /WX "%~dp0sfnative\direct_tracks.cpp" "%~dp0sfnative\direct_renderer.cpp" "%~dp0sfnative\dr2.cpp"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /O2 /fp:strict /arch:SSE2 /MT /Brepro /W4 /WX "%~dp0sfnative\decobatch.cpp" "%~dp0sfnative\late.cpp" "%~dp0sfnative\decokeep.cpp" "%~dp0sfnative\tilesheet.cpp" "%~dp0sfnative\tileglow.cpp" "%~dp0sfnative\animstep.cpp" "%~dp0sfnative\gpufx.cpp"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /O2 /MT /Brepro /W4 /WX "%~dp0sfnative\offer.cpp" "%~dp0sfnative\tilerest.cpp" "%~dp0sfnative\finalview.cpp" "%~dp0sfnative\matswap.cpp" "%~dp0sfnative\codeledger.cpp" "%~dp0sfnative\drawjoin.cpp" "%~dp0sfnative\grabsplit.cpp" "%~dp0sfnative\grabcut.cpp" "%~dp0sfnative\uirect.cpp" "%~dp0sfnative\audiorest.cpp" "%~dp0sfnative\spriteahead.cpp" "%~dp0sfnative\quickinvoke.cpp" "%~dp0sfnative\enginelean.cpp" "%~dp0sfnative\nodeahead.cpp" "%~dp0sfnative\earlybounds.cpp" "%~dp0sfnative\behrest.cpp" "%~dp0sfnative\cullfast.cpp" "%~dp0sfnative\walkahead.cpp" "%~dp0sfnative\objroom.cpp"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /O2 /fp:precise /arch:AVX2 /MT /Brepro /W4 /WX "%~dp0sfnative\cullwide.cpp"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /EHsc /O2 /MT /Brepro /W4 /WX /utf-8 "%~dp0sfnative\twoscale.cpp"
if errorlevel 1 exit /b 1
cl /nologo /c /std:c++17 /EHsc /O2 /MT /Brepro /W4 /WX /utf-8 "%~dp0sfnative\sfextex.cpp" "%~dp0sfnative\cutdraw.cpp" "%~dp0sfnative\blurlean.cpp" "%~dp0sfnative\barcut.cpp" "%~dp0sfnative\filterfuse.cpp" "%~dp0sfnative\stuck.cpp" "%~dp0sfnative\gcmark.cpp"
if errorlevel 1 exit /b 1
link /nologo /DLL /LTCG /Brepro /DEF:"%~dp0sfnative\sfnative.def" /OUT:sfnative.dll sfextex.obj cutdraw.obj blurlean.obj barcut.obj filterfuse.obj stuck.obj gcmark.obj tilerest.obj finalview.obj matswap.obj codeledger.obj drawjoin.obj grabsplit.obj grabcut.obj uirect.obj audiorest.obj spriteahead.obj quickinvoke.obj enginelean.obj nodeahead.obj earlybounds.obj behrest.obj cullfast.obj walkahead.obj objroom.obj cullwide.obj late.obj decokeep.obj tilesheet.obj tileglow.obj animstep.obj gpufx.obj sfnative.obj sfbc7.obj sfbc7f.obj sfbc7fi.obj sfshape.obj sfshake.obj sfbc7i.obj sfbc7i_sse2.obj sfbc7i_sse4.obj sfbc7i_avx2.obj sfinflate.obj cpu_features.obj utils.obj sfdxt.obj sfdxt_sse2.obj sfdxt_sse4.obj sfdxt_avx2.obj sfmotion.obj sfmotion_sse2.obj sfmotion_sse4.obj sfmotion_avx2.obj sfmotion_avx512skx.obj framegen.obj decobatch.obj offer.obj direct_tracks.obj direct_renderer.obj dr2.obj twoscale.obj d3d11.lib dxgi.lib d3dcompiler.lib user32.lib
if errorlevel 1 exit /b 1
if not "%~5"=="" goto :isolated
copy /y sfnative.dll "%~dp0sfnative.dll" >nul
if errorlevel 1 exit /b 1
echo OK %~dp0sfnative.dll
exit /b 0
:isolated
echo OK %OUT%\sfnative.dll
exit /b 0
