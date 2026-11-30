using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Roles;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Host.Transport;

/// <summary>A caller's declared destination, registered keyed by the caller so the declaration is visible in the manifest.</summary>
public sealed record Destination<THost> where THost : IComponent
{
    public required PlatformRole Owner { get; init; }
}

/// <summary>
/// Declares a sending workload's destinations and registers its keyed <see cref="IGateway"/>. Each destination's route is chosen once from the
/// composition: in process through the workload's local caller when the owner's host is composed here, otherwise over gRPC to
/// <c>Workload:Addresses:&lt;owner&gt;</c> through the process's <see cref="WorkloadChannels"/>, with the process's workload identity and a
/// workload token for the caller role. The address is required exactly when the destination is remote, so a missing one fails composition. A
/// process that composes a caller either calls a remote owner or hosts the owner and its internal listener, so it always reads the workload
/// credentials.
/// </summary>
public static class Calls
{
    public static void Declare(IComponentBuilder component, PlatformRole caller, Action<Destinations> configure)
    {
        if (Workloads.Caller(caller) is null)
            throw new InvalidOperationException($"{PlatformRoles.Name(caller)} sends no invocations.");
        var destinations = new Destinations(component, caller);
        configure(destinations);
        var declared = destinations.Declared.ToArray();
        component.Requires<WorkloadIdentityFiles>();
        component.ReadsConfiguration(WorkloadSettingKeys.TransportProtectedExternally, required: false);
        CertificateFiles.Add(component, CertificateFile.Presented, WorkloadSettingKeys.Certificate);
        component.Services(services =>
        {
            services.TryAddSingleton<WorkloadChannels>();
            services.AddKeyedSingleton<IGateway>(caller, (provider, _) =>
            {
                var composition = provider.GetRequiredService<IComposition>();
                return new WorkloadGateway(provider.GetRequiredService<OperationCatalogue>(), declared.ToDictionary(d => d.Owner, d => d.Included(composition)
                    ? (IGateway)new LocalGateway(provider.GetRequiredService<OperationInvoker>(), Workloads.Caller(caller)!)
                    : new RemoteGateway(provider.GetRequiredService<WorkloadChannels>().Route(caller, d.Owner), provider.GetRequiredService<OperationMethods>())));
            });
        });
        // Remote addresses load at startup.
        component.Check((services, _) =>
        {
            services.GetRequiredKeyedService<IGateway>(caller);
            return Task.CompletedTask;
        });
    }

    public sealed class Destinations
    {
        private readonly IComponentBuilder _component;
        private readonly PlatformRole _caller;
        internal List<Declaration> Declared { get; } = [];
        internal Destinations(IComponentBuilder component, PlatformRole caller)
        {
            _component = component;
            _caller = caller;
        }

        /// <summary>Calls the owner whose host component is <typeparamref name="THost"/>.</summary>
        public Destinations To<THost>() where THost : IComponent
        {
            var name = PlatformRoles.Name(_caller);
            var owner = Corfedo.Generated.Operations.Hosts.Where(host => host.Host == typeof(THost)).Select(host => (PlatformRole?)host.Owner).SingleOrDefault()
                ?? throw new InvalidOperationException($"{name} declares {typeof(THost).Name} as a destination, which hosts no operation owner.");
            _component.ReadsConfigurationUnless<THost>(WorkloadSettingKeys.Address(owner));
            _component.Services(services => services.AddKeyedSingleton(_caller, new Destination<THost> { Owner = owner }));
            Declared.Add(new() { Owner = owner, Included = composition => composition.Includes<THost>() });
            return this;
        }
    }

    internal sealed record Declaration
    {
        public required PlatformRole Owner { get; init; }
        public required Func<IComposition, bool> Included { get; init; }
    }
}

/// <summary>
/// Checks the callers' declarations against the operation catalogue in both directions: a caller declares every owner whose operations are
/// exposed to its role, and every declared owner exposes something to it. Reads only the manifest.
/// </summary>
public sealed class CallsRule : ICompositionRule
{
    private static readonly OperationCatalogue Catalogue = Corfedo.Generated.Operations.Create();

    public IEnumerable<CompositionDiagnostic> Evaluate(CompositionManifest manifest)
    {
        var declared = manifest.Services
            .Where(s => s.Active && s.Key is PlatformRole && s.ServiceType.IsGenericType && s.ServiceType.GetGenericTypeDefinition() == typeof(Destination<>))
            .Select(s => (Caller: (PlatformRole)s.Key!, Owner: Corfedo.Generated.Operations.Hosts.Single(h => h.Host == s.ServiceType.GetGenericArguments()[0]).Owner,
                Declaring: s.Owner))
            .ToArray();
        foreach (var caller in declared.GroupBy(d => d.Caller))
        {
            var owners = caller.Select(d => d.Owner).ToHashSet();
            var declaring = caller.Select(d => d.Declaring).Distinct().ToArray();
            var called = Catalogue.Operations.Where(o => o.Exposure.Contains(caller.Key)).Select(o => o.Owner).ToHashSet();
            foreach (var missing in called.Except(owners).Order())
                yield return new("CFDCALL001", DiagnosticSeverity.Error, $"{PlatformRoles.Name(caller.Key)} may invoke {PlatformRoles.Name(missing)} operations but declares no destination for it.", declaring);
            foreach (var extra in owners.Except(called).Order())
                yield return new("CFDCALL002", DiagnosticSeverity.Error, $"{PlatformRoles.Name(caller.Key)} declares {PlatformRoles.Name(extra)}, which exposes no operation to it.", declaring);
        }
    }
}

/// <summary>Web's destinations.</summary>
public sealed class WebCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.Web, d => d
        .To<GatewayHost>().To<AiApiHost>());
}

/// <summary>The public API's destinations.</summary>
public sealed class ApiCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.Api, d => d
        .To<GatewayHost>().To<AiApiHost>());
}

/// <summary>The MCP server's destinations.</summary>
public sealed class McpCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.Mcp, d => d
        .To<GatewayHost>().To<AiApiHost>());
}

/// <summary>The issuer's destinations: workspace admission and test sign-in recording when it completes a sign-in.</summary>
public sealed class IssuerCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.Issuer, d => d.To<GatewayHost>());
}

/// <summary>The integrations role's destinations: runs for linked users.</summary>
public sealed class IntegrationsCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.Integrations, d => d.To<AiApiHost>());
}

/// <summary>The AI executor's destinations: agent tools and scripts.</summary>
public sealed class AiExecutorCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.AiExecutor, d => d.To<GatewayHost>().To<AiScriptsHost>());
}

/// <summary>The script role's destinations: the agent tools scripts call.</summary>
public sealed class AiScriptsCalls : IComponent
{
    public void Compose(IComponentBuilder component) => Calls.Declare(component, PlatformRole.AiScripts, d => d.To<GatewayHost>());
}
