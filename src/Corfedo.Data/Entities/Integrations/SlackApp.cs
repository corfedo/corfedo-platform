namespace Corfedo.Data.Entities.Integrations;

public enum SlackAppIngress { Http = 0, Socket = 1 }

/// <summary>
/// The Slack part of an <see cref="IntegrationApp"/>, 1:1 by app ID: how it receives requests, Slack's app identity and its credentials. A
/// deployment app has no tenant: role configuration holds its credentials and the row holds its identity only. A tenant app holds its
/// credentials in secret envelopes of the app's tenant: the OAuth client secret and the app-level token in tenant envelopes, the signing
/// secret in a verification envelope, the only envelope the webhooks role reads. Slack's app ID is unique across the deployment once entered.
/// </summary>
public sealed class SlackApp
{
    public Guid AppId { get; set; }
    /// <summary>The app's tenant, as on its <see cref="IntegrationApp"/>; the secret envelopes belong to it.</summary>
    public Guid? TenantId { get; set; }
    public SlackAppIngress Ingress { get; set; }
    /// <summary>Slack's <c>api_app_id</c>.</summary>
    public string? SlackAppId { get; set; }
    public string? ClientId { get; set; }
    public Guid? ClientSecretId { get; set; }
    public Guid? SigningSecretId { get; set; }
    public Guid? AppTokenSecretId { get; set; }
}

/// <summary>
/// One of a Socket Mode app's connection slots, held by one integrations process until <see cref="ExpiresAt"/>. Each claim advances
/// <see cref="Generation"/>; a connection records inbound requests only while its owner and generation still hold the slot.
/// </summary>
public sealed class SlackSocketLease
{
    public const int MaximumSlots = 10;

    public Guid AppId { get; set; }
    public int Slot { get; set; }
    public Guid OwnerId { get; set; }
    public long Generation { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
