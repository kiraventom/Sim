using System;
using System.Collections.Generic;
using System.Linq;
using Sim.Geometry;
using Sim.Model.Objects.Buildings;
using Sim.Utils;

namespace Sim.Model.Objects;

/// <summary>
/// Чем занят житель. От этого зависят потребности: у воды жажда падает, на отдыхе и во сне
/// восстанавливается усталость, а пока идёт — усталость копится (см. <see cref="Needs"/>).
/// </summary>
internal enum HumanActivity
{
    Walking,
    Resting,
    Drinking,
    Sleeping,
}

internal abstract class HumanTask(World world, Map map)
{
    protected World World { get; } = world;
    protected Map Map { get; } = map;

    /// <summary>Что житель делает — это и показывается в панели деталей.</summary>
    public abstract string Title { get; }

    /// <summary>Чем занят по существу: идёт / отдыхает / пьёт / спит.</summary>
    public virtual HumanActivity Activity => HumanActivity.Walking;

    public abstract Point GetTargetPoint(Human human);

    /// <summary>
    /// Задача выполнена. По умолчанию — житель дошёл до её точки. Отдых и сон — исключения:
    /// их точка совпадает с текущей, а задача кончается по времени.
    /// </summary>
    public virtual bool IsDone(Human human) => CMP.Equals(Map[human.Id].Pos, GetTargetPoint(human));

    /// <summary>Рядом ли свой дом: тогда отдыхать и спать житель идёт домой, а не где попало.</summary>
    protected bool HomeIsNear(Human human) =>
        !human.Homeless
        && World.Settings.MetersOf((Map[human.House.Id].Pos - Map[human.Id].Pos).Length) <= HOME_RANGE_METERS;

    /// <summary>Дом ближе этого — идти к нему, а не отдыхать/спать на месте.</summary>
    public const double HOME_RANGE_METERS = 30;

    /// <summary>Житель уже вплотную к дому: можно заходить внутрь.</summary>
    protected bool IsNearHouse(Human human)
    {
        var houseRect = Map[human.House.Id];
        var humanRect = Map[human.Id];

        var humanRadius = Math.Sqrt(Math.Pow(humanRect.Width / 2, 2) + Math.Pow(humanRect.Height / 2, 2));
        var houseRadius = Math.Sqrt(Math.Pow(houseRect.Width / 2, 2) + Math.Pow(houseRect.Height / 2, 2));
        var minDist = (humanRadius + houseRadius) * 1.1;

        return (humanRect.Pos - houseRect.Pos).Length <= minDist;
    }
}

internal class WanderTask(World world, Map map) : HumanTask(world, map)
{
    private Point? _point;

    public override string Title => "гуляет";

    public override Point GetTargetPoint(Human human)
    {
        if (!human.IsOutside)
            human.Leave();

        return _point ??= Map.RandomFreeRectForPath(human.Size).Pos;
    }
}

/// <summary>
/// Дневной отдых: житель останавливается на 30 минут. Если свой дом близко
/// (<see cref="HumanTask.HOME_RANGE_METERS"/>), он идёт домой и отдыхает внутри; если дома
/// нет — идёт под дерево, как и на ночной сон (место там выбирает <see cref="World.CrownBedPoint"/>);
/// если дом есть, но далеко — останавливается там, где был.
/// </summary>
internal class RestTask(World world, Map map) : HumanTask(world, map)
{
    /// <summary>Текущий слой усталости ниже этого — считаем, что отдохнул (чтобы не ловить ноль вечно).</summary>
    private const double DONE_CURRENT = 0.005;

    private bool _atHome;
    private bool _underCrown;
    private bool _resting;
    private bool _crownSearched;
    private Point? _crown;

    public override string Title =>
        _atHome ? "отдыхает дома" : _underCrown ? "отдыхает под деревом" : _resting ? "отдыхает" : "идёт отдыхать";

    public override HumanActivity Activity => _resting ? HumanActivity.Resting : HumanActivity.Walking;

