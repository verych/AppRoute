using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using AppRoute.UI.ViewModels;

namespace AppRoute.UI;

public partial class FallbackProxiesWindow : Window
{
    public sealed class FallbackChoiceItem : ObservableObject
    {
        private bool isSelected;
        private int orderNumber;

        public required Guid ProxyId { get; init; }
        public required string Name { get; init; }
        public required string EndpointDetail { get; init; }
        public required string UdpBadge { get; init; }
        public required System.Windows.Media.Brush DotBrush { get; init; }

        public bool IsSelected
        {
            get => isSelected;
            set => SetProperty(ref isSelected, value);
        }

        public int OrderNumber
        {
            get => orderNumber;
            set
            {
                if (SetProperty(ref orderNumber, value))
                {
                    OnPropertyChanged(nameof(HasOrderBadge));
                    OnPropertyChanged(nameof(OrderBadge));
                }
            }
        }

        public bool HasOrderBadge => OrderNumber > 0;
        public string OrderBadge => OrderNumber > 0 ? $"#{OrderNumber}" : "";
    }

    private readonly ObservableCollection<FallbackChoiceItem> items = [];

    public FallbackProxiesWindow(
        string appName,
        EditableProxyItem? primaryProxy,
        IEnumerable<EditableProxyItem> allProxies,
        IReadOnlyList<Guid> currentFallbackIds)
    {
        InitializeComponent();
        DarkTitleBarHelper.Apply(this);

        HeaderTitle.Text = $"// FALLBACK PROXIES FOR {appName.ToUpperInvariant()}";
        PrimaryProxyLabel.Text = primaryProxy is not null
            ? $"{primaryProxy.Name} ({primaryProxy.Protocol} {primaryProxy.Host}:{primaryProxy.Port})"
            : "(No primary proxy selected)";

        var candidateMap = allProxies
            .Where(p => primaryProxy is null || p.Id != primaryProxy.Id)
            .ToDictionary(static p => p.Id);

        // Place already selected fallbacks first in their configured priority order.
        var addedIds = new HashSet<Guid>();
        foreach (var fbId in currentFallbackIds)
        {
            if (candidateMap.TryGetValue(fbId, out var proxy) && addedIds.Add(fbId))
                items.Add(CreateChoice(proxy, selected: true));
        }

        // Append remaining available proxies.
        foreach (var proxy in allProxies)
        {
            if (primaryProxy is not null && proxy.Id == primaryProxy.Id) continue;
            if (addedIds.Add(proxy.Id))
                items.Add(CreateChoice(proxy, selected: false));
        }

        ProxiesList.ItemsSource = items;
        RefreshOrderBadges();
        UpdateButtons();
    }

    public IReadOnlyList<Guid> SelectedFallbackIds =>
        items.Where(static i => i.IsSelected).Select(static i => i.ProxyId).ToList();

    private static FallbackChoiceItem CreateChoice(EditableProxyItem proxy, bool selected)
    {
        var resKey = proxy.IsCompanionOnline
            ? "AccentGreenBrush"
            : proxy.IsCompanionOffline
                ? "TextDimBrush"
                : "AccentCyanBrush";
        var dotBrush = System.Windows.Application.Current?.TryFindResource(resKey) as System.Windows.Media.Brush
            ?? new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));

        return new FallbackChoiceItem
        {
            ProxyId = proxy.Id,
            Name = proxy.IsCompanionOffline ? $"{proxy.Name} [Offline]" : proxy.Name,
            EndpointDetail = $"{proxy.Protocol} · {proxy.Host}:{proxy.Port} · {proxy.StatusBadge}",
            UdpBadge = proxy.UdpBadge,
            DotBrush = dotBrush,
            IsSelected = selected
        };
    }

    private void ProxyCheckBox_Click(object sender, RoutedEventArgs e)
    {
        RefreshOrderBadges();
        UpdateButtons();
    }

    private void ProxiesList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateButtons();

    private void MoveUpButton_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);

    private void MoveDownButton_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int delta)
    {
        var idx = ProxiesList.SelectedIndex;
        var next = idx + delta;
        if (idx < 0 || next < 0 || next >= items.Count) return;
        items.Move(idx, next);
        ProxiesList.SelectedIndex = next;
        RefreshOrderBadges();
        UpdateButtons();
    }

    private void ClearAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in items)
            item.IsSelected = false;
        RefreshOrderBadges();
        UpdateButtons();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void RefreshOrderBadges()
    {
        var order = 1;
        foreach (var item in items)
        {
            item.OrderNumber = item.IsSelected ? order++ : 0;
        }
        var count = order - 1;
        EmptyStateText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountLabel.Text = count == 0
            ? "No fallback proxies"
            : count == 1
                ? "1 backup proxy"
                : $"{count} backup proxies";
    }

    private void UpdateButtons()
    {
        var idx = ProxiesList.SelectedIndex;
        MoveUpBtn.IsEnabled = idx > 0;
        MoveDownBtn.IsEnabled = idx >= 0 && idx < items.Count - 1;
    }
}
