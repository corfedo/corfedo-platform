using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Provider connections, profiles and spending limits; the operations require AI management in the workspace.
    private static void MapAiSettings(RouteGroupBuilder ai)
    {
        ai.MapGet("/providers", AiProviders).WithName("browserAiProviders");
        ai.MapPost("/providers", CreateAiProvider).WithName("browserCreateAiProvider");
        ai.MapPost("/providers/{providerConnectionId:guid}", ChangeAiProvider).WithName("browserChangeAiProvider");
        ai.MapPost("/providers/{providerConnectionId:guid}/prices", SetAiProviderPrices).WithName("browserSetAiProviderPrices");
        ai.MapPost("/providers/{providerConnectionId:guid}/limits", SetAiProviderModelLimits).WithName("browserSetAiProviderModelLimits");
        ai.MapPost("/providers/{providerConnectionId:guid}/test", TestAiProvider).WithName("browserTestAiProvider");
        ai.MapPost("/providers/{providerConnectionId:guid}/delete", DeleteAiProvider).WithName("browserDeleteAiProvider");
        ai.MapGet("/profiles/managed", ManagedAiProfiles).WithName("browserManagedAiProfiles");
        ai.MapPost("/profiles/default", SetAiDefaultProfile).WithName("browserSetAiDefaultProfile");
        ai.MapPost("/profiles", CreateAiProfile).WithName("browserCreateAiProfile");
        ai.MapPost("/profiles/{profileId:guid}", UpdateAiProfile).WithName("browserUpdateAiProfile");
        ai.MapPost("/profiles/{profileId:guid}/delete", DeleteAiProfile).WithName("browserDeleteAiProfile");
        ai.MapGet("/client-agents", AiClientAgents).WithName("browserAiClientAgents");
        ai.MapPost("/client-agents", SetAiClientAgents).WithName("browserSetAiClientAgents");
        ai.MapGet("/client-agents/status", AiClientAgentStatus).WithName("browserAiClientAgentStatus");
        ai.MapGet("/limits", AiLimits).WithName("browserAiLimits");
        ai.MapPost("/limits", SetAiLimits).WithName("browserSetAiLimits");
        ai.MapGet("/limits/overrides", AiActorLimits).WithName("browserAiActorLimits");
        ai.MapGet("/limits/overrides/{actorId:guid}", AiActorLimit).WithName("browserAiActorLimit");
        ai.MapPost("/limits/overrides/{actorId:guid}", SetAiActorLimit).WithName("browserSetAiActorLimit");
    }

    private static async Task<Ok<BrowserAiProviders>> AiProviders(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListAiProvidersRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiProviders { Providers = [.. result.Providers.Select(Provider)] });
    }

    private static async Task<Ok<BrowserAiProvider>> CreateAiProvider(BrowserAiProviderCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateAiProviderRequest
        {
            Name = request.Name, Settings = BrowserAiProviderMapping.Settings(request.Kind, request.Settings),
            Protocol = (AiProviderProtocol?)request.Protocol, Credential = BrowserAiProviderMapping.Credential(request.Credential)
                ?? throw new OperationFailure(FailureCode.InvalidArgument, "A credential is required.")
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(Provider(result.Provider));
    }

    private static async Task<Ok<BrowserAiProvider>> ChangeAiProvider(Guid providerConnectionId, BrowserAiProviderChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeAiProviderRequest
        {
            ProviderConnectionId = providerConnectionId, Name = request.Name, Settings = BrowserAiProviderMapping.Settings(request.Settings),
            Credential = BrowserAiProviderMapping.Credential(request.Credential), Enabled = request.Enabled,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(Provider(result.Provider));
    }

    private static async Task<Ok<BrowserAiProvider>> SetAiProviderPrices(Guid providerConnectionId, BrowserAiProviderPrices request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetAiProviderPricesRequest
        {
            ProviderConnectionId = providerConnectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            Prices = [.. (request.Prices ?? []).Select(model => new AiModelPrices
            {
                Model = model.Model, Tiers = [.. (model.Tiers ?? []).Select(tier => new AiModelPriceTier
                {
                    FromInputTokens = tier.FromInputTokens, InputPerMillion = tier.InputPerMillion, OutputPerMillion = tier.OutputPerMillion,
                    CacheReadPerMillion = tier.CacheReadPerMillion, CacheWritePerMillion = tier.CacheWritePerMillion, ReasoningPerMillion = tier.ReasoningPerMillion
                })]
            })]
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(Provider(result.Provider));
    }

    private static async Task<Ok<BrowserAiProvider>> SetAiProviderModelLimits(Guid providerConnectionId, BrowserAiProviderModelLimits request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetAiProviderModelLimitsRequest
        {
            ProviderConnectionId = providerConnectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            Limits = [.. (request.Limits ?? []).Select(model => new AiModelLimits
            {
                Model = model.Model, ContextWindow = model.ContextWindow, MaximumOutputTokens = model.MaximumOutputTokens, StructuredOutput = model.StructuredOutput
            })]
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(Provider(result.Provider));
    }

    private static async Task<Ok<BrowserAiProvider>> TestAiProvider(Guid providerConnectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new TestAiProviderRequest { ProviderConnectionId = providerConnectionId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(Provider(result.Provider));
    }

    private static async Task<NoContent> DeleteAiProvider(Guid providerConnectionId, BrowserAiExpectedRevision request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new DeleteAiProviderRequest
        {
            ProviderConnectionId = providerConnectionId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserAiManagedProfiles>> ManagedAiProfiles(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var authority = WebApiSecurity.Authority(context);
        var result = await gateway.InvokeAsync(new ListAiProfilesRequest(), authority, cancellationToken);
        var settings = await gateway.InvokeAsync(new GetAiSettingsRequest(), authority, cancellationToken);
        return TypedResults.Ok(new BrowserAiManagedProfiles
        {
            Profiles = [.. result.Profiles.Select(ManagedProfile)], SettingsRevision = BrowserMapping.Revision(settings.Revision)
        });
    }

    private static async Task<NoContent> SetAiDefaultProfile(BrowserAiDefaultProfileChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new SetAiDefaultProfileRequest
        {
            ProfileId = request.ProfileId, ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserAiClientAgents>> AiClientAgents(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetAiClientAgentsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiClientAgents
        {
            Api = new() { Enabled = result.Api.Enabled, ProfileId = result.Api.ProfileId },
            Mcp = new() { Enabled = result.Mcp.Enabled, ProfileId = result.Mcp.ProfileId }, Revision = BrowserMapping.Revision(result.Revision)
        });
    }

    private static async Task<Ok<BrowserAiClientAgents>> SetAiClientAgents(BrowserAiClientAgentsChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetAiClientAgentsRequest
        {
            Api = new() { Enabled = request.Api.Enabled, ProfileId = request.Api.ProfileId },
            Mcp = new() { Enabled = request.Mcp.Enabled, ProfileId = request.Mcp.ProfileId },
            ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiClientAgents { Api = request.Api, Mcp = request.Mcp, Revision = BrowserMapping.Revision(result.Revision) });
    }

    private static async Task<Ok<BrowserAiClientAgentStatus>> AiClientAgentStatus(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetAiClientAgentStatusRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiClientAgentStatus { Api = result.Api, Mcp = result.Mcp });
    }

    private static async Task<Ok<BrowserAiManagedProfile>> CreateAiProfile(BrowserAiProfileCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateAiProfileRequest
        {
            Name = request.Name, Availability = (AiProfileAvailability)request.Availability, GroupIds = request.GroupIds ?? [],
            Settings = ProfileSettings(request.Settings)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(ManagedProfile(result.Profile));
    }

    private static async Task<Ok<BrowserAiManagedProfile>> UpdateAiProfile(Guid profileId, BrowserAiProfileUpdate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new UpdateAiProfileRequest
        {
            ProfileId = profileId, Name = request.Name, Settings = ProfileSettings(request.Settings), Availability = (AiProfileAvailability)request.Availability,
            GroupIds = request.GroupIds ?? [], ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(ManagedProfile(result.Profile));
    }

    private static async Task<NoContent> DeleteAiProfile(Guid profileId, BrowserAiExpectedRevision request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new DeleteAiProfileRequest { ProfileId = profileId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserAiLimits>> AiLimits(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var limits = await ReadAiLimitsAsync(gateway, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(limits);
    }

    private static async Task<Ok<BrowserAiLimits>> SetAiLimits(BrowserAiLimitsChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var authority = WebApiSecurity.Authority(context);
        await gateway.InvokeAsync(new SetAiSpendingLimitsRequest
        {
            TenantMonthlyLimit = request.TenantMonthlyLimit,
            ActorMonthlyLimit = request.ActorMonthlyLimit,
            ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, authority, cancellationToken);
        var limits = await ReadAiLimitsAsync(gateway, authority, cancellationToken);
        return TypedResults.Ok(limits);
    }

    private static async Task<Ok<BrowserAiActorLimits>> AiActorLimits(string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListAiActorLimitsRequest { Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiActorLimits
        {
            Overrides = [.. result.Overrides.Select(x => new BrowserAiActorLimit
            {
                ActorId = x.ActorId, MonthlyLimit = x.MonthlyLimit, DisplayName = x.DisplayName, ServiceAccount = x.ServiceAccount
            })],
            NextCursor = result.NextCursor
        });
    }

    private static async Task<Ok<BrowserAiActorLimitResult>> AiActorLimit(Guid actorId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetAiActorLimitRequest { ActorId = actorId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiActorLimitResult { ActorId = result.ActorId, MonthlyLimit = result.MonthlyLimit });
    }

    private static async Task<Ok<BrowserAiActorLimitResult>> SetAiActorLimit(Guid actorId, BrowserAiActorLimitChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetAiActorLimitRequest { ActorId = actorId, MonthlyLimit = request.MonthlyLimit },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiActorLimitResult { ActorId = result.ActorId, MonthlyLimit = result.MonthlyLimit });
    }

    private static async Task<BrowserAiLimits> ReadAiLimitsAsync(IGateway gateway, InvocationAuthority authority, CancellationToken cancellationToken)
    {
        var settings = await gateway.InvokeAsync(new GetAiSettingsRequest(), authority, cancellationToken);
        var usage = await gateway.InvokeAsync(new GetAiTenantUsageRequest(), authority, cancellationToken);
        return new()
        {
            TenantMonthlyLimit = settings.TenantMonthlyLimit, ActorMonthlyLimit = settings.ActorMonthlyLimit, Revision = BrowserMapping.Revision(settings.Revision),
            MonthStart = usage.Tenant.MonthStart, ResetsAt = usage.Tenant.ResetsAt, TenantSpend = usage.Tenant.Amount
        };
    }

    private static AiProfileSettings ProfileSettings(BrowserAiProfileSettings settings)
    {
        if (settings is null) throw new OperationFailure(FailureCode.InvalidArgument, "Profile settings are required.");
        var defaults = new AiProfileSettings { ProviderConnectionId = settings.ProviderConnectionId, Model = settings.Model, Tools = settings.Tools };
        return defaults with
        {
            Description = settings.Description ?? "", SubagentModel = settings.SubagentModel, Instructions = settings.Instructions,
            ModelCallBudget = settings.ModelCallBudget ?? defaults.ModelCallBudget, ToolCallsPerResponse = settings.ToolCallsPerResponse ?? defaults.ToolCallsPerResponse,
            ScriptCallsPerRun = settings.ScriptCallsPerRun ?? defaults.ScriptCallsPerRun,
            OutputTokensPerCall = settings.OutputTokensPerCall ?? defaults.OutputTokensPerCall, RunDeadlineSeconds = settings.RunDeadlineSeconds ?? defaults.RunDeadlineSeconds,
            MaximumSubagentDepth = settings.MaximumSubagentDepth ?? defaults.MaximumSubagentDepth,
            MaximumSubagentFanOut = settings.MaximumSubagentFanOut ?? defaults.MaximumSubagentFanOut,
            ContextThresholdPercent = settings.ContextThresholdPercent ?? defaults.ContextThresholdPercent, CostCap = settings.CostCap
        };
    }

    private static BrowserAiManagedProfile ManagedProfile(AiProfileView profile) => new()
    {
        ProfileId = profile.ProfileId, Name = profile.Name, Availability = (BrowserAiProfileAvailability)profile.Availability,
        Groups = profile.Groups.Select(x => new BrowserAiProfileGroup { GroupId = x.GroupId, Name = x.Name }).ToArray(),
        Version = profile.Version, Revision = BrowserMapping.Revision(profile.Revision), IsDefault = profile.IsDefault,
        Settings = new()
        {
            Description = profile.Settings.Description, ProviderConnectionId = profile.Settings.ProviderConnectionId, Model = profile.Settings.Model,
            SubagentModel = profile.Settings.SubagentModel, Instructions = profile.Settings.Instructions, Tools = profile.Settings.Tools,
            ModelCallBudget = profile.Settings.ModelCallBudget, ToolCallsPerResponse = profile.Settings.ToolCallsPerResponse,
            ScriptCallsPerRun = profile.Settings.ScriptCallsPerRun,
            OutputTokensPerCall = profile.Settings.OutputTokensPerCall, RunDeadlineSeconds = profile.Settings.RunDeadlineSeconds,
            MaximumSubagentDepth = profile.Settings.MaximumSubagentDepth, MaximumSubagentFanOut = profile.Settings.MaximumSubagentFanOut,
            ContextThresholdPercent = profile.Settings.ContextThresholdPercent, CostCap = profile.Settings.CostCap
        }
    };

    private static BrowserAiProvider Provider(AiProviderConnectionView provider) => new()
    {
        ProviderConnectionId = provider.ProviderConnectionId, Name = provider.Name, Kind = (BrowserAiProviderKind)provider.Kind,
        Protocol = (BrowserAiProviderProtocol)provider.Protocol, Settings = BrowserAiProviderMapping.Settings(provider.Settings),
        CredentialType = (BrowserAiProviderCredentialType)provider.CredentialType,
        Enabled = provider.Enabled, Revision = BrowserMapping.Revision(provider.Revision),
        LastTest = provider.LastTest is { } test ? new() { TestedAt = test.TestedAt, Failure = (BrowserAiProviderTestFailure?)test.Failure } : null,
        Models = provider.Models, ModelsListedAt = provider.ModelsListedAt, ModelsTruncated = provider.ModelsTruncated,
        Prices = [.. provider.Prices.Select(model => new BrowserAiModelPrices
        {
            Model = model.Model, Tiers = [.. model.Tiers.Select(tier => new BrowserAiModelPriceTier
            {
                FromInputTokens = tier.FromInputTokens, InputPerMillion = tier.InputPerMillion, OutputPerMillion = tier.OutputPerMillion,
                CacheReadPerMillion = tier.CacheReadPerMillion, CacheWritePerMillion = tier.CacheWritePerMillion, ReasoningPerMillion = tier.ReasoningPerMillion
            })]
        })],
        Limits = [.. provider.Limits.Select(model => new BrowserAiModelLimits
        {
            Model = model.Model, ContextWindow = model.ContextWindow, MaximumOutputTokens = model.MaximumOutputTokens, StructuredOutput = model.StructuredOutput
        })]
    };
}
