using Avalonia.Platform;
using Sim.Geometry;
using Sim.Model.Entities;
using Sim.Model.Objects.Obstacles;
using SkiaSharp;
using System;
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

    /// <summary>
    /// Нарисовать препятствия одного слоя: кроны (<paramref name="crowns"/>) или всё
    /// остальное. Два слоя — только ради порядка: крона — фон для ствола.
    /// </summary>
    private void DrawObstacles(int selectedObjectId, SKCanvas canvas, bool crowns)
    {
        foreach (var entity in _snapshot.Obstacles)
        {
            if ((entity.Kind == ObstacleKind.Forest) != crowns)
                continue;

            var isSelected = entity.ObjectId == selectedObjectId;
            var brush = Brushes.ObstaclePaint(entity.Kind, isSelected);

            var rect = ToSKRect(entity.Rect);
            ApplyRenderScale(ref rect);
            DrawRect(canvas, ref rect, brush);

            if (isSelected)
                DrawInfo(canvas, rect, entity.ObjectId);
        }
    }

    private void DrawEntities(int selectedObjectId, SKCanvas canvas)
    {
        // Кроны — первыми, всё остальное поверх них: ствол стоит в центре кроны и должен
        // быть виден (он единственный непроходимый), житель под кроной — тоже.
        DrawObstacles(selectedObjectId, canvas, crowns: true);
        DrawObstacles(selectedObjectId, canvas, crowns: false);

        if (DrawPaths)
        {
            foreach (var entity in _snapshot.PathParts)
            {
                var isSelected = entity.ObjectId == selectedObjectId;
                var brush = entity switch
                {
                    PathPartEntity p when p.IsRebuilt == true => Brushes.RebuiltPath,
                    PathPartEntity p when p.IsFrozen == true => Brushes.FrozenPath,
                    {} when isSelected => Brushes.SelectedPath,
                    _ => Brushes.Path
                };

                var points = ToSKPoints(entity.A, entity.B);
                ApplyRenderScale(ref points);
                DrawLine(canvas, points, brush);
            }
        }

        foreach (var entity in _snapshot.Areas)
        {
            var isSelected = entity.ObjectId == selectedObjectId;
            if (!isSelected)
                continue;

            var brush = Brushes.Area;

            var rect = ToSKRect(entity.Rect);
            ApplyRenderScale(ref rect);
            DrawRect(canvas, ref rect, brush);
        }

        foreach (var entity in _snapshot.Humans)
        {
            var isSelected = entity.ObjectId == selectedObjectId;
            var brush = isSelected ? Brushes.SelectedHuman : Brushes.Human;

            var rect = ToSKRect(entity.Rect);
            ApplyRenderScale(ref rect);
            DrawRect(canvas, ref rect, brush);

            if (isSelected)
                DrawInfo(canvas, rect, entity.ObjectId);
        }

        foreach (var entity in _snapshot.Buildings)
        {
            var isSelected = entity.ObjectId == selectedObjectId;
            var brush = isSelected ? Brushes.SelectedBuilding : Brushes.Building;

            var rect = ToSKRect(entity.Rect);
            ApplyRenderScale(ref rect);
            DrawRect(canvas, ref rect, brush);

            if (isSelected)
                DrawInfo(canvas, rect, entity.ObjectId);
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
