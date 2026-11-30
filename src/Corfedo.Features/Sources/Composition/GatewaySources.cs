using Corfedo.Contracts.Execution;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using ForgeAdapters = Corfedo.Features.Sources.Forge.Composition.ForgeAdapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Corfedo.Features.Sources.Composition;

/// <summary>
/// The Gateway's Sources share: the forge adapters of the connection and discovery operations, whose operation budget
/// (<c>Sources:Forge:Execution</c>) the invocation lifetimes must exceed, and the product secrets that hold forge credentials.
/// </summary>
public sealed class GatewaySources : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ForgeAdapters>().Requires<ProductSecrets>().Requires<OperationInvocation>().Requires<DurableEvents>();
        component.Services(services => services.AddSingleton<IValidateOptions<InvocationLifetimeOptions>, ForgeLifetimes>());
    }
}

/// <summary>The unary invocation lifetime exceeds the operation budget of the forge operations (<c>Sources:Forge:Execution</c>).</summary>
internal sealed class ForgeLifetimes(IOptions<ForgeExecutionOptions> forge) : IValidateOptions<InvocationLifetimeOptions>
{
    public ValidateOptionsResult Validate(string? name, InvocationLifetimeOptions options)
    {
        try
        {
            options.Validate(forge.Value.OperationBudget);
        }
        catch (InvalidOperationException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
        return ValidateOptionsResult.Success;
    }
}
