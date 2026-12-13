using System;
using System.Collections.Generic;
using Sim.Model.Entities;
using Sim.Model.Objects.Obstacles;
using SkiaSharp;

namespace Sim.View;

/// <summary>Какой объект рисуем «стоящим на земле»: у каждого своя высота над подошвой.</summary>
public enum SpriteKind
{
    None,
    Tree,
    Rock,
    House,

    /// <summary>Шалаш: жилище из веток, ниже и уже дома.</summary>
    Hut,

    /// <summary>Ветка на земле (и в руках): тонкая палка, почти плоская.</summary>
    Branch,

    Human,
}

/// <summary>
/// Отрисовка объектов в «виде сверху и сбоку» (как в WorldBox): объект стоит на земле —
/// на низу своего прямоугольника, — а его высота уходит вверх по экрану.
///
/// Зачем так: вид строго сверху читался как карта (дерево — квадрат, дом — квадрат, житель —
/// точка), и силуэты нельзя было отличить друг от друга. Здесь форма и читается: крона над
/// стволом, крыша над стеной, камень с подошвой, человек с головой и ногами.
///
/// Фигуры описаны один раз в своих единицах: **1.0 = ширина объекта на земле**, точка (0, 0) —
/// середина подошвы, вверх — отрицательный Y. На кадре фигура только сдвигается и
/// масштабируется матрицей канвы, поэтому десятки тысяч деревьев на большой карте не создают
/// мусора в куче (снапшот и без того дорогой — см. CONTEXT про этап скорости).
///
/// Силуэты кроны и камня — не одна фигура, а <see cref="ShapeVariants"/> вариантов, выбранных
/// по id объекта: рощи не выглядят штампованными, а у одного и того же дерева крона не
/// «дрожит» от кадра к кадру.
/// </summary>
public static class SpritePainter
{
    /// <summary>Сколько разных силуэтов у кроны и камня.</summary>
    public const int ShapeVariants = 8;

    /// <summary>
    /// Ниже этой ширины силуэт перестаёт читаться (житель на общем виде телефона — меньше
    /// пикселя), и вместо фигуры рисуется точка в 1–2 пикселя: объект должен быть виден.
    /// </summary>
    private const float MinSizePixels = 2f;

    // --- пропорции -----------------------------------------------------------
    // Все числа — в ширинах объекта на земле. Меняя их, помните: высоту спрайта надо
    // править и в UpFactor, иначе тап будет ловить объект не там, где он нарисован.

    /// <summary>Толщина каймы кроны в долях размера дерева (0.035 → 1 px на 32-пиксельной кроне).</summary>
    private const float CrownRim = 0.035f;

    /// <summary>Центр кроны по Y: вокруг него кайма и растягивается, чтобы была ровной со всех сторон.</summary>
    private const float CrownCenterY = -0.95f;

    private const float TreeHeight = 1.42f;   // верх кроны над подошвой
    private const float RockHeight = 0.75f;
    private const float HouseHeight = 1.30f;

    /// <summary>Шалаш: конус из веток в полтора человеческих роста.</summary>
    private const float HutHeight = 1.05f;

    /// <summary>Ветка лежит: над землёй её почти нет — только толщина и отросток.</summary>
    private const float BranchHeight = 0.42f;

    private const float HumanHeight = 2.80f;

    /// <summary>Полуширина фигуры жителя: на столько тело приподнято над землёй, когда лежит.</summary>
    private const float HumanHalfThickness = 0.30f;

    /// <summary>
    /// Насколько лежащий житель выше подошвы: он повёрнут на бок, и над землёй остаётся
    /// только толщина тела. По этому числу UI расширяет вверх область тапа: по лежащему
    /// незачем целиться высоко.
    /// </summary>
    private const float HumanLyingHeight = HumanHalfThickness;

    /// <summary>
    /// Сидящий житель: вдвое ниже стоящего. Дневной отдых он проводит сидя (лежит только
    /// во сне), и по этой высоте UI считает область тапа.
    /// </summary>
    private const float HumanSittingHeight = 1.70f;

