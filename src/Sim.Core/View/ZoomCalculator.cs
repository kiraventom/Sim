using Sim.Geometry;
using SkiaSharp;
using System;

namespace Sim.View;

/// <summary>
/// Зум карты: множитель, который применяется к содержимому до панорамы
/// (экранная точка = точка картинки · Zoom − сдвиг панорамы).
///
/// Ниже 1 зум не опускается: карта и так вписана целиком, а «меньше экрана» давало
/// чёрные поля и требовало особого клампа панорамы.
/// </summary>
public class ZoomCalculator
{
    private const float FACTOR = 1.2f;

    public const float MIN_ZOOM = 1.0f;

    /// <summary>
    /// Предел приближения. Поднят с 16 до 40, когда мир стал настоящего размера: на карте
    /// 15000×15000 житель в 5 клеток при общем виде — доли пикселя, и рассмотреть район
    /// можно только зумом (на ×40 в экран помещается ≈ 375 клеток).
    /// </summary>
    public const float MAX_ZOOM = 40.0f;

    public float Zoom { get; private set; } = 1.0f;

    /// <summary>Есть ли сейчас зум (для подписи в интерфейсе).</summary>
    public bool IsDefault => Math.Abs(Zoom - MIN_ZOOM) < 1e-3f;

    public Size GetSize(Renderer renderer) => new Size(renderer.Width / Zoom, renderer.Height / Zoom);

    public void ApplyZoom(ref SKRect p)
    {
        p = new SKRect(p.Left * Zoom, p.Top * Zoom, p.Right * Zoom, p.Bottom * Zoom);
    }

    public void ApplyZoom(ref (SKPoint, SKPoint) p)
    {
        var (a, b) = p;
        p = (new SKPoint(a.X * Zoom, a.Y * Zoom), new SKPoint(b.X * Zoom, b.Y * Zoom));
    }

    public void ZoomIn(PanCalculator panCalc)
    {
        var oldZoom = Zoom;
        Zoom = Math.Min(MAX_ZOOM, Zoom * FACTOR);
        AdjustPan(panCalc, oldZoom, Zoom);
    }

    public void ZoomOut(PanCalculator panCalc)
    {
        var oldZoom = Zoom;
        Zoom = Math.Max(MIN_ZOOM, Zoom / FACTOR);
        AdjustPan(panCalc, oldZoom, Zoom);
    }

    /// <summary>
    /// Зум вокруг точки вида (в пикселях картинки): точка под пальцами остаётся на месте.
    /// Именно этого не хватало для пинча — старый зум всегда «тянул» к левому верхнему углу.
    /// </summary>
    public void ZoomAt(float value, SKPoint focal, PanCalculator pan, int viewWidth, int viewHeight)
    {
        value = Math.Clamp(value, MIN_ZOOM, MAX_ZOOM);

        if (Math.Abs(value - Zoom) < 1e-4f)
            return;

        var abs = pan.AbsTopLeft(viewWidth, viewHeight);
        var ratio = value / Zoom;

        // точка картинки под фокусом: (focal + abs) / zoom — она и должна остаться под фокусом
        var target = new SKPoint(
            (focal.X + abs.X) * ratio - focal.X,
            (focal.Y + abs.Y) * ratio - focal.Y);

        Zoom = value;

        pan.SetAbsTopLeft(PanCalculator.Clamp(target, viewWidth, viewHeight, Zoom), viewWidth, viewHeight);
    }

    /// <summary>Масштабирование на кнопку «+»/«−» вокруг центра вида.</summary>
    public void ZoomStep(bool zoomIn, PanCalculator pan, int viewWidth, int viewHeight)
    {
        var center = new SKPoint(viewWidth / 2f, viewHeight / 2f);
        ZoomAt(Zoom * (zoomIn ? FACTOR : 1f / FACTOR), center, pan, viewWidth, viewHeight);
    }

    private void AdjustPan(PanCalculator panCalc, float oldZoom, float newZoom)
    {
        if (oldZoom == newZoom) return;
        var ratio = newZoom / oldZoom;
        var dx = (0.5 + panCalc.RelTopLeft.X) * (ratio - 1);
        var dy = (0.5 + panCalc.RelTopLeft.Y) * (ratio - 1);
        panCalc.Move(new Point(dx, dy));
    }

    public void Reset() => Zoom = 1.0f;
}
