using System.Diagnostics;

namespace Corfedo.Testing.Processes;

public sealed record TestProcessResult
{
    public required int ExitCode { get; init; }
    public required string Output { get; init; }
    public string StandardOutput { get; init; } = "";
    public string StandardError { get; init; } = "";
}

public static class TestProcess
{
    public static async Task<TestProcessResult> RunAsync(string executable, string[] arguments,
        IReadOnlyDictionary<string, string> environment, string input, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Test child did not start.");
        using var deadline = new CancellationTokenSource(timeout);
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            // Keep streams distinct so secret-emitting CLIs can prove diagnostics never contaminate credential output.
            var stdout = await output; var stderr = await error;
            return new() { ExitCode = process.ExitCode, Output = stdout + stderr, StandardOutput = stdout, StandardError = stderr };
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
}
