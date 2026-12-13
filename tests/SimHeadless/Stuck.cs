using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sim.Geometry;
using Sim.Host;
using Sim.Model;
using Sim.Model.Objects;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Point = Sim.Geometry.Point;

namespace SimHeadless;

/// <summary>
/// Режим «кто где стоит»: мир тикается руками (хост на паузе), позиции сэмплируются,
/// и по каждому жителю считается самый долгий простой в тиках.
///
/// Зачем отдельно от <c>--probe</c>: проверка «двигается большинство» проходит и тогда,
/// когда половина жителей стоит у домов навсегда — «большинство» прячет хвост. Здесь
/// важен именно хвост (сколько тиков подряд житель не сдвинулся) и состояние того,
/// кто стоит: задача, есть ли маршрут, куда он просил, что вокруг.
///
/// Отдых дома — не простой: пока житель внутри, он и должен стоять.
/// </summary>
internal static class Stuck
{
    private const int SampleEveryTicks = 6;      // 0.1 с при 60 Гц

    /// <summary>
    /// «Не сдвинулся» — это меньше десятой доли того, что житель должен пройти за сэмпл.
    ///
    /// Раньше здесь стояло 1 клетка на 1000-й карте, но после перехода на реальные
    /// скорости (0.15–0.3 клетки за тик) в воде (×0.5) за 0.1 с он проходит меньше
    /// клетки — и нормальный шаг считался простоем.
    /// </summary>
    private const double StillShareOfStep = 0.1;

    /// <summary>Простой дольше этого (в тиках) — уже застревание, а не ожидание маршрута.</summary>
    private const int StuckTicks = 2 * World.TICKS_PER_SECOND;

    public static int Run(int seed, int humans, int obstacles, int seconds, double dt = 0)
    {
        if (seed != 0)
            Sim.Utils.RND.SetSeed(seed);

        // --dt — шаг мира за тик, как на высоком темпе: проверяем, что при длинном шаге
        // жители не встают (на телефоне на ×256 вставали все). По умолчанию — 1/60.
        if (dt <= 0)
            dt = World.SECONDS_PER_TICK;

        var settings = new WorldSettings(HumansCount: humans, ObstaclesCount: obstacles, MapWidth: 1000, MapHeight: 1000);
        var host = Sim.Host.HostBuilder.Create().UseSettings(settings).Build();
        host.Start();

        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();
        var world = host.Services.GetRequiredService<World>();
        var map = host.Services.GetRequiredService<Map>();
        var terrain = host.Services.GetRequiredService<TerrainGrid>();
        var planner = host.Services.GetRequiredService<PathPlanner>();

        // выше ×128 хост выключает маршруты (PathPlanner.Enabled); ×128 при потолке
        // 240 тиков — это шаг ×32 от обычного, то же условие повторяем здесь
        if (dt > 32 * World.SECONDS_PER_TICK)
            planner.Enabled = false;

        var snapshot = new Sim.Model.Entities.EntitySnapshot();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            Thread.Sleep(50);
            worldHost.UpdateSnapshot(snapshot);
        }
        while (snapshot.Humans.Count == 0 && DateTime.UtcNow < deadline);

        worldHost.TogglePause();
        Thread.Sleep(100);

        var previous = new Dictionary<int, Point>();
        var still = new Dictionary<int, int>();
        var maxStill = new Dictionary<int, int>();
        var moved = new Dictionary<int, double>();
        var worstAt = new Dictionary<int, Point>();
        var restTicks = new Dictionary<int, int>();
        var homeVisits = new Dictionary<int, int>();
        var wasInside = new Dictionary<int, bool>();
        var traced = new HashSet<int>();

        var ticks = seconds * World.TICKS_PER_SECOND;
        var lastBlocked = new Dictionary<int, bool>();
        var logged = 0;

