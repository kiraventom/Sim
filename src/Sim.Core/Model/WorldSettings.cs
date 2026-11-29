namespace Sim.Model;

/// <summary>
/// Настройки мира. Размер карты — это единицы измерения («клетки»): сам мир
/// нормализованный [0..1]², поэтому меняется только масштаб чисел в панелях.
/// </summary>
public record WorldSettings(int HumansCount = 10, int ObstaclesCount = 120, int MapWidth = 1000, int MapHeight = 1000);
