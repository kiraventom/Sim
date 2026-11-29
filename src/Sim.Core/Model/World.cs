using Microsoft.Extensions.Logging;
using Sim.Model.Objects;
using System;
using System.Collections.Generic;

namespace Sim.Model;

internal class World
{
    /// <summary>Сколько тиков симуляции в секунду при обычной скорости.</summary>
    public const int TICKS_PER_SECOND = 60;

    private readonly Dictionary<int, SimObject> _objects = [];

    public World(ILogger<World> logger, Map map, PathBudget pathBudget)
    {
        Logger = logger;
        Map = map;
        PathBudget = pathBudget;
        Map.HasCollision = id => _objects.TryGetValue(id, out var obj) && obj.HasCollision;
        Map.BlocksPath = id => _objects.TryGetValue(id, out var obj) && obj.BlocksPath;
    }

    public ILogger<World> Logger { get; }
    public Map Map { get; }
    private PathBudget PathBudget { get; }

    internal IReadOnlyDictionary<int, SimObject> Objects => _objects;

    public event Action AfterTick;

    internal void Tick()
    {
        // маршруты строим не больше N за тик, иначе несколько одновременных поисков
        // складываются в один рывок
        PathBudget.BeginTick();

        foreach (var obj in Objects.Values)
        {
            if (obj is Movable movable)
            {
                var pos = Map[movable.Id].Pos;
                var moveOffset = movable.GetMoveOffset(pos);
                if (Map.TryMove(movable.Id, moveOffset))
                    continue;

                // обычное дело: шаг упёрся в стену. Путь пересоберётся от текущей точки.
                Logger.LogDebug("Move of {Id} was blocked, path will be rebuilt", obj.Id);
                movable.OnMoveBlocked();
            }
        }

        AfterTick?.Invoke();
    }

    internal void AddObject(SimObject obj) => _objects.Add(obj.Id, obj);
}
