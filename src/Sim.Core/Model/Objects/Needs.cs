using System;
using Sim.Utils;

namespace Sim.Model.Objects;

/// <summary>
/// Потребности жителя: жажда и усталость. Обе — от 0 (потребности нет) до 1 (предел).
///
/// * <b>Жажда</b> растёт в мировом времени, за 6 часов от нуля до предела, и не растёт во сне
///   (иначе каждую ночь кончалась бы обязательным походом на водопой). Чем она выше, тем выше
///   шанс бросить текущее дело и пойти к воде (см. <see cref="Human"/>); у воды жажда линейно
///   падает до нуля за 30 секунд. Если житель оказывается в воде по другому делу (переход реки,
///   кромка озера), он пьёт попутно — но только до <see cref="WADE_THIRST_FLOOR"/>: совсем
///   напиться можно лишь на настоящем водопое.
///
/// * <b>Усталость</b> — ДВА СЛОЯ, потому что отдых не отменяет уже сделанного за день:
///   - текущий (<see cref="FatigueCurrent"/>) копится за пройденные МЕТРЫ (1.7 % за 500 м,
///     жажда ускоряет до ×3) и за время работы (тряска), снимается отдыхом;
///   - фиксированный (<see cref="FatigueFixed"/>) — то, что житель уже «заработал»: каждый
///     процент текущего слоя ВЫШЕ ПОЛОВИНЫ шкалы (<see cref="FIXED_FROM"/>) поднимает его на
///     столько же процентов, и отдыхом он больше не снимается вовсе. До следующего сна это пол.
///   Полный сон снимает <see cref="SLEEP_FATIGUE_DROP"/> шкалы (20 п.п.): сколько бы ни было
///   в фиксированном слое, за 8 часов уходит ровно 0.2 — меньше проспал, меньше снял,
///   дольше 8 часов не снимает больше. Ночь снимает 20 п.п., а за день с двух заходов за
///   половину может прибавиться и больше — тогда остаток уезжает в следующий день.
///   Отдых по-прежнему снимает только текущий слой, а всё, что житель нагулял выше половины,
///   к моменту отдыха уже в фиксированном: отдохнуть «до нуля» после тяжёлого дня нельзя.
///
/// Шанс «прерви план» подобран по этим числам, а не на глаз: при кубической или квадратичной
/// кривой житель шёл бы к воде уже на 40–50 % жажды, то есть почти сразу после предыдущего водопоя.
/// Восьмая степень держит его на прогулке до 80–90 % — за бодрый день выходит ~5 водопоев
/// (замерено: 5.6 за 16 бодрых часов), как и должно быть при полном цикле за 6 часов.
/// </summary>
internal sealed class Needs
{
    /// <summary>За сколько секунд мира жажда доходит от нуля до предела.</summary>
    public const double THIRST_FULL_SECONDS = 6 * 3600;

    /// <summary>Во сколько раз жажда ускоряет накопление усталости при 100 %.</summary>
    public const double THIRST_FATIGUE_BOOST = 2.0;

    /// <summary>Сколько секунд житель пьёт: за это время жажда линейно уходит в ноль.</summary>
    public const double DRINK_SECONDS = 30;

    /// <summary>
    /// До какой жажды житель напивается попутно, оказавшись в воде по другому делу.
    /// Ниже этого уровня вода «на ходу» не помогает: полностью — только водопой.
    /// </summary>
    public const double WADE_THIRST_FLOOR = 0.25;

    /// <summary>
    /// Сколько метров ходьбы дают 100 % усталости: 1.7 % за 500 м (≈ 29.4 км). Столько же,
    /// сколько раньше давали 6 часов ходьбы, — поменялся только способ счёта: усталость
    /// копится за пройденный путь, а не за время (стоя и в раздумьях житель не устаёт).
    /// </summary>
    public const double FATIGUE_FULL_METERS = 500 / 0.017;

    /// <summary>Сколько секунд отдыха снимают весь ТЕКУЩИЙ слой усталости.</summary>
    public const double REST_FULL_SECONDS = 30 * 60;

    /// <summary>
    /// Меньше этого в текущем слое — отдыхать нечего: снимать нечего, а дорога до дерева
    /// и обратно всё равно займёт время. Иначе житель с высоким фиксированным слоем
    /// (после дня тряски) прерывался бы на отдых каждые несколько секунд: отдых кончается
    /// сразу, а шанс прерваться снова считается по СУММЕ слоёв.
    /// </summary>
    public const double REST_MIN_CURRENT = 0.05;

