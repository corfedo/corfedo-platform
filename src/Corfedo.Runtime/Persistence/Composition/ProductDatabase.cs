using Corfedo.Runtime.Execution.Composition;
using Corfedo.Troupe;

namespace Corfedo.Runtime.Persistence.Composition;

/// <summary>
/// The product database of every process over the runtime credential (<see cref="DatabaseConnectionSettings"/>). It is invocation-scoped:
/// the product context's access scope, the current actor and authorization, and the audit source come from the current invocation's
/// <see cref="Execution.InvocationContext"/> (<see cref="OperationInvocation"/>). Its contexts signal committed change feed rows
/// (<see cref="Changes.ChangeFeedSignals"/>) through Corfedo Work's signals (<see cref="DurableWorkSignals"/>).
/// </summary>
public sealed class ProductDatabase : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DatabaseConnectionSettings>().Requires<OperationInvocation>().Requires<DurableWorkSignals>();
        component.Services(services => services.AddTenantPersistence());
    }
}
