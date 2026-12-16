using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using Sim.Geometry;
using Sim.Model.Objects.Buildings;
using Sim.Model.Objects.Obstacles;
using Sim.Utils;

namespace Sim.Model.Objects;

/// <summary>
/// Чем занят житель. От этого зависят потребности: у воды жажда падает, на отдыхе и во сне
/// восстанавливается усталость, а пока идёт — усталость копится (см. <see cref="Needs"/>).
/// </summary>
internal enum HumanActivity
{
    Walking,

    /// <summary>Трясёт дерево или строит: расход сил — за время, а не за метры.</summary>
    Working,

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

    /// <summary>
    /// Сколько секунд мира житель идёт к своей постели (в шалаш или под крону), прежде чем
    /// бросить это и устроиться там, где стоит. Дом обычно ближе 100 м (минута-две хода),
    /// так что десять минут — это уже «не дойти»: маршрут не строится или дорогу перекрыли
    /// насовсем. Без этого житель, которому точка под кроной не далась, ходил бы к ней
    /// весь день и ни разу не сел.
    /// </summary>
    public const double BED_SEARCH_SECONDS = 10 * 60;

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
/// Дневной отдых: житель усаживается и сидит, пока снимается текущий слой усталости. Если свой дом близко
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

    /// <summary>Сколько уже идёт к месту отдыха — по нему срабатывает «сяду где стою».</summary>
    private double _toPlace;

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

            // до места под кроной не дойти — садимся там, где встали: отдых нужен
            // не «именно под деревом», а сейчас (см. HumanTask.BED_SEARCH_SECONDS)
            _resting = CMP.Equals(pos, crown) || _toPlace > BED_SEARCH_SECONDS;

            if (_resting && !CMP.Equals(pos, crown))
                World.Logger.LogDebug("{Name} устал искать место под кроной — отдыхает где стоит", human.Name);

            _underCrown = CMP.Equals(pos, crown);
            return _resting ? pos : crown;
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
        {
            _toPlace += World.DeltaSeconds;
            return false;
        }

        human.Rest(World.DeltaSeconds);

        // отдыхаем не «положенные полчаса», а пока есть что снимать: текущий слой усталости
        // дошёл до нуля — значит отдохнул. Фиксированный слой отдыхом не снимается вообще
        // (туда ушло всё, что житель нагулял выше половины шкалы — см. Needs.AddCurrent),
        // поэтому дольше сидеть незачем.
        if (human.FatigueCurrent > DONE_CURRENT)
            return false;

        if (!human.IsOutside)
            human.Leave();

        return true;
    }
}

/// <summary>
/// Ночной сон — восемь часов и **только в шалаше** (или в доме).
///
/// Под деревом спать больше нельзя: место у ствола, которым жители пользовались, пока
/// жилья не было, — не постель. Житель без шалаша ночует там же, под кроной, но СИДЯ:
/// это отдых, а не сон, и фиксированный слой усталости за такую ночь не снимается вовсе
/// (его снимает только сон, см. <see cref="Needs.Sleep"/>). Отсюда и правило: пока шалаш
/// не построен, полноценно выспаться негде, и недосып копится день за днём.
///
/// Дом недоступен (маршрут не строится, идёт слишком долго) — та же ночь без сна под кроной
/// (место выбирает <see cref="World.CrownBedPoint"/>); деревьев нет — ночует где встал,
/// но не в воде.
///
/// Считаются только те тики, когда он уже улёгся: пока идёт, он не спит. Поэтому прерывание
/// (например, жажда) не «съедает» сон — после водопоя он продолжается с того же места,
/// пока не набежит 8 часов.
/// </summary>
internal class SleepTask(World world, Map map, bool houseUnreachable = false) : HumanTask(world, map)
{
    /// <summary>Сколько уже проспал — в секундах (те же грабли, что в <see cref="RestTask"/>).</summary>
    private double _slept;

    /// <summary>Сколько уже идёт к своей постели (или к месту под кроной).</summary>
    private double _toBed;

    /// <summary>Дошёл до места: лёг в шалаше или сел под кроной (или бросил искать, см. <see cref="_noPlace"/>).</summary>
    private bool _atPlace;

    /// <summary>Лежит в своём шалаше: только там человек и спит.</summary>
    private bool _inHouse;

    /// <summary>Ночует под кроной (для подписи в панели).</summary>
    private bool _underCrown;

