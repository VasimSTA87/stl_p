STL 0.1 — patch 06
Додаткові регресійні сценарії для машинних блоків та регістрів.
Встановлення з кореня stl_p:
 git apply --check stl_06_machine_regression.patch
 git apply stl_06_machine_regression.patch
Скомпілюйте tests/roadmap/machine_isolation.stl нативним компілятором.
Порівняйте stdout з machine_isolation.expected.txt (код завершення 0).
Файли machine_invalid_jump.stl і machine_invalid_stack.stl повинні бути відхилені компілятором.
Існуючий комплексний тест: tests/NativeMachineSmoke.ps1 -AssemblyPath <шлях до збірки STL> (64-bit Windows PowerShell 5.1).
Нові сценарії не підключено автоматично до цього комплексу. Код компілятора не змінено. Очікування ізоляції asm64 від прямих регістрів потребує підтвердження виконанням.
