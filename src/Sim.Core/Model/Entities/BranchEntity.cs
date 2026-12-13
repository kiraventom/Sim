using Sim.Geometry;
using Sim.Host;

namespace Sim.Model.Entities;

/// <summary>
/// Ветка в снапшоте: лежит на земле или едет в руках у жителя. Отдельный вид, а не
/// препятствие: ветка ничего не блокирует, а её место меняется каждый тик, когда её несут.
/// </summary>
public readonly struct BranchEntity(int id, RectI rect, bool carried, int fallHeight) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Несут в руках: рисуется чуть выше подошвы жителя, а не на земле.</summary>
    public bool Carried => carried;

    /// <summary>
    /// На сколько ветка ещё выше своего места (в тех же единицах, что и <see cref="Rect"/>, —
    /// в клетках карты): она только что сорвалась с кроны и летит вниз. 0 — уже лежит.
    /// Только для картинки: в мире ветка лежит на земле с первого тика.
    /// </summary>
    public int FallHeight => fallHeight;
}
