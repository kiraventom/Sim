using System;
using System.Collections.Generic;
using System.Linq;
using Sim.Geometry;
using Sim.Model.Objects.Buildings;
using Sim.Utils;

namespace Sim.Model.Objects;

internal abstract class HumanTask(World world, Map map)
{
    protected World World { get; } = world;
    protected Map Map { get; } = map;

    /// <summary>Что житель делает — это и показывается в панели деталей.</summary>
    public abstract string Title { get; }

    public abstract Point GetTargetPoint(Human human);

    /// <summary>
    /// Задача выполнена. По умолчанию — житель дошёл до её точки. Отдых дома — исключение:
    /// его точка совпадает с текущей, а задача кончается по времени.
    /// </summary>
    public virtual bool IsDone(Human human) => CMP.Equals(Map[human.Id].Pos, GetTargetPoint(human));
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

internal class MoveTask(World world, Map map, Point point) : HumanTask(world, map)
{
    public override string Title => "идёт в точку";

    public override Point GetTargetPoint(Human human)
    {
        if (!human.IsOutside)
            human.Leave();

        return point;
    }
}

internal class EnterHouseTask(World world, Map map) : HumanTask(world, map)
{
    public override string Title => "идёт домой";

    public override Point GetTargetPoint(Human human)
    {
        var houseRect = Map[human.House.Id];
        var humanRect = Map[human.Id];
        var housePos = houseRect.Pos;
        var humanPos = humanRect.Pos;
        var dir = humanPos - housePos;
        var dist = dir.Length;

        var humanRadius = Math.Sqrt(Math.Pow(humanRect.Width / 2, 2) + Math.Pow(humanRect.Height / 2, 2));
        var houseRadius = Math.Sqrt(Math.Pow(houseRect.Width / 2, 2) + Math.Pow(houseRect.Height / 2, 2));
        var minDist = (humanRadius + houseRadius) * 1.1; 

        if (dist <= minDist)
        {
            human.Enter(human.House);
            return humanPos;
        }

        return housePos;
    }
}

/// <summary>
/// Отдых дома: житель уже вошёл, теперь стоит внутри.
///
/// Раньше этого шага не было, и «дома» жило ноль тиков: <see cref="EnterHouseTask"/>
/// заходил в дом и возвращал текущую точку, план тут же переходил к прогулке, а
/// <see cref="WanderTask"/> в том же вызове делал Leave — житель только отмечался
/// у порога и сразу уходил. Теперь он после входа действительно отдыхает.
///
/// Пока житель отдыхает, его прямоугольник остаётся у стены (внутрь дома он не влезает —
/// дом непроходим), а на карте его не видно: <c>EntityBuilder</c> рисует только тех,
/// кто снаружи.
/// </summary>
internal class RestHomeTask(World world, Map map) : HumanTask(world, map)
{
    /// <summary>Сколько тиков житель отдыхает дома.</summary>
    private const int REST_TICKS = 10 * Sim.Model.World.TICKS_PER_SECOND;

    private int _rested;

    public override string Title => "дома";

    public override Point GetTargetPoint(Human human) => Map[human.Id].Pos;

    public override bool IsDone(Human human)
    {
        // оказался снаружи (например, дому некуда было его пустить) — заводим обратно,
        // а не стоим у стены весь отдых
        if (human.IsOutside)
            human.Enter(human.House);

        return ++_rested > REST_TICKS;
    }
}

internal class PlanFactory(Map map, World world)
{
    public Plan Build() => new Plan(world, map);
}

internal class Plan
{
    private readonly Queue<HumanTask> _tasks = [];

    public World World { get; }
    public Map Map { get; }

    public Plan(World world, Map map)
    {
        World = world;
        Map = map;
    }

    /// <summary>Текущая задача плана — то, что житель делает сейчас.</summary>
    public string CurrentTitle => _tasks.Count > 0 ? _tasks.Peek().Title : NoTasks;

    /// <summary>Следующая задача по плану: жители живут циклами «погулять — домой».</summary>
    public string NextTitle => _tasks.Skip(1).FirstOrDefault()?.Title ?? NoTasks;

    private const string NoTasks = "плана нет";

    /// <summary>Выбрасывает текущую (недостижимую) задачу из плана.</summary>
    public void DropTask(Human human)
    {
        if (_tasks.Count > 0)
            _tasks.Dequeue();

        EnsureTasks(human);
    }

    public HumanTask GetTask(Human human)
    {
        EnsureTasks(human);

        // выполняемые задачи выкидываем пачкой: пока житель стоял дома, могли кончиться
        // сразу две (отдых и прогулка), и одной проверки на вызов не хватало
        while (_tasks.Peek().IsDone(human))
        {
            _tasks.Dequeue();
            EnsureTasks(human);
        }

        return _tasks.Peek();
    }

    private void EnsureTasks(Human human)
    {
        if (_tasks.Count == 0)
            RefillTasks(human);
    }

    /// <summary>
    /// Цикл «погулять — домой — отдохнуть». Бездомному (в «обычном» мире домов нет)
    /// достаются только прогулки: иначе план вёл бы его в несуществующий дом.
    /// </summary>
    private void RefillTasks(Human human)
    {
        _tasks.Enqueue(new WanderTask(World, Map));

        if (human.Homeless)
            return;

        _tasks.Enqueue(new EnterHouseTask(World, Map));
        _tasks.Enqueue(new RestHomeTask(World, Map));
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

    /// <summary>Что делает сейчас — для панели деталей.</summary>
    public string CurrentTaskTitle => IsOutside ? Plan.CurrentTitle : "дома";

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
        return task.GetTargetPoint(this);
    }

    protected override void OnPathBuildFailed() => Plan.DropTask(this);
}
