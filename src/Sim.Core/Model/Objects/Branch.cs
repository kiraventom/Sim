using Sim.Geometry;

namespace Sim.Model.Objects;

/// <summary>
/// Ветка — отдельный предмет мира: она либо лежит на земле, либо едет в руках у жителя
/// (в руках — ровно одна, «инвентарей» в мире нет).
/// </summary>
/// <remarks>
/// Ветка **не ставится на карту** (<see cref="Map"/>) и не участвует в маршрутах: она ничего
/// не блокирует и никого не толкает, поэтому ей нужна только своя точка. За это же её не
/// видно в сетке занятости: место под шалаш считается свободным, пока на нём лежат ветки.
///
/// Ветка появляется, когда дерево роняет её само (раз в две недели) или когда её вытряс
/// житель (час тряски — см. <see cref="Objects.Obstacles.ForestObstacle"/>).
/// </remarks>
internal sealed class Branch : SimObject
{
    /// <summary>
    /// Размер ветки на земле: 0.6 м — её видно и на общем виде карты, и в зуме,
    /// а места она не занимает.
    /// </summary>
    public const double SIZE_METERS = 0.6;

    public Branch(int id, WorldSettings settings) : base(id, settings.CellsSize(WorldSettings.Meters(SIZE_METERS)))
    {
    }

    /// <summary>Где ветка: на земле или в руках (тогда точку каждый тик обновляет житель).</summary>
    public Point Pos { get; private set; } = Point.INVALID;

    /// <summary>Ветку ещё никто не поднял: только такие выбирают себе жители.</summary>
    public bool IsFree { get; private set; } = true;

    /// <summary>Ветка поехала вместе с несущим жителем или её положили в новое место.</summary>
    internal void MoveTo(Point pos) => Pos = pos;

    /// <summary>Житель взял ветку в руки.</summary>
    internal void Take() => IsFree = false;

    /// <summary>Житель положил ветку на землю (у своего шалаша).</summary>
    internal void Put(Point pos)
    {
        Pos = pos;
        IsFree = true;
    }

    public override string ToString() => $"Branch {Id} at {Pos}, free {IsFree}";
}
