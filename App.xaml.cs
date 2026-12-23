using System.Windows;

namespace Eu4ModManager;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        instance = new Mutex(true, @"Local\EU4ModManager", out var ownsInstance);
        if (!ownsInstance)
        {
            MessageBox.Show("EU4 模组管理器已经打开。", "EU4 模组管理器");
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
