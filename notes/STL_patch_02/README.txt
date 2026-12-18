STL 0.1 — Patch 02
Extract into repository root.
git apply --check stl_02_native_pe_validation.patch
git apply stl_02_native_pe_validation.patch
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Test-NativePE.ps1 -Path program.exe
Basic structural validation only; Windows execution not tested.