    /// <summary>
    /// Насколько спрайт высок в долях размера объекта — по этому UI расширяет область тапа
    /// вверх: пальцем попадают по нарисованному, а не по подошве.
    /// <paramref name="pose" /> — стоит, сидит (отдых) или лежит (сон).
    /// </summary>
    public static float UpFactor(SpriteKind kind, HumanPose pose = HumanPose.Standing) => kind switch
    {
        SpriteKind.Tree => TreeHeight,
        SpriteKind.Rock => RockHeight,
        SpriteKind.House => HouseHeight,
        SpriteKind.Hut => HutHeight,
        SpriteKind.Branch => BranchHeight,
        SpriteKind.Human => pose switch
        {
            HumanPose.Lying => HumanLyingHeight,
            HumanPose.Sitting => HumanSittingHeight,
            _ => HumanHeight,
        },
        _ => 0f,
    };

    /// <summary>То же для препятствия: ствол рисуется вместе с кроной, вода плоская.</summary>
    public static float UpFactor(ObstacleKind kind) => UpFactor(kind switch
    {
        ObstacleKind.Forest => SpriteKind.Tree,
        ObstacleKind.Trunk => SpriteKind.Tree,
        ObstacleKind.Rock => SpriteKind.Rock,
        _ => SpriteKind.None,
    });

    // --- готовые фигуры (в «своих» единицах, см. заголовок) -------------------

    private static readonly SKPath[] Crowns = BuildCrowns();
    private static readonly SKPath[] CrownEdges = BuildCrownEdges();
    private static readonly SKPath[] Rocks = BuildRocks();
    private static readonly SKPath Trunk = BuildTrunk();
    private static readonly SKPath RockShadow = BuildRockShadow();
    private static readonly SKPath HouseWalls = BuildHouseWalls();
    private static readonly SKPath HouseRoof = BuildHouseRoof();
    private static readonly SKPath HutWalls = BuildHutWalls();
    private static readonly SKPath HutEntrance = BuildHutEntrance();
    private static readonly SKPath BranchStick = BuildBranch();
    private static readonly SKPath Human = BuildHuman();
    private static readonly SKPath SittingHuman = BuildSittingHuman();

    /// <summary>
    /// Дерево: ствол от подошвы и крона над ним. Крона — отдельный объект мира (проходима),
    /// ствол — тоже (непроходим), но рисуются они одной фигурой: иначе ствол «висел» бы
    /// в стороне от своей кроны.
    /// </summary>
    /// <param name="ground">Подошва дерева в пикселях канвы (низ кроны).</param>
    /// <param name="shake">
    /// −1…1 — дерево трясут: крона качается вокруг ствола. 0 — стоит спокойно.
    /// </param>
    public static void DrawTree(SKCanvas canvas, SKRect ground, SKPaint crown, SKPaint edge, SKPaint trunk, int id, float shake = 0f)
    {
        var size = ground.Width;

        if (size <= 0)
            return;

        if (size < MinSizePixels)
        {
            DrawDot(canvas, ground, crown, TreeHeight * 0.45f);
            return;
        }

        var x = ground.MidX;
        var y = ground.Bottom;

        // ствол остаётся в земле, качается только крона — так и выглядит тряска
        // (сдвиг — в долях размера объекта: Draw сам умножает его на размер)
        var sway = shake * 0.07f;
        var tilt = shake * 4.5f;

        Draw(canvas, Trunk, size, x, y, trunk);
        Draw(canvas, CrownEdgeFor(id), size, x, y, edge, sway, 0f, tilt);
        Draw(canvas, CrownFor(id), size, x, y, crown, sway, 0f, tilt);
    }

