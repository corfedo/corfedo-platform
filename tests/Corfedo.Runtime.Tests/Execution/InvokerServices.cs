using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Composition;
using Corfedo.Troupe.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Runtime.Tests.Execution;

/// <summary>
/// <see cref="OperationInvocation"/> with only this assembly's handlers, composed through <see cref="ProductDatabase"/>, which registers the
/// <see cref="IApplicationAccess"/> that tenant operations checked before their handler resolve. Their checks record in the
/// <see cref="AccessJournal"/> through a test-owned replacement of it; the generated catalogue also covers referenced production operations.
/// The database is configured and never contacted.
/// </summary>
public static class InvokerServices
{
    public static InvocationCaller Sender { get; } = new(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser);

    public static IHost Build(HostedOwners roles, GatewayAdmission? admission = null) =>
        ComponentHost.Build<ProductDatabase>(new Dictionary<string, string?> { ["ConnectionStrings:Corfedo"] = "Host=localhost;Database=corfedo" },
            services =>
            {
                var generated = new ServiceCollection();
                Corfedo.Testing.Execution.TestCatalogue.Register(generated, roles, Corfedo.Generated.Operations.AddCatalogue, Corfedo.Generated.Operations.AddHandlers);
                foreach (var service in generated.Where(x => x.ImplementationType?.Assembly == typeof(InvokerServices).Assembly)) services.Add(service);
                services.AddSingleton(roles).AddSingleton(Corfedo.Generated.Operations.Create()).AddSingleton<AccessJournal>().AddSingleton<HeldGate>();
            },
            builder =>
            {
                builder.ReplaceForTest<IApplicationAccess>(ComponentHost.Owner, ServiceDescriptor.Scoped<IApplicationAccess, JournalAccess>());
                if (admission is not null) builder.ReplaceForTest<GatewayAdmission>(ComponentHost.Owner, ServiceDescriptor.Singleton(admission));
            });
}
