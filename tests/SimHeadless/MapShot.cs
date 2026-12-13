using SkiaSharp;
using Sim.Model.Entities;
using Sim.Model.Objects.Obstacles;
using Sim.View;
using System;
using System.Collections.Generic;

namespace SimHeadless;

/// <summary>
/// Снимок живого мира той же отрисовкой, что и карта в приложении: деревья, камни, дома,
/// шалаши, ветки и жители. Нужен, чтобы посмотреть на шалаши и склад веток глазами,
/// не поднимая ни телефона, ни десктопной оболочки.
///
/// Рисуется напрямую в SkiaSharp (как <see cref="Sprites"/>), без Avalonia: <see cref="Renderer"/>
/// привязан к таймеру диспетчера и в консольном прогоне не живёт.
/// </summary>
internal static class MapShot
{
    private const int Size = 1100;

    private static readonly SKPaint Ink = new() { Color = new SKColor(0xF0, 0xF0, 0xF0), IsAntialias = true };
    private static readonly SKFont Caption = new(SKTypeface.CreateDefault(), 14);

    private readonly record struct Prop(float Depth, SpriteKind Kind, int Id, SKRect Ground);

    public static void Save(EntitySnapshot snapshot, string path, int mapSize, string caption)
    {
        var scale = (float)Size / Math.Max(1, mapSize);

        var props = new List<Prop>();

        using var bitmap = new SKBitmap(Size, Size);
        using var canvas = new SKCanvas(bitmap);

        canvas.Clear(new SKColor(0x22, 0x22, 0x22));

        // земля и вода — плоские прямоугольники
        foreach (var entity in snapshot.Obstacles)
        {
            if (entity.Kind is ObstacleKind.Lake or ObstacleKind.River)
                canvas.DrawRect(ToScreen(entity.Rect, scale), Brushes.Water);
        }

        foreach (var entity in snapshot.Obstacles)
        {
            var kind = entity.Kind switch
            {
                ObstacleKind.Forest => SpriteKind.Tree,
                ObstacleKind.Rock => SpriteKind.Rock,
                _ => SpriteKind.None,
            };

            if (kind != SpriteKind.None)
                props.Add(new Prop(entity.Rect.Bottom, kind, entity.ObjectId, ToScreen(entity.Rect, scale)));
        }

        foreach (var entity in snapshot.Buildings)
        {
            var kind = entity.Type == BuildingType.Hut ? SpriteKind.Hut : SpriteKind.House;

            props.Add(new Prop(entity.Rect.Bottom, kind, entity.ObjectId, ToScreen(entity.Rect, scale)));
        }

        foreach (var entity in snapshot.Branches)
        {
            var lifted = entity.FallHeight > 0
                ? new Sim.Geometry.RectI(
                    new Sim.Geometry.PointI(entity.Rect.TopLeft.X, entity.Rect.TopLeft.Y - entity.FallHeight),
                    entity.Rect.Size)
                : entity.Rect;

            props.Add(new Prop(entity.Rect.Bottom, SpriteKind.Branch, entity.ObjectId, ToScreen(lifted, scale)));
        }

        props.Sort((a, b) => a.Depth.CompareTo(b.Depth));

        foreach (var prop in props)
        {
            switch (prop.Kind)
            {
                case SpriteKind.Tree:
                    SpritePainter.DrawTree(canvas, prop.Ground, Brushes.Forest, Brushes.ForestEdge, Brushes.Trunk, prop.Id);
                    break;

                case SpriteKind.Rock:
                    SpritePainter.DrawRock(canvas, prop.Ground, Brushes.Rock, Brushes.RockShadow, prop.Id);
                    break;

                case SpriteKind.House:
                    SpritePainter.DrawHouse(canvas, prop.Ground, Brushes.BuildingWall, Brushes.Building);
                    break;

                case SpriteKind.Hut:
                    SpritePainter.DrawHut(canvas, prop.Ground, Brushes.Hut, Brushes.HutEntrance);
                    break;

                case SpriteKind.Branch:
                    SpritePainter.DrawBranch(canvas, prop.Ground, Brushes.Branch, prop.Id);
                    break;
            }
        }

        foreach (var human in snapshot.Humans)
        {
            SpritePainter.DrawHuman(canvas, ToScreen(human.Rect, scale), Brushes.Human,
                human.Pose, human.ObjectId, human.Action, (float)snapshot.WorldSeconds);
        }

        canvas.DrawText(caption, 12, Size - 14, Caption, Ink);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
        using var file = System.IO.File.Create(path);

        data.SaveTo(file);

        Console.WriteLine($"снимок мира: {path}");
    }

    private static SKRect ToScreen(Sim.Geometry.RectI rect, float scale) => new(
        rect.Left * scale, rect.Top * scale, rect.Right * scale, rect.Bottom * scale);
}
