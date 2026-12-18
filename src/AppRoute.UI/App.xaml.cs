using System.IO;
using System.Text.Json;
using System.Windows;
using AppRoute.Core;
using AppRoute.UI.ViewModels;
using WinForms = System.Windows.Forms;

namespace AppRoute.UI;

public partial class App : System.Windows.Application
{
    private WinForms.NotifyIcon? trayIcon;
    private MainWindow? mainWindow;
    private MainViewModel? mainViewModel;
    private bool allowWindowClose;

    protected override async void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, exArgs) =>
        {
            try
            {
                System.Windows.MessageBox.Show(
                    $"AppRoute UI error:\n{exArgs.Exception.Message}",
                    "AppRoute UI",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { }
        };

        base.OnStartup(e);
        SessionEnding += (_, _) => allowWindowClose = true;

        var initialPrefs = UiPreferencesStore.LoadPreferences();
        ThemeManager.Initialize(ThemeManager.ParsePreference(initialPrefs.ThemeMode));
        LocalizationManager.Initialize(LocalizationManager.ParseLanguage(initialPrefs.Language));

        var args = e.Args;
        var startMinimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        var smokeIndex = Array.FindIndex(args, a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        var smokeOutput = smokeIndex >= 0 && smokeIndex + 1 < args.Length ? args[smokeIndex + 1] : null;

        var viewModel = new MainViewModel();
        mainViewModel = viewModel;
        mainWindow = new MainWindow(viewModel, ExitUi);
        mainWindow.Closing += (_, cancelArgs) =>
        {
            if (!allowWindowClose)
            {
                cancelArgs.Cancel = true;
                mainWindow.Hide();
            }
        };

        if (smokeOutput is null)
        {
            SetupTrayIcon();
        }

        if (!startMinimized)
        {
            mainWindow.Show();
        }

        await viewModel.RefreshAsync();

        if (smokeOutput is not null)
        {
            try
            {
                var full = Path.GetFullPath(smokeOutput);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                var json = JsonSerializer.Serialize(
                    viewModel.BuildSmokeSnapshot(),
                    new JsonSerializerOptions(IpcTransport.JsonOptions) { WriteIndented = true });
                await File.WriteAllTextAsync(full, json);
            }
            finally
            {
                allowWindowClose = true;
                Shutdown(0);
            }
            return;
        }

        // Automatically discover passwordless proxies on localhost and LAN in the background.
        _ = viewModel.StartBackgroundDiscoveryAsync();
    }

    private void SetupTrayIcon()
    {
        var openItem = new WinForms.ToolStripMenuItem(LocalizationManager.Get("LocTrayOpen"), null, (_, _) => ShowMainWindow());
        var refreshItem = new WinForms.ToolStripMenuItem(LocalizationManager.Get("LocTrayRefresh"), null, (_, _) =>
        {
            if (mainWindow?.DataContext is MainViewModel vm)
                vm.RefreshCommand.Execute(null);
        });
        var exitItem = new WinForms.ToolStripMenuItem(LocalizationManager.Get("LocTrayExit"), null, (_, _) => ExitUi());

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(openItem);
        menu.Items.Add(refreshItem);
        menu.Items.Add(exitItem);

        LocalizationManager.LanguageChanged += _ => Dispatcher.BeginInvoke(() =>
        {
            openItem.Text = LocalizationManager.Get("LocTrayOpen");
            refreshItem.Text = LocalizationManager.Get("LocTrayRefresh");
            exitItem.Text = LocalizationManager.Get("LocTrayExit");
        });

        System.Drawing.Icon? appIcon = null;
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                appIcon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        trayIcon = new WinForms.NotifyIcon
        {
            Icon = appIcon ?? System.Drawing.SystemIcons.Shield,
            Text = "AppRoute // Proxy Manager",
            ContextMenuStrip = menu,
            Visible = true
        };
        trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (mainWindow is null) return;
        mainWindow.Show();
        if (mainWindow.WindowState == WindowState.Minimized)
            mainWindow.WindowState = WindowState.Normal;
        mainWindow.Activate();
    }

    private void ExitUi()
    {
        allowWindowClose = true;
        ThemeManager.Shutdown();
        mainViewModel?.CancelDiscovery();
        mainViewModel?.CancelTestBench();
        if (trayIcon is not null)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
            trayIcon = null;
        }
        mainWindow?.Close();
        Shutdown(0);
    }
}