    /// <summary>Спать негде: жилья нет (или до него не дойти) — ночь проходит в отдыхе.</summary>
    private bool _bedless;

    /// <summary>Искать место надоело — ночуем там, где встали.</summary>
    private bool _noPlace;

    private bool _bedSearched;
    private Point? _bed;

    /// <summary>Идём к своему дому; false — дом недоступен, ночуем под кроной.</summary>
    private bool _useHouse = !houseUnreachable;

    public override string Title => _inHouse
        ? "спит"
        : _bedless
            ? _atPlace
                ? _underCrown ? "ночует под кроной" : "ночует без шалаша"
                : "идёт ночевать"
            : "идём спать";

    public override HumanActivity Activity => _inHouse
        ? HumanActivity.Sleeping
        : _atPlace && _bedless ? HumanActivity.Resting : HumanActivity.Walking;

    public override Point GetTargetPoint(Human human)
    {
        var pos = Map[human.Id].Pos;

        _atPlace = false;
        _inHouse = false;
        _underCrown = false;
        _bedless = human.Homeless || !_useHouse;

        if (!_bedless)
        {
            if (!human.IsOutside)
            {
                _inHouse = true;
                _atPlace = true;
                return pos;
            }

            if (!IsNearHouse(human))
                return Map[human.House.Id].Pos;

            human.Enter(human.House);
            _inHouse = true;
            _atPlace = true;
            return pos;
        }

        // искать место под кроной надоело — ночь проходит там, где житель встал
        if (_noPlace)
        {
            _atPlace = true;
            return pos;
        }

        if (!_bedSearched)
        {
            _bedSearched = true;
            _bed = World.CrownBedPoint(pos, human.Id);
        }

        // леса на карте нет — ночуем где стоим; в воде не ночуем, сначала выходим на сушу
        if (_bed is not Point bed || bed.IsInvalid())
        {
            var dry = DryGround(pos);

            _atPlace = CMP.Equals(pos, dry);
            return dry;
        }

        _atPlace = CMP.Equals(pos, bed);
        _underCrown = _atPlace;
        return bed;
    }

