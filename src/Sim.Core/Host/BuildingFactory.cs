using Sim.Model;
using Sim.Model.Objects.Buildings;

namespace Sim.Host;

internal class BuildingFactory(IdContainer idContainer, WorldSettings settings)
{
    public House BuildHouse() => new House(idContainer.NewId(), settings);
}
