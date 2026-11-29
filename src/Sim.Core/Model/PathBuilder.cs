using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;

namespace Sim.Model;

/// <summary>
/// Маршрут жителя с учётом того, что лес и вода замедляют.
///
/// Считаются два маршрута: «чистый» (только обычная земля) и «со штрафами»
/// (можно лесом, берегом озера, рекой). Если чистый есть и он не проигрывает
/// вдвое — идём чистым: жители не ломятся через лес без причины. Если чистого
/// нет вовсе (или он вдвое длиннее по времени) — идём со штрафами.
/// </summary>
internal class PathBuilder(ILogger<PathBuilder> logger, PathFinder finder, int movableId)
{
    public bool TryBuildPath(Point from, Point to, out Path path)
    {
        path = null;

        var hasClean = finder.TryFind(from, to, false, out var clean, out var cleanTime);
        var hasCosted = finder.TryFind(from, to, true, out var costed, out var costedTime);

        if (hasCosted)
        {
            if (!hasClean || cleanTime >= TerrainRules.PenaltyRouteRequiredGain * costedTime)
            {
                path = costed;
                logger.LogTrace("Movable {Id}: маршрут со штрафами, {Time:0.000} против чистого {Clean:0.000}", movableId, costedTime, cleanTime);
                return true;
            }
        }

        if (hasClean)
        {
            path = clean;
            return true;
        }

        return false;
    }
}
