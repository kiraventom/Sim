using System;
using System.Collections.Generic;
using System.Diagnostics;
using Sim.Geometry;
using Sim.Model.Objects;

namespace Sim.Model;

/// <summary>Что разрешено при поиске маршрута.</summary>
internal enum PathOptions
{
    /// <summary>Только обычная земля: без леса, воды и штрафов.</summary>
    Green,

    /// <summary>Можно лесом и водой; время считается как длина делённая на скорость местности.</summary>
    Penalized,

    /// <summary>
    /// То же, что <see cref="Penalized"/>, но со сносом: против течения скорость падает
    /// почти до нуля, по течению — почти номинальная. Так житель планирует переход
    /// через реку поперёк/по течению, а не «как будто воды нет».
    /// </summary>
    DriftAware,
}

/// <summary>
/// Поиск маршрута по сетке местности (A*).
///
/// Цены берутся у <see cref="ICostField"/>: у ландшафта целиком или у отдельного
/// препятствия. Один и тот же поиск умеет три режима — «чистая земля», «со штрафами»
/// и «со штрафами и сносом течения».
///
/// Сетка — общая на весь мир, поэтому буферы поиска тоже общие: экземпляр
/// не потокобезопасен и вызывается только из потока мира (там, где идёт Tick).
/// </summary>
internal sealed class PathFinder(TerrainGrid terrain)
{
    private const double DIAGONAL = 1.4142135623730951;

    /// <summary>Насколько далеко ищем проходимую клетку, если цель/старт попали в стену.</summary>
    private const int NEAREST_SEARCH_RADIUS = 24;

    /// <summary>Сколько узлов просматриваем при сглаживании пути.</summary>
    private const int SMOOTH_WINDOW = 12;

    /// <summary>
    /// Предел времени на один поиск по умолчанию. Длинный обход по 320×320 стоит десятки
    /// миллисекунд, а на телефоне — сотни; лучше не найти маршрут за этот тик (житель
    /// повторит со следующего), чем уронить кадр.
    /// </summary>
    public const double DefaultSearchBudgetMilliseconds = 20;

    /// <summary>
    /// Предел времени на один поиск прямо сейчас. Поток планировщика (<see cref="PathPlanner"/>)
    /// поднимает его: он никого не задерживает, а обрезанный поиск — это выброшенная работа
    /// и запрос заново, то есть житель, который ждёт маршрут, пока обход через всю карту
    /// не достроится. Ставится один раз из потока поиска, до первого поиска.
    /// </summary>
    public double SearchBudgetMilliseconds { get; set; } = DefaultSearchBudgetMilliseconds;

    /// <summary>Как часто проверяем дедлайн, в раскрытых узлах.</summary>
    private const int DEADLINE_CHECK_STEP = 256;

    /// <summary>Насколько прямой отрезок может быть «дороже» обхода, чтобы его всё же взять.</summary>
    private const double SHORTCUT_TOLERANCE = 1.02;

    private double[] _cost = [];
    private int[] _parent = [];
    private int[] _visit = [];
    private int _visitStamp;
    private int _size;

    // Своя двоичная куча: PriorityQueue на каждый поиск выделяет массив пар,
    // а поиски идут постоянно — для телефона это лишний мусор для GC.
    private int[] _heapCells = [];
    private double[] _heapKeys = [];
    private int _heapCount;

    /// <summary>
    /// Последний поиск оборвался по бюджету времени (а не «пути нет»). Нужно, чтобы
    /// профайлер не бросал задачу жителя, а просто повторил на следующем тике.
    /// </summary>
    public bool LastSearchAborted { get; private set; }

    /// <summary>Можно ли идти напрямую по обычной земле: быстрая проверка перед A*.</summary>
    public bool IsDirectLineClear(Point from, Point to) => IsSegmentClear(from, to, PathOptions.Green);

    /// <summary>
    /// Найти путь по полю цен. <paramref name="nominalStep"/> — шаг жителя за тик
    /// в долях карты (нужен, чтобы сравнивать снос с собственной скоростью).
    /// </summary>
    public bool TryFind(Point from, Point to, ICostField field, PathOptions options, double nominalStep, out Path path, out double time)
        => TryFind(from, to, field, options, nominalStep, 0, out path, out time);

