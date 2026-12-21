@echo off
setlocal
set "MSVC=%~1"
set "SDKI=%~2"
set "SDKL=%~3"
set "PATH=%MSVC%\bin\Hostx64\x64;%PATH%"
set "INCLUDE=%MSVC%\include;%SDKI%\ucrt;%SDKI%\um;%SDKI%\shared;%SDKI%\winrt"
set "LIB=%MSVC%\lib\x64;%SDKL%\ucrt\x64;%SDKL%\um\x64"
cl /nologo /LD /std:c++17 /EHsc /O2 /MT /W4 /WX /Brepro "%~dp0gpu.cpp" /Fo"%~4\bc7lab_gpu.obj" /link /OUT:"%~4\bc7lab_gpu.dll" d3d11.lib dxgi.lib d3dcompiler.lib windowscodecs.lib ole32.lib
exit /b %ERRORLEVEL%