    public override bool IsDone(Human human)
    {
        if (!_atPlace)
        {
            _toBed += World.DeltaSeconds;

            // до шалаша не дойти — эту ночь проводим под кроной
            if (_useHouse && !human.Homeless && _toBed > BED_SEARCH_SECONDS)
            {
                _useHouse = false;
                _bedless = true;
                _bedSearched = false;
                _bed = null;
                _toBed = 0;   // на дорогу к кроне — снова десять минут
                return false;
            }

            // до места под кроной тоже не дойти — садимся где стоим: ночь не должна
            // проходить на ногах
            if (_bedless && _toBed > BED_SEARCH_SECONDS)
            {
                _noPlace = true;
                _atPlace = true;
            }

            return false;
        }

        // Спать негде (шалаша нет или он недоступен): ночь проходит в отдыхе — сидя, до утра.
        // Фиксированный слой усталости отдыхом не снимается вообще, поэтому недосып остаётся
        // до первой ночи в шалаше. Утром задача кончается сама.
        if (_bedless)
        {
            human.Rest(World.DeltaSeconds);
            return !World.IsNight;
        }

        // засыпание: накопленное за день становится фиксированным, за ночь из него уходит
        // 20 п.п. шкалы (см. Needs.Sleep)
        human.BeginSleep();

        human.Sleep(World.DeltaSeconds);

        _slept += World.DeltaSeconds;

        if (_slept < Needs.SLEEP_SECONDS)
            return false;

        // проснулся — выходим из шалаша: дальше день, прогулки и вода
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

        // Уже в воде — цель «здесь»: иначе житель шёл бы к точке на другом краю лужи,
        // упирался в камень или в берег и топтался перед водой, а пить так и не начинал.
        // Действие (глотки) считается в IsDone, а он зовётся только когда цель совпадает
        // с текущей точкой.
        return _atWater ? pos : water;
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

/// <summary>
/// Шалаш — первое жилище жителя. Пока его нет, это и есть всё его занятие: добыть ветку
/// (подобрать упавшую или вытрясти из дерева), донести её — по одной, в руках — до своего
/// места и сложить. Набралось <see cref="Hut.BRANCHES_REQUIRED"/> веток — шалаш встал,
/// и житель возвращается к праздной жизни.
/// </summary>
/// <remarks>
/// Задача одна на всё дело, а не очередь «дойти → взять → донести»: цель живёт внутри неё
/// (<see cref="GetTargetPoint"/>), а сами действия случаются в <see cref="IsDone"/> —
/// он зовётся каждый тик, пока задача наверху плана, и по нему же считается тряска.
///
/// Место житель выбирает сам и **первым делом**: пока его нет, за ветками он не идёт
/// (см. <see cref="EnsureSite"/>). Место — свободная и сухая площадка размером с шалаш
/// рядом с собой, и уже вокруг неё ищутся ветки и деревья: материал должен лежать рядом с
/// будущим домом, а не там, где житель оказался. Ветка в руках ровно одна: «инвентарей»
/// в мире нет, и каждая ветка — отдельный предмет (см. <see cref="Branch"/>).
/// Дерево трясёт один житель: у дерева одно созревание на всех (см. <see cref="ForestObstacle.ReservedBy"/>).
/// </remarks>
internal class HutTask(World world, Map map) : HumanTask(world, map)
{
    /// <summary>Ближе этого к стволу — уже трясём дерево.</summary>
    private const double SHAKE_METERS = 3;

    /// <summary>Ближе этого к ветке — её можно поднять.</summary>
    private const double PICK_METERS = 1.5;

    /// <summary>Ближе этого к своему месту — ветку можно положить.</summary>
    private const double DROP_METERS = 2;

    /// <summary>Через сколько секунд снова искать ветки, если сейчас их нет вовсе.</summary>
    private const double RETRY_SECONDS = 60;

    /// <summary>
    /// Как часто оглядываться по пути к дереву, в секундах мира. Каждый тик — это лишний
    /// обход всех веток мира на каждого идущего, а ветка за две секунды никуда не денется.
    /// </summary>
    private const double LOOK_AROUND_SECONDS = 2;

    /// <summary>
    /// Насколько далеко от себя житель ищет свободную площадку под шалаш: дальше — уже
    /// не «место рядом», и материал придётся таскать через полкарты.
    /// </summary>
    private const double SITE_NEAR_METERS = 30;

    private enum HutStage
    {
        Looking,
        ToTree,
        Shaking,
        ToBranch,
        ToSite,
    }

    private HutStage _stage;

    /// <summary>Ветка на земле, за которой идём.</summary>
    private Branch _branch;

    /// <summary>Дерево, которое идём трясти (или уже трясём).</summary>
    private ForestObstacle _tree;

    private Point _treePoint = Point.INVALID;
    private Point _wander = Point.INVALID;

    /// <summary>
    /// Житель ленив (см. <see cref="Perks"/>): за тряску он не берётся. Хранится здесь,
    /// чтобы подпись задачи могла сказать «бродит без дела» без доступа к жителю.
    /// </summary>
    private bool _lazy;

    /// <summary>Что делать нечего — когда подождать и поискать снова.</summary>
    private double _retry;

    /// <summary>Когда в следующий раз оглядываться по пути к дереву (см. <see cref="BranchOnTheWay"/>).</summary>
    private double _lookAround;

    /// <summary>
    /// Куда не ходить: за веткой или к дереву, до которых маршрут не построился.
    /// Без этого житель выбирал бы ту же недостижимую ветку каждый тик и стоял.
    /// </summary>
    private readonly List<int> _avoid = [];

    public override string Title => _stage switch
    {
        HutStage.ToTree => "идёт к дереву",
        HutStage.Shaking => "трясёт дерево",
        HutStage.ToBranch => "идёт за веткой",
        HutStage.ToSite => "несёт ветку к шалашу",
        _ => _lazy ? "бродит без дела" : "ищет ветки для шалаша",
    };

    public override HumanActivity Activity =>
        _stage == HutStage.Shaking ? HumanActivity.Working : HumanActivity.Walking;

    /// <summary>
    /// Ветка уже упала и ждёт его (она же и в руках — <see cref="Human.Carried"/>). Пока так,
    /// отдых его не прерывает: сначала ветка доезжает до склада, иначе час тряски пропадёт
    /// даром. Саму тряску отдых прервать может: дерево никуда не денется, а вымотанный
    /// житель так и тряс бы его сутками.
    /// </summary>
    public bool HasBranchInFlight => _branch is not null;

    /// <summary>Дерево, которое житель трясёт прямо сейчас (null — не трясёт): для --shelter.</summary>
    internal ForestObstacle ShakingTree => _stage == HutStage.Shaking ? _tree : null;

    /// <summary>
    /// Тестовый крючок: не выжидать паузу «дела нет», а искать занятие на следующем тике.
    /// Нужно --probe: ленивому кладут ветку под ноги и смотрят, возьмётся ли он за неё,
    /// не дожидаясь, пока пройдёт его минута ожидания.
    /// </summary>
    internal void LookNow() => _retry = 0;

    /// <summary>Диагностика задачи для --stuck/--probe: что выбрано и сколько ещё ждать.</summary>
    internal string DebugState =>
        $"{_stage}: ветка {(_branch is null ? "—" : _branch.Id.ToString())}, "
        + $"дерево {(_tree is null ? "—" : _tree.Id.ToString())}, точка {_treePoint}, "
        + $"брод {_wander}, retry {_retry:0.#}, избегаю [{string.Join(" ", _avoid)}], бросил {_why}";

    /// <summary>Из-за чего бросили прошлую цель — для диагностики.</summary>
    private string _why = "—";

    public override Point GetTargetPoint(Human human)
    {
        var pos = Map[human.Id].Pos;

        if (human.Carried is not null)
            return human.HutSite.IsInvalid() ? pos : human.HutSite.Center;

        if (_branch is not null)
            return _branch.Pos;

        if (_tree is not null)
            return _treePoint.IsInvalid() ? pos : _treePoint;

        return _wander.IsInvalid() ? pos : _wander;
    }

    public override bool IsDone(Human human)
    {
        var pos = Map[human.Id].Pos;
        var seconds = World.DeltaSeconds;

        _lazy = human.IsLazy;

        // 1. Ветка в руках — несём к своему месту и кладём. Место выбирается до того,
        //    как идти за веткой, но если его почему-то нет — выбираем сейчас.
        if (human.Carried is Branch carried)
        {
            EnsureSite(human);

            _stage = HutStage.ToSite;
            _tree = null;
            _treePoint = Point.INVALID;

            var site = human.HutSite;

            if (site.IsInvalid() || !Near(pos, site.Center, DROP_METERS))
                return false;

            World.PutBranch(carried, DropPoint(site));
            human.DropCarried();
            human.SetBranchesAtSite(World.BranchesIn(site).Count);

            _retry = 0;

            // 30 веток на месте — шалаш встал, дело сделано: дальше прогулки и дом
            return World.TryBuildShelter(human);
        }

        // 2. Ветка на земле: подойти и поднять. Её мог подобрать другой житель —
        //    тогда ветки больше нет и надо выбирать заново.
        if (_branch is Branch target)
        {
            _stage = HutStage.ToBranch;

            if (!target.IsFree)
            {
                // ветку всё же подобрал кто-то другой: заявку не держим
                target.ReleaseClaim(human.Id);
                _branch = null;
                return false;
            }

            if (!Near(pos, target.Pos, PICK_METERS))
                return false;

            human.PickUp(target);
            _branch = null;
            _avoid.Clear();

            return false;
        }

        // 3. Дерево: трясти, пока ветка не упадёт. Тряска ускоряет созревание в 336 раз
        //    (час вместо двух недель) и выматывает: час — и житель выдохся.
        if (_tree is ForestObstacle tree)
        {
            // по дороге к дереву оглядываемся: рядом лежит готовая ветка — трясти незачем
            if (BranchOnTheWay(human, pos, seconds))
                return false;

            if (!Near(pos, _treePoint, SHAKE_METERS))
            {
                _stage = HutStage.ToTree;
                return false;
            }

            // Пока шёл, дерево занял сосед: вдвоём одну ветку не трясут (созревание у дерева
            // одно на всех) — бросаем это и сразу выбираем другое.
            if (tree.IsTakenByOther(human.Id, World.TimeSeconds))
            {
                Abandon(human, "занято", retry: 0);
                return false;
            }

            _stage = HutStage.Shaking;
            tree.Shake(seconds, World.TimeSeconds, human.Id);
            human.Work(seconds);

            if (!tree.TryDropBranch(seconds))
                return false;

            _branch = World.DropBranch(tree, human.Id);
            _tree.Release(human.Id);
            _tree = null;
            _treePoint = Point.INVALID;

            if (_branch is null)
                _retry = RETRY_SECONDS;

            return false;
        }

        // 4. Дела нет — выбрать занятие (и подождать, если выбирать не из чего).
        _stage = HutStage.Looking;

        // Отдыхать уже пора, но руки были заняты: нового дела не берём. В следующем тике
        // Interrupt увидит свободные руки и посадит его отдыхать (см. Human.Interrupt) —
        // иначе он тут же ушёл бы за следующей веткой, а «передохнуть» не случилось бы вовсе.
        if (human.RestWanted)
            return false;

        _retry = Math.Max(0, _retry - seconds);

        if (_retry > 0)
        {
            // До точки прогулки дошёл, а дела всё ещё нет (ленивому искать нечего):
            // выбираем новую, иначе он простоит на месте до конца паузы, а «бродит»
            // значит идёт (см. --stuck: стояние — это залипание)
            if (CMP.Equals(pos, _wander))
                Wander(human);

            return false;
        }

        Choose(human);

        return false;
    }

    /// <summary>
    /// Собрался трясти дерево, а на земле лежит готовая ветка? Тогда дерево бросаем и берём
    /// ветку — даже если идти за ней далеко.
    ///
    /// Считаем честно: одна ветка с дерева — это час тряски (<see cref="Needs.WORK_FULL_SECONDS"/>),
    /// а дойти за лежащей — минуты даже через полкарты. Иначе выходило так: обычные жители
    /// весь день трясут деревья, а ленивые (которые деревья не трясут вовсе) собирают то, что
    /// уже валяется, и обгоняют всех со своими шалашами. «Подобрать лежащее» — обычная работа
    /// с растительным мусором, и она всегда дешевле тряски, пока есть что подбирать.
    ///
    /// Дерево при этом освобождается (<see cref="ForestObstacle.Release"/>): созревание его
    /// ветки не пропадает — оно копится в самом дереве, — а заявка не должна держать ствол
    /// до конца <c>RESERVE_SECONDS</c>.
    /// </summary>
    private bool BranchOnTheWay(Human human, Point pos, double seconds)
    {
        if (_tree is not ForestObstacle tree)
            return false;

        _lookAround -= seconds;

        if (_lookAround > 0)
            return false;

        _lookAround = LOOK_AROUND_SECONDS;

        if (!World.NearestBranch(pos, _avoid, human.Id, out var branch))
            return false;

        _why = $"бросил дерево {tree.Id}: лежит ветка {branch.Id}";

        // заявка: пока идёт, ветку не заберёт сосед, который оказался ближе (см. Branch.ClaimedBy)
        branch.Claim(human.Id);

        tree.Release(human.Id);

        _tree = null;
        _treePoint = Point.INVALID;
        _branch = branch;
        _stage = HutStage.ToBranch;

        return true;
    }

    /// <summary>
    /// Задача не вышла с этой целью: маршрут не построился или дерево занял сосед.
    /// Цель меняем, но дело не бросаем.
    /// </summary>
    public void Abandon(Human human, string why = "маршрут не построился", double retry = 5)
    {
        if (_branch is Branch branch)
        {
            _avoid.Add(branch.Id);
            _why = $"ветка {branch.Id}: {why}";

            // до неё не дойти — заявку снимаем, иначе ветка осталась бы «занятой» навсегда
            branch.ReleaseClaim(human.Id);
        }
        else if (_tree is ForestObstacle tree)
        {
            _avoid.Add(tree.Id);
            _why = $"дерево {tree.Id}: {why}";
        }
        else
        {
            _why = why;
        }

        // дерево больше не наше: заявка не должна держать его до самого вечера
        _tree?.Release(human.Id);

        // Ветку нести некуда: маршрут к своему месту не строится — место выбираем заново.
        // Такое бывает: площадка нашлась за рекой или в углу, куда хода нет; без этого
        // житель с веткой в руках стоял бы на месте до конца дня.
        if (human.Carried is not null)
            human.ResetHutSite();

        _branch = null;
        _tree = null;
        _treePoint = Point.INVALID;
        _wander = Point.INVALID;
        _retry = retry;
    }

    /// <summary>
    /// Чем заняться: ближняя ветка на земле, иначе дерево, иначе прогулка.
    ///
    /// И то и другое ищется **у своего места под шалаш**, а не там, где житель оказался:
    /// место выбирается первым (см. <see cref="EnsureSite"/>), и весь материал должен
    /// лежать вокруг будущего дома — иначе житель таскал бы ветки через полкарты.
    /// </summary>
    private void Choose(Human human)
    {
        EnsureSite(human);

        if (human.HutSite.IsInvalid())
        {
            Wander(human);
            _retry = RETRY_SECONDS;
            return;
        }

        var site = human.HutSite.Center;
        var pos = Map[human.Id].Pos;

        if (World.NearestBranch(site, _avoid, human.Id, out var branch))
        {
            _branch = branch;
            _stage = HutStage.ToBranch;

            // заявка: пока идёт, ветку не заберёт сосед, который оказался ближе
            branch.Claim(human.Id);
            return;
        }

        // дерево — у места, но самое созревшее среди ближних к нему (занятые не берём:
        // одно дерево — один трясущий). Где встать у ствола — считаем от себя: точка у
        // ствола, которая лучше для того, кто идёт, а не для площадки.
        //
        // Ленивый (см. <see cref="Perks"/>) за дерево не берётся вовсе: час тряски — работа
        // не для него. Он живёт тем, что уже лежит на земле; если лежать нечему — бродит.
        if (!human.IsLazy && World.BestTreeToShake(site, human.Id, _avoid, out var tree))
        {
            var stand = World.TreeStandPoint(tree, pos);

            if (stand.IsInvalid())
            {
                // встать у этого ствола негде — ищем другое, не начиная день заново
                _avoid.Add(tree.Id);
                _retry = 0;
                return;
            }

            _tree = tree;
            _treePoint = stand;
            _stage = HutStage.ToTree;

            // дерево наше: второй житель к нему не пойдёт (см. ForestObstacle.RESERVE_SECONDS)
            tree.Reserve(human.Id, World.TimeSeconds);
            return;
        }

        // ни веток, ни деревьев (мир без ландшафта или житель ленив) — гуляем и пробуем позже
        Wander(human);
        _retry = RETRY_SECONDS;
    }

    /// <summary>
    /// Место шалаша житель выбирает один раз и запоминает сам (см. <see cref="Human.HutSite"/>).
    ///
    /// Ищет рядом с собой: дерево и ветки тоже ищутся у площадки (см. <see cref="Choose"/>),
    /// и площадка с другого края карты означала бы поход через полкарты за каждой веткой,
    /// да и дойти до неё ещё надо. Свободного места рядом может не быть — тогда берём любое.
    /// </summary>
    private void EnsureSite(Human human)
    {
        if (!human.HutSite.IsInvalid())
            return;

        var size = World.Settings.CellsSize(Hut.SIZE_CELLS);
        var near = Map.NearestFreeRectForPath(Map[human.Id].Pos, size, WorldSettings.Meters(SITE_NEAR_METERS));

        if (!near.IsInvalid() && Dry(near))
        {
            human.SetHutSite(near);
            return;
        }

        var far = Map.RandomFreeRectForPath(size);

        // шалаш ставим только на сухом: у берега озера и в реке ходить можно (мелко,
        // со штрафом), но жить в воде никто не станет
        if (!far.IsInvalid() && Dry(far))
            human.SetHutSite(far);
    }

    private void Wander(Human human) => _wander = Map.RandomFreeRectForPath(human.Size).Pos;

    /// <summary>Сухая ли площадка: центр и углы не в воде.</summary>
    private bool Dry(Rect rect) =>
        !World.Terrain.IsWet(rect.Center)
        && !World.Terrain.IsWet(rect.TopLeft)
        && !World.Terrain.IsWet(rect.TopRight)
        && !World.Terrain.IsWet(rect.BottomLeft)
        && !World.Terrain.IsWet(rect.BottomRight);

    /// <summary>Куда положить ветку: рядом с центром своего места, внутри его площадки.</summary>
    private static Point DropPoint(Rect site)
    {
        var half = site.Width * 0.4;

        return new Point(
            site.Center.X + (RND.Double() - 0.5) * 2 * half,
            site.Center.Y + (RND.Double() - 0.5) * 2 * half);
    }

    /// <summary>Расстояние в метрах: все пороги здесь человеческие, а не в клетках.</summary>
    private bool Near(Point from, Point to, double meters) =>
        !from.IsInvalid() && !to.IsInvalid() && World.Settings.MetersOf((from - to).Length) <= meters;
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

    /// <summary>
    /// У жителя в работе ветка (упала и ждёт его или он за ней идёт): такую работу отдых
    /// не прерывает (см. <see cref="Human.Interrupt"/>).
    /// </summary>
    public bool HoldsBranch => Current is HutTask hut && hut.HasBranchInFlight;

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
        if (Current is SleepTask)
            _houseUnreachable = true;   // до дома не дойти — следующая попытка под кроной

        if (_urgent.Count > 0)
            _urgent.RemoveAt(_urgent.Count - 1);
        else if (_day.Count > 0)
            _day.Dequeue();

        Refill(human);
    }

    /// <summary>
    /// Маршрут не построился. Шалаш — не то дело, которое бросают: житель меняет цель
    /// (ветку или дерево) и пробует снова. Иначе каждый тик выбиралась бы та же
    /// недостижимая ветка, и он стоял бы на месте до конца дня.
    /// </summary>
    public void OnPathFailed(Human human)
    {
        if (Current is HutTask hut)
        {
            hut.Abandon(human);
            return;
        }

        DropTask(human);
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

        // своего угла нет — всё свободное время уходит на шалаш (см. HutTask),
        // есть жильё — праздная жизнь: прогулки, вода, отдых
        _day.Enqueue(human.NeedsShelter ? new HutTask(World, Map) : new WanderTask(World, Map));
    }
}

internal class Human : Movable
{
    /// <summary>Имя жителя: выдаётся один раз при рождении и не меняется.</summary>
    public string Name { get; }

