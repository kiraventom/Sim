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
            Жителей: {world.Objects.Values.OfType<Human>().Count()} (запрошено {settings.HumansCount})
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

    /// <summary>Сколько раз пробуем поставить объект, прежде чем сдаться.</summary>
    private const int PLACE_ATTEMPTS = 3;

    private void PlaceResidents()
    {
        var humans = 0;
        var houses = 0;

        for (int i = 0; i < settings.HumansCount; ++i)
        {
            var human = humanFactory.Build();
            var house = buildingFactory.BuildHouse();

            house.AssignOwner(human);

            if (Place(house))
                ++houses;

            if (Place(human))
                ++humans;
        }

        // Раньше единственным следом неудачной расстановки были LogError в файле: если
        // жители не вставали, мир выглядел пустым, и понять это из UI было нельзя.
        if (humans < settings.HumansCount)
            logger.LogWarning("Жители: поставлено {Placed} из {Requested}, домов {Houses}",
                humans, settings.HumansCount, houses);
        else
            logger.LogInformation("Жители: поставлено {Placed} из {Requested}, домов {Houses}",
                humans, settings.HumansCount, houses);
    }

    /// <summary>
    /// Поставить объект на карту. Пробуем несколько раз: прямоугольник каждый раз случайный,
    /// и в плотном мире с первого раза место может не найтись.
    /// </summary>
    private bool Place(SimObject obj)
    {
        for (int attempt = 0; attempt < PLACE_ATTEMPTS; ++attempt)
        {
            var rect = obj.RandStartRect(map);

            if (rect.IsInvalid())
            {
                logger.LogDebug("Failed to find free rect for size {Size}, attempt {Attempt}", obj.Size, attempt);
                continue;
            }

            if (!map.TryPlace(obj.Id, rect))
            {
                logger.LogDebug("Failed to place {Id} at {Rect}, attempt {Attempt}", obj.Id, rect, attempt);
                continue;
            }

            world.AddObject(obj);
            logger.LogTrace("Placed {Id} at {Rect}", obj.Id, rect);
            return true;
        }

        logger.LogWarning("Не удалось поставить объект {Id} (размер {Size}) за {Attempts} попытки",
            obj.Id, obj.Size, PLACE_ATTEMPTS);

        return false;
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
