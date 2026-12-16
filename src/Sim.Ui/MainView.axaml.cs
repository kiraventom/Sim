using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sim.Host;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;
using Sim.Utils;
using Sim.View;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SimUi;

/// <summary>
/// Android-замена Sim.View.MainWindow: на Android нет Window, окно задаётся
/// SingleView-lifetime, поэтому тот же код (хост + рендерер + панели) живёт в UserControl.
///
/// Ввод — жесты по карте: драг одним пальцем = панорама, два пальца = пинч вокруг
/// середины между ними, двойной тап = «вся карта», одиночный тап = выбор объекта под
/// пальцем (список жителей для этого больше не нужен). Плюс кнопки паузы и зума.
/// </summary>
public partial class MainView : UserControl
{
    /// <summary>
    /// Сколько препятствий на эталонной карте 1000×1000 — это один гектар (100 × 100 м),
    /// ведь клетка — 10 см. На другой размер пересчитывается по площади
    /// (<see cref="WorldSettings.ObstaclesBudget"/>): на 2000×2000 их вчетверо больше (200),
    /// на 15000×15000 — в 225 раз (11 250).
    ///
    /// Было 160 — нормально для прежних «игрушечных» деревьев в 4–7 м и камней в 5–11 м.
    /// С настоящими размерами (дерево 6–10 м) 160 штук на гектар — это сплошной лес:
    /// 2/3 гектара под кронами, дома и жителям места нет. 50 даёт ~22% площади под лесом
    /// и ~16 камней на гектар — рощи с прогалинами.
    /// </summary>
    public const int DefaultObstacles = 50;

    /// <summary>
    /// Размеры карты в клетках — то, что можно выбрать в окне нового мира. Размер — это
    /// настоящий размер мира, а клетка — 10 см (см. <see cref="WorldSettings.CELL_METERS"/>):
    /// 2000 — это 200 × 200 м, 15000 — 1.5 × 1.5 км. Мельче 2000 в списке нет: озеро
    /// радиусом 30–55 м и русло шириной 12–22 м в 50–100 м просто не помещаются — на такой
    /// карте от них оставались одни огрызки.
    /// </summary>
    private static readonly int[] MapSides = [2000, 5000, 10000, 15000];

    private static readonly string[] MapSizeNames =
        ["2000 × 2000 (200 м)", "5000 × 5000 (500 м)", "10 000 × 10 000 (1 км)", "15 000 × 15 000 (1.5 км)"];

    /// <summary>Какой размер выбран по умолчанию (2000 × 2000 — 200 м).</summary>
    private const int DefaultSizeIndex = 0;

    /// <summary>
    /// Стартовый мир: 2000×2000 (200 × 200 м), 20 жителей, ландшафт есть, домов нет —
    /// режим генерации один (см. <see cref="WorldSettings"/>). С него приложение и стартует.
    /// </summary>
    public static WorldSettings NormalSettings => new(
        HumansCount: 20,
        ObstaclesCount: DefaultObstacles,
        MapWidth: 2000,
        MapHeight: 2000);

    /// <summary>Радиус попадания пальцем: на телефоне объект сам по себе мельче подушечки.</summary>
    private const double TapToleranceDip = 18;

    /// <summary>Сколько пикселей сдвига считаем драгом, а не тапом.</summary>
    private const double DragThresholdPixels = 10;

    /// <summary>
    /// Во сколько пикселей ветка должна быть на экране, чтобы её ловить тапом.
    ///
    /// Ветка — самый мелкий предмет мира (0.6 м), и на общем виде карты она мельче пикселя:
    /// без этого порога тап у подошвы дерева всегда попадал бы в ветку, а не в само дерево.
    /// При зуме, где ветку видно, она выбирается раньше дерева — иначе до неё было бы
    /// не добраться вовсе: она лежит внутри прямоугольника кроны.
    /// </summary>
    private const double BranchPickPixels = 8;

    private WorldSettings _settings = NormalSettings;

    private ZoomCalculator ZoomCalc;
    private PanCalculator PanCalc;
    private MapRenderer MapRenderer;

