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
    ViewPreferences viewPreferences,
    HumanFactory humanFactory,
    ObstacleFactory obstacleFactory,
    BuildingFactory buildingFactory) : BackgroundService, IWorldHost
{
    /// <summary>
    /// Самый медленный темп: в 16 раз медленнее реального времени (1 тик = 16/60 с мира).
    /// Ниже смысла нет — прогулка занимала бы часы.
    /// </summary>
    public const double MIN_SPEED = 1.0 / 16;

    /// <summary>
    /// Самый быстрый темп: в 1024 раза быстрее реального времени (сутки за 84 секунды).
    ///
    /// Таймер не пытается оттикать 61 440 тиков в секунду по одному: на таком темпе
    /// проход потока мира натикает столько тиков, сколько успеет за
    /// <see cref="PUMP_BUDGET_MILLISECONDS"/> (см. <see cref="Pump"/>). Если устройство
    /// медленнее — мир честно отстаёт от расписания, и это видно в панели («Тик: N/с»
    /// против номинальных 1024×60). Иначе кнопка «быстрее» молча перестала бы что-то менять.
    /// </summary>
    public const double MAX_SPEED = 1024.0;

    /// <summary>Во сколько раз мир быстрее реального времени: 1 — как в жизни.</summary>
    private double _speed = 1.0;

    /// <summary>Тиков в секунду реального времени при текущем темпе.</summary>
    private double TicksPerSecond => World.TICKS_PER_SECOND * _speed;

    /// <summary>
    /// Период пробуждения потока мира. На ×1 это 16.7 мс (60 тиков в секунду), на большом
    /// темпе — 4 мс: тогда за один проход надо натикать несколько тиков (на ×1024 — сотни).
    /// Ниже 4 мс таймер не опускаем: его точность на телефоне хуже, и проснуться
    /// 60 000 раз в секунду всё равно не выйдет.
    /// </summary>
    private const double MIN_INTERVAL_MILLISECONDS = 4;

    /// <summary>Самый медленный темп (×1/16) — одно пробуждение раз в четверть секунды.</summary>
    private const double MAX_INTERVAL_MILLISECONDS = 250;

    private double Interval => Math.Clamp(1000.0 / TicksPerSecond, MIN_INTERVAL_MILLISECONDS, MAX_INTERVAL_MILLISECONDS);

    /// <summary>
    /// Сколько тиков можно копить «в долг»: четверть секунды реального времени. Без потолка
    /// после подвисания (сборка мусора, переключение задачи) мир бросался бы догонять
    /// расписание тысячами тиков подряд и висел бы ещё дольше.
    /// </summary>
    private const double MAX_DEBT_SECONDS = 0.25;

    /// <summary>
    /// Сколько миллисекунд за один проход разрешено тикать миру. Это не экономия,
    /// а вежливость: на ×1024 тиков нужно столько, что без потолка поток мира
    /// не отдавал бы управление ни рендеру, ни панели, ни остановке хоста.
    /// </summary>
    private const double PUMP_BUDGET_MILLISECONDS = 12;

    /// <summary>Потолок числа тиков за проход (на случай крайне дешёвого тика).</summary>
    private const int MAX_TICKS_PER_PUMP = 2000;

    private readonly Stopwatch _realWatch = Stopwatch.StartNew();

    /// <summary>Сколько тиков «по расписанию» уже накопилось и ещё не оттикано.</summary>
    private double _tickDebt;

    /// <summary>Момент прошлого прохода в секундах — по нему считается долг по тикам.</summary>
    private double _lastPumpSeconds;

    private bool _isPaused = false;
    private int _selectedIndex = -1;

    /// <summary>Показ поменялся — надо пересобрать снапшот даже на паузе.</summary>
    private volatile bool _viewDirty;

    // --- замеры частоты тиков ------------------------------------------------

    /// <summary>
    /// Сколько последних тиков помним для статистики.
    ///
    /// Зачем вообще: шаг жителя — фиксированное расстояние за тик, поэтому «жители
    /// замедляются и ускоряются все одновременно» — это всегда про частоту тиков.
    /// Без этого числа с телефона нельзя понять, виноват тик или отрисовка.
    /// </summary>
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

    /// <summary>
    /// Во сколько раз мир быстрее реального времени. Сеттер нужен замерам
    /// (<c>--live --speed=1024</c>) и тестам: кнопки меняют темп вдвое и до нужного
    /// значения доходят десятью нажатиями.
    /// </summary>
    public double SpeedMultiplier
    {
        get => _speed;
        set => _speed = Math.Clamp(value, MIN_SPEED, MAX_SPEED);
    }

    public bool PathsVisible
    {
        get => viewPreferences.PathsVisible;
        set
        {
            if (viewPreferences.PathsVisible == value)
                return;

            viewPreferences.PathsVisible = value;

            // снапшот пересоберёт поток мира (см. ExecuteAsync): на паузе тиков нет,
            // и без этого на экране остались бы старые линии
            _viewDirty = true;
        }
    }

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
            Скорость: {_speed:0.##}× ({TicksPerSecond:0} тиков/с, шаг {Interval:0.#} мс)
            Время: {world.ClockText} ({(world.IsNight ? "ночь" : "день")})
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

            // сравнивать надо с периодом ПРИ ТЕКУЩЕМ ТЕМПЕ: на ×1024 тик должен
            // укладываться в 0.016 мс, а не в 16.7 — иначе строка врёт «всё хорошо»
            var period = 1000.0 / TicksPerSecond;
            var late = 0;

            for (int i = 0; i < _tickFilled; ++i)
            {
                if (_tickMs[i] > period)
                    ++late;
            }

            return $"Тик: {_ticksPerSecond}/с, медиана {Percentile(0.5):0.00} мс,"
                + $" p99 {_tickMsP99:0.00}, макс {_tickMsMax:0.00}"
                + $" (дольше {period:0.00} мс: {late} из {_tickFilled})";
        }
    }

    /// <summary>Записать цену тика (среднюю по проходу) и раз в секунду пересчитать сводку.</summary>
    private void AccountTick(double milliseconds, int ticks)
    {
        _tickMs[_tickIndex] = milliseconds;
        _tickIndex = (_tickIndex + 1) % TICK_SAMPLES;

        if (_tickFilled < TICK_SAMPLES)
            ++_tickFilled;

        _ticksSinceMark += ticks;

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

        // расстановка мира занимает секунды (на большой карте — десятки): без этой строки
        // первый же проход счёл бы всё это время «долгом» и бросился догонять расписание
        _lastPumpSeconds = _realWatch.Elapsed.TotalSeconds;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Interval));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            Pump();

            if (_isPaused && _viewDirty)
            {
                _viewDirty = false;
                cache.Refresh();
            }

            timer.Period = TimeSpan.FromMilliseconds(Interval);
        }
    }

    /// <summary>
    /// Один проход потока мира: натикать столько тиков, сколько набежало реального времени
    /// по расписанию (<see cref="TicksPerSecond"/>). Долг по тикам считается по настоящим
    /// часам, а не по периоду таймера: таймер на телефоне просыпается с дрожью, и без этого
    /// мир на ×1 то отставал бы, то догонял.
    ///
    /// На ×1024 за проход нужно ~250 тиков, и это больше, чем успевает 2-ядерный телефон.
    /// Поэтому у прохода есть бюджет по времени: не успели — остаток долга переносится,
    /// а превышение — отбрасывается (мир отстаёт, но не висит).
    /// </summary>
    private void Pump()
    {
        var now = _realWatch.Elapsed.TotalSeconds;
        var elapsed = Math.Min(Math.Max(0, now - _lastPumpSeconds), MAX_DEBT_SECONDS);
        _lastPumpSeconds = now;

        if (_isPaused)
        {
            _tickDebt = 0;
            return;
        }

        _viewDirty = false;   // тик и так пересоберёт снапшот в конце

        var rate = TicksPerSecond;

        _tickDebt = Math.Min(_tickDebt + elapsed * rate, rate * MAX_DEBT_SECONDS + 1);

        var ticks = 0;

        _tickWatch.Restart();

        while (_tickDebt >= 1 && ticks < MAX_TICKS_PER_PUMP)
        {
            world.Tick();
            _tickDebt -= 1;
            ++ticks;

            if (_tickWatch.Elapsed.TotalMilliseconds >= PUMP_BUDGET_MILLISECONDS)
                break;
        }

        _tickWatch.Stop();

        if (ticks > 0)
            AccountTick(_tickWatch.Elapsed.TotalMilliseconds / ticks, ticks);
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

            // дерево — это два объекта: крона (только что поставлена) и ствол в её центре.
            // Ствол стоит внутри кроны, поэтому пересекаться ему можно только с ней.
            if (item.Kind == ObstacleKind.Forest && item.Trunk.Width > 0 && item.Trunk.Height > 0)
            {
                var trunk = obstacleFactory.BuildTrunk(item.Trunk, item.Bounds);

                if (map.TryPlaceShape(trunk.Id, item.Trunk, [item.Trunk], [obstacle.Id]))
                {
                    world.AddObject(trunk);
                    parts++;
                    counts[ObstacleKind.Trunk] = counts.GetValueOrDefault(ObstacleKind.Trunk) + 1;
                }
                else
                    logger.LogDebug("Не удалось поставить ствол в крону {Crown}, дерево без ствола", item.Bounds);
            }
        }

        _landscapeInfo = DescribeLandscape(counts, parts);
    }

    private static string DescribeLandscape(Dictionary<ObstacleKind, int> counts, int parts)
    {
        var text = new StringBuilder();

        text.Append(counts.Values.Sum()).Append(" объектов (").Append(parts).Append(" плит): ");

        text.Append("деревьев ").Append(counts.GetValueOrDefault(ObstacleKind.Forest));
        text.Append(", камней ").Append(counts.GetValueOrDefault(ObstacleKind.Rock));
        text.Append(", озёр ").Append(counts.GetValueOrDefault(ObstacleKind.Lake));
        text.Append(", рек ").Append(counts.GetValueOrDefault(ObstacleKind.River));

        return text.ToString();
    }

    /// <summary>
    /// Сколько раз пробуем поставить объект, прежде чем сдаться.
    ///
    /// Было 3 — для пустой карты хватало, а в плотном мире (большое озеро и густой лес
    /// на маленькой карте) дом 10×10 м с трёх случайных попыток не находил свободного
    /// места, и в мире не оставалось ни одного жителя.
    /// </summary>
    private const int PLACE_ATTEMPTS = 12;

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

    public void SpeedUp() => _speed = Math.Min(_speed * 2, MAX_SPEED);

    public void SlowDown() => _speed = Math.Max(_speed / 2, MIN_SPEED);

    public void ResetSpeed() => _speed = 1.0;
}
