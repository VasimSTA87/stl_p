STL 0.1 — патч 05
Розпакуйте архів у корінь репозиторію.
git apply --check stl_05_type_validation.patch
git apply stl_05_type_validation.patch

Тести у tests/roadmap:
 type_valid.stl — компіляція та запуск мають дати type_valid.expected.txt.
 type_invalid_assignment.stl — має бути відхилений компілятором.
 type_invalid_cross_assignment.stl — має бути відхилений компілятором.
 type_overflow.stl — очікується помилка компіляції або виконання, не тихе переповнення (запропонована політика перевірки).
Запускайте кожен тест окремо через наявний компілятор STL та повторіть в інтерпретаторі. Не запускайте старий EXE після невдалої компіляції.
Патч додає лише регресійні тести. Виконання STL під Windows не перевірено.
