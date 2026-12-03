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
/// * река — извилистая цепочка сегментов от края карты до озера, с переменной шириной;
/// * лес — кластеры деревьев с кроной 6–10 м;
/// * камни — валуны 0.5–1.5 м, разбросаны по карте.
///
/// Все размеры заданы **в клетках** и переводятся в координаты карты через
/// <see cref="WorldSettings.Cells"/>: на карте 2000×2000 (200 м) дерево в 80 клеток —
/// это 4% её ширины (8 м), на 15000×15000 (1.5 км) — 0.5%. Метры → клетки считает
/// <see cref="WorldSettings.Meters"/> (1 клетка = 10 см), поэтому размеры объектов
/// согласованы между собой, а не выдуманы по отдельности. Число препятствий приходит уже
/// пересчитанным по площади (<see cref="WorldSettings.ObstaclesBudget"/>), поэтому плотность
/// леса и камней на любой карте одна и та же — как на эталонной 1000×1000 (гектар).
///
/// Генератор сам следит, чтобы фигуры не налезали друг на друга и не вылезали за карту.
/// Проверка наложения идёт через свою сетку <see cref="RectGrid"/>: на 15000×15000
/// препятствий десятки тысяч, и перебор всех уже поставленных был бы квадратичным.
/// </summary>
internal sealed class LandscapeGenerator(WorldSettings settings)
{
    /// <summary>Сколько бюджета препятствий уходит в лес, остальное — камни.</summary>
    private const double FOREST_SHARE = 0.68;

    // --- размеры в клетках (1 клетка = 0.1 м) ----------------------------------
    // Числа заданы в метрах через WorldSettings.Meters — так их можно проверить линейкой.
    // Эталон — человек: 5 клеток = ~0.5 м в плане.

    /// <summary>Отступ от края карты: 10 м — озеро не липнет к границе.</summary>
    private static readonly double MAP_MARGIN_CELLS = WorldSettings.Meters(10);

    /// <summary>Где начинается русло: 1 м от края — на краю карты, но без обрезки плиты.</summary>
    private static readonly double BORDER_INSET_CELLS = WorldSettings.Meters(1);

    /// <summary>Озеро: радиус 30–55 м, то есть водомоина 60–110 м в поперечнике.</summary>
    private static readonly double LAKE_RADIUS_MIN_CELLS = WorldSettings.Meters(30);
    private static readonly double LAKE_RADIUS_MAX_CELLS = WorldSettings.Meters(55);
    private static readonly double LAKE_FALLBACK_RADIUS_CELLS = WorldSettings.Meters(30);

    /// <summary>От края карты до озера река должна пройти хотя бы 40 м — иначе излучинам негде быть.</summary>
    private static readonly double RIVER_MIN_DISTANCE_CELLS = WorldSettings.Meters(40);

    /// <summary>Ширина русла: 12–22 м. Река шире кроны самого большого дерева (10 м).</summary>
    private static readonly double RIVER_WIDTH_MIN_CELLS = WorldSettings.Meters(12);
    private static readonly double RIVER_WIDTH_MAX_CELLS = WorldSettings.Meters(22);

    /// <summary>Ширина протоки в вырожденном случае (озеро в центре занятой карты): 14 м.</summary>
    private static readonly double RIVER_FALLBACK_WIDTH_CELLS = WorldSettings.Meters(14);

    // --- форма русла: всё в ширинах русла, а не в клетках карты ---------------
    // Это и есть лечение «прямой палки»: длина волны и амплитуда привязаны к самой
    // реке, поэтому на любой карте у русла столько изгибов, сколько у настоящей реки
    // такого размера — а не одна дуга на всю карту.

    /// <summary>Длина волны излучины в ширинах русла: у равнинных рек 10–14 ширин.</summary>
    private const double RIVER_BEND_WAVELENGTH_MIN = 10;
    private const double RIVER_BEND_WAVELENGTH_MAX = 14;

    /// <summary>
    /// Сколько излучин минимум уложить на маршрут. Волна считается целым числом периодов,
    /// а не куском синуса: иначе на коротком маршруте (карта 200 м) от волны остаётся
    /// одна дуга — та же «прямая палка», от которой уходим.
    /// </summary>
    private const double RIVER_MIN_BENDS = 1;

