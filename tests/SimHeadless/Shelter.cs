using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sim.Geometry;
using Sim.Host;
using Sim.Model;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;
using Sim.Model.Objects.Obstacles;
using SimUi;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace SimHeadless;

/// <summary>
/// Режим «занятия жителей»: длинный прогон мира без UI, в котором видно, строят ли жители
/// шалаши и за какое время мира.
///
/// Зачем отдельный режим: шалаш — это часы тряски деревьев и ходьбы, в <c>--probe</c>
/// такое не проверить (там мир стоит на паузе и всё меряется точечно). Здесь мир тикается
/// руками с длинным шагом, а прогресс печатается по часам мира.
///
/// Порог, по которому судят об успехе, — не «все построили»: жителей на карте два десятка,
/// деревьев ~130, и ветка на дереве одна. Поэтому смотрим, что шалаши появляются, что
/// жители при этом не залипли и что ветки доходят от деревьев до склада.
/// </summary>
internal static class Shelter
{
    public static int Run(int seed, int humans, double days, double dt, int size, string shot)
    {
        if (seed != 0)
            Sim.Utils.RND.SetSeed(seed);

        if (dt <= 0)
            dt = 1.0;

        var settings = new WorldSettings(
            HumansCount: humans,
            ObstaclesCount: MainView.DefaultObstacles,
            MapWidth: size,
            MapHeight: size);

        var host = Sim.Host.HostBuilder.Create().UseSettings(settings).Build();
        host.Start();

        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();
        var world = host.Services.GetRequiredService<World>();
        var planner = host.Services.GetRequiredService<PathPlanner>();

        // маршруты нужны: на длинном шаге хост их выключает (выше ×128), а нам важно
        // именно поведение с поиском пути, иначе жители тычутся в деревья
        planner.Enabled = true;

        var snapshot = new Sim.Model.Entities.EntitySnapshot();
        var deadline = DateTime.UtcNow.AddSeconds(10);

        do
        {
            Thread.Sleep(50);
            worldHost.UpdateSnapshot(snapshot);
        }
        while (snapshot.Humans.Count == 0 && DateTime.UtcNow < deadline);

        var total = world.Objects.Values.OfType<Human>().Count();

        Console.WriteLine($"мир {size}×{size}: жителей {total}, деревьев {world.Trees.Count}, "
            + $"шаг мира {dt:0.##} с, суток {days:0.#}, сид {Sim.Utils.RND.Seed}");
        Console.WriteLine();

        worldHost.TogglePause();
        Thread.Sleep(100);

        var watch = Stopwatch.StartNew();
        var ticks = (long)Math.Ceiling(days * 24 * 3600 / dt);
        var reportEvery = (long)Math.Max(1, Math.Round(3600 / dt));   // раз в час мира
        var firstHutHour = -1.0;

        // Простой: раз в минуту мира смотрим, сдвинулся ли житель. Отдых и сон — не простой
        // (он и должен стоять), поэтому такие сэмплы пропускаем.
        var stillEvery = (long)Math.Max(1, Math.Round(60 / dt));
        var still = new Dictionary<int, int>();
        var stillMax = new Dictionary<int, int>();
        var positions = new Dictionary<int, Point>();

        // сколько раз два трясущих пришлись на одно дерево и с какого расстояния трясут
        var sharedShake = 0;
        var shakeMetres = 0.0;
        var shakeSamples = 0;
        var shakeMetresMax = 0.0;

        for (long tick = 0; tick < ticks; ++tick)
        {
            world.Tick(dt);

            if (tick % stillEvery == 0)
                SampleStill(world, positions, still, stillMax);

            if (tick % reportEvery == 0)
            {
                if (firstHutHour < 0 && world.Huts.Count > 0)
                    firstHutHour = world.TimeSeconds / 3600;

                var alive = world.Objects.Values.OfType<Human>().ToList();
                var hunted = alive.FirstOrDefault();

                // Двое одну ветку не трясут: считать надо по самим деревьям, а не по подписи
                // задачи — подпись может отставать на тик, а дерево — нет.
                var shakingTrees = alive
                    .Select(human => human.Hut?.ShakingTree)
                    .Where(tree => tree is not null)
                    .ToList();

                // Ветки ищутся у своего места под шалаш (HutTask.Choose): расстояние от места
                // до дерева — это и есть «сколько житель таскает за один раз».
                foreach (var human in alive.Where(h => h.CurrentTaskTitle == "трясёт дерево"))
                {
                    if (human.HutSite.IsInvalid())
                        continue;

                    var metres = world.Settings.MetersOf((world.Map[human.Id].Pos - human.HutSite.Center).Length);

                    shakeMetres += metres;
                    ++shakeSamples;
                    shakeMetresMax = Math.Max(shakeMetresMax, metres);
                }

                if (shakingTrees.Count != shakingTrees.Distinct().Count())
                {
                    ++sharedShake;

                    if (sharedShake <= 3)
                    {
                        Console.WriteLine($"    ДВОЕ НА ОДНОМ ДЕРЕВЕ: трясут {shakingTrees.Count}, деревьев {shakingTrees.Distinct().Count()}");

                        foreach (var human in alive.Where(h => h.Hut?.ShakingTree is not null))
                            Console.WriteLine($"      {human.Name}: {human.HutDebug}");
                    }
                }

                Console.WriteLine(
                    $"{(tick * dt / 3600):0} ч: шалашей {world.Huts.Count} из {total}, "
                    + $"веток на земле {world.BranchesOnGround}, упало {world.BranchesDropped}, "
                    + $"несут {alive.Count(h => h.Carried is not null)}, "
                    + $"трясут деревьев {shakingTrees.Count}, "
                    + $"с путём {alive.Count(h => h.Path is not null)}");

                if (hunted is not null)
                {
                    Console.WriteLine("    след: " + hunted.Name
                        + $", задача «{hunted.CurrentTaskTitle}»"
                        + $", поз {world.Map[hunted.Id].Pos}"
                        + $", место {(hunted.HutSite.IsInvalid() ? "—" : hunted.HutSite.Center.ToString())}"
                        + $", веток {hunted.HutBranches}"
                        + $", в руках {(hunted.Carried is null ? "—" : "ветка")}"
                        + $", уст {hunted.Fatigue * 100:0} %");
                }
            }
        }

        watch.Stop();

        Console.WriteLine();
        Console.WriteLine($"прогон: {watch.Elapsed.TotalSeconds:0} с на {ticks} тиков "
            + $"({watch.Elapsed.TotalMilliseconds / Math.Max(1, ticks):0.000} мс/тик)");

        if (firstHutHour >= 0)
            Console.WriteLine($"первый шалаш: через {firstHutHour:0.#} ч мира");

        if (stillMax.Count > 0)
        {
            var worst = stillMax.OrderByDescending(pair => pair.Value).First();
            var name = (world.Objects.GetValueOrDefault(worst.Key) as Human)?.Name;

            Console.WriteLine($"дольше всех стоял без дела: {name} — {worst.Value} мин мира");

            if (world.Objects.GetValueOrDefault(worst.Key) is Human idler)
            {
                var field = typeof(Human).BaseType!.GetField("PlanTarget",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                var cooldown = typeof(Human).BaseType!.GetField("PathCooldown",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                var fallback = typeof(Human).BaseType!.GetField("FallbackStep",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                var here = world.Map[idler.Id].Pos;

                Console.WriteLine($"    {idler.CurrentTaskTitle}, поз {here}, "
                    + $"цель {field?.GetValue(idler)}, маршрут {(idler.Path is null ? "нет" : idler.Path.End.ToString())}, "
                    + $"мокро {world.Terrain.IsWet(here)}, проходимость {world.Terrain.SpeedFactorAt(here):0.00}, "
                    + $"cooldown {cooldown?.GetValue(idler)}, шаг {fallback?.GetValue(idler)}, "
                    + $"веток {idler.HutBranches}, в руках {(idler.Carried is null ? "—" : "ветка")}, "
                    + $"жилище {(idler.Homeless ? "нет" : "есть")}");
            }
        }

        var stuck = 0;

        foreach (var human in world.Objects.Values.OfType<Human>().OrderBy(h => h.Name))
        {
            var state = human.Homeless
                ? $"без шалаша: веток {human.HutBranches} из {Hut.BRANCHES_REQUIRED}, "
                  + (human.Carried is null ? "руки пусты" : "несёт ветку")
                : "шалаш есть";

            if (!human.Homeless)
                ++stuck;

            // Перк видно рядом с делом: ленивый берётся только за лежащие ветки
            var perk = human.IsLazy ? $" ({human.PerkText})" : "";

            Console.WriteLine($"  {human.Name,-18} {human.CurrentTaskTitle,-26} {state}{perk}");
        }

        var built = world.Huts.Count;
        var hutsWithOwner = world.Huts.Count(h => h.Owner is not null);
        var lazyHumans = world.Objects.Values.OfType<Human>().Count(h => h.IsLazy);
        var lazyWithHut = world.Objects.Values.OfType<Human>().Count(h => h.IsLazy && !h.Homeless);

        if (!string.IsNullOrEmpty(shot))
        {
            var final = new Sim.Model.Entities.EntitySnapshot();

            worldHost.UpdateSnapshot(final);

            MapShot.Save(final, shot, size,
                $"{size}×{size}: шалашей {built} из {total}, веток на земле {world.BranchesOnGround}, "
                + $"упало {world.BranchesDropped}; суток {days:0.#}, шаг {dt:0.##} с");
        }

        Console.WriteLine();
        Console.WriteLine($"итог: шалашей {built} на {total} жителей (с хозяином {hutsWithOwner}), "
            + $"веток упало {world.BranchesDropped}, на земле осталось {world.BranchesOnGround}");
        Console.WriteLine($"ленивых {lazyHumans}, из них с шалашом {lazyWithHut}"
            + " (без шалаша спать негде: ночь проходит в отдыхе)");
        Console.WriteLine($"тряска: двое на одном дереве — {sharedShake} раз; "
            + $"от своего места до дерева {(shakeSamples == 0 ? "—" : $"{shakeMetres / shakeSamples:0.#} м в среднем, {shakeMetresMax:0.#} м максимум")}");

        host.StopAsync().GetAwaiter().GetResult();
        host.Dispose();

        return built > 0 && hutsWithOwner == built ? 0 : 1;
    }

    /// <summary>
    /// Один замер простоя: житель, который не сдвинулся на 5 см за минуту и при этом не
    /// спит, не отдыхает и не трясёт дерево, — копит простой. Сон, отдых и тряска не
    /// считаются: там он и должен стоять.
    /// </summary>
    private static void SampleStill(
        World world,
        Dictionary<int, Point> positions,
        Dictionary<int, int> still,
        Dictionary<int, int> stillMax)
    {
        foreach (var human in world.Objects.Values.OfType<Human>())
        {
            var pos = world.Map[human.Id].Pos;

            if (positions.TryGetValue(human.Id, out var previous))
            {
                var moved = world.Settings.MetersOf((pos - previous).Length) > 0.05;

                // работа — это тряска на месте, а не простой; сон и отдых — тоже
                if (moved || human.Activity is HumanActivity.Resting or HumanActivity.Sleeping or HumanActivity.Working)
                    still[human.Id] = 0;
                else
                    still[human.Id] = still.GetValueOrDefault(human.Id) + 1;

                stillMax[human.Id] = Math.Max(stillMax.GetValueOrDefault(human.Id), still[human.Id]);
            }

            positions[human.Id] = pos;
        }
    }
}
