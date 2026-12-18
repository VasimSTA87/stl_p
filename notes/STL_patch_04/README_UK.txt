STL 0.1 — оновлення 04
Розпакуйте архів у корінь репозиторію.
git apply --check stl_04_integer_precision.patch
git apply stl_04_integer_precision.patch
Скомпілюйте кожен файл tests/roadmap/*.stl окремо звичним способом.
Перевірте результат відповідним *.expected.txt або Test-NativeExecution.ps1 з попереднього патча.
Очікуваний вивід кожної програми: два рядки зі значенням 1.
Це регресійні тести, а не виправлення компілятора. Виконання STL під Windows не перевірено.
