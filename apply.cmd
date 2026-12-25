@echo off
setlocal
for %%N in (02 03 04 05 06 07 08) do (
 git apply --reverse --check "%~dp0stl_stdlib_%%N.patch" >nul 2>&1
 if errorlevel 1 (
  git apply --check "%~dp0stl_stdlib_%%N.patch" || exit /b 1
  git apply "%~dp0stl_stdlib_%%N.patch" || exit /b 1
 )
)
