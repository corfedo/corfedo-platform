using System.Net;
using Corfedo.Contracts.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Corfedo.Host.Commands;

/// <summary>
/// Writes a channel's OpenAPI document offline: the channel component is composed with routing alone on a loopback host without deployment configuration,
/// and the document is read from its OpenAPI document provider.
/// </summary>
internal static class ChannelDescription
{
    private const string Role = "description";

    public static async Task WriteAsync<TComponent>(string document, string output, CancellationToken cancellationToken)
        where TComponent : IComponent, new()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        sources.Clear();
        builder.Configuration.AddInMemoryCollection([new("Roles", Role)]);
        builder.AddTroupe<Definition<TComponent>>();
        await using var app = builder.Build();
        app.UseComposition();
        await app.StartAsync(cancellationToken);
        try
        {
            var description = await app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(document)
                .GetOpenApiDocumentAsync(cancellationToken: cancellationToken);
            using var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            description.SerializeAsV31(new OpenApiJsonWriter(text));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            await File.WriteAllTextAsync(output, text + "\n", cancellationToken);
        }
        finally
        {
            await app.StopAsync(cancellationToken);
        }
    }

    private sealed class Definition<TComponent> : ICompositionDefinition where TComponent : IComponent, new()
    {
        public void Define(ICompositionDefinitionBuilder definition) => definition.Role<DescriptionRole<TComponent>>().Stages(Stages.Order);
    }

    private sealed class DescriptionRole<TComponent> : IRole where TComponent : IComponent, new()
    {
        public static string Name => Role;
        public void Compose(IRoleBuilder role) => role.Requires<Routing>().Requires<TComponent>();
    }
}
