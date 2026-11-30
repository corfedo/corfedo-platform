using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace Corfedo.Generators;

/// <summary>
/// Emits the operation catalogue of a host or test compilation from the operations and handlers of the compilation and its referenced
/// <c>Corfedo.*</c> assemblies: descriptors with typed invoke delegates, handler registration per owner, and rule diagnostics. Owners marked
/// <c>[ExposedOwner]</c> on <c>PlatformRole</c> are the only owners whose operations may be exposed. When the compilation defines the host's
/// <c>Corfedo.Host.Transport.InternalListener</c>, it also emits the Troupe components of the host: the shared catalogue and one host per owner,
/// which requires the internal listener when the owner is exposed. The <c>Operator</c> owner gets no host component: only the operator command
/// process hosts its operations, which must be system operations. When the
/// compilation references <c>Corfedo.Client</c>, it also emits the gRPC method of every exposed operation, the wire checks of its descriptor
/// (presence checks of every type its requests and results reach), and the wire schema text and its hash over the exposed operations of referenced assemblies, every type their
/// requests and results reach and the invocation authority. It checks the names of event types and that every type exposed
/// operations and events reach is declared in a <c>Corfedo.*</c> assembly, where presence checks and the contract snapshot
/// reach it. Where the compilation references the Runtime's event types, it emits the subscription list: every <c>[Subscription]</c> definition of
/// the compilation and its referenced assemblies, keyed by its area and its topic's message name, with checks that the area is the declaring
/// type's, that no key is declared twice and that the topic is a <c>[Message]</c> event of <c>Corfedo.Contracts</c>.
/// </summary>
[Generator]
public sealed class OperationCatalogueGenerator : IIncrementalGenerator
{
    private const string Execution = "Corfedo.Contracts.Execution";
    private const string Authorization = "Corfedo.Contracts.Authorization";
    private const string Runtime = "global::Corfedo.Runtime.Execution";
    private const string Transport = "global::Corfedo.Client.Transport";
    private static readonly Regex Identifier = new("^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)+$", RegexOptions.CultureInvariant);

    internal static readonly DiagnosticDescriptor MissingDeclaration = Rule("CFD001", "Missing resource declaration",
        "Operation {0} must declare exactly one of RequiresTenant, RequiresRepository, RequiresRepositories or RequiresActor");
    internal static readonly DiagnosticDescriptor MultipleDeclarations = Rule("CFD002", "Multiple resource declarations",
        "Operation {0} declares more than one resource requirement");
    internal static readonly DiagnosticDescriptor InvalidTarget = Rule("CFD003", "Invalid repository target",
        "Operation {0} must mark exactly one readable long property with RepositoryTarget when, and only when, it declares RequiresRepository");
    internal static readonly DiagnosticDescriptor InvalidExposure = Rule("CFD004", "Invalid exposure",
        "Operation {0} is exposed but is not an exposed owner's actor operation with a resource declaration and explicit platform roles");
    internal static readonly DiagnosticDescriptor InvalidSystem = Rule("CFD005", "Invalid system operation",
        "System operation {0} must not declare permissions or exposure");
    internal static readonly DiagnosticDescriptor DuplicateIdentifier = Rule("CFD006", "Duplicate operation identifier",
        "Operation identifier '{0}' is used by more than one operation");
    internal static readonly DiagnosticDescriptor MalformedIdentifier = Rule("CFD007", "Malformed operation identifier",
        "Operation identifier '{0}' must be lower-case and dotted, area first");
    internal static readonly DiagnosticDescriptor InvalidContractName = Rule("CFD008", "Invalid exposed contract name",
        "Exposed operation {0} must be named XRequest with result XResponse, or stream item XItem");
    internal static readonly DiagnosticDescriptor StructResult = Rule("CFD009", "Exposed result is not a class",
        "Exposed operation {0} must return a class");
    internal static readonly DiagnosticDescriptor HandlerCount = Rule("CFD010", "Operation handler count",
        "Operation {0} must have exactly one handler");
    internal static readonly DiagnosticDescriptor UncataloguedHandler = Rule("CFD011", "Handler without operation",
        "Handler {0} handles {1}, which has no Operation attribute");
    internal static readonly DiagnosticDescriptor NotAnOperation = Rule("CFD012", "Invalid operation type",
        "Type {0} has an Operation attribute but implements no single IOperation or IStreamOperation contract");
    internal static readonly DiagnosticDescriptor Inaccessible = Rule("CFD013", "Inaccessible operation",
        "Operation or handler {0} must be accessible to the generated catalogue");
    internal static readonly DiagnosticDescriptor OperatorKind = Rule("CFD014", "Operator operation is not a system operation",
        "Operation {0} is owned by Operator and must be a system operation");
    internal static readonly DiagnosticDescriptor SystemKind = Rule("CFD015", "System operation kind",
        "System operation {0} must implement exactly one of ITenantSystemOperation and IInstallationOperation");
    internal static readonly DiagnosticDescriptor MalformedMessageName = Rule("CFD040", "Malformed message name",
        "Message name '{0}' of {1} must be lower-case and dotted, area first");
    internal static readonly DiagnosticDescriptor DuplicateMessageName = Rule("CFD041", "Duplicate message name",
        "Message name '{0}' is declared by {1} and {2}");
    internal static readonly DiagnosticDescriptor ForeignContractType = Rule("CFD042", "Contract type outside Corfedo assemblies",
        "Type {0} is reached by {1} but is declared outside the Corfedo assemblies, so presence checks and the contract snapshot do not cover it");

