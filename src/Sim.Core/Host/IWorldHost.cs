using Sim.Geometry;
using Sim.Model.Entities;

namespace Sim.Host;

public interface IWorldHost
{
    SizeI WorldSize { get; }

    int SelectedObjectId { get; }

    long SnapshotVersion { get; }

    void SelectNextObject();
    void SelectPrevObject();

    /// <summary>
    /// Выбрать объект по id (например, тапом по карте). Неизвестный id — снять выбор.
    /// </summary>
    bool SelectObject(int id);

    string GetInfo(int id);
    string GetWorldInfo();

    void TogglePause();

    /// <summary>Во сколько раз мир идёт быстрее реального времени (1 — как в жизни).</summary>
    double SpeedMultiplier { get; set; }

    void SpeedUp();
    void SlowDown();
    void ResetSpeed();

    /// <summary>Рисовать ли траектории жителей (кнопка в UI).</summary>
    bool PathsVisible { get; set; }

    void UpdateSnapshot(EntitySnapshot snapshot);
    void UnselectObject();
}
