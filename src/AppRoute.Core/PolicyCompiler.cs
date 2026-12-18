using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using AppRoute.Contracts;

namespace AppRoute.Core;

public sealed class PolicyValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class PolicyCompiler
{
    public const int MaxRules = 4096;
    public const int MaxProxies = 256;
    public const int MaxConditionsPerRule = 64;
    public const int MaxDomainsPerRule = 2048;

    public static CompiledPolicy Compile(PolicyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Generation == 0)
            Fail("InvalidGeneration", "Policy generation must be nonzero.");
        if (definition.Rules is null || definition.Proxies is null)
            Fail("MissingCollection", "Policy rules and proxies are required.");
        if (definition.Rules.Count > MaxRules || definition.Proxies.Count > MaxProxies)
            Fail("ResourceLimit", "Policy exceeds its rule or proxy limit.");

        var proxies = new Dictionary<Guid, ProxyDefinition>();
        foreach (var proxy in definition.Proxies)
        {
            if (proxy is null || proxy.Id == Guid.Empty || !proxies.TryAdd(proxy.Id, proxy))
                Fail("DuplicateProxy", "Proxy identifiers must be unique and nonzero.");
            if (string.IsNullOrWhiteSpace(proxy.Name) || proxy.Name.Length > 128)
                Fail("InvalidProxy", "Proxy name is invalid.");
            if (!Enum.IsDefined(proxy.Protocol) || !IsSafeHost(proxy.Host) || proxy.Port == 0)
                Fail("InvalidProxy", "Proxy protocol, host, or port is invalid.");
            if (!IPAddress.TryParse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'), out _))
                Fail("MissingBootstrapAddress", "A proxy hostname needs a literal connect address to avoid implicit system DNS.");
            if (proxy.OutboundInterfaceId is not null &&
                (string.IsNullOrWhiteSpace(proxy.OutboundInterfaceId) ||
                 proxy.OutboundInterfaceId.Length > 128 ||
                 proxy.OutboundInterfaceId.Any(char.IsControl)))
                Fail("InvalidProxy", "Proxy OutboundInterfaceId is invalid.");
        }

        var ids = new HashSet<Guid>();
        var priorities = new HashSet<int>();
        var rules = new List<CompiledRule>(definition.Rules.Count);
        foreach (var rule in definition.Rules)
        {
            if (rule is null || rule.Id == Guid.Empty || !ids.Add(rule.Id))
                Fail("DuplicateRule", "Rule identifiers must be unique and nonzero.");
            if (rule.Priority < 0 || !priorities.Add(rule.Priority))
                Fail("DuplicatePriority", "Rule priorities must be unique and nonnegative.");
            if (!Enum.IsDefined(rule.Action))
                Fail("InvalidAction", "Unknown route action.");
            if (rule.Action == RouteAction.Proxy)
            {
                if (!rule.ProxyId.HasValue || !proxies.ContainsKey(rule.ProxyId.Value))
                    Fail("MissingProxy", "A proxy rule must refer to an existing proxy.");
            }
            else if (rule.ProxyId.HasValue)
                Fail("UnexpectedProxy", "Only a proxy rule may refer to a proxy.");

            var fallbackIds = rule.FallbackProxyIds ?? [];
            if (fallbackIds.Count > MaxConditionsPerRule)
                Fail("ResourceLimit", "Rule exceeds its fallback proxy limit.");
            if (fallbackIds.Count > 0 && rule.Action != RouteAction.Proxy)
                Fail("UnexpectedProxy", "Only a proxy rule may specify fallback proxies.");
            var seenFallbacks = new HashSet<Guid>();
            if (rule.ProxyId.HasValue) seenFallbacks.Add(rule.ProxyId.Value);
            foreach (var fbId in fallbackIds)
            {
                if (fbId == Guid.Empty || !proxies.ContainsKey(fbId))
                    Fail("MissingProxy", "Fallback proxy must refer to an existing proxy.");
                if (!seenFallbacks.Add(fbId))
                    Fail("DuplicateProxy", "Fallback proxy list contains a duplicate or primary proxy ID.");
            }

            var domainTexts = rule.DestinationDomains ?? [];
            if (domainTexts.Count > MaxDomainsPerRule)
                Fail("ResourceLimit", "Rule exceeds its domain condition limit.");
            var domains = new DomainPattern[domainTexts.Count];
            for (var i = 0; i < domains.Length; i++)
            {
                if (!DomainPattern.TryParse(domainTexts[i], out domains[i]))
                    Fail("InvalidDomain", "Destination domain pattern is invalid.");
            }

            var path = NormalizePath(rule.ExecutablePath);
            if (rule.UserSid is not null)
            {
                try { _ = new SecurityIdentifier(rule.UserSid); }
                catch (ArgumentException) { Fail("InvalidSid", "User SID is invalid."); }
            }

            var cidrTexts = rule.DestinationCidrs ?? [];
            var portRanges = rule.DestinationPorts ?? [];
            if (cidrTexts.Count > MaxConditionsPerRule || portRanges.Count > MaxConditionsPerRule)
                Fail("ResourceLimit", "Rule exceeds its condition limit.");
            var cidrs = new Cidr[cidrTexts.Count];
            for (var i = 0; i < cidrs.Length; i++)
            {
                if (!Cidr.TryParse(cidrTexts[i], out cidrs[i]))
                    Fail("InvalidCidr", "Destination CIDR is invalid.");
            }
            var ports = portRanges.ToArray();
            if (ports.Any(p => p is null || p.Start == 0 || p.End < p.Start))
                Fail("InvalidPortRange", "Destination port range is invalid.");
            if (!Enum.IsDefined(rule.DomainFilterMode))
                Fail("InvalidDomainMode", "Unknown domain filter mode.");
            rules.Add(new CompiledRule(rule.Id, rule.Priority, path, rule.IncludeChildren,
                rule.Action, rule.ProxyId, rule.UserSid, cidrs, ports,
                fallbackIds.ToArray(), domains, rule.AllowUdp, rule.DomainFilterMode));
        }
        rules.Sort((a, b) => a.Priority.CompareTo(b.Priority));

        CompiledGlobalRoute? compiledDefault = null;
        if (definition.DefaultRoute is { } def)
        {
            if (!Enum.IsDefined(def.Action))
                Fail("InvalidAction", "Unknown global default route action.");

            var defFallbacks = def.FallbackProxyIds ?? [];
            if (defFallbacks.Count > MaxConditionsPerRule)
                Fail("ResourceLimit", "Global default route exceeds its fallback proxy limit.");

            if (def.Action == RouteAction.Proxy)
            {
                if (!def.ProxyId.HasValue || !proxies.ContainsKey(def.ProxyId.Value))
                    Fail("MissingProxy", "Global default Proxy route must refer to an existing proxy.");
                var seenDefFb = new HashSet<Guid> { def.ProxyId.Value };
                foreach (var fbId in defFallbacks)
                {
                    if (fbId == Guid.Empty || !proxies.ContainsKey(fbId))
                        Fail("MissingProxy", "Global default fallback proxy must refer to an existing proxy.");
                    if (!seenDefFb.Add(fbId))
                        Fail("DuplicateProxy", "Global default fallback proxy list contains a duplicate or primary proxy ID.");
                }
            }
            else
            {
                if (def.ProxyId.HasValue || defFallbacks.Count > 0)
                    Fail("UnexpectedProxy", "Only a Proxy global default route may refer to proxies.");
            }

            if (def.Action is RouteAction.Proxy or RouteAction.Block)
            {
                compiledDefault = new CompiledGlobalRoute(
                    def.Action,
                    def.ProxyId,
                    defFallbacks.ToArray(),
                    def.AllowUdp);
            }
        }

        return new CompiledPolicy(definition.Generation, rules.ToArray(),
            new ReadOnlyDictionary<Guid, ProxyDefinition>(proxies), compiledDefault);
    }

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767)
            Fail("InvalidPath", "An absolute executable path is required.");
        if (IsCanonicalWindowsExePath(path))
            return path;
        if (!Path.IsPathFullyQualified(path))
            Fail("InvalidPath", "An absolute executable path is required.");
        try
        {
            var full = Path.GetFullPath(path);
            if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                Fail("InvalidPath", "Rule path must identify an executable.");
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new PolicyValidationException("InvalidPath", "Executable path is invalid.");
        }
    }

    private static bool IsCanonicalWindowsExePath(string path)
    {
        var len = path.Length;
        if (len < 7) return false;
        if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return false;
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        for (var i = 3; i < len; i++)
        {
            var c = path[i];
            if (c < ' ' || c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
            if (c == '\\' && path[i - 1] == '\\')
                return false;
            if (c == '.' && path[i - 1] == '\\')
            {
                if (i + 1 == len || path[i + 1] == '\\')
                    return false;
                if (path[i + 1] == '.' && (i + 2 == len || path[i + 2] == '\\'))
                    return false;
            }
            if ((c == ' ' || c == '.') && i + 1 < len && path[i + 1] == '\\')
                return false;
        }

        return true;
    }

    private static bool IsSafeHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && host.Length <= 253 &&
        !host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@') &&
        Uri.CheckHostName(host.Trim('[', ']')) != UriHostNameType.Unknown;

    [DoesNotReturn]
    private static void Fail(string code, string message) => throw new PolicyValidationException(code, message);
}