        for (int tick = 0; tick < ticks; ++tick)
        {
            world.Tick(dt);

            // откуда житель попадает в непроходимую клетку: этого быть не должно вовсе
            foreach (var human in world.Objects.Values.OfType<Human>())
            {
                var id = human.Id;
                var blockedNow = terrain.SpeedFactorAt(map[id].Pos) <= 0;

                if (blockedNow && !lastBlocked.GetValueOrDefault(id) && logged++ < 6)
                {
                    Console.WriteLine($"--- вход в непроходимое: {human.Name} (id {id}) в {Fmt(map[id].Pos)}, задача «{human.CurrentTaskTitle}», "
                        + $"шаг был {Fmt(previous.GetValueOrDefault(id))}, маршрут {(human.Path is null ? "нет" : "есть")}, "
                        + $"цель {Fmt(PlanTargetOf(human))}, fallback {Fmt(FallbackOf(human))}");

                    foreach (var other in world.Objects.Values.OfType<Human>().Where(h => h.Id == id))
                        Console.WriteLine("    кто мешает: " + Blockers(map, other, map[id].Pos));
                }

                lastBlocked[id] = blockedNow;
            }

            if (tick % 60 == 0)
                ReportPlanner(planner, tick);

            foreach (var human in world.Objects.Values.OfType<Human>())
            {
                if (still.GetValueOrDefault(human.Id) < 20 || !traced.Add(human.Id))
                    continue;

                Console.WriteLine($"--- трассировка {human.Name} (id {human.Id}), тик {tick}");
                Trace(world, map, terrain, human, 24, dt);
            }

            if (tick % SampleEveryTicks != 0)
                continue;

            foreach (var human in world.Objects.Values.OfType<Human>())
            {
                var id = human.Id;
                var pos = map[id].Pos;
                var inside = !human.IsOutside;

                moved[id] = moved.GetValueOrDefault(id) + (previous.TryGetValue(id, out var was) ? (pos - was).Length : 0);

                if (wasInside.GetValueOrDefault(id) != inside)
                {
                    wasInside[id] = inside;

                    if (inside)
                        homeVisits[id] = homeVisits.GetValueOrDefault(id) + 1;
                }

                // отдых и сон — не простой: житель стоит по делу (дома, на отдыхе, во сне)
                if (inside || human.Activity != HumanActivity.Walking)
                {
                    restTicks[id] = restTicks.GetValueOrDefault(id) + 1;
                    still[id] = 0;
                }
                else if (previous.TryGetValue(id, out var last)
                    && (pos - last).Length < human.Speed * SampleEveryTicks * StillShareOfStep)
                {
                    still[id] = still.GetValueOrDefault(id) + 1;

                    if (still[id] > maxStill.GetValueOrDefault(id))
                    {
                        maxStill[id] = still[id];
                        worstAt[id] = pos;
                    }
                }
                else
                {
                    still[id] = 0;
                }

                previous[id] = pos;
            }
        }

        var idle = 0;
        var stuck = 0;

        Console.WriteLine();
        Console.WriteLine($"мир: {humans} жителей, {obstacles} препятствий, {seconds} с ({ticks} тиков), сетка {terrain.Size}×{terrain.Size}");
        Console.WriteLine("id          имя              прошёл  простой  домой  сейчас          местность  до дома");

        foreach (var human in world.Objects.Values.OfType<Human>().OrderBy(h => h.Id))
        {
            var id = human.Id;
            var pos = map[id].Pos;
            var idleTicks = maxStill.GetValueOrDefault(id) * SampleEveryTicks;

            if (idleTicks >= StuckTicks)
                ++stuck;

            if (moved.GetValueOrDefault(id) * 1000 > 10)
                ++idle;

            var house = human.Homeless ? "—" : $"{(map[human.House.Id].Center - pos).Length * 1000:0} кл";

            Console.WriteLine($"{id,-11} {human.Name,-16} {moved.GetValueOrDefault(id) * 1000,6:0} {idleTicks,8} "
                + $"{homeVisits.GetValueOrDefault(id),6} {(human.IsOutside ? human.CurrentTaskTitle : "дома"),-16} "
                + $"{terrain.SpeedFactorAt(pos),4:0.00}      {house}  "
                + $"жажда {human.Thirst * 100,3:0}%  усталость {human.Fatigue * 100,3:0}%");

            if (idleTicks >= StuckTicks)
            {
                var at = worstAt.GetValueOrDefault(id);

                Console.WriteLine($"            стоял {idleTicks} тиков в {Fmt(at)}: маршрут {(human.Path is null ? "нет" : "есть")}, "
                    + $"цель {Fmt(PlanTargetOf(human))}, cooldown {CooldownOf(human)}, fallback {Fmt(FallbackOf(human))}, "
                    + $"проходимость {terrain.SpeedFactorAt(at):0.00}, вокруг {string.Join(" ", Neighbourhood(terrain, at, human.Speed))}");

                Console.WriteLine($"            шалаш: {(human.HutSite.IsInvalid() ? "места нет" : $"место {Fmt(human.HutSite.Center)}")}, "
                    + $"веток {human.HutBranches}, в руках {(human.Carried is null ? "пусто" : "ветка")}, "
                    + $"задача {human.HutDebug}");

                Console.WriteLine("            мешает шагу: " + Blockers(map, human, at));
            }
        }

