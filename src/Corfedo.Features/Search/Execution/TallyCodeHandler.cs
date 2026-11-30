using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Runtime.Changes;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// The tally of a search's text in its own admission lane. The text is parsed, and its scope resolved, pinned and grouped, as for the
/// search; the engine's Tally runs over the groups (<see cref="SearchTally"/>) and the steps' counts add up. Access is confirmed after
/// the steps: a repository that lost access is in no count, and a group that held one keeps no language counts, which cannot be told
/// apart by repository. The confirmation also reports the replica of each group's last validated step as succeeded. type:path and
/// select:repo count the files their search lists; type:symbol and type:repo have no tally. It has no continuation.
/// </summary>
public sealed class TallyCodeHandler(CodeReads reads, ReadExecutionOptions limits, TallyAdmission admission, ReplicaSelector selector,
    SearchTally tally, ChangeFeedClock clock, ICurrentActor caller) : IOperationHandler<TallyCodeRequest, TallyCodeResponse>
{
    public async ValueTask<TallyCodeResponse> Handle(TallyCodeRequest request, CancellationToken ct)
    {
        var scope = SearchFlow.Freeze(request.Scope);
        var parsed = CodeQueryParser.Parse(request.Query ?? "");
        if (parsed.ResultType is CodeResultType.Symbol or CodeResultType.Repository)
            throw new OperationFailure(FailureCode.InvalidArgument, "A tally counts files, which type:symbol and type:repo searches do not return.");
        var query = CodeQueryMapping.Map(parsed.Query, scope?.Directory);
        var maxFileBytes = SearchFlow.EffectiveOptions(new(), limits).MaxFileBytes;
        // timeout: in the text sets the deadline, as for the search.
        using var budget = new ReadBudget(limits, parsed.Options.DeadlineMilliseconds(null), null, ct);
        budget.Check();
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            clock.RequireFresh();
            var original = await reads.PrepareAsync(new PrepareCodeRead { Scope = scope, Qualifiers = parsed.Scope }, budget.Token);
            if (original.Repositories.Count == 0) return new() { Complete = true };
            var groups = SearchExecutionGroups.Groups(original, selector, budget);
            var progress = await tally.ExecuteAsync(groups, original, query, maxFileBytes, budget, place);
            try
            {
                // The steps end at the operation's deadline; the confirmation follows within the invocation's lifetime.
                var confirmed = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = original, AllowScopeReduction = true }, ct);
                foreach (var group in progress) group.Confirm(confirmed);
                return Result(progress, confirmed);
            }
            finally
            {
                foreach (var group in progress) group.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    internal static TallyCodeResponse Result(IReadOnlyList<TallyGroupProgress> groups, PreparedCodeRead confirmed)
    {
        // Every group's steps name the same texts for one query; groups that disagree make the tally inconsistent.
        var unsearched = groups.Select(g => g.UnsearchedTexts).OfType<IReadOnlyList<string>>().ToArray();
        if (unsearched.Any(x => !x.SequenceEqual(unsearched[0], StringComparer.Ordinal)))
            throw new OperationFailure(FailureCode.Unavailable, "The engine returned inconsistent tally data.");
        var allowed = confirmed.Repositories.Select(x => x.RepositoryId).ToHashSet();
        var members = groups.SelectMany(g => g.Group.Builds.Select(b => (b.RepositoryId, Group: g))).ToDictionary(x => x.RepositoryId, x => x.Group);
        var names = confirmed.Names();
        var languages = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var group in groups.Where(g => g.Group.Builds.All(b => allowed.Contains(b.RepositoryId))))
            foreach (var (language, files) in group.Languages) languages[language] = checked(languages.GetValueOrDefault(language) + files);
        var repositories = groups.SelectMany(g => g.Repositories).Select(x => (Id: checked((long)x.Key), Files: x.Value))
            .Where(x => allowed.Contains(x.Id)).ToArray();
        // A group that stopped counted its repositories up to the one its last step stopped in, which is partly counted; the ones after
        // it, and all of a group without a step, were not searched.
        var notSearched = confirmed.Repositories
            .Where(r => !members.TryGetValue(r.RepositoryId, out var group) || !group.Complete && (ulong)r.RepositoryId > group.Reached)
            .Select(r => new CodeTallyGap { RepositoryId = r.RepositoryId, Repository = names[r.RepositoryId],
                Failure = members.TryGetValue(r.RepositoryId, out var group) ? (SearchCoverageFailure)group.Failure
                    : r.BuildId is null ? SearchCoverageFailure.NotIndexed : SearchCoverageFailure.Unavailable })
            .OrderBy(x => x.RepositoryId).ToArray();
        return new()
        {
            Files = repositories.Aggregate(0UL, (sum, x) => checked(sum + x.Files)),
            Repositories = repositories.OrderByDescending(x => x.Files).ThenBy(x => x.Id)
                .Select(x => new CodeTallyRepository { RepositoryId = x.Id, Repository = names[x.Id], Files = x.Files }).ToArray(),
            Languages = languages.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new CodeTallyLanguage { Language = x.Key, Files = x.Value }).ToArray(),
            Complete = !confirmed.ScopeReduced && notSearched.Length == 0 && groups.All(g => g.Complete && !g.Gap),
            NotSearched = notSearched,
            UnsearchedTexts = unsearched.FirstOrDefault() ?? []
        };
    }
}
