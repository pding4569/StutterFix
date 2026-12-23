@echo off
setlocal
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
set "S=C:\SFBundle\winsdk\microsoft.windows.sdk.cpp\c\Include\10.0.26100.0"
set "L=C:\SFBundle\winsdk\microsoft.windows.sdk.cpp.x64\c"
set "INCLUDE=%VCToolsInstallDir%include;%S%\ucrt;%S%\um;%S%\shared;%S%\winrt"
set "LIB=%VCToolsInstallDir%lib\x64;%L%\ucrt\x64;%L%\um\x64"
cd /d "%~dp0"
cl /nologo /LD /std:c++17 /O2 /MT /W3 /utf-8 jitlog.cpp /link /OUT:jitlog.dll
del jitlog.obj jitlog.exp jitlog.lib 2>nul
