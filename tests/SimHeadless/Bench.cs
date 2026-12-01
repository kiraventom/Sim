using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Host;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;
using Sim.Model.Objects.Obstacles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Point = Sim.Geometry.Point;

namespace SimHeadless;

/// <summary>
/// Замеры ценника: сколько стоит тик мира, снапшот и поиск маршрута на карте 1000×1000.
/// Нужен, чтобы искать «микрофризы» числами, а не по ощущениям: интересны не средние,
/// а хвост (p95/p99/max) — именно он ощущается как рывок.
/// </summary>
internal static class Bench
{
    public static int Run(bool big)
    {
        var settings = big
            ? new WorldSettings(HumansCount: 30, ObstaclesCount: 160, MapWidth: 1000, MapHeight: 1000)
            : new WorldSettings(HumansCount: 12, ObstaclesCount: 160, MapWidth: 1000, MapHeight: 1000);

        var host = Sim.Host.HostBuilder.Create().UseSettings(settings).Build();
        host.Start();

        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();
        var world = host.Services.GetRequiredService<World>();
        var map = host.Services.GetRequiredService<Map>();
        var entityBuilder = host.Services.GetRequiredService<EntityBuilder>();
        var finder = host.Services.GetRequiredService<PathFinder>();
        var terrain = host.Services.GetRequiredService<TerrainGrid>();
        var profiler = host.Services.GetRequiredService<PathProfiler>();

        var snapshot = new EntitySnapshot();
        var deadline = DateTime.UtcNow.AddSeconds(5);

        do
        {
            Thread.Sleep(50);
            worldHost.UpdateSnapshot(snapshot);
        }
        while (snapshot.Humans.Count == 0 && DateTime.UtcNow < deadline);

        worldHost.TogglePause();   // дальше тикаем руками, чтобы замеры не смешивались с фоном

        // поток поиска должен опустеть: PathFinder держит общие буферы, и поиск в нём
        // одновременно с нашим портит кучу A* (было OutOfMemory в замерах)
        var planner = host.Services.GetRequiredService<PathPlanner>();
        planner.WaitIdle(TimeSpan.FromSeconds(10));
        Thread.Sleep(150);

        Console.WriteLine($"мир: {settings.HumansCount} жителей, {settings.ObstaclesCount} препятствий, "
                          + $"сетка местности {terrain.Size}×{terrain.Size}, объектов в снапшоте: "
                          + $"препятствий {snapshot.Obstacles.Count}, путей {snapshot.PathParts.Count}");

        // --- тик мира целиком (включая пересборку снапшота в AfterTick) --------
        var tickTimes = new List<double>();
        var tickGc = new List<int>();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var tickWatch = new Stopwatch();

        for (int i = 0; i < 50; ++i)
            world.Tick();

        for (int i = 0; i < 3000; ++i)
        {
            var gcBefore = GC.CollectionCount(2);
            tickWatch.Restart();
            world.Tick();
            tickWatch.Stop();
            tickTimes.Add(tickWatch.Elapsed.TotalMilliseconds);
            tickGc.Add(GC.CollectionCount(2) - gcBefore);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Print("тик мира (Tick + снапшот)", tickTimes, allocated / 3000.0);

        // Сколько тиков не влезло в период 60 Гц и сколько времени это съело: шаг жителя
        // фиксирован за тик, поэтому именно эти тики и ощущаются как «все разом замедлились».
        var period = 1000.0 / Sim.Model.World.TICKS_PER_SECOND;
        var lateTicks = tickTimes.Count(time => time > period);
        var lostMilliseconds = tickTimes.Where(time => time > period).Sum(time => time - period);

        Console.WriteLine($"  дольше периода ({period:0.0} мс): {lateTicks} из {tickTimes.Count} тиков"
                          + $" ({100.0 * lateTicks / tickTimes.Count:0.00}%), потеряно {lostMilliseconds / tickTimes.Count:0.00} мс на тик в среднем"
                          + $", фактическая частота {1000.0 / tickTimes.Average():0} тиков/с");

        var worst = tickTimes
            .Select((time, index) => (time, index))
            .OrderByDescending(pair => pair.time)
            .Take(6)
            .ToList();

        Console.WriteLine("  самые дорогие тики: " + string.Join(", ", worst.Select(w => $"#{w.index} {w.time:0.0} мс (gen2 +{tickGc[w.index]})")));

        // --- только снапшот --------------------------------------------------
        var snapshotTimes = Measure(() => entityBuilder.UpdateSnapshot(snapshot), 500);
        Print("  из них снапшот", snapshotTimes, AllocPerOp(() => entityBuilder.UpdateSnapshot(snapshot), 200));

        // --- маршруты --------------------------------------------------------
        // Тики выше наплодили заявок потоку поиска, а PathFinder держит общие буферы:
        // поиск в потоке одновременно с нашим портит кучу A* (вплоть до OutOfMemory)
        planner.WaitIdle(TimeSpan.FromSeconds(30));
        var human = snapshot.Humans.First();
        var random = new Random(12345);

        var shortPaths = new List<double>();
        var longPaths = new List<double>();

        for (int i = 0; i < 120; ++i)
        {
            var from = new Point(random.NextDouble(), random.NextDouble());
            var to = new Point(random.NextDouble(), random.NextDouble());
            var list = (to - from).Length < 0.35 ? shortPaths : longPaths;

            // без ограничения по времени — иначе замеряли бы только то, сколько успели
            profiler.BeginUnlimitedTick();

            var sw = Stopwatch.StartNew();
            profiler.Plan(from, to, 0.0025);
            sw.Stop();

            list.Add(sw.Elapsed.TotalMilliseconds);
        }

        Print("маршрут «рядом»", shortPaths, null);
        Print("маршрут «через карту»", longPaths, null);

        // --- сколько строк лога позволить себе в тике ------------------------
        // Информационный лог в тике раньше писал сотни строк в секунду (прижатие к краю
        // карты логировалось через Map.TryMove). Здесь видно, во что обходится строка.
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("bench");
        var logTimes = Measure(() => logger.LogInformation("Проверка строки лога: {Value}", 1), 200);
        Print("одна строка Information", logTimes, null);
        Console.WriteLine($"  триста таких строк в секунду — это {logTimes.Average() * 300:0} мс процессорного времени в секунду");

        // --- цели «погулять» -------------------------------------------------
        var wander = Measure(() => map.RandomFreeRectForPath(new Size(0.005, 0.005)), 300);
        Print("поиск цели прогулки", wander, AllocPerOp(() => map.RandomFreeRectForPath(new Size(0.005, 0.005)), 200));

        // --- поиск по профилям по отдельности --------------------------------
        var clean = new List<double>();
        var costed = new List<double>();

        for (int i = 0; i < 100; ++i)
        {
            var from = new Point(random.NextDouble(), random.NextDouble());
            var to = new Point(random.NextDouble(), random.NextDouble());

            var sw = Stopwatch.StartNew();
            finder.TryFind(from, to, terrain, PathOptions.Green, 0.0025, out _, out _);
            sw.Stop();
            clean.Add(sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            finder.TryFind(from, to, terrain, PathOptions.Penalized, 0.0025, out _, out _);
            sw.Stop();
            costed.Add(sw.Elapsed.TotalMilliseconds);
        }

        Print("A* чистый профиль", clean, null);
        Print("A* со штрафами", costed, null);

        // --- откуда мусор в снапшоте -----------------------------------------
        var ids = map.Rects.Keys.ToList();
        Console.WriteLine($"аллокации: перечисление map.Rects {AllocPerOp(() => { foreach (var kv in map.Rects) { _ = kv.Key; } }, 100):0} Б, "
                          + $"ToEntityRect {AllocPerOp(() => { foreach (var id in ids) { _ = map[id].ToEntityRect(settings); } }, 100):0} Б, "
                          + $"Parts {AllocPerOp(() => { foreach (var id in ids) { _ = map.Parts(id); } }, 100):0} Б, "
                          + $"Clear {AllocPerOp(() => snapshot.Clear(), 100):0} Б");

        // --- рендер-подготовка: сколько времени уходит на копирование снапшота в кадр
        var copyTimes = Measure(() => worldHost.UpdateSnapshot(snapshot), 300);
        Print("копия снапшота для кадра", copyTimes, null);

        // --- сборки мусора за время замеров ----------------------------------
        Console.WriteLine($"GC: {GC.CollectionCount(0)} gen0, {GC.CollectionCount(1)} gen1, {GC.CollectionCount(2)} gen2, "
                          + $"куча {GC.GetTotalMemory(false) / 1024 / 1024} МБ");

        host.StopAsync().GetAwaiter().GetResult();
        host.Dispose();

        return 0;
    }

    /// <summary>
    /// Живой прогон: мир тикает своим обычным циклом (PeriodicTimer 60 Гц), и мы считаем,
    /// сколько тиков он реально отдал за секунду.
    ///
    /// Это главный показатель «плывёт скорость или нет»: шаг жителя фиксирован за тик,
    /// поэтому фактическая частота тиков = фактическая скорость жителей.
    /// </summary>
    public static int RunLive(bool big)
    {
        var settings = big
            ? new WorldSettings(HumansCount: 30, ObstaclesCount: 160, MapWidth: 1000, MapHeight: 1000)
            : new WorldSettings(HumansCount: 20, ObstaclesCount: 160, MapWidth: 1000, MapHeight: 1000);

        var host = Sim.Host.HostBuilder.Create().UseSettings(settings).Build();
        var world = host.Services.GetRequiredService<World>();
        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();

        var ticks = 0;
        world.AfterTick += () => Interlocked.Increment(ref ticks);

        host.Start();

        // даём миру развернуться (расстановка, прогрев) и только потом начинаем считать
        Thread.Sleep(1500);
        Interlocked.Exchange(ref ticks, 0);

        const int seconds = 10;
        var rates = new List<double>();
        var previous = 0;

        for (int second = 0; second < seconds; ++second)
        {
            Thread.Sleep(1000);

            var now = Volatile.Read(ref ticks);
            rates.Add(now - previous);
            previous = now;
        }

        var sorted = rates.OrderBy(rate => rate).ToArray();

        Console.WriteLine($"мир: {settings.HumansCount} жителей, {settings.ObstaclesCount} препятствий, {settings.MapWidth}×{settings.MapHeight}");
        Console.WriteLine($"такт: {string.Join(" ", rates.Select(rate => rate.ToString()))}");
        Console.WriteLine($"тиков/с: медиана {sorted[sorted.Length / 2]:0}, минимум {sorted[0]}, максимум {sorted[^1]},"
                          + $" среднее {rates.Average():0.0} (номинал {World.TICKS_PER_SECOND})");
        Console.WriteLine(worldHost.GetWorldInfo().Replace(Environment.NewLine, " | "));

        host.StopAsync().GetAwaiter().GetResult();
        host.Dispose();

        return 0;
    }

    private static List<double> Measure(Action action, int iterations)
    {
        var times = new List<double>(iterations);
        var sw = new Stopwatch();

        for (int i = 0; i < 50; ++i)
            action();

        for (int i = 0; i < iterations; ++i)
        {
            sw.Restart();
            action();
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        return times;
    }

    private static double AllocPerOp(Action action, int iterations)
    {
        for (int i = 0; i < 20; ++i)
            action();

        var before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < iterations; ++i)
            action();

        return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)iterations;
    }

    private static void Print(string label, List<double> times, double? bytesPerOp)
    {
        if (times.Count == 0)
            return;

        var sorted = times.OrderBy(t => t).ToArray();
        var mean = sorted.Average();
        var p50 = sorted[sorted.Length / 2];
        var p95 = sorted[(int)(sorted.Length * 0.95)];
        var p99 = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.99))];
        var max = sorted[^1];

        var alloc = bytesPerOp is null ? string.Empty : $", {bytesPerOp.Value:0} Б/оп";

        Console.WriteLine($"{label,-28} среднее {mean,7:0.000}  p50 {p50,7:0.000}  p95 {p95,7:0.000}  "
                          + $"p99 {p99,7:0.000}  max {max,7:0.000} мс{alloc}");
    }
}
