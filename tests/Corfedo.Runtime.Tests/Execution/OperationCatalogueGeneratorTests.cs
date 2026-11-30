using System.Collections.Immutable;
using Corfedo.Contracts.Execution;
using Corfedo.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Corfedo.Runtime.Tests.Execution;

[Trait("Category", "Unit")]
public sealed class OperationCatalogueGeneratorTests
{
    private const string Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Corfedo.Contracts.Authorization;
        using Corfedo.Contracts.Execution;
        namespace Snippet;
        """;

    private const string Handlers = """
        public sealed record PingResponse;
        public sealed class PingHandler : IOperationHandler<PingRequest, PingResponse>
        { public ValueTask<PingResponse> Handle(PingRequest operation, CancellationToken ct) => new(new PingResponse()); }
        """;

    [Fact]
    public void A_valid_operation_has_no_diagnostics()
    {
        Assert.Empty(Diagnostics("""
            [Operation("test.ping", PlatformRole.Gateway)]
            [Expose(PlatformRole.Api)]
            [RequiresRepository(RepositoryPermissions.CodeRead)]
            public sealed record PingRequest : IOperation<PingResponse> { [RepositoryTarget] public long RepositoryId { get; init; } }
            """ + Handlers));
        Assert.Empty(Diagnostics("""
            [Operation("test.ping", PlatformRole.AiApi)]
            [Expose(PlatformRole.Web, PlatformRole.Integrations)]
            [RequiresTenant(TenantPermissions.AiInvoke)]
            public sealed record PingRequest : IOperation<PingResponse>;
            """ + Handlers));
        Assert.Empty(Diagnostics("""
            [Operation("test.ping", PlatformRole.Operator)]
            public sealed record PingRequest : IInstallationOperation<PingResponse>;
            """ + Handlers));
        Assert.Empty(Diagnostics("""
            [Operation("test.ping", PlatformRole.Worker)]
            public sealed record PingRequest : ITenantSystemOperation<PingResponse> { public System.Guid TenantId { get; init; } }
            """ + Handlers));
    }

    [Theory]
    [InlineData("CFD001", """
        [Operation("test.ping", PlatformRole.Gateway)]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD002", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresTenant(TenantPermissions.MembersRead)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD003", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresRepository(RepositoryPermissions.CodeRead)]
        public sealed record PingRequest : IOperation<PingResponse> { [RepositoryTarget] public int RepositoryId { get; init; } }
        """ + Handlers)]
    [InlineData("CFD003", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresTenant(TenantPermissions.MembersRead)]
        public sealed record PingRequest : IOperation<PingResponse> { [RepositoryTarget] public long RepositoryId { get; init; } }
        """ + Handlers)]
    [InlineData("CFD004", """
        [Operation("test.ping", PlatformRole.Control)]
        [Expose(PlatformRole.Api)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD004", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [Expose(PlatformRole.Api)]
        [RequiresActor]
        public sealed record PingRequest : IOperationStep<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD004", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [Expose]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD004", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [Expose(PlatformRole.Web, (PlatformRole)42)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD005", """
        [Operation("test.ping", PlatformRole.Control)]
        [RequiresActor]
        public sealed record PingRequest : ISystemOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD006", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresActor]
        public sealed record Pong : IOperation<PingResponse>;
        public sealed class PongHandler : IOperationHandler<Pong, PingResponse>
        { public ValueTask<PingResponse> Handle(Pong operation, CancellationToken ct) => new(new PingResponse()); }
        """ + Handlers)]
    [InlineData("CFD007", """
        [Operation("Test.Ping", PlatformRole.Gateway)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD008", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [Expose(PlatformRole.Api)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResult>;
        public sealed record PingResult;
        public sealed class PingHandler : IOperationHandler<PingRequest, PingResult>
        { public ValueTask<PingResult> Handle(PingRequest operation, CancellationToken ct) => new(new PingResult()); }
        """)]
    [InlineData("CFD009", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [Expose(PlatformRole.Api)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        public readonly record struct PingResponse;
        public sealed class PingHandler : IOperationHandler<PingRequest, PingResponse>
        { public ValueTask<PingResponse> Handle(PingRequest operation, CancellationToken ct) => new(new PingResponse()); }
        """)]
    [InlineData("CFD010", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        public sealed record PingResponse;
        """)]
    [InlineData("CFD010", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        public sealed class SecondHandler : IOperationHandler<PingRequest, PingResponse>
        { public ValueTask<PingResponse> Handle(PingRequest operation, CancellationToken ct) => new(new PingResponse()); }
        """ + Handlers)]
    [InlineData("CFD011", """
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD012", """
        [Operation("test.ping", PlatformRole.Gateway)]
        [RequiresActor]
        public sealed record PingRequest;
        """)]
    [InlineData("CFD014", """
        [Operation("test.ping", PlatformRole.Operator)]
        [RequiresActor]
        public sealed record PingRequest : IOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD015", """
        [Operation("test.ping", PlatformRole.Worker)]
        public sealed record PingRequest : ISystemOperation<PingResponse>;
        """ + Handlers)]
    [InlineData("CFD015", """
        [Operation("test.ping", PlatformRole.Worker)]
        public sealed record PingRequest : ITenantSystemOperation<PingResponse>, IInstallationOperation<PingResponse> { public System.Guid TenantId { get; init; } }
        """ + Handlers)]
    public void Each_rule_reports_its_diagnostic(string id, string source)
    {
        var diagnostics = Diagnostics(source);
        Assert.Contains(diagnostics, x => x.Id == id);
        Assert.All(diagnostics, x => Assert.Equal(DiagnosticSeverity.Error, x.Severity));
    }

    // The catalogue of a host covers referenced Corfedo assemblies, whose internal handlers it cannot call.
    [Fact]
    public void An_inaccessible_handler_reports_CFD013()
    {
        var referenced = Compile("Corfedo.Referenced", """
            [Operation("test.ping", PlatformRole.Gateway)]
            [RequiresActor]
            public sealed record PingRequest : IOperation<PingResponse>;
            public sealed record PingResponse;
            internal sealed class PingHandler : IOperationHandler<PingRequest, PingResponse>
            { public ValueTask<PingResponse> Handle(PingRequest operation, CancellationToken ct) => new(new PingResponse()); }
            """, References);
        var diagnostics = Diagnostics("public sealed class Host;", referenced.ToMetadataReference(), inSource: false);
        Assert.Contains(diagnostics, x => x.Id == "CFD013" && x.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("PingHandler", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, x => x.Id == "CS8785");
    }

    // Event message names are stable identifiers, unique across the platform assemblies.
    [Theory]
    [InlineData("CFD040", """
        [Message("Test.Pinged")] public sealed record Pinged;
        """)]
    [InlineData("CFD041", """
        [Message("test.pinged")] public sealed record Pinged;
        [Message("test.pinged")] public sealed record AlsoPinged;
        """)]
    public void Message_names_are_checked(string id, string source) =>
        Assert.Contains(Run(Compile("Corfedo.Snippet", source, References)), x => x.Id == id);

    // Presence checks and the contract snapshot reach only platform assemblies, so a contract type declared elsewhere is reported.
    [Fact]
    public void A_message_reaching_a_type_outside_the_platform_assemblies_reports_CFD042()
    {
        var foreign = Compile("ThirdParty", "public sealed record Detail { public int Value { get; init; } }", References);
        var diagnostics = Run(Compile("Corfedo.Snippet", """
            [Message("test.pinged")] public sealed record Pinged { public Detail? Detail { get; init; } public System.Collections.Generic.List<Pinged> Items { get; init; } = []; }
            """, References.Append(foreign.ToMetadataReference())));
        var reported = Assert.Single(diagnostics, x => x.Id == "CFD042");
        Assert.Contains("Snippet.Detail", reported.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    // A subscription is a static readonly definition of a [Message] event of Corfedo.Contracts, keyed by the area that declares it.
    [Theory]
    [InlineData("CFD043", """
        [Subscription("fleet")] public static readonly JobDefinition<RepositoryDeletionRequested> Deleted = EventSubscriptions.Define<RepositoryDeletionRequested>("fleet");
        """)]
    [InlineData("CFD044", """
        [Subscription("search")] public static readonly JobDefinition<RepositoryDeletionRequested> Deleted = EventSubscriptions.Define<RepositoryDeletionRequested>("search");
        [Subscription("search")] public static readonly JobDefinition<RepositoryDeletionRequested> AlsoDeleted = EventSubscriptions.Define<RepositoryDeletionRequested>("search");
        """)]
    [InlineData("CFD045", """
        [Subscription("search")] public static readonly JobDefinition<Local> Local = EventSubscriptions.Define<Local>("search");
        """)]
    [InlineData("CFD046", """
        [Subscription("search")] public static JobDefinition<RepositoryDeletionRequested> Deleted = EventSubscriptions.Define<RepositoryDeletionRequested>("search");
        """)]
    [InlineData("CFD046", """
        [Subscription("search")] public static readonly JobDefinition Deleted = EventSubscriptions.Define<RepositoryDeletionRequested>("search");
        """)]
    public void Subscription_declarations_are_checked(string id, string fields)
    {
        var (diagnostics, _) = RunSubscriptions(fields);
        Assert.Contains(diagnostics, x => x.Id == id);
    }

    // The list references each declared definition under the key of its attribute's area and its topic's message name.
    [Fact]
    public void The_subscription_list_references_each_declared_definition_under_its_key()
    {
        var (diagnostics, sources) = RunSubscriptions("""
            [Subscription("search")] public static readonly JobDefinition<RepositoryDeletionRequested> Deleted = EventSubscriptions.Define<RepositoryDeletionRequested>("search");
            """);
        Assert.DoesNotContain(diagnostics, x => x.Id is "CFD043" or "CFD044" or "CFD045" or "CFD046");
        Assert.Contains("""EventSubscription.Of(global::Corfedo.Features.Search.Subscriptions.Deleted, "events.search.catalog.repository_deletion_requested")""",
            sources["Subscriptions.g.cs"], StringComparison.Ordinal);
    }

    // Subscription fields of the Search area of Corfedo.Features, which subscribes to nothing itself, run through the generator: its diagnostics and generated sources.
    private static (ImmutableArray<Diagnostic> Diagnostics, Dictionary<string, string> Sources) RunSubscriptions(string fields)
    {
        var compilation = CSharpCompilation.Create("Corfedo.Features", [CSharpSyntaxTree.ParseText($$"""
            using Corfedo.Contracts.Repositories;
            using Corfedo.Runtime.Scheduling.Events;
            using Corfedo.Work;
            namespace Corfedo.Features.Search;
            public sealed record Local : Corfedo.Contracts.Execution.IEvent { public System.Guid TenantId { get; init; } }
            public static class Subscriptions
            {
            {{fields}}
            }
            """)], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error));
        var driver = CSharpGeneratorDriver.Create(new OperationCatalogueGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        var sources = driver.GetRunResult().GeneratedTrees.ToDictionary(x => Path.GetFileName(x.FilePath), x => x.ToString());
        return ([.. diagnostics.Where(x => x.Location.IsInSource)], sources);
    }

    private static readonly MetadataReference[] References = [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)),
        MetadataReference.CreateFromFile(typeof(OperationAttribute).Assembly.Location)];

    private static CSharpCompilation Compile(string name, string source, IEnumerable<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(Usings + "\n" + source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error));
        return compilation;
    }

    private static ImmutableArray<Diagnostic> Run(CSharpCompilation compilation)
    {
        CSharpGeneratorDriver.Create(new OperationCatalogueGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        return [.. diagnostics.Where(x => x.Location.IsInSource)];
    }

    private static ImmutableArray<Diagnostic> Diagnostics(string source, MetadataReference? referenced = null, bool inSource = true)
    {
        var compilation = Compile("Corfedo.Snippet", source, referenced is null ? References : References.Append(referenced));
        CSharpGeneratorDriver.Create(new OperationCatalogueGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        // Operations of the referenced contracts have their handlers elsewhere; only the snippet's diagnostics are relevant.
        return [.. diagnostics.Where(x => !inSource || x.Location.IsInSource)];
    }
}
