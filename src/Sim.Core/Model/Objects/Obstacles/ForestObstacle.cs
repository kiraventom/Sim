using System;
using System.Collections.Generic;
using Sim.Geometry;
using Sim.Utils;

namespace Sim.Model.Objects.Obstacles;

/// <summary>
/// Крона дерева: то, что видно сверху и под чем можно стоять.
///
/// Пройти сквозь крону можно, и скорость под ней обычная — это «непрепятствие»:
/// в местности она не отмечается вовсе. Ходить под кроной разрешено не только ради
/// прохода: житель без дома спит и отдыхает именно там (см. <see cref="World.CrownBedPoint"/>).
///
/// Место крона всё же занимает (<see cref="Obstacle.HasCollision"/> не переопределён):
/// поэтому дома и другие деревья в неё не ставятся, и роща остаётся рощей.
/// Непроходим только ствол — <see cref="TrunkObstacle"/>.
///
/// **Ветки.** Дерево роняет ветку само: шанс растёт от нуля до 100 % за две недели
/// (<see cref="NATURAL_SECONDS"/>), после падения счёт начинается заново. Житель может
/// потрясти дерево — тогда шанс доходит до 100 % за час (<see cref="SHAKE_SECONDS"/>),
/// потому что тряска «подгоняет» то же самое созревание, а не вводит отдельный таймер.
/// Что именно означает «шанс 100 %»: очередная ветка созрела, и дерево роняет её в течение
/// минуты-другой (<see cref="DROP_CHANCE_PER_SECOND"/>). Отсюда и «не ровно, а раз в две
/// недели»: у каждого дерева своя фаза и свой срок созревания (±15 %).
/// </summary>
internal sealed class ForestObstacle(int id, IReadOnlyList<Rect> parts) : Obstacle(id, parts)
{
    /// <summary>За сколько секунд ветка созревает сама: по одной раз в две недели.</summary>
    public const double NATURAL_SECONDS = 14 * 24 * 3600;

    /// <summary>За сколько секунд ветка созревает под тряской: час на всё.</summary>
    public const double SHAKE_SECONDS = 3600;

    /// <summary>
    /// Во сколько раз тряска ускоряет созревание: 336 — это и есть «час вместо двух недель».
    /// </summary>
    public const double SHAKE_BOOST = NATURAL_SECONDS / SHAKE_SECONDS;

    /// <summary>
    /// Насколько срок созревания гуляет от дерева к дереву (±15 %): ровного «каждые 14 дней
    /// в 12:00» быть не должно. Считается по id, а не через <see cref="RND"/>: порядок
    /// случайных чисел — часть формата мира, и лишний бросок при генерации сдвинул бы
    /// на том же сиде весь ландшафт.
    /// </summary>
    private const double CYCLE_SPREAD = 0.15;

    /// <summary>
    /// Шанс в секунду, что созревшая ветка упадёт прямо сейчас: в среднем минута после
    /// того, как шанс дошёл до 100 %. Нужен, чтобы падение не было привязано к тику.
    /// </summary>
    private const double DROP_CHANCE_PER_SECOND = 1.0 / 60;

    /// <summary>Свой срок созревания этой ветки (секунды), с разбросом по id.</summary>
    private readonly double _cycleSeconds = NATURAL_SECONDS * (1 - CYCLE_SPREAD + 2 * CYCLE_SPREAD * Hash01(id));

    /// <summary>
    /// Насколько ветка «созрела»: 0 — только что упала предыдущая, 1 — 100 %, падает
    /// в течение минуты. Стартовое значение тоже из id: иначе в первый день все деревья
    /// на карте созрели бы одновременно.
    /// </summary>
    public double BranchCharge { get; private set; } = Hash01(id * 31 + 7);

    public override ObstacleKind Kind => ObstacleKind.Forest;
    public override bool IsPassable => true;
    public override double SpeedFactorAt(Point point) => 1.0;

    /// <summary>
    /// Подрастить ветку за <paramref name="seconds"/> секунд. <paramref name="shaken"/> —
    /// дерево трясут: созревание идёт в <see cref="SHAKE_BOOST"/> раз быстрее.
    /// </summary>
    public void GrowBranch(double seconds, bool shaken = false)
    {
        if (seconds <= 0 || BranchCharge >= 1)
            return;

        var rate = shaken ? 1.0 / SHAKE_SECONDS : 1.0 / _cycleSeconds;

        BranchCharge = Math.Min(1, BranchCharge + seconds * rate);
    }

