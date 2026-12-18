using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AppRoute.Core;

public enum PresetSelectionState
{
    None = 0,
    Partial = 1,
    Full = 2
}

public sealed record DomainPresetService(
    string Id,
    string Name,
    string? Description,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Domains);

public sealed record DomainPresetCategory(
    string Id,
    string Name,
    string? Description,
    IReadOnlyList<DomainPresetService> Services);

public sealed record DomainPresetCatalogData(
    int SchemaVersion,
    string Version,
    DateTimeOffset UpdatedUtc,
    IReadOnlyList<DomainPresetCategory> Categories)
{
    public IReadOnlyList<DomainPresetService> AllServices =>
        Categories.SelectMany(static c => c.Services).ToArray();
}

public sealed record LoadedDomainPresetCatalog(
    DomainPresetCatalogData Catalog,
    string Source,
    string? CachePath);

public sealed record DomainPresetUpdateResult(
    DomainPresetCatalogData Catalog,
    string SourceUrl,
    bool Changed,
    string PreviousVersion);

public static class DomainPresetStore
{
    public const string EmbeddedResourceName = "AppRoute.Core.domain-presets.json";
    public const int MaxRemotePayloadBytes = 1024 * 1024;

    public static readonly IReadOnlyList<string> DefaultRemoteUrls =
    [
        "https://raw.githubusercontent.com/verych/AppRoute/main/presets/domain-presets.json",
        "https://raw.githubusercontent.com/verych/AppRoute/develop/presets/domain-presets.json"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string GetDefaultCachePath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "AppRoute", "domain-presets.json");
    }

    public static DomainPresetCatalogData LoadBundled()
    {
        var asm = typeof(DomainPresetStore).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Embedded preset catalog '{EmbeddedResourceName}' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return ParseAndValidate(reader.ReadToEnd());
    }

    public static LoadedDomainPresetCatalog LoadEffective(string? cachePath = null)
    {
        var bundled = LoadBundled();
        var effectivePath = string.IsNullOrWhiteSpace(cachePath) ? GetDefaultCachePath() : cachePath;

        try
        {
            if (File.Exists(effectivePath))
            {
                var raw = File.ReadAllText(effectivePath, Encoding.UTF8);
                var cached = ParseAndValidate(raw);
                if (cached.UpdatedUtc >= bundled.UpdatedUtc)
                    return new LoadedDomainPresetCatalog(cached, "GitHub cache", effectivePath);
            }
        }
        catch
        {
            // Corrupted or unreadable local cache falls back cleanly to bundled catalog.
        }

        return new LoadedDomainPresetCatalog(bundled, "Bundled", effectivePath);
    }

    public static async Task<DomainPresetUpdateResult> UpdateFromRemoteAsync(
        HttpClient? httpClient = null,
        IReadOnlyList<string>? urls = null,
        string? cachePath = null,
        CancellationToken ct = default)
    {
        var effectivePath = string.IsNullOrWhiteSpace(cachePath) ? GetDefaultCachePath() : cachePath;
        var current = LoadEffective(effectivePath).Catalog;
        var targets = urls is { Count: > 0 } ? urls : DefaultRemoteUrls;

        var ownsClient = httpClient is null;
        var client = httpClient ?? CreateDefaultHttpClient();
        try
        {
            Exception? lastError = null;
            foreach (var url in targets)
            {
                if (string.IsNullOrWhiteSpace(url)) continue;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("User-Agent", "AppRoute-PresetUpdater/1.0");
                    req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");

                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (resp.StatusCode == HttpStatusCode.NotFound && targets.Count > 1)
                    {
                        lastError = new HttpRequestException($"HTTP 404 for {url}");
                        continue;
                    }
                    resp.EnsureSuccessStatusCode();

                    if (resp.Content.Headers.ContentLength is > MaxRemotePayloadBytes)
                        throw new InvalidDataException("Remote preset catalog exceeds maximum allowed size (1 MB).");

                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    using var ms = new MemoryStream();
                    var buf = new byte[16384];
                    int read;
                    while ((read = await stream.ReadAsync(buf, ct)) > 0)
                    {
                        if (ms.Length + read > MaxRemotePayloadBytes)
                            throw new InvalidDataException("Remote preset catalog exceeds maximum allowed size (1 MB).");
                        ms.Write(buf, 0, read);
                    }

                    var json = Encoding.UTF8.GetString(ms.ToArray());
                    var parsed = ParseAndValidate(json);

                    SaveAtomic(effectivePath, json);

                    var changed = !string.Equals(parsed.Version, current.Version, StringComparison.OrdinalIgnoreCase) ||
                                  parsed.UpdatedUtc != current.UpdatedUtc ||
                                  parsed.AllServices.Count != current.AllServices.Count;
                    return new DomainPresetUpdateResult(parsed, url, changed, current.Version);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            throw lastError ?? new InvalidOperationException("No remote preset catalog URLs configured.");
        }
        finally
        {
            if (ownsClient) client.Dispose();
        }
    }

    public static DomainPresetCatalogData ParseAndValidate(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Preset catalog JSON is empty.");

        var dto = JsonSerializer.Deserialize<RawCatalogDto>(json, JsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize preset catalog JSON.");

        if (dto.SchemaVersion != 1)
            throw new InvalidDataException($"Unsupported preset catalog schemaVersion '{dto.SchemaVersion}'.");
        if (dto.Categories is null || dto.Categories.Count == 0)
            throw new InvalidDataException("Preset catalog contains no categories.");

        var categories = new List<DomainPresetCategory>(dto.Categories.Count);
        var seenServiceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawCat in dto.Categories)
        {
            if (rawCat is null || string.IsNullOrWhiteSpace(rawCat.Id) || string.IsNullOrWhiteSpace(rawCat.Name))
                continue;
            if (rawCat.Services is null || rawCat.Services.Count == 0)
                continue;

            var services = new List<DomainPresetService>(rawCat.Services.Count);
            foreach (var rawSvc in rawCat.Services)
            {
                if (rawSvc is null || string.IsNullOrWhiteSpace(rawSvc.Id) || string.IsNullOrWhiteSpace(rawSvc.Name))
                    continue;
                if (!seenServiceIds.Add(rawSvc.Id.Trim()))
                    continue;

                var domains = new List<string>();
                var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (rawSvc.Domains is not null)
                {
                    foreach (var d in rawSvc.Domains)
                    {
                        var norm = NormalizeDomainToken(d);
                        if (string.IsNullOrWhiteSpace(norm) || !DomainPattern.TryParse(norm, out _))
                            continue;
                        if (seenDomains.Add(norm))
                            domains.Add(norm);
                    }
                }
                if (domains.Count == 0)
                    continue;

                var tags = (rawSvc.Tags ?? [])
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Select(static t => t.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                services.Add(new DomainPresetService(
                    rawSvc.Id.Trim(),
                    rawSvc.Name.Trim(),
                    string.IsNullOrWhiteSpace(rawSvc.Description) ? null : rawSvc.Description.Trim(),
                    tags,
                    domains));
            }

            if (services.Count > 0)
            {
                categories.Add(new DomainPresetCategory(
                    rawCat.Id.Trim(),
                    rawCat.Name.Trim(),
                    string.IsNullOrWhiteSpace(rawCat.Description) ? null : rawCat.Description.Trim(),
                    services));
            }
        }

        if (categories.Count == 0)
            throw new InvalidDataException("Preset catalog contains no valid services.");

        var version = string.IsNullOrWhiteSpace(dto.Version) ? "1.0" : dto.Version.Trim();
        var updatedUtc = dto.UpdatedUtc == default ? DateTimeOffset.UtcNow : dto.UpdatedUtc.ToUniversalTime();
        return new DomainPresetCatalogData(dto.SchemaVersion, version, updatedUtc, categories);
    }

    public static PresetSelectionState GetSelectionState(
        IReadOnlyCollection<string> currentDomains,
        DomainPresetService service)
    {
        if (service.Domains.Count == 0 || currentDomains.Count == 0)
            return PresetSelectionState.None;

        var set = currentDomains as HashSet<string> ?? new HashSet<string>(currentDomains, StringComparer.OrdinalIgnoreCase);
        var matched = 0;
        for (var i = 0; i < service.Domains.Count; i++)
        {
            if (set.Contains(service.Domains[i]))
                matched++;
        }

        if (matched == 0) return PresetSelectionState.None;
        return matched == service.Domains.Count ? PresetSelectionState.Full : PresetSelectionState.Partial;
    }

    public static IReadOnlyList<string> ApplyPresetToggle(
        IReadOnlyCollection<string> currentDomains,
        DomainPresetService toggled,
        bool isChecked,
        IReadOnlyList<DomainPresetService> allServices)
    {
        var result = new List<string>(currentDomains.Count + toggled.Domains.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in currentDomains)
        {
            var norm = NormalizeDomainToken(d);
            if (!string.IsNullOrWhiteSpace(norm) && seen.Add(norm))
                result.Add(norm);
        }

        if (isChecked)
        {
            foreach (var d in toggled.Domains)
            {
                if (seen.Add(d))
                    result.Add(d);
            }
            return result;
        }

        // Protect any domain still required by another currently-checked preset.
        var protectedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in allServices)
        {
            if (string.Equals(other.Id, toggled.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            if (GetSelectionState(seen, other) == PresetSelectionState.Full)
            {
                foreach (var d in other.Domains)
                    protectedDomains.Add(d);
            }
        }

        var toRemove = new HashSet<string>(toggled.Domains, StringComparer.OrdinalIgnoreCase);
        result.RemoveAll(d => toRemove.Contains(d) && !protectedDomains.Contains(d));
        return result;
    }

    public static IReadOnlyList<string> ApplyCategoryToggle(
        IReadOnlyCollection<string> currentDomains,
        DomainPresetCategory category,
        bool isChecked,
        IReadOnlyList<DomainPresetService> allServices)
    {
        var result = new List<string>(currentDomains.Count + 32);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in currentDomains)
        {
            var norm = NormalizeDomainToken(d);
            if (!string.IsNullOrWhiteSpace(norm) && seen.Add(norm))
                result.Add(norm);
        }

        if (isChecked)
        {
            foreach (var svc in category.Services)
            {
                foreach (var d in svc.Domains)
                {
                    if (seen.Add(d))
                        result.Add(d);
                }
            }
            return result;
        }

        var categoryServiceIds = new HashSet<string>(category.Services.Select(static s => s.Id), StringComparer.OrdinalIgnoreCase);
        var protectedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in allServices)
        {
            if (categoryServiceIds.Contains(other.Id))
                continue;
            if (GetSelectionState(seen, other) == PresetSelectionState.Full)
            {
                foreach (var d in other.Domains)
                    protectedDomains.Add(d);
            }
        }

        var toRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var svc in category.Services)
        {
            foreach (var d in svc.Domains)
                toRemove.Add(d);
        }

        result.RemoveAll(d => toRemove.Contains(d) && !protectedDomains.Contains(d));
        return result;
    }

    public static bool MatchesQuery(DomainPresetCategory category, DomainPresetService service, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var needle = query.Trim();
        if (service.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        if (service.Description is not null && service.Description.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        if (category.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        for (var i = 0; i < service.Tags.Count; i++)
        {
            if (service.Tags[i].Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        for (var i = 0; i < service.Domains.Count; i++)
        {
            if (service.Domains[i].Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeDomainToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim().ToLowerInvariant();
        if (s.StartsWith("https://", StringComparison.Ordinal)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.Ordinal)) s = s[7..];
        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        return s.TrimEnd('.');
    }

    private static HttpClient CreateDefaultHttpClient() => new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private static void SaveAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private sealed class RawCatalogDto
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("updatedUtc")] public DateTimeOffset UpdatedUtc { get; set; }
        [JsonPropertyName("categories")] public List<RawCategoryDto>? Categories { get; set; }
    }

    private sealed class RawCategoryDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("services")] public List<RawServiceDto>? Services { get; set; }
    }

    private sealed class RawServiceDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
        [JsonPropertyName("domains")] public List<string>? Domains { get; set; }
    }
}