    private IHost Host;
    private CancellationTokenSource HostCancellation;
    private IWorldHost WorldHost;
    private DispatcherTimer RefreshTimer;

    private readonly EntitySnapshot _snapshot = new();
    private readonly Dictionary<int, string> _names = new();

    private double _dpiScale = 1.0;

    /// <summary>Меньшая сторона места под карту в DIP — она задаёт бокс картинки.</summary>
    private double _mapSideDip;

    private bool _started;
    private bool _paused;

    /// <summary>
    /// Показывать ли траектории жителей. Флаг живёт в UI, а не в мире: новый мир — это
    /// новый хост, и после старта мы просто переносим туда то, что выбрал человек
    /// (см. <see cref="ApplyViewSettings"/>).
    /// </summary>
    private bool _showPaths = true;

    /// <summary>
    /// Рендерер пропускает кадр, если версия снапшота не изменилась. На паузе мир не
    /// тикает, версия стоит — и смена выделения/зума/пана не перерисовывалась. Поэтому
    /// свою прибавку держим здесь и подкидываем её в версию, когда нужен кадр.
    /// </summary>
    private long _renderBump;

    // --- состояние жестов ---------------------------------------------------
    private readonly Dictionary<int, Point> _pointers = new();
    private Point _lastPointer;
    private Point _tapStart;
    private DateTime _tapTime;
    private bool _dragging;
    private bool _pinching;
    private bool _suppressTap;
    private double _pinchStartDistance;
    private float _pinchStartZoom;

    public MainView()
    {
        InitializeComponent();

        MapSizeBox.ItemsSource = MapSizeNames;
        MapSizeBox.SelectedIndex = DefaultSizeIndex;

        // Растяжение задаём здесь, а не только в XAML: если компиляция разметки почему-то
        // не подхватит значение, картинка нарисуется в натуральную величину и обрежется.
        MapImage.Stretch = Avalonia.Media.Stretch.Fill;

        MapImage.PointerPressed += OnMapPointerPressed;
        MapImage.PointerMoved += OnMapPointerMoved;
        MapImage.PointerReleased += OnMapPointerReleased;
        MapImage.PointerCaptureLost += (_, _) => ResetPointers();

        SizeChanged += (_, _) => TryStart();

        // Место под карту может измениться и без смены масштаба — поворот экрана, ресайз окна.
        // Тогда пересчитываем бокс и просим картинку в новом числе пикселей.
        MapHost.SizeChanged += (_, _) => RescaleMapView();
    }

    /// <summary>
    /// Пикселей картинки на DIP — для перевода координат жестов. Считается из реальных
    /// размеров (битмап / бокс картинки), а не из RenderScaling: на Android DPI-метаданные
    /// битмапа и масштаб экрана расходятся, и жёсткое «пиксели = DIP × RenderScaling»
    /// промахивалось мимо нарисованного.
    /// </summary>
    private double PixelsPerDip
    {
        get
        {
            var boxWidth = MapImage.Bounds.Width > 0 ? MapImage.Bounds.Width : MapImage.Width;

            if (MapRenderer is null || boxWidth <= 0 || double.IsNaN(boxWidth))
                return _dpiScale <= 0 ? 1 : _dpiScale;

            return MapRenderer.Width / boxWidth;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Масштаб экрана может стать известен только после первого layout-прохода
        // (на X11 — когда придут настройки Xft.dpi). Поэтому слушаем его смену.
        if (TopLevel.GetTopLevel(this) is TopLevel top)
            top.ScalingChanged += OnScalingChanged;

        TryStart();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is TopLevel top)
            top.ScalingChanged -= OnScalingChanged;

        StopSimulation();
        base.OnDetachedFromVisualTree(e);
    }

    private void TryStart()
    {
        if (_started)
            return;

        // До первого layout-прохода Bounds == 0 и размеры картинок неизвестны.
        if (Bounds.Width <= 1 || Bounds.Height <= 1)
            return;

        _started = true;

        try
        {
            StartSimulation(_settings);
        }
        catch (Exception e)
        {
            ShowError("Старт симуляции упал", e);
        }
    }

