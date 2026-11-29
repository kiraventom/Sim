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

    /// <summary>Ограничители полосы берега в долях карты: уже не имеет смысла, шире — уже не берег.</summary>
    public const double LakeShoreBandMin = 0.004;
    public const double LakeShoreBandMax = 0.02;

    /// <summary>Снос течением за тик, в долях карты (сравнимо с шагом жителя 0.0015–0.003).</summary>
    public const double RiverDriftPerTick = 0.0015;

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
