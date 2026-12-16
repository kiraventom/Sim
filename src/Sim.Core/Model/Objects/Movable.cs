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

    protected TerrainGrid Terrain { get; }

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
    /// Во сколько раз текущий тик длиннее обычного (1/60 с).
    ///
    /// Мир на высоком темпе продвигается не числом тиков, а длиной шага
    /// (см. <see cref="World.DeltaSeconds"/>), поэтому всё, что было «за тик» —
    /// шаг, снос течением, допуски «сдвинулся/приблизился», — умножается на это число.
    /// </summary>
    private double _stepScale = 1.0;

    /// <summary>Длина шага за текущий тик: скорость (клетки за 1/60 с) × масштаб тика.</summary>
    private double StepLength => Speed * _stepScale;

    /// <summary>
    /// Сдвинулся ли объект в прошлом тике. Нужно потребностям: усталость копится,
    /// только пока житель идёт, а не пока он стоит на водопое или отдыхает.
    /// </summary>
    public bool IsMoving { get; private set; }

    public Path Path => Profile.Path;

    public Point GetMoveOffset(Point pos, double seconds)
    {
        FallbackStep = Point.ZERO;

        _stepScale = seconds > 0 ? seconds / World.SECONDS_PER_TICK : 1.0;

        UpdateProfile(pos);

        var offset = Path is null ? FallbackStep : StepAlongPath(pos);

        // Длинный шаг режем по местности: проверять только конец нельзя —
        // на ×256 один шаг — это десятки клеток и стена между ними.
        offset = ClipStep(pos, offset);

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
        // на высоком темпе шаг длиннее расстояния между узлами — целимся в самый далёкий
        // узел в пределах шага, иначе житель «ползёт по узлам» и идёт медленнее номинала
        var target = Path.AimPoint(pos, StepLength);

        if (WentNowhere(pos, target))
            return Point.ZERO;

        var step = MovementPlanner.Step(Terrain, pos, target, StepLength, _stepScale);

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

        // Заявка, которая ещё считается в потоке поиска, тоже бросается: ответа на неё
        // житель уже не ждёт (задача сменилась или его перенесли — см. World.MoveToBed и
        // MoveNear в тестах). Без этого пришедший через тик-два ответ принимался как свой
        // (см. IsAnswerTo) и уводил жителя по старому маршруту — например, от ветки,
        // которая лежит у него под ногами.
        PlanTarget = Point.INVALID;
        RequestedTarget = Point.INVALID;
        RequestedGoal = Point.INVALID;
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

            if (planned.Profile.Kind is PathProfileKind.Pending or PathProfileKind.None)
            {
                // не успели в бюджет поиска (или поиск не дал ответа) — этот тик идём вбок,
                // а маршрут попросим снова после паузы: просить каждый тик бессмысленно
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
            // (None и Pending разобраны выше, Failed — тоже)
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

        // На высоком темпе маршруты не строятся: прогулка в мире занимает секунды мира,
        // а тик — уже секунды сам по себе, то есть маршрут устаревает быстрее, чем строится
        // (замерено на ×256: 8–9 тыс. заявок/с, из них в работу уходят десятки).
        if (!Planner.Enabled)
        {
            PathCooldown = NO_PATH_COOLDOWN;
            FallbackStep = SafeStep(pos, target);

            // идти некуда вовсе — не держимся за эту цель, новую выбираем сразу:
            // на высоком темпе «пауза» в 30 тиков — это полминуты мира стоя
            if (FallbackStep.IsZero())
                PathCooldown = 0;

            return;
        }

        Planner.TryRequest(Id, pos, planningTarget, StepLength);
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

        var offset = MovementPlanner.GetDirectOffset(pos, target, StepLength);
        var length = offset.Length;

        if (length <= 0)
            return Point.ZERO;

        // Обычный темп: шаг короче клетки, проверять конец шага достаточно — как было.
        if (_stepScale <= 1.5)
        {
            if (CanStep(pos, pos + offset))
                return offset;

            return ChooseSidestep(pos, offset, length);
        }

        // Высокий темп: шаг — десятки клеток, и «свободное направление на всю длину»
        // в лесу, у домов и у края карты почти не находится: житель просто вставал
        // (поймано на телефоне на ×256 — все стоят с задачей «гуляет» и без маршрута).
        // Поэтому направление выбираем на короткой пробе, а идём на полную длину,
        // обрезая её по местности: сначала «куда вообще можно», потом «как далеко».
        return WalkClipped(pos, offset, length);
    }

    /// <summary>
    /// Шаг при высоком темпе: каждый кандидат режется по местности, и берётся лучший из
    /// частичных.
    ///
    /// Зачем так: на ×256 шаг — это ~18 клеток, и «свободное направление на всю длину»
    /// в лесу, у домов и у края карты почти не находится. Старое правило требовало именно
    /// полной длины — и все жители вставали (поймано на телефоне, лечится этим).
    /// Пробовать направления «на коротком отрезке» тоже не годится: отрезок может быть
    /// свободен, а полная длина в том же направлении упирается в стену — тогда шаг
    /// обрезается в ноль. Поэтому режем сразу полную длину.
    /// </summary>
    private Point WalkClipped(Point pos, Point offset, double length)
    {
        var best = ClipStep(pos, offset);
        var bestScore = LongStepScore(best, length, offset);
        var bestSide = 0;

        var angle = Math.Atan2(offset.Y, offset.X);
        var turn = 2 * Math.PI / SIDESTEP_DIRECTIONS;

        // Ближние повороты важнее дальних (штраф за номер шага): житель обходит
        // препятствие, а не разворачивается назад
        for (int step = 1; step <= SIDESTEP_DIRECTIONS / 2; ++step)
        {
            for (int index = 0; index < SIDESTEP_SIGNS.Length; ++index)
            {
                var sign = SignFor(index);
                var candidate = new Point(Math.Cos(angle + sign * step * turn), Math.Sin(angle + sign * step * turn)) * length;
                var clipped = ClipStep(pos, candidate);
                var score = LongStepScore(clipped, length, offset) - step * 1e-6;

                if (score <= bestScore)
                    continue;

                bestScore = score;
                best = clipped;
                bestSide = sign < 0 ? -1 : 1;
            }
        }

        if (best.IsZero())
            return Point.ZERO;

        SidestepSide = bestSide;
        return best;
    }

    /// <summary>
    /// Насколько хорош шаг на высоком темпе: сколько удалось пройти и насколько это
    /// продолжает нужное направление. Первое важнее: лучше немного вбок, чем стоять.
    /// </summary>
    private static double LongStepScore(Point step, double length, Point wanted)
    {
        if (step.IsZero())
            return double.NegativeInfinity;

        var progressed = step.Length / length;

        // продолжение нужного направления взвешено длиной шага: длинный шаг «почти
        // туда» лучше короткого «ровно туда» — иначе житель топчется у стены
        var momentum = (step.X * wanted.X + step.Y * wanted.Y) / (length * length);

        return progressed + momentum;
    }

    /// <summary>Шаг вбок на обычном темпе: кандидаты проверяются целиком, как было раньше.</summary>
    private Point ChooseSidestep(Point pos, Point offset, double length)
    {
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
    /// Сколько тиков житель идёт без маршрута, прежде чем снова спросить план.
    /// Нужно только когда маршруты на этом темпе отключены (см. <see cref="PathPlanner.Enabled"/>):
    /// каждый тик заново выбирать цель прогулки — это дорогая случайная выборка по карте.
    /// </summary>
    private const int NO_PATH_COOLDOWN = 3;

    /// <summary>
    /// Урезать шаг до безопасной длины: идём по отрезку с шагом сетки местности и
    /// останавливаемся перед первой непроходимой точкой.
    ///
    /// Зачем: <see cref="Map.TryMove"/> проверяет только конечный прямоугольник, а на высоком
    /// темпе один шаг — десятки клеток (на ×256 это ~13, на ×1024 — сотни). Без такой
    /// проверки житель перескакивал бы стену дома целиком.
    /// </summary>
    private Point ClipStep(Point pos, Point offset)
    {
        var length = offset.Length;

        if (length <= 0)
            return offset;

        // Уже стоим в непроходимом (бывает у берега или после переноса) — не запираем
        // себя совсем: выйти важнее, чем не войти, поэтому шаг пускаем как раньше
        if (!Terrain.IsPassable(pos))
            return offset;

        var cell = Terrain.CellSize;
        var samples = cell > 0 ? (int)Math.Ceiling(length / cell) : 1;

        if (samples <= 1)
            return Terrain.IsPassable(pos + offset) ? offset : Point.ZERO;

        var last = pos;

        for (int i = 1; i <= samples; ++i)
        {
            var point = pos + offset * (i / (double)samples);

            if (!Terrain.IsPassable(point))
                return last - pos;

            last = point;
        }

        return offset;
    }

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

        StillTicks = CMP.Equals(pos, LastPosition!.Value, StepLength * 0.02) ? StillTicks + 1 : 0;
        NoApproachTicks = distance < LastTargetDistance - StepLength * 0.1 ? 0 : NoApproachTicks + 1;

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
