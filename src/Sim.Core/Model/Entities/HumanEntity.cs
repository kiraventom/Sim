using Sim.Geometry;
using Sim.Host;

namespace Sim.Model.Entities;

public readonly struct HumanEntity(int id, RectI rect, string name) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Имя жителя: и в списке, и в подписи на карте, и в панели деталей.</summary>
    public string Name => name;
}
