using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;
using Sim.Model.Objects.Obstacles;
using Sim.Utils;
using System;
using System.Collections.Generic;

namespace Sim.Model;

internal class World
{
    /// <summary>Сколько тиков симуляции в секунду при обычной скорости.</summary>
    public const int TICKS_PER_SECOND = 60;

    /// <summary>
    /// Сколько секунд мира в одном тике: мир идёт в реальном времени, 60 тиков в секунду.
    /// Это ЗНАЧЕНИЕ ПО УМОЛЧАНИЮ (`dt` при обычном темпе).
    /// </summary>
    public const double SECONDS_PER_TICK = 1.0 / TICKS_PER_SECOND;

    /// <summary>
    /// Сколько секунд мира прошло в текущем тике.
    ///
    /// До 2026-12-05 это было всегда `1/60`: темп мира менялся только числом тиков в секунду,
    /// и на ×256 их требовалось 15 360 — больше, чем тянет одно ядро телефона (замерено:
    /// 0.17 мс на тик, то есть ~5 700 тиков/с и ×95 из ×256). Поэтому высокий темп будет
    /// задаваться не числом тиков, а длиной шага: тиков остаётся ~60 в секунду, а за тик
    /// мир продвигается на `темп/60` секунд (см. `plans/speed-limit-2026-12-03.md`, вариант C).
    ///
    /// Задачи и потребности берут шаг отсюда, чтобы не тянуть `dt` через пять подписей
    /// (`GetMoveOffset` → `GetNewTarget` → `Plan.GetTask` → `IsDone`).
    /// </summary>
    public double DeltaSeconds { get; private set; } = SECONDS_PER_TICK;

    private readonly Dictionary<int, SimObject> _objects = [];

    public World(ILogger<World> logger, Map map, TerrainGrid terrain, WorldSettings settings)
    {
        Logger = logger;
        Map = map;
        Terrain = terrain;
        Settings = settings;
        Map.HasCollision = id => _objects.TryGetValue(id, out var obj) && obj.HasCollision;
        Map.BlocksPath = id => _objects.TryGetValue(id, out var obj) && obj.BlocksPath;
        Map.ResolveObject = id => _objects.GetValueOrDefault(id);

        // мир стартует днём: с полудня жители гуляют, а не идут спать в первую же секунду
        // (другой час можно задать настройками — так проверяют ночь, см. --hour)
        TimeSeconds = Math.Clamp(settings.StartHour, 0, 24) * 3600;
    }

    public ILogger<World> Logger { get; }
    public Map Map { get; }

    /// <summary>Местность: по ней ищутся вода для питья и деревья для сна без дома.</summary>
    public TerrainGrid Terrain { get; }

    /// <summary>Настройки мира: через них доли карты переводятся в метры (те же 10 см на клетку).</summary>
    public WorldSettings Settings { get; }

    /// <summary>
    /// Время мира в секундах от начала мира. Идёт по тикам (1/60 с за тик), поэтому
    /// ускорение мира ускоряет и сутки: на ×1024 день пролетает за 84 реальные секунды.
    /// </summary>
    public double TimeSeconds { get; private set; }

    /// <summary>Часы суток: 0…24.</summary>
    public double HoursOfDay => DayNight.HoursOfDay(TimeSeconds);

    /// <summary>Сейчас ночь (00:00–08:00) — жители спят.</summary>
    public bool IsNight => DayNight.IsNight(TimeSeconds);

    /// <summary>Освещённость 0…1: по ней рендер накладывает жёлтый/синий тинт.</summary>
    public double Daylight => DayNight.Daylight(TimeSeconds);

    /// <summary>Время для панели мира: «14:32».</summary>
    public string ClockText => DayNight.ClockText(TimeSeconds);

    /// <summary>Тестовый крючок: поставить время суток (--probe проверяет ночь и день).</summary>
    internal void SetTimeSeconds(double seconds) => TimeSeconds = seconds;

    internal IReadOnlyDictionary<int, SimObject> Objects => _objects;

    public event Action AfterTick;

    internal void Tick(double seconds)
    {
        DeltaSeconds = seconds;
        TimeSeconds += seconds;

        foreach (var obj in Objects.Values)
        {
            if (obj is Movable movable)
            {
                // потребности (жажда, усталость) и переходы планов считаются до шага:
                // если наступила ночь, житель в этом же тике уже получит задачу «спать»
                if (movable is Human human)
                    human.UpdateState(seconds);

                var pos = Map[movable.Id].Pos;
                var moveOffset = movable.GetMoveOffset(pos, seconds);
                if (Map.TryMove(movable.Id, moveOffset))
                {
                    // усталость копится за пройденные метры, а не за время: стоя житель
                    // не устаёт, а шаг в стену усталости не даёт
                    if (movable is Human walked)
                        walked.Walked(Settings.MetersOf(moveOffset.Length));

                    continue;
                }

                // обычное дело: шаг упёрся в стену. Путь пересоберётся от текущей точки.
                Logger.LogDebug("Move of {Id} was blocked, path will be rebuilt", obj.Id);
                movable.OnMoveBlocked();
            }
        }

        AfterTick?.Invoke();
    }

