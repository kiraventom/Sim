using System;
using System.Collections.Generic;
using Sim.Geometry;
using Sim.Model.Objects;
using Sim.Model.Objects.Buildings;
using Sim.Model.Objects.Obstacles;

namespace Sim.Model;

/// <summary>
/// Местность в виде сетки: во сколько раз здесь медленнее идти и куда сносит течением.
///
/// Зачем сетка, а не «спросить у препятствий на месте»: у озера и реки проходимость
/// зависит не от прямоугольника, а от формы (мелко только у берега) и от течения.
/// Сетка считается один раз на старте и дальше используется и поиском пути, и движением.
/// </summary>
internal sealed class TerrainGrid(Map map, WorldSettings settings) : ICostField
{
    private const byte FREE = 100;
    private const byte BLOCKED = 0;
    private const byte LAKE_MARKER = 255;

    /// <summary>Отметка проходимой воды: мелководье озера и русло реки (×0.5 скорости).</summary>
    private static readonly byte WATER = (byte)Math.Round(TerrainRules.WaterSpeedFactor * 100);

    private readonly List<RiverObstacle> _rivers = [];
    private readonly List<LakeObstacle> _lakes = [];

    /// <summary>
    /// Клетки, где можно стоять в воде. Нужны жителям: «дойти до ближайшего источника
    /// воды» — это поиск по этому списку, а не перебор всей сетки. Список собирается
    /// в <see cref="Build"/> после всех масок: заливка камней могла отрезать часть берега.
    /// </summary>
    private readonly List<int> _waterCells = [];

    private byte[] _speed = [];
    private int _size;

    /// <summary>Сколько клеток по стороне (карта нормализованная, сетка квадратная).</summary>
    public int Size => _size;
    public double CellSize => _size > 0 ? 1.0 / _size : 0;

    /// <summary>Пересчитать местность. Вызывается после расстановки объектов.</summary>
    public void Build()
    {
        // 320 клеток по стороне: этого хватает на деревья (3+ клетки) и полосу берега,
        // а A* по 320×320 в 2.5 раза дешевле, чем по 512×512
        _size = Math.Clamp(Math.Min(settings.MapWidth, settings.MapHeight), 256, 320);
        _speed = new byte[_size * _size];
        Array.Fill(_speed, FREE);
        _rivers.Clear();
        _lakes.Clear();

        MarkPassable();
        SmoothLakes();
        MarkBlockers();
        ClearancePass();

        // стволы — после зазора: их собственное расширение ограничено кроной
        MarkTreeTrunks();
        CollectWater();
    }

    /// <summary>Собрать проходимые клетки воды в список — по нему ищется ближайший водопой.</summary>
    private void CollectWater()
    {
        _waterCells.Clear();

        for (int i = 0; i < _speed.Length; ++i)
        {
            if (_speed[i] == WATER)
                _waterCells.Add(i);
        }
    }

    /// <summary>
    /// Пометить прямоугольник непроходимым уже после <see cref="Build"/>.
    ///
    /// Нужно постройкам, которые появляются по ходу мира: шалаш житель ставит сам, когда
    /// сетка местности давно посчитана. Без этой пометки на месте стены остаётся
    /// «проходимая земля»: житель планирует маршрут в центр своего шалаша, упирается
    /// в стену (движение проверяет карту, а не сетку), не доходит никогда — и задача сна
    /// висит на нём до конца мира.
    /// </summary>
    public void MarkBlocked(Rect rect) => MarkRect(rect, BLOCKED);

    /// <summary>
    /// Ближайшая точка проходимой воды (мелководье озера или русло реки). Возвращает
    /// <see cref="Point.INVALID"/>, если воды на карте нет вовсе.
    /// </summary>
    public Point NearestWaterPoint(Point from)
    {
        var best = Point.INVALID;
        var bestDistance = double.MaxValue;

        foreach (var cell in _waterCells)
        {
            var center = CellCenter(cell);
            var dx = center.X - from.X;
            var dy = center.Y - from.Y;
            var distance = dx * dx + dy * dy;

            if (distance >= bestDistance)
                continue;

            bestDistance = distance;
            best = center;
        }

        return best;
    }