    /// <summary>
    /// То же, но с общим дедлайном на весь тик: <paramref name="deadline"/> в тиках
    /// <see cref="Stopwatch"/> (0 — только свой бюджет на поиск). Свой предел
    /// <see cref="SearchBudgetMilliseconds"/> остаётся, но берётся тот, что наступит раньше:
    /// один длинный обход не должен съедать весь период тика.
    /// </summary>
    public bool TryFind(Point from, Point to, ICostField field, PathOptions options, double nominalStep, long deadline, out Path path, out double time)
    {
        path = null;
        time = 0;
        LastSearchAborted = false;

        if (from.IsInvalid() || to.IsInvalid() || terrain.Size == 0)
            return false;

        var searchDeadline = Stopwatch.GetTimestamp() + (long)(SearchBudgetMilliseconds * Stopwatch.Frequency / 1000.0);

        if (deadline > 0 && deadline < searchDeadline)
            searchDeadline = deadline;

        var postDeadline = deadline > 0 ? deadline : long.MaxValue;

        EnsureBuffers(terrain.Size);

        var startCell = FindStartCell(from, field, options);
        var goalCell = FindNearestAllowedCell(to, field, options);

        if (startCell < 0 || goalCell < 0)
            return false;

        var cells = Search(startCell, goalCell, field, options, nominalStep, searchDeadline);

        if (cells is null)
            return false;

        // оборванный поиск отдаёт частичный маршрут: не до цели, а до того места, где поиск
        // остановился. Дойти туда — уже продвижение, а оттуда поиск короче иследующий раз
        // достроится. Путь из одной клетки маршрутом не считается.
        if (cells.Count < 2)
            return false;

        var points = BuildPoints(from, to, cells, field, options, nominalStep, postDeadline);

        if (points.Count < 2)
            return false;

        path = Path.FromPoints(points);
        time = PathTime(points, field, options, nominalStep);
        return true;
    }

    /// <summary>Время прохода по ломаной: на каждом участке складываем длину, делённую на скорость.</summary>
    public double PathTime(IReadOnlyList<Point> points, ICostField field, PathOptions options, double nominalStep)
    {
        var time = 0.0;
        var step = terrain.CellSize * 0.5;

        for (int i = 1; i < points.Count; ++i)
        {
            var a = points[i - 1];
            var b = points[i];
            var length = (b - a).Length;

            if (length <= 0)
                continue;

            var samples = Math.Max(1, (int)Math.Ceiling(length / step));
            var direction = (b - a).Normalize();

            for (int s = 0; s < samples; ++s)
            {
                var point = a + direction * (s * length / samples);
                var speed = GetSpeed(field, options, point, direction, nominalStep);
                time += length / samples / speed;
            }
        }

        return time;
    }