    public House House { get; private set; }
    public bool Homeless => House is null;

    /// <summary>
    /// Своего угла ещё нет: пока шалаш не построен, свободное время уходит на ветки
    /// (см. <see cref="HutTask"/>), а не на прогулки.
    /// </summary>
    public bool NeedsShelter => Homeless;

    /// <summary>
    /// Перки жителя — то, с чем он родился (см. <see cref="Perks"/>). Пока перк один,
    /// «ленивый»: такой не трясёт деревья и живёт подобранными ветками.
    /// </summary>
    public Perks PerkSet { get; }

    /// <summary>Ленив: за утомительную работу (тряску дерева) не берётся.</summary>
    public bool IsLazy => PerkSet.Lazy;

    /// <summary>Перки строкой — для панели деталей: «ленивый» или «—».</summary>
    public string PerkText => PerkSet.Text;

    /// <summary>Место под шалаш, которое житель выбрал сам (INVALID — ещё не выбрал).</summary>
    public Rect HutSite { get; private set; } = Rect.INVALID;

    /// <summary>Сколько веток уже лежит на его месте — для панели деталей.</summary>
    public int HutBranches { get; private set; }

    /// <summary>
    /// Ветка в руках: ровно одна. Никаких «инвентарей» в мире нет — каждая ветка
    /// остаётся отдельным предметом, который житель несёт (см. <see cref="Branch"/>).
    /// </summary>
    public Branch Carried { get; private set; }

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