    /// <summary>Камень: тёмная подошва и серый валун над ней.</summary>
    public static void DrawRock(SKCanvas canvas, SKRect ground, SKPaint rock, SKPaint shadow, int id)
    {
        var size = ground.Width;

        if (size <= 0)
            return;

        if (size < MinSizePixels)
        {
            DrawDot(canvas, ground, rock, RockHeight * 0.6f);
            return;
        }

        var x = ground.MidX;
        var y = ground.Bottom;

        Draw(canvas, RockShadow, size, x, y, shadow);
        Draw(canvas, RockFor(id), size, x, y, rock);
    }

    /// <summary>Дом: стена и крыша над ней (крыша шире стены — свес).</summary>
    public static void DrawHouse(SKCanvas canvas, SKRect ground, SKPaint walls, SKPaint roof)
    {
        var size = ground.Width;

        if (size <= 0)
            return;

        if (size < MinSizePixels)
        {
            DrawDot(canvas, ground, roof, HouseHeight * 0.5f);
            return;
        }

        var x = ground.MidX;
        var y = ground.Bottom;

        Draw(canvas, HouseWalls, size, x, y, walls);
        Draw(canvas, HouseRoof, size, x, y, roof);
    }

    /// <summary>
    /// Шалаш: конус из веток и тёмный вход внизу. Ветки — тот же материал, из которого
    /// житель его и собрал, поэтому цвет у шалаша коричневый, а не азур, как у дома.
    /// </summary>
    public static void DrawHut(SKCanvas canvas, SKRect ground, SKPaint branches, SKPaint entrance)
    {
        var size = ground.Width;

        if (size <= 0)
            return;

        if (size < MinSizePixels)
        {
            DrawDot(canvas, ground, branches, HutHeight * 0.5f);
            return;
        }

        var x = ground.MidX;
        var y = ground.Bottom;

        Draw(canvas, HutWalls, size, x, y, branches);
        Draw(canvas, HutEntrance, size, x, y, entrance);
    }

    /// <summary>
    /// Ветка: тонкая палка с отростком. Угол наклона — по id, чтобы десяток веток
    /// у шалаша не выглядел одной и той же палкой.
    /// </summary>
    public static void DrawBranch(SKCanvas canvas, SKRect ground, SKPaint brush, int id)
    {
        var size = ground.Width;

        if (size <= 0)
            return;

        if (size < MinSizePixels)
        {
            DrawDot(canvas, ground, brush, BranchHeight * 0.5f);
            return;
        }

        canvas.Save();
        canvas.Translate(ground.MidX, ground.Bottom);
        canvas.Scale(size, size);
        canvas.RotateDegrees(VariantOf(id, 4) * 18f - 27f);
        canvas.DrawPath(BranchStick, brush);
        canvas.Restore();
    }

    /// <summary>Житель: голова, плечи, руки и ноги одним силуэтом.</summary>
    /// <param name="pose">
    /// Отдых — сидя, сон — лёжа на боку; в обоих случаях фигура ниже, чем у стоящего
    /// (см. <see cref="DrawSittingHuman"/> и <see cref="DrawLyingHuman"/>).
    /// </param>
    /// <param name="id">Номер жителя: по нему выбирается, в какую сторону он лежит.</param>
    /// <param name="action">Что делает: идёт, трясёт дерево или пьёт — по этому он и шевелится.</param>
    /// <param name="phase">
    /// Фаза анимации в секундах мира (обычно часы мира). Фаза от времени, а не от случайного
    /// числа: на паузе житель замирает, а на ускорении анимация идёт вместе с миром.
    /// </param>
    public static void DrawHuman(
        SKCanvas canvas, SKRect ground, SKPaint body,
        HumanPose pose = HumanPose.Standing, int id = 0,
        HumanAction action = HumanAction.Idle, float phase = 0f)
    {
        var size = ground.Width;

        if (size <= 0)
            return;

        if (size < MinSizePixels)
        {
            DrawDot(canvas, ground, body, UpFactor(SpriteKind.Human, pose) * 0.75f);
            return;
        }

        switch (pose)
        {
            case HumanPose.Lying:
                DrawLyingHuman(canvas, ground, body, id);
                return;

            case HumanPose.Sitting:
                DrawSittingHuman(canvas, ground, body, id);
                return;
        }

        // стоя: шаг, тряска и питьё — это лёгкое покачивание фигуры вокруг подошвы
        var (bob, tilt) = action switch
        {
            HumanAction.Walking => (-MathF.Abs(MathF.Sin(phase * 7f)) * 0.05f, MathF.Sin(phase * 7f) * 1.5f),
            HumanAction.Shaking => (0f, MathF.Sin(phase * 9f) * 3.5f),
            HumanAction.Drinking => (0f, 6f + MathF.Sin(phase * 5f) * 2.5f),
            _ => (0f, 0f),
        };

        Draw(canvas, Human, size, ground.MidX, ground.Bottom, body, 0f, bob, tilt);
    }

