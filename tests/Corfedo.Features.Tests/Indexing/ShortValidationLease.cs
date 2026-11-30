using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Work;
using Corfedo.Work.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Tests.Indexing;

/// <summary>Real PostgreSQL completion validation leases that expire soon enough for natural-expiry tests.</summary>
internal static class ShortValidationLease
{
    public static EngineIndexingOptions Options { get; } = new() { ValidationLease = TimeSpan.FromSeconds(10) };

    /// <summary>The configuration values of <see cref="Options"/>.</summary>
    public static IReadOnlyDictionary<string, string?> Values { get; } = Corfedo.Testing.Hosting.Composition.ProfileHost.Values(Options);
}

/// <summary>Validation claims a test takes itself, as a Control process that is not the one under test.</summary>
internal static class ValidationClaims
{
    /// <summary>Claims up to <paramref name="limit"/> due validations as a new owner, with each attempt's tenant and repository.</summary>
    public static async Task<CompletionClaim[]> ClaimAsync(EngineControlFixture control, int limit = 2, CancellationToken cancellationToken = default)
    {
        var claims = await control.Services.GetRequiredService<LeaseOperations>()
            .ClaimDueAsync(control.ValidationSource, limit, cancellationToken, new OwnerId(Guid.NewGuid()));
        var result = new List<CompletionClaim>();
        await using var db = control.Identity.SystemDb();
        foreach (var claim in claims)
            result.Add(new()
            {
                TenantId = Guid.ParseExact(claim.Partition!, "D"), Lease = claim.Lease,
                RepositoryId = await db.IndexBuildAttempts.IgnoreQueryFilters().Where(x => x.BuildId == claim.Key.BuildId && x.AttemptNumber == claim.Key.AttemptNumber)
                    .Select(x => x.RepositoryId).SingleAsync(cancellationToken)
            });
        return [.. result];
    }

    /// <summary>The validation lease fields of the database's only attempt; its times are the database's, read at <see cref="LeaseRecord.ReadAt"/>.</summary>
    public static async Task<LeaseRecord> ReadAsync(EngineControlFixture control, CancellationToken cancellationToken = default) =>
        await control.Services.GetRequiredService<LeaseOperations>().ReadAsync(control.ValidationSource, await KeyAsync(control, cancellationToken), cancellationToken)
        ?? throw new InvalidOperationException("The attempt has no validation lease record.");

    /// <summary>Ages the database's only attempt to its due time, as its retry backoff ending would; it must have one.</summary>
    public static async Task DueAsync(EngineControlFixture control, CancellationToken cancellationToken = default)
    {
        var lease = await ReadAsync(control, cancellationToken);
        Assert.NotNull(lease.DueAt);
        await AgeAsync(control, lease.DueAt.Value - lease.ReadAt, cancellationToken);
    }

    /// <summary>Ages the held validation lease of the database's only attempt so that it expired a second ago.</summary>
    public static async Task ExpireAsync(EngineControlFixture control, CancellationToken cancellationToken = default)
    {
        var lease = await ReadAsync(control, cancellationToken);
        Assert.NotNull(lease.ExpiresAt);
        await AgeAsync(control, lease.ExpiresAt.Value - lease.ReadAt + TimeSpan.FromSeconds(1), cancellationToken);
    }

    private static async Task AgeAsync(EngineControlFixture control, TimeSpan by, CancellationToken cancellationToken) =>
        Assert.True(await new RecordAgeing(control.Services.GetRequiredService<IWorkStore>())
            .AgeAsync(control.ValidationSource, await KeyAsync(control, cancellationToken), by, cancellationToken));

    private static async Task<AttemptKey> KeyAsync(EngineControlFixture control, CancellationToken cancellationToken)
    {
        await using var db = control.Identity.SystemDb();
        return await db.IndexBuildAttempts.IgnoreQueryFilters().Select(x => new AttemptKey { BuildId = x.BuildId, AttemptNumber = x.AttemptNumber })
            .SingleAsync(cancellationToken);
    }
}
