using Sim.Geometry;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;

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
                Shelter(h),
                h.PerkText,
                h.Path?.Start.ToEntityPoint(settings) ?? PointI.INVALID,
                h.Path?.End.ToEntityPoint(settings) ?? PointI.INVALID).Text,
            Hut hut => new HutInfo(hut.Id, hut.Owner?.Name).Text,
            _ => new DefaultInfo(obj.Id).Text,
        };
    }

    /// <summary>
    /// Что с жильём: шалаш строится, построен — или места под него ещё нет. Ветка в руках
    /// тоже здесь: по ней видно, чем житель занят прямо сейчас.
    /// </summary>
    private static string Shelter(Human human)
    {
        if (!human.Homeless)
            return "шалаш построен";

        var state = human.HutSite.IsInvalid()
            ? "шалаш: место ещё не выбрано"
            : $"шалаш: веток {human.HutBranches} из {Hut.BRANCHES_REQUIRED}";

        return human.Carried is null ? state : state + ", ветка в руках";
    }
}
