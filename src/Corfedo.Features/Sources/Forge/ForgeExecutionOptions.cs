using Corfedo.Contracts.Configuration;

namespace Corfedo.Features.Sources.Forge;

public sealed record ForgeExecutionOptions : ISettings
{
    public static string Section => "Sources:Forge:Execution";

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan OperationBudget { get; init; } = TimeSpan.FromSeconds(125);

    public void Validate()
    {
        // Revision resolution performs four sequential forge requests; the total also includes database steps.
        if (RequestTimeout <= TimeSpan.Zero || OperationBudget <= RequestTimeout * 4)
            throw new InvalidOperationException("The forge operation budget must exceed four request timeouts.");
    }
}
