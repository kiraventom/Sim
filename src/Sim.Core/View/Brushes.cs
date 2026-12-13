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

    /// <summary>Подошва камня: тот же серый, но заметно темнее — камень стоит на земле.</summary>
    public static SKPaint RockShadow { get; } = new SKPaint { Color = new SKColor(0x45, 0x42, 0x3E) };
    public static SKPaint Forest { get; } = new SKPaint { Color = new SKColor(0x24, 0x5C, 0x33) };

    /// <summary>
    /// Ствол дерева: единственное непроходимое в дереве. Коричневый — так дерево в виде
    /// «сверху и сбоку» читается сразу: зелёная крона на коричневой ноге.
    /// </summary>
    public static SKPaint Trunk { get; } = new SKPaint { Color = new SKColor(0x5B, 0x3A, 0x22) };

    /// <summary>
    /// Кайма кроны: тёмный оттенок того же зелёного. Без неё кроны соседних деревьев
    /// сливаются в одно зелёное пятно — кайма отделяет ближнюю крону от дальней.
    /// </summary>
    public static SKPaint ForestEdge { get; } = new SKPaint { Color = new SKColor(0x12, 0x2B, 0x17) };

    /// <summary>
    /// Вода одна на всё: река и озеро рисуются одним цветом — по просьбе автора
    /// разницы между ними в цвете быть не должно.
    /// </summary>
    public static SKPaint Water { get; } = new SKPaint { Color = new SKColor(0x1D, 0x4E, 0x8C) };

    /// <summary>Крыша дома (верх спрайта): светлая, чтобы дом читался на траве.</summary>
    public static SKPaint Building { get; } = new SKPaint { Color = SKColors.Azure };

    /// <summary>Стена дома (низ спрайта): та же азур, но темнее крыши.</summary>
    public static SKPaint BuildingWall { get; } = new SKPaint { Color = new SKColor(0x6B, 0xB6, 0xD2) };

    /// <summary>
    /// Шалаш — из веток: тот же коричневый, что у ствола, но светлее, чтобы конус
    /// не сливался с деревьями. Дом и шалаш должны различаться с первого взгляда.
    /// </summary>
    public static SKPaint Hut { get; } = new SKPaint { Color = new SKColor(0x8A, 0x63, 0x33) };

    /// <summary>Вход в шалаш: тёмный проём.</summary>
    public static SKPaint HutEntrance { get; } = new SKPaint { Color = new SKColor(0x2A, 0x1C, 0x10) };

    /// <summary>Ветка на земле: светлее ствола — их иначе не отличить от подошвы дерева.</summary>
    public static SKPaint Branch { get; } = new SKPaint { Color = new SKColor(0x9C, 0x74, 0x45) };
    public static SKPaint Background { get; } = new SKPaint { Color = new SKColor(0x22, 0x22, 0x22) };
    public static SKPaint Visor { get; } = new SKPaint { Color = new SKColor(0xEE, 0x33, 0x33), IsStroke = true, PathEffect = SKPathEffect.CreateDash([ 5, 5 ], 0) };

    public static SKPaint SelectedPath { get; } = ApplySelection(Path);
    public static SKPaint SelectedHuman { get; } = ApplySelection(Human);
    public static SKPaint SelectedObstacle { get; } = ApplySelection(Obstacle);
    public static SKPaint SelectedBuilding { get; } = ApplySelection(Building);
    public static SKPaint SelectedBuildingWall { get; } = ApplySelection(BuildingWall);
    public static SKPaint SelectedRockShadow { get; } = ApplySelection(RockShadow);

    public static SKPaint SelectedRock { get; } = ApplySelection(Rock);
    public static SKPaint SelectedForest { get; } = ApplySelection(Forest);
    public static SKPaint SelectedForestEdge { get; } = ApplySelection(ForestEdge);
    public static SKPaint SelectedTrunk { get; } = ApplySelection(Trunk);
    public static SKPaint SelectedHut { get; } = ApplySelection(Hut);
    public static SKPaint SelectedBranch { get; } = ApplySelection(Branch);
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
