using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Sign-in connection routes: list and read, create, change, secret rotation, test sign-in, activation, disabling, removal and the allowed set.
    private static void MapSignInConnections(RouteGroupBuilder secured)
    {
        secured.MapGet("/settings/sign-in", SignInConnections).WithName("browserSignInConnections");
        secured.MapPost("/settings/sign-in", CreateSignInConnection).WithName("browserCreateSignInConnection");
        secured.MapPost("/settings/sign-in/allowed", SetAllowedSignInConnections).WithName("browserSetAllowedSignInConnections");
        secured.MapGet("/settings/sign-in/{connectionId:guid}", SignInConnection).WithName("browserSignInConnection");
        secured.MapPost("/settings/sign-in/{connectionId:guid}", ChangeSignInConnection).WithName("browserChangeSignInConnection");
        secured.MapPost("/settings/sign-in/{connectionId:guid}/secret", RotateSignInSecret).WithName("browserRotateSignInSecret");
        secured.MapGet("/settings/sign-in/{connectionId:guid}/test", TestSignInConnection).WithName("browserTestSignInConnection").Produces(302);
        secured.MapPost("/settings/sign-in/{connectionId:guid}/activate", ActivateSignInConnection).WithName("browserActivateSignInConnection");
        secured.MapPost("/settings/sign-in/{connectionId:guid}/disable", DisableSignInConnection).WithName("browserDisableSignInConnection");
        secured.MapPost("/settings/sign-in/{connectionId:guid}/remove", RemoveSignInConnection).WithName("browserRemoveSignInConnection");
    }

    private static async Task<Ok<BrowserSignInConnections>> SignInConnections(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSignInConnections
            { Connections = result.Connections.Select(SignInSummary).ToArray(), AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static async Task<Ok<BrowserSignInConnection>> SignInConnection(Guid connectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = connectionId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(new BrowserSignInConnection
        {
            Connection = SignInSummary(result.Connection), Working = SignInRevision(result.Working), Candidate = SignInRevision(result.Candidate),
            LastTest = result.LastTest is { } test ? new()
            {
                Revision = BrowserMapping.Revision(test.Revision), TestedAt = test.TestedAt, TesterActorId = test.TesterActorId, Subject = test.Subject,
                Email = test.Email, DisplayName = test.DisplayName, ActorId = test.ActorId, ResolvedToTester = test.ResolvedToTester, Admitted = test.Admitted,
                KeepsAdministrator = test.KeepsAdministrator,
                Groups = test.Groups?.Select(x => new BrowserSignInTestGroup { GroupId = x.GroupId, Name = x.Name }).ToArray(),
                UnmappedGroupValues = test.UnmappedGroupValues, GroupsError = (BrowserGroupsError?)test.GroupsError
            } : null,
            IdentityMigration = result.IdentityMigration, MembersOnlyThroughConnection = result.MembersOnlyThroughConnection,
            ClientConnectionCount = result.ClientConnectionCount,
            CallbackUrl = $"{context.Request.Scheme}://{context.Request.Host}{SignInSchemes.CallbackPath(connectionId)}"
        });
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> CreateSignInConnection(BrowserSignInConnectionCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateSignInConnectionRequest
            { Name = request.Name, Configuration = SignInConfiguration(request.Configuration), ClientSecret = request.ClientSecret },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> ChangeSignInConnection(Guid connectionId, BrowserSignInConnectionChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeSignInConnectionRequest
        {
            ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), Name = request.Name,
            Configuration = SignInConfiguration(request.Configuration), ClientSecret = request.ClientSecret
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> RotateSignInSecret(Guid connectionId, BrowserSignInSecretRotation request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RotateSignInSecretRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), ClientSecret = request.ClientSecret },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    // Starts a test sign-in of the candidate by the current session. The callback records the result through the session carried in the
    // protected state, then returns to the local return path; it creates no session.
    private static async Task<IResult> TestSignInConnection(Guid connectionId, string? returnUrl, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var returnPath = returnUrl ?? "/";
        try { BrowserReturnPath.Validate(returnPath); }
        catch (ArgumentException) { return WebApiSecurity.Failure(FailureCode.InvalidArgument, "A local return path is required."); }
        var result = await gateway.InvokeAsync(new StartSignInTestRequest { ConnectionId = connectionId }, WebApiSecurity.Authority(context),
            cancellationToken);
        var properties = WebApiSecurity.SignIn(returnPath);
        properties.Items[SignInSchemes.TesterProperty] = JsonSerializer.Serialize(WebApiSecurity.Session(context));
        properties.Items[SignInSchemes.TestRevisionProperty] = BrowserMapping.Revision(result.CandidateRevision);
        return Results.Challenge(properties, [SignInSchemes.Test(connectionId)]);
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> ActivateSignInConnection(Guid connectionId, BrowserSignInConnectionTransition request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ActivateSignInConnectionRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserSignInConnectionChanged>> DisableSignInConnection(Guid connectionId, BrowserSignInConnectionTransition request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DisableSignInConnectionRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SignInChanged(result.ConnectionId, result.Revision, result.State));
    }

    private static async Task<NoContent> RemoveSignInConnection(Guid connectionId, BrowserSignInConnectionTransition request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new RemoveSignInConnectionRequest
            { ConnectionId = connectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserAllowedSignInConnectionsChanged>> SetAllowedSignInConnections(BrowserAllowedSignInConnections request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = request.Allowed, Preferred = request.Preferred, ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAllowedSignInConnectionsChanged { AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static BrowserSignInConnectionSummary SignInSummary(SignInConnectionSummary summary) => new()
    {
        ConnectionId = summary.ConnectionId, Name = summary.Name, State = (BrowserSignInState)summary.State, Managed = summary.Managed, Allowed = summary.Allowed,
        Preferred = summary.Preferred, Template = (BrowserSignInTemplate)summary.Template, Issuer = summary.Issuer, HasCandidate = summary.HasCandidate,
        Revision = BrowserMapping.Revision(summary.Revision), ReadsGroups = summary.ReadsGroups
    };

    private static BrowserSignInRevision? SignInRevision(SignInConfiguration? configuration) => configuration is null ? null : new()
    {
        Revision = BrowserMapping.Revision(configuration.Revision),
        Configuration = new()
        {
            Issuer = configuration.Settings.Issuer, ClientId = configuration.Settings.ClientId, Scopes = configuration.Settings.Scopes,
            Template = (BrowserSignInTemplate)configuration.Settings.Template, SubjectMapping = (BrowserSubjectMapping)configuration.Settings.SubjectMapping,
            EmailClaim = configuration.Settings.EmailClaim, DisplayNameClaim = configuration.Settings.DisplayNameClaim,
            GroupsClaim = configuration.Settings.GroupsClaim, GroupsClaimAbsent = (BrowserGroupsAbsence?)configuration.Settings.GroupsClaimAbsent,
            Conditions = configuration.Settings.Conditions.Select(x => new BrowserSignInCondition
                { Claim = x.Claim, Kind = (BrowserSignInConditionKind)x.Kind, Value = x.Value }).ToArray()
        }
    };

    private static SignInConfigurationInput SignInConfiguration(BrowserSignInConfiguration configuration) => configuration is null
        ? throw new OperationFailure(FailureCode.InvalidArgument, "A sign-in configuration is required.")
        : new()
        {
            Issuer = configuration.Issuer, ClientId = configuration.ClientId, Scopes = configuration.Scopes,
            Template = (AccessSignInTemplate)configuration.Template, SubjectMapping = (AccessSubjectMapping)configuration.SubjectMapping,
            EmailClaim = configuration.EmailClaim, DisplayNameClaim = configuration.DisplayNameClaim,
            GroupsClaim = configuration.GroupsClaim, GroupsClaimAbsent = (AccessGroupsAbsence?)configuration.GroupsClaimAbsent,
            Conditions = configuration.Conditions?.Select(x => x is null ? null! : new SignInCondition
                { Claim = x.Claim, Kind = (AccessConditionKind)x.Kind, Value = x.Value }).ToArray() ?? []
        };

    private static BrowserSignInConnectionChanged SignInChanged(Guid connectionId, long revision, AccessSignInState state) =>
        new() { ConnectionId = connectionId, Revision = BrowserMapping.Revision(revision), State = (BrowserSignInState)state };
}
