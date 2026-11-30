using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Security;

using Corfedo.Host.Composition;

namespace Corfedo.Host.Commands;

/// <summary><c>connections apply</c>: applies the deployment's managed sign-in connections.</summary>
public static class ConnectionsCommand
{
    public static async Task ApplyAsync(string configurationPath, CancellationToken cancellationToken)
    {
        var environment = PlatformConfiguration.FromEnvironment();
        var configuration = JsonSerializer.Deserialize<ManagedConnectionsConfiguration>(await File.ReadAllTextAsync(configurationPath, cancellationToken),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("A managed connections configuration is required.");
        configuration.Validate();
        using var encryption = SecretKeyDirectory.Load(Settings.Bind<SecretKeyOptions>(environment, required: true).KeyDirectory);
        var directory = Path.GetDirectoryName(Path.GetFullPath(configurationPath))!;
        var secrets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            foreach (var entry in configuration.Connections)
                secrets[entry.Key] = await File.ReadAllBytesAsync(Path.Combine(directory, entry.ClientSecretFile), cancellationToken);
            var result = await OperatorCommand.RunAsync("connections apply", services => services.AddSingleton(encryption).AddScoped<SecretStorage>(),
                async invocation =>
                {
                    var tenant = await invocation.InvokeAsync(new ResolveManagedConnectionsWorkspace(), cancellationToken);
                    return await invocation.InvokeAsync(new ApplyManagedSignInConnections { TenantId = tenant, Configuration = configuration, ClientSecrets = secrets },
                        cancellationToken);
                }, cancellationToken);
            Console.WriteLine($"Managed sign-in connections applied: {result.Created} created, {result.Changed} changed, {result.Disabled} disabled, {result.Unchanged} unchanged.");
        }
        finally
        {
            foreach (var secret in secrets.Values) CryptographicOperations.ZeroMemory(secret);
        }
    }
}
