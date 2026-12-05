using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using System;

// Пространство имён не Sim.Android: внутри него `Android.App`/`Android.Content`
// начали бы искаться как Sim.Android.* и перестали находиться.
namespace SimDroid;

public class SimApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            singleView.MainView = new SimUi.MainView();

        base.OnFrameworkInitializationCompleted();
    }
}
