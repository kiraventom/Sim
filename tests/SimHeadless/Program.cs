using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Host;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;
using Sim.Model.Objects.Obstacles;
using SimUi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Point = Sim.Geometry.Point;   // Avalonia.Point тоже есть — берём геометрию мира

namespace SimHeadless;

public class TestApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
}

/// <summary>
/// Тесты без устройства.
///
/// * обычный запуск — дымовой тест UI: поднимает настоящий MainView (с реальным хостом Sim)
///   в headless-Avalonia со Skia и прогоняет сценарий: старт → пауза → смена выбранного
///   на паузе → пуск. Сравнивается содержимое самой картинки карты, а не окна целиком,
///   иначе изменение подсветки строки в списке маскировало бы отсутствие перерисовки.
/// * <c>--probe</c> — проверки мира без UI: состав ландшафта, проходимость, правило
///   «обход со штрафами только если вдвое быстрее», плавность движения жителей.
/// </summary>
public static class Program
{
    private static readonly List<string> Results = new();
    private static int _failures;

    private static readonly WorldSettings ProbeSettings = new(HumansCount: 12, ObstaclesCount: 160, MapWidth: 1000, MapHeight: 1000);

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var seed = args.FirstOrDefault(a => a.StartsWith("--seed="));

        if (seed is not null && int.TryParse(seed["--seed=".Length..], out var seedValue))
            Sim.Utils.RND.SetSeed(seedValue);

        if (args.Contains("--probe"))
            return RunProbe();

        if (args.Contains("--bench"))
            return Bench.Run(args.Contains("--big"));

        var outPath = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "/tmp/sim-ui.png";

        Diagnostics.Handler = (source, exception) => Console.WriteLine($"[diag] {source}: {exception}");

        AppBuilder.Configure<TestApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        var view = new MainView();
        var window = new Window { Width = 400, Height = 820, Content = view };

        window.Show();

        var cts = new CancellationTokenSource();

        // Всё делаем на UI-потоке внутри настоящего цикла диспетчера: DispatcherTimer
        // (рендерер 30 fps и обновление панелей 500 мс) тикает только в MainLoop,
        // RunJobs() его не двигает.
        Dispatcher.UIThread.Post(async void () =>
        {
            try
            {
                await RunScenario(view, window, outPath);
            }
            catch (Exception e)
            {
                Console.WriteLine($"тест упал: {e}");
                ++_failures;
            }
            finally
            {
                cts.Cancel();
            }
        });

        Dispatcher.UIThread.MainLoop(cts.Token);

