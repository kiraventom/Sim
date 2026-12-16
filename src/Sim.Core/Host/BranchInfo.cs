using Sim.Geometry;

namespace Sim.Host;

/// <summary>
/// Панель по ветке: откуда она взялась, где лежит и чья она.
///
/// Ветка — отдельный предмет мира, а не «препятствие» (см. <see cref="Sim.Model.Objects.Branch"/>),
/// поэтому в общем списке объектов её нет и панель у неё своя: по ней видно, с какого дерева
/// ветка свалилась, кому принадлежит вытрясенная и не лежит ли она на чьём-то складе.
/// </summary>
internal readonly struct BranchInfo(
    int id,
    RectI rect,
    string state,
    string tree,
    string owner,
    string store,
    string claim) : IObjectInfo
{
    public string Text { get; } =
        $"""
        Ветка
        id: {id}
        Позиция: {rect.Left},{rect.Top}
        Состояние: {state}
        С дерева: {tree}
        Хозяин: {owner}
        На складе: {store}
        Идёт за ней: {claim}
        """;
}
