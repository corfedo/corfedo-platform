using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Client.Transport;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Microsoft.Extensions.DependencyInjection;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Host.Tests.Transport;

[Trait("Category", "Integration")]
public sealed class AccessTransportTests
{
    [Fact]
    public async Task A_service_membership_cannot_satisfy_the_last_user_administrator_guard()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            var service = Guid.NewGuid();
            db.Actors.Add(new() { ActorId = service, Kind = ActorKind.ServiceAccount });
            db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = service, Role = MembershipRole.Administrator });
            // An identity under the allowed connection would let a user administrator sign in; a service account still does not count.
            db.ExternalIdentities.Add(new() { ActorId = service, Issuer = IdentityFixture.Issuer, Subject = "service" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(new ChangeMembershipRequest { ActorId = fixture.Actor, Role = AccessMemberRole.Member, State = AccessMemberState.Active, ExpectedAccessRevision = 1 }, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.Conflict, error.Code);
        Assert.Equal("After this change no active administrator could sign in to the workspace.", error.Message);
    }

    [Fact]
    public async Task Local_and_TLS_gRPC_read_the_same_current_policy_snapshot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        Assert.Equal((await transport.Local.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken)).Access, (await transport.Remote.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken)).Access);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_adapters_commit_the_same_required_audit_and_reject_stale_edits(bool remote)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = remote ? transport.Remote : transport.Local;
        var request = new ChangeMembershipRequest { ActorId = fixture.OtherActor, Role = AccessMemberRole.Administrator,
            State = AccessMemberState.Active, ExpectedAccessRevision = 1 };
        var result = await gateway.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.AccessRevision);
        Assert.Equal(AccessMemberRole.Administrator, result.Role);
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.RevisionChanged, failure.Code);
        Assert.Equal("Tenant access changed. Reload before editing membership.", failure.Message);
        await using var db = fixture.TenantDb();
        var audit = await db.AuditEvents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(fixture.Actor, audit.ActorId);
        Assert.Equal(fixture.Tenant, audit.TenantId);
        Assert.Equal("membership.changed", audit.Action);
        Assert.Equal(fixture.OtherActor.ToString("D"), audit.SubjectKey);
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("tenant")]
    [InlineData("revoked")]
    public async Task Both_adapters_reject_forged_or_revoked_authority_without_audit(string change)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var authority = change switch
        {
            "actor" => fixture.Authority with { ActorId = Guid.NewGuid() },
            "tenant" => fixture.Authority with { TenantId = Guid.NewGuid() },
            _ => fixture.Authority
        };
        if (change == "revoked")
        {
            await transport.Local.InvokeAsync(new GetTenantAccessRequest(), authority, TestContext.Current.CancellationToken);
            await using var identity = fixture.SystemDb();
            (await identity.Actors.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = ActorState.Disabled;
            await identity.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var local = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(new GetTenantAccessRequest(), authority, TestContext.Current.CancellationToken));
        var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Remote.InvokeAsync(new GetTenantAccessRequest(), authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, local.Code);
        Assert.Equal(local.Code, remote.Code);
        Assert.Equal(local.Message, remote.Message);
        await using var db = fixture.TenantDb();
        Assert.Empty(await db.AuditEvents.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("member")]
    [InlineData("role")]
    [InlineData("state")]
    [InlineData("revision")]
    public async Task Invalid_application_input_has_the_same_failure_through_both_adapters(string field)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var request = new ChangeMembershipRequest
        {
            ActorId = field == "member" ? Guid.Empty : fixture.OtherActor,
            Role = field == "role" ? (AccessMemberRole)55 : AccessMemberRole.Member,
            State = field == "state" ? (AccessMemberState)55 : AccessMemberState.Active,
            ExpectedAccessRevision = field == "revision" ? 0 : 1
        };
        var local = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken));
        var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Remote.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.InvalidArgument, local.Code);
        Assert.Equal(local.Code, remote.Code);
        Assert.Equal(local.Message, remote.Message);
    }

    [Fact]
    public async Task Database_denial_is_sanitized_equally_at_both_boundaries()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await fixture.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, connectionOverride: connection);
        await transport.Local.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken);
        await using (var admin = new NpgsqlConnection(fixture.Database.ConnectionString))
        {
            await admin.OpenAsync(TestContext.Current.CancellationToken);
            var role = new NpgsqlConnectionStringBuilder(connection).Username!;
            using var identifiers = new NpgsqlCommandBuilder();
            await using var command = admin.CreateCommand();
            command.CommandText = "REVOKE SELECT ON identity.memberships FROM " + identifiers.QuoteIdentifier(role);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var local = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken));
        var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Remote.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.Internal, local.Code);
        Assert.Equal(local.Code, remote.Code);
        Assert.Equal("The destination failed.", local.Message);
        Assert.Equal(local.Message, remote.Message);
    }

    [Fact]
    public async Task Database_statement_timeout_is_a_deadline_failure_at_both_boundaries()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await fixture.Database.CreateRuntimeConnectionAsync();
        await using var admin = new NpgsqlConnection(fixture.Database.ConnectionString);
        await admin.OpenAsync(TestContext.Current.CancellationToken);
        await using (var command = admin.CreateCommand())
        {
            using var identifiers = new NpgsqlCommandBuilder();
            command.CommandText = "ALTER ROLE " + identifiers.QuoteIdentifier(new NpgsqlConnectionStringBuilder(connection).Username!) + " SET statement_timeout = '200ms'";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, connectionOverride: connection);
        await using var hold = await admin.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var command = admin.CreateCommand())
        {
            command.CommandText = "LOCK TABLE identity.memberships IN ACCESS EXCLUSIVE MODE";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var local = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken));
        var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Remote.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.DeadlineExceeded, local.Code);
        Assert.Equal(local.Code, remote.Code);
        Assert.Equal("A database statement exceeded its time limit.", local.Message);
        Assert.Equal(local.Message, remote.Message);
    }

    [Fact]
    public async Task Actor_headers_do_not_supply_missing_delegation_on_an_authenticated_workload()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var headers = new Metadata
        {
            { "x-actor-id", fixture.Actor.ToString("D") }, { "x-tenant-id", fixture.Tenant.ToString("D") },
            { "x-session-id", fixture.Session.ToString("D") }, { "x-connection-id", fixture.Connection.ToString("D") }
        };
        var methods = transport.Services.GetRequiredService<OperationMethods>();
        headers.Add(OperationMethods.SchemaHeader, methods.SchemaHash);
        var method = Assert.IsType<OperationMethod<GetTenantAccessRequest, GetTenantAccessResponse>>(methods.Find(typeof(GetTenantAccessRequest))).Method;
        var undelegated = new InvocationAuthority { ActorId = Guid.Empty, TenantId = Guid.Empty, ContinuityId = Guid.Empty, ValidUntil = default,
            Permissions = null!, Selection = null!,
            Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        var error = await Assert.ThrowsAsync<RpcException>(async () => await transport.Channel.CreateCallInvoker().AsyncUnaryCall(method, null,
            new CallOptions(headers, cancellationToken: TestContext.Current.CancellationToken), new RemoteCall<GetTenantAccessRequest>(undelegated, new())));
        Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
    }

    // The gateway profile's internal listener binds only its hosted owners' operations, answers no other route and admits only trusted client
    // certificates; its public listener answers no operation route.
    [Fact]
    public async Task Operation_routes_answer_only_on_the_internal_listener_for_the_hosted_owners_and_trusted_callers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var methods = transport.Services.GetRequiredService<OperationMethods>();
        var catalogue = transport.Services.GetRequiredService<OperationCatalogue>();
        var bytes = Marshallers.Create<byte[]>(value => value, value => value);
        Task<byte[]> Raw(OperationMethod method) => transport.Channel.CreateCallInvoker().AsyncUnaryCall(
            new Method<byte[], byte[]>(MethodType.Unary, OperationMethod.Service, method.Id, bytes, bytes), null,
            new CallOptions(new Metadata
            {
                { OperationMethods.SchemaHeader, methods.SchemaHash },
                { OperationMethods.WorkloadHeader, WorkloadTokens.Create(transport.Files.WorkloadIdentity("web"), PlatformRole.Web, PlatformRole.Gateway, DateTimeOffset.UtcNow) }
            }, cancellationToken: ct), []).ResponseAsync;
        var aiApi = methods.Methods.Where(method => catalogue.Find(method.Request)!.Owner == PlatformRole.AiApi).ToArray();
        Assert.NotEmpty(aiApi);
        foreach (var method in aiApi) Assert.Equal(StatusCode.Unimplemented, (await Assert.ThrowsAsync<RpcException>(() => Raw(method))).StatusCode);
        var gateway = methods.Find(typeof(GetTenantAccessRequest))!;
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(() => Raw(gateway))).StatusCode);

        var directory = Directory.CreateTempSubdirectory("corfedo-routes-").FullName;
        try
        {
            transport.WriteWorkloadFiles(directory, InvocationChannel.Browser);
            using var trusted = X509Certificate2.CreateFromPemFile(Path.Combine(directory, "workload.crt"), Path.Combine(directory, "workload.key"));
            using var untrusted = SelfSigned();
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(transport.Address, "/health/live", trusted, ct));
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => StatusAsync(transport.Address, "/health/live", untrusted, ct));
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => StatusAsync(transport.Address, "/health/live", null, ct));
            var @public = transport.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                .Select(address => new Uri(address)).Single(address => address.Scheme == Uri.UriSchemeHttp);
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(@public, "/health/live", null, ct));
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(@public, $"/{OperationMethod.Service}/{gateway.Id}", null, ct));
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task<HttpStatusCode> StatusAsync(Uri listener, string path, X509Certificate2? client, CancellationToken ct)
    {
        // The probe checks the listener's policy, not the server certificate's name.
        var tls = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true };
        if (client is not null) tls.ClientCertificates = [client];
        using var http = new HttpClient(new SocketsHttpHandler { SslOptions = tls });
        var version = listener.Scheme == Uri.UriSchemeHttps ? HttpVersion.Version20 : HttpVersion.Version11;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(listener, path)) { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var response = await http.SendAsync(request, ct);
        return response.StatusCode;
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=untrusted-workload", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509Certificate2.CreateFromPem(certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    // A role that sends no invocations is no role a workload token may state, so its calls are not admitted.
    [Fact]
    public async Task Workloads_of_roles_that_send_no_invocations_are_not_admitted()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, assertionKind: Corfedo.Runtime.Security.AssertionKind.None);
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Remote.InvokeAsync(new GetTenantAccessRequest(), fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.Unauthenticated, error.Code);
        Assert.Equal("The workload token's role is not a sending role of its profile.", error.Message);
    }
}
