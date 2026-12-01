using Android.App;
using Android.Runtime;
using Android.Util;
using Avalonia;
using Avalonia.Android;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

// Пространство имён не Sim.Android: внутри него `Android.App`/`Android.Content`
// начали бы искаться как Sim.Android.* и перестали находиться.
namespace SimDroid;

[Application]
public class SimAndroidApplication : AvaloniaAndroidApplication<SimApp>
{
    protected SimAndroidApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        => base.CustomizeAppBuilder(builder).WithInterFont();

    public override void OnCreate()
    {
        base.OnCreate();

        CrashLog.Install(this);

        // UI живёт в общей библиотеке SimUi и про Android ничего не знает — отдаём ему наш логгер.
        SimUi.Diagnostics.Handler = (source, exception) => CrashLog.Write(this, source, exception);
    }
}

/// <summary>
/// Логи без adb: пишем текст исключения в два места, которые можно открыть
/// файловым менеджером/по USB — внешний каталог приложения
/// (/sdcard/Android/data/com.kiraventom.sim/files/logs) и приватный files/logs,
/// плюс дублируем в logcat.
/// </summary>
public static class CrashLog
{
    public static string LastErrorFile { get; private set; } = "<none>";
    public static Action<string> OnError;

    public static void Install(Android.Content.Context context)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write(context, "AppDomain.UnhandledException", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
            Write(context, "TaskScheduler.UnobservedTaskException", e.Exception);

        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
            Write(context, "AndroidEnvironment.UnhandledExceptionRaiser", e.Exception);

        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            Write(context, "Dispatcher.UnhandledException", e.Exception);
    }

    public static void Write(Android.Content.Context context, string source, Exception exception)
    {
        var text = new StringBuilder()
            .AppendLine($"time: {DateTimeOffset.Now:O}")
            .AppendLine($"source: {source}")
            .AppendLine($"android: {Android.OS.Build.VERSION.Release} (API {Android.OS.Build.VERSION.SdkInt}), {Android.OS.Build.Manufacturer} {Android.OS.Build.Model}")
            .AppendLine($"abi: {string.Join(",", Android.OS.Build.SupportedAbis ?? new System.Collections.Generic.List<string>())}")
            .AppendLine()
            .AppendLine(exception?.ToString() ?? "<no exception object>")
            .ToString();

        Log.Error("SimDroid", text);

        foreach (var dir in CandidateDirs(context))
        {
            try
            {
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.WriteAllText(file, text);
                LastErrorFile = file;
            }
            catch (Exception e)
            {
                Log.Error("SimDroid", $"cannot write crash log to {dir}: {e.Message}");
            }
        }

        try { OnError?.Invoke(text); } catch { }

        CopySimLogs(context);
    }

    /// <summary>
    /// Serilog-овский лог Sim лежит в приватном каталоге приложения
    /// (files/Sim/logs/Sim&lt;дата&gt;.log); копируем его рядом с краш-файлом,
    /// чтобы всё читалось из одного места без adb.
    /// </summary>
    private static void CopySimLogs(Android.Content.Context context)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var simLogs = Path.Combine(home, "Sim", "logs");

            if (!Directory.Exists(simLogs))
                return;

            var target = CandidateDirs(context).FirstOrDefault();
            if (target is null)
                return;

            Directory.CreateDirectory(target);

            foreach (var file in Directory.GetFiles(simLogs, "*.log"))
            {
                try
                {
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                }
                catch { }
            }
        }
        catch { }
    }

    public static string[] CandidateDirs(Android.Content.Context context)
    {
        var list = new System.Collections.Generic.List<string>();

        try
        {
            // /sdcard/Android/data/<pkg>/files/logs — виден по USB и в файловых менеджерах,
            // у которых есть доступ к Android/data (Android 11+ ограничивает, но MTP обычно видит).
            var ext = context.GetExternalFilesDir("logs");
            if (ext is not null)
                list.Add(ext.AbsolutePath);
        }
        catch { }

        try
        {
            if (context.FilesDir is not null)
                list.Add(Path.Combine(context.FilesDir.AbsolutePath, "logs"));
        }
        catch { }

        return list.ToArray();
    }
}
