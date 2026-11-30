namespace Corfedo.Data.Entities.Intelligence;

/// <summary>
/// Format names of the engine's dependency evidence (<see cref="DependencyFile.Format"/>, listed in the engine's
/// <c>corfedo-deps</c> registry) on which platform rules depend.
/// </summary>
public static class DependencyFormats
{
    public const string GoMod = "go-mod";
    public const string GoSum = "go-sum";
    public const string RequirementsTxt = "requirements-txt";
}
