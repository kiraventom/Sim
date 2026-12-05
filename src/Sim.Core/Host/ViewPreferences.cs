namespace Sim.Host;

/// <summary>
/// Что показывать на карте. Это не настройка мира (<see cref="Sim.Model.WorldSettings"/>):
/// переключается на ходу кнопкой, без пересоздания мира и без остановки симуляции.
///
/// * <see cref="PathsVisible"/> — рисовать траектории (маршруты) жителей.
///   Выключено — <see cref="Sim.Model.Entities.EntityBuilder"/> вообще не собирает
///   сегменты маршрутов: на большой карте их сотни, и пересобирать их в каждом кадре,
///   чтобы не рисовать, незачем.
/// </summary>
public sealed class ViewPreferences
{
    public bool PathsVisible { get; set; } = true;
}
