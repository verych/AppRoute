using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AppRoute.UI.ViewModels;

namespace AppRoute.UI;

public partial class ProcessPickerWindow : Window
{
    private List<RunningProcessChoice> allProcesses = [];
    public IReadOnlyList<RunningProcessChoice> SelectedChoices { get; private set; } = [];

    public ProcessPickerWindow()
    {
        InitializeComponent();
        DarkTitleBarHelper.Apply(this);
        Loaded += async (_, _) => await LoadProcessesAsync();
    }

    private async Task LoadProcessesAsync()
    {
        RefreshButton.IsEnabled = false;
        CountLabel.Text = "Scanning running applications...";
        try
        {
            allProcesses = await Task.Run(MainViewModel.ScanRunningProcesses);
            ApplyFilter();
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            SearchBox.Focus();
        }
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        var filtered = string.IsNullOrEmpty(query)
            ? allProcesses
            : allProcesses.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Pid.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        ProcessList.ItemsSource = filtered;
        CountLabel.Text = $"Showing {filtered.Count} of {allProcesses.Count} applications (windowed apps first)";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadProcessesAsync();

    private void SelectButton_Click(object sender, RoutedEventArgs e) => ConfirmSelection();

    private void ProcessList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ConfirmSelection();

    private void ConfirmSelection()
    {
        var picked = ProcessList.SelectedItems.OfType<RunningProcessChoice>().ToList();
        if (picked.Count == 0)
            return;
        SelectedChoices = picked;
        DialogResult = true;
        Close();
    }
}
