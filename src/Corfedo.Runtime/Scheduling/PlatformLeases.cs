using Corfedo.Data.Context;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Runtime.Scheduling;

/// <summary>
/// The platform's Corfedo Work lease sources whose expired leases an area settles. Corfedo Work runs the expiry handler in a scope of its own
/// and in its settlement or claim transaction; this binding binds that scope to the tenant of the lease's partition and joins the scope's
/// context to Work's transaction before it resolves the handler, as the job binding does for jobs (<see cref="PlatformJobs"/>). The handler
/// writes through that context, neither begins nor commits a transaction, and lets a lock-not-available error (55P03) propagate, which Work
/// treats as busy and settles later.
/// </summary>
public static class PlatformLeases
{
    /// <summary>
    /// Registers <paramref name="source"/> in this process, without a lease handler, with <typeparamref name="THandler"/> settling its
    /// expired leases in a scope bound to the lease's tenant. The source must name the tenant as its partition.
    /// </summary>
    public static PlatformWork AddLeaseSource<TKey, THandler>(this PlatformWork work, LeaseSource<TKey> source)
        where TKey : notnull
        where THandler : class, ILeaseExpiryHandler<TKey>
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Partition is null)
            throw new ArgumentException($"Lease source {source.Name} has no partition; its expiry handler is bound to the partition's tenant.", nameof(source));
        work.Services.TryAddScoped<THandler>();
        work.Services.AddLeaseSource(source, builder => builder.OnExpired<TenantExpiry<TKey, THandler>>());
        return work;
    }

    /// <summary>Binds Corfedo Work's scope to the expired lease's tenant and runs the area's handler in Work's transaction.</summary>
    internal sealed class TenantExpiry<TKey, THandler>(IServiceProvider services) : ILeaseExpiryHandler<TKey>
        where TKey : notnull
        where THandler : class, ILeaseExpiryHandler<TKey>
    {
        public async ValueTask ExpiredAsync(LeaseExpiry<TKey> expiry, WorkTransaction transaction, CancellationToken cancellationToken)
        {
            var partition = expiry.Partition
                ?? throw new InvalidOperationException($"An expired lease of {expiry.Source.Name} has no partition to name its tenant.");
            services.GetRequiredService<InvocationContext>().BindSystem(Guid.ParseExact(partition, "D"));
            await services.GetRequiredService<CorfedoDbContext>().Database.UseWorkTransactionAsync(transaction, cancellationToken);
            await services.GetRequiredService<THandler>().ExpiredAsync(expiry, transaction, cancellationToken);
        }
    }
}
