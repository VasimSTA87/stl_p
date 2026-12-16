@echo off
setlocal
rem Run in the x64 Native Tools Command Prompt for Visual Studio.
where cl.exe >nul 2>&1 || (echo cl.exe not found. Use x64 Native Tools Command Prompt.& exit /b 1)
if /i not "%VSCMD_ARG_TGT_ARCH%"=="x64" (echo An x64 MSVC toolchain is required.& exit /b 1)
set "OUT=%~1"
if not defined OUT set "OUT=%~dp0..\..\examples\managed"
if not exist "%OUT%" (
    mkdir "%OUT%" || exit /b 1
)
for %%I in ("%OUT%") do set "OUT=%%~fI"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (echo .NET Framework 4.x C# compiler not found.& exit /b 1)
pushd "%OUT%" || exit /b 1
cl.exe /nologo /LD /MT /O2 /W4 /EHsc "%~dp0stlmanaged.cpp" /link /MACHINE:X64 /OUT:stlmanaged.dll
if errorlevel 1 (popd& exit /b 1)
"%CSC%" /nologo /target:library /platform:anycpu /out:ManagedDemo.dll "%~dp0ManagedDemo.cs"
if errorlevel 1 (popd& exit /b 1)
popd
echo Built stlmanaged.dll and ManagedDemo.dll in "%OUT%".