    /// <summary>Размах излучины в ширинах русла (от прямой до прямой).</summary>
    private const double RIVER_BEND_AMPLITUDE_MIN = 2.0;
    private const double RIVER_BEND_AMPLITUDE_MAX = 3.0;

    /// <summary>Мелкая рябь поверх излучин: своя волна в 3–5 ширин — берег перестаёт быть гладким.</summary>
    private const double RIVER_RIPPLE_WAVELENGTH_MIN = 3;
    private const double RIVER_RIPPLE_WAVELENGTH_MAX = 5;
    private const double RIVER_RIPPLE_AMPLITUDE_MIN = 0.25;
    private const double RIVER_RIPPLE_AMPLITUDE_MAX = 0.55;

    /// <summary>Насколько ширина гуляет вдоль русла (плёсы и перекаты): ±35 %.</summary>
    private const double RIVER_WIDTH_SWING = 0.35;

    /// <summary>Длина волны «плёс — перекат» в ширинах русла.</summary>
    private const double RIVER_POOL_WAVELENGTH_MIN = 6;
    private const double RIVER_POOL_WAVELENGTH_MAX = 12;

    /// <summary>Насколько река расширяется к устью: +15 %.</summary>
    private const double RIVER_MOUTH_WIDENING = 0.15;

    /// <summary>Излучина не уводит русло от прямой дальше этой доли карты.</summary>
    private const double RIVER_MAX_LATERAL = 0.15;

    /// <summary>Дерево: крона 6–10 м (у взрослого дуба 8–12 м).</summary>
    private static readonly double TREE_SIZE_MIN_CELLS = WorldSettings.Meters(6);
    private static readonly double TREE_SIZE_MAX_CELLS = WorldSettings.Meters(10);

    /// <summary>
    /// Пятно леса: радиус 14–22 м. Десяток деревьев с кроной 6–10 м физически не
    /// помещается в круг радиусом меньше 15 м (они не налезают друг на друга), а пятно
    /// шире 25 м — это уже не роща, а половина карты 200×200.
    /// </summary>
    private static readonly double FOREST_CLUSTER_RADIUS_MIN_CELLS = WorldSettings.Meters(14);
    private static readonly double FOREST_CLUSTER_RADIUS_MAX_CELLS = WorldSettings.Meters(22);

    /// <summary>Сколько деревьев в одном кластере (среднее).</summary>
    private const int TREES_PER_CLUSTER = 11;

