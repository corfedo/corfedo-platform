using Corfedo.Contracts.Configuration;

namespace Corfedo.Contracts.Execution;

public sealed record InvocationLifetimeOptions : ISettings
{
    public static string Section => "Invocation";

    public TimeSpan MaximumUnaryLifetime { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan MaximumStreamLifetime { get; init; } = TimeSpan.FromHours(8);
    public TimeSpan StreamRevalidationCadence { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromSeconds(1);

    public void Validate() => Validate([]);

    /// <summary>Also requires the unary lifetime to exceed each operation budget of <paramref name="unaryBudgets"/>.</summary>
    public void Validate(params TimeSpan[] unaryBudgets)
    {
        if (MaximumUnaryLifetime <= TimeSpan.Zero || MaximumStreamLifetime <= TimeSpan.Zero
            || StreamRevalidationCadence <= TimeSpan.Zero || StreamRevalidationCadence > MaximumStreamLifetime
            || ClockSkew < TimeSpan.Zero || ClockSkew > TimeSpan.FromMinutes(1)
            || unaryBudgets.Any(budget => budget <= TimeSpan.Zero || MaximumUnaryLifetime <= budget))
            throw new InvalidOperationException("Invocation lifetimes must exceed operation budgets and have bounded clock skew and stream revalidation.");
    }

    public DateTimeOffset StreamDeadline(DateTimeOffset now, DateTimeOffset credentialExpiry) =>
        credentialExpiry < now + MaximumStreamLifetime ? credentialExpiry : now + MaximumStreamLifetime;

    public DateTimeOffset UnaryDeadline(DateTimeOffset now, DateTimeOffset credentialExpiry) =>
        credentialExpiry < now + MaximumUnaryLifetime ? credentialExpiry : now + MaximumUnaryLifetime;
}
