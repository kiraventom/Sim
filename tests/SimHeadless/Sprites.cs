using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;
using Sim.Model.Entities;
using Sim.View;

namespace SimHeadless;

/// <summary>
/// Превью рендера: лист «как выглядят четыре элемента» и сцена из них. Рисуется теми же
/// <see cref="SpritePainter"/> и <see cref="Brushes"/>, что и карта в приложении, поэтому
/// это не эскиз, а то, что действительно будет на экране.
///
/// Масштабы настоящие: карта 2000 клеток — это 200 м, картинка карты на телефоне — 1080 px,
/// то есть на общем виде <c>5.4 · зум</c> пикселя на метр. По этому числу и подписано,
/// во сколько пикселей превращается элемент при каком зуме.
/// </summary>
internal static class Sprites
{
    /// <summary>Ширина картинки карты на телефоне.</summary>
    private const double PhonePixels = 1080;

    /// <summary>Карта 2000×2000 клеток в метрах (клетка — 10 см).</summary>
    private const double MapMeters = 200;

    /// <summary>Цвет земли в игре — на нём и проверяем, как читаются силуэты.</summary>
    private static readonly SKColor Ground = new(0x22, 0x22, 0x22);

    /// <summary>Дневной тинт из рендера: жёлтая плёнка α55 поверх карты.</summary>
    private static readonly SKColor DayTint = new(255, 214, 102, 55);

    private static readonly SKFont TitleFont = new(SKTypeface.CreateDefault(), 17);
    private static readonly SKFont NameFont = new(SKTypeface.CreateDefault(), 15);
    private static readonly SKFont CaptionFont = new(SKTypeface.CreateDefault(), 11);

    private static readonly SKPaint Ink = new() { Color = new SKColor(0xF0, 0xF0, 0xF0), IsAntialias = true };
    private static readonly SKPaint Dim = new() { Color = new SKColor(0x8E, 0x8E, 0x8E), IsAntialias = true };
    private static readonly SKPaint GroundLine = new() { Color = new SKColor(0x3C, 0x3C, 0x3C) };

    /// <summary>Сколько отдыхающих на сцене лежат у стволов.</summary>
    private const int SLEEPERS = 4;

    /// <summary>Пикселей на метр при данном зуме.</summary>
    private static double PixelsPerMeter(float zoom) => PhonePixels / MapMeters * zoom;

    public static int Run(string path)
    {
        using (var sheet = Sheet())
            Save(sheet, path);

        var scenePath = ScenePath(path);

        using (var scene = Scene())
            Save(scene, scenePath);

        Console.WriteLine($"лист элементов: {path}");
        Console.WriteLine($"сцена: {scenePath}");

        return 0;
    }

    private static void Save(SKBitmap bitmap, string path)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var file = System.IO.File.Create(path);

