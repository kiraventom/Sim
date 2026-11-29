using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;

namespace Sim.Model;

/// <summary>Чем закончилась попытка построить маршрут.</summary>
internal enum PathBuildResult
{
    /// <summary>Путь построен.</summary>
    Built,

    /// <summary>Дошли до предела задач на тик — попробуем на следующем.</summary>
    Deferred,

    /// <summary>Пути нет: цель недостижима.</summary>
    Failed,
}

/// <summary>
/// Маршрут жителя с учётом того, что лес и вода замедляют.
///
/// Считаются два маршрута: «чистый» (только обычная земля) и «со штрафами»
/// (можно лесом, берегом озера, рекой). Если чистый есть и он не проигрывает
/// вдвое — идём чистым: жители не ломятся через лес без причины. Если чистого
/// нет вовсе (или он вдвое длиннее по времени) — идём со штрафами.
///
/// Дорогие поиски избегаем там, где ответ очевиден: прямая линия по обычной земле
/// не может быть побита маршрутом через лес (он длиннее и медленнее), и чистый
/// маршрут, который почти не длиннее прямой, тоже.
/// </summary>
internal class PathBuilder(ILogger<PathBuilder> logger, PathFinder finder, PathBudget budget, int movableId)
{
    /// <summary>Насколько чистый маршрут должен быть длиннее прямой, чтобы искать обход со штрафами.</summary>
    private const double DETOUR_TOLERANCE = 1.05;

    public PathBuildResult TryBuildPath(Point from, Point to, out Path path)
    {
        path = null;

        // 1. Прямая по обычной земле: короче и быстрее не бывает.
        if (finder.IsDirectLineClear(from, to))
        {
            path = Path.FromPoints([from, to]);
            return PathBuildResult.Built;
        }

        if (!budget.TryTake())
            return PathBuildResult.Deferred;

        var hasClean = finder.TryFind(from, to, false, out var clean, out var cleanTime);
        var directTime = (to - from).Length;

        // 2. Чистый маршрут почти не длиннее прямой — через лес вдвое быстрее не выйдет.
        if (hasClean && cleanTime <= directTime * DETOUR_TOLERANCE)
        {
            path = clean;
            return PathBuildResult.Built;
        }

        var hasCosted = finder.TryFind(from, to, true, out var costed, out var costedTime);

        if (hasCosted && (!hasClean || cleanTime >= TerrainRules.PenaltyRouteRequiredGain * costedTime))
        {
            path = costed;
            logger.LogTrace("Movable {Id}: маршрут со штрафами, {Time:0.000} против чистого {Clean:0.000}", movableId, costedTime, cleanTime);
            return PathBuildResult.Built;
        }

        if (!hasClean)
            return PathBuildResult.Failed;

        path = clean;
        return PathBuildResult.Built;
    }
}
