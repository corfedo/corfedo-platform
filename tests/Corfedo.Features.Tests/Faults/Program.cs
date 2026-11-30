using System.Data.Common;
using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Faults;

public sealed record CrashMembershipInput
{
    public required InvocationAuthority Authority { get; init; }
    public required ChangeMembershipRequest Change { get; init; }
}

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["probe-fleet-process"]) return await FleetProcessProbe.RunAsync();
        if (args is ["crash-build-reservation", var boundary]) return await BuildReservationCrashProbe.RunAsync(boundary);
        if (args is ["probe-worker-capacity-control"]) return await IndexerCapacityControl.RunAsync();
        if (args is ["crash-before-receipt-save"]) return await BuildCompletionCrashProbe.RunAsync(new ExitAtReceiptSave(afterSave: false));
        if (args is ["crash-before-receipt-commit"]) return await BuildCompletionCrashProbe.RunAsync(new ExitAtReceiptSave(afterSave: true));
        if (args is ["probe-completion-process"]) return await CompletionProcessProbe.RunAsync();
        if (args is ["crash-after-build-commit"]) return await BuildCompletionCrashProbe.RunAsync(
            new ExitAfterCommit(db => db?.ChangeTracker.Entries<IndexBuild>().Any(x => x.Entity.State == IndexBuildState.Accepted) == true));
        if (args is ["crash-after-receipt-commit"]) return await BuildCompletionCrashProbe.RunAsync(
            new ExitAfterCommit(db => db?.ChangeTracker.Entries<IndexBuildAttempt>().Any(x => x.Entity.State == IndexAttemptState.Completing) == true));
        if (args is not ["crash-after-membership-commit"]) return await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Missing crash-test connection.");
        var input = JsonSerializer.Deserialize<CrashMembershipInput>(await Console.In.ReadToEndAsync())
            ?? throw new InvalidOperationException("Missing crash-test invocation.");
        var authentication = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_AUTHENTICATION")
            ?? throw new InvalidOperationException("Missing crash-test authentication connection.");
        // The composed process commits its own startup changes first; the probe exits after the membership change commits.
        using var host = AccessTestHost.Build(connection, authentication, TestOperations.Gateway,
            new ExitAfterCommit(db => db?.ChangeTracker.Entries<Corfedo.Data.Entities.Identity.TenantMembership>().Any() == true));
        await host.StartAsync();
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(input.Change, new TrustedInvocation(AccessTransport.TestSender(), input.Authority));
        return 3;
    }

    private sealed class ExitAfterCommit(Func<DbContext?, bool>? when = null) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken cancellationToken = default)
        {
            if (when?.Invoke(data.Context) ?? true) Environment.Exit(73);
            return Task.CompletedTask;
        }
    }

    private sealed class ExitAtReceiptSave(bool afterSave) : SaveChangesInterceptor
    {
        private static bool IsReceipt(DbContext? db) => db?.ChangeTracker.Entries<IndexBuildAttempt>().Any(x => x.Entity.State == IndexAttemptState.Completing) == true;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!afterSave && IsReceipt(data.Context)) Environment.Exit(76);
            return ValueTask.FromResult(result);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (afterSave && IsReceipt(data.Context)) Environment.Exit(77);
            return ValueTask.FromResult(result);
        }
    }
}