    /// <summary>
    /// Отдых уже «выпрошен», но житель ещё доводит ветку до склада: как только руки
    /// освободятся, он сядет отдыхать (см. <see cref="Interrupt"/>).
    /// </summary>
    private bool _restPending;

    /// <summary>
    /// С веткой в руках или с недоведённым делом: пока это так, отдых не начинается.
    /// </summary>
    private bool HoldsBranch => Carried is not null || Plan.HoldsBranch;

    /// <summary>
    /// Отдыхать уже пора, но он отложен до склада: по этому HutTask не берёт следующую ветку
    /// и даёт отдыху наконец случиться (см. <see cref="HutTask.IsDone"/>).
    /// </summary>
    internal bool RestWanted => _restPending;

    /// <summary>Тестовый крючок: состояние задачи-шалаша — для диагностики --stuck.</summary>
    internal string HutDebug => Plan.Current is HutTask hut ? hut.DebugState : "—";

    /// <summary>Текущая задача-шалаш (null — не она наверху плана): для --shelter и --stuck.</summary>
    internal HutTask Hut => Plan.Current as HutTask;

    /// <summary>Тестовый крючок: задача-шалаш ищет занятие сразу, не выжидая паузу (см. <see cref="HutTask.LookNow"/>).</summary>
    internal void HutLookNow() => Hut?.LookNow();

