using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AppRoute.Contracts;
using AppRoute.Core;

namespace AppRoute.UI;

public partial class DomainsEditorWindow : Window
{
    private const string FilterAll = "__all__";
    private const string FilterSelected = "__selected__";

    private readonly ObservableCollection<string> domains = [];
    private readonly ICollectionView domainsView;
    private readonly ObservableCollection<PresetCategoryVm> visibleCategories = [];
    private readonly Dictionary<string, bool> categoryExpandedState = new(StringComparer.OrdinalIgnoreCase);

    private LoadedDomainPresetCatalog loadedCatalog;
    private IReadOnlyList<DomainPresetService> allServices = [];
    private string activeCategoryFilter = FilterAll;
    private DomainFilterMode selectedMode;

    public DomainsEditorWindow(
        string appName,
        IEnumerable<string> initialDomains,
        DomainFilterMode initialMode = DomainFilterMode.IncludeOnly)
    {
        InitializeComponent();
        DarkTitleBarHelper.Apply(this);

        selectedMode = initialMode;
        ModeIncludeRadio.IsChecked = initialMode == DomainFilterMode.IncludeOnly;
        ModeExcludeRadio.IsChecked = initialMode == DomainFilterMode.Exclude;

        HeaderTitle.Text = LocalizationManager.IsRussian
            ? $"// ОХВАТ ДОМЕНОВ ДЛЯ {appName.ToUpperInvariant()}"
            : $"// DOMAIN SCOPE FOR {appName.ToUpperInvariant()}";

        foreach (var d in initialDomains)
        {
            var cleaned = NormalizeDomainToken(d);
            if (!string.IsNullOrWhiteSpace(cleaned) && !domains.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                domains.Add(cleaned);
        }

        domainsView = CollectionViewSource.GetDefaultView(domains);
        domainsView.Filter = FilterActiveDomain;
        DomainsList.ItemsSource = domainsView;
        PresetCategoriesControl.ItemsSource = visibleCategories;

        loadedCatalog = DomainPresetStore.LoadEffective();
        ApplyLoadedCatalog(loadedCatalog);
        UpdateModeBanner();

        Loaded += (_, _) => PresetSearchBox.Focus();
    }

    public IReadOnlyList<string> ResultDomains => domains.ToList();
    public DomainFilterMode ResultMode => selectedMode;

    private void FilterModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (ModeExcludeRadio is null || ModeDescriptionText is null) return;
        selectedMode = ModeExcludeRadio.IsChecked == true
            ? DomainFilterMode.Exclude
            : DomainFilterMode.IncludeOnly;
        UpdateModeBanner();
        UpdateState();
    }

    private void UpdateModeBanner()
    {
        if (ModeDescriptionText is null) return;
        ModeDescriptionText.Text = selectedMode == DomainFilterMode.Exclude
            ? LocalizationManager.Get("LocDomainsDescExclude")
            : LocalizationManager.Get("LocDomainsDescInclude");
    }

    private void ApplyLoadedCatalog(LoadedDomainPresetCatalog loaded)
    {
        loadedCatalog = loaded;
        allServices = loaded.Catalog.AllServices;

        var totalServices = allServices.Count;
        CatalogMetaLabel.Text = $"v{loaded.Catalog.Version} · {loaded.Source} · {totalServices} presets";

        RebuildCategoryFilterChips();
        RebuildVisiblePresetCategories();
        UpdateState();
    }

    private void RebuildCategoryFilterChips()
    {
        CategoryFilterBar.Children.Clear();
        var chipStyle = (Style)Resources["CategoryChipStyle"];

        var domainSet = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);
        var selectedServicesCount = allServices.Count(s => DomainPresetStore.GetSelectionState(domainSet, s) != PresetSelectionState.None);

        AddChip(FilterAll, $"All ({allServices.Count})", chipStyle);
        AddChip(FilterSelected, $"Selected ({selectedServicesCount})", chipStyle);

