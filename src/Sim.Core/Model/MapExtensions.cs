using System;
using Sim.Geometry;
using Sim.Utils;

namespace Sim.Model;

internal static class MapExtensions
{
    public static Rect RandomFreeRect(this Map map, Size size) 
    {
        for (int i = 0; i < 100; ++i)
        {
            var pos = RND.Point(1.0 - size.Width, 1.0 - size.Height);
            pos += new Point(size.Width / 2, size.Height / 2);
            var rect = new Rect(pos, size);
            var grid = map.GetAreaGrid(rect);
            if (map.CanPlace(grid, rect))
                return rect;
        }

        return Rect.INVALID;
    }

    /// <summary>
    /// Свободный прямоугольник для ЦЕЛИ движения: не накладывается на препятствия,
    /// но может пересекаться с другими подвижными объектами.
    /// </summary>
    public static Rect RandomFreeRectForPath(this Map map, Size size)
    {
        for (int i = 0; i < 100; ++i)
        {
            var pos = RND.Point(1.0 - size.Width, 1.0 - size.Height);
            pos += new Point(size.Width / 2, size.Height / 2);
            var rect = new Rect(pos, size);
            var grid = map.GetAreaGrid(rect);
            if (map.CanPlaceForPath(grid, rect))
                return rect;
        }

        return Rect.INVALID;
    }

    /// <summary>
    /// Свободный прямоугольник для ЦЕЛИ движения **рядом** с точкой: кольца от неё, шаг —
    /// половина размера, до <paramref name="maxDistance"/>.
    ///
    /// Нужен там, где важно не «какой-нибудь свободный», а «рядом»: место под шалаш житель
    /// выбирает вокруг себя (см. <c>HutTask.EnsureSite</c>). Случайная площадка с другого края
    /// карты — это поход через полкарты за каждой веткой, да и дойти до неё ещё надо.
    /// Бросков <see cref="RND"/> не делает: порядок случайных чисел трогать нельзя.
    /// </summary>
    public static Rect NearestFreeRectForPath(this Map map, Point from, Size size, double maxDistance)
    {
        const int directions = 16;

        if (from.IsInvalid() || maxDistance <= 0 || size.Width <= 0 || size.Height <= 0)
            return Rect.INVALID;

        var step = Math.Max(size.Width, size.Height) * 0.5;
        var rings = (int)Math.Ceiling(maxDistance / step);

        // центральный прямоугольник проверяем один раз, остальные — по кольцам
        for (int ring = 0; ring <= rings; ++ring)
        {
            var radius = ring * step;
            var points = ring == 0 ? 1 : directions;

            for (int i = 0; i < points; ++i)
            {
                var angle = 2 * Math.PI * i / directions;
                var rect = new Rect(
                    new Point(from.X + Math.Cos(angle) * radius, from.Y + Math.Sin(angle) * radius), size);

                // у края карты прямоугольник прижимается внутрь: площадка вплотную к границе
                // ничем не хуже такой же в середине
                Rect.ClampToMap(ref rect);

                if (map.CanPlaceForPath(map.GetAreaGrid(rect), rect))
                    return rect;
            }
        }

        return Rect.INVALID;
    }
}

