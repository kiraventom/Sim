using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;

namespace Sim.Model;

/// <summary>Чем закончилось планирование маршрута.</summary>
internal enum PathProfileKind
{
    /// <summary>Маршрута нет: цель недостижима.</summary>
    Failed,

    /// <summary>На этот тик исчерпан бюджет построений — попробуем на следующем.</summary>
    Pending,

    /// <summary>Только обычная земля.</summary>
    Green,

    /// <summary>Со штрафами, без сноса течения.</summary>
    Penalized,

    /// <summary>Со штрафами и со сносом — план перехода через реку.</summary>
    DriftAware,
}

/// <summary>Готовый план движения: маршрут и то, как он выбран.</summary>
internal sealed class PathProfile(PathProfileKind kind, Path path)
{
    public static PathProfile None { get; } = new(PathProfileKind.Failed, null);
    public static PathProfile Pending { get; } = new(PathProfileKind.Pending, null);

    public PathProfileKind Kind { get; } = kind;
    public Path Path { get; } = path;

    /// <summary>
    /// Временный прямой шаг на один тик: пока на этот тик не хватило бюджета поиска,
    /// житель всё равно идёт (иначе он дёргается: шаг — стоп — шаг).
    /// </summary>
    public bool IsProvisional { get; init; }

    public bool IsReady => Path is not null;
}

/// <summary>
/// Планирование маршрута по трём профилям (и единственное место, где тратится бюджет поиска).
///
/// * прямая по обычной земле — ответ за одну проверку, без поиска;
/// * «чистый» маршрут — только обычная земля;
/// * маршрут со штрафами — если он быстрее минимум вдвое или чистого нет;
/// * план — маршрут со штрафами **и со сносом течения**: реку житель переходит
///   поперёк или по течению, а не «как будто воды нет».
/// </summary>
internal sealed class PathProfiler(ILoggerFactory loggerFactory, PathFinder finder, TerrainGrid terrain)
{
    /// <summary>Насколько чистый маршрут может быть длиннее прямой, чтобы не искать обход.</summary>
    private const double DETOUR_TOLERANCE = 1.05;

    /// <summary>
    /// Сколько времени отводим на весь план. Второй и третий поиск начинаем только если
    /// ещё есть запас: лучше один честный маршрут, чем три и рывок в тике.
    /// </summary>
    private const double PlanBudgetMilliseconds = 30;

    private readonly PathBudget _budget = new();
    private readonly ILogger<PathProfiler> _logger = loggerFactory.CreateLogger<PathProfiler>();

    public void BeginTick() => _budget.BeginTick();

    /// <summary>Спланировать движение из точки в точку для жителя со шагом <paramref name="nominalStep"/>.</summary>
    public PathProfile Plan(Point from, Point to, double nominalStep)
    {
        // 1. Прямая по обычной земле: короче и быстрее не бывает.
        if (finder.IsDirectLineClear(from, to))
            return new PathProfile(PathProfileKind.Green, Path.FromPoints([from, to]));

        if (!_budget.TryTake())
            return PathProfile.Pending;

        // 2. Сначала маршрут без ограничений: он дешевле по числу узлов, и в чаще всего
        // встречающемся случае (обошли камни, в лес и воду не заходили) он же и есть «чистый».
        var deadline = Stopwatch.GetTimestamp() + (long)(PlanBudgetMilliseconds * Stopwatch.Frequency / 1000.0);

        var hasPenalized = finder.TryFind(from, to, terrain, PathOptions.Penalized, nominalStep, out var penalized, out var penalizedTime);
        var aborted = finder.LastSearchAborted;

        if (hasPenalized && IsAllGreen(penalized))
            return new PathProfile(PathProfileKind.Green, penalized);

        if (Stopwatch.GetTimestamp() > deadline && hasPenalized)
            return new PathProfile(PathProfileKind.Penalized, penalized);

        var hasGreen = finder.TryFind(from, to, terrain, PathOptions.Green, nominalStep, out var green, out var greenTime);
        aborted |= finder.LastSearchAborted;
        var directTime = (to - from).Length;

        // 3. Чистый маршрут почти не длиннее прямой — через лес вдвое быстрее не выйдет.
        if (hasGreen && greenTime <= directTime * DETOUR_TOLERANCE)
            return new PathProfile(PathProfileKind.Green, green);

        var worthPenalties = hasPenalized && (!hasGreen || greenTime >= TerrainRules.PenaltyRouteRequiredGain * penalizedTime);

        if (worthPenalties)
        {
            // 4. Если маршрут заходит в реку — планируем его уже со сносом: он и решает,
            // где именно лезть в воду (поперёк/по течению, а не против).
            if (!TouchesDrift(penalized))
                return new PathProfile(PathProfileKind.Penalized, penalized);

            if (Stopwatch.GetTimestamp() < deadline
                && finder.TryFind(from, to, terrain, PathOptions.DriftAware, nominalStep, out var driftPlan, out _))
                return new PathProfile(PathProfileKind.DriftAware, driftPlan);

            _logger.LogDebug("План со сносом не построился {From}->{To}, берём маршрут без сноса", from, to);
            return new PathProfile(PathProfileKind.Penalized, penalized);

        }

        if (hasGreen)
            return new PathProfile(PathProfileKind.Green, green);

        // поиск не уложился в бюджет времени — это не «цель недостижима»,
        // а «не успели»: повторим на следующем тике, задачу не бросаем
        return aborted ? PathProfile.Pending : PathProfile.None;
    }

    /// <summary>Маршрут идёт только по обычной земле (ни леса, ни воды).</summary>
    private bool IsAllGreen(Path path)
    {
        foreach (var point in Sample(path))
        {
            if (terrain.SpeedFactorAt(point) < 0.999)
                return false;
        }

        return true;
    }

    /// <summary>Маршрут заходит туда, где есть снос течения.</summary>
    private bool TouchesDrift(Path path)
    {
        foreach (var point in Sample(path))
        {
            if (!terrain.DriftAt(point).IsZero())
                return true;
        }

        return false;
    }

    /// <summary>Точки маршрута плюс середины отрезков — этого хватает для грубых проверок.</summary>
    private IEnumerable<Point> Sample(Path path)
    {
        var node = path.StartNode;
        Point? previous = null;

        while (node is not null)
        {
            yield return node.Value;

            if (previous is not null)
                yield return previous.Value + (node.Value - previous.Value) * 0.5;

            previous = node.Value;
            node = node.Next;
        }
    }
}