    /// <summary>Поднять хост сразу с заданными настройками мира.</summary>
    private void StartSimulation(WorldSettings settings)
    {
        _settings = settings;

        Host = Sim.Host.HostBuilder.Create()
            .UseSettings(settings)
            .Build();

        HostCancellation = new CancellationTokenSource();
        Host.StartAsync(HostCancellation.Token);

        WorldHost = Host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();

        _dpiScale = CurrentRenderScaling();

        ZoomCalc = new ZoomCalculator();
        PanCalc = new PanCalculator();

        MeasureMapPlace();
        AttachMapView();

        RefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        RefreshTimer.Tick += (_, _) => RefreshPanels();
        RefreshTimer.Start();

        ResetPointers();
        ApplyViewSettings();
        UpdateViewHint();
        RefreshPanels();
    }

    /// <summary>
    /// Создать рендерер под фактическое место под карту и привязать битмап к картинке.
    /// Вызывается и при старте мира, и когда платформа сообщает про смену масштаба
    /// (без этого первый мир оставался нарисованным в старом масштабе — мыльным).
    /// </summary>
    private void AttachMapView()
    {
        // Сколько просим пикселей у платформы: ровно столько, сколько физических
        // пикселей занимает место под карту. Только от этого зависит резкость.
        var worldWidth = Math.Max(1, _settings.MapWidth);
        var worldHeight = Math.Max(1, _settings.MapHeight);

        var mapPixels = (int)Math.Clamp(_mapSideDip * _dpiScale, 96, 1600);
        var bitmapPixels = new PixelSize(mapPixels, mapPixels);

        MapRenderer = new MapRenderer(mapPixels, mapPixels, ZoomCalc, PanCalc)
        {
            LabelFor = LabelFor,
            UpdateSnapshot = WorldHost.UpdateSnapshot,
            GetSnapshotVersion = () => WorldHost.SnapshotVersion + _renderBump,
            GetSelectedObjectId = () => WorldHost.SelectedObjectId,

            // анимации рисуем только до ×8: выше мир в кадр не влезает (см. Renderer)
            GetSpeed = () => WorldHost.SpeedMultiplier
        };

        MapRenderer.AfterDraw += MapImage.InvalidateVisual;

        // мир в клетках → пиксели картинки; зум и панорама применяются поверх этого.
        // Размер берём у фактического буфера: платформа вправе отдать не ровно то, что просили.
        bitmapPixels = MapRenderer.LockedBufferSize();
        var pixelScale = new Sim.Geometry.Point(
            bitmapPixels.Width / (double)worldWidth,
            bitmapPixels.Height / (double)worldHeight);

        MapRenderer.SetRenderScale(pixelScale);

        MapImage.Source = MapRenderer.Bitmap;

        // Бокс картинки — в DIP и ровно по месту на экране. Картинка же отдаётся в физических
        // пикселях (место × RenderScaling), у неё DPI 96 (см. Renderer), поэтому Image
        // честно масштабирует её в бокс: один пиксель картинки = один пиксель экрана.
        // Раньше картинке выставляли DPI экрана, и платформа рисовала её «пиксель за DIP»:
        // при RenderScaling 2.63 содержимое выходило в 2.63 раза крупнее области, жители
        // уходили за край, а тап не попадал. На старте приложения это не проявлялось только
        // потому, что там в битмап по ошибке уходил масштаб 1 (DPI 96).
        MapImage.Width = _mapSideDip;
        MapImage.Height = _mapSideDip;

        MapRenderer.Run();

        MapSizeText.Text = $"карта {_settings.MapWidth}×{_settings.MapHeight} клеток";

        // траектории включает/выключает кнопка; рендерер только что создан — ставим ему
        // флаг сразу, а миру об этом говорим в StartSimulation
        MapRenderer.ShowPaths = _showPaths;
    }

    /// <summary>Масштаб экрана (DIP → физические пиксели) с текущего окна.</summary>
    private double CurrentRenderScaling()
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 0;

