using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using AppRoute.Contracts;
using AppRoute.Core;
using AppRoute.UI.Controls;

namespace AppRoute.UI.ViewModels;

public sealed record ChartLegendItem(
    string Label,
    SolidColorBrush AccentBrush,
    string CurrentSpeedText);

public sealed class RouteTrafficRow
{
    public required string RouteKey { get; init; }
    public required string RouteName { get; init; }
    public required bool IsDirect { get; init; }
    public required System.Windows.Media.Color AccentColor { get; init; }
    public required SolidColorBrush AccentBrush { get; init; }
    public long TodayBytes { get; init; }
    public long TodaySent { get; init; }
    public long TodayReceived { get; init; }
    public long AllTimeBytes { get; init; }
    public int ActiveFlows { get; init; }
    public long TotalConnections { get; init; }
    public double LiveBytesPerSec { get; init; }
    public double ShareRatio { get; init; }
    public double BarRatio { get; init; }

    public string TodayTotalText { get; init; } = "0 B";
    public string TodaySplitText { get; init; } = "";
    public string AllTimeTotalText { get; init; } = "0 B";
    public string LiveSpeedText { get; init; } = "-";
    public string SharePercentText { get; init; } = "0%";
    public string ActiveFlowsText { get; init; } = "0";
    public bool HasActiveFlows => ActiveFlows > 0;

    public GridLength BarFillWidth => new(Math.Max(0.02, BarRatio), GridUnitType.Star);
    public GridLength BarEmptyWidth => new(Math.Max(0, 1.0 - Math.Max(0.02, BarRatio)), GridUnitType.Star);
}

public sealed class AppActivityRow
{
    public required string ProcessName { get; init; }
    public string? ExecutablePath { get; init; }
    public ImageSource? Icon { get; init; }
    public int ActiveFlows { get; init; }
    public bool HasActiveFlows => ActiveFlows > 0;
    public string ActiveFlowsBadge => ActiveFlows > 0 ? ActiveFlows.ToString() : "-";

    public required string RouteLabel { get; init; }
    public required string RouteBadgeKind { get; init; } // "Proxy", "Direct", "Mixed"
    public required SolidColorBrush RouteAccentBrush { get; init; }

    public double LiveDownBps { get; init; }
    public double LiveUpBps { get; init; }
    public double LiveTotalBps => LiveDownBps + LiveUpBps;
    public string LiveSpeedText { get; init; } = "-";
    public string LiveDownText => LiveTotalBps >= 64 ? $"↓ {LiveTrafficChart.FormatSpeedCompact(LiveDownBps)}" : "-";
    public string LiveUpText => LiveTotalBps >= 64 ? $"↑ {LiveTrafficChart.FormatSpeedCompact(LiveUpBps)}" : "";
    public bool HasLiveSpeed => LiveTotalBps >= 64;

    public long TodayBytes { get; init; }
    public long TodaySent { get; init; }
    public long TodayReceived { get; init; }
    public long TodayProxiedBytes { get; init; }
    public long TodayDirectBytes { get; init; }

    public long AllTimeBytes { get; init; }
    public long AllTimeSent { get; init; }
    public long AllTimeReceived { get; init; }
    public long AllTimeProxiedBytes { get; init; }
    public long AllTimeDirectBytes { get; init; }

    public string TodayTotalText { get; init; } = "0 B";
    public string TodaySplitText { get; init; } = "";
    public string AllTimeTotalText { get; init; } = "0 B";
    public string AllTimeSplitText { get; init; } = "";
    public string SharePercentText { get; init; } = "0%";
    public string ProxyShareTooltip { get; init; } = "";

    public double ProxyFraction { get; init; }
    public double VolumeBarRatio { get; init; }

    public GridLength ProxyBarWidth => new(ProxyFraction, GridUnitType.Star);
    public GridLength DirectBarWidth => new(Math.Max(0, 1.0 - ProxyFraction), GridUnitType.Star);
    public GridLength VolumeFillWidth => new(Math.Max(0.02, VolumeBarRatio), GridUnitType.Star);
    public GridLength VolumeEmptyWidth => new(Math.Max(0, 1.0 - Math.Max(0.02, VolumeBarRatio)), GridUnitType.Star);
}

public sealed partial class MainViewModel
{
    private const int ChartWindowSamples = 60;

    private readonly double[] totalDownHistory = new double[ChartWindowSamples];
    private readonly double[] totalUpHistory = new double[ChartWindowSamples];
    private readonly Dictionary<string, double[]> routeSpeedHistory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> routeDisplayNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> routeIsDirectMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> routeColorIndexMap = new(StringComparer.OrdinalIgnoreCase);
    private int nextProxyColorIndex;

