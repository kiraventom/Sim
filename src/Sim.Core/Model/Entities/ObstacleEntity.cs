using Sim.Geometry;
using Sim.Host;
using Sim.Model.Objects.Obstacles;

namespace Sim.Model.Entities;

public readonly struct ObstacleEntity(int id, RectI rect, ObstacleKind kind) : IRectEntity
{
    public int ObjectId => id;
    public RectI Rect => rect;

    /// <summary>Тип препятствия: по нему рендер выбирает цвет.</summary>
    public ObstacleKind Kind => kind;
}
