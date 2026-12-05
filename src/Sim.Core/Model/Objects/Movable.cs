using System;
using Sim.Geometry;
using Sim.Utils;

namespace Sim.Model.Objects;

internal abstract class Movable : SimObject
{
    /// <summary>Пауза в тиках после неудачи: зажатому в углу не надо пересобирать путь 60 раз в секунду.</summary>
    private const int FAILED_PATH_COOLDOWN = 10;

    /// <summary>Сколько тиков полной неподвижности считаем застреванием.</summary>
    private const int STILL_LIMIT = 20;

    /// <summary>
    /// Сколько тиков без приближения к узлу — тоже застревание: в реке с сильным течением
    /// житель может «кружить» вокруг узла, двигаясь, но не приближаясь.
    /// </summary>
    private const int NO_APPROACH_LIMIT = 120;

    /// <summary>
    /// Сколько направлений перебираем вокруг цели, когда прямой шаг не безопасен.
    ///
    /// Раньше было три поворота в каждую сторону (±103°), и этого не хватало: у берега озера
    /// или в узком проходе между домами свободным остаётся узкий сектор, все кандидаты попадали
    /// в непроходимое — и житель стоял на месте, хотя выйти было куда. Полный круг из 16
    /// направлений стоит 16 проверок по клеткам и только в тот тик, когда шагать некуда.
    /// </summary>
    private const int SIDESTEP_DIRECTIONS = 16;

    /// <summary>Обходим сначала ближние повороты (в обе стороны), потом всё дальше, до «назад».</summary>
    private static readonly double[] SIDESTEP_SIGNS = [1, -1];

    private int PathCooldown;
    private Point? LastTargetPoint;
    private Point? LastPosition;
    private double LastTargetDistance;
    private int StillTicks;
    private int NoApproachTicks;

    /// <summary>Прямые маршруты считаем здесь же, в тике: это одна проверка по клеткам.</summary>
    private PathProfiler Profiler { get; }

    /// <summary>Всё остальное ищет отдельный поток — A* в тик не влезает.</summary>
    private PathPlanner Planner { get; }

    private TerrainGrid Terrain { get; }

    /// <summary>Текущий план движения. Пустой, пока бюджет поиска на тик не дал его построить.</summary>
    private PathProfile Profile { get; set; } = PathProfile.None;

    /// <summary>Цель последнего планирования — нужна для шага «наугад», когда плана нет.</summary>
    private Point PlanTarget = Point.INVALID;

    /// <summary>
    /// В какую сторону обходили в прошлый раз (+1/−1, 0 — не обходили). Нужна, чтобы у стены
    /// житель продолжал обход в ту же сторону: без этого соседняя точка давала первый
    /// безопасный поворот с другой стороны, и житель шагал вперёд-назад через тик.
    /// </summary>
    private int SidestepSide;

    /// <summary>
    /// Направление прошлого шага. Из безопасных направлений выбираем то, что ближе к нему:
    /// иначе у препятствия житель разворачивается через тик — соседняя точка даёт первым
    /// другой поворот, и он качается на месте вместо того, чтобы обойти.
    /// </summary>
    private Point LastStep = Point.ZERO;

    /// <summary>Что именно попросили у потока поиска: цель после подмены (в воде — берег).</summary>
    private Point RequestedTarget = Point.INVALID;

    /// <summary>Зачем просили — задача на тот момент. По этим двум полям и узнаём свой ответ.</summary>
    private Point RequestedGoal = Point.INVALID;

    /// <summary>
    /// Шаг без плана: житель не стоит, а идёт к цели, обходя вбок то, во что входить нельзя.
    /// Стоять нельзя — на паузе поиска жители выглядели «залипшими».
    /// </summary>
    private Point FallbackStep;

    public override bool HasCollision { get; } = false;

    public Movable(PathProfiler profiler, PathPlanner planner, TerrainGrid terrain, int id, Size size) : base(id, size)
    {
        Profiler = profiler;
        Planner = planner;
        Terrain = terrain;
    }

