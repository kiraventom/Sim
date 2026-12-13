namespace Sim.Host;

/// <summary>
/// Панель по шалашу: видно, что это жилище, а не просто постройка, и чей он.
/// </summary>
internal readonly struct HutInfo(int id, string owner) : IObjectInfo
{
    public string Text { get; } =
        $"""
        Шалаш (жилище)
        id: {id}
        Хозяин: {owner ?? "—"}
        """;
}
