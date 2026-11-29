using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>Камень: небольшой, разбросан по карте, пройти нельзя.</summary>
internal sealed class RockObstacle(int id, IReadOnlyList<Rect> parts) : Obstacle(id, parts)
{
    public override ObstacleKind Kind => ObstacleKind.Rock;
    public override bool IsPassable => false;
    public override double GetSpeedFactor(Point point) => 0;
}
