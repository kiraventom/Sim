using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Host;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;
using Sim.Model.Objects.Obstacles;
using Sim.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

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

    public World(ILogger<World> logger, Map map, TerrainGrid terrain, WorldSettings settings, IdContainer ids)
    {
        Logger = logger;
        Map = map;
        Terrain = terrain;
        Settings = settings;
        Ids = ids;
        Map.HasCollision = id => _objects.TryGetValue(id, out var obj) && obj.HasCollision;
        Map.BlocksPath = id => _objects.TryGetValue(id, out var obj) && obj.BlocksPath;
        Map.ResolveObject = id => _objects.GetValueOrDefault(id);

        // мир стартует днём: с полудня жители гуляют, а не идут спать в первую же секунду
        // (другой час можно задать настройками — так проверяют ночь, см. --hour)
        TimeSeconds = Math.Clamp(settings.StartHour, 0, 24) * 3600;
    }

    public ILogger<World> Logger { get; }
    public Map Map { get; }

    /// <summary>
    /// Новые id: ветки и шалаши появляются прямо в мире, генератор ландшафта тут ни при чём.
    /// </summary>
    private IdContainer Ids { get; }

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

        // Обход именно по подвижным, а не по всем объектам: в этом же тике житель может
        // поставить шалаш, и обход словаря объектов упал бы от его изменения. На большой
        // карте препятствий десятки тысяч — перебирать их каждый тик тоже незачем.
        foreach (var movable in _movables)
        {
            // потребности (жажда, усталость) и переходы планов считаются до шага:
            // если наступила ночь, житель в этом же тике уже получит задачу «спать»
            if (movable is Human human)
                human.UpdateState(seconds);

            var pos = Map[movable.Id].Pos;
            var moveOffset = movable.GetMoveOffset(pos, seconds);

            // Шаг, который не пускает карта (стена шалаша, дом), поворачиваем вбок: местность
            // его пропустила, а объект — нет. Без этого житель бьётся в ту же стену каждый
            // тик: свой шаг он считает «лучшим» и пересчитывает его же.
            if (movable is Human steered)
                moveOffset = TurnAside(steered, moveOffset);

            if (Map.TryMove(movable.Id, moveOffset))
            {
                // усталость копится за пройденные метры, а не за время: стоя житель
                // не устаёт, а шаг в стену усталости не даёт
                if (movable is Human walked)
                {
                    walked.Walked(Settings.MetersOf(moveOffset.Length));

                    // ветка в руках едет вместе с ним (в руках — ровно одна)
                    walked.MoveCarried();
                }

                continue;
            }

            // обычное дело: шаг упёрся в стену. Путь пересоберётся от текущей точки.
            Logger.LogDebug("Move of {Id} was blocked, path will be rebuilt", movable.Id);
            movable.OnMoveBlocked();
        }

        TickBranches(seconds);

        AfterTick?.Invoke();
    }

    /// <summary>
    /// Повернуть шаг вбок, если карта его не пускает. Возвращает первое разрешённое
    /// направление той же длины, а если такого нет — исходный шаг (отказ обработается
    /// как «упёрся в стену», см. <see cref="Movable.OnMoveBlocked"/>).
    /// </summary>
    private Point TurnAside(Human human, Point offset)
    {
        if (offset.IsZero() || Map.CanMoveTo(human.Id, offset))
            return offset;

        var length = offset.Length;
        var angle = Math.Atan2(offset.Y, offset.X);
        var turn = 2 * Math.PI / TREE_STAND_DIRECTIONS;

        for (int step = 1; step <= TREE_STAND_DIRECTIONS / 2; ++step)
        {
            for (int side = 0; side < 2; ++side)
            {
                var sign = side == 0 ? 1 : -1;
                var candidate = new Point(
                    Math.Cos(angle + sign * step * turn),
                    Math.Sin(angle + sign * step * turn)) * length;

                if (Map.CanMoveTo(human.Id, candidate))
                    return candidate;
            }
        }

        return offset;
    }

    internal void AddObject(SimObject obj)
    {
        _objects.Add(obj.Id, obj);

        switch (obj)
        {
            case Movable movable:
                _movables.Add(movable);
                break;

            case ForestObstacle tree:
                _trees.Add(tree);
                break;

            case Hut hut:
                _huts.Add(hut);
                break;
        }
    }

    // ------------------------------------------------------------------------
    //  Деревья, ветки и шалаши: занятия жителей
    // ------------------------------------------------------------------------

    /// <summary>Подвижные объекты: только их и обходит тик (см. <see cref="Tick"/>).</summary>
    private readonly List<Movable> _movables = [];

    /// <summary>Все деревья мира: у каждого своя ветка, которая созревает.</summary>
    private readonly List<ForestObstacle> _trees = [];

    /// <summary>Ветки, которые лежат на земле или едут в руках. На карту они не ставятся.</summary>
    private readonly List<Branch> _branches = [];

    /// <summary>Готовые шалаши: у каждого свой хозяин.</summary>
    private readonly List<Hut> _huts = [];

    public IReadOnlyList<ForestObstacle> Trees => _trees;
    public IReadOnlyList<Branch> Branches => _branches;
    public IReadOnlyList<Hut> Huts => _huts;

    /// <summary>Сколько веток упало за всё время — для панели и замеров.</summary>
    public int BranchesDropped { get; private set; }

    /// <summary>Сколько веток сейчас лежит на земле (не в руках) — для панели.</summary>
    public int BranchesOnGround
    {
        get
        {
            var count = 0;

            foreach (var branch in _branches)
            {
                if (branch.IsFree)
                    ++count;
            }

            return count;
        }
    }

    /// <summary>Сколько раз бросаем точку у основания ствола, прежде чем отдать ближайшую сушу.</summary>
    private const int BRANCH_ATTEMPTS = 12;

    /// <summary>Сколько колец и направлений перебираем, ища место у ствола.</summary>
    private const int TREE_STAND_RINGS = 3;
    private const int TREE_STAND_DIRECTIONS = 16;

    /// <summary>
    /// Ветки созревают и падают. Идёт каждый тик после жителей: то, что житель натряс
    /// в этом же тике, здесь же и падает. Деревьев на карте сотни, а работа на каждое —
    /// сложение и одно сравнение, поэтому отдельного расписания не нужно.
    /// </summary>
    private void TickBranches(double seconds)
    {
        foreach (var tree in _trees)
        {
            tree.GrowBranch(seconds);

            if (tree.TryDropBranch(seconds))
                DropBranch(tree);
        }
    }

    /// <summary>
    /// Ветка упала: кладём её у основания ствола — там же, где жители спят под кроной
    /// (спрайт ставит дерево подошвой на нижний край прямоугольника).
    /// <paramref name="ownerId"/> — кто её вытряс: такую ветку подберёт только он
    /// (см. <see cref="Branch.Owner"/>); упавшая сама — ничья.
    /// </summary>
    public Branch DropBranch(ForestObstacle tree, int ownerId = Branch.NO_OWNER)
    {
        var point = BranchPoint(tree);

        if (point.IsInvalid())
            return null;

        var branch = new Branch(Ids.NewTransientId(), Settings);

        // с кроны ветка летит вниз: точка в кроне — только для картинки, лежит она сразу
        var from = tree.Parts.Count > 0 ? tree.Parts[0].Center : Point.INVALID;

        branch.Drop(point, from, ownerId, TimeSeconds + Branch.FALL_SECONDS, tree.Id);
        _branches.Add(branch);
        ++BranchesDropped;

        return branch;
    }

    /// <summary>
    /// Сколько веток лежит под деревьями к приходу людей: четверть деревьев.
    ///
    /// Мир начинается не с пустого леса: ветки, которые дерево сбросило за прошлые недели
    /// (само оно роняет одну раз в две недели), уже лежат на земле. Иначе первый час житель
    /// только и делает, что трясёт дерево ради одной ветки, а «взять готовое»
    /// — обычная работа с растительным мусором.
    /// </summary>
    public const double INITIAL_BRANCH_SHARE = 0.25;

    /// <summary>
    /// Разложить ветки под деревьями — те, что лежали там до появления людей.
    ///
    /// Зовётся один раз при расстановке мира, ПОСЛЕ жителей: генерация тратит броски
    /// <see cref="RND"/>, и вставь их раньше — на том же сиде поехала бы вся карта.
    /// Ветка при этом не «падает»: она лежит с самого начала и ничья
    /// (<see cref="BranchesDropped"/> не растёт — это не падение при жителях).
    /// </summary>
    /// <returns>Сколько веток удалось положить.</returns>
    public int PutInitialBranches(double share)
    {
        if (_trees.Count == 0 || share <= 0)
            return 0;

        var wanted = Math.Clamp((int)Math.Round(_trees.Count * share), 0, _trees.Count);

        // Деревья перебираем в случайном порядке: список идёт от левого верхнего угла карты,
        // и ветки под первыми по списку легли бы в один угол — это выглядело бы складом
        var order = new int[_trees.Count];

        for (int i = 0; i < order.Length; ++i)
            order[i] = i;

        for (int i = order.Length - 1; i > 0; --i)
        {
            var j = RND.Int(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        var placed = 0;

        for (int i = 0; i < wanted; ++i)
        {
            var point = BranchPoint(_trees[order[i]]);

            if (point.IsInvalid())
                continue;

            PutBranchAt(point, _trees[order[i]].Id);
            ++placed;
        }

        return placed;
    }

    /// <summary>Куда падает ветка: полоса у основания ствола, где можно стоять.</summary>
    public Point BranchPoint(ForestObstacle tree)
    {
        if (tree.Parts.Count == 0)
            return Point.INVALID;

        var crown = tree.Parts[0];
        var size = Settings.CellsSize(WorldSettings.Meters(Branch.SIZE_METERS));

        if (crown.Width <= size.Width || crown.Height <= size.Height)
            return Point.INVALID;

        var foot = new Point(crown.Center.X, crown.Bottom - size.Height / 2);

        for (int attempt = 0; attempt < BRANCH_ATTEMPTS; ++attempt)
        {
            var point = new Point(
                foot.X + (RND.Double() - 0.5) * crown.Width * 0.5,
                foot.Y - RND.Double() * crown.Height * 0.1);

            if (Terrain.IsPassable(new Rect(point, size)))
                return point;
        }

        var dry = Terrain.NearestDryPoint(foot);

        return dry.IsInvalid() ? Point.INVALID : dry;
    }

    /// <summary>
    /// Ближайшая свободная ветка, которую этому жителю можно брать: её он и идёт подбирать.
    /// </summary>
    /// <remarks>
    /// Ветки, лежащие на чьём-то месте под шалаш, не добыча, а склад: их не берут. Без
    /// этого житель подбирал бы только что принесённую ветку (она ближе всех), носил бы
    /// её по кругу, а шалаш не рос бы вовсе.
    ///
    /// Чужие ветки тоже не берут: ветку, вытрясенную другим жителем, знает только он
    /// (<see cref="Branch.Owner"/>). Иначе час тряски пропадал бы даром — стоит отойти
    /// отдохнуть, как она уезжает в чужой шалаш.
    /// </remarks>
    public bool NearestBranch(Point from, IReadOnlyCollection<int> skip, int selfId, out Branch branch)
    {
        branch = null;

        var best = double.MaxValue;

        foreach (var candidate in _branches)
        {
            if (!candidate.IsFree || skip is not null && skip.Contains(candidate.Id))
                continue;

            // чужая ветка: хозяин у неё есть, и это не он (у ничьей — NO_OWNER)
            if (candidate.Owner != Branch.NO_OWNER && candidate.Owner != selfId)
                continue;

            // за веткой уже идёт сосед: вдвоём одну ветку не подбирают (см. Branch.ClaimedBy)
            if (candidate.ClaimedBy != Branch.NO_CLAIM && candidate.ClaimedBy != selfId)
                continue;

            if (InAnyHutSite(candidate.Pos))
                continue;

            var distance = (candidate.Pos - from).Length;

            if (distance >= best)
                continue;

            best = distance;
            branch = candidate;
        }

        return branch is not null;
    }

    /// <summary>Лежит ли точка на чьём-то месте под шалаш: оттуда ветки не берут.</summary>
    private bool InAnyHutSite(Point point)
    {
        foreach (var movable in _movables)
        {
            if (movable is Human human && !human.HutSite.IsInvalid() && human.HutSite.Contains(point))
                return true;
        }

        return false;
    }

    /// <summary>Ветки, лежащие на земле в этом прямоугольнике (склад у шалаша).</summary>
    public List<Branch> BranchesIn(Rect site)
    {
        var found = new List<Branch>();

        if (site.IsInvalid())
            return found;

        foreach (var branch in _branches)
        {
            if (branch.IsFree && site.Contains(branch.Pos))
                found.Add(branch);
        }

        return found;
    }

    /// <summary>
    /// Положить ветку в точку (житель принёс её к шалашу и разжал руки). Дерево, с которого
    /// ветка свалилась, за ней сохраняется (см. <see cref="Branch.SourceTree"/>).
    /// </summary>
    public void PutBranch(Branch branch, Point point) => branch.Put(point, branch.SourceTree);

    /// <summary>Ветка по id (null — такой ветки в мире нет). Ветки не стоят на карте, поэтому их ищут отдельно.</summary>
    public Branch FindBranch(int id)
    {
        foreach (var branch in _branches)
        {
            if (branch.Id == id)
                return branch;
        }

        return null;
    }

    /// <summary>Житель по id (null — это не житель).</summary>
    public Human FindHuman(int id) => _objects.GetValueOrDefault(id) as Human;

    /// <summary>
    /// Что показать подсветкой рядом с выбранным объектом — «связанное»: у жителя его жильё,
    /// ветка в руках, склад на его месте под шалаш и дерево, которое он трясёт; у ветки —
    /// дерево, с которого она свалилась, и хозяин; у дерева — его ветки и тот, кто его трясёт.
    /// Отдельный обход, потому что жители и дома стоят на карте, а ветки — нет.
    /// </summary>
    public void CollectRelated(int id, ICollection<int> into)
    {
        into.Clear();

        if (id < 0)
            return;

        if (_objects.TryGetValue(id, out var obj))
        {
            switch (obj)
            {
                case Human human:
                    CollectForHuman(human, into);
                    break;

                case House house:
                    CollectForHouse(house, into);
                    break;

                case ForestObstacle tree:
                    CollectForTree(tree, into);
                    break;
            }

            return;
        }

        if (FindBranch(id) is Branch branch)
            CollectForBranch(branch, into);
    }

    /// <summary>У жителя: жильё, ветка в руках, склад на его месте и дерево, которое он трясёт.</summary>
    private void CollectForHuman(Human human, ICollection<int> into)
    {
        if (human.House is House house)
            into.Add(house.Id);

        if (human.Carried is Branch carried)
            into.Add(carried.Id);

        if (!human.HutSite.IsInvalid())
        {
            foreach (var branch in _branches)
            {
                if (branch.IsFree && human.HutSite.Contains(branch.Pos))
                    into.Add(branch.Id);
            }
        }

        if (human.Hut?.ShakingTree is ForestObstacle tree)
            into.Add(tree.Id);
    }

    /// <summary>У дома (и шалаша): хозяин и ветки на его площадке.</summary>
    private void CollectForHouse(House house, ICollection<int> into)
    {
        if (house.Owner is Human owner)
            into.Add(owner.Id);

        if (!Map.Rects.TryGetValue(house.Id, out var rect))
            return;

        foreach (var branch in _branches)
        {
            if (branch.IsFree && rect.Contains(branch.Pos))
                into.Add(branch.Id);
        }
    }

    /// <summary>
    /// У ветки: дерево, с которого она свалилась, хозяин и тот, кто за ней идёт
    /// (см. <see cref="Branch.ClaimedBy"/>).
    /// </summary>
    private void CollectForBranch(Branch branch, ICollection<int> into)
    {
        if (branch.SourceTree != Branch.NO_TREE)
            into.Add(branch.SourceTree);

        if (branch.Owner != Branch.NO_OWNER)
            into.Add(branch.Owner);

        if (branch.ClaimedBy != Branch.NO_CLAIM)
            into.Add(branch.ClaimedBy);
    }

    /// <summary>У дерева: его ветки на земле и житель, который его трясёт.</summary>
    private void CollectForTree(ForestObstacle tree, ICollection<int> into)
    {
        foreach (var branch in _branches)
        {
            if (branch.IsFree && branch.SourceTree == tree.Id)
                into.Add(branch.Id);
        }

        if (tree.ReservedBy != ForestObstacle.NO_SHAKER)
            into.Add(tree.ReservedBy);
    }

    /// <summary>
    /// Дерево, которое стоит потрясти: среди ближних берётся самое созревшее, а не просто
    /// ближайшее — иначе житель час тряс бы дерево, у которого ветка только-только упала,
    /// хотя рядом стоит готовое.
    /// </summary>
    /// <param name="near">
    /// Где искать «ближних»: житель ищет дерево **у своего места под шалаш**, а не там,
    /// где оказался (см. <see cref="Objects.HutTask"/>). Где встать у ствола — отдельный
    /// вопрос: это решает <see cref="TreeStandPoint"/> от того, кто идёт.
    /// </param>
    /// <param name="selfId">Кто ищет: дерево под чужим трясущим не отдаём — одну ветку вдвоём не трясут.</param>
    public bool BestTreeToShake(Point near, int selfId, IReadOnlyCollection<int> skip, out ForestObstacle tree)
    {
        tree = null;

        var now = TimeSeconds;
        var nearest = double.MaxValue;
        var nearestWidth = 0.0;

        foreach (var candidate in _trees)
        {
            if (!CanShake(candidate, selfId, now, skip))
                continue;

            var distance = DistanceToRect(near, candidate.Parts[0]);

            if (distance >= nearest)
                continue;

            nearest = distance;
            nearestWidth = candidate.Parts[0].Width;
        }

        if (nearest == double.MaxValue)
            return false;

        // как и с кронами для сна: дальнее дерево берём, только если оно ненамного дальше
        var reach = nearest * FREE_CROWN_REACH + nearestWidth;

        var bestCharge = -1.0;
        var bestDistance = double.MaxValue;

        foreach (var candidate in _trees)
        {
            if (!CanShake(candidate, selfId, now, skip))
                continue;

            var distance = DistanceToRect(near, candidate.Parts[0]);

            if (distance > reach)
                continue;

            if (candidate.BranchCharge < bestCharge - 1e-9)
                continue;

            if (Math.Abs(candidate.BranchCharge - bestCharge) <= 1e-9 && distance >= bestDistance)
                continue;

            bestCharge = candidate.BranchCharge;
            bestDistance = distance;
            tree = candidate;
        }

        return tree is not null;
    }

    /// <summary>Годится ли дерево в тряску: целое, не в списке «не ходить» и никто его не трясёт.</summary>
    private bool CanShake(ForestObstacle candidate, int selfId, double now, IReadOnlyCollection<int> skip) =>
        candidate.Parts.Count > 0
        && (skip is null || !skip.Contains(candidate.Id))
        && !candidate.IsTakenByOther(selfId, now);

    /// <summary>
    /// Где встать, чтобы трясти дерево: проходимая точка у основания ствола (там, где
    /// спрайт ставит ствол), ближайшая к жителю. Ствол с зазором непроходим, поэтому
    /// вплотную к центру кроны не встать.
    /// </summary>
    public Point TreeStandPoint(ForestObstacle tree, Point from)
    {
        if (tree.Parts.Count == 0)
            return Point.INVALID;

        var crown = tree.Parts[0];
        var human = Settings.CellsSize(Human.SIZE_CELLS);
        var foot = new Point(crown.Center.X, crown.Bottom - human.Height / 2);

        var best = Point.INVALID;
        var bestDistance = double.MaxValue;

        for (int ring = 1; ring <= TREE_STAND_RINGS; ++ring)
        {
            var radius = crown.Width * 0.25 * ring / TREE_STAND_RINGS;

            for (int i = 0; i < TREE_STAND_DIRECTIONS; ++i)
            {
                var angle = 2 * Math.PI * i / TREE_STAND_DIRECTIONS;
                var point = foot + new Point(Math.Cos(angle) * radius, Math.Sin(angle) * radius);

                if (!Terrain.IsPassable(new Rect(point, human)))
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
    /// Построить шалаш, если на выбранном жителем месте уже лежит
    /// <see cref="Hut.BRANCHES_REQUIRED"/> веток. Ветки уходят на постройку (это уже стены,
    /// а не материал), а житель получает своё первое жилище.
    /// </summary>
    public bool TryBuildShelter(Human human)
    {
        if (human.HutSite.IsInvalid() || !human.Homeless)
            return false;

        var pile = BranchesIn(human.HutSite);

        if (pile.Count < Hut.BRANCHES_REQUIRED)
            return false;

        var hut = new Hut(Ids.NewId(), Settings);

        if (!Map.TryPlace(hut.Id, human.HutSite))
        {
            Logger.LogDebug("Не удалось поставить шалаш на {Site}: место занято", human.HutSite);
            return false;
        }

        for (int i = 0; i < Hut.BRANCHES_REQUIRED; ++i)
        {
            _branches.Remove(pile[i]);
            Ids.DropId(pile[i].Id);
        }

        AddObject(hut);

        // Шалаш встаёт там, где житель складывал ветки, — то есть стены оказываются вокруг
        // того, кто в этот момент стоял на площадке. Здание непроходимо, и из него нет ни
        // одного разрешённого шага (шаг размером с человека остаётся внутри габарита),
        // поэтому всех, кого накрыло, выводим наружу: иначе они останутся замурованными.
        MoveOutOf(human.HutSite);

        // Сетка местности посчитана при старте мира, а шалаш появился только что: помечаем
        // его стены непроходимыми, иначе маршруты ведут внутрь них (см. TerrainGrid.MarkBlocked).
        Terrain.MarkBlocked(human.HutSite);

        human.AssignHouse(hut);
        human.SetBranchesAtSite(0);

        Logger.LogInformation("Житель {Name} построил шалаш", human.Name);

        return true;
    }

    /// <summary>
    /// Вывести всех жителей из-под габарита постройки: каждый ставится в кольце вокруг
    /// прямоугольника, начиная от его края, в первое место, куда <see cref="Map.TryMove"/>
    /// разрешает шаг.
    /// </summary>
    private void MoveOutOf(Rect rect)
    {
        if (rect.IsInvalid())
            return;

        foreach (var movable in _movables)
        {
            if (movable is Human human && rect.Contains(Map[human.Id].Pos))
                MoveOutOf(human, rect);
        }
    }

    /// <summary>Вывести одного жителя из-под габарита (см. <see cref="MoveOutOf(Rect)"/>).</summary>
    private void MoveOutOf(Human human, Rect rect)
    {
        var pos = Map[human.Id].Pos;

        if (!rect.Contains(pos))
            return;

        var size = Settings.CellsSize(Human.SIZE_CELLS);
        var step = Math.Max(size.Width, rect.Width * 0.02);

        for (int ring = 1; ring <= 40; ++ring)
        {
            var radius = rect.Width / 2 + step * ring;

            for (int i = 0; i < TREE_STAND_DIRECTIONS; ++i)
            {
                var angle = 2 * Math.PI * i / TREE_STAND_DIRECTIONS;
                var point = new Point(
                    rect.Center.X + Math.Cos(angle) * radius,
                    rect.Center.Y + Math.Sin(angle) * radius);

                if (!point.IsOnMap() || !Terrain.IsPassable(new Rect(point, size)))
                    continue;

                if (!Map.TryMove(human.Id, point - pos))
                    continue;

                human.ResetPath();
                return;
            }
        }
    }

    /// <summary>
    /// Тестовый крючок: положить ветку в точку — так --probe собирает шалаш руками,
    /// не дожидаясь, пока житель натрясёт тридцать веток. <paramref name="ownerId"/> —
    /// житель, которому ветка принадлежит (--probe проверяет, что чужие её не берут).
    /// </summary>
    internal Branch SpawnBranchAt(Point point, int ownerId = Branch.NO_OWNER)
    {
        if (ownerId == Branch.NO_OWNER)
            return PutBranchAt(point);

        var branch = new Branch(Ids.NewTransientId(), Settings);

        // без падения: ветка уже лежит, но она чья-то
        branch.Drop(point, Point.INVALID, ownerId, double.NegativeInfinity);
        _branches.Add(branch);

        return branch;
    }

    /// <summary>Положить на землю новую ничью ветку — она лежит с этого момента, а не падает.</summary>
    private Branch PutBranchAt(Point point, int sourceTree = Branch.NO_TREE)
    {
        var branch = new Branch(Ids.NewTransientId(), Settings);

        branch.Put(point, sourceTree);
        _branches.Add(branch);

        return branch;
    }

    /// <summary>
    /// Тестовый крючок: убрать с земли все ветки. Нужно --probe: ленивый житель без
    /// добычи (см. <see cref="Perks"/>) должен бродить, а не идти к дереву.
    /// </summary>
    internal void ClearBranches() => _branches.RemoveAll(branch => branch.IsFree);

    /// <summary>Тестовый крючок: поставить созревание ветки у дерева (--probe, --shelter).</summary>
    internal void SetBranchCharge(ForestObstacle tree, double charge) => tree.SetBranchCharge(charge);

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

