using System;
using System.Collections.Generic;
using Sim.Geometry;
using Sim.Model.Objects.Obstacles;
using Sim.Utils;

namespace Sim.Model.Generation;

/// <summary>
/// Готовый элемент ландшафта: что за препятствие, из каких прямоугольников оно состоит
/// и (для реки) куда течёт вода.
/// </summary>
internal readonly struct LandscapeItem(ObstacleKind kind, Rect[] parts, Point flowTarget)
{
    public ObstacleKind Kind { get; } = kind;
    public Rect[] Parts { get; } = parts;
    public Point FlowTarget { get; } = flowTarget;
    public Rect Bounds { get; } = Rect.Union(parts);
}

/// <summary>
/// Расстановка препятствий паттернами, а не «случайный квадрат в случайном месте»:
///
/// * озеро — одно на карту, крупное, собрано из клипающихся плит (форма не прямоугольная);
/// * река — вытянутая извилистая цепочка сегментов от края карты до озера;
/// * лес — плотные кластеры мелких деревьев;
/// * камни — небольшие, разбросаны по карте.
///
/// Генератор сам следит, чтобы фигуры не налезали друг на друга и не вылезали за карту.
/// </summary>
internal sealed class LandscapeGenerator
{
    private const double MAP_MARGIN = 0.02;

    /// <summary>Сколько бюджета препятствий уходит в лес, остальное — камни.</summary>
    private const double FOREST_SHARE = 0.68;

    private readonly List<Rect> _taken = [];

    public IReadOnlyList<LandscapeItem> Generate(int obstaclesCount)
    {
        var items = new List<LandscapeItem>();

        if (obstaclesCount <= 0)
            return items;

        var budget = obstaclesCount;

        LandscapeItem? lake = null;

        if (budget >= 3)
        {
            lake = CreateLake();
            items.Add(lake.Value);
            budget--;
        }

        if (lake is not null && budget >= 2)
        {
            items.Add(CreateRiver(lake.Value));
            budget--;
        }

        var trees = (int)Math.Round(budget * FOREST_SHARE);
        items.AddRange(CreateForest(trees));
        items.AddRange(CreateRocks(budget - trees));

        return items;
    }

    private LandscapeItem CreateLake()
    {
        for (int attempt = 0; attempt < 40; ++attempt)
        {
            var rx = RND.Double(0.09, 0.15);
            var ry = rx * RND.Double(0.72, 1.0);
            var cx = RND.Double(MAP_MARGIN + rx, 1 - MAP_MARGIN - rx);
            var cy = RND.Double(MAP_MARGIN + ry, 1 - MAP_MARGIN - ry);

            var parts = BuildLakeParts(cx, cy, rx, ry);
            var bounds = Rect.Union(parts);

            if (!IsInsideMap(bounds) || Overlaps(bounds))
                continue;

            _taken.Add(bounds);
            return new LandscapeItem(ObstacleKind.Lake, parts, new Point(cx, cy));
        }

        // карта занята настолько, что озера не нашлось — отдаём маленькое в центр
        var fallback = BuildLakeParts(0.5, 0.5, 0.09, 0.08);
        _taken.Add(Rect.Union(fallback));
        return new LandscapeItem(ObstacleKind.Lake, fallback, new Point(0.5, 0.5));
    }

    /// <summary>Пять клипающихся плит (середина, север, юг, запад, восток) плюс два залива.</summary>
    private static Rect[] BuildLakeParts(double cx, double cy, double rx, double ry)
    {
        var parts = new List<Rect>
        {
            new(cx - 0.62 * rx, cy - 0.55 * ry, cx + 0.62 * rx, cy + 0.55 * ry),
            new(cx - 0.42 * rx, cy - 0.95 * ry, cx + 0.45 * rx, cy + 0.15 * ry),
            new(cx - 0.45 * rx, cy - 0.15 * ry, cx + 0.42 * rx, cy + 0.95 * ry),
            new(cx - 0.95 * rx, cy - 0.45 * ry, cx + 0.10 * rx, cy + 0.45 * ry),
            new(cx - 0.10 * rx, cy - 0.45 * ry, cx + 0.95 * rx, cy + 0.42 * ry),
        };

        // заливы: чтобы форма была не симметричной
        parts.Add(new Rect(cx + 0.45 * rx, cy + 0.25 * ry, cx + 0.80 * rx, cy + 0.70 * ry));
        parts.Add(new Rect(cx - 0.75 * rx, cy - 0.70 * ry, cx - 0.40 * rx, cy - 0.30 * ry));

        for (int i = 0; i < parts.Count; ++i)
            parts[i] = Jitter(parts[i], rx * 0.05, ry * 0.05);

        return [.. parts];
    }

