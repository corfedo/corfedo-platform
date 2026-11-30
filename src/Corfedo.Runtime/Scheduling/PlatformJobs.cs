using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Context;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Runtime.Scheduling;

/// <summary>
/// The platform's Corfedo Work jobs. A tenant job carries its tenant as its partition, and every attempt runs in a scope bound to that
/// tenant, or to installation scope for a job without one, before its handler is resolved. Handlers commit their output in transactions
/// guarded by the attempt (<see cref="GuardAsync"/>).
/// </summary>
public static class PlatformJobs
{
    /// <summary>
    /// Reads job arguments and results strictly: an unknown property, a missing required one or a null in a non-nullable one fails the read,
    /// so every change of their shape takes a new argument version that only processes accepting it claim.
    /// </summary>
    public static void StrictJson(JsonSerializerOptions options)
    {
        options.RespectNullableAnnotations = true;
        options.RespectRequiredConstructorParameters = true;
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    }

    /// <summary>The partition of a tenant's jobs.</summary>
    public static string Partition(Guid tenantId) => tenantId == Guid.Empty
        ? throw new ArgumentException("A tenant job needs a tenant.", nameof(tenantId))
        : tenantId.ToString("D");

    /// <summary>The subject kind of jobs that act on one tenant as a whole.</summary>
    public const string TenantSubject = "tenant";

    /// <summary>The subject kind of tenant jobs that act on one repository.</summary>
    public const string RepositorySubject = "repository";

    /// <summary>The request options of a job of <see cref="TenantSubject"/>: one outstanding job per tenant.</summary>
    public static JobRequestOptions ForTenant(Guid tenantId) =>
        new() { Partition = Partition(tenantId), Subject = Subject.Of(TenantSubject, Partition(tenantId)) };

    /// <summary>The request options of a job of <see cref="RepositorySubject"/>: one outstanding job per repository, in its tenant.</summary>
    public static JobRequestOptions ForRepository(Guid tenantId, long repositoryId) =>
        new() { Partition = Partition(tenantId), Subject = Subject.Of(RepositorySubject, repositoryId.ToString(CultureInfo.InvariantCulture)) };

    /// <summary>
    /// Requests one job of <see cref="TenantSubject"/> per tenant in the context's open transaction, so an installation job spreads work across
    /// tenants in one commit: a crash before it commits leaves no tenant job, and afterwards every one is durable.
    /// </summary>
    public static async ValueTask RequestForTenantsAsync<TArgs>(this JobOperations jobs, CorfedoDbContext db, JobDefinition<TArgs> definition,
        IEnumerable<Guid> tenants, TArgs args, Schedule? schedule, CancellationToken cancellationToken) =>
        await jobs.RequestManyAsync(db.Database.WorkTransaction(), definition,
            tenants.Distinct().Select(tenant => new JobRequestItem<TArgs>(args, ForTenant(tenant))), schedule, cancellationToken);

    /// <summary>The tenant of a tenant job's attempt.</summary>
    public static Guid Tenant(this JobRun run) =>
        run.Partition is { } partition ? Guid.ParseExact(partition, "D") : throw new InvalidOperationException($"Job {run.Definition.Key} has no tenant.");

    /// <summary>Requires this attempt's lease inside the context's open transaction, which then commits only while the attempt holds the job.</summary>
    public static ValueTask GuardAsync(this JobRun run, CorfedoDbContext db, CancellationToken cancellationToken) =>
        run.GuardAsync(db.Database.WorkTransaction(), cancellationToken);

    /// <summary>Runs jobs of <paramref name="definition"/> in this process with <typeparamref name="THandler"/>, resolved in the attempt's bound scope.</summary>
    public static PlatformWork AddJob<TArgs, THandler>(this PlatformWork work, JobDefinition<TArgs> definition, Action<JobBuilder>? configure = null)
        where THandler : class, IJobHandler<TArgs>
    {
        work.Runs(definition.Key);
        work.Services.TryAddScoped<THandler>();
        work.Services.AddJob<TArgs>(definition, static (args, run, services, cancellationToken) =>
        {
            services.GetRequiredService<InvocationContext>().BindSystem(run.Partition is null ? null : run.Tenant());
            return services.GetRequiredService<THandler>().RunAsync(args, run, cancellationToken);
        }, configure);
        return work;
    }

    /// <summary>
    /// Runs <paramref name="definition"/>'s one installation job in this process every <paramref name="interval"/> after its previous run ended;
    /// intervals missed while no process ran it run once.
    /// </summary>
    public static PlatformWork AddPeriodicJob<TArgs, THandler>(this PlatformWork work, JobDefinition<TArgs> definition, TimeSpan interval,
        Action<JobBuilder>? configure = null)
        where TArgs : new()
        where THandler : class, IJobHandler<TArgs>
    {
        work.AddJob<TArgs, THandler>(definition, configure);
        work.Services.AddRecurring(definition, new TArgs(), Schedule.Every(interval, Interval.AfterCompletion));
        return work;
    }

    /// <summary>
    /// Registers <paramref name="definition"/> for requesting its jobs without running them; it is skipped when another contribution runs them
    /// in this process.
    /// </summary>
    public static PlatformWork AddJobDefinition<TArgs>(this PlatformWork work, JobDefinition<TArgs> definition)
    {
        work.RequestsOnly(definition.Key, () => work.Services.AddJobDefinition(definition));
        return work;
    }
}