    private List<int> Search(int startCell, int goalCell, ICostField field, PathOptions options, double nominalStep, long deadline)
    {
        var stamp = NextStamp();

        _cost[startCell] = 0;
        _parent[startCell] = -1;
        _visit[startCell] = stamp;

        HeapReset();
        HeapPush(startCell, Heuristic(startCell, goalCell));

        var expansions = 0;
        var best = startCell;
        var bestEstimate = Heuristic(startCell, goalCell);

        while (HeapPop(out var cell, out var priority))
        {
            // бюджет времени: длинный поиск обрываем, но не выбрасываем работу целиком —
            // отдаём маршрут до ближайшей к цели раскрытой клетки (см. ниже). Иначе обход
            // через всю карту не достраивался НИКОГДА: 20 мс на поиск не хватает, результат
            // выбрасывался, житель просил заново и стоял без маршрута.
            if (++expansions % DEADLINE_CHECK_STEP == 0 && Stopwatch.GetTimestamp() > deadline)
            {
                LastSearchAborted = true;
                return RestorePath(best);
            }

            var cost = _cost[cell];
            var estimate = Heuristic(cell, goalCell);

            if (estimate < bestEstimate)
            {
                bestEstimate = estimate;
                best = cell;
            }

            if (priority > cost + estimate + 1e-9)
                continue;

            if (cell == goalCell)
                return RestorePath(cell);

            var x = cell % _size;
            var y = cell / _size;

            for (int dy = -1; dy <= 1; ++dy)
            {
                for (int dx = -1; dx <= 1; ++dx)
                {
                    if (dx == 0 && dy == 0)
                        continue;

                    var nx = x + dx;
                    var ny = y + dy;

                    if (!IsAllowed(nx, ny, field, options))
                        continue;

                    // по диагонали нельзя проскакивать между двумя запрещёнными клетками
                    if (dx != 0 && dy != 0 && (!IsAllowed(x + dx, y, field, options) || !IsAllowed(x, y + dy, field, options)))
                        continue;

                    var next = ny * _size + nx;
                    var step = terrain.CellSize * (dx != 0 && dy != 0 ? DIAGONAL : 1.0);
                    var direction = new Point(dx, dy).Normalize();
                    var speed = GetSpeed(field, options, next, direction, nominalStep);

                    var nextCost = cost + step / speed;

                    if (_visit[next] == stamp && _cost[next] <= nextCost)
                        continue;

                    _visit[next] = stamp;
                    _cost[next] = nextCost;
                    _parent[next] = cell;
                    HeapPush(next, nextCost + Heuristic(next, goalCell));
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Скорость прохода клетки для конкретного профиля. Для режима со сносом учитываем,
    /// что против течения от собственного шага почти ничего не остаётся.
    /// </summary>
    private double GetSpeed(ICostField field, PathOptions options, Point point, Point direction, double nominalStep)
    {
        var factor = field.SpeedFactorAt(point);

        if (factor <= 0)
            return TerrainRules.MinEffectiveSpeed;

        if (options != PathOptions.DriftAware)
            return factor;

        // вдоль оси/диагонали снос сравниваем с номинальным шагом жителя
        return MovementPlanner.EffectiveSpeed(factor, field.DriftAt(point), direction, nominalStep);
    }

    private double GetSpeed(ICostField field, PathOptions options, int cell, Point direction, double nominalStep)
    {
        var x = cell % _size;
        var y = cell / _size;

        var factor = ReferenceEquals(field, terrain)
            ? terrain.CellSpeed(x, y)
            : field.SpeedFactorAt(terrain.CellCenter(cell));

        if (factor <= 0)
            return TerrainRules.MinEffectiveSpeed;

        if (options != PathOptions.DriftAware)
            return factor;

        return MovementPlanner.EffectiveSpeed(factor, field.DriftAt(terrain.CellCenter(cell)), direction, nominalStep);
    }

    private List<int> RestorePath(int goalCell)
    {
        var cells = new List<int>();

        for (int cell = goalCell; cell >= 0; cell = _parent[cell])
            cells.Add(cell);

        cells.Reverse();
        return cells;
    }

    /// <summary>Точки пути: старт, повороты по клеткам, сглаживание и точная цель в конце.</summary>
    private List<Point> BuildPoints(Point from, Point to, List<int> cells, ICostField field, PathOptions options, double nominalStep, long deadline)
    {
        var raw = new List<Point>(cells.Count + 2) { from };

        for (int i = 1; i < cells.Count; ++i)
            raw.Add(terrain.CellCenter(cells[i]));

        var last = raw[^1];

        if (IsSegmentClear(last, to, options))
            raw.Add(to);

        // переход через воду делаем прямым и поперёк русла до сглаживания: на клеточном
        // пути берега рядом, и замена «мокрого» участка на две точки проходит проверку
        // видимости. Иначе снос тащит жителя вдоль реки и он застревает.
        var normalized = NormalizeCrossings(Compress(raw), options);

        return Smooth(normalized, field, options, nominalStep, deadline);
    }

    /// <summary>
    /// Переход через реку делаем явным: одна точка на берегу перед водой, одна — сразу после,
    /// между ними прямой отрезок ровно поперёк русла.
    ///
    /// Зачем: сетка A* восьмисвязная, угол кратен 45°, да ещё сглаживание соединяло берега
    /// по кратчайшему видимому отрезку. В итоге житель входил в воду под острым углом к
    /// течению, и снос тащил его вдоль русла — он «застревал», не двигаясь к цели.
    /// Прямой перпендикуляр — это минимум времени в воде.
    /// </summary>
    private List<Point> NormalizeCrossings(List<Point> points, PathOptions options)
    {
        if (points.Count < 3)
            return points;

        var result = new List<Point>(points.Count + 2);
        var index = 0;

        while (index < points.Count)
        {
            if (terrain.DriftAt(points[index]).IsZero())
            {
                result.Add(points[index]);
                ++index;
                continue;
            }

            // нашли участок внутри воды
            var start = index;
            var end = index;

            while (end + 1 < points.Count && !terrain.DriftAt(points[end + 1]).IsZero())
                ++end;

            // вода начинается с самого старта или не кончается до цели — тут нормализовать нечего
            if (start == 0 || end == points.Count - 1)
            {
                for (int i = start; i <= end; ++i)
                    result.Add(points[i]);

                index = end + 1;
                continue;
            }

            var entry = points[start - 1];
            var exit = points[end + 1];
            var flow = terrain.DriftAt(points[(start + end) / 2]).Normalize();
            var across = new Point(-flow.Y, flow.X);

            var crossing = exit - entry;
            var acrossPart = crossing.X * across.X + crossing.Y * across.Y;
            var alongPart = crossing.X * flow.X + crossing.Y * flow.Y;

            // русло пройдено не поперёк (шли вдоль воды) — оставляем как есть
            if (Math.Abs(acrossPart) < Math.Abs(alongPart) * 0.5)
            {
                for (int i = start; i <= end; ++i)
                    result.Add(points[i]);

                index = end + 1;
                continue;
            }

            if (acrossPart < 0)
                across = new Point(-across.X, -across.Y);

            var middle = points[(start + end) / 2];
            var bankA = WalkOutOfWater(middle, new Point(-across.X, -across.Y));
            var bankB = WalkOutOfWater(middle, across);

            var before = start >= 2 ? points[start - 2] : Point.INVALID;
            var after = end + 2 < points.Count ? points[end + 2] : Point.INVALID;

            var fits = !bankA.IsInvalid() && !bankB.IsInvalid()
                       && IsSegmentClear(bankA, bankB, options)
                       && (before.IsInvalid() || IsSegmentClear(before, bankA, options))
                       && (after.IsInvalid() || IsSegmentClear(bankB, after, options));

            if (!fits)
            {
                for (int i = start; i <= end; ++i)
                    result.Add(points[i]);

                index = end + 1;
                continue;
            }

            result.Add(bankA);
            result.Add(bankB);
            index = end + 1;
        }

        return result;
    }

    /// <summary>Шаг от точки в направлении до выхода из воды плюс запас на берегу.</summary>
    private Point WalkOutOfWater(Point from, Point direction)
    {
        var point = from;
        var step = terrain.CellSize;

        // до берега
        for (int i = 0; i < 4 * _size && !terrain.DriftAt(point).IsZero(); ++i)
            point += direction * step;

        // и ещё немного, чтобы точка была точно на суше, а не на кромке
        point += direction * (step * 2);

        if (!terrain.IsPassable(point))
            return Point.INVALID;

        return point;
    }

    /// <summary>Выкидываем узлы, которые стоят на прямой между соседями.</summary>
    private static List<Point> Compress(List<Point> points)
    {
        if (points.Count <= 2)
            return points;

        var result = new List<Point>(points.Count) { points[0] };

        for (int i = 1; i < points.Count - 1; ++i)
        {
            var a = points[i] - points[i - 1];
            var b = points[i + 1] - points[i];

            if (a.IsZero() || b.IsZero())
                continue;

            var cross = Math.Abs(a.X * b.Y - a.Y * b.X);
            var scale = Math.Max(a.Length, b.Length);

            if (cross / Math.Max(scale, 1e-9) > 1e-6)
                result.Add(points[i]);
        }

        result.Add(points[^1]);
        return result;
    }

    /// <summary>
    /// Сглаживание: из текущей точки идём сразу в самую дальнюю видимую — но только если
    /// это не делает путь дольше по времени. Иначе прямой отрезок «склеивает» спланированный
    /// обход: ровно так река превращалась в «иду напрямую против течения».
    /// </summary>
    private List<Point> Smooth(List<Point> points, ICostField field, PathOptions options, double nominalStep, long deadline)
    {
        if (points.Count <= 2)
            return points;

        var result = new List<Point>(points.Count) { points[0] };
        var index = 0;

        // Цена прохода по уже имеющимся участкам — один раз на весь путь.
        //
        // Раньше IsShortcutWorthIt для КАЖДОГО кандидата заново складывал цены
        // всех участков между index и candidate (до 12 кандидатов × 12 участков × 64 выборки
        // на участок). Именно эта арифметика и делала длинный план в десятки миллисекунд.
        // С префиксными суммами результат тот же, а работы на порядок меньше.
        var prefix = new double[points.Count];

        for (int i = 1; i < points.Count; ++i)
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                for (int k = 1; k < points.Count; ++k)
                    result.Add(points[k]);

                return result;
            }

            prefix[i] = prefix[i - 1] + SegmentCost(points[i - 1], points[i], field, options, nominalStep);
        }

        while (index < points.Count - 1)
        {
            // сглаживание — самая дорогая часть плана (окно кандидатов × проверка видимости
            // по клеткам). Не успели в бюджет тика — отдаём остаток как есть: путь верный,
            // просто из большего числа узлов
            if (Stopwatch.GetTimestamp() > deadline)
            {
                for (int i = index + 1; i < points.Count; ++i)
                    result.Add(points[i]);

                return result;
            }

            var next = index + 1;
            var limit = Math.Min(points.Count - 1, index + SMOOTH_WINDOW);

            for (int candidate = limit; candidate > index + 1; --candidate)
            {
                if (!IsSegmentClear(points[index], points[candidate], options))
                    continue;

                if (!IsShortcutWorthIt(points, index, candidate, prefix, field, options, nominalStep))
                    continue;

                next = candidate;
                break;
            }

            result.Add(points[next]);
            index = next;
        }

        return result;
    }

    /// <summary>Не длиннее ли прямой отрезок, чем обход по точкам маршрута.</summary>
    private bool IsShortcutWorthIt(
        List<Point> points,
        int from,
        int to,
        double[] prefix,
        ICostField field,
        PathOptions options,
        double nominalStep)
    {
        var straight = SegmentCost(points[from], points[to], field, options, nominalStep);
        var through = prefix[to] - prefix[from];

        return straight <= through * SHORTCUT_TOLERANCE;
    }

    /// <summary>Оценка времени по отрезку: выборка по клеткам, без полного PathTime.</summary>
    private double SegmentCost(Point a, Point b, ICostField field, PathOptions options, double nominalStep)
    {
        var length = (b - a).Length;

        if (length <= 0)
            return 0;

        var samples = Math.Clamp((int)Math.Ceiling(length / terrain.CellSize), 4, 64);
        var direction = (b - a).Normalize();
        var cost = 0.0;

        for (int i = 0; i < samples; ++i)
            cost += length / samples / GetSpeed(field, options, a + direction * (i * length / samples), direction, nominalStep);

        return cost;
    }

    /// <summary>
    /// Видно ли из одной точки в другую: идём по клеткам вдоль отрезка (а не выборкой
    /// точек — выборка проскакивает углы, и путь потом упирается в камень).
    /// Диагональный переход разрешён только если свободны обе соседние клетки.
    /// </summary>
    private bool IsSegmentClear(Point a, Point b, PathOptions options)
    {
        var n = terrain.Size;
        var x = Math.Clamp((int)(a.X * n), 0, n - 1);
        var y = Math.Clamp((int)(a.Y * n), 0, n - 1);
        var targetX = Math.Clamp((int)(b.X * n), 0, n - 1);
        var targetY = Math.Clamp((int)(b.Y * n), 0, n - 1);

        if (!IsAllowed(x, y, terrain, options) && !(x == targetX && y == targetY))
            return false;

        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var stepX = Math.Sign(dx);
        var stepY = Math.Sign(dy);

        var nextBoundaryX = (x + (stepX > 0 ? 1 : 0)) / (double)n;
        var nextBoundaryY = (y + (stepY > 0 ? 1 : 0)) / (double)n;

        var maxX = stepX == 0 ? double.MaxValue : Math.Abs((nextBoundaryX - a.X) / dx);
        var maxY = stepY == 0 ? double.MaxValue : Math.Abs((nextBoundaryY - a.Y) / dy);
        var deltaX = stepX == 0 ? double.MaxValue : terrain.CellSize / Math.Abs(dx);
        var deltaY = stepY == 0 ? double.MaxValue : terrain.CellSize / Math.Abs(dy);

        var guard = 0;

        while ((x != targetX || y != targetY) && guard++ < 4 * n)
        {
            if (maxX < maxY)
            {
                x += stepX;
                maxX += deltaX;
            }
            else
            {
                y += stepY;
                maxY += deltaY;
            }

            if (!IsAllowed(x, y, terrain, options))
                return false;

            // диагональный шаг не должен проскакивать между двумя препятствиями
            if (maxX == maxY && (!IsAllowed(x - stepX, y, terrain, options) || !IsAllowed(x, y - stepY, terrain, options)))
                return false;
        }

        return true;
    }

    private bool IsAllowed(ICostField field, PathOptions options, Point point)
    {
        var speed = field.SpeedFactorAt(point);

        if (speed <= 0)
            return false;

        return options != PathOptions.Green || speed >= 0.999;
    }

    private bool IsAllowed(int x, int y, ICostField field, PathOptions options)
    {
        if (x < 0 || y < 0 || x >= _size || y >= _size)
            return false;

        var speed = field.SpeedFactorAt(terrain.CellCenter(y * _size + x));

        if (speed <= 0)
            return false;

        return options != PathOptions.Green || speed >= 0.999;
    }

    private double Heuristic(int from, int to)
    {
        var dx = Math.Abs(from % _size - (to % _size));
        var dy = Math.Abs(from / _size - (to / _size));
        var min = Math.Min(dx, dy);

        return terrain.CellSize * (Math.Max(dx, dy) + (DIAGONAL - 1) * min);
    }

    /// <summary>Старт: считаем, что оттуда всегда можно выйти, даже если клетка мокрая или лесная.</summary>
    private int FindStartCell(Point from, ICostField field, PathOptions options)
    {
        var cell = terrain.CellOf(from);

        if (cell < 0)
            return -1;

        if (IsAllowed(field, options, from))
            return cell;

        var nearest = FindNearestAllowedCell(from, field, options);
        return nearest >= 0 ? nearest : cell;
    }

    /// <summary>Ближайшая подходящая клетка: цель может оказаться внутри дома или в глубине озера.</summary>
    private int FindNearestAllowedCell(Point point, ICostField field, PathOptions options)
    {
        var cell = terrain.CellOf(point);

        if (cell < 0)
            return -1;

        if (IsAllowed(field, options, point))
            return cell;

        var x = cell % _size;
        var y = cell / _size;

        var best = -1;
        var bestDistance = double.MaxValue;

        for (int radius = 1; radius <= NEAREST_SEARCH_RADIUS && best < 0; ++radius)
        {
            for (int dy = -radius; dy <= radius; ++dy)
            {
                for (int dx = -radius; dx <= radius; ++dx)
                {
                    if (Math.Abs(dx) != radius && Math.Abs(dy) != radius)
                        continue;

                    var nx = x + dx;
                    var ny = y + dy;

                    if (!IsAllowed(nx, ny, field, options))
                        continue;

                    var distance = Math.Sqrt(dx * dx + dy * dy);

                    if (distance >= bestDistance)
                        continue;

                    bestDistance = distance;
                    best = ny * _size + nx;
                }
            }
        }

        return best;
    }

    private void EnsureBuffers(int size)
    {
        if (_size == size && _cost.Length == size * size)
            return;

        _size = size;
        _cost = new double[size * size];
        _parent = new int[size * size];
        _visit = new int[size * size];
        _visitStamp = 0;
    }

    private void HeapReset() => _heapCount = 0;

    private void HeapPush(int cell, double key)
    {
        if (_heapCount == _heapCells.Length)
        {
            var capacity = Math.Max(1024, _heapCells.Length * 2);
            Array.Resize(ref _heapCells, capacity);
            Array.Resize(ref _heapKeys, capacity);
        }

        var index = _heapCount++;
        _heapCells[index] = cell;
        _heapKeys[index] = key;

        while (index > 0)
        {
            var parent = (index - 1) / 2;

            if (_heapKeys[parent] <= _heapKeys[index])
                break;

            (_heapCells[parent], _heapCells[index]) = (_heapCells[index], _heapCells[parent]);
            (_heapKeys[parent], _heapKeys[index]) = (_heapKeys[index], _heapKeys[parent]);
            index = parent;
        }
    }

    private bool HeapPop(out int cell, out double key)
    {
        if (_heapCount == 0)
        {
            cell = -1;
            key = 0;
            return false;
        }

        cell = _heapCells[0];
        key = _heapKeys[0];

        --_heapCount;

        if (_heapCount > 0)
        {
            _heapCells[0] = _heapCells[_heapCount];
            _heapKeys[0] = _heapKeys[_heapCount];

            var index = 0;

            while (true)
            {
                var left = index * 2 + 1;

                if (left >= _heapCount)
                    break;

                var smallest = left;
                var right = left + 1;

                if (right < _heapCount && _heapKeys[right] < _heapKeys[left])
                    smallest = right;

                if (_heapKeys[index] <= _heapKeys[smallest])
                    break;

                (_heapCells[smallest], _heapCells[index]) = (_heapCells[index], _heapCells[smallest]);
                (_heapKeys[smallest], _heapKeys[index]) = (_heapKeys[index], _heapKeys[smallest]);
                index = smallest;
            }
        }

        return true;
    }

    private int NextStamp()
    {
        if (_visitStamp == int.MaxValue)
        {
            Array.Fill(_visit, 0);
            _visitStamp = 0;
        }

        return ++_visitStamp;
    }
}
