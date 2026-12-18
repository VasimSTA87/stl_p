STL patch 07 — native memory regression
Apply from repository root:
  git apply --check stl_07_memory_regression.patch
  git apply stl_07_memory_regression.patch
Compile tests/NativeMemoryRegression.stl with the native compiler to program.exe.
Compare output with tests/NativeMemoryRegression.expected.txt, or use patch 03:
  powershell -NoProfile -Command "& { .\tools\Test-NativeExecution.ps1 -Path .\program.exe -ExpectedOutput (Get-Content -Raw .\tests\NativeMemoryRegression.expected.txt).TrimEnd() }"
If the runner compares trailing newlines literally, pass the expected file content without TrimEnd instead.
Zero-initialization is an expected contract to verify, not a confirmed runtime result.
No compiler source changes. Windows execution not tested. Only allocated in-bounds memory is accessed.
