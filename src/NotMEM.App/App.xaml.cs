using System;
using System.IO;
using System.Windows;
using NotMEM.App.Services;

namespace NotMEM.App;

public partial class App : Application
{
    private AppCoordinator? _coordinator;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var dataRoot = ResolveDataRoot();
        _coordinator = new AppCoordinator(dataRoot);
        await _coordinator.StartAsync(e.Args);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _coordinator?.Dispose();
        base.OnExit(e);
    }

    private static string ResolveDataRoot()
    {
        var envOverride = Environment.GetEnvironmentVariable("NOTMEM_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride);

        // Store history right alongside NotMEM.exe (inside the NotMEM folder)
        return Path.Combine(AppContext.BaseDirectory, "data");
    }
}
