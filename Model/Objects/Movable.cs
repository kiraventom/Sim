using Sim.Geometry;
using Sim.Utils;

namespace Sim.Model.Objects;

internal abstract class Movable : SimObject
{
    /// <summary>Сколько раз пробуем построить путь за тик, прежде чем оставить объект на месте.</summary>
    private const int MAX_PATH_BUILD_ATTEMPTS = 1;

    /// <summary>Пауза в тиках после неудачи: зажатому в углу не надо пересобирать путь 60 раз в секунду.</summary>
    private const int FAILED_PATH_COOLDOWN = 10;

    private int PathCooldown;

    private PathBuilder PathBuilder { get; }
    private RaycasterFactory RaycasterFactory { get; }

    public override bool HasCollision { get; } = false;

    public Movable(RaycasterFactory raycasterFactory, PathBuilderFactory pathBuilderFactory, int id, Size size) : base(id, size)
    {
        RaycasterFactory = raycasterFactory;
        PathBuilder = pathBuilderFactory.Build(Id, Size, raycasterFactory);
    }

    public double Speed { get; protected init; }

    public Path Path { get; private set; }

    public Point GetMoveOffset(Point pos)
    {
        UpdatePath(pos);
        if (Path is null)
            return Point.ZERO;

        return GetDirectMoveOffset(pos, Path.TargetPoint);
    }

    internal Point GetDirectMoveOffset(Point pos, Point targetPos)
    {
        var traj = targetPos - pos;
        var direction = traj.Normalize();

        var offset = (direction * Speed);

        if (offset.Length >= traj.Length)
            offset = traj;

        return offset;
    }

    protected abstract Point GetNewTarget();

    /// <summary>Вызывается, когда путь к цели не построился: задача, скорее всего, недостижима.</summary>
    protected virtual void OnPathBuildFailed()
    {
    }

    private void UpdatePath(Point pos)
    {
        if (PathCooldown > 0)
        {
            --PathCooldown;
            return;
        }

        Path?.UpdateTarget(pos);

        if (Path is { IsCovered: false })
            return;

        Path = null;

        for (int attempt = 0; attempt < MAX_PATH_BUILD_ATTEMPTS && Path is null; ++attempt)
        {
            var target = GetNewTarget();
            if (CMP.Equals(pos, target))
                return;

            var pathBuilt = PathBuilder.TryBuildPath(pos, target, out var path);
            if (pathBuilt)
            {
                Path = path;
                return;
            }

            PathCooldown = FAILED_PATH_COOLDOWN;
            OnPathBuildFailed();
        }
    }
}