    /// <summary>
    /// Сидящий житель (дневной отдых): ноги вытянуты по земле, корпус прямо, голова сверху.
    /// Половина фигуры — на земле, поэтому сидящий вдвое ниже стоящего: на карте сразу видно,
    /// что он не идёт, а сидит. В какую сторону вытянуты ноги — по id, чтобы все не сидели
    /// в одну сторону.
    /// </summary>
    private static void DrawSittingHuman(SKCanvas canvas, SKRect ground, SKPaint body, int id)
    {
        var size = ground.Width;

        canvas.Save();
        canvas.Translate(ground.MidX, ground.Bottom);
        canvas.Scale(size, size);

        if (VariantOf(id, 2) == 0)
            canvas.Scale(-1f, 1f);

        canvas.DrawPath(SittingHuman, body);
        canvas.Restore();
    }

    /// <summary>
    /// Лежащий житель: та же фигура, повёрнутая на бок вокруг подошвы. Голова уходит влево
    /// или вправо (по id, чтобы все не лежали в одну сторону), а тело приподнято над линией
    /// земли на свою полуширину — иначе нижняя половина утонула бы в земле.
    /// </summary>
    private static void DrawLyingHuman(SKCanvas canvas, SKRect ground, SKPaint body, int id)
    {
        var size = ground.Width;

        canvas.Save();
        canvas.Translate(ground.MidX, ground.Bottom);
        canvas.Scale(size, size);
        canvas.Translate(0f, -HumanHalfThickness);
        canvas.RotateDegrees(VariantOf(id, 2) == 0 ? 90f : -90f);
        canvas.DrawPath(Human, body);
        canvas.Restore();
    }

    // --- рисование -----------------------------------------------------------

    /// <summary>
    /// Поставить фигуру подошвой в точку (x, y) и растянуть до ширины объекта.
    /// Никакого SKPath на кадр не создаётся: путь общий, меняется только матрица.
    /// <paramref name="dx"/>, <paramref name="dy"/> — сдвиг в долях размера объекта (анимация),
    /// <paramref name="tilt"/> — наклон в градусах вокруг подошвы.
    /// </summary>
    private static void Draw(
        SKCanvas canvas, SKPath shape, float size, float x, float y, SKPaint brush,
        float dx = 0f, float dy = 0f, float tilt = 0f)
    {
        canvas.Save();
        canvas.Translate(x + dx * size, y + dy * size);

        if (tilt != 0f)
            canvas.RotateDegrees(tilt);

        canvas.Scale(size, size);
        canvas.DrawPath(shape, brush);
        canvas.Restore();
    }

    /// <summary>
    /// Объект мельче пикселя: точка в 1–2 пикселя на земле. Тот же приём, что был у
    /// прямоугольников — иначе на общем виде пропадали бы и жители, и камни.
    /// </summary>
    private static void DrawDot(SKCanvas canvas, SKRect ground, SKPaint brush, float heightFactor)
    {
        var width = MathF.Max(1f, MathF.Round(ground.Width));
        var height = MathF.Max(2f, MathF.Round(ground.Width * heightFactor));
        var left = MathF.Round(ground.MidX - width / 2);

        canvas.DrawRect(new SKRect(left, ground.Bottom - height, left + width, ground.Bottom), brush);
    }

