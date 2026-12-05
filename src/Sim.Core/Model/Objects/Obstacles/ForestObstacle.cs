using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Крона дерева: то, что видно сверху и под чем можно стоять.
///
/// Пройти сквозь крону можно, и скорость под ней обычная — это «непрепятствие»:
/// в местности она не отмечается вовсе. Ходить под кроной разрешено не только ради
/// прохода: житель без дома спит и отдыхает именно там (см. <see cref="World.NearestCrownPoint"/>).
///
/// Место крона всё же занимает (<see cref="Obstacle.HasCollision"/> не переопределён):
/// поэтому дома и другие деревья в неё не ставятся, и роща остаётся рощей.
/// Непроходим только ствол — <see cref="TrunkObstacle"/>.
/// </summary>
internal sealed class ForestObstacle(int id, IReadOnlyList<Rect> parts) : Obstacle(id, parts)
{
    public override ObstacleKind Kind => ObstacleKind.Forest;
    public override bool IsPassable => true;
    public override double SpeedFactorAt(Point point) => 1.0;
}
