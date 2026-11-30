using Corfedo.Contracts.Configuration;
using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Corfedo.Runtime.Configuration;

/// <summary>Binding of <see cref="ISettings"/> types outside a composition: commands and the checks that run before the host is built.</summary>
public static class Settings
{
    /// <summary>
    /// Binds <typeparamref name="T"/> from its section and validates it. An absent section yields the defaults, or fails when
    /// <paramref name="required"/>.
    /// </summary>
    public static T Bind<T>(IConfiguration configuration, bool required = false) where T : class, ISettings, new()
    {
        var section = configuration.GetSection(T.Section);
        if (required && !section.Exists())
            throw new InvalidOperationException($"The {T.Section} configuration section is required.");
        var settings = section.Get<T>() ?? new T();
        settings.Validate();
        return settings;
    }
}

/// <summary>The one way a component declares options: the section comes from the type, and its validation runs at startup.</summary>
public static class SettingsDeclarations
{
    /// <summary>
    /// Binds <typeparamref name="T"/> from <c>T.Section</c>, validates it on start and registers the bound value as
    /// <typeparamref name="T"/>. An absent optional section yields the defaults.
    /// </summary>
    public static void Settings<T>(this IContributorBuilder component, bool required = false) where T : class, ISettings, new()
    {
        component.Options<T, SettingsValidation<T>>(T.Section, (section, settings) => section.Bind(settings), required);
        component.Services(services => services.AddSingleton(provider => provider.GetRequiredService<IOptions<T>>().Value));
    }
}

/// <summary>Reports an <see cref="ISettings.Validate"/> failure as an options validation failure.</summary>
internal sealed class SettingsValidation<T> : IValidateOptions<T> where T : class, ISettings
{
    public ValidateOptionsResult Validate(string? name, T options)
    {
        try
        {
            options.Validate();
            return ValidateOptionsResult.Success;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        { return ValidateOptionsResult.Fail(exception.Message); }
    }
}