    /// <summary>
    /// Тестовый крючок: снять отложенный отдых. Он ждёт, пока житель доведёт ветку
    /// (<see cref="RestWanted"/>), а проверке нужно состояние «дел нет, можно идти за веткой».
    /// </summary>
    internal void ForgetRest() => _restPending = false;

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
        PerkSet = Perks.Roll(id);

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
            _restPending = false;   // ночью отдых — это и так сон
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

        // усталость: днём можно прерваться на отдых; ночью отдых — это и так сон.
        // Тряска дерева усталость тоже копит, поэтому «работа» здесь наравне с ходьбой.
        if (!World.IsNight && activity is HumanActivity.Walking or HumanActivity.Working && !Plan.IsDrinking
            && Vitals.FatigueCurrent > Needs.REST_MIN_CURRENT)
        {
            // Ветка в работе — сначала склад, потом отдых: час тряски не бросаем на полпути
            // (и упавшую ветку не оставляем лежать — её подберут только свои, но и носить
            // её в руках на отдых незачем). Как только руки освободятся — садится сразу.
            if (HoldsBranch)
            {
                _restPending = true;
                return;
            }

            if (_restPending || Needs.Roll(Vitals.Fatigue, seconds))
            {
                _restPending = false;
                Plan.Rest();
                ResetPath();
            }
        }
    }

