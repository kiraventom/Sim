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
    /// <summary>
    /// Маршрута ещё нет. Это НЕ «цель недостижима»: так помечено внутреннее состояние
    /// («плана пока нет») и ответ «поиск ничего не дал» — по нему житель просто просит
    /// маршрут заново. Раньше это состояние было склеено с <see cref="Failed"/>, и любой
    /// «плана нет» бросал задачу (житель у воды терял <c>DrinkTask</c>).
    /// </summary>
    None,

    /// <summary>Маршрута нет: цель недостижима (поиск достроился и пути не нашёл).</summary>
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
    public static PathProfile None { get; } = new(PathProfileKind.None, null);
    public static PathProfile Failed { get; } = new(PathProfileKind.Failed, null);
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
    /// Сколько времени отводим планированию в одном тике.
    ///
    /// Тик мира идёт 16.7 мс (60 Гц), а шаг жителя — фиксированное расстояние за тик.
    /// Поэтому всё, что не влезло, роняет частоту тиков и скорость ВСЕХ жителей сразу:
    /// они разом замедляются, а после тяжёлого тика — разом ускоряются. Поэтому в тик
    /// разрешено ОДНО построение маршрута (см. PathBudget.PerTick), и у него есть дедлайн.
    ///
    /// Значение подобрано по замерам, а не на глаз: длинный план (через карту) — это
    /// p99 около 20 мс, и бюджет меньше этого не экономит, а вредит: маршрут не
    /// достраивается никогда, и житель (а с ним и тик) тратит бюджет заново КАЖДЫЙ тик
    /// (замерено: 12 мс на тик при p50 0.02 мс). 24 мс — это «план достраивается» плюс
    /// запас; тик при этом теряет один период из шестидесяти, а не четыре-пять, как
    /// раньше, когда в тик влезало два таких плана.
    /// </summary>
    public const double TickBudgetMilliseconds = 24;

    private readonly PathBudget _budget = new();
    private readonly ILogger<PathProfiler> _logger = loggerFactory.CreateLogger<PathProfiler>();

    public void BeginTick() => _budget.BeginTick(TickBudgetMilliseconds);

    /// <summary>
    /// Начать «тик» без ограничения по времени. Только для замеров (`--bench`):
    /// так видна честная цена построения, а не то, сколько от неё отрезал бюджет.
    /// </summary>
    public void BeginUnlimitedTick() => _budget.BeginTick(-1);

    /// <summary>Дедлайн планирования в текущем тике (для тестов и бенча).</summary>
    public long Deadline => _budget.Deadline;

    /// <summary>
    /// Последний план оборвался по бюджету времени: маршрут не достроен, но время уже
    /// потрачено. Повторять такой план сразу на следующем тике нельзя — на медленном
    /// устройстве он не влезет никогда, и житель будет жечь бюджет тика вечно.
    /// </summary>
    public bool LastPlanAborted { get; private set; }

    /// <summary>
    /// Самый частый случай без потока поиска: прямая по обычной земле. Стоит одну
    /// проверку по клеткам и делается прямо в тике — ждать готовый маршрут из другого
    /// потока ради этого не нужно.
    ///
    /// Безопасно звать из потока мира, пока в потоке поиска идёт A*: проверка видимости
    /// не трогает буферы поиска (в отличие от TryFind).
    /// </summary>
    public bool TryBuildDirect(Point from, Point to, out PathProfile profile)
    {
        if (finder.IsDirectLineClear(from, to))
        {
            profile = new PathProfile(PathProfileKind.Green, Path.FromPoints([from, to]));
            return true;
        }

        profile = PathProfile.None;
        return false;
    }

    /// <summary>Спланировать движение из точки в точку для жителя со шагом <paramref name="nominalStep"/>.</summary>
    public PathProfile Plan(Point from, Point to, double nominalStep)
    {
        LastPlanAborted = false;

        // 1. Прямая по обычной земле: короче и быстрее не бывает.
        if (finder.IsDirectLineClear(from, to))
            return new PathProfile(PathProfileKind.Green, Path.FromPoints([from, to]));

        if (!_budget.TryTake())
            return PathProfile.Pending;

        if (_budget.IsExpired)
            return PathProfile.Pending;

        // 2. Сначала маршрут без ограничений: он дешевле по числу узлов, и в чаще всего
        // встречающемся случае (обошли камни, в лес и воду не заходили) он же и есть «чистый».
        var deadline = _budget.Deadline;

        var hasPenalized = finder.TryFind(from, to, terrain, PathOptions.Penalized, nominalStep, deadline, out var penalized, out var penalizedTime);
        var aborted = finder.LastSearchAborted;

        // поиск не достроен до цели — отдаём то, что есть (частичный маршрут до края
        // раскрытой области) и не сравниваем его с другими профилями: части пути короче
        // целого, и «правило вдвое» на нём сравнивало бы несравнимое
        if (hasPenalized && aborted)
            return new PathProfile(PathProfileKind.Penalized, penalized);

        if (hasPenalized && IsAllGreen(penalized))
            return new PathProfile(PathProfileKind.Green, penalized);

        if (Stopwatch.GetTimestamp() > deadline && hasPenalized)
            return new PathProfile(PathProfileKind.Penalized, penalized);

        var hasGreen = finder.TryFind(from, to, terrain, PathOptions.Green, nominalStep, deadline, out var green, out var greenTime);
        aborted |= finder.LastSearchAborted;

        if (hasGreen && aborted)
            return new PathProfile(PathProfileKind.Green, green);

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
                && finder.TryFind(from, to, terrain, PathOptions.DriftAware, nominalStep, deadline, out var driftPlan, out _))
                return new PathProfile(PathProfileKind.DriftAware, driftPlan);

            _logger.LogDebug("План со сносом не построился {From}->{To}, берём маршрут без сноса", from, to);
            return new PathProfile(PathProfileKind.Penalized, penalized);

        }

        if (hasGreen)
            return new PathProfile(PathProfileKind.Green, green);

        // поиск не уложился в бюджет времени — это не «цель недостижима»,
        // а «не успели»: повторим позже (см. LastPlanAborted), задачу не бросаем
        if (!aborted)
            return PathProfile.Failed;

        LastPlanAborted = true;
        return PathProfile.Pending;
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
