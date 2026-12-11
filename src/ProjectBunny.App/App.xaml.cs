using System.Windows;
using ProjectBunny.App.Services;
using ProjectBunny.App.ViewModels;

namespace ProjectBunny.App;

public partial class App : Application
{
    public AppState State { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"界面运行出现未处理异常：\n{args.Exception.Message}\n\n{args.Exception.StackTrace}",
                "Project Bunny DX12 Mod 管理器",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            var opts = Program.LaunchOptions;
            State = new AppState(opts.ProfileName, opts.ResetProfile, opts.IsolatedSkills);
            SettingsViewModel.ApplyTheme(State.Settings.Theme);

            var mainWindow = new MainWindow(State);
            MainWindow = mainWindow;
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"启动管理器失败：\n{ex.Message}\n\n{ex.StackTrace}",
                "启动失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        State?.Dispose();
        base.OnExit(e);
    }
}
