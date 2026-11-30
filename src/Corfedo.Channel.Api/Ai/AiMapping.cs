using System.Text.Json;
using App = Corfedo.Contracts.Ai;
using Repositories = Corfedo.Contracts.Repositories;
using Search = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

/// <summary>Maps public AI requests to application operations and application results to public records, by name for shared enum labels.</summary>
internal static class AiMapping
{
    /// <summary>
    /// The named repositories and saved contexts of a message's sources and references, to resolve before the start; null when it names
    /// none.
    /// </summary>
    public static Repositories.ResolveRepositoriesRequest? Resolution(SendAiMessage request)
    {
        var (repositories, contexts, references) = (request.Sources?.Repositories ?? [], request.Sources?.Contexts ?? [], request.References ?? []);
        if (request.Sources is { Mode: AiSourceMode.All } && (repositories.Count > 0 || contexts.Count > 0)) throw ApiNumbers.Invalid();
        if (repositories.Count == 0 && contexts.Count == 0 && references.Count == 0) return null;
        return new()
        {
            Selection = [.. repositories.Select(ApiMapping.ToApplication)],
            Contexts = [.. contexts.Select(x => x is null ? throw ApiNumbers.Invalid() : new Repositories.SavedContextSelector { ContextId = x.ContextId, Name = x.Name })],
            Addresses = [.. references.Select(x => x switch
            {
                { Repository: { } name, RepositoryId: null } => new Search.RepositoryNameSelector { Name = name },
                { Repository: null, RepositoryId: { } id } => (Search.RepositorySelector)new Search.RepositoryIdSelector { RepositoryId = ApiNumbers.Int64(id) },
                _ => throw ApiNumbers.Invalid()
            })]
        };
    }

    /// <summary>The start of a message whose named repositories and saved contexts resolved as <paramref name="resolved"/> lists them.</summary>
    public static App.StartAgentRunRequest ToApplication(SendAiMessage request, Repositories.ResolveRepositoriesResponse? resolved) => new()
    {
        ConversationId = request.ConversationId, ClientMessageId = request.ClientMessageId, Text = request.Text,
        Sources = request.Sources is { } sources ? new()
        {
            Mode = Same<App.AiSourceMode>(sources.Mode), RepositoryIds = [.. (resolved?.Selection ?? []).Select(x => x.RepositoryId)],
            SavedContextIds = resolved?.ContextIds ?? []
        } : App.AiSourceRestriction.All,
        ContextReferences = [.. (request.References ?? []).Select((x, index) => Reference(x, resolved!.Addresses[index]))],
        Limits = request.Limits is { } limits ? new()
        {
            ModelCallBudget = limits.ModelCallBudget, DeadlineSeconds = limits.DeadlineSeconds, CostCap = limits.CostCap,
            MaximumSubagentDepth = limits.MaximumSubagentDepth, MaximumSubagentFanOut = limits.MaximumSubagentFanOut,
            ToolCallsPerResponse = limits.ToolCallsPerResponse, OutputTokensPerCall = limits.OutputTokensPerCall, ScriptCallsPerRun = limits.ScriptCallsPerRun
        } : null,
        Tools = request.Tools,
        ClientTools = [.. (request.ClientTools ?? []).Select(x => x is null ? throw ApiNumbers.Invalid()
            : new App.AiClientTool { Name = x.Name, Description = x.Description, ParametersSchema = x.Parameters.GetRawText() })],
        OutputSchema = request.OutputSchema?.GetRawText()
    };

    private static App.AiContextReference Reference(AiReference item, Repositories.ResolvedRepository repository) => new()
    {
        Kind = item.Kind switch
        {
            AiReferenceKind.Repository => App.AiContextReferenceKind.Repository, AiReferenceKind.File => App.AiContextReferenceKind.Source,
            _ => App.AiContextReferenceKind.Directory
        },
        RepositoryId = repository.RepositoryId, Revision = item.Revision, Path = item.Path, StartLine = item.Lines?.Start,
        EndLine = item.Lines?.End, Label = item.Label ?? item.Path ?? repository.Name
    };

    public static App.SubmitClientToolResultsRequest ToApplication(Guid conversation, SubmitAiToolResults request) => new()
    {
        ConversationId = conversation,
        Results = [.. (request.Results ?? throw ApiNumbers.Invalid()).Select(x => x switch
        {
            { Output: { } output, Error: null } => new App.AiClientToolResult { ToolInvocationId = x.CallId, Result = output.GetRawText() },
            { Output: null, Error: { } error } => new App.AiClientToolResult { ToolInvocationId = x.CallId, Result = error.GetRawText(), IsError = true },
            _ => throw ApiNumbers.Invalid()
        })]
    };

    public static IReadOnlyList<AiToolResultStatus> ToPublic(IReadOnlyList<App.AiClientToolResultOutcome> outcomes) =>
        [.. outcomes.Select(x => new AiToolResultStatus { CallId = x.ToolInvocationId, Outcome = Same<AiToolResultOutcome>(x.Outcome) })];