    private static SKPath CrownFor(int id) => Crowns[VariantOf(id, Crowns.Length)];

    private static SKPath CrownEdgeFor(int id) => CrownEdges[VariantOf(id, CrownEdges.Length)];

    private static SKPath RockFor(int id) => Rocks[VariantOf(id, Rocks.Length)];

    /// <summary>Устойчивый «номер силуэта» по id объекта: один и тот же от кадра к кадру.</summary>
    private static int VariantOf(int id, int count)
    {
        var hash = (uint)id * 2654435761u;

        return (int)(hash % (uint)count);
    }

    // --- построение фигур ----------------------------------------------------

    private static SKPath BuildTrunk()
    {
        // ствол сужается кверху: так он читается как ствол, а не как столбик
        var path = new SKPath();
        path.MoveTo(-0.075f, 0f);
        path.LineTo(-0.042f, -0.80f);
        path.LineTo(0.042f, -0.80f);
        path.LineTo(0.075f, 0f);
        path.Close();
        return path;
    }

    private static SKPath[] BuildCrowns()
    {
        var shapes = new SKPath[ShapeVariants];

        for (int variant = 0; variant < ShapeVariants; ++variant)
        {
            var rnd = new Random(variant * 7919 + 13);

            // крона — не один эллипс, а несколько перекрывающихся долей: край получается
            // неровным, с выпуклостями, и роща не выглядит полем воздушных шариков
            var path = new SKPath();

            AddLobe(path, 0f, -0.95f, 0.52f, 0.40f, rnd);
            AddLobe(path, -0.20f, -1.06f, 0.31f, 0.28f, rnd);
            AddLobe(path, 0.18f, -1.08f, 0.30f, 0.27f, rnd);
            AddLobe(path, -0.36f, -0.79f, 0.24f, 0.22f, rnd);
            AddLobe(path, 0.35f, -0.78f, 0.24f, 0.21f, rnd);

            shapes[variant] = path;
        }

        return shapes;
    }

    /// <summary>
    /// Кайма кроны — та же фигура, растянутая на <see cref="CrownRim"/> в каждую сторону
    /// вокруг центра кроны. Рисуется под кроной, поэтому видна только по краю: так соседние
    /// кроны не сливаются, а лишних цветов у дерева не появляется.
    /// </summary>
    private static SKPath[] BuildCrownEdges()
    {
        var shapes = new SKPath[Crowns.Length];

        for (int i = 0; i < Crowns.Length; ++i)
        {
            var edge = new SKPath(Crowns[i]);
            var scale = 1f + CrownRim * 2f;

            edge.Transform(SKMatrix.CreateScale(scale, scale, 0f, CrownCenterY));
            shapes[i] = edge;
        }

        return shapes;
    }

    /// <summary>Доля кроны: эллипс с небольшим случайным сдвигом и раздутием.</summary>
    private static void AddLobe(SKPath path, float x, float y, float rx, float ry, Random rnd)
    {
        var dx = x + (float)(rnd.NextDouble() - 0.5) * 0.10f;
        var dy = y + (float)(rnd.NextDouble() - 0.5) * 0.10f;
        var swell = 0.90f + (float)rnd.NextDouble() * 0.22f;

        path.AddOval(new SKRect(
            dx - rx * swell, dy - ry * swell,
            dx + rx * swell, dy + ry * swell));
    }

    private static SKPath[] BuildRocks()
    {
        var shapes = new SKPath[ShapeVariants];

        for (int variant = 0; variant < ShapeVariants; ++variant)
        {
            var rnd = new Random(variant * 6151 + 31);

            // камень — гранёный: прямые рёбра и разный вылет у каждой вершины. Гладкий
            // эллипс читался как «подушка», а не как валун
            var points = BlobPoints(rnd, 0.50f, 0.34f, -0.30f, 0.76f, 1.16f, 10);

            // низ плоский: камень лежит на земле, а не висит
            for (int i = 0; i < points.Length; ++i)
            {
                if (points[i].Y > -0.14f)
                    points[i] = new SKPoint(points[i].X, -0.13f + rnd.NextSingle() * 0.06f);
            }

            shapes[variant] = SmoothClosed(points);
        }

        return shapes;
    }

