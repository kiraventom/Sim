namespace Sim.Utils;

/// <summary>
/// Детерминированные числа по id объекта: «случайность», которая не тратит броски
/// <see cref="RND"/>.
///
/// Нужна там, где разброс должен быть своим у каждого объекта, но порядок случайных чисел
/// генерации мира трогать нельзя: он — часть формата мира, и лишний бросок при расстановке
/// сдвинул бы на том же сиде весь ландшафт, жителей и их дома. Так считаются срок созревания
/// ветки у дерева (<see cref="Sim.Model.Objects.Obstacles.ForestObstacle"/>) и перки жителя
/// (<see cref="Sim.Model.Objects.Perks"/>).
/// </summary>
public static class Hash
{
    /// <summary>Число 0…1 (100 000 ступеней) по целому ключу: у одного ключа — всегда одно и то же.</summary>
    public static double Unit(int value)
    {
        var hash = (uint)value * 2654435761u;

        hash ^= hash >> 15;
        hash *= 2246822519u;
        hash ^= hash >> 13;

        return (hash % 100_000) / 100_000.0;
    }
}
