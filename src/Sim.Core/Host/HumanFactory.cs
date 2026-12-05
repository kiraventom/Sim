using System.Collections.Generic;
using Sim.Model;
using Sim.Model.Objects;

namespace Sim.Host;

internal class HumanFactory(PlanFactory planFactory, PathProfiler pathProfiler, PathPlanner pathPlanner, TerrainGrid terrain, IdContainer idContainer, WorldSettings settings)
{
    private readonly HashSet<string> _takenNames = [];

    public Human Build()
    {
        var id = idContainer.NewId();
        var plan = planFactory.Build();
        var name = HumanNames.Pick(id, _takenNames);
        _takenNames.Add(name);

        return new Human(plan, pathProfiler, pathPlanner, terrain, id, name, settings);
    }
}
