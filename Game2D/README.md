# Game2D для STL

`Game2D.dll` — базовый 2D runtime для STL на OpenTK/OpenGL. Проект собирается под .NET Framework 4.7.2.

## Подключение

1. Соберите проект `Game2D`.
2. Скопируйте `Game2D.dll` и зависимость `OpenTK.dll` в `STL\bin\Debug\ExternalLibrary` или `STL\bin\Release\ExternalLibrary`.
3. В STL импортируйте библиотеку:

```stl
import Game2D dll;
```

Загрузчик STL ищет в DLL тип `Game2D.Game2D`, поэтому имя файла менять нельзя.

## Основной цикл

```stl
import Game2D dll;

Create("Моя игра", 800, 600);
while (!ShouldClose()) {
	PollEvents();
	BeginFrame(0.08, 0.1, 0.16);
	DrawRectangle(100, 100, 80, 60, 0.2, 0.8, 0.3);
	EndFrame();
}
Close();
```

Цвета задаются числами от `0` до `1`. Координата `(0, 0)` находится в левом верхнем углу окна.

## Функции

- `Create(title, width, height)` — создать окно.
- `PollEvents()` — обработать события окна; вызывайте один раз за кадр.
- `ShouldClose()` — вернуть `1`, если окно закрыто или запрошено закрытие.
- `GetDeltaTime()` — время с предыдущего вызова в секундах.
- `KeyDown(keyCode)` — проверить нажатие клавиши по числовому коду OpenTK `Key`.
- `BeginFrame(red, green, blue)` — очистить экран и начать кадр.
- `EndFrame()` — показать кадр.
- `DrawRectangle(x, y, width, height, red, green, blue)` — нарисовать заполненный прямоугольник.
- `DrawLine(x1, y1, x2, y2, red, green, blue, thickness)` — нарисовать линию.
- `DrawCircle(x, y, radius, red, green, blue, segments)` — нарисовать заполненный круг.
- `Close()` — закрыть и освободить окно.

Все вызовы рендеринга должны выполняться между `BeginFrame` и `EndFrame`.
