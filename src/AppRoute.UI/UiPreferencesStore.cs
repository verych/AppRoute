using System.IO;
using System.Text.Json;
using AppRoute.Proxy;

namespace AppRoute.UI;

public sealed record UiPreferencesState(
    Dictionary<Guid, Guid>? RulePreferredProxies = null,
    string? LanScanPortsText = null,
    string? ThemeMode = null,
    string? Language = null);

public static class UiPreferencesStore
{
    private static readonly object SaveGate = new();

    private static string StoreDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppRoute");

    public static string DiscoveredProxiesPath => Path.Combine(StoreDir, "discovered-proxies.json");
    public static string PreferencesPath => Path.Combine(StoreDir, "ui-preferences.json");

    public static IReadOnlyList<DiscoveredProxy> LoadDiscoveredProxies() =>
        ProxyDiscovery.LoadCache(DiscoveredProxiesPath);

    public static void SaveDiscoveredProxies(IEnumerable<DiscoveredProxy> proxies) =>
        ProxyDiscovery.SaveCache(DiscoveredProxiesPath, proxies);

    public static UiPreferencesState LoadPreferences()
    {
        try
        {
            if (!File.Exists(PreferencesPath))
                return new UiPreferencesState(new Dictionary<Guid, Guid>(), null);
            var json = File.ReadAllText(PreferencesPath);
            var state = JsonSerializer.Deserialize<UiPreferencesState>(json);
            return state is null
                ? new UiPreferencesState(new Dictionary<Guid, Guid>(), null)
                : state with { RulePreferredProxies = state.RulePreferredProxies ?? new Dictionary<Guid, Guid>() };
        }
        catch
        {
            return new UiPreferencesState(new Dictionary<Guid, Guid>(), null);
        }
    }

    public static void SavePreferences(UiPreferencesState state)
    {
        try
        {
            lock (SaveGate)
            {
                Directory.CreateDirectory(StoreDir);
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                var tmpPath = PreferencesPath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, PreferencesPath, overwrite: true);
            }
        }
        catch
        {
            // Best-effort UI preference persistence.
        }
    }
}
