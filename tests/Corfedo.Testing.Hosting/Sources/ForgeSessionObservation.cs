using System.Collections.Concurrent;
using Corfedo.Testing.Postgres;

namespace Corfedo.Testing.Hosting.Sources;

/// <summary>
/// The physical product sessions of a forge fixture's Gateway: they open unpooled on <see cref="ConnectionString"/>, so the probe counts the
/// sessions an operation holds, such as during a provider call.
/// </summary>
public sealed class ForgeSessionObservation(ProductConnectionProbe probe)
{
    public ProductConnectionProbe Probe { get; } = probe;
    /// <summary>The unpooled runtime connection, tagged with the probe's application name, on which the product sessions open.</summary>
    public string ConnectionString => Probe.ConnectionString;
    /// <summary>The product sessions open during each provider call.</summary>
    public ConcurrentBag<int> ConnectionsDuringProviderCall { get; } = [];
}
