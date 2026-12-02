using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Река: вытянутая, извилистая, впадает в озеро. Идти по ней можно, но медленно
/// и (если течение включено) сносит — поток всегда направлен к озеру (в его центр).
///
/// Течение по умолчанию выключено (<c>WorldSettings.RiverCurrent</c>): река
/// тогда работает как обычное замедление ×0.5, а планирование маршрутов не уходит
/// в «drift-aware» режим.
/// </summary>
internal sealed class RiverObstacle(int id, IReadOnlyList<Rect> parts, Point flowTarget, WorldSettings settings) : Obstacle(id, parts)
{
    /// <summary>Куда течёт вода: центр озера, в которое река впадает.</summary>
    public Point FlowTarget { get; } = flowTarget;

    /// <summary>Включён ли снос течением у этой реки.</summary>
    public bool HasCurrent { get; } = settings.RiverCurrent;

    /// <summary>Снос за тик — в клетках, чтобы он был сравним с шагом жителя на любой карте.</summary>
    private double DriftPerTick { get; } = settings.Cells(TerrainRules.RiverDriftCellsPerTick);

    public override ObstacleKind Kind => ObstacleKind.River;

    public override bool IsPassable => true;

    public override double SpeedFactorAt(Point point) => TerrainRules.WaterSpeedFactor;

    public override Point DriftAt(Point point)
    {
        if (!HasCurrent)
            return Point.ZERO;

        var toTarget = FlowTarget - point;

        if (toTarget.IsZero())
            return Point.ZERO;

        return toTarget.Normalize() * DriftPerTick;
    }
}
