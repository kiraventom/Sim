using System;
using System.Collections.Generic;
using Sim.Geometry;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Препятствие — один объект мира, но геометрия у него составная: несколько
/// прямоугольников, которые клипают друг друга (озеро собрано из «плит», река —
/// из сегментов русла). Один прямоугольник — это вырожденный случай.
///
/// Тип (наследник) задаёт цвет и проходимость: камень и ствол дерева не проходимы,
/// крона проходима насквозь (скорость обычная), озеро — только по берегу, река —
/// со сносом по течению.
/// </summary>
internal abstract class Obstacle : SimObject, ICostField
{
    private readonly Rect[] _parts;

    protected Obstacle(int id, IReadOnlyList<Rect> parts) : base(id, GetBoundingSize(parts))
    {
        _parts = [.. parts];
    }

    /// <summary>Прямоугольники, из которых собрана форма (в координатах мира).</summary>
    public IReadOnlyList<Rect> Parts => _parts;

    public abstract ObstacleKind Kind { get; }

    /// <summary>Занимает место при генерации: препятствия не налезают друг на друга.</summary>
    public override bool HasCollision => true;

    /// <summary>Непроходимое насквозь препятствие (камень, ствол) блокирует и путь, и движение.</summary>
    public override bool BlocksPath => !IsPassable;

    /// <summary>Есть ли хоть какая-то скорость внутри препятствия.</summary>
    public abstract bool IsPassable { get; }

    /// <summary>Множитель скорости в точке (1 — обычная, 0 — пройти нельзя).</summary>
    public abstract double SpeedFactorAt(Point point);

    /// <summary>Снос течением за тик в этой точке, в долях карты.</summary>
    public virtual Point DriftAt(Point point) => Point.ZERO;

    public bool Contains(Point point)
    {
        foreach (var part in _parts)
        {
            if (part.Contains(point))
                return true;
        }

        return false;
    }

    private static Size GetBoundingSize(IReadOnlyList<Rect> parts)
    {
        if (parts.Count == 0)
            return Size.INVALID;

        var left = parts[0].Left;
        var top = parts[0].Top;
        var right = parts[0].Right;
        var bottom = parts[0].Bottom;

        for (int i = 1; i < parts.Count; ++i)
        {
            left = Math.Min(left, parts[i].Left);
            top = Math.Min(top, parts[i].Top);
            right = Math.Max(right, parts[i].Right);
            bottom = Math.Max(bottom, parts[i].Bottom);
        }

        return new Size(right - left, bottom - top);
    }
}
