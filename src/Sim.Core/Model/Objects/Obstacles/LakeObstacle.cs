using System;
using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Озеро: одно на карту, крупное. Проходимо только у берега — в полосе
/// <see cref="ShoreBandWidth"/> от края вода мелкая, глубже пройти нельзя.
/// Где именно мелко, решает <see cref="TerrainGrid"/>: он строит маску озера
/// и считает расстояние до края по сетке.
/// </summary>
internal sealed class LakeObstacle(int id, IReadOnlyList<Rect> parts) : Obstacle(id, parts)
{
    public override ObstacleKind Kind => ObstacleKind.Lake;

    public override bool IsPassable => true;

    public override double GetSpeedFactor(Point point) => TerrainRules.WaterSpeedFactor;

    /// <summary>Ширина мелководья: доля от размера самого озера, а не от карты.</summary>
    public double ShoreBandWidth => Math.Clamp(Size.Width * TerrainRules.LakeShoreBandRatio, TerrainRules.LakeShoreBandMin, TerrainRules.LakeShoreBandMax);
}
