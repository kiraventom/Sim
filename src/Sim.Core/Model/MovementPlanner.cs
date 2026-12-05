using System;
using Sim.Geometry;

namespace Sim.Model;

/// <summary>
/// Как житель шагает по местности: скорость клетки плюс снос течением.
///
/// Вынесено отдельной функцией, потому что это же нужно проверять в тестах: «дойдёт ли
/// житель через реку» — это прогон шагов, а не вызов A*.
/// </summary>
internal static class MovementPlanner
{
    /// <summary>
    /// Шаг в точку <paramref name="target"/>. Возвращает смещение за тик.
    /// Снос, который утащил бы в непроходимое, отбрасывается: своими ногами идти можно всегда.
    /// </summary>
    public static Point Step(TerrainGrid terrain, Point pos, Point target, double speed, double timeScale = 1.0)
    {
        var offset = terrain.Apply(pos, GetDirectOffset(pos, target, speed), timeScale);

        var toTarget = target - pos;
        var length = toTarget.Length;

        if (length <= 0)
            return Point.ZERO;

        var direction = toTarget.Normalize();
        var along = offset.X * direction.X + offset.Y * direction.Y;

        // не проскакиваем узел пути, иначе житель дрожит вокруг него и никогда не доходит
        return along >= length ? toTarget : offset;
    }

    /// <summary>Шаг по прямой без учёта местности, но с подрезкой длины траектории.</summary>
    public static Point GetDirectOffset(Point pos, Point target, double speed)
    {
        var trajectory = target - pos;
        var direction = trajectory.Normalize();

        var offset = direction * speed;

        if (offset.Length >= trajectory.Length)
            offset = trajectory;

        return offset;
    }

    /// <summary>
    /// Насколько выгодно идти в этом направлении по течению.
    ///
    /// Снос — не сила, а смещение: житель не подруливает против него. Поэтому считаем две вещи:
    /// вдоль направления снос помогает (по течению) или мешает (против), а поперёк — просто
    /// смывает с линии, и это стоит времени на исправление. Без второй части планировщик
    /// считал дешёвым ход «поперёк течения», который на деле превращается в снос вбок.
    /// </summary>
    public static double EffectiveSpeed(double speedFactor, Point drift, Point direction, double nominalStep)
    {
        if (drift.IsZero())
            return speedFactor;

        var step = Math.Max(nominalStep, 1e-9);
        var along = (drift.X * direction.X + drift.Y * direction.Y) / step;
        var driftLength = drift.Length / step;
        var lateral = Math.Sqrt(Math.Max(0, driftLength * driftLength - along * along));

        var progress = speedFactor + along - lateral * TerrainRules.LateralDriftPenalty;

        return Math.Max(TerrainRules.MinEffectiveSpeed, progress);
    }
}
