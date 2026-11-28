using Sim.Geometry;

namespace Sim.Model.Objects;

internal abstract class SimObject(int id, Size size)
{
    private readonly Semaphore _semaphore = new();

    public int Id { get; } = id;
    public Size Size { get; } = size;
    public virtual bool HasCollision => false; // TODO Remove collision altogether, it's useless

    /// <summary>Блокирует ли объект луч и путь. Жители друг друга не блокируют, а стены обходятся.</summary>
    public virtual bool BlocksPath => false;

    /// <summary>
    /// Стартовый прямоугольник: сначала ищем место, не налезающее на стены и дома,
    /// а если такого нет (очень плотный мир) — берём любое, как раньше.
    /// </summary>
    public virtual Rect RandStartRect(Map map)
    {
        var rect = map.RandomFreeRectForPath(Size);
        return rect.IsInvalid() ? map.RandomFreeRect(Size) : rect;
    }

    protected bool IsSemaphoreSet() => _semaphore.IsSet(this);
    protected SemaphoreObject Semaphore() => _semaphore.SetOnce(this);
}

