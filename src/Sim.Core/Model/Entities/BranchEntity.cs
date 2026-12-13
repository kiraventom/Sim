using Sim.Geometry;
using Sim.Host;

namespace Sim.Model.Entities;

/// <summary>
/// Ветка в снапшоте: лежит на земле или едет в руках у жителя. Отдельный вид, а не
/// препятствие: ветка ничего не блокирует, а её место меняется каждый тик, когда её несут.
/// </summary>
public readonly struct BranchEntity(int id, RectI rect, bool carried) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Несут в руках: рисуется чуть выше подошвы жителя, а не на земле.</summary>
    public bool Carried => carried;
}
