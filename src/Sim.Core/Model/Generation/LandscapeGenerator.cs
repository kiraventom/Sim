using System;
using System.Collections.Generic;
using Sim.Geometry;
using Sim.Model.Objects.Obstacles;
using Sim.Utils;

namespace Sim.Model.Generation;

/// <summary>
/// Готовый элемент ландшафта: что за препятствие, из каких прямоугольников оно состоит
/// и (для реки) куда течёт вода.
///
/// У дерева один элемент — сама крона (<see cref="ObstacleKind.Forest"/>), а ствол едет
/// рядом с ней в <see cref="Trunk"/>: на карте это два разных объекта (крона проходима,
/// ствол нет), но растут они вместе и место занимают одно.
/// </summary>
internal readonly struct LandscapeItem(ObstacleKind kind, Rect[] parts, Point flowTarget)
{
    public ObstacleKind Kind { get; } = kind;
    public Rect[] Parts { get; } = parts;
    public Point FlowTarget { get; } = flowTarget;
    public Rect Bounds { get; } = Rect.Union(parts);

    /// <summary>Ствол дерева (в центре кроны). У всего, кроме дерева, — нулевой прямоугольник.</summary>
    public Rect Trunk { get; init; }
}

/// <summary>
/// Расстановка препятствий паттернами, а не «случайный квадрат в случайном месте»:
///
/// * озеро — одно на карту, крупное, собрано из клипающихся плит (форма не прямоугольная);
/// * река — извилистая цепочка сегментов от края карты до озера, с переменной шириной;
/// * лес — кластеры деревьев с кроной 4–12 м и стволом 0.8–1.2 м (крона проходима, ствол — нет);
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

    /// <summary>
    /// Озеро: радиус 100–190 м, то есть водное зерно 200–380 м в поперечнике — втрое-вчетверо
    /// крупнее прежнего (было 30–55 м, и это читалось как пруд).
    /// </summary>
    private static readonly double LAKE_RADIUS_MIN_CELLS = WorldSettings.Meters(100);
    private static readonly double LAKE_RADIUS_MAX_CELLS = WorldSettings.Meters(190);

    /// <summary>Запасной размер, когда свободного места под большое озеро не нашлось: 60 м радиуса.</summary>
    private static readonly double LAKE_FALLBACK_RADIUS_CELLS = WorldSettings.Meters(60);

    /// <summary>
    /// Больше этой доли карты озеро не занимает. Озеро крупное (радиус 100–190 м) и на карте
    /// 200 м оно больше мира, поэтому его уводит за край, а не ставит в центр: на карте
    /// остаётся берег, и суша — жителям, домам и рощам. Четверть — это уже заметное
    /// море, и больше воды на карте быть не должно ни на каком размере.
    /// </summary>
    private const double LAKE_MAX_MAP_SHARE = 0.25;

    /// <summary>
    /// Какую долю карты занимает озеро, уведённое за край: 15–21 %. Потолок
    /// <see cref="LAKE_MAX_MAP_SHARE"/> оставлен запасом — заливы и округление сетки
    /// подсчёта добавляют к доле воды сверх подбираемой глубины.
    /// </summary>
    private const double LAKE_TARGET_SHARE_MIN = 0.15;
    private const double LAKE_TARGET_SHARE_MAX = 0.21;

    /// <summary>
    /// Сколько шагов деления пополам уходит на подбор глубины, с которой озеро уходит
    /// за край. Доля воды считается по сетке 128×128, точнее глубину подбирать незачем.
    /// </summary>
    private const int LAKE_DEPTH_STEPS = 12;

    /// <summary>
    /// Какая доля самого озера должна попасть на карту: меньше — это не озеро, а мокрый
    /// угол у края, брать такой вариант незачем.
    /// </summary>
    private const double LAKE_MIN_VISIBLE_SHARE = 0.30;

    /// <summary>
    /// И сколько это минимум в долях карты: на карте 100 м озеро целиком в неё не влезает,
    /// и «30% озера» — это больше самой карты. 10% — нижняя граница «это ещё озеро».
    /// </summary>
    private const double LAKE_MIN_MAP_SHARE = 0.10;

    /// <summary>Сколько раз пробуем поставить озеро, прежде чем взять запасное поменьше.</summary>
    private const int LAKE_ATTEMPTS = 60;

    /// <summary>
    /// Первые попытки — центр внутри карты (на большой карте озеро влезает целиком).
    /// Дальше центр уводим за край: на маленькой карте так получается берег, а не вода
    /// посреди поля размером в полкарты.
    /// </summary>
    private const int LAKE_ATTEMPTS_INSIDE = 20;

    /// <summary>Разрешение сетки для подсчёта «сколько воды попало на карту».</summary>
    private const int SHARE_RESOLUTION = 128;

    /// <summary>
    /// Какая доля прямоугольника rx×ry (эллипса) реально залита водой: плиты клипаются
    /// и дают не эллипс, а фигуру вроде восьмёрки. Нужно, чтобы сравнивать «сколько воды
    /// попало на карту» с площадью самого озера.
    /// </summary>
    private const double LAKE_SHAPE_FILL = 0.80;

    /// <summary>От края карты до озера река должна пройти хотя бы 40 м — иначе излучинам негде быть.</summary>
    private static readonly double RIVER_MIN_DISTANCE_CELLS = WorldSettings.Meters(40);

    /// <summary>Ширина русла: 12–22 м. Река шире кроны самого большого дерева (10 м).</summary>
    private static readonly double RIVER_WIDTH_MIN_CELLS = WorldSettings.Meters(12);
    private static readonly double RIVER_WIDTH_MAX_CELLS = WorldSettings.Meters(22);

    /// <summary>Ширина протоки в вырожденном случае (озеро в центре занятой карты): 14 м.</summary>
    private static readonly double RIVER_FALLBACK_WIDTH_CELLS = WorldSettings.Meters(14);

    /// <summary>
    /// Сколько сегментов минимум должно быть у русла. Меньше — это не река, а лужа у берега:
    /// так бывало, когда река начиналась прямо в воде срезанного краем озера.
    /// </summary>
    private const int RIVER_MIN_PARTS = 12;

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

    /// <summary>
    /// Дерево: крона 4–12 м. Разброс шире прежних 6–10 м не для красоты: при одинаковых
    /// квадратах роща читалась как грядка (деревья встают вплотную, и стыки идут рядами).
    /// </summary>
    private static readonly double TREE_SIZE_MIN_CELLS = WorldSettings.Meters(4);
    private static readonly double TREE_SIZE_MAX_CELLS = WorldSettings.Meters(12);

    /// <summary>
    /// Ствол: 0.8–1.2 м в поперечнике — чуть шире жителя и заметен на карте (на 200 м это
    /// 3–4 точки экрана), но полностью непроходим. Крона вокруг него проходима насквозь.
    /// </summary>
    private static readonly double TREE_TRUNK_MIN_CELLS = WorldSettings.Meters(0.8);
    private static readonly double TREE_TRUNK_MAX_CELLS = WorldSettings.Meters(1.2);

    /// <summary>
    /// Во сколько раз ствол уже своей кроны. 4–12 м крона → ствол 0.8–1.2 м с учётом
    /// ограничителей <see cref="TREE_TRUNK_MIN_CELLS"/> и <see cref="TREE_TRUNK_MAX_CELLS"/>.
    /// </summary>
    private const double TRUNK_SHARE_OF_CROWN = 0.12;

    /// <summary>
    /// Пятно леса: радиус 45–90 м (прежде было 14–22 м) — роща занимает заметную часть
    /// карты, а не пятачок с десятком деревьев. Форма не круглая: пятно собирается из
    /// нескольких перекрывающихся кругов-лепестков (см. <see cref="BuildClusterLobes"/>).
    /// </summary>
    private static readonly double FOREST_CLUSTER_RADIUS_MIN_CELLS = WorldSettings.Meters(45);
    private static readonly double FOREST_CLUSTER_RADIUS_MAX_CELLS = WorldSettings.Meters(90);

    /// <summary>
    /// Больше этой доли карты радиус рощи не бывает: на карте 200 м пятно радиусом 90 м —
    /// это весь мир. На больших картах ограничитель не срабатывает, там рощи по 90–180 м.
    /// </summary>
    private const double FOREST_CLUSTER_MAX_MAP_SHARE = 0.22;

    /// <summary>Из скольких кругов собирается пятно: 3–5 — край получается неправильным.</summary>
    private const int CLUSTER_LOBES_MIN = 3;
    private const int CLUSTER_LOBES_MAX = 5;

    /// <summary>
    /// Сколько деревьев в одном пятне (среднее). Раньше было 11 — «кучка»; теперь роща
    /// заполняется плотно, а число пятен выбирается по числу деревьев.
    /// </summary>
    private const int TREES_PER_CLUSTER = 40;

    /// <summary>Сколько раз пробуем поставить одно дерево в пятне, прежде чем его пропустить.</summary>
    private const int TREE_ATTEMPTS = 48;

    /// <summary>Сколько раз ищем место под пятно, прежде чем бросить эту попытку.</summary>
    private const int CLUSTER_PLACEMENT_ATTEMPTS = 40;

    /// <summary>Сколько точек проверяем, когда считаем «сколько вокруг свободно».</summary>
    private const int CLUSTER_SAMPLES = 40;

    /// <summary>
    /// Какая доля площади пятна должна быть свободна, чтобы туда сажать рощу. Половина —
    /// норма: пятно и так стоит у воды, лепестки частично заходят на неё.
    /// </summary>
    private const double CLUSTER_MIN_FREE_SHARE = 0.45;

    /// <summary>
    /// Сколько пятен подряд должно не найти места, чтобы признать: леса в этом мире больше нет.
    /// (Без этого на плотной карте мы бы перебирали сотни бесполезных центров.)
    /// </summary>
    private const int CLUSTER_FAILURES_MAX = 8;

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

    /// <summary>
    /// Озеро: одно на карту, крупное — радиус задан в метрах (100–190 м) и от карты не зависит.
    /// На большой карте оно влезает целиком; на маленькой оно больше мира, поэтому его центр
    /// уводится за край: на карте остаётся берег, и вода занимает не больше
    /// <see cref="LAKE_MAX_MAP_SHARE"/> её площади.
    /// </summary>
    private LandscapeItem CreateLake()
    {
        for (int attempt = 0; attempt < LAKE_ATTEMPTS; ++attempt)
        {
            var rx = RandCells(LAKE_RADIUS_MIN_CELLS, LAKE_RADIUS_MAX_CELLS);
            var ry = rx * RND.Double(0.72, 1.0);

            // Центр «на карте» тянем всегда, даже когда озеро туда не влезет: на большой
            // карте, где оно влезает целиком, порядок случайных чисел остаётся прежним,
            // и мир на том же сиде не меняется без причины (порядок RND — часть мира).
            var cx = RND.Double(0, 1);
            var cy = RND.Double(0, 1);

            // Форма строится один раз, в начале координат: дальше её только сдвигают.
            // Иначе подбор сдвига за край тратил бы случайные числа.
            var shape = BuildLakeParts(0, 0, rx, ry);
            var area = Math.PI * rx * ry * LAKE_SHAPE_FILL;

            // Озеро само по себе больше четверти карты — ставить его в центр незачем:
            // даже обрезанное краем оно займёт слишком много. Такое уводим за край.
            var lake = area <= LAKE_MAX_MAP_SHARE && attempt < LAKE_ATTEMPTS_INSIDE
                ? TryPlaceLake(shape, area, cx, cy)
                : PushLakeOffMap(shape, area);

            if (lake is null)
                continue;

            // в сетку занятости кладём плиты, а не габарит: габарит большого озера —
            // это полкарты, и суша внутри него осталась бы без деревьев и камней
            foreach (var part in lake.Value.Parts)
                _taken.Add(part);

            return lake.Value;
        }

        // ничего не нашлось (карта крошечная или уже занята) — маленькое озеро в центр
        var fallbackRadius = Math.Min(C(LAKE_FALLBACK_RADIUS_CELLS), 0.3);
        var fallback = ClipToMap(BuildLakeParts(0.5, 0.5, fallbackRadius, fallbackRadius * 0.9));

        foreach (var part in fallback)
            _taken.Add(part);

        return new LandscapeItem(ObstacleKind.Lake, fallback, LargestPartCenter(fallback));
    }

    /// <summary>
    /// Поставить озеро центром в точке (доли карты) и проверить, что получилось озеро,
    /// а не лужа у края и не море на полкарты.
    /// </summary>
    /// <param name="area">Площадь самого озера в долях карты — чтобы понять, мало ли воды осталось.</param>
    private LandscapeItem? TryPlaceLake(Rect[] shape, double area, double cx, double cy)
    {
        var parts = ClipToMap(ShapeAt(shape, new Point(cx, cy)));

        if (parts.Length < 4)
            return null;   // от озера осталась одна полоска у края — это не озеро

        // сколько воды реально легло на карту, и сколько её было всего:
        // первое не должно задавить сушу, второе — уйти за край больше чем на 2/3
        var share = MapShare(parts);

        // порог видимой части — не больше 10% карты: на маленькой карте озеро целиком
        // больше её (радиус 100–190 м при стороне 100 м), и без этого ограничителя
        // проверка требовала бы больше воды, чем есть места, — все попытки отваливались бы,
        // и мир получал озеро-заплатку в центре
        var visibleNeeded = Math.Min(area * LAKE_MIN_VISIBLE_SHARE, LAKE_MIN_MAP_SHARE);

        if (share > LAKE_MAX_MAP_SHARE || share < visibleNeeded)
            return null;

        // озеро не должно разрезать карту надвое: если вода срезает сразу обе
        // противоположные границы, обойти её негде, и левый берег с правым
        // (или верх с низом) становятся двумя разными мирами
        if (SpansMap(parts))
            return null;

        if (_taken.Overlaps(Rect.Union(parts)))
            return null;

        return new LandscapeItem(ObstacleKind.Lake, parts, LargestPartCenter(parts));
    }

    /// <summary>Плиты озера, сдвинутые центром в точку: форма строится в начале координат.</summary>
    private static Rect[] ShapeAt(Rect[] shape, Point center)
    {
        var shifted = new Rect[shape.Length];

        for (int i = 0; i < shape.Length; ++i)
            shifted[i] = shape[i].Offset(center);

        return shifted;
    }

    /// <summary>
    /// Увести озеро за край карты: вода заходит с одной стороны, как берег большого озера.
    /// Глубину подбираем под <see cref="LAKE_TARGET_SHARE_MIN"/>–<see cref="LAKE_TARGET_SHARE_MAX"/>,
    /// а не «на глаз»: при случайной глубине на маленькой карте доля воды гуляет от лужи
    /// до полумира, и озеро занимает треть карты, хотя должно — пятую часть.
    /// </summary>
    private LandscapeItem? PushLakeOffMap(Rect[] shape, double area)
    {
        var target = RND.Double(LAKE_TARGET_SHARE_MIN, LAKE_TARGET_SHARE_MAX);
        var side = RND.Int(4);
        var along = RND.Double(0, 1);   // где вдоль берега стоит озеро
        var bounds = Rect.Union(shape);
        var extent = Math.Max(bounds.Width, bounds.Height) + Math.Max(bounds.Right, bounds.Bottom);

        // Доля воды убывает с глубиной: при нуле карта режет озеро пополам, при
        // «заведомо за краем» воды нет вовсе. Деление пополам находит нужную глубину
        // (сетка подсчёта всё равно грубее шага).
        var inside = 0.0;
        var outside = extent;

        for (int step = 0; step < LAKE_DEPTH_STEPS; ++step)
        {
            var middle = (inside + outside) / 2;
            var share = MapShare(ClipToMap(ShapeAt(shape, OffMapCenter(side, along, middle))));

            if (share > target)
                inside = middle;
            else
                outside = middle;
        }

        var center = OffMapCenter(side, along, (inside + outside) / 2);

        return TryPlaceLake(shape, area, center.X, center.Y);
    }

    /// <summary>
    /// Центр за краем карты: вода заходит с одной стороны, как берег большого озера —
    /// так на маленькой карте озеро режется границей, а не заливает её целиком.
    /// </summary>
    /// <param name="side">0 — слева, 1 — справа, 2 — сверху, 3 — снизу.</param>
    /// <param name="along">Где вдоль берега стоит центр озера.</param>
    /// <param name="depth">Насколько центр вынесен за карту.</param>
    private static Point OffMapCenter(int side, double along, double depth)
    {
        return side switch
        {
            0 => new Point(-depth, along),
            1 => new Point(1 + depth, along),
            2 => new Point(along, -depth),
            _ => new Point(along, 1 + depth),
        };
    }

    /// <summary>Обрезать плиты по краю карты; плиты, оставшиеся за краем, выбросить.</summary>
    private static Rect[] ClipToMap(IEnumerable<Rect> parts)
    {
        var clipped = new List<Rect>();

        foreach (var part in parts)
        {
            var left = Math.Max(0, part.Left);
            var top = Math.Max(0, part.Top);
            var right = Math.Min(1, part.Right);
            var bottom = Math.Min(1, part.Bottom);

            if (right - left < 1e-6 || bottom - top < 1e-6)
                continue;

            clipped.Add(new Rect(left, top, right, bottom));
        }

        return [.. clipped];
    }

    /// <summary>Трогает ли фигура обе противоположные границы карты (то есть режет её надвое).</summary>
    private static bool SpansMap(IReadOnlyList<Rect> parts)
    {
        var left = false;
        var right = false;
        var top = false;
        var bottom = false;

        foreach (var part in parts)
        {
            left |= part.Left <= 1e-9;
            right |= part.Right >= 1 - 1e-9;
            top |= part.Top <= 1e-9;
            bottom |= part.Bottom >= 1 - 1e-9;
        }

        return (left && right) || (top && bottom);
    }

    /// <summary>Какую долю карты занимает UNION этих прямоугольников (без двойного счёта).</summary>
    private static double MapShare(IReadOnlyList<Rect> parts)
    {
        var mask = new bool[SHARE_RESOLUTION * SHARE_RESOLUTION];
        var marked = 0;

        foreach (var part in parts)
        {
            var x0 = Math.Clamp((int)Math.Floor(part.Left * SHARE_RESOLUTION), 0, SHARE_RESOLUTION - 1);
            var x1 = Math.Clamp((int)Math.Ceiling(part.Right * SHARE_RESOLUTION) - 1, 0, SHARE_RESOLUTION - 1);
            var y0 = Math.Clamp((int)Math.Floor(part.Top * SHARE_RESOLUTION), 0, SHARE_RESOLUTION - 1);
            var y1 = Math.Clamp((int)Math.Ceiling(part.Bottom * SHARE_RESOLUTION) - 1, 0, SHARE_RESOLUTION - 1);

            for (int y = y0; y <= y1; ++y)
            {
                var row = y * SHARE_RESOLUTION;

                for (int x = x0; x <= x1; ++x)
                {
                    if (mask[row + x])
                        continue;

                    mask[row + x] = true;
                    ++marked;
                }
            }
        }

        return marked / (double)mask.Length;
    }

    /// <summary>Центр самой крупной плиты: точка гарантированно в воде — к ней течёт река.</summary>
    private static Point LargestPartCenter(IReadOnlyList<Rect> parts)
    {
        var best = parts[0];
        var bestArea = 0.0;

        foreach (var part in parts)
        {
            var area = part.Width * part.Height;

            if (area <= bestArea)
                continue;

            bestArea = area;
            best = part;
        }

        return best.Center;
    }

    /// <summary>
    /// Пять клипающихся плит (середина, север, юг, запад, восток) плюс заливы случайного
    /// размера по кругу — форма выходит неправильной, без «креста» из пяти квадратов.
    /// </summary>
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

        // заливы и мысы: 3–5 плит по кругу, у каждой свой размах и своё смещение
        var bays = RND.Int(3, 6);

        for (int i = 0; i < bays; ++i)
        {
            var angle = RND.Double(0, Math.PI * 2);
            var distance = RND.Double(0.45, 0.85);
            var halfX = rx * RND.Double(0.18, 0.42);
            var halfY = ry * RND.Double(0.18, 0.42);
            var bx = cx + Math.Cos(angle) * rx * distance;
            var by = cy + Math.Sin(angle) * ry * distance;

            parts.Add(new Rect(bx - halfX, by - halfY, bx + halfX, by + halfY));
        }

        for (int i = 0; i < parts.Count; ++i)
            parts[i] = Jitter(parts[i], rx * 0.06, ry * 0.06);

        return [.. parts];
    }

    private LandscapeItem CreateRiver(LandscapeItem lake)
    {
        // русло обязано реально упереться в воду: раньше конец проверялся по габариту
        // озера, а в углах габарита воды нет — река заканчивалась «в воздухе»
        for (int attempt = 0; attempt < 40; ++attempt)
        {
            // исток — сухая точка на дальней от озера границе: если брать любую, русло
            // может упасть в воду почти сразу и остаться огрызком вдоль края карты
            var start = FarthestDryBorderPoint(lake);

            if (IsWater(lake, start))
                continue;

            var distance = (lake.FlowTarget - start).Length;

            if (distance < C(RIVER_MIN_DISTANCE_CELLS))
                continue;

            var parts = BuildRiverChain(
                start, lake,
                RandCells(RIVER_WIDTH_MIN_CELLS, RIVER_WIDTH_MAX_CELLS),
                1.0);

            if (parts.Count < RIVER_MIN_PARTS || !ReachesWater(lake, parts[^1]))
                continue;   // огрызок у самого берега — это не река

            var item = new LandscapeItem(ObstacleKind.River, [.. parts], lake.FlowTarget);

            // в сетку занятости кладём именно сегменты русла, а не общий габарит: на большой
            // карте габарит реки — это полкарты, и деревья/камни просто не находили бы места
            foreach (var part in item.Parts)
                _taken.Add(part);

            return item;
        }

        // не нашлось извилистого варианта — протока почти по прямой от сухого края
        var fallbackStart = DryBorderPoint(lake);
        var fallback = BuildRiverChain(fallbackStart, lake, C(RIVER_FALLBACK_WIDTH_CELLS), 0.3);
        var fallbackItem = new LandscapeItem(ObstacleKind.River, [.. fallback], lake.FlowTarget);

        foreach (var part in fallbackItem.Parts)
            _taken.Add(part);

        return fallbackItem;
    }

    /// <summary>
    /// Сухая точка на краю карты, самая далёкая от воды: оттуда река получается длинной
    /// и идёт через карту, а не липнет к границе рядом с озером.
    /// </summary>
    private Point FarthestDryBorderPoint(LandscapeItem lake)
    {
        var best = DryBorderPoint(lake);
        var bestDistance = (lake.FlowTarget - best).Length;

        for (int attempt = 0; attempt < 24; ++attempt)
        {
            var candidate = RandomBorderPoint();

            if (IsWater(lake, candidate))
                continue;

            var distance = (lake.FlowTarget - candidate).Length;

            if (distance <= bestDistance)
                continue;

            bestDistance = distance;
            best = candidate;
        }

        return best;
    }

    /// <summary>Лежит ли точка в воде озера.</summary>
    private static bool IsWater(LandscapeItem lake, Point point)
    {
        foreach (var part in lake.Parts)
        {
            if (part.Contains(point))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Сухая точка на краю карты, ближайшая к озеру: оттуда строим запасную протоку.
    /// Считать «ближайшую точку края» по геометрии нельзя — край карты может быть весь
    /// под водой срезанного озером берега.
    /// </summary>
    private Point DryBorderPoint(LandscapeItem lake)
    {
        var inset = C(BORDER_INSET_CELLS);
        var best = ClosestBorderPoint(lake.FlowTarget);
        var bestDistance = double.MaxValue;

        for (int i = 1; i < 40; ++i)
        {
            var t = i / 40.0;
            var candidates = new[]
            {
                new Point(inset, t),
                new Point(1 - inset, t),
                new Point(t, inset),
                new Point(t, 1 - inset),
            };

            foreach (var candidate in candidates)
            {
                if (IsWater(lake, candidate))
                    continue;

                var distance = (lake.FlowTarget - candidate).Length;

                if (distance >= bestDistance || distance < C(RIVER_MIN_DISTANCE_CELLS))
                    continue;

                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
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

    /// <summary>
    /// Лес: крупные плотные пятна неправильной формы. Пятно — не круг, а несколько
    /// перекрывающихся кругов-лепестков, поэтому край получается изрезанным, а деревья
    /// стоят кучно (см. <see cref="BuildClusterLobes"/>).
    /// </summary>
    private List<LandscapeItem> CreateForest(int treesCount)
    {
        var items = new List<LandscapeItem>();

        if (treesCount <= 0)
            return items;

        // Бюджет тратим весь: пятна создаём, пока в них есть смысл и пока они влезают.
        // Раньше пятен было ровно treesCount / TREES_PER_CLUSTER, и если двум из трёх
        // не нашлось свободного места, две трети деревьев просто пропадали.
        var remaining = treesCount;
        var failed = 0;

        while (remaining > 0 && failed < CLUSTER_FAILURES_MAX)
        {
            // на маленькой карте пятно радиусом 90 м — это весь мир, поэтому ограничитель
            var radius = Math.Min(
                RandCells(FOREST_CLUSTER_RADIUS_MIN_CELLS, FOREST_CLUSTER_RADIUS_MAX_CELLS),
                FOREST_CLUSTER_MAX_MAP_SHARE);

            var shape = FindClusterShape(radius);

            if (shape.Length == 0)
            {
                ++failed;   // вокруг некуда расти: не стоит искать вечно
                continue;
            }

            var before = items.Count;
            var count = Math.Min(remaining, RND.Int(TREES_PER_CLUSTER - 10, TREES_PER_CLUSTER + 12));

            FillCluster(items, shape, shape[0].Center, count);

            var placed = items.Count - before;

            if (placed == 0)
            {
                ++failed;
                continue;
            }

            remaining -= placed;
            failed = 0;
        }

        return items;
    }

    /// <summary>
    /// Найти место под пятно: случайный центр, вокруг которого достаточно свободной земли.
    /// Проверяем не «свободный квадрат 2r» (на карте 200 м с большим озером такого квадрата
    /// просто нет), а долю свободных точек внутри самой формы пятна.
    /// </summary>
    private Lobe[] FindClusterShape(double radius)
    {
        for (int attempt = 0; attempt < CLUSTER_PLACEMENT_ATTEMPTS; ++attempt)
        {
            var center = new Point(RND.Double(0, 1), RND.Double(0, 1));

            if (!IsInsideMap(new Rect(center, new Size(0, 0))))
                continue;

            var shape = BuildClusterLobes(center, radius);

            if (FreeFraction(shape) >= CLUSTER_MIN_FREE_SHARE)
                return shape;
        }

        return [];
    }

    /// <summary>
    /// Доля свободных точек внутри формы пятна: сколько из случайных точек принимает дерево.
    /// Нужно, чтобы не брать место, где добрая половина площади — вода или уже занятое.
    /// </summary>
    private double FreeFraction(Lobe[] shape)
    {
        var size = C(TREE_SIZE_MIN_CELLS);
        var free = 0;

        for (int i = 0; i < CLUSTER_SAMPLES; ++i)
        {
            var rect = new Rect(RandomPointIn(shape), new Size(size, size));

            if (IsInsideMap(rect) && !_taken.Overlaps(rect))
                ++free;
        }

        return free / (double)CLUSTER_SAMPLES;
    }

    /// <summary>
    /// Форма пятна: основной круг и 2–4 лепестка сбоку, каждый со своим радиусом и
    /// смещением. Лепестки идут по кругу и перекрываются с основным — получается одна
    /// роща с неровным краем, а не хоровод отдельных кучек.
    /// </summary>
    private static Lobe[] BuildClusterLobes(Point center, double radius)
    {
        var lobes = new List<Lobe> { new(center, radius) };
        var count = RND.Int(CLUSTER_LOBES_MIN, CLUSTER_LOBES_MAX + 1);

        // лепестки идут по кругу со сдвигом: без сдвига все они липли бы в одну сторону
        var phase = RND.Double(0, Math.PI * 2);
        var step = Math.PI * 2 / count;

        for (int i = 0; i < count; ++i)
        {
            var angle = phase + step * i + RND.Double(-step * 0.3, step * 0.3);
            var distance = radius * RND.Double(0.35, 0.75);
            var lobeRadius = radius * RND.Double(0.40, 0.70);

            lobes.Add(new Lobe(
                center + new Point(Math.Cos(angle) * distance, Math.Sin(angle) * distance),
                lobeRadius));
        }

        return [.. lobes];
    }

    /// <summary>
    /// Заполнить пятно деревьями. Первое дерево — у центра пятна, каждое следующее —
    /// вплотную к уже посаженному (случайный сосед, случайное направление, расстояние
    /// «крона к кроне»). Так роща растёт плотной и без дырок: новое дерево просто некуда
    /// поставить там, где места нет. Старый способ (точки равномерно по кругу) давал
    /// редкие деревья с пустыми прогалинами между ними.
    /// </summary>
    private void FillCluster(List<LandscapeItem> items, Lobe[] shape, Point center, int count)
    {
        var placed = new List<(Point Pos, double Size)>();

        var seed = TryPlaceTree(shape, center, RandCells(TREE_SIZE_MIN_CELLS, TREE_SIZE_MAX_CELLS))
            ?? TryGrowTree(shape, placed);

        if (seed is null)
            return;   // в центре пятна места нет — всё пятно пропускаем

        items.Add(seed.Value);
        placed.Add((seed.Value.Bounds.Center, seed.Value.Bounds.Width));

        for (int i = 1; i < count; ++i)
        {
            var tree = TryGrowTree(shape, placed);

            if (tree is null)
                continue;

            items.Add(tree.Value);
            placed.Add((tree.Value.Bounds.Center, tree.Value.Bounds.Width));
        }
    }

    /// <summary>
    /// Очередное дерево рощи: чаще всего — вплотную к уже посаженному, иногда — в случайной
    /// точке пятна: иначе роща росла бы только от первых стволов и расползалась бы в одну
    /// сторону. Дерево обязано остаться внутри формы пятна.
    /// </summary>
    private LandscapeItem? TryGrowTree(Lobe[] shape, List<(Point Pos, double Size)> placed)
    {
        for (int attempt = 0; attempt < TREE_ATTEMPTS; ++attempt)
        {
            var size = RandCells(TREE_SIZE_MIN_CELLS, TREE_SIZE_MAX_CELLS);
            Point pos;

            if (placed.Count == 0 || attempt % 5 == 4)
            {
                pos = RandomPointIn(shape);
            }
            else
            {
                var (parent, parentSize) = placed[RND.Int(placed.Count)];
                var angle = RND.Double(0, Math.PI * 2);
                var distance = (parentSize + size) / 2 * RND.Double(1.02, 1.7);

                pos = parent + new Point(Math.Cos(angle) * distance, Math.Sin(angle) * distance);

                if (!Contains(shape, pos))
                    continue;   // сосед оказался за краем пятна — пробуем другого
            }

            if (TryPlaceTree(shape, pos, size) is { } tree)
                return tree;
        }

        return null;
    }

    /// <summary>Поставить дерево в точке, если оно там помещается (внутри пятна, на карте, не на занятом).</summary>
    private LandscapeItem? TryPlaceTree(Lobe[] shape, Point pos, double size)
    {
        if (!Contains(shape, pos))
            return null;

        var rect = new Rect(pos, new Size(size, size));

        if (!IsInsideMap(rect) || _taken.Overlaps(rect))
            return null;

        _taken.Add(rect);

        // ствол — в центре кроны: сквозь дерево не пройти, а под кроной вокруг ствола — можно.
        // Размер — доля кроны, без броска RND: так диаметр растёт вместе с деревом, и порядок
        // случайных чисел не сдвигается (иначе те же seeds давали бы другой мир с домами).
        var trunkSize = Math.Clamp(size * TRUNK_SHARE_OF_CROWN, C(TREE_TRUNK_MIN_CELLS), C(TREE_TRUNK_MAX_CELLS));
        var trunk = new Rect(pos, new Size(trunkSize, trunkSize));

        return new LandscapeItem(ObstacleKind.Forest, [rect], pos) { Trunk = trunk };
    }

    /// <summary>Точка внутри формы пятна: лепесток выбирается по площади, точка — равномерно по кругу.</summary>
    private static Point RandomPointIn(Lobe[] shape)
    {
        var total = 0.0;

        foreach (var lobe in shape)
            total += lobe.Radius * lobe.Radius;

        var pick = RND.Double(0, total);
        var chosen = shape[^1];

        foreach (var lobe in shape)
        {
            pick -= lobe.Radius * lobe.Radius;

            if (pick > 0)
                continue;

            chosen = lobe;
            break;
        }

        var angle = RND.Double(0, Math.PI * 2);
        var distance = chosen.Radius * Math.Sqrt(RND.Double());

        return chosen.Center + new Point(Math.Cos(angle) * distance, Math.Sin(angle) * distance);
    }

    private static bool Contains(Lobe[] shape, Point point)
    {
        foreach (var lobe in shape)
        {
            if ((point - lobe.Center).Length <= lobe.Radius)
                return true;
        }

        return false;
    }

    /// <summary>Круг, из которых собирается форма пятна леса.</summary>
    private readonly record struct Lobe(Point Center, double Radius);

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