    /// <summary>
    /// Сколько секунд физической работы (тряска дерева) выматывают жителя полностью:
    /// час тряски — и он выдохся. Копится в ТЕКУЩИЙ слой, поэтому снимается отдыхом,
    /// как и усталость от ходьбы.
    /// </summary>
    public const double WORK_FULL_SECONDS = 3600;

    /// <summary>
    /// Ночной сон: столько секунд. За это время из фиксированного слоя уходит
    /// <see cref="SLEEP_FATIGUE_DROP"/> шкалы — меньше проспал, меньше снял,
    /// дольше 8 часов не снимает больше.
    /// </summary>
    public const double SLEEP_SECONDS = 8 * 3600;

    /// <summary>
    /// С какой доли шкалы текущая усталость начинает «застывать»: каждый процент, набранный
    /// выше половины, на столько же поднимает фиксированный слой (см. <see cref="AddCurrent"/>).
    /// Отсюда и правило «отдохнул, но ниже нагулянного за половину не опустится».
    /// </summary>
    public const double FIXED_FROM = 0.5;

    /// <summary>
    /// Сколько ШКАЛЫ усталости (0..1) снимает полный (8-часовой) сон: 20 п.п.
    /// Отсчёт идёт от максимума шкалы, а не от накопленного: при фиксированном слое 10 %
    /// полный сон снимет 10 п.п. (до нуля), при 80 % — 20 п.п. (до 60 %).
    /// </summary>
    public const double SLEEP_FATIGUE_DROP = 0.2;

    /// <summary>Шанс прервать план за секунду при потребности 100 % и показатель кривой.</summary>
    public const double INTERRUPT_CHANCE_PER_SECOND = 0.2;
    public const double INTERRUPT_CURVE = 8;

    /// <summary>Жажда: 0 — нет, 1 — предел.</summary>
    public double Thirst { get; private set; }

    /// <summary>Текущий слой усталости: копится за метры, снимается отдыхом.</summary>
    public double FatigueCurrent { get; private set; }

    /// <summary>Фиксированный слой: снимается только сном (до 20 п.п. за ночь).</summary>
    public double FatigueFixed { get; private set; }

    /// <summary>Усталость, которую житель чувствует: сумма слоёв (не больше предела).</summary>
    public double Fatigue => Math.Min(1, FatigueFixed + FatigueCurrent);

    /// <summary>
    /// Жажда за <paramref name="seconds"/> секунд мира; во сне не растёт.
    /// Усталость здесь не копится: её считают за метры, см. <see cref="Walk"/>.
    /// </summary>
    public void Grow(double seconds, bool sleeping)
    {
        if (!sleeping)
            Thirst = Math.Min(1, Thirst + seconds / THIRST_FULL_SECONDS);
    }

    /// <summary>
    /// Пройти <paramref name="meters"/> метров: столько-то текущей усталости. Жажда ускоряет
    /// накопление (пить хочется — идёшь тяжелее). Выше предела не забираемся.
    /// </summary>
    public void Walk(double meters, double thirst)
    {
        if (meters <= 0)
            return;

        var boost = 1 + THIRST_FATIGUE_BOOST * thirst;

        AddCurrent(meters * boost / FATIGUE_FULL_METERS);
    }

    /// <summary>Сколько ещё влезет в текущий слой: фиксированный его подпирает снизу.</summary>
    private double FatigueLimit => Math.Max(0, 1 - FatigueFixed);

    /// <summary>
    /// Поработать <paramref name="seconds"/> секунд: тряска дерева и постройка шалаша
    /// выматывают за часы, а не за метры (см. <see cref="WORK_FULL_SECONDS"/>).
    /// </summary>
    public void Work(double seconds)
    {
        if (seconds <= 0)
            return;

        AddCurrent(seconds / WORK_FULL_SECONDS);
    }

