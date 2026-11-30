using Corfedo.Ai.Prompts;

namespace Corfedo.Ai.Tests.Faults;

/// <summary>Dispatches the test-launched fault children; every other argument goes to the xUnit runner.</summary>
internal static class Program
{
    public const int ExecutorKilled = 75;
    public const string WaitingTask = "Find where the index is uploaded.";
    public static readonly string[] FanOutTasks = ["Find the index writer.", "Find the index reader."];

    public static async Task<int> Main(string[] args)
    {
        if (args is not [("kill-agent-executor" or "kill-agent-executor-waiting" or "kill-agent-executor-fan-out") and var fault, .. var rest]
            || rest is not ([] or ["split"]))
            return await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Missing crash-test connection.");
        var authentication = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_AUTHENTICATION")
            ?? throw new InvalidOperationException("Missing crash-test authentication connection.");
        // An executor that claims the queued instance and exits while its model call streams: no release, no further renewal. Waiting, the
        // root agent first delegates a task and calls a client tool, and the executor exits while the subagent's model call streams; the
        // root's await commits within milliseconds of its step, and the delay leaves a margin for it. Fanning out, the root delegates two
        // tasks and the executor exits once both subagents' model calls stream. Split, the process hosts AI Executor alone.
        var exit = () => Environment.Exit(ExecutorKilled);
        var streaming = 0;
        var model = fault switch
        {
            "kill-agent-executor" => new ScriptedModel().Hold(started: exit),
            "kill-agent-executor-waiting" => new ScriptedModel()
                .Call((CoreTools.Delegate, new() { ["task"] = WaitingTask }), (ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "a.cs" }))
                .Route(WaitingTask, new ScriptedModel().Hold(started: () => { Thread.Sleep(500); exit(); })),
            _ => FanOutTasks.Aggregate(new ScriptedModel().Call([.. FanOutTasks.Select(task => (CoreTools.Delegate, new Dictionary<string, object?> { ["task"] = task }))]),
                (model, task) => model.Route(task, new ScriptedModel().Hold(started: () =>
                {
                    if (Interlocked.Increment(ref streaming) < FanOutTasks.Length) return;
                    Thread.Sleep(500);
                    exit();
                })))
        };
        using var host = await ExecutionTestHost.StartAsync(connection, authentication, model, options: ExecutionTestHost.Fast, executorOnly: rest is ["split"]);
        await Task.Delay(TimeSpan.FromSeconds(60));
        return 3;
    }
}
