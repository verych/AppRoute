using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppRoute.Contracts;

namespace AppRoute.Core;

public enum ProtectionBadgeKind
{
    Inactive = 0,
    Protected = 1,
    ProtectedWithDnsNotice = 2,
    Applying = 3,
    Degraded = 4,
    FailClosed = 5,
    RestartRequired = 6
}

public sealed record ProtectionBadgeState(
    ProtectionBadgeKind Kind,
    string Title,
    string Detail);

public static class ProtectionBadgeHelper
{
    public static ProtectionBadgeState Evaluate(ServiceStatusDto? status, bool isConnected)
    {
        if (!isConnected || status is null)
        {
            return new ProtectionBadgeState(
                ProtectionBadgeKind.Inactive,
                "Disconnected",
                "Service IPC is unavailable. Protection state is unknown until reconnected.");
        }

        return status.State switch
        {
            ServiceProtectionState.FailClosed => new ProtectionBadgeState(
                ProtectionBadgeKind.FailClosed,
                "Fail-Closed",
                status.LastError ?? "Managed applications are blocked until an administrator applies a valid policy."),
            ServiceProtectionState.RestartRequired => new ProtectionBadgeState(
                ProtectionBadgeKind.RestartRequired,
                "Restart Required",
                status.LastError ?? "One or more protected processes started before interception and must be restarted."),
            ServiceProtectionState.Applying => new ProtectionBadgeState(
                ProtectionBadgeKind.Applying,
                "Applying",
                "Policy transition is currently in progress."),
            ServiceProtectionState.Degraded => new ProtectionBadgeState(
                ProtectionBadgeKind.Degraded,
                "Degraded",
                status.LastError ?? "Service reported degraded protection."),
            ServiceProtectionState.Ready when status.TransportProtection == ProtectionLevel.Active =>
                status.DnsProtection == ProtectionLevel.Active
                    ? new ProtectionBadgeState(
                        ProtectionBadgeKind.Protected,
                        "Protected (Transport + DNS)",
                        $"Policy generation {status.PolicyGeneration} active; Global Secure DNS enabled.")
                    : new ProtectionBadgeState(
                        ProtectionBadgeKind.ProtectedWithDnsNotice,
                        "Transport Protected (System DNS)",
                        $"Policy generation {status.PolicyGeneration} active; System DNS does not block host-wide DNS leaks."),
            ServiceProtectionState.Ready => new ProtectionBadgeState(
                ProtectionBadgeKind.Inactive,
                "Inactive",
                "Service is ready with no active transport routing policy."),
            ServiceProtectionState.Starting => new ProtectionBadgeState(
                ProtectionBadgeKind.Applying,
                "Starting",
                "Service is initializing policy and driver state."),
            _ => new ProtectionBadgeState(
                ProtectionBadgeKind.Inactive,
                status.State.ToString(),
                status.LastError ?? "Protection is inactive.")
        };
    }
}

public sealed record RulePreviewResult(
    bool IsValid,
    string Summary,
    RuleDefinition? MatchedRule,
    string? ErrorMessage);

public static class RulePreviewHelper
{
    public static RulePreviewResult Explain(
        PolicyDefinition? definition,
        string executablePath,
        string? destinationIpText,
        string? destinationPortText)
    {
        if (definition is null)
            return new RulePreviewResult(false, "No policy loaded.", null, "Policy is null.");

        CompiledPolicy compiled;
        try
        {
            compiled = PolicyCompiler.Compile(definition);
        }
        catch (PolicyValidationException ex)
        {
            return new RulePreviewResult(false, $"Invalid policy ({ex.Code}): {ex.Message}", null, ex.Message);
        }

        if (string.IsNullOrWhiteSpace(executablePath))
            return new RulePreviewResult(true, $"Policy valid ({definition.Rules.Count} rules, {definition.Proxies.Count} proxies). Enter an EXE path to preview.", null, null);

        if (!Path.IsPathFullyQualified(executablePath.Trim()))
            return new RulePreviewResult(false, "Preview requires a full executable path (e.g. C:\\Program Files\\App\\app.exe).", null, "Relative path.");

        var destIp = IPAddress.Loopback;
        if (!string.IsNullOrWhiteSpace(destinationIpText))
        {
            if (!IPAddress.TryParse(destinationIpText.Trim(), out destIp!))
                return new RulePreviewResult(false, $"Invalid destination IP '{destinationIpText}'.", null, "Invalid IP.");
        }

        ushort destPort = 443;
        if (!string.IsNullOrWhiteSpace(destinationPortText))
        {
            if (!ushort.TryParse(destinationPortText.Trim(), out destPort) || destPort == 0)
                return new RulePreviewResult(false, $"Invalid destination port '{destinationPortText}'.", null, "Invalid port.");
        }

        var normalizedExe = Path.GetFullPath(executablePath.Trim());
        var identity = new ProcessIdentity(0, 0, normalizedExe, null);
        var decision = compiled.Evaluate(new ConnectionRequest(identity, [], destIp, destPort, TransportProtocol.Tcp));
        var matchedRule = decision.RuleId.HasValue
            ? definition.Rules.FirstOrDefault(r => r.Id == decision.RuleId.Value)
            : null;
        var proxy = decision.ProxyId.HasValue
            ? definition.Proxies.FirstOrDefault(p => p.Id == decision.ProxyId.Value)
            : null;

        var routeText = proxy is null
            ? $"{decision.Action} (reason={decision.Reason})"
            : $"{decision.Action} via '{proxy.Name}' ({proxy.Protocol} {proxy.Host}:{proxy.Port}, reason={decision.Reason})";
        var ruleInfo = matchedRule is not null
            ? $"Priority {matchedRule.Priority} ({matchedRule.Id})"
            : decision.RuleId == CompiledPolicy.GlobalDefaultRuleId
                ? "All Applications (Global Default)"
                : "none (SystemDefault)";
        return new RulePreviewResult(
            true,
            $"Match for {Path.GetFileName(normalizedExe)} -> {destIp}:{destPort}: {routeText}; rule={ruleInfo}.",
            matchedRule,
            null);
    }
}

