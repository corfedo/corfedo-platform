using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Sending and retrying messages, the actor's profiles and usage, conversations, and provider and profile settings. Mutations pass the Web API antiforgery check.
    private static void MapConversations(RouteGroupBuilder secured)
    {
        var ai = secured.MapGroup("/ai");
        ai.MapPost("/runs", StartAgentRun).WithName("browserStartAgentRun");
        ai.MapPost("/runs/{runId:guid}/retry", RetryAgentRun).WithName("browserRetryAgentRun");
        ai.MapGet("/profiles", AvailableProfiles).WithName("browserAvailableAiProfiles");
        MapAiSettings(ai);
        ai.MapGet("/usage", ActorUsage).WithName("browserAiUsage");
        ai.MapGet("/conversations", Conversations).WithName("browserConversations");
        ai.MapGet("/conversations/{conversationId:guid}", Conversation).WithName("browserConversation");
        ai.MapPost("/conversations/{conversationId:guid}", RenameConversation).WithName("browserRenameConversation");
        ai.MapPost("/conversations/{conversationId:guid}/delete", DeleteConversation).WithName("browserDeleteConversation");
        ai.MapGet("/conversations/{conversationId:guid}/files", ConversationFiles).WithName("browserConversationFiles");
        ai.MapGet("/conversations/{conversationId:guid}/files/content", ConversationFileContent).WithName("browserConversationFileContent")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream");
    }

    private static async Task<Ok<BrowserAgentRunStarted>> StartAgentRun(BrowserAgentRunStart request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var sources = request.Sources is { } selected ? new AiSourceRestriction
        {
            Mode = (AiSourceMode)selected.Mode, RepositoryIds = [.. selected.RepositoryIds.Select(BrowserMapping.Revision)], SavedContextIds = selected.SavedContextIds
        } : AiSourceRestriction.All;
        var result = await gateway.InvokeAsync(new StartAgentRunRequest
        {
            ConversationId = request.ConversationId, ClientMessageId = request.ClientMessageId, Text = request.Text, ProfileId = request.ProfileId,
            Sources = sources, ContextReferences = [.. request.ContextReferences.Select(ContextReference)]
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAgentRunStarted
        {
            Outcome = (BrowserAgentRunStartOutcome)result.Outcome, ConversationId = result.ConversationId, MessageId = result.MessageId, RunId = result.RunId,
            Limit = Limit(result.Limit)
        });
    }

    private static async Task<Ok<BrowserAgentRunStarted>> RetryAgentRun(Guid runId, BrowserAgentRunRetry request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RetryAgentRunRequest { RunId = runId, ProfileId = request.ProfileId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAgentRunStarted { Outcome = (BrowserAgentRunStartOutcome)result.Outcome, RunId = result.RunId, Limit = Limit(result.Limit) });
    }

    private static async Task<Ok<BrowserAiProfiles>> AvailableProfiles(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListAvailableAiProfilesRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiProfiles
        {
            Profiles = [.. result.Profiles.Select(x => new BrowserAiProfile
            {
                ProfileId = x.ProfileId, Name = x.Name, Version = x.Version, Description = x.Description, Model = x.Model, Tools = x.Tools,
                IsDefault = x.IsDefault, Usable = x.Usable
            })]
        });
    }

    private static async Task<Ok<BrowserAiUsage>> ActorUsage(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetAiActorUsageRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAiUsage
        {
            MonthStart = result.Actor.MonthStart, ResetsAt = result.Actor.ResetsAt, Amount = result.Actor.Amount, Limit = result.Actor.Limit,
            TenantLimitReached = result.TenantLimitReached
        });
    }

    private static async Task<Ok<BrowserConversationPage>> Conversations([FromQuery(Name = "q")] string? query, BrowserConversationSourceFilter? source,
        string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListConversationsRequest
        {
            Query = query, Source = BrowserSearchMapping.Input<AiConversationSourceFilter>(source ?? BrowserConversationSourceFilter.Web), Cursor = cursor,
            Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserConversationPage { Conversations = [.. page.Conversations.Select(ConversationSummary)], NextCursor = page.NextCursor });
    }

    private static async Task<Ok<BrowserConversation>> Conversation(Guid conversationId, int? before, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetConversationRequest { ConversationId = conversationId, BeforeOrdinal = before, Limit = limit ?? 20 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserConversation
        {
            Conversation = ConversationSummary(result.Conversation), EarlierBeforeOrdinal = result.EarlierBeforeOrdinal,
            Messages = [.. result.Messages.Select(x => new BrowserConversationMessage
            {
                MessageId = x.MessageId, ClientMessageId = x.ClientMessageId, Ordinal = x.Ordinal, Text = x.Text, CreatedAt = x.CreatedAt, ProfileId = x.ProfileId,
                ProfileVersion = x.ProfileVersion, ProfileName = x.ProfileName,
                Sources = new()
                {
                    Mode = (BrowserAiSourceMode)x.Sources.Mode,
                    Repositories = [.. x.Sources.Repositories.Select(r => new BrowserSelectedRepository { RepositoryId = BrowserMapping.Revision(r.RepositoryId), Name = r.Name })],
                    SavedContexts = [.. x.Sources.SavedContexts.Select(c => new BrowserSelectedContext { ContextId = c.ContextId, Name = c.Name })]
                },
                ContextReferences = [.. x.ContextReferences.Select(ContextReference)],
                Runs = [.. x.Runs.Select(ConversationRun)]
            })]
        });
    }

    private static async Task<Ok<BrowserConversationRenamed>> RenameConversation(Guid conversationId, BrowserConversationRename request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RenameConversationRequest
        {
            ConversationId = conversationId, Title = request.Title, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserConversationRenamed { Revision = BrowserMapping.Revision(result.Revision) });
    }

    private static async Task<Ok<BrowserConversationDeleted>> DeleteConversation(Guid conversationId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DeleteConversationRequest { ConversationId = conversationId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(new BrowserConversationDeleted { RunCancellation = (BrowserCancelAgentRunOutcome?)result.RunCancellation });
    }

    private static async Task<Ok<BrowserConversationFiles>> ConversationFiles(Guid conversationId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListAiConversationFilesRequest { ConversationId = conversationId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(new BrowserConversationFiles
        {
            Files = [.. result.Files.Select(x => new BrowserConversationFile
            {
                Path = x.Path,
                Versions = [.. x.Versions.Select(v => new BrowserConversationFileVersion
                {
                    Version = v.Version, MediaType = v.MediaType, Size = v.Size, LineCount = v.LineCount, WrittenAt = v.WrittenAt, RunId = v.RunId,
                    MessageOrdinal = v.MessageOrdinal
                })]
            })]
        });
    }

    // A version's bytes as a download: an attachment the browser neither sniffs nor renders with the page's privileges. The first chunk is
    // read before the response starts, so a missing file is an ordinary failure response.
    private static async Task<IResult> ConversationFileContent(Guid conversationId, string path, int version, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var chunks = gateway.StreamAsync(new ReadAiConversationFileRequest { ConversationId = conversationId, Path = path, Version = version },
            WebApiSecurity.Authority(context), cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            if (!await chunks.MoveNextAsync()) throw new OperationFailure(FailureCode.NotFound, "The file version does not exist.");
        }
        catch { await chunks.DisposeAsync(); throw; }
        context.Response.RegisterForDisposeAsync(chunks);
        var first = chunks.Current;
        context.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = path[(path.LastIndexOf('/') + 1)..] }.ToString();
        context.Response.ContentLength = first.Size;
        context.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        return Results.Stream(async body =>
        {
            await body.WriteAsync(first.Data, cancellationToken);
            while (await chunks.MoveNextAsync()) await body.WriteAsync(chunks.Current.Data, cancellationToken);
        }, first.MediaType ?? "application/octet-stream");
    }

    private static BrowserAiLimit? Limit(AiLimitExceeded? limit) =>
        limit is null ? null : new() { Scope = (BrowserAiLimitScope)limit.Scope, ResetsAt = limit.ResetsAt };

    private static AiContextReference ContextReference(BrowserAiContextReference x) => new()
    {
        Kind = BrowserSearchMapping.Input<AiContextReferenceKind>(x.Kind), RepositoryId = x.RepositoryId is { } repository ? BrowserMapping.Revision(repository) : null,
        Revision = x.Revision, Path = x.Path, StartLine = x.StartLine, EndLine = x.EndLine, SymbolOrdinal = x.SymbolOrdinal, Label = x.Label, Text = x.Text,
        MessageId = x.MessageId, RunId = x.RunId, Title = x.Title,
        CaseSensitive = x.CaseSensitive,
        FindingId = x.FindingId is { } finding ? BrowserMapping.Revision(finding) : null, AdvisoryId = x.AdvisoryId,
        Ecosystem = x.Ecosystem is { } ecosystem ? BrowserDependencyMapping.Ecosystem(ecosystem) : null, PackageName = x.PackageName, Version = x.Version
    };

    private static BrowserAiContextReference ContextReference(AiContextReference x) => new()
    {
        Kind = BrowserSearchMapping.As<BrowserAiReferenceKind>(x.Kind), RepositoryId = x.RepositoryId is { } repository ? BrowserMapping.Revision(repository) : null,
        Revision = x.Revision, Path = x.Path, StartLine = x.StartLine, EndLine = x.EndLine, SymbolOrdinal = x.SymbolOrdinal, Label = x.Label, Text = x.Text,
        MessageId = x.MessageId, RunId = x.RunId, Title = x.Title,
        CaseSensitive = x.CaseSensitive,
        FindingId = x.FindingId is { } finding ? BrowserMapping.Revision(finding) : null, AdvisoryId = x.AdvisoryId,
        Ecosystem = x.Ecosystem is { } ecosystem ? BrowserSearchMapping.As<BrowserDependencyEcosystem>(ecosystem) : null, PackageName = x.PackageName,
        Version = x.Version
    };

    private static BrowserConversationSummary ConversationSummary(AiConversationSummary x) => new()
    {
        ConversationId = x.ConversationId, Title = x.Title, CreatedAt = x.CreatedAt, LastActivityAt = x.LastActivityAt, Running = x.Running,
        Revision = BrowserMapping.Revision(x.Revision), Source = BrowserSearchMapping.As<BrowserConversationSource>(x.Source)
    };

    private static BrowserRunEvidence RunEvidence(AiRunEvidence x) => new()
    {
        Key = x.Key, Kind = BrowserSearchMapping.As<BrowserAiReferenceKind>(x.Kind), RepositoryId = x.RepositoryId is { } repository ? BrowserMapping.Revision(repository) : null,
        RepositoryName = x.RepositoryName, Revision = x.Revision, Path = x.Path, AdvisoryId = x.AdvisoryId,
        FindingId = x.FindingId is { } finding ? BrowserMapping.Revision(finding) : null, LineCount = x.LineCount,
        Occurrences = [.. x.Occurrences.Select(o => new BrowserEvidenceOccurrence { ToolInvocationId = o.ToolInvocationId, Rank = o.Rank, Lines = [.. o.Lines.Select(Lines)] })],
        Cited = x.Cited, CitedLines = [.. x.CitedLines.Select(Lines)]
    };

    private static BrowserLineRange Lines(AiLineRange x) => new() { Start = (uint)x.Start, End = (uint)x.End };

    private static BrowserConversationRun ConversationRun(AiConversationRun x) => new()
    {
        RunId = x.RunId, CreatedAt = x.CreatedAt, CompletedAt = x.CompletedAt, Status = (BrowserAgentRunStatus)x.Status, Outcome = (BrowserAgentRunOutcome?)x.Outcome,
        FailureCategory = x.FailureCategory, LastEventSequence = x.LastEventSequence, Answer = x.Answer, ProfileId = x.ProfileId, ProfileName = x.ProfileName,
        Evidence = [.. x.Evidence.Select(e => new BrowserConversationEvidence
        {
            Key = e.Key, Kind = BrowserSearchMapping.As<BrowserAiReferenceKind>(e.Kind), RepositoryId = e.RepositoryId is { } repository ? BrowserMapping.Revision(repository) : null,
            RepositoryName = e.RepositoryName, Revision = e.Revision, Path = e.Path, AdvisoryId = e.AdvisoryId,
            FindingId = e.FindingId is { } finding ? BrowserMapping.Revision(finding) : null
        })],
        Tools = [.. x.Tools.Select(RunTool)],
        Steps = [.. x.Steps.Select(s => new BrowserRunStepText { StepNumber = s.StepNumber, Text = s.Text })],
        Artifacts = [.. x.Artifacts.Select(a => new BrowserRunArtifact
        {
            ArtifactId = a.ArtifactId, Name = a.Name, Path = a.Path, Version = a.Version, MediaType = a.MediaType, Size = a.Size
        })]
    };

    private static BrowserRunTool RunTool(AiRunTool x) => new()
    {
        ToolInvocationId = x.ToolInvocationId, Name = x.Name, Kind = (BrowserRunToolKind)x.Kind, State = (BrowserRunToolState)x.State, ErrorCode = x.ErrorCode,
        ResultCount = x.ResultCount, StartedAt = x.StartedAt, CompletedAt = x.CompletedAt, Subagent = x.Subagent, Arguments = x.Arguments, StepNumber = x.StepNumber
    };
}
