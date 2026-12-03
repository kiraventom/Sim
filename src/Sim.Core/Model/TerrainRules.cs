namespace Sim.Model;

/// <summary>
/// Числа, которые определяют, насколько местность мешает ходить.
/// Собраны в одном месте, чтобы поведение правилось без чтения наследников.
/// </summary>
internal static class TerrainRules
{
    /// <summary>Скорость в лесу: «замедление на 75%» — то есть четверть обычной.</summary>
    public const double ForestSpeedFactor = 0.25;

    /// <summary>Скорость на мелководье (берег озера) и в реке.</summary>
    public const double WaterSpeedFactor = 0.5;

    /// <summary>Ширина проходимой прибрежной полосы как доля размера самого озера.</summary>
    public const double LakeShoreBandRatio = 0.05;

    /// <summary>
    /// Ограничители полосы берега **в клетках**: уже 1 м — это не берег, а нитка,
    /// шире 4 м — уже не мелководье, а половина озера. В клетках (1 клетка = 10 см,
    /// см. <see cref="WorldSettings.CELL_METERS"/>), а не долях карты: «5% карты»
    /// на 15000 — это 75 м берега, впятеро шире дома.
    /// </summary>
    public static readonly double LakeShoreBandMinCells = WorldSettings.Meters(1);
    public static readonly double LakeShoreBandMaxCells = WorldSettings.Meters(4);

    /// <summary>Снос течением за тик, в клетках (сравнимо с шагом жителя 1.5–3 клетки).</summary>
    public const double RiverDriftCellsPerTick = 1.5;

    /// <summary>
    /// Зазор вокруг непроходимого, который поиск старается не задевать: 0.6 м — чуть больше
    /// ширины жителя (0.5 м, или 5 клеток по 10 см).
    /// </summary>
    public const double ClearanceCells = 6;

    /// <summary>
    /// Минимальная эффективная скорость при планировании со сносом: против течения
    /// скорость падает почти до нуля, но ровно в ноль её ставить нельзя — A* тогда
    /// вообще не увидит прохода. Само движение при этом останавливается (MinMoveFactor).
    /// </summary>
    public const double MinEffectiveSpeed = 0.05;

    /// <summary>
    /// Сколько стоит снос вбок: житель не подруливает против течения, его смывает с линии,
    /// и время уходит на то, чтобы вернуться. В единицах «доля номинальной скорости».
    /// </summary>
    public const double LateralDriftPenalty = 0.6;

    /// <summary>
    /// Во сколько раз маршрут со штрафами должен быть быстрее чистого, чтобы житель
    /// в него полез. Если чистого маршрута нет вовсе — идём со штрафами без вопросов.
    /// </summary>
    public const double PenaltyRouteRequiredGain = 2.0;

    /// <summary>
    /// Ниже этой скорости движение не останавливается совсем: иначе житель, попавший
    /// в непроходимую клетку (например, его вынесло течением), застрял бы навсегда.
    /// </summary>
    public const double MinMoveFactor = 0.25;
}