    public double Speed { get; protected init; }

    /// <summary>
    /// Сдвинулся ли объект в прошлом тике. Нужно потребностям: усталость копится,
    /// только пока житель идёт, а не пока он стоит на водопое или отдыхает.
    /// </summary>
    public bool IsMoving { get; private set; }

    public Path Path => Profile.Path;

    public Point GetMoveOffset(Point pos)
    {
        FallbackStep = Point.ZERO;

        UpdateProfile(pos);

        var offset = Path is null ? FallbackStep : StepAlongPath(pos);

        IsMoving = !offset.IsZero();

        // запоминаем направление последнего шага: около препятствия оно и держит жителя
        // от «шаг вперёд — шаг назад» через тик
        if (IsMoving)
            LastStep = offset;

        return offset;
    }

    /// <summary>Шаг по текущему маршруту, с обходом, если отрезок плана больше не годится.</summary>
    private Point StepAlongPath(Point pos)
    {
        var target = Path.TargetPoint;

        if (WentNowhere(pos, target))
            return Point.ZERO;

        var step = MovementPlanner.Step(Terrain, pos, target, Speed);

        if (CanWalk(pos, pos + step))
        {
            SidestepSide = 0;
            return step;
        }

        // Шаг по плану ведёт в непроходимое. Так бывает, когда житель сошёл с линии плана
        // (обход, шаг вбок) — и следующий отрезок от его НЫНЕШНЕЙ точки уже не годится.
        // Маршрут считался от прежней точки, поэтому просим новый от текущей, а этот тик
        // идём вбок: держаться за старый план — значит дёргаться у стены через тик.
        //
        // Отдельно про то, почему нельзя просто шагнуть: войдя в непроходимую клетку,
        // житель остаётся там навсегда — вокруг всё непроходимо, шагать некуда.
        Profile = PathProfile.None;
        return SafeStep(pos, target);
    }

    /// <summary>
    /// Шаг не удался (упёрлись в стену). План считаем несбывшимся: со следующего тика
    /// житель спланирует заново от того места, где реально стоит.
    /// </summary>
    public void OnMoveBlocked()
    {
        Profile = PathProfile.None;
        PathCooldown = FAILED_PATH_COOLDOWN;
    }

    /// <summary>
    /// Бросить текущий маршрут, не трогая план.
    ///
    /// Нужно, когда сменилась задача плана: жажда прервала прогулку, наступила ночь.
    /// Готовый маршрут ведёт к прежней цели, и без сброса житель спокойно дошагал бы
    /// по нему до старой точки, а новая задача ждала бы конца дороги. Сброс — и уже
    /// следующий тик строит маршрут к новой цели.
    /// </summary>
    public void ResetPath()
    {
        Profile = PathProfile.None;
        PathCooldown = 0;
    }

    protected abstract Point GetNewTarget();

    /// <summary>Вызывается, когда путь к цели не построился: задача, скорее всего, недостижима.</summary>
    protected virtual void OnPathBuildFailed()
    {
    }

