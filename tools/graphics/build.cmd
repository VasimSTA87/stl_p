@echo off
setlocal
rem Usage: build.cmd "directory containing STL_Graphics.dll and OpenTK.dll" "EXE directory"
where cl.exe >nul 2>&1 || (echo Use x64 Native Tools Command Prompt for Visual Studio.& exit /b 1)
if /i not "%VSCMD_ARG_TGT_ARCH%"=="x64" (echo An x64 MSVC toolchain is required.& exit /b 1)
if "%~1"=="" (echo Supply the directory containing STL_Graphics.dll and OpenTK.dll.& exit /b 1)
set "LIBDIR=%~f1"
set "OUT=%~2"
if not defined OUT set "OUT=%~dp0..\..\examples\graphics-compat"
for %%I in ("%OUT%") do set "OUT=%%~fI"
if not exist "%LIBDIR%\STL_Graphics.dll" (echo STL_Graphics.dll not found in "%LIBDIR%".& exit /b 1)
if not exist "%LIBDIR%\OpenTK.dll" (echo OpenTK.dll not found in "%LIBDIR%".& exit /b 1)
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (echo .NET Framework 4.x C# compiler not found.& exit /b 1)
if not exist "%OUT%" mkdir "%OUT%"
if not exist "%OUT%" exit /b 1
pushd "%OUT%" || exit /b 1
cl.exe /nologo /LD /MT /O2 /W4 /EHsc "%~dp0stlgraphicsbridge.cpp" "%~dp0..\managed\stlmanaged.cpp" /link /MACHINE:X64 /OUT:stlgraphicsbridge.dll user32.lib
if errorlevel 1 goto fail
"%CSC%" /nologo /target:library /platform:x64 /out:STLGraphicsManaged.dll /reference:"%LIBDIR%\STL_Graphics.dll" /reference:"%LIBDIR%\OpenTK.dll" "%~dp0STLGraphicsBridge.cs"
if errorlevel 1 goto fail
if /i not "%LIBDIR%"=="%OUT%" (
    copy /y "%LIBDIR%\STL_Graphics.dll" "%OUT%\STL_Graphics.dll" >nul || goto fail
    copy /y "%LIBDIR%\OpenTK.dll" "%OUT%\OpenTK.dll" >nul || goto fail
    if exist "%LIBDIR%\OpenTK.dll.config" copy /y "%LIBDIR%\OpenTK.dll.config" "%OUT%\OpenTK.dll.config" >nul
)
popd
echo Graphics bridge built in "%OUT%".
exit /b 0
:fail
popd
exit /b 1