    /// <summary>
    /// Прибавить к текущему слою — и «застывшую» часть сразу отдать в фиксированный:
    /// каждый процент текущей усталости ВЫШЕ <see cref="FIXED_FROM"/> поднимает фиксированный
    /// слой на столько же процентов. Отдельного «фиксирования» в конце отдыха больше нет:
    /// фиксированный растёт ровно там, где житель перевалил за половину шкалы, и снять эту
    /// половину отдыхом уже нельзя. За день заходов за половину бывает несколько (отдохнул —
    /// снова устал), и каждый прибавляет по новой — так и задумано.
    /// </summary>
    private void AddCurrent(double amount)
    {
        var before = FatigueCurrent;

        FatigueCurrent = Math.Min(FatigueLimit, FatigueCurrent + amount);

        var frozen = FatigueCurrent - Math.Max(before, FIXED_FROM);

        if (frozen > 0)
            FatigueFixed = Math.Min(1, FatigueFixed + frozen);
    }

    /// <summary>
    /// Отдых: текущий слой уходит весь за <see cref="REST_FULL_SECONDS"/>. Фиксированный
    /// не трогаем — отдыхом он не снимается.
    /// </summary>
    public void Rest(double seconds) => FatigueCurrent = Math.Max(0, FatigueCurrent - seconds / REST_FULL_SECONDS);

    /// <summary>
    /// Заснуть: текущий слой уходит целиком (ночь снимает его весь), а фиксированный
    /// запоминается как база — за 8 часов из него уйдёт <see cref="SLEEP_FATIGUE_DROP"/> шкалы.
    /// </summary>
    public void BeginSleep()
    {
        if (_sleepBase >= 0)
            return;

        FatigueCurrent = 0;

        _sleepBase = FatigueFixed;
        _slept = 0;
    }

    /// <summary>
    /// Спать: за 8 часов из фиксированного слоя уходит <see cref="SLEEP_FATIGUE_DROP"/> шкалы —
    /// пропорционально проспанному, и не больше 20 п.п., сколько бы ни спал. Ниже нуля
    /// не уходим: если накоплено меньше 20 п.п., сон просто обнуляет слой.
    /// </summary>
    public void Sleep(double seconds)
    {
        if (_sleepBase < 0)
            BeginSleep();

        _slept += seconds;

        var drop = SLEEP_FATIGUE_DROP * Math.Min(1, _slept / SLEEP_SECONDS);

        FatigueFixed = Math.Max(0, _sleepBase - drop);
    }

    /// <summary>Проснуться: следующая ночь начнёт счёт заново.</summary>
    public void WakeUp()
    {
        _sleepBase = -1;
        _slept = 0;
    }

    /// <summary>Пить на водопое: жажда линейно уходит в ноль за <see cref="DRINK_SECONDS"/> секунд.</summary>
    public void Drink(double seconds) => Thirst = Math.Max(0, Thirst - seconds / DRINK_SECONDS);

    /// <summary>
    /// Попутное питьё: житель в воде по другому делу. Освежает, но до
    /// <see cref="WADE_THIRST_FLOOR"/> — совсем напиться можно только на водопое.
    /// Пить почти не хочется — вода по пути ничего не меняет (жажду не поднимает).
    /// </summary>
    public void Sip(double seconds)
    {
        var afterSip = Math.Max(WADE_THIRST_FLOOR, Thirst - seconds / DRINK_SECONDS);

        Thirst = Math.Min(Thirst, afterSip);
    }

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

    /// <summary>Тестовый крючок: сразу поставить жажду и ТЕКУЩИЙ слой усталости (нужно --probe).</summary>
    internal void Set(double thirst, double fatigue)
    {
        Thirst = Math.Clamp(thirst, 0, 1);
        FatigueCurrent = Math.Clamp(fatigue, 0, 1);
        FatigueFixed = 0;
        WakeUp();
    }

    /// <summary>Тестовый крючок: поставить оба слоя усталости по отдельности (нужно --probe).</summary>
    internal void SetLayers(double thirst, double fixedFatigue, double currentFatigue)
    {
        Thirst = Math.Clamp(thirst, 0, 1);
        FatigueFixed = Math.Clamp(fixedFatigue, 0, 1);
        FatigueCurrent = Math.Clamp(currentFatigue, 0, 1 - FatigueFixed);
        WakeUp();
    }

    /// <summary>Сколько проспал в этой ночи — для правила «дольше 8 часов не снимает больше».</summary>
    private double _slept;

    /// <summary>Фиксированный слой на момент засыпания; −1 — сейчас не спим.</summary>
    private double _sleepBase = -1;
}
