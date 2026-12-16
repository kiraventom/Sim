using Avalonia.Platform;
using Sim.Geometry;
using Sim.Model.Entities;
using Sim.Model.Objects.Obstacles;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Sim.View;

public abstract class Renderer
{
    // Каждый кадр = полная перерисовка и композит всего окна (в headless-окружении ~37% ядра на 60 fps), 
    // а мир тикает отдельно. 30 fps для отладочного вида достаточно.
    protected virtual int FPS => 30;

    private readonly Avalonia.Media.Imaging.WriteableBitmap _bitmap;
    private readonly Avalonia.Threading.DispatcherTimer _timer;

    private readonly EntitySnapshot _snapshot = new();

    public ZoomCalculator ZoomCalc { get; }
    public PanCalculator PanCalc { get; }

    public Action<EntitySnapshot> UpdateSnapshot { get; init; } = (_) => { };
    public Func<long> GetSnapshotVersion { get; init; } = () => 0;
    public Func<int> GetSelectedObjectId { get; init; } = () => -1;

    /// <summary>Подпись у выделенного объекта: по умолчанию id, но обычно имя.</summary>
    public Func<int, string> LabelFor { get; init; } = id => id.ToString();

    /// <summary>
    /// Текущее ускорение мира: рендерер спрашивает у хоста, чтобы не рисовать анимации
    /// там, где их всё равно не видно (см. <see cref="AnimatedSpeedLimit"/>).
    /// </summary>
    public Func<double> GetSpeed { get; init; } = () => 1;

    /// <summary>Рисовать ли анимации: шаг, тряску деревьев, падение веток.</summary>
    public bool ShowAnimations { get; set; } = true;

    /// <summary>
    /// Выше этого ускорения мира анимации не рисуем: на ×16 кадр не успевает за миром,
    /// и дёргающиеся фигуры читаются хуже статичных. Сравнение — по ускорению хоста,
    /// а не по кадрам: иначе на паузе анимации бы шли, а в мире — нет.
    /// </summary>
    public const double AnimatedSpeedLimit = 8;

    private long LastDrawnVersion = -1;

    // --- замеры отрисовки --------------------------------------------------

    /// <summary>
    /// Сколько кадров реально нарисовано за последнюю секунду и сколько стоит один кадр.
    ///
    /// Нужно, чтобы отличить «тормозит тик» от «тормозит отрисовка» на устройстве:
    /// тик отчитывается в панели мира, кадры — здесь.
    /// </summary>
    public double FramesPerSecond { get; private set; }
    public double FrameMsAverage { get; private set; }
    public double FrameMsMax { get; private set; }

    private readonly Stopwatch _frameWatch = new();
    private long _framesSinceMark;
    private double _frameMsSum;
    private double _frameMsWindowMax;
    private long _frameMark = Stopwatch.GetTimestamp();

    protected Point RenderScale = new Point(1.0, 1.0);
    protected virtual bool DrawPaths { get; private set; } = true;

    // --- тинт дня и ночи ----------------------------------------------------

    /// <summary>Цвет дневного тинта: тёплый жёлтый.</summary>
    private static readonly SKColor DayTintColor = new(255, 214, 102);

    /// <summary>Цвет ночного тинта: холодный синий.</summary>
    private static readonly SKColor NightTintColor = new(64, 110, 255);

    /// <summary>
    /// Плотность тинта в полдень и в полночь (в альфе, 0…255). Днём плёнка лёгкая,
    /// но заметная: воды становится меньше, а трава и земля теплеют; ночью — синяя
    /// и плотная, чтобы карта читалась как «сейчас темно».
    /// </summary>
    private const byte DayTintAlpha = 55;
    private const byte NightTintAlpha = 110;

    private readonly SKPaint _dayTint = new();
    private readonly SKPaint _nightTint = new();

    /// <summary>
    /// Тинт дня/ночи поверх карты. Выключается тестами: они сравнивают цвета объектов
    /// пиксель в пиксель, а жёлтая плёнка поверх карты честно меняет каждый пиксель.
    /// </summary>
    public bool ShowDayNight { get; set; } = true;

    public int Width { get; }
    public int Height { get; }

