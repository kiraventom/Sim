using Android.App;
using Android.Content.PM;
using Avalonia.Android;

// Пространство имён не Sim.Android: внутри него `Android.App`/`Android.Content`
// начали бы искаться как Sim.Android.* и перестали находиться.
namespace SimDroid;

[Activity(
    Label = "Sim",
    Theme = "@style/MyTheme.NoActionBar",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
}
