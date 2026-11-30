using Corfedo.Contracts.Configuration;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Corfedo.Runtime.Tests.Configuration;

public sealed class SettingsTests
{
    [Fact]
    public async Task An_absent_optional_section_yields_the_defaults_as_the_bound_value()
    {
        using var host = await StartAsync("optional", []);
        var settings = host.Services.GetRequiredService<LimitSettings>();
        Assert.Equal(5, settings.Limit);
        Assert.Same(host.Services.GetRequiredService<IOptions<LimitSettings>>().Value, settings);
    }

    [Fact]
    public async Task A_component_reads_its_settings_from_the_section_the_type_names()
    {
        using var host = await StartAsync("required", new() { ["Test:Limits:Limit"] = "7" });
        Assert.Equal(7, host.Services.GetRequiredService<LimitSettings>().Limit);
        var read = Assert.Single(host.Services.GetRequiredService<IComposition>().Manifest.Configuration, r => r.OptionsType == typeof(LimitSettings));
        Assert.Equal(("Test:Limits", true), (read.Section, read.Required));
    }

    [Fact]
    public void A_missing_required_section_fails_composition()
    {
        var error = Assert.Throws<CompositionException>(() => Builder("required", []).AddTroupe<SettingsComposition>());
        Assert.Contains(error.Diagnostics, d => d.Code == "TRP005" && d.Message.Contains("Test:Limits", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_settings_fail_the_start_with_their_validation_message()
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => StartAsync("optional", new() { ["Test:Limits:Limit"] = "11" }));
        Assert.Contains("Test:Limits:Limit must be between 1 and 10.", error.Failures);
    }

    [Fact]
    public void Bind_reads_the_section_of_the_type_and_validates_it()
    {
        Assert.Equal(7, Settings.Bind<LimitSettings>(Configuration(new() { ["Test:Limits:Limit"] = "7" })).Limit);
        Assert.Equal(5, Settings.Bind<LimitSettings>(Configuration([])).Limit);
        Assert.Equal("The Test:Limits configuration section is required.",
            Assert.Throws<InvalidOperationException>(() => Settings.Bind<LimitSettings>(Configuration([]), required: true)).Message);
        Assert.Equal("Test:Limits:Limit must be between 1 and 10.",
            Assert.Throws<InvalidOperationException>(() => Settings.Bind<LimitSettings>(Configuration(new() { ["Test:Limits:Limit"] = "0" }))).Message);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static HostApplicationBuilder Builder(string role, Dictionary<string, string?> values)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.Configuration.AddInMemoryCollection(values);
        builder.Configuration["Roles"] = role;
        return builder;
    }

    private static async Task<IHost> StartAsync(string role, Dictionary<string, string?> values)
    {
        var builder = Builder(role, values);
        builder.AddTroupe<SettingsComposition>();
        var host = builder.Build();
        try { await host.StartAsync(TestContext.Current.CancellationToken); }
        catch { host.Dispose(); throw; }
        return host;
    }

    private sealed record LimitSettings : ISettings
    {
        public static string Section => "Test:Limits";
        public int Limit { get; init; } = 5;

        public void Validate()
        {
            if (Limit is < 1 or > 10) throw new InvalidOperationException("Test:Limits:Limit must be between 1 and 10.");
        }
    }

    private sealed class SettingsComposition : ICompositionDefinition
    {
        public void Define(ICompositionDefinitionBuilder definition) => definition.Role<OptionalRole>().Role<RequiredRole>();
    }

    private sealed class OptionalRole : IRole
    {
        public static string Name => "optional";
        public void Compose(IRoleBuilder role) => role.Requires<OptionalLimits>();
    }

    private sealed class RequiredRole : IRole
    {
        public static string Name => "required";
        public void Compose(IRoleBuilder role) => role.Requires<RequiredLimits>();
    }

    private sealed class OptionalLimits : IComponent
    {
        public void Compose(IComponentBuilder component) => component.Settings<LimitSettings>();
    }

    private sealed class RequiredLimits : IComponent
    {
        public void Compose(IComponentBuilder component) => component.Settings<LimitSettings>(required: true);
    }
}
