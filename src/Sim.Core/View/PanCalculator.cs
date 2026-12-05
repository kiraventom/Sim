using Sim.Geometry;
using SkiaSharp;
using System;

namespace Sim.View;

/// <summary>
/// Панорама карты. Состояние — «насколько сдвинутое содержимое видно», в долях размера
/// вида (<see cref="RelTopLeft"/>: 0 — левый/верхний край картинки, 1 — сдвиг на весь экран).
///
/// Так исторически сложилось для клавиш десктопа (H J K L сдвигают на 0.2 экрана).
/// Для жестов удобнее абсолютные пиксели картинки — <c>AbsTopLeft</c>.
/// </summary>
public class PanCalculator
{
    public Point RelTopLeft { get; private set; }

    /// <summary>Сдвиг содержимого в пикселях картинки (то, что вычитается при отрисовке).</summary>
    public SKPoint AbsTopLeft(int viewWidth, int viewHeight)
        => new(viewWidth * (float)RelTopLeft.X, viewHeight * (float)RelTopLeft.Y);

    public SKPoint GetAbsTopLeft(Renderer renderer) => AbsTopLeft(renderer.Width, renderer.Height);

    public void SetAbsTopLeft(SKPoint abs, int viewWidth, int viewHeight)
    {
        if (viewWidth <= 0 || viewHeight <= 0)
            return;

        RelTopLeft = new Point(abs.X / (double)viewWidth, abs.Y / (double)viewHeight);
    }

    /// <summary>
    /// Сдвиг пальцем: содержимое едет за пальцем, то есть «окно» уезжает в обратную сторону.
    /// </summary>
    public void DragByPixels(SKPoint fingerDelta, int viewWidth, int viewHeight, float zoom)
    {
        var abs = AbsTopLeft(viewWidth, viewHeight);

        SetAbsTopLeft(Clamp(new SKPoint(abs.X - fingerDelta.X, abs.Y - fingerDelta.Y), viewWidth, viewHeight, zoom),
            viewWidth, viewHeight);
    }

    /// <summary>
    /// Не даём утащить карту за край: при зуме z содержимое занимает [0, size·z], и сдвиг
    /// не может быть больше этой разницы. Если содержимое меньше вида — сдвиг нулевой.
    /// </summary>
    public static SKPoint Clamp(SKPoint abs, int viewWidth, int viewHeight, float zoom)
    {
        var maxX = Math.Max(0, viewWidth * zoom - viewWidth);
        var maxY = Math.Max(0, viewHeight * zoom - viewHeight);

        return new SKPoint(Math.Clamp(abs.X, 0, maxX), Math.Clamp(abs.Y, 0, maxY));
    }

    public void ApplyPan(Renderer renderer, ref SKRect p) => p.Offset(GetAbsTopLeft(renderer).Negate());
    public void ApplyPan(Renderer renderer, ref (SKPoint, SKPoint) p)
    {
        var (a, b) = p;
        a.Offset(GetAbsTopLeft(renderer).Negate());
        b.Offset(GetAbsTopLeft(renderer).Negate());
        p = (a, b);
    }

    public void Move(Point relOffset) => RelTopLeft += relOffset;

    public void Reset() => RelTopLeft = new Point(0, 0);
}
