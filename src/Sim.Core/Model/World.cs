using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;
using Sim.Model.Objects.Obstacles;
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
                    continue;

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
    /// Ближайшее место под деревом — там спит и отдыхает житель без дома. Дерево — это
    /// крона (крупная, 4–12 м) плюс ствол в её центре: ствол непроходим, крона нет,
    /// поэтому берётся ближайшая проходимая точка кроны, а не её центр — центр и есть ствол.
    /// </summary>
    public Point NearestCrownPoint(Point from)
    {
        var best = Point.INVALID;
        var bestDistance = double.MaxValue;

        foreach (var id in Map.Rects.Keys)
        {
            if (Map.ResolveObject(id) is not Obstacle { Kind: ObstacleKind.Forest } crown)
                continue;

            foreach (var part in crown.Parts)
            {
                if (ClosestPassablePoint(part, from) is not Point point)
                    continue;

                var distance = (point - from).Length;

                if (distance >= bestDistance)
                    continue;

                bestDistance = distance;
                best = point;
            }
        }

        return best;
    }

    /// <summary>
    /// Ближайшая проходимая точка внутри прямоугольника. Ближайшая к жителю точка может
    /// прийтись на ствол — тогда берётся ближайшая из остальных (центр, середины половин).
    /// </summary>
    private Point? ClosestPassablePoint(Rect rect, Point from)
    {
        Point? best = null;
        var bestDistance = double.MaxValue;

        foreach (var point in InteriorPoints(rect, from))
        {
            if (!Terrain.IsPassable(point))
                continue;

            var distance = (point - from).Length;

            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            best = point;
        }

        return best;
    }

    /// <summary>
    /// Точки-кандидаты внутри кроны: ближайшая к жителю, центр и середины половин.
    /// На маленькой кроне центр бывает занят стволом, а середины половин — уже нет.
    /// </summary>
    private static IEnumerable<Point> InteriorPoints(Rect rect, Point from)
    {
        yield return ClosestPoint(rect, from);
        yield return rect.Center;

        var dx = rect.Width / 4;
        var dy = rect.Height / 4;

        for (int sy = -1; sy <= 1; sy += 2)
        {
            for (int sx = -1; sx <= 1; sx += 2)
                yield return new Point(rect.Center.X + sx * dx, rect.Center.Y + sy * dy);
        }
    }

    /// <summary>Ближайшая точка прямоугольника (внутри него): под кроной стоять можно.</summary>
    private static Point ClosestPoint(Rect rect, Point from)
    {
        // отступ в одну тысячную карты: ровно на границе плиты местность ещё считается
        // чужой (сетка округляет книзу), и житель вставал бы «в стену»
        const double inset = 1e-3;

        var x = Math.Clamp(from.X, rect.Left + inset, rect.Right - inset);
        var y = Math.Clamp(from.Y, rect.Top + inset, rect.Bottom - inset);

        return new Point(x, y);
    }
}
