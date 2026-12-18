STL — патч №12: перевиділення пам'яті та двійкові файли
======================================================

Залежності: патчі №08, №09, №10 v2, №11.
З кореня репозиторію:
  git apply --check stl_12_binary_files.patch
  git apply stl_12_binary_files.patch

Нові функції Native x64:
  memRealloc(address newSize), memClone(address size)
  binOpen(path mode), binClose(file), binRead(file buffer count)
  binWrite(file buffer count), binSeek(file offset origin)
  binTell(file), binSize(path), binFlush(file)

Розширено таблицю імпортів PE (realloc, ferror, _fseeki64, _ftelli64),
додано перевірки буферів і підтримку 64-бітних файлових позицій.
Оновлено редактор, документацію та регресійні тести.

Документація: docs/STL-BINARY-FILES.md
Windows-тести: tests/NativeBinaryFilesSmoke.ps1

Перевірено:
- git apply --check після попередніх патчів та git diff --check;
- 51 неперекривна ділянка PE, 36 імпортів та перенесення IAT
  (статична перевірка констант і структури, не скомпільований PE);
- 10009 ізольованих x64-тестів перевірки діапазонів буферів.

Повну збірку на .NET і Windows-тести не виконано: середовище Linux
не має компілятора C# та Windows runtime. Єдиний EXE не збирався.
Розмір буфера та час життя адрес і файлових дескрипторів контролює
програміст. Нові функції не емулюються інтерпретатором.
