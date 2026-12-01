using Corfedo.Troupe.Testing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Symbols;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Symbols;

internal static class SymbolLookupFixture
{
    public static async Task<CallFixture> CreateAsync(ReadEvents captured, ReadExecutionOptions? limits = null, bool observeSessions = false)
    {
        var fixture = await CallFixture.CreateAsync(TestOperations.Register, limits is null ? null : ProfileHost.Values(limits), builder =>
        {
            builder.ReplaceForTest<LookupCodeSymbolsHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<LookupCodeSymbolsHandler>(provider, captured.Events(provider))));
        }, observeSessions: observeSessions);
        fixture.First.OnLookup = fixture.Second.OnLookup = (input, _) => Task.FromResult(LookupReply(input));
        fixture.First.OnHydrate = fixture.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        return fixture;
    }

    public static SymbolLookupResponse LookupReply(SymbolLookupRequest input)
    {
        var pin = input.Builds.Pins()[0];
        return new() { Page = new() { Totals = Totals((pin.RepositoryId, 1)), Execution = new() { WorkUnits = 10 },
            Hits = { new SymbolLookupHit { Order = EngineOrderKeys.Declaration(10, new() { RepositoryId = pin.RepositoryId, FileOrdinal = 7 }, 2), Target = new()
                { File = new() { RepositoryId = pin.RepositoryId, FileOrdinal = 7 },
                    Range = new() { Start = 3, End = 8 }, SymbolOrdinal = 2 } } } } };

    }

    // Declaration totals with the given declarations per repository, all in C# files.
    public static DeclarationTotals Totals(params (ulong Repository, ulong Declarations)[] repositories)
    {
        var declarations = repositories.Aggregate(0UL, (sum, x) => sum + x.Declarations);
        var totals = new DeclarationTotals { Declarations = declarations,
            Repositories = { repositories.Where(x => x.Declarations != 0).OrderBy(x => x.Repository)
                .Select(x => new RepositoryDeclarations { RepositoryId = x.Repository, Declarations = x.Declarations }) } };
        if (declarations != 0) totals.Languages.Add(new LanguageDeclarations { Language = "csharp", Declarations = declarations });
        return totals;
    }

    public static HydrateResponse Hydrate(HydrateRequest input) => new()
    {
        Execution = new() { WorkUnits = 20, RetainedResults = (ulong)input.Targets.Count },
        Matches = { input.Targets.Select(reference => new HydratedMatch { Status = ReadStatus.Found, Target = reference.Clone(),
            Path = "src/Example.cs", Language = "csharp", Snippet = input.SnippetBytes >= 5 ? "class" : "",
            Symbol = new() { Ordinal = reference.SymbolOrdinal, Name = "Example", Kind = SymbolKind.Class, Range = reference.Range.Clone(),
                StartLine = 1, EndLine = 2, ParentOrdinal = 0 } }) }
    };
}
