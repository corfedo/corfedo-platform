using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Corfedo.Host.Commands;

namespace Corfedo.Testing.Hosting.Processes;

/// <summary>Runs the real Host executable with a serving profile and environment configuration, as a deployment would.</summary>
public sealed class HostProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly TaskCompletionSource<Uri> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private HostProcess(string[] arguments, IReadOnlyDictionary<string, string> environment)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(OAuthAdministrationCommand).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["CORFEDO_Kestrel__Endpoints__public__Url"] = "http://127.0.0.1:0";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Capture(e.Data);
        _process.ErrorDataReceived += (_, e) => Capture(e.Data);
        _process.Exited += (_, _) => _exited.TrySetResult();
    }

    public string Output { get { lock (_output) return _output.ToString(); } }
    public int ExitCode => _process.ExitCode;
    public Task Exited => _process.WaitForExitAsync();

    public static HostProcess Start(string[] arguments, IReadOnlyDictionary<string, string> environment)
    {
        var host = new HostProcess(arguments, environment);
        host._process.Start();
        host._process.BeginOutputReadLine();
        host._process.BeginErrorReadLine();
        return host;
    }

    /// <summary>The loopback address Kestrel reports once the host is listening, or a failure if the process exits first.</summary>
    public async Task<Uri> ListeningAsync(TimeSpan timeout)
    {
        var finished = await Task.WhenAny(_listening.Task, _exited.Task, Task.Delay(timeout));
        if (finished == _listening.Task) return await _listening.Task;
        throw new InvalidOperationException($"The host did not start listening ({(finished == _exited.Task ? $"exit {_process.ExitCode}" : "timeout")}).\n{Output}");
    }

    private void Capture(string? line)
    {
        if (line is null) return;
        lock (_output) _output.AppendLine(line);
        if (Regex.Match(line, @"Now listening on: (http://127\.0\.0\.1:\d+)") is { Success: true } match) _listening.TrySetResult(new(match.Groups[1].Value));
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); }
        _process.Dispose();
    }
}
