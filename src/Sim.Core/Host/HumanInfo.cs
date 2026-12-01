using Sim.Geometry;

namespace Sim.Host;

internal readonly struct HumanInfo(int id, string name, RectI rect, double speedCellsPerSecond, string currentTask, string nextTask, PointI from, PointI to) : IObjectInfo
{
    public string Text { get; } =
    $"""
    Имя: {name}
    id: {id}
    Позиция: {rect.Left},{rect.Top}
    Размер: {rect.Size.Width}x{rect.Size.Height} клеток
    Скорость: {speedCellsPerSecond:0.#} клеток/с
    Сейчас: {currentTask}
    Дальше: {nextTask}
    Откуда: {from}
    Куда: {to}
    """;
}
