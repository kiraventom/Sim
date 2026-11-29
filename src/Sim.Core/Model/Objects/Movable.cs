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
    private TerrainGrid Terrain { get; }

    public override bool HasCollision { get; } = false;

    public Movable(PathBuilderFactory pathBuilderFactory, TerrainGrid terrain, int id, Size size) : base(id, size)
    {
        Terrain = terrain;
        PathBuilder = pathBuilderFactory.Build(Id);
    }

    public double Speed { get; protected init; }

    public Path Path { get; private set; }

    public Point GetMoveOffset(Point pos)
    {
        UpdatePath(pos);

        if (Path is null)
            return Point.ZERO;

        return GetTerrainAwareOffset(pos, Path.TargetPoint);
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

    /// <summary>
    /// Шаг не удался (упёрлись в стену). Путь считаем несбывшимся: со следующего тика
    /// житель перестроит его от того места, где реально стоит.
    /// </summary>
    public void OnMoveBlocked()
    {
        Path = null;
        PathCooldown = FAILED_PATH_COOLDOWN;
    }

    /// <summary>Вызывается, когда путь к цели не построился: задача, скорее всего, недостижима.</summary>
    protected virtual void OnPathBuildFailed()
    {
    }

    /// <summary>
    /// Шаг с учётом местности: в лесу медленнее, в реке медленнее и сносит течением.
    /// Отдельно следим, чтобы снос не протащил жителя мимо узла пути — иначе он будет
    /// дрожать вокруг узла и никогда не дойдёт.
    /// </summary>
    private Point GetTerrainAwareOffset(Point pos, Point target)
    {
        var offset = Terrain.Apply(pos, GetDirectMoveOffset(pos, target));

        var toTarget = target - pos;
        var length = toTarget.Length;

        if (length <= 0)
            return Point.ZERO;

        var direction = toTarget.Normalize();
        var along = offset.X * direction.X + offset.Y * direction.Y;

        return along >= length ? toTarget : offset;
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

            var result = PathBuilder.TryBuildPath(pos, target, out var path);

            if (result == PathBuildResult.Built)
            {
                Path = path;
                return;
            }

            // на этот тик бюджет построений исчерпан — просто подождём следующего,
            // задачу не бросаем и паузу не включаем
            if (result == PathBuildResult.Deferred)
                return;

            PathCooldown = FAILED_PATH_COOLDOWN;
            OnPathBuildFailed();
        }
    }
}
