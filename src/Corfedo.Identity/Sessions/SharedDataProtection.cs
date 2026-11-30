using Corfedo.Identity.NetworkPolicies;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Transactions;
using Corfedo.Data.Context;
using Corfedo.Contracts.Identity;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Identity.Setup;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Snapshots;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Sessions;

/// <summary>The authentication credential's database options, separate from the runtime credential.</summary>
public sealed record AuthenticationDatabase
{
    public required DbContextOptions<CorfedoDbContext> Options { get; init; }
}

public static class SharedDataProtection
{
    /// <summary>The <see cref="AuthenticationDatabase"/> over the authentication pool (<see cref="DatabasePools.Authentication"/>).</summary>
    internal static IServiceCollection AddAuthenticationDatabase(this IServiceCollection services) =>
        services.AddSingleton(new DatabaseShare(DatabasePools.AuthenticationName, DatabasePools.AuthenticationConnections))
            .AddSingleton(provider => new AuthenticationDatabase
            {
                Options = provider.GetRequiredService<ChangeFeedSignals>().Apply(
                    ProductDatabaseOptions.Create(provider.GetRequiredService<DatabasePools>().Authentication))
            });

    /// <summary>
    /// Data protection, browser tickets and sessions over the registered <see cref="AuthenticationDatabase"/> and the ticket, session and
    /// sign-in policy snapshot stores, which follow the change feed.
    /// </summary>
    internal static IServiceCollection AddSharedBrowserStorage(this IServiceCollection services)
    {
        services.AddSharedDataProtection();
        services.AddAuthenticationSessions();
        services.TryAddSingleton(provider => new BrowserTicketSource(provider.GetRequiredService<AuthenticationDatabase>().Options));
        services.AddSingleton<ITicketStore>(provider => new PostgresBrowserTickets(provider.GetRequiredService<AuthenticationDatabase>().Options,
            provider.GetRequiredService<IDataProtectionProvider>(),
            provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<SnapshotStore<string, StoredBrowserTicket>>(),
            provider.GetRequiredService<SnapshotStore<Guid, StoredBrowserSession>>()));
        return services;
    }

    /// <summary>
    /// Authentication sessions over the registered <see cref="AuthenticationDatabase"/> and the session and tenant sign-in policy snapshot
    /// stores, which follow the change feed.
    /// </summary>
    internal static IServiceCollection AddAuthenticationSessions(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AuditLog>();
        services.TryAddSingleton(provider => new BrowserSessionSource(provider.GetRequiredService<AuthenticationDatabase>().Options));
        services.TryAddSingleton(provider => new TenantSignInPolicySource(provider.GetRequiredService<AuthenticationDatabase>().Options));
        services.TryAddSingleton(provider => new TenantNetworkPolicySource(provider.GetRequiredService<AuthenticationDatabase>().Options));
        services.TryAddSingleton<NetworkAccessDenials>();
        services.TryAddSingleton(provider => new AuthenticationSessions(provider.GetRequiredService<AuthenticationDatabase>().Options,
            provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<AuditLog>(), provider.GetRequiredService<SnapshotStore<Guid, StoredBrowserSession>>(),
            provider.GetRequiredService<SnapshotStore<Guid, TenantSignInPolicy>>(), provider.GetRequiredService<SnapshotStore<Guid, TenantNetworkAccess>>(),
            provider.GetRequiredService<NetworkAccessDenials>()));
        services.TryAddSingleton<IAuthenticationSessions>(provider => provider.GetRequiredService<AuthenticationSessions>());
        services.TryAddSingleton<ISetupSessions>(provider => new SetupSessionStore(provider.GetRequiredService<AuthenticationDatabase>().Options,
            provider.GetRequiredService<TimeProvider>()));
        return services;
    }

    internal static IServiceCollection AddSharedDataProtection(this IServiceCollection services)
    {
        services.AddDataProtection().SetApplicationName("Corfedo.Web.v1");
        services.AddSingleton(provider => new PostgresDataProtectionKeys(provider.GetRequiredService<AuthenticationDatabase>().Options));
        services.AddSingleton<EnvelopeXmlEncryption>();
        services.AddOptions<KeyManagementOptions>().Configure<PostgresDataProtectionKeys, EnvelopeXmlEncryption>((options, repository, encryption) =>
        {
            options.XmlRepository = repository;
            options.XmlEncryptor = encryption;
        });
        return services;
    }
}

/// <summary>Each framework key-store call owns a separate bounded authentication infrastructure operation.</summary>
public sealed class PostgresDataProtectionKeys(DbContextOptions<CorfedoDbContext> options) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress);
        using var db = Open();
        return db.DataProtectionKeys.AsNoTracking().Select(x => x.Xml).ToList().Select(xml => XElement.Parse(xml)).ToArray();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress);
        using var db = Open();
        db.DataProtectionKeys.Add(new() { KeyId = Guid.NewGuid(), FriendlyName = friendlyName, Xml = element.ToString(SaveOptions.DisableFormatting) });
        db.SaveChanges();
    }

    private CorfedoDbContext Open()
    {
        var db = new CorfedoDbContext(options, new() { Kind = DatabaseAccessKind.System });
        db.Database.SetCommandTimeout(10);
        return db;
    }
}

public sealed class EnvelopeXmlEncryption(SecretEncryption encryption) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        try
        {
            var id = Guid.NewGuid();
            var envelope = encryption.Encrypt(id, null, "data-protection-key", plaintext);
            return new(new XElement("corfedo-key", new XAttribute("id", id), JsonSerializer.Serialize(envelope)), typeof(EnvelopeXmlDecryption));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}

public sealed class EnvelopeXmlDecryption(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        var id = Guid.Parse(encryptedElement.Attribute("id")?.Value ?? throw new CryptographicException("Encrypted key identity is missing."));
        var envelope = JsonSerializer.Deserialize<EncryptedSecret>(encryptedElement.Value)
            ?? throw new CryptographicException("Encrypted key envelope is missing.");
        var plaintext = services.GetRequiredService<SecretEncryption>().Decrypt(id, null, "data-protection-key", envelope);
        try
        {
            return XElement.Parse(Encoding.UTF8.GetString(plaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