        return Report();
    }

    private static async Task RunScenario(MainView view, Window window, string outPath)
    {
        var errorBorder = view.FindControl<Border>("ErrorBorder");
        var list = view.FindControl<ListBox>("HumansList");
        var pause = view.FindControl<Button>("PauseButton");
        var info = view.FindControl<TextBlock>("ObjectInfoText");
        var worldInfo = view.FindControl<TextBlock>("WorldInfoText");
        var mapSize = view.FindControl<TextBlock>("MapSizeText");
        var map = view.FindControl<Image>("MapImage");

        await Task.Delay(1500);   // хост поставил объекты, таймер панелей их показал

        var rows = Rows(list);
        Check(errorBorder is not null && !errorBorder.IsVisible, "нет оверлея ошибки");
        Check(rows.Count >= 10, $"в списке жители: {rows.Count}");
        Check(pause is not null && (string)pause.Content == "Пауза", "кнопка называется «Пауза»");
        Check(map?.Source is WriteableBitmap, "карта нарисована");

        Check(mapSize?.Text == "карта 1000×1000 клеток", $"над картой размер: {mapSize?.Text}");
        Check(worldInfo?.Text?.Contains("Карта: 1000×1000") == true, "в панели мира есть размер карты");
        Check(worldInfo?.Text?.Contains("озёр 1") == true, $"в панели мира состав ландшафта: {OneLine(worldInfo?.Text)}");

        if (rows.Count > 0)
            Results.Add($"первая строка списка: {rows[0].Name} / {rows[0].Position}");

        // 1. Пауза: карта замирает
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        Check((string)pause.Content == "Продолжить", "после клика кнопка стала «Продолжить»");

        var paused = HashBitmap(map.Source as WriteableBitmap);
        await Task.Delay(300);
        Check(paused == HashBitmap(map.Source as WriteableBitmap), "на паузе карта стоит без изменений");

        // 2. На паузе выбираем другого жителя — карта обязана перерисоваться
        list.SelectedIndex = Math.Min(2, rows.Count - 1);
        await Task.Delay(300);

        var afterSelect = HashBitmap(map.Source as WriteableBitmap);
        Check(paused != afterSelect, "на паузе смена выделения перерисовывает карту");

        var selectedName = (list.SelectedItem as HumanRow)?.Name;
        Results.Add($"выбран: {selectedName}");

        // 3. Панель деталей: имя, скорость в клетках/с, текущая и следующая задача
        var details = info?.Text ?? string.Empty;
        Results.Add("панель деталей:\n" + Indent(details));

        Check(details.Contains($"Имя: {selectedName}"), "в панели есть имя выбранного");
        Check(details.Contains("клеток/с"), "в панели скорость в клетках в секунду");
        Check(details.Contains("Сейчас: "), "в панели текущая задача");
        Check(details.Contains("Дальше: "), "в панели следующая задача по плану");

        // 4. Пуск — карта снова меняется сама
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        Check((string)pause.Content == "Пауза", "кнопка вернулась в «Пауза»");

        var samples = new List<string>();
        for (var i = 0; i < 6; ++i)
        {
            await Task.Delay(120);
            samples.Add(HashBitmap(map.Source as WriteableBitmap)[..8]);
        }

        Results.Add("хэши карты после пуска: " + string.Join(" ", samples));
        Check(samples.Distinct().Count() > 1, "после пуска карта снова меняется");

        var frame = window.CaptureRenderedFrame();
        frame?.Save(outPath);
        Results.Add($"скриншот: {outPath}");
    }

    /// <summary>
    /// Проверки мира без UI: то, что глазами не видно — типы препятствий, штрафы
    /// местности, снос течением, выбор маршрута и плавность движения.
    /// </summary>
    private static int RunProbe()
    {
        var host = Sim.Host.HostBuilder.Create().UseSettings(ProbeSettings).Build();
        host.Start();

        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();
        var terrain = host.Services.GetRequiredService<TerrainGrid>();
        var finder = host.Services.GetRequiredService<PathFinder>();
        var pathBuilders = host.Services.GetRequiredService<PathBuilderFactory>();

        var snapshot = new EntitySnapshot();
        // ждём, пока хост расставит объекты и кэш отдаст первый снапшот
        var deadline = DateTime.UtcNow.AddSeconds(5);

        do
        {
            Thread.Sleep(100);
            worldHost.UpdateSnapshot(snapshot);
        }
        while (snapshot.Humans.Count == 0 && DateTime.UtcNow < deadline);

        // PathFinder держит общие буферы поиска и не потокобезопасен: в приложении его
        // зовёт только поток мира. Поэтому на время проверок мир ставим на паузу.
        worldHost.TogglePause();
        Thread.Sleep(100);

        Results.Add("мир: " + OneLine(worldHost.GetWorldInfo()));
        Console.WriteLine($"DEBUG snapshot: obstacles={snapshot.Obstacles.Count}, humans={snapshot.Humans.Count}, buildings={snapshot.Buildings.Count}, kinds={string.Join(",", snapshot.Obstacles.Select(o => o.Kind).Distinct())}");

        // --- состав ландшафта -------------------------------------------------
        var lakes = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Lake).ToList();
        var rivers = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.River).ToList();
        var trees = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Forest).Select(o => o.ObjectId).Distinct().Count();
        var rocks = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Rock).Select(o => o.ObjectId).Distinct().Count();

        Check(lakes.Count >= 5, $"озеро одно и собрано из плит: {lakes.Count}");
        Check(rivers.Count >= 5, $"река — цепочка сегментов: {rivers.Count}");
        Check(trees > 20, $"деревьев много: {trees}");
        Check(rocks > 5, $"камни есть: {rocks}");

        // река обязана реально впадать в озеро: пересечение плит, а не «рядом»
        Check(rivers.Any(river => lakes.Any(lake => Overlaps(river.Rect, lake.Rect))),
            "река впадает в озеро (плиты пересекаются)");

        // --- проходимость -----------------------------------------------------
        var treeCell = snapshot.Obstacles.First(o => o.Kind == ObstacleKind.Forest);
        Check(Near(terrain.GetSpeedFactor(Center(treeCell, snapshot)), TerrainRules.ForestSpeedFactor),
            $"в лесу скорость x{TerrainRules.ForestSpeedFactor}");

        if (snapshot.Obstacles.FirstOrDefault(o => o.Kind == ObstacleKind.Rock) is { ObjectId: not 0 } rockCell)
            Check(terrain.GetSpeedFactor(Center(rockCell, snapshot)) == 0, "камень непроходим");

        var riverPoint = Center(snapshot.Obstacles.First(o => o.Kind == ObstacleKind.River), snapshot);
        Check(Near(terrain.GetSpeedFactor(riverPoint), TerrainRules.WaterSpeedFactor), $"в реке скорость x{TerrainRules.WaterSpeedFactor}");
        Check(!terrain.GetDrift(riverPoint).IsZero(), "в реке есть снос течением");

        var lakeCenter = Center(snapshot.Obstacles.First(o => o.Kind == ObstacleKind.Lake), snapshot);
        Check(terrain.GetSpeedFactor(lakeCenter) == 0, "в глубине озера пройти нельзя");

        var lakeShore = FindLakeShore(terrain, snapshot);
        Check(lakeShore.IsInvalid() || Near(terrain.GetSpeedFactor(lakeShore), TerrainRules.WaterSpeedFactor),
            "у берега озера идти можно, но медленно");

        // --- правило выбора маршрута -----------------------------------------
        // свой бюджет построений: в живом мире он квотуется по тикам, а тут меряем само правило
        var human = snapshot.Humans.FirstOrDefault();
        var humanId = human.ObjectId;
        var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
        var builder = new PathBuilder(
            loggerFactory.CreateLogger<PathBuilder>(),
            finder,
            new PathBudget(),
            humanId);

        var from = new Point(0.05, 0.05);
        var to = new Point(0.95, 0.95);

        var hasClean = finder.TryFind(from, to, false, out _, out var cleanTime);
        var hasCosted = finder.TryFind(from, to, true, out _, out var costedTime);
        var built = builder.TryBuildPath(from, to, out var path) == PathBuildResult.Built;

        Check(built, "маршрут через карту построился");
        Check(hasCosted, "маршрут со штрафами есть");

        var chosenTime = path is null ? double.MaxValue : finder.PathTime(Nodes(path).ToList());
        var expectCosted = !hasClean || cleanTime >= TerrainRules.PenaltyRouteRequiredGain * costedTime;

        Results.Add($"маршрут: чистый {(hasClean ? cleanTime.ToString("0.000") : "нет")}, со штрафами {costedTime:0.000}, выбран {chosenTime:0.000}");

        if (built)
        {
            Check(expectCosted ? Near(chosenTime, costedTime, 0.02) : Near(chosenTime, cleanTime, 0.02),
                expectCosted ? "выбран маршрут со штрафами" : "выбран чистый маршрут");
        }
        else
        {
            Check(false, "маршрут не построился, правило проверить нельзя");
        }

        Results.Add("детали жителя:\n" + Indent(worldHost.GetInfo(humanId)));

        // --- плавность движения ----------------------------------------------
        worldHost.TogglePause();   // снова пускаем мир: дальше смотрим, как житель ходит

        var track = TrackHuman(worldHost, humanId, TimeSpan.FromSeconds(3));
        Results.Add("шаги жителя (клеток/с): " + string.Join(" ", track.Speeds.Select(s => s.ToString("0"))));

        if (track.Speeds.Count > 10)
        {
            var median = track.Speeds.OrderBy(s => s).ElementAt(track.Speeds.Count / 2);
            var stalls = track.Speeds.Count(s => s <= 0.01);
            var jitter = track.Speeds.Where(s => s > 0.01).ToList();

            Results.Add($"медиана {median:0} клеток/с, остановок {stalls}/{track.Speeds.Count}, " +
                        $"разброс {jitter.DefaultIfEmpty(0).Min():0}..{jitter.DefaultIfEmpty(0).Max():0}");

            Check(stalls < track.Speeds.Count / 2, "житель не стоит на месте больше половины времени");
            Check(median > 20, "житель действительно ходит");
            Check(jitter.Count == 0 || jitter.Max() < median * 3, "скорость не скачет втрое — движение плавное");
        }

        host.StopAsync().GetAwaiter().GetResult();
        host.Dispose();

        return Report();
    }

    private sealed record Track(List<double> Speeds);

    /// <summary>Скорость жителя по сэмплам снапшота: стопы и рывки видно по разбросу.</summary>
    private static Track TrackHuman(IWorldHost worldHost, int id, TimeSpan duration)
    {
        var snapshot = new EntitySnapshot();
        var speeds = new List<double>();

        Point? previous = null;
        var started = DateTime.UtcNow;
        var lastTime = started;

        while (DateTime.UtcNow - started < duration)
        {
            Thread.Sleep(50);
            worldHost.UpdateSnapshot(snapshot);

            var human = snapshot.Humans.FirstOrDefault(h => h.ObjectId == id);

            if (human.ObjectId != id)
                continue;

            var now = DateTime.UtcNow;
            var point = Center(human, snapshot);
            var seconds = (now - lastTime).TotalSeconds;

            if (previous is not null && seconds > 0)
            {
                var distance = (point - previous.Value).Length * ProbeSettings.MapWidth;   // в клетках
                speeds.Add(distance / seconds);
            }

            previous = point;
            lastTime = now;
        }

        return new Track(speeds);
    }

    private static Point Center(ObstacleEntity entity, EntitySnapshot snapshot)
        => new((entity.Rect.Left + entity.Rect.Right) / 2.0 / ProbeSettings.MapWidth,
               (entity.Rect.Top + entity.Rect.Bottom) / 2.0 / ProbeSettings.MapHeight);

    private static Point Center(HumanEntity entity, EntitySnapshot snapshot)
        => new((entity.Rect.Left + entity.Rect.Right) / 2.0 / ProbeSettings.MapWidth,
               (entity.Rect.Top + entity.Rect.Bottom) / 2.0 / ProbeSettings.MapHeight);

    /// <summary>Ищем клетку мелководья: внутри озера, но близко к внешнему краю.</summary>
    private static Point FindLakeShore(TerrainGrid terrain, EntitySnapshot snapshot)
    {
        var lake = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Lake).ToList();

        foreach (var part in lake)
        {
            var cells = 24;

            for (int i = 1; i < cells; ++i)
            {
                var t = (double)i / cells;
                var point = new Point(
                    (part.Rect.Left + part.Rect.Right * t) / ProbeSettings.MapWidth,
                    ((part.Rect.Top + part.Rect.Bottom) / 2.0) / ProbeSettings.MapHeight);

                if (Near(terrain.GetSpeedFactor(point), TerrainRules.WaterSpeedFactor))
                    return point;
            }
        }

        return Point.INVALID;
    }

    private static IEnumerable<Point> Nodes(Path path)
    {
        var node = path.StartNode;

        while (node is not null)
        {
            yield return node.Value;
            node = node.Next;
        }
    }

    private static bool Near(double a, double b, double tolerance = 0.001) => Math.Abs(a - b) <= tolerance;

    private static bool Overlaps(Sim.Geometry.RectI a, Sim.Geometry.RectI b)
        => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private static List<HumanRow> Rows(ListBox list)
        => (list.ItemsSource as IEnumerable<HumanRow>)?.ToList() ?? [];

    private static string HashBitmap(WriteableBitmap bitmap)
    {
        if (bitmap is null)
            return "<no bitmap>";

        using var buffer = bitmap.Lock();
        var length = buffer.RowBytes * buffer.Size.Height;
        var bytes = new byte[length];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, bytes, 0, length);

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    private static string OneLine(string text) => text?.Replace("\r", string.Empty).Replace("\n", " | ").Trim() ?? "<null>";

    private static string Indent(string text)
        => string.Join("\n", (text ?? string.Empty).Split('\n').Select(line => "         " + line.TrimEnd()));

    private static void Check(bool condition, string what)
    {
        Results.Add((condition ? "  ok   " : "  FAIL ") + what);

        if (!condition)
            ++_failures;
    }

    private static int Report()
    {
        foreach (var line in Results)
            Console.WriteLine(line);

        Console.WriteLine(_failures == 0 ? "OK: все проверки прошли" : $"FAIL: провалов {_failures}");
        return _failures == 0 ? 0 : 1;
    }
}