    public override Point GetTargetPoint(Human human)
    {
        var pos = Map[human.Id].Pos;
        _atHome = HomeIsNear(human);
        _underCrown = false;

        // без дома отдыхаем под кроной — там же, где и спим: своего угла нет, а под деревом
        // не льёт и не печёт. Крона проходима насквозь, непроходим только ствол.
        if (human.Homeless)
        {
            if (!_crownSearched)
            {
                _crownSearched = true;
                _crown = World.CrownBedPoint(pos, human.Id);
            }

            // леса на карте нет — отдыхаем где стоим, иначе житель ушёл бы в никуда
            if (_crown is not Point crown || crown.IsInvalid())
            {
                _resting = true;
                return pos;
            }

            _resting = CMP.Equals(pos, crown);
            _underCrown = _resting;
            return crown;
        }

        // дом далеко — отдыхаем на месте: это и есть «остановиться в случайном месте»
        if (!_atHome)
        {
            _resting = true;
            return pos;
        }

        if (!human.IsOutside)
        {
            _resting = true;
            return pos;
        }

        if (!IsNearHouse(human))
        {
            _resting = false;
            return Map[human.House.Id].Pos;
        }

        human.Enter(human.House);
        _resting = true;
        return pos;
    }

    public override bool IsDone(Human human)
    {
        // пока идёт к дому или под дерево — не отдыхает
        if (!_resting)
            return false;

        human.Rest(World.DeltaSeconds);

        // отдыхаем не «положенные полчаса», а пока есть что снимать: текущий слой усталости
        // дошёл до нуля — значит отдохнул. Фиксированный слой отдыхом не снимается вообще,
        // поэтому дольше сидеть незачем.
        if (human.FatigueCurrent > DONE_CURRENT)
            return false;

        // вернулся к делам: чего не доснял — теперь фиксированное, до следующего сна
        human.FixFatigue();

        if (!human.IsOutside)
            human.Leave();

        return true;
    }
}

/// <summary>
/// Ночной сон: 8 часов. Есть дом — житель идёт домой и спит внутри (на карте его не видно).
/// Не дошёл (маршрут не строится, идёт слишком долго) — ночует как бездомный: идёт под дерево
/// (место под кроной выбирает <see cref="World.CrownBedPoint"/>), а если деревьев нет — спит
/// где придётся, но не в воде.
///
/// Считаются только те тики, когда он уже лёг: пока идёт, он не спит. Поэтому прерывание
/// (например, жажда) не «съедает» сон — после водопоя он продолжается с того же места,
/// пока не набежит 8 часов.
/// </summary>
internal class SleepTask(World world, Map map, bool houseUnreachable = false) : HumanTask(world, map)
{
    /// <summary>
    /// Сколько секунд мира житель идёт к своей постели, прежде чем бросить это и лечь где
    /// получится. Дом обычно ближе 100 м (минута-две хода), так что десять минут — это уже
    /// «не дойти»: маршрут не строится или дорогу перекрыли насовсем.
    /// </summary>
    public const double BED_SEARCH_SECONDS = 10 * 60;

    /// <summary>Сколько уже проспал — в секундах (те же грабли, что в <see cref="RestTask"/>).</summary>
    private double _slept;

    /// <summary>Сколько уже идёт к своей постели.</summary>
    private double _toBed;

    private bool _asleep;
    private bool _bedSearched;
    private Point? _bed;

    /// <summary>Идём к своему дому; false — дом недоступен, ночуем где получится.</summary>
    private bool _useHouse = !houseUnreachable;

    public override string Title => _asleep ? "спит" : "идём спать";

    public override HumanActivity Activity => _asleep ? HumanActivity.Sleeping : HumanActivity.Walking;

    public override Point GetTargetPoint(Human human)
    {
        var pos = Map[human.Id].Pos;
        _asleep = false;

        if (_useHouse && !human.Homeless)
        {
            if (!human.IsOutside)
            {
                _asleep = true;
                return pos;
            }

            if (!IsNearHouse(human))
                return Map[human.House.Id].Pos;

            human.Enter(human.House);
            _asleep = true;
            return pos;
        }

        if (!_bedSearched)
        {
            _bedSearched = true;
            _bed = World.CrownBedPoint(pos, human.Id);
        }

        // леса на карте нет — спим где стоим; в воде не спим, сначала выходим на сушу
        if (_bed is not Point bed || bed.IsInvalid())
        {
            var dry = DryGround(pos);

            _asleep = CMP.Equals(pos, dry);
            return dry;
        }

        _asleep = CMP.Equals(pos, bed);
        return bed;
    }

