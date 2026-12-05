using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;
using Sim.Model.Objects.Obstacles;

namespace Sim.Model.Entities;

internal class EntityBuilder
{
    private readonly ILogger<EntityBuilder> logger;
    private readonly WorldSettings settings;
    private readonly World world;
    private readonly Map map;
    private readonly Sim.Host.ViewPreferences viewPreferences;

    public EntityBuilder(
        ILogger<EntityBuilder> logger,
        WorldSettings settings,
        World world,
        Map map,
        Sim.Host.ViewPreferences viewPreferences)
    {
        this.logger = logger;
        this.settings = settings;
        this.world = world;
        this.map = map;
        this.viewPreferences = viewPreferences;
    }

    /// <summary>
    /// Какой объект выделен. Области сетки рисуются только для него: раньше они
    /// добавлялись для всех объектов каждый тик, и это было заметной частью работы кадра.
    /// </summary>
    public int SelectedObjectId { get; set; } = -1;

    /// <summary>
    /// Мир расставлен. До этого карту обходить нельзя: расстановка идёт в своём потоке,
    /// а панель просит снапшот каждые 500 мс, и на большой карте генерация длится секунды
    /// (на 15000×15000 препятствий десятки тысяч) — обход словаря во время его изменения
    /// бросил бы исключение. Ставит <see cref="Sim.Host.WorldHost"/> в конце расстановки.
    /// </summary>
    public bool WorldReady { get; set; }

    /// <summary>
    /// Неподвижные объекты (препятствия и дома) строятся один раз: они за весь мир не
    /// двигаются, а на большом мире их десятки тысяч — пересобирать их 60 раз в секунду
    /// значит на каждом тике создавать мегабайты мусора.
    /// </summary>
    private readonly List<ObstacleEntity> _staticObstacles = [];
    private readonly List<BuildingEntity> _staticBuildings = [];

    /// <summary>id подвижных объектов — их и только их надо пересобирать каждый тик.</summary>
    private readonly List<int> _dynamicIds = [];

    private bool _staticBuilt;
    private int _staticRectsCount = -1;

    public EntitySnapshot UpdateSnapshot(EntitySnapshot snapshot)
    {
        snapshot.Clear();

        // время суток — до проверки готовности: тинт дня/ночи нужен и в первом кадре
        snapshot.Daylight = world.Daylight;
        snapshot.WorldHours = world.HoursOfDay;

        if (!WorldReady)
            return snapshot;

        BuildStatic();

        snapshot.AddRange(_staticObstacles);
        snapshot.AddRange(_staticBuildings);

        foreach (var id in _dynamicIds)
        {
            if (!map.Rects.TryGetValue(id, out var rect) || !world.Objects.TryGetValue(id, out var obj))
                continue;

            if (obj is not Human human)
                continue;

            var absRect = rect.ToEntityRect(settings);

            if (human.Path is Path path)
            {
                snapshot.Add(new HumanEntity(human.Id, absRect, human.Name));

                // траектории можно выключить кнопкой: тогда их и не собираем — на большой
                // карте сегментов маршрутов сотни, и строить их в каждом кадре впустую обидно
                if (viewPreferences.PathsVisible)
                    AddPath(snapshot, human.Id, path);
            }
            else if (human.IsOutside)
            {
                // отдыхающего дома не рисуем: его прямоугольник стоит у стены, внутри дома
                // он не влезает (дом непроходим) — на карте он был бы точкой у порога
                snapshot.Add(new HumanEntity(human.Id, absRect, human.Name));
            }

            AddAreas(snapshot, human.Id, rect);
        }

        return snapshot;
    }

    /// <summary>
    /// Собрать неподвижное и список подвижных. Пересобирается, когда меняется состав карты
    /// (в начале мира: сначала препятствия, потом дома, потом жители).
    /// </summary>
    private void BuildStatic()
    {
        if (_staticBuilt && _staticRectsCount == map.Rects.Count)
            return;

        _staticObstacles.Clear();
        _staticBuildings.Clear();
        _dynamicIds.Clear();

        foreach (var (id, rect) in map.Rects)
        {
            if (!world.Objects.TryGetValue(id, out var obj))
            {
                logger.LogError("Object {Id} is present on map, but not found in world", id);
                continue;
            }

            var absRect = rect.ToEntityRect(settings);

            switch (obj)
            {
                case Human human:
                    _dynamicIds.Add(human.Id);
                    break;

                case Obstacle o:
                    foreach (var part in map.Parts(id))
                        _staticObstacles.Add(new ObstacleEntity(o.Id, part.ToEntityRect(settings), o.Kind));

                    break;

                case House house:
                    _staticBuildings.Add(new BuildingEntity(house.Id, absRect, BuildingType.House));
                    break;

                case Workplace workplace:
                    _staticBuildings.Add(new BuildingEntity(workplace.Id, absRect, BuildingType.Workplace));
                    break;
            }
        }

        _staticBuilt = true;
        _staticRectsCount = map.Rects.Count;
    }

    private void AddPath(EntitySnapshot snapshot, int id, Path path)
    {
        var node = path.StartNode;

        while (true)
        {
            var nextNode = node.Next;
            if (nextNode is null)
                break;

            var pointA = node.Value.ToEntityPoint(settings);
            var pointB = nextNode.Value.ToEntityPoint(settings);
            snapshot.Add(new PathPartEntity(id, pointA, pointB, false, false));
            node = node.Next;
        }
    }

    private void AddAreas(EntitySnapshot snapshot, int id, Rect rect)
    {
        if (id != SelectedObjectId)
            return;

        var grid = map.GetAreaGrid(rect);
        for (int r = grid.Top; r <= grid.Bottom; ++r)
        {
            for (int c = grid.Left; c <= grid.Right; ++c)
            {
                var areaSize = new Size(1.0 / Map.AREAS_COUNT, 1.0 / Map.AREAS_COUNT);
                var areaPos = new Point((double)c / Map.AREAS_COUNT + areaSize.Width / 2, (double)r / Map.AREAS_COUNT + areaSize.Height / 2);
                var areaRect = new Rect(areaPos, areaSize);
                var areaAbsRect = areaRect.ToEntityRect(settings);
                var area = new AreaEntity(id, areaAbsRect);
                snapshot.Add(area);
            }
        }
    }
}
