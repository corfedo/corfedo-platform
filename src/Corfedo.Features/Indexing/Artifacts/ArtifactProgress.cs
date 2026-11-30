namespace Corfedo.Features.Indexing.Artifacts;

public sealed class MissingEngineArtifactException(byte[] hash) : IOException("Received engine artifact is positively missing.")
{
    public byte[] ArtifactHash { get; } = hash;
}
public sealed class ArtifactIntegrityException() : Exception("Engine artifact bytes differ from their reference.");

/// <summary>The idle budget of one artifact operation: cancels after 60 seconds without byte progress.</summary>
public sealed class ArtifactProgressBudget : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(60);
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationTokenRegistration _outer;
    public CancellationToken Token => _cancellation.Token;
    /// <summary>Starts the budget; <paramref name="time"/> runs its idle timer, the system clock by default.</summary>
    public ArtifactProgressBudget(CancellationToken cancellationToken, TimeProvider? time = null)
    {
        _cancellation = new CancellationTokenSource(Idle, time ?? TimeProvider.System);
        _outer = cancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _cancellation);
    }
    public void Progress()
    {
        Token.ThrowIfCancellationRequested();
        _cancellation.CancelAfter(Idle);
    }
    public void Dispose()
    {
        _outer.Dispose();
        _cancellation.Dispose();
    }
}

/// <summary>Bounds each read and refreshes the storage budget only when bytes progress.</summary>
internal sealed class ArtifactProgressStream(Stream inner, ArtifactProgressBudget budget) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] buffer, int offset, int count)
    {
        budget.Token.ThrowIfCancellationRequested();
        var read = inner.Read(buffer, offset, Math.Min(count, 65536));
        if (read > 0) budget.Progress(); return read;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        budget.Token.ThrowIfCancellationRequested();
        var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, 65536)], cancellationToken);
        if (read > 0) budget.Progress(); return read;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void Flush() => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
