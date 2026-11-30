using System.Reflection;
using Corfedo.Host.Composition;
using Corfedo.Work;

namespace Corfedo.Host.Tests.Composition;

[Trait("Category", "Unit")]
public sealed class JobCatalogueTests
{
    // Definitions that the Worker requests but runs in no handler.
    private static readonly IReadOnlyCollection<string> RequestOnlyKeys = [];

    // The profiles of the roles that run Corfedo Work jobs: the Worker's jobs, Control's fleet and indexing jobs, the
    // integrations role's session release and link prompt updates, the AI API's purges, the AI executors' deadline recovery, the SCIM role's
    // application of staged directory users and the Gateway's search history purge, and the subscriptions each of them runs.
    private static readonly string[] JobProfiles = ["worker", "control", "integrations", "ai-api", "ai-executor", "scim", "gateway"];

    [Fact]
    public void Job_roles_register_every_handler_and_every_definition_key_is_unique_and_run_or_request_only()
    {
        var types = ProductAssemblies().SelectMany(x => x.GetTypes()).ToArray();
        var handlers = types.Where(type => !type.IsAbstract && HandledArgs(type).Any()).ToHashSet();
        Assert.NotEmpty(handlers);
        var profiles = JobProfiles.ToDictionary(profile => profile, profile =>
        {
            var builder = ServingProfiles.Builder(Path.GetTempPath(), profile);
            PlatformHost.Configure(builder, profile);
            var registered = builder.Services.Where(d => d.ServiceType == typeof(JobDefinitionRegistration))
                .Select(d => ((JobDefinitionRegistration)d.ImplementationInstance!).Definition.Key).ToHashSet();
            var run = builder.Services.Where(d => d.ImplementationType is { } type && handlers.Contains(type)).Select(d => d.ImplementationType!).ToHashSet();
            return (Registered: registered, Run: run);
        });
        Assert.Equal(handlers.Select(x => x.FullName).Order(), profiles.Values.SelectMany(x => x.Run).Select(x => x.FullName).Order());

        var definitions = types.SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(field => field.FieldType.IsAssignableTo(typeof(JobDefinition)))
            .Select(field => (JobDefinition)field.GetValue(null)!).ToArray();
        Assert.Equal(definitions.Length, definitions.Select(x => x.Key).Distinct().Count());
        Assert.All(definitions, definition =>
        {
            Assert.True(profiles.Values.Any(x => x.Registered.Contains(definition.Key)), $"Job {definition.Key} is not registered in a job role.");
            Assert.True(profiles.Values.Any(x => x.Registered.Contains(definition.Key) && x.Run.SelectMany(HandledArgs).Contains(Args(definition)))
                || RequestOnlyKeys.Contains(definition.Key), $"Job {definition.Key} has no handler where it is registered and is not listed as request-only.");
        });
        Assert.DoesNotContain(definitions, x => RequestOnlyKeys.Contains(x.Key) && handlers.SelectMany(HandledArgs).Contains(Args(x)));
    }

    // The argument types a job handler or a subscription's event handler runs; none for another type.
    private static IEnumerable<Type> HandledArgs(Type type) => type.GetInterfaces()
        .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() is var generic
            && (generic == typeof(IJobHandler<>) || generic == typeof(Corfedo.Runtime.Scheduling.Events.IEventHandler<>)))
        .Select(contract => contract.GetGenericArguments()[0]);

    private static Type Args(JobDefinition definition)
    {
        for (var type = definition.GetType(); type is not null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(JobDefinition<>)) return type.GetGenericArguments()[0];
        throw new InvalidOperationException($"{definition.Key} has no argument type.");
    }

    // Every product assembly the host composes, including those that only request jobs; Corfedo Work's own jobs are not the product's.
    private static IEnumerable<Assembly> ProductAssemblies()
    {
        var found = new Dictionary<string, Assembly>();
        var pending = new Queue<Assembly>([typeof(Corfedo.Host.Process.CertificateExpiry).Assembly]);
        while (pending.TryDequeue(out var assembly))
        {
            if (!found.TryAdd(assembly.GetName().Name!, assembly)) continue;
            foreach (var reference in assembly.GetReferencedAssemblies().Where(x => x.Name!.StartsWith("Corfedo.", StringComparison.Ordinal)
                && !x.Name.StartsWith("Corfedo.Work", StringComparison.Ordinal)))
                pending.Enqueue(Assembly.Load(reference));
        }
        return found.Values;
    }
}