    private void UpdateProfile(Point pos)
    {
        if (Profile.IsReady)
        {
            Path.UpdateTarget(pos);

            if (!Path.IsCovered)
                return;

            // дошли до конца: план исполнен, следующий тик спланирует дальше
            Profile = PathProfile.None;
        }

        // готовый маршрут от потока поиска забираем до всего остального: пока он ехал,
        // житель шёл прямым/боковым шагом, и это могло уже привести его к цели
        if (Planner.TryTake(Id, out var planned) && IsAnswerTo(planned))
        {
            if (planned.Profile.IsReady)
            {
                Profile = planned.Profile;
                return;
            }

            if (planned.Profile.Kind == PathProfileKind.Pending)
            {
                // не успели в бюджет поиска — этот тик идём вбок, а маршрут попросим
                // снова после паузы: просить каждый тик бессмысленно
                PathCooldown = FAILED_PATH_COOLDOWN;
                FallbackStep = SafeStep(pos, PlanTarget);
                return;
            }

            if (planned.Profile.Kind == PathProfileKind.Failed)
            {
                // маршрута нет совсем — задача недостижима, её надо бросить,
                // иначе житель будет просить её бесконечно
                PathCooldown = FAILED_PATH_COOLDOWN;
                FallbackStep = SafeStep(pos, PlanTarget);
                OnPathBuildFailed();
                return;
            }

            // других вариантов ответа без маршрута нет: остальное — только с путём
        }

        if (PathCooldown > 0)
        {
            --PathCooldown;
            FallbackStep = SafeStep(pos, PlanTarget);
            return;
        }

        var target = GetNewTarget();
        PlanTarget = target;

        if (CMP.Equals(pos, target))
            return;

        var planningTarget = GetPlanningTarget(pos, target);

        // прямая по обычной земле — единственный случай, который считаем прямо в тике:
        // он стоит одну проверку по клеткам, а ждать его из потока поиска — лишний тик
        if (Profiler.TryBuildDirect(pos, planningTarget, out var direct))
        {
            Profile = direct;
            return;
        }

        // маршрут ищем в отдельном потоке: A* на телефоне стоит десятки миллисекунд
        // и в тик не влезает. Пока считают — идём к цели напрямую, обходя вбок то,
        // во что входить нельзя (стоять нельзя, это и выглядело как «залипание»)
        RequestedTarget = planningTarget;
        RequestedGoal = target;
        Planner.TryRequest(Id, pos, planningTarget, Speed);
        FallbackStep = SafeStep(pos, target);
    }

    /// <summary>
    /// Ответ на текущий запрос, а не на прошлый: пока маршрут считался, задача могла смениться
    /// (например, житель вошёл в дом), и старый маршрут ведёт в старую точку.
    ///
    /// Сравниваем не конец маршрута с целью, а то, что просили. Цель может быть недостижима
    /// буквально — центр дома: маршрут тогда честно кончается у ближайшей проходимой клетки,
    /// в 20–30 клетках от цели. По геометрии такой ответ навсегда считался «чужим»: житель
    /// шёл домой, выбрасывал каждый готовый маршрут, просил заново и стоял у дома. Ответ на
    /// свой запрос узнаётся точно: поток поиска возвращает цель, которую ему передали.
    /// </summary>
    private bool IsAnswerTo(PathPlanner.Result result) =>
        !PlanTarget.IsInvalid()
        && CMP.Equals(result.Requested, RequestedTarget)
        && CMP.Equals(PlanTarget, RequestedGoal);

    /// <summary>
    /// Куда планировать. Если житель в воде — сначала на берег, а если он вообще оказался
    /// в непроходимой клетке — на ближайшую проходимую: до неё близко, такой поиск всегда
    /// укладывается в бюджет, и житель не остаётся без плана там, где шагать некуда.
    /// </summary>
    private Point GetPlanningTarget(Point pos, Point target)
    {
        if (Terrain.IsPassable(pos) && Terrain.DriftAt(pos).IsZero())
            return target;

        var shore = Terrain.NearestDryPoint(pos);

        return shore.IsInvalid() ? target : shore;
    }

