using Corfedo.Troupe;
using Corfedo.Work.PostgreSql;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Persistence.Composition;

/// <summary>
/// Corfedo Work's signals for a component that sends or follows signals without running work, such as the webhooks role recording inbound
/// requests, the product database's change feed signals and the change feed listener. A process that composes the store (<see
/// cref="DurableWork"/>) uses the store's signals; one without it, such as a <c>web</c> or <c>webhooks</c> process, gets the signals alone, over
/// the product pool, where a subscription holds one connection that listens. That login needs no grant on the framework schema <see
/// cref="DurableWork.Schema"/>: a signal is a notification on the store's channel. A signal sent in a transaction records the transaction's
/// ID on the caller's connection, and the sender notifies it on its own connection once that transaction has committed; a rolled-back
/// transaction sends nothing. A signal sent outside a transaction is notified at once.
/// </summary>
public sealed class DurableWorkSignals : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DatabaseConnectionSettings>();
        component.Contribute<PlatformWork>(work =>
        {
            if (!work.HasStore)
                work.Services.AddPostgreSqlSignals(provider => provider.GetRequiredService<DatabasePools>().Product, DurableWork.Schema);
        });
    }
}
