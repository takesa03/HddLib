using System.Windows;
using HddLib.Core;
using HddLib.Core.Settings;
using HddLib.Data;
using Microsoft.Extensions.DependencyInjection;

namespace HddLib.App;

public partial class App : Application
{
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DarkTitleBar.Register();

        var dataDir = AppPaths.DefaultDataDir();
        var sc = new ServiceCollection();
        sc.AddSingleton(new SettingsStore(dataDir));
        sc.AddSingleton(_ => CatalogDb.Open(AppPaths.CatalogPath(dataDir)));
        sc.AddSingleton<MainViewModel>();
        sc.AddSingleton<MainWindow>();
        _services = sc.BuildServiceProvider();

        try
        {
            _services.GetRequiredService<MainWindow>().Show();
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show($"起動できませんでした。\n{ex.Message}", "HddLib", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }
}