        foreach (var cat in loadedCatalog.Catalog.Categories)
        {
            var shortName = cat.Name;
            AddChip(cat.Id, $"{shortName} ({cat.Services.Count})", chipStyle);
        }
    }

    private void AddChip(string filterId, string label, Style chipStyle)
    {
        var rb = new System.Windows.Controls.RadioButton
        {
            Content = label,
            Tag = filterId,
            GroupName = "PresetCategoryFilter",
            Style = chipStyle,
            IsChecked = string.Equals(activeCategoryFilter, filterId, StringComparison.OrdinalIgnoreCase)
        };
        rb.Checked += (_, _) =>
        {
            activeCategoryFilter = filterId;
            RebuildVisiblePresetCategories();
        };
        CategoryFilterBar.Children.Add(rb);
    }

    private void UpdateSelectedChipText()
    {
        var domainSet = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);
        var selectedCount = allServices.Count(s => DomainPresetStore.GetSelectionState(domainSet, s) != PresetSelectionState.None);
        foreach (var child in CategoryFilterBar.Children)
        {
            if (child is System.Windows.Controls.RadioButton { Tag: FilterSelected } rb)
            {
                rb.Content = $"Selected ({selectedCount})";
                break;
            }
        }
    }

    private void RebuildVisiblePresetCategories()
    {
        var query = PresetSearchBox.Text?.Trim() ?? string.Empty;
        var hasQuery = query.Length > 0;
        var domainSet = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);

        visibleCategories.Clear();
        foreach (var cat in loadedCatalog.Catalog.Categories)
        {
            if (activeCategoryFilter is not FilterAll and not FilterSelected &&
                !string.Equals(cat.Id, activeCategoryFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var matchingServices = new List<PresetServiceVm>();
            foreach (var svc in cat.Services)
            {
                var state = DomainPresetStore.GetSelectionState(domainSet, svc);
                if (activeCategoryFilter == FilterSelected && state == PresetSelectionState.None)
                    continue;
                if (hasQuery && !DomainPresetStore.MatchesQuery(cat, svc, query))
                    continue;
                matchingServices.Add(new PresetServiceVm(svc, state));
            }

            if (matchingServices.Count == 0)
                continue;

            var expanded = hasQuery ||
                           activeCategoryFilter != FilterAll ||
                           !categoryExpandedState.TryGetValue(cat.Id, out var savedExpanded) ||
                           savedExpanded;

            var catVm = new PresetCategoryVm(cat, matchingServices, expanded, (id, isExp) =>
            {
                if (!hasQuery && activeCategoryFilter == FilterAll)
                    categoryExpandedState[id] = isExp;
            });
            visibleCategories.Add(catVm);
        }

        NoPresetMatchesText.Visibility = visibleCategories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPresetSelectionStates()
    {
        var domainSet = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);
        if (activeCategoryFilter == FilterSelected)
        {
            RebuildVisiblePresetCategories();
        }
        else
        {
            foreach (var catVm in visibleCategories)
                catVm.RefreshSelection(domainSet);
        }
        UpdateSelectedChipText();
    }

    private void ReplaceDomains(IReadOnlyList<string> updated)
    {
        domains.Clear();
        foreach (var d in updated)
            domains.Add(d);
        domainsView.Refresh();
        RefreshPresetSelectionStates();
        UpdateState();
    }

    private void PresetServiceCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox { Tag: PresetServiceVm vm })
            return;

        // Clicking an Unchecked or Partial preset selects all its domains; clicking a Full preset removes them.
        var shouldSelect = vm.SelectionState != PresetSelectionState.Full;
        var next = DomainPresetStore.ApplyPresetToggle(domains, vm.Service, shouldSelect, allServices);
        ReplaceDomains(next);
    }

    private void CategoryBulkToggle_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: PresetCategoryVm catVm })
            return;

        var shouldSelect = !catVm.AllVisibleSelected;
        var visibleSubset = new DomainPresetCategory(
            catVm.Category.Id,
            catVm.Category.Name,
            catVm.Category.Description,
            catVm.Services.Select(static s => s.Service).ToArray());

        var next = DomainPresetStore.ApplyCategoryToggle(domains, visibleSubset, shouldSelect, allServices);
        ReplaceDomains(next);
    }

    private async void UpdatePresetsButton_Click(object sender, RoutedEventArgs e)
    {
        UpdatePresetsButton.IsEnabled = false;
        UpdatePresetsButton.Content = "Updating...";
        UpdateStatusText.Foreground = (System.Windows.Media.Brush)FindResource("AccentCyanBrush");
        UpdateStatusText.Text = "Fetching latest presets from GitHub...";
        UpdateStatusText.Visibility = Visibility.Visible;

        try
        {
            var result = await DomainPresetStore.UpdateFromRemoteAsync();
            var reloaded = new LoadedDomainPresetCatalog(result.Catalog, "GitHub", DomainPresetStore.GetDefaultCachePath());
            ApplyLoadedCatalog(reloaded);

            UpdateStatusText.Foreground = (System.Windows.Media.Brush)FindResource("AccentGreenBrush");
            UpdateStatusText.Text = result.Changed
                ? $"Updated to v{result.Catalog.Version} ({result.Catalog.AllServices.Count} presets saved locally)."
                : $"Already up to date (v{result.Catalog.Version}, {result.Catalog.AllServices.Count} presets).";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Foreground = (System.Windows.Media.Brush)FindResource("AccentRedSoftBrush");
            UpdateStatusText.Text = $"Update failed: {ex.Message}";
        }
        finally
        {
            UpdatePresetsButton.Content = "↻ Update";
            UpdatePresetsButton.IsEnabled = true;
        }
    }

    private void PresetSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(PresetSearchBox.Text);
        PresetSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearPresetSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        RebuildVisiblePresetCategories();
    }

    private void ClearPresetSearchButton_Click(object sender, RoutedEventArgs e)
    {
        PresetSearchBox.Clear();
        PresetSearchBox.Focus();
    }

    private void DomainInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        DomainInputPlaceholder.Visibility = string.IsNullOrEmpty(DomainInput.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ActiveDomainFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ActiveDomainFilterPlaceholder.Visibility = string.IsNullOrEmpty(ActiveDomainFilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        domainsView.Refresh();
    }

    private bool FilterActiveDomain(object item)
    {
        if (item is not string domain) return false;
        var filter = ActiveDomainFilterBox.Text?.Trim();
        if (string.IsNullOrEmpty(filter)) return true;
        return domain.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private void DomainInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddFromInput();
        }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e) => AddFromInput();

    private void AddFromInput()
    {
        ValidationMessage.Visibility = Visibility.Collapsed;
        var raw = DomainInput.Text;
        if (string.IsNullOrWhiteSpace(raw)) return;

        var tokens = raw.Split([',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var invalid = new List<string>();

        foreach (var token in tokens)
        {
            var normalized = NormalizeDomainToken(token);
            if (!IsValidDomainPattern(normalized))
            {
                invalid.Add(token);
                continue;
            }
            if (!domains.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                domains.Add(normalized);
        }

        if (invalid.Count > 0)
        {
            ValidationMessage.Text = $"Invalid domain pattern(s): {string.Join(", ", invalid)}. Use domain names like example.com or *.example.com (IP addresses are not allowed).";
            ValidationMessage.Visibility = Visibility.Visible;
        }
        else
        {
            DomainInput.Clear();
        }

        domainsView.Refresh();
        RefreshPresetSelectionStates();
        UpdateState();
    }

    private void RemoveDomainItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string domain })
        {
            domains.Remove(domain);
            domainsView.Refresh();
            RefreshPresetSelectionStates();
            UpdateState();
        }
    }

    private void ClearAllButton_Click(object sender, RoutedEventArgs e)
    {
        domains.Clear();
        ActiveDomainFilterBox.Clear();
        ValidationMessage.Visibility = Visibility.Collapsed;
        domainsView.Refresh();
        RefreshPresetSelectionStates();
        UpdateState();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(DomainInput.Text))
        {
            AddFromInput();
            if (ValidationMessage.Visibility == Visibility.Visible)
                return;
        }
        if (domains.Count > PolicyCompiler.MaxDomainsPerRule)
        {
            ValidationMessage.Text = $"Too many domains ({domains.Count}). Maximum allowed per rule is {PolicyCompiler.MaxDomainsPerRule}.";
            ValidationMessage.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
        Close();
    }

    private void UpdateState()
    {
        EmptyStateText.Visibility = domains.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ActiveFilterRow.Visibility = domains.Count >= 10 || !string.IsNullOrEmpty(ActiveDomainFilterBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        ActiveDomainsBadge.Text = domains.Count == 0 ? "ALL" : domains.Count.ToString();

        var domainSet = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);
        var fullPresets = allServices.Count(s => DomainPresetStore.GetSelectionState(domainSet, s) == PresetSelectionState.Full);

        if (domains.Count == 0)
        {
            CountLabel.Text = LocalizationManager.IsRussian
                ? "Весь трафик приложения (0 фильтров)"
                : "All traffic of this app (0 filters)";
        }
        else if (selectedMode == DomainFilterMode.Exclude)
        {
            CountLabel.Text = LocalizationManager.IsRussian
                ? (fullPresets > 0
                    ? $"Весь трафик, КРОМЕ {domains.Count} дом. ({fullPresets} прес.)"
                    : $"Весь трафик, КРОМЕ {domains.Count} дом.")
                : (fullPresets > 0
                    ? $"All traffic EXCEPT {domains.Count} domain(s) ({fullPresets} preset(s))"
                    : $"All traffic EXCEPT {domains.Count} domain(s)");
        }
        else
        {
            CountLabel.Text = LocalizationManager.IsRussian
                ? (fullPresets > 0
                    ? $"ТОЛЬКО {domains.Count} дом. ({fullPresets} прес.)"
                    : $"ТОЛЬКО {domains.Count} дом.")
                : (fullPresets > 0
                    ? $"ONLY {domains.Count} domain(s) ({fullPresets} preset(s))"
                    : $"ONLY {domains.Count} domain(s)");
        }
    }

    private static string NormalizeDomainToken(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        if (s.StartsWith("https://", StringComparison.Ordinal)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.Ordinal)) s = s[7..];
        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        return s.TrimEnd('.');
    }

    private static bool IsValidDomainPattern(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw;
        if (text.StartsWith("*.", StringComparison.Ordinal)) text = text[2..];
        else if (text.StartsWith('.')) text = text[1..];
        if (text.Length is < 1 or > 253) return false;
        if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '*' or ':'))
            return false;
        if (IPAddress.TryParse(text, out _)) return false;
        return true;
    }

    private sealed class PresetServiceVm : INotifyPropertyChanged
    {
        private PresetSelectionState selectionState;

        public PresetServiceVm(DomainPresetService service, PresetSelectionState state)
        {
            Service = service;
            selectionState = state;
            TooltipText = BuildTooltip(service);
        }

        public DomainPresetService Service { get; }
        public string Name => Service.Name;
        public string Description => Service.Description ?? string.Empty;
        public string DomainCountText => Service.Domains.Count.ToString();
        public string TooltipText { get; }

        public PresetSelectionState SelectionState
        {
            get => selectionState;
            set
            {
                if (selectionState == value) return;
                selectionState = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionState)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public bool? IsChecked => selectionState switch
        {
            PresetSelectionState.Full => true,
            PresetSelectionState.Partial => null,
            _ => false
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        private static string BuildTooltip(DomainPresetService svc)
        {
            var header = string.IsNullOrWhiteSpace(svc.Description)
                ? svc.Name
                : $"{svc.Name}\n{svc.Description}";
            return $"{header}\n\nDomains ({svc.Domains.Count}):\n" + string.Join("\n", svc.Domains);
        }
    }

    private sealed class PresetCategoryVm : INotifyPropertyChanged
    {
        private readonly Action<string, bool> onExpandedChanged;
        private bool isExpanded;
        private int selectedCount;

        public PresetCategoryVm(
            DomainPresetCategory category,
            List<PresetServiceVm> services,
            bool initialExpanded,
            Action<string, bool> onExpandedChanged)
        {
            Category = category;
            Services = services;
            isExpanded = initialExpanded;
            this.onExpandedChanged = onExpandedChanged;
            RecalculateCounts();
        }

        public DomainPresetCategory Category { get; }
        public string Name => Category.Name;
        public List<PresetServiceVm> Services { get; }

        public bool IsExpanded
        {
            get => isExpanded;
            set
            {
                if (isExpanded == value) return;
                isExpanded = value;
                onExpandedChanged(Category.Id, value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }

        public bool AllVisibleSelected => Services.Count > 0 && selectedCount == Services.Count;
        public string SelectedCountText => $"{selectedCount} / {Services.Count}";
        public string BulkActionText => AllVisibleSelected ? "None" : "All";
        public System.Windows.Media.Brush BadgeBackground => ResolveThemeBrush(selectedCount > 0 ? "PillOkBgBrush" : "BgInputBrush");
        public System.Windows.Media.Brush BadgeBorder => ResolveThemeBrush(selectedCount > 0 ? "AccentGreenBorderBrush" : "BorderSubtleBrush");
        public System.Windows.Media.Brush BadgeForeground => ResolveThemeBrush(selectedCount > 0 ? "AccentGreenBrush" : "TextMutedBrush");

        public void RefreshSelection(HashSet<string> domainSet)
        {
            foreach (var svc in Services)
                svc.SelectionState = DomainPresetStore.GetSelectionState(domainSet, svc.Service);
            RecalculateCounts();
        }

        private void RecalculateCounts()
        {
            selectedCount = Services.Count(static s => s.SelectionState == PresetSelectionState.Full);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AllVisibleSelected)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedCountText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BulkActionText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeBackground)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeBorder)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeForeground)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private static System.Windows.Media.Brush ResolveThemeBrush(string key) =>
            System.Windows.Application.Current?.TryFindResource(key) as System.Windows.Media.Brush
            ?? System.Windows.Media.Brushes.Transparent;
    }
}