    internal void AddObject(SimObject obj) => _objects.Add(obj.Id, obj);

    /// <summary>
    /// Ближайшая вода, где можно встать: мелководье озера или река. Именно туда идёт
    /// житель, которого мучает жажда (см. <see cref="Human"/>).
    /// </summary>
    public Point NearestWaterPoint(Point from) => Terrain.NearestWaterPoint(from);

    /// <summary>
    /// Место сна/отдыха под деревом для жителя без дома.
    ///
    /// Дерево — это крона (крупная, 3–5 м в радиусе) плюс ствол в её центре: ствол
    /// непроходим, крона нет. Спрайты рисуют дерево стоящим на земле: ствол касается земли
    /// у нижнего края прямоугольника, а крона уходит вверх по экрану. Поэтому «под кроной»
    /// теперь не вся её площадь, а полоса у основания ствола (см. <see cref="CrownBedPointIn"/>).
    ///
    /// Дерево выбирается среди ближних, но свободные (под которыми никого нет) в приоритете:
    /// у жителей без дома крона — общая спальня, и лежать под деревом, где уже устроились,
    /// незачем, если рядом пустое.
    /// <paramref name="selfId"/> — сам житель: его не считаем занявшим крону.
    /// </summary>
    public Point CrownBedPoint(Point from, int selfId = -1)
    {
        if (from.IsInvalid())
            return Point.INVALID;

        CollectHumanPoints(selfId);

        _crowns.Clear();

        var nearest = double.MaxValue;
        var nearestSize = 0.0;

        foreach (var id in Map.Rects.Keys)
        {
            if (Map.ResolveObject(id) is not Obstacle { Kind: ObstacleKind.Forest } crown)
                continue;

            foreach (var part in crown.Parts)
            {
                var distance = DistanceToRect(from, part);

                _crowns.Add((part, distance));

                if (distance >= nearest)
                    continue;

                nearest = distance;
                nearestSize = part.Width;
            }
        }

        if (_crowns.Count == 0)
            return Point.INVALID;

        // Дальше этого свободное дерево уже не предпочитаем занятому: идти через полкарты
        // за пустой кроной — хуже, чем лечь под соседней занятой.
        var reach = nearest * FREE_CROWN_REACH + nearestSize;

        _rejectedCrowns.Clear();

        for (int pick = 0; pick < CROWN_PICKS; ++pick)
        {
            // свободные в приоритете; если таких в досягаемости нет — любая ближняя
            if (!TryPickCrown(reach, freeOnly: true, out var crown)
                && !TryPickCrown(reach, freeOnly: false, out crown))
                return Point.INVALID;

            var point = CrownBedPointIn(crown);

            if (!point.IsInvalid())
                return point;

            // крона зажата стволами соседей — житель туда не влезает, берём другую
            _rejectedCrowns.Add(crown);
        }

        return Point.INVALID;
    }

    /// <summary>
    /// Во сколько раз дальше может быть свободная крона, чтобы её всё ещё предпочли занятой
    /// (плюс ширина кроны ближайшего дерева — иначе на пустой роще выбор был бы слишком узким).
    /// </summary>
    private const double FREE_CROWN_REACH = 2.0;

    /// <summary>Сколько крон пробуем, прежде чем сказать «под деревом лечь негде».</summary>
    private const int CROWN_PICKS = 3;

    /// <summary>Сколько раз бросаем место у ствола, прежде чем прочёсывать крону кольцами.</summary>
    private const int BED_ATTEMPTS = 16;

    /// <summary>Насколько место может уйти вдоль основания ствола — в долях ширины кроны в обе стороны.</summary>
    private const double BED_SPREAD_ALONG = 0.35;

    /// <summary>Насколько место может уйти вглубь кроны от основания — в долях её высоты.</summary>
    private const double BED_SPREAD_UP = 0.12;

    /// <summary>Сколько колец прочёсываем от основания ствола, если у самого ствола места нет.</summary>
    private const int BED_RINGS = 8;

    /// <summary>Сколько направлений проверяем в каждом кольце.</summary>
    private const int BED_DIRECTIONS = 16;

    /// <summary>Кроны-кандидаты текущего выбора (переиспользуется, чтобы не мусорить в тике).</summary>
    private readonly List<(Rect Crown, double Distance)> _crowns = [];

    /// <summary>Кроны, которые уже отвергли в этом выборе: в них житель не помещается.</summary>
    private readonly List<Rect> _rejectedCrowns = [];

    /// <summary>Где стоят остальные жители: по ним и понятно, занята ли крона.</summary>
    private readonly List<Point> _humanPoints = [];

