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

    void SpeedUp();
    void SlowDown();
    void ResetSpeed();
    
    void UpdateSnapshot(EntitySnapshot snapshot);
    void UnselectObject();
}
