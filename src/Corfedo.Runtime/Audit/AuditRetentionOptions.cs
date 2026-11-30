using Corfedo.Contracts.Configuration;

namespace Corfedo.Runtime.Audit;

/// <summary>How long the deployment keeps audit rows and the request metadata of AI runs; unset keeps them indefinitely.</summary>
public sealed record AuditRetentionOptions : ISettings
{
    public static string Section => "Audit";

    public TimeSpan? Retention { get; init; }

    public void Validate()
    {
        if (Retention < TimeSpan.FromDays(1))
            throw new InvalidOperationException("Audit retention, when set, is at least one day.");
    }
}
