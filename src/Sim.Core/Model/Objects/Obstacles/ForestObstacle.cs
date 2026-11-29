using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>Дерево: мелкое, растёт плотными кластерами, проходимо с замедлением до четверти.</summary>
internal sealed class ForestObstacle(int id, IReadOnlyList<Rect> parts) : Obstacle(id, parts)
{
    public override ObstacleKind Kind => ObstacleKind.Forest;
    public override bool IsPassable => true;
    public override double GetSpeedFactor(Point point) => TerrainRules.ForestSpeedFactor;
}
