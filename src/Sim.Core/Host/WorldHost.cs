using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sim.Geometry;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Generation;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;
using Sim.Model.Objects.Obstacles;

namespace Sim.Host;

internal class WorldHost(
    ILogger<WorldHost> logger,
    World world,
    Map map,
    TerrainGrid terrain,
    IdContainer idContainer,
    EntityCache cache,
    EntityBuilder entityBuilder,
    ObjectInfoBuilder infoBuilder,
    WorldSettings settings,
    HumanFactory humanFactory,
    ObstacleFactory obstacleFactory,
    BuildingFactory buildingFactory) : BackgroundService, IWorldHost
{
    private double SpeedMod = 1.0;
    private int Interval => Math.Max(1, (int)((1000.0 * SpeedMod) / World.TICKS_PER_SECOND));

    private bool _isPaused = false;
    private int _selectedIndex = -1;

    // --- замеры частоты тиков ------------------------------------------------

    /// <summary>
    /// Сколько последних тиков помним для статистики.
    ///
    /// Зачем вообще: шаг жителя — фиксированное расстояние за тик, поэтому «жители
    /// замедляются и ускоряются все одновременно» — это всегда про частоту тиков.
    /// Без этого числа с телефона нельзя понять, виноват тик или отрисовка.
    /// </summary>
    private const double PeriodMilliseconds = 1000.0 / World.TICKS_PER_SECOND;
    private const int TICK_SAMPLES = 120;

    private readonly double[] _tickMs = new double[TICK_SAMPLES];
    private readonly Stopwatch _tickWatch = new();
    private int _tickIndex;
    private int _tickFilled;
    private long _ticksSinceMark;
    private long _ticksPerSecond;
    private double _tickMsP99;
    private double _tickMsMax;
    private long _sampleMark = Stopwatch.GetTimestamp();

    private readonly LandscapeGenerator _landscape = new(settings);
    private readonly List<int> _waterIds = [];
    private string _landscapeInfo = "—";

    public SizeI WorldSize => new SizeI(settings.MapWidth, settings.MapHeight);

    public int SelectedObjectId => _selectedIndex >= 0 && _selectedIndex < idContainer.Ids.Count ? idContainer.Ids[_selectedIndex] : -1;

    public long SnapshotVersion => cache.Version;

    public void UpdateSnapshot(EntitySnapshot snapshot) => cache.UpdateSnapshot(snapshot);

    public void TogglePause() => _isPaused = !_isPaused;

    public void SelectNextObject()
    {
        if (idContainer.Ids.Count == 0)
            return;

        _selectedIndex = _selectedIndex == idContainer.Ids.Count - 1 ? 0 : _selectedIndex + 1;
        entityBuilder.SelectedObjectId = SelectedObjectId;
    }

    public void SelectPrevObject()
    {
        if (idContainer.Ids.Count == 0)
            return;

        _selectedIndex = _selectedIndex <= 0 ? idContainer.Ids.Count - 1 : _selectedIndex - 1;
        entityBuilder.SelectedObjectId = SelectedObjectId;
    }

    /// <summary>
    /// Выбор по id — то, что нужно тапу по карте: раньше единственным способом было
    /// прокручивать «следующий/предыдущий» до нужного id.
    /// </summary>
    public bool SelectObject(int id)
    {
        var ids = idContainer.Ids;
        var index = -1;

        for (int i = 0; i < ids.Count; ++i)
        {
            if (ids[i] != id)
                continue;

            index = i;
            break;
        }

        _selectedIndex = index;
        entityBuilder.SelectedObjectId = SelectedObjectId;

        return index >= 0;
    }

    public void UnselectObject()
    {
        _selectedIndex = -1;
        entityBuilder.SelectedObjectId = -1;
    }

    public string GetInfo(int id) => infoBuilder.Build(world.Objects.GetValueOrDefault(id));

    public string GetWorldInfo()
    {
        return
            $"""
            Пауза: {_isPaused}
            Скорость: {(1.0 / SpeedMod):0.##}x ({Interval} мс на тик, {World.TICKS_PER_SECOND} тиков/с)
            {TickInfo}
            Карта: {settings.MapWidth}×{settings.MapHeight} клеток
            Жителей: {world.Objects.Values.OfType<Human>().Count()}
            Домов: {world.Objects.Values.OfType<House>().Count()}
            Течение реки: {(settings.RiverCurrent ? "вкл" : "выкл")}
            Препятствий: {_landscapeInfo}
            """;
    }

    /// <summary>
    /// Фактическая частота тиков и их цена.
    ///
    /// Шаг жителя — фиксированное расстояние за тик, поэтому если эта строка показывает
    /// меньше 60/с, «медленно» — это про тик. Если 60/с, а картинка всё равно дёргается —
    /// дело в отрисовке: её числа показывает UI.
    /// </summary>
    public string TickInfo
    {
        get
        {
            if (_tickFilled == 0)
                return "Тик: — (ещё не мерил)";

            var late = 0;

            for (int i = 0; i < _tickFilled; ++i)
            {
                if (_tickMs[i] > PeriodMilliseconds)
                    ++late;
            }

            return $"Тик: {_ticksPerSecond}/с, медиана {Percentile(0.5):0.0} мс,"
                + $" p99 {_tickMsP99:0.0}, макс {_tickMsMax:0.0}"
                + $" (дольше {(int)PeriodMilliseconds} мс: {late} из {_tickFilled})";
        }
    }

    /// <summary>Записать длительность тика и раз в секунду пересчитать сводку.</summary>
    private void AccountTick(double milliseconds)
    {
        _tickMs[_tickIndex] = milliseconds;
        _tickIndex = (_tickIndex + 1) % TICK_SAMPLES;

        if (_tickFilled < TICK_SAMPLES)
            ++_tickFilled;

        ++_ticksSinceMark;

        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _sampleMark) / (double)Stopwatch.Frequency;

        if (elapsed < 1.0)
            return;

        _ticksPerSecond = (long)Math.Round(_ticksSinceMark / elapsed);
        _ticksSinceMark = 0;
        _sampleMark = now;
        _tickMsMax = 0;

        for (int i = 0; i < _tickFilled; ++i)
        {
            if (_tickMs[i] > _tickMsMax)
                _tickMsMax = _tickMs[i];
        }

        _tickMsP99 = Percentile(0.99);

        logger.LogDebug("Тик: {Rate}/с, p99 {P99:0.00} мс, макс {Max:0.00} мс",
            _ticksPerSecond, _tickMsP99, _tickMsMax);
    }

    /// <summary>Квантиль длительностей тика из последнего окна.</summary>
    private double Percentile(double quantile)
    {
        if (_tickFilled == 0)
            return 0;

        var copy = new double[_tickFilled];
        Array.Copy(_tickMs, copy, _tickFilled);
        Array.Sort(copy);

        var index = (int)Math.Round((_tickFilled - 1) * quantile);

        return copy[Math.Clamp(index, 0, _tickFilled - 1)];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PlaceObjects();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Interval));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!_isPaused)
            {
                _tickWatch.Restart();
                world.Tick();
                _tickWatch.Stop();
                AccountTick(_tickWatch.Elapsed.TotalMilliseconds);
            }

            timer.Period = TimeSpan.FromMilliseconds(Interval);
        }
    }

    /// <summary>
    /// Порядок важен: сначала ландшафт, по нему — сетка проходимости (нужна, чтобы дома
    /// и жители не появлялись в глубине озера или в камне), потом дома, снова сетка —
    /// уже с домами, и только после этого жители.
    ///
    /// Почему дома и жители разными проходами: сетка знала только про ландшафт, поэтому
    /// житель мог встать вплотную к дому — в ту самую полосу зазора, которую поиск считает
    /// непроходимой. Оттуда шагать некуда, и житель стоял у дома до конца мира
    /// («застревают возле домов», 2026-12-01).
    /// </summary>
    private void PlaceObjects()
    {
        PlaceObstacles();

        terrain.Build();
        map.CanStand = terrain.IsPassable;

        var residents = settings.Houses ? PlaceHouses() : PlaceHomeless();

        terrain.Build();

        PlaceResidents(residents);

        entityBuilder.SelectedObjectId = -1;
        entityBuilder.WorldReady = true;

        logger.LogInformation("Карта {Width}x{Height}, местность: {Landscape}", settings.MapWidth, settings.MapHeight, _landscapeInfo);
    }

    private void PlaceObstacles()
    {
        // бюджет препятствий масштабируется по площади карты: плотность как на эталонной
        // 1000×1000 — на 500×500 их вчетверо меньше, на 15000×15000 — в 225 раз больше
        var items = _landscape.Generate(settings.ObstaclesBudget);
        var counts = new Dictionary<ObstacleKind, int>();
        var parts = 0;

        foreach (var item in items)
        {
            var obstacle = obstacleFactory.Build(item);

            // река впадает в озеро, поэтому этим двум пересекаться можно
            var canOverlapWater = item.Kind == ObstacleKind.River;

            if (!map.TryPlaceShape(obstacle.Id, item.Bounds, item.Parts, canOverlapWater ? _waterIds : null))
            {
                logger.LogWarning("Не удалось поставить {Kind} на {Bounds}, пропускаем", item.Kind, item.Bounds);
                continue;
            }

            world.AddObject(obstacle);
            parts += item.Parts.Length;

            if (item.Kind is ObstacleKind.Lake or ObstacleKind.River)
                _waterIds.Add(obstacle.Id);

            counts[item.Kind] = counts.GetValueOrDefault(item.Kind) + 1;
        }

        _landscapeInfo = DescribeLandscape(counts, parts);
    }

    private static string DescribeLandscape(Dictionary<ObstacleKind, int> counts, int parts)
    {
        var text = new StringBuilder();

        text.Append(counts.Values.Sum()).Append(" объектов (").Append(parts).Append(" плит): ");

        text.Append("лес ").Append(counts.GetValueOrDefault(ObstacleKind.Forest));
        text.Append(", камни ").Append(counts.GetValueOrDefault(ObstacleKind.Rock));
        text.Append(", озёр ").Append(counts.GetValueOrDefault(ObstacleKind.Lake));
        text.Append(", рек ").Append(counts.GetValueOrDefault(ObstacleKind.River));

        return text.ToString();
    }

    /// <summary>Сколько раз пробуем поставить объект, прежде чем сдаться.</summary>
    private const int PLACE_ATTEMPTS = 3;

    /// <summary>
    /// Дома вместе с их будущими жителями: дом ставим до пересчёта сетки, жителя — после,
    /// иначе житель встанет в полосу зазора вокруг своего же дома (см. <see cref="PlaceObjects"/>).
    /// </summary>
    private List<(Human Human, House House)> PlaceHouses()
    {
        var residents = new List<(Human, House)>();

        for (int i = 0; i < settings.HumansCount; ++i)
        {
            var human = humanFactory.Build();
            var house = buildingFactory.BuildHouse();

            house.AssignOwner(human);

            if (!Place(house))
                continue;

            residents.Add((human, house));
        }

        return residents;
    }

    /// <summary>
    /// «Обычный» мир: домов нет, жители просто гуляют. Дом им не нужен — план тогда
    /// состоит из одних прогулок (см. <see cref="Plan"/>).
    /// </summary>
    private List<(Human Human, House House)> PlaceHomeless()
    {
        var residents = new List<(Human, House)>();

        for (int i = 0; i < settings.HumansCount; ++i)
            residents.Add((humanFactory.Build(), null));

        return residents;
    }

    private void PlaceResidents(IReadOnlyList<(Human Human, House House)> residents)
    {
        var humans = 0;
        var houses = residents.Count(r => r.House is not null);

        foreach (var (human, _) in residents)
        {
            if (Place(human))
                ++humans;
        }

        // Раньше единственным следом неудачной расстановки были LogError в файле: если
        // жители не вставали, мир выглядел пустым, и понять это из UI было нельзя.
        if (humans < settings.HumansCount)
            logger.LogWarning("Жители: поставлено {Placed} из {Requested}, домов {Houses}",
                humans, settings.HumansCount, houses);
        else
            logger.LogInformation("Жители: поставлено {Placed} из {Requested}, домов {Houses}",
                humans, settings.HumansCount, houses);
    }

    /// <summary>
    /// Поставить объект на карту. Пробуем несколько раз: прямоугольник каждый раз случайный,
    /// и в плотном мире с первого раза место может не найтись.
    /// </summary>
    private bool Place(SimObject obj)
    {
        for (int attempt = 0; attempt < PLACE_ATTEMPTS; ++attempt)
        {
            var rect = obj.RandStartRect(map);

            if (rect.IsInvalid())
            {
                logger.LogDebug("Failed to find free rect for size {Size}, attempt {Attempt}", obj.Size, attempt);
                continue;
            }

            if (!map.TryPlace(obj.Id, rect))
            {
                logger.LogDebug("Failed to place {Id} at {Rect}, attempt {Attempt}", obj.Id, rect, attempt);
                continue;
            }

            world.AddObject(obj);
            logger.LogTrace("Placed {Id} at {Rect}", obj.Id, rect);
            return true;
        }

        logger.LogWarning("Не удалось поставить объект {Id} (размер {Size}) за {Attempts} попытки",
            obj.Id, obj.Size, PLACE_ATTEMPTS);

        return false;
    }

    public void SpeedUp()
    {
        var speedMod = SpeedMod * 0.5;
        SpeedMod = speedMod < 0.05 ? 0.05 : speedMod;
    }

    public void SlowDown()
    {
        var speedMod = SpeedMod * 2;
        SpeedMod = speedMod > 50 ? 50 : speedMod;
    }

    public void ResetSpeed()
    {
        SpeedMod = 1.0;
    }
}