    private static SKPath BuildRockShadow()
    {
        var path = new SKPath();
        path.AddOval(new SKRect(-0.48f, -0.12f, 0.48f, 0.10f));
        return path;
    }

    private static SKPath BuildHouseWalls()
    {
        var path = new SKPath();
        path.AddRect(new SKRect(-0.45f, -0.62f, 0.45f, 0f));

        // дверь — дырка в стене (обратный обход контура), а не третий цвет: сквозь неё
        // видно землю, и дом читается как дом даже на четырёх пикселях
        path.AddRect(new SKRect(-0.12f, -0.42f, 0.12f, 0f), SKPathDirection.CounterClockwise);

        return path;
    }

    private static SKPath BuildHouseRoof()
    {
        // трапеция: низ шире верха — читается как крыша, увиденная сверху и спереди
        var path = new SKPath();
        path.MoveTo(-0.58f, -0.58f);
        path.LineTo(0.58f, -0.58f);
        path.LineTo(0.30f, -1.26f);
        path.LineTo(-0.30f, -1.26f);
        path.Close();
        return path;
    }

    /// <summary>Шалаш: треугольник от земли до верхушки. Шире, чем высок, — так он и стоит.</summary>
    private static SKPath BuildHutWalls()
    {
        var path = new SKPath();

        path.MoveTo(-0.52f, 0f);
        path.LineTo(0.52f, 0f);
        path.LineTo(0f, -HutHeight);
        path.Close();

        return path;
    }

    /// <summary>Вход в шалаш: тёмный проём внизу — по нему видно, что внутрь можно войти.</summary>
    private static SKPath BuildHutEntrance()
    {
        var path = new SKPath();

        path.MoveTo(-0.18f, 0f);
        path.LineTo(0.18f, 0f);
        path.LineTo(0f, -0.52f);
        path.Close();

        return path;
    }

    /// <summary>Ветка: палка с отростком, в единицах «1.0 = ширина ветки на земле».</summary>
    private static SKPath BuildBranch()
    {
        var path = new SKPath();

        path.MoveTo(-0.50f, -0.04f);
        path.LineTo(-0.12f, -0.16f);
        path.LineTo(0.14f, -0.06f);
        path.LineTo(0.50f, -0.10f);
        path.LineTo(0.50f, -0.20f);
        path.LineTo(0.14f, -0.16f);
        path.LineTo(-0.12f, -0.26f);
        path.LineTo(-0.50f, -0.14f);
        path.Close();

        // отросток: без него ветка читается как щепка
        var twig = new SKPath();
        twig.MoveTo(0.00f, -0.16f);
        twig.LineTo(0.20f, -0.36f);
        twig.LineTo(0.26f, -0.32f);
        twig.LineTo(0.04f, -0.14f);
        twig.Close();

        path.AddPath(twig);

        return path;
    }

