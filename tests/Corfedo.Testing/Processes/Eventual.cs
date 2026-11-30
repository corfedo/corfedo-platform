using System.Diagnostics;

namespace Corfedo.Testing.Processes;

public static class Eventual
{
    public static async Task UntilAsync(Func<Task<bool>> condition, string description, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        Exception? last = null;
        while (watch.Elapsed < (timeout ?? TimeSpan.FromSeconds(10)))
        {
            try { if (await condition()) return; }
            catch (Exception error) { last = error; }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Timed out waiting for {description}. Last failure: {last?.Message}", last);
    }
}
