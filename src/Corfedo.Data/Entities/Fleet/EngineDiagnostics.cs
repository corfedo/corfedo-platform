namespace Corfedo.Data.Entities.Fleet;

/// <summary>Bounds of the load diagnostics search nodes report: a lowercase code such as <c>invalid-artifact</c> and a short message.</summary>
public static class EngineDiagnostics
{
    public const int MaxCodeLength = 64;
    public const int MaxMessageLength = 256;

    public static bool Valid(string code, string message) =>
        code.Length is > 0 and <= MaxCodeLength && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
        && message.Length <= MaxMessageLength && !message.Any(char.IsControl);
}

/// <summary>The diagnostic an observed placement stores from the node's latest exactly matching report.</summary>
public interface IObservedDiagnostic
{
    /// <summary>The node's diagnostic for a loading or failed placement; cleared when it is ready.</summary>
    string? DiagnosticCode { get; set; }
    string? DiagnosticMessage { get; set; }
    /// <summary>First report of the current diagnostic code.</summary>
    DateTimeOffset? FailureObservedAt { get; set; }
}