    public static AiRunStatus ToPublic(App.AiRunStatus status) => status == App.AiRunStatus.Terminal ? AiRunStatus.Ended : Same<AiRunStatus>(status);

    public static AiRunOutcome ToPublic(App.AiRunOutcome outcome) => Same<AiRunOutcome>(outcome);

    /// <summary>The answer as a JSON value: Markdown text as a string, or the validated value of an output schema.</summary>
    public static JsonElement? Answer(App.AiRunCompletion completion) => completion.Answer is not { } answer ? null
        : completion.Structured ? JsonElement.Parse(answer) : JsonSerializer.SerializeToElement(answer, ApiJson.Options);

    public static IReadOnlyDictionary<string, AiCitation> Citations(App.AiRunCompletion completion) =>
        completion.Citations.ToDictionary(x => x.Key, x => new AiCitation
        {
            Kind = x.Kind switch
            {
                App.AiContextReferenceKind.Repository => AiCitationKind.Repository, App.AiContextReferenceKind.Directory => AiCitationKind.Directory,
                App.AiContextReferenceKind.Finding => AiCitationKind.Finding, App.AiContextReferenceKind.Advisory => AiCitationKind.Advisory,
                _ => AiCitationKind.File
            },
            Repository = x.RepositoryId is { } repository ? new() { Id = ApiNumbers.Format(repository), Name = x.RepositoryName } : null,
            Revision = x.Revision, Path = x.Path, Advisory = x.AdvisoryId, Finding = x.FindingId is { } finding ? ApiNumbers.Format(finding) : null
        }, StringComparer.Ordinal);

    // Costs are kept in US dollars.
    public static AiUsage Usage(App.AiRunCompletion completion) => new()
    {
        InputTokens = ApiNumbers.Format(completion.Usage.InputTokens), OutputTokens = ApiNumbers.Format(completion.Usage.OutputTokens),
        CachedInputTokens = ApiNumbers.Format(completion.Usage.CachedInputTokens), ModelCalls = completion.Usage.ModelCalls,
        Cost = new()
        {
            Amount = completion.Usage.ReportedCost + completion.Usage.EstimatedCost, Currency = "USD", Reported = completion.Usage.ReportedCost,
            Estimated = completion.Usage.EstimatedCost
        }
    };

    public static AiToolCall Call(App.AgentRunOpenWait wait) => new()
    {
        CallId = wait.ToolInvocationId, Name = wait.Name!, Arguments = JsonElement.Parse(wait.Arguments!), Deadline = wait.Deadline
    };

    public static AiProfileList ToPublic(App.ListAvailableAiProfilesResponse response) => new()
    {
        Profiles = [.. response.Profiles.Select(x => new AiProfile
        {
            ProfileId = x.ProfileId, Name = x.Name, Description = x.Description, Model = x.Model, Default = x.IsDefault, Usable = x.Usable
        })]
    };

    public static AiConversationPage ToPublic(App.ListConversationsResponse response) => new()
    {
        Conversations = [.. response.Conversations.Select(x => new AiConversationSummary
        {
            ConversationId = x.ConversationId, Title = x.Title, CreatedAt = x.CreatedAt, LastActivityAt = x.LastActivityAt, Running = x.Running
        })],
        NextCursor = response.NextCursor
    };

    public static AiConversation ToPublic(App.GetConversationResponse response) => new()
    {
        ConversationId = response.Conversation.ConversationId, Title = response.Conversation.Title, CreatedAt = response.Conversation.CreatedAt,
        LastActivityAt = response.Conversation.LastActivityAt, Running = response.Conversation.Running, EarlierBeforeOrdinal = response.EarlierBeforeOrdinal,
        Messages = [.. response.Messages.Select(x => new AiConversationMessage
        {
            MessageId = x.MessageId, ClientMessageId = x.ClientMessageId, Ordinal = x.Ordinal, Text = x.Text, CreatedAt = x.CreatedAt, ProfileId = x.ProfileId,
            Runs = [.. x.Runs.Select(run => new AiConversationRun
            {
                RunId = run.RunId, CreatedAt = run.CreatedAt, CompletedAt = run.CompletedAt, Status = ToPublic(run.Status),
                Outcome = run.Outcome is { } outcome ? ToPublic(outcome) : null, FailureCategory = run.FailureCategory,
                Answer = run.Completion is { } completion ? Answer(completion) : null, Citations = run.Completion is { } cited ? Citations(cited) : null,
                Usage = run.Completion is { } used ? Usage(used) : null, Sequence = ApiNumbers.Format(run.LastEventSequence)
            })]
        })]
    };

    public static ApiSpendingLimit Limit(App.AiLimitExceeded limit) => new() { Scope = Same<ApiSpendingLimitScope>(limit.Scope), ResetsAt = limit.ResetsAt };

    // A public label and its application label have the same name.
    private static T Same<T>(Enum value) where T : struct, Enum => Enum.Parse<T>(value.ToString());
}
