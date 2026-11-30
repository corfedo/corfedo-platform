using System.Net;
using System.Text.Json.Nodes;
using Corfedo.Channel.Api.Composition;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe.AspNetCore;
using Corfedo.Troupe.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Corfedo.Host.Commands;
using Corfedo.Testing.Processes;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class DescribeApiCommandTests
{
    [Fact]
    public async Task Offline_description_uses_served_catalogue_security_and_strict_wire_metadata()
    {
        var root = Path.Combine(Path.GetTempPath(), "corfedo-api-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var output = Path.Combine(root, "api-v1.json");
            var generated = await TestProcess.RunAsync("dotnet", [typeof(OAuthAdministrationCommand).Assembly.Location, "describe-api", "--output", output],
                new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Corfedo"] = "unreachable", ["CORFEDO_ConnectionStrings__Migration"] = "unreachable",
                    ["CORFEDO_ConnectionStrings__Runtime"] = "unreachable", ["CORFEDO_Profile"] = "unsupported" }, "", TimeSpan.FromSeconds(30));
            Assert.True(generated.ExitCode == 0, generated.Output);
            var text = await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        { Args = [], ApplicationName = typeof(Corfedo.Host.Commands.OAuthAdministrationCommand).Assembly.GetName().Name });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.ComposeForTest<PlatformComposition>(root => root.Requires<Routing>().Requires<PublicApiDescription>());
            await using var app = builder.Build();
            app.UseComposition();
            await app.StartAsync(TestContext.Current.CancellationToken);
            var description = await app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("api-v1")
                .GetOpenApiDocumentAsync(cancellationToken: TestContext.Current.CancellationToken);
            using var serialized = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            description.SerializeAsV31(new OpenApiJsonWriter(serialized));
            await app.StopAsync(TestContext.Current.CancellationToken);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(text), JsonNode.Parse(serialized.ToString())), "Offline and in-process descriptions must match.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
