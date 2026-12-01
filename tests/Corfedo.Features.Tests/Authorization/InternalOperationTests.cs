using Corfedo.Data.Execution;
using Corfedo.Troupe.Testing;
using System.Reflection;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Context;
using Corfedo.Testing.Execution;
using Corfedo.Features.Sources.Connections;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Time;
using Corfedo.Client.Transport;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Contracts.Access;
using Corfedo.Features.Indexing.Requests;

namespace Corfedo.Features.Tests.Authorization;

public interface IInternalStreamProbe : IOperationStep<Unit>, IStreamOperation<Unit>;

public class InternalStreamProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
}

[Trait("Category", "Integration")]
public sealed class InternalOperationTests
{
    [Fact]
    public async Task Private_steps_are_catalogued_and_rejected_at_external_local_and_grpc_boundaries()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var destination = transport.Destination;
        var catalogue = transport.Services.GetRequiredService<OperationCatalogue>();
        var methods = transport.Services.GetRequiredService<OperationMethods>();
        var caller = identity.Authority;
        async Task Reject<T>(IOperationStep<T> request, DelegatedPermissions requirement)
        {
            Assert.Equal(OperationKind.Step, catalogue.Find(request.GetType())!.Kind);
            Assert.Equal(requirement, catalogue.Find(request.GetType())!.RequiredPermissions);
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => destination.InvokeAsync(request, new TrustedInvocation(transport.Sender, caller)).AsTask())).Code);
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => transport.Remote.InvokeAsync(request, caller).AsTask())).Code);
            var bytes = Marshallers.Create<byte[]>(value => value, value => value);
            var method = new Method<byte[], byte[]>(MethodType.Unary, OperationMethod.Service, catalogue.Find(request.GetType())!.Id, bytes, bytes);
            using var call = transport.Channel.CreateCallInvoker().AsyncUnaryCall(method, null,
                new CallOptions(new Metadata { { OperationMethods.SchemaHeader, methods.SchemaHash } }), []);
            Assert.Equal(StatusCode.Unimplemented, (await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync)).StatusCode);
        }
        var indexing = new DelegatedPermissions { Repository = RepositoryPermissions.IndexingWrite };
        var sources = new DelegatedPermissions { Tenant = TenantPermissions.SourcesWrite };
        await Reject(new PrepareIndexBuild { Input = null! }, indexing);
        await Reject(new CommitIndexBuild { Input = null!, Prepared = null!, Resolved = null! }, indexing);
        await Reject(new PrepareForgeConnectionChange { Input = null! }, sources);
        await Reject(new CommitForgeConnectionChange { Input = null! }, sources);
        await Reject(new PrepareForgeConnectionUse { ForgeConnectionId = Guid.NewGuid() }, sources);
        await Reject(new RecordForgeConnectionCheck { ForgeConnectionId = Guid.NewGuid() }, sources);
        await Reject(new RecordForgeConnectionLimits { BudgetScope = "scope" }, sources);
        await Reject(new RecordIndexBuildForgeFailure { Input = null!, ConnectionId = Guid.NewGuid(), Failure = ForgeErrorCategory.Unreachable }, indexing);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
        {
            await foreach (var _ in destination.StreamAsync(DispatchProxy.Create<IInternalStreamProbe, InternalStreamProxy>(), new TrustedInvocation(transport.Sender, caller), TestContext.Current.CancellationToken)) { }
        })).Code);
        await using var scope = transport.Services.CreateAsyncScope();
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() => scope.ServiceProvider.GetRequiredService<OperationSteps>()
            .InvokeAsync(new PrepareIndexBuild { Input = null! }, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    [Fact]
    public async Task Channel_denial_precedes_handler_execution()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        // The caller may assert only Api, while the authority asserts the Browser channel.
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, channel: InvocationChannel.Api);
        Assert.Equal(InvocationChannel.Browser, identity.Authority.Provenance.Channel);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            transport.Local.InvokeAsync(new GetTenantAccessRequest(), identity.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(transport.Services.GetRequiredService<OperationCapture>().Requests);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("connection")]
    public async Task Removing_product_management_access_between_steps_prevents_commit(string operation)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true);
        var gateway = fixture.Gateway(false);
        async Task Revoke()
        {
            await using var db = fixture.Identity.TenantDb();
            if (operation == "build")
                await db.RepositoryActorGrants.Where(x => x.ActorId == fixture.Identity.Actor && x.Role == RepositoryRole.Maintainer).ExecuteDeleteAsync();
            else
                await db.ActorGrants.Where(x => x.ActorId == fixture.Identity.Actor && x.Role == TenantRole.RepositoryAdministrator).ExecuteDeleteAsync();
        }
        Func<Task> invoke;
        if (operation == "build")
        {
            var request = await fixture.CreateBuildRequestAsync();
            fixture.DuringRevisionCall = Revoke;
            invoke = () => gateway.InvokeAsync(request, fixture.Identity.Authority).AsTask();
        }
        else
        {
            fixture.DuringProviderCall = Revoke;
            invoke = () => gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority).AsTask();
        }
        await using (var db = fixture.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            if (operation == "build")
                db.RepositoryActorGrants.Add(new() { TenantId = fixture.Identity.Tenant, ActorId = fixture.Identity.Actor,
                    RepositoryId = (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositoryId, Role = RepositoryRole.Maintainer });
            else
                db.ActorGrants.Add(new() { TenantId = fixture.Identity.Tenant, ActorId = fixture.Identity.Actor, Role = TenantRole.RepositoryAdministrator });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(invoke)).Code);
        await using var check = fixture.Identity.TenantDb();
        Assert.Empty(await check.IndexBuilds.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        if (operation == "build") Assert.Equal(0, (await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
        if (operation == "connection")
        {
            Assert.Empty(await check.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(await check.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        Assert.All(fixture.Observation.ConnectionsDuringProviderCall, count => Assert.Equal(0, count));
    }

    [Theory]
    [InlineData(Corfedo.Data.Execution.DatabaseAccessKind.System)]
    [InlineData(Corfedo.Data.Execution.DatabaseAccessKind.Identity)]
    public async Task Non_actor_scopes_cannot_execute_steps(Corfedo.Data.Execution.DatabaseAccessKind kind)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var steps = new OperationSteps(transport.Destination, ActorOperation.NonActorContext(kind), new OperationAccess());
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() =>
            steps.InvokeAsync(new PrepareIndexBuild { Input = null! }, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    [Fact]
    public async Task Internal_steps_preserve_authority_and_use_distinct_contexts()
    {
        var observed = new System.Collections.Concurrent.ConcurrentQueue<(CorfedoDbContext Db, InvocationAuthority Authority)>();
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true, overrides: builder =>
            // The authority each product context is created under: the context is activated as its composed type registration activates it,
            // after recording the scope's authority.
            builder.ReplaceForTest<CorfedoDbContext>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider =>
            {
                var context = provider.GetRequiredService<InvocationContext>();
                var db = ActivatorUtilities.CreateInstance<CorfedoDbContext>(provider);
                // System operations, such as the Gateway's startup reconciliation, run without an actor.
                if (provider.GetRequiredService<DatabaseAccessScope>().Kind == DatabaseAccessKind.Tenant) observed.Enqueue((db, context.Authority));
                return db;
            })));
        var caller = fixture.Identity.Authority with
        {
            Permissions = new() { Tenant = TenantPermissions.SourcesWrite },
            Selection = new() { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [101, 7] } }
        };
        await fixture.Gateway(false).InvokeAsync(fixture.Input(), caller, TestContext.Current.CancellationToken);
        var steps = observed.ToArray();
        Assert.Equal(2, steps.Length);
        Assert.NotSame(steps[0].Db, steps[1].Db);
        Assert.All(steps, step => Assert.Equal(caller, step.Authority));
        Assert.All(fixture.Observation.ConnectionsDuringProviderCall, count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task External_forge_call_is_cancelled_at_the_outer_deadline()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.DuringProviderCall = async () => { reached.TrySetResult(); await release.Task; };
        var caller = fixture.Identity.Authority with { ValidUntil = DateTimeOffset.UtcNow.AddSeconds(2) };
        try
        {
            var operation = fixture.Gateway(false).InvokeAsync(fixture.Input(), caller, TestContext.Current.CancellationToken).AsTask();
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(FailureCode.DeadlineExceeded, (await Assert.ThrowsAsync<OperationFailure>(() => operation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))).Code);
            Assert.False(release.Task.IsCompleted);
            await using var db = fixture.Identity.TenantDb();
            Assert.Empty(await db.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(await db.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task A_commit_step_cannot_start_after_the_admitted_deadline()
    {
        var clock = new TestTimeProvider();
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, time: clock);
        fixture.DuringProviderCall = () => { clock.Advance(TimeSpan.FromSeconds(31)); return Task.CompletedTask; };
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() =>
            fixture.Gateway(false).InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        await using var db = fixture.Identity.TenantDb();
        Assert.Empty(await db.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
}
