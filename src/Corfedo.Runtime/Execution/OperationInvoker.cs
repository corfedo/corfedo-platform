using System.Runtime.CompilerServices;
using System.Transactions;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// Admits, authorizes and executes every operation through the generated catalogue: callers' actor operations, internal steps of an
/// admitted operation and system operations. Each execution runs in a fresh scope with the ambient transaction suppressed. Unary actor
/// operations owned by Gateway first take a <see cref="GatewayAdmission"/> permit unless their handler is read-admitted; steps run
/// under their parent's permit. An operation that declares <see cref="SetupSystemScopeAttribute"/> keeps its actor authority and runs in a
/// system scope bound to the actor's tenant. A run-bound invocation executes with the authority derived from its stored run, never the one asserted.
/// Callers' invocations behave alike in process and over the internal listener: the request's presence check and the mapping of unexpected
/// exceptions to <see cref="FailureCode.Internal"/> happen here, once. The message size bound is the transport's, enforced on remote calls by gRPC.
/// </summary>
public sealed class OperationInvoker(
    IServiceScopeFactory scopes, HostedOwners owners, OperationCatalogue catalogue,
    InvocationLifetimeOptions lifetime, TimeProvider time, GatewayAdmission admission, ILogger<OperationInvoker> logger,
    IInvocationObserver? observer = null)
{
    public async ValueTask<T> InvokeAsync<T>(IOperation<T> operation, TrustedInvocation invocation, CancellationToken cancellationToken = default)
    {
        if (operation is null)
            throw OperationMessages.Missing();
        if (catalogue.Find(operation.GetType()) is not OperationDescriptor<T> descriptor)
            throw NotInvocable();

        var telemetry = new OperationTelemetry(descriptor, OperationTelemetry.Channel(invocation.Authority), invocation.Caller.Remote);
        try
        {
            descriptor.CheckRequest(operation);
            Admit(descriptor, invocation);
            var authority = await AuthorityAsync(invocation, cancellationToken);
            var result = await ExecuteActorAsync(descriptor, operation, authority, permit: true, cancellationToken);
            telemetry.Complete("ok");
            return result;
        }
        catch (Exception error)
        {
            var failure = Unexpected(descriptor, error, cancellationToken);
            telemetry.Complete(OperationTelemetry.Outcome(failure ?? error));
            if (failure is null) throw;
            throw failure;
        }
    }

    internal async ValueTask<T> InvokeStepAsync<T>(IOperationStep<T> operation, InvocationAuthority authority, CancellationToken cancellationToken)
    {
        if (catalogue.Find(operation.GetType()) is not OperationDescriptor<T> { Kind: OperationKind.Step } descriptor)
            throw new InvalidOperationException($"Step {operation.GetType().Name} is not catalogued.");

        var telemetry = new OperationTelemetry(descriptor, OperationTelemetry.Channel(authority), remote: false);
        try
        {
            EnsureOwner(descriptor);
            var result = await ExecuteActorAsync(descriptor, operation, authority, permit: false, cancellationToken);
            telemetry.Complete("ok");
            return result;
        }
        catch (Exception error) { telemetry.Complete(OperationTelemetry.Outcome(error)); throw; }
    }

    /// <summary>
    /// Invokes a system operation in a fresh scope: a tenant operation bound to the tenant it carries, an installation operation unbound.
    /// </summary>
    public async ValueTask<T> InvokeSystemAsync<T>(ISystemOperation<T> operation, CancellationToken cancellationToken = default)
    {
        if (catalogue.Find(operation.GetType()) is not OperationDescriptor<T> { Kind: OperationKind.System } descriptor)
            throw new InvalidOperationException($"System operation {operation.GetType().Name} is not catalogued.");

        var telemetry = new OperationTelemetry(descriptor, "system", remote: false);
        try
        {
            EnsureOwner(descriptor);
            operation.Validate();

            T result;
            using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
            {
                await using var scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<InvocationContext>().BindSystem(SystemTenant(operation));
                using var observed = observer?.Begin(descriptor);
                cancellationToken.ThrowIfCancellationRequested();
                try { result = await descriptor.Invoke(scope.ServiceProvider, operation, cancellationToken); }
                catch (Exception error) when (DatabaseFailure(error) is { } failure) { throw failure; }
            }

            telemetry.Complete("ok");
            return result;
        }
        catch (Exception error) { telemetry.Complete(OperationTelemetry.Outcome(error)); throw; }
    }

    public async IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, TrustedInvocation invocation,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (operation is null)
            throw OperationMessages.Missing();
        if (catalogue.Find(operation.GetType()) is not StreamOperationDescriptor<T> descriptor)
            throw NotInvocable();

        var telemetry = new OperationTelemetry(descriptor, OperationTelemetry.Channel(invocation.Authority), invocation.Caller.Remote);
        // Set by the catches below; a stream that ends without a failure is ok or cancelled.
        string? outcome = null;
        var completed = false;
        AsyncServiceScope? scope = null;
        CancellationTokenSource? validity = null;
        IAsyncEnumerator<T>? enumerator = null;
        OperationAccess? access = null;
        var authority = invocation.Authority;
        try
        {
            // Admission, binding and an up-front entitlement check run before the first item; the validity source bounds the whole stream.
            try
            {
                descriptor.CheckRequest(operation);
                Admit(descriptor, invocation);
                authority = await AuthorityAsync(invocation, cancellationToken);
                var remaining = Admitted(descriptor, authority, stream: true);
                operation.Validate();
                validity = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                validity.CancelAfter(remaining);
                using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    var services = (scope = scopes.CreateAsyncScope()).Value.ServiceProvider;
                    access = Bind(services, descriptor, authority,
                        descriptor.Resource == OperationResource.Repository ? descriptor.RepositoryTarget(operation) : 0);
                    validity.Token.ThrowIfCancellationRequested();
                    await CheckBeforeAsync(services, descriptor, validity.Token);
                    enumerator = descriptor.Invoke(services, operation, validity.Token).GetAsyncEnumerator(validity.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && validity is not null)
            { outcome = FailureCode.DeadlineExceeded.PublicName(); throw StreamDeadline(); }
            catch (Exception error) when (DatabaseFailure(error) is { } failure) { outcome = failure.Code.PublicName(); throw failure; }
            catch (Exception error) when (Unexpected(descriptor, error, cancellationToken) is { } failure)
            { outcome = failure.Code.PublicName(); throw failure; }
            catch (Exception error) { outcome = OperationTelemetry.Outcome(error); throw; }

            // Each step re-checks the stream's validity and authority lifetime, and that the entitlement check ran before any item.
            while (true)
            {
                bool next;
                using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                {
                    try
                    {
                        validity.Token.ThrowIfCancellationRequested();
                        next = await enumerator.MoveNextAsync();
                        validity.Token.ThrowIfCancellationRequested();
                        if (time.GetUtcNow() >= authority.ValidUntil) throw StreamDeadline();
                        if (next && !access.Checked) throw Unchecked();
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    { outcome = FailureCode.DeadlineExceeded.PublicName(); throw StreamDeadline(); }
                    catch (Exception error) when (DatabaseFailure(error) is { } failure) { outcome = failure.Code.PublicName(); throw failure; }
                    catch (Exception error) when (Unexpected(descriptor, error, cancellationToken) is { } failure)
                    { outcome = failure.Code.PublicName(); throw failure; }
                    catch (Exception error) { outcome = OperationTelemetry.Outcome(error); throw; }
                }

                if (!next)
                    break;
                yield return enumerator.Current;
            }

            completed = true;
        }
        finally
        {
            try
            {
                using var transaction = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
                try
                {
                    if (enumerator is not null)
                        await enumerator.DisposeAsync();
                }
                finally
                {
                    if (scope is { } owned)
                        await owned.DisposeAsync();
                }
            }
            finally
            {
                validity?.Dispose();
                telemetry.Complete(outcome ?? (completed ? "ok" : "cancelled"));
            }
        }
    }

    private async ValueTask<T> ExecuteActorAsync<T>(OperationDescriptor<T> descriptor, IOperation<T> operation, InvocationAuthority authority,
        bool permit, CancellationToken cancellationToken)
    {
        var remaining = Admitted(descriptor, authority, stream: false);
        operation.Validate();

        using var validity = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        validity.CancelAfter(remaining);
        try
        {
            // Waiting for a permit counts against the invocation's validity.
            using var lease = permit && descriptor is { Owner: PlatformRole.Gateway, ReadAdmitted: false }
                ? await admission.EnterAsync(validity.Token) : null;
            using var transaction = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
            await using var scope = scopes.CreateAsyncScope();
            var access = Bind(scope.ServiceProvider, descriptor, authority,
                descriptor.Resource == OperationResource.Repository ? descriptor.RepositoryTarget(operation) : 0);
            using var observed = observer?.Begin(descriptor);

            validity.Token.ThrowIfCancellationRequested();
            try
            {
                await CheckBeforeAsync(scope.ServiceProvider, descriptor, validity.Token);
                var result = await descriptor.Invoke(scope.ServiceProvider, operation, validity.Token);
                return access.Checked ? result : throw Unchecked();
            }
            catch (Exception error) when (DatabaseFailure(error) is { } failure) { throw failure; }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new OperationFailure(FailureCode.DeadlineExceeded, "The operation exceeded its admitted lifetime or execution budget."); }
    }

    private void Admit(OperationDescriptor descriptor, TrustedInvocation invocation)
    {
        if (descriptor.Kind != OperationKind.Actor)
            throw NotInvocable();

        // Reachability is the caller's workload; the channel the authority states is provenance and is only checked for integrity.
        if (!descriptor.Exposure.Contains(invocation.Caller.Role))
            throw new OperationFailure(FailureCode.PermissionDenied, "This workload cannot invoke this operation.");
        if (invocation.Authority?.Provenance is null)
            throw new OperationFailure(FailureCode.Unauthenticated, "Invalid invocation authority.");

        var channel = ChannelSets.Of(invocation.Authority);
        // An undefined origin is not a policy question; authority validation rejects it as invalid.
        var origin = ChannelSets.Of(invocation.Authority.Provenance.Origin);
        var asserts = invocation.Caller.Assertion switch
        {
            AssertionKind.Direct => invocation.Authority.Provenance.RunId is null
                && (origin == ChannelSet.None || (invocation.Caller.Origins & origin) != ChannelSet.None),
            AssertionKind.RunBound => channel == ChannelSet.Ai && invocation.Authority.Provenance.RunId is not null,
            _ => false
        };
        if ((invocation.Caller.Channels & channel) == ChannelSet.None || !asserts)
            throw new OperationFailure(FailureCode.PermissionDenied, "This workload cannot assert this actor invocation.");

        EnsureOwner(descriptor);
    }

    // A run-bound invocation runs with its stored run's authority; the run is looked up in the asserted tenant. Every reason a run cannot
    // invoke fails alike.
    private async ValueTask<InvocationAuthority> AuthorityAsync(TrustedInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Caller.Assertion != AssertionKind.RunBound)
            return invocation.Authority;

        invocation.Authority.Validate();
        using var transaction = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<InvocationContext>().BindSystem(invocation.Authority.TenantId);
        InvocationAuthority? resolved;
        try
        {
            resolved = scope.ServiceProvider.GetService<IRunBoundAuthority>() is { } runs
                ? await runs.ResolveAsync(invocation.Authority, cancellationToken) : null;
        }
        catch (Exception error) when (DatabaseFailure(error) is { } failure) { throw failure; }
        return resolved ?? throw new OperationFailure(FailureCode.PermissionDenied, "The run cannot invoke operations.");
    }

    // Validates the authority once, including its lifetime bound, then the delegated ceiling; returns the remaining validity.
    private TimeSpan Admitted(OperationDescriptor descriptor, InvocationAuthority? authority, bool stream)
    {
        if (authority is null)
            throw new OperationFailure(FailureCode.Unauthenticated, "Invalid invocation authority.");

        authority.Validate();
        var remaining = authority.ValidUntil - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero
            || remaining > (stream ? lifetime.MaximumStreamLifetime : lifetime.MaximumUnaryLifetime) + lifetime.ClockSkew)
            throw new OperationFailure(FailureCode.Unauthenticated, "The invocation deadline is expired or exceeds its maximum lifetime.");
        if (!authority.Permissions.Includes(descriptor.RequiredPermissions))
            throw new OperationFailure(FailureCode.PermissionDenied, "The invocation lacks a required permission.");
        return remaining;
    }

    private static OperationAccess Bind(IServiceProvider services, OperationDescriptor descriptor, InvocationAuthority authority, long target)
    {
        var context = services.GetRequiredService<InvocationContext>();
        if (descriptor.SetupSystemScope)
            context.BindSetup(authority);
        else
            context.Bind(authority);

        var access = services.GetRequiredService<OperationAccess>();
        access.Bind(descriptor, target);
        return access;
    }

    private static Task CheckBeforeAsync(IServiceProvider services, OperationDescriptor descriptor, CancellationToken cancellationToken) =>
        descriptor is { Check: EntitlementCheck.Before, Resource: OperationResource.Tenant or OperationResource.Repository }
            ? services.GetRequiredService<IApplicationAccess>().RequireDeclaredAsync(cancellationToken) : Task.CompletedTask;

    // The catalogue's generator requires every system operation to be exactly one of the two kinds.
    private static Guid? SystemTenant<T>(ISystemOperation<T> operation) => operation switch
    {
        ITenantSystemOperation<T> tenant => tenant.TenantId,
        IInstallationOperation<T> => null,
        _ => throw new InvalidOperationException($"System operation {operation.GetType().Name} is neither a tenant nor an installation operation.")
    };

    private void EnsureOwner(OperationDescriptor descriptor)
    {
        if (!owners.Contains(descriptor.Owner))
            throw new OperationFailure(FailureCode.Unavailable, "The destination does not own this operation.");
    }

    // An exception other than an operation failure or the caller's own cancellation is the destination's fault: callers see the same
    // internal failure in process and over the wire. The destination logs it; an in-process caller also has it as the failure's cause.
    private OperationFailure? Unexpected(OperationDescriptor descriptor, Exception error, CancellationToken cancellationToken)
    {
        if (error is OperationFailure || (error is OperationCanceledException && cancellationToken.IsCancellationRequested))
            return null;

        logger.LogError(error, "Operation {Operation} failed.", descriptor.Id);
        return new OperationFailure(FailureCode.Internal, "The destination failed.", error);
    }

    private static OperationFailure? DatabaseFailure(Exception error) => error switch
    {
        NpgsqlException failure => Map(failure),
        DbUpdateException { InnerException: NpgsqlException failure } => Map(failure),
        // Npgsql's non-retrying EF execution strategy wraps transient query failures; preserve the same unavailable result.
        InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } failure } => Map(failure),
        _ => null
    };

    // Both kinds of connection exhaustion stay unavailable, so callers and event subscriptions retry them like any transient failure.
    private static OperationFailure Map(NpgsqlException failure) => failure switch
    {
        PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } =>
            new(FailureCode.DeadlineExceeded, "A database statement exceeded its time limit."),
        PostgresException { SqlState: PostgresErrorCodes.TooManyConnections } => NoFreeConnections(),
        _ when PoolExhausted(failure) => NoFreeConnections(),
        { IsTransient: true } => new(FailureCode.Unavailable, "The authoritative database is unavailable."),
        _ => new(FailureCode.Internal, "The destination failed.")
    };

    // Npgsql reports a timed-out wait for a pooled connection as an NpgsqlException with an inner TimeoutException, the same shape as
    // a connect, read or write timeout; only its message tells the pool wait apart.
    private static bool PoolExhausted(NpgsqlException failure) =>
        failure.GetType() == typeof(NpgsqlException) && failure.InnerException is TimeoutException
        && failure.Message.StartsWith("The connection pool has been exhausted", StringComparison.Ordinal);

    private static OperationFailure NoFreeConnections() => new(FailureCode.Unavailable, "The database has no free connections.");

    private static OperationFailure NotInvocable() => new(FailureCode.PermissionDenied, "This operation is not externally invocable.");

    private static OperationFailure Unchecked() => new(FailureCode.Internal, "The operation completed without its declared entitlement check.");

    private static OperationFailure StreamDeadline() => new(FailureCode.DeadlineExceeded, "The stream exceeded its admitted lifetime.");
}
