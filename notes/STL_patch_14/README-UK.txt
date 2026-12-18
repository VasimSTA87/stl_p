STL — патч №14: структури в сирій пам'яті
========================================

Залежності: патчі №08–13, включно з №10 v2.
З кореня репозиторію:
  git apply --check stl_14_raw_structures.patch
  git apply stl_14_raw_structures.patch

Нові функції Native:
  structSize(name), structAlign(name)
  structOffset(name field), structFieldSize(name field)
  structAlloc(name count), structAt(base name index)
  structAddr(base name field)
  structRead(base name field), structWrite(base name field value)

Для схеми використовується існуючий top-level struct з явно
типізованими числовими полями. Підтримано всі 17 скалярних типів.
Природне вирівнювання 1/2/4/8 байтів. uint1 — окремий байт.
Схема незмінна; звичайні поля STL залишаються окремими значеннями.
structAlloc виділяє нульову пам'ять, а не копіює ініціалізатори.
Немає автоматичної перевірки власності/меж вказівників.
Вкладені структури, inline-масиви, unions і packed layout
залишені для наступного етапу.

Документація: docs/STL-RAW-STRUCTURES.md
Тести Windows: tests/NativeRawStructuresSmoke.ps1

Перевірено:
- git apply --check на базі після попередніх патчів;
- git diff --check;
- 14063 незалежні перевірки скалярного вирівнювання та
  ізольованих x64 інструкцій обчислення адрес і розміру.

Повна збірка C# і Windows-тести не виконані в цьому Linux
середовищі. Єдиний EXE не збирався.
