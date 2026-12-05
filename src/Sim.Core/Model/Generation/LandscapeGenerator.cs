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
/// Все размеры заданы **в клетках** и переводятся в координаты карты через
/// <see cref="WorldSettings.Cells"/>: на карте 500×500 дерево в 15 клеток — это 3% её
/// ширины, на 15000×15000 — 0.1%. Число препятствий приходит уже пересчитанным по площади
/// (<see cref="WorldSettings.ObstaclesBudget"/>), поэтому плотность леса и камней на любой
/// карте одна и та же — как на эталонной 1000×1000.
///
/// Генератор сам следит, чтобы фигуры не налезали друг на друга и не вылезали за карту.
/// Проверка наложения идёт через свою сетку <see cref="RectGrid"/>: на 15000×15000
/// препятствий десятки тысяч, и перебор всех уже поставленных был бы квадратичным.
/// </summary>
internal sealed class LandscapeGenerator(WorldSettings settings)
{
    /// <summary>Сколько бюджета препятствий уходит в лес, остальное — камни.</summary>
    private const double FOREST_SHARE = 0.68;

    // --- размеры в клетках эталонного мира 1000×1000 -------------------------

    private const double MAP_MARGIN_CELLS = 20;
    private const double BORDER_INSET_CELLS = 1;

    private const double LAKE_RADIUS_MIN_CELLS = 90;
    private const double LAKE_RADIUS_MAX_CELLS = 150;
    private const double LAKE_FALLBACK_RADIUS_CELLS = 90;

    private const double RIVER_MIN_DISTANCE_CELLS = 350;
    private const double RIVER_AMPLITUDE_MIN_CELLS = 30;
    private const double RIVER_AMPLITUDE_MAX_CELLS = 75;
    private const double RIVER_WIDTH_MIN_CELLS = 14;
    private const double RIVER_WIDTH_MAX_CELLS = 24;
    private const double RIVER_FALLBACK_AMPLITUDE_CELLS = 20;
    private const double RIVER_FALLBACK_WIDTH_CELLS = 18;

    private const double TREE_SIZE_MIN_CELLS = 11;
    private const double TREE_SIZE_MAX_CELLS = 19;
    private const double FOREST_CLUSTER_RADIUS_MIN_CELLS = 32;
    private const double FOREST_CLUSTER_RADIUS_MAX_CELLS = 65;

    /// <summary>Сколько деревьев в одном кластере (среднее).</summary>
    private const int TREES_PER_CLUSTER = 11;

    private const double ROCK_SIZE_MIN_CELLS = 14;
    private const double ROCK_SIZE_MAX_CELLS = 32;

    private readonly RectGrid _taken = new();

    /// <summary>Клетки → координаты карты.</summary>
    private double C(double cells) => settings.Cells(cells);

    /// <summary>
    /// Случайный размер в клетках → координаты карты.
    ///
    /// Считается через долю эталонной карты: для 1000×1000 числа выходят те же,
    /// что и в прежней версии генератора (бит в бит), поэтому старые сиды дают
    /// ровно тот же мир. Иначе другой порядок округления сдвигал бы всю геометрию
    /// и сейвы из «сидов для тестов» перестали бы быть воспроизводимыми.
    /// </summary>
    private double RandCells(double minCells, double maxCells)
        => RND.Double(minCells / WorldSettings.NOMINAL_SIZE, maxCells / WorldSettings.NOMINAL_SIZE) / settings.Scale;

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
            var rx = RandCells(LAKE_RADIUS_MIN_CELLS, LAKE_RADIUS_MAX_CELLS);
            var ry = rx * RND.Double(0.72, 1.0);
            var margin = C(MAP_MARGIN_CELLS);

            if (margin * 2 + rx * 2 >= 1 || margin * 2 + ry * 2 >= 1)
                break;   // карта настолько мала, что озеро такого размера не влезает

