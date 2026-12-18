using AppRoute.Contracts;

namespace AppRoute.Core;

public sealed record PresetTemplate(
    string Key,
    string DisplayName,
    string ScopeNote,
    IReadOnlyList<RuleDefinition> Rules);

// Ready-to-apply rule presets for common scenarios including Docker Desktop, WSL2, browsers, and CLI agents.
public static class PresetProfiles
{
    public static readonly string[] LocalLanCidrs =
    [
        "127.0.0.0/8",
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "::1/128",
        "fc00::/7",
        "fe80::/10"
    ];

    public static IReadOnlyList<PresetTemplate> BuildAll(Guid proxyId, int startPriority = 100)
    {
        return
        [
            BuildDockerDesktop(proxyId, startPriority),
            BuildWsl2(proxyId, startPriority + 20),
            BuildBrowser("brave", "Brave Browser",
                @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", proxyId, startPriority + 40),
            BuildBrowser("chrome", "Google Chrome",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe", proxyId, startPriority + 50),
            BuildCliAgent("claude-code", "Claude Code CLI",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".local\bin\claude.exe"),
                proxyId, startPriority + 60),
            BuildCliAgent("codex", "Codex CLI",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"npm\codex.exe"),
                proxyId, startPriority + 70)
        ];
    }

    public static PresetTemplate BuildDockerDesktop(Guid proxyId, int basePriority = 100)
    {
        var dockerBackend = @"C:\Program Files\Docker\Docker\resources\com.docker.backend.exe";
        var dockerCli = @"C:\Program Files\Docker\Docker\resources\bin\docker.exe";
        return new PresetTemplate(
            "docker-desktop",
            "Docker Desktop (shared backend egress, local ports Direct)",
            "Routes shared Docker Desktop backend (pull/build/container egress) through the selected proxy while keeping localhost and RFC1918 published ports Direct. Covers shared Desktop backend traffic rather than per-container isolation.",
            [
                new RuleDefinition(Guid.NewGuid(), basePriority, dockerBackend, true, RouteAction.Direct,
                    DestinationCidrs: LocalLanCidrs),
                new RuleDefinition(Guid.NewGuid(), basePriority + 1, dockerBackend, true, RouteAction.Proxy,
                    ProxyId: proxyId),
                new RuleDefinition(Guid.NewGuid(), basePriority + 2, dockerCli, true, RouteAction.Direct,
                    DestinationCidrs: LocalLanCidrs),
                new RuleDefinition(Guid.NewGuid(), basePriority + 3, dockerCli, true, RouteAction.Proxy,
                    ProxyId: proxyId)
            ]);
    }

    public static PresetTemplate BuildWsl2(Guid proxyId, int basePriority = 120)
    {
        var sys32 = Environment.SystemDirectory;
        var wslExe = Path.Combine(sys32, "wsl.exe");
        var wslHost = @"C:\Program Files\WSL\wslhost.exe";
        return new PresetTemplate(
            "wsl2",
            "WSL2 Host Processes (wsl.exe / wslhost.exe)",
            "Routes Windows-side WSL2 host processes (mirrored networking / host relay). Note: NAT-mode WSL2 Linux VM traffic originating behind Hyper-V vSwitch is subject to Hyper-V virtual switch routing and is not attributed per-Linux-PID.",
            [
                new RuleDefinition(Guid.NewGuid(), basePriority, wslExe, true, RouteAction.Direct,
                    DestinationCidrs: LocalLanCidrs),
                new RuleDefinition(Guid.NewGuid(), basePriority + 1, wslExe, true, RouteAction.Proxy,
                    ProxyId: proxyId),
                new RuleDefinition(Guid.NewGuid(), basePriority + 2, wslHost, true, RouteAction.Direct,
                    DestinationCidrs: LocalLanCidrs),
                new RuleDefinition(Guid.NewGuid(), basePriority + 3, wslHost, true, RouteAction.Proxy,
                    ProxyId: proxyId)
            ]);
    }

    public static PresetTemplate BuildBrowser(string key, string displayName, string exePath, Guid proxyId, int priority) =>
        new(
            key,
            displayName,
            $"Routes {displayName} and child renderer/network processes through the selected proxy.",
            [
                new RuleDefinition(Guid.NewGuid(), priority, exePath, true, RouteAction.Proxy, ProxyId: proxyId)
            ]);

    public static PresetTemplate BuildCliAgent(string key, string displayName, string exePath, Guid proxyId, int priority) =>
        new(
            key,
            displayName,
            $"Routes {displayName} and spawned child tools (node/git/curl) through the selected proxy.",
            [
                new RuleDefinition(Guid.NewGuid(), priority, exePath, true, RouteAction.Proxy, ProxyId: proxyId)
            ]);
}