public static partial class DiagnosticsPackager
{
    private static readonly Regex SecretKeyValueRegex = new(
        @"(?i)(""password""\s*:\s*""[^""]*""|""secret[^""]*""\s*:\s*""[^""]*""|password\s*=\s*\S+|pwd\s*=\s*\S+)",
        RegexOptions.Compiled);

    public static string RedactSecrets(string text, IEnumerable<string>? knownSecrets = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var sanitized = SecretKeyValueRegex.Replace(text, match =>
        {
            var idx = match.Value.IndexOf(':');
            if (idx > 0) return match.Value[..(idx + 1)] + "\"[REDACTED]\"";
            var eq = match.Value.IndexOf('=');
            return eq > 0 ? match.Value[..(eq + 1)] + "[REDACTED]" : "[REDACTED]";
        });
        if (knownSecrets is not null)
        {
            foreach (var secret in knownSecrets)
            {
                if (!string.IsNullOrEmpty(secret))
                    sanitized = sanitized.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
        }
        return sanitized;
    }

    public static async Task CreateArchiveAsync(
        string outputZipPath,
        ServiceStatusDto? status,
        DnsStatsDto? dnsStats,
        PolicyDefinition? policy,
        IReadOnlyList<ActiveConnectionDto>? connections,
        string? driverAndWfpSummary,
        IReadOnlyList<string>? recentEvents,
        IEnumerable<string>? knownSecrets = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outputZipPath) || !Path.IsPathFullyQualified(outputZipPath))
            throw new ArgumentException("An absolute ZIP file path is required.", nameof(outputZipPath));

        var fullZipPath = Path.GetFullPath(outputZipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullZipPath)!);
        var tempZip = fullZipPath + ".tmp";
        if (File.Exists(tempZip)) File.Delete(tempZip);

        var jsonOpts = new JsonSerializerOptions(IpcTransport.JsonOptions) { WriteIndented = true };
        try
        {
            await using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                await WriteEntryAsync(archive, "status.json",
                    RedactSecrets(JsonSerializer.Serialize(status, jsonOpts), knownSecrets), ct);
                await WriteEntryAsync(archive, "dns-status.json",
                    RedactSecrets(JsonSerializer.Serialize(dnsStats, jsonOpts), knownSecrets), ct);
                await WriteEntryAsync(archive, "policy-sanitized.json",
                    RedactSecrets(JsonSerializer.Serialize(policy, jsonOpts), knownSecrets), ct);
                await WriteEntryAsync(archive, "connections.json",
                    RedactSecrets(JsonSerializer.Serialize(connections ?? [], jsonOpts), knownSecrets), ct);
                await WriteEntryAsync(archive, "driver-wfp-summary.txt",
                    RedactSecrets(driverAndWfpSummary ?? "Unavailable", knownSecrets), ct);
                var eventsText = recentEvents is { Count: > 0 }
                    ? string.Join(Environment.NewLine, recentEvents.Select(e => RedactSecrets(e, knownSecrets)))
                    : "No recent Application events for AppRoute.";
                await WriteEntryAsync(archive, "events.txt", eventsText, ct);
            }

            File.Move(tempZip, fullZipPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempZip)) File.Delete(tempZip);
        }
    }

    private static async Task WriteEntryAsync(ZipArchive archive, string entryName, string content, CancellationToken ct)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var entryStream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        await entryStream.WriteAsync(bytes, ct);
    }
}