    internal static readonly DiagnosticDescriptor SubscriptionArea = Rule("CFD043", "Subscription outside its area",
        "Subscription {0} declares area '{1}', but its type belongs to {2}");
    internal static readonly DiagnosticDescriptor DuplicateSubscription = Rule("CFD044", "Duplicate subscription key",
        "Subscription key '{0}' is declared by {1} and {2}");
    internal static readonly DiagnosticDescriptor SubscriptionTopic = Rule("CFD045", "Subscription topic is not an event",
        "Subscription {0} subscribes to {1}, which is not a [Message] event type of Corfedo.Contracts");
    internal static readonly DiagnosticDescriptor InvalidSubscription = Rule("CFD046", "Invalid subscription declaration",
        "Subscription {0} must be an accessible static readonly JobDefinition<TEvent> field");

    private const string Events = "Corfedo.Runtime.Scheduling.Events";

    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, Generate);

    private static DiagnosticDescriptor Rule(string id, string title, string message) =>
        new(id, title, message, "Operations", DiagnosticSeverity.Error, true);

    private sealed class Operation
    {
        public INamedTypeSymbol Type = null!;
        public string Id = "";
        public int Owner;
        public string Kind = "Actor";
        public bool Stream;
        public ITypeSymbol Result = null!;
        public int Exposure;
        public string Resource = "None";
        public ulong Tenant, Repository;
        public int Check;
        public bool ReadAdmitted;
        public bool SetupSystemScope;
        public IPropertySymbol? Target;
        public INamedTypeSymbol? Handler;
    }

    private static void Generate(SourceProductionContext context, Compilation compilation)
    {
        var assemblies = new[] { compilation.Assembly }.Concat(compilation.SourceModule.ReferencedAssemblySymbols
            .Where(a => a.Name.StartsWith("Corfedo.", StringComparison.Ordinal)));
        var types = assemblies.SelectMany(a => Types(a.GlobalNamespace)).OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal).ToArray();
        var operations = new Dictionary<ITypeSymbol, Operation>(SymbolEqualityComparer.Default);
        var roles = compilation.GetTypeByMetadataName(Execution + ".PlatformRole");
        var owners = roles?.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .Select(f => (Name: f.Name, Value: Convert.ToInt32(f.ConstantValue), Exposed: Attribute(f, Execution + ".ExposedOwnerAttribute") is not null))
            .ToArray() ?? [];
        var exposedOwners = new HashSet<int>(owners.Where(o => o.Exposed).Select(o => o.Value));
        var roleValues = new HashSet<int>(owners.Select(o => o.Value));
        foreach (var type in types)
        {
            var attribute = Attribute(type, Execution + ".OperationAttribute");
            if (attribute is null) continue;
            var operation = Read(context, compilation, type, attribute, exposedOwners, roleValues);
            if (operation is not null) operations.Add(type, operation);
        }
        foreach (var type in types.Where(t => t.TypeKind == TypeKind.Class && !t.IsAbstract))
        {
            foreach (var contract in type.AllInterfaces.Where(i => i.ContainingNamespace?.ToDisplayString() == Execution
                         && i.Name is "IOperationHandler" or "IStreamOperationHandler" && i.TypeArguments.Length == 2))
            {
                if (!operations.TryGetValue(contract.TypeArguments[0], out var operation))
                {
                    context.ReportDiagnostic(Diagnostic.Create(UncataloguedHandler, Location(compilation, type), type.Name, contract.TypeArguments[0].Name));
                    continue;
                }
                if (!compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
                    context.ReportDiagnostic(Diagnostic.Create(Inaccessible, Location(compilation, type), type.Name));
                if (operation.Handler is not null)
                    context.ReportDiagnostic(Diagnostic.Create(HandlerCount, Location(compilation, operation.Type), operation.Type.Name));
                operation.Handler = type;
            }
        }
        foreach (var operation in operations.Values.Where(x => x.Handler is null))
            context.ReportDiagnostic(Diagnostic.Create(HandlerCount, Location(compilation, operation.Type), operation.Type.Name));
        // The operator command process invokes Operator operations in process; they are never actor operations or steps.
        var operatorRole = owners.Where(o => o.Name == "Operator").Select(o => (int?)o.Value).FirstOrDefault();
        foreach (var operation in operations.Values.Where(x => x.Owner == operatorRole && x.Kind != "System"))
            context.ReportDiagnostic(Diagnostic.Create(OperatorKind, Location(compilation, operation.Type), operation.Type.Name));
        foreach (var duplicate in operations.Values.GroupBy(x => x.Id).Where(x => x.Count() > 1))
            context.ReportDiagnostic(Diagnostic.Create(DuplicateIdentifier, Location(compilation, duplicate.First().Type), duplicate.Key));
        Messages(context, compilation, types);
        var subscriptions = Subscriptions(context, compilation, types);

        var source = new StringBuilder("// <auto-generated/>\n#nullable enable\nnamespace Corfedo.Generated;\n\ninternal static class Operations\n{\n");
        source.Append("    public static ").Append(Runtime).Append(".OperationCatalogue Create() => new(new ").Append(Runtime).Append(".OperationDescriptor[]\n    {\n");
        var emitted = operations.Values.Where(x => x.Handler is not null).ToArray();
        var wire = compilation.GetTypeByMetadataName("Corfedo.Client.Transport.OperationMethods") is not null;
        var exposed = emitted.Where(x => x.Exposure != 0 && x.Kind == "Actor").OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var checks = wire ? PresenceChecks(exposed) : null;
        foreach (var operation in emitted) Descriptor(source, operation, checks is not null && exposed.Contains(operation) ? checks : null);
        source.Append("    });\n\n    /// <summary>Registers the handlers of the operations <paramref name=\"owner\"/> owns.</summary>\n")
            .Append("    public static void AddHandlers(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, ")
            .Append("global::Corfedo.Contracts.Execution.PlatformRole owner)\n    {\n        switch ((int)owner)\n        {\n");
        var handlerOwners = emitted.GroupBy(x => x.Owner).OrderBy(x => x.Key).ToArray();
        foreach (var owner in handlerOwners)
        {
            source.Append("            case ").Append(owner.Key).Append(":\n");
            foreach (var handler in owner.Select(x => x.Handler!).Distinct(SymbolEqualityComparer.Default).OrderBy(x => x!.ToDisplayString(), StringComparer.Ordinal))
                source.Append("                global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<")
                    .Append(Name((ITypeSymbol)handler!)).Append(">(services);\n");
            source.Append("                break;\n");
        }
        source.Append("        }\n    }\n\n    /// <summary>Registers the catalogue and, where the compilation has the wire contract, the operation methods.</summary>\n")
            .Append("    public static void AddCatalogue(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)\n    {\n");
        source.Append("        global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Create());\n");
        if (wire) source.Append("        global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Methods());\n");
        source.Append("    }\n");
        var listener = compilation.GetTypeByMetadataName("Corfedo.Host.Transport.InternalListener");
        var hosts = listener is not null && SymbolEqualityComparer.Default.Equals(listener.ContainingAssembly, compilation.Assembly)
            ? owners.Where(o => o.Name != "Operator" && handlerOwners.Any(h => h.Key == o.Value)).ToArray() : [];
        if (hosts.Length > 0) HostOwners(source, hosts);
        if (wire) Wire(context, source, compilation, exposed, checks!);
        source.Append("}\n");
        context.AddSource("Operations.g.cs", source.ToString());
        if (hosts.Length > 0) context.AddSource("OperationHosts.g.cs", HostComponents(hosts));
        if (compilation.GetTypeByMetadataName(Events + ".EventSubscriptions") is not null)
            context.AddSource("Subscriptions.g.cs", SubscriptionList(subscriptions));
    }

    // Each subscription field with its key, ordered by key.
    private static List<(IFieldSymbol Field, string Key)> Subscriptions(SourceProductionContext context, Compilation compilation, INamedTypeSymbol[] types)
    {
        var declared = new Dictionary<string, IFieldSymbol>(StringComparer.Ordinal);
        foreach (var type in types)
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
            {
                var attribute = Attribute(field, Events + ".SubscriptionAttribute");
                if (attribute is null) continue;
                var name = type.Name + "." + field.Name;
                if (!field.IsStatic || !field.IsReadOnly || !compilation.IsSymbolAccessibleWithin(field, compilation.Assembly)
                    || field.Type is not INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } definition
                    || definition.OriginalDefinition.ToDisplayString() != "Corfedo.Work.JobDefinition<TArgs>")
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidSubscription, Location(compilation, field), name));
                    continue;
                }
                var area = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";
                var owner = AreaOf(type);
                if (owner != area)
                    context.ReportDiagnostic(Diagnostic.Create(SubscriptionArea, Location(compilation, field), name, area, owner is null ? "no area" : "area '" + owner + "'"));
                var topic = definition.TypeArguments[0];
                var message = Attribute(topic, Execution + ".MessageAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
                if (message is null || topic.ContainingAssembly?.Name != "Corfedo.Contracts"
                    || !topic.AllInterfaces.Any(i => i.ToDisplayString() == Execution + ".IEvent"))
                {
                    context.ReportDiagnostic(Diagnostic.Create(SubscriptionTopic, Location(compilation, field), name, topic.Name));
                    continue;
                }
                var key = "events." + area + "." + message;
                if (declared.TryGetValue(key, out var other))
                    context.ReportDiagnostic(Diagnostic.Create(DuplicateSubscription, Location(compilation, field), key, other.ContainingType.Name + "." + other.Name, name));
                else declared.Add(key, field);
            }
        return declared.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (x.Value, x.Key)).ToList();
    }

    // The key segment of the area that holds the type; null outside an area.
    private static string? AreaOf(INamedTypeSymbol type)
    {
        var space = type.ContainingNamespace?.ToDisplayString() ?? "";
        switch (type.ContainingAssembly?.Name)
        {
            case "Corfedo.Features":
                var parts = space.Split('.');
                return parts.Length > 2 && parts[2] is not ("Paging" or "Engine") ? parts[2].ToLowerInvariant() : null;
            case "Corfedo.Channel.Integrations": return "integration_delivery";
            case "Corfedo.Identity": return "identity";
            case "Corfedo.Intelligence": return "intelligence";
            case "Corfedo.Ai": return "ai";
            default: return null;
        }
    }

    private static string SubscriptionList(List<(IFieldSymbol Field, string Key)> subscriptions)
    {
        var source = new StringBuilder("// <auto-generated/>\n#nullable enable\nnamespace Corfedo.Generated;\n\n")
            .Append("/// <summary>The subscription list: every subscription definition of the referenced areas, by key.</summary>\n")
            .Append("internal static class Subscriptions\n{\n    public static global::").Append(Events).Append(".EventSubscriptions Create() => new(new global::")
            .Append(Events).Append(".EventSubscription[]\n    {\n");
        foreach (var (field, key) in subscriptions)
            source.Append("        global::").Append(Events).Append(".EventSubscription.Of(").Append(Name(field.ContainingType)).Append('.').Append(field.Name)
                .Append(", \"").Append(key).Append("\"),\n");
        return source.Append("    });\n}\n").ToString();
    }

    // The owner-to-host table and the owners a composition hosts, resolved once from the composed host components.
    private static void HostOwners(StringBuilder source, (string Name, int Value, bool Exposed)[] hosts)
    {
        source.Append("\n    /// <summary>Each owner and the host component that registers its handlers.</summary>\n")
            .Append("    public static global::System.Collections.Generic.IReadOnlyList<(global::Corfedo.Contracts.Execution.PlatformRole Owner, global::System.Type Host)> Hosts { get; } =\n    [\n");
        foreach (var host in hosts)
            source.Append("        (global::Corfedo.Contracts.Execution.PlatformRole.").Append(host.Name).Append(", typeof(global::Corfedo.Host.Roles.")
                .Append(host.Name).Append("Host)),\n");
        source.Append("    ];\n\n    /// <summary>The owners whose host components <paramref name=\"composition\"/> includes.</summary>\n")
            .Append("    public static ").Append(Runtime).Append(".HostedOwners HostedOwners(global::Corfedo.Troupe.IComposition composition)\n    {\n")
            .Append("        var owners = new global::System.Collections.Generic.List<global::Corfedo.Contracts.Execution.PlatformRole>();\n");
        foreach (var host in hosts)
            source.Append("        if (composition.Includes<global::Corfedo.Host.Roles.").Append(host.Name).Append("Host>()) owners.Add(global::Corfedo.Contracts.Execution.PlatformRole.")
                .Append(host.Name).Append(");\n");
        source.Append("        return new(owners);\n    }\n");
    }

    private static string HostComponents((string Name, int Value, bool Exposed)[] hosts)
    {
        var source = new StringBuilder("// <auto-generated/>\n#nullable enable\nnamespace Corfedo.Host.Roles\n{\n");
        source
            .Append("    /// <summary>The operation catalogue, its wire methods with the declared profiles in their schema value, and the owners this process\n")
            .Append("    /// hosts, shared by every process.</summary>\n")
            .Append("    public sealed class OperationCatalogueComponent : global::Corfedo.Troupe.IComponent\n    {\n")
            .Append("        public void Compose(global::Corfedo.Troupe.IComponentBuilder component) => component.Services(services =>\n        {\n")
            .Append("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, global::Corfedo.Generated.Operations.Create());\n")
            .Append("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services,\n")
            .Append("                global::Corfedo.Host.Composition.PlatformProfiles.Wire(global::Corfedo.Generated.Operations.Methods()));\n")
            .Append("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, provider =>\n")
            .Append("                global::Corfedo.Generated.Operations.HostedOwners(global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions")
            .Append(".GetRequiredService<global::Corfedo.Troupe.IComposition>(provider)));\n        });\n    }\n");
        foreach (var host in hosts)
        {
            source.Append("\n    /// <summary>Registers the handlers of the ").Append(host.Name).Append(" operations")
                .Append(host.Exposed ? "; they are exposed, so the host serves the internal listener" : "").Append(".</summary>\n")
                .Append("    public sealed class ").Append(host.Name).Append("Host : global::Corfedo.Troupe.IComponent\n    {\n")
                .Append("        public void Compose(global::Corfedo.Troupe.IComponentBuilder component)\n        {\n")
                .Append("            component.Requires<OperationCatalogueComponent>()").Append(host.Exposed ? ".Requires<global::Corfedo.Host.Transport.InternalListener>()" : "").Append(";\n")
                .Append("            component.Services(services => global::Corfedo.Generated.Operations.AddHandlers(services, global::Corfedo.Contracts.Execution.PlatformRole.")
                .Append(host.Name).Append("));\n        }\n    }\n");
        }
        source.Append("}\n");
        return source.ToString();
    }

    private static Operation? Read(SourceProductionContext context, Compilation compilation, INamedTypeSymbol type, AttributeData attribute,
        HashSet<int> exposedOwners, HashSet<int> roles)
    {
        var operation = new Operation { Type = type, Id = attribute.ConstructorArguments[0].Value as string ?? "",
            Owner = Convert.ToInt32(attribute.ConstructorArguments[1].Value) };
        if (!Identifier.IsMatch(operation.Id))
            context.ReportDiagnostic(Diagnostic.Create(MalformedIdentifier, Location(compilation, type), operation.Id));
        var contracts = type.AllInterfaces.Where(i => i.ContainingNamespace?.ToDisplayString() == Execution
            && i.Name is "IOperation" or "IStreamOperation" && i.TypeArguments.Length == 1).ToArray();
        if (contracts.Length != 1 || type.IsAbstract || type.TypeKind != TypeKind.Class)
        {
            context.ReportDiagnostic(Diagnostic.Create(NotAnOperation, Location(compilation, type), type.Name));
            return null;
        }
        if (!compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
        {
            context.ReportDiagnostic(Diagnostic.Create(Inaccessible, Location(compilation, type), type.Name));
            return null;
        }
        operation.Stream = contracts[0].Name == "IStreamOperation";
        operation.Result = contracts[0].TypeArguments[0];
        if (type.AllInterfaces.Any(i => i.ContainingNamespace?.ToDisplayString() == Execution && i.Name == "IOperationStep")) operation.Kind = "Step";
        if (type.AllInterfaces.Any(i => i.ContainingNamespace?.ToDisplayString() == Execution && i.Name == "ISystemOperation")) operation.Kind = "System";

        operation.ReadAdmitted = Attribute(type, Execution + ".ReadAdmittedAttribute") is not null;
        operation.SetupSystemScope = Attribute(type, Execution + ".SetupSystemScopeAttribute") is not null;
        var expose = Attribute(type, Execution + ".ExposeAttribute");
        var exposure = expose?.ConstructorArguments.FirstOrDefault() is { Kind: TypedConstantKind.Array } values
            ? values.Values.Select(v => Convert.ToInt32(v.Value)).ToArray() : [];
        foreach (var role in exposure.Where(roles.Contains)) operation.Exposure |= 1 << role;

        var declarations = type.GetAttributes().Where(a => a.AttributeClass?.ContainingNamespace?.ToDisplayString() == Authorization
            && a.AttributeClass.Name is "RequiresTenantAttribute" or "RequiresRepositoryAttribute" or "RequiresRepositoriesAttribute" or "RequiresActorAttribute").ToArray();
        if (declarations.Length == 1)
        {
            var declaration = declarations[0];
            operation.Resource = declaration.AttributeClass!.Name switch
            {
                "RequiresTenantAttribute" => "Tenant", "RequiresRepositoryAttribute" => "Repository",
                "RequiresRepositoriesAttribute" => "Repositories", _ => "Actor"
            };
            var permissions = declaration.ConstructorArguments.Length == 1 ? Convert.ToUInt64(declaration.ConstructorArguments[0].Value) : 0UL;
            if (operation.Resource == "Tenant") operation.Tenant = permissions; else operation.Repository = permissions;
            operation.Check = declaration.NamedArguments.Where(x => x.Key == "Check").Select(x => Convert.ToInt32(x.Value.Value)).FirstOrDefault();
        }

        var targets = Properties(type).Where(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Authorization + ".RepositoryTargetAttribute")).ToArray();
        if (operation.Resource == "Repository")
        {
            if (targets.Length == 1 && targets[0].Type.SpecialType == SpecialType.System_Int64 && targets[0].GetMethod is not null && !targets[0].IsStatic
                && compilation.IsSymbolAccessibleWithin(targets[0].GetMethod!, compilation.Assembly))
                operation.Target = targets[0];
            else context.ReportDiagnostic(Diagnostic.Create(InvalidTarget, Location(compilation, type), type.Name));
        }
        else if (targets.Length != 0) context.ReportDiagnostic(Diagnostic.Create(InvalidTarget, Location(compilation, type), type.Name));

        if (operation.Kind == "System")
        {
            if (declarations.Length != 0 || expose is not null) context.ReportDiagnostic(Diagnostic.Create(InvalidSystem, Location(compilation, type), type.Name));
            // The kind decides the invocation's database scope: bound to the operation's tenant, or unbound.
            if (type.AllInterfaces.Count(i => i.ContainingNamespace?.ToDisplayString() == Execution && i.Name is "ITenantSystemOperation" or "IInstallationOperation") != 1)
                context.ReportDiagnostic(Diagnostic.Create(SystemKind, Location(compilation, type), type.Name));
        }
        else if (declarations.Length == 0) context.ReportDiagnostic(Diagnostic.Create(MissingDeclaration, Location(compilation, type), type.Name));
        else if (declarations.Length > 1) context.ReportDiagnostic(Diagnostic.Create(MultipleDeclarations, Location(compilation, type), type.Name));

        if (expose is not null)
        {
            if (operation.Kind != "Actor" || !exposedOwners.Contains(operation.Owner) || declarations.Length != 1 || exposure.Length == 0
                || !exposure.All(roles.Contains))
                context.ReportDiagnostic(Diagnostic.Create(InvalidExposure, Location(compilation, type), type.Name));
            var prefix = type.Name.EndsWith("Request", StringComparison.Ordinal) ? type.Name.Substring(0, type.Name.Length - "Request".Length) : null;
            if (prefix is null || prefix.Length == 0 || operation.Result.Name != prefix + (operation.Stream ? "Item" : "Response"))
                context.ReportDiagnostic(Diagnostic.Create(InvalidContractName, Location(compilation, type), type.Name));
            if (!operation.Result.IsReferenceType)
                context.ReportDiagnostic(Diagnostic.Create(StructResult, Location(compilation, type), type.Name));
        }
        return operation;
    }

    // An exposed operation's descriptor carries its wire checks where the compilation has the wire contract.
    private static void Descriptor(StringBuilder source, Operation operation, Dictionary<ITypeSymbol, int>? checks)
    {
        var request = Name(operation.Type);
        var result = Name(operation.Result);
        var descriptor = operation.Stream ? "StreamOperationDescriptor" : "OperationDescriptor";
        var handler = operation.Stream ? "IStreamOperationHandler" : "IOperationHandler";
        source.Append("        new ").Append(Runtime).Append('.').Append(descriptor).Append('<').Append(request).Append(", ").Append(result).Append(">(\"")
            .Append(operation.Id).Append("\", (global::Corfedo.Contracts.Execution.PlatformRole)").Append(operation.Owner)
            .Append(", ").Append(Runtime).Append(".OperationKind.").Append(operation.Kind)
            .Append(", (global::Corfedo.Contracts.Execution.RoleSet)").Append(operation.Exposure)
            .Append(", new() { Repository = (global::Corfedo.Contracts.Authorization.RepositoryPermissions)").Append(operation.Repository)
            .Append("UL, Tenant = (global::Corfedo.Contracts.Authorization.TenantPermissions)").Append(operation.Tenant).Append("UL }, ")
            .Append(Runtime).Append(".OperationResource.").Append(operation.Resource)
            .Append(", (global::Corfedo.Contracts.Authorization.EntitlementCheck)").Append(operation.Check)
            .Append(operation.ReadAdmitted ? ", true" : ", false")
            .Append(operation.SetupSystemScope ? ", true" : ", false")
            .Append(",\n            static (services, operation, ct) => ((global::Corfedo.Contracts.Execution.").Append(handler).Append('<').Append(request).Append(", ")
            .Append(result).Append(">)global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<")
            .Append(Name(operation.Handler!)).Append(">(services)).Handle(operation, ct),\n            ")
            .Append(operation.Target is null ? "null" : "static operation => operation." + operation.Target.Name);
        if (checks is not null)
            source.Append(",\n            new ").Append(Runtime).Append(".OperationWire<").Append(request)
                .Append(">(static value => { if (value is null) throw Missing(); ")
                .Append(checks.TryGetValue(operation.Type, out var index) ? "Present" + index + "(value);" : "")
                .Append(" })");
        source.Append("),\n");
    }

    // The presence check of every class that exposed operations' requests and results reach, by index.
    private static Dictionary<ITypeSymbol, int> PresenceChecks(Operation[] exposed)
    {
        var requests = new List<INamedTypeSymbol>();
        var requestSeen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in exposed) { Reach(operation.Type, requests, requestSeen); Reach(operation.Result, requests, requestSeen); }
        var checks = new Dictionary<ITypeSymbol, int>(SymbolEqualityComparer.Default);
        foreach (var type in requests.Where(x => x.TypeKind == TypeKind.Class).OrderBy(x => x.ToDisplayString(), StringComparer.Ordinal))
            checks.Add(type, checks.Count);
        return checks;
    }

    // Methods, presence checks and the schema hash read MessagePack keys and unions from compiled metadata; formatters are generated
    // by MessagePack itself.
    // Event types are serialized as JSON by property; every type their properties reach must be a platform type.
    private static void Messages(SourceProductionContext context, Compilation compilation, INamedTypeSymbol[] types)
    {
        var named = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var attribute = Attribute(type, Execution + ".MessageAttribute");
            if (attribute is null) continue;
            var name = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";
            if (!Identifier.IsMatch(name))
                context.ReportDiagnostic(Diagnostic.Create(MalformedMessageName, Location(compilation, type), name, type.Name));
            else if (named.TryGetValue(name, out var other))
                context.ReportDiagnostic(Diagnostic.Create(DuplicateMessageName, Location(compilation, type), name, other.Name, type.Name));
            else named.Add(name, type);
        }
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var message in named.Values)
        {
            var foreign = new List<INamedTypeSymbol>();
            ReachProperties(message, seen, foreign);
            foreach (var type in foreign)
                context.ReportDiagnostic(Diagnostic.Create(ForeignContractType, Location(compilation, message), Name(type), message.Name));
        }
    }

    private static void ReachProperties(ITypeSymbol type, HashSet<ITypeSymbol> seen, List<INamedTypeSymbol> foreign)
    {
        if (type is IArrayTypeSymbol array) { ReachProperties(array.ElementType, seen, foreign); return; }
        if (type is not INamedTypeSymbol named) return;
        named = (INamedTypeSymbol)named.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!Platform(named))
        {
            if (Framework(named)) foreach (var argument in named.TypeArguments) ReachProperties(argument, seen, foreign);
            else if (seen.Add(named)) foreign.Add(named);
            return;
        }
        if (!seen.Add(named)) return;
        foreach (var property in Properties(named).Where(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && p.Parameters.Length == 0))
            ReachProperties(property.Type, seen, foreign);
    }

    private static void Wire(SourceProductionContext context, StringBuilder source, Compilation compilation, Operation[] exposed,
        Dictionary<ITypeSymbol, int> checks)
    {
        // The hash covers the operations of the referenced platform assemblies. Operations declared by the compiling assembly itself
        // (test operations) are served without changing it, so a test host and a production process agree on the schema.
        var hashed = exposed.Where(x => !SymbolEqualityComparer.Default.Equals(x.Type.ContainingAssembly, compilation.Assembly)).ToArray();
        var authority = compilation.GetTypeByMetadataName(Execution + ".InvocationAuthority");
        var reached = new List<INamedTypeSymbol>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        if (authority is not null) Reach(authority, reached, seen);
        foreach (var operation in hashed) { Reach(operation.Type, reached, seen); Reach(operation.Result, reached, seen); }
        var foreignSeen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in exposed)
        {
            var foreign = new List<INamedTypeSymbol>();
            Reach(operation.Type, [], new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), foreign);
            Reach(operation.Result, [], new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), foreign);
            foreach (var type in foreign.Where(x => foreignSeen.Add(x)))
                context.ReportDiagnostic(Diagnostic.Create(ForeignContractType, Location(compilation, operation.Type), Name(type), operation.Type.Name));
        }
        var types = reached.OrderBy(x => x.ToDisplayString(), StringComparer.Ordinal).ToArray();

        var schema = new StringBuilder();
        foreach (var operation in hashed)
            schema.Append("operation ").Append(operation.Id).Append(operation.Stream ? " stream " : " unary ").Append(Name(operation.Type))
                .Append(' ').Append(Name(operation.Result)).Append('\n');
        foreach (var type in types)
        {
            if (type.TypeKind == TypeKind.Enum)
            {
                schema.Append("enum ").Append(Name(type)).Append(' ').Append(type.EnumUnderlyingType?.ToDisplayString()).Append('\n');
                foreach (var member in type.GetMembers().OfType<IFieldSymbol>().Where(x => x.HasConstantValue))
                    schema.Append("  ").Append(member.Name).Append('=').Append(member.ConstantValue).Append('\n');
                continue;
            }
            schema.Append(type.IsAbstract ? "abstract " : "type ").Append(Name(type)).Append('\n');
            foreach (var (key, property) in Keys(type))
                schema.Append("  key ").Append(key).Append(' ').Append(property.Name).Append(' ').Append(Name(property.Type))
                    .Append(property.IsRequired ? " required" : "").Append('\n');
            foreach (var (tag, derived) in Unions(type))
                schema.Append("  union ").Append(tag).Append(' ').Append(Name(derived)).Append('\n');
        }
        string hash;
        using (var sha = SHA256.Create())
            hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(schema.ToString())).Select(x => x.ToString("x2")));

        source.Append("\n    public const string SchemaHash = \"").Append(hash).Append("\";\n\n");
        // The canonical wire schema the hash covers; the contract snapshot records it.
        source.Append("    public const string Schema = @\"").Append(schema.ToString().Replace("\"", "\"\"")).Append("\";\n\n");
        source.Append("    public static ").Append(Transport).Append(".OperationMethods Methods() => new(SchemaHash, new ").Append(Transport).Append(".OperationMethod[]\n    {\n");
        foreach (var operation in exposed)
        {
            source.Append("        new ").Append(Transport).Append(operation.Stream ? ".OperationStreamMethod<" : ".OperationMethod<").Append(Name(operation.Type))
                .Append(", ").Append(Name(operation.Result)).Append(">(\"").Append(operation.Id).Append("\", static value => { if (value is null) throw Missing(); ")
                .Append(checks.TryGetValue(operation.Result, out var result) ? "Present" + result + "(value);" : "").Append(" }),\n");
        }
        source.Append("    });\n\n    private static global::Corfedo.Contracts.Execution.OperationFailure Missing() =>\n")
            .Append("        global::Corfedo.Contracts.Execution.OperationMessages.Missing();\n");
        foreach (var pair in checks)
        {
            var type = (INamedTypeSymbol)pair.Key;
            source.Append("\n    private static void Present").Append(pair.Value).Append('(').Append(Name(type)).Append(" value)\n    {\n");
            if (type.IsAbstract)
            {
                source.Append("        switch (value)\n        {\n");
                foreach (var (_, derived) in Unions(type))
                    source.Append("            case ").Append(Name(derived)).Append(" derived: ")
                        .Append(checks.TryGetValue(derived, out var target) ? "Present" + target + "(derived); " : "").Append("break;\n");
                source.Append("            default: throw Missing();\n        }\n");
            }
            else
                foreach (var (_, property) in Keys(type))
                    if (Check("value." + property.Name, property.Type, checks, "m" + property.Name) is { } check) source.Append("        ").Append(check).Append('\n');
            source.Append("    }\n");
        }
    }

    // Rejects null in a non-nullable reference value and checks the members of reached contract types, collection items included.
    private static string? Check(string value, ITypeSymbol type, Dictionary<ITypeSymbol, int> checks, string local)
    {
        if (type.IsValueType) return null;
        string? body = null;
        if (checks.TryGetValue(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), out var index)) body = "Present" + index + "(" + local + ");";
        else if (Element(type) is { } element && Check(local + "Element", element, checks, local + "Item") is { } inner)
            body = "foreach (var " + local + "Element in " + local + ") { " + inner + " }";
        if (type.NullableAnnotation == NullableAnnotation.Annotated)
            return body is null ? null : "if (" + value + " is { } " + local + ") { " + body + " }";
        return body is null ? "if (" + value + " is null) throw Missing();" : "if (" + value + " is not { } " + local + ") throw Missing(); " + body;
    }

    private static ITypeSymbol? Element(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => array.ElementType,
        INamedTypeSymbol { SpecialType: SpecialType.System_String } => null,
        INamedTypeSymbol named => new[] { named }.Concat(named.AllInterfaces).FirstOrDefault(x =>
            x.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)?.TypeArguments[0],
        _ => null
    };

    private static void Reach(ITypeSymbol type, List<INamedTypeSymbol> reached, HashSet<ITypeSymbol> seen, List<INamedTypeSymbol>? foreign = null)
    {
        if (type is IArrayTypeSymbol array) { Reach(array.ElementType, reached, seen, foreign); return; }
        if (type is not INamedTypeSymbol named) return;
        named = (INamedTypeSymbol)named.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!Platform(named))
        {
            if (Framework(named)) foreach (var argument in named.TypeArguments) Reach(argument, reached, seen, foreign);
            else if (seen.Add(named)) foreign?.Add(named);
            return;
        }
        if (!seen.Add(named)) return;
        reached.Add(named);
        foreach (var (_, property) in Keys(named)) Reach(property.Type, reached, seen, foreign);
        foreach (var (_, derived) in Unions(named)) Reach(derived, reached, seen, foreign);
    }

    private static bool Platform(INamedTypeSymbol type) => type.ContainingAssembly?.Name.StartsWith("Corfedo.", StringComparison.Ordinal) == true;

    // Values and collections of the runtime libraries; their type arguments are reached in turn.
    private static bool Framework(INamedTypeSymbol type) => type.ContainingNamespace?.ToDisplayString() is { } space
        && (space == "System" || space.StartsWith("System.", StringComparison.Ordinal));

    private static IEnumerable<(int Key, IPropertySymbol Property)> Keys(INamedTypeSymbol type) => Properties(type)
        .Select(p => (Attribute: Attribute(p, "MessagePack.KeyAttribute"), Property: p))
        .Where(x => x.Attribute?.ConstructorArguments.FirstOrDefault().Value is int)
        .Select(x => ((int)x.Attribute!.ConstructorArguments[0].Value!, x.Property)).OrderBy(x => x.Item1);

    private static IEnumerable<(int Tag, INamedTypeSymbol Type)> Unions(INamedTypeSymbol type) => type.GetAttributes()
        .Where(a => a.AttributeClass?.ToDisplayString() == "MessagePack.UnionAttribute" && a.ConstructorArguments.Length == 2
            && a.ConstructorArguments[0].Value is int && a.ConstructorArguments[1].Value is INamedTypeSymbol)
        .Select(a => ((int)a.ConstructorArguments[0].Value!, (INamedTypeSymbol)a.ConstructorArguments[1].Value!)).OrderBy(x => x.Item1);

    private static string Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));

    private static AttributeData? Attribute(ISymbol symbol, string name) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == name);

    private static IEnumerable<IPropertySymbol> Properties(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                yield return property;
    }

    // Referenced projects can be compilation references whose source trees are not part of this compilation.
    private static Location? Location(Compilation compilation, ISymbol symbol) =>
        symbol.Locations.FirstOrDefault(x => x.SourceTree is { } tree && compilation.ContainsSyntaxTree(tree));

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol space)
    {
        foreach (var type in space.GetTypeMembers()) yield return type;
        foreach (var child in space.GetNamespaceMembers())
            foreach (var type in Types(child)) yield return type;
    }
}