    /// <summary>
    /// Сколько секунд после последнего рывка крона ещё ходит. Тряска идёт каждый тик, так
    /// что хвост нужен только чтобы качание не обрывалось на границе кадра.
    /// </summary>
    private const double SHAKE_TAIL_SECONDS = 0.35;

    /// <summary>Когда дерево трясли в последний раз (время мира): по нему рендер качает крону.</summary>
    public double LastShakenAt { get; private set; } = double.NegativeInfinity;

    /// <summary>Никто не трясёт и не идёт трясти (см. <see cref="ReservedBy"/>).</summary>
    public const int NO_SHAKER = -1;

    /// <summary>
    /// Сколько секунд держится заявка на дерево, если её никто не обновляет.
    ///
    /// Заявка нужна, чтобы двое не шли к одному дереву: второй видит её и ищет другое.
    /// Держать её вечно нельзя — житель может передумать по дороге (усталость, ночь),
    /// и тогда дерево должно освободиться само.
    /// </summary>
    public const double RESERVE_SECONDS = 180;

    /// <summary>
    /// Кто трясёт дерево или идёт его трясти (<see cref="NO_SHAKER"/> — никто).
    ///
    /// Одно дерево — один трясущий: созревание у дерева одно на всех, и двое под ним не
    /// ускоряли ветку вдвое, а просто стояли рядом и делили ту же работу
    /// (см. <see cref="World.BestTreeToShake"/>).
    /// </summary>
    public int ReservedBy { get; private set; } = NO_SHAKER;

    /// <summary>Когда заявку обновили в последний раз (время мира).</summary>
    public double ReservedAt { get; private set; } = double.NegativeInfinity;

    /// <summary>Трясут ли дерево сейчас: качание на карте и заодно созревание ветки.</summary>
    public bool IsShaking(double now) => now - LastShakenAt < SHAKE_TAIL_SECONDS;

    /// <summary>Житель взял дерево: с этого момента его к нему никто не пошлёт.</summary>
    public void Reserve(int humanId, double now)
    {
        ReservedBy = humanId;
        ReservedAt = now;
    }

    /// <summary>Отпустить дерево: ветка упала или житель бросил это дело.</summary>
    public void Release(int humanId)
    {
        if (ReservedBy != humanId)
            return;

        ReservedBy = NO_SHAKER;
        ReservedAt = double.NegativeInfinity;
    }

    /// <summary>
    /// Дерево занято другим: его трясут или на него уже идёт сосед (заявка жива).
    /// Просроченная заявка не держит — см. <see cref="RESERVE_SECONDS"/>.
    /// </summary>
    public bool IsTakenByOther(int humanId, double now) =>
        ReservedBy != humanId && (IsShaking(now) || now - ReservedAt < RESERVE_SECONDS);

    /// <summary>
    /// Житель трясёт дерево <paramref name="seconds"/> секунд. Созревание идёт в
    /// <see cref="SHAKE_BOOST"/> раз быстрее, а крона на карте ходит (см. <see cref="IsShaking"/>) —
    /// иначе непонятно, чем житель занят час подряд.
    /// </summary>
    public void Shake(double seconds, double now, int humanId = NO_SHAKER)
    {
        LastShakenAt = now;
        Reserve(humanId, now);
        GrowBranch(seconds, shaken: true);
    }

    /// <summary>
    /// Созревшая ветка падает. Возвращает true — ветку надо положить на землю
    /// (это делает <see cref="World.DropBranch"/>), шанс при этом начинается с нуля.
    /// </summary>
    public bool TryDropBranch(double seconds)
    {
        if (BranchCharge < 1 || seconds <= 0)
            return false;

        // «вероятность за секунду» → «вероятность за этот тик»: на ×1024 тик — это
        // несколько секунд мира, и p·dt соврало бы в разы (см. Needs.Roll)
        if (RND.Double() >= 1 - Math.Pow(1 - DROP_CHANCE_PER_SECOND, seconds))
            return false;

        BranchCharge = 0;
        return true;
    }

    /// <summary>Тестовый крючок: поставить созревание ветки (нужно --probe и --shelter).</summary>
    internal void SetBranchCharge(double charge) => BranchCharge = Math.Clamp(charge, 0, 1);

    /// <summary>Детерминированное число 0…1 по id — фаза дерева без лишних бросков RND.</summary>
    private static double Hash01(int id)
    {
        var hash = (uint)id * 2654435761u;

        hash ^= hash >> 15;
        hash *= 2246822519u;
        hash ^= hash >> 13;

        return (hash % 100_000) / 100_000.0;
    }
}