    public override bool IsDone(Human human)
    {
        if (!_asleep)
        {
            // идём к постели слишком долго — значит не дойти: дальше ночуем под кроной
            _toBed += World.DeltaSeconds;

            if (_useHouse && _toBed > BED_SEARCH_SECONDS)
                _useHouse = false;

            return false;
        }

        // засыпание: накопленное за день становится фиксированным, за ночь из него уходит
        // половина шкалы (см. Needs.Sleep)
        human.BeginSleep();

        human.Sleep(World.DeltaSeconds);

        _slept += World.DeltaSeconds;

        if (_slept < Needs.SLEEP_SECONDS)
            return false;

        // проснулся — выходим из дома: дальше день, прогулки и вода
        human.WakeUp();

        if (!human.IsOutside)
            human.Leave();

        return true;
    }

    /// <summary>Сухое место: в воде не спим — выходим на ближайший берег, если он есть рядом.</summary>
    private Point DryGround(Point pos)
    {
        if (!World.Terrain.IsWet(pos))
            return pos;

        var dry = World.Terrain.NearestDryPoint(pos);

        return dry.IsInvalid() ? pos : dry;
    }
}

/// <summary>
/// Водопой: дойти до ближайшей воды (мелководье озера или река) и постоять там 30 секунд,
/// за которые жажда линейно уходит в ноль. После этого житель возвращается к тому делу,
/// которое жажда прервала.
/// </summary>
internal class DrinkTask(World world, Map map) : HumanTask(world, map)
{
    /// <summary>Жажда ниже этого — напился, можно идти дальше.</summary>
    private const double DONE_THIRST = 0.01;

    /// <summary>Сколько уже стоит у воды — в секундах.</summary>
    private double _waited;
    private bool _searched;
    private Point? _water;
    private bool _atWater;

    public override string Title => _atWater ? "пьёт воду" : "идёт к воде";

    public override HumanActivity Activity => _atWater ? HumanActivity.Drinking : HumanActivity.Walking;

    public override Point GetTargetPoint(Human human)
    {
        if (!human.IsOutside)
            human.Leave();

        var pos = Map[human.Id].Pos;

        if (!_searched)
        {
            _searched = true;
            _water = World.NearestWaterPoint(pos);
        }

        // воды на карте нет вовсе — стоим на месте и возвращаемся к делу, а не идём в никуда
        if (_water is not Point water)
        {
            _atWater = true;
            return pos;
        }

        // «у воды» — это стоять в воде, а не попасть пиксель в пиксель в центр клетки:
        // к точке на краю мелководья житель подходил на полшага и не мог встать ровно,
        // поэтому водопой не начинался вовсе, а задача висела вечно
        _atWater = World.Terrain.IsWet(pos);

        return water;
    }

    public override bool IsDone(Human human)
    {
        if (human.Thirst <= DONE_THIRST)
            return true;

        if (!_atWater)
            return false;

        human.Drink(World.DeltaSeconds);

        // страховка: у воды не стоим вечно (30 секунд — это и есть весь водопой)
        _waited += World.DeltaSeconds;

        return _waited > Needs.DRINK_SECONDS;
    }
}

internal class PlanFactory(Map map, World world)
{
    public Plan Build() => new Plan(world, map);
}

/// <summary>
/// План жителя: дневной цикл (прогулки) и стек прерываний (сон, вода, отдых).
///
/// Прерывание не теряет прерванное дело: задача остаётся в очереди/на дне стека вместе
/// со своим состоянием (куда гулять, сколько уже проспал), поэтому после водопоя житель
/// продолжает ровно то, что делал. Именно этого и просили: «вернётся к тому действию,
/// которое он прервал».
/// </summary>
internal class Plan
{
    private const string NoTasks = "плана нет";

    /// <summary>Дневной цикл: прогулки. Отдых, вода и сон — прерывания, их здесь нет.</summary>
    private readonly Queue<HumanTask> _day = [];

    /// <summary>Прерывания: верх стека — то, чем житель занят сейчас.</summary>
    private readonly List<HumanTask> _urgent = [];

    /// <summary>
    /// Свой дом недоступен (маршрут к нему не строится): следующую ночь житель проводит
    /// под кроной, а не бьётся в закрытую дверь до утра.
    /// </summary>
    private bool _houseUnreachable;

    public World World { get; }
    public Map Map { get; }

    public Plan(World world, Map map)
    {
        World = world;
        Map = map;
    }

    /// <summary>Текущая задача — то, что житель делает сейчас.</summary>
    public HumanTask Current => _urgent.Count > 0 ? _urgent[^1] : _day.Count > 0 ? _day.Peek() : null;

    /// <summary>Что житель делает — для панели деталей.</summary>
    public string CurrentTitle => Current?.Title ?? NoTasks;

