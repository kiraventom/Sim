using Sim.Model;
using Sim.Model.Generation;
using Sim.Model.Objects.Obstacles;

namespace Sim.Host;

internal class ObstacleFactory(IdContainer idContainer, WorldSettings settings)
{
    /// <summary>Собрать препятствие нужного типа по готовой фигуре из генератора ландшафта.</summary>
    public Obstacle Build(LandscapeItem item)
    {
        var id = idContainer.NewId();

        return item.Kind switch
        {
            ObstacleKind.Lake => new LakeObstacle(id, item.Parts),
            ObstacleKind.River => new RiverObstacle(id, item.Parts, item.FlowTarget, settings.RiverCurrent),
            ObstacleKind.Forest => new ForestObstacle(id, item.Parts),
            _ => new RockObstacle(id, item.Parts),
        };
    }
}
