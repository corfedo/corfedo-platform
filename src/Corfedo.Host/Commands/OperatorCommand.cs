using Corfedo.Contracts.Execution;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Execution;

namespace Corfedo.Host.Commands;

/// <summary>
/// Runs a command's operator process on the deployment credential (<see cref="CommandConfiguration.MigrationConnection"/>): the Operator owner's
/// handlers and what <c>services</c> adds. From startup to shutdown, framework output that would reach standard output goes to standard error;
/// the command writes its result to standard output after the process has stopped.
/// </summary>
internal static class OperatorCommand
{
    /// <param name="command">The command as the operator types it, which names it in errors.</param>
    /// <param name="run">Invokes the command's operations and returns what the command prints.</param>
    public static async Task<T> RunAsync<T>(string command, Action<IServiceCollection> services,
        Func<OperatorInvocation, Task<T>> run, CancellationToken cancellationToken)
    {
        var connection = PlatformConfiguration.FromEnvironment().DeploymentLogin($"the deployment credential for {command}");
        var output = Console.Out;
        try
        {
            Console.SetOut(Console.Error);
            await using var invocation = await OperatorInvocation.StartAsync(connection, command, Corfedo.Generated.Operations.Create(), collection =>
            {
                Corfedo.Generated.Operations.AddHandlers(collection, PlatformRole.Operator);
                services(collection);
            }, cancellationToken);
            return await run(invocation);
        }
        finally
        {
            Console.SetOut(output);
        }
    }

    /// <summary>Runs <paramref name="operation"/> alone in the command's operator process, bound to its tenant when it is a tenant operation.</summary>
    public static Task<T> InvokeAsync<T>(string command, Action<IServiceCollection> services, ISystemOperation<T> operation,
        CancellationToken cancellationToken) =>
        RunAsync(command, services, invocation => invocation.InvokeAsync(operation, cancellationToken).AsTask(), cancellationToken);
}
