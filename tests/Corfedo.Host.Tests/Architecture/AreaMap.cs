using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>An area: the assembly and namespace that hold all of its types.</summary>
internal sealed record Area
{
    public required string Name { get; init; }
    public required string Assembly { get; init; }
    public required string Namespace { get; init; }

    public bool Contains(Type type) => type.Assembly.GetName().Name == Assembly && InNamespace(type.Namespace, Namespace);

    public static bool InNamespace(string? name, string prefix) =>
        name is not null && (name == prefix || name.StartsWith(prefix + ".", StringComparison.Ordinal));
}

/// <summary>The area map as data, the product assemblies, the operations a type constructs and the types it refers to.</summary>
internal static class AreaMap
{
    public static readonly Area[] Areas =
    [
        new() { Name = "Identity", Assembly = "Corfedo.Identity", Namespace = "Corfedo.Identity" },
        .. new[] { "Access", "Search", "Repositories", "Sources", "Indexing", "Fleet", "Integrations", "Maintenance", "Settings" }
            .Select(name => new Area { Name = name, Assembly = "Corfedo.Features", Namespace = "Corfedo.Features." + name }),
        new() { Name = "Integration delivery", Assembly = "Corfedo.Channel.Integrations", Namespace = "Corfedo.Channel.Integrations" },
        new() { Name = "Intelligence", Assembly = "Corfedo.Intelligence", Namespace = "Corfedo.Intelligence" },
        new() { Name = "Ai", Assembly = "Corfedo.Ai", Namespace = "Corfedo.Ai" },
    ];

    /// <summary>
    /// The places that are not areas: Runtime's concern folders, the Features helpers, the public channels, the tool catalogue,
    /// the operation transport, the contracts, the persistence model, Host's composition and the scheduled jobs project that the component
    /// phase dissolves.
    /// </summary>
    public static readonly Area[] Infrastructure =
    [
        .. new[] { "Persistence", "Execution", "Authorization", "Hosting", "Changes", "Snapshots", "Scheduling", "Security", "Audit", "Paging", "Configuration" }
            .Select(name => new Area { Name = "Runtime/" + name, Assembly = "Corfedo.Runtime", Namespace = "Corfedo.Runtime." + name }),
        new() { Name = "Features/Engine", Assembly = "Corfedo.Features", Namespace = "Corfedo.Features.Engine" },
        new() { Name = "Channel.Web", Assembly = "Corfedo.Channel.Web", Namespace = "Corfedo.Channel.Web" },
        new() { Name = "Channel.Api", Assembly = "Corfedo.Channel.Api", Namespace = "Corfedo.Channel.Api" },
        new() { Name = "Channel.Mcp", Assembly = "Corfedo.Channel.Mcp", Namespace = "Corfedo.Channel.Mcp" },
        new() { Name = "Tools", Assembly = "Corfedo.Tools", Namespace = "Corfedo.Tools" },
        new() { Name = "Client", Assembly = "Corfedo.Client", Namespace = "Corfedo.Client" },
        new() { Name = "Contracts", Assembly = "Corfedo.Contracts", Namespace = "Corfedo.Contracts" },
        new() { Name = "Data", Assembly = "Corfedo.Data", Namespace = "Corfedo.Data" },
        new() { Name = "Host", Assembly = "Corfedo.Host", Namespace = "Corfedo.Host" },
    ];

    public static readonly string[] ProductAssemblyNames =
    [
        "Corfedo.Contracts", "Corfedo.Data", "Corfedo.Tools", "Corfedo.Client", "Corfedo.Runtime", "Corfedo.Identity", "Corfedo.Features",
        "Corfedo.Intelligence", "Corfedo.Ai", "Corfedo.Channel.Web", "Corfedo.Channel.Api", "Corfedo.Channel.Mcp",
        "Corfedo.Channel.Integrations", "Corfedo.Host",
    ];

    public static readonly Assembly[] ProductAssemblies = ProductAssemblyNames.Select(name => Assembly.Load(new AssemblyName(name))).ToArray();