        data.SaveTo(file);
    }

    private static string ScenePath(string path)
    {
        var directory = System.IO.Path.GetDirectoryName(path) ?? ".";
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var extension = System.IO.Path.GetExtension(path);

        return System.IO.Path.Combine(directory, name + "-scene" + extension);
    }

    // --- лист с элементами мира (стоящими и лежащими) -------------------------

    /// <summary>
    /// Что за элемент: подпись, размер, в каких зумах его показывать и в какой позе он
    /// нарисован (для жителя: отдых — сидя, сон — лёжа).
    /// </summary>
    private readonly record struct Row(
        string Name, string Note, double Meters, float[] Zooms, SpriteKind Kind,
        HumanPose Pose = HumanPose.Standing, float Shake = 0f);

    private static SKBitmap Sheet()
    {
        var rows = new[]
        {
            new Row("дерево", "крона 6 м, ствол 0,7 м", 6.0, [1f, 2f, 4f], SpriteKind.Tree),
            new Row("дерево трясут", "крона качается вокруг ствола", 6.0, [1f, 2f, 4f], SpriteKind.Tree, Shake: 1f),
            new Row("камень", "валун 1 м", 1.0, [1f, 8f, 30f], SpriteKind.Rock),
            new Row("дом", "10 × 10 м", 10.0, [1f, 2f, 3f], SpriteKind.House),
            new Row("шалаш", "4 × 4 м, жилище из 30 веток", 4.0, [1f, 4f, 10f], SpriteKind.Hut),
            new Row("ветка", "0,6 м — то, что житель несёт в руках", 0.6, [4f, 16f, 30f], SpriteKind.Branch),
            new Row("житель", "0,5 м в плане", 0.5, [4f, 16f, 30f], SpriteKind.Human),
            new Row("житель сидит", "отдых: ноги по земле, корпус прямой", 0.5, [4f, 16f, 30f], SpriteKind.Human, HumanPose.Sitting),
            new Row("житель лёжа", "сон: поворот на бок вокруг подошвы", 0.5, [4f, 16f, 30f], SpriteKind.Human, HumanPose.Lying),
        };

        const int width = 1060;
        const int labelWidth = 230;
        const int header = 78;
        const int footer = 56;
        const int cellGap = 46;

        var heights = new int[rows.Length];
        var total = header + footer;

        for (int i = 0; i < rows.Length; ++i)
        {
            var widest = rows[i].Meters * PixelsPerMeter(rows[i].Zooms[^1]);
            heights[i] = (int)(widest * SpritePainter.UpFactor(rows[i].Kind, rows[i].Pose)) + 96;
            total += heights[i];
        }

        var bitmap = new SKBitmap(width, total);
        using var canvas = new SKCanvas(bitmap);

        canvas.Clear(Ground);

        DrawText(canvas, "Элементы мира в новом рендере: вид сверху и сбоку", 20, 34, TitleFont, Ink);
        DrawText(canvas, "фигуры нарисованы тем же кодом, что и карта; размеры и масштабы настоящие", 20, 56, CaptionFont, Dim);

        var top = header;

        for (int i = 0; i < rows.Length; ++i)
        {
            var row = rows[i];
            var cellWidth = (width - labelWidth) / row.Zooms.Length;

            DrawText(canvas, row.Name, 20, top + 26, NameFont, Ink);
            DrawText(canvas, row.Note, 20, top + 46, CaptionFont, Dim);
            DrawText(canvas, $"зон: {SpritePainter.UpFactor(row.Kind, row.Pose):0.##} высоты", 20, top + 64, CaptionFont, Dim);

            for (int c = 0; c < row.Zooms.Length; ++c)
            {
                var zoom = row.Zooms[c];
                var pixels = (float)(row.Meters * PixelsPerMeter(zoom));
                var centerX = labelWidth + c * cellWidth + cellWidth / 2f;
                var groundY = top + heights[i] - cellGap;

                DrawText(canvas, $"×{zoom:0}", centerX - 14, top + 20, CaptionFont, Dim);

                canvas.DrawLine(centerX - cellWidth / 2f + 10, groundY, centerX + cellWidth / 2f - 10, groundY, GroundLine);

                var ground = new SKRect(centerX - pixels / 2, groundY - pixels, centerX + pixels / 2, groundY);

                DrawElement(canvas, row.Kind, ground, 7, row.Pose, row.Shake);

                DrawText(canvas, $"{pixels:0} px", centerX - 16, groundY + 18, CaptionFont, Dim);
            }

            top += heights[i];
        }

        DrawText(canvas, "спрайт растёт вместе с зумом: форма читается и на общем виде, и вблизи",
            20, total - 22, CaptionFont, Dim);

        return bitmap;
    }

    /// <summary>Сцена: роща, камни, дома, жители и берег воды — то, как это выглядит вместе.</summary>
    private static SKBitmap Scene()
    {
        const int width = 980;
        const int height = 640;
        const double pixelsPerMeter = 12;

        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);

        canvas.Clear(Ground);

        var rnd = new Random(20260813);

        // вода в углу: берег видно, но она не мешает смотреть на лес
        using (var water = new SKPaint { Color = Brushes.Water.Color })
        {
            canvas.DrawOval(new SKRect(-260, height - 330, 320, height + 220), water);
        }

        var props = new List<(float Depth, SpriteKind Kind, SKRect Ground)>();
        var humans = new List<SKRect>();

        // деревня: дома стоят на прогалине, вокруг — рощи. Один шалаш: рядом с ним
        // лежат ветки — так выглядит житель, который ещё строится.
        var houses = new[] { (X: 545.0, Y: 455.0), (X: 675.0, Y: 495.0), (X: 470.0, Y: 520.0) };
        var hut = (X: 610.0, Y: 570.0);
        var houseSize = (float)(10 * pixelsPerMeter);

        // три рощи: стволы стоят плотно, кроны перекрываются
        var groves = new[]
        {
            (X: 240.0, Y: 190.0, Radius: 175.0),
            (X: 790.0, Y: 210.0, Radius: 150.0),
            (X: 250.0, Y: 430.0, Radius: 140.0),
        };

        foreach (var grove in groves)
        {
            for (int i = 0; i < 11; ++i)
            {
                var angle = rnd.NextDouble() * Math.PI * 2;
                var distance = grove.Radius * Math.Sqrt(rnd.NextDouble());
                var crown = (6 + rnd.NextDouble() * 6) * pixelsPerMeter;

                var x = grove.X + Math.Cos(angle) * distance;
                var y = grove.Y + Math.Sin(angle) * distance * 0.65;

                if (NearHouse(houses, x, y))
                    continue;

                var ground = new SKRect((float)(x - crown / 2), (float)(y - crown), (float)(x + crown / 2), (float)y);
                props.Add((ground.Bottom, SpriteKind.Tree, ground));
            }
        }

        for (int i = 0; i < 9; ++i)
        {
            var size = (float)((0.7 + rnd.NextDouble() * 0.8) * pixelsPerMeter);
            var x = 60 + rnd.NextDouble() * (width - 120);
            var y = 90 + rnd.NextDouble() * (height - 160);
            var ground = new SKRect((float)x - size / 2, (float)y - size, (float)x + size / 2, (float)y);

            props.Add((ground.Bottom, SpriteKind.Rock, ground));
        }

        foreach (var (x, y) in houses)
        {
            var ground = new SKRect((float)x - houseSize / 2, (float)y - houseSize, (float)x + houseSize / 2, (float)y);

            props.Add((ground.Bottom, SpriteKind.House, ground));
        }

        var hutSize = (float)(4 * pixelsPerMeter);
        var hutGround = new SKRect(
            (float)hut.X - hutSize / 2, (float)hut.Y - hutSize,
            (float)hut.X + hutSize / 2, (float)hut.Y);

        props.Add((hutGround.Bottom, SpriteKind.Hut, hutGround));

        // склад у шалаша: ветки лежат кучкой, как их и складывает житель
        for (int i = 0; i < 7; ++i)
        {
            var size = (float)(0.6 * pixelsPerMeter);
            var bx = (float)(hut.X - hutSize * 0.75 + rnd.NextDouble() * hutSize * 1.5);
            var by = (float)(hut.Y + 6 + rnd.NextDouble() * 26);

            props.Add((by, SpriteKind.Branch, new SKRect(bx - size / 2, by - size, bx + size / 2, by)));
        }

        for (int i = 0; i < 14; ++i)
        {
            var size = (float)(0.5 * pixelsPerMeter);
            var x = (float)(380 + rnd.NextDouble() * (width - 420));
            var y = (float)(330 + rnd.NextDouble() * (height - 380));

            humans.Add(new SKRect(x - size / 2, y - size, x + size / 2, y));
        }

        // порядок как на карте: земля → дальние объекты → ближние → жители поверх
        props.Sort((a, b) => a.Depth.CompareTo(b.Depth));

        // отдыхающие у стволов: место сна и отдыха — у самого основания ствола, враскидку
        // влево и вправо от него, чтобы двое под одним деревом не легли друг на друга.
        // Берём только деревья переднего края рощи: в глубине основание ствола закрыто
        // кронами соседей, и житель выглядел бы лежащим на кроне.
        var trees = props.Where(prop => prop.Kind == SpriteKind.Tree).ToList();
        var sleepers = new List<SKRect>();
        var nearer = new List<SKRect>();
        var sleeperSize = (float)(0.5 * pixelsPerMeter);

        for (int i = trees.Count - 1; i >= 0 && sleepers.Count < SLEEPERS; --i)
        {
            var ground = trees[i].Ground;
            var basePoint = new SKPoint(ground.MidX, ground.Bottom);

            if (!nearer.Any(crown => crown.Contains(basePoint)))
            {
                var x = ground.MidX + (sleepers.Count % 2 == 0 ? -1 : 1) * ground.Width * 0.18f;
                var y = ground.Bottom;

                sleepers.Add(new SKRect(x - sleeperSize / 2, y - sleeperSize, x + sleeperSize / 2, y));
            }

            nearer.Add(CrownBounds(ground));
        }

        foreach (var prop in props)
            DrawElement(canvas, prop.Kind, prop.Ground, prop.Ground.MidX.GetHashCode());

        for (int i = 0; i < humans.Count; ++i)
            SpritePainter.DrawHuman(canvas, humans[i], Brushes.Human);

        for (int i = 0; i < sleepers.Count; ++i)
            SpritePainter.DrawHuman(canvas, sleepers[i], Brushes.Human, HumanPose.Lying, i + 3);

        // отдыхающий сидит у шалаша: свой склад рядом, а он присел после ветки
        var restX = (float)(hut.X + hutSize * 0.75);
        var restY = (float)(hut.Y + 14);

        SpritePainter.DrawHuman(canvas,
            new SKRect(restX - sleeperSize / 2, restY - sleeperSize, restX + sleeperSize / 2, restY),
            Brushes.Human, HumanPose.Sitting, 11);

        // несут ветки к шалашу: ветка в руках — на уровне пояса, перед корпусом
        for (int i = 0; i < 2; ++i)
        {
            var carrierX = (float)(hut.X - hutSize * 1.1 - i * sleeperSize * 1.6);
            var carrierY = (float)(hut.Y + 26 + i * 14);

            DrawCarrier(canvas,
                new SKRect(carrierX - sleeperSize / 2, carrierY - sleeperSize, carrierX + sleeperSize / 2, carrierY),
                31 + i);
        }

        using (var tint = new SKPaint { Color = DayTint })
            canvas.DrawRect(new SKRect(0, 0, width, height), tint);

        DrawText(canvas, "роща, камни, дома и жители — 12 px на метр (телефон, зум ≈ ×2); у стволов спят, у шалаша отдыхают сидя, двое несут ветки", 16, height - 18, CaptionFont, Ink);

        return bitmap;
    }

    /// <summary>Житель с веткой в руках: ветка на уровне рук (пояс), см. Branch.CARRY_HEIGHT.</summary>
    private static void DrawCarrier(SKCanvas canvas, SKRect human, int id)
    {
        SpritePainter.DrawHuman(canvas, human, Brushes.Human, HumanPose.Standing, id);

        var pixelsPerMeter = human.Width / 0.5;       // житель — 0,5 м в плане
        var size = (float)(0.6 * pixelsPerMeter);     // ветка — 0,6 м
        var lift = (float)(1.37 * human.Width);       // Branch.CARRY_HEIGHT — в ширинах жителя

        SpritePainter.DrawBranch(
            canvas,
            new SKRect(human.MidX - size / 2, human.Bottom - lift - size, human.MidX + size / 2, human.Bottom - lift),
            Brushes.Branch, id);
    }

    /// <summary>Близко ли к одному из домов: прогалина вокруг деревни остаётся пустой.</summary>
    private static bool NearHouse((double X, double Y)[] houses, double x, double y)
    {
        foreach (var house in houses)
        {
            if ((house.X - x) * (house.X - x) + (house.Y - y) * (house.Y - y) < 165.0 * 165.0)
                return true;
        }

        return false;
    }

    /// <summary>Габарит нарисованной кроны: она растёт вверх от подошвы, а не лежит на земле.</summary>
    private static SKRect CrownBounds(SKRect ground) => new(
        ground.MidX - ground.Width * 0.63f,
        ground.Bottom - ground.Height * 1.45f,
        ground.MidX + ground.Width * 0.63f,
        ground.Bottom - ground.Height * 0.30f);

    private static void DrawElement(
        SKCanvas canvas, SpriteKind kind, SKRect ground, int id,
        HumanPose pose = HumanPose.Standing, float shake = 0f)
    {
        switch (kind)
        {
            case SpriteKind.Tree:
                SpritePainter.DrawTree(canvas, ground, Brushes.Forest, Brushes.ForestEdge, Brushes.Trunk, id, shake);
                break;

            case SpriteKind.Rock:
                SpritePainter.DrawRock(canvas, ground, Brushes.Rock, Brushes.RockShadow, id);
                break;

            case SpriteKind.House:
                SpritePainter.DrawHouse(canvas, ground, Brushes.BuildingWall, Brushes.Building);
                break;

            case SpriteKind.Hut:
                SpritePainter.DrawHut(canvas, ground, Brushes.Hut, Brushes.HutEntrance);
                break;

            case SpriteKind.Branch:
                SpritePainter.DrawBranch(canvas, ground, Brushes.Branch, id);
                break;

            case SpriteKind.Human:
                SpritePainter.DrawHuman(canvas, ground, Brushes.Human, pose, id);
                break;
        }
    }

    private static void DrawText(SKCanvas canvas, string text, float x, float y, SKFont font, SKPaint paint)
    {
        using var blob = SKTextBlob.Create(text, font);

        canvas.DrawText(blob, x, y, paint);
    }
}