    /// <summary>Что будет делать после текущего дела.</summary>
    public string NextTitle
    {
        get
        {
            // под прерыванием всегда лежит дневное дело, к нему и вернёмся
            if (_urgent.Count > 0)
                return _day.Count > 0 ? _day.Peek().Title : NoTasks;

            return _day.Skip(1).FirstOrDefault()?.Title ?? NoTasks;
        }
    }

    public HumanActivity CurrentActivity => Current?.Activity ?? HumanActivity.Walking;

    /// <summary>Сейчас укладывается спать — наверху стека задача сна.</summary>
    public bool IsSleeping => _urgent.Count > 0 && _urgent[^1] is SleepTask;

    /// <summary>Задача сна уже есть в стеке (пусть и под отдыхом) — второй не кладём.</summary>
    private bool HasSleep => _urgent.Any(task => task is SleepTask);

    public bool IsDrinking => _urgent.Any(task => task is DrinkTask);
    public bool IsResting => _urgent.Any(task => task is RestTask);

    /// <summary>Ночь: лечь спать (повторно не кладём — житель уже спит или идёт домой).</summary>
    public void Sleep()
    {
        if (HasSleep)
            return;

        _urgent.Add(new SleepTask(World, Map, _houseUnreachable));
    }

    /// <summary>Жажда: пойти к воде (второй водопой поверх первого не нужен).</summary>
    public void Drink()
    {
        if (IsDrinking)
            return;

        _urgent.Add(new DrinkTask(World, Map));
    }

    /// <summary>Усталость: передохнуть. Настоящий сон не перебиваем — он важнее.</summary>
    public void Rest()
    {
        // «спит» — это только настоящий сон (верхом стека). Застрявшая задача сна
        // («идёт спать», а сна нет) отдых не блокирует: иначе один недосып запрещает
        // отдыхать весь следующий день
        if (IsResting || IsDrinking || CurrentActivity == HumanActivity.Sleeping)
            return;

        _urgent.Add(new RestTask(World, Map));
    }

    /// <summary>Выбрасывает текущую (недостижимую) задачу из плана.</summary>
    public void DropTask(Human human)
    {
        // Усталость здесь не фиксируем: брошенный отдых — это не «вернулся к делам», а
        // «не дошёл». Текущий слой снимет следующий отдых; прежняя фиксация превращала
        // вечерние 2 % в вечные 100 %, из которых сон вычитал всего 50 п.п.
        if (Current is SleepTask)
            _houseUnreachable = true;   // до дома не дойти — следующая попытка под кроной

        if (_urgent.Count > 0)
            _urgent.RemoveAt(_urgent.Count - 1);
        else if (_day.Count > 0)
            _day.Dequeue();

        Refill(human);
    }

    public HumanTask GetTask(Human human)
    {
        while (true)
        {
            var current = Current;

            if (current is null)
            {
                Refill(human);
                current = Current;
            }

            if (current is null)
                return null;

            if (!current.IsDone(human))
                return current;

            PopDone(current);
            Refill(human);
        }
    }

    private void PopDone(HumanTask task)
    {
        if (_urgent.Count > 0 && ReferenceEquals(_urgent[^1], task))
            _urgent.RemoveAt(_urgent.Count - 1);
        else if (_day.Count > 0 && ReferenceEquals(_day.Peek(), task))
            _day.Dequeue();

        // сон закончился: день начинается заново, вечерняя прогулка к утру устарела,
        // а «отдых», который сон перекрыл, тоже больше не нужен
        if (task is SleepTask)
        {
            _day.Clear();
            _urgent.RemoveAll(other => other is RestTask);
        }
    }

    /// <summary>
    /// Добрать план: ночью — сон, днём — прогулка. Отдых сюда не входит: он случается
    /// сам, когда накопилась усталость (см. <see cref="Human"/>).
    /// </summary>
    private void Refill(Human human)
    {
        if (_urgent.Count > 0 || _day.Count > 0)
            return;

        if (World.IsNight)
        {
            _urgent.Add(new SleepTask(World, Map, _houseUnreachable));
            return;
        }

        // новый день — новая попытка дойти до своего дома
        _houseUnreachable = false;

        _day.Enqueue(new WanderTask(World, Map));
    }
}

internal class Human : Movable
{
    /// <summary>Имя жителя: выдаётся один раз при рождении и не меняется.</summary>
    public string Name { get; }

    public House House { get; private set; }
    public bool Homeless => House is null;

