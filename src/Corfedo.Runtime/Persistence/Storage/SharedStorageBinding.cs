using System.Runtime.CompilerServices;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Persistence.Storage;

/// <summary>
/// A process's shared storage (<see cref="StorageOptions"/>) bound to the installation's active storage identity
/// (<see cref="SharedStorageIdentity"/>), which it reads from the database. Before a configuration has activated the identity every
/// storage call fails with an <see cref="IOException"/> saying that storage is not configured. The first use verifies the namespace's
/// marker against the identity, which the process then keeps; <see cref="VerifyAsync"/> reads the identity again and verifies the
/// marker. Once the process finds another identity in the database or in the marker, or a claim for another target, all of its further
/// storage work fails.
/// </summary>
public sealed class SharedStorageBinding(StorageOptions options, DbContextOptions<CorfedoDbContext> database, ILogger<SharedStorageBinding> logger)
    : IStorageDriver
{
    private readonly SemaphoreSlim _binding = new(1, 1);
    private volatile IStorageDriver? _driver;
    private volatile Exception? _failure;
    private Guid _identity;
    private readonly Lazy<StorageTarget> _target = new(options.Target);

    /// <summary>
    /// Whether the identity is active, read from the database until the process has bound it; the namespace is not touched. A process
    /// whose storage failed throws.
    /// </summary>
    public async Task<bool> ActiveAsync(CancellationToken cancellationToken)
    {
        ThrowIfFailed();
        if (_driver is not null) return true;
        return await ReadActiveAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// Whether the process may hand out storage authority now: the identity is active and the namespace's marker holds it (<see cref="VerifyAsync"/>).
    /// False before configuration, after a failure and while the namespace cannot be verified, such as a missing marker of an unmounted
    /// volume; only another identity closes the process's storage for good.
    /// </summary>
    public async Task<bool> ReadyAsync(CancellationToken cancellationToken)
    {
        if (_failure is not null) return false;
        try
        {
            await VerifyAsync(cancellationToken);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// At startup, verifies an object store's marker when the identity is active; a directory is verified on every operation instead. A
    /// process starts before configuration too.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await ReadActiveAsync(cancellationToken) is null)
        {
            logger.NotConfigured();
            return;
        }

        if (!options.OnFilesystem()) await VerifyAsync(cancellationToken);
    }

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        var driver = await BoundAsync(cancellationToken);
        var identity = await ReadActiveAsync(cancellationToken);
        if (identity != _identity) throw Fail(new StorageIdentityMismatchException(identity is { } other
            ? $"The installation's storage identity changed from {_identity:D} to {other:D}."
            : $"The installation's storage identity {_identity:D} is no longer active."));
        await Use(driver, x => x.VerifyAsync(cancellationToken));
    }

    public StorageVolume? Volume()
    {
        ThrowIfFailed();
        var driver = _driver ?? throw NotConfigured();
        try
        {
            return driver.Volume();
        }
        catch (StorageIdentityMismatchException error)
        {
            throw Fail(error);
        }
    }

    public async Task PutAsync(string key, Stream content, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken) =>
        await Use(await BoundAsync(cancellationToken), x => x.PutAsync(key, content, sha256, cancellationToken));

    public async Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken) =>
        await Use(await BoundAsync(cancellationToken), x => x.HeadAsync(key, cancellationToken));

    public async Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) =>
        await Use(await BoundAsync(cancellationToken), x => x.OpenReadAsync(key, cancellationToken));

    public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!StorageKeys.ValidPrefix(prefix))
            throw new ArgumentException("Invalid storage prefix.", nameof(prefix));
        var driver = await BoundAsync(cancellationToken);
        await using var items = driver.ListAsync(prefix, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            ThrowIfFailed();
            if (!await Use(driver, _ => items.MoveNextAsync().AsTask())) yield break;
            // Another use of the storage can find a failure while this listing waits.
            ThrowIfFailed();
            yield return items.Current;
        }
    }

    public async Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken) =>
        await Use(await BoundAsync(cancellationToken), x => x.DeleteAsync(keys, cancellationToken));

    public async Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken) =>
        await Use(await BoundAsync(cancellationToken), x => x.DeletePrefixAsync(prefix, cancellationToken));

    public void Dispose()
    {
        _driver?.Dispose();
        _binding.Dispose();
    }

    private async Task<IStorageDriver> BoundAsync(CancellationToken cancellationToken)
    {
        ThrowIfFailed();
        if (_driver is { } bound) return bound;
        await _binding.WaitAsync(cancellationToken);
        try
        {
            ThrowIfFailed();
            if (_driver is { } raced) return raced;
            var identity = await ReadActiveAsync(cancellationToken) ?? throw NotConfigured();
            var driver = StorageDrivers.Create(options, identity);
            try
            {
                await Use(driver, x => x.VerifyAsync(cancellationToken));
            }
            catch
            {
                driver.Dispose();
                throw;
            }

            _identity = identity;
            _driver = driver;
            return driver;
        }
        finally
        {
            _binding.Release();
        }
    }

    // The active identity of this process's target; a claim for another target fails the process's storage.
    private async Task<Guid?> ReadActiveAsync(CancellationToken cancellationToken)
    {
        SharedStorageClaim? claim;
        await using (var db = new CorfedoDbContext(database, new() { Kind = DatabaseAccessKind.System }))
            claim = await SharedStorageIdentity.ReadAsync(db, cancellationToken);
        if (claim?.ActivatedAt is null) return null;
        if (!SharedStorageIdentity.Targets(claim, _target.Value))
            throw Fail(new StorageIdentityMismatchException(SharedStorageIdentity.OtherTarget(claim, _target.Value)));
        return claim.Identity;
    }

    private async Task<T> Use<T>(IStorageDriver driver, Func<IStorageDriver, Task<T>> call)
    {
        try
        {
            return await call(driver);
        }
        catch (StorageIdentityMismatchException error)
        {
            throw Fail(error);
        }
    }

    private Task Use(IStorageDriver driver, Func<IStorageDriver, Task> call) => Use(driver, async x =>
    {
        await call(x);
        return true;
    });

    private Exception Fail(StorageIdentityMismatchException error)
    {
        if (Interlocked.CompareExchange(ref _failure, error, null) is null) logger.Failed(error);
        return Closed();
    }

    private void ThrowIfFailed()
    {
        if (_failure is not null) throw Closed();
    }

    private IOException Closed() => new($"Shared storage is closed for this process: {_failure!.Message}", _failure);

    private static IOException NotConfigured() => new("Shared storage is not configured; run artifact-storage configure.");
}

internal static partial class SharedStorageBindingLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Shared storage is not configured; storage work starts once artifact-storage configure has completed.")]
    internal static partial void NotConfigured(this ILogger logger);
    [LoggerMessage(Level = LogLevel.Critical, Message = "Shared storage does not belong to this installation; this process does no further storage work.")]
    internal static partial void Failed(this ILogger logger, Exception error);
}
