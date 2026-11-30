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
    // External account linking (opening and confirming a link request, completing the provider sign-in, the caller's links), Slack installs
    // (starting one for an app and completing it from Slack's redirect), integration administration (installations, their linked accounts
    // and delivery health, Slack apps) and Teams (MapTeams).
    private static void MapIntegrations(RouteGroupBuilder secured)
    {
        secured.MapGet("/integrations/installations", Integrations).WithName("browserIntegrations");
        secured.MapGet("/integrations/installations/{installationId:guid}", Integration).WithName("browserIntegration");
        secured.MapPost("/integrations/installations/{installationId:guid}", ChangeIntegration).WithName("browserChangeIntegration");
        secured.MapPost("/integrations/installations/{installationId:guid}/suspend", SuspendIntegration)
            .WithName("browserSuspendIntegration");
        secured.MapPost("/integrations/installations/{installationId:guid}/resume", ResumeIntegration)
            .WithName("browserResumeIntegration");
        secured.MapPost("/integrations/installations/{installationId:guid}/uninstall", UninstallIntegration)
            .WithName("browserUninstallIntegration");
        secured.MapGet("/integrations/installations/{installationId:guid}/delivery-health", DeliveryHealth)
            .WithName("browserIntegrationDeliveryHealth");
        secured.MapGet("/integrations/installations/{installationId:guid}/channels", IntegrationChannels)
            .WithName("browserIntegrationChannels");
        secured.MapGet("/integrations/installations/{installationId:guid}/links", IntegrationLinks).WithName("browserIntegrationLinks");
        secured.MapPost("/integrations/installations/{installationId:guid}/links/{linkId:guid}/remove", RemoveIntegrationLink)
            .WithName("browserRemoveIntegrationLink");
        secured.MapGet("/integrations/slack/apps", SlackApps).WithName("browserSlackApps");
        secured.MapPost("/integrations/slack/apps", CreateSlackApp).WithName("browserCreateSlackApp");
        secured.MapGet("/integrations/slack/apps/{appId:guid}", SlackApp).WithName("browserSlackApp");
        secured.MapPost("/integrations/slack/apps/{appId:guid}/credentials", SetSlackAppCredentials).WithName("browserSetSlackAppCredentials");
        secured.MapPost("/integrations/slack/apps/{appId:guid}/enabled", SetSlackAppEnabled).WithName("browserSetSlackAppEnabled");
        secured.MapPost("/integrations/slack/apps/{appId:guid}/remove", RemoveSlackApp).WithName("browserRemoveSlackApp");
        secured.MapGet("/link-requests/{requestId:guid}", LinkRequest).WithName("browserLinkRequest");
        secured.MapPost("/link-requests/{requestId:guid}/confirm", ConfirmLinkRequest).WithName("browserConfirmLinkRequest");
        secured.MapPost("/link-attempts/{attemptId:guid}/complete", CompleteLinkAttempt).WithName("browserCompleteLinkAttempt");
        secured.MapGet("/account/links", AccountLinks).WithName("browserAccountLinks");
        secured.MapPost("/account/links/{linkId:guid}/remove", RemoveAccountLink).WithName("browserRemoveAccountLink");
        secured.MapPost("/integrations/slack/apps/{appId:guid}/install", StartSlackInstall).WithName("browserStartSlackInstall");
        secured.MapPost("/integrations/slack/installs/{pendingInstallId:guid}/complete", CompleteSlackInstall)
            .WithName("browserCompleteSlackInstall");
        MapTeams(secured);
    }

    private static async Task<Ok<BrowserIntegrationList>> Integrations(bool? uninstalled, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListIntegrationInstallationsRequest { Uninstalled = uninstalled ?? false },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserIntegrationList { Installations = result.Installations.Select(IntegrationSummary).ToArray() });
    }

    private static async Task<Ok<BrowserIntegration>> Integration(Guid installationId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installationId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(IntegrationDetail(result.Installation));
    }

    private static async Task<Ok<BrowserIntegration>> ChangeIntegration(Guid installationId, BrowserIntegrationChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeIntegrationInstallationRequest
        {
            InstallationId = installationId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            ProfileId = request.ProfileId,
            Selection = Selection(request.SelectionMode, request.RepositoryIds),
            Channels = (request.Channels ?? []).Select(x => new IntegrationChannel { Id = x.Id, Name = x.Name }).ToArray(),
            ChannelMode = (IntegrationChannelMode)request.ChannelMode
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(IntegrationDetail(result.Installation));
    }

    private static async Task<Ok<BrowserIntegrationChannelList>> IntegrationChannels(Guid installationId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListIntegrationChannelsRequest { InstallationId = installationId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserIntegrationChannelList
        {
            Channels = result.Channels
                .Select(x => new BrowserWorkspaceChannel { Id = x.Id, Name = x.Name, Private = x.Private, Member = x.Member })
                .ToArray(),
            Truncated = result.Truncated
        });
    }

    private static async Task<Ok<BrowserIntegration>> SuspendIntegration(Guid installationId, BrowserIntegrationStateChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SuspendIntegrationInstallationRequest
        {
            InstallationId = installationId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(IntegrationDetail(result.Installation));
    }

    private static async Task<Ok<BrowserIntegration>> ResumeIntegration(Guid installationId, BrowserIntegrationStateChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ResumeIntegrationInstallationRequest
        {
            InstallationId = installationId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(IntegrationDetail(result.Installation));
    }

    private static async Task<Ok<BrowserIntegration>> UninstallIntegration(Guid installationId, BrowserIntegrationStateChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new UninstallIntegrationInstallationRequest
        {
            InstallationId = installationId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(IntegrationDetail(result.Installation));
    }

    private static async Task<Ok<BrowserDeliveryHealth>> DeliveryHealth(Guid installationId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetIntegrationDeliveryHealthRequest { InstallationId = installationId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserDeliveryHealth
        {
            SocketConnections = result.Socket?.Connections,
            LastEventAt = result.LastEventAt,
            Questions = result.Questions.Select(IntegrationQuestion).ToArray()
        });
    }

    private static BrowserQuestionHealth IntegrationQuestion(IntegrationQuestionHealth x) => new()
    {
        InboundId = x.InboundId,
        ReceivedAt = x.ReceivedAt,
        Source = (BrowserIntegrationQuestionSource)x.Source,
        Status = (BrowserIntegrationQuestionStatus)x.Status,
        Reason = (BrowserIntegrationQuestionReason?)x.Reason,
        ReplyReason = (BrowserIntegrationReplyReason?)x.ReplyReason,
        Attempts = x.Attempts,
        ErrorCode = x.ErrorCode,
        RunId = x.RunId,
        Person = x.Person,
        ChannelId = x.ChannelId,
        ChannelName = x.ChannelName
    };

    private static async Task<Ok<BrowserIntegrationLinkPage>> IntegrationLinks(Guid installationId, string? cursor, int? limit,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(
            new ListInstallationAccountLinksRequest { InstallationId = installationId, Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserIntegrationLinkPage
        {
            Links = result.Links.Select(x => new BrowserIntegrationLink
            {
                LinkId = x.LinkId,
                ExternalDisplayName = x.ExternalDisplayName,
                ActorId = x.ActorId,
                ActorName = x.ActorName,
                LinkedAt = x.LinkedAt
            }).ToArray(),
            NextCursor = result.NextCursor
        });
    }

    private static async Task<NoContent> RemoveIntegrationLink(Guid installationId, Guid linkId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new RemoveInstallationAccountLinkRequest { InstallationId = installationId, LinkId = linkId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserSlackAppList>> SlackApps(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSlackAppsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSlackAppList { Apps = result.Apps.Select(SlackAppSummary).ToArray() });
    }

    private static async Task<Ok<BrowserSlackApp>> SlackApp(Guid appId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSlackAppRequest { AppId = appId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(SlackAppDetail(result.App));
    }

    private static async Task<Created<BrowserSlackApp>> CreateSlackApp(BrowserSlackAppCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateSlackAppRequest
        {
            Name = request.Name,
            Ingress = request.Ingress == BrowserSlackAppIngress.Socket ? SlackAppIngressMode.Socket : SlackAppIngressMode.Http
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Created($"/web-api/integrations/slack/apps/{result.App.Summary.AppId}", SlackAppDetail(result.App));
    }

    private static async Task<Ok<BrowserSlackApp>> SetSlackAppCredentials(Guid appId, BrowserSlackAppCredentials request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetSlackAppCredentialsRequest
        {
            AppId = appId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            SlackAppId = request.SlackAppId,
            ClientId = request.ClientId,
            ClientSecret = request.ClientSecret,
            SigningSecret = request.SigningSecret,
            AppToken = request.AppToken
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SlackAppDetail(result.App));
    }

    private static async Task<Ok<BrowserSlackApp>> SetSlackAppEnabled(Guid appId, BrowserSlackAppEnabled request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetSlackAppEnabledRequest
        {
            AppId = appId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            Enabled = request.Enabled
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(SlackAppDetail(result.App));
    }

    private static async Task<NoContent> RemoveSlackApp(Guid appId, BrowserAppRemoval request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(
            new RemoveSlackAppRequest { AppId = appId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static BrowserIntegrationSummary IntegrationSummary(IntegrationInstallationSummary x) => new()
    {
        InstallationId = x.InstallationId,
        Provider = Provider(x.Provider),
        ExternalWorkspaceId = x.ExternalWorkspaceId,
        ExternalWorkspaceName = x.ExternalWorkspaceName,
        Status = (BrowserIntegrationStatus)x.Status,
        InstalledAt = x.InstalledAt,
        Revision = BrowserMapping.Revision(x.Revision),
        UninstalledAt = x.UninstalledAt,
        MissingScopes = x.MissingScopes,
        App = new() { AppId = x.App.AppId, Name = x.App.Name, Own = x.App.Own, Disabled = x.App.Disabled },
        Health = x.Health is { } health ? new()
        {
            AwaitingFirstRequest = health.AwaitingFirstRequest,
            Unanswered = health.Unanswered is { } unanswered ? IntegrationQuestion(unanswered) : null
        } : null
    };

    private static BrowserIntegration IntegrationDetail(IntegrationInstallationDetail x) => new()
    {
        Summary = IntegrationSummary(x.Summary),
        BotUserId = x.BotUserId,
        Scopes = x.Scopes,
        Profile = x.Profile is { } profile ? new()
        {
            ProfileId = profile.ProfileId,
            Name = profile.Name,
            Deleted = profile.Deleted,
            RestrictedToGroups = profile.RestrictedToGroups,
            Groups = profile.Groups
        } : null,
        Selection = new()
        {
            Mode = x.Selection.Mode == IntegrationSelectionMode.Only ? BrowserIntegrationSelectionMode.Only : BrowserIntegrationSelectionMode.All,
            RepositoryIds = x.Selection.RepositoryIds.Select(BrowserMapping.Revision).ToArray(),
            Repositories = x.SelectedRepositories
                .Select(r => new BrowserIntegrationRepository { RepositoryId = BrowserMapping.Revision(r.RepositoryId), Name = r.Name })
                .ToArray()
        },
        Channels = x.Channels.Select(c => new BrowserIntegrationChannel { Id = c.Id, Name = c.Name }).ToArray(),
        ChannelMode = (BrowserIntegrationChannelMode)x.ChannelMode,
        InstalledByActorId = x.InstalledByActorId,
        InstalledByName = x.InstalledByName,
        LinkedAccountCount = x.LinkedAccountCount
    };

    private static BrowserSlackAppSummary SlackAppSummary(SlackAppSummary x) => new()
    {
        AppId = x.AppId,
        Kind = (BrowserSlackAppKind)x.Kind,
        Name = x.Name,
        Ingress = (BrowserSlackAppIngress)x.Ingress,
        SlackAppId = x.SlackAppId,
        Status = (BrowserSlackAppStatus)x.Status,
        Revision = BrowserMapping.Revision(x.Revision)
    };

    private static BrowserSlackApp SlackAppDetail(SlackAppDetail x) => new()
    {
        Summary = SlackAppSummary(x.Summary),
        ClientId = x.ClientId,
        ClientSecretSet = x.ClientSecretSet,
        SigningSecretSet = x.SigningSecretSet,
        AppTokenSet = x.AppTokenSet,
        Manifest = x.Manifest,
        RequestUrl = x.RequestUrl,
        InstallRedirectUrl = x.InstallRedirectUrl,
        LinkRedirectUrl = x.LinkRedirectUrl,
        Check = x.Check is { } check
            ? new() { SucceededAt = check.SucceededAt, FailedAt = check.FailedAt, FailureCode = check.FailureCode }
            : null
    };

    private static IntegrationRepositorySelection Selection(BrowserIntegrationSelectionMode mode, IReadOnlyList<string>? repositoryIds) => new()
    {
        Mode = mode == BrowserIntegrationSelectionMode.Only ? IntegrationSelectionMode.Only : IntegrationSelectionMode.All,
        RepositoryIds = (repositoryIds ?? []).Select(BrowserMapping.RepositoryId).ToArray()
    };

    private static async Task<Ok<BrowserSlackInstallStart>> StartSlackInstall(Guid appId, BrowserSlackInstallRequest request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var settings = request.Settings is { } x
            ? new SlackInstallSettings { ProfileId = x.ProfileId, Selection = Selection(x.SelectionMode, x.RepositoryIds) }
            : null;
        var result = await gateway.InvokeAsync(
            new StartSlackInstallRequest { AppId = appId, Settings = settings, InstallationId = request.InstallationId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSlackInstallStart
        {
            PendingInstallId = result.PendingInstallId,
            AuthorizationUrl = result.AuthorizationUrl
        });
    }

    private static async Task<Ok<BrowserSlackInstallCompletion>> CompleteSlackInstall(Guid pendingInstallId,
        BrowserSlackInstallCompletionRequest request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = pendingInstallId, Code = request.Code },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSlackInstallCompletion
        {
            Outcome = (BrowserSlackInstallOutcome)result.Outcome,
            InstallationId = result.InstallationId,
            SlackErrorCode = result.SlackErrorCode
        });
    }

    private static async Task<Ok<BrowserLinkRequest>> LinkRequest(Guid requestId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetIntegrationLinkRequestRequest { RequestId = requestId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserLinkRequest
        {
            RequestId = result.RequestId,
            Provider = Provider(result.Provider),
            ExternalWorkspaceName = result.ExternalWorkspaceName,
            ExternalDisplayName = result.ExternalDisplayName,
            Status = (BrowserLinkRequestStatus)result.Status,
            ExpiresAt = result.ExpiresAt
        });
    }

    private static async Task<Ok<BrowserLinkConfirmation>> ConfirmLinkRequest(Guid requestId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ConfirmIntegrationLinkRequestRequest { RequestId = requestId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserLinkConfirmation
        {
            Outcome = (BrowserLinkConfirmOutcome)result.Outcome,
            AuthorizationUrl = result.AuthorizationUrl
        });
    }

    private static async Task<Ok<BrowserLinkCompletion>> CompleteLinkAttempt(Guid attemptId, BrowserLinkCompletionRequest request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CompleteIntegrationLinkAttemptRequest { AttemptId = attemptId, Code = request.Code },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserLinkCompletion
        {
            Outcome = (BrowserLinkOutcome)result.Outcome,
            Link = result.Link is { } link ? AccountLink(link) : null,
            Provider = result.Provider is { } provider ? Provider(provider) : null
        });
    }

    private static async Task<Ok<BrowserAccountLinkList>> AccountLinks(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListIntegrationAccountLinksRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAccountLinkList { Links = result.Links.Select(AccountLink).ToArray() });
    }

    private static async Task<NoContent> RemoveAccountLink(Guid linkId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new RemoveIntegrationAccountLinkRequest { LinkId = linkId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.NoContent();
    }

    private static BrowserAccountLink AccountLink(IntegrationAccountLinkSummary x) => new()
    {
        LinkId = x.LinkId,
        InstallationId = x.InstallationId,
        Provider = Provider(x.Provider),
        ExternalWorkspaceName = x.ExternalWorkspaceName,
        ExternalDisplayName = x.ExternalDisplayName,
        LinkedAt = x.LinkedAt
    };

    private static BrowserIntegrationProvider Provider(IntegrationProviderKind provider) => provider switch
    {
        IntegrationProviderKind.Slack => BrowserIntegrationProvider.Slack,
        IntegrationProviderKind.Teams => BrowserIntegrationProvider.Teams,
        _ => throw new InvalidOperationException("Unsupported integration provider.")
    };
}