    public Workplace Job { get; private set; }
    public bool Jobless => Job is null;

    public Building OccupiedBuilding { get; private set; }

    public bool IsOutside => OccupiedBuilding is null;

    private Plan Plan { get; }

    private World World => Plan.World;

    /// <summary>
    /// Потребности жителя: жажда и усталость. Поле называется Vitals, а не Needs, чтобы
    /// статические константы типа (<see cref="Needs.REST_SECONDS"/>) читались без путаницы.
    /// </summary>
    private Needs Vitals { get; } = new();

    /// <summary>Жажда: 0 — не хочет пить, 1 — предел. Для панели и тестов.</summary>
    public double Thirst => Vitals.Thirst;

    /// <summary>Усталость: 0 — отдохнул, 1 — предел. Сумма текущего и фиксированного слоёв.</summary>
    public double Fatigue => Vitals.Fatigue;

    /// <summary>Фиксированная часть усталости: отдыхом не снимается, только сном.</summary>
    public double FatigueFixed => Vitals.FatigueFixed;

    /// <summary>Текущая часть усталости — её и снимает отдых.</summary>
    public double FatigueCurrent => Vitals.FatigueCurrent;

    /// <summary>Чем занят: гуляет, отдыхает, пьёт или спит.</summary>
    public HumanActivity Activity => Plan.CurrentActivity;

    /// <summary>
    /// Что делает сейчас — для панели деталей. Внутри дома видно не только «дома»:
    /// сон и отдых там тоже происходят, и это видно («спит», «отдыхает дома»).
    /// </summary>
    public string CurrentTaskTitle =>
        !IsOutside && Plan.CurrentActivity is not (HumanActivity.Sleeping or HumanActivity.Resting)
            ? "дома"
            : Plan.CurrentTitle;

    /// <summary>Что будет делать следующим шагом.</summary>
    public string NextTaskTitle => Plan.NextTitle;

    /// <summary>
    /// Размер жителя в клетках: на любой карте он один и тот же. Это и есть эталон
    /// линейки мира: сверху человек занимает ~0.5 м ширины, то есть 5 клеток по 10 см
    /// (см. <see cref="WorldSettings.CELL_METERS"/>). От него считаны все остальные размеры:
    /// камень 0.5–1.5 м (5–15 клеток), дерево 6–10 м (60–100), дом 10 м (100).
    /// </summary>
    public const double SIZE_CELLS = 5;

    /// <summary>
    /// Скорость ходьбы в метрах в секунду: 0.9 — прогулка, 1.8 — быстрый шаг. Мир идёт
    /// в реальном времени (1 тик = 1/60 с мира), клетка — 10 см, поэтому шаг за тик
    /// получается 0.15–0.3 клетки: раньше было 1.5–3, то есть 9–18 м/с (54 км/ч).
    /// Скорость в клетках за тик по-прежнему одна на любой размер карты.
    /// </summary>
    private const double SPEED_MIN_MPS = 0.9;
    private const double SPEED_MAX_MPS = 1.8;

    public Human(Plan plan, PathProfiler pathProfiler, PathPlanner pathPlanner, TerrainGrid terrain, int id, string name, WorldSettings settings)
        : base(pathProfiler, pathPlanner, terrain, id, settings.CellsSize(SIZE_CELLS))
    {
        Plan = plan;
        Name = name;

        Speed = RND.Double(settings.CellsPerTick(SPEED_MIN_MPS), settings.CellsPerTick(SPEED_MAX_MPS));
    }

    /// <summary>
    /// Потребности и переходы планов — каждый тик, до шага (зовёт <see cref="World.Tick"/>).
    /// </summary>
    internal void UpdateState(double seconds)
    {
        Vitals.Grow(seconds, Plan.CurrentActivity == HumanActivity.Sleeping);
        SipOnTheWay(seconds);
        Interrupt(seconds);
    }

    /// <summary>
    /// Житель оказался в воде по другому делу — переходит реку или бредёт по кромке озера:
    /// пьёт попутно. Освежает, но не до конца: ниже <see cref="Needs.WADE_THIRST_FLOOR"/>
    /// жажда так не падает, совсем напиться можно только на водопое.
    ///
    /// Отдельная задача «пойти к воде» для этого не нужна: вода сама попадается по пути,
    /// и раньше житель из неё выходил таким же жаждущим, каким зашёл.
    /// </summary>
    private void SipOnTheWay(double seconds)
    {
        if (Plan.CurrentActivity == HumanActivity.Drinking)
            return;

        if (Terrain.IsWet(Plan.Map[Id].Pos))
            Vitals.Sip(seconds);
    }

