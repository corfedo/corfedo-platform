using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Symbols;

namespace Corfedo.Features.Search.Execution;

public sealed class CompleteCodeHandler(CodeReads reads, ReadExecutionOptions limits, ReadAdmission admission,
    ReplicaSelector selector, SearchExecutor executor, SymbolLookup symbols, ICurrentActor caller)
    : IOperationHandler<CompleteCodeRequest, CompleteCodeResponse>
{
    public async ValueTask<CompleteCodeResponse> Handle(CompleteCodeRequest request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Field) || string.IsNullOrEmpty(request.Prefix)
            || Encoding.UTF8.GetByteCount(request.Prefix) > 120 || request.Limit is < 1 or > CodeReadLimits.MaximumPageSize)
            throw new OperationFailure(FailureCode.InvalidArgument, "Completion requires a filename, path or symbol prefix of 1–120 UTF-8 bytes and at most 1000 candidates.");
        var pattern = PrefixPattern(request.Prefix);
        var options = new CodeSearchOptions { PageSize = request.Limit, SnippetBytes = 0,
            DeadlineMilliseconds = request.DeadlineMilliseconds, MaximumWorkUnits = request.MaximumWorkUnits };

        if (request.Field == CodeCompletionField.Symbol)
        {
            var page = await symbols.ExecuteAsync(new() { Name = pattern, Match = SymbolNameMatch.Regex,
                CaseSensitive = request.CaseSensitive, Scope = request.Scope, Options = options }, ct);
            return new() { Status = page.Status, Suggestions = Distinct(page.Matches.Where(x => x.Status == CodeReadStatus.Found).Select(x => x.Symbol!.Name)),
                Execution = page.Execution, HasMore = page.HasMore, ScopeReduced = page.ScopeReduced, OutputTruncated = page.OutputTruncated };
        }
        using var budget = new ReadBudget(limits, request.DeadlineMilliseconds, request.MaximumWorkUnits, ct);
        var scope = SearchFlow.Freeze(request.Scope);
        var query = CodeQueryMapping.Map(new CodeRegex { Pattern = pattern, CaseMode = request.CaseSensitive ? CodeCaseMode.Yes : CodeCaseMode.No,
            Field = request.Field == CodeCompletionField.Path ? CodeQueryField.Path : CodeQueryField.Filename }, scope?.Directory);
        var effective = SearchFlow.EffectiveOptions(options with { ResultType = CodeResultType.Path }, limits);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var read = await reads.PrepareAsync(new() { Scope = scope }, budget.Token);
            // A scope that matches no authorized repository has nothing to complete.
            if (read.Repositories.Count == 0) return new() { Status = CodeSearchStatus.Complete };
            var plan = SearchExecutionGroups.Create(read, selector, budget, new TreeSearch(query, effective, scope));
            using var execution = await executor.ExecuteAsync(plan, read, CodeReadLimits.MaximumHitBytes, budget, place);
            read = await reads.ConfirmAsync(new() { Snapshot = execution.ConfirmationInput, AllowScopeReduction = true }, budget.Token);
            var merged = execution.Finish(read);
            var page = SearchCodeResult.Map(new() { Read = read, Page = merged }, plan);
            var paths = Distinct(page.Results.Cast<CodeFileSearchResult>().Select(x => x.Path));
            budget.Check();
            return new() { Status = page.Status, Paths = paths,
                Suggestions = request.Field == CodeCompletionField.Path ? paths : Distinct(paths.Select(x => x[(x.LastIndexOf('/') + 1)..])), Execution = page.Execution,
                HasMore = merged.Next is not null, ScopeReduced = page.ScopeReduced, OutputTruncated = page.OutputTruncated };
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    // Rust regex \A anchors the complete field. Escape only regex syntax; punctuation and whitespace remain literal UTF-8.
    internal static string PrefixPattern(string prefix)
    {
        var pattern = new StringBuilder("\\A");
        foreach (var character in prefix)
        {
            if ("\\.^$|?*+()[]{}".Contains(character, StringComparison.Ordinal)) pattern.Append('\\');
            pattern.Append(character);
        }
        return pattern.ToString();
    }
    private static string[] Distinct(IEnumerable<string> values) => values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
}
