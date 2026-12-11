using System;
using System.Collections.Generic;
using Sim.Model.Objects.Obstacles;
using SkiaSharp;

namespace Sim.View;

public static class Fonts
{
    public static SKFont Info { get; } = new SKFont(SKTypeface.CreateDefault());
}

public static class Brushes
{
    private static readonly Dictionary<SKColor, SKPaint> _cache = [];

    public static SKPaint Invalid { get; } = new SKPaint { Color = SKColors.Red };
    public static SKPaint Unknown { get; } = new SKPaint { Color = SKColors.Pink };
    public static SKPaint Info { get; } = new SKPaint { Color = SKColors.White };
    public static SKPaint Path { get; } = new SKPaint { Color = SKColors.Gray.WithAlpha(70), IsStroke = true, PathEffect = SKPathEffect.CreateDash([ 5, 5 ], 0) };
    public static SKPaint RebuiltPath { get; } = new SKPaint { Color = SKColors.Red, IsStroke = true };
    public static SKPaint FrozenPath { get; } = new SKPaint { Color = SKColors.SteelBlue, IsStroke = true };
    public static SKPaint Human { get; } = new SKPaint { Color = SKColors.LightGreen };

    /// <summary>Запасной цвет препятствия, если тип неизвестен.</summary>
    public static SKPaint Obstacle { get; } = new SKPaint { Color = SKColors.Brown };

    public static SKPaint Rock { get; } = new SKPaint { Color = new SKColor(0x76, 0x72, 0x6C) };
    public static SKPaint Forest { get; } = new SKPaint { Color = new SKColor(0x24, 0x5C, 0x33) };

    /// <summary>
    /// Ствол дерева: пятно в центре кроны — единственное непроходимое в дереве.
    /// Тот же зелёный, что у кроны, но заметно темнее (тот же оттенок и насыщенность,
    /// светлота ниже), чтобы ствол читался на кроне, но не выпадал из «леса».
    /// </summary>
    public static SKPaint Trunk { get; } = new SKPaint { Color = new SKColor(0x1A, 0x42, 0x25) };

    /// <summary>
    /// Вода одна на всё: река и озеро рисуются одним цветом — по просьбе автора
    /// разницы между ними в цвете быть не должно.
    /// </summary>
    public static SKPaint Water { get; } = new SKPaint { Color = new SKColor(0x1D, 0x4E, 0x8C) };

    public static SKPaint Building { get; } = new SKPaint { Color = SKColors.Azure };
    public static SKPaint Background { get; } = new SKPaint { Color = new SKColor(0x22, 0x22, 0x22) };
    public static SKPaint Visor { get; } = new SKPaint { Color = new SKColor(0xEE, 0x33, 0x33), IsStroke = true, PathEffect = SKPathEffect.CreateDash([ 5, 5 ], 0) };

    public static SKPaint SelectedPath { get; } = ApplySelection(Path);
    public static SKPaint SelectedHuman { get; } = ApplySelection(Human);
    public static SKPaint SelectedObstacle { get; } = ApplySelection(Obstacle);
    public static SKPaint SelectedBuilding { get; } = ApplySelection(Building);

    public static SKPaint SelectedRock { get; } = ApplySelection(Rock);
    public static SKPaint SelectedForest { get; } = ApplySelection(Forest);
    public static SKPaint SelectedTrunk { get; } = ApplySelection(Trunk);
    public static SKPaint SelectedWater { get; } = ApplySelection(Water);

    /// <summary>
    /// Цвет препятствия по типу: вода (озеро и река) синяя, крона зелёная, ствол тёмно-зелёный,
    /// камень серый.
    /// </summary>
    public static SKPaint ObstaclePaint(ObstacleKind kind, bool selected) => (kind, selected) switch
    {
        (ObstacleKind.Rock, false) => Rock,
        (ObstacleKind.Rock, true) => SelectedRock,
        (ObstacleKind.Forest, false) => Forest,
        (ObstacleKind.Forest, true) => SelectedForest,
        (ObstacleKind.Trunk, false) => Trunk,
        (ObstacleKind.Trunk, true) => SelectedTrunk,
        (ObstacleKind.Lake, false) => Water,
        (ObstacleKind.Lake, true) => SelectedWater,
        (ObstacleKind.River, false) => Water,
        (ObstacleKind.River, true) => SelectedWater,
        (_, false) => Obstacle,
        _ => SelectedObstacle,
    };

    public static SKPaint ChangeColor(SKPaint paint, SKColor color)
    {
        if (!_cache.TryGetValue(color, out var cached))
        {
            cached = paint.Clone();
            cached.Color = color;
            _cache[color] = cached;
        }

        return cached;
    }

    private static SKPaint ApplySelection(SKPaint brush)
    {
        var clone = brush.Clone();
        clone.Color.ToHsl(out var h, out var s, out var l);
        l = Math.Min(100f, l + 15);
        clone.Color = SKColor.FromHsl(h, s, l);
        return clone;
    }
}