    /// <summary>
    /// Житель — не точка, у него есть ширина (0.005 карты ≈ 2.5 клетки сетки). Если путь
    /// пройдёт вплотную к камню, движение упрётся в него: проверка движения работает
    /// с прямоугольником жителя, а поиск пути — с центрами клеток. Поэтому непроходимые
    /// клетки расширяем на пару клеток — путь сам держит зазор.
    /// </summary>
    private void ClearancePass()
    {
        // зазор задан в клетках мира, а расширяем мы клетки сетки: на 15000×15000 две
        // клетки сетки — это 94 клетки мира, и житель (5 клеток) не смог бы подойти
        // ни к одному камню — весь мир превратился бы в одну непроходимую стену
        var radius = Math.Max(1, (int)Math.Round(settings.Cells(TerrainRules.ClearanceCells) / CellSize));

        var blocked = new List<int>();

        for (int i = 0; i < _speed.Length; ++i)
        {
            if (_speed[i] == BLOCKED)
                blocked.Add(i);
        }

        foreach (var cell in blocked)
        {
            var x = cell % _size;
            var y = cell / _size;

            for (int dy = -radius; dy <= radius; ++dy)
            {
                for (int dx = -radius; dx <= radius; ++dx)
                {
                    var nx = x + dx;
                    var ny = y + dy;

                    if (nx < 0 || ny < 0 || nx >= _size || ny >= _size)
                        continue;

                    _speed[ny * _size + nx] = BLOCKED;
                }
            }
        }
    }

    public double SpeedFactorAt(Point point)
    {
        var cell = CellOf(point);

        if (cell < 0)
            return 1.0;

        return _speed[cell] / 100.0;
    }

    /// <summary>Скорость клетки по индексам — быстрый путь для поиска пути.</summary>
    public double CellSpeed(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _size || y >= _size)
            return 0;

