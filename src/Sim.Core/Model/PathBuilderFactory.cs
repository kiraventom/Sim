using Microsoft.Extensions.Logging;

namespace Sim.Model;

internal class PathBuilderFactory(ILoggerFactory loggerFactory, PathFinder finder)
{
    internal PathBuilder Build(int id)
    {
        return new PathBuilder(loggerFactory.CreateLogger<PathBuilder>(), finder, id);
    }
}
