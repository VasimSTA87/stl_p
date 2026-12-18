STL 0.1 - patch 03
Requires patch 02. Extract to repository root.
git apply --check stl_03_native_execution.patch
git apply stl_03_native_execution.patch
Compile a source containing: writeln 30
From Windows PowerShell run:
.\tools\Test-NativeExecution.ps1 -Path .\program.exe -ExpectedOutput "30`n"
Use only trusted locally compiled programs. The test executes the EXE.
Checks PE structure, timeout, exit code, stderr and exact stdout (normalizes CRLF).
Patch application checked in a temporary Git repository. Windows execution not tested.