    private LandscapeItem CreateRiver(LandscapeItem lake)
    {
        // русло обязано реально упереться в воду: раньше конец проверялся по габариту
        // озера, а в углах габарита воды нет — река заканчивалась «в воздухе»
        for (int attempt = 0; attempt < 30; ++attempt)
        {
            var start = RandomBorderPoint();
            var distance = (lake.FlowTarget - start).Length;

            if (distance < 0.35)
                continue;

            var parts = BuildRiverChain(start, lake, RND.Double(0.03, 0.075), RND.Double(0.8, 1.8), RND.Double(0.014, 0.024));

            if (!ReachesWater(lake, parts[^1]))
                continue;

            var item = new LandscapeItem(ObstacleKind.River, [.. parts], lake.FlowTarget);
            _taken.Add(item.Bounds);
            return item;
        }

        // не нашлось извилистого варианта — протока по прямой от ближайшего края
        var fallbackStart = ClosestBorderPoint(lake.FlowTarget);
        var fallback = BuildRiverChain(fallbackStart, lake, 0.02, 1.0, 0.018);
        var fallbackItem = new LandscapeItem(ObstacleKind.River, [.. fallback], lake.FlowTarget);
        _taken.Add(fallbackItem.Bounds);
        return fallbackItem;
    }

    /// <summary>Русло от точки на краю карты до воды: извивы плюс гарантированная достройка до озера.</summary>
    private static List<Rect> BuildRiverChain(Point start, LandscapeItem lake, double amplitude, double frequency, double width)
    {
        var target = lake.FlowTarget;
        var delta = target - start;
        var distance = delta.Length;
        var direction = delta.Normalize();
        var normal = new Point(-direction.Y, direction.X);

        var steps = Math.Clamp((int)Math.Ceiling(distance / (width * 0.7)), 8, 48);
        var stepLength = distance / steps;

        var parts = new List<Rect>();

        for (int i = 0; i <= steps; ++i)
        {
            var t = (double)i / steps;

            // огибающая обнуляет извивы на концах: река стартует с края карты
            // и входит в озеро, а не извивается уже внутри него
            var lateral = Math.Sin(t * Math.PI * frequency) * amplitude * Math.Sin(Math.PI * t);
            var center = start + direction * (distance * t) + normal * lateral;
            var size = width * RND.Double(0.9, 1.15);

            parts.Add(ClampEdges(new Rect(center, new Size(size, size))));

            if (ReachesWater(lake, parts[^1]) && i > 2)
                break;
        }

        // извивы могли увести русло мимо воды — достраиваем короткий участок к центру озера
        for (int guard = 0; guard < 80 && !ReachesWater(lake, parts[^1]); ++guard)
        {
            var from = parts[^1].Pos;
            var toCenter = (target - from).Normalize();
            var next = from + toCenter * Math.Max(stepLength, width * 0.6);

            parts.Add(ClampEdges(new Rect(next, new Size(width, width))));
        }

        return parts;
    }

    /// <summary>Есть ли у русского сегмента общая площадь с водой озера.</summary>
    private static bool ReachesWater(LandscapeItem lake, Rect rect)
    {
        foreach (var part in lake.Parts)
        {
            if (part.Intersects(rect))
                return true;
        }

        return false;
    }

    /// <summary>Ближайшая к точке точка края карты.</summary>
    private static Point ClosestBorderPoint(Point point)
    {
        var candidates = new[]
        {
            new Point(0.001, point.Y),
            new Point(0.999, point.Y),
            new Point(point.X, 0.001),
            new Point(point.X, 0.999),
        };

        var best = candidates[0];
        var bestDistance = double.MaxValue;

        foreach (var candidate in candidates)
        {
            var distance = (point - candidate).Length;

            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            best = candidate;
        }

        return best;
    }

    private List<LandscapeItem> CreateForest(int treesCount)
    {
        var items = new List<LandscapeItem>();

        if (treesCount <= 0)
            return items;

        var clusters = Math.Clamp(treesCount / 11, 1, 14);
        var perCluster = treesCount / clusters;

        for (int cluster = 0; cluster < clusters; ++cluster)
        {
            // плотный «лес»: радиус кластера — всего несколько диаметров дерева
            var radius = RND.Double(0.032, 0.065);
            var center = RandomFreeCenter(radius);

            if (center.IsInvalid())
                continue;

            var count = perCluster + (cluster < treesCount % clusters ? 1 : 0);

            for (int i = 0; i < count; ++i)
            {
                var tree = TryCreateTree(center, radius);

                if (tree is not null)
                    items.Add(tree.Value);
            }
        }

        return items;
    }