        return _speed[y * _size + x] / 100.0;
    }

    public bool IsPassable(Point point) => SpeedFactorAt(point) > 0;

    /// <summary>
    /// Клетка — проходимая вода или мокрый берег (там медленнее идти). Нужна жителям:
    /// оказавшись в воде по другому делу, они пьют попутно (см. <see cref="Needs.Sip"/>).
    /// </summary>
    public bool IsWet(Point point) => SpeedFactorAt(point) == TerrainRules.WaterSpeedFactor;

    /// <summary>Помещается ли прямоугольник целиком на проходимую местность.</summary>
    public bool IsPassable(Rect rect)
    {
        foreach (var point in SamplePoints(rect))
        {
            if (!IsPassable(point))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Ближайшая сухая проходимая точка: из воды сначала выходим на берег, а уже потом
    /// планируем дорогую дорогу. До берега близко — такой поиск всегда укладывается в бюджет.
    /// </summary>
    public Point NearestDryPoint(Point point, int maxCells = 48)
    {
        var cell = CellOf(point);

        if (cell < 0)
            return Point.INVALID;

        var x = cell % _size;
        var y = cell / _size;

        for (int radius = 1; radius <= maxCells; ++radius)
        {
            for (int dy = -radius; dy <= radius; ++dy)
            {
                for (int dx = -radius; dx <= radius; ++dx)
                {
                    if (Math.Abs(dx) != radius && Math.Abs(dy) != radius)
                        continue;

                    var nx = x + dx;
                    var ny = y + dy;

                    if (nx < 0 || ny < 0 || nx >= _size || ny >= _size)
                        continue;

                    var center = CellCenter(ny * _size + nx);

                    if (CellSpeed(nx, ny) < 0.999 || !DriftAt(center).IsZero())
                        continue;

                    return center;
                }
            }
        }

        return Point.INVALID;
    }

    /// <summary>Снос течением в точке (нулевой вектор, если течения нет).</summary>
    public Point DriftAt(Point point)
    {
        foreach (var river in _rivers)
        {
            if (river.Contains(point))
                return river.DriftAt(point);
        }

        return Point.ZERO;
    }

    /// <summary>
    /// Применить местность к смещению: замедление по скорости клетки плюс снос течением.
    /// Если из-за сноса житель уехал бы в непроходимое (в глубину озера или в камень),
    /// снос отбрасывается — идти своими ногами всегда можно.
    /// </summary>
    public Point Apply(Point pos, Point offset, double timeScale = 1.0)
    {
        var speed = SpeedFactorAt(pos);
        var walk = offset * Math.Clamp(speed, TerrainRules.MinMoveFactor, 1.0);

        // снос течением — тоже «за тик», поэтому на высоком темпе он длиннее
        var drift = DriftAt(pos) * timeScale;

        if (drift.IsZero())
            return walk;

        if (IsPassable(pos + walk + drift))
            return walk + drift;

        return walk;
    }

    public int CellOf(Point point)
    {
        if (point.IsInvalid() || point.IsOnMap() == false)
            return -1;

        var x = Math.Clamp((int)(point.X * _size), 0, _size - 1);
        var y = Math.Clamp((int)(point.Y * _size), 0, _size - 1);
        return y * _size + x;
    }

    /// <summary>Центр клетки по её индексу.</summary>
    public Point CellCenter(int cell)
    {
        var x = cell % _size;
        var y = cell / _size;
        return new Point((x + 0.5) * CellSize, (y + 0.5) * CellSize);
    }

    private void MarkPassable()
    {
        foreach (var id in map.Rects.Keys)
        {
            if (map.ResolveObject(id) is not Obstacle obstacle)
                continue;

            switch (obstacle.Kind)
            {
                // крона (ObstacleKind.Forest) не отмечается вовсе: под ней обычная земля,
                // и сетка должна остаться FREE — крона проходима насквозь
                case ObstacleKind.River when obstacle is RiverObstacle river:
                    _rivers.Add(river);
                    foreach (var part in obstacle.Parts)
                        MarkRect(part, (byte)Math.Round(TerrainRules.WaterSpeedFactor * 100));

                    break;

                case ObstacleKind.Lake when obstacle is LakeObstacle lake:
                    _lakes.Add(lake);

                    foreach (var part in obstacle.Parts)
                        MarkRect(part, LAKE_MARKER);

                    break;
            }
        }
    }

    /// <summary>
    /// Озеро проходимо только у берега: помечаем мелководье по расстоянию до края.
    /// Расстояние считается по клеткам от внешней границы всех плит озера сразу,
    /// поэтому внутренние «швы» между плитами берегом не считаются.
    /// </summary>
    private void SmoothLakes()
    {
        var distance = new int[_speed.Length];
        Array.Fill(distance, int.MaxValue);

        var queue = new Queue<int>();

        for (int i = 0; i < _speed.Length; ++i)
        {
            if (_speed[i] != LAKE_MARKER)
                continue;

            if (IsLakeEdge(i))
            {
                distance[i] = 1;
                queue.Enqueue(i);
            }
        }

        while (queue.Count > 0)
        {
            var cell = queue.Dequeue();
            var x = cell % _size;
            var y = cell / _size;

            for (int d = 0; d < 4; ++d)
            {
                var nx = x + (d == 0 ? -1 : d == 1 ? 1 : 0);
                var ny = y + (d == 2 ? -1 : d == 3 ? 1 : 0);

                if (nx < 0 || ny < 0 || nx >= _size || ny >= _size)
                    continue;

                var next = ny * _size + nx;

                if (_speed[next] != LAKE_MARKER || distance[next] != int.MaxValue)
                    continue;

                distance[next] = distance[cell] + 1;
                queue.Enqueue(next);
            }
        }

        var shore = (byte)Math.Round(TerrainRules.WaterSpeedFactor * 100);
        var bandCells = 0;

        foreach (var lake in _lakes)
            bandCells = Math.Max(bandCells, (int)Math.Ceiling(lake.ShoreBandWidth / CellSize));

        for (int i = 0; i < _speed.Length; ++i)
        {
            if (_speed[i] != LAKE_MARKER)
                continue;

            _speed[i] = distance[i] is > 0 and < int.MaxValue && distance[i] <= bandCells ? shore : BLOCKED;
        }
    }

    private bool IsLakeEdge(int cell)
    {
        var x = cell % _size;
        var y = cell / _size;

        for (int dy = -1; dy <= 1; ++dy)
        {
            for (int dx = -1; dx <= 1; ++dx)
            {
                if (dx == 0 && dy == 0)
                    continue;

                var nx = x + dx;
                var ny = y + dy;

                if (nx < 0 || ny < 0 || nx >= _size || ny >= _size)
                    continue;   // за краем карты не берег: озеро, срезанное границей, там глубокое

                if (_speed[ny * _size + nx] != LAKE_MARKER)
                    return true;
            }
        }

        return false;
    }

    private void MarkBlockers()
    {
        foreach (var id in map.Rects.Keys)
        {
            var obj = map.ResolveObject(id);

            if (obj is null || !obj.BlocksPath)
                continue;

            // стволы деревьев размечаются отдельно (MarkTreeTrunks): их непроходимость
            // нельзя раздувать общим зазором — на крупной сетке один ствол стал бы
            // стеной шире самого дерева
            if (obj is Obstacle { Kind: ObstacleKind.Trunk })
                continue;

            if (obj is Obstacle obstacle)
            {
                foreach (var part in obstacle.Parts)
                    MarkRect(part, BLOCKED);

                continue;
            }

            if (obj is Building)
                MarkRect(map[id], BLOCKED);
        }
    }

    /// <summary>
    /// Разметить стволы деревьев: клетка ствола непроходима, и к ней добавляется
    /// тот же зазор, что и у остальных непроходимых (<see cref="TerrainRules.ClearanceCells"/>),
    /// но не дальше кроны этого же дерева.
    ///
    /// Почему с ограничением: сетка мелкая только на маленьких картах. На 15000 (1.5 км)
    /// клетка сетки — 4.7 м, и зазор в одну клетку раздул бы ствол до 14 м — шире кроны
    /// и шире промежутка между деревьями; роща стала бы непроходимой стеной, хотя по
    /// замыслу сквозь кроны ходить можно.
    /// </summary>
    private void MarkTreeTrunks()
    {
        var clearance = settings.Cells(TerrainRules.ClearanceCells);

        foreach (var id in map.Rects.Keys)
        {
            if (map.ResolveObject(id) is not TrunkObstacle trunk)
                continue;

            var rect = trunk.Trunk;
            var crown = trunk.Crown;

            // расширение вокруг ствола, подрезанное кроной
            var left = Math.Max(rect.Left - clearance, crown.Left);
            var top = Math.Max(rect.Top - clearance, crown.Top);
            var right = Math.Min(rect.Right + clearance, crown.Right);
            var bottom = Math.Min(rect.Bottom + clearance, crown.Bottom);

            // крона меньше ствола с зазором (не бывает, но пусть) — хотя бы сам ствол
            if (right <= left || bottom <= top)
            {
                MarkRect(rect, BLOCKED);
                continue;
            }

            MarkRect(new Rect(left, top, right, bottom), BLOCKED);
        }
    }

    private void MarkRect(Rect rect, byte value)
    {
        if (_size <= 0 || rect.IsInvalid())
            return;

        var x0 = Math.Clamp((int)Math.Floor(rect.Left * _size), 0, _size - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(rect.Right * _size) - 1, x0, _size - 1);
        var y0 = Math.Clamp((int)Math.Floor(rect.Top * _size), 0, _size - 1);
        var y1 = Math.Clamp((int)Math.Ceiling(rect.Bottom * _size) - 1, y0, _size - 1);

        for (int y = y0; y <= y1; ++y)
        {
            var row = y * _size;

            for (int x = x0; x <= x1; ++x)
                _speed[row + x] = value;
        }
    }

    private static IEnumerable<Point> SamplePoints(Rect rect)
    {
        yield return rect.TopLeft;
        yield return rect.TopRight;
        yield return rect.BottomLeft;
        yield return rect.BottomRight;
        yield return rect.Center;
    }
}
