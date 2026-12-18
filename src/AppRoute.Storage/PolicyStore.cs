using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppRoute.Contracts;
using AppRoute.Core;
using Microsoft.Data.Sqlite;

namespace AppRoute.Storage;

public sealed class PolicyStore
{
    private const int MaxDocumentBytes = 1024 * 1024;
    private const int MaxCredentialBytes = 4096;
    private static readonly byte[] Entropy = "AppRoute.ProxyCredentials.v1"u8.ToArray();
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string connectionString;

    public PolicyStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("An absolute database path is required.", nameof(databasePath));
        DatabasePath = Path.GetFullPath(databasePath);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        await using var connection = await OpenAsync(ct);
        await using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL";
            await wal.ExecuteNonQueryAsync(ct);
        }
        int version;
        await using (var current = connection.CreateCommand())
        {
            current.CommandText = "PRAGMA user_version";
            version = Convert.ToInt32(await current.ExecuteScalarAsync(ct));
        }
        if (version > 3) throw new InvalidDataException("Database schema is newer than this AppRoute build.");
        await using var schema = connection.CreateCommand();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS policies (
                generation INTEGER PRIMARY KEY CHECK (generation > 0),
                state TEXT NOT NULL CHECK (state IN ('Pending','Applied','Archived')),
                document TEXT NOT NULL,
                created_utc TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS one_applied_policy
                ON policies(state) WHERE state = 'Applied';
            CREATE UNIQUE INDEX IF NOT EXISTS one_pending_policy
                ON policies(state) WHERE state = 'Pending';
            CREATE TABLE IF NOT EXISTS proxy_credentials (
                proxy_id TEXT PRIMARY KEY NOT NULL,
                protected_blob BLOB NOT NULL CHECK (length(protected_blob) > 0)
            );
            CREATE TABLE IF NOT EXISTS dns_config (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                document TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS dns_snapshots (
                interface_guid TEXT PRIMARY KEY NOT NULL,
                document TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY NOT NULL,
                value TEXT NOT NULL
            );
            """;
        await schema.ExecuteNonQueryAsync(ct);
        if (version < 3)
        {
            await using var markVersion = connection.CreateCommand();
            markVersion.CommandText = "PRAGMA user_version=3";
            await markVersion.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task SavePendingAsync(PolicyDefinition definition, CancellationToken ct = default)
    {
        _ = PolicyCompiler.Compile(definition);
        if (definition.Generation > long.MaxValue)
            throw new PolicyValidationException("InvalidGeneration", "SQLite generation exceeds signed 64-bit range.");
        var json = JsonSerializer.Serialize(definition, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxDocumentBytes)
            throw new PolicyValidationException("ResourceLimit", "Policy document exceeds 1 MiB.");

        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using (var max = connection.CreateCommand())
        {
            max.Transaction = transaction;
            max.CommandText = "SELECT COALESCE(MAX(generation), 0) FROM policies";
            var last = Convert.ToInt64(await max.ExecuteScalarAsync(ct));
            if (definition.Generation <= (ulong)last)
                throw new PolicyValidationException("StaleGeneration", "Generation must increase monotonically.");
        }
        await using (var pending = connection.CreateCommand())
        {
            pending.Transaction = transaction;
            pending.CommandText = "SELECT COUNT(*) FROM policies WHERE state='Pending'";
            if (Convert.ToInt64(await pending.ExecuteScalarAsync(ct)) != 0)
                throw new PolicyValidationException("PendingGenerationExists", "Resolve the existing pending generation first.");
        }
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO policies(generation,state,document,created_utc) VALUES($g,'Pending',$d,$t)";
            insert.Parameters.AddWithValue("$g", (long)definition.Generation);
            insert.Parameters.AddWithValue("$d", json);
            insert.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync(ct);
        }
        transaction.Commit();
    }

    public async Task MarkAppliedAsync(ulong generation, CancellationToken ct = default)
    {
        if (generation is 0 or > long.MaxValue) throw new ArgumentOutOfRangeException(nameof(generation));
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM policies WHERE generation=$g AND state='Pending'";
            exists.Parameters.AddWithValue("$g", (long)generation);
            if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct)) != 1)
                throw new InvalidOperationException("Only a pending generation can become applied.");
        }
        await using (var archive = connection.CreateCommand())
        {
            archive.Transaction = transaction;
            archive.CommandText = "UPDATE policies SET state='Archived' WHERE state='Applied'";
            await archive.ExecuteNonQueryAsync(ct);
        }
        await using (var apply = connection.CreateCommand())
        {
            apply.Transaction = transaction;
            apply.CommandText = "UPDATE policies SET state='Applied' WHERE generation=$g AND state='Pending'";
            apply.Parameters.AddWithValue("$g", (long)generation);
            if (await apply.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Pending policy changed during apply.");
        }
        await using (var prune = connection.CreateCommand())
        {
            prune.Transaction = transaction;
            prune.CommandText = """
                DELETE FROM policies
                WHERE state='Archived'
                  AND generation NOT IN (
                      SELECT generation FROM policies WHERE state='Archived' ORDER BY generation DESC LIMIT 50
                  )
                """;
            await prune.ExecuteNonQueryAsync(ct);
        }
        transaction.Commit();
    }

    public Task<PolicyDefinition?> LoadAppliedAsync(CancellationToken ct = default) => LoadByStateAsync("Applied", ct);
    public Task<PolicyDefinition?> LoadPendingAsync(CancellationToken ct = default) => LoadByStateAsync("Pending", ct);

    public async Task AbortPendingAsync(ulong generation, CancellationToken ct = default)
    {
        if (generation is 0 or > long.MaxValue) throw new ArgumentOutOfRangeException(nameof(generation));
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE policies SET state='Archived' WHERE generation=$g AND state='Pending'";
        cmd.Parameters.AddWithValue("$g", (long)generation);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<ulong> GetMaxGenerationAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(generation), 0) FROM policies";
        var raw = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        return raw > 0 ? (ulong)raw : 0UL;
    }

    public async Task<bool> DeleteCredentialsAsync(Guid proxyId, CancellationToken ct = default)
    {
        if (proxyId == Guid.Empty) throw new ArgumentException("Proxy ID is required.", nameof(proxyId));
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM proxy_credentials WHERE proxy_id=$id";
        cmd.Parameters.AddWithValue("$id", proxyId.ToString("D"));
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<Dictionary<Guid, ProxyCredentials>> LoadCredentialsMapAsync(
        IEnumerable<Guid> proxyIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proxyIds);
        var map = new Dictionary<Guid, ProxyCredentials>();
        foreach (var id in proxyIds.Distinct())
        {
            if (id == Guid.Empty) continue;
            var secret = await LoadCredentialsAsync(id, ct);
            if (secret is not null) map[id] = secret;
        }
        return map;
    }

    public async Task SaveDnsConfigAsync(DnsConfiguration config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxDocumentBytes)
            throw new InvalidDataException("DNS configuration exceeds 1 MiB.");

        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO dns_config(id,document,updated_utc) VALUES(1,$d,$t)
            ON CONFLICT(id) DO UPDATE SET document=excluded.document, updated_utc=excluded.updated_utc
            """;
        cmd.Parameters.AddWithValue("$d", json);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<DnsConfiguration?> LoadDnsConfigAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT document FROM dns_config WHERE id=1";
        if (await cmd.ExecuteScalarAsync(ct) is not string json) return null;
        return JsonSerializer.Deserialize<DnsConfiguration>(json, JsonOptions);
    }

    public async Task SaveDnsSnapshotsAsync(IReadOnlyList<AdapterDnsSnapshot> snapshots, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM dns_snapshots";
            await clear.ExecuteNonQueryAsync(ct);
        }
        foreach (var snapshot in snapshots)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO dns_snapshots(interface_guid,document) VALUES($g,$d)";
            insert.Parameters.AddWithValue("$g", snapshot.InterfaceGuid);
            insert.Parameters.AddWithValue("$d", JsonSerializer.Serialize(snapshot, JsonOptions));
            await insert.ExecuteNonQueryAsync(ct);
        }
        transaction.Commit();
    }

    public async Task<AdapterDnsSnapshot[]> LoadDnsSnapshotsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT document FROM dns_snapshots";
        var list = new List<AdapterDnsSnapshot>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var json = reader.GetString(0);
            var item = JsonSerializer.Deserialize<AdapterDnsSnapshot>(json, JsonOptions);
            if (item is not null) list.Add(item);
        }
        return list.ToArray();
    }

    public async Task ClearDnsSnapshotsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM dns_snapshots";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Setting key is required.", nameof(key));
        ArgumentNullException.ThrowIfNull(value);

        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings(key,value) VALUES($k,$v)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Setting key is required.", nameof(key));

        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public static void EnsureRestrictedDirectory(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Path.IsPathFullyQualified(dirPath))
            throw new ArgumentException("An absolute directory path is required.", nameof(dirPath));

        Directory.CreateDirectory(dirPath);
        if (!OperatingSystem.IsWindows()) return;

        var info = new DirectoryInfo(dirPath);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new FileSystemAccessRule(
            systemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            adminSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    public async Task SaveCredentialsAsync(Guid proxyId, ProxyCredentials credentials, CancellationToken ct = default)
    {
        if (proxyId == Guid.Empty) throw new ArgumentException("Proxy ID is required.", nameof(proxyId));
        ArgumentNullException.ThrowIfNull(credentials);
        var user = Encoding.UTF8.GetBytes(credentials.UserName);
        var password = Encoding.UTF8.GetBytes(credentials.Password);
        if (user.Length is < 1 or > MaxCredentialBytes || password.Length is < 1 or > MaxCredentialBytes)
        {
            CryptographicOperations.ZeroMemory(user);
            CryptographicOperations.ZeroMemory(password);
            throw new ArgumentException("Credential fields are empty or too large.", nameof(credentials));
        }
        var clear = new byte[4 + user.Length + password.Length];
        byte[] protectedBlob;
        try
        {
            BinaryPrimitives.WriteUInt16LittleEndian(clear, (ushort)user.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(clear.AsSpan(2), (ushort)password.Length);
            user.CopyTo(clear, 4);
            password.CopyTo(clear, 4 + user.Length);
            protectedBlob = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(user);
            CryptographicOperations.ZeroMemory(password);
        }
        await using var connection = await OpenAsync(ct);
        await using var upsert = connection.CreateCommand();
        upsert.CommandText = """
            INSERT INTO proxy_credentials(proxy_id,protected_blob) VALUES($id,$blob)
            ON CONFLICT(proxy_id) DO UPDATE SET protected_blob=excluded.protected_blob
            """;
        upsert.Parameters.AddWithValue("$id", proxyId.ToString("D"));
        upsert.Parameters.AddWithValue("$blob", protectedBlob);
        await upsert.ExecuteNonQueryAsync(ct);
    }

    public async Task<ProxyCredentials?> LoadCredentialsAsync(Guid proxyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT protected_blob FROM proxy_credentials WHERE proxy_id=$id";
        query.Parameters.AddWithValue("$id", proxyId.ToString("D"));
        if (await query.ExecuteScalarAsync(ct) is not byte[] blob) return null;
        var clear = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            if (clear.Length < 6) throw new InvalidDataException("Invalid credential blob.");
            var userLength = BinaryPrimitives.ReadUInt16LittleEndian(clear);
            var passwordLength = BinaryPrimitives.ReadUInt16LittleEndian(clear.AsSpan(2));
            if (userLength == 0 || passwordLength == 0 || clear.Length != 4 + userLength + passwordLength)
                throw new InvalidDataException("Invalid credential blob.");
            return new ProxyCredentials(Encoding.UTF8.GetString(clear, 4, userLength),
                Encoding.UTF8.GetString(clear, 4 + userLength, passwordLength));
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private async Task<PolicyDefinition?> LoadByStateAsync(string state, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT document FROM policies WHERE state=$state ORDER BY generation DESC LIMIT 1";
        query.Parameters.AddWithValue("$state", state);
        if (await query.ExecuteScalarAsync(ct) is not string json) return null;
        var definition = JsonSerializer.Deserialize<PolicyDefinition>(json, JsonOptions)
            ?? throw new InvalidDataException("Stored policy is empty.");
        _ = PolicyCompiler.Compile(definition);
        return definition;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(connectionString);
        try { await connection.OpenAsync(ct); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
