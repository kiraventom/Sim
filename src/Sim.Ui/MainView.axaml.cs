using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sim.Host;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Model.Objects;
using Sim.View;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;

namespace SimUi;

/// <summary>
/// Android-замена Sim.View.MainWindow: на Android нет Window, окно задаётся
/// SingleView-lifetime, поэтому тот же код (хост + рендерер + панели) живёт в UserControl.
/// </summary>
public partial class MainView : UserControl
{
    /// <summary>
    /// Мир для телефона задаётся здесь: аргументов командной строки на Android нет.
    /// 1000×1000 — это единицы измерения («клетки»), сам мир нормализованный [0..1]².
    /// </summary>
    private static readonly WorldSettings Settings = new(HumansCount: 20, ObstaclesCount: 160, MapWidth: 1000, MapHeight: 1000);

    private MapRenderer MapRenderer;

    private IHost Host;
    private CancellationTokenSource HostCancellation;
    private IWorldHost WorldHost;
    private DispatcherTimer RefreshTimer;

    private readonly EntitySnapshot _snapshot = new();
    private readonly ObservableCollection<HumanRow> _rows = new();
    private readonly Dictionary<int, HumanRow> _rowsById = new();
    private readonly Dictionary<int, string> _names = new();

    private bool _started;
    private bool _paused;
    private bool _syncingSelection;

    /// <summary>
    /// Рендерер пропускает кадр, если версия снапшота не изменилась. На паузе мир не
    /// тикает, версия стоит — и смена выделения не перерисовывалась. Поэтому свою
    /// прибавку держим здесь и подкидываем её в версию, когда нужен принудительный кадр.
    /// </summary>
    private long _renderBump;

    public MainView()
    {
        InitializeComponent();
        HumansList.ItemsSource = _rows;
        SizeChanged += (_, _) => TryStart();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TryStart();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopSimulation();
        base.OnDetachedFromVisualTree(e);
    }

    private void TryStart()
    {
        if (_started)
            return;

        // До первого layout-прохода Bounds == 0 и размеры картинок неизвестны.
        if (Bounds.Width <= 1 || Bounds.Height <= 1)
            return;

        _started = true;

        try
        {
            StartSimulation();
        }
        catch (Exception e)
        {
            ShowError("Старт симуляции упал", e);
        }
    }

    private void StartSimulation()
    {
        Host = Sim.Host.HostBuilder.Create()
            .UseSettings(Settings)
            .Build();

        HostCancellation = new CancellationTokenSource();
        Host.StartAsync(HostCancellation.Token);

        WorldHost = Host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();

        var dpiScale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

        var mapArea = MapHost.Bounds.Width > 0 ? MapHost.Bounds : Bounds;
        var mapPixels = (int)Math.Max(96, Math.Min(1600, Math.Min(mapArea.Width, mapArea.Height) * dpiScale));

        MapRenderer = new MapRenderer(mapPixels, mapPixels, dpiScale, new ZoomCalculator(), new PanCalculator())
        {
            LabelFor = LabelFor,
            UpdateSnapshot = WorldHost.UpdateSnapshot,
            GetSnapshotVersion = () => WorldHost.SnapshotVersion + _renderBump,
            GetSelectedObjectId = () => WorldHost.SelectedObjectId
        };

        MapRenderer.AfterDraw += MapImage.InvalidateVisual;
        MapRenderer.SetRenderScale(new Sim.Geometry.Point(
            (double)MapRenderer.Width / WorldHost.WorldSize.Width,
            (double)MapRenderer.Height / WorldHost.WorldSize.Height));

        MapImage.Width = mapPixels / dpiScale;
        MapImage.Height = mapPixels / dpiScale;
        MapImage.Source = MapRenderer.Bitmap;
        MapRenderer.Run();

        MapSizeText.Text = $"карта {WorldHost.WorldSize.Width}×{WorldHost.WorldSize.Height} клеток";

        RefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        RefreshTimer.Tick += (_, _) => RefreshPanels();
        RefreshTimer.Start();

        RefreshPanels();
    }

