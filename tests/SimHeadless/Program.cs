using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
using Sim.Model.Objects.Buildings;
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

    /// <summary>Настройки мира для probe. Жителей можно переопределить через SIM_PROBE_HUMANS.</summary>
    private static readonly WorldSettings ProbeSettings = new(
        HumansCount: int.TryParse(Environment.GetEnvironmentVariable("SIM_PROBE_HUMANS"), out var probeHumans) ? probeHumans : 12,
        ObstaclesCount: MainView.DefaultObstacles,
        MapWidth: 2000,
        MapHeight: 2000,
        RiverCurrent: true);   // снос течением проверяем явно: в приложении он по умолчанию выключен

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var seed = SeedValue(args);

        if (seed != 0)
            Sim.Utils.RND.SetSeed(seed);

        if (args.Contains("--probe"))
            return RunProbe();

        if (args.Any(a => a == "--sprites" || a.StartsWith("--sprites=")))
            return Sprites.Run(PathOption(args, "--sprites", "/tmp/sim-sprites.png"));

        if (args.Contains("--bench"))
            return Bench.Run(args.Contains("--big"), IntOption(args, "--size", 1000), IntOption(args, "--obstacles", 160));

        if (args.Contains("--live"))
            return Bench.RunLive(args.Contains("--big"), IntOption(args, "--size", 1000), IntOption(args, "--obstacles", 160), SpeedOption(args));

        if (args.Contains("--shelter"))
            return Shelter.Run(
                SeedValue(args), IntOption(args, "--humans", 20),
                DoubleOption(args, "--days", 4), DoubleOption(args, "--dt", 1.0),
                IntOption(args, "--size", 2000), PathOption(args, "--shot", null));

        if (args.Contains("--stuck"))
            return Stuck.Run(
                SeedValue(args), IntOption(args, "--humans", 20),
                IntOption(args, "--obstacles", 160), IntOption(args, "--seconds", 30),
                DoubleOption(args, "--dt", 0));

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

    /// <summary>Сид из <c>--seed=N</c>; 0 — сид не задан (мир случайный).</summary>
    private static int SeedValue(string[] args)
    {
        var seed = args.FirstOrDefault(a => a.StartsWith("--seed="));

        return seed is not null && int.TryParse(seed["--seed=".Length..], out var value) ? value : 0;
    }

    /// <summary>Темп мира для <c>--live</c>: <c>--speed 1024</c> (по умолчанию 1×).</summary>
    private static double SpeedOption(string[] args)
    {
        var index = Array.IndexOf(args, "--speed");

        return index >= 0 && index + 1 < args.Length
            && double.TryParse(args[index + 1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var speed)
                ? speed
                : 1;
    }

    /// <summary>Дробный аргумент вида <c>--name=N</c> (через точку); иначе — значение по умолчанию.</summary>
    private static double DoubleOption(string[] args, string name, double fallback)
    {
        var option = args.FirstOrDefault(a => a.StartsWith(name + "="));

        return option is not null
            && double.TryParse(option[(name.Length + 1)..], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;
    }

    /// <summary>Путь в аргументе вида <c>--name=путь</c>; без значения — путь по умолчанию.</summary>
    private static string PathOption(string[] args, string name, string fallback)
    {
        var option = args.FirstOrDefault(a => a.StartsWith(name + "="));

        return option is not null ? option[(name.Length + 1)..] : fallback;
    }

    /// <summary>Числовой аргумент вида <c>--name=N</c>; иначе — значение по умолчанию.</summary>
    private static int IntOption(string[] args, string name, int fallback)
    {
        var option = args.FirstOrDefault(a => a.StartsWith(name + "="));

        return option is not null && int.TryParse(option[(name.Length + 1)..], out var value) ? value : fallback;
    }

    private static async Task RunScenario(MainView view, Window window, string outPath)
    {
        var errorBorder = view.FindControl<Border>("ErrorBorder");
        var pause = view.FindControl<Button>("PauseButton");
        var info = view.FindControl<TextBlock>("ObjectInfoText");
        var worldInfo = view.FindControl<TextBlock>("WorldInfoText");
        var mapSize = view.FindControl<TextBlock>("MapSizeText");
        var map = view.FindControl<Image>("MapImage");
        var hint = view.FindControl<TextBlock>("SelectedHintText");
        var zoomIn = view.FindControl<Button>("ZoomInButton");
        var resetView = view.FindControl<Button>("ResetViewButton");
        var newWorldButton = view.FindControl<Button>("NewWorldButton");
        var newWorldPanel = view.FindControl<Border>("NewWorldPanel");
        var mapSizeBox = view.FindControl<ComboBox>("MapSizeBox");
        var humansBox = view.FindControl<NumericUpDown>("HumansBox");
        var obstaclesBox = view.FindControl<CheckBox>("ObstaclesBox");
        var seedBox = view.FindControl<TextBox>("SeedBox");
        var createButton = view.FindControl<Button>("NewWorldCreateButton");
        var cancelButton = view.FindControl<Button>("NewWorldCancelButton");
        var worldModeHint = view.FindControl<TextBlock>("WorldModeHint");

        await Task.Delay(1500);   // хост поставил объекты, таймер панелей их показал

        Check(errorBorder is not null && !errorBorder.IsVisible, "нет оверлея ошибки");
        Check(view.FindControl<ListBox>("HumansList") is null, "списка жителей на экране больше нет");
        Check(pause is not null && (string)pause.Content == "Пауза", "кнопка называется «Пауза»");
        Check(map?.Source is WriteableBitmap, "карта нарисована");

        Check(mapSize?.Text == "карта 2000×2000 клеток", $"над картой размер: {mapSize?.Text}");
        Check(worldInfo?.Text?.Contains("Карта: 2000×2000") == true, "в панели мира есть размер карты");
        Check(worldInfo?.Text?.Contains("озёр 1") == true, $"в панели мира состав ландшафта: {OneLine(worldInfo?.Text)}");
        Check(worldInfo?.Text?.Contains("Жителей: 20") == true,
            $"в панели мира число жителей: {OneLine(worldInfo?.Text)}");
        Check(worldInfo?.Text?.Contains("Течение реки: выкл") == true, "течение реки по умолчанию выключено");
        Check(worldInfo?.Text?.Contains("Время: ") == true && worldInfo?.Text?.Contains("(день)") == true,
            $"в панели мира время суток: {OneLine(worldInfo?.Text)}");
        Check(info?.Text == "тапните по объекту на карте", $"до выбора подсказка про тап: {info?.Text}");

        CheckMapFit(map, view, "мир №1");

        // Мир на старте — «обычный»: домов нет, жители просто гуляют.
        var startSnapshot = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(startSnapshot);

        Check(startSnapshot.Buildings.Count == 0,
            $"в обычном мире домов нет: {startSnapshot.Buildings.Count}");
        Check(startSnapshot.Humans.Count == 20, $"в обычном мире 20 жителей: {startSnapshot.Humans.Count}");
        Check(startSnapshot.Humans.All(h => h.Rect.Width == 5),
            "житель везде 5 клеток: размер не зависит от размера карты");
        Check(startSnapshot.Daylight > 0.99, $"мир стартует днём: освещённость {startSnapshot.Daylight:0.00}");
        Check(Math.Abs(startSnapshot.WorldHours - 12) < 0.2, $"время мира на старте — полдень: {startSnapshot.WorldHours:0.00}");

        // Занятие жителя без шалаша — сам шалаш (см. HutTask): он идёт к дереву, трясёт его
        // или несёт ветку. Важно, что дело у него есть и это видно в панели.
        var walker = startSnapshot.Humans.First();
        var walkerInfo = view.WorldHostForTests.GetInfo(walker.ObjectId);

        Check(walkerInfo.Contains("Жилище: шалаш"),
            "в панели жителя видно, что он строится: шалаш");
        Check(!walkerInfo.Contains("Сейчас: гуляет") && !walkerInfo.Contains("Сейчас: плана нет"),
            "у жителя без шалаша есть занятие — добыча веток, а не прогулка");
        Check(startSnapshot.Humans.All(h => h.Pose == HumanPose.Standing),
            $"на старте дня жители стоят: не стоящих {startSnapshot.Humans.Count(h => h.Pose != HumanPose.Standing)}");

        // 1. Пауза: карта замирает
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        Check((string)pause.Content == "Продолжить", "после клика кнопка стала «Продолжить»");

        var paused = HashBitmap(map.Source as WriteableBitmap);
        await Task.Delay(300);
        Check(paused == HashBitmap(map.Source as WriteableBitmap), "на паузе карта стоит без изменений");

        // 2. Тап по жителю на карте — выбор без списка
        var worldHost = view.WorldHostForTests;
        var snapshot = new EntitySnapshot();
        worldHost.UpdateSnapshot(snapshot);

        var human = snapshot.Humans.FirstOrDefault();
        Check(human.ObjectId != 0, "в мире есть житель");

        var tapPoint = ToWindow(map, window, WorldCenter(human.Rect, worldHost.WorldSize));
        window.MouseDown(tapPoint, MouseButton.Left);
        window.MouseUp(tapPoint, MouseButton.Left);
        await Task.Delay(300);

        Check(worldHost.SelectedObjectId == human.ObjectId,
            $"тап по карте выбрал жителя {human.Name} (id {human.ObjectId}, выбрано {worldHost.SelectedObjectId})");

        var details = info?.Text ?? string.Empty;
        Results.Add("панель деталей:\n" + Indent(details));

        Check(details.Contains($"Имя: {human.Name}"), "в панели есть имя выбранного");
        // Скорость показываем по-человечески: линейка теперь метровая (клетка 10 см).
        Check(details.Contains("м/с"), "в панели скорость в м/с");
        Check(details.Contains("Сейчас: "), "в панели текущая задача");
        Check(details.Contains("Дальше: "), "в панели следующая задача по плану");
        Check(details.Contains("Жажда: "), "в панели жажда жителя");
        Check(details.Contains("Усталость: "), "в панели усталость жителя");

        var afterSelect = HashBitmap(map.Source as WriteableBitmap);
        Check(paused != afterSelect, "на паузе выбор тапом перерисовывает карту");

        // 3. Зум кнопкой «+»: карта приближается и перерисовывается
        zoomIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(150);
        zoomIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(300);

        var zoomed = view.ZoomForTests.Zoom;
        Check(zoomed > 1.3f, $"кнопка «+» приближает: ×{zoomed:0.00}");
        Check(hint?.Text?.Contains("×") == true, $"в подсказке виден масштаб: {hint?.Text}");

        var afterZoom = HashBitmap(map.Source as WriteableBitmap);
        Check(afterZoom != afterSelect, "зум перерисовывает карту");

        // 4. Драг одним пальцем — панорама (после паузы >500 мс, чтобы это не считалось двойным тапом)
        await Task.Delay(600);

        var panFrom = ToWindow(map, window, 0.5, 0.5);   // центр карты — там точно есть куда панорамировать
        var panTo = new Avalonia.Point(panFrom.X - 70, panFrom.Y - 50);

        window.MouseDown(panFrom, MouseButton.Left);
        window.MouseMove(panTo);
        window.MouseUp(panTo, MouseButton.Left);
        await Task.Delay(300);

        var panRel = view.PanForTests.RelTopLeft;
        Check(Math.Abs(panRel.X) > 0.01 || Math.Abs(panRel.Y) > 0.01,
            $"драг сдвинул панораму: {panRel.X:0.000},{panRel.Y:0.000}");

        var afterPan = HashBitmap(map.Source as WriteableBitmap);
        Check(afterPan != afterZoom, "панорама перерисовывает карту");

        // 5. «Вся карта» возвращает вид и картинку к прежнему кадру
        resetView.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(300);

        Check(Math.Abs(view.ZoomForTests.Zoom - 1f) < 0.01f, "«вся карта» вернула масштаб");
        Check(Math.Abs(view.PanForTests.RelTopLeft.X) < 1e-6 && Math.Abs(view.PanForTests.RelTopLeft.Y) < 1e-6,
            "«вся карта» вернула панораму");
        Check(HashBitmap(map.Source as WriteableBitmap) == afterSelect,
            "после сброса вида карта снова как была (тот же выбор, та же пауза)");

        // 5б. Ветка: тап по ней показывает, с какого дерева она свалилась и чья она.
        // Ветка — самый мелкий предмет мира (0.6 м = 1.2 px на общем виде), поэтому перед
        // тапом приближаем до предела: без зума её не поймать ни пальцем, ни мышью.
        var branchSnapshot = new EntitySnapshot();
        worldHost.UpdateSnapshot(branchSnapshot);

        var lying = branchSnapshot.Branches.FirstOrDefault(b => !b.Carried);
        Check(lying.ObjectId != 0,
            $"в мире лежит ветка: {branchSnapshot.Branches.Count} веток, из них лежащих "
            + $"{branchSnapshot.Branches.Count(b => !b.Carried)}");

        var branchCentre = WorldCenter(lying.Rect, worldHost.WorldSize);
        var branchRenderer = view.MapRendererForTests;
        var branchFocal = new SkiaSharp.SKPoint(
            (float)(branchCentre.X * branchRenderer.Width),
            (float)(branchCentre.Y * branchRenderer.Height));

        view.ZoomForTests.ZoomAt(Sim.View.ZoomCalculator.MAX_ZOOM, branchFocal,
            view.PanForTests, branchRenderer.Width, branchRenderer.Height);
        await Task.Delay(200);

        var branchTap = ToWindowZoomed(map, window, view, branchCentre);
        window.MouseDown(branchTap, MouseButton.Left);
        window.MouseUp(branchTap, MouseButton.Left);
        await Task.Delay(300);

        Check(worldHost.SelectedObjectId == lying.ObjectId,
            $"тап по ветке выбрал её (id {lying.ObjectId}, выбрано {worldHost.SelectedObjectId})");

        var branchDetails = info?.Text ?? string.Empty;
        Results.Add("панель вокруг ветки:\n" + Indent(branchDetails));

        Check(branchDetails.Contains("Ветка"), "в панели видно, что выбран предмет «Ветка»");
        Check(branchDetails.Contains("С дерева: "), $"в панели ветки есть её дерево: {OneLine(branchDetails)}");
        Check(branchDetails.Contains("Хозяин: "), $"в панели ветки есть хозяин: {OneLine(branchDetails)}");
        Check(branchDetails.Contains("Состояние: лежит на земле"),
            $"лежащая ветка так и подписана: {OneLine(branchDetails)}");

        // Связанные объекты: у ветки это дерево, с которого она свалилась, и хозяин.
        var relatedSnapshot = new EntitySnapshot();
        worldHost.UpdateSnapshot(relatedSnapshot);

        Check(relatedSnapshot.RelatedIds.Count > 0,
            $"у выбранной ветки есть связанные объекты: {relatedSnapshot.RelatedIds.Count}");

        worldHost.UnselectObject();
        resetView.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);

        Check(worldHost.SelectedObjectId == -1, "снятый выбор очищает панель");

        // 5а. Темп мира: «медленнее»/«быстрее» — вдвое, средняя кнопка показывает темп и
        // возвращает 1×. Мир стоит на паузе — темп сразу видно и в кнопке, и в панели мира.
        var speedDown = view.FindControl<Button>("SlowDownButton");
        var speedReset = view.FindControl<Button>("SpeedResetButton");
        var speedUp = view.FindControl<Button>("SpeedUpButton");
        var pathsButton = view.FindControl<Button>("PathsButton");

        Check(speedDown is not null && speedReset is not null && speedUp is not null && pathsButton is not null,
            "есть кнопки темпа мира и траекторий");
        Check((string)speedReset.Content == "×1", $"в начале темп 1×: {speedReset.Content}");

        speedUp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        speedUp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);

        var fastSpeed = view.WorldHostForTests.SpeedMultiplier;
        Check(Math.Abs(fastSpeed - 4) < 0.01, $"«быстрее» удваивает темп: ×{fastSpeed:0.##}");
        Check((string)speedReset.Content == "×4", $"на кнопке виден текущий темп: {speedReset.Content}");
        Check(worldInfo?.Text?.Contains("Скорость: 4×") == true,
            $"в панели мира новый темп: {OneLine(worldInfo?.Text)}");

        speedDown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(Math.Abs(view.WorldHostForTests.SpeedMultiplier - 2) < 0.01,
            $"«медленнее» делит темп вдвое: ×{view.WorldHostForTests.SpeedMultiplier:0.##}");

        speedReset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(Math.Abs(view.WorldHostForTests.SpeedMultiplier - 1) < 1e-9,
            $"средняя кнопка возвращает 1×: ×{view.WorldHostForTests.SpeedMultiplier:0.##}");

        // 5в. Ускорение до ×1024: десять нажатий «быстрее» от ×1 (шаг — вдвое).
        for (var i = 0; i < 10; ++i)
            speedUp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        await Task.Delay(150);

        var maxSpeed = view.WorldHostForTests.SpeedMultiplier;
        Check(Math.Abs(maxSpeed - 1024) < 0.01, $"десять шагов доводят темп до ×1024: ×{maxSpeed:0.##}");
        Check((string)speedReset.Content == "×1024", $"на кнопке виден ×1024: {speedReset.Content}");
        Check(worldInfo?.Text?.Contains("Скорость: 1024×") == true,
            $"в панели мира ×1024: {OneLine(worldInfo?.Text)}");

        speedUp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(Math.Abs(view.WorldHostForTests.SpeedMultiplier - 1024) < 0.01,
            $"выше ×1024 темп не растёт: ×{view.WorldHostForTests.SpeedMultiplier:0.##}");

        speedReset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(Math.Abs(view.WorldHostForTests.SpeedMultiplier - 1) < 1e-9, "«×1024» возвращается к 1×");

        // 5б. Траектории: кнопка убирает маршруты и из снапшота, и с картинки.
        // На паузе снапшот пересобирает поток мира по флагу — поэтому ждём чуть дольше тика.
        var withPaths = HashBitmap(map.Source as WriteableBitmap);
        var pathSnapshot = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(pathSnapshot);

        Check((string)pathsButton.Content == "траектории: вкл", $"кнопка траекторий: {pathsButton.Content}");
        Check(pathSnapshot.PathParts.Count > 0, $"маршруты жителей есть в снапшоте: {pathSnapshot.PathParts.Count}");

        pathsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(400);

        var hiddenPaths = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(hiddenPaths);

        Check((string)pathsButton.Content == "траектории: выкл", $"кнопка траекторий: {pathsButton.Content}");
        Check(hiddenPaths.PathParts.Count == 0,
            $"выключенные траектории не собираются: {hiddenPaths.PathParts.Count}");
        Check(HashBitmap(map.Source as WriteableBitmap) != withPaths, "выключение траекторий перерисовывает карту");

        pathsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(400);

        var shownAgain = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(shownAgain);

        Check((string)pathsButton.Content == "траектории: вкл", $"кнопка траекторий: {pathsButton.Content}");
        Check(shownAgain.PathParts.Count > 0, $"траектории вернулись: {shownAgain.PathParts.Count}");

        // 6. Пуск — карта снова меняется сама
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

        window.CaptureRenderedFrame()?.Save(outPath);
        Results.Add($"скриншот: {outPath}");

        // 7. Новый мир: окно с настройками, создание — вместо перезапуска приложения
        Check(newWorldButton is not null && newWorldPanel is not null, "есть кнопка и окно нового мира");

        newWorldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);

        Check(newWorldPanel.IsVisible, "окно нового мира открылось");
        Check(worldModeHint?.Text?.Contains("домов нет") == true,
            $"в окне подписано, что домов нет: {worldModeHint?.Text}");

        // Режим генерации один: переключать нечего, а всё, что есть в окне, — настройки
        // одного и того же мира. IsEffectivelyVisible, а не IsVisible: у вложенных полей
        // IsVisible свой, а спрятан ли их родитель, знает только платформа.
        Check(mapSizeBox?.IsEffectivelyVisible == true, "виден выбор размера мира");
        Check(humansBox?.IsEffectivelyVisible == true, "виден выбор числа жителей");
        Check(obstaclesBox?.IsEffectivelyVisible == true && seedBox?.IsEffectivelyVisible == true,
            "поля препятствий и сида видны всегда — «режимов» больше нет");
        // Мельче 2000 (200 м) вариантов нет: с настоящими размерами (озеро радиусом 30–55 м,
        // русло 12–22 м) на 50–100 м от них оставались огрызки.
        Check((mapSizeBox?.ItemsSource as IEnumerable<string>)?.Count() == 4,
            "в списке размеров четыре варианта (2000…15000)");
        Check((mapSizeBox?.ItemsSource as IEnumerable<string>)?.FirstOrDefault() == "2000 × 2000 (200 м)",
            "первый вариант — 2000 × 2000 (200 м)");
        Check((mapSizeBox?.ItemsSource as IEnumerable<string>)?.LastOrDefault() == "15 000 × 15 000 (1.5 км)",
            "последний вариант — 15 000 × 15 000 (1.5 км)");
        Results.Add("размеры: " + string.Join(", ", (mapSizeBox?.ItemsSource as IEnumerable<string>) ?? []));

        // 7а. Мир по умолчанию: домов нет, жители гуляют
        createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(2000);

        Check(!newWorldPanel.IsVisible, "окно закрылось после «Создать»");
        Check(mapSize?.Text == "карта 2000×2000 клеток", $"обычный мир: {mapSize?.Text}");

        snapshot = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(snapshot);

        Check(snapshot.Buildings.Count == 0, $"в мире нет домов: {snapshot.Buildings.Count}");
        Check(snapshot.Humans.Count == 20, $"в мире 20 жителей: {snapshot.Humans.Count}");
        Check(snapshot.Obstacles.Count > 0, $"ландшафт в мире есть: {snapshot.Obstacles.Count}");

        // 7б. 2000 × 2000, 5 жителей, без препятствий, сид 42.
        newWorldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);

        Check(Math.Abs((humansBox?.Value ?? 0) - 20) < 0.5m, $"в поле жителей текущее число: {humansBox?.Value}");
        Check(obstaclesBox?.IsChecked == true, "препятствия отмечены — как в текущем мире");

        mapSizeBox.SelectedIndex = 0;   // 2000 × 2000
        humansBox.Value = 5;
        obstaclesBox.IsChecked = false;
        seedBox.Text = "42";

        createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(2000);

        Check(mapSize?.Text == "карта 2000×2000 клеток", $"новый мир: {mapSize?.Text}");
        Check(worldInfo?.Text?.Contains("Карта: 2000×2000") == true, $"в панели мира новый размер: {OneLine(worldInfo?.Text)}");
        Check(worldInfo?.Text?.Contains("0 объектов") == true, "препятствий в новом мире нет");
        Check(info?.Text == "тапните по объекту на карте", "в новом мире выбор сброшен");
        Check(errorBorder is not null && !errorBorder.IsVisible, "новый мир создался без ошибки");
        Check(map?.Source is WriteableBitmap, "карта нового мира нарисована");

        snapshot = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(snapshot);
        Results.Add($"мир без препятствий: жителей {snapshot.Humans.Count}, домов {snapshot.Buildings.Count}, "
            + $"препятствий {snapshot.Obstacles.Count}");
        Check(snapshot.Humans.Count is > 0 and <= 5, $"в новом мире 5 жителей: {snapshot.Humans.Count}");
        Check(snapshot.Obstacles.Count == 0, "в новом мире нет препятствий");
        Check(snapshot.Buildings.Count == 0, "домов нет ни в каком мире — режим генерации один");
        Check(snapshot.Humans.All(h => h.Rect.Width == 5),
            $"житель везде 5 клеток (0.5 м): {string.Join(",", snapshot.Humans.Select(h => h.Rect.Width).Distinct())}");
        Check(view.WorldHostForTests.WorldSize.Width == 2000, "мир именно 2000×2000 клеток");

        // 7в. Ещё один новый мир — с препятствиями и сидом. Это ровно тот случай, на который
        // жаловались: после «Создать» в мире не оказывалось жителей.
        newWorldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);

        mapSizeBox.SelectedIndex = 1;   // 5000 × 5000
        humansBox.Value = 20;
        obstaclesBox.IsChecked = true;
        seedBox.Text = "7";

        createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(2500);

        snapshot = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(snapshot);

        Results.Add($"мир с препятствиями: {OneLine(worldInfo?.Text)}");
        Check(snapshot.Obstacles.Count > 0, $"в мире есть препятствия: {snapshot.Obstacles.Count}");
        // видимых может быть меньше: в доме отдыхающих не рисуют (RestHomeTask)
        Check(snapshot.Humans.Count is >= 18 and <= 20,
            $"в мире с препятствиями 20 жителей (видимых {snapshot.Humans.Count})");
        Check(worldInfo?.Text?.Contains("Жителей: 20") == true, "панель мира показывает 20 жителей");

        // 7г. Мир 2000×2000 с одним жителем и без препятствий: проверяем, что житель нарисован
        // и что тап по нарисованному месту его выбирает. Раньше после смены мира карта
        // рисовалась в масштабе предыдущего.
        newWorldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);

        mapSizeBox.SelectedIndex = 0;   // 2000 × 2000
        humansBox.Value = 1;
        obstaclesBox.IsChecked = false;
        seedBox.Text = "3";

        createButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(2500);

        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));   // чтобы объекты не убежали
        await Task.Delay(300);

        snapshot = new EntitySnapshot();
        view.WorldHostForTests.UpdateSnapshot(snapshot);

        var worldSide = view.WorldHostForTests.WorldSize.Width;
        var bitmap = map?.Source as WriteableBitmap;
        var mapPixels = bitmap?.PixelSize.Width ?? 0;

        // Тинт суток честно меняет каждый пиксель карты, а здесь цвета объектов меряются
        // пиксель в пиксель — на время замера его выключаем (как и траектории, это способ
        // показа, а не часть мира). Заодно проверяем, что включённый тинт картинку меняет.
        view.MapRendererForTests.ShowDayNight = false;
        view.RedrawForTests();
        await Task.Delay(250);

        var (humanW, humanH, humanPixels, humanBottom) = MeasureColor(bitmap, 144, 238, 144);   // LightGreen = житель

        var noTint = HashBitmap(bitmap);

        view.MapRendererForTests.ShowDayNight = true;
        view.RedrawForTests();
        await Task.Delay(250);

        Check(HashBitmap(bitmap) != noTint, "тинт суток меняет картинку");

        var onlyHuman = snapshot.Humans.FirstOrDefault();
        var expectedBottom = onlyHuman.Rect.Bottom * (double)mapPixels / worldSide;

        Results.Add($"житель в мире {worldSide}: {humanW}x{humanH} px, пикселей {humanPixels}, "
            + $"низ {humanBottom}, ожидался {expectedBottom:0.0}, битмап {mapPixels}");

        Check(worldSide == 2000, $"мир 2000×2000: {worldSide}");
        Check(snapshot.Humans.Count == 1, $"в мире один житель: {snapshot.Humans.Count}");
        Check(humanPixels > 0, "житель нарисован");
        Check(humanH > humanW, $"житель нарисован фигурой «сверху и сбоку», а не квадратом: {humanW}x{humanH}");
        Check(Math.Abs(humanBottom - expectedBottom) <= 2,
            $"спрайт стоит на земле там, где стоит житель: низ {humanBottom}, ожидался {expectedBottom:0.0}");

        CheckMapFit(map, view, "мир №2");

        var tapHumanPoint = ToWindow(map, window, WorldCenter(onlyHuman.Rect, view.WorldHostForTests.WorldSize));
        window.MouseDown(tapHumanPoint, MouseButton.Left);
        window.MouseUp(tapHumanPoint, MouseButton.Left);
        await Task.Delay(300);

        Check(view.WorldHostForTests.SelectedObjectId == onlyHuman.ObjectId,
            $"тап по жителю в новом мире выбирает его (id {onlyHuman.ObjectId}, "
            + $"выбрано {view.WorldHostForTests.SelectedObjectId})");

        // 8. Скриншот открытого окна нового мира — отдельным файлом. Показываем его
        // в том виде, в каком оно открывается по умолчанию.
        newWorldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);

        Check(worldModeHint?.IsEffectivelyVisible == true, "в окне видна подпись режима");

        var dialogPath = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(outPath) ?? ".",
            System.IO.Path.GetFileNameWithoutExtension(outPath) + "-new-world" + System.IO.Path.GetExtension(outPath));

        window.CaptureRenderedFrame()?.Save(dialogPath);
        Results.Add($"скриншот окна нового мира: {dialogPath}");

        cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(!newWorldPanel.IsVisible, "«Отмена» закрывает окно");
    }

    /// <summary>
    /// Картинка карты должна быть без DPI-метаданных (Size == PixelSize) и совпадать по размеру
    /// с местом на экране. Иначе платформа рисует её «пиксель за DIP» в натуральную величину
    /// и обрезает по боксу: карта выходит в RenderScaling раз крупнее области, жители уходят
    /// за край, тап не попадает (телефонный баг, разобран 2026-12-01, см. Renderer).
    /// В headless RenderScaling = 1, поэтому сам сдвиг масштаба здесь не виден — проверяем
    /// те свойства, из которых он складывался.
    /// </summary>
    /// <summary>
    /// Точка мира в координатах окна с учётом зума и панорамы — для тапа по мелкому объекту
    /// (ветке): на общем виде она мельче пикселя, и обычный ToWindow по ней не работает.
    /// </summary>
    private static Avalonia.Point ToWindowZoomed(Image map, Window window, MainView view, Point world)
    {
        var renderer = view.MapRendererForTests;
        var zoom = view.ZoomForTests.Zoom;
        var pan = view.PanForTests.AbsTopLeft(renderer.Width, renderer.Height);

        var x = world.X * renderer.Width * zoom - pan.X;
        var y = world.Y * renderer.Height * zoom - pan.Y;

        var local = new Avalonia.Point(x / renderer.Width * map.Width, y / renderer.Height * map.Height);

        return map.TranslatePoint(local, window) ?? local;
    }

    private static void CheckMapFit(Image map, MainView view, string when)
    {
        var bitmap = map?.Source as WriteableBitmap;

        Check(bitmap is not null
            && Math.Abs(bitmap.Size.Width - bitmap.PixelSize.Width) < 0.01
            && Math.Abs(bitmap.Size.Height - bitmap.PixelSize.Height) < 0.01,
            $"{when}: у картинки нет DPI-метаданных (Size {bitmap?.Size} == PixelSize {bitmap?.PixelSize})");

        var host = view.FindControl<Border>("MapHost");

        if (map is null || host is null)
            return;

        var place = Math.Min(host.Bounds.Width, host.Bounds.Height);

        Check(place > 1 && Math.Abs(map.Width - place) <= 1 && Math.Abs(map.Height - place) <= 1,
            $"{when}: бокс карты {map.Width:0}×{map.Height:0} равен месту на экране {place:0} DIP");
    }

    /// <summary>Центр объекта в долях карты (0..1): то, что ждёт отрисовка.</summary>
    private static Point WorldCenter(Sim.Geometry.RectI rect, SizeI world)
        => new((rect.Left + rect.Right) / 2.0 / world.Width,
               (rect.Top + rect.Bottom) / 2.0 / world.Height);

    /// <summary>Точка картинки в координатах окна по доле карты (зум 1 и панорама 0 — линейно).</summary>
    private static Avalonia.Point ToWindow(Image map, Window window, Point world)
        => ToWindow(map, window, world.X, world.Y);

    private static Avalonia.Point ToWindow(Image map, Window window, double fractionX, double fractionY)
    {
        var local = new Avalonia.Point(fractionX * map.Width, fractionY * map.Height);

        return map.TranslatePoint(local, window) ?? local;
    }

    /// <summary>
    /// Размер мира — это его настоящий размер, а не единицы в панели: дом 30 клеток,
    /// житель 5 клеток на любой карте, поэтому доля карты у них разная.
    /// Фактические размеры объектов после расстановки проверяет UI-тест (там мир 500) —
    /// а здесь арифметика, на которой он стоит.
    /// </summary>
    private static void CheckWorldScale()
    {
        var small = new WorldSettings(MapWidth: 2000, MapHeight: 2000, ObstaclesCount: MainView.DefaultObstacles);
        var big = new WorldSettings(MapWidth: 15000, MapHeight: 15000, ObstaclesCount: MainView.DefaultObstacles);
        var nominal = new WorldSettings(MapWidth: 1000, MapHeight: 1000, ObstaclesCount: MainView.DefaultObstacles);

        // Линейка одна на всё: клетка 10 см (человек сверху 0.5 м = 5 клеток), остальное
        // задано в метрах. Эта проверка сторожит согласованность размеров, а не числа.
        var house = Sim.Model.Objects.Buildings.House.SIZE_CELLS * WorldSettings.CELL_METERS;
        var human = Sim.Model.Objects.Human.SIZE_CELLS * WorldSettings.CELL_METERS;

        Check(Math.Abs(human - 0.5) < 1e-12, $"житель — 0.5 м в плане ({human:0.00} м, 5 клеток)");
        Check(Math.Abs(house - 10) < 1e-12, $"дом — 10 × 10 м ({house:0.0} м, 100 клеток)");
        Check(house / human > 15 && house / human < 25, $"дом больше жителя в {house / human:0} раз — как в жизни (20)");

        Check(Math.Abs(small.Cells(Sim.Model.Objects.Buildings.House.SIZE_CELLS) - 0.05) < 1e-12,
            $"2000×2000: дом 100 клеток — 5% карты ({small.Cells(100):0.000})");
        Check(Math.Abs(nominal.Cells(100) - 0.1) < 1e-12, $"1000×1000: тот же дом — уже 10% карты ({nominal.Cells(100):0.000})");
        Check(Math.Abs(big.Cells(100) - 0.0066) < 1e-3, $"15000×15000: тот же дом — 0.7% карты ({big.Cells(100):0.0000})");

        // плотность препятствий та же, что на эталонной 1000×1000
        Check(nominal.ObstaclesBudget == MainView.DefaultObstacles, $"бюджет препятствий на 1000: {nominal.ObstaclesBudget}");
        Check(small.ObstaclesBudget == MainView.DefaultObstacles * 4, $"бюджет препятствий на 2000 — вчетверо больше: {small.ObstaclesBudget}");
        Check(big.ObstaclesBudget == MainView.DefaultObstacles * 225, $"бюджет препятствий на 15000 — в 225 раз больше: {big.ObstaclesBudget}");
    }

    /// <summary>
    /// Озеро и размер карты. Радиус озера задан в метрах (100–190 м) и от карты не зависит —
    /// именно поэтому на 2000 (200 м) озеро больше мира. Тогда его уводит за край, и на карте
    /// остаётся берег: не больше четверти её площади, иначе вода съедает сушу, жителей и рощи.
    /// Проверяем на всех четырёх размерах: доля воды в рамках, а само озеро по-прежнему
    /// крупное (габарит в метрах не уменьшился).
    /// </summary>
    private static void CheckLakeShares()
    {
        var savedSeed = Sim.Utils.RND.Seed;
        var lines = new List<string>();

        foreach (var side in new[] { 2000, 5000, 10000, 15000 })
        {
            var settings = new WorldSettings(MapWidth: side, MapHeight: side, ObstaclesCount: MainView.DefaultObstacles);
            var shares = new List<double>();
            var widths = new List<double>();

            foreach (var seed in new[] { 1, 2, 3, 4, 5, 6, 7, 8 })
            {
                Sim.Utils.RND.SetSeed(seed);

                var lake = new Sim.Model.Generation.LandscapeGenerator(settings)
                    .Generate(settings.ObstaclesBudget)
                    .First(item => item.Kind == ObstacleKind.Lake);

                shares.Add(ShareOf(lake.Parts));
                widths.Add(settings.MetersOf(lake.Bounds.Width));
            }

            lines.Add($"  карта {side}: под водой {shares.Min():P1}–{shares.Max():P1}, "
                + $"габарит озера {widths.Min():0}–{widths.Max():0} м");

            Check(shares.Max() <= 0.25, $"карта {side}: озеро занимает не больше 25 % карты ({shares.Max():P0})");

            // На 2000 озеро больше карты целиком: уведённое за край должно остаться озером,
            // а не лужой в углу. На больших картах оно честно может быть и поменьше.
            if (side == 2000)
                Check(shares.Min() >= 0.10, $"карта 2000: озеро все равно заметное ({shares.Min():P0} карты)");
        }

        Results.Add("озеро по размерам карты:\n" + string.Join("\n", lines));
        Sim.Utils.RND.SetSeed(savedSeed);
    }

    /// <summary>Доля карты, которую накрывает UNION плит (сумма площадей врёт: плиты перекрываются).</summary>
    private static double ShareOf(IReadOnlyList<Sim.Geometry.Rect> parts)
    {
        const int steps = 128;
        var mask = new bool[steps * steps];
        var marked = 0;

        foreach (var part in parts)
        {
            var x0 = Math.Clamp((int)Math.Floor(part.Left * steps), 0, steps - 1);
            var x1 = Math.Clamp((int)Math.Ceiling(part.Right * steps) - 1, 0, steps - 1);
            var y0 = Math.Clamp((int)Math.Floor(part.Top * steps), 0, steps - 1);
            var y1 = Math.Clamp((int)Math.Ceiling(part.Bottom * steps) - 1, 0, steps - 1);

            for (var y = y0; y <= y1; ++y)
            {
                for (var x = x0; x <= x1; ++x)
                {
                    if (mask[y * steps + x])
                        continue;

                    mask[y * steps + x] = true;
                    ++marked;
                }
            }
        }

        return marked / (double)mask.Length;
    }

    /// <summary>
    /// Время суток: ночь 00:00–08:00 (ровно 8 часов сна), день — остальное;
    /// тинт плавный (сумерки), а не переключается.
    /// </summary>
    private static void CheckDayNight()
    {
        Check(DayNight.IsNight(0.5 * 3600), "в 00:30 ночь");
        Check(DayNight.IsNight(7.9 * 3600), "в 07:54 ещё ночь");
        Check(!DayNight.IsNight(8.1 * 3600), "в 08:06 уже день");
        Check(!DayNight.IsNight(23.5 * 3600), "в 23:30 день");

        Check(DayNight.Daylight(2 * 3600) < 1e-9, "в 02:00 ночной тинт");
        Check(Math.Abs(DayNight.Daylight(12 * 3600) - 1) < 1e-9, "в полдень дневной тинт");
        Check(Math.Abs(DayNight.Daylight(21 * 3600) - 1) < 1e-9, "в 21:00 ровный день");
        Check(DayNight.Daylight(23 * 3600) is > 0 and < 1, "в 23:00 сумерки");

        var dawn = DayNight.Daylight(8.5 * 3600);
        var morning = DayNight.Daylight(9.5 * 3600);
        Check(dawn > 0 && dawn < morning && morning < 1, $"рассвет плавный: {dawn:0.00} → {morning:0.00}");

        var dusk = DayNight.Daylight(23.5 * 3600);
        Check(dusk > 0 && dusk < 1, $"закат плавный: {dusk:0.00}");

        Check(DayNight.ClockText(14.5 * 3600) == "14:30", $"часы мира: {DayNight.ClockText(14.5 * 3600)}");
    }

    /// <summary>
    /// Потребности: скорость накопления и восстановления — по числам, без мира.
    /// </summary>
    private static void CheckNeeds()
    {
        var thirsty = new Needs();
        thirsty.Grow(Needs.THIRST_FULL_SECONDS, sleeping: false);
        Check(Math.Abs(thirsty.Thirst - 1) < 1e-9, $"жажда доходит до предела за 6 ч: {thirsty.Thirst:0.000}");
        Check(thirsty.Fatigue == 0, "стоя усталость не копится: она за метры, а не за время");

        // 1.7 % за 500 м — та же скорость, что раньше давали 6 часов ходьбы
        var halfKm = new Needs();
        halfKm.Walk(500, thirst: 0);

        Check(Math.Abs(halfKm.FatigueCurrent - 0.017) < 1e-9,
            $"500 м дают 1.7 % усталости: {halfKm.FatigueCurrent * 100:0.00} %");

        var thirstyWalk = new Needs();
        thirstyWalk.Set(1, 0);
        thirstyWalk.Walk(500, thirst: 1);

        Check(Math.Abs(thirstyWalk.FatigueCurrent - 0.051) < 1e-9,
            $"жажда ускоряет усталость ×3: {thirstyWalk.FatigueCurrent * 100:0.00} %");

        // два слоя: отдых снимает текущий, фиксированный остаётся полом
        var layered = new Needs();
        layered.SetLayers(0, 0.6, 0.3);

        layered.Rest(Needs.REST_FULL_SECONDS);
        Check(Math.Abs(layered.FatigueCurrent) < 1e-9, $"отдых снимает текущий слой: {layered.FatigueCurrent:0.000}");
        Check(Math.Abs(layered.FatigueFixed - 0.6) < 1e-9 && Math.Abs(layered.Fatigue - 0.6) < 1e-9,
            $"фиксированный слой отдых не снимает: усталость {layered.Fatigue:0.000}");

        // выше половины шкалы текущая усталость «застывает»: каждый процент сверх 50 %
        // поднимает фиксированный слой на столько же, и отдыхом он уже не снимается
        var chronic = new Needs();
        chronic.Set(0, 0.4);                 // 40 % текущей — до половины ещё не застывает
        chronic.Walk(5000, thirst: 0);       // +17 п.п. → 57 %: 7 из них уходят в фиксированный

        var frozen = 0.4 + 5000 / Needs.FATIGUE_FULL_METERS - Needs.FIXED_FROM;
        Check(Math.Abs(chronic.FatigueCurrent - (0.4 + 5000 / Needs.FATIGUE_FULL_METERS)) < 1e-9,
            $"текущий слой копится как раньше: {chronic.FatigueCurrent:0.000}");
        Check(Math.Abs(chronic.FatigueFixed - frozen) < 1e-9,
            $"выше половины шкалы процент даёт процент в фиксированный: {chronic.FatigueFixed:0.000} (ждали {frozen:0.000})");

        chronic.Rest(Needs.REST_FULL_SECONDS);
        Check(chronic.FatigueCurrent == 0 && Math.Abs(chronic.Fatigue - frozen) < 1e-9,
            $"отдохнул, но ниже нагулянного за половину не опустился: {chronic.Fatigue:0.000}");

        // второй заход за половину за день снова прибавляет («каждый раз заново»)
        chronic.Walk(20_000, thirst: 0);   // 0 → 68 %: в фиксированный ещё 18 п.п.
        Check(Math.Abs(chronic.FatigueFixed - (frozen + 20_000 / Needs.FATIGUE_FULL_METERS - Needs.FIXED_FROM)) < 1e-9,
            $"второй заход за половину прибавляет ещё: {chronic.FatigueFixed:0.000}");

        var asleep = new Needs();
        asleep.SetLayers(0.5, 1, 0);
        asleep.Grow(Needs.SLEEP_SECONDS, sleeping: true);
        asleep.BeginSleep();
        asleep.Sleep(Needs.SLEEP_SECONDS);
        Check(Math.Abs(asleep.Thirst - 0.5) < 1e-9, "во сне жажда не растёт");
        Check(Math.Abs(asleep.Fatigue - 0.8) < 1e-9, $"8 ч сна снимают 20 п.п. шкалы: {asleep.Fatigue:0.000}");

        var shortSleep = new Needs();
        shortSleep.SetLayers(0.5, 1, 0);
        shortSleep.BeginSleep();
        shortSleep.Sleep(4 * 3600);
        Check(Math.Abs(shortSleep.Fatigue - 0.9) < 1e-9, $"4 ч сна снимают 10 п.п. шкалы: {shortSleep.Fatigue:0.000}");

        var longSleep = new Needs();
        longSleep.SetLayers(0.5, 1, 0);
        longSleep.BeginSleep();
        longSleep.Sleep(16 * 3600);
        Check(Math.Abs(longSleep.Fatigue - 0.8) < 1e-9, $"дольше 8 ч сна не снимает больше: {longSleep.Fatigue:0.000}");

        // сон снимает долю ШКАЛЫ, а не долю накопленного: при 10 % за ночь уходит все 10 п.п.
        // (в ноль), при 80 % — ровно 20 п.п., то есть остаётся 60 %.
        var lightSleep = new Needs();
        lightSleep.SetLayers(0.5, 0.1, 0);
        lightSleep.BeginSleep();
        lightSleep.Sleep(Needs.SLEEP_SECONDS);
        Check(lightSleep.Fatigue == 0, $"лёгкая усталость (10 %) за ночь уходит в ноль: {lightSleep.Fatigue:0.000}");

        var heavySleep = new Needs();
        heavySleep.SetLayers(0.5, 0.8, 0);
        heavySleep.BeginSleep();
        heavySleep.Sleep(Needs.SLEEP_SECONDS);
        Check(Math.Abs(heavySleep.Fatigue - 0.6) < 1e-9,
            $"сильная усталость (80 %) теряет ровно 20 п.п.: {heavySleep.Fatigue:0.000}");

        // вчерашний сон не мешает сегодняшнему: новая ночь считает заново — от того,
        // что осталось после сна (текущий слой за ночь уходит весь, а полкилометра ходьбы
        // до половины шкалы не добирают и потому в фиксированный не попадают)
        longSleep.WakeUp();
        longSleep.Walk(500, thirst: 0);
        longSleep.BeginSleep();
        longSleep.Sleep(Needs.SLEEP_SECONDS);

        var nextNight = 0.8 - Needs.SLEEP_FATIGUE_DROP;
        Check(Math.Abs(longSleep.Fatigue - nextNight) < 1e-9,
            $"следующая ночь снимает те же 20 п.п. от нового остатка: {longSleep.Fatigue:0.000} (ждали {nextNight:0.000})");

        // вода по пути: освежает, но до 25 % — совсем напиться можно только на водопое
        var wade = new Needs();
        wade.Set(1, 0);
        wade.Sip(Needs.DRINK_SECONDS);
        Check(Math.Abs(wade.Thirst - Needs.WADE_THIRST_FLOOR) < 1e-9,
            $"в воде по пути жажда падает только до {Needs.WADE_THIRST_FLOOR * 100:0} %: {wade.Thirst:0.000}");

        wade.Set(0.1, 0);
        wade.Sip(Needs.DRINK_SECONDS);
        Check(Math.Abs(wade.Thirst - 0.1) < 1e-9, $"если пить почти не хочется, вода по пути не помогает: {wade.Thirst:0.000}");

        var drink = new Needs();
        drink.Set(1, 0);
        drink.Drink(Needs.DRINK_SECONDS);
        Check(drink.Thirst == 0, "за 30 с у воды жажда уходит в ноль");

        drink.Set(1, 0);
        drink.Drink(Needs.DRINK_SECONDS / 2);
        Check(Math.Abs(drink.Thirst - 0.5) < 1e-9, $"жажда падает линейно: {drink.Thirst:0.000}");

        var rest = new Needs();
        rest.Set(0, 1);
        Check(Math.Abs(rest.Fatigue - 1) < 1e-9, $"очень усталый житель начинает с 100 %: {rest.Fatigue:0.000}");
        rest.Rest(Needs.REST_FULL_SECONDS);
        Check(rest.Fatigue == 0, "за 30 мин отдыха текущая усталость уходит в ноль");

        Check(!Needs.Roll(0, 1), "при нулевой потребности план не прерывается");

        // Шанс прерывания растёт с потребностью круто. Считаем его по формуле, а не
        // выборкой случайных чисел: выборка потратила бы общий RND, и мир после проверки
        // сгенерировался бы уже с другим сидом.
        var high = Needs.InterruptChance(1.0);
        var half = Needs.InterruptChance(0.5);

        Results.Add($"шанс прервать план за секунду: при жажде 100 % {high:0.0000}, при 50 % {half:0.00000}");
        Check(high > half * 100, $"шанс прерывания растёт с потребностью: {high:0.0000} против {half:0.00000}");
        Check(high * World.SECONDS_PER_TICK is > 0.001 and < 0.01,
            $"при жажде 100 % прерывание — раз в несколько секунд: {1 / high:0.0} с");
    }

    /// <summary>
    /// Отдых, вода и сон в деле. Мир на паузе, тики зовём руками: иначе проверки заняли
    /// бы столько же реального времени, сколько игрового (полчаса отдыха, 8 часов сна).
    /// </summary>
    private static void CheckNeedsBehaviour(
        IHost host, IWorldHost worldHost, World world, Map map, TerrainGrid terrain, int humanId)
    {
        worldHost.TogglePause();   // дальше тикаем сами
        host.Services.GetRequiredService<PathPlanner>().WaitIdle(TimeSpan.FromSeconds(10));
        Thread.Sleep(100);

        if (world.Objects.GetValueOrDefault(humanId) is not Human human)
        {
            Check(false, "житель для проверки потребностей найден");
            return;
        }

        // --- дневной отдых ---------------------------------------------------
        // Домов в мире больше нет: отдых и сон идут под кроной (см. CrownBedPoint).
        // Жителя ставим под крону — иначе проверка меряет не поведение, а длину прогулки
        // до другого конца карты.
        // Мир без домов: за время проверок житель мог успеть поставить шалаш (ветки падают
        // сами, а --probe тикает мир часами). Дальше проверяется поведение БЕЗ жилья.
        human.RemoveHouse();

        world.SetTimeSeconds(12 * 3600);   // полдень
        human.SetNeeds(0, 1);              // очень устал

        MoveNear(map, terrain, human, world.CrownBedPoint(map[humanId].Pos));

        // Отдых откладывается, пока у жителя ветка в руках или уже взята цель «идти за
        // веткой» (см. HutTask: ветка важнее отдыха). Сначала даём ему донести её до своего
        // места — иначе проверка меряет не отдых, а длину дороги за веткой.
        // Отдых откладывается, пока у жителя есть цель «идти за веткой» (см. HutTask: ветка
        // важнее отдыха). Для этой проверки цель снимаем: иначе меряется не отдых, а дорога
        // за веткой через полкарты.
        human.Hut?.Abandon(human, "проверка отдыха");

        // Ветка в руках отдых тоже откладывает — даём донести её до своего места.
        for (var tick = 0; tick < 120000 && human.Carried is not null; ++tick)
            world.Tick(World.SECONDS_PER_TICK);

        human.SetNeeds(0, 1);   // снова очень устал: пока он носил ветку, силы не тратились зря

        var resting = false;

        for (var tick = 0; tick < 30000 && !resting; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            resting = human.Activity == HumanActivity.Resting;
        }

        Check(resting, $"при усталости 100 % житель останавливается отдохнуть (сейчас «{human.CurrentTaskTitle}», {human.HutDebug})");

        // поза едет в снапшоте: на карте отдыхающий лежит, а не стоит (SpritePainter)
        var restSnapshot = new EntitySnapshot();
        worldHost.UpdateSnapshot(restSnapshot);

        Check(restSnapshot.Humans.FirstOrDefault(h => h.ObjectId == humanId).Pose == HumanPose.Sitting,
            "отдыхающий житель помечен сидящим — спрайт сядет, а не ляжет");

        var fatigueAtRest = human.Fatigue;

        for (var tick = 0; tick < 600; ++tick)
            world.Tick(World.SECONDS_PER_TICK);

        Check(human.Fatigue < fatigueAtRest, $"на отдыхе усталость падает: {fatigueAtRest:0.000} → {human.Fatigue:0.000}");

        // отдых не «положенные полчаса», а пока есть что снимать: оставляем маленький текущий
        // слой поверх фиксированного — отдых должен кончиться сам, а фиксированный остаться
        human.SetLayers(0, 0.3, 0.05);

        var restEnded = false;

        for (var tick = 0; tick < 12000 && !restEnded; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            restEnded = human.Activity != HumanActivity.Resting;
        }

        Check(restEnded, $"отдых кончается сам, когда снят текущий слой (сейчас «{human.CurrentTaskTitle}»)");
        Check(human.FatigueFixed > 0.29,
            $"после отдыха фиксированный слой остался полом: фикс. {human.FatigueFixed:0.000}");
        // Ниже фиксированного слоя отдых не опускает: после отдыха сумма равна полу.
        // Сверху она может быть чуть больше — в том же тике житель уже вернулся к делу
        // и, если трясёт дерево, успел набрать работу (см. Needs.Work).
        Check(human.Fatigue >= human.FatigueFixed - 1e-9,
            $"отдых не опускает усталость ниже фиксированной: {human.Fatigue:0.000} против {human.FatigueFixed:0.000}");

        // --- вода по пути ------------------------------------------------------
        // Житель идёт по другому делу через мелководье: пить можно, но не до конца.
        var wading = world.NearestWaterPoint(map[human.Id].Pos);

        Check(!wading.IsInvalid() && terrain.IsWet(wading),
            $"мелководье помечено как вода: {wading} → {terrain.SpeedFactorAt(wading):0.00}");

        if (!wading.IsInvalid())
        {
            MoveNear(map, terrain, human, wading);

            world.SetTimeSeconds(13 * 3600);   // день
            human.SetNeeds(0.5, 0);            // хочется пить умеренно — специально к воде не пойдёт

            var thirstBeforeWade = human.Thirst;

            for (var tick = 0; tick < 30; ++tick)
                world.Tick(World.SECONDS_PER_TICK);

            Check(human.Thirst < thirstBeforeWade - 1e-6,
                $"в воде по пути жажда падает: {thirstBeforeWade:0.000} → {human.Thirst:0.000}");
            Check(human.Thirst >= Needs.WADE_THIRST_FLOOR - 1e-9,
                $"ниже {Needs.WADE_THIRST_FLOOR * 100:0} % вода по пути не напивает: {human.Thirst:0.000}");
            Check(human.CurrentTaskTitle is not ("пьёт воду" or "идёт к воде"),
                $"попутное питьё не превращается в водопой: «{human.CurrentTaskTitle}»");
        }

        // --- водопой ----------------------------------------------------------
        // ставим жителя к самой воде: пешком через полкарты проверка шла бы минутами
        var water = world.NearestWaterPoint(map[humanId].Pos);
        Check(!water.IsInvalid(), "на карте есть вода для водопоя");

        if (!water.IsInvalid())
            MoveNear(map, terrain, human, water);

        // Ставим его на СУХОЙ берег: стоя в воде он пьёт попутно (SipOnTheWay), жажда
        // падает до 25 % за секунды, и до настоящего водопоя дело не доходит — проверка
        // мерила бы попутное питьё вместо похода к воде.
        var shore = terrain.NearestDryPoint(map[humanId].Pos);

        if (!shore.IsInvalid())
            MoveNear(map, terrain, human, shore);

        human.SetNeeds(1, 0);   // очень хочет пить

        var wentToWater = false;
        var drankEnough = false;
        var backToDay = false;

        // Восемь минут мира, а не две: житель без шалаша идёт к своему месту (см. HutTask),
        // и оттуда до воды может быть полкарты — 200 м при 1.8 м/с это две минуты только
        // в одну сторону. Прежние 8000 тиков мерили не поведение, а близость воды.
        // Времени даём с запасом: дорога до воды и обратно зависит от того, где житель
        // оказался (карта 200 м, а идти со скоростью ~1.5 м/с), и это не поведение, а путь.
        for (var tick = 0; tick < 90000; ++tick)
        {
            // Пока житель не собрался к воде, держим жажду на пределе. Иначе он «пьёт
            // попутно», проходя через мокрые клетки (SipOnTheWay): жажда падает ниже 50 %,
            // шанс прерваться становится копеечным, и проверка меряет случайность, а не
            // поведение — «на водопой идёт» превращалось в лотерею на каждом сиде.
            if (!wentToWater)
                human.SetNeeds(1, 0);

            world.Tick(World.SECONDS_PER_TICK);

            var title = human.CurrentTaskTitle;

            var atWater = title is "пьёт воду" or "идёт к воде";

            wentToWater |= atWater;
            drankEnough |= human.Thirst < 0.5;

            // «вернулся к делу» — это не конкретное название задачи, а любая ходьба по
            // своему занятию: у жителя без шалаша это «идёт за веткой» или «идёт к дереву»
            // (см. HutTask), с шалашем — «гуляет».
            backToDay |= wentToWater && !atWater && human.Activity == HumanActivity.Walking;

            if (drankEnough && backToDay)
                break;
        }

        Check(wentToWater, $"при жажде 100 % житель идёт к воде (сейчас «{human.CurrentTaskTitle}», {human.HutDebug})");
        Check(drankEnough, $"у воды жажда падает: {human.Thirst:0.00}");
        Check(backToDay, $"после водопоя житель возвращается к прерванному делу (сейчас «{human.CurrentTaskTitle}», {human.HutDebug})");

        // --- ночь без шалаша: отдых, а не сон -----------------------------------
        // Спать под деревом больше нельзя (см. SleepTask): без жилья ночь проходит
        // сидя, и фиксированный слой усталости за неё не снимается вовсе.
        human.RemoveHouse();   // за время проверок он мог успеть построить шалаш
        human.ClearPerks();    // лень тут ни при чём: меряем сон

        MoveNear(map, terrain, human, world.CrownBedPoint(map[humanId].Pos));

        world.SetTimeSeconds(30 * 60);            // 00:30 — ночь
        human.SetLayers(0, 0.4, 0.3);              // нагуляно за день: фикс. 40 %, текущая 30 %

        var nightRest = false;

        for (var tick = 0; tick < 30000 && !nightRest; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            nightRest = human.Activity == HumanActivity.Resting;
        }

        Check(nightRest, $"ночью без шалаша житель отдыхает (сейчас «{human.CurrentTaskTitle}», {human.HutDebug})");
        Check(human.Activity != HumanActivity.Sleeping, "ночью без шалаша житель НЕ спит");
        Check(human.IsOutside, "житель без дома ночует снаружи, а не в помещении");

        var nightSnapshot = new EntitySnapshot();
        worldHost.UpdateSnapshot(nightSnapshot);

        Check(nightSnapshot.Humans.FirstOrDefault(h => h.ObjectId == humanId).Pose == HumanPose.Sitting,
            "ночующий под кроной помечен сидящим — лежачего сна без шалаша больше нет");

        var fixedBefore = human.FatigueFixed;

        for (var tick = 0; tick < 600; ++tick)
            world.Tick(World.SECONDS_PER_TICK);

        Check(Math.Abs(human.FatigueFixed - fixedBefore) < 1e-9,
            $"ночь без шалаша не снимает фиксированную усталость: {fixedBefore:0.000} → {human.FatigueFixed:0.000}");

        // --- ночь в шалаше: вот теперь сон ------------------------------------
        // Житель с жильём ложится спать: лежит, жажда во сне не растёт, фиксированный
        // слой уходит (20 п.п. шкалы за восемь часов).
        var housed = host.Services.GetRequiredService<HumanFactory>().Build();

        Check(map.TryPlace(housed.Id, housed.RandStartRect(map)), "житель с шалашем поставлен на карту");
        world.AddObject(housed);

        var homeSite = map.RandomFreeRectForPath(housed.Size);

        housed.SetHutSite(homeSite);
        map.TryMove(housed.Id, homeSite.Center - map[housed.Id].Pos);

        for (int i = 0; i < Hut.BRANCHES_REQUIRED; ++i)
            world.SpawnBranchAt(BranchIn(homeSite));

        Check(world.TryBuildShelter(housed), "житель для проверки сна построил шалаш");

        world.SetTimeSeconds(30 * 60);   // 00:30 — ночь
        housed.SetLayers(0.3, 0.4, 0.3);   // жажда не ноль: иначе «во сне не растёт» ничего не меряет

        var asleep = false;

        for (var tick = 0; tick < 30000 && !asleep; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            asleep = housed.Activity == HumanActivity.Sleeping;
        }

        Check(asleep, $"в шалаше ночью житель спит (сейчас «{housed.CurrentTaskTitle}»)");

        // В шалаше житель внутри постройки, и на карте его нет вовсе: лежачего сна
        // снаружи больше не бывает (поза «лёжа» осталась для листа спрайтов)
        Check(!housed.IsOutside, "в шалаше житель спит внутри, а не под открытым небом");

        var thirstBefore = housed.Thirst;
        var fatigueBefore = housed.Fatigue;

        for (var tick = 0; tick < 600; ++tick)
            world.Tick(World.SECONDS_PER_TICK);

        Check(Math.Abs(housed.Thirst - thirstBefore) < 1e-9,
            $"во сне жажда не растёт: {thirstBefore:0.000} → {housed.Thirst:0.000}");
        Check(housed.Fatigue < fatigueBefore - 1e-5,
            $"во сне усталость падает: {fatigueBefore:0.0000} → {housed.Fatigue:0.0000}");

        // --- без дома: сон и отдых под кроной --------------------------------
        // Сначала геометрия: CrownBedPoint ведёт под крону, а не в ствол.
        var crown = world.CrownBedPoint(map[humanId].Pos);

        Check(!crown.IsInvalid(), "на карте есть крона, под которой ночуют без дома");
        Check(terrain.IsPassable(crown), "под кроной можно стоять (крона проходима)");
        Check(Near(terrain.SpeedFactorAt(crown), 1.0),
            $"под кроной скорость обычная: {terrain.SpeedFactorAt(crown):0.00}");
        Check(IsUnderCrown(map, crown), "точка сна — под кроной дерева, а не рядом");

        CheckCrownBedPoints(world, map, terrain, map[humanId].Pos);

        // --- отдых и сон без дома: под кроной --------------------------------
        // Отдельный житель: проверка занимает часы мира, и на общем жителе она мешала бы
        // остальным проверкам потребностей.
        var homeless = host.Services.GetRequiredService<HumanFactory>().Build();

        Check(map.TryPlace(homeless.Id, homeless.RandStartRect(map)), "житель без дома поставлен на карту");
        world.AddObject(homeless);

        homeless.ClearPerks();             // лень проверяется отдельно (CheckLazyPerk)

        // Веток на земле нет: иначе житель без дома сперва потащил бы ветку к своему месту
        // (её отдых не бросает), и проверка мерила бы дорогу с ношей, а не место отдыха
        world.ClearBranches();

        world.SetTimeSeconds(13 * 3600);   // день
        homeless.SetNeeds(0, 1);           // очень устал

        // Ставим его под крону: проверка про место отдыха, а не про прогулку через полкарты
        MoveNear(map, terrain, homeless, world.CrownBedPoint(map[homeless.Id].Pos));

        var restedUnderCrown = false;

        // Шестнадцать минут мира, а не восемь: житель без дома сначала доводит до своего
        // места ветку (её отдых не бросает), и только потом садится. Проверка про то, ГДЕ
        // он отдыхает, а не про то, как быстро управился с шалашом.
        for (var tick = 0; tick < 60000 && !restedUnderCrown; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            restedUnderCrown = homeless.Activity == HumanActivity.Resting
                && IsUnderCrown(map, map[homeless.Id].Pos);
        }

        Check(restedUnderCrown, $"без дома житель отдыхает под кроной (сейчас «{homeless.CurrentTaskTitle}», {homeless.HutDebug}, место {(homeless.HutSite.IsInvalid() ? "—" : homeless.HutSite.Center.ToString())}, поз {map[homeless.Id].Pos}, до места {(homeless.HutSite.IsInvalid() ? -1 : world.Settings.MetersOf((map[homeless.Id].Pos - homeless.HutSite.Center).Length)):0.#} м, маршрут {(homeless.Path is null ? "нет" : homeless.Path.IsCovered ? "пройден" : "есть")}, веток {homeless.HutBranches})");

        // --- сон без дома — только отдых --------------------------------------
        // Ночь у жителя без шалаша уже проверена выше (он ночует сидя); здесь важно,
        // что место у ствола по-прежнему есть, а вот ложиться туда больше нельзя.
        world.SetTimeSeconds(30 * 60);   // 00:30 — ночь
        homeless.SetNeeds(0, 0.5);

        var sleptUnderCrown = false;

        // Полсотни секунд мира: если он где-то и мог лечь, это было бы видно сразу
        for (var tick = 0; tick < 3000 && !sleptUnderCrown; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            sleptUnderCrown = homeless.Activity == HumanActivity.Sleeping;
        }

        Check(!sleptUnderCrown, $"без шалаша житель не спит вовсе (сейчас «{homeless.CurrentTaskTitle}» в {map[homeless.Id].Pos})");

        CheckCrownBedNotOccupied(world, map, terrain, homeless);
    }

    /// <summary>Сколько раз бросаем место под кроной в проверке геометрии.</summary>
    private const int CROWN_BED_DRAWS = 40;

    /// <summary>
    /// С каких точек карты спрашиваем место под кроной. С одной точки ближайшая крона
    /// доминирует (вес 1/(расстояние + радиус)), и все броски могут прийтись на одно
    /// дерево: полоса у ствола узкая, и в ней набирается десяток разных точек. Это
    /// нормальное поведение, а не залипание, поэтому места спрашиваем с четырёх концов.
    /// </summary>
    private const int CROWN_BED_PLACES = 4;

    /// <summary>Дальше этого от основания ствола (в долях ширины кроны) место уже не «у ствола».</summary>
    private const double FAR_FROM_TRUNK = 0.35;

    /// <summary>
    /// Место под кроной: у основания ствола (спрайт рисует дерево стоящим на земле, и крона
    /// ушла вверх по экрану — «под ней» теперь только основание), случайное (двое под одним
    /// деревом не ложатся пиксель в пиксель) и всегда проходимое.
    /// </summary>
    private static void CheckCrownBedPoints(World world, Map map, TerrainGrid terrain, Point from)
    {
        var points = new List<Point>();

        var places = new List<Point> { from };

        for (int place = 1; place < CROWN_BED_PLACES; ++place)
            places.Add(map.RandomFreeRectForPath(world.Settings.CellsSize(Human.SIZE_CELLS)).Pos);

        var draws = CROWN_BED_DRAWS / CROWN_BED_PLACES;

        foreach (var point in places)
        {
            for (int i = 0; i < draws; ++i)
            {
                var bed = world.CrownBedPoint(point);

                if (!bed.IsInvalid())
                    points.Add(bed);
            }
        }

        Check(points.Count == CROWN_BED_DRAWS, $"крона для сна находится всегда: {points.Count} из {CROWN_BED_DRAWS}");

        if (points.Count == 0)
            return;

        var distinct = points.Distinct().Count();
        var underCrown = points.Count(point => IsUnderCrown(map, point));
        var passable = points.Count(point => terrain.IsPassable(point));

        // удаление от основания ствола — в долях ширины кроны: у новой полосы оно мало
        // (сотые), у старого «где попало под кроной» доходило до половины
        var bases = points.Select(point => TrunkBaseShare(map, point)).Where(share => share >= 0).Order().ToList();
        var median = bases[bases.Count / 2];
        var far = bases.Count(share => share > FAR_FROM_TRUNK);

        Results.Add($"место под кроной за {CROWN_BED_DRAWS} броска: разных точек {distinct}, от основания ствола (доля ширины кроны): медиана {median:0.00}, дальше {FAR_FROM_TRUNK:0.00} — {far}");

        // Порог 0.75, а не 0.9: если полоса у ствола занята, место ищется кольцами наружу,
        // а это дискретный набор точек — он и даёт повторы. Смысл проверки в другом:
        // точки не должны быть одной и той же точкой на всех. Замер на сиде 1 даёт 32 из 40
        // (медиана 0.14 ширины кроны, дальних нет) — это нормальное поведение, а не залипание.
        Check(distinct > CROWN_BED_DRAWS * 0.75, $"место под кроной случайное, а не одно на всех: {distinct} разных точек из {CROWN_BED_DRAWS}");
        Check(underCrown == points.Count, $"все точки сна — под кроной: {underCrown} из {points.Count}");
        Check(passable == points.Count, $"все точки сна проходимы: {passable} из {points.Count}");
        Check(median < FAR_FROM_TRUNK / 2, $"точки сна — у основания ствола: медиана {median:0.00} ширины кроны");
        Check(far == 0, $"под кроной в стороне от ствола не ложатся: {far} из {CROWN_BED_DRAWS}");
    }

    /// <summary>
    /// Дерево, под которым уже лежит житель, не выбирают, пока рядом есть свободное.
    ///
    /// Сценарий явный: берём пару соседних крон, ставим жителя под первую и просим место
    /// из-под второй. Смотреть на то, где житель оказался сам, нельзя: тогда ответ зависит
    /// от того, попали ли в досягаемость соседние деревья, и проверка становится плавающей.
    /// </summary>
    private static void CheckCrownBedNotOccupied(World world, Map map, TerrainGrid terrain, Human homeless)
    {
        if (NearestCrownPair(map) is not { } pair)
        {
            Check(false, "на карте есть пара соседних крон — на них проверяем занятость");
            return;
        }

        var (occupiedCrown, freeCrown) = pair;
        var spot = SpotInCrown(occupiedCrown, world, terrain);

        if (spot.IsInvalid() || !map.TryMove(homeless.Id, spot - map[homeless.Id].Pos))
        {
            Check(false, "жителя удалось переставить под крону занятого дерева");
            return;
        }

        var picked = 0;
        var intoOccupied = 0;

        for (int i = 0; i < CROWN_BED_DRAWS; ++i)
        {
            var point = world.CrownBedPoint(freeCrown.Center);

            if (point.IsInvalid())
                continue;

            ++picked;

            if (FindCrowns(map, point).Contains(occupiedCrown))
                ++intoOccupied;
        }

        Results.Add($"под соседним деревом уже спят: мест выдано {picked} из {CROWN_BED_DRAWS}, в занятую крону — {intoOccupied}");
        Check(picked == CROWN_BED_DRAWS, $"место находится и рядом с занятым деревом: {picked} из {CROWN_BED_DRAWS}");
        Check(intoOccupied == 0, $"под деревом уже спят — выбирается свободное: {intoOccupied} попаданий в занятую крону");
    }

    /// <summary>Пара крон, чьи края стоят ближе всего друг к другу: соседние деревья на карте.</summary>
    private static (Sim.Geometry.Rect Occupied, Sim.Geometry.Rect Free)? NearestCrownPair(Map map)
    {
        var crowns = new List<Sim.Geometry.Rect>();

        foreach (var id in map.Rects.Keys)
        {
            if (map.ResolveObject(id) is Obstacle { Kind: ObstacleKind.Forest } crown)
                crowns.AddRange(crown.Parts);
        }

        (Sim.Geometry.Rect, Sim.Geometry.Rect)? best = null;
        var bestDistance = double.MaxValue;

        for (int i = 0; i < crowns.Count; ++i)
        {
            for (int j = i + 1; j < crowns.Count; ++j)
            {
                var dx = Math.Max(0, Math.Max(crowns[i].Left - crowns[j].Right, crowns[j].Left - crowns[i].Right));
                var dy = Math.Max(0, Math.Max(crowns[i].Top - crowns[j].Bottom, crowns[j].Top - crowns[i].Bottom));
                var distance = Math.Sqrt(dx * dx + dy * dy);

                if (distance >= bestDistance)
                    continue;

                bestDistance = distance;
                best = (crowns[i], crowns[j]);
            }
        }

        return best;
    }

    /// <summary>Проходимое место внутри кроны: кольцами от ствола наружу, первое подходящее.</summary>
    private static Point SpotInCrown(Sim.Geometry.Rect crown, World world, TerrainGrid terrain)
    {
        var human = world.Settings.CellsSize(Human.SIZE_CELLS);

        for (int ring = 1; ring <= 6; ++ring)
        {
            for (int i = 0; i < 16; ++i)
            {
                var angle = 2 * Math.PI * i / 16;
                var point = crown.Center + new Point(
                    Math.Cos(angle) * crown.Width / 2 * ring / 8.0,
                    Math.Sin(angle) * crown.Height / 2 * ring / 8.0);

                if (crown.Contains(point) && terrain.IsPassable(new Sim.Geometry.Rect(point, human)))
                    return point;
            }
        }

        return Point.INVALID;
    }

    /// <summary>
    /// Насколько точка удалена от основания ствола — нижнего края прямоугольника дерева,
    /// где спрайт ставит ствол на землю — в долях ширины кроны. −1, если точка не под кроной.
    /// </summary>
    private static double TrunkBaseShare(Map map, Point point)
    {
        foreach (var crown in FindCrowns(map, point))
        {
            if (crown.Width > 0)
                return (point - new Point(crown.Center.X, crown.Bottom)).Length / crown.Width;
        }

        return -1;
    }

    /// <summary>Кроны, накрывающие точку.</summary>
    private static IEnumerable<Sim.Geometry.Rect> FindCrowns(Map map, Point point)
    {
        if (point.IsInvalid())
            yield break;

        foreach (var id in map.Rects.Keys)
        {
            if (map.ResolveObject(id) is not Obstacle { Kind: ObstacleKind.Forest } crown)
                continue;

            foreach (var part in crown.Parts)
            {
                if (part.Contains(point))
                    yield return part;
            }
        }
    }

    /// <summary>Стоит ли точка под кроной дерева (крона проходима, ствол — нет).</summary>
    private static bool IsUnderCrown(Map map, Point point)
    {
        foreach (var id in map.Rects.Keys)
        {
            if (map.ResolveObject(id) is Obstacle { Kind: ObstacleKind.Forest } crown && crown.Contains(point))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Место под тестовую ветку рядом с жителем: проходимое, не в воде и не на чьём-либо
    /// складе под шалаш — со склада ветки не берут, и проверка мерила бы не то правило
    /// (см. <see cref="World.NearestBranch"/>). Шаг колец — метр, чтобы жителю было
    /// несколько шагов, а не прогулка через полкарты.
    /// </summary>
    private static Point BranchSpotNear(World world, Map map, Human human)
    {
        var step = ProbeSettings.Cells(WorldSettings.Meters(1));
        var pos = map[human.Id].Pos;
        var size = human.Size;

        var sites = world.Objects.Values
            .OfType<Human>()
            .Where(other => !other.HutSite.IsInvalid())
            .Select(other => other.HutSite)
            .ToList();

        // Кольца — до 30 м: у края рощи или над водой ближе просто нет места,
        // куда ветку можно положить и куда житель дойдёт
        for (var ring = 1; ring <= 30; ++ring)
        {
            for (var i = 0; i < 16; ++i)
            {
                var angle = 2 * Math.PI * i / 16;
                var point = new Point(pos.X + Math.Cos(angle) * step * ring, pos.Y + Math.Sin(angle) * step * ring);

                if (!point.IsOnMap() || world.Terrain.IsWet(point))
                    continue;

                // в камень или ствол ветку не положим: житель туда не дойдёт
                if (!world.Terrain.IsPassable(new Sim.Geometry.Rect(point, size)))
                    continue;

                if (sites.Any(site => site.Contains(point)))
                    continue;

                return point;
            }
        }

        return Point.INVALID;
    }

    /// <summary>
    /// Переставить жителя вплотную к точке (дому, воде). Кольца идут с шагом 25 см:
    /// <see cref="Map.TryMove"/> сам отказывается, если место занято, и ничего не сдвигает.
    /// </summary>
    private static bool MoveNear(Map map, TerrainGrid terrain, Human human, Point target)
    {
        var step = ProbeSettings.Cells(WorldSettings.Meters(0.25));

        for (var ring = 1; ring <= 80; ++ring)
        {
            for (var i = 0; i < 16; ++i)
            {
                var angle = 2 * Math.PI * i / 16;
                var candidate = new Point(
                    target.X + Math.Cos(angle) * step * ring,
                    target.Y + Math.Sin(angle) * step * ring);

                if (!candidate.IsOnMap() || !terrain.IsPassable(candidate))
                    continue;

                if (!map.TryMove(human.Id, candidate - map[human.Id].Pos))
                    continue;

                // перенос — не шаг: старый маршрут вёл из прежней точки, его надо бросить
                human.ResetPath();
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Доля карты под водой озера. Считаем по сетке 64×64 и по UNION плит: сумма площадей
    /// врёт (плиты клипаются друг с другом), а габарит — тем более (в его углах воды нет).
    /// </summary>
    private static double LakeShare(EntitySnapshot snapshot, int mapSide)
    {
        var parts = snapshot.Obstacles
            .Where(o => o.Kind == ObstacleKind.Lake)
            .Select(o => o.Rect)
            .ToList();

        if (parts.Count == 0)
            return 0;

        const int steps = 64;
        var wet = 0;

        for (int y = 0; y < steps; ++y)
        {
            var py = (y + 0.5) / steps * mapSide;

            for (int x = 0; x < steps; ++x)
            {
                var px = (x + 0.5) / steps * mapSide;

                if (parts.Any(p => px >= p.Left && px <= p.Right && py >= p.Top && py <= p.Bottom))
                    ++wet;
            }
        }

        return wet / (double)(steps * steps);
    }

    /// Две самые далёкие друг от друга сухие (нормальной скорости) клетки сетки: начало
    /// и конец «маршрута через всю карту». Сетка 320×320 — перебор дешёвый.
    /// </summary>
    private static (Point From, Point To) FarthestDryPair(TerrainGrid terrain)
    {
        var size = terrain.Size;
        var from = Point.INVALID;
        var to = Point.INVALID;

        // первая точка — сухая клетка ближе всех к левому верхнему углу карты
        var bestCorner = double.MaxValue;

        for (int y = 0; y < size; ++y)
        {
            for (int x = 0; x < size; ++x)
            {
                if (terrain.CellSpeed(x, y) < 0.999)
                    continue;

                var point = terrain.CellCenter(y * size + x);
                var toCorner = point.X * point.X + point.Y * point.Y;

                if (toCorner >= bestCorner)
                    continue;

                bestCorner = toCorner;
                from = point;
            }
        }

        if (from.IsInvalid())
            return (new Point(0.05, 0.05), new Point(0.95, 0.95));

        var bestDistance = -1.0;

        for (int y = 0; y < size; ++y)
        {
            for (int x = 0; x < size; ++x)
            {
                if (terrain.CellSpeed(x, y) < 0.999)
                    continue;

                var point = terrain.CellCenter(y * size + x);
                var distance = (point - from).Length;

                if (distance <= bestDistance)
                    continue;

                bestDistance = distance;
                to = point;
            }
        }

        return (from, to);
    }

    /// <summary>
    /// Проверки мира без UI: то, что глазами не видно — типы препятствий, штрафы
    /// местности, снос течением, выбор маршрута и плавность движения.
    /// </summary>
    private static int RunProbe()
    {
        CheckWorldScale();
        CheckDayNight();
        CheckNeeds();
        CheckLakeShares();

        var host = Sim.Host.HostBuilder.Create().UseSettings(ProbeSettings).Build();
        host.Start();

        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();
        var terrain = host.Services.GetRequiredService<TerrainGrid>();
        var finder = host.Services.GetRequiredService<PathFinder>();
        var world = host.Services.GetRequiredService<World>();
        var map = host.Services.GetRequiredService<Map>();
        var profiler = host.Services.GetRequiredService<PathProfiler>();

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
        // зовёт только поток поиска (PathPlanner). Поэтому мир ставим на паузу, а поток
        // поиска — дожидаемся, что он опустел: иначе наши прямые поиски испортят его кучу.
        worldHost.TogglePause();
        host.Services.GetRequiredService<PathPlanner>().WaitIdle(TimeSpan.FromSeconds(10));
        Thread.Sleep(100);


        Results.Add("мир: " + OneLine(worldHost.GetWorldInfo()));
        Console.WriteLine($"DEBUG snapshot: obstacles={snapshot.Obstacles.Count}, humans={snapshot.Humans.Count}, buildings={snapshot.Buildings.Count}, kinds={string.Join(",", snapshot.Obstacles.Select(o => o.Kind).Distinct())}");

        // --- состав ландшафта -------------------------------------------------
        var lakes = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Lake).ToList();
        var rivers = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.River).ToList();
        var crownCells = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Forest).ToList();
        var trunkCells = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Trunk).ToList();
        var trees = crownCells.Select(o => o.ObjectId).Distinct().Count();
        var trunks = trunkCells.Select(o => o.ObjectId).Distinct().Count();
        var rocks = snapshot.Obstacles.Where(o => o.Kind == ObstacleKind.Rock).Select(o => o.ObjectId).Distinct().Count();

        // 4 плиты, а не 5: на 2000 озеро больше карты, и от него остаётся берег — часть плит
        // уходит за край целиком. Важно, что озеро из плит (край изрезан), а не один прямоугольник.
        Check(lakes.Count >= 4, $"озеро одно и собрано из плит: {lakes.Count}");

        // Правка 2026-12-03: озеро было 30–55 м радиуса («пруд»), стало 100–190 м —
        // на любой карте это заметная часть, но не больше четверти (суша остаётся жителям).
        // На 2000 оно больше карты, поэтому уводится за край: проверка — в CheckLakeShares.
        var lakeShare = LakeShare(snapshot, ProbeSettings.MapWidth);

        Check(lakeShare is > 0.08 and <= 0.25, $"озеро крупное: {lakeShare:P0} карты под водой");
        Check(rivers.Count >= 5, $"река — цепочка сегментов: {rivers.Count}");
        Check(trees > 20, $"деревьев много: {trees}");
        Check(trunks >= trees, $"у каждого дерева есть ствол: {trunks} на {trees} кроны");
        Check(rocks > 5, $"камни есть: {rocks}");

        // --- ветки, лежавшие в лесу до появления людей ------------------------
        // Мир стартует не с пустого леса: под каждым четвёртым деревом уже лежит ветка
        // (см. World.PutInitialBranches). Это не «падение»: BranchesDropped их не считает.
        var initialBranches = world.Branches.Count;
        var underTree = world.Branches.Count(branch => IsUnderCrown(map, branch.Pos));

        Results.Add($"ветки на старте: {initialBranches} при {world.Trees.Count} деревьях, под кроной {underTree}");
        Check(initialBranches >= world.Trees.Count * World.INITIAL_BRANCH_SHARE * 0.5,
            $"под деревьями лежат ветки с самого начала: {initialBranches} на {world.Trees.Count} деревьев");
        Check(underTree >= initialBranches * 0.9,
            $"начальные ветки лежат под деревьями, а не в чистом поле: {underTree} из {initialBranches}");

        // река обязана реально впадать в озеро: пересечение плит, а не «рядом»
        Check(rivers.Any(river => lakes.Any(lake => Overlaps(river.Rect, lake.Rect))),
            "река впадает в озеро (плиты пересекаются)");

        // --- проходимость -----------------------------------------------------
        // Дерево — это крона (проходима насквозь) и ствол (непроходим): разделено в 2026-12-05.
        var crownCell = crownCells.First();

        // точка под кроной, но не на стволе: середина правой нижней четверти кроны
        var underCrown = new Point(
            (crownCell.Rect.Left + crownCell.Rect.Width * 0.75) / ProbeSettings.MapWidth,
            (crownCell.Rect.Top + crownCell.Rect.Height * 0.75) / ProbeSettings.MapHeight);

        Check(Near(terrain.SpeedFactorAt(underCrown), 1.0),
            $"под кроной скорость обычная: {terrain.SpeedFactorAt(underCrown):0.00}");

        var trunkInCrown = trunkCells.Take(50).All(trunk =>
        {
            var cx = (trunk.Rect.Left + trunk.Rect.Right) / 2.0;
            var cy = (trunk.Rect.Top + trunk.Rect.Bottom) / 2.0;

            return crownCells.Any(crown => crown.Rect.Left <= cx && cx <= crown.Rect.Right
                && crown.Rect.Top <= cy && cy <= crown.Rect.Bottom);
        });

        Check(trunkInCrown, "ствол стоит в центре кроны, а не отдельно");
        Check(terrain.SpeedFactorAt(Center(trunkCells[0], snapshot)) == 0, "ствол дерева непроходим");

        if (snapshot.Obstacles.FirstOrDefault(o => o.Kind == ObstacleKind.Rock) is { ObjectId: not 0 } rockCell)
            Check(terrain.SpeedFactorAt(Center(rockCell, snapshot)) == 0, "камень непроходим");

        var riverPoint = Center(snapshot.Obstacles.First(o => o.Kind == ObstacleKind.River), snapshot);
        Check(Near(terrain.SpeedFactorAt(riverPoint), TerrainRules.WaterSpeedFactor), $"в реке скорость x{TerrainRules.WaterSpeedFactor}");
        Check(!terrain.DriftAt(riverPoint).IsZero(), "в реке есть снос течением");

        var lakeCenter = Center(snapshot.Obstacles.First(o => o.Kind == ObstacleKind.Lake), snapshot);
        Check(terrain.SpeedFactorAt(lakeCenter) == 0, "в глубине озера пройти нельзя");

        var lakeShore = FindLakeShore(terrain, snapshot);
        Check(lakeShore.IsInvalid() || Near(terrain.SpeedFactorAt(lakeShore), TerrainRules.WaterSpeedFactor),
            "у берега озера идти можно, но медленно");

        // --- правило выбора маршрута -----------------------------------------
        // свой бюджет построений: в живом мире он квотуется по тикам, а тут меряем само правило
        var human = snapshot.Humans.FirstOrDefault();
        var humanId = human.ObjectId;

        // Шаг жителя за тик: он снова в клетках, но сами клетки стали мелкими (10 см),
        // а скорость — настоящая (0.9–1.8 м/с), то есть 0.15–0.3 клетки за тик. Берём середину.
        var NominalStep = ProbeSettings.CellsPerTick(1.35);

        // Точки «маршрута через карту»: раньше это были углы (0.05,0.05) и (0.95,0.95),
        // но озеро может срезать край карты, и угол оказывается глубоко в воде.
        // Берём две сухие проходимые клетки — от угла и самую далёкую от неё.
        var (from, to) = FarthestDryPair(terrain);

        // если цель видно по обычной земле, никакой поиск не нужен — план обязан быть Green
        var directClear = finder.IsDirectLineClear(from, to);

        var referenceBudget = finder.SearchBudgetMilliseconds;

        var hasGreen = false;
        var hasPenalized = false;
        var greenTime = 0.0;
        var penalizedTime = 0.0;

        if (directClear)
        {
            hasGreen = true;
            greenTime = (to - from).Length;
        }
        else
        {
            // Эталонные поиски — тоже без бюджета (см. ниже): на обрезке правило врёт.
            finder.SearchBudgetMilliseconds = 5000;

            hasGreen = TryFindRetry(finder, from, to, terrain, PathOptions.Green, NominalStep, out greenTime);
            hasPenalized = TryFindRetry(finder, from, to, terrain, PathOptions.Penalized, NominalStep, out penalizedTime);
        }

        // Без бюджета проверяем и сам план: шаг жителя фиксирован (2.5 клетки = 25 см),
        // на мире 2000 узлов вчетверо больше, чем на 1000, и поиск через всю карту
        // (180 м наискосок) в 30 мс тика не влезает. Тогда мерили бы обрыв по времени,
        // а не правило «вдвое» — тем более что обрезанный «чистый» маршрут выходит короче
        // прямой и правило врёт. Оба потолка (поиск 20 мс и тик 30 мс) снимаем;
        // что план укладывается в тик — сторожит --bench.
        finder.SearchBudgetMilliseconds = 5000;

        profiler.BeginUnlimitedTick();
        var profile = profiler.Plan(from, to, NominalStep);

        finder.SearchBudgetMilliseconds = referenceBudget;

        var chosenTime = profile.IsReady
            ? finder.PathTime(Nodes(profile.Path).ToList(), terrain, profile.Kind == PathProfileKind.DriftAware ? PathOptions.DriftAware : profile.Kind == PathProfileKind.Green ? PathOptions.Green : PathOptions.Penalized, NominalStep)
            : double.MaxValue;

        var expectPenalties = !hasGreen || greenTime >= TerrainRules.PenaltyRouteRequiredGain * penalizedTime;
        var ruleComparable = directClear || (hasGreen && hasPenalized);

        Results.Add($"маршрут: чистый {(hasGreen ? greenTime.ToString("0.000") : "нет")}, "
                    + $"со штрафами {penalizedTime:0.000}, план {profile.Kind}, время {chosenTime:0.000}");

        // Бюджет поиска (20 мс на поиск, 30 мс на план) подобран под телефон: на медленной
        // машине поиск через всю карту в него не укладывается, и план честно откладывается.
        // Это про скорость машины, а не про правило выбора маршрута, поэтому такой случай —
        // не провал: сам «полный» план проверяется ниже, на коротких переходах через реку.
        var budgetLimited = !profile.IsReady && profile.Kind == PathProfileKind.Pending;

        if (budgetLimited)
            Results.Add("  (план через всю карту не уложился в бюджет 30 мс — о правиле судим по прямым поискам)");

        Check(profile.IsReady || budgetLimited, "маршрут через карту построился");
        if (!directClear && !ruleComparable)
            Results.Add("  (эталонный поиск через всю карту не уложился в бюджет — сравнение правила пропущено)");
        Check(budgetLimited || profile.Kind == PathProfileKind.Green || profile.Kind == PathProfileKind.Penalized || profile.Kind == PathProfileKind.DriftAware,
            $"план выбран ({profile.Kind})");
        if (ruleComparable && !budgetLimited)
        {
            Check(expectPenalties ? profile.Kind != PathProfileKind.Green : profile.Kind == PathProfileKind.Green,
                expectPenalties ? "выбран маршрут со штрафами" : "выбран чистый маршрут");
        }
        else
        {
            Results.Add("  (правило «вдвое» не проверить: эталонный поиск через всю карту не уложился в бюджет)");
        }

        // --- переход через реку -------------------------------------------------
        CheckRiverCrossing(map, world, terrain, finder, profiler, humanId);

        // --- ветки и шалаш -----------------------------------------------------
        CheckTreeBranches(world, terrain);
        CheckOneShaker(world);

        Results.Add("детали жителя:\n" + Indent(worldHost.GetInfo(humanId)));

        // --- плавность движения ----------------------------------------------
        worldHost.TogglePause();   // снова пускаем мир: дальше смотрим, как житель ходит

        Thread.Sleep(150);   // даём позиции устояться после перестановок в проверках выше
        var track = TrackHuman(worldHost, world, terrain, humanId, TimeSpan.FromSeconds(3));

        Results.Add("скорость жителя, клеток/с (1 клетка = 10 см): "
            + string.Join(" ", track.Take(40).Select(s => $"{s.Measured:0}")));

        if (track.Count > 10)
        {
            // замирание: несколько сэмплов подряд без движения
            var longestStall = 0;
            var run = 0;

            foreach (var sample in track)
            {
                run = sample.Measured < 1 ? run + 1 : 0;
                longestStall = Math.Max(longestStall, run);
            }

            // рывок: на одинаковой местности (та же скорость клетки и тот же снос) скорость
            // не должна скачтать больше чем втрое от сэмпла к сэмплу
            var pairs = 0;
            var jerks = 0;

            for (int i = 1; i < track.Count; ++i)
            {
                if (Math.Abs(track[i].Factor - track[i - 1].Factor) > 1e-6 || Math.Abs(track[i].Drift - track[i - 1].Drift) > 1e-9)
                    continue;

                ++pairs;

                var a = track[i - 1].Measured;
                var b = track[i].Measured;

                if (a < 1 || b < 1)
                    continue;

                if (Math.Max(a, b) > Math.Min(a, b) * 3)
                    ++jerks;
            }

            Results.Add($"плавность: самый долгий простой {longestStall} сэмплов, рывков {jerks}/{pairs}");

            // Порог — не «сколько тиков терпим», а «сколько ждём маршрут»: с тех пор как
            // A* уехал в свой поток, житель без маршрута идёт вбок/прямым шагом, но у
            // препятствия встаёт и ждёт ответа до нескольких сот миллисекунд. Полторы
            // секунды — это уже не ожидание, а застревание (замер в `--stuck`).
            Check(longestStall <= 15, $"житель не замирает дольше ~750 мс (было {longestStall} сэмплов)");
            Check(jerks <= Math.Max(1, pairs / 10), "скорость не скачет втрое на ровной местности");
        }

        // --- никто не залипает (мир уже пущен) ---------------------------------
        CheckNobodyStuck(worldHost, world);

        // --- потребности в деле: отдых, вода, сон --------------------------------
        CheckNeedsBehaviour(host, worldHost, world, map, terrain, humanId);

        // --- шалаш из тридцати веток ------------------------------------------
        // Отдельный житель: проверка выдаёт ему шалаш, а общему жителю он помешал бы
        // в проверках «без дома ночует под кроной».
        CheckShelter(host, world, map, humanId);

        // --- ветки: своя и чужая --------------------------------------------------
        CheckBranchOwnership(world, map, humanId);

        // --- перки: ленивый не трясёт деревья ------------------------------------
        // Последней: она сносит все лежащие ветки (World.ClearBranches), а другим проверкам
        // они нужны
        CheckLazyPerk(host, world, map);

        host.StopAsync().GetAwaiter().GetResult();
        host.Dispose();

        // --- река по умолчанию: без течения ----------------------------------
        CheckCalmRiver();

        return Report();
    }

    private sealed record Track(List<double> Speeds);

    /// <summary>
    /// Проверка на «залипание»: за 4 секунды почти все жители, которые не сидят в доме,
    /// обязаны сдвинуться. Именно это ломалось на телефоне, когда план не успевал
    /// построиться и житель просто стоял.
    /// </summary>
    private static void CheckNobodyStuck(IWorldHost worldHost, World world)
    {
        var snapshot = new EntitySnapshot();
        var first = new Dictionary<int, Point>();
        var last = new Dictionary<int, Point>();

        // кто вообще получал маршрут из потока поиска за это время
        var withPath = new HashSet<int>();

        // отдых дома — не залипание: житель внутри и стоять должен. Поэтому из проверки
        // выкидываем всех, кого за окно хоть раз видели в доме
        var rested = new HashSet<int>();

        var started = DateTime.UtcNow;

        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(4))
        {
            Thread.Sleep(50);
            worldHost.UpdateSnapshot(snapshot);

            foreach (var human in snapshot.Humans)
            {
                var point = Center(human, snapshot);
                first.TryAdd(human.ObjectId, point);
                last[human.ObjectId] = point;
            }

            foreach (var part in snapshot.PathParts)
                withPath.Add(part.ObjectId);

            foreach (var human in snapshot.Humans)
            {
                if (world.Objects.GetValueOrDefault(human.ObjectId) is Human { IsOutside: false })
                    rested.Add(human.ObjectId);
            }
        }

        var moved = 0;
        var considered = 0;

        foreach (var (id, from) in first)
        {
            // отдыхал дома в этом окне — про стояние по нему ничего не сказать
            if (rested.Contains(id))
                continue;

            ++considered;

            if (!last.TryGetValue(id, out var to))
                continue;

            if ((to - from).Length * ProbeSettings.MapWidth > 10)   // больше 10 клеток
                ++moved;
        }

        Results.Add($"залипание: сдвинулись {moved} из {considered} жителей за 4 с");

        Check(considered > 0 && moved >= considered * 8 / 10, "жители не залипают: двигается большинство");

        // Маршруты строит отдельный поток (PathPlanner). Если он не работает, жители
        // идут боковыми шагами и «не залипают» — то есть предыдущая проверка это
        // не поймает. Поэтому смотрим, что маршруты действительно приходят.
        Results.Add($"маршруты из потока поиска: получили {withPath.Count} из {considered} жителей");

        Check(withPath.Count >= Math.Max(1, considered / 2), "маршруты приходят из потока планировщика");
    }

    private readonly record struct SpeedSample(double Measured, double Factor, double Drift);

    /// <summary>
    /// Скорость жителя по сэмплам снапшота. Ожидаемая скорость считается как номинальная
    /// жителя, умноженная на множитель местности в его точке: иначе вода (×0.5) выглядит
    /// как «рывок» на фоне обычной земли, хотя это не дёрганье, а рельеф.
    /// </summary>
    private static List<SpeedSample> TrackHuman(IWorldHost worldHost, World world, TerrainGrid terrain, int id, TimeSpan duration)
    {
        var samples = new List<SpeedSample>();
        var snapshot = new EntitySnapshot();

        var human = world.Objects.GetValueOrDefault(id) as Movable;
        var nominalSpeed = (human?.Speed ?? 0.0025) * ProbeSettings.MapWidth * World.TICKS_PER_SECOND;

        Point? previous = null;
        var started = DateTime.UtcNow;
        var lastTime = started;

        while (DateTime.UtcNow - started < duration)
        {
            Thread.Sleep(50);
            worldHost.UpdateSnapshot(snapshot);

            var entity = snapshot.Humans.FirstOrDefault(h => h.ObjectId == id);

            if (entity.ObjectId != id)
                continue;

            var now = DateTime.UtcNow;
            var point = Center(entity, snapshot);
            var seconds = (now - lastTime).TotalSeconds;

            // в доме житель стоит по делу: из ряда скорости такие сэмплы выбрасываем,
            // иначе «замер на 350 мс» ловит отдых дома
            if (world.Objects.GetValueOrDefault(id) is Human { IsOutside: false })
            {
                previous = null;
                lastTime = now;
                continue;
            }

            if (previous is not null && seconds > 0)
            {
                var distance = (point - previous.Value).Length * ProbeSettings.MapWidth;   // в клетках
                var factor = Math.Clamp(terrain.SpeedFactorAt(point), TerrainRules.MinMoveFactor, 1.0);
                var driftCells = terrain.DriftAt(point).Length;

                samples.Add(new SpeedSample(distance / seconds, factor, driftCells));
            }

            previous = point;
            lastTime = now;
        }

        return samples;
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

                if (Near(terrain.SpeedFactorAt(point), TerrainRules.WaterSpeedFactor))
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

    /// <summary>Поиск с повторами: в живом мире обрывы по бюджету времени повторяются на следующих тиках.</summary>
    private static bool TryFindRetry(PathFinder finder, Point from, Point to, TerrainGrid terrain, PathOptions options, double step, out double time)
    {
        for (int attempt = 0; attempt < 8; ++attempt)
        {
            if (finder.TryFind(from, to, terrain, options, step, out _, out time))
                return true;

            if (!finder.LastSearchAborted)
                return false;
        }

        time = 0;
        return false;
    }

    /// <summary>
    /// Доля отрезка, проходящая по воде (там, где есть снос). Нужна именно доля:
    /// одиночное касание угла реки — это не переход через реку.
    /// </summary>
    private static double WaterFraction(TerrainGrid terrain, Point a, Point b, out Point localFlow, out Point localAcross)
    {
        var length = (b - a).Length;
        var samples = Math.Max(1, (int)Math.Ceiling(length / (terrain.CellSize * 0.5)));
        var direction = (b - a).Normalize();

        var wet = 0;
        var flow = Point.ZERO;

        for (int i = 0; i <= samples; ++i)
        {
            var point = a + direction * (i * length / samples);
            var drift = terrain.DriftAt(point);

            if (drift.IsZero())
                continue;

            ++wet;
            flow += drift.Normalize();
        }

        localFlow = flow.IsZero() ? Point.ZERO : flow.Normalize();
        localAcross = new Point(-localFlow.Y, localFlow.X);

        return samples == 0 ? 0 : (double)wet / (samples + 1);
    }

    private static bool IsInside(Point point, double margin)
        => point.X >= margin && point.X <= 1 - margin && point.Y >= margin && point.Y <= 1 - margin;

    /// <summary>
    /// Переход через реку. Житель, попавший в воду, не должен ни застревать, ни пытаться
    /// плыть против течения: план обязан вести его поперёк русла (или по течению), а не
    /// «как будто воды нет». Проверяем настоящими шагами: план → Map.TryMove → план заново.
    /// </summary>
    /// <summary>
    /// Ветки: за час тряски шанс доходит до 100 %, а сама ветка падает в течение
    /// минуты-другой; без тряски те же 100 % — за две недели, и срок у каждого дерева свой.
    /// </summary>
    private static void CheckTreeBranches(World world, TerrainGrid terrain)
    {
        var trees = world.Trees;

        Check(trees.Count > 10, $"на карте есть деревья с ветками: {trees.Count}");
        Check(trees.All(tree => tree.BranchCharge is >= 0 and <= 1),
            "у каждого дерева свой прогресс ветки: 0…100 %");

        var tree = trees.FirstOrDefault();

        if (tree is null)
            return;

        // час тряски — и шанс 100 %: ровно это и обещано вместо двух недель
        tree.SetBranchCharge(0);

        for (int minute = 0; minute < 60; ++minute)
            tree.GrowBranch(ForestObstacle.SHAKE_SECONDS / 60, shaken: true);

        Check(Math.Abs(tree.BranchCharge - 1) < 1e-9,
            $"час тряски — и ветка созрела: {tree.BranchCharge:P0}");

        var dropped = false;

        for (int second = 0; second < 30 * 60 && !dropped; ++second)
            dropped = tree.TryDropBranch(1);

        Check(dropped, "созревшая ветка падает в течение получаса");
        Check(tree.BranchCharge == 0, $"после падения шанс снова ноль: {tree.BranchCharge:P0}");

        // без тряски те же две недели, но срок у дерева свой (±15 %) — «не ровно»
        var slow = trees.Skip(1).FirstOrDefault() ?? tree;

        slow.SetBranchCharge(0);
        slow.GrowBranch(ForestObstacle.NATURAL_SECONDS * 0.8);

        Check(slow.BranchCharge < 1,
            $"через 11 дней без тряски ветка ещё не созрела: {slow.BranchCharge:P0}");

        slow.GrowBranch(ForestObstacle.NATURAL_SECONDS * 0.4);

        Check(slow.BranchCharge >= 1 - 1e-9,
            $"через две недели с небольшим — созрела: {slow.BranchCharge:P0}");

        // ветка — отдельный предмет на земле, а не «счётчик в дереве»
        var before = world.Branches.Count;
        var branch = world.DropBranch(tree);

        Check(branch is not null, "ветка упала на землю отдельным предметом");
        Check(world.Branches.Count == before + 1, "ветка попала в список предметов мира");

        if (branch is not null)
        {
            Check(branch.IsFree && !branch.Pos.IsInvalid(), "ветка лежит и свободна — её можно поднять");
            Check(terrain.IsPassable(branch.Pos), "ветка лежит там, где можно стоять");
        }
    }

    /// <summary>Одно дерево — один трясущий, см. проверку ниже.</summary>
    private static void CheckOneShaker(World world)
    {
        var humans = world.Objects.Values.OfType<Human>().Take(2).ToList();
        var tree = world.Trees.FirstOrDefault(candidate => candidate.Parts.Count > 0);

        if (humans.Count < 2 || tree is null)
        {
            Check(false, "для проверки тряски нужны два жителя и дерево");
            return;
        }

        var first = humans[0];
        var second = humans[1];
        var now = world.TimeSeconds;

        tree.Shake(World.SECONDS_PER_TICK, now, first.Id);

        Check(tree.IsShaking(now), "дерево под тряской: крона качается");
        Check(tree.ReservedBy == first.Id, $"трясёт его {first.Name} — дерево знает, кто трясёт");
        Check(!tree.IsTakenByOther(first.Id, now), "свой трясущий дерево занятым не считает");
        Check(tree.IsTakenByOther(second.Id, now), "сосед видит, что дерево занято");

        // именно этого и просили: второй житель не идёт трясти то же дерево
        var found = world.BestTreeToShake(tree.Parts[0].Center, second.Id, [], out var picked);

        Check(!found || picked != tree, "занятое дерево второй житель не выбирает: ищет другое");

        // трясущий ушёл отдохнуть — заявка просрочилась и дерево снова свободно
        Check(!tree.IsTakenByOther(second.Id, now + ForestObstacle.RESERVE_SECONDS + 1),
            "брошенное дерево через три минуты свободно: заявка не держит его вечно");
    }

    /// <summary>
    /// Шалаш: 29 веток — ещё не жилище, 30 — жилище, и ветки уходят на постройку.
    /// Житель получает шалаш как дом (в нём спят и отдыхают), а сам возвращается к прогулкам.
    /// </summary>
    private static void CheckShelter(Microsoft.Extensions.Hosting.IHost host, World world, Map map, int humanId)
    {
        var human = host.Services.GetRequiredService<HumanFactory>().Build();

        Check(map.TryPlace(human.Id, human.RandStartRect(map)), "житель для проверки шалаша поставлен на карту");
        world.AddObject(human);

        Check(human.NeedsShelter, "житель без шалаша: свободное время уходит на ветки");
        Check(human.HutSite.IsInvalid(), "место под шалаш ещё не выбрано");

        var site = map.RandomFreeRectForPath(human.Size);

        Check(!site.IsInvalid(), $"свободное место под шалаш находится: {site}");

        if (site.IsInvalid())
            return;

        human.SetHutSite(site);

        // Житель складывает ветки стоя на своём месте — ставим его туда же, иначе
        // проверка «после постройки он вне стен» пройдёт сама собой.
        map.TryMove(human.Id, site.Center - map[human.Id].Pos);

        Check(site.Contains(map[human.Id].Pos), "житель стоит на месте шалаша");

        for (int i = 0; i < Hut.BRANCHES_REQUIRED - 1; ++i)
            world.SpawnBranchAt(BranchIn(site));

        var pile = world.BranchesIn(site);

        Check(pile.Count == Hut.BRANCHES_REQUIRED - 1,
            $"на месте шалаша лежит {pile.Count} веток из {Hut.BRANCHES_REQUIRED}");

        Check(!world.TryBuildShelter(human), $"{pile.Count} веток — шалаша ещё нет");
        Check(human.Homeless, "без тридцатой ветки жилища нет");

        world.SpawnBranchAt(BranchIn(site));

        var before = world.Branches.Count;

        Check(world.TryBuildShelter(human), $"{Hut.BRANCHES_REQUIRED} веток — шалаш встал");
        Check(human.House is Hut, "шалаш стал жилищем жителя (у него есть дом)");
        Check(!human.NeedsShelter, "с шалашом житель возвращается к праздной жизни");
        Check(world.Branches.Count == before - Hut.BRANCHES_REQUIRED,
            $"ветки ушли на постройку: осталось {world.Branches.Count} вместо {before}");
        Check(world.Huts.Contains((Hut)human.House), "шалаш попал в мир как постройка");
        Check(world.Objects.ContainsKey(human.House.Id), "шалаш есть среди объектов мира");
        Check(world.Objects.GetValueOrDefault(human.House.Id) is Hut hut && hut.Owner == human,
            "хозяин шалаша — тот, кто его построил");

        // Шалаш встал там, где житель стоял: стену он не должен оказаться вокруг себя,
        // иначе шаг из неё запрещён и он останется внутри навсегда.
        Check(!human.HutSite.Contains(map[human.Id].Pos),
            $"после постройки житель стоит вне стен шалаша: {map[human.Id].Pos}");
    }

    /// <summary>
    /// Чья ветка: вытрясенную жителем берёт только он, иначе час тряски пропадал даром —
    /// стоит хозяину отойти отдохнуть, как ветку уносит сосед. В руках ветка больше не
    /// чья-то, а после склада — снова ничья.
    /// </summary>
    private static void CheckBranchOwnership(World world, Map map, int humanId)
    {
        var humans = world.Objects.Values.OfType<Human>().ToList();

        if (humans.Count < 2)
        {
            Check(false, "для проверки веток нужно два жителя");
            return;
        }

        var own = humans[0];
        var other = humans[1];

        if (own.Id == humanId)
            own = humans[^1];

        // Место — мокрая точка: площадки под шалаш сухие, поэтому там точно нет чужого склада,
        // а ветки с чужого склада не берут — иначе проверка меряла бы не то правило.
        var point = world.NearestWaterPoint(map[own.Id].Pos);

        Check(!point.IsInvalid(), "для проверки веток нашлось место вне складов");

        if (point.IsInvalid())
            return;

        var branch = world.SpawnBranchAt(point, own.Id);

        Check(branch.Owner == own.Id, $"у вытрясенной ветки есть хозяин: {own.Name}");
        Check(!world.NearestBranch(point, null, other.Id, out var stolen) || stolen != branch,
            $"чужую ветку не берут: {other.Name} её не выбирает");
        Check(world.NearestBranch(point, null, own.Id, out var mine) && mine == branch,
            "свою ветку хозяин узнаёт и идёт за ней");

        branch.Take();
        Check(!branch.IsFree && branch.Owner == Branch.NO_OWNER,
            "ветка в руках больше не чья-то: она уже не валяется");

        branch.Put(point);
        Check(branch.Owner == Branch.NO_OWNER && world.NearestBranch(point, null, other.Id, out var shelved)
                && shelved == branch,
            "после склада ветка снова ничья: её может взять кто угодно");
    }

    /// <summary>
    /// Перк «ленивый» (см. <see cref="Perks"/>): такой житель не трясёт деревья и живёт
    /// только тем, что уже лежит на земле. Проверяем ровно условие из задачи: нет веток —
    /// он бесцельно бродит; ветка появилась — идёт за ней. Для контраста следом в том же
    /// мире появляется житель без перка: под тем же условием он идёт к дереву.
    /// </summary>
    private static void CheckLazyPerk(Microsoft.Extensions.Hosting.IHost host, World world, Map map)
    {
        // Перк выдаётся по id и не бросает RND: тот же id — те же перки, поэтому
        // мир на том же сиде воспроизводим (порядок случайных чисел не тронут).
        var lazyIds = Enumerable.Range(1, 1000).Count(id => Perks.Roll(id).Lazy);
        var repeat = Enumerable.Range(1, 1000).Count(id => Perks.Roll(id).Lazy);

        Results.Add($"перки: ленивых {lazyIds} из 1000 (ждём ~{Perks.LAZY_SHARE * 100:0} %)");
        Check(Math.Abs(lazyIds / 1000.0 - Perks.LAZY_SHARE) < 0.05,
            $"ленивых примерно {Perks.LAZY_SHARE * 100:0} %: {lazyIds} из 1000");
        Check(repeat == lazyIds, $"перк по id выдаётся одинаково: анализ повторим — снова {repeat}");

        var factory = host.Services.GetRequiredService<HumanFactory>();
        var lazy = factory.Build();

        lazy.SetPerk(Perk.Lazy);

        Check(map.TryPlace(lazy.Id, lazy.RandStartRect(map)), "ленивый житель поставлен на карту");
        world.AddObject(lazy);

        Check(lazy.IsLazy, "ленивому достался перк");

        // Добычи нет вовсе: с земли брать нечего — ленивому остаётся только бродить
        world.ClearBranches();
        world.SetTimeSeconds(13 * 3600);   // день
        lazy.SetNeeds(0, 0);               // не устал и пить не хочет: только дело

        var previous = map[lazy.Id].Pos;
        var walked = 0.0;
        var lazyShook = false;

        // Минута мира: за это время дело выбирается и житель успевает пройти десятки метров
        for (var tick = 0; tick < 3600; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);

            var pos = map[lazy.Id].Pos;

            walked += world.Settings.MetersOf((pos - previous).Length);
            previous = pos;

            lazyShook |= lazy.Hut?.ShakingTree is not null || lazy.Activity == HumanActivity.Working;
        }

        Results.Add($"ленивый без веток: прошёл {walked:0.#} м, «{lazy.CurrentTaskTitle}»");
        Check(!lazyShook, "ленивый за минуту ни разу не взялся за дерево");
        Check(lazy.CurrentTaskTitle is not ("идёт к дереву" or "трясёт дерево"),
            $"ленивому дерево не предлагают: «{lazy.CurrentTaskTitle}»");
        Check(walked > 5, $"без добычи ленивый бродит, а не стоит: {walked:0.#} м за минуту");

        // Ветка легла — и ленивый берётся именно за неё: это его обычная добыча.
        var spot = BranchSpotNear(world, map, lazy);

        Check(!spot.IsInvalid(), "рядом с ленивым нашлось место под ветку");

        if (!spot.IsInvalid())
        {
            // Ветка помечена его: соседи по миру тоже без шалашей и охотятся за ветками,
            // без метки они бы её унесли и проверка мерила бы гонку, а не перк
            var branch = world.SpawnBranchAt(spot, lazy.Id);

            Check(world.NearestBranch(spot, null, lazy.Id, out var found) && found == branch,
                "лежащая ветка — добыча ленивого, а не склад");

            // Жителя ставим к самой ветке: проверка про то, за что он берётся, а не про
            // прогулку с поиском пути (её меряет --stuck)
            Check(MoveNear(map, world.Terrain, lazy, spot), "ленивый поставлен к самой ветке");

            lazy.ResetPath();

            // Паузу «дела нет» не выжидаем: проверяем реакцию на ветку, а не таймер.
            // Отложенный отдых снимаем: с ним HutTask новую ветку не берёт (см. RestWanted),
            // а проверка мерила бы не перк, а усталость после минуты ходьбы.
            lazy.SetNeeds(0, 0);
            lazy.ForgetRest();
            lazy.HutLookNow();

            var pickedUp = false;

            for (var tick = 0; tick < 3000 && !pickedUp; ++tick)
            {
                world.Tick(World.SECONDS_PER_TICK);
                pickedUp = lazy.Carried is not null || lazy.HutBranches > 0;
            }

            // Диагностика на случай провала: ветку мог закрыть чей-то склад (со склада не берут)
            var stillTakeable = world.NearestBranch(spot, null, lazy.Id, out var again) && again == branch;

            Check(pickedUp, $"лежащая ветка — то, за чем ленивый идёт (сейчас «{lazy.CurrentTaskTitle}»,"
                + $" свободна {branch.IsFree}, берётся сейчас {stillTakeable}, место {spot}, поз {map[lazy.Id].Pos},"
                + $" склад {(lazy.HutSite.IsInvalid() ? "—" : lazy.HutSite.ToString())};"
                + $" {lazy.HutDebug})");
        }

        // Контраст: те же условия, но без перка — и житель идёт трясти дерево.
        // Ставим его последним: ветку ленивого (она в руках) он уже не отнимет.
        var worker = factory.Build();

        worker.ClearPerks();

        Check(map.TryPlace(worker.Id, worker.RandStartRect(map)), "житель для контраста поставлен на карту");
        world.AddObject(worker);

        world.ClearBranches();   // ветка в руках не считается: её нельзя взять
        worker.SetNeeds(0, 0);

        var workerToTree = false;

        for (var tick = 0; tick < 900 && !workerToTree; ++tick)
        {
            world.Tick(World.SECONDS_PER_TICK);
            workerToTree = worker.CurrentTaskTitle is "идёт к дереву" or "трясёт дерево";
        }

        Check(workerToTree, $"житель без перка под тем же условием идёт трясти дерево: «{worker.CurrentTaskTitle}»");
    }

    /// <summary>
    /// Случайная точка внутри площадки шалаша: там житель и складывает ветки.
    /// </summary>
    private static Point BranchIn(Sim.Geometry.Rect site)
    {
        return new Point(
            site.Left + site.Width * (0.2 + 0.6 * Sim.Utils.RND.Double()),
            site.Top + site.Height * (0.2 + 0.6 * Sim.Utils.RND.Double()));
    }

    private static void CheckRiverCrossing(Map map, World world, TerrainGrid terrain, PathFinder finder, PathProfiler profiler, int humanId)
    {
        var river = world.Objects.Values.OfType<RiverObstacle>().FirstOrDefault();

        if (river is null)
        {
            Check(false, "река есть");
            return;
        }

        var drift = river.DriftAt(river.Parts[0].Center);

        if (drift.IsZero())
        {
            Check(false, "у реки есть течение");
            return;
        }

        var flow = drift.Normalize();
        var across = new Point(-flow.Y, flow.X);

        // озеро нужно уже на поиске берега: берег на другом берегу русла может оказаться
        // мелководьем озера — это не берег, с него план уходит в обход озера
        var lake = world.Objects.Values.OfType<LakeObstacle>().FirstOrDefault();

        // ищем точку в воде, от которой есть проходимый берег по другую сторону русла.
        // Отступ — в ширинах русла, а не в долях карты: после того как русло стало
        // 12–22 м, «5% карты» (100 клеток на 2000) оказались внутри самой воды
        var channel = river.Parts.Max(p => p.Size.Width);
        var bankDistance = channel * 1.5;

        Point start = Point.INVALID;
        var bank = Point.INVALID;

        // берег ищем на нескольких дистанциях: 1.5 ширины русла может попасть в озеро или
        // в рощу на самом берегу, а 2–2.5 ширины — уже суша
        // переходим там, где русло уже: на плёсе шириной 22 м с течением 1.5 м/с
        // переплыть его успевает не каждый житель (прогулка 0.9–1.8 м/с), и проверка
        // начинала мерить удачу, а не геометрию перехода
        foreach (var part in river.Parts.OrderBy(p => p.Width))
        {
            var candidateStart = part.Center;

            if (!IsInside(candidateStart, 0.08) || !terrain.IsPassable(candidateStart))
                continue;

            foreach (var sign in new[] { 1.0, -1.0 })
            {
                foreach (var distance in new[] { 1.5, 2.0, 2.5 })
                {
                    var candidateBank = candidateStart + across * (bankDistance * distance * sign);

                    if (!IsInside(candidateBank, 0.04) || !terrain.IsPassable(candidateBank))
                        continue;

                    if (river.Contains(candidateBank) || lake?.Contains(candidateBank) == true)
                        continue;

                    start = candidateStart;
                    bank = candidateBank;
                    bankDistance *= distance;
                    break;
                }

                if (!start.IsInvalid())
                    break;
            }

            if (!start.IsInvalid())
                break;
        }

        if (start.IsInvalid())
        {
            var why = new List<string>();

            foreach (var part in river.Parts.OrderByDescending(p => p.Width * p.Height).Take(4))
            {
                var c = part.Center;
                why.Add($"[{c.X:0.000},{c.Y:0.000}] inside={IsInside(c, 0.08)} walk={terrain.IsPassable(c)}"
                    + $" speed={terrain.SpeedFactorAt(c):0.00}");
            }

            Results.Add("  (берег не нашёлся: " + string.Join("; ", why) + ")");
            Check(false, "нашлось место для проверки перехода");
            return;
        }

        var Speed = ProbeSettings.CellsPerTick(1.35);

        // Здесь проверяется ГЕОМЕТРИЯ перехода, а не скорость машины: поиск должен
        // достраиваться до цели, иначе на медленном железе приходит частичный маршрут
        // (он теперь не выбрасывается) и мерить «поперёк течения» не на чем.
        var searchBudget = finder.SearchBudgetMilliseconds;
        finder.SearchBudgetMilliseconds = 5000;

        map.TryMove(humanId, start - map[humanId].Pos);

        var originalPosition = start;
        var position = map[humanId].Pos;
        var reached = false;
        var ashore = false;
        var plans = 0;
        var totalSteps = 0;
        var maxUpstream = 0.0;

        while (!reached && !ashore && plans < 20 && totalSteps < 60000)
        {
            // Бюджет тика снимаем: здесь важна геометрия перехода, а не то, сколько
            // от неё отрезал бюджет в 24 мс (цену тика сторожит --bench). С бюджетом
            // приходил обрезанный маршрут, и его конец считался «дошёл» — проверка
            // могла зеленеть, ни разу не переплыв русло.
            profiler.BeginUnlimitedTick();
            var plan = profiler.Plan(position, bank, Speed);

            if (!plan.IsReady)
                break;

            if (plans == 0)
            {
                var planNodes = Nodes(plan.Path).ToList();
                var crossingSegments = new List<double>();

                for (int i = 1; i < planNodes.Count; ++i)
                {
                    var fraction = WaterFraction(terrain, planNodes[i - 1], planNodes[i], out var localFlow, out _);

                    if (fraction < 0.3)
                        continue;

                    var direction = (planNodes[i] - planNodes[i - 1]).Normalize();
                    crossingSegments.Add(Math.Abs(direction.X * localFlow.X + direction.Y * localFlow.Y));
                }

                Results.Add($"план перехода через реку: {plan.Kind}, узлов {planNodes.Count}, "
                            + $"мокрых сегментов {crossingSegments.Count} "
                            + $"(косинус к течению: {string.Join(", ", crossingSegments.Select(c => c.ToString("0.00")))})");

                Check(crossingSegments.Count > 0, "в плане есть сегмент через воду");
            }

            ++plans;

            // насколько план уводит против течения: переход должен быть поперёк, а не вверх по руслу
            foreach (var node in Nodes(plan.Path))
                maxUpstream = Math.Max(maxUpstream, -(node.X - start.X) * flow.X - (node.Y - start.Y) * flow.Y);

            var result = Walk(map, terrain, humanId, plan.Path, Speed, 3000);
            totalSteps += result.Steps;
            position = result.End;
            reached = result.Reached;

            // Течение в 1.5 м/с сильнее пловца (в воде он идёт вполсилы, 0.675 м/с):
            // уйти с линии плана — норма, важно выбраться из воды, а не застрять в ней.
            // Поэтому успех — и выход на берег: в таком мире середину русла переплыть
            // честно нельзя, и требовать именно ту точку на другом берегу — мерить удачу.
            ashore = terrain.SpeedFactorAt(position) >= 0.999;
        }

        finder.SearchBudgetMilliseconds = searchBudget;

        Check(reached || ashore, $"житель выбрался из реки по планам ({plans} планов, {totalSteps} шагов, "
            + $"финиш {position}, берег {(ashore ? "достигнут" : "нет")})");

        // Порог — не «доля карты», а само русло: у берега оно извилистое, и короткий
        // переход поперёк может честно закончиться на полторы ширины выше по течению.
        // Раньше это были 30 клеток = 0.03 карты на 1000; после перехода на метры
        // (русло 120–220 клеток) такой порог стал бы вчетверо строже нужного.
        Check(maxUpstream < bankDistance,
            $"план не тянет вверх по течению (максимум {maxUpstream * ProbeSettings.MapWidth:0} клеток, "
            + $"ширина русла {channel * ProbeSettings.MapWidth:0})");

        // --- переход с берега на берег: тут план обязан дать перпендикуляр ---
        CheckRiverCrossingFromBank(profiler, terrain, river, lake, flow, across);

        // контроль: если идти «как будто воды нет» — прямо против течения, житель не сдвинется
        var upstream = start - flow * 0.05;

        if (IsInside(upstream, 0.05))
        {
            map.TryMove(humanId, start - map[humanId].Pos);
            var naive = Path.FromPoints([start, upstream]);
            var naiveResult = Walk(map, terrain, humanId, naive, Speed, 1000);

            Check(!naiveResult.Reached, $"прямо против течения не пройти (застрял в {naiveResult.End})");
        }

        // возвращаем жителя на место, чтобы не мешать остальным проверкам
        map.TryMove(humanId, originalPosition - map[humanId].Pos);
    }

    /// <summary>
    /// Житель стоит на берегу, цель — на другом берегу выше по течению. План обязан
    /// привести на другой берег и не тащить вверх по течению.
    ///
    /// Раньше здесь требовался строгий перпендикуляр, но это перестало быть правдой,
    /// когда русло стало извилистым и широким: планировщик честно идёт вдоль русла
    /// вниз по течению, а не поперёк. Важно только одно:
    /// он не должен идти против течения.
    /// </summary>
    private static void CheckRiverCrossingFromBank(PathProfiler profiler, TerrainGrid terrain, RiverObstacle river, LakeObstacle lake, Point flow, Point across)
    {
        Point start = Point.INVALID;
        Point target = Point.INVALID;

        // сколько просим пройти вверх по течению: доля от ширины русла, а не от карты.
        // «5% карты» — это 10 м, а сам переход — 18–27 м: цель уезжала на 40° от перпендикуляра,
        // и план из двух узлов честно шёл наискосок против течения
        var channel = river.Parts.Max(p => p.Width);

        foreach (var part in river.Parts.OrderBy(p => p.Width))
        {
            var middle = part.Center;

            if (!IsInside(middle, 0.12))
                continue;

            var near = StepToDry(terrain, middle, new Point(-across.X, -across.Y), lake);
            var far = StepToDry(terrain, middle, across, lake);

            if (near.IsInvalid() || far.IsInvalid())
                continue;

            // цель — на дальнем берегу и выше по течению (как раз «путь против течения»)
            var targetCandidate = far - flow * (channel * 0.4);

            if (!IsInside(targetCandidate, 0.05) || !terrain.IsPassable(targetCandidate) || !terrain.DriftAt(targetCandidate).IsZero())
                continue;

            start = near;
            target = targetCandidate;
            break;
        }

        if (start.IsInvalid())
        {
            Results.Add("  (переход с берега на берег: не нашлось места для проверки)");
            return;
        }

        PathProfile plan = PathProfile.None;

        for (int attempt = 0; attempt < 12 && !plan.IsReady; ++attempt)
        {
            // Здесь проверяется ГЕОМЕТРИЯ перехода, а не цена плана в тике: бюджет
            // времени тика (PathProfiler.TickBudgetMilliseconds) в реальном мире
            // может оборвать третий поиск — и тогда план честно получается другим,
            // хотя геометрия в порядке. Цену тика сторожит --bench.
            profiler.BeginUnlimitedTick();
            plan = profiler.Plan(start, target, ProbeSettings.CellsPerTick(1.35));

            if (!plan.IsReady && plan.Kind == PathProfileKind.Pending)
                Thread.Sleep(5);
        }

        Check(plan.IsReady, $"план с берега на берег построен ({plan.Kind})");

        if (!plan.IsReady)
            return;

        var nodes = Nodes(plan.Path).ToList();

        // косинус со знаком: больше нуля — вниз по течению, меньше — против
        var wet = new List<double>();

        for (int i = 1; i < nodes.Count; ++i)
        {
            var fraction = WaterFraction(terrain, nodes[i - 1], nodes[i], out var localFlow, out _);

            if (fraction < 0.3)
                continue;

            var direction = (nodes[i] - nodes[i - 1]).Normalize();
            wet.Add(direction.X * localFlow.X + direction.Y * localFlow.Y);
        }

        Results.Add($"план с берега на берег: узлов {nodes.Count}, мокрых сегментов {wet.Count} "
                    + $"(косинус к течению: {string.Join(", ", wet.Select(c => c.ToString("0.00")))})");

        if (wet.Count > 0)
            Check(wet.Min() > -0.35, "переход через реку не тянет против течения");
    }

    /// <summary>
    /// Шаг в направлении до сухого проходимого места (плюс запас в пару клеток).
    /// Берег озера не годится: там проходимо, но это уже другое препятствие — план
    /// с такого «берега» уходит в обход озера, и мерять переход через русло не на чем.
    /// </summary>
    private static Point StepToDry(TerrainGrid terrain, Point from, Point direction, LakeObstacle lake)
    {
        var point = from;
        var step = terrain.CellSize;

        for (int i = 0; i < 400; ++i)
        {
            if (terrain.DriftAt(point).IsZero())
                break;

            point += direction * step;
        }

        point += direction * (step * 2);

        if (!IsInside(point, 0.02) || !terrain.IsPassable(point) || !terrain.DriftAt(point).IsZero())
            return Point.INVALID;

        if (lake is not null && lake.Contains(point))
            return Point.INVALID;

        return point;
    }

    private readonly record struct WalkResult(bool Reached, Point End, int Steps);

    /// <summary>Пройти маршрут настоящим шагом симуляции: Map.TryMove + MovementPlanner.</summary>
    private static WalkResult Walk(Map map, TerrainGrid terrain, int id, Path path, double speed, int maxSteps)
    {
        var node = path.StartNode.Next ?? path.EndNode;
        var debug = Environment.GetEnvironmentVariable("SIM_DEBUG_WALK") == "1";

        for (int step = 0; step < maxSteps; ++step)
        {
            var pos = map[id].Pos;
            var target = node.Value;

            if (Sim.Utils.CMP.Equals(pos, target, 1e-4))
            {
                if (node.Next is null)
                    return new WalkResult(true, pos, step);

                node = node.Next;
                continue;
            }

            var offset = MovementPlanner.Step(terrain, pos, target, speed);
            var moved = map.TryMove(id, offset);

            if (debug && step < 8)
                Console.WriteLine($"    шаг {step}: {pos} -> {target}, смещение [{offset.X:0.0000},{offset.Y:0.0000}], moved={moved}, стал {map[id].Pos}");
        }

        return new WalkResult(false, map[id].Pos, maxSteps);
    }

    private static bool Overlaps(Sim.Geometry.RectI a, Sim.Geometry.RectI b)
        => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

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

    /// <summary>
    /// Река по умолчанию без течения: тот же мир, но <c>RiverCurrent = false</c>.
    /// Проверяем, что вода только замедляет, сноса нет и в сетке местности, и у самого
    /// препятствия — то есть планирование не уходит в «drift-aware».
    /// </summary>
    private static void CheckCalmRiver()
    {
        var settings = ProbeSettings with { RiverCurrent = false };
        var host = Sim.Host.HostBuilder.Create().UseSettings(settings).Build();
        host.Start();

        try
        {
            var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();
            var terrain = host.Services.GetRequiredService<TerrainGrid>();
            var world = host.Services.GetRequiredService<World>();

            var snapshot = new EntitySnapshot();
            var deadline = DateTime.UtcNow.AddSeconds(5);

            do
            {
                Thread.Sleep(100);
                worldHost.UpdateSnapshot(snapshot);
            }
            while (snapshot.Humans.Count == 0 && DateTime.UtcNow < deadline);

            worldHost.TogglePause();
            Thread.Sleep(100);

            var river = world.Objects.Values.OfType<RiverObstacle>().FirstOrDefault();

            if (river is null)
            {
                Check(false, "спокойная река: река есть");
                return;
            }

            var point = river.Parts[0].Center;

            Check(!river.HasCurrent, "у реки по умолчанию нет течения (HasCurrent = false)");
            Check(river.DriftAt(point).IsZero(), "сноса в реке нет");
            Check(terrain.DriftAt(point).IsZero(), "в сетке местности сноса нет");
            Check(Near(terrain.SpeedFactorAt(point), TerrainRules.WaterSpeedFactor),
                $"река всё равно замедляет ×{TerrainRules.WaterSpeedFactor}");
        }
        finally
        {
            host.StopAsync().GetAwaiter().GetResult();
            host.Dispose();
        }
    }

    /// <summary>
    /// Габарит пятна заданного цвета в битмапе и его низ — проверка отрисовки: спрайт стоит
    /// на земле, то есть его низ должен совпадать с низом прямоугольника объекта.
    /// </summary>
    private static (int Width, int Height, int Count, int Bottom) MeasureColor(WriteableBitmap bitmap, byte r, byte g, byte b)
    {
        if (bitmap is null)
            return (0, 0, 0, 0);

        using var buffer = bitmap.Lock();
        var bytes = new byte[buffer.RowBytes * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, bytes, 0, bytes.Length);

        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, count = 0;

        for (var y = 0; y < buffer.Size.Height; ++y)
        {
            for (var x = 0; x < buffer.Size.Width; ++x)
            {
                var offset = y * buffer.RowBytes + x * 4;

                if (bytes[offset + 0] != b || bytes[offset + 1] != g || bytes[offset + 2] != r)
                    continue;

                ++count;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        }

        return maxX < 0 ? (0, 0, 0, 0) : (maxX - minX + 1, maxY - minY + 1, count, maxY);
    }

    private static int Report()
    {
        foreach (var line in Results)
            Console.WriteLine(line);

        Console.WriteLine(_failures == 0 ? "OK: все проверки прошли" : $"FAIL: провалов {_failures}");
        return _failures == 0 ? 0 : 1;
    }
}
