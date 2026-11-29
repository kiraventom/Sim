using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Река: вытянутая, извилистая, впадает в озеро. Идти по ней можно, но медленно
/// и сносит течением — поток всегда направлен к озеру (в его центр).
/// </summary>
internal sealed class RiverObstacle(int id, IReadOnlyList<Rect> parts, Point flowTarget) : Obstacle(id, parts)
{
    /// <summary>Куда течёт вода: центр озера, в которое река впадает.</summary>
    public Point FlowTarget { get; } = flowTarget;

    public override ObstacleKind Kind => ObstacleKind.River;

    public override bool IsPassable => true;

    public override double GetSpeedFactor(Point point) => TerrainRules.WaterSpeedFactor;

    public override Point GetDrift(Point point)
    {
        var toTarget = FlowTarget - point;

        if (toTarget.IsZero())
            return Point.ZERO;

        return toTarget.Normalize() * TerrainRules.RiverDriftPerTick;
    }
}
