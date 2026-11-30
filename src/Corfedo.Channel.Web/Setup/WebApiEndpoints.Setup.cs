using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    private const string SetupCookie = SetupSessionCookie.Name;
    private const string SetupLimit = "browser-setup";
    private const string SetupPage = "/setup";
    /// <summary>The shortest setup secret setup accepts; a shorter one disables setup, so its strength never rests on rate limits alone.</summary>
    internal const int MinimumSetupSecretLength = 32;

    private static readonly ChannelAdmission SetupAdmission = new() { Channel = InvocationChannel.Browser, Credential = ChannelCredential.Setup };
    // The status shows the setup session when the request carries one.
    private static readonly ChannelAdmission OptionalSetupAdmission = SetupAdmission with { Optional = true };

    // Installation setup and recovery need no browser session. The setup session travels in its own Strict host-only cookie, which channel
    // admission admits for the labelled endpoints; their setup operations are invoked as the installation's system actor, and changes carry
    // the antiforgery token the status issues.
    private static void MapSetup(RouteGroupBuilder group)
    {
        var setup = group.MapGroup("/setup");
        foreach (var status in new[] { 400, 401, 403, 404, 409, 503, 504 })
            setup.WithMetadata(new ProducesResponseTypeAttribute(typeof(BrowserFailure), status, "application/json"));
        setup.MapGet("", SetupStatus).WithMetadata(OptionalSetupAdmission).WithName("browserSetupStatus");
        setup.MapPost("/secret", StartSetup).WithName("browserStartSetup").RequireRateLimiting(SetupLimit).Produces(204).Produces(429);
        setup.MapPost("/recovery", StartRecovery).WithName("browserStartRecovery").RequireRateLimiting(SetupLimit).Produces(204).Produces(429);
        setup.MapPost("/hand-off", CreateHandOff).WithMetadata(SetupAdmission).WithName("browserCreateSetupHandOff").Produces<BrowserSetupHandOffCreated>();
        setup.MapPost("/hand-off/consume", ConsumeHandOff).WithName("browserConsumeSetupHandOff").RequireRateLimiting(SetupLimit).Produces(204).Produces(429);
        setup.MapPost("/workspace", CreateSetupWorkspace).WithMetadata(SetupAdmission).WithName("browserCreateSetupWorkspace");
        setup.MapPost("/connections", CreateSetupConnection).WithMetadata(SetupAdmission).WithName("browserCreateSetupConnection");
        setup.MapPost("/connections/{connectionId:guid}", ChangeSetupConnection).WithMetadata(SetupAdmission).WithName("browserChangeSetupConnection");
        setup.MapPost("/connections/{connectionId:guid}/secret", RotateSetupSecret).WithMetadata(SetupAdmission).WithName("browserRotateSetupSecret");
        setup.MapGet("/connections/{connectionId:guid}/test", TestSetupConnection).WithMetadata(SetupAdmission).WithName("browserTestSetupConnection").Produces(302);
        setup.MapGet("/connections/{connectionId:guid}/verify", VerifySetupConnection).WithMetadata(SetupAdmission).WithName("browserVerifySetupConnection").Produces(302);
        setup.MapPost("/connections/{connectionId:guid}/activate", ActivateSetupConnection).WithMetadata(SetupAdmission).WithName("browserActivateSetupConnection");
        setup.MapPost("/connections/{connectionId:guid}/disable", DisableSetupConnection).WithMetadata(SetupAdmission).WithName("browserDisableSetupConnection");
        setup.MapPost("/allowed", SetSetupAllowedConnections).WithMetadata(SetupAdmission).WithName("browserSetSetupAllowedConnections");
        setup.MapPost("/complete", CompleteSetup).WithMetadata(SetupAdmission).WithName("browserCompleteSetup");
        setup.MapPost("/directories/{directoryId:guid}/sync", SyncSetupDirectory).WithMetadata(SetupAdmission).WithName("browserSyncSetupDirectory");
        setup.MapPost("/directories/{directoryId:guid}/detach", DetachSetupDirectory).WithMetadata(SetupAdmission).WithName("browserDetachSetupDirectory");
        setup.MapPost("/appoint", AppointAdministrator).WithMetadata(SetupAdmission).WithName("browserAppointAdministrator");
        setup.MapPost("/end", EndRecovery).WithMetadata(SetupAdmission).WithName("browserEndRecovery");
    }

    private static async Task<Ok<BrowserSetupStatus>> SetupStatus(HttpContext context, [FromServices] ISetupSessions sessions, [FromServices] IAntiforgery antiforgery,
        [FromServices] IWorkspaceOrigins origins, [FromServices] AccessSetupOptions setupOptions, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var installation = await sessions.GetInstallationAsync(cancellationToken);
        var credential = context.Features.Get<SetupCredential>();
        BrowserSetupSession? session = null;
        if (credential is not null)
        {
            var status = await gateway.InvokeAsync(new GetSetupStatusRequest(), WebApiSecurity.Authority(context), cancellationToken);
            var origin = status.Workspace is { } workspace ? origins.Origin(workspace.Slug) : null;
            session = new()
            {
                Purpose = (BrowserSetupPurpose)status.Purpose, ExpiresAt = status.ExpiresAt,
                Workspace = status.Workspace is { } created ? new() { TenantId = created.TenantId, Name = created.Name, Slug = created.Slug, Origin = origin!.AbsoluteUri } : null,
                OnWorkspaceHost = OnWorkspaceHost(context, credential), AccessRevision = BrowserMapping.Revision(status.AccessRevision),
                Connections = status.Connections.Select(x => new BrowserSetupConnection
                {
                    Connection = SignInSummary(x.Connection), Working = SignInRevision(x.Working), Candidate = SignInRevision(x.Candidate),
                    CallbackUrl = new Uri(origin!, SignInSchemes.CallbackPath(x.Connection.ConnectionId)).AbsoluteUri
                }).ToArray(),
                Test = status.Test is { } test ? new()
                {
                    Verification = test.Verification, ConnectionId = test.ConnectionId, Revision = BrowserMapping.Revision(test.Revision), Subject = test.Subject,
                    Email = test.Email, DisplayName = test.DisplayName, Admitted = test.Admitted, TestedAt = test.TestedAt, ActorDisabled = test.ActorDisabled
                } : null,
                Directories = status.Directories.Select(x => new BrowserSetupDirectory
                    { DirectoryId = x.DirectoryId, ConnectionId = x.ConnectionId, State = (BrowserScimState)x.State, Revision = BrowserMapping.Revision(x.Revision) }).ToArray(),
                BundledProvider = setupOptions.BundledProvider is { } bundled ? new() { Issuer = bundled.Issuer.AbsoluteUri.TrimEnd('/'), ClientId = bundled.ClientId } : null
            };
        }
        return TypedResults.Ok(new BrowserSetupStatus
        {
            Completed = installation.Completed, Base = IsSetupBase(context, origins), Session = session,
            // Workspace hosts differ only in their first label.
            AddressSuffix = origins.FinderOrigin is null ? null : origins.Origin("a").Authority[1..],
            AntiforgeryToken = antiforgery.GetAndStoreTokens(context).RequestToken!
        });
    }

    // The secret is compared by hash in constant time; the exchange is rate-limited per client address and never reveals more than its failure.
    private static async Task<IResult> StartSetup(BrowserSetupSecret request, HttpContext context, [FromServices] ISetupSessions sessions,
        [FromServices] IWorkspaceOrigins origins, [FromServices] AccessSetupOptions setupOptions, CancellationToken cancellationToken)
    {
        if (!IsSetupBase(context, origins)) return WebApiSecurity.Failure(FailureCode.NotFound, "Setup starts on the installation's base address.");
        var configured = setupOptions.SecretFile is { } file && File.Exists(file) ? (await File.ReadAllTextAsync(file, cancellationToken)).TrimEnd('\r', '\n') : "";
        if (configured.Length < MinimumSetupSecretLength)
            return WebApiSecurity.Failure(FailureCode.Unavailable,
                $"Setup is not available: the operator must configure a setup secret of at least {MinimumSetupSecretLength} characters.");
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        var offered = SHA256.HashData(Encoding.UTF8.GetBytes(request?.Secret ?? ""));
        if (!CryptographicOperations.FixedTimeEquals(expected, offered))
            return WebApiSecurity.Failure(FailureCode.PermissionDenied, "The setup secret is not valid.");
        var grant = await sessions.StartSetupAsync(cancellationToken);
        if (grant is null) return WebApiSecurity.Failure(FailureCode.Conflict, "This installation is already set up.");
        SetSetupCookie(context, grant);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> StartRecovery(BrowserSetupRecovery request, HttpContext context, [FromServices] ISetupSessions sessions,
        CancellationToken cancellationToken)
    {
        var grant = context.Features.Get<RequestHost>() is { Kind: RequestHostKind.Workspace, TenantId: { } tenant } && request?.Capability is { } capability
            ? await sessions.StartRecoveryAsync(capability, tenant, cancellationToken) : null;
        if (grant is null)
            return WebApiSecurity.Failure(FailureCode.PermissionDenied, "This recovery link was used or has expired. Issue a new one with the deployment command.");
        SetSetupCookie(context, grant);
        return TypedResults.NoContent();
    }

    // A multi-tenant installation's test sign-in runs on the workspace's host, where its callback and correlation cookie live.
    private static async Task<IResult> CreateHandOff(HttpContext context, [FromServices] ISetupSessions sessions, [FromServices] IWorkspaceOrigins origins,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var credential = WebApiSecurity.SetupCredential(context);
        if (context.Features.Get<RequestHost>()?.Kind != RequestHostKind.Finder || credential.Purpose != AccessSetupPurpose.Setup)
            return WebApiSecurity.Failure(FailureCode.NotFound, "Setup continues on this address.");
        var status = await gateway.InvokeAsync(new GetSetupStatusRequest(), WebApiSecurity.Authority(context), cancellationToken);
        if (status.Workspace is not { } workspace || await sessions.CreateHandOffAsync(credential.SessionId, cancellationToken) is not { } code)
            return WebApiSecurity.Failure(FailureCode.Conflict, "Create the workspace before continuing on its address.");
        return TypedResults.Ok(new BrowserSetupHandOffCreated { Url = new Uri(origins.Origin(workspace.Slug), SetupPage + "#handoff=" + code).AbsoluteUri });
    }

    private static async Task<IResult> ConsumeHandOff(BrowserSetupHandOff request, HttpContext context, [FromServices] ISetupSessions sessions,
        CancellationToken cancellationToken)
    {
        var grant = context.Features.Get<RequestHost>() is { Kind: RequestHostKind.Workspace, TenantId: { } tenant } && request?.Code is { } code
            ? await sessions.ConsumeHandOffAsync(code, tenant, cancellationToken) : null;
        if (grant is null) return WebApiSecurity.Failure(FailureCode.PermissionDenied, "The link to continue setup was used or has expired. Enter the setup secret again.");
        SetSetupCookie(context, grant);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserSetupWorkspace>> CreateSetupWorkspace(BrowserSetupWorkspaceCreate request, HttpContext context,
        [FromServices] IWorkspaceOrigins origins, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var workspace = (await InvokeSetupAsync(context, gateway, new CreateSetupWorkspaceRequest { Name = request.Name, Slug = request.Slug },
            cancellationToken)).Workspace;
        return TypedResults.Ok(new BrowserSetupWorkspace { TenantId = workspace.TenantId, Name = workspace.Name, Slug = workspace.Slug,
            Origin = origins.Origin(workspace.Slug).AbsoluteUri });
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> CreateSetupConnection(BrowserSignInConnectionCreate request, HttpContext context,
        [FromServices] AccessSetupOptions setupOptions, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var (configuration, secret) = await BundledAsync(setupOptions, request.Configuration, request.ClientSecret, cancellationToken);
        var result = await InvokeSetupAsync(context, gateway, new CreateSetupConnectionRequest
            { Name = request.Name, Configuration = SignInConfiguration(configuration), ClientSecret = secret ?? "" }, cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> ChangeSetupConnection(Guid connectionId, BrowserSignInConnectionChange request,
        HttpContext context, [FromServices] AccessSetupOptions setupOptions, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var (configuration, secret) = await BundledAsync(setupOptions, request.Configuration, request.ClientSecret, cancellationToken);
        var result = await InvokeSetupAsync(context, gateway, new ChangeSetupConnectionRequest
        {
            ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), Name = request.Name,
            Configuration = SignInConfiguration(configuration), ClientSecret = secret
        }, cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    // The bundled template takes its issuer, client ID and secret from the operator configuration, whatever the browser sent.
    private static async Task<(BrowserSignInConfiguration Configuration, string? ClientSecret)> BundledAsync(AccessSetupOptions setupOptions,
        BrowserSignInConfiguration configuration, string? clientSecret, CancellationToken cancellationToken)
    {
        if (configuration?.Template != BrowserSignInTemplate.Bundled) return (configuration!, clientSecret);
        if (setupOptions.BundledProvider is not { } bundled)
            throw new OperationFailure(FailureCode.InvalidArgument, "This installation has no bundled account service.");
        var secret = (await File.ReadAllTextAsync(bundled.ClientSecretFile, cancellationToken)).Trim();
        return (configuration with { Issuer = bundled.Issuer.AbsoluteUri.TrimEnd('/'), ClientId = bundled.ClientId }, secret);
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> RotateSetupSecret(Guid connectionId, BrowserSignInSecretRotation request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new RotateSetupSecretRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), ClientSecret = request.ClientSecret }, cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    // A test sign-in through the candidate, recorded on the setup session that starts it; the protected state carries the session, because the
    // provider's cross-site form post does not carry the Strict setup cookie.
    private static async Task<IResult> TestSetupConnection(Guid connectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var credential = WebApiSecurity.SetupCredential(context);
        if (!OnWorkspaceHost(context, credential)) return WebApiSecurity.Failure(FailureCode.NotFound, "Test sign-ins run on the workspace's address.");
        var result = await gateway.InvokeAsync(new StartSetupTestRequest { ConnectionId = connectionId }, WebApiSecurity.Authority(context), cancellationToken);
        return SetupChallenge(credential, SignInSchemes.Test(connectionId), result.CandidateRevision);
    }

    // A recovery verification through the working revision, recorded on the recovery session that starts it.
    private static async Task<IResult> VerifySetupConnection(Guid connectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var credential = WebApiSecurity.SetupCredential(context);
        if (!OnWorkspaceHost(context, credential)) return WebApiSecurity.Failure(FailureCode.NotFound, "Verification sign-ins run on the workspace's address.");
        var result = await gateway.InvokeAsync(new StartSetupVerificationRequest { ConnectionId = connectionId }, WebApiSecurity.Authority(context), cancellationToken);
        return SetupChallenge(credential, SignInSchemes.Verify(connectionId), result.WorkingRevision);
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> ActivateSetupConnection(Guid connectionId, BrowserSignInConnectionTransition request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new ActivateSetupConnectionRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> DisableSetupConnection(Guid connectionId, BrowserSignInConnectionTransition request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new DisableSetupConnectionRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserAllowedSignInConnectionsChanged>> SetSetupAllowedConnections(BrowserAllowedSignInConnections request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new SetSetupAllowedConnectionsRequest
            { Allowed = request.Allowed, Preferred = request.Preferred, ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision) }, cancellationToken);
        return TypedResults.Ok(new BrowserAllowedSignInConnectionsChanged { AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static async Task<Ok<BrowserSetupCompleted>> CompleteSetup(BrowserSetupConfirmation request, HttpContext context,
        [FromServices] IWorkspaceOrigins origins, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new CompleteSetupRequest { ConnectionId = request.ConnectionId }, cancellationToken);
        DeleteSetupCookie(context);
        return TypedResults.Ok(new BrowserSetupCompleted { SignInUrl = origins.Origin(result.Workspace.Slug).AbsoluteUri });
    }

    private static async Task<Ok<BrowserSetupDirectoryChanged>> SyncSetupDirectory(Guid directoryId, BrowserSetupDirectoryChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new SyncRecoveryDirectoryRequest
            { DirectoryId = directoryId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, cancellationToken);
        return TypedResults.Ok(new BrowserSetupDirectoryChanged { DirectoryId = result.DirectoryId, Revision = BrowserMapping.Revision(result.Revision) });
    }

    private static async Task<Ok<BrowserSetupDirectoryChanged>> DetachSetupDirectory(Guid directoryId, BrowserSetupDirectoryChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new DetachRecoveryDirectoryRequest
            { DirectoryId = directoryId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, cancellationToken);
        return TypedResults.Ok(new BrowserSetupDirectoryChanged { DirectoryId = result.DirectoryId, Revision = BrowserMapping.Revision(result.Revision) });
    }

    private static async Task<Ok<BrowserSetupAppointed>> AppointAdministrator(BrowserSetupConfirmation request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await InvokeSetupAsync(context, gateway, new AppointAdministratorRequest { ConnectionId = request.ConnectionId }, cancellationToken);
        DeleteSetupCookie(context);
        return TypedResults.Ok(new BrowserSetupAppointed { Appointment = (BrowserAppointment)result.Appointment, SignInUrl = WorkspaceRoot(context) });
    }

    private static async Task<NoContent> EndRecovery(HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await InvokeSetupAsync(context, gateway, new EndRecoveryRequest(), cancellationToken);
        DeleteSetupCookie(context);
        return TypedResults.NoContent();
    }

    private static ValueTask<T> InvokeSetupAsync<T>(HttpContext context, IGateway gateway, IOperation<T> operation, CancellationToken cancellationToken) =>
        gateway.InvokeAsync(operation, WebApiSecurity.Authority(context), cancellationToken);

    private static IResult SetupChallenge(SetupCredential credential, string scheme, long revision)
    {
        var properties = WebApiSecurity.SignIn(SetupPage);
        properties.Items[SignInSchemes.SetupProperty] = credential.SessionId.ToString("N");
        properties.Items[SignInSchemes.TestRevisionProperty] = BrowserMapping.Revision(revision);
        return Results.Challenge(properties, [scheme]);
    }

    // Setup starts with the secret on the finder host, on a single-tenant host before setup created its workspace, and on the single
    // workspace's host after.
    private static bool IsSetupBase(HttpContext context, IWorkspaceOrigins origins) => context.Features.Get<RequestHost>() is { } host
        && (host.Kind is RequestHostKind.Finder or RequestHostKind.Setup
            || (host.Kind == RequestHostKind.Workspace && origins.FinderOrigin is null));

    private static bool OnWorkspaceHost(HttpContext context, SetupCredential credential) =>
        context.Features.Get<RequestHost>() is { Kind: RequestHostKind.Workspace, TenantId: { } tenant } && tenant == credential.WorkspaceId;

    private static string WorkspaceRoot(HttpContext context) => context.Features.Get<RequestHost>()?.CanonicalOrigin?.AbsoluteUri ?? "/";

    private static void SetSetupCookie(HttpContext context, SetupGrant grant) => context.Response.Cookies.Append(SetupCookie, grant.CookieValue, new()
    {
        Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Strict, Expires = grant.Credential.ExpiresAt, IsEssential = true
    });

    private static void DeleteSetupCookie(HttpContext context) =>
        context.Response.Cookies.Delete(SetupCookie, new() { Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Strict });
}