    /// <summary>The product's declared types, without compiler-generated ones.</summary>
    public static IEnumerable<Type> Types => ProductAssemblies.SelectMany(assembly => assembly.GetTypes())
        .Where(type => !type.IsDefined(typeof(CompilerGeneratedAttribute), false) && !type.Name.Contains('<'));

    /// <summary>The area whose namespace contains the type, by the longest prefix, or null.</summary>
    public static Area? AreaOf(Type type) => Areas.Where(area => Area.InNamespace(type.Namespace, area.Namespace))
        .MaxBy(area => area.Namespace.Length);

    public static Area? PlaceOf(Type type) => Areas.Concat(Infrastructure).Where(area => Area.InNamespace(type.Namespace, area.Namespace))
        .MaxBy(area => area.Namespace.Length);

    /// <summary>The request types of the product's operations; the test compilation's catalogue also holds the test probes.</summary>
    public static IEnumerable<Type> ProductOperations => Corfedo.Generated.Operations.Create().Operations.Select(operation => operation.Request)
        .Where(request => ProductAssemblies.Contains(request.Assembly));

    /// <summary>The handler type of every catalogued operation, keyed by request type.</summary>
    public static IReadOnlyDictionary<Type, Type> Handlers(IEnumerable<Type> requests)
    {
        var catalogued = requests.ToHashSet();
        var handlers = new Dictionary<Type, Type>();
        foreach (var type in Types.Where(type => type is { IsClass: true, IsAbstract: false }))
            foreach (var contract in type.GetInterfaces().Where(i => i.IsGenericType && i.Namespace == typeof(IOperationHandler<,>).Namespace
                         && i.Name is "IOperationHandler`2" or "IStreamOperationHandler`2"))
                if (catalogued.Contains(contract.GenericTypeArguments[0])) handlers[contract.GenericTypeArguments[0]] = type;
        return handlers;
    }

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    /// <summary>The types the methods of <paramref name="type"/>, its lambdas and its state machines construct with <c>newobj</c>.</summary>
    public static IEnumerable<Type> Constructed(Type type)
    {
        foreach (var nested in new[] { type }.Concat(Nested(type)))
            foreach (var method in nested.GetMethods(All).Cast<MethodBase>().Concat(nested.GetConstructors(All)))
                foreach (var constructed in NewObjects(method))
                    yield return constructed;
    }

    /// <summary>
    /// The types <paramref name="type"/>, its nested types, lambdas and state machines refer to: base types, interfaces, generic constraints,
    /// fields, method signatures, local variables, and the types, members, member signatures and generic arguments their method bodies use.
    /// Generic and element types are taken apart. Tokens that do not resolve are added to <paramref name="unresolved"/>.
    /// </summary>
    public static IEnumerable<Type> Referenced(Type type, ICollection<string> unresolved)
    {
        foreach (var nested in new[] { type }.Concat(Nested(type)))
        {
            var direct = nested.GetInterfaces().Concat(nested.GetFields(All).Select(field => field.FieldType));
            if (nested.BaseType is { } baseType) direct = direct.Append(baseType);
            if (nested.IsGenericTypeDefinition) direct = direct.Concat(Constraints(nested.GetGenericArguments()));
            foreach (var method in nested.GetMethods(All).Cast<MethodBase>().Concat(nested.GetConstructors(All)))
            {
                if (method.IsGenericMethodDefinition) direct = direct.Concat(Constraints(method.GetGenericArguments()));
                direct = direct.Concat(Signature(method))
                    .Concat(method.GetMethodBody()?.LocalVariables.Select(local => local.LocalType) ?? [])
                    .Concat(Operands(method).SelectMany(operand => Resolve(method, operand.Code, operand.Token, unresolved)));
            }
            foreach (var referenced in direct.SelectMany(Parts))
                yield return referenced;
        }
    }

