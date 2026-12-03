using System;

namespace Sim.Model;

/// <summary>
/// Время суток мира. Сутки — 24 часа игрового (мирового) времени, и на скорости ×1
/// секунда мира равна реальной секунде (<see cref="World.TICKS_PER_SECOND"/> = 60 тиков
/// в секунду, тик — 1/60 с мира). То есть сутки на ×1 длятся ровно сутки, а на ×1024
/// пролетают за 84 секунды.
///
/// Ночь — с 00:00 до 08:00: ровно те 8 часов, которые жители спят. Днём (08:00–24:00)
/// они гуляют, отдыхают и ходят на воду.
///
/// Освещённость <see cref="Daylight"/> — не «включено/выключено», а плавная кривая:
/// рассвет 08:00–10:00, ровный день до 22:00, закат 22:00–24:00. По ней рендер
/// накладывает жёлтый тинт днём и синий ночью, поэтому смена суток видна глазом,
/// а не переключением картинки.
/// </summary>
internal static class DayNight
{
    public const double SECONDS_PER_DAY = 24 * 3600;

    /// <summary>Час, когда кончается ночь (и когда просыпаются отдохнувшие).</summary>
    public const double NIGHT_END_HOUR = 8;

    /// <summary>Сколько часов длятся сумерки: рассвет и закат.</summary>
    public const double TWILIGHT_HOURS = 2;

    /// <summary>Час начала заката: до него день ровный.</summary>
    public const double DUSK_START_HOUR = 24 - TWILIGHT_HOURS;

    /// <summary>Сколько часов от начала мира до полудня: с него мир и стартует.</summary>
    public const double START_HOUR = 12;

    /// <summary>Часы суток (0…24) по мировому времени в секундах.</summary>
    public static double HoursOfDay(double seconds)
    {
        var inDay = seconds % SECONDS_PER_DAY;

        if (inDay < 0)
            inDay += SECONDS_PER_DAY;

        return inDay / 3600.0;
    }

    /// <summary>Ночь: с 00:00 до 08:00 — время сна.</summary>
    public static bool IsNight(double seconds) => HoursOfDay(seconds) < NIGHT_END_HOUR;

    /// <summary>
    /// Освещённость от 0 (ночь) до 1 (ровный день), с плавными сумерками:
    /// 08:00–10:00 рассвет, 10:00–22:00 день, 22:00–24:00 закат.
    /// </summary>
    public static double Daylight(double seconds)
    {
        var hour = HoursOfDay(seconds);

        if (hour < NIGHT_END_HOUR)
            return 0;

        if (hour < NIGHT_END_HOUR + TWILIGHT_HOURS)
            return Smooth((hour - NIGHT_END_HOUR) / TWILIGHT_HOURS);

        if (hour < DUSK_START_HOUR)
            return 1;

        return 1 - Smooth((hour - DUSK_START_HOUR) / TWILIGHT_HOURS);
    }

    /// <summary>Строка для панели мира: «14:32».</summary>
    public static string ClockText(double seconds)
    {
        var total = (int)Math.Floor(seconds % SECONDS_PER_DAY);

        if (total < 0)
            total += (int)SECONDS_PER_DAY;

        return $"{total / 3600:00}:{total % 3600 / 60:00}";
    }

    /// <summary>Сглаживание 0→1 без изломов на концах: тинт не «прыгает» в сумерках.</summary>
    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);

        return t * t * (3 - 2 * t);
    }
}
