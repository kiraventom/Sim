using Sim.Geometry;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;

namespace Sim.Host;

/// <summary>
/// Панель выбранного объекта по id. Не по самому объекту: ветки в словаре объектов мира
/// не лежат (они не стоят на карте, см. <see cref="Branch"/>), а тапом выбираются наравне
/// с остальными — поэтому поиск идёт по миру, а не по ссылке из карты.
/// </summary>
internal class ObjectInfoBuilder(Map map, WorldSettings settings, World world)
{
    public string Build(int id)
    {
        if (id < 0)
            return new NullInfo().Text;

        if (world.Objects.TryGetValue(id, out var obj))
        {
            var rect = map.Rects[obj.Id].ToEntityRect(settings);

            return obj switch
            {
                Human h => new HumanInfo(
                    h.Id,
                    h.Name,
                    rect,
                    h.Speed * settings.MapWidth * World.TICKS_PER_SECOND * WorldSettings.CELL_METERS,
                    h.CurrentTaskTitle,
                    h.NextTaskTitle,
                    h.Thirst,
                    h.Fatigue,
                    h.FatigueFixed,
                    Shelter(h),
                    h.PerkText,
                    h.Path?.Start.ToEntityPoint(settings) ?? PointI.INVALID,
                    h.Path?.End.ToEntityPoint(settings) ?? PointI.INVALID).Text,
                Hut hut => new HutInfo(hut.Id, hut.Owner?.Name).Text,
                _ => new DefaultInfo(obj.Id).Text,
            };
        }

        if (world.FindBranch(id) is Branch branch)
        {
            var rect = new Rect(branch.Pos, branch.Size).ToEntityRect(settings);

            return new BranchInfo(
                branch.Id,
                rect,
                State(branch),
                Tree(branch),
                Owner(branch),
                Store(branch),
                Claim(branch)).Text;
        }

        return new NullInfo().Text;
    }

    /// <summary>
    /// Что с жильём: шалаш строится, построен — или места под него ещё нет. Ветка в руках
    /// тоже здесь: по ней видно, чем житель занят прямо сейчас.
    /// </summary>
    private static string Shelter(Human human)
    {
        if (!human.Homeless)
            return "шалаш построен";

        var state = human.HutSite.IsInvalid()
            ? "шалаш: место ещё не выбрано"
            : $"шалаш: веток {human.HutBranches} из {Hut.BRANCHES_REQUIRED}";

        return human.Carried is null ? state : state + ", ветка в руках";
    }

    /// <summary>Ветка лежит на земле, летит с кроны или едет в руках у жителя.</summary>
    private string State(Branch branch)
    {
        if (!branch.IsFree)
            return $"в руках у {Name(Carrier(branch))}";

        return branch.FallRemainder(world.TimeSeconds) > 0 ? "падает с кроны" : "лежит на земле";
    }

    /// <summary>Кто её несёт: ветка в руках одна, поэтому поиск по жителям короткий.</summary>
    private int Carrier(Branch branch)
    {
        foreach (var obj in world.Objects.Values)
        {
            if (obj is Human human && human.Carried == branch)
                return human.Id;
        }

        return -1;
    }

    /// <summary>С какого дерева свалилась: по нему на карте видно, откуда она взялась.</summary>
    private string Tree(Branch branch)
    {
        if (branch.SourceTree == Branch.NO_TREE)
            return "не известно";

        var tree = world.Objects.TryGetValue(branch.SourceTree, out var source) ? source : null;

        if (tree is null)
            return $"{branch.SourceTree} (дерева уже нет)";

        var rect = map.Rects[tree.Id].ToEntityRect(settings);

        return $"{branch.SourceTree} ({rect.Left},{rect.Top})";
    }

    /// <summary>Чья ветка: вытрясенную берёт только тот, кто её вытряс (см. <see cref="Branch.Owner"/>).</summary>
    private string Owner(Branch branch) =>
        branch.Owner == Branch.NO_OWNER ? "ничья — подберёт любой" : Name(branch.Owner);

    /// <summary>Лежит ли она на чьём-то складе у места под шалаш: оттуда ветки не берут.</summary>
    private string Store(Branch branch)
    {
        if (!branch.IsFree)
            return "—";

        foreach (var obj in world.Objects.Values)
        {
            if (obj is Human human && !human.HutSite.IsInvalid() && human.HutSite.Contains(branch.Pos))
                return human.Name;
        }

        return "—";
    }

    /// <summary>Кто за ней пошёл: пока он идёт, ветку не берёт никто (см. <see cref="Branch.ClaimedBy"/>).</summary>
    private string Claim(Branch branch) =>
        branch.ClaimedBy == Branch.NO_CLAIM ? "—" : Name(branch.ClaimedBy);

    private string Name(int id) => id < 0 ? "—" : world.FindHuman(id)?.Name ?? $"#{id}";
}
