using Sim.Geometry;
using Sim.Host;

namespace Sim.Model.Entities;

public readonly struct HumanEntity(int id, RectI rect, string name, bool lying) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Имя жителя: и в списке, и в подписи на карте, и в панели деталей.</summary>
    public string Name => name;

    /// <summary>
    /// Отдыхает или спит — значит лежит. На карте такой житель повёрнут на бок
    /// (см. <c>SpritePainter.DrawHuman</c>), и область тапа у него ниже, чем у стоящего.
    /// </summary>
    public bool IsLying => lying;
}
