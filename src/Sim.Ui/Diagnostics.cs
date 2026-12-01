using System;

namespace SimUi;

/// <summary>
/// Единственная точка, куда UI отдаёт исключения. Конкретный хед подставляет свой
/// обработчик: Android пишет файл в доступный каталог, headless-тест — в консоль.
/// </summary>
public static class Diagnostics
{
    public static Action<string, Exception> Handler { get; set; }

    public static void Report(string source, Exception exception)
    {
        try
        {
            Handler?.Invoke(source, exception);
        }
        catch
        {
            // диагностика не должна валить UI
        }
    }
}
