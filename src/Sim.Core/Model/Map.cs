using Microsoft.Extensions.Logging;
using Sim.Geometry;
using Sim.Model.Objects;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sim.Model;

internal class Map
{
    public const int AREAS_COUNT = 15;

    /// <summary>Габаритный прямоугольник объекта (по нему идут занятия мест и подсказка областей).</summary>
    private readonly Dictionary<int, Rect> _rects = [];

    /// <summary>Из чего объект состоит: у препятствий это несколько клипающихся прямоугольников.</summary>
    private readonly Dictionary<int, Rect[]> _parts = [];

    private readonly Area[,] _areas = new Area[AREAS_COUNT, AREAS_COUNT];

    private ILogger<Map> Logger { get; }

    public Func<int, bool> HasCollision { get; set; } = _ => true;

    /// <summary>Блокирует ли объект путь насквозь (сплошные стены). Заполняется из World.</summary>
    public Func<int, bool> BlocksPath { get; set; } = _ => false;

    /// <summary>
    /// Можно ли тут вообще стоять: местность проходима (не глубина озера, не камень).
    /// Проставляется из WorldHost после расчёта <see cref="TerrainGrid"/>.
    /// </summary>
    public Func<Rect, bool> CanStand { get; set; } = _ => true;

    /// <summary>
    /// Объект по id. Ставит World: карта хранит только прямоугольники, а типы объектов
    /// нужны местности и рендеру.
    /// </summary>
    public Func<int, SimObject> ResolveObject { get; set; } = _ => null;

    public Rect this[int id] => Rects.TryGetValue(id, out var rect) ? rect : Rect.INVALID;

    public Map(ILogger<Map> logger)
    {
        Logger = logger;

        for (int i = 0; i < AREAS_COUNT; ++i)
            for (int j = 0; j < AREAS_COUNT; ++j)
                _areas[i, j] = new Area();
    }

    public IReadOnlyDictionary<int, Rect> Rects => _rects;

    /// <summary>Прямоугольники, из которых собран объект.</summary>
    public IReadOnlyList<Rect> Parts(int id) => _parts.TryGetValue(id, out var parts) ? parts : [];

    public bool TryPlace(int id, Rect rect) => TryPlaceShape(id, rect, [rect]);

    /// <summary>
    /// Разместить составную фигуру: все её прямоугольники должны попадать на свободное место,
    /// а в сетку занятости пишется общий габарит.
    /// <paramref name="overlapAllowed"/> — id, с которыми пересекаться можно (река впадает в озеро).
    /// </summary>
    public bool TryPlaceShape(int id, Rect bounds, IReadOnlyList<Rect> parts, IReadOnlyCollection<int> overlapAllowed = null)
    {
        if (_rects.ContainsKey(id))
        {
            Logger.LogDebug("Can't place {Id}, it is already placed", id);
            return false;
        }

        if (parts.Count == 0 || bounds.IsInvalid())
            return false;

        var grid = GetAreaGrid(bounds);

        if (!CanPlace(grid, bounds, id, overlapAllowed))
        {
            Logger.LogDebug("Can't place {Id} to {Pos}, place is taken", id, bounds.Pos);
            return false;
        }

        _rects.Add(id, bounds);
        _parts.Add(id, [.. parts]);

        for (int r = grid.Top; r <= grid.Bottom; ++r)
            for (int c = grid.Left; c <= grid.Right; ++c)
                _areas[r, c].Add(id);

        return true;
    }

