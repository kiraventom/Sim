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
    PathPlanner planner) : BackgroundService, IWorldHost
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
    private double _speed = Math.Clamp(settings.StartSpeed, MIN_SPEED, MAX_SPEED);

    /// <summary>
    /// С какой частоты темп начинает расти длиной шага, а не числом тиков.
    ///
    /// Зачем: выше этого числа тиков в секунду мир уже не влезает в ядро. Замерено
    /// на телефоне: тик стоит 0.17 мс, то есть потолок ~5 700 тиков/с (×95 из ×256),
    /// а на ×512 и ×1024 кнопка не меняла ничего. Поэтому тиков остаётся столько,
    /// сколько железо тянет с запасом, а остальной темп уходит в шаг мира:
    /// `dt = темп / частота` (см. <see cref="DeltaSeconds"/>).
    /// </summary>
    public const double TICK_CEILING = 240;

    /// <summary>
    /// Выше этого темпа маршруты не строятся: прогулка в мире длится секунды мира,
    /// а тик — уже секунды сам по себе, маршрут устаревает быстрее, чем считается
    /// (см. <see cref="PathPlanner.Enabled"/>).
    /// </summary>
    private const double PATH_SPEED_LIMIT = 128;

    /// <summary>Тиков в секунду реального времени: не больше <see cref="TICK_CEILING"/>.</summary>
    private double TicksPerSecond => Math.Min(World.TICKS_PER_SECOND * _speed, TICK_CEILING);

    /// <summary>
    /// Сколько секунд мира проходит за один тик: `темп / частоту тиков`.
    /// На ×1 это те же 1/60; на ×256 (при потолке 240) — 1.07 с; на ×1024 — 4.27 с.
    /// </summary>
    public double DeltaSeconds => _speed / TicksPerSecond;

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

    /// <summary>
    /// Выбранный объект по id. Именно id, а не номер в списке: ветки не стоят на карте
    /// и в список выбора не входят (<see cref="IdContainer.NewTransientId"/>), но тапом
    /// их выбирают — и панель должна показать, откуда ветка и чья она.
    /// </summary>
    private int _selectedId = -1;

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

    /// <summary>
    /// Что поток поиска маршрутов сделал за последнюю секунду.
    ///
    /// Без этого с устройства не понять, что мир упирается не в тик, а в планирование:
    /// на высоких темпах прогулки в мире идут чаще, и очередь поиска растёт со скоростью мира.
    /// </summary>
    private PathPlanner.Rates _planner;

    private readonly LandscapeGenerator _landscape = new(settings);
    private readonly List<int> _waterIds = [];
    private string _landscapeInfo = "—";

    public SizeI WorldSize => new SizeI(settings.MapWidth, settings.MapHeight);

    public int SelectedObjectId => _selectedId;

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
        set
        {
            _speed = Math.Clamp(value, MIN_SPEED, MAX_SPEED);
            SyncPlanner();
        }
    }

    /// <summary>
    /// Сказать планировщику, строить ли маршруты при текущем темпе: выше
    /// <see cref="PATH_SPEED_LIMIT"/> заявки только мешают — маршрут живёт меньше,
    /// чем считается (см. <see cref="PathPlanner.Enabled"/>).
    /// </summary>
    private void SyncPlanner() => planner.Enabled = _speed <= PATH_SPEED_LIMIT;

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

    public void SelectNextObject() => StepSelection(+1);

    public void SelectPrevObject() => StepSelection(-1);

    /// <summary>
    /// Шаг по списку выбора (клавиши N/Shift+N на десктопе). Если выбран объект не из списка
    /// (ветка, которую выбрали тапом), шаг начинается с начала или с конца.
    /// </summary>
    private void StepSelection(int delta)
    {
        var ids = idContainer.Ids;

        if (ids.Count == 0)
            return;

        var index = -1;

        for (int i = 0; i < ids.Count; ++i)
        {
            if (ids[i] != _selectedId)
                continue;

            index = i;
            break;
        }

        index = index < 0
            ? (delta > 0 ? 0 : ids.Count - 1)
            : (index + delta + ids.Count) % ids.Count;

        SetSelection(ids[index]);
    }

    private void SetSelection(int id)
    {
        _selectedId = id;
        entityBuilder.SelectedObjectId = id;

        // Подсветка связанных объектов едет в снапшоте: на паузе тиков нет, и без этого
        // она появилась бы только со следующего тика (см. ExecuteAsync)
        _viewDirty = true;
    }

    /// <summary>
    /// Выбор по id — то, что нужно тапу по карте: раньше единственным способом было
    /// прокручивать «следующий/предыдущий» до нужного id.
    ///
    /// Ветки живут вне карты (см. <see cref="Sim.Model.Objects.Branch"/>), поэтому проверяются
    /// отдельно: без этого тап по ветке снимал бы выбор, а панель показывала «NULL».
    /// </summary>
    public bool SelectObject(int id)
    {
        if (id < 0 || !world.Objects.ContainsKey(id) && world.FindBranch(id) is null)
        {
            SetSelection(-1);
            return false;
        }

        SetSelection(id);
        return true;
    }

    public void UnselectObject() => SetSelection(-1);

    public string GetInfo(int id) => infoBuilder.Build(id);

    public string GetWorldInfo()
    {
        // Ленивых считаем здесь, а не в шаблоне: строка в панели и так длинная,
        // а по числу видно, почему часть жителей не трясёт деревья (см. Perks)
        var humans = world.Objects.Values.OfType<Human>().ToList();
        var lazy = humans.Count(human => human.IsLazy);

        return
            $"""
            Пауза: {_isPaused}
            Скорость: {_speed:0.##}× ({TicksPerSecond:0} тиков/с, шаг мира {DeltaSeconds:0.###} с, будильник {Interval:0.#} мс)
            Время: {world.ClockText} ({(world.IsNight ? "ночь" : "день")})
            {TickInfo}
            {PlannerInfo}
            Карта: {settings.MapWidth}×{settings.MapHeight} клеток
            Жителей: {humans.Count}, из них ленивых {lazy}
            Ветки: на земле {world.BranchesOnGround}, упало за всё время {world.BranchesDropped}, шалашей {world.Huts.Count}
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
            // реальный темп мира — это тики × шаг мира, а не одни тики: выше потолка
            // частота постоянна, и весь прирост темпа идёт в шаг
            var realSpeed = _ticksPerSecond * DeltaSeconds;
            var late = 0;

            for (int i = 0; i < _tickFilled; ++i)
            {
                if (_tickMs[i] > period)
                    ++late;
            }

            // сколько ядра забирает сам мир: тиков/с × цена тика. До потолка это
            // «влезает или нет», после — главный показатель здоровья модели
            var load = _ticksPerSecond * Percentile(0.5) / 10.0;

            return $"Тик: {_ticksPerSecond}/с из {TicksPerSecond:0} (мир ×{realSpeed:0.#} из ×{_speed:0.##}),"
                + $" медиана {Percentile(0.5):0.00} мс, загрузка мира {load:0} %"
                + $" (дольше {period:0.00} мс: {late} из {_tickFilled})";
        }
    }

    /// <summary>
    /// Что делает поток поиска маршрутов.
    ///
    /// На больших темпах спрос на маршруты растёт вместе со скоростью мира: каждая
    /// прогулка требует нового маршрута, а поток поиска один. Поэтому «мир не поспевает»
    /// бывает двух видов — дорогой тик (<see cref="TickInfo"/>) и захлёбнувшийся поиск
    /// (эта строка). Без них с телефона видна только цифра тиков и ничего не понятно.
    /// </summary>
    public string PlannerInfo
    {
        get
        {
            if (!planner.Enabled)
                return $"Поиск: выключен на этом темпе (свыше ×{PATH_SPEED_LIMIT:0}), жители идут прямым шагом";

            if (_planner.SearchesPerSecond <= 0 && _planner.RequestsPerSecond <= 0)
                return "Поиск: — (ещё не мерил)";

            // Коротко: в панели на телефоне строка переносится на 3–4 строки, длинные
            // подписи читать невозможно. Разница «заявок» и «поисков» — и есть разница
            // «сколько просят» и «сколько успевают».
            return $"Поиск: заявок {_planner.RequestsPerSecond:0}/с, поисков {_planner.SearchesPerSecond:0}/с"
                + $" по {_planner.AverageSearchMilliseconds:0.0} мс, загрузка {_planner.LoadPercent:0} %,"
                + $" очередь {_planner.Queued}";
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

        // поток поиска меряется тем же тактом: иначе две строки врут в разные окна
        _planner = planner.TakeRates();

        logger.LogDebug(
            "Тик: {Rate}/с из {Nominal:0} (мир ×{Real:0.#} из ×{Speed:0.##}), медиана {P50:0.00} мс, p99 {P99:0.00}, макс {Max:0.00};"
            + " поиск: заявок {Req:0}/с, в работу {Enq:0}/с, поисков {Sear:0}/с по {SearchMs:0.0} мс,"
            + " загрузка {Load:0} %, в очереди {Queued}",
            _ticksPerSecond, TicksPerSecond, _ticksPerSecond * DeltaSeconds, _speed,
            Percentile(0.5), _tickMsP99, _tickMsMax,
            _planner.RequestsPerSecond, _planner.EnqueuedPerSecond, _planner.SearchesPerSecond,
            _planner.AverageSearchMilliseconds, _planner.LoadPercent, _planner.Queued);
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

        SyncPlanner();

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
            world.Tick(DeltaSeconds);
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
    /// Порядок важен: сначала ландшафт, по нему — сетка проходимости (нужна, чтобы жители
    /// не появлялись в глубине озера или в камне), и только после этого жители.
    ///
    /// Режим генерации один: домов мир не ставит, жители гуляют и ночуют под кроной
    /// (см. <see cref="Sim.Model.WorldSettings"/>).
    /// </summary>
    private void PlaceObjects()
    {
        PlaceObstacles();

        terrain.Build();
        map.CanStand = terrain.IsPassable;

        PlaceResidents();

        // Последним: сюда лезут ветки, а все броски RND при расстановке мира (ландшафт,
        // жители) должны остаться в прежнем порядке (см. World.PutInitialBranches)
        PlaceInitialBranches();

        entityBuilder.SelectedObjectId = -1;
        entityBuilder.WorldReady = true;

        logger.LogInformation("Карта {Width}x{Height}, местность: {Landscape}", settings.MapWidth, settings.MapHeight, _landscapeInfo);
    }

    /// <summary>
    /// Ветки под деревьями — то, что лежало в лесу до прихода людей
    /// (см. <see cref="World.PutInitialBranches"/>). Без них первый час мира уходит на тряску.
    /// </summary>
    private void PlaceInitialBranches()
    {
        var placed = world.PutInitialBranches(World.INITIAL_BRANCH_SHARE);

        logger.LogInformation("Ветки под деревьями: {Placed} на {Trees} деревьев", placed, world.Trees.Count);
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
    /// Жители мира. Домов нет: житель гуляет, отдыхает и спит под кроной (см. <see cref="Human"/>),
    /// так что ставить на карту нужно только его самого.
    /// </summary>
    private void PlaceResidents()
    {
        var humans = 0;

        for (int i = 0; i < settings.HumansCount; ++i)
        {
            if (Place(humanFactory.Build()))
                ++humans;
        }

        // Раньше единственным следом неудачной расстановки были LogError в файле: если
        // жители не вставали, мир выглядел пустым, и понять это из UI было нельзя.
        if (humans < settings.HumansCount)
            logger.LogWarning("Жители: поставлено {Placed} из {Requested}",
                humans, settings.HumansCount);
        else
            logger.LogInformation("Жители: поставлено {Placed} из {Requested}",
                humans, settings.HumansCount);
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
        _speed = Math.Min(_speed * 2, MAX_SPEED);
        SyncPlanner();
    }

    public void SlowDown()
    {
        _speed = Math.Max(_speed / 2, MIN_SPEED);
        SyncPlanner();
    }

    public void ResetSpeed()
    {
        _speed = 1.0;
        SyncPlanner();
    }
}
