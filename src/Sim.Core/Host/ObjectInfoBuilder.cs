using Sim.Geometry;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;

namespace Sim.Host;

internal class ObjectInfoBuilder(Map map, WorldSettings settings)
{
    public string Build(SimObject obj)
    {
        if (obj is null)
            return new NullInfo().Text;

        var rect = map.Rects[obj.Id].ToEntityRect(settings);

        return obj switch
        {
            Human h => new HumanInfo(
                h.Id,
                h.Name,
                rect,
                h.Speed * settings.MapWidth * World.TICKS_PER_SECOND * WorldSettings.CELL_METERS,
                h.CurrentTaskTitle,
                h.NextTaskTitle,
                h.Thirst,
                h.Fatigue,
                h.FatigueFixed,
                h.Path?.Start.ToEntityPoint(settings) ?? PointI.INVALID,
                h.Path?.End.ToEntityPoint(settings) ?? PointI.INVALID).Text,
            _ => new DefaultInfo(obj.Id).Text,
        };
    }
}