public sealed class CompiledPolicy
{
    public static readonly Guid GlobalDefaultRuleId = new("a1000000-0000-4000-8000-000000000000");

    private readonly CompiledRule[] rules;
    private readonly HashSet<string> ruleExecutablePaths;
    private readonly bool hasIncludeChildrenRule;
    private readonly CompiledGlobalRoute? defaultRoute;

    internal CompiledPolicy(ulong generation, CompiledRule[] rules,
        IReadOnlyDictionary<Guid, ProxyDefinition> proxies,
        CompiledGlobalRoute? defaultRoute = null)
    {
        Generation = generation;
        this.rules = rules;
        Proxies = proxies;
        this.defaultRoute = defaultRoute;
        ruleExecutablePaths = new HashSet<string>(rules.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            ruleExecutablePaths.Add(rule.ExecutablePath);
            if (rule.IncludeChildren)
                hasIncludeChildrenRule = true;
        }
    }

    public ulong Generation { get; }
    public int RuleCount => rules.Length;
    public IReadOnlyDictionary<Guid, ProxyDefinition> Proxies { get; }
    public bool HasNonDirectDefaultRoute => defaultRoute is { Action: RouteAction.Proxy or RouteAction.Block };
    public RouteAction DefaultRouteAction => defaultRoute?.Action ?? RouteAction.Direct;

