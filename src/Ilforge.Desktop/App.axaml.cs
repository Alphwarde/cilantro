using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Ilforge.Desktop;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(Preferences.Load(Preferences.DefaultPath));
            desktop.MainWindow = window;
            if (desktop.Args is { Length: > 0 } files) window.Opened += async (_, _) => await window.OpenFiles(files);
            else window.Opened += async (_, _) => await window.Reopen();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
