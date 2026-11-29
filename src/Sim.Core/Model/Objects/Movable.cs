using Sim.Geometry;
using Sim.Utils;

namespace Sim.Model.Objects;

internal abstract class Movable : SimObject
{
    /// <summary>Пауза в тиках после неудачи: зажатому в углу не надо пересобирать путь 60 раз в секунду.</summary>
    private const int FAILED_PATH_COOLDOWN = 10;

    /// <summary>Сколько тиков полной неподвижности считаем застреванием.</summary>
    private const int STILL_LIMIT = 10;

    /// <summary>
    /// Сколько тиков без приближения к узлу — тоже застревание: в реке с сильным течением
    /// житель может «кружить» вокруг узла, двигаясь, но не приближаясь.
    /// </summary>
    private const int NO_APPROACH_LIMIT = 90;

    private int PathCooldown;
    private Point? LastTargetPoint;
    private Point? LastPosition;
    private double LastTargetDistance;
    private int StillTicks;
    private int NoApproachTicks;

    private PathProfiler Profiler { get; }
    private TerrainGrid Terrain { get; }

    /// <summary>Текущий план движения. Ставится на паузу, если на тик не хватило бюджета поиска.</summary>
    private PathProfile Profile { get; set; } = PathProfile.None;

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
        UpdateProfile(pos);

        if (Path is null)
            return Point.ZERO;

        var target = Path.TargetPoint;

        if (WentNowhere(pos, target))
            return Point.ZERO;

        return MovementPlanner.Step(Terrain, pos, target, Speed);
    }

    /// <summary>
    /// Проверка «стоим на месте»: если к текущему узлу не приближаемся NO_PROGRESS_LIMIT тиков
    /// (снос смывает, упёрлись, ждём бюджет), план пересобираем — стоять навсегда житель не должен.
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

        // не сдвинулись вообще (упёрлись, ждём бюджет, стоим)
        StillTicks = CMP.Equals(pos, LastPosition!.Value, Speed * 0.02) ? StillTicks + 1 : 0;

        // двигаемся, но к узлу не приближаемся (снос кружит вокруг)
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

    /// <summary>Безопасен ли прямой шаг к цели: не в воду и не в непроходимое.</summary>
    private bool CanWalkStraight(Point pos, Point target)
    {
        var next = pos + MovementPlanner.GetDirectOffset(pos, target, Speed);

        return Terrain.IsPassable(next) && Terrain.DriftAt(next).IsZero();
    }

    private void UpdateProfile(Point pos)
    {
        if (PathCooldown > 0)
        {
            --PathCooldown;
            return;
        }

        if (Profile.IsProvisional)
            Profile = PathProfile.None;

        if (Profile.IsReady)
        {
            Path.UpdateTarget(pos);

            if (!Path.IsCovered)
                return;

            // дошли до конца: план исполнен, следующий тик спланирует дальше
            Profile = PathProfile.None;
        }

        var target = GetNewTarget();

        if (CMP.Equals(pos, target))
            return;

        var profile = Profiler.Plan(pos, target, Speed);

        switch (profile.Kind)
        {
            case PathProfileKind.Pending:
                // бюджет построений на этот тик исчерпан. Прямой шаг делаем, только если он
                // не ведёт в воду: идти «наугад» в реку — это ровно то, из-за чего житель
                // раньше застревал в течении и не мог оттуда выбраться
                if (!CanWalkStraight(pos, target))
                    return;

                Profile = new PathProfile(PathProfileKind.Pending, Path.FromPoints([pos, target])) { IsProvisional = true };
                return;

            case PathProfileKind.Failed:
                PathCooldown = FAILED_PATH_COOLDOWN;
                OnPathBuildFailed();
                return;

            default:
                Profile = profile;
                return;
        }
    }
}