    public bool ContainsProxyRule(Guid ruleId, Guid proxyId)
    {
        if (ruleId == GlobalDefaultRuleId && defaultRoute is { Action: RouteAction.Proxy })
            return defaultRoute.ProxyId == proxyId || defaultRoute.FallbackProxyIds.Contains(proxyId);

        return rules.Any(r => r.Id == ruleId && r.Action == RouteAction.Proxy &&
            (r.ProxyId == proxyId || r.FallbackProxyIds.Contains(proxyId)));
    }

    public bool HasExplicitRuleForProcess(ProcessIdentity? process, IReadOnlyList<ProcessIdentity>? verifiedAncestors)
    {
        if (rules.Length == 0 || process is null) return false;
        var path = TryNormalizePath(process.ExecutablePath);
        if (path is null) return false;
        if (ruleExecutablePaths.Contains(path)) return true;
        return hasIncludeChildrenRule && AnyAncestorMatchesRulePath(verifiedAncestors);
    }

    public bool HasAnyRuleForProcess(ProcessIdentity? process, IReadOnlyList<ProcessIdentity>? verifiedAncestors)
    {
        if (HasNonDirectDefaultRoute) return true;
        return HasExplicitRuleForProcess(process, verifiedAncestors);
    }

    public PolicyDecision EvaluateDefaultRouteOnly(TransportProtocol protocol)
    {
        if (defaultRoute is null || defaultRoute.Action is RouteAction.Direct or RouteAction.SystemDefault)
            return new PolicyDecision(RouteAction.SystemDefault, null, null, Generation, "NoMatchingRule");

        if (defaultRoute.Action == RouteAction.Block)
            return new PolicyDecision(RouteAction.Block, GlobalDefaultRuleId, null, Generation, "GlobalDefaultBlock");

        if (protocol != TransportProtocol.Tcp)
        {
            if (protocol == TransportProtocol.Udp &&
                defaultRoute.AllowUdp &&
                defaultRoute.ProxyId.HasValue &&
                Proxies.TryGetValue(defaultRoute.ProxyId.Value, out var udpProxy) &&
                udpProxy.Protocol == ProxyProtocol.Socks5 &&
                udpProxy.EnableUdpAssociate)
            {
                var udpFallbacks = defaultRoute.FallbackProxyIds
                    .Where(id => Proxies.TryGetValue(id, out var p) && p.Protocol == ProxyProtocol.Socks5 && p.EnableUdpAssociate)
                    .ToArray();
                return new PolicyDecision(
                    RouteAction.Proxy,
                    GlobalDefaultRuleId,
                    defaultRoute.ProxyId,
                    Generation,
                    "GlobalDefaultUdpProxy",
                    udpFallbacks.Length > 0 ? udpFallbacks : null);
            }
            return new PolicyDecision(RouteAction.Block, GlobalDefaultRuleId, null, Generation, "GlobalDefaultUnsupportedTransport");
        }

        return new PolicyDecision(
            RouteAction.Proxy,
            GlobalDefaultRuleId,
            defaultRoute.ProxyId,
            Generation,
            "GlobalDefaultProxy",
            defaultRoute.FallbackProxyIds.Length > 0 ? defaultRoute.FallbackProxyIds : null);
    }

