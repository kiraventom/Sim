using System;
using Sim.Utils;

namespace Sim.Model.Objects;

/// <summary>
/// Потребности жителя: жажда и усталость. Обе — от 0 (потребности нет) до 1 (предел),
/// и обе копятся в мировом времени (1 тик = 1/60 с мира, см. <see cref="World"/>).
///
/// * <b>Жажда</b> растёт всегда, за 6 часов от нуля до предела. Чем она выше, тем выше
///   шанс бросить текущее дело и пойти к воде (см. <see cref="Human"/>); у воды жажда
///   линейно падает до нуля за 30 секунд. Во сне жажда не растёт: иначе каждую ночь
///   кончалась бы обязательным походом на водопой, а сон — прерыванием.
/// * <b>Усталость</b> копится только пока житель идёт (стоя он отдыхает), тоже за 6 часов.
///   Высокая жажда ускоряет её накопление: пить хочется — идёшь тяжелее. Восстанавливается
///   отдыхом (30 минут) и сном (8 часов).
///
/// Шанс «прерви план» подобран по этим числам, а не на глаз: при кубической или
/// квадратичной кривой житель шёл бы к воде уже на 40–50 % жажды, то есть почти сразу
/// после предыдущего водопоя. Восьмая степень держит его на прогулке до 80–90 % —
/// за сутки выходит 4–5 водопоев, как и должно быть при полном цикле за 6 часов.
/// </summary>
internal sealed class Needs
{
    /// <summary>За сколько секунд мира жажда доходит от нуля до предела.</summary>
    public const double THIRST_FULL_SECONDS = 6 * 3600;

    /// <summary>За сколько секунд ходьбы усталость доходит от нуля до предела.</summary>
    public const double FATIGUE_FULL_SECONDS = 6 * 3600;

    /// <summary>Во сколько раз жажда ускоряет накопление усталости при 100 %.</summary>
    public const double THIRST_FATIGUE_BOOST = 2.0;

    /// <summary>Сколько секунд житель пьёт: за это время жажда линейно уходит в ноль.</summary>
    public const double DRINK_SECONDS = 30;

    /// <summary>Сколько секунд длится дневной отдых.</summary>
    public const double REST_SECONDS = 30 * 60;

    /// <summary>Сколько секунд длится ночной сон.</summary>
    public const double SLEEP_SECONDS = 8 * 3600;

    /// <summary>Шанс прервать план за секунду при потребности 100 % и показатель кривой.</summary>
    public const double INTERRUPT_CHANCE_PER_SECOND = 0.2;
    public const double INTERRUPT_CURVE = 8;

    /// <summary>Жажда или усталость: 0 — нет, 1 — предел.</summary>
    public double Thirst { get; private set; }
    public double Fatigue { get; private set; }

    /// <summary>
    /// Подрасти за <paramref name="seconds"/> секунд мира. Усталость копится только
    /// в движении; во сне жажда не растёт (см. комментарий класса).
    /// </summary>
    public void Grow(double seconds, bool moving, bool sleeping)
    {
        if (!sleeping)
            Thirst = Math.Min(1, Thirst + seconds / THIRST_FULL_SECONDS);

        if (!moving)
            return;

        var boost = 1 + THIRST_FATIGUE_BOOST * Thirst;
        Fatigue = Math.Min(1, Fatigue + seconds * boost / FATIGUE_FULL_SECONDS);
    }

    /// <summary>Пить: жажда линейно уходит в ноль за <see cref="DRINK_SECONDS"/> секунд.</summary>
    public void Drink(double seconds) => Thirst = Math.Max(0, Thirst - seconds / DRINK_SECONDS);

    /// <summary>Отдыхать: усталость уходит в ноль, если отдыхать все <see cref="REST_SECONDS"/>.</summary>
    public void Rest(double seconds) => Fatigue = Math.Max(0, Fatigue - seconds / REST_SECONDS);

    /// <summary>Спать: усталость восстанавливается полностью, если проспать все <see cref="SLEEP_SECONDS"/>.</summary>
    public void Sleep(double seconds) => Fatigue = Math.Max(0, Fatigue - seconds / SLEEP_SECONDS);

    /// <summary>
    /// Шанс прервать план за секунду при такой потребности: 0.2 · need⁸.
    /// Растёт круто: 0.5 → почти ноль, 0.8 → раз в полминуты, 1.0 → раз в 5 секунд.
    /// </summary>
    public static double InterruptChance(double need) =>
        need <= 0 ? 0 : INTERRUPT_CHANCE_PER_SECOND * Math.Pow(need, INTERRUPT_CURVE);

    /// <summary>
    /// Случилось ли прерывание за <paramref name="seconds"/> секунд при такой потребности.
    /// </summary>
    public static bool Roll(double need, double seconds)
    {
        if (need <= 0 || seconds <= 0)
            return false;

        // «Вероятность за секунду» → «вероятность за этот тик». Множитель p·dt верен только
        // для маленьких шагов: на ×1024 тик — это 4.27 с мира, и p·dt = 0.85 вместо честных
        // 61 % (p = 0.2). Точная формула — 1 − (1−p)^dt; при dt = 1/60 она даёт ту же p·dt
        // с точностью до 1e-6, поэтому на ×1 ничего не меняется.
        return RND.Double() < 1 - Math.Pow(1 - InterruptChance(need), seconds);
    }

    /// <summary>Тестовый крючок: сразу поставить потребности (нужно --probe).</summary>
    internal void Set(double thirst, double fatigue)
    {
        Thirst = Math.Clamp(thirst, 0, 1);
        Fatigue = Math.Clamp(fatigue, 0, 1);
    }
}