            var cx = RND.Double(margin + rx, 1 - margin - rx);
            var cy = RND.Double(margin + ry, 1 - margin - ry);

            var parts = BuildLakeParts(cx, cy, rx, ry);
            var bounds = Rect.Union(parts);

            if (!IsInsideMap(bounds) || _taken.Overlaps(bounds))
                continue;

            _taken.Add(bounds);
            return new LandscapeItem(ObstacleKind.Lake, parts, new Point(cx, cy));
        }

        // карта занята настолько, что озера не нашлось — отдаём маленькое в центр
        var fallbackRadius = Math.Min(C(LAKE_FALLBACK_RADIUS_CELLS), 0.3);
        var fallback = BuildLakeParts(0.5, 0.5, fallbackRadius, fallbackRadius * 0.9);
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

            if (distance < C(RIVER_MIN_DISTANCE_CELLS))
                continue;

            var parts = BuildRiverChain(
                start, lake,
                RandCells(RIVER_AMPLITUDE_MIN_CELLS, RIVER_AMPLITUDE_MAX_CELLS),
                RND.Double(0.8, 1.8),
                RandCells(RIVER_WIDTH_MIN_CELLS, RIVER_WIDTH_MAX_CELLS));

            if (!ReachesWater(lake, parts[^1]))
                continue;

            var item = new LandscapeItem(ObstacleKind.River, [.. parts], lake.FlowTarget);

            // в сетку занятости кладём именно сегменты русла, а не общий габарит: на большой
            // карте габарит реки — это полкарты, и деревья/камни просто не находили бы места
            foreach (var part in item.Parts)
                _taken.Add(part);

            return item;
        }

        // не нашлось извилистого варианта — протока по прямой от ближайшего края
        var fallbackStart = ClosestBorderPoint(lake.FlowTarget);
        var fallback = BuildRiverChain(fallbackStart, lake, C(RIVER_FALLBACK_AMPLITUDE_CELLS), 1.0, C(RIVER_FALLBACK_WIDTH_CELLS));
        var fallbackItem = new LandscapeItem(ObstacleKind.River, [.. fallback], lake.FlowTarget);

        foreach (var part in fallbackItem.Parts)
            _taken.Add(part);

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

        // сегменты идут вплотную: шаг — около ширины русла. Верхняя граница щедрая, потому что
        // русло теперь измеряется в клетках: на карте 15000×15000 это сотни сегментов,
        // и на старом пределе 48 река превращалась бы в пунктир
        var steps = Math.Clamp((int)Math.Ceiling(distance / (width * 0.7)), 8, 2048);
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
        // (шагов много: на большой карте от края до озера далеко)
        var guardSteps = Math.Clamp((int)Math.Ceiling(distance / Math.Max(stepLength, width * 0.6)) + 10, 80, 4096);

        for (int guard = 0; guard < guardSteps && !ReachesWater(lake, parts[^1]); ++guard)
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
    private Point ClosestBorderPoint(Point point)
    {
        var inset = C(BORDER_INSET_CELLS);
        var far = 1 - inset;

        var candidates = new[]
        {
            new Point(inset, point.Y),
            new Point(far, point.Y),
            new Point(point.X, inset),
            new Point(point.X, far),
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

        // число кластеров растёт вместе с числом деревьев: плотность леса на любой карте одна.
        // Потолка больше нет (раньше было 1…14 кластеров): на большой карте из-за него
        // тысячи деревьев пытались влезть в 14 пятен и почти все не находили места
        var clusters = Math.Max(1, treesCount / TREES_PER_CLUSTER);
        var perCluster = treesCount / clusters;

        for (int cluster = 0; cluster < clusters; ++cluster)
        {
            // плотный «лес»: радиус кластера — всего несколько диаметров дерева
            var radius = RandCells(FOREST_CLUSTER_RADIUS_MIN_CELLS, FOREST_CLUSTER_RADIUS_MAX_CELLS);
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

            var size = RandCells(TREE_SIZE_MIN_CELLS, TREE_SIZE_MAX_CELLS);
            var rect = new Rect(pos, new Size(size, size));

            if (!IsInsideMap(rect) || _taken.Overlaps(rect))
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
                var size = RandCells(ROCK_SIZE_MIN_CELLS, ROCK_SIZE_MAX_CELLS);
                var pos = new Point(RND.Double(size, 1 - size), RND.Double(size, 1 - size));
                var rect = new Rect(pos, new Size(size, size));

                // камень — иногда две плиты со сдвигом, чтобы силуэт не был квадратным
                Rect[] parts = RND.Bool()
                    ? [rect]
                    : [rect, rect.Offset(new Point(size * RND.Double(-0.35, 0.35), size * RND.Double(-0.35, 0.35)))];

                var bounds = Rect.Union(parts);

                // проверяем и запоминаем именно габарит: карта сверяет габариты
                if (_taken.Overlaps(bounds) || !IsInsideMap(bounds))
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
        var margin = C(MAP_MARGIN_CELLS);

        for (int attempt = 0; attempt < 30; ++attempt)
        {
            if (radius * 2 + margin * 2 >= 1)
                return Point.INVALID;

            var pos = new Point(
                RND.Double(margin + radius, 1 - margin - radius),
                RND.Double(margin + radius, 1 - margin - radius));

            var area = new Rect(pos, new Size(radius * 2, radius * 2));

            if (!_taken.Overlaps(area))
                return pos;
        }

        return Point.INVALID;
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

    private bool IsInsideMap(Rect rect, bool allowEdge = false)
    {
        var margin = allowEdge ? -1e-6 : C(MAP_MARGIN_CELLS);

        // на большой карте отступ в 20 клеток — это доли процента, и требование «не у края»
        // перестаёт что-либо значить; на маленькой он остаётся прежним
        margin = Math.Min(margin, 0.02);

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

    /// <summary>
    /// Сетка занятых прямоугольников: наложение проверяется только по тем ячейкам,
    /// которые накрывает фигура. Без этого на карте 15000×15000 (десятки тысяч деревьев)
    /// генерация была бы квадратичной и длилась бы минуты.
    /// </summary>
    private sealed class RectGrid
    {
        private const int RESOLUTION = 128;

        private readonly List<Rect>[] _cells = new List<Rect>[RESOLUTION * RESOLUTION];

        public void Add(Rect rect)
        {
            Bounds(rect, out var x0, out var y0, out var x1, out var y1);

            for (int y = y0; y <= y1; ++y)
            {
                for (int x = x0; x <= x1; ++x)
                {
                    var index = y * RESOLUTION + x;
                    (_cells[index] ??= []).Add(rect);
                }
            }
        }

        public bool Overlaps(Rect rect)
        {
            Bounds(rect, out var x0, out var y0, out var x1, out var y1);

            for (int y = y0; y <= y1; ++y)
            {
                for (int x = x0; x <= x1; ++x)
                {
                    var cell = _cells[y * RESOLUTION + x];

                    if (cell is null)
                        continue;

                    foreach (var taken in cell)
                    {
                        if (taken.Intersects(rect))
                            return true;
                    }
                }
            }

            return false;
        }

        private static void Bounds(Rect rect, out int x0, out int y0, out int x1, out int y1)
        {
            x0 = Math.Clamp((int)Math.Floor(rect.Left * RESOLUTION), 0, RESOLUTION - 1);
            y0 = Math.Clamp((int)Math.Floor(rect.Top * RESOLUTION), 0, RESOLUTION - 1);
            x1 = Math.Clamp((int)Math.Floor(rect.Right * RESOLUTION), 0, RESOLUTION - 1);
            y1 = Math.Clamp((int)Math.Floor(rect.Bottom * RESOLUTION), 0, RESOLUTION - 1);
        }
    }
}
