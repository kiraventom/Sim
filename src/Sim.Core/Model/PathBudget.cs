using System;
using System.Diagnostics;

namespace Sim.Model;

/// <summary>
/// Бюджет построений маршрута на один тик.
///
/// Мир тикает с частотой 60 Гц, и шаг жителя — это фиксированное расстояние за тик.
/// Значит любая работа, которая не влезла в 16.7 мс, роняет частоту тиков, а вместе
/// с ней и скорость ВСЕХ жителей сразу: они «замедляются», а когда тяжёлый тик прошёл —
/// «ускоряются». Поэтому в тик разрешено одно построение маршрута, и у него есть
/// дедлайн: не успели — житель идёт прямым/боковым шагом (<see cref="PathProfileKind.Pending"/>),
/// а маршрут построится на следующем тике.
/// </summary>
internal sealed class PathBudget
{
    /// <summary>Сколько построений маршрута разрешено в одном тике.</summary>
    public const int PerTick = 1;

    // стартовый запас нужен тем, кто строит маршрут вне тика (тесты, отладка)
    private int _left = PerTick;

    /// <summary>Дедлайн планирования в этом тике (в тиках <see cref="Stopwatch"/>).</summary>
    public long Deadline { get; private set; } = long.MaxValue;

    /// <summary>
    /// Начать тик: сбросить счётчик и поставить дедлайн. <paramref name="budgetMilliseconds"/>
    /// меньше нуля — без дедлайна (так зовут тесты, которым важна геометрия, а не время).
    /// </summary>
    public void BeginTick(double budgetMilliseconds)
    {
        _left = PerTick;

        Deadline = budgetMilliseconds > 0
            ? Stopwatch.GetTimestamp() + (long)(budgetMilliseconds * Stopwatch.Frequency / 1000.0)
            : long.MaxValue;
    }

    /// <summary>Просрочен ли бюджет тика прямо сейчас.</summary>
    public bool IsExpired => Stopwatch.GetTimestamp() > Deadline;

    /// <summary>Можно ли начать ещё одно построение в этом тике.</summary>
    public bool TryTake()
    {
        if (_left <= 0)
            return false;

        --_left;
        return true;
    }
}