    /// <summary>Пить (зовёт <see cref="DrinkTask"/>, пока житель стоит у воды).</summary>
    internal void Drink(double seconds) => Vitals.Drink(seconds);

    /// <summary>Пройти <paramref name="meters"/> метров — столько усталости и накопится (см. <see cref="Needs.Walk"/>).</summary>
    internal void Walked(double meters) => Vitals.Walk(meters, Vitals.Thirst);

    /// <summary>Отдыхать: снимает ТЕКУЩИЙ слой усталости (зовёт <see cref="RestTask"/>).</summary>
    internal void Rest(double seconds) => Vitals.Rest(seconds);

    /// <summary>Заснуть: текущий слой уходит на ночь целиком, сон снимает 20 п.п. (зовёт <see cref="SleepTask"/>).</summary>
    internal void BeginSleep() => Vitals.BeginSleep();

    /// <summary>Спать (зовёт <see cref="SleepTask"/>): 20 п.п. шкалы уходят по часам.</summary>
    internal void Sleep(double seconds) => Vitals.Sleep(seconds);

    /// <summary>Проснуться (зовёт <see cref="SleepTask"/>).</summary>
    internal void WakeUp() => Vitals.WakeUp();

    /// <summary>Взять ветку в руки (зовёт <see cref="HutTask"/>). Второй в руки не берём.</summary>
    internal bool PickUp(Branch branch)
    {
        if (Carried is not null)
            return false;

        branch.Take();
        Carried = branch;

        return true;
    }