        Console.WriteLine();
        Console.WriteLine($"итог: сдвинулись {idle} из {world.Objects.Values.OfType<Human>().Count()}; "
            + $"стояли дольше {StuckTicks / World.TICKS_PER_SECOND} с: {stuck}; "
            + $"сэмплов отдыха/сна: {restTicks.Values.Sum()}, визитов домой: {homeVisits.Values.Sum()}; "
            + $"время: {world.ClockText} ({(world.IsNight ? "ночь" : "день")})");

        host.StopAsync().GetAwaiter().GetResult();
        host.Dispose();

        return stuck == 0 ? 0 : 1;
    }

    /// <summary>Очередь и поток поиска: рост «в работе» без готовых ответов — затык планировщика.</summary>
    private static void ReportPlanner(PathPlanner planner, int tick)
    {
        var thread = (Thread)Field(planner, "_thread").GetValue(planner);
        var results = (System.Collections.ICollection)Field(planner, "_results").GetValue(planner);
        var queue = (System.Collections.ICollection)Field(planner, "_queue").GetValue(planner);

        Console.WriteLine($"  [планировщик] тик {tick,4}: поток {(thread.IsAlive ? thread.ThreadState.ToString() : "мёртв")}, "
            + $"в работе {planner.PendingCount}, готовых {results.Count}, в очереди {queue.Count}");
    }

    /// <summary>Состояние жителя по тикам: что просит, что получает и сдвигается ли.</summary>
    private static void Trace(World world, Map map, TerrainGrid terrain, Human human, int ticks, double dt)
    {
        var id = human.Id;

        for (int i = 0; i < ticks; ++i)
        {
            var before = map[id].Pos;
            world.Tick(dt);
            var after = map[id].Pos;
            var path = human.Path;
            var node = path?.TargetPoint ?? Point.INVALID;
            var direct = MovementPlanner.GetDirectOffset(after, PlanTargetOf(human), human.Speed);

            Console.WriteLine($"  #{i,2} pos {Fmt(after)} шаг {(after - before).Length * 1000,5:0.00} кл  "
                + $"узел {Fmt(node)} конец {Fmt(path?.End ?? Point.INVALID)} cooldown {CooldownOf(human),2}  "
                + $"вбок {Fmt(FallbackOf(human))} цель {Fmt(PlanTargetOf(human))} "
                + $"«{(human.IsOutside ? human.CurrentTaskTitle : "дома")}/{human.NextTaskTitle}»  "
                + $"тут {terrain.SpeedFactorAt(after):0.00} прямой шаг {Fmt(direct)} ({terrain.SpeedFactorAt(after + direct):0.00})");
        }
    }

    /// <summary>Кто именно не пускает: объекты, в которые упрётся прямоугольник жителя.</summary>
    private static string Blockers(Map map, Human human, Point at)
    {
        var offset = FallbackOf(human);
        var next = map[human.Id].Offset(offset.IsZero() ? new Point(human.Speed, 0) : offset);
        var found = new List<string>();

        foreach (var id in map.Rects.Keys)
        {
            if (id == human.Id || map.ResolveObject(id) is not { BlocksPath: true } obj)
                continue;

            var parts = map.Parts(id).Count > 0 ? map.Parts(id) : [map[id]];

            foreach (var part in parts)
            {
                if (!part.Intersects(next))
                    continue;

                found.Add($"{obj.GetType().Name}#{id} {part}");
                break;
            }
        }

        return found.Count == 0 ? "никто (упёрлись в край карты?)" : string.Join(", ", found.Take(4));
    }

    /// <summary>Проходимость в 8 направлениях на один шаг жителя — видно, заперт он или нет.</summary>
    private static IEnumerable<string> Neighbourhood(TerrainGrid terrain, Point pos, double speed)
    {
        for (int i = 0; i < 8; ++i)
        {
            var angle = Math.PI * i / 4;
            yield return $"{terrain.SpeedFactorAt(pos + new Point(Math.Cos(angle), Math.Sin(angle)) * speed):0.00}";
        }
    }

    private static string Fmt(Point point) => point.IsInvalid() ? "нет" : $"{point.X:0.000},{point.Y:0.000}";

    private static Point PlanTargetOf(Human human) => (Point)Field(human, "PlanTarget").GetValue(human);

    private static Point FallbackOf(Human human) => (Point)Field(human, "FallbackStep").GetValue(human);

    private static int CooldownOf(Human human) => (int)Field(human, "PathCooldown").GetValue(human);

    private static FieldInfo Field(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? target.GetType().BaseType?.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

        return field ?? throw new InvalidOperationException($"нет поля {name}");
    }
}
