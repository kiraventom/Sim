using System;
using System.Collections.Generic;
using Sim.Utils;

namespace Sim.Model.Objects;

/// <summary>
/// Перк жителя — врождённая склонность, с которой он и появляется в мире: она не растёт
/// и не приобретается, но меняет то, чем житель готов заниматься.
/// </summary>
internal enum Perk
{
    /// <summary>
    /// Ленивый: не берётся за утомительное — дерево он не трясёт (час работы его не
    /// прельщает) и полагается на ветки, которые уже лежат на земле. Нет таких — бродит
    /// без дела (см. <see cref="HutTask"/>).
    /// </summary>
    Lazy,
}

/// <summary>
/// Перки жителя и правила их выдачи.
///
/// Перков у жителя может быть несколько, поэтому это набор, а не флаг. Пока перк один —
/// «ленивый» (<see cref="Perk.Lazy"/>), и его получает <see cref="LAZY_SHARE"/> жителей.
///
/// **Выдаются по id, а не бросают <see cref="RND"/>.** Порядок случайных чисел — часть
/// формата мира: лишний бросок при генерации сдвинул бы на том же сиде весь ландшафт и
/// расстановку жителей. Тем же способом считается срок созревания ветки у дерева
/// (см. <see cref="Objects.Obstacles.ForestObstacle"/>).
/// </summary>
internal sealed class Perks
{
    /// <summary>Доля жителей с перком «ленивый»: примерно один из десяти.</summary>
    public const double LAZY_SHARE = 0.1;

    /// <summary>Соль для «ленивого»: другой перк заведётся со своей и не совпадёт с этим.</summary>
    private const int LAZY_SALT = 7919;

    private readonly HashSet<Perk> _perks = [];

    /// <summary>Есть ли у жителя такой перк.</summary>
    public bool Has(Perk perk) => _perks.Contains(perk);

    /// <summary>Житель ленив: за утомительную работу не берётся (см. <see cref="Perk.Lazy"/>).</summary>
    public bool Lazy => Has(Perk.Lazy);

    /// <summary>Перков нет вовсе.</summary>
    public bool IsEmpty => _perks.Count == 0;

    /// <summary>Строка для панели деталей: «ленивый» или «—», если перков нет.</summary>
    public string Text
    {
        get
        {
            if (IsEmpty)
                return "—";

            var names = new List<string>(_perks.Count);

            // Порядок фиксированный (не по хешу набора): панель не должна дрожать между кадрами
            foreach (var perk in Enum.GetValues<Perk>())
            {
                if (_perks.Contains(perk))
                    names.Add(NameOf(perk));
            }

            return string.Join(", ", names);
        }
    }

    /// <summary>Название перка по-русски — то, что видно в панели.</summary>
    public static string NameOf(Perk perk) => perk switch
    {
        Perk.Lazy => "ленивый",
        _ => perk.ToString(),
    };

    /// <summary>Перки новорождённого жителя: то, с чем он появляется в мире.</summary>
    public static Perks Roll(int humanId)
    {
        var perks = new Perks();

        if (Hash.Unit(humanId * 31 + LAZY_SALT) < LAZY_SHARE)
            perks.Add(Perk.Lazy);

        return perks;
    }

    /// <summary>Выдать перк (зовёт <see cref="Roll"/> и тестовые крючки).</summary>
    internal void Add(Perk perk) => _perks.Add(perk);

    /// <summary>Снять все перки — нужно проверкам, которым мешает лень подопытного.</summary>
    internal void Clear() => _perks.Clear();
}
