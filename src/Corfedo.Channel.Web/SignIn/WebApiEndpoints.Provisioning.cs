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
    // A connection's SCIM directory: read, create, credentials, the proof sign-in, the members Required keeps out, the state, groups offered to
    // it and its detachment.
    private static void MapProvisioning(RouteGroupBuilder secured)
    {
        const string root = "/settings/sign-in/{connectionId:guid}/provisioning";
        secured.MapGet(root, ScimProvisioning).WithName("browserScimProvisioning");
        secured.MapPost(root, CreateScimDirectory).WithName("browserCreateScimDirectory");
        secured.MapPost(root + "/{directoryId:guid}/credentials", CreateScimCredential).WithName("browserCreateScimCredential");
        secured.MapPost(root + "/{directoryId:guid}/credentials/{credentialId:guid}/revoke", RevokeScimCredential).WithName("browserRevokeScimCredential");
        secured.MapGet(root + "/{directoryId:guid}/proof", ProveScimDirectory).WithName("browserProveScimDirectory").Produces(302);
        secured.MapGet(root + "/{directoryId:guid}/coverage", ScimCoverage).WithName("browserScimCoverage");
        secured.MapPost(root + "/{directoryId:guid}/state", SetScimDirectoryState).WithName("browserSetScimDirectoryState");
        secured.MapGet(root + "/{directoryId:guid}/detachment", ScimDetachment).WithName("browserScimDetachment");
        secured.MapPost(root + "/{directoryId:guid}/detach", DetachScimDirectory).WithName("browserDetachScimDirectory");
        secured.MapPost(root + "/{directoryId:guid}/handovers", CreateScimHandover).WithName("browserCreateScimHandover");
        secured.MapPost(root + "/{directoryId:guid}/handovers/{groupId:guid}/withdraw", WithdrawScimHandover).WithName("browserWithdrawScimHandover");
    }

    private static async Task<Ok<BrowserScimProvisioning>> ScimProvisioning(Guid connectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connectionId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScimProvisioning { Directory = result.Directory is { } directory ? ScimDirectory(directory, context) : null });
    }

    private static async Task<Ok<BrowserScimDirectoryChanged>> CreateScimDirectory(Guid connectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connectionId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(ScimChanged(result.DirectoryId, result.Revision, result.State));
    }

    private static async Task<Ok<BrowserScimCredentialCreated>> CreateScimCredential(Guid connectionId, Guid directoryId, BrowserScimCredentialCreate request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        if (request.PreviousExpiresInDays is < 0 or > 30)
            throw new OperationFailure(FailureCode.InvalidArgument, "A rotated credential keeps working for at most 30 days.");
        var result = await gateway.InvokeAsync(new CreateScimCredentialRequest
        {
            DirectoryId = directoryId, PreviousExpiresIn = request.PreviousExpiresInDays is { } days ? TimeSpan.FromDays(days) : null
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScimCredentialCreated { CredentialId = result.CredentialId, Token = result.Token });
    }

    private static async Task<Ok<BrowserScimDirectoryChanged>> RevokeScimCredential(Guid connectionId, Guid directoryId, Guid credentialId,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RevokeScimCredentialRequest { DirectoryId = directoryId, CredentialId = credentialId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(ScimChanged(result.DirectoryId, result.Revision, result.State));
    }

    // Starts the proof: a verification sign-in through the connection's working revision by the current session, whose result the callback
    // matches to a provisioned directory user. It creates no session and returns to the local return path.
    private static async Task<IResult> ProveScimDirectory(Guid connectionId, Guid directoryId, string? returnUrl, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var returnPath = returnUrl ?? "/";
        try { BrowserReturnPath.Validate(returnPath); }
        catch (ArgumentException) { return WebApiSecurity.Failure(FailureCode.InvalidArgument, "A local return path is required."); }
        var result = await gateway.InvokeAsync(new StartScimProofRequest { DirectoryId = directoryId }, WebApiSecurity.Authority(context), cancellationToken);
        if (result.ConnectionId != connectionId) return WebApiSecurity.Failure(FailureCode.NotFound, "The provisioning directory does not exist.");
        var properties = WebApiSecurity.SignIn(returnPath);
        properties.Items[SignInSchemes.TesterProperty] = JsonSerializer.Serialize(WebApiSecurity.Session(context));
        properties.Items[SignInSchemes.TestRevisionProperty] = BrowserMapping.Revision(result.WorkingRevision);
        properties.Items[SignInSchemes.ProofProperty] = directoryId.ToString("N");
        return Results.Challenge(properties, [SignInSchemes.Verify(connectionId)]);
    }

    private static async Task<Ok<BrowserScimCoverage>> ScimCoverage(Guid connectionId, Guid directoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directoryId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScimCoverage
        {
            DirectoryId = result.DirectoryId, AccessRevision = BrowserMapping.Revision(result.AccessRevision),
            Members = result.Members.Select(ScimListed).ToArray()
        });
    }

    private static async Task<Ok<BrowserScimStateChanged>> SetScimDirectoryState(Guid connectionId, Guid directoryId, BrowserScimStateChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetScimDirectoryStateRequest
            {
                DirectoryId = directoryId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), State = (AccessScimState)request.State,
                ExpectedAccessRevision = request.ExpectedAccessRevision is { } access ? BrowserMapping.Revision(access) : null
            },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScimStateChanged
        {
            DirectoryId = result.DirectoryId, Revision = BrowserMapping.Revision(result.Revision), State = (BrowserScimState)result.State,
            AccessRevision = BrowserMapping.Revision(result.AccessRevision)
        });
    }

    private static async Task<Ok<BrowserScimDetachment>> ScimDetachment(Guid connectionId, Guid directoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetScimDetachmentRequest { DirectoryId = directoryId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScimDetachment
        {
            DirectoryId = result.DirectoryId, AccessRevision = BrowserMapping.Revision(result.AccessRevision), ManagedMembers = result.ManagedMembers,
            Suspended = result.Suspended.Select(ScimListed).ToArray(), Restored = result.Restored.Select(ScimListed).ToArray(),
            Removed = result.Removed.Select(ScimListed).ToArray(),
            Groups = result.Groups.Select(x => new BrowserScimDetachedGroup { GroupId = x.GroupId, Name = x.Name }).ToArray()
        });
    }

    private static async Task<Ok<BrowserScimDetached>> DetachScimDirectory(Guid connectionId, Guid directoryId, BrowserScimDetach request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DetachScimDirectoryRequest
        {
            DirectoryId = directoryId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScimDetached
        {
            DirectoryId = result.DirectoryId, Revision = BrowserMapping.Revision(result.Revision), AccessRevision = BrowserMapping.Revision(result.AccessRevision)
        });
    }

    private static async Task<Ok<BrowserScimHandover>> CreateScimHandover(Guid connectionId, Guid directoryId, BrowserScimHandoverCreate request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directoryId, GroupId = request.GroupId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(ScimHandover(result.Handover));
    }

    private static async Task<Ok<BrowserScimHandoverWithdrawn>> WithdrawScimHandover(Guid connectionId, Guid directoryId, Guid groupId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DeleteScimGroupHandoverRequest { DirectoryId = directoryId, GroupId = groupId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(new BrowserScimHandoverWithdrawn { DirectoryId = result.DirectoryId, GroupId = result.GroupId });
    }

    private static BrowserScimListedMember ScimListed(ScimListedMember member) =>
        new() { ActorId = member.ActorId, DisplayName = member.DisplayName, Administrator = member.Administrator };

    private static BrowserScimHandover ScimHandover(ScimGroupHandoverSummary handover) => new()
    {
        GroupId = handover.GroupId, GroupName = handover.GroupName, Match = (BrowserScimHandoverMatch)handover.Match, ExternalId = handover.ExternalId,
        CreatedAt = handover.CreatedAt
    };

    private static BrowserScimDirectory ScimDirectory(ScimDirectorySummary directory, HttpContext context) => new()
    {
        DirectoryId = directory.DirectoryId, Preset = (BrowserSignInTemplate)directory.Preset, State = (BrowserScimState)directory.State,
        Revision = BrowserMapping.Revision(directory.Revision),
        Url = $"{context.Request.Scheme}://{context.Request.Host}{ProvisioningRules.BasePath(directory.DirectoryId)}",
        CreatedAt = directory.CreatedAt, ProvenAt = directory.ProvenAt, ProvenByActorId = directory.ProvenByActorId, ProofCurrent = directory.ProofCurrent,
        LastProof = directory.LastProof is { } proof ? new() { At = proof.At, ByActorId = proof.ByActorId, Subject = proof.Subject, Matched = proof.Matched } : null,
        Credentials = directory.Credentials.Select(x => new BrowserScimCredential
            { CredentialId = x.CredentialId, CreatedAt = x.CreatedAt, ExpiresAt = x.ExpiresAt, RevokedAt = x.RevokedAt, LastUsedAt = x.LastUsedAt }).ToArray(),
        Users = directory.Users, StagedUsers = directory.StagedUsers, InactiveUsers = directory.InactiveUsers, ManagedMembers = directory.ManagedMembers,
        UnprovisionedMembers = directory.UnprovisionedMembers, LastRequestAt = directory.LastRequestAt,
        Problems = directory.Problems.Select(x => new BrowserScimProblem
        {
            Cause = (BrowserScimProblemCause)x.Cause, ResourceKind = (BrowserScimResourceKind)x.ResourceKind, ResourceId = x.ResourceId, SubjectName = x.SubjectName,
            Count = x.Count, FirstAt = x.FirstAt, LastAt = x.LastAt, Method = x.Method, Path = x.Path, Status = x.Status, ScimType = x.ScimType,
            Detail = x.Detail
        }).ToArray(),
        ManagesEveryAdministrator = directory.ManagesEveryAdministrator, Handovers = directory.Handovers.Select(ScimHandover).ToArray()
    };

    private static BrowserScimDirectoryChanged ScimChanged(Guid directoryId, long revision, AccessScimState state) =>
        new() { DirectoryId = directoryId, Revision = BrowserMapping.Revision(revision), State = (BrowserScimState)state };
}