    private DateTimeOffset? prevTrafficCapturedUtc;
    private long prevTotalRecv;
    private long prevTotalSent;
    private readonly Dictionary<string, long> prevRouteTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Sent, long Recv)> prevAppTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (double DownBps, double UpBps)> lastAppSpeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> lastRouteSpeeds = new(StringComparer.OrdinalIgnoreCase);

    private TrafficSnapshotDto? lastTrafficSnapshot;
    private readonly List<AppActivityRow> allActivityApps = [];

    private bool isChartModeTotal = true;
    private bool isActivityByAppView = true;
    private string activitySearchText = "";

    private IReadOnlyList<TrafficChartSeries> dashboardChartSeries = [];
    private IReadOnlyList<RouteDonutSlice> dashboardDonutSlices = [];
    private string dashboardDonutTotalText = "0 B";
    private string dashboardDonutSubtitle = "Today";

    private string liveDownSpeedText = "0 B/s";
    private string liveUpSpeedText = "0 B/s";
    private string peakSpeedText = "0 B/s";
    private string todayTotalTrafficText = "0 B";
    private string todayProxyTrafficText = "0 B";
    private string todayDirectTrafficText = "0 B";
    private string allTimeTotalTrafficText = "0 B";
    private string todayProxyShareText = "0%";
    private string activeTotalFlowsText = "0";
    private string activeProxiedFlowsText = "0";
    private string activeDirectFlowsText = "0";
    private string activityGroupedSummaryText = "0 APPS · 0 ACTIVE";

    public ObservableCollection<ChartLegendItem> DashboardChartLegend { get; } = [];
    public ObservableCollection<RouteTrafficRow> DashboardRoutes { get; } = [];
    public ObservableCollection<AppActivityRow> DashboardTopApps { get; } = [];
    public ObservableCollection<AppActivityRow> FilteredActivityApps { get; } = [];

    public Action<int>? SelectTabRequested { get; set; }

    public RelayCommand SetChartTotalCommand { get; private set; } = null!;
    public RelayCommand SetChartByRouteCommand { get; private set; } = null!;
    public RelayCommand SetActivityByAppCommand { get; private set; } = null!;
    public RelayCommand SetActivityFlowsCommand { get; private set; } = null!;
    public AsyncRelayCommand ResetTrafficStatsCommand { get; private set; } = null!;
    public RelayCommand OpenActivityTabCommand { get; private set; } = null!;
    public RelayCommand OpenApplicationsTabCommand { get; private set; } = null!;
    public RelayCommand OpenProxiesTabCommand { get; private set; } = null!;
    public RelayCommand OpenDnsTabCommand { get; private set; } = null!;

    private void InitializeTelemetry()
    {
        SetChartTotalCommand = new RelayCommand(_ => SetChartMode(true));
        SetChartByRouteCommand = new RelayCommand(_ => SetChartMode(false));
        SetActivityByAppCommand = new RelayCommand(_ => SetActivityView(true));
        SetActivityFlowsCommand = new RelayCommand(_ => SetActivityView(false));
        ResetTrafficStatsCommand = new AsyncRelayCommand(_ => ResetTrafficStatsAsync());
        OpenActivityTabCommand = new RelayCommand(_ => SelectTabRequested?.Invoke(4));
        OpenApplicationsTabCommand = new RelayCommand(_ => SelectTabRequested?.Invoke(1));
        OpenProxiesTabCommand = new RelayCommand(_ => SelectTabRequested?.Invoke(2));
        OpenDnsTabCommand = new RelayCommand(_ => SelectTabRequested?.Invoke(3));

        RebuildDashboardCharts();
    }

    public bool IsChartModeTotal
    {
        get => isChartModeTotal;
        private set
        {
            if (SetProperty(ref isChartModeTotal, value))
                OnPropertyChanged(nameof(IsChartModeByRoute));
        }
    }

    public bool IsChartModeByRoute => !isChartModeTotal;

    public bool IsActivityByAppView
    {
        get => isActivityByAppView;
        private set
        {
            if (SetProperty(ref isActivityByAppView, value))
                OnPropertyChanged(nameof(IsActivityFlowsView));
        }
    }

    public bool IsActivityFlowsView => !isActivityByAppView;

    public string ActivitySearchText
    {
        get => activitySearchText;
        set
        {
            if (SetProperty(ref activitySearchText, value))
                ApplyActivityAppFilter();
        }
    }

    public IReadOnlyList<TrafficChartSeries> DashboardChartSeries
    {
        get => dashboardChartSeries;
        private set => SetProperty(ref dashboardChartSeries, value);
    }

    public IReadOnlyList<RouteDonutSlice> DashboardDonutSlices
    {
        get => dashboardDonutSlices;
        private set => SetProperty(ref dashboardDonutSlices, value);
    }

    public string DashboardDonutTotalText
    {
        get => dashboardDonutTotalText;
        private set => SetProperty(ref dashboardDonutTotalText, value);
    }

    public string DashboardDonutSubtitle
    {
        get => dashboardDonutSubtitle;
        private set => SetProperty(ref dashboardDonutSubtitle, value);
    }

    public string LiveDownSpeedText
    {
        get => liveDownSpeedText;
        private set => SetProperty(ref liveDownSpeedText, value);
    }

    public string LiveUpSpeedText
    {
        get => liveUpSpeedText;
        private set => SetProperty(ref liveUpSpeedText, value);
    }

    public string PeakSpeedText
    {
        get => peakSpeedText;
        private set => SetProperty(ref peakSpeedText, value);
    }

    public string TodayTotalTrafficText
    {
        get => todayTotalTrafficText;
        private set => SetProperty(ref todayTotalTrafficText, value);
    }

    public string TodayProxyTrafficText
    {
        get => todayProxyTrafficText;
        private set => SetProperty(ref todayProxyTrafficText, value);
    }

    public string TodayDirectTrafficText
    {
        get => todayDirectTrafficText;
        private set => SetProperty(ref todayDirectTrafficText, value);
    }

    public string AllTimeTotalTrafficText
    {
        get => allTimeTotalTrafficText;
        private set => SetProperty(ref allTimeTotalTrafficText, value);
    }

    public string TodayProxyShareText
    {
        get => todayProxyShareText;
        private set => SetProperty(ref todayProxyShareText, value);
    }

    public string ActiveTotalFlowsText
    {
        get => activeTotalFlowsText;
        private set => SetProperty(ref activeTotalFlowsText, value);
    }

    public string ActiveProxiedFlowsText
    {
        get => activeProxiedFlowsText;
        private set => SetProperty(ref activeProxiedFlowsText, value);
    }

    public string ActiveDirectFlowsText
    {
        get => activeDirectFlowsText;
        private set => SetProperty(ref activeDirectFlowsText, value);
    }

    public string ActivityGroupedSummaryText
    {
        get => activityGroupedSummaryText;
        private set => SetProperty(ref activityGroupedSummaryText, value);
    }

    public string DashboardModeTitle
    {
        get
        {
            var ru = LocalizationManager.IsRussian;
            return GlobalRoute.Action switch
            {
                RouteAction.Proxy => ru ? "ОБЩИЙ TUN" : "GLOBAL TUN",
                RouteAction.Block => "KILL SWITCH",
                _ => ru ? "ПО ПРИЛОЖЕНИЯМ" : "PER-APP"
            };
        }
    }

    public string DashboardModeKind => GlobalRoute.Action switch
    {
        RouteAction.Proxy => "Proxy",
        RouteAction.Block => "Block",
        _ => "Direct"
    };

    public string DashboardModeSubtitle
    {
        get
        {
            var ru = LocalizationManager.IsRussian;
            var userRuleCount = Rules.Count(r => r.IsUserRule);
            return GlobalRoute.Action switch
            {
                RouteAction.Proxy => ru
                    ? $"Весь трафик через прокси · правил: {userRuleCount}"
                    : $"All system traffic proxied · {userRuleCount} overrides",
                RouteAction.Block => ru
                    ? $"Блокировка системы · исключений: {userRuleCount}"
                    : $"System blocked · {userRuleCount} allow rules",
                _ => ru
                    ? $"Точечная маршрутизация · правил: {userRuleCount}"
                    : $"Split tunneling active · {userRuleCount} app rules"
            };
        }
    }

    public string DashboardEngineHealthText
    {
        get
        {
            var ru = LocalizationManager.IsRussian;
            if (!IsConnected || CurrentStatus is null)
                return ru ? "Служба остановлена" : "Service stopped";
            var backend = string.IsNullOrWhiteSpace(CurrentStatus.InterceptBackend) ? "Wintun" : CurrentStatus.InterceptBackend;
            var healthy = CurrentStatus.RelayHealthy;
            return ru
                ? $"{backend} · {(healthy ? "В норме" : "Ошибка")}"
                : $"{backend} · {(healthy ? "Healthy" : "Degraded")}";
        }
    }

    public string DashboardDnsHealthText
    {
        get
        {
            var ru = LocalizationManager.IsRussian;
            if (CurrentDnsStats is null)
                return ru ? "Системный DNS" : "System DNS";
            return CurrentDnsStats.Mode == DnsMode.GlobalSecureDns
                ? (ru ? "Шифрованный DoH" : "Encrypted DoH")
                : (ru ? "Системный DNS" : "System DNS");
        }
    }

    public string DashboardBootHealthText
    {
        get
        {
            var ru = LocalizationManager.IsRussian;
            var active = CurrentStatus?.BootProtection == ProtectionLevel.Active;
            return active
                ? (ru ? "Вкл" : "Active")
                : (ru ? "Выкл" : "Off");
        }
    }

    public string DashboardRulesCountText
    {
        get
        {
            var ru = LocalizationManager.IsRussian;
            var rules = Rules.Count(r => r.IsUserRule);
            var proxies = Proxies.Count;
            return ru
                ? $"{rules} правил · {proxies} прокси"
                : $"{rules} rules · {proxies} proxies";
        }
    }

    public bool HasDashboardRoutes => DashboardRoutes.Count > 0;
    public bool HasDashboardTopApps => DashboardTopApps.Count > 0;
    public bool HasGroupedActivityApps => FilteredActivityApps.Count > 0;

    public void InjectTelemetrySnapshotForSmokeTest(TrafficSnapshotDto snapshot)
    {
        UpdateTrafficTelemetry(snapshot);
    }

    private void SetChartMode(bool totalMode)
    {
        IsChartModeTotal = totalMode;
        RebuildDashboardCharts();
    }

    private void SetActivityView(bool byApp)
    {
        IsActivityByAppView = byApp;
        if (!byApp)
            _ = RefreshConnectionsOnlyAsync();
    }

    private async Task ResetTrafficStatsAsync()
    {
        try
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "ResetTrafficStats"), TimeSpan.FromSeconds(5));
            if (!resp.Ok)
            {
                ActivityNotice = $"Reset stats failed: {resp.ErrorMessage}";
                return;
            }

            Array.Clear(totalDownHistory);
            Array.Clear(totalUpHistory);
            routeSpeedHistory.Clear();
            prevRouteTotals.Clear();
            prevAppTotals.Clear();
            lastAppSpeeds.Clear();
            lastRouteSpeeds.Clear();
            prevTrafficCapturedUtc = null;
            prevTotalRecv = 0;
            prevTotalSent = 0;

            UpdateTrafficTelemetry(resp.Traffic);
            ActivityNotice = LocalizationManager.IsRussian
                ? "Счётчики трафика сброшены."
                : "Traffic counters reset.";
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Reset stats error: {ex.Message}";
        }
    }

    private void NotifyTelemetryThemeOrLanguageChanged()
    {
        OnPropertyChanged(nameof(DashboardModeTitle));
        OnPropertyChanged(nameof(DashboardModeKind));
        OnPropertyChanged(nameof(DashboardModeSubtitle));
        OnPropertyChanged(nameof(DashboardEngineHealthText));
        OnPropertyChanged(nameof(DashboardDnsHealthText));
        OnPropertyChanged(nameof(DashboardBootHealthText));
        OnPropertyChanged(nameof(DashboardRulesCountText));
        RebuildTelemetryViewsFromLastSnapshot();
    }

    private void UpdateTrafficTelemetry(TrafficSnapshotDto? snapshot)
    {
        OnPropertyChanged(nameof(DashboardModeTitle));
        OnPropertyChanged(nameof(DashboardModeKind));
        OnPropertyChanged(nameof(DashboardModeSubtitle));
        OnPropertyChanged(nameof(DashboardEngineHealthText));
        OnPropertyChanged(nameof(DashboardDnsHealthText));
        OnPropertyChanged(nameof(DashboardBootHealthText));
        OnPropertyChanged(nameof(DashboardRulesCountText));

        if (snapshot is null)
        {
            lastTrafficSnapshot = null;
            RebuildTelemetryViewsFromLastSnapshot();
            return;
        }

        double downBps = 0;
        double upBps = 0;
        var currentRouteSpeeds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        if (prevTrafficCapturedUtc.HasValue)
        {
            var dt = (snapshot.CapturedUtc - prevTrafficCapturedUtc.Value).TotalSeconds;
            if (dt > 0.15 && dt < 20.0)
            {
                var dRecv = Math.Max(0, snapshot.TotalBytesReceived - prevTotalRecv);
                var dSent = Math.Max(0, snapshot.TotalBytesSent - prevTotalSent);
                downBps = dRecv / dt;
                upBps = dSent / dt;

                foreach (var r in snapshot.Routes)
                {
                    var totalR = r.BytesSent + r.BytesReceived;
                    if (prevRouteTotals.TryGetValue(r.RouteKey, out var prevR))
                        currentRouteSpeeds[r.RouteKey] = Math.Max(0, totalR - prevR) / dt;
                    else
                        currentRouteSpeeds[r.RouteKey] = 0;
                }

                lastAppSpeeds.Clear();
                foreach (var a in snapshot.TopApps)
                {
                    if (prevAppTotals.TryGetValue(a.ProcessName, out var prevA))
                    {
                        var appDown = Math.Max(0, a.BytesReceived - prevA.Recv) / dt;
                        var appUp = Math.Max(0, a.BytesSent - prevA.Sent) / dt;
                        lastAppSpeeds[a.ProcessName] = (appDown, appUp);
                    }
                    else
                    {
                        lastAppSpeeds[a.ProcessName] = (0, 0);
                    }
                }
            }
        }

        prevTrafficCapturedUtc = snapshot.CapturedUtc;
        prevTotalRecv = snapshot.TotalBytesReceived;
        prevTotalSent = snapshot.TotalBytesSent;

        prevRouteTotals.Clear();
        lastRouteSpeeds.Clear();
        foreach (var r in snapshot.Routes)
        {
            prevRouteTotals[r.RouteKey] = r.BytesSent + r.BytesReceived;
            routeDisplayNames[r.RouteKey] = r.RouteName;
            routeIsDirectMap[r.RouteKey] = r.IsDirect;
            var speed = currentRouteSpeeds.GetValueOrDefault(r.RouteKey, 0);
            lastRouteSpeeds[r.RouteKey] = speed;
            if (!routeSpeedHistory.ContainsKey(r.RouteKey))
                routeSpeedHistory[r.RouteKey] = new double[ChartWindowSamples];
        }

        prevAppTotals.Clear();
        foreach (var a in snapshot.TopApps)
            prevAppTotals[a.ProcessName] = (a.BytesSent, a.BytesReceived);

        ShiftPush(totalDownHistory, downBps);
        ShiftPush(totalUpHistory, upBps);
        foreach (var kv in routeSpeedHistory)
        {
            var spd = currentRouteSpeeds.GetValueOrDefault(kv.Key, 0);
            ShiftPush(kv.Value, spd);
        }

        lastTrafficSnapshot = snapshot;
        LiveDownSpeedText = LiveTrafficChart.FormatSpeedCompact(downBps);
        LiveUpSpeedText = LiveTrafficChart.FormatSpeedCompact(upBps);

        double peak = 0;
        for (var i = 0; i < ChartWindowSamples; i++)
        {
            var sum = totalDownHistory[i] + totalUpHistory[i];
            if (sum > peak) peak = sum;
        }
        PeakSpeedText = LiveTrafficChart.FormatSpeedCompact(peak);

        RebuildTelemetryViewsFromLastSnapshot();
    }

    private void RebuildTelemetryViewsFromLastSnapshot()
    {
        var ru = LocalizationManager.IsRussian;
        var snap = lastTrafficSnapshot;

        if (snap is null)
        {
            TodayTotalTrafficText = "0 B";
            TodayProxyTrafficText = "0 B";
            TodayDirectTrafficText = "0 B";
            AllTimeTotalTrafficText = "0 B";
            TodayProxyShareText = "0%";
            ActiveTotalFlowsText = "0";
            ActiveProxiedFlowsText = "0";
            ActiveDirectFlowsText = "0";
            ActivityGroupedSummaryText = ru ? "0 ПРИЛОЖЕНИЙ · 0 АКТИВНЫХ" : "0 APPS · 0 ACTIVE";
            DashboardRoutes.Clear();
            DashboardTopApps.Clear();
            allActivityApps.Clear();
            FilteredActivityApps.Clear();
            DashboardDonutSlices = [];
            DashboardDonutTotalText = "0 B";
            DashboardDonutSubtitle = ru ? "За сегодня" : "Today";
            OnPropertyChanged(nameof(HasDashboardRoutes));
            OnPropertyChanged(nameof(HasDashboardTopApps));
            OnPropertyChanged(nameof(HasGroupedActivityApps));
            RebuildDashboardCharts();
            return;
        }

        var todayTotal = snap.TotalBytesSent + snap.TotalBytesReceived;
        var todayProxied = snap.ProxiedBytesSent + snap.ProxiedBytesReceived;
        var todayDirect = snap.DirectBytesSent + snap.DirectBytesReceived;
        var allTimeTotal = Math.Max(todayTotal, snap.AllTimeTotalSent + snap.AllTimeTotalReceived);
        var proxyPct = todayTotal > 0 ? Math.Round(todayProxied * 100.0 / todayTotal) : 0;

        TodayTotalTrafficText = FormatBytesCompact(todayTotal);
        TodayProxyTrafficText = FormatBytesCompact(todayProxied);
        TodayDirectTrafficText = FormatBytesCompact(todayDirect);
        AllTimeTotalTrafficText = FormatBytesCompact(allTimeTotal);
        TodayProxyShareText = $"{proxyPct:0}%";

        var totalActive = snap.ActiveProxiedFlows + snap.ActiveDirectFlows;
        ActiveTotalFlowsText = totalActive.ToString();
        ActiveProxiedFlowsText = snap.ActiveProxiedFlows.ToString();
        ActiveDirectFlowsText = snap.ActiveDirectFlows.ToString();

        // Routes breakdown (Dashboard)
        var sortedRoutes = snap.Routes
            .Select(r => new
            {
                Dto = r,
                Today = r.BytesSent + r.BytesReceived,
                AllTime = Math.Max(r.BytesSent + r.BytesReceived, r.AllTimeBytesSent + r.AllTimeBytesReceived)
            })
            .Where(x => x.Today > 0 || x.AllTime > 0 || x.Dto.ActiveFlows > 0)
            .OrderByDescending(x => x.Today)
            .ThenByDescending(x => x.AllTime)
            .ToList();

        var useAllTimeForDonut = todayTotal <= 0 && allTimeTotal > 0;
        var donutDenominator = useAllTimeForDonut
            ? sortedRoutes.Sum(x => (double)x.AllTime)
            : sortedRoutes.Sum(x => (double)x.Today);
        var maxRouteBar = sortedRoutes.Count > 0
            ? sortedRoutes.Max(x => useAllTimeForDonut ? (double)x.AllTime : (double)x.Today)
            : 1.0;
        if (maxRouteBar <= 0) maxRouteBar = 1.0;

        DashboardRoutes.Clear();
        var slices = new List<RouteDonutSlice>();
        foreach (var item in sortedRoutes)
        {
            var color = GetRouteColor(item.Dto.RouteKey, item.Dto.IsDirect);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            var metricVal = useAllTimeForDonut ? item.AllTime : item.Today;
            var share = donutDenominator > 0 ? metricVal / donutDenominator : 0.0;
            var speed = lastRouteSpeeds.GetValueOrDefault(item.Dto.RouteKey, 0);
            var label = item.Dto.IsDirect ? (ru ? "Напрямую" : "Direct") : item.Dto.RouteName;

            DashboardRoutes.Add(new RouteTrafficRow
            {
                RouteKey = item.Dto.RouteKey,
                RouteName = label,
                IsDirect = item.Dto.IsDirect,
                AccentColor = color,
                AccentBrush = brush,
                TodayBytes = item.Today,
                TodaySent = item.Dto.BytesSent,
                TodayReceived = item.Dto.BytesReceived,
                AllTimeBytes = item.AllTime,
                ActiveFlows = item.Dto.ActiveFlows,
                TotalConnections = item.Dto.TotalConnections,
                LiveBytesPerSec = speed,
                ShareRatio = share,
                BarRatio = Math.Clamp(metricVal / maxRouteBar, 0.03, 1.0),
                TodayTotalText = FormatBytesCompact(item.Today),
                TodaySplitText = $"↓ {FormatBytesCompact(item.Dto.BytesReceived)} · ↑ {FormatBytesCompact(item.Dto.BytesSent)}",
                AllTimeTotalText = FormatBytesCompact(item.AllTime),
                LiveSpeedText = speed >= 64 ? LiveTrafficChart.FormatSpeedCompact(speed) : "-",
                SharePercentText = $"{Math.Round(share * 100):0}%",
                ActiveFlowsText = item.Dto.ActiveFlows.ToString()
            });

            if (metricVal > 0)
            {
                slices.Add(new RouteDonutSlice(
                    label,
                    color,
                    metricVal,
                    FormatBytesCompact(metricVal),
                    $"{Math.Round(share * 100):0}%"));
            }
        }

        DashboardDonutSlices = slices;
        DashboardDonutTotalText = FormatBytesCompact(useAllTimeForDonut ? allTimeTotal : todayTotal);
        DashboardDonutSubtitle = useAllTimeForDonut
            ? (ru ? "Всего" : "All-time")
            : (ru ? "За сегодня" : "Today");

        // Apps breakdown (Dashboard Top 6 + Activity Grouped View)
        var sortedApps = snap.TopApps
            .Select(a => new
            {
                Dto = a,
                Today = a.BytesSent + a.BytesReceived,
                AllTime = Math.Max(a.BytesSent + a.BytesReceived, a.AllTimeBytesSent + a.AllTimeBytesReceived)
            })
            .Where(x => x.Today > 0 || x.AllTime > 0 || x.Dto.ActiveFlows > 0)
            .OrderByDescending(x => x.Today)
            .ThenByDescending(x => x.Dto.ActiveFlows)
            .ThenByDescending(x => x.AllTime)
            .ToList();

        var maxAppToday = sortedApps.Count > 0 ? sortedApps.Max(x => (double)Math.Max(x.Today, x.AllTime > 0 && todayTotal == 0 ? x.AllTime : 0)) : 1.0;
        if (maxAppToday <= 0) maxAppToday = 1.0;
        var appDenom = todayTotal > 0 ? (double)todayTotal : Math.Max(1.0, allTimeTotal);

        var isDark = ThemeManager.IsDarkEffective;
        var proxyBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(0, 229, 155) : System.Windows.Media.Color.FromRgb(5, 150, 105));
        var directBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(56, 189, 248) : System.Windows.Media.Color.FromRgb(2, 132, 199));
        var mixedBrush = new SolidColorBrush(isDark ? System.Windows.Media.Color.FromRgb(167, 139, 250) : System.Windows.Media.Color.FromRgb(124, 58, 237));
        proxyBrush.Freeze();
        directBrush.Freeze();
        mixedBrush.Freeze();

        allActivityApps.Clear();
        DashboardTopApps.Clear();

        foreach (var item in sortedApps)
        {
            var a = item.Dto;
            var (appDownBps, appUpBps) = lastAppSpeeds.GetValueOrDefault(a.ProcessName, (0.0, 0.0));
            var effProxied = item.Today > 0 ? a.ProxiedBytes : a.AllTimeProxiedBytes;
            var effDirect = item.Today > 0 ? a.DirectBytes : a.AllTimeDirectBytes;
            var effSum = effProxied + effDirect;
            var proxyFrac = effSum > 0 ? Math.Clamp((double)effProxied / effSum, 0.0, 1.0) : 0.0;

            string routeKind;
            string routeLabel;
            SolidColorBrush routeAccent;
            if (effProxied > 0 && effDirect > 0)
            {
                routeKind = "Mixed";
                routeLabel = !string.IsNullOrWhiteSpace(a.LastRouteName) && !string.Equals(a.LastRouteName, "Direct", StringComparison.OrdinalIgnoreCase)
                    ? $"{a.LastRouteName} + {(ru ? "Прямой" : "Direct")}"
                    : (ru ? "Смешанный" : "Mixed");
                routeAccent = mixedBrush;
            }
            else if (effProxied > 0)
            {
                routeKind = "Proxy";
                routeLabel = !string.IsNullOrWhiteSpace(a.LastRouteName) && !string.Equals(a.LastRouteName, "Direct", StringComparison.OrdinalIgnoreCase)
                    ? a.LastRouteName
                    : (ru ? "Прокси" : "Proxy");
                routeAccent = proxyBrush;
            }
            else
            {
                routeKind = "Direct";
                routeLabel = ru ? "Напрямую" : "Direct";
                routeAccent = directBrush;
            }

            var liveText = appDownBps + appUpBps >= 64
                ? $"↓ {LiveTrafficChart.FormatSpeedCompact(appDownBps)} · ↑ {LiveTrafficChart.FormatSpeedCompact(appUpBps)}"
                : "-";

            var barVal = todayTotal > 0 ? (double)item.Today : (double)item.AllTime;
            var shareVal = (todayTotal > 0 ? item.Today : item.AllTime) / appDenom;
            var proxyPctApp = Math.Round(proxyFrac * 100);
            var proxyTip = ru
                ? $"Прокси: {FormatBytesCompact(effProxied)} ({proxyPctApp:0}%) · Напрямую: {FormatBytesCompact(effDirect)} ({100 - proxyPctApp:0}%)"
                : $"Proxy: {FormatBytesCompact(effProxied)} ({proxyPctApp:0}%) · Direct: {FormatBytesCompact(effDirect)} ({100 - proxyPctApp:0}%)";

            var row = new AppActivityRow
            {
                ProcessName = a.ProcessName,
                ExecutablePath = a.ExecutablePath,
                Icon = !string.IsNullOrWhiteSpace(a.ExecutablePath) ? AppIconCache.GetIcon(a.ExecutablePath) : null,
                ActiveFlows = a.ActiveFlows,
                RouteLabel = routeLabel,
                RouteBadgeKind = routeKind,
                RouteAccentBrush = routeAccent,
                LiveDownBps = appDownBps,
                LiveUpBps = appUpBps,
                LiveSpeedText = liveText,
                TodayBytes = item.Today,
                TodaySent = a.BytesSent,
                TodayReceived = a.BytesReceived,
                TodayProxiedBytes = a.ProxiedBytes,
                TodayDirectBytes = a.DirectBytes,
                AllTimeBytes = item.AllTime,
                AllTimeSent = a.AllTimeBytesSent,
                AllTimeReceived = a.AllTimeBytesReceived,
                AllTimeProxiedBytes = a.AllTimeProxiedBytes,
                AllTimeDirectBytes = a.AllTimeDirectBytes,
                TodayTotalText = FormatBytesCompact(item.Today),
                TodaySplitText = $"↓ {FormatBytesCompact(a.BytesReceived)} · ↑ {FormatBytesCompact(a.BytesSent)}",
                AllTimeTotalText = FormatBytesCompact(item.AllTime),
                AllTimeSplitText = $"↓ {FormatBytesCompact(a.AllTimeBytesReceived)} · ↑ {FormatBytesCompact(a.AllTimeBytesSent)}",
                SharePercentText = $"{Math.Round(shareVal * 100):0}%",
                ProxyShareTooltip = proxyTip,
                ProxyFraction = proxyFrac,
                VolumeBarRatio = Math.Clamp(barVal / maxAppToday, 0.03, 1.0)
            };

            allActivityApps.Add(row);
            if (DashboardTopApps.Count < 6)
                DashboardTopApps.Add(row);
        }

        ActivityGroupedSummaryText = ru
            ? $"{allActivityApps.Count} ПРИЛ. · {totalActive} ПОТОКОВ · {TodayTotalTrafficText}"
            : $"{allActivityApps.Count} APPS · {totalActive} FLOWS · {TodayTotalTrafficText}";

        ApplyActivityAppFilter();
        OnPropertyChanged(nameof(HasDashboardRoutes));
        OnPropertyChanged(nameof(HasDashboardTopApps));
        RebuildDashboardCharts();
    }

    private void ApplyActivityAppFilter()
    {
        var query = activitySearchText?.Trim();
        FilteredActivityApps.Clear();
        foreach (var app in allActivityApps)
        {
            if (string.IsNullOrWhiteSpace(query) ||
                app.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                app.RouteLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(app.ExecutablePath) && app.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredActivityApps.Add(app);
            }
        }
        OnPropertyChanged(nameof(HasGroupedActivityApps));
    }

    private void RebuildDashboardCharts()
    {
        var isDark = ThemeManager.IsDarkEffective;
        var ru = LocalizationManager.IsRussian;
        var series = new List<TrafficChartSeries>();
        DashboardChartLegend.Clear();

        if (IsChartModeTotal)
        {
            var downColor = isDark ? System.Windows.Media.Color.FromRgb(0, 229, 155) : System.Windows.Media.Color.FromRgb(5, 150, 105);
            var upColor = isDark ? System.Windows.Media.Color.FromRgb(56, 189, 248) : System.Windows.Media.Color.FromRgb(2, 132, 199);
            var downLabel = ru ? "Загрузка ↓" : "Download ↓";
            var upLabel = ru ? "Отдача ↑" : "Upload ↑";
            var downSpeed = LiveTrafficChart.FormatSpeedCompact(totalDownHistory[^1]);
            var upSpeed = LiveTrafficChart.FormatSpeedCompact(totalUpHistory[^1]);

            series.Add(new TrafficChartSeries("total_down", downLabel, downColor, (double[])totalDownHistory.Clone(), downSpeed));
            series.Add(new TrafficChartSeries("total_up", upLabel, upColor, (double[])totalUpHistory.Clone(), upSpeed, IsDashed: true));

            var downBrush = new SolidColorBrush(downColor); downBrush.Freeze();
            var upBrush = new SolidColorBrush(upColor); upBrush.Freeze();
            DashboardChartLegend.Add(new ChartLegendItem(downLabel, downBrush, downSpeed));
            DashboardChartLegend.Add(new ChartLegendItem(upLabel, upBrush, upSpeed));
        }
        else
        {
            // Top 6 routes by recent volume/activity
            var rankedKeys = routeSpeedHistory
                .OrderByDescending(kv => kv.Value[^1])
                .ThenByDescending(kv => kv.Value.Sum())
                .Take(6)
                .ToList();

            foreach (var kv in rankedKeys)
            {
                var isDirect = routeIsDirectMap.GetValueOrDefault(kv.Key, string.Equals(kv.Key, "direct", StringComparison.OrdinalIgnoreCase));
                var name = isDirect
                    ? (ru ? "Напрямую" : "Direct")
                    : routeDisplayNames.GetValueOrDefault(kv.Key, kv.Key);
                var color = GetRouteColor(kv.Key, isDirect);
                var spdText = LiveTrafficChart.FormatSpeedCompact(kv.Value[^1]);

                series.Add(new TrafficChartSeries(kv.Key, name, color, (double[])kv.Value.Clone(), spdText));
                var brush = new SolidColorBrush(color); brush.Freeze();
                DashboardChartLegend.Add(new ChartLegendItem(name, brush, spdText));
            }
        }

        DashboardChartSeries = series;
    }

    private System.Windows.Media.Color GetRouteColor(string routeKey, bool isDirect)
    {
        var isDark = ThemeManager.IsDarkEffective;
        if (isDirect || string.Equals(routeKey, "direct", StringComparison.OrdinalIgnoreCase))
            return isDark ? System.Windows.Media.Color.FromRgb(56, 189, 248) : System.Windows.Media.Color.FromRgb(2, 132, 199);

        if (!routeColorIndexMap.TryGetValue(routeKey, out var idx))
        {
            idx = nextProxyColorIndex++;
            routeColorIndexMap[routeKey] = idx;
        }

        System.Windows.Media.Color[] darkPalette =
        [
            System.Windows.Media.Color.FromRgb(0, 229, 155),   // Emerald
            System.Windows.Media.Color.FromRgb(167, 139, 250), // Violet
            System.Windows.Media.Color.FromRgb(245, 158, 11),  // Amber
            System.Windows.Media.Color.FromRgb(251, 113, 133), // Rose
            System.Windows.Media.Color.FromRgb(45, 212, 191),  // Teal
            System.Windows.Media.Color.FromRgb(129, 140, 248)  // Indigo
        ];
        System.Windows.Media.Color[] lightPalette =
        [
            System.Windows.Media.Color.FromRgb(5, 150, 105),   // Emerald
            System.Windows.Media.Color.FromRgb(124, 58, 237),  // Violet
            System.Windows.Media.Color.FromRgb(217, 119, 6),   // Amber
            System.Windows.Media.Color.FromRgb(225, 29, 72),   // Rose
            System.Windows.Media.Color.FromRgb(13, 148, 136),  // Teal
            System.Windows.Media.Color.FromRgb(79, 70, 229)    // Indigo
        ];

        var palette = isDark ? darkPalette : lightPalette;
        return palette[idx % palette.Length];
    }

    private static void ShiftPush(double[] buffer, double value)
    {
        Array.Copy(buffer, 1, buffer, 0, buffer.Length - 1);
        buffer[^1] = value;
    }

    private static string FormatBytesCompact(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.##} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }
}