    /// <summary>Разжать руки: ветку уже положили на землю (<see cref="World.PutBranch"/>).</summary>
    internal void DropCarried() => Carried = null;

    /// <summary>
    /// Несомая ветка едет вместе с жителем: зовёт <see cref="World.Tick"/> после шага.
    /// Так она и видна на карте — в руках, а не в «инвентаре».
    /// </summary>
    internal void MoveCarried() => Carried?.MoveTo(Plan.Map[Id].Pos);

    /// <summary>
    /// Записать выбранное место под шалаш (зовёт <see cref="HutTask"/>).
    /// </summary>
    internal void SetHutSite(Rect site) => HutSite = site;

    /// <summary>
    /// Забыть место под шалаш: до него не дойти (зовёт <see cref="HutTask.Abandon"/>).
    /// Следующее дело выберет новое — иначе житель с веткой в руках стоял бы до вечера,
    /// а отдыхать с занятыми руками ему нельзя.
    /// </summary>
    internal void ResetHutSite() => HutSite = Rect.INVALID;

    /// <summary>Сколько веток лежит на месте — для панели (зовёт <see cref="HutTask"/>).</summary>
    internal void SetBranchesAtSite(int count) => HutBranches = count;

    /// <summary>Поработать: тряска дерева выматывает за время, а не за метры (зовёт <see cref="HutTask"/>).</summary>
    internal void Work(double seconds) => Vitals.Work(seconds);

    /// <summary>Тестовый крючок: сразу поставить жажду и текущую усталость (нужно --probe).</summary>
    internal void SetNeeds(double thirst, double fatigue) => Vitals.Set(thirst, fatigue);

    /// <summary>Тестовый крючок: поставить жажду и оба слоя усталости (нужно --probe).</summary>
    internal void SetLayers(double thirst, double fixedFatigue, double currentFatigue) =>
        Vitals.SetLayers(thirst, fixedFatigue, currentFatigue);

    /// <summary>Тестовый крючок: выдать перк (--probe проверяет ленивого).</summary>
    internal void SetPerk(Perk perk) => PerkSet.Add(perk);

    /// <summary>Тестовый крючок: снять перки — иначе лень мешает другим проверкам.</summary>
    internal void ClearPerks() => PerkSet.Clear();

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

    protected override void OnPathBuildFailed() => Plan.OnPathFailed(this);
}