    private bool AnyAncestorMatchesRulePath(IReadOnlyList<ProcessIdentity>? verifiedAncestors)
    {
        if (verifiedAncestors is null || verifiedAncestors.Count == 0) return false;
        for (var i = 0; i < verifiedAncestors.Count; i++)
        {
            var ancestor = verifiedAncestors[i];
            if (ancestor is null) continue;
            var ancestorPath = TryNormalizePath(ancestor.ExecutablePath);
            if (ancestorPath is not null && ruleExecutablePaths.Contains(ancestorPath))
                return true;
        }
        return false;
    }

    public bool HasDomainRulesForProcess(ProcessIdentity process, IReadOnlyList<ProcessIdentity>? verifiedAncestors)
    {
        if (process is null) return false;
        var path = TryNormalizePath(process.ExecutablePath);
        if (path is null) return false;

        foreach (var rule in rules)
        {
            if (rule.Domains.Length == 0) continue;
            var explicitMatch = string.Equals(path, rule.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            var inheritedMatch = rule.IncludeChildren && verifiedAncestors is not null &&
                verifiedAncestors.Any(p => p is not null &&
                    string.Equals(TryNormalizePath(p.ExecutablePath), rule.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            if (explicitMatch || inheritedMatch)
                return true;
        }
        return false;
    }

    public IReadOnlyList<ProxyDefinition> GetProxyChain(PolicyDecision decision)
    {
        if (decision.Action != RouteAction.Proxy || decision.ProxyId is null)
            return [];
        var list = new List<ProxyDefinition>();
        if (Proxies.TryGetValue(decision.ProxyId.Value, out var primary))
            list.Add(primary);
        if (decision.FallbackProxyIds is not null)
        {
            foreach (var fbId in decision.FallbackProxyIds)
            {
                if (Proxies.TryGetValue(fbId, out var fb))
                    list.Add(fb);
            }
        }
        return list;
    }

    public PolicyDecision Evaluate(ConnectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Process is null || request.DestinationAddress is null || request.DestinationPort == 0)
            return new PolicyDecision(RouteAction.Block, null, null, Generation, "InvalidRequest");

        string path;
        try { path = PolicyCompiler.NormalizePath(request.Process.ExecutablePath); }
        catch (PolicyValidationException) { return new PolicyDecision(RouteAction.Block, null, null, Generation, "InvalidProcessPath"); }

        if (rules.Length == 0)
            return EvaluateDefaultRouteOnly(request.Protocol);

        if (!ruleExecutablePaths.Contains(path) &&
            (!hasIncludeChildrenRule || !AnyAncestorMatchesRulePath(request.VerifiedAncestors)))
        {
            return EvaluateDefaultRouteOnly(request.Protocol);
        }

        foreach (var rule in rules)
        {
            var explicitMatch = string.Equals(path, rule.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            var inheritedMatch = rule.IncludeChildren && request.VerifiedAncestors is not null &&
                request.VerifiedAncestors.Any(p => p is not null &&
                    string.Equals(TryNormalizePath(p.ExecutablePath), rule.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            if (!explicitMatch && !inheritedMatch)
                continue;
            if (rule.UserSid is not null && !string.Equals(rule.UserSid, request.Process.UserSid, StringComparison.OrdinalIgnoreCase))
                continue;
            if (rule.Cidrs.Length > 0 && !rule.Cidrs.Any(c => c.Contains(request.DestinationAddress)))
                continue;
            if (rule.Ports.Length > 0 && !rule.Ports.Any(p => request.DestinationPort >= p.Start && request.DestinationPort <= p.End))
                continue;
            if (rule.Domains.Length > 0)
            {
                var domainMatched = !string.IsNullOrWhiteSpace(request.DestinationDomain) &&
                    rule.Domains.Any(d => d.Matches(request.DestinationDomain));
                if (rule.DomainFilterMode == DomainFilterMode.IncludeOnly)
                {
                    if (!domainMatched)
                        continue;
                }
                else
                {
                    if (domainMatched)
                        continue;
                }
            }
            if (rule.Action == RouteAction.Proxy && request.Protocol != TransportProtocol.Tcp)
            {
                if (request.Protocol == TransportProtocol.Udp &&
                    rule.AllowUdp &&
                    rule.ProxyId.HasValue &&
                    Proxies.TryGetValue(rule.ProxyId.Value, out var udpProxy) &&
                    udpProxy.Protocol == ProxyProtocol.Socks5 &&
                    udpProxy.EnableUdpAssociate)
                {
                    var udpFallbacks = rule.FallbackProxyIds
                        .Where(id => Proxies.TryGetValue(id, out var p) && p.Protocol == ProxyProtocol.Socks5 && p.EnableUdpAssociate)
                        .ToArray();
                    return new PolicyDecision(
                        RouteAction.Proxy,
                        rule.Id,
                        rule.ProxyId,
                        Generation,
                        explicitMatch ? "ExplicitUdpRule" : "InheritedUdpRule",
                        udpFallbacks.Length > 0 ? udpFallbacks : null);
                }
                return new PolicyDecision(RouteAction.Block, rule.Id, null, Generation, "UnsupportedTransport");
            }
            return new PolicyDecision(
                rule.Action,
                rule.Id,
                rule.ProxyId,
                Generation,
                explicitMatch ? "ExplicitRule" : "InheritedRule",
                rule.FallbackProxyIds.Length > 0 ? rule.FallbackProxyIds : null);
        }
        return EvaluateDefaultRouteOnly(request.Protocol);
    }

    private static string? TryNormalizePath(string? path)
    {
        try { return PolicyCompiler.NormalizePath(path); }
        catch (PolicyValidationException) { return null; }
    }
}

internal sealed record CompiledGlobalRoute(
    RouteAction Action,
    Guid? ProxyId,
    Guid[] FallbackProxyIds,
    bool AllowUdp);

internal sealed record CompiledRule(Guid Id, int Priority, string ExecutablePath,
    bool IncludeChildren, RouteAction Action, Guid? ProxyId, string? UserSid,
    Cidr[] Cidrs, PortRange[] Ports, Guid[] FallbackProxyIds, DomainPattern[] Domains,
    bool AllowUdp, DomainFilterMode DomainFilterMode = DomainFilterMode.IncludeOnly);

internal readonly struct DomainPattern(string normalized, bool includeSubdomains)
{
    public static bool TryParse(string? raw, out DomainPattern pattern)
    {
        pattern = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.Trim().TrimEnd('.').ToLowerInvariant();
        var wildcard = false;
        if (text.StartsWith("*.", StringComparison.Ordinal))
        {
            wildcard = true;
            text = text[2..];
        }
        else if (text.StartsWith('.'))
        {
            wildcard = true;
            text = text[1..];
        }
        if (text.Length is < 1 or > 253 ||
            text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '*' or ':') ||
            IPAddress.TryParse(text, out _))
            return false;
        pattern = new DomainPattern(text, wildcard);
        return true;
    }

    public bool Matches(string candidate)
    {
        var clean = candidate.Trim().TrimEnd('.').ToLowerInvariant();
        if (clean.Length == 0) return false;
        if (clean.Equals(normalized, StringComparison.Ordinal))
            return true;
        return includeSubdomains &&
               clean.Length > normalized.Length + 1 &&
               clean.EndsWith(normalized, StringComparison.Ordinal) &&
               clean[clean.Length - normalized.Length - 1] == '.';
    }
}

internal readonly struct Cidr(byte[] network, int prefix)
{
    public static bool TryParse(string? value, out Cidr cidr)
    {
        cidr = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Split('/', 2);
        if (!IPAddress.TryParse(parts[0], out var address)) return false;
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return false;
        var bytes = address.GetAddressBytes();
        var bits = bytes.Length * 8;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out bits) || bits < 0 || bits > bytes.Length * 8))
            return false;
        for (var i = 0; i < bytes.Length; i++)
        {
            var remaining = Math.Clamp(bits - i * 8, 0, 8);
            bytes[i] &= (byte)(remaining == 0 ? 0 : 255 << (8 - remaining));
        }
        cidr = new Cidr(bytes, bits);
        return true;
    }

    public bool Contains(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6 && network.Length == 4)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length != network.Length) return false;
        for (var i = 0; i < bytes.Length; i++)
        {
            var remaining = Math.Clamp(prefix - i * 8, 0, 8);
            var mask = (byte)(remaining == 0 ? 0 : 255 << (8 - remaining));
            if ((bytes[i] & mask) != network[i]) return false;
        }
        return true;
    }
}
