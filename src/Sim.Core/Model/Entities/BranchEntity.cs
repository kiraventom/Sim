using Sim.Geometry;
using Sim.Host;

namespace Sim.Model.Entities;

/// <summary>
/// Ветка в снапшоте: лежит на земле, едет в руках у жителя или ещё падает с кроны.
/// Отдельный вид, а не препятствие: ветка ничего не блокирует, а её место меняется
/// каждый тик, когда её несут.
/// </summary>
public readonly struct BranchEntity(int id, RectI rect, bool carried, int fallHeight, int carryHeight) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Несут в руках: рисуется на уровне рук и поверх жителей, а не на земле.</summary>
    public bool Carried => carried;

    /// <summary>
    /// На сколько ветка поднята над своим местом, потому что её несут в руках (в тех же
    /// единицах, что и <see cref="Rect"/>, — в клетках карты). В руках она на уровне рук
    /// жителя (см. <c>Branch.CARRY_HEIGHT</c>), а не у него под ногами.
    /// </summary>
    public int CarryHeight => carryHeight;

    /// <summary>
    /// На сколько ветка ещё выше своего места (в клетках): она только что сорвалась с кроны
    /// и летит вниз. 0 — уже лежит.
    /// Только для картинки: в мире ветка лежит на земле с первого тика.
    /// </summary>
    public int FallHeight => fallHeight;
}