    /// <summary>Камень: 0.5–1.5 м — валун, через который не пройдёшь, но и не скала.</summary>
    private static readonly double ROCK_SIZE_MIN_CELLS = WorldSettings.Meters(0.5);
    private static readonly double ROCK_SIZE_MAX_CELLS = WorldSettings.Meters(1.5);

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
                RandCells(RIVER_WIDTH_MIN_CELLS, RIVER_WIDTH_MAX_CELLS),
                1.0);

            if (!ReachesWater(lake, parts[^1]))
                continue;

            var item = new LandscapeItem(ObstacleKind.River, [.. parts], lake.FlowTarget);

            // в сетку занятости кладём именно сегменты русла, а не общий габарит: на большой
            // карте габарит реки — это полкарты, и деревья/камни просто не находили бы места
            foreach (var part in item.Parts)
                _taken.Add(part);

            return item;
        }

        // не нашлось извилистого варианта — протока почти по прямой от ближайшего края
        var fallbackStart = ClosestBorderPoint(lake.FlowTarget);
        var fallback = BuildRiverChain(fallbackStart, lake, C(RIVER_FALLBACK_WIDTH_CELLS), 0.3);
        var fallbackItem = new LandscapeItem(ObstacleKind.River, [.. fallback], lake.FlowTarget);

        foreach (var part in fallbackItem.Parts)
            _taken.Add(part);

        return fallbackItem;
    }

    /// <summary>
    /// Русло от точки на краю карты до воды: излучины в масштабе самой реки, поверх них
    /// мелкая рябь, ширина гуляет вдоль русла (плёсы и перекаты), плюс гарантированная
    /// достройка до озера.
    /// </summary>
    /// <param name="width">Ширина русла в координатах карты.</param>
    /// <param name="meanderScale">1 — обычные излучины, меньше — почти прямая протока.</param>
    private static List<Rect> BuildRiverChain(Point start, LandscapeItem lake, double width, double meanderScale)
    {
        var target = lake.FlowTarget;
        var delta = target - start;
        var distance = delta.Length;
        var direction = delta.Normalize();
        var normal = new Point(-direction.Y, direction.X);

        // Сегменты идут вплотную: шаг вчетверо меньше ширины, иначе цепочка квадратов
        // читается как лесенка из бусин (особенно на маленькой карте, где шаг был 9–10 м).
        // Нижняя граница — не «сколько влезет», а «чтобы край был плавным»
        var steps = Math.Clamp((int)Math.Ceiling(distance / (width * 0.25)), 32, 6000);
        var stepLength = distance / steps;

        // Вся форма — в ширинах русла, а не в долях карты. Иначе волна задана в долях
        // карты и на большой карте сжимается в нитку: именно так русло и превращалось
        // в прямую палку на 10000 и больше (амплитуда 30–75 клеток при длине в 13 000).
        var bendLength = width * RND.Double(RIVER_BEND_WAVELENGTH_MIN, RIVER_BEND_WAVELENGTH_MAX);
        var rippleLength = width * RND.Double(RIVER_RIPPLE_WAVELENGTH_MIN, RIVER_RIPPLE_WAVELENGTH_MAX);
        var poolLength = width * RND.Double(RIVER_POOL_WAVELENGTH_MIN, RIVER_POOL_WAVELENGTH_MAX);

        // Излучины считаем целыми периодами на маршрут: волна в десять ширин на коротком
        // русле даёт кусок синуса (одну дугу), а нам нужен честный изгиб — туда и обратно.
        var bendPeriods = Math.Max(RIVER_MIN_BENDS, (int)Math.Round(distance / bendLength));
        var ripplePeriods = Math.Max(3, (int)Math.Round(distance / rippleLength));
        var poolPeriods = Math.Max(2, (int)Math.Round(distance / poolLength));

        var bendAmp = width * RND.Double(RIVER_BEND_AMPLITUDE_MIN, RIVER_BEND_AMPLITUDE_MAX) * meanderScale;
        var rippleAmp = width * RND.Double(RIVER_RIPPLE_AMPLITUDE_MIN, RIVER_RIPPLE_AMPLITUDE_MAX) * meanderScale;

        var bendPhase = RND.Double(0, Math.PI * 2);
        var ripplePhase = RND.Double(0, Math.PI * 2);
        var poolPhase = RND.Double(0, Math.PI * 2);

        // изгиб не должен выносить русло за край карты: тогда его срежет ClampEdges
        // и на карте появится прямой участок вдоль границы
        var lateralTotal = bendAmp + rippleAmp;

        if (lateralTotal > RIVER_MAX_LATERAL)
        {
            var shrink = RIVER_MAX_LATERAL / lateralTotal;
            bendAmp *= shrink;
            rippleAmp *= shrink;
        }

        var parts = new List<Rect>();

        for (int i = 0; i <= steps; ++i)
        {
            var t = (double)i / steps;
            var s = distance * t;

            // огибающая обнуляет извивы на концах: река стартует с края карты
            // и входит в озеро, а не извивается уже внутри него
            var envelope = Math.Sin(Math.PI * t);
            var lateral = (bendAmp * Math.Sin(2 * Math.PI * bendPeriods * t + bendPhase)
                + rippleAmp * Math.Sin(2 * Math.PI * ripplePeriods * t + ripplePhase)) * envelope;

            var center = start + direction * s + normal * lateral;

            // плёсы и перекаты: русло местами шире, местами уже; к устью — плавно шире
            var widthNow = width
                * (1 + RIVER_WIDTH_SWING * Math.Sin(2 * Math.PI * poolPeriods * t + poolPhase))
                * (1 + RIVER_MOUTH_WIDENING * t);

            parts.Add(ClampEdges(new Rect(center, new Size(widthNow, widthNow))));

            if (ReachesWater(lake, parts[^1]) && i > 2)
                break;
        }

        // изгибы могли увести русло мимо воды — достраиваем участок к центру озера
        // (шагов много: на большой карте от края до озера далеко)
        var guardStep = Math.Max(stepLength, width * 0.6);
        var guardSteps = Math.Clamp((int)Math.Ceiling((parts[^1].Pos - target).Length / guardStep) + 10, 12, 4096);

        for (int guard = 0; guard < guardSteps && !ReachesWater(lake, parts[^1]); ++guard)
        {
            var from = parts[^1].Pos;
            var toCenter = (target - from).Normalize();
            var next = from + toCenter * guardStep;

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
