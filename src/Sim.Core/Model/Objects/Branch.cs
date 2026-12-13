using System;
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

    /// <summary>
    /// Насколько ветка выше земли, когда её несут в руках, — **в ширинах жителя**: руки
    /// у спрайта на поясе, то есть над подошвой от 1.37 до 2.20 ширины фигуры
    /// (см. <c>SpritePainter.BuildHuman</c>). Берём низ пояса: ветка лежит в руках,
    /// а не висит на груди.
    ///
    /// Зачем: в руках ветка едет вместе с жителем (<see cref="Pos"/>), и без подъёма
    /// она рисовалась бы у его ног, то есть лежала бы на земле под ним.
    /// </summary>
    public const double CARRY_HEIGHT = 1.37;

    /// <summary>
    /// Сколько секунд мира ветка летит с кроны до земли. Только для картинки: на землю она
    /// ложится сразу (иначе житель ждал бы её и в маршрутах было бы лишнее состояние).
    /// </summary>
    public const double FALL_SECONDS = 0.8;

    /// <summary>Ветка ничья: её может подобрать любой житель.</summary>
    public const int NO_OWNER = -1;

    public Branch(int id, WorldSettings settings) : base(id, settings.CellsSize(WorldSettings.Meters(SIZE_METERS)))
    {
    }

    /// <summary>Где ветка: на земле или в руках (тогда точку каждый тик обновляет житель).</summary>
    public Point Pos { get; private set; } = Point.INVALID;

    /// <summary>Ветку ещё никто не поднял: только такие выбирают себе жители.</summary>
    public bool IsFree { get; private set; } = true;

    /// <summary>
    /// Чья это ветка: id жителя, который её вытряс (<see cref="NO_OWNER"/> — ничья).
    ///
    /// Своё житель узнаёт, чужое не берёт: иначе трясёшь дерево час, отходишь отдохнуть —
    /// и ветку уносит сосед. Ветка, упавшая сама, ничья: её подбирает первый, кто дошёл.
    /// </summary>
    public int Owner { get; private set; } = NO_OWNER;

    /// <summary>Откуда ветка падает — точка в кроне дерева (только для картинки).</summary>
    public Point FallFrom { get; private set; } = Point.INVALID;

    /// <summary>Когда по часам мира ветка долетает до земли (<see cref="FALL_SECONDS"/>).</summary>
    public double FallEndsAt { get; private set; } = double.NegativeInfinity;

    /// <summary>Сколько ветки ещё в воздухе: 1 — только сорвалась, 0 — уже лежит или её несут.</summary>
    public double FallRemainder(double now)
    {
        if (FallFrom.IsInvalid() || now >= FallEndsAt)
            return 0;

        return Math.Clamp((FallEndsAt - now) / FALL_SECONDS, 0, 1);
    }

    /// <summary>Ветка поехала вместе с несущим жителем или её положили в новое место.</summary>
    internal void MoveTo(Point pos) => Pos = pos;

    /// <summary>Житель взял ветку в руки: она больше не падает и больше не чья-то.</summary>
    internal void Take()
    {
        IsFree = false;
        Owner = NO_OWNER;
        Land();
    }

    /// <summary>
    /// Ветка упала с дерева: легла в <paramref name="pos"/> и теперь принадлежит тому,
    /// кто её вытряс. С <paramref name="from"/> она начинает падать — это видно на карте.
    /// </summary>
    internal void Drop(Point pos, Point from, int owner, double endsAt)
    {
        Pos = pos;
        IsFree = true;
        Owner = owner;
        FallFrom = from;
        FallEndsAt = endsAt;
    }

    /// <summary>Житель положил ветку на землю (у своего шалаша) — она снова ничья.</summary>
    internal void Put(Point pos)
    {
        Pos = pos;
        IsFree = true;
        Owner = NO_OWNER;
        Land();
    }

    /// <summary>Ветка на земле: падать больше не с чего.</summary>
    private void Land()
    {
        FallFrom = Point.INVALID;
        FallEndsAt = double.NegativeInfinity;
    }

    public override string ToString() => $"Branch {Id} at {Pos}, free {IsFree}, owner {Owner}";
}
