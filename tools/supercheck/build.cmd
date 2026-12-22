@echo off
setlocal
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
set "S=C:\SFBundle\winsdk\microsoft.windows.sdk.cpp\c\Include\10.0.26100.0"
set "L=C:\SFBundle\winsdk\microsoft.windows.sdk.cpp.x64\c"
set "INCLUDE=%VCToolsInstallDir%include;%S%\ucrt;%S%\um;%S%\shared;%S%\winrt"
set "LIB=%VCToolsInstallDir%lib\x64;%L%\ucrt\x64;%L%\um\x64"
if not exist E:\StutterFixWork\supercheck mkdir E:\StutterFixWork\supercheck
cd /d E:\StutterFixWork\supercheck
cl /nologo /std:c++17 /EHsc /O2 /MT /W3 /utf-8 "%~dp0supercheck.cpp" /link user32.lib /OUT:supercheck.exe
