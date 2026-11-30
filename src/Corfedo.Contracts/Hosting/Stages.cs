namespace Corfedo.Contracts.Hosting;

/// <summary>The middleware stages of a serving process, in the order the platform composition declares them.</summary>
public static class Stages
{
    public const string Routing = "routing", Internal = "internal", ApiErrors = "api-errors", Hosts = "hosts", OAuth = "oauth", WebApi = "web-api",
        Authentication = "authentication", Admission = "admission", Authorization = "authorization", Assets = "assets";

    /// <summary>The stages in the order they run; each read returns a new array.</summary>
    public static string[] Order => [Routing, Internal, ApiErrors, Hosts, OAuth, WebApi, Authentication, Admission, Authorization, Assets];
}