        return scaling > 0 ? scaling : 1;
    }

    /// <summary>
    /// Место под карту в DIP и масштаб экрана. Размеры запоминаем: при старте раскладка
    /// уже посчитана (иначе Bounds нулевой), а пересчитывать их есть смысл только при смене
    /// масштаба — тогда картинка пересоздаётся с новым числом пикселей.
    /// </summary>
    private void MeasureMapPlace()
    {
        var place = MapHost.Bounds.Width > 1 && MapHost.Bounds.Height > 1 ? MapHost.Bounds : Bounds;

        _mapSideDip = Math.Min(place.Width, place.Height);
    }

    /// <summary>
    /// Платформа сообщила новый масштаб (поворот экрана, смена масштаба в системе, или он
    /// просто стал известен позже первого layout-прохода — так бывает на X11: xrdb читается
    /// асинхронно). Пересоздаём только картинку, мир продолжает жить.
    /// </summary>
    private void OnScalingChanged(object sender, EventArgs e)
    {
        var scaling = CurrentRenderScaling();

        if (Math.Abs(scaling - _dpiScale) < 0.01 || WorldHost is null)
            return;

        _dpiScale = scaling;

        Dispatcher.UIThread.Post(ReattachMapView);
    }

    /// <summary>Новое место на экране — новый бокс и новое число пикселей у картинки.</summary>
    private void RescaleMapView()
    {
        if (MapRenderer is null || WorldHost is null)
            return;

        var place = MapHost.Bounds.Width > 1 && MapHost.Bounds.Height > 1 ? MapHost.Bounds : Bounds;

        // На единицы DIP внимания не обращаем: пересоздавать картинку из-за пикселя обидно.
        if (Math.Abs(Math.Min(place.Width, place.Height) - _mapSideDip) < 2)
            return;

        ReattachMapView();
    }

    private void ReattachMapView()
    {
        if (WorldHost is null)
            return;

        MapRenderer?.Stop();
        MeasureMapPlace();
        AttachMapView();
    }

    /// <summary>Короткая подпись на карте: имя и первая буква фамилии.</summary>
    private string LabelFor(int id) => _names.TryGetValue(id, out var name) ? HumanNames.Short(name) : id.ToString();

    /// <summary>Текстовые панели — раз в полсекунды.</summary>
    private void RefreshPanels()
    {
        if (WorldHost is null)
            return;

        try
        {
            WorldHost.UpdateSnapshot(_snapshot);

            foreach (var human in _snapshot.Humans)
                _names[human.ObjectId] = human.Name;

            // Строка про тик и строка про кадры — измерительная пара: шаг жителя
            // фиксирован за тик, поэтому «плывёт скорость» видно по «Тик: N/с»,
            // а дёрганая картинка при 60/с — по «Кадры: M/с».
            WorldInfoText.Text = WorldHost.GetWorldInfo()
                + (MapRenderer is null ? string.Empty : Environment.NewLine + MapRenderer.FrameInfo);
            UpdateSelectedInfo();
        }
        catch (Exception e)
        {
            Diagnostics.Report("refresh-panels", e);
        }
    }

    private void UpdateSelectedInfo()
    {
        if (WorldHost is null)
            return;

        var id = WorldHost.SelectedObjectId;

        ObjectInfoText.Text = id < 0
            ? "тапните по объекту на карте"
            : WorldHost.GetInfo(id);
    }

    // ------------------------------------------------------------------------
    //  Жесты: пан, пинч, тап по объекту, двойной тап — вся карта
    // ------------------------------------------------------------------------

    private void OnMapPointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (MapRenderer is null)
            return;

        var position = e.GetPosition(MapImage);
        _pointers[e.Pointer.Id] = position;

        // двойной тап — сброс вида; заодно подавляем выбор, чтобы он не сработал дважды
        if (e.ClickCount >= 2)
        {
            _suppressTap = true;
            _dragging = false;
            ResetView();
            return;
        }

        if (_pointers.Count == 1)
        {
            _tapStart = position;
            _lastPointer = position;
            _tapTime = DateTime.UtcNow;
            _dragging = false;
            _suppressTap = false;
        }
        else if (_pointers.Count == 2)
        {
            // второй палец: дальше это пинч, а не панорама и не тап
            _pinching = true;
            _suppressTap = true;
            _dragging = false;
            _pinchStartDistance = PointerSpread(out _);
            _pinchStartZoom = ZoomCalc.Zoom;
        }

        e.Pointer.Capture(MapImage);
    }

    private void OnMapPointerMoved(object sender, PointerEventArgs e)
    {
        if (MapRenderer is null || !_pointers.ContainsKey(e.Pointer.Id))
            return;

        var position = e.GetPosition(MapImage);
        _pointers[e.Pointer.Id] = position;

        if (_pinching && _pointers.Count >= 2)
        {
            var distance = PointerSpread(out var middle);

            if (_pinchStartDistance > 1 && distance > 1)
            {
                var target = _pinchStartZoom * (float)(distance / _pinchStartDistance);
                ZoomCalc.ZoomAt(target, ToBitmapPoint(middle), PanCalc, MapRenderer.Width, MapRenderer.Height);

                ++_renderBump;
                UpdateViewHint();
            }

            return;
        }

        if (_pointers.Count != 1 || _suppressTap)
            return;

        var moved = new Point(position.X - _lastPointer.X, position.Y - _lastPointer.Y);
        _lastPointer = position;

        if (!_dragging && Distance(position, _tapStart) * PixelsPerDip > DragThresholdPixels)
            _dragging = true;

        if (!_dragging)
            return;

        var delta = new SKPoint((float)(moved.X * PixelsPerDip), (float)(moved.Y * PixelsPerDip));
        PanCalc.DragByPixels(delta, MapRenderer.Width, MapRenderer.Height, ZoomCalc.Zoom);

        ++_renderBump;
        UpdateViewHint();
    }

    private void OnMapPointerReleased(object sender, PointerReleasedEventArgs e)
    {
        if (!_pointers.Remove(e.Pointer.Id))
            return;

        var position = e.GetPosition(MapImage);
        e.Pointer.Capture(null);

        if (_pointers.Count < 2)
            _pinching = false;

        if (_pointers.Count > 0)
            return;

        var isTap = !_suppressTap
            && !_dragging
            && (DateTime.UtcNow - _tapTime).TotalMilliseconds < 700
            && Distance(position, _tapStart) * PixelsPerDip < DragThresholdPixels * 1.5;

        _dragging = false;
        _suppressTap = false;

        if (isTap)
            OnMapTap(position);
    }

    private void ResetPointers()
    {
        _pointers.Clear();
        _dragging = false;
        _pinching = false;
        _suppressTap = false;
    }

    /// <summary>Расстояние между первыми двумя пальцами и их середина (в DIP картинки).</summary>
    private double PointerSpread(out Point middle)
    {
        var positions = _pointers.Values.Take(2).ToArray();

        if (positions.Length < 2)
        {
            middle = default;
            return 0;
        }

        middle = new Point((positions[0].X + positions[1].X) / 2, (positions[0].Y + positions[1].Y) / 2);

        var dx = positions[1].X - positions[0].X;
        var dy = positions[1].Y - positions[0].Y;

        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Точка в пикселях картинки (то, в чём работает рендерер).</summary>
    private SKPoint ToBitmapPoint(Point dip) => new((float)(dip.X * PixelsPerDip), (float)(dip.Y * PixelsPerDip));

    /// <summary>Расстояние между точками в DIP: у Avalonia.Point нет Length.</summary>
    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;

        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void OnMapTap(Point position)
    {
        if (WorldHost is null)
            return;

        if (TryPick(position, out var id))
            WorldHost.SelectObject(id);
        else
            WorldHost.UnselectObject();

        ++_renderBump;
        UpdateSelectedInfo();
    }

    /// <summary>
    /// Выбор объекта под пальцем. Сравнение идёт в экранных пикселях (после зума и
    /// панорамы), поэтому попадание одинаково удобно на любом масштабе. Жители —
    /// первыми: они мельче всех, и промахнуться по ним обиднее всего.
    /// </summary>
    private bool TryPick(Point dip, out int id)
    {
        id = -1;

        if (MapRenderer is null || WorldHost is null)
            return false;

        var tap = ToBitmapPoint(dip);
        var zoom = ZoomCalc.Zoom;
        var pan = PanCalc.AbsTopLeft(MapRenderer.Width, MapRenderer.Height);

        var scaleX = (float)MapRenderer.Width / Math.Max(1, WorldHost.WorldSize.Width);
        var scaleY = (float)MapRenderer.Height / Math.Max(1, WorldHost.WorldSize.Height);
        var tolerance = (float)(TapToleranceDip * PixelsPerDip);

        // Спрайт стоит на земле и уходит вверх, поэтому ловить надо и над подошвой —
        // но не ниже её: иначе палец ниже объекта выбирал бы его же. Лежащий житель
        // (отдых, сон) вверх не уходит: у него область тапа ниже.
        if (NearestUnderTap(tap, tolerance,
                _snapshot.Humans.Select(h => (h.ObjectId, h.Rect, SpritePainter.UpFactor(SpriteKind.Human, h.Pose))),
                scaleX, scaleY, zoom, pan, out id))
            return true;

        if (NearestUnderTap(tap, tolerance,
                _snapshot.Buildings.Select(b => (b.ObjectId, b.Rect, SpritePainter.UpFactor(
                    b.Type == BuildingType.Hut ? SpriteKind.Hut : SpriteKind.House))),
                scaleX, scaleY, zoom, pan, out id))
            return true;

        // Ветки: только лежащие (несущую ветку ищут через её жителя — он крупнее и на карте
        // виден) и только когда они достаточно крупны на экране, иначе они перехватывали бы
        // тапы по деревьям.
        if (NearestUnderTap(tap, tolerance,
                _snapshot.Branches
                    .Where(b => !b.Carried && b.Rect.Width * scaleX * zoom >= BranchPickPixels)
                    .Select(b => (b.ObjectId, b.Rect, SpritePainter.UpFactor(SpriteKind.Branch))),
                scaleX, scaleY, zoom, pan, out id))
            return true;

        return NearestUnderTap(tap, tolerance,
            _snapshot.Obstacles.Select(o => (o.ObjectId, o.Rect, SpritePainter.UpFactor(o.Kind))),
            scaleX, scaleY, zoom, pan, out id);
    }

    /// <summary>Одинаковое расширение вверх для всех объектов группы (жители, дома).</summary>
    private static IEnumerable<(int Id, Sim.Geometry.RectI Rect, float Up)> WithUp(
        IEnumerable<(int Id, Sim.Geometry.RectI Rect)> items, float up)
    {
        foreach (var (itemId, rect) in items)
            yield return (itemId, rect, up);
    }

    private static bool NearestUnderTap(
        SKPoint tap,
        float tolerance,
        IEnumerable<(int Id, Sim.Geometry.RectI Rect, float Up)> items,
        float scaleX,
        float scaleY,
        float zoom,
        SKPoint pan,
        out int id)
    {
        id = -1;
        var best = tolerance;

        foreach (var (objectId, rect, up) in items)
        {
            var left = rect.Left * scaleX * zoom - pan.X;
            var top = rect.Top * scaleY * zoom - pan.Y - rect.Height * up * scaleY * zoom;
            var right = rect.Right * scaleX * zoom - pan.X;
            var bottom = rect.Bottom * scaleY * zoom - pan.Y;

            var dx = Math.Max(0, Math.Max(left - tap.X, tap.X - right));
            var dy = Math.Max(0, Math.Max(top - tap.Y, tap.Y - bottom));
            var distance = (float)Math.Sqrt(dx * dx + dy * dy);

            if (distance > best)
                continue;

            best = distance;
            id = objectId;
        }

        return id >= 0;
    }

    // ------------------------------------------------------------------------
    //  Кнопки
    // ------------------------------------------------------------------------

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (WorldHost is null)
            return;

        WorldHost.TogglePause();
        _paused = !_paused;
        ++_renderBump;

        PauseButton.Content = _paused ? "Продолжить" : "Пауза";
        UpdateViewHint();
        WorldInfoText.Text = WorldHost.GetWorldInfo();
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => ZoomStep(true);

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ZoomStep(false);

    private void OnResetViewClick(object sender, RoutedEventArgs e) => ResetView();

    // --- темп мира и траектории ----------------------------------------------

    private void OnSlowDownClick(object sender, RoutedEventArgs e) => ChangeSpeed(host => host.SlowDown());

    private void OnSpeedUpClick(object sender, RoutedEventArgs e) => ChangeSpeed(host => host.SpeedUp());

    private void OnSpeedResetClick(object sender, RoutedEventArgs e) => ChangeSpeed(host => host.ResetSpeed());

    /// <summary>
    /// Поменять темп мира. Кнопка посередине показывает текущий темп и возвращает 1×;
    /// рядом — «медленнее»/«быстрее» (шаг — вдвое, пределы 1/16…1024 от реального времени,
    /// дальше кнопка просто ничего не меняет). От ×1 до ×1024 — десять нажатий.
    /// </summary>
    private void ChangeSpeed(Action<IWorldHost> change)
    {
        if (WorldHost is null)
            return;

        change(WorldHost);

        UpdateSpeedLabel();
        RefreshPanels();
    }

    private void UpdateSpeedLabel()
    {
        var speed = WorldHost?.SpeedMultiplier ?? 1.0;

        // темп — степень двойки, поэтому медленный показываем дробью, а не «×0.06»
        SpeedResetButton.Content = speed < 1
            ? $"×1/{1 / speed:0}"
            : $"×{speed:0}";
    }

    private void OnPathsClick(object sender, RoutedEventArgs e)
    {
        _showPaths = !_showPaths;
        ApplyViewSettings();

        ++_renderBump;
    }

    /// <summary>
    /// Перенести настройки показа в только что созданный мир и рендерер. Вызывается после
    /// каждого старта мира: новый хост — новые флаги, а выбор человека должен остаться.
    /// </summary>
    private void ApplyViewSettings()
    {
        if (MapRenderer is not null)
            MapRenderer.ShowPaths = _showPaths;

        if (WorldHost is not null)
            WorldHost.PathsVisible = _showPaths;

        PathsButton.Content = _showPaths ? "траектории: вкл" : "траектории: выкл";
        UpdateSpeedLabel();
    }

    private void ZoomStep(bool zoomIn)
    {
        if (MapRenderer is null)
            return;

        ZoomCalc.ZoomStep(zoomIn, PanCalc, MapRenderer.Width, MapRenderer.Height);

        ++_renderBump;
        UpdateViewHint();
    }

    private void ResetView()
    {
        if (MapRenderer is null)
            return;

        ZoomCalc.Reset();
        PanCalc.Reset();

        ++_renderBump;
        UpdateViewHint();
    }

    private void UpdateViewHint()
    {
        var hint = new List<string>(2);

        if (_paused)
            hint.Add("пауза");

        var zoom = ZoomCalc?.Zoom ?? 1f;

        if (Math.Abs(zoom - ZoomCalculator.MIN_ZOOM) > 0.01f)
            hint.Add($"×{zoom:0.0}");

        SelectedHintText.Text = string.Join(" · ", hint);
    }

    // ------------------------------------------------------------------------
    //  Новый мир
    // ------------------------------------------------------------------------

    private void OnNewWorldClick(object sender, RoutedEventArgs e)
    {
        if (WorldHost is null)
            return;

        var index = Array.IndexOf(MapSides, _settings.MapWidth);

        MapSizeBox.SelectedIndex = index >= 0 ? index : DefaultSizeIndex;
        HumansBox.Value = Math.Clamp(_settings.HumansCount, 1, 200);
        ObstaclesBox.IsChecked = _settings.ObstaclesCount > 0;
        SeedBox.Text = string.Empty;

        NewWorldErrorText.IsVisible = false;
        NewWorldPanel.IsVisible = true;
    }

    private void OnNewWorldCancel(object sender, RoutedEventArgs e) => NewWorldPanel.IsVisible = false;

    private void OnNewWorldCreate(object sender, RoutedEventArgs e)
    {
        WorldSettings settings;
        int? seed = null;

        try
        {
            settings = ReadSettings(out seed);
        }
        catch (Exception exception)
        {
            ShowNewWorldError(exception.Message);
            return;
        }

        try
        {
            // Окно закрываем ДО создания мира: место под карту замеряется в StartSimulation,
            // а окно нового мира — оверлей поверх всей раскладки. Пусть к моменту замера
            // на экране уже будет то, что останется после закрытия.
            NewWorldPanel.IsVisible = false;

            RestartWorld(settings, seed);
        }
        catch (Exception exception)
        {
            NewWorldPanel.IsVisible = false;
            ShowError("Создание мира упало", exception);
        }
    }

    /// <summary>
    /// Настройки из полей окна: режим генерации один, поэтому всё, что в окне есть, —
    /// это настройки одного и того же мира (размер, жители, ландшафт, сид).
    /// Исключение — сообщение, которое можно показать в окне.
    /// </summary>
    private WorldSettings ReadSettings(out int? seed)
    {
        int side;
        int humans;
        int obstacles;

        try
        {
            var sizeIndex = Math.Clamp(MapSizeBox.SelectedIndex, 0, MapSides.Length - 1);
            side = MapSides[sizeIndex];
            humans = (int)Math.Clamp(HumansBox.Value ?? 20m, 1m, 200m);

            // ландшафт можно выключить — получается пустой полигон для pathfinding
            obstacles = ObstaclesBox.IsChecked == true ? DefaultObstacles : 0;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Не разобрал настройки: {exception.Message}", exception);
        }

        // сид: пусто — случайный. Без явного сида новый мир каждый раз другой.
        seed = null;

        if (!string.IsNullOrWhiteSpace(SeedBox.Text))
        {
            if (!int.TryParse(SeedBox.Text.Trim(), out var parsedSeed))
                throw new InvalidOperationException("Сид должен быть целым числом (или пустым — тогда случайный).");

            seed = parsedSeed;
        }

        return new WorldSettings(humans, obstacles, side, side);
    }

    private void ShowNewWorldError(string message)
    {
        NewWorldErrorText.Text = message;
        NewWorldErrorText.IsVisible = true;
    }

    /// <summary>
    /// Новый мир: старый хост гасим целиком (мир, сетка местности, поиск пути живут
    /// в его DI-контейнере) и поднимаем новый с теми же размерами картинки.
    ///
    /// Сид выставляем именно здесь — после остановки старого мира: RND статический,
    /// и живой старый мир продолжал бы тянуть из него числа одновременно с генерацией.
    /// </summary>
    private void RestartWorld(WorldSettings settings, int? seed)
    {
        StopSimulation();

        RND.SetSeed(seed ?? Random.Shared.Next());

        _paused = false;
        PauseButton.Content = "Пауза";
        _names.Clear();
        _renderBump = 0;
        _started = true;

        StartSimulation(settings);
    }

    // ------------------------------------------------------------------------
    //  Жизненный цикл
    // ------------------------------------------------------------------------

    private void ShowError(string title, Exception e)
    {
        ErrorText.Text = $"{title}\n\n{e}";
        ErrorBorder.IsVisible = true;

        Diagnostics.Report(title, e);
    }

    private void StopSimulation()
    {
        RefreshTimer?.Stop();
        RefreshTimer = null;

        MapRenderer?.Stop();
        MapRenderer = null;

        MapImage.Source = null;

        HostCancellation?.Cancel();

        if (Host is not null)
        {
            // старый мир важнее не «дожать»: если он не остановился, это беда лога,
            // а не повод не создавать новый
            try
            {
                Host.StopAsync().GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Diagnostics.Report("stop-simulation", e);
            }

            Host.Dispose();
            Host = null;
        }

        WorldHost = null;
    }

    // --- то, что нужно headless-тестам (InternalsVisibleTo) ------------------

    internal IWorldHost WorldHostForTests => WorldHost;

    internal ZoomCalculator ZoomForTests => ZoomCalc;

    internal PanCalculator PanForTests => PanCalc;

    internal MapRenderer MapRendererForTests => MapRenderer;

    /// <summary>
    /// Нарисовать кадр, не дожидаясь изменения мира. Нужно тестам: на паузе версия
    /// снапшота стоит, и смену способа показа (тинт суток) без этого не увидеть.
    /// </summary>
    internal void RedrawForTests() => ++_renderBump;
}