    /// <summary>
    /// Прямой шаг к цели; если так нельзя (вода, стена) — тот же шаг, повёрнутый вбок.
    /// Возвращает нулевой вектор только если безопасного направления нет вовсе.
    /// </summary>
    private Point SafeStep(Point pos, Point target)
    {
        if (target.IsInvalid())
            return Point.ZERO;

        var offset = MovementPlanner.GetDirectOffset(pos, target, Speed);
        var length = offset.Length;

        if (length <= 0)
            return Point.ZERO;

        if (CanStep(pos, pos + offset))
            return offset;

        var angle = Math.Atan2(offset.Y, offset.X);
        var turn = 2 * Math.PI / SIDESTEP_DIRECTIONS;

        var best = Point.ZERO;
        var bestScore = double.NegativeInfinity;
        var bestSide = 0;

        // Ближние повороты важнее дальних (отсюда штраф за номер шага), но из безопасных
        // направлений главное — продолжать прошлое движение, а не противоположное ему
        for (int step = 1; step <= SIDESTEP_DIRECTIONS / 2; ++step)
        {
            for (int index = 0; index < SIDESTEP_SIGNS.Length; ++index)
            {
                var sign = SignFor(index);
                var candidate = new Point(Math.Cos(angle + sign * step * turn), Math.Sin(angle + sign * step * turn)) * length;

                if (!CanStep(pos, pos + candidate))
                    continue;

                var momentum = candidate.X * LastStep.X + candidate.Y * LastStep.Y;
                var score = momentum / length - step * 1e-6;

                if (score <= bestScore)
                    continue;

                bestScore = score;
                best = candidate;
                bestSide = sign < 0 ? -1 : 1;
            }
        }

        if (best.IsZero())
            return Point.ZERO;

        SidestepSide = bestSide;
        return best;
    }

    /// <summary>Порядок поворотов: сначала та сторона, в которую обходили в прошлый раз.</summary>
    private double SignFor(int index)
    {
        var persist = SidestepSide < 0 ? -1 : 1;
        var first = index == 0;

        if (SidestepSide == 0)
            return SIDESTEP_SIGNS[index];

        return first ? persist : -persist;
    }

    /// <summary>
    /// Можно ли закончить шаг в этой точке: там проходимо.
    ///
    /// Проверяем именно конец шага. Середину проверять нельзя: житель не стоит в центре
    /// клетки, и середина короткого шага легко попадает в соседнюю непроходимую клетку,
    /// хотя оба конца — на проходимом. Из-за такой проверки шаг по маршруту «не проходил»,
    /// житель выбрасывал свежий маршрут и дёргался вбок через тик на месте.
    ///
    /// Если житель уже стоит в непроходимом (занесло течением, прижало к краю карты),
    /// выходить разрешено в любую сторону — иначе он остался бы там навсегда. За то, чтобы
    /// он шёл к проходимому, отвечает цель планирования (NearestDryPoint).
    /// </summary>
    private bool CanWalk(Point from, Point to) =>
        !Terrain.IsPassable(from) || Terrain.IsPassable(to);

    /// <summary>
    /// Шаг без плана — ещё и не в воду: без плана снос течением тащит не туда, а «шагом
    /// вбок» житель должен выходить на сушу, а не заходить глубже. Шаг по маршруту воду
    /// не запрещает: там режим со сносом уже учтён при построении маршрута.
    /// </summary>
    private bool CanStep(Point from, Point to) => CanWalk(from, to) && Terrain.DriftAt(to).IsZero();

    /// <summary>
    /// Проверка «стоим на месте»: если к текущему узлу не приближаемся (снос смывает,
    /// упёрлись, ждём бюджет), план пересобираем — стоять навсегда житель не должен.
    /// </summary>
    private bool WentNowhere(Point pos, Point target)
    {
        var distance = (target - pos).Length;

        if (LastTargetPoint is null || !CMP.Equals(LastTargetPoint.Value, target))
        {
            LastTargetPoint = target;
            LastTargetDistance = distance;
            LastPosition = pos;
            StillTicks = 0;
            NoApproachTicks = 0;
            return false;
        }

        StillTicks = CMP.Equals(pos, LastPosition!.Value, Speed * 0.02) ? StillTicks + 1 : 0;
        NoApproachTicks = distance < LastTargetDistance - Speed * 0.1 ? 0 : NoApproachTicks + 1;

        LastTargetDistance = distance;
        LastPosition = pos;

        if (StillTicks < STILL_LIMIT && NoApproachTicks < NO_APPROACH_LIMIT)
            return false;

        StillTicks = 0;
        NoApproachTicks = 0;
        LastTargetPoint = null;
        Profile = PathProfile.None;
        PathCooldown = FAILED_PATH_COOLDOWN;
        return true;
    }
}