    /// <summary>
    /// «Пора бросить текущее дело»: ночь, жажда, усталость. Каждое такое дело кладётся
    /// в стек плана, поэтому прерванное не теряется — после водопоя житель продолжает
    /// прогулку или сон с того же места.
    /// </summary>
    private void Interrupt(double seconds)
    {
        var activity = Plan.CurrentActivity;

        // ночь: спать. Воду даём допить (30 секунд), иначе житель бросит водопой на полпути
        if (World.IsNight && !Plan.IsSleeping && activity != HumanActivity.Drinking)
        {
            Plan.Sleep();
            ResetPath();
            return;
        }

        // жажда: чем выше, тем выше шанс прервать план и пойти к воде
        if (activity != HumanActivity.Drinking && !Plan.IsDrinking && Needs.Roll(Vitals.Thirst, seconds))
        {
            Plan.Drink();
            ResetPath();
            return;
        }

        // усталость: днём можно прерваться на отдых; ночью отдых — это и так сон
        if (!World.IsNight && activity == HumanActivity.Walking && !Plan.IsDrinking
            && Needs.Roll(Vitals.Fatigue, seconds))
        {
            Plan.Rest();
            ResetPath();
        }
    }

    /// <summary>Пить (зовёт <see cref="DrinkTask"/>, пока житель стоит у воды).</summary>
    internal void Drink(double seconds) => Vitals.Drink(seconds);

    /// <summary>Пройти <paramref name="meters"/> метров — столько усталости и накопится (см. <see cref="Needs.Walk"/>).</summary>
    internal void Walked(double meters) => Vitals.Walk(meters, Vitals.Thirst);

    /// <summary>Отдыхать: снимает ТЕКУЩИЙ слой усталости (зовёт <see cref="RestTask"/>).</summary>
    internal void Rest(double seconds) => Vitals.Rest(seconds);

    /// <summary>Вернулся к делам: неснятая усталость становится фиксированной (зовёт <see cref="RestTask"/>).</summary>
    internal void FixFatigue() => Vitals.Fix();

    /// <summary>Заснуть: накопленное фиксируется, сон снимает до 50 п.п. шкалы (зовёт <see cref="SleepTask"/>).</summary>
    internal void BeginSleep() => Vitals.BeginSleep();

    /// <summary>Спать (зовёт <see cref="SleepTask"/>): половина шкалы уходит по часам.</summary>
    internal void Sleep(double seconds) => Vitals.Sleep(seconds);

    /// <summary>Проснуться (зовёт <see cref="SleepTask"/>).</summary>
    internal void WakeUp() => Vitals.WakeUp();

    /// <summary>Тестовый крючок: сразу поставить жажду и текущую усталость (нужно --probe).</summary>
    internal void SetNeeds(double thirst, double fatigue) => Vitals.Set(thirst, fatigue);

    /// <summary>Тестовый крючок: поставить жажду и оба слоя усталости (нужно --probe).</summary>
    internal void SetLayers(double thirst, double fixedFatigue, double currentFatigue) =>
        Vitals.SetLayers(thirst, fixedFatigue, currentFatigue);

    public bool AssignHouse(House house, bool force = false)
    {
        if (IsSemaphoreSet())
            return true;

        using (_ = Semaphore())
        {
            if (House is not null)
            {
                if (!force)
                    return false;

                House.RemoveOwner();
            }

            House = house;
            return House.AssignOwner(this, force);
        }
    }

    public bool RemoveHouse()
    {
        if (IsSemaphoreSet())
            return true;

        using (_ = Semaphore())
        {
            if (House is null)
                return false;

            House.RemoveOwner();
            House = null;
            return true;
        }
    }

    public bool Enter(Building building)
    {
        if (OccupiedBuilding is not null)
            return false;

        OccupiedBuilding = building;
        return building.AddOccupant(this);
    }

    public bool Leave()
    {
        if (OccupiedBuilding is null)
            return false;

        var occupiedBuilding = OccupiedBuilding;
        OccupiedBuilding = null;
        return occupiedBuilding.RemoveOccupant(this);
    }

    protected override Point GetNewTarget()
    {
        var task = Plan.GetTask(this);
        return task?.GetTargetPoint(this) ?? Point.INVALID;
    }

    protected override void OnPathBuildFailed() => Plan.DropTask(this);
}
