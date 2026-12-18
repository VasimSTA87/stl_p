STL — PATCH 15: ВКЛАДЕНІ ДВІЙКОВІ СТРУКТУРИ

Основа: патч 14 (усі попередні залежності, включно з 10 v2).
Розпакуйте ZIP та виконайте в корені STL:
    git apply --check stl_15_composite_layouts.patch
    git apply stl_15_composite_layouts.patch

Нові можливості:
- rawStruct("Name" packing "field" "type" count ...) — опис структури;
- rawUnion(...) — спільне розміщення полів у пам'яті;
- packing: 0 (природне), 1, 2, 4, 8;
- вкладені структури, масиви скалярів і структур, посилання вперед;
- шляхи до полів, наприклад "header.length", "records[2].code";
- structFieldCount, structFieldStride, structElemAddr, structElemRead,
  structElemWrite з перевіркою динамічних індексів;
- оголошення схем у модулях STL;
- ptr у extern — точний 64-бітний псевдонім uint64 для передачі адрес DLL.
Звичайні структури STL і функції з патча 14 не змінюють семантику.

Документація після застосування: docs/STL-COMPOSITE-LAYOUTS.md
Регресія (64-бітний Windows PowerShell 5.1, за наявності звичайної збірки):
    powershell -NoProfile -ExecutionPolicy Bypass -File tests/NativeCompositeLayoutsSmoke.ps1 -AssemblyPath STL/bin/Debug/STL.exe
Для перевірки незалежної моделі розмітки і x64 bounds check на Linux x64:
    python3 verify_composite_layout.py

Перевірено: git apply --check, git diff --check, повторне застосування до
чистого стану патча 14, 44 102 незалежні перевірки моделі та ізольованого
машинного коду. Повний компілятор C# і Windows PE тут не запускалися.
Єдиний EXE не збирався.

Обмеження: автоматичне керування сирою пам'яттю, перевірка фактичної
довжини виділеного блоку, передачі агрегатів за значенням, C-бітові поля
та автоматичний FFI-маршалінг залишаються наступними етапами.
