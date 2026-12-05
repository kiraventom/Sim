using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Ствол дерева: маленький (0.8–1.2 м в поперечнике), но непроходимый насквозь.
///
/// Зачем отдельный объект, а не «крона с дыркой»: у препятствия проходимость одна на всю
/// фигуру (<see cref="Obstacle.IsPassable"/>), а у дерева она разная — крона проходима,
/// ствол нет. Поэтому дерево на карте — два объекта: крона (<see cref="ForestObstacle"/>,
/// ставится первой) и ствол в её центре.
///
/// <see cref="Crown"/> нужен местности: непроходимость ствола расширяется на зазор
/// (чтобы маршрут не проходил вплотную), но не вылезает за крону — иначе на крупной
/// сетке один ствол превращался бы в стену шире самого дерева.
/// </summary>
internal sealed class TrunkObstacle(int id, Rect trunk, Rect crown) : Obstacle(id, [trunk])
{
    /// <summary>Крона, в центре которой стоит ствол: предел для расширения непроходимости.</summary>
    public Rect Crown { get; } = crown;

    /// <summary>Сам ствол — прямоугольник в центре кроны.</summary>
    public Rect Trunk => Parts[0];

    public override ObstacleKind Kind => ObstacleKind.Trunk;
    public override bool IsPassable => false;
    public override double SpeedFactorAt(Point point) => 0;
}
