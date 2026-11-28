using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;
using Sim.Utils;

namespace Sim.Model;

internal class PathBuilder(ILogger<PathBuilder> logger, Map map, RaycasterFactory raycasterFactory, int movableId, Size movableSize)
{
    private const double EVADE_DISTANCE_MODIFIER = 2.0;

    /// <summary>Предел рекурсии дробления луча — защита от бесконечного обхода одного угла.</summary>
    private const int MAX_SPLIT_DEPTH = 32;

    /// <summary>Сколько узлов просматриваем при слиянии пути (с конца): дальше дороже, чем полезнее.</summary>
    private const int MAX_MERGE_CANDIDATES = 8;

    /// <summary>Во сколько раз «дороже» угол, расположенный с противоположной от цели стороны.</summary>
    private const double BACKTRACK_PENALTY = 2.0;

    /// <summary>Сколько раз пробуем найти свободный угол, отходя всё дальше от стены.</summary>
    private const int EVADE_PASSES = 3;
    private Size EvadeDist { get; } = movableSize * EVADE_DISTANCE_MODIFIER;

    public bool TryBuildPath(Point from, Point to, out Path path)
    {
        path = new Path(from, to);
        var pathBuilt = SplitLine(path, path.StartNode, path.EndNode);
        if (!pathBuilt)
            return false;

        MergeLine(path);
        path.AimAtFirstNode();
        return true;
    }

    private bool SplitLine(Path path, LinkedListNode<Point> start, LinkedListNode<Point> end, int depth = 0)
    {
        if (depth > MAX_SPLIT_DEPTH)
        {
            logger.LogWarning("Path split depth limit reached for movable {Id}, path is probably broken!", movableId);
            return false;
        }

        var raycaster = raycasterFactory.Build(movableId);
        var result = raycaster.Cast(start.Value, end.Value);
        if (!result.HasHit())
            return true;

        var objRect = map[result.Hit.Id];
        if (objRect.Contains(end.Value))
            return true;

        // цель стоит вплотную к стене (в «полосе обхода») — идём напрямую, иначе путь дробится
        // об это же препятствие до предела рекурсии и никогда не строится
        if (InflatedRect(objRect).Contains(end.Value))
            return true;

        var point = ChooseEvadePoint(path, objRect, start.Value, end.Value);

        if (point.IsInvalid())
        {
            logger.LogDebug("Can't find evade point for movable {Id} near {Target}, task will be dropped", movableId, end.Value);
            return false;
        }

        var newNode = path.AddAfter(start, point);
        var hasBuiltStart = SplitLine(path, start, newNode, depth + 1);
        var hasBuiltEnd = SplitLine(path, newNode, end, depth + 1);

        return hasBuiltStart && hasBuiltEnd;
    }

    /// <summary>Держит точку обхода внутри карты: центр объекта не может выйти за границы.</summary>
    private Point FitToMap(Point point)
    {
        var size = map[movableId].Size;
        var halfWidth = size.Width / 2;
        var halfHeight = size.Height / 2;

        return new Point(
            Math.Clamp(point.X, halfWidth, 1 - halfWidth),
            Math.Clamp(point.Y, halfHeight, 1 - halfHeight));
    }

    /// <summary>Прямоугольник, расширенный на размер подвижного объекта.</summary>
    private Rect InflatedRect(Rect rect) => new(rect.Pos, rect.Size + map[movableId].Size);

    private void MergeLine(Path path)
    {
        var node = path.StartNode;

        while (node is not null)
        {
            var farthestVisible = FindFarthestVisible(path, node);

            if (farthestVisible is not null && farthestVisible != node.Next)
            {
                while (node.Next != farthestVisible)
                    path.Remove(node.Next);
            }

            node = node.Next;
        }
    }

    /// <summary>Самый дальний узел, до которого из node видно напрямую (перебор от конца пути).</summary>
    private LinkedListNode<Point> FindFarthestVisible(Path path, LinkedListNode<Point> node)
    {
        var candidate = path.EndNode;
        var attempts = 0;

        while (candidate is not null && candidate != node && attempts < MAX_MERGE_CANDIDATES)
        {
            ++attempts;
            var raycaster = raycasterFactory.Build(movableId);
            if (!raycaster.Cast(node.Value, candidate.Value).HasHit())
                return candidate;

            candidate = candidate.Previous;
        }

        return null;
    }

    private bool CheckPoint(Point point)
    {
        var targetRect = new Rect(point, map[movableId].Size);
        Rect.ClampToMap(ref targetRect);

        var grid = map.GetAreaGrid(targetRect);
        return map.CanPlaceForPath(grid, targetRect);
    }

    /// <summary>
    /// Через какой угол обходить препятствие: кандидаты — четыре угла прямоугольника, расширенного
    /// на EvadeDist, берём самый «дешёвый» по длине обхода. Углы, которые уже есть в пути,
    /// пропускаем — иначе обход одного и того же угла зацикливается.
    /// </summary>
    private Point ChooseEvadePoint(Path path, Rect objectRect, Point start, Point end)
    {
        // в плотной застройке угол у самой стены может быть занят соседним препятствием —
        // тогда пробуем отойти дальше
        for (int pass = 1; pass <= EVADE_PASSES; ++pass)
        {
            var point = ChooseEvadePoint(path, objectRect, start, end, EvadeDist * pass);

            if (!point.IsInvalid())
                return point;
        }

        return Point.INVALID;
    }

    private Point ChooseEvadePoint(Path path, Rect objectRect, Point start, Point end, Size distance)
    {
        var left = objectRect.Left - distance.Width;
        var right = objectRect.Right + distance.Width;
        var top = objectRect.Top - distance.Height;
        var bottom = objectRect.Bottom + distance.Height;
        var center = objectRect.Center;

        var bestPoint = Point.INVALID;
        var bestLength = double.MaxValue;

        for (int i = 0; i < 4; ++i)
        {
            var corner = i switch
            {
                0 => new Point(left, top),
                1 => new Point(left, bottom),
                2 => new Point(right, top),
                _ => new Point(right, bottom),
            };

            // угол может торчать за карту — тогда житель до него никогда не дойдёт и застрянет
            corner = FitToMap(corner);

            if (corner == bestPoint || IsPointInPath(path, corner) || !CheckPoint(corner))
                continue;

            var length = (corner - start).Length + (end - corner).Length;

            // угол за препятствием (по другую сторону от цели) штрафуем, чтобы не ходить назад
            if ((corner.X - center.X) * (end.X - center.X) < 0 && (corner.Y - center.Y) * (end.Y - center.Y) < 0)
                length *= BACKTRACK_PENALTY;

            if (length >= bestLength)
                continue;

            bestLength = length;
            bestPoint = corner;
        }

        return bestPoint;
    }

    private bool IsPointInPath(Path path, Point point)
    {
        var node = path.StartNode;
        while (node != null)
        {
            if (CMP.Equals(node.Value, point))
                return true;
            node = node.Next;
        }
        return false;
    }

}
