using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sim.Geometry;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Generation;
using Sim.Model.Objects;
using Sim.Model.Objects.Obstacles;

namespace Sim.Host;

internal class WorldHost(
    ILogger<WorldHost> logger,
    World world,
    Map map,
    TerrainGrid terrain,
    IdContainer idContainer,
    EntityCache cache,
    EntityBuilder entityBuilder,
    ObjectInfoBuilder infoBuilder,
    WorldSettings settings,
    HumanFactory humanFactory,
    ObstacleFactory obstacleFactory,
    BuildingFactory buildingFactory) : BackgroundService, IWorldHost
{
    private double SpeedMod = 1.0;
    private int Interval => Math.Max(1, (int)((1000.0 * SpeedMod) / World.TICKS_PER_SECOND));

    private bool _isPaused = false;
    private int _selectedIndex = -1;

    private readonly LandscapeGenerator _landscape = new();
    private readonly List<int> _waterIds = [];
    private string _landscapeInfo = "—";

    public SizeI WorldSize => new SizeI(settings.MapWidth, settings.MapHeight);

    public int SelectedObjectId => _selectedIndex >= 0 && _selectedIndex < idContainer.Ids.Count ? idContainer.Ids[_selectedIndex] : -1;

    public long SnapshotVersion => cache.Version;

    public void UpdateSnapshot(EntitySnapshot snapshot) => cache.UpdateSnapshot(snapshot);

    public void TogglePause() => _isPaused = !_isPaused;

    public void SelectNextObject()
    {
        if (idContainer.Ids.Count == 0)
            return;

        _selectedIndex = _selectedIndex == idContainer.Ids.Count - 1 ? 0 : _selectedIndex + 1;
        entityBuilder.SelectedObjectId = SelectedObjectId;
    }

    public void SelectPrevObject()
    {
        if (idContainer.Ids.Count == 0)
            return;

        _selectedIndex = _selectedIndex <= 0 ? idContainer.Ids.Count - 1 : _selectedIndex - 1;
        entityBuilder.SelectedObjectId = SelectedObjectId;
    }

    /// <summary>
    /// Выбор по id — то, что нужно тапу по карте: раньше единственным способом было
    /// прокручивать «следующий/предыдущий» до нужного id.
    /// </summary>
    public bool SelectObject(int id)
    {
        var ids = idContainer.Ids;
        var index = -1;

        for (int i = 0; i < ids.Count; ++i)
        {
            if (ids[i] != id)
                continue;

            index = i;
            break;
        }

        _selectedIndex = index;
        entityBuilder.SelectedObjectId = SelectedObjectId;

        return index >= 0;
    }

    public void UnselectObject()
    {
        _selectedIndex = -1;
        entityBuilder.SelectedObjectId = -1;
    }

    public string GetInfo(int id) => infoBuilder.Build(world.Objects.GetValueOrDefault(id));

    public string GetWorldInfo()
    {
        return
            $"""
            Пауза: {_isPaused}
            Скорость: {(1.0 / SpeedMod):0.##}x ({Interval} мс на тик, {World.TICKS_PER_SECOND} тиков/с)
            Карта: {settings.MapWidth}×{settings.MapHeight} клеток
            Течение реки: {(settings.RiverCurrent ? "вкл" : "выкл")}
            Препятствий: {_landscapeInfo}
            """;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PlaceObjects();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Interval));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!_isPaused)
                world.Tick();

            timer.Period = TimeSpan.FromMilliseconds(Interval);
        }
    }

    /// <summary>
    /// Порядок важен: сначала ландшафт, по нему — сетка проходимости (нужна, чтобы дома
    /// и жители не появлялись в глубине озера или в камне), потом дома и жители,
    /// и в конце сетка пересчитывается уже с домами — они блокируют клетки.
    /// </summary>
    private void PlaceObjects()
    {
        PlaceObstacles();

        terrain.Build();
        map.CanStand = terrain.IsPassable;

        PlaceResidents();

        terrain.Build();
        entityBuilder.SelectedObjectId = -1;

        logger.LogInformation("Карта {Width}x{Height}, местность: {Landscape}", settings.MapWidth, settings.MapHeight, _landscapeInfo);
    }

    private void PlaceObstacles()
    {
        var items = _landscape.Generate(settings.ObstaclesCount);
        var counts = new Dictionary<ObstacleKind, int>();
        var parts = 0;

        foreach (var item in items)
        {
            var obstacle = obstacleFactory.Build(item);

            // река впадает в озеро, поэтому этим двум пересекаться можно
            var canOverlapWater = item.Kind == ObstacleKind.River;

            if (!map.TryPlaceShape(obstacle.Id, item.Bounds, item.Parts, canOverlapWater ? _waterIds : null))
            {
                logger.LogWarning("Не удалось поставить {Kind} на {Bounds}, пропускаем", item.Kind, item.Bounds);
                continue;
            }

            world.AddObject(obstacle);
            parts += item.Parts.Length;

            if (item.Kind is ObstacleKind.Lake or ObstacleKind.River)
                _waterIds.Add(obstacle.Id);

            counts[item.Kind] = counts.GetValueOrDefault(item.Kind) + 1;
        }

        _landscapeInfo = DescribeLandscape(counts, parts);
    }

    private static string DescribeLandscape(Dictionary<ObstacleKind, int> counts, int parts)
    {
        var text = new StringBuilder();

        text.Append(counts.Values.Sum()).Append(" объектов (").Append(parts).Append(" плит): ");

        text.Append("лес ").Append(counts.GetValueOrDefault(ObstacleKind.Forest));
        text.Append(", камни ").Append(counts.GetValueOrDefault(ObstacleKind.Rock));
        text.Append(", озёр ").Append(counts.GetValueOrDefault(ObstacleKind.Lake));
        text.Append(", рек ").Append(counts.GetValueOrDefault(ObstacleKind.River));

        return text.ToString();
    }

    private void PlaceResidents()
    {
        for (int i = 0; i < settings.HumansCount; ++i)
        {
            var human = humanFactory.Build();
            var house = buildingFactory.BuildHouse();

            house.AssignOwner(human);

            Place(house);
            Place(human);
        }
    }

    private void Place(SimObject obj)
    {
        var rect = obj.RandStartRect(map);

        if (rect.IsInvalid())
        {
            logger.LogError("Failed to find free rect for size {Size}, skipping", obj.Size);
            return;
        }

        if (map.TryPlace(obj.Id, rect))
        {
            world.AddObject(obj);
            logger.LogTrace("Placed {Id} at {Rect}", obj.Id, rect);
        }
        else
        {
            logger.LogError("Failed to place {Id} at {Rect}, skipping", obj.Id, rect);
        }
    }

    public void SpeedUp()
    {
        var speedMod = SpeedMod * 0.5;
        SpeedMod = speedMod < 0.05 ? 0.05 : speedMod;
    }

    public void SlowDown()
    {
        var speedMod = SpeedMod * 2;
        SpeedMod = speedMod > 50 ? 50 : speedMod;
    }

    public void ResetSpeed()
    {
        SpeedMod = 1.0;
    }
}
