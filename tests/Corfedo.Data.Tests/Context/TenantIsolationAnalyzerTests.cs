using System.Collections.Immutable;
using Corfedo.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Context;

// The analyzer runs on snippets compiled against EF Core and a context with the members of CorfedoDbContext that the rules name.
[Trait("Category", "Unit")]
public sealed class TenantIsolationAnalyzerTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Corfedo.Data.Context;
        """;

    // The bypass methods as the context declares them; CompileAcrossTenants builds its query with the expression API.
    private const string Context = """
        namespace Corfedo.Data.Context
        {
            public sealed class Row { public Guid Id { get; set; } }
            public static class Filters { public const string TenantIsolation = "TenantIsolation"; public const string SoftDeletion = "SoftDeletion"; }
            public partial class CorfedoDbContext : DbContext
            {
                public DbSet<Row> Rows => Set<Row>();
                public IQueryable<T> AcrossTenants<T>(IQueryable<T> source) where T : class => source.IgnoreQueryFilters([Filters.TenantIsolation]);
                public IQueryable<T> InScope<T>(IQueryable<T> source) where T : class => source.IgnoreQueryFilters([Filters.TenantIsolation]);
                public IQueryable<Row> RowsInScope() => InScope(Rows);
                public static Func<CorfedoDbContext, TArgument, CancellationToken, Task<TResult?>> CompileAcrossTenants<TArgument, TResult>(
                    Expression<Func<CorfedoDbContext, TArgument, IQueryable<TResult>>> query) where TResult : class
                {
                    var cancellation = Expression.Parameter(typeof(CancellationToken), "cancellationToken");
                    var across = Expression.Call(typeof(EntityFrameworkQueryableExtensions), nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters),
                        [typeof(TResult)], query.Body, Expression.Constant(new[] { Filters.TenantIsolation }, typeof(IReadOnlyCollection<string>)));
                    var single = Expression.Call(typeof(Queryable), nameof(Queryable.SingleOrDefault), [typeof(TResult)], across);
                    return EF.CompileAsyncQuery(Expression.Lambda<Func<CorfedoDbContext, TArgument, CancellationToken, TResult?>>(
                        single, query.Parameters[0], query.Parameters[1], cancellation));
                }
            }
        }
        """;

    [Fact]
    public void The_bypass_methods_of_the_context_and_its_expression_built_query_are_allowed() => Assert.Empty(Diagnostics(""));

    [Theory]
    [InlineData("db.Rows.IgnoreQueryFilters()")]
    [InlineData("db.Rows.IgnoreQueryFilters(names)")]
    [InlineData("db.Rows.IgnoreQueryFilters([Filters.TenantIsolation])")]
    [InlineData("db.Rows.IgnoreQueryFilters(new[] { Filters.SoftDeletion, \"TenantIsolation\" })")]
    public void Ignoring_every_filter_a_variable_list_or_the_tenant_filter_is_a_bypass(string query) =>
        Assert.Equal(["CFD016"], Diagnostics($$"""
            public static class Queries
            {
                public static IQueryable<Row> Read(CorfedoDbContext db, string[] names) => {{query}};
            }
            """));

    [Theory]
    [InlineData("db.Rows.IgnoreQueryFilters([Filters.SoftDeletion])")]
    [InlineData("db.Rows.IgnoreQueryFilters(new[] { Filters.SoftDeletion, \"ActorPrivacy\" })")]
    [InlineData("db.AcrossTenants(db.Rows)")]
    [InlineData("db.InScope(db.Rows).Where(x => x.Id != Guid.Empty)")]
    [InlineData("db.RowsInScope()")]
    public void Constant_lists_without_the_tenant_filter_and_the_bypass_methods_are_allowed(string query) =>
        Assert.Empty(Diagnostics($$"""
            public static class Queries
            {
                public static IQueryable<Row> Read(CorfedoDbContext db) => {{query}};
            }
            """));

    [Fact]
    public void Another_method_of_the_context_is_not_exempt() =>
        Assert.Equal(["CFD016"], Diagnostics("""
            namespace Corfedo.Data.Context
            {
                public partial class CorfedoDbContext { public IQueryable<Row> Unfiltered() => Rows.IgnoreQueryFilters([Filters.TenantIsolation]); }
            }
            """));

    [Fact]
    public void A_method_group_of_IgnoreQueryFilters_is_a_bypass() =>
        Assert.Equal(["CFD016"], Diagnostics("""
            public static class Queries
            {
                public static IQueryable<Row> Read(CorfedoDbContext db, IReadOnlyCollection<string> names)
                {
                    Func<IQueryable<Row>, IReadOnlyCollection<string>, IQueryable<Row>> ignore = EntityFrameworkQueryableExtensions.IgnoreQueryFilters;
                    return ignore(db.Rows, names);
                }
            }
            """));

    [Theory]
    [InlineData("EF.CompileAsyncQuery((CorfedoDbContext db, Guid id) => db.AcrossTenants(db.Rows).Where(x => x.Id == id))")]
    [InlineData("EF.CompileAsyncQuery((CorfedoDbContext db, Guid id) => db.RowsInScope().Where(x => x.Id == id))")]
    [InlineData("EF.CompileAsyncQuery((CorfedoDbContext db, Guid id) => Helper(db).Where(x => x.Id == id))")]
    [InlineData("EF.CompileQuery((CorfedoDbContext db, Guid id) => db.Rows.Where(x => db.InScope(db.Rows).Any(y => y.Id == x.Id)))")]
    [InlineData("CorfedoDbContext.CompileAcrossTenants((CorfedoDbContext db, Guid id) => db.InScope(db.Rows).Where(x => x.Id == id))")]
    public void A_compiled_query_uses_its_context_only_for_DbSet_properties(string query) =>
        Assert.Equal(["CFD017"], Diagnostics($$"""
            public static class Queries
            {
                public static readonly object Query = {{query}};
                private static IQueryable<Row> Helper(CorfedoDbContext db) => db.Rows;
            }
            """));

    [Theory]
    [InlineData("EF.CompileAsyncQuery((CorfedoDbContext db, Guid id) => db.Rows.Where(x => x.Id == id))")]
    [InlineData("EF.CompileAsyncQuery((CorfedoDbContext db, Guid id) => db.Rows.IgnoreQueryFilters(new[] { Filters.SoftDeletion }).Where(x => db.Rows.Any(y => y.Id == id)))")]
    [InlineData("CorfedoDbContext.CompileAcrossTenants((CorfedoDbContext db, Guid id) => from x in db.Rows join y in db.Rows on x.Id equals y.Id where x.Id == id select x)")]
    public void A_compiled_query_reading_DbSet_properties_is_allowed(string query) =>
        Assert.Empty(Diagnostics($$"""
            public static class Queries
            {
                public static readonly object Query = {{query}};
            }
            """));

    private static readonly MetadataReference[] References = [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)),
        MetadataReference.CreateFromFile(typeof(DbContext).Assembly.Location)];

    private static string[] Diagnostics(string source)
    {
        var compilation = CSharpCompilation.Create("Corfedo.Snippet",
            [CSharpSyntaxTree.ParseText(Usings + "\n" + Context), CSharpSyntaxTree.ParseText(Usings + "\n" + source)], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error));
        ImmutableArray<Diagnostic> diagnostics = compilation.WithAnalyzers([new TenantIsolationAnalyzer()]).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
        return [.. diagnostics.Select(x => x.Id)];
    }
}
