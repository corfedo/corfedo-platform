using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Corfedo.Analyzers;

/// <summary>
/// Keeps tenant-filter bypasses in three methods of <c>CorfedoDbContext</c>: <c>AcrossTenants</c> and <c>CompileAcrossTenants</c>, which
/// refuse a Tenant-kind context, and <c>InScope</c>, which keeps the filter for a bound one. Everywhere else, including the rest of the
/// context, <c>IgnoreQueryFilters</c> must be called with constant filter names other than <c>TenantIsolation</c>, and never used as a method
/// group (CFD016). EF evaluates the context members a compiled query reads once, with the context that first runs the query, so the lambda
/// given to <c>EF.CompileQuery</c>, <c>EF.CompileAsyncQuery</c> or <c>CorfedoDbContext.CompileAcrossTenants</c> uses its context parameter
/// only as the receiver of a <c>DbSet</c> property (CFD017).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TenantIsolationAnalyzer : DiagnosticAnalyzer
{
    private const string TenantIsolation = "TenantIsolation";
    private const string Context = "Corfedo.Data.Context.CorfedoDbContext";
    private static readonly ImmutableHashSet<string> Bypasses = ["AcrossTenants", "InScope", "CompileAcrossTenants"];

    internal static readonly DiagnosticDescriptor Bypass = new("CFD016", "Tenant filter bypass",
        "IgnoreQueryFilters must be called with constant filter names other than TenantIsolation; read across tenants through CorfedoDbContext.AcrossTenants or InScope",
        "Corfedo", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor CompiledScope = new("CFD017", "Context member other than a DbSet in a compiled query",
        "A compiled query may use its context '{0}' only to read DbSet properties: EF evaluates other context members once, for the context that first runs the query",
        "Corfedo", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Bypass, CompiledScope];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var extensions = start.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions");
            if (extensions is null) return;
            var ef = start.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.EF");
            var dbSet = start.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbSet`1");
            var db = start.Compilation.GetTypeByMetadataName(Context);
            start.RegisterOperationAction(operation => AnalyzeInvocation(operation, extensions, ef, dbSet, db), OperationKind.Invocation);
            start.RegisterOperationAction(operation =>
            {
                var reference = (IMethodReferenceOperation)operation.Operation;
                if (IsIgnoreQueryFilters(reference.Method, extensions))
                    operation.ReportDiagnostic(Diagnostic.Create(Bypass, reference.Syntax.GetLocation()));
            }, OperationKind.MethodReference);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol extensions, INamedTypeSymbol? ef, INamedTypeSymbol? dbSet,
        INamedTypeSymbol? db)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (IsIgnoreQueryFilters(method, extensions))
        {
            if (!IsBypass(context.ContainingSymbol, db) && !NamesAllowedFilters(invocation))
                context.ReportDiagnostic(Diagnostic.Create(Bypass, invocation.Syntax.GetLocation()));
        }
        else if (invocation.Arguments.Length > 0 && (method is { Name: "CompileQuery" or "CompileAsyncQuery" } && Same(method.ContainingType, ef)
            || method.Name == "CompileAcrossTenants" && Same(method.ContainingType, db)))
            AnalyzeCompiledQuery(context, invocation.Arguments[0].Value, dbSet);
    }

    private static bool IsIgnoreQueryFilters(IMethodSymbol method, INamedTypeSymbol extensions) =>
        method.Name == "IgnoreQueryFilters" && Same(method.ContainingType, extensions);

    private static bool IsBypass(ISymbol symbol, INamedTypeSymbol? db) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary } method && Bypasses.Contains(method.Name) && Same(method.ContainingType, db);

    // The names argument must be a literal list of constant strings, none of them TenantIsolation; IgnoreQueryFilters() without names
    // ignores every filter.
    private static bool NamesAllowedFilters(IInvocationOperation invocation)
    {
        if (invocation.Arguments.Length < 2) return false;
        var elements = Unwrap(invocation.Arguments[1].Value) switch
        {
            ICollectionExpressionOperation collection => collection.Elements,
            IArrayCreationOperation { Initializer: { } initializer } => initializer.ElementValues,
            _ => default
        };
        if (elements.IsDefaultOrEmpty) return false;
        foreach (var element in elements)
            if (Unwrap(element).ConstantValue is not { HasValue: true, Value: string name } || name == TenantIsolation) return false;
        return true;
    }

    // In a query written as a lambda, whose first parameter is the context, every reference to that parameter must be the receiver of a
    // DbSet property; a call, a method group, an argument or any other use of the context is reported. A query built with the expression
    // API, as CompileAcrossTenants builds its own, is not checked.
    private static void AnalyzeCompiledQuery(OperationAnalysisContext context, IOperation query, INamedTypeSymbol? dbSet)
    {
        if (Unwrap(query) is not IAnonymousFunctionOperation { Symbol.Parameters.Length: > 0 } lambda) return;
        var parameter = lambda.Symbol.Parameters[0];
        foreach (var operation in lambda.Body.Descendants())
            if (operation is IParameterReferenceOperation reference && Same(reference.Parameter, parameter)
                && !(reference.Parent is IPropertyReferenceOperation property && property.Instance == reference
                    && property.Property.Type is INamedTypeSymbol type && Same(type.OriginalDefinition, dbSet)))
                context.ReportDiagnostic(Diagnostic.Create(CompiledScope, (reference.Parent ?? reference).Syntax.GetLocation(), parameter.Name));
    }

    private static IOperation Unwrap(IOperation operation)
    {
        while (true)
            switch (operation)
            {
                case IConversionOperation conversion: operation = conversion.Operand; break;
                case IDelegateCreationOperation creation: operation = creation.Target; break;
                default: return operation;
            }
    }

    private static bool Same(ISymbol? left, ISymbol? right) => right is not null && SymbolEqualityComparer.Default.Equals(left, right);
}
