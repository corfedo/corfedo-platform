using System.Runtime.CompilerServices;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Testing.Identity;
using Microsoft.Extensions.DependencyInjection;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Corfedo.Contracts.Access;

namespace Corfedo.Features.Tests.Authorization;

[Operation("test.admission_stream", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record AdmissionStreamRequest : IStreamOperation<AdmissionStreamItem>;
[MessagePackObject]
public sealed record AdmissionStreamItem;

// Each batch revalidates current product access, beyond the declared check before the stream starts.
public sealed class AdmissionStreamHandler(IApplicationAccess access, StreamBatchControl? control = null) : IStreamOperationHandler<AdmissionStreamRequest, AdmissionStreamItem>
{
    public async IAsyncEnumerable<AdmissionStreamItem> Handle(AdmissionStreamRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            await access.RequireTenantAsync(TenantPermissions.None, ct);
            yield return new();
            if (control is not null) await control.Next.Task.WaitAsync(ct);
            else await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }
}

public sealed class StreamBatchControl
{
    public TaskCompletionSource Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[Trait("Category", "Integration")]
public sealed class InvocationLifetimeTests
{
    [Theory]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public async Task Stream_stops_at_deadline_or_failed_channel_revalidation(bool remote, bool revoke)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var limits = new InvocationLifetimeOptions { StreamRevalidationCadence = TimeSpan.FromMilliseconds(100) };
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, overrides: TestOperations.Operations,
            configuration: new Dictionary<string, string?> { ["Invocation:StreamRevalidationCadence"] = "00:00:00.100" });
        var admitted = identity.Authority with { ValidUntil = DateTimeOffset.UtcNow.AddSeconds(2) };
        var current = true;
        var validations = 0;
        await using var reader = ChannelStream.RunAsync(admitted, limits, TimeProvider.System, ct => Frames(transport, admitted, remote, ct), _ => { Interlocked.Increment(ref validations); return Task.FromResult(Volatile.Read(ref current)); }, TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await reader.MoveNextAsync());
        if (revoke) Volatile.Write(ref current, false);
        var failure = await Record.ExceptionAsync(async () =>
        {
            while (await reader.MoveNextAsync()) Assert.True(DateTimeOffset.UtcNow < admitted.ValidUntil);
        });
        Assert.NotNull(failure);
        if (revoke) Assert.Equal(FailureCode.Unauthenticated, Assert.IsType<OperationFailure>(failure).Code);
        else Assert.True(failure is OperationCanceledException or OperationFailure { Code: FailureCode.DeadlineExceeded }, failure.ToString());
        Assert.True(validations > 0);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Product_revocation_blocks_the_next_protected_stream_batch(bool remote)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var control = new StreamBatchControl();
        await using var transport = await AccessTransport.StartAsync(identity, (services, owners) => { TestOperations.Register(services, owners); services.AddSingleton(control); },
            overrides: TestOperations.Operations);
        await using var reader = Frames(transport, identity.Authority, remote, TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await reader.MoveNextAsync());
        await using (var db = identity.TenantDb())
            await db.Memberships.Where(x => x.ActorId == identity.Actor).ExecuteUpdateAsync(setters =>
                setters.SetProperty(x => x.State, Corfedo.Data.Entities.Identity.MembershipState.Suspended), cancellationToken: TestContext.Current.CancellationToken);
        control.Next.SetResult();
        var failure = await Record.ExceptionAsync(async () => { await reader.MoveNextAsync(); });
        Assert.Equal(FailureCode.PermissionDenied, Assert.IsType<OperationFailure>(failure).Code);
    }

    private static async IAsyncEnumerable<Unit> Frames(AccessTransport transport, InvocationAuthority admitted, bool remote,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var _ in (remote ? transport.Remote : transport.Local).StreamAsync(new AdmissionStreamRequest(), admitted, ct)) yield return default;
    }

    [Theory]
    [InlineData(false, -1)] [InlineData(true, -1)]
    [InlineData(false, 32)] [InlineData(true, 32)]
    public async Task Invalid_unary_lifetime_is_rejected_on_both_transports(bool remote, int seconds)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() => (remote ? transport.Remote : transport.Local)
            .InvokeAsync(new GetTenantAccessRequest(), identity.Authority with { ValidUntil = DateTimeOffset.UtcNow.AddSeconds(seconds) }, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    [Theory]
    [InlineData(5)] [InlineData(125)]
    public void Unary_lifetime_must_exceed_the_configured_operation_budgets(int seconds)
    {
        var forge = new Corfedo.Features.Sources.Forge.ForgeExecutionOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), forge.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(125), forge.OperationBudget);
        Assert.Throws<InvalidOperationException>(() => new InvocationLifetimeOptions { MaximumUnaryLifetime = TimeSpan.FromSeconds(seconds) }
            .Validate(TimeSpan.FromSeconds(5), forge.OperationBudget));
        new InvocationLifetimeOptions { MaximumUnaryLifetime = TimeSpan.FromSeconds(130) }.Validate(TimeSpan.FromSeconds(5), forge.OperationBudget);
    }
}
