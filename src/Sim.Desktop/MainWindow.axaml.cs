using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sim.Host;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sim.View;

public partial class MainWindow : Window
{
    public int MapWidth => 800;
    public int MapHeight => 800;

    public int MiniMapWidth => 300;
    public int MiniMapHeight => 300;

    private MapRenderer MapRenderer;
    private MiniMapRenderer MiniMapRenderer;

    private InputHandler InputHandler;

    private IHost Host;
    private CancellationTokenSource HostCancellation;
    private PosixSignalRegistration[] ShutdownSignals;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        Host = Sim.Host.HostBuilder.Create()
            .UseCommandLineArgs()
            .Build();

        HostCancellation = new CancellationTokenSource();
        Closed += OnClosed;
        RegisterShutdownSignals();
        Host.StartAsync(HostCancellation.Token);

        var host = Host;
        var cts = HostCancellation;

        var worldHost = host.Services.GetServices<IHostedService>().OfType<IWorldHost>().First();

        Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    Dispatcher.Invoke(() => ObjectInfoText.Text = worldHost.GetInfo(worldHost.SelectedObjectId));
                }
                catch (TaskCanceledException)
                {
                }
                catch (Exception)
                {
                    Dispatcher.Invoke(() => ObjectInfoText.Text = "error");
                }

                try
                {
                    Dispatcher.Invoke(() => WorldInfoText.Text = worldHost.GetWorldInfo());
                }
                catch (TaskCanceledException)
                {
                }
                catch (Exception)
                {
                    Dispatcher.Invoke(() => WorldInfoText.Text = "error");
                }

                await Task.Delay(100, cts.Token);
            }
        }, cts.Token);

        SetupRenderers(worldHost);
        SetupInputHandler(worldHost);
    }

    private void OnClosed(object sender, EventArgs e)
    {
        if (ShutdownSignals is not null)
        {
            foreach (var registration in ShutdownSignals)
                registration.Dispose();

            ShutdownSignals = null;
        }

        HostCancellation?.Cancel();

        if (Host is not null)
        {
            Host.StopAsync().GetAwaiter().GetResult();
            Host.Dispose();
            Host = null;
        }
    }

    private void RegisterShutdownSignals()
    {
        // Generic host (ConsoleLifetime) сам ловит SIGTERM и гасит только фоновые сервисы,
        // окно при этом остаётся жить и процесс висит. Закрываем окно сами.
        ShutdownSignals =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, HandleShutdownSignal),
            PosixSignalRegistration.Create(PosixSignal.SIGQUIT, HandleShutdownSignal),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, HandleShutdownSignal),
        ];
    }

    private void HandleShutdownSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(Close);
    }

    private void SetupRenderers(IWorldHost worldHost)
    {
        var zoomCalc = new ZoomCalculator();
        var panCalc = new PanCalculator();

        // Map
        MapRenderer = new MapRenderer(MapWidth, MapHeight, zoomCalc, panCalc)
        {
            UpdateSnapshot = worldHost.UpdateSnapshot,
            GetSnapshotVersion = () => worldHost.SnapshotVersion,
            GetSelectedObjectId = () => worldHost.SelectedObjectId,
            GetSpeed = () => worldHost.SpeedMultiplier
        };

        InitRenderer(MapRenderer, worldHost, MapImage.InvalidateVisual);
        MapImage.Source = MapRenderer.Bitmap;
        MapRenderer.Run();

        // MiniMap
        MiniMapRenderer = new MiniMapRenderer(MiniMapWidth, MiniMapHeight, zoomCalc, panCalc)
        {
            UpdateSnapshot = worldHost.UpdateSnapshot,
            GetSnapshotVersion = () => worldHost.SnapshotVersion,
            GetSelectedObjectId = () => worldHost.SelectedObjectId
        };

        InitRenderer(MiniMapRenderer, worldHost, MiniMapImage.InvalidateVisual);
        MiniMapImage.Source = MiniMapRenderer.Bitmap;
        MiniMapRenderer.Run();
    }

    private static void InitRenderer(Renderer renderer, IWorldHost worldHost, Action afterDraw)
    {
        var renderScale = new Sim.Geometry.Point((double)renderer.Width / worldHost.WorldSize.Width, (double)renderer.Height / worldHost.WorldSize.Height);
        renderer.SetRenderScale(renderScale);
        renderer.AfterDraw += afterDraw;
    }

    private void SetupInputHandler(IWorldHost worldHost)
    {
        InputHandler = new InputHandler(this, worldHost, MapRenderer);
        KeyDown += (_, e) => InputHandler.Handle(e);
    }
}