    /// <summary>Выбрать крону из ближних: с весом 1/(расстояние + радиус), свободные — если попросили.</summary>
    private bool TryPickCrown(double reach, bool freeOnly, out Rect crown)
    {
        crown = Rect.INVALID;

        var total = 0.0;

        foreach (var (candidate, distance) in _crowns)
        {
            if (!IsCandidate(candidate, distance, reach, freeOnly))
                continue;

            total += CrownWeight(candidate, distance);
        }

        if (total <= 0)
            return false;

        var pick = RND.Double() * total;

        foreach (var (candidate, distance) in _crowns)
        {
            if (!IsCandidate(candidate, distance, reach, freeOnly))
                continue;

            crown = candidate;
            pick -= CrownWeight(candidate, distance);

            if (pick <= 0)
                return true;
        }

        // досюда доходят только на округлении — берём последнюю подходящую
        return !crown.IsInvalid();
    }

    /// <summary>Годится ли крона в этом выборе: в досягаемости, не отвергнута, свободна (если надо).</summary>
    private bool IsCandidate(Rect crown, double distance, double reach, bool freeOnly)
    {
        if (distance > reach || _rejectedCrowns.Contains(crown))
            return false;

        return !freeOnly || !IsOccupied(crown);
    }

    /// <summary>Вес кроны: ближние выпадают чаще, но и дальние в пределах досягаемости возможны.</summary>
    private static double CrownWeight(Rect crown, double distance) =>
        1.0 / (distance + crown.Width / 2 + 1e-9);

    /// <summary>Где стоят остальные жители (кроме <paramref name="selfId" />, кроме тех, кто в доме).</summary>
    private void CollectHumanPoints(int selfId)
    {
        _humanPoints.Clear();

        foreach (var obj in _objects.Values)
        {
            if (obj is not Human human || human.Id == selfId || !human.IsOutside)
                continue;

            var rect = Map[human.Id];

            if (!rect.IsInvalid())
                _humanPoints.Add(rect.Pos);
        }
    }

    /// <summary>Под кроной уже кто-то стоит (или спит) — такая крона не в приоритете.</summary>
    private bool IsOccupied(Rect crown)
    {
        foreach (var point in _humanPoints)
        {
            if (crown.Contains(point))
                return true;
        }

        return false;
    }

    /// <summary>Расстояние от точки до прямоугольника: 0, если точка внутри.</summary>
    private static double DistanceToRect(Point point, Rect rect)
    {
        var dx = Math.Max(0, Math.Max(rect.Left - point.X, point.X - rect.Right));
        var dy = Math.Max(0, Math.Max(rect.Top - point.Y, point.Y - rect.Bottom));

        return dx > 0 || dy > 0 ? Math.Sqrt(dx * dx + dy * dy) : 0;
    }

    /// <summary>
    /// Место у основания ствола: на экране ствол касается земли у нижнего края дерева,
    /// поэтому житель ложится в полосу вдоль этого края — врозь, но у самого ствола.
    ///
    /// Раньше точка бралась внутри всей кроны с перекосом к её центру: пока дерево рисовалось
    /// сверху прямоугольником, это и было «под кроной». Со спрайтами крона ушла вверх по
    /// экрану, и под ней читается только основание ствола.
    /// </summary>
    private Point CrownBedPointIn(Rect crown)
    {
        var human = Settings.CellsSize(Human.SIZE_CELLS);

        if (crown.Width <= human.Width || crown.Height <= human.Height)
            return Point.INVALID;

        // низ прямоугольника — линия земли, на которой стоит ствол. Житель встаёт подошвой
        // на неё же, поэтому его центр — на полчеловека выше
        var foot = new Point(crown.Center.X, crown.Bottom - human.Height / 2);

        for (int attempt = 0; attempt < BED_ATTEMPTS; ++attempt)
        {
            var point = new Point(
                foot.X + (RND.Double() - 0.5) * crown.Width * BED_SPREAD_ALONG,
                foot.Y - RND.Double() * crown.Height * BED_SPREAD_UP);

            if (Terrain.IsPassable(new Rect(point, human)))
                return point;
        }

        // у основания места нет (ствол с зазором или соседнее дерево вплотную) — прочёсываем
        // крону кольцами от основания: жителю важнее где-то лечь, чем не лечь вовсе
        return NearestBedPoint(crown, foot, human);
    }

    /// <summary>
    /// Ближайшее к основанию ствола проходимое место. Нужно только когда полоса у самого
    /// ствола занята: точка тогда может оказаться и выше по кроне — середина дерева всё ещё
    /// читается как «под ним», а не «в чистом поле».
    /// </summary>
    private Point NearestBedPoint(Rect crown, Point foot, Size human)
    {
        var step = Math.Max(human.Width, crown.Width / (2.0 * BED_RINGS));

        for (int ring = 1; ring <= BED_RINGS; ++ring)
        {
            for (int i = 0; i < BED_DIRECTIONS; ++i)
            {
                var angle = Math.PI * 2 * i / BED_DIRECTIONS;
                var point = foot + new Point(Math.Cos(angle) * step * ring, Math.Sin(angle) * step * ring);

                if (!crown.Contains(point))
                    continue;

                if (Terrain.IsPassable(new Rect(point, human)))
                    return point;
            }
        }

        return Point.INVALID;
    }
}

