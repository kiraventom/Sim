using System;
using Sim.Geometry;

namespace Sim.Model;

/// <summary>
/// Настройки мира.
///
/// Размер карты — это **настоящий размер мира**, а не единицы измерения. Сам мир
/// по-прежнему нормализованный [0..1]², но объекты заданы в клетках: дом — 100 клеток,
/// житель — 5, дерево — 60…100. Поэтому на карте 2000×2000 дом занимает 5 % её ширины,
/// а на 15000×15000 — 0.7 %. «Клетка» — это 1/MapWidth мира.
///
/// **Линейка — метры.** Эталон — человек: сверху он занимает ~0.5 м (ширина плеч),
/// и это ровно 5 клеток. Отсюда <see cref="CELL_METERS"/> = 0.1 м и все размеры объектов
/// задаются через <see cref="Meters"/>: дом 10×10 м = 100 клеток, дерево 6–10 м = 60–100,
/// камень 0.5–1.5 м = 5–15, русло реки 12–22 м = 120–220, озеро радиусом 30–55 м.
/// Иначе (когда каждый размер придумывался отдельно) камень оказывался впятеро крупнее
/// человека, а река — уже дерева.
///
/// Оборотная сторона той же линейки: 2000×2000 — это 200 м, 15000×15000 — 1.5 км.
/// Поэтому мелкие карты (500 и 1000 клеток, то есть 50 и 100 м) из выбора убраны:
/// озеро радиусом 40 м в них просто не помещается.
///
/// Точность мира от размера не зависит: сетка местности по-прежнему 320×320 клеток.
///
/// <see cref="RiverCurrent"/> — снос течением в реке. По умолчанию выключен:
/// с ним пока много проблем (житель, идущий против течения, и планирование перехода
/// через русло — самая хрупкая часть симуляции). Включается явно: в коде
/// <c>new WorldSettings(..., RiverCurrent: true)</c> или флагом <c>--current</c>
/// у десктопной оболочки. Вся логика сноса в ядре при этом остаётся рабочей.
///
/// Домов мир не генерирует: режим генерации один. Жители просто гуляют, ландшафт есть
/// (план тогда состоит из одних прогулок, а ночуют они под кроной). Классы домов в ядре
/// остались рабочими — их просто никто не ставит на карту.
/// </summary>
public record WorldSettings(
    int HumansCount = 10,
    int ObstaclesCount = 120,
    int MapWidth = 2000,
    int MapHeight = 2000,
    bool RiverCurrent = false,
    double StartHour = DayNight.START_HOUR,
    double StartSpeed = 1.0)
{
    /// <summary>Размер эталонного мира: в нём числа объектов в коде выглядят «как есть», в клетках.</summary>
    public const int NOMINAL_SIZE = 1000;

    /// <summary>
    /// Одна клетка в метрах. Эталон — человек сверху: ~0.5 м ширины = 5 клеток
    /// (<c>Human.SIZE_CELLS</c>). Отсюда клетка = 10 см, дом 10 м = 100 клеток.
    /// </summary>
    public const double CELL_METERS = 0.1;

    /// <summary>Метры → клетки. Через это задаются размеры всех объектов «в клетках».</summary>
    public static double Meters(double meters) => meters / CELL_METERS;

    /// <summary>
    /// Сколько секунд мира в одном тике: мир идёт в реальном времени, 60 тиков в секунду.
    /// Нужно там, где скорость задана по-человечески (м/с), а шаг живёт в клетках за тик.
    /// </summary>
    public static double SecondsPerTick => 1.0 / World.TICKS_PER_SECOND;

    /// <summary>Метры в секунду → шаг за тик в координатах карты.</summary>
    public double CellsPerTick(double metersPerSecond) => Cells(Meters(metersPerSecond) * SecondsPerTick);

    /// <summary>Расстояние в долях карты → метры. Нужно там, где правило задано в метрах ("дом в 30 м").</summary>
    public double MetersOf(double mapDistance) => mapDistance * Math.Max(1, MapWidth) * CELL_METERS;

    /// <summary>Сколько метров в одном шаге по карте (доля = 1.0).</summary>
    public double MapWidthMeters => Math.Max(1, MapWidth) * CELL_METERS;

    /// <summary>Размер объекта в клетках → размер в координатах карты (обе стороны одинаковы).</summary>
    public double Cells(double cells) => cells / Math.Max(1, MapWidth);

    /// <summary>То же, что <see cref="Cells"/>, но сразу как <see cref="Size"/> объекта.</summary>
    public Size CellsSize(double cells) => new(Cells(cells), Cells(cells));

    /// <summary>
    /// Во сколько раз карта больше/меньше эталонной по линейке: 0.5 для 500×500, 15 для 15000×15000.
    /// Нужна там, где число задано долей эталонной карты, а не в клетках.
    /// </summary>
    public double Scale => Math.Max(1, MapWidth) / (double)NOMINAL_SIZE;

    /// <summary>Во сколько раз отличаются площади карт: 0.25 для 500×500, 225 для 15000×15000.</summary>
    public double AreaRatio => Scale * (Math.Max(1, MapHeight) / (double)NOMINAL_SIZE);

    /// <summary>
    /// Бюджет препятствий на этой карте: плотность та же, что у эталонной 1000×1000,
    /// поэтому на 500×500 их вчетверо меньше, а на 15000×15000 — в 225 раз больше.
    /// </summary>
    public int ObstaclesBudget => (int)Math.Round(ObstaclesCount * AreaRatio);
}