    private LandscapeItem? TryCreateTree(Point center, double radius)
    {
        for (int attempt = 0; attempt < 24; ++attempt)
        {
            var angle = RND.Double(0, Math.PI * 2);
            var distance = radius * Math.Sqrt(RND.Double());
            var pos = center + new Point(Math.Cos(angle) * distance, Math.Sin(angle) * distance);

            var size = RND.Double(0.011, 0.019);
            var rect = new Rect(pos, new Size(size, size));

            if (!IsInsideMap(rect) || Overlaps(rect))
                continue;

            _taken.Add(rect);
            return new LandscapeItem(ObstacleKind.Forest, [rect], pos);
        }

        return null;
    }

    private List<LandscapeItem> CreateRocks(int count)
    {
        var items = new List<LandscapeItem>();

        for (int i = 0; i < count; ++i)
        {
            for (int attempt = 0; attempt < 40; ++attempt)
            {
                var size = RND.Double(0.014, 0.032);
                var pos = new Point(RND.Double(size, 1 - size), RND.Double(size, 1 - size));
                var rect = new Rect(pos, new Size(size, size));

                // камень — иногда две плиты со сдвигом, чтобы силуэт не был квадратным
                Rect[] parts = RND.Bool()
                    ? [rect]
                    : [rect, rect.Offset(new Point(size * RND.Double(-0.35, 0.35), size * RND.Double(-0.35, 0.35)))];

                var bounds = Rect.Union(parts);

                // проверяем и запоминаем именно габарит: карта сверяет габариты
                if (Overlaps(bounds) || !IsInsideMap(bounds))
                    continue;

                _taken.Add(bounds);
                items.Add(new LandscapeItem(ObstacleKind.Rock, parts, pos));
                break;
            }
        }

        return items;
    }

    /// <summary>Точка на краю карты — откуда река вытекает.</summary>
    private static Point RandomBorderPoint()
    {
        var offset = RND.Double(0.15, 0.85);

        return RND.Int(4) switch
        {
            0 => new Point(0.001, offset),
            1 => new Point(0.999, offset),
            2 => new Point(offset, 0.001),
            _ => new Point(offset, 0.999),
        };
    }

    private Point RandomFreeCenter(double radius)
    {
        for (int attempt = 0; attempt < 30; ++attempt)
        {
            if (radius * 2 + MAP_MARGIN * 2 >= 1)
                return Point.INVALID;

            var pos = new Point(
                RND.Double(MAP_MARGIN + radius, 1 - MAP_MARGIN - radius),
                RND.Double(MAP_MARGIN + radius, 1 - MAP_MARGIN - radius));

            var area = new Rect(pos, new Size(radius * 2, radius * 2));

            if (!Overlaps(area))
                return pos;
        }

        return Point.INVALID;
    }

    private bool Overlaps(Rect rect)
    {
        foreach (var taken in _taken)
        {
            if (taken.Intersects(rect))
                return true;
        }

        return false;
    }

    /// <summary>Прижать плиту к карте: русло реки начинается ровно на краю.</summary>
    private static Rect ClampEdges(Rect rect)
    {
        return new Rect(
            Math.Max(0, rect.Left),
            Math.Max(0, rect.Top),
            Math.Min(1, rect.Right),
            Math.Min(1, rect.Bottom));
    }

    private static bool IsInsideMap(Rect rect, bool allowEdge = false)
    {
        var margin = allowEdge ? -1e-6 : MAP_MARGIN;

        return rect.Left >= margin
            && rect.Top >= margin
            && rect.Right <= 1 - margin
            && rect.Bottom <= 1 - margin;
    }

    /// <summary>Сдвиг краёв на случайную величину: прямая плита выглядит неестественно.</summary>
    private static Rect Jitter(Rect rect, double jx, double jy)
    {
        var left = rect.Left + RND.Double(-jx, jx);
        var right = rect.Right + RND.Double(-jx, jx);
        var top = rect.Top + RND.Double(-jy, jy);
        var bottom = rect.Bottom + RND.Double(-jy, jy);

        return new Rect(left, top, right, bottom);
    }
}
