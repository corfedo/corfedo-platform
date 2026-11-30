using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Tests.Faults;

internal sealed record CrashBuildInput
{
    public required string Completion { get; init; }
    public required EngineArtifactSettings Storage { get; init; }
}

internal static class BuildCompletionCrashProbe
{
    public static async Task<int> RunAsync(IInterceptor interceptor)
    {
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Missing crash-test connection.");
        var input = JsonSerializer.Deserialize<CrashBuildInput>(await Console.In.ReadToEndAsync())
            ?? throw new InvalidOperationException("Missing crash-test invocation.");
        await using var control = await ControlProcess.StartAsync(connection, input.Storage, interceptors: [interceptor]);
        var host = control.Host;
        await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(new CompleteEngineBuild
            { Caller = EngineControlFixture.Caller(), Input = CompleteBuildRequest.Parser.ParseFrom(Convert.FromBase64String(input.Completion)) });
        var destination = host.Services.GetRequiredService<OperationInvoker>();
        var claim = (await host.Services.GetRequiredService<Corfedo.Work.LeaseOperations>()
            .ClaimDueAsync(new Corfedo.Features.Indexing.Recovery.CompletionValidationSource(new EngineIndexingOptions()).Source, 1)).Single();
        await new Corfedo.Features.Indexing.Recovery.CompletionValidationHandler(destination, input.Storage.Create())
            .ProcessAsync(claim.Lease, Guid.ParseExact(claim.Partition!, "D"), default);
        return 3;
    }
}
