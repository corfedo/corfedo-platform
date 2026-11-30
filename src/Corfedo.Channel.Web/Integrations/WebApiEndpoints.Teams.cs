using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Teams apps (their setup, credentials and package), binding a Microsoft tenant (starting one, completing it from Entra's redirect, and
    // the consent requests forwarded to a Microsoft administrator) and the settings only a Teams integration has.
    private static void MapTeams(RouteGroupBuilder secured)
    {
        secured.MapGet("/integrations/teams/installations/{installationId:guid}", TeamsIntegration).WithName("browserTeamsIntegration");
        secured.MapPost("/integrations/teams/installations/{installationId:guid}", ChangeTeamsIntegration)
            .WithName("browserChangeTeamsIntegration");
        secured.MapGet("/integrations/teams/apps", TeamsApps).WithName("browserTeamsApps");
        secured.MapPost("/integrations/teams/apps", CreateTeamsApp).WithName("browserCreateTeamsApp");
        secured.MapGet("/integrations/teams/apps/{appId:guid}", TeamsApp).WithName("browserTeamsApp");
        secured.MapPost("/integrations/teams/apps/{appId:guid}/credentials", SetTeamsAppCredentials).WithName("browserSetTeamsAppCredentials");
        secured.MapPost("/integrations/teams/apps/{appId:guid}/enabled", SetTeamsAppEnabled).WithName("browserSetTeamsAppEnabled");
        secured.MapPost("/integrations/teams/apps/{appId:guid}/remove", RemoveTeamsApp).WithName("browserRemoveTeamsApp");
        secured.MapPost("/integrations/teams/apps/{appId:guid}/package", TeamsAppPackage).WithName("browserTeamsAppPackage");
        secured.MapPost("/integrations/teams/apps/{appId:guid}/bindings", StartTeamsBinding).WithName("browserStartTeamsBinding");
        secured.MapGet("/integrations/teams/bindings", TeamsBindings).WithName("browserTeamsBindings");
        secured.MapGet("/integrations/teams/bindings/{pendingBindingId:guid}", TeamsBinding).WithName("browserTeamsBinding");
        secured.MapPost("/integrations/teams/bindings/{pendingBindingId:guid}/complete", CompleteTeamsBinding)
            .WithName("browserCompleteTeamsBinding");
        secured.MapPost("/integrations/teams/bindings/{pendingBindingId:guid}/confirm", ConfirmTeamsBinding)
            .WithName("browserConfirmTeamsBinding");
        secured.MapPost("/integrations/teams/bindings/{pendingBindingId:guid}/end", EndTeamsBinding).WithName("browserEndTeamsBinding");
    }

    private static async Task<Ok<BrowserTeamsIntegration>> TeamsIntegration(Guid installationId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetTeamsInstallationRequest { InstallationId = installationId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsIntegrationSettings(result.Settings));
    }

    private static async Task<Ok<BrowserTeamsIntegrationChanged>> ChangeTeamsIntegration(Guid installationId,
        BrowserTeamsIntegrationChange request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeTeamsInstallationRequest
        {
            InstallationId = installationId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            PersonalChatThreads = request.PersonalChatThreads
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserTeamsIntegrationChanged
        {
            Integration = IntegrationDetail(result.Installation),
            Teams = TeamsIntegrationSettings(result.Settings)
        });
    }

    private static BrowserTeamsIntegration TeamsIntegrationSettings(TeamsInstallationSettings x) =>
        new() { PersonalChatThreads = x.PersonalChatThreads };

    private static async Task<Ok<BrowserTeamsAppList>> TeamsApps(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListTeamsAppsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserTeamsAppList { Apps = result.Apps.Select(TeamsAppSummary).ToArray() });
    }

    private static async Task<Ok<BrowserTeamsApp>> TeamsApp(Guid appId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetTeamsAppRequest { AppId = appId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(TeamsAppDetail(result.App));
    }

    private static async Task<Created<BrowserTeamsApp>> CreateTeamsApp(BrowserTeamsAppCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateTeamsAppRequest { Name = request.Name }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Created($"/web-api/integrations/teams/apps/{result.App.Summary.AppId}", TeamsAppDetail(result.App));
    }

    private static async Task<Ok<BrowserTeamsApp>> SetTeamsAppCredentials(Guid appId, BrowserTeamsAppCredentials request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        byte[]? certificate;
        try
        {
            certificate = request.Certificate is { } encoded ? Convert.FromBase64String(encoded) : null;
        }
        catch (FormatException)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "The certificate could not be read.");
        }

        var result = await gateway.InvokeAsync(new SetTeamsAppCredentialsRequest
        {
            AppId = appId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            ApplicationId = request.ApplicationId,
            HomeTenantId = request.HomeTenantId,
            ClientSecret = request.ClientSecret,
            Certificate = certificate,
            CertificatePassword = request.CertificatePassword
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsAppDetail(result.App));
    }

    private static async Task<NoContent> RemoveTeamsApp(Guid appId, BrowserAppRemoval request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(
            new RemoveTeamsAppRequest { AppId = appId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserTeamsApp>> SetTeamsAppEnabled(Guid appId, BrowserTeamsAppEnabled request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetTeamsAppEnabledRequest
        {
            AppId = appId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            Enabled = request.Enabled
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsAppDetail(result.App));
    }

    private static async Task<FileContentHttpResult> TeamsAppPackage(Guid appId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new IssueTeamsAppPackageRequest { AppId = appId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.File(result.Package, "application/zip", result.FileName);
    }

    private static async Task<Ok<BrowserTeamsBindingStarted>> StartTeamsBinding(Guid appId, BrowserTeamsBindingStart request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new StartTeamsBindingRequest
        {
            AppId = appId,
            Forwarded = request.Forwarded,
            Settings = new()
            {
                TenantName = request.TenantName,
                ProfileId = request.ProfileId,
                Selection = Selection(request.SelectionMode, request.RepositoryIds)
            }
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserTeamsBindingStarted { PendingBindingId = result.PendingBindingId, Url = result.Url });
    }

    private static async Task<Ok<BrowserTeamsBindingResult>> CompleteTeamsBinding(Guid pendingBindingId,
        BrowserTeamsBindingCompletionRequest request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CompleteTeamsBindingRequest
        {
            PendingBindingId = pendingBindingId,
            AdminConsent = request.AdminConsent,
            Tenant = request.Tenant,
            Error = request.Error
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsBindingResult(result.Result));
    }

    private static async Task<Ok<BrowserTeamsBindingList>> TeamsBindings(HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListTeamsBindingsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserTeamsBindingList { Bindings = result.Bindings.Select(TeamsBindingView).ToArray() });
    }

    private static async Task<Ok<BrowserTeamsBinding>> TeamsBinding(Guid pendingBindingId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetTeamsBindingRequest { PendingBindingId = pendingBindingId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsBindingView(result.Binding));
    }

    private static async Task<Ok<BrowserTeamsBindingResult>> ConfirmTeamsBinding(Guid pendingBindingId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ConfirmTeamsBindingRequest { PendingBindingId = pendingBindingId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsBindingResult(result.Result));
    }

    private static async Task<Ok<BrowserTeamsBinding>> EndTeamsBinding(Guid pendingBindingId, BrowserTeamsBindingEnd request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new EndTeamsBindingRequest
        {
            PendingBindingId = pendingBindingId,
            Ending = request.Ending == BrowserTeamsBindingEnding.Rejected ? TeamsBindingEnding.Rejected : TeamsBindingEnding.Cancelled
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(TeamsBindingView(result.Binding));
    }

    private static BrowserTeamsAppSummary TeamsAppSummary(TeamsAppSummary x) => new()
    {
        AppId = x.AppId,
        Kind = (BrowserTeamsAppKind)x.Kind,
        Name = x.Name,
        ApplicationId = x.ApplicationId,
        Status = (BrowserTeamsAppStatus)x.Status,
        Revision = BrowserMapping.Revision(x.Revision)
    };

    private static BrowserTeamsApp TeamsAppDetail(TeamsAppDetail x) => new()
    {
        Summary = TeamsAppSummary(x.Summary),
        HomeTenantId = x.HomeTenantId,
        Credential = (BrowserTeamsCredential?)x.Credential,
        MessagingEndpoint = x.MessagingEndpoint,
        ConsentRedirectUrl = x.ConsentRedirectUrl,
        ForwardedConsentRedirectUrl = x.ForwardedConsentRedirectUrl,
        LinkRedirectUrl = x.LinkRedirectUrl,
        Check = x.Check is { } check
            ? new() { SucceededAt = check.SucceededAt, FailedAt = check.FailedAt, FailureCode = check.FailureCode }
            : null
    };

    private static BrowserTeamsBindingResult TeamsBindingResult(TeamsBindingResult x) => new()
    {
        Outcome = (BrowserTeamsBindingOutcome)x.Outcome,
        InstallationId = x.InstallationId,
        EntraErrorCode = x.EntraErrorCode
    };

    private static BrowserTeamsBinding TeamsBindingView(TeamsBindingView x) => new()
    {
        PendingBindingId = x.PendingBindingId,
        AppId = x.AppId,
        AppName = x.AppName,
        TenantName = x.TenantName,
        Status = (BrowserTeamsBindingStatus)x.Status,
        CreatedAt = x.CreatedAt,
        ExpiresAt = x.ExpiresAt,
        ConsentLink = x.ConsentLink,
        ConsentTenantId = x.ConsentTenantId,
        ConsentAt = x.ConsentAt,
        InstallationId = x.InstallationId
    };
}
