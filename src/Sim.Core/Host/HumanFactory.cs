using System.Collections.Generic;
using Sim.Model;
using Sim.Model.Objects;

namespace Sim.Host;

internal class HumanFactory(PlanFactory planFactory, PathBuilderFactory pathBuilderFactory, TerrainGrid terrain, IdContainer idContainer)
{
    private readonly HashSet<string> _takenNames = [];

    public Human Build()
    {
        var id = idContainer.NewId();
        var plan = planFactory.Build();
        var name = HumanNames.Pick(id, _takenNames);
        _takenNames.Add(name);

        return new Human(plan, pathBuilderFactory, terrain, id, name);
    }
}
