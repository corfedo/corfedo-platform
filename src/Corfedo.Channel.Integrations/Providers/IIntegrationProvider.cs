using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Providers;

/// <summary>
/// One provider's part of Integration delivery. Shared code selects it by the provider a request was recorded with, or by the provider of the
/// installation a link request or a delivery belongs to, and never by which provider record holds an ID.
/// </summary>
public interface IIntegrationProvider
{
    IntegrationProvider Provider { get; }

    /// <summary>The client name that runs started through the provider's installations record (<see cref="Corfedo.Contracts.Execution.IntegrationProviders"/>).</summary>
    string ClientName { get; }

    /// <summary>The fixed delegated permissions of runs started through the provider's installations.</summary>
    DelegatedPermissions Permissions { get; }

    /// <summary>
    /// Processes a recorded request of the provider while <paramref name="lease"/> holds it; true when the request waits for its session
    /// (<see cref="Sessions.EnterIntegrationSession"/>), or when the attempt no longer holds the lease and so changed no session.
    /// </summary>
    Task<bool> ProcessAsync(RecordedInboundRequest request, Lease<Guid> lease, CancellationToken cancellationToken);

    /// <summary>The provider's error code of a failed call; null when the failure is not one of the provider's calls.</summary>
    string? ErrorCode(Exception error);

    /// <summary>Tells the requester of a question whose processing gave up that it was not answered, as far as the provider accepts it.</summary>
    Task TellFailedAsync(RecordedInboundRequest request, CancellationToken cancellationToken);

    /// <summary>Rewrites a link request's prompt to say that the account is linked or that the link expired.</summary>
    Task UpdateLinkPromptAsync(LinkPromptState request, CancellationToken cancellationToken);

    /// <summary>
    /// Sends a private message to a user of an eligible installation, for the notice of the removed link <paramref name="eventId"/> names, at
    /// most once for it (<see cref="Sends.SendSteps"/>). A notice the provider did not take is thrown as a transient failure when sending it
    /// later may succeed, and is otherwise logged and not sent again; one whose outcome is unknown is not sent again.
    /// </summary>
    Task NotifyUnlinkedAsync(IntegrationCredential installation, Guid eventId, string externalUserId, string text, CancellationToken cancellationToken);

    /// <summary>The carrying of a claimed delivery's answer while its lease is held.</summary>
    IProviderDelivery Deliver(Lease<Guid> lease, DeliveryRecord record);

    /// <summary>
    /// Clears, in the caller's transaction, the conversation content the provider's records hold for deliveries whose conversation was deleted.
    /// The deliveries may be of any provider; only the provider's own records change.
    /// </summary>
    Task ClearWithdrawnAsync(CorfedoDbContext db, IReadOnlyList<Guid> runIds, CancellationToken cancellationToken);
}

/// <summary>A provider's carrying of one delivery's answer (<see cref="DeliveryHandler"/>).</summary>
public interface IProviderDelivery
{
    /// <summary>Tells the delivery that its conversation was deleted; it closes what the provider shows and ends as withdrawn.</summary>
    void Withdraw();

    /// <summary>
    /// Delivers the answer until the delivery ends, records a failed attempt that gives the delivery back, or the lease is lost
    /// (<see cref="DeliveryLeaseLost"/>).
    /// </summary>
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>A request, link prompt or delivery whose provider this process has no implementation for; handling it cannot succeed.</summary>
public sealed class ProviderUnavailable(string provider) : Exception($"No integration provider {provider} is composed in this process.");

/// <summary>The delegated permissions of runs started through a chat provider's installations.</summary>
public static class IntegrationPermissions
{
    /// <summary>Code reads, and the dependency and security reads the depends_on: and affected_by: qualifiers of search_code need.</summary>
    public static readonly DelegatedPermissions Chat = new()
    {
        Tenant = TenantPermissions.AiInvoke | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite,
        Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead
            | RepositoryPermissions.SecurityRead
    };
}

/// <summary>The codes Corfedo records for failures that are not a provider's.</summary>
public static class IntegrationErrorCodes
{
    public const string Unexpected = "unexpected_error", ProviderUnavailable = "provider_unavailable", InstallationInactive = "installation_inactive",
        RunUnreadable = "run_unreadable";
}

public static class IntegrationProviderSelection
{
    /// <summary>The provider composed for <paramref name="provider"/>; null when this process has none.</summary>
    public static IIntegrationProvider? For(this IEnumerable<IIntegrationProvider> providers, IntegrationProvider provider) =>
        providers.FirstOrDefault(x => x.Provider == provider);

    /// <summary>The provider composed for <paramref name="provider"/>; otherwise a <see cref="ProviderUnavailable"/> failure.</summary>
    public static IIntegrationProvider Require(this IEnumerable<IIntegrationProvider> providers, IntegrationProvider provider) =>
        providers.For(provider) ?? throw new ProviderUnavailable(provider.ToString());

    /// <summary>The provider whose runs record <paramref name="clientName"/>; otherwise a <see cref="ProviderUnavailable"/> failure.</summary>
    public static IIntegrationProvider Named(this IEnumerable<IIntegrationProvider> providers, string clientName) =>
        providers.FirstOrDefault(x => x.ClientName == clientName) ?? throw new ProviderUnavailable(clientName);
}