    public Avalonia.Media.Imaging.WriteableBitmap Bitmap => _bitmap;
    public event Action AfterDraw;

    public Renderer(int width, int height, ZoomCalculator zoomCalc, PanCalculator panCalc)
    {
        // DPI картинки — всегда 96, то есть один её пиксель равен одному DIP. Это не
        // косметика, а условие правильного вывода. Битмап с DPI != 96 платформа рисует
        // «пиксель за DIP» в натуральную величину и обрезает по боксу контрола, не глядя
        // на Stretch: при RenderScaling 2.63 картинка 1080 px выводилась в 2.63 раза
        // крупнее бокса, мир был виден только в левом верхнем углу, а тап не попадал.
        // Проверено опытом (work/projects/sim/stand, режим --bitmaps) при RenderScaling
        // 2.625: 525 px с dpi 252 в боксе 200 DIP — крупнее и обрезано, те же 525 px
        // с dpi 96 — пиксель в пиксель правильно. Сколько пикселей просить — решает
        // вызывающий код (место на экране × масштаб), а вписывание в место — Image/Viewbox.
        _bitmap = new Avalonia.Media.Imaging.WriteableBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888);
        Width = width;
        Height = height;

        ZoomCalc = zoomCalc;
        PanCalc = panCalc;

        var interval = TimeSpan.FromSeconds(1) / FPS;
        _timer = new Avalonia.Threading.DispatcherTimer { Interval = interval };
        _timer.Tick += Draw;
    }

    public void Run() => _timer.Start();

    /// <summary>
    /// Остановить таймер. Нужно мобильному UI: при создании нового мира рендерер
    /// пересоздаётся, а старый иначе продолжал бы тикать и рисовать в мёртвый битмап.
    /// </summary>
    public void Stop() => _timer.Stop();

    public void SetRenderScale(Point renderScale) => RenderScale = renderScale;

    /// <summary>Размер буфера, который реально отдаёт платформа (то, во что идёт отрисовка).</summary>
    public Avalonia.PixelSize LockedBufferSize()
    {
        using var buffer = _bitmap.Lock();

        return new Avalonia.PixelSize(buffer.Size.Width, buffer.Size.Height);
    }

    public void ToggleLines() => DrawPaths = !DrawPaths;

    /// <summary>
    /// Рисовать ли траектории жителей (маршруты). Нужно кнопке в UI: включение/выключение
    /// без пересоздания карты и без знания о том, что рисование — это флаг в рендерере.
    /// Данные для этих линий собирает EntityBuilder — просьба выключить идёт в мир
    /// отдельно (<c>IWorldHost.PathsVisible</c>).
    /// </summary>
    public bool ShowPaths
    {
        get => DrawPaths;
        set => DrawPaths = value;
    }

    protected virtual void DrawInternal(SKCanvas canvas)
    {
    }

    protected virtual void ApplyZoomPan(ref SKRect rect)
    {
        ZoomCalc.ApplyZoom(ref rect);
        PanCalc.ApplyPan(this, ref rect);
    }

    protected virtual void ApplyZoomPan(ref (SKPoint, SKPoint) points)
    {
        ZoomCalc.ApplyZoom(ref points);
        PanCalc.ApplyPan(this, ref points);
    }

    private void Draw(object sender, EventArgs e)
    {
        var version = GetSnapshotVersion();
        if (version == LastDrawnVersion)
            return;

        LastDrawnVersion = version;

        _frameWatch.Restart();

        ClampPan();

        UpdateSnapshot(_snapshot);

        var selectedObjectId = GetSelectedObjectId();

        using var buf = _bitmap.Lock();

        // Размер берём у самого буфера: платформа может выдать не ровно то, что просили
        // (на Android при RenderScaling != 1 бывало меньше), а рисовать в чужой по размеру
        // буфер — это и «содержимое крупнее», и мусор по краям.
        var info = new SKImageInfo(buf.Size.Width, buf.Size.Height, SKColorType.Bgra8888);
        using var surface = SKSurface.Create(info, buf.Address, buf.RowBytes);

        var canvas = surface.Canvas;

        canvas.Clear(SKColors.Black);

        DrawBackground(canvas);
        DrawEntities(selectedObjectId, canvas);
        DrawDayNightTint(canvas);

        DrawInternal(canvas);

        AfterDraw?.Invoke();

        AccountFrame();
    }

    /// <summary>
    /// Наложить тинт суток: днём — жёлтый, ночью — синий, в сумерках — смесь обоих.
    /// Накладывается поверх всего, что нарисовано, поэтому карта действительно
    /// «желтеет» днём и «синеет» ночью, а не только часы в панели.
    /// </summary>
    private void DrawDayNightTint(SKCanvas canvas)
    {
        if (!ShowDayNight)
            return;

        var daylight = Math.Clamp(_snapshot.Daylight, 0, 1);
        var night = 1 - daylight;

        var rect = new SKRect(0, 0, Width, Height);

        if (night > 0.01)
        {
            _nightTint.Color = NightTintColor.WithAlpha((byte)Math.Round(NightTintAlpha * night));
            canvas.DrawRect(rect, _nightTint);
        }

        if (daylight > 0.01)
        {
            _dayTint.Color = DayTintColor.WithAlpha((byte)Math.Round(DayTintAlpha * daylight));
            canvas.DrawRect(rect, _dayTint);
        }
    }

    /// <summary>Учесть кадр: раз в секунду обновляем «кадров/с» и цену кадра.</summary>
    private void AccountFrame()
    {
        var milliseconds = _frameWatch.Elapsed.TotalMilliseconds;

        ++_framesSinceMark;
        _frameMsSum += milliseconds;

        if (milliseconds > _frameMsWindowMax)
            _frameMsWindowMax = milliseconds;

        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _frameMark) / (double)Stopwatch.Frequency;

        if (elapsed < 1.0)
            return;

        FramesPerSecond = _framesSinceMark / elapsed;
        FrameMsAverage = _framesSinceMark > 0 ? _frameMsSum / _framesSinceMark : 0;
        FrameMsMax = _frameMsWindowMax;
        _framesSinceMark = 0;
        _frameMsSum = 0;
        _frameMsWindowMax = 0;
        _frameMark = now;
    }

    /// <summary>Строка для диагностической панели.</summary>
    public string FrameInfo => $"Кадры: {FramesPerSecond:0}/с, среднее {FrameMsAverage:0.0} мс, макс {FrameMsMax:0.0} мс";

    private void DrawBackground(SKCanvas canvas)
    {
        var rect = new SKRect(0, 0, Width, Height);
        DrawRect(canvas, ref rect, Brushes.Background);
    }

    /// <summary>
    /// Карта не должна уезжать за край: после зума/пана сдвиг подрезается в одном месте,
    /// чтобы этого не приходилось повторять во всех обработчиках ввода.
    /// </summary>
    private void ClampPan()
    {
        var abs = PanCalc.AbsTopLeft(Width, Height);
        var clamped = PanCalculator.Clamp(abs, Width, Height, ZoomCalc.Zoom);

        if (clamped.X == abs.X && clamped.Y == abs.Y)
            return;

        PanCalc.SetAbsTopLeft(clamped, Width, Height);
    }

    // --- очередь отрисовки объектов -----------------------------------------

    /// <summary>Что из «стоящего на земле» рисуем: у каждого своя фигура.</summary>
    private enum PropKind
    {
        Tree,
        Rock,
        House,

        /// <summary>Шалаш: жилище из веток (см. <see cref="SpritePainter.DrawHut"/>).</summary>
        Hut,

        /// <summary>Ветка на земле или в руках.</summary>
        Branch,
    }

    /// <summary>
    /// Объект в очереди кадра. <c>Depth</c> — низ подошвы по Y в координатах снапшота:
    /// по ней дальние объекты рисуются раньше ближних.
    /// </summary>
    private readonly record struct Prop(float Depth, int Id, PropKind Kind, SKRect Ground);

    /// <summary>Переиспользуется между кадрами: на большой карте объектов десятки тысяч.</summary>
    private readonly List<Prop> _props = [];

    /// <summary>Дальние — первыми; при равной глубине порядок задаёт X, чтобы кадр был стабилен.</summary>
    private static readonly Comparison<Prop> FarthestFirst = (a, b) =>
        Math.Abs(a.Depth - b.Depth) > 0.5f
            ? a.Depth.CompareTo(b.Depth)
            : a.Ground.Left.CompareTo(b.Ground.Left);

    /// <summary>
    /// Нарисовать слой земли: воду (озеро и реку). Всё остальное — деревья, камни, дома,
    /// жители — стоит на земле и рисуется отдельными спрайтами поверх (см. <see cref="DrawProps"/>).
    /// </summary>
    private void DrawWaterLayer(int selectedObjectId, SKCanvas canvas)
    {
        foreach (var entity in _snapshot.Obstacles)
        {
            if (entity.Kind is not (ObstacleKind.Lake or ObstacleKind.River))
                continue;

            var highlight = HighlightOf(entity.ObjectId, selectedObjectId);
            var brush = Brushes.ObstaclePaint(entity.Kind, highlight);

            var rect = ToScreenRect(entity.Rect);
            DrawScreenRect(canvas, ref rect, brush);

            if (highlight == Highlight.Selected)
                DrawInfo(canvas, rect, entity.ObjectId);
        }
    }

    private void DrawPathsLayer(int selectedObjectId, SKCanvas canvas)
    {
        foreach (var entity in _snapshot.PathParts)
        {
            var highlight = HighlightOf(entity.ObjectId, selectedObjectId);
            var brush = entity switch
            {
                PathPartEntity p when p.IsRebuilt == true => Brushes.RebuiltPath,
                PathPartEntity p when p.IsFrozen == true => Brushes.FrozenPath,
                _ when highlight == Highlight.Selected => Brushes.SelectedPath,
                _ when highlight == Highlight.Related => Brushes.RelatedPath,
                _ => Brushes.Path
            };

            var points = ToSKPoints(entity.A, entity.B);
            ApplyRenderScale(ref points);
            DrawLine(canvas, points, brush);
        }
    }

    /// <summary>
    /// Деревья, камни и дома — от дальнего к ближнему. Порядок по земле: объект, который
    /// стоит ниже на карте, ближе к смотрящему, и рисуется поверх того, что за ним. Иначе
    /// крона дерева из глубины леса перекрывала бы ствол переднего, и глубина читалась бы
    /// наоборот.
    /// </summary>
    private void DrawProps(int selectedObjectId, SKCanvas canvas)
    {
        CollectProps();

        _props.Sort(FarthestFirst);

        foreach (var prop in _props)
            DrawProp(canvas, prop, selectedObjectId);
    }

    /// <summary>Собрать видимые объекты в очередь отрисовки (список переиспользуется между кадрами).</summary>
    private void CollectProps()
    {
        _props.Clear();

        var visible = new SKRect(0, 0, Width, Height);

        foreach (var entity in _snapshot.Obstacles)
        {
            var kind = entity.Kind switch
            {
                ObstacleKind.Forest => PropKind.Tree,
                ObstacleKind.Rock => PropKind.Rock,
                _ => (PropKind?)null,   // ствол едет вместе с кроной, вода уже на земле
            };

            if (kind is null)
                continue;

            var ground = ToScreenRect(entity.Rect);

            if (!IsSpriteVisible(ground, SpritePainter.UpFactor(entity.Kind), visible))
                continue;

            _props.Add(new Prop(entity.Rect.Bottom, entity.ObjectId, kind.Value, ground));
        }

        foreach (var entity in _snapshot.Buildings)
        {
            var kind = entity.Type == BuildingType.Hut ? PropKind.Hut : PropKind.House;
            var up = SpritePainter.UpFactor(UpFor(kind));
            var ground = ToScreenRect(entity.Rect);

            if (!IsSpriteVisible(ground, up, visible))
                continue;

            _props.Add(new Prop(entity.Rect.Bottom, entity.ObjectId, kind, ground));
        }

        // Ветки лежат на земле и едут в руках — их место меняется каждый тик, поэтому
        // они в общей очереди «стоящего на земле», а не в слое воды/маршрутов.
        foreach (var entity in _snapshot.Branches)
        {
            // ветка в руках рисуется поверх жителей (см. DrawCarriedBranches): в общем слое
            // её закрывал бы корпус несущего и было бы видно одни кончики
            if (entity.Carried)
                continue;

            // ветка, которая ещё летит с кроны, рисуется выше своего места: это видно
            var ground = ToScreenRect(Lifted(entity.Rect, Animated ? entity.FallHeight : 0));

            if (!IsSpriteVisible(ground, SpritePainter.UpFactor(SpriteKind.Branch), visible))
                continue;

            _props.Add(new Prop(entity.Rect.Bottom, entity.ObjectId, PropKind.Branch, ground));
        }
    }

    /// <summary>Прямоугольник, поднятый над землёй (ветка ещё летит с кроны).</summary>
    private static RectI Lifted(RectI rect, int height) =>
        height <= 0 ? rect : new RectI(new PointI(rect.TopLeft.X, rect.TopLeft.Y - height), rect.Size);

    /// <summary>
    /// Попадает ли спрайт в кадр: фигура стоит на земле и уходит вверх, поэтому проверять
    /// нужно не прямоугольник подошвы, а его продолжение вверх — иначе высокое дерево у
    /// нижнего края экрана исчезало бы, как только его подошва уезжает из кадра.
    /// </summary>
    private static bool IsSpriteVisible(SKRect ground, float upFactor, SKRect visible)
    {
        var extend = ground.Height * upFactor;
        var bounds = new SKRect(ground.Left, ground.Top - extend, ground.Right, ground.Bottom);

        return bounds.IntersectsWith(visible);
    }

    private void DrawProp(SKCanvas canvas, in Prop prop, int selectedObjectId)
    {
        var highlight = HighlightOf(prop.Id, selectedObjectId);
        var selected = highlight == Highlight.Selected;
        var related = highlight == Highlight.Related;

        switch (prop.Kind)
        {
            case PropKind.Tree:
                SpritePainter.DrawTree(
                    canvas, prop.Ground,
                    Brushes.ObstaclePaint(ObstacleKind.Forest, highlight),
                    selected ? Brushes.SelectedForestEdge : related ? Brushes.RelatedForestEdge : Brushes.ForestEdge,
                    Brushes.ObstaclePaint(ObstacleKind.Trunk, highlight),
                    prop.Id,
                    ShakeOf(prop.Id));
                break;

            case PropKind.Rock:
                SpritePainter.DrawRock(
                    canvas, prop.Ground,
                    Brushes.ObstaclePaint(ObstacleKind.Rock, highlight),
                    selected ? Brushes.SelectedRockShadow : related ? Brushes.RelatedRockShadow : Brushes.RockShadow,
                    prop.Id);
                break;

            case PropKind.House:
                SpritePainter.DrawHouse(
                    canvas, prop.Ground,
                    selected ? Brushes.SelectedBuildingWall : related ? Brushes.RelatedBuildingWall : Brushes.BuildingWall,
                    selected ? Brushes.SelectedBuilding : related ? Brushes.RelatedBuilding : Brushes.Building);
                break;

            case PropKind.Hut:
                SpritePainter.DrawHut(
                    canvas, prop.Ground,
                    selected ? Brushes.SelectedHut : related ? Brushes.RelatedHut : Brushes.Hut,
                    Brushes.HutEntrance);
                break;

            case PropKind.Branch:
                SpritePainter.DrawBranch(
                    canvas, prop.Ground,
                    selected ? Brushes.SelectedBranch : related ? Brushes.RelatedBranch : Brushes.Branch,
                    prop.Id);
                break;
        }

        // имя — только у выбранного: у связанных объектов подписи закрыли бы карту
        if (selected)
            DrawLabelAboveSprite(canvas, prop.Ground, SpritePainter.UpFactor(UpFor(prop.Kind)), prop.Id);
    }

    /// <summary>Какой силуэт у объекта очереди: по нему берётся высота спрайта для тапа и подписи.</summary>
    private static SpriteKind UpFor(PropKind kind) => kind switch
    {
        PropKind.Tree => SpriteKind.Tree,
        PropKind.Rock => SpriteKind.Rock,
        PropKind.Hut => SpriteKind.Hut,
        _ => SpriteKind.House,
    };

    /// <summary>
    /// Жители — поверх всего: под кроной человека иначе не видно, а именно за ними и следят.
    /// Фигура у жителя одна и та же, меняется только цвет (выбранный — светлее);
    /// отдыхающий сидит, спящий лежит, а идущий шагает (см. <see cref="SpritePainter.DrawHuman"/>).
    /// </summary>
    private void DrawHumans(int selectedObjectId, SKCanvas canvas)
    {
        foreach (var entity in _snapshot.Humans)
        {
            var highlight = HighlightOf(entity.ObjectId, selectedObjectId);
            var isSelected = highlight == Highlight.Selected;
            var rect = ToScreenRect(entity.Rect);

            SpritePainter.DrawHuman(canvas, rect,
                highlight switch
                {
                    Highlight.Selected => Brushes.SelectedHuman,
                    Highlight.Related => Brushes.RelatedHuman,
                    _ => Brushes.Human,
                },
                entity.Pose, entity.ObjectId,
                Animated ? entity.Action : HumanAction.Idle,
                Phase);

            if (isSelected)
                DrawLabelAboveSprite(canvas, rect,
                    SpritePainter.UpFactor(SpriteKind.Human, entity.Pose), entity.ObjectId);
        }
    }

    /// <summary>
    /// Считаем ли анимации в этом кадре: на ускорении выше <see cref="AnimatedSpeedLimit"/>
    /// фигуры рисуются в статичных позах.
    /// </summary>
    private bool Animated => ShowAnimations && GetSpeed() <= AnimatedSpeedLimit;

    /// <summary>
    /// Часы анимации — время мира из снапшота. Поэтому на паузе картинка замирает вместе
    /// с миром, а на ускорении анимация идёт вместе с ним.
    /// </summary>
    private float Phase => (float)_snapshot.WorldSeconds;

    /// <summary>
    /// Качание трясущегося дерева: −1…1, у каждого дерева своя фаза. Дерево узнаёт от
    /// снапшота, что его трясут (см. <c>EntitySnapshot.ShakenTrees</c>).
    /// </summary>
    private float ShakeOf(int id)
    {
        if (!Animated || !IsShaken(id))
            return 0f;

        return MathF.Sin(Phase * 7f + id % 17);
    }

    /// <summary>
    /// Как показать объект: обычный, выбранный тапом или связанный с выбранным. Связанные
    /// (шалаш выбранного жителя, дерево выбранной ветки) подсвечиваются жёлтым — см.
    /// <see cref="Highlight"/>.
    /// </summary>
    private Highlight HighlightOf(int objectId, int selectedObjectId) =>
        objectId == selectedObjectId ? Highlight.Selected
        : _snapshot.RelatedIds.Contains(objectId) ? Highlight.Related
        : Highlight.None;

    /// <summary>Трясут ли это дерево прямо сейчас (список короткий, словарь не нужен).</summary>
    private bool IsShaken(int id)
    {
        foreach (var shaken in _snapshot.ShakenTrees)
        {
            if (shaken == id)
                return true;
        }

        return false;
    }

    /// <summary>Подпись — над верхом спрайта, а не над подошвой: иначе текст закрывал бы объект.</summary>
    private void DrawLabelAboveSprite(SKCanvas canvas, SKRect ground, float upFactor, int objectId)
    {
        var top = ground.Bottom - ground.Height * upFactor;

        DrawInfo(canvas, new SKRect(ground.MidX, top, ground.MidX, top), objectId);
    }

    private void DrawEntities(int selectedObjectId, SKCanvas canvas)
    {
        // Слои снизу вверх: земля и вода → маршруты → то, что стоит на земле → жители.
        DrawWaterLayer(selectedObjectId, canvas);

        if (DrawPaths)
            DrawPathsLayer(selectedObjectId, canvas);

        DrawProps(selectedObjectId, canvas);
        DrawHumans(selectedObjectId, canvas);
        DrawCarriedBranches(selectedObjectId, canvas);
    }

    /// <summary>
    /// Ветки в руках: на уровне рук (подняты над подошвой, см. <see cref="BranchEntity.CarryHeight"/>)
    /// и поверх жителей. В общем слое ветку закрывал бы корпус несущего, и на карте было бы
    /// видно только два кончика по бокам — а нести он должен ветку, а не идти рядом с ней.
    /// </summary>
    private void DrawCarriedBranches(int selectedObjectId, SKCanvas canvas)
    {
        foreach (var entity in _snapshot.Branches)
        {
            if (!entity.Carried)
                continue;

            var ground = ToScreenRect(Lifted(entity.Rect, entity.CarryHeight));

            SpritePainter.DrawBranch(
                canvas, ground,
                HighlightOf(entity.ObjectId, selectedObjectId) switch
                {
                    Highlight.Selected => Brushes.SelectedBranch,
                    Highlight.Related => Brushes.RelatedBranch,
                    _ => Brushes.Branch,
                },
                entity.ObjectId);
        }
    }

    protected virtual void DrawInfo(SKCanvas canvas, SKRect rect, int objectId)
    {
        using var text = SKTextBlob.Create(LabelFor(objectId), Fonts.Info);
        var textPoint = new SKPoint(rect.Left - text.Bounds.MidX, rect.Top - text.Bounds.Height / 2);

        canvas.DrawText(text, textPoint.X, textPoint.Y, Brushes.Info);
    }

    protected void DrawRect(SKCanvas canvas, ref SKRect rect, SKPaint brush)
    {
        ApplyZoomPan(ref rect);
        DrawScreenRect(canvas, ref rect, brush);
    }

    /// <summary>Прямоугольник снапшота → пиксели картинки (масштаб, зум, панорама).</summary>
    private SKRect ToScreenRect(RectI rect)
    {
        var screen = ToSKRect(rect);
        ApplyRenderScale(ref screen);
        ApplyZoomPan(ref screen);

        return screen;
    }

    /// <summary>
    /// Рисование прямоугольника, который уже в пикселях картинки. Фигура мельче пикселя
    /// раздувается до одного пикселя и бледнеет: на общем виде озеро и русло иначе
    /// пропадали бы совсем.
    /// </summary>
    private void DrawScreenRect(SKCanvas canvas, ref SKRect rect, SKPaint brush)
    {
        if (rect.Right < 0 || rect.Left > Width || rect.Bottom < 0 || rect.Top > Height)
            return;

        ScaleSmallRect(ref rect, ref brush);
        canvas.DrawRect(rect, brush);
    }

    protected void DrawLine(SKCanvas canvas, (SKPoint, SKPoint) points, SKPaint brush)
    {
        ApplyZoomPan(ref points);

        var (a, b) = points;
        canvas.DrawLine(a, b, brush);
    }

    private static void ScaleSmallRect(ref SKRect rect, ref SKPaint brush)
    {
        float wRatio = rect.Width < 1 ? rect.Width : 1;
        float hRatio = rect.Height < 1 ? rect.Height : 1;
        if (wRatio >= 1 && hRatio >= 1)
            return;

        var minRatio = Math.Min(wRatio, hRatio);
        rect.Inflate(wRatio < 1 ? (1 - rect.Width) / 2f : 0, hRatio < 1 ? (1 - rect.Height) / 2f : 0);

        var alpha = (byte)Math.Round(minRatio * 255);
        if (alpha != brush.Color.Alpha)
            brush = Brushes.ChangeColor(brush, brush.Color.WithAlpha(alpha));
    }

    private SKRect ToSKRect(RectI rect)
    {
        return new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private (SKPoint, SKPoint) ToSKPoints(PointI pA, PointI pB)
    {
        var a = new SKPoint(pA.X, pA.Y);
        var b = new SKPoint(pB.X, pB.Y);
        return (a, b);
    }

    private void ApplyRenderScale(ref SKRect rect)
    {
        rect = new SKRect(rect.Left * (float)RenderScale.X, rect.Top * (float)RenderScale.Y, rect.Right * (float)RenderScale.X, rect.Bottom * (float)RenderScale.Y);
    }

    private void ApplyRenderScale(ref (SKPoint, SKPoint) points)
    {
        var (a, b) = points;
        points = (new SKPoint(a.X * (float)RenderScale.X, a.Y * (float)RenderScale.Y), new SKPoint(b.X * (float)RenderScale.X, b.Y * (float)RenderScale.Y));
    }
}
