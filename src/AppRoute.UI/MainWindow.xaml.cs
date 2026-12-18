using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using AppRoute.Contracts;
using AppRoute.Proxy;
using AppRoute.UI.ViewModels;
using Microsoft.Win32;

namespace AppRoute.UI;

public partial class MainWindow : Window
{
    private readonly MainViewModel viewModel;
    private readonly Action onExitUi;
    private readonly DispatcherTimer refreshTimer;
    private readonly DispatcherTimer companionDebounceTimer;
    private FileSystemWatcher? companionWatcher;

    public MainWindow(MainViewModel viewModel, Action onExitUi)
    {
        InitializeComponent();
        DarkTitleBarHelper.Apply(this);
        this.viewModel = viewModel;
        this.onExitUi = onExitUi;
        this.viewModel.CommitPendingUiEdits = CommitPendingInputs;
        this.viewModel.SelectTabRequested = idx =>
        {
            if (MainTabControl is not null && idx >= 0 && idx < MainTabControl.Items.Count)
                MainTabControl.SelectedIndex = idx;
        };
        DataContext = viewModel;

        companionDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        companionDebounceTimer.Tick += async (_, _) =>
        {
            companionDebounceTimer.Stop();
            await this.viewModel.SyncCompanionAsync(autoApply: true);
        };

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        refreshTimer.Tick += async (_, _) =>
        {
            if (IsVisible)
                await this.viewModel.RefreshAsync(includePolicySync: false);
            else
                await this.viewModel.SyncCompanionAsync(autoApply: true);
        };
        refreshTimer.Start();

        SetupCompanionWatcher();
        Closed += (_, _) =>
        {
            refreshTimer.Stop();
            companionDebounceTimer.Stop();
            companionWatcher?.Dispose();
        };
    }

    private void CommitPendingInputs()
    {
        try
        {
            RulesDataGrid.CommitEdit(DataGridEditingUnit.Cell, exitEditingMode: true);
            RulesDataGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);

            if (Keyboard.FocusedElement is System.Windows.Controls.TextBox focusedBox)
            {
                BindingOperations.GetBindingExpression(focusedBox, System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
            }
            else if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox focusedCombo)
            {
                BindingOperations.GetBindingExpression(focusedCombo, System.Windows.Controls.Primitives.Selector.SelectedValueProperty)?.UpdateSource();
                BindingOperations.GetBindingExpression(focusedCombo, System.Windows.Controls.Primitives.Selector.SelectedItemProperty)?.UpdateSource();
            }
        }
        catch { }
    }

    private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabControl)) return;
        viewModel.IsActivityTabActive = ReferenceEquals(MainTabControl.SelectedItem, ActivityTabItem);
    }

    private void SetupCompanionWatcher()
    {
        try
        {
            var dir = Path.GetDirectoryName(CompanionRegistry.DefaultStrangeVpnCompanionPath);
            if (string.IsNullOrEmpty(dir)) return;
            Directory.CreateDirectory(dir);
            companionWatcher = new FileSystemWatcher(dir, "companion.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler onChanged = (_, _) => Dispatcher.BeginInvoke(() =>
            {
                companionDebounceTimer.Stop();
                companionDebounceTimer.Start();
            });
            companionWatcher.Changed += onChanged;
            companionWatcher.Created += onChanged;
            companionWatcher.Deleted += onChanged;
            companionWatcher.Renamed += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                companionDebounceTimer.Stop();
                companionDebounceTimer.Start();
            });
        }
        catch
        {
            // Fallback 2-second polling in refreshTimer still handles companion sync.
        }
    }

    private void BrowseExeButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            viewModel.NewRuleExePath = dialog.FileName;
    }

    private void PickProcessButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() == true && picker.SelectedChoices.Count > 0)
            viewModel.AddRulesFromProcesses(picker.SelectedChoices);
    }

    private void EditRuleDomains_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: EditableRuleItem rule }) return;
        var editor = new DomainsEditorWindow(rule.DisplayTitle, rule.GetDomainList(), rule.DomainFilterMode) { Owner = this };
        if (editor.ShowDialog() == true)
            viewModel.UpdateRuleDomains(rule, editor.ResultDomains, editor.ResultMode);
    }

    private void EditRuleFallbacks_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: EditableRuleItem rule }) return;
        if (!rule.IsProxyMode) return;
        var primary = rule.ProxyId.HasValue
            ? viewModel.Proxies.FirstOrDefault(p => p.Id == rule.ProxyId.Value)
            : null;
        var editor = new FallbackProxiesWindow(rule.DisplayTitle, primary, viewModel.Proxies, rule.GetFallbackProxyIds())
        {
            Owner = this
        };
        if (editor.ShowDialog() == true)
            viewModel.UpdateRuleFallbacks(rule, editor.SelectedFallbackIds);
    }

    private async void RuleModeProxy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EditableRuleItem rule })
            await viewModel.SetRuleActionAsync(rule, RouteAction.Proxy);
    }

    private async void RuleModeDirect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EditableRuleItem rule })
            await viewModel.SetRuleActionAsync(rule, RouteAction.Direct);
    }

    private async void RuleModeBlock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: EditableRuleItem rule })
            await viewModel.SetRuleActionAsync(rule, RouteAction.Block);
    }

    private async void GlobalModeProxy_Click(object sender, RoutedEventArgs e) =>
        await viewModel.SetRuleActionAsync(viewModel.GlobalRoute, RouteAction.Proxy);

    private async void GlobalModeDirect_Click(object sender, RoutedEventArgs e) =>
        await viewModel.SetRuleActionAsync(viewModel.GlobalRoute, RouteAction.Direct);

    private async void GlobalModeBlock_Click(object sender, RoutedEventArgs e) =>
        await viewModel.SetRuleActionAsync(viewModel.GlobalRoute, RouteAction.Block);

    private void EditGlobalFallbacks_Click(object sender, RoutedEventArgs e)
    {
        var rule = viewModel.GlobalRoute;
        if (!rule.IsProxyMode) return;
        var primary = rule.ProxyId.HasValue
            ? viewModel.Proxies.FirstOrDefault(p => p.Id == rule.ProxyId.Value)
            : null;
        var editor = new FallbackProxiesWindow(rule.DisplayTitle, primary, viewModel.Proxies, rule.GetFallbackProxyIds())
        {
            Owner = this
        };
        if (editor.ShowDialog() == true)
            viewModel.UpdateRuleFallbacks(rule, editor.SelectedFallbackIds);
    }

    private async void AddDiscoveredProxy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiscoveredProxyItem item })
            await viewModel.AddDiscoveredProxyAsync(item);
    }

    private async void TestDiscoveredProxy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiscoveredProxyItem item })
            await viewModel.TestDiscoveredProxyAsync(item);
    }

    private async void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"approute-diagnostics-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await viewModel.ExportDiagnosticsAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Diagnostics Export Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExitUiButton_Click(object sender, RoutedEventArgs e) => onExitUi();
}
