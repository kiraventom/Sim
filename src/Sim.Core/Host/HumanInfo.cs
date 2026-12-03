using Sim.Geometry;

namespace Sim.Host;

internal readonly struct HumanInfo(int id, string name, RectI rect, double speedMetersPerSecond, string currentTask, string nextTask, PointI from, PointI to) : IObjectInfo
{
    public string Text { get; } =
    $"""
    Имя: {name}
    id: {id}
    Позиция: {rect.Left},{rect.Top}
    Размер: {rect.Size.Width}x{rect.Size.Height} клеток
    Скорость: {speedMetersPerSecond:0.##} м/с
    Сейчас: {currentTask}
    Дальше: {nextTask}
    Откуда: {from}
    Куда: {to}
    """;
}