    /// <summary>Короткая подпись на карте: имя и первая буква фамилии.</summary>
    private string LabelFor(int id) => _names.TryGetValue(id, out var name) ? HumanNames.Short(name) : id.ToString();

    /// <summary>Список жителей и текстовые панели — раз в полсекунды, без пересоздания ItemsSource.</summary>
    private void RefreshPanels()
    {
        try
        {
            WorldHost.UpdateSnapshot(_snapshot);

            var seen = new HashSet<int>(_snapshot.Humans.Count);
            var index = 0;

            foreach (var human in _snapshot.Humans)
            {
                seen.Add(human.ObjectId);
                _names[human.ObjectId] = human.Name;

                if (!_rowsById.TryGetValue(human.ObjectId, out var row))
                {
                    row = new HumanRow(human.ObjectId, human.Name);
                    _rowsById[human.ObjectId] = row;
                    _rows.Insert(Math.Min(index, _rows.Count), row);
                }

                row.Name = human.Name;
                row.Position = $"{human.Rect.Left},{human.Rect.Top}";
                ++index;
            }

            for (var i = _rows.Count - 1; i >= 0; --i)
            {
                if (seen.Contains(_rows[i].Id))
                    continue;

                _rowsById.Remove(_rows[i].Id);
                _rows.RemoveAt(i);
            }

            WorldInfoText.Text = WorldHost.GetWorldInfo();
            UpdateSelectedInfo();

            SyncSelectionWithWorld();
        }
        catch (Exception e)
        {
            Diagnostics.Report("refresh-panels", e);
        }
    }

    private void UpdateSelectedInfo()
    {
        var id = WorldHost.SelectedObjectId;

        ObjectInfoText.Text = id < 0
            ? "выберите жителя в списке"
            : WorldHost.GetInfo(id);
    }

    /// <summary>Выделение в списке следует за миром.</summary>
    private void SyncSelectionWithWorld()
    {
        var selectedId = WorldHost.SelectedObjectId;

        _syncingSelection = true;
        try
        {
            if (selectedId < 0)
            {
                HumansList.SelectedItem = null;
                return;
            }

            if (HumansList.SelectedItem is HumanRow current && current.Id == selectedId)
                return;

            HumansList.SelectedItem = _rowsById.TryGetValue(selectedId, out var row) ? row : null;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>
    /// В IWorldHost нет выбора по id, только «следующий/предыдущий», поэтому идём
    /// по кругу, пока не наткнёмся на нужный id или не вернёмся к началу.
    /// </summary>
    private void SelectById(int id)
    {
        WorldHost.UnselectObject();

        if (id < 0)
            return;

        var seen = new HashSet<int>();

        for (var i = 0; i < 10000; ++i)
        {
            WorldHost.SelectNextObject();

            var current = WorldHost.SelectedObjectId;

            if (current == id)
                return;

            if (!seen.Add(current))
                return;   // обернулись по кругу — такого объекта нет
        }
    }

    private void OnHumanSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || WorldHost is null)
            return;

        if (HumansList.SelectedItem is not HumanRow row)
            return;

        SelectById(row.Id);

        // На паузе мир не тикает: без принудительной версии рендерер кадр пропустит
        // и подсветка/подпись выбранного останутся от прошлого выбора.
        ++_renderBump;

        UpdateSelectedInfo();
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (WorldHost is null)
            return;

        WorldHost.TogglePause();
        _paused = !_paused;
        ++_renderBump;

        PauseButton.Content = _paused ? "Продолжить" : "Пауза";
        SelectedHintText.Text = _paused ? "пауза" : "";
        WorldInfoText.Text = WorldHost.GetWorldInfo();
    }

    private void ShowError(string title, Exception e)
    {
        ErrorText.Text = $"{title}\n\n{e}";
        ErrorBorder.IsVisible = true;

        Diagnostics.Report(title, e);
    }

    private void StopSimulation()
    {
        RefreshTimer?.Stop();
        RefreshTimer = null;

        HostCancellation?.Cancel();

        if (Host is not null)
        {
            Host.StopAsync().GetAwaiter().GetResult();
            Host.Dispose();
            Host = null;
        }
    }
}
