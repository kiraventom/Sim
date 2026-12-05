using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using System;
using System.IO;
using System.Linq;
using static System.Environment;
using Sim.Model;
using Sim.Model.Entities;
using Sim.Utils;
using Sim.Model.Objects;

namespace Sim.Host;

public class HostBuilder
{
    private const string PROJECT_NAME = "Sim";

    private HostApplicationBuilder _builder;
    private WorldSettings _settings = new WorldSettings();

    private HostBuilder()
    {
        _builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        _builder.Services.AddSingleton<Paths>(BuildPaths);

        ConfigureLogging();
    }

    public static HostBuilder Create() => new HostBuilder();

    /// <summary>
    /// Задать мир из кода: на Android аргументов командной строки нет.
    /// Если вызывать после <see cref="UseCommandLineArgs"/>, настройки из кода победят.
    /// </summary>
    public HostBuilder UseSettings(WorldSettings settings)
    {
        _settings = settings;
        return this;
    }

    public HostBuilder UseCommandLineArgs()
    {
        var args = Environment.GetCommandLineArgs();
        int humans = _settings.HumansCount;
        int obstacles = _settings.ObstaclesCount;
        int width = _settings.MapWidth;
        int height = _settings.MapHeight;
        bool current = _settings.RiverCurrent;

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--humans" && int.TryParse(args[i + 1], out int h)) 
                humans = h;
            else if (args[i] == "--obstacles" && int.TryParse(args[i + 1], out int o)) 
                obstacles = o;
            else if (args[i] == "--width" && int.TryParse(args[i + 1], out int w)) 
                width = w;
            else if (args[i] == "--height" && int.TryParse(args[i + 1], out int ht)) 
                height = ht;
            else if (args[i] == "--seed" && int.TryParse(args[i + 1], out int s))
                RND.SetSeed(s);
        }

        // --current включает снос течением в реке (по умолчанию выключен, см. WorldSettings)
        if (args.Contains("--current"))
            current = true;

        // --hour 2 — начать мир в два часа ночи: так смотрят ночной тинт и сон жителей,
        // не ускоряя мир на полсуток
        var hour = _settings.StartHour;

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--hour" && double.TryParse(args[i + 1], out var h))
                hour = Math.Clamp(h, 0, 24);
        }

        // --speed 256 — стартовать с готовым темпом: без него темп задаётся только кнопками,
        // а замеры требуют повторяемости (и на устройстве, и в --live)
        var speed = _settings.StartSpeed;

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--speed"
                && double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var sp))
                speed = sp;
        }

        _settings = new WorldSettings(humans, obstacles, width, height, current, StartHour: hour, StartSpeed: speed);
        return this;
    }

    private HostBuilder ConfigureLogging()
    {
        _builder.Services.AddSerilog((sp, l) =>
        {
            var paths = sp.GetRequiredService<Paths>();
            var logsDirPath = System.IO.Path.Combine(paths.DataDir, "logs");
            Directory.CreateDirectory(logsDirPath);
            var logFilePath = System.IO.Path.Combine(logsDirPath, $"{PROJECT_NAME}.log");

            // --verbose опускает уровень до Debug: по нему видно тик (цена, факт против
            // номинала) и планировщик (заявки, поиски, загрузка) — этим и разбираются
            // «мир не поспевает», а не догадками. По умолчанию — Information, как было.
            var verbose = Environment.GetCommandLineArgs().Contains("--verbose");

            l.MinimumLevel.Is(verbose ? Serilog.Events.LogEventLevel.Debug : Serilog.Events.LogEventLevel.Information)
                .WriteTo.Console()
                .WriteTo.File(logFilePath, rollingInterval: RollingInterval.Day);
        });

        return this;
    }

    private static Paths BuildPaths(IServiceProvider provider)
    {
        var appData = Environment.GetFolderPath(SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(SpecialFolder.LocalApplicationData);

        var configDirPath = System.IO.Path.Combine(appData, PROJECT_NAME);
        var dataDirPath = System.IO.Path.Combine(localAppData, PROJECT_NAME);

        Directory.CreateDirectory(configDirPath);
        Directory.CreateDirectory(dataDirPath);

        return new Paths(configDirPath, dataDirPath);
    }

    public IHost Build()
    {
        _builder.Services
            .AddSingleton<WorldSettings>(_settings)
            .AddSingleton<ViewPreferences>()
            .AddSingleton<Map>()
            .AddSingleton<World>()
            .AddSingleton<TerrainGrid>()
            .AddSingleton<PathFinder>()
            .AddSingleton<PathProfiler>()
            .AddSingleton<PathPlanner>()
            .AddSingleton<ObjectInfoBuilder>()
            .AddSingleton<EntityBuilder>()
            .AddSingleton<EntityCache>()
            .AddSingleton<IdContainer>()
            .AddSingleton<PlanFactory>()
            .AddSingleton<HumanFactory>()
            .AddSingleton<ObstacleFactory>()
            .AddSingleton<BuildingFactory>()
            .AddHostedService<WorldHost>();

        var host = _builder.Build();

        Log.Logger = host.Services.GetRequiredService<ILogger>();
        Log.Logger.Information("Seed: {Seed}", RND.Seed);
        return host;
    }
}

