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

    /// <summary>На сколько поворачиваем направление, ища обход, когда прямой шаг не безопасен.</summary>
    private const double SIDESTEP_ANGLE = 0.6;

    private int PathCooldown;
    private Point? LastTargetPoint;
    private Point? LastPosition;
    private double LastTargetDistance;
    private int StillTicks;
    private int NoApproachTicks;

    private PathProfiler Profiler { get; }
    private TerrainGrid Terrain { get; }

    /// <summary>Текущий план движения. Пустой, пока бюджет поиска на тик не дал его построить.</summary>
    private PathProfile Profile { get; set; } = PathProfile.None;

    /// <summary>Цель последнего планирования — нужна для шага «наугад», когда плана нет.</summary>
    private Point PlanTarget = Point.INVALID;

    /// <summary>
    /// Шаг без плана: житель не стоит, а идёт к цели, обходя вбок то, во что входить нельзя.
    /// Стоять нельзя — на паузе поиска жители выглядели «залипшими».
    /// </summary>
    private Point FallbackStep;

    public override bool HasCollision { get; } = false;

    public Movable(PathProfiler profiler, TerrainGrid terrain, int id, Size size) : base(id, size)
    {
        Profiler = profiler;
        Terrain = terrain;
    }

    public double Speed { get; protected init; }

    public Path Path => Profile.Path;

    public Point GetMoveOffset(Point pos)
    {
        FallbackStep = Point.ZERO;

        UpdateProfile(pos);

        if (Path is null)
            return FallbackStep;

        var target = Path.TargetPoint;

        if (WentNowhere(pos, target))
            return Point.ZERO;

        return MovementPlanner.Step(Terrain, pos, target, Speed);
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

    protected abstract Point GetNewTarget();

    /// <summary>Вызывается, когда путь к цели не построился: задача, скорее всего, недостижима.</summary>
    protected virtual void OnPathBuildFailed()
    {
    }

    private void UpdateProfile(Point pos)
    {
        if (PathCooldown > 0)
        {
            --PathCooldown;
            FallbackStep = SafeStep(pos, PlanTarget);
            return;
        }

        if (Profile.IsReady)
        {
            Path.UpdateTarget(pos);

            if (!Path.IsCovered)
                return;

            // дошли до конца: план исполнен, следующий тик спланирует дальше
            Profile = PathProfile.None;
        }

        var target = GetNewTarget();
        PlanTarget = target;

        if (CMP.Equals(pos, target))
            return;

        var profile = Profiler.Plan(pos, GetPlanningTarget(pos, target), Speed);

        switch (profile.Kind)
        {
            case PathProfileKind.Pending:
                // бюджет поиска на этот тик исчерпан — идём к цели напрямую, обходя вбок
                // то, во что входить нельзя: стоять нельзя, это и выглядело как «залипание»
                FallbackStep = SafeStep(pos, target);
                return;

            case PathProfileKind.Failed:
                PathCooldown = FAILED_PATH_COOLDOWN;
                FallbackStep = SafeStep(pos, target);
                OnPathBuildFailed();
                return;

            default:
                Profile = profile;
                return;
        }
    }

    /// <summary>
    /// Куда планировать. Если житель в воде — сначала на берег: до него близко, такой поиск
    /// всегда укладывается в бюджет, и житель не остаётся в течении без плана.
    /// </summary>
    private Point GetPlanningTarget(Point pos, Point target)
    {
        if (Terrain.DriftAt(pos).IsZero())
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

        if (IsSafe(pos + offset))
            return offset;

        var angle = Math.Atan2(offset.Y, offset.X);

        foreach (var delta in new[] { SIDESTEP_ANGLE, -SIDESTEP_ANGLE, SIDESTEP_ANGLE * 2, -SIDESTEP_ANGLE * 2, SIDESTEP_ANGLE * 3, -SIDESTEP_ANGLE * 3 })
        {
            var candidate = new Point(Math.Cos(angle + delta), Math.Sin(angle + delta)) * length;

            if (IsSafe(pos + candidate))
                return candidate;
        }

        return Point.ZERO;
    }

    /// <summary>Безопасно ли встать в точку: проходимо и не в воду.</summary>
    private bool IsSafe(Point point) => Terrain.IsPassable(point) && Terrain.DriftAt(point).IsZero();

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
