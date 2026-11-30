namespace Corfedo.Host.Composition;

/// <summary>
/// The platform's configuration from the environment: every key arrives as a <c>CORFEDO_</c>-prefixed variable with
/// <c>__</c> as the section separator, such as <c>CORFEDO_ConnectionStrings__Migration</c>.
/// </summary>
public static class PlatformConfiguration
{
    public const string EnvironmentPrefix = "CORFEDO_";

    /// <summary>Configuration of the operator commands, read from the prefixed environment only.</summary>
    public static IConfiguration FromEnvironment() => new ConfigurationBuilder().AddEnvironmentVariables(EnvironmentPrefix).Build();

    /// <summary>The value of <paramref name="key"/>, or a failure that names its environment variable.</summary>
    public static string Required(this IConfiguration configuration, string key, string purpose) =>
        configuration[key] is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"Set {Variable(key)} to {purpose}.");

    private static string Variable(string key) => EnvironmentPrefix + key.Replace(":", "__", StringComparison.Ordinal);
}
