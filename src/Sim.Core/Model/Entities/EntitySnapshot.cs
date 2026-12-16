using System.Collections.Generic;

namespace Sim.Model.Entities;

public class EntitySnapshot
{
    private readonly List<ObstacleEntity> _obstacles = new();
    private readonly List<PathPartEntity> _pathParts = new();
    private readonly List<HumanEntity> _humans = new();
    private readonly List<BuildingEntity> _buildings = new();
    private readonly List<BranchEntity> _branches = new();
    private readonly List<int> _shakenTrees = new();
    private readonly HashSet<int> _related = [];

    public IReadOnlyList<ObstacleEntity> Obstacles => _obstacles;
    public IReadOnlyList<PathPartEntity> PathParts => _pathParts;
    public IReadOnlyList<HumanEntity> Humans => _humans;
    public IReadOnlyList<BuildingEntity> Buildings => _buildings;

    /// <summary>Ветки: лежат на земле или едут в руках. Их место меняется каждый тик.</summary>
    public IReadOnlyList<BranchEntity> Branches => _branches;

    /// <summary>
    /// Объекты, связанные с выбранным (житель — его шалаш и ветки, ветка — её дерево и хозяин,
    /// дерево — его ветки). Рендер подсвечивает их другим цветом: по ним видно, чьё это и откуда.
    /// Множество, а не список: рендер спрашивает «связан ли» для каждого объекта кадра.
    /// </summary>
    public IReadOnlySet<int> RelatedIds => _related;

    /// <summary>То же множество, но для сборки снапшота (см. <see cref="EntityBuilder"/>).</summary>
    internal HashSet<int> RelatedBuffer => _related;

    /// <summary>
    /// Деревья, которые прямо сейчас трясут (по id препятствия): рендер по ним качает
    /// крону. Список короткий (один-два на весь мир), поэтому без множеств и словарей.
    /// </summary>
    public IReadOnlyList<int> ShakenTrees => _shakenTrees;

    /// <summary>
    /// Время мира в секундах — часы анимации. По нему рендер считает фазу качания
    /// и полёта ветки, поэтому на паузе картинка замирает вместе с миром.
    /// </summary>
    public double WorldSeconds { get; set; }

    /// <summary>
    /// Освещённость мира: 0 — ночь, 1 — ровный день (см. <see cref="Sim.Model.DayNight"/>).
    /// По ней рендер накладывает синий или жёлтый тинт — это часть картинки, а не
    /// настройка мира, поэтому она едет в снапшоте вместе с объектами.
    /// </summary>
    public double Daylight { get; set; } = 1;

    /// <summary>Часы суток в снапшоте (0…24) — для отладки и тестов.</summary>
    public double WorldHours { get; set; } = Sim.Model.DayNight.START_HOUR;

    internal void Add(ObstacleEntity obstacle) => _obstacles.Add(obstacle);

    /// <summary>
    /// Добавить пачкой — так в снапшот попадают неподвижные объекты из кэша
    /// <see cref="EntityBuilder"/>: на большом мире их десятки тысяч.
    /// </summary>
    internal void AddRange(IEnumerable<ObstacleEntity> obstacles) => _obstacles.AddRange(obstacles);
    internal void AddRange(IEnumerable<BuildingEntity> buildings) => _buildings.AddRange(buildings);
    internal void Add(PathPartEntity line) => _pathParts.Add(line);
    internal void Add(HumanEntity human) => _humans.Add(human);
    internal void Add(BuildingEntity building) => _buildings.Add(building);
    internal void Add(BranchEntity branch) => _branches.Add(branch);
    internal void AddRange(IEnumerable<BranchEntity> branches) => _branches.AddRange(branches);
    internal void AddShakenTree(int id) => _shakenTrees.Add(id);

    internal void Clear()
    {
        _obstacles.Clear();
        _pathParts.Clear();
        _humans.Clear();
        _buildings.Clear();
        _branches.Clear();
        _shakenTrees.Clear();
        _related.Clear();
    }

    internal void CloneFrom(EntitySnapshot source)
    {
        Clear();

        _obstacles.AddRange(source.Obstacles);
        _pathParts.AddRange(source.PathParts);
        _humans.AddRange(source.Humans);
        _buildings.AddRange(source.Buildings);
        _branches.AddRange(source.Branches);
        _shakenTrees.AddRange(source.ShakenTrees);

        foreach (var related in source.RelatedIds)
            _related.Add(related);

        Daylight = source.Daylight;
        WorldHours = source.WorldHours;
        WorldSeconds = source.WorldSeconds;
    }
}