    public bool TryMove(int id, Point offset)
    {
        if (offset.IsZero())
            return true;

        if (!_rects.TryGetValue(id, out var oldRect))
        {
            Logger.LogDebug("Can't move {Id}, {Id} is not placed on map", id, id);
            return false;
        }

        var newRect = oldRect.Offset(offset);

        // Прижатие к краю карты — обычное дело (житель упёрся в границу), а TryMove
        // зовётся на каждого подвижного объекта каждый тик. Информационный лог здесь
        // стоил дорого: в живом мире с 30 жителями он писал сотни строк в секунду
        // (console + файл, на Android — logcat + /sdcard), и поток мира буксовал,
        // отчего у ВСЕХ жителей одновременно падала скорость. Только trace.
        if (Rect.ClampToMap(ref newRect) && Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("{NewRect} was clamped to map", newRect);

        // после прижатия к карте фактическое смещение может быть меньше запрошенного
        var effective = newRect.Pos - oldRect.Pos;

        var oldGrid = GetAreaGrid(oldRect);
        var newGrid = GetAreaGrid(newRect);

        if (!CanMove(newGrid, newRect, id))
        {
            Logger.LogDebug("Can't move {Id} to {Pos}, place is taken", id, newRect.Pos);
            return false;
        }

        // горячий путь: без аргументов на бокс, если трассировка выключена
        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Changed {Id} pos from {Old} to {New}, {Offset}", id, oldRect.Pos, newRect.Pos, offset);

        for (int r = oldGrid.Top; r <= oldGrid.Bottom; ++r)
        {
            for (int c = oldGrid.Left; c <= oldGrid.Right; ++c)
            {
                bool inNew = r >= newGrid.Top && r <= newGrid.Bottom && c >= newGrid.Left && c <= newGrid.Right;
                if (!inNew)
                    _areas[r, c].Remove(id);
            }
        }

        _rects[id] = newRect;

        if (!effective.IsZero())
            OffsetParts(id, effective);

        for (int r = newGrid.Top; r <= newGrid.Bottom; ++r)
        {
            for (int c = newGrid.Left; c <= newGrid.Right; ++c)
            {
                bool inOld = r >= oldGrid.Top && r <= oldGrid.Bottom && c >= oldGrid.Left && c <= oldGrid.Right;
                if (!inOld)
                    _areas[r, c].Add(id);
            }
        }

        return true;
    }

    internal RectI GetAreaGrid(Rect rect)
    {
        int startRow = Math.Clamp((int)Math.Floor(rect.Top * AREAS_COUNT), 0, AREAS_COUNT - 1);
        int endRow = Math.Clamp((int)Math.Floor(rect.Bottom * AREAS_COUNT), 0, AREAS_COUNT - 1);
        int startCol = Math.Clamp((int)Math.Floor(rect.Left * AREAS_COUNT), 0, AREAS_COUNT - 1);
        int endCol = Math.Clamp((int)Math.Floor(rect.Right * AREAS_COUNT), 0, AREAS_COUNT - 1);

        return new RectI(new PointI(startCol, startRow), new SizeI(endCol - startCol, endRow - startRow));
    }

    internal IEnumerable<Area> GetAreasByGrid(RectI grid)
    {
        for (int r = grid.Top; r <= grid.Bottom; ++r)
        {
            for (int c = grid.Left; c <= grid.Right; ++c)
            {
                yield return _areas[r, c];
            }
        }
    }

    /// <summary>
    /// Свободно ли место для пути: учитываются блокеры и проходимость местности,
    /// подвижные объекты не мешают.
    /// </summary>
    internal bool CanPlaceForPath(RectI grid, Rect rect)
    {
        if (!CanStand(rect))
            return false;

        foreach (var area in GetAreasByGrid(grid))
        {
            foreach (var existingId in area.ObjectIds)
            {
                // подвижные объекты (жители) цели не мешают, всё остальное — мешает:
                // препятствие может быть проходимым, но стоять в нём никто не должен
                if (!BlocksPath(existingId) && !HasCollision(existingId))
                    continue;

                if (OverlapsBounds(existingId, rect))
                    return false;
            }
        }

        return true;
    }

    internal bool CanPlace(RectI grid, Rect rect, int? id = null, IReadOnlyCollection<int> overlapAllowed = null)
    {
        foreach (var area in GetAreasByGrid(grid))
        {
            foreach (var existingId in area.ObjectIds)
            {
                if (id.HasValue && id.Value == existingId)
                    continue;

                if (overlapAllowed is not null && overlapAllowed.Contains(existingId))
                    continue;

                if (!HasCollision(existingId))
                    continue;

                if (OverlapsBounds(existingId, rect))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Можно ли подвижному объекту встать сюда: мешают только непроходимые насквозь
    /// (дома, камни), а лес и вода движению не мешают — за них отвечает TerrainGrid.
    /// </summary>
    private bool CanMove(RectI grid, Rect rect, int id)
    {
        foreach (var area in GetAreasByGrid(grid))
        {
            foreach (var existingId in area.ObjectIds)
            {
                if (existingId == id || !BlocksPath(existingId))
                    continue;

                var parts = Parts(existingId);

                if (parts.Count == 0)
                {
                    if (this[existingId].Intersects(rect))
                        return false;

                    continue;
                }

                foreach (var part in parts)
                {
                    if (part.Intersects(rect))
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Пустит ли карта шаг на это смещение: новый прямоугольник объекта не залезает
    /// в непроходимые постройки и препятствия.
    ///
    /// Нужно там, где шаг считает местность (<see cref="TerrainGrid"/>) — она про постройки,
    /// появившиеся по ходу мира, знает только приблизительно, по клеткам.
    /// </summary>
    internal bool CanMoveTo(int id, Point offset)
    {
        if (offset.IsZero() || !_rects.TryGetValue(id, out var oldRect))
            return false;

        var newRect = oldRect.Offset(offset);

        Rect.ClampToMap(ref newRect);

        return CanMove(GetAreaGrid(newRect), newRect, id);
    }

    /// <summary>Пересечение с габаритом объекта или с одной из его плит — если плиты нет.</summary>
    private bool OverlapsBounds(int id, Rect rect)
    {
        var parts = Parts(id);

        if (parts.Count == 0)
            return this[id].Intersects(rect);

        foreach (var part in parts)
        {
            if (part.Intersects(rect))
                return true;
        }

        return false;
    }

    private void OffsetParts(int id, Point offset)
    {
        if (!_parts.TryGetValue(id, out var parts))
            return;

        var shifted = new Rect[parts.Length];

        for (int i = 0; i < parts.Length; ++i)
            shifted[i] = parts[i].Offset(offset);

        _parts[id] = shifted;
    }
}