    /// <summary>A type with its element type, generic definition and generic arguments taken apart; generic parameters yield nothing.</summary>
    public static IEnumerable<Type> Parts(Type type)
    {
        if (type.IsGenericParameter) return [];
        if (type.HasElementType) return Parts(type.GetElementType()!);
        if (!type.IsGenericType) return [type];
        return type.GetGenericArguments().SelectMany(Parts).Prepend(type.GetGenericTypeDefinition());
    }

    private static IEnumerable<Type> Constraints(Type[] parameters) => parameters.SelectMany(parameter => parameter.GetGenericParameterConstraints());

    private static IEnumerable<Type> Signature(MethodBase method) => method.GetParameters().Select(parameter => parameter.ParameterType)
        .Concat(method is MethodInfo info ? [info.ReturnType] : []);

    // A used member brings its declaring type and its signature: a request a helper returns or a field holds counts as used by the caller.
    private static IEnumerable<Type> Resolve(MethodBase method, OpCode code, int token, ICollection<string> unresolved)
    {
        var module = method.Module;
        var (typeArguments, methodArguments) = (Generic(method.DeclaringType), Generic(method));
        try
        {
            return code.OperandType switch
            {
                OperandType.InlineMethod => Member(module.ResolveMethod(token, typeArguments, methodArguments)!),
                OperandType.InlineField => Member(module.ResolveField(token, typeArguments, methodArguments)!),
                OperandType.InlineType => [module.ResolveType(token, typeArguments, methodArguments)],
                OperandType.InlineTok => Member(module.ResolveMember(token, typeArguments, methodArguments)!),
                _ => [],
            };
        }
        catch (Exception exception) when (exception is ArgumentException or TypeLoadException or FileNotFoundException)
        {
            unresolved.Add($"{method.DeclaringType?.FullName}.{method.Name}: token 0x{token:x8} ({exception.GetType().Name})");
            return [];
        }
    }

    private static Type[] Member(MemberInfo member) => member switch
    {
        Type type => [type],
        FieldInfo field => [field.DeclaringType!, field.FieldType],
        MethodBase called => [called.DeclaringType!, .. called.IsGenericMethod ? called.GetGenericArguments() : [], .. Signature(called)],
        _ => [member.DeclaringType!],
    };

    private static IEnumerable<Type> Nested(Type type) =>
        type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(nested => new[] { nested }.Concat(Nested(nested)));

    private static readonly OpCode[] OneByte = new OpCode[0x100], TwoByte = new OpCode[0x100];

    static AreaMap()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var code = (OpCode)field.GetValue(null)!;
            var value = (ushort)code.Value;
            if (value < 0x100) OneByte[value] = code;
            else if ((value & 0xff00) == 0xfe00) TwoByte[value & 0xff] = code;
        }
    }

    private static IEnumerable<Type> NewObjects(MethodBase method)
    {
        foreach (var (code, token) in Operands(method))
        {
            if (code != OpCodes.Newobj) continue;
            Type? created = null;
            try { created = method.Module.ResolveMethod(token, Generic(method.DeclaringType), Generic(method))?.DeclaringType; }
            catch (Exception exception) when (exception is ArgumentException or TypeLoadException or FileNotFoundException) { }
            if (created is not null) yield return created;
        }
    }

    /// <summary>The instructions of a method body that take a metadata token, with the token.</summary>
    private static IEnumerable<(OpCode Code, int Token)> Operands(MethodBase method)
    {
        byte[]? il;
        try { il = method.GetMethodBody()?.GetILAsByteArray(); }
        catch (Exception exception) when (exception is InvalidOperationException or BadImageFormatException) { il = null; }
        if (il is null) yield break;
        var position = 0;
        while (position < il.Length)
        {
            var code = il[position] == 0xfe ? TwoByte[il[++position]] : OneByte[il[position]];
            position++;
            if (code.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
                yield return (code, BitConverter.ToInt32(il, position));
            position += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, position),
                _ => 4,
            };
        }
    }

    private static Type[]? Generic(Type? type) => type is { IsGenericType: true } ? type.GetGenericArguments() : null;
    private static Type[]? Generic(MethodBase method) => method.IsGenericMethod ? method.GetGenericArguments() : null;
}
