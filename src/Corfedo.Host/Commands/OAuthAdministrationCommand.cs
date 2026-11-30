using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.Composition;
using Corfedo.Identity.ServiceAccounts;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Microsoft.IdentityModel.Tokens;

using Corfedo.Host.Composition;

namespace Corfedo.Host.Commands;

/// <summary>
/// Operator-owned service account, API key and connection commands. Each reads a strict JSON configuration file. Mutations of
/// existing state carry the expected revision reported by `status`, and those of a workspace's rows name the workspace. Output names identities,
/// revisions and state; it never contains credentials. A generated key file is reserved before the change and written after it commits.
/// </summary>
public static class OAuthAdministrationCommand
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static async Task RunAsync(string family, string action, string configurationPath, CancellationToken cancellationToken)
    {
        var environment = PlatformConfiguration.FromEnvironment();
        var apiKeys = Settings.Bind<ApiKeyLimits>(environment);
        // API keys name their workspace origin, which derives from the hosting configuration.
        var hosting = family == "api-key" && action is "create" or "set-keys" ? Settings.Bind<HostingOptions>(environment, required: true) : null;
        var text = await File.ReadAllTextAsync(configurationPath, cancellationToken);
        var directory = Path.GetDirectoryName(Path.GetFullPath(configurationPath))!;
        var command = $"{family} {action}";
        var result = await OperatorCommand.RunAsync(command, services => OperatorIdentity.Register(services, apiKeys, hosting),
            invocation => RunAsync(invocation, family, action, text, directory, cancellationToken), cancellationToken);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } }));
    }

    private static async Task<object> RunAsync(OperatorInvocation invocation, string family, string action, string text, string directory,
        CancellationToken cancellationToken) =>
        (family, action) switch
        {
            ("service-account", "create") => await CreateServiceAccountAsync(invocation, Read<CreateServiceAccount>(text), cancellationToken),
            ("api-key", "create") => await CreateApiKeyAsync(invocation, Read<CreateApiKey>(text), directory, cancellationToken),
            ("api-key", "set-keys") => await SetApiKeyKeysAsync(invocation, Read<SetApiKeyKeys>(text), directory, cancellationToken),
            ("api-key", "revoke") => await RevokeApiKeyAsync(invocation, Read<ConnectionRevision>(text), cancellationToken),
            ("api-key", "status") => await invocation.InvokeAsync(new OperatorGetApiKey { ClientConnectionId = Read<ConnectionIdentity>(text).ClientConnectionId }, cancellationToken),
            ("oauth-connection", "revoke") => await RevokeConnectionAsync(invocation, Read<ConnectionRevision>(text), cancellationToken),
            ("oauth-connection", "status") => await invocation.InvokeAsync(new OperatorGetClientConnection
                { ClientConnectionId = Read<ConnectionIdentity>(text).ClientConnectionId }, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported command {family} {action}.")
        };

    private static T Read<T>(string text) => JsonSerializer.Deserialize<T>(text, Strict) ?? throw new InvalidOperationException("A configuration object is required.");

    private static async Task<object> CreateServiceAccountAsync(OperatorInvocation invocation, CreateServiceAccount file, CancellationToken ct) =>
        await invocation.InvokeAsync(new OperatorCreateServiceAccount
        {
            TenantId = file.TenantId,
            Name = file.Name,
            Description = file.Description,
            TenantRoles = file.TenantRoles,
            RepositoryReaderIds = file.RepositoryReaderIds
        }, ct);

    private static async Task<object> CreateApiKeyAsync(OperatorInvocation invocation, CreateApiKey file, string directory, CancellationToken ct)
    {
        RequireKeyFile(file.PublicKeyFile, file.KeyFile);
        using var generated = file.KeyFile is null ? null : GeneratedKeyFile.Reserve(Path.GetFullPath(file.KeyFile, directory));
        var key = generated?.PublicKey ?? ApiKeyKeys.ParsePublicKey(await File.ReadAllTextAsync(Path.GetFullPath(file.PublicKeyFile!, directory), ct));
        var created = await invocation.InvokeAsync(new OperatorCreateApiKey
        {
            TenantId = file.TenantId,
            ActorId = file.ActorId,
            Label = file.Label,
            Capabilities = file.Capabilities,
            RepositorySelection = file.RepositorySelection.Read(),
            ExpiresAt = file.ExpiresAt,
            PublicKey = key,
            Networks = file.Networks
        }, ct);
        if (generated is null) return created;
        await generated.WriteAsync(created.ClientId, created.ClientConnectionId, created.TenantId, created.ActorId, created.ApiBaseUri);
        return new { created.ClientConnectionId, created.ClientId, created.KeyId, created.TenantId, created.ActorId, created.ApiBaseUri,
            created.Label, created.Capabilities, created.ExpiresAt, created.Revision, created.Networks, KeyFile = generated.Path };
    }

    private static async Task<object> SetApiKeyKeysAsync(OperatorInvocation invocation, SetApiKeyKeys file, string directory, CancellationToken ct)
    {
        if (file.PublicKeySetFile is not null && file.KeyFile is not null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Supply at most one public-key input or KeyFile.");
        using var generated = file.KeyFile is null ? null : GeneratedKeyFile.Reserve(Path.GetFullPath(file.KeyFile, directory));
        IReadOnlyList<ApiKeyPublicKey> keys = generated is not null ? [generated.PublicKey]
            : file.PublicKeySetFile is { } publicFile ? ReadPublicKeySet(await File.ReadAllTextAsync(Path.GetFullPath(publicFile, directory), ct)) : [];
        var changed = await invocation.InvokeAsync(new OperatorReplaceApiKeyKeys
        {
            TenantId = file.TenantId,
            ClientConnectionId = file.ClientConnectionId,
            RetainKeyIds = file.RetainKeyIds,
            AddPublicKeys = keys,
            ExpectedRevision = file.ExpectedRevision
        }, ct);
        if (generated is null) return changed.Keys;
        await generated.WriteAsync(changed.ClientId, changed.Keys.ClientConnectionId, changed.TenantId, changed.ActorId, changed.ApiBaseUri);
        return new { changed.Keys.ClientConnectionId, changed.Keys.KeyIds, changed.Keys.Revision, KeyFile = generated.Path };
    }

    private static async Task<object> RevokeApiKeyAsync(OperatorInvocation invocation, ConnectionRevision file, CancellationToken ct) =>
        await invocation.InvokeAsync(new OperatorRevokeApiKey
            { TenantId = file.TenantId, ClientConnectionId = file.ClientConnectionId, ExpectedRevision = file.ExpectedRevision }, ct);

    private static async Task<object> RevokeConnectionAsync(OperatorInvocation invocation, ConnectionRevision file, CancellationToken ct)
    {
        var revocation = await invocation.InvokeAsync(new OperatorRevokeClientConnection
            { TenantId = file.TenantId, ClientConnectionId = file.ClientConnectionId, ExpectedRevision = file.ExpectedRevision }, ct);
        return new { revocation.ClientConnectionId, revoked = revocation.Revoked, revocation.Revision, valid = revocation.Valid };
    }

    private static IReadOnlyList<ApiKeyPublicKey> ReadPublicKeySet(string text)
    {
        using var document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().Count() != 1
            || !document.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
            throw new OperationFailure(FailureCode.InvalidArgument, "Provide a JWK Set containing only keys.");
        var result = keys.EnumerateArray().Select(x => ApiKeyKeys.ParsePublicKey(x.GetRawText())).ToArray();
        _ = ApiKeyKeys.Parse(result);
        return result;
    }

    private static void RequireKeyFile(string? publicFile, string? keyFile)
    {
        if ((publicFile is null) == (keyFile is null))
            throw new OperationFailure(FailureCode.InvalidArgument, "Supply exactly one public-key input or KeyFile.");
    }

    /// <summary>
    /// A generated key pair whose file is created, empty and readable only by its owner, before the change that registers the public key, and
    /// written once the change commits. The file is deleted unless it was written; a key whose file could not be written is revoked by the operator.
    /// </summary>
    private sealed class GeneratedKeyFile : IDisposable
    {
        private readonly ECParameters _parameters;
        private readonly FileStream _stream;
        private bool _written;
        public string Path { get; }
        public ApiKeyPublicKey PublicKey { get; }

        private GeneratedKeyFile(string path, FileStream stream)
        {
            Path = path;
            _stream = stream;
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _parameters = ec.ExportParameters(true);
            PublicKey = new() { Kty = "EC", Crv = "P-256", X = Base64UrlEncoder.Encode(_parameters.Q.X!), Y = Base64UrlEncoder.Encode(_parameters.Q.Y!) };
        }

        public static GeneratedKeyFile Reserve(string path)
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(path, options);
            try
            {
                return new(path, stream);
            }
            catch
            {
                stream.Dispose();
                File.Delete(path);
                throw;
            }
        }

        /// <summary>Writes the key after the change has committed; the write is not cancellable, so a committed key is not left without its file.</summary>
        public async Task WriteAsync(string clientId, Guid connectionId, Guid tenantId, Guid actorId, Uri apiBaseUri)
        {
            var keyId = ApiKeyKeys.Parse([PublicKey]).Keys[0].Kid;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "corfedo_api_key", apiBaseUri, clientId,
                clientConnectionId = connectionId, tenantId, actorId,
                key = new { kty = PublicKey.Kty, crv = PublicKey.Crv, kid = keyId, x = PublicKey.X, y = PublicKey.Y, d = Base64UrlEncoder.Encode(_parameters.D!) } });
            try
            {
                await _stream.WriteAsync(bytes, CancellationToken.None);
                _stream.Flush(flushToDisk: true);
                _written = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"API key {connectionId} was created, but its key file could not be written; revoke the key and create another.", error);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_parameters.D!);
            _stream.Dispose();
            if (!_written) File.Delete(Path);
        }
    }

    private sealed record CreateServiceAccount
    {
        public required Guid TenantId { get; init; }
        public required string Name { get; init; }
        public string? Description { get; init; }
        public required TenantRole[] TenantRoles { get; init; }
        public required long[] RepositoryReaderIds { get; init; }
    }

    private sealed record CreateApiKey
    {
        public required Guid TenantId { get; init; }
        public required Guid ActorId { get; init; }
        public required string Label { get; init; }
        public required string[] Capabilities { get; init; }
        public required Selection RepositorySelection { get; init; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public string? PublicKeyFile { get; init; }
        public string? KeyFile { get; init; }
        public string[]? Networks { get; init; }
    }

    private sealed record SetApiKeyKeys
    {
        public required Guid TenantId { get; init; }
        public required string[] RetainKeyIds { get; init; }
        public required Guid ClientConnectionId { get; init; }
        public required long ExpectedRevision { get; init; }
        public string? PublicKeySetFile { get; init; }
        public string? KeyFile { get; init; }
    }

    private sealed record Selection
    {
        public required string Mode { get; init; }
        public required long[] RepositoryIds { get; init; }
        public ResourceKindSelection Read()
        {
            var selection = new ResourceKindSelection
            {
                Mode = Mode switch { "All" => ResourceSelectionMode.All, "Only" => ResourceSelectionMode.Only,
                    _ => throw new OperationFailure(FailureCode.InvalidArgument, "RepositorySelection.Mode must be All or Only.") },
                Ids = RepositoryIds
            };
            selection.Validate();
            return selection;
        }
    }

    private sealed record ConnectionIdentity { public required Guid ClientConnectionId { get; init; } }
    private sealed record ConnectionRevision
    {
        public required Guid TenantId { get; init; }
        public required Guid ClientConnectionId { get; init; }
        public required long ExpectedRevision { get; init; }
    }
}
