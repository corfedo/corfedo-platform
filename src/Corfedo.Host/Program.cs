using Corfedo.Runtime.Persistence;
using Corfedo.Host.Composition;
using Corfedo.Host.Commands;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

if (args is ["describe-api", "--output", var apiOutput])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await ApiContractCommand.WriteAsync(apiOutput, timeout.Token);
    return 0;
}

if (args is ["describe-web-api", "--output", var contractOutput])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await BrowserContractCommand.WriteAsync(contractOutput, timeout.Token);
    return 0;
}

if (args is ["describe-contracts", "--output", var snapshotOutput])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await ContractSnapshotCommand.WriteAsync(snapshotOutput, timeout.Token);
    return 0;
}

if (args is ["describe-configuration", "--output", var configurationOutput])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await DescribeConfigurationCommand.WriteAsync(configurationOutput, timeout.Token);
    return 0;
}

if (args is ["describe-engine-callers", "--trust-domain", var engineTrustDomain, "--output", var engineCallersOutput])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await DescribeEngineCallersCommand.WriteAsync(engineTrustDomain, engineCallersOutput, timeout.Token);
    return 0;
}

// migrate runs with every platform process stopped; migrate --rolling while the previous release's processes keep running. A refusal
// changes nothing and exits 3 with one line on standard error.
if (args is ["migrate"] or ["migrate", "--rolling"])
{
    var configuration = PlatformConfiguration.FromEnvironment();
    var deployment = configuration.DeploymentLogin("the deployment credential");
    var grants = DatabaseGrants.From(configuration);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var migrated = await SchemaMigration.MigrateAsync(deployment, args.Length == 2 ? MigrateMode.Rolling : MigrateMode.Stopped, grants,
        async (product, cancellationToken) =>
        {
            await Corfedo.Features.Repositories.IndexConfigurationValues.RehashAsync(product, cancellationToken);
            await Corfedo.Features.Access.Setup.InstallationInitialization.EnsureAsync(product, cancellationToken);
        }, timeout.Token);
    if (migrated.Outcome == MigrateOutcome.Refused)
    {
        Console.Error.WriteLine("corfedo: " + migrated.Message);
        return 3;
    }
    Console.WriteLine(migrated.Message);
    return 0;
}

if (args is ["artifact-storage", "configure", "--configuration", var storageFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    return await OperatorAsync(ArtifactStorageCommand.RunAsync(storageFile, timeout.Token));
}

if (args is ["artifact-storage", "status", "--configuration", var storageStatusFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    return await OperatorAsync(ArtifactStorageCommand.StatusAsync(storageStatusFile, timeout.Token));
}

if (args is ["recovery", "issue"] or ["recovery", "issue", "--workspace", _])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    return await OperatorAsync(RecoveryCommand.IssueAsync(args.Length == 4 ? args[3] : null, timeout.Token));
}

if (args is ["network-policy", "status" or "clear"] or ["network-policy", "status" or "clear", "--workspace", _])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    return await OperatorAsync(NetworkPolicyCommand.RunAsync(args[1], args.Length == 4 ? args[3] : null, timeout.Token));
}

if (args is ["connections", "apply", "--configuration", var connectionsFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    return await OperatorAsync(ConnectionsCommand.ApplyAsync(connectionsFile, timeout.Token));
}

if (args is ["serving-policy", "configure", "--configuration", var policyFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    return await OperatorAsync(ServingPolicyCommand.RunAsync(policyFile, timeout.Token));
}

if (args is ["serving-status", "--configuration", var servingStatusFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    return await OperatorAsync(ServingStatusCommand.RunAsync(servingStatusFile, timeout.Token));
}

if (args is ["failed-events", "list" or "rerun" or "discard", "--configuration", var failedEventsFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    return await OperatorAsync(FailedEventsCommand.RunAsync(args[1], failedEventsFile, timeout.Token));
}

if (args is ["engine-node", "revoke" or "drain" or "resume" or "status", "--configuration", var engineNodeFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    return await OperatorAsync(EngineNodeCommand.RunAsync(args[1], engineNodeFile, timeout.Token));
}

if (args is ["service-account" or "api-key" or "oauth-connection", var oauthAction, "--configuration", var oauthFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    return await OperatorAsync(OAuthAdministrationCommand.RunAsync(args[0], oauthAction, oauthFile, timeout.Token));
}

if (args is ["installation-secrets", "generate", "--output", var secretsDirectory])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    return await OperatorAsync(InstallationSecretsCommand.WriteDirectoryAsync(secretsDirectory, timeout.Token));
}

if (args is ["installation-secrets", "generate", "--kubernetes-secrets", "--configuration", var kubernetesSecretsFile])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
    return await OperatorAsync(InstallationSecretsCommand.CreateKubernetesSecretsAsync(kubernetesSecretsFile, KubernetesSecrets.ServiceAccountDirectory,
        Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"), Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT"), timeout.Token));
}

if (args is not ["serve", "--profile", var profile])
{
    Console.Error.WriteLine("Usage: Corfedo.Host describe-api --output FILE | describe-web-api --output FILE | describe-contracts --output FILE | describe-configuration --output FILE | describe-engine-callers --trust-domain TD --output FILE | migrate [--rolling] | artifact-storage configure|status --configuration FILE | serving-policy configure --configuration FILE | serving-status --configuration FILE | failed-events list|rerun|discard --configuration FILE | engine-node revoke|drain|resume|status --configuration FILE | recovery issue [--workspace SLUG] | connections apply --configuration FILE | service-account create --configuration FILE | api-key create|set-keys|revoke|status --configuration FILE | oauth-connection revoke|status --configuration FILE | network-policy status|clear [--workspace SLUG] | installation-secrets generate --output DIR | installation-secrets generate --kubernetes-secrets --configuration FILE | serve --profile " + string.Join('|', CompositionExtensions.DeclaredProfiles<PlatformComposition>().Select(p => p.Name)));
    return 2;
}
var builder = WebApplication.CreateBuilder([]);
// ASP.NET Core logs warnings and above in every deployment; request start, routing and result-writing lines stay off the request path.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
var platform = PlatformHost.Configure(builder, profile);

// Database barriers that precede Build: schema compatibility, and workspace host consistency where hosting is composed.
var runtimeConnection = DatabaseConnections.Read(builder.Configuration).Corfedo;
using (var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
    await SchemaMigration.AssertCompatibleAsync(runtimeConnection, startupTimeout.Token);
if (platform.Composes<HostingSettings>())
{
    using var hostingTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await WorkspaceHosts.AssertConsistentAsync(runtimeConnection, Settings.Bind<HostingOptions>(builder.Configuration, required: true), hostingTimeout.Token);
}

var app = builder.Build();
app.UseComposition();
await app.RunAsync();
return 0;

// An operator command whose operation refuses prints the reason and exits 1, as the installer shows it to the operator; any other failure
// keeps its stack trace. A command that returns an exit code exits with it.
static async Task<int> OperatorAsync(Task command)
{
    try
    {
        await command;
        return command is Task<int> exit ? exit.Result : 0;
    }
    catch (Corfedo.Contracts.Execution.OperationFailure failure)
    {
        Console.Error.WriteLine("corfedo: " + failure.Message);
        return 1;
    }
}
