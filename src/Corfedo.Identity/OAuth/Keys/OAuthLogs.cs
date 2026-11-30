using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Identity.OAuth.Keys;

internal static class OAuthLogs
{
    // Request diagnostics and protocol traces include credentials and callback queries. Every configured rule retains
    // the Warning floor for these categories, including provider-specific and more-specific category overrides.
    internal static void Redact(IServiceCollection services) => services.PostConfigure<LoggerFilterOptions>(filters =>
    {
        string[] protectedCategories = ["Microsoft.AspNetCore.Hosting.Diagnostics", "OpenIddict", "Microsoft.AspNetCore.Authentication.OpenIdConnect", "ModelContextProtocol"];
        for (var i = 0; i < filters.Rules.Count; i++)
        {
            var rule = filters.Rules[i];
            filters.Rules[i] = new LoggerFilterRule(rule.ProviderName, rule.CategoryName, rule.LogLevel,
                (provider, category, level) => (!protectedCategories.Any(x => category?.StartsWith(x, StringComparison.Ordinal) == true) || level >= LogLevel.Warning)
                    && (rule.Filter?.Invoke(provider, category, level) ?? true));
        }
        foreach (var category in protectedCategories)
            filters.Rules.Add(new LoggerFilterRule(null, category, LogLevel.Warning, null));
    });
}
