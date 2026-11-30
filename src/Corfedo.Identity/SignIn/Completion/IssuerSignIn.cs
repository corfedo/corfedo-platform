using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.Admission;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.SignIn.Completion;

/// <summary>
/// What the issuer invokes when it completes a sign-in: workspace admission of a new session and the recording of a test or verification
/// sign-in. Both go through the issuer's Gateway client on the Issuer channel, with the flow that started the sign-in as the origin.
/// </summary>
public static class IssuerSignIn
{
    internal static IServiceCollection AddIssuerSignIn(this IServiceCollection services) =>
        services.AddScoped<IWorkspaceAdmission, IssuerWorkspaceAdmission>().AddScoped<ISignInTestRecorder, IssuerSignInTestRecorder>();

    internal static IGateway Gateway(IServiceProvider services) => services.GetRequiredKeyedService<IGateway>(PlatformRole.Issuer);
}

internal sealed class IssuerWorkspaceAdmission(IServiceProvider services) : IWorkspaceAdmission
{
    public async Task AdmitAsync(SessionReference session, Guid tenantId, RequestOrigin origin, InvocationChannel flow, CancellationToken cancellationToken) =>
        await IssuerSignIn.Gateway(services).InvokeAsync(new AdmitMembershipRequest(),
            await BrowserSessionAdmission.AuthorityAsync(services, session, tenantId, origin, InvocationChannel.Issuer, flow, cancellationToken), cancellationToken);
}

/// <summary>
/// Records a completed test sign-in as whoever started it. The provider's form post omits the browser and setup cookies, so the starting
/// session comes from the protected state: a browser session must be admitted in the workspace, a setup session must be current for it.
/// </summary>
internal sealed class IssuerSignInTestRecorder(IServiceProvider services) : ISignInTestRecorder
{
    public async Task RecordAsync(SignInTestResult result, RequestOrigin origin, InvocationChannel flow, CancellationToken cancellationToken)
    {
        var gateway = IssuerSignIn.Gateway(services);
        if (result.SetupSessionId is { } setup)
        {
            var credential = await services.GetRequiredService<ISetupSessions>().GetAsync(setup, cancellationToken);
            if (credential is null || credential.WorkspaceId != result.TenantId)
                throw new OperationFailure(FailureCode.Unauthenticated, "The setup session has ended.");
            await gateway.InvokeAsync(new RecordSetupTestRequest
            {
                ConnectionId = result.ConnectionId, Revision = result.Revision, Verification = result.Verification, Subject = result.Subject,
                Email = result.Email, DisplayName = result.DisplayName, Admitted = result.Admitted
            }, SetupSessionAdmission.Authority(services, credential, origin, InvocationChannel.Issuer, flow), cancellationToken);
            return;
        }
        var tester = result.Tester ?? throw new OperationFailure(FailureCode.Unauthenticated, "A test sign-in names the session that started it.");
        if (result.ScimDirectoryId is { } directory)
        {
            await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = directory, ConnectionId = result.ConnectionId, Revision = result.Revision,
                Subject = result.Subject }, await BrowserSessionAdmission.AuthorityAsync(services, tester, result.TenantId, origin, InvocationChannel.Issuer, flow,
                cancellationToken), cancellationToken);
            return;
        }
        await gateway.InvokeAsync(new RecordSignInTestRequest
        {
            ConnectionId = result.ConnectionId, CandidateRevision = result.Revision, Subject = result.Subject, Email = result.Email,
            DisplayName = result.DisplayName, Admitted = result.Admitted, GroupValues = result.GroupValues, GroupsError = result.GroupsError
        }, await BrowserSessionAdmission.AuthorityAsync(services, tester, result.TenantId, origin, InvocationChannel.Issuer, flow, cancellationToken), cancellationToken);
    }
}
