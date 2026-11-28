using Microsoft.Extensions.Logging;
using Sim.Geometry;
using System;

namespace Sim.Model;

internal class Raycaster
{
    /// <summary>Направление считается «нулевым» по оси, если косинус меньше этого.</summary>
    private const double AXIS_EPSILON = 1e-12;

    /// <summary>
    /// Попадания ближе этого не считаем: путь часто начинается ровно в углу обойдённого
    /// препятствия, иначе луч «задевает» его на нулевой дистанции и обход зацикливается.
    /// </summary>
    private const double MIN_HIT_DISTANCE = 1e-9;

    private ILogger<Raycaster> Logger { get; }
    private World World { get; }
    private Map Map { get; }
    private int Id { get; }
    private Size Size { get; }

    public Raycaster(ILogger<Raycaster> logger, World world, Map map, int movableId)
    {
        Logger = logger;
        World = world;
        Map = map;
        Id = movableId;
        Size = map[Id].Size;
    }

    /// <summary>
    /// Пересечение пути подвижного объекта с блокерами: точный луч против прямоугольников,
    /// расширенных на половину размера объекта (Minkowski). Раньше здесь был проход шагом
    /// 1e-4 по всей длине луча — ~5000 итераций на каст, причём точка входа всё равно не
    /// считалась (прямоугольник не успевал войти в препятствие на углах).
    /// </summary>
    public RaycastResult Cast(Point start, Point target)
    {
        var ray = target - start;
        var rayLength = ray.Length;

        if (rayLength == 0)
            return RaycastResult.NO_HITS;

        var direction = ray.Normalize();
        var halfWidth = Size.Width / 2;
        var halfHeight = Size.Height / 2;

        var nearestDist = rayLength;
        var nearestHit = RaycastHit.INVALID;

        foreach (var (id, rect) in Map.Rects)
        {
            if (id == Id)
                continue;

            if (!World.Objects.TryGetValue(id, out var obj) || !obj.BlocksPath)
                continue;

            if (!TryCastToRect(start, direction, rect, halfWidth, halfHeight, out var dist, out var enter))
                continue;

            if (dist <= MIN_HIT_DISTANCE || dist >= nearestDist)
                continue;

            nearestDist = dist;
            nearestHit = new RaycastHit(id, enter);
        }

        if (nearestHit.IsInvalid())
        {
            Logger.LogTrace("Movable {Id} has no hits on {Start}->{Target}", Id, start, target);
            return RaycastResult.NO_HITS;
        }

        return new RaycastResult(nearestHit);
    }

    private static bool TryCastToRect(Point origin, Point direction, Rect rect, double halfWidth, double halfHeight, out double dist, out Point enter)
    {
        var left = rect.Left - halfWidth;
        var right = rect.Right + halfWidth;
        var top = rect.Top - halfHeight;
        var bottom = rect.Bottom + halfHeight;

        var enterDist = 0.0;
        var exitDist = double.MaxValue;

        if (!Slab(origin.X, direction.X, left, right, ref enterDist, ref exitDist))
        {
            dist = 0;
            enter = Point.INVALID;
            return false;
        }

        if (!Slab(origin.Y, direction.Y, top, bottom, ref enterDist, ref exitDist))
        {
            dist = 0;
            enter = Point.INVALID;
            return false;
        }

        if (enterDist > exitDist || enterDist < 0)
        {
            dist = 0;
            enter = Point.INVALID;
            return false;
        }

        dist = enterDist;
        enter = origin + direction * enterDist;
        return true;
    }

    private static bool Slab(double origin, double direction, double min, double max, ref double enterDist, ref double exitDist)
    {
        if (Math.Abs(direction) < AXIS_EPSILON)
            return origin >= min && origin <= max;

        var near = (min - origin) / direction;
        var far = (max - origin) / direction;

        if (near > far)
            (near, far) = (far, near);

        enterDist = Math.Max(enterDist, near);
        exitDist = Math.Min(exitDist, far);

        return enterDist <= exitDist;
    }
}