    /// <summary>
    /// Сидящая фигура — в тех же единицах (1.0 = ширина жителя на земле), что и стоящая:
    /// таз на земле, ноги вытянуты вперёд, корпус прямой, голова сверху. Рисуется только
    /// для отдыха: сон — это <see cref="Human"/>, повёрнутая на бок.
    /// </summary>
    private static SKPath BuildSittingHuman()
    {
        var path = new SKPath();

        // голова и шея (высота сидящего — 1.7 ширины, то есть вдвое ниже стоящего)
        path.AddOval(new SKRect(-0.24f, -1.62f, 0.24f, -1.14f));

        var neck = new SKPath();
        neck.AddRect(new SKRect(-0.09f, -1.18f, 0.09f, -1.04f));

        // корпус: от плеч к тазу, чуть шире к земле — так видно, что он сидит, а не висит
        var torso = new SKPath();
        torso.MoveTo(-0.28f, -1.05f);
        torso.LineTo(0.28f, -1.05f);
        torso.LineTo(0.34f, -0.30f);
        torso.LineTo(-0.34f, -0.30f);
        torso.Close();

        // ноги: бедро вдоль земли вперёд, голень вниз — колено видно по излому
        var legs = new SKPath();
        legs.MoveTo(-0.32f, -0.36f);
        legs.LineTo(0.16f, -0.36f);
        legs.LineTo(0.50f, -0.18f);
        legs.LineTo(0.50f, -0.02f);
        legs.LineTo(-0.32f, -0.02f);
        legs.Close();

        // рука: от плеча вниз, к колену — без неё силуэт читается как пенёк
        var arm = new SKPath();
        arm.MoveTo(0.20f, -1.00f);
        arm.LineTo(0.38f, -0.94f);
        arm.LineTo(0.44f, -0.42f);
        arm.LineTo(0.26f, -0.40f);
        arm.Close();

        path.AddPath(neck);
        path.AddPath(torso);
        path.AddPath(legs);
        path.AddPath(arm);

        return path;
    }

    private static SKPath BuildHuman()
    {
        var path = new SKPath();

        // голова
        path.AddOval(new SKRect(-0.24f, -2.76f, 0.24f, -2.28f));

        // шея: без неё голова «висит» отдельно от плеч
        var neck = new SKPath();
        neck.AddRect(new SKRect(-0.09f, -2.32f, 0.09f, -2.18f));

        // корпус: плечи чуть шире пояса — силуэт перестаёт быть треугольником
        var torso = new SKPath();
        torso.MoveTo(-0.30f, -2.20f);
        torso.LineTo(0.30f, -2.20f);
        torso.LineTo(0.25f, -1.37f);
        torso.LineTo(-0.25f, -1.37f);
        torso.Close();

        // ноги: просвет между ними широкий — по нему фигура и узнаётся на мелком зуме
        var legs = new SKPath();
        legs.MoveTo(-0.25f, -1.39f);
        legs.LineTo(-0.05f, -1.39f);
        legs.LineTo(-0.03f, -0.02f);
        legs.LineTo(-0.24f, -0.02f);
        legs.Close();
        legs.MoveTo(0.25f, -1.39f);
        legs.LineTo(0.05f, -1.39f);
        legs.LineTo(0.03f, -0.02f);
        legs.LineTo(0.24f, -0.02f);
        legs.Close();

        path.AddPath(neck);
        path.AddPath(torso);
        path.AddPath(legs);

        return path;
    }

    // --- вспомогательное -----------------------------------------------------

    /// <summary>
    /// Точки неровного эллипса вокруг центра (0, <paramref name="centerY"/>): у каждой точки
    /// свой вылет в <paramref name="minScale"/>…<paramref name="maxScale"/> от радиуса.
    /// </summary>
    private static SKPoint[] BlobPoints(Random rnd, float rx, float ry, float centerY, float minScale, float maxScale, int count)
    {
        var points = new SKPoint[count];

        for (int i = 0; i < count; ++i)
        {
            var angle = MathF.PI * 2 * i / count;
            var scale = minScale + (maxScale - minScale) * (float)rnd.NextDouble();

            points[i] = new SKPoint(
                MathF.Cos(angle) * rx * scale,
                centerY + MathF.Sin(angle) * ry * scale);
        }

        return points;
    }

    /// <summary>Замкнутая фигура по точкам через середины отрезков: углов не видно, край живой.</summary>
    private static SKPath SmoothClosed(SKPoint[] points)
    {
        var path = new SKPath();

        path.MoveTo(Middle(points[^1], points[0]));

        for (int i = 0; i < points.Length; ++i)
        {
            var next = points[(i + 1) % points.Length];
            path.QuadTo(points[i], Middle(points[i], next));
        }

        path.Close();
        return path;
    }

    private static SKPoint Middle(SKPoint a, SKPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
}
