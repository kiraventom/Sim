using Microsoft.Extensions.Logging;

namespace Sim.Model;

internal class PathBuilderFactory(ILoggerFactory loggerFactory, PathFinder finder, PathBudget budget)
{
    internal PathBuilder Build(int id)
    {
        return new PathBuilder(loggerFactory.CreateLogger<PathBuilder>(), finder, budget, id);
    }
}
