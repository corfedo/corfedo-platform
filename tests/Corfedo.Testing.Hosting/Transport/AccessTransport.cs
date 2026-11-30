using System.Security.Cryptography.X509Certificates;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Transport;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Hosting.Transport;

public sealed class AccessTransport : IAsyncDisposable
{
    private ProfileApplication? _host;
    private X509Certificate2 _root = null!;
    private TimeProvider? _time;
    public GrpcChannel Channel { get; private set; } = null!;
    public IServiceProvider Services => _host!.Services;
    /// <summary>The internal listener's address.</summary>
    public Uri Address { get; private set; } = null!;
    /// <summary>The profile files the host reads, with a workload certificate of each profile under their CA.</summary>
    public ProfileFiles Files => _host!.Files;

    /// <summary>Exports the workload identity of the channel's sending workload and the CA bundle for a test-launched resource process.</summary>
    public void WriteWorkloadFiles(string directory, InvocationChannel channel)
    {
        Directory.CreateDirectory(directory);
        TestCertificates.WritePem(_channels[channel].Identity.Certificate, Path.Combine(directory, "workload.crt"), Path.Combine(directory, "workload.key"));
        File.WriteAllText(Path.Combine(directory, "root.crt"), _root.ExportCertificatePem());
    }
    public OperationInvoker Destination => Services.GetRequiredService<OperationInvoker>();
    public IGateway Local => new LocalGateway(Destination, Sender);
    public IGateway LocalCatalog => Catalog(false, ChannelOf(Sender));
    public IGateway RemoteCatalog => Catalog(true, ChannelOf(Sender));
    public IGateway Remote => RemoteOf(_channels[_channel]);
    public IGateway LocalSearch => Search(false, ChannelOf(Sender));
    public IGateway RemoteSearch => Search(true, ChannelOf(Sender));

    public InvocationCaller Sender { get; private set; } = null!;
    /// <summary>The sending workload whose caller policy asserts <paramref name="channel"/>.</summary>
    public static PlatformRole Workload(InvocationChannel channel) => channel switch
    {
        InvocationChannel.Browser => PlatformRole.Web, InvocationChannel.Api => PlatformRole.Api, InvocationChannel.Mcp => PlatformRole.Mcp,
        InvocationChannel.Issuer => PlatformRole.Issuer, _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };
    public static InvocationCaller TestSender(InvocationChannel channel = InvocationChannel.Browser) => Workloads.Caller(Workload(channel))!;
    /// <summary>The issuer completing a sign-in Web started for <paramref name="authority"/>: the Issuer channel with Browser as the origin.</summary>
    public static TrustedInvocation IssuerCompletion(InvocationAuthority authority) => new(TestSender(InvocationChannel.Issuer),
        authority with { Provenance = authority.Provenance with { Channel = InvocationChannel.Issuer, Origin = InvocationChannel.Browser } });

    private readonly Dictionary<InvocationChannel, (InvocationCaller Sender, WorkloadIdentity Identity, GrpcChannel Channel)> _channels = [];
    private InvocationChannel _channel;
    public IGateway Search(bool remote, InvocationChannel channel) => Catalog(remote, channel);
    public IGateway Catalog(bool remote, InvocationChannel channel) => new ChannelRouting(Catalogue, channel, value => remote
        ? RemoteOf(_channels[value]) : new LocalGateway(Destination, _channels[value].Sender));
    private IGateway RemoteOf((InvocationCaller Sender, WorkloadIdentity Identity, GrpcChannel Channel) entry) =>
        WorkloadCalls.Gateway(entry.Channel, entry.Identity, entry.Sender.Role, Methods, Catalogue, _time);
    private OperationCatalogue Catalogue => Services.GetRequiredService<OperationCatalogue>();
    private OperationMethods Methods => Services.GetRequiredService<OperationMethods>();
    private static InvocationChannel ChannelOf(InvocationCaller caller) =>
        new[] { InvocationChannel.Browser, InvocationChannel.Api, InvocationChannel.Mcp }.First(x => caller.Channels.Contains(x));

    public static async Task<AccessTransport> StartAsync(IdentityFixture fixture, Action<IServiceCollection, HostedOwners> register, AssertionKind assertionKind = AssertionKind.Direct, string? connectionOverride = null,
        Action<IHostApplicationBuilder>? overrides = null, InvocationChannel channel = InvocationChannel.Browser, TimeProvider? time = null,
        string profile = AccessTestHost.Gateway, IReadOnlyDictionary<string, string?>? configuration = null, IInterceptor? interceptor = null,
        Action<ProfileFiles>? files = null)
    {
        fixture.Clock = time ?? TimeProvider.System;
        return await StartAsync(fixture.Database, register, assertionKind, connectionOverride, overrides, channel, time, profile, configuration, interceptor, files);
    }

    /// <summary>
    /// Composes <paramref name="profile"/> through <see cref="AccessTestHost"/> and reaches it through its internal listener with the profile files'
    /// workload certificates of the single-role profiles and workload tokens of their roles: the workload of <paramref name="channel"/>, or the
    /// Gateway, which asserts no caller policy, without an assertion, and the workloads of the other channels. <paramref name="configuration"/>
    /// adds or changes settings values, <paramref name="files"/> changes the files the profile reads, <paramref name="interceptor"/> intercepts the
    /// product context and <paramref name="overrides"/> replaces externals.
    /// </summary>
    public static async Task<AccessTransport> StartAsync(PostgresDatabase database, Action<IServiceCollection, HostedOwners> register, AssertionKind assertionKind = AssertionKind.Direct, string? connectionOverride = null,
        Action<IHostApplicationBuilder>? overrides = null, InvocationChannel channel = InvocationChannel.Browser, TimeProvider? time = null,
        string profile = AccessTestHost.Gateway, IReadOnlyDictionary<string, string?>? configuration = null, IInterceptor? interceptor = null,
        Action<ProfileFiles>? files = null)
    {
        var transport = new AccessTransport();
        try
        {
            // A sender that asserts nothing is a role that sends no invocations; its calls go out under the gateway profile's identity.
            var role = assertionKind == AssertionKind.None ? PlatformRole.Gateway : Workload(channel);
            transport.Sender = assertionKind == AssertionKind.None ? new InvocationCaller(role, AssertionKind.None, ChannelSet.None) : TestSender(channel);
            var written = new ProfileFiles();
            transport._root = X509Certificate2.CreateFromPem(written.RootCertificate);
            transport._time = time;
            transport._channel = channel;
            foreach (var value in new[] { InvocationChannel.Browser, InvocationChannel.Api, InvocationChannel.Mcp, InvocationChannel.Issuer }.Where(value => value != channel))
                transport._channels.Add(value, (TestSender(value), written.WorkloadIdentity(Workload(value)), null!));
            transport._channels.Add(channel, (transport.Sender, written.WorkloadIdentity(role), null!));
            files?.Invoke(written);
            transport._host = await AccessTestHost.BuildAsync(database, register, interceptor, profile: profile, configuration: configuration, connection: connectionOverride,
                files: written, overrides: builder =>
                {
                    if (time is not null) builder.ReplaceTime(time);
                    overrides?.Invoke(builder);
                });
            using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60))) await transport._host.StartAsync(startup.Token);
            var address = transport.Address = transport._host.ListenerAddress(Uri.UriSchemeHttps);
            foreach (var key in transport._channels.Keys.ToArray())
            {
                var entry = transport._channels[key];
                transport._channels[key] = (entry.Sender, entry.Identity, WorkloadCalls.Channel(address, entry.Identity, transport._root));
            }
            transport.Channel = transport._channels[channel].Channel;
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!transport.Services.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedClock>().IsReady)
                await Task.Delay(20, ready.Token);
            return transport;
        }
        catch { await transport.DisposeAsync(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _channels.Values)
        {
            entry.Channel?.Dispose();
            entry.Identity.Certificate.Dispose();
        }
        if (_host is not null) await _host.DisposeAsync();
        _root?.Dispose();
    }
}

/// <summary>
/// Routes each call to the trusted caller of the requested channel. When the operation is not exposed to the workload of the authority's
/// channel, the call goes to the channel of the first workload it is exposed to, whose provenance then replaces the authority's.
/// </summary>
public sealed class ChannelRouting(OperationCatalogue catalogue, InvocationChannel channel, Func<InvocationChannel, IGateway> gateway) : IGateway
{
    public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
    {
        var (target, routed) = Route(operation.GetType(), authority);
        return gateway(target).InvokeAsync(operation, routed, cancellationToken);
    }

    public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
    {
        var (target, routed) = Route(operation.GetType(), authority);
        return gateway(target).StreamAsync(operation, routed, cancellationToken);
    }

    private (InvocationChannel, InvocationAuthority) Route(Type operation, InvocationAuthority authority)
    {
        var exposure = catalogue.Find(operation)?.Exposure ?? RoleSet.None;
        if (authority is null || exposure == RoleSet.None || Reaches(exposure, authority.Provenance.Channel)) return (channel, authority!);
        var exposed = new[] { InvocationChannel.Browser, InvocationChannel.Api, InvocationChannel.Mcp }.First(x => Reaches(exposure, x));
        return (exposed, authority with { Provenance = authority.Provenance with { Channel = exposed, Origin = exposed } });
    }

    private static bool Reaches(RoleSet exposure, InvocationChannel channel) =>
        channel is InvocationChannel.Browser or InvocationChannel.Api or InvocationChannel.Mcp or InvocationChannel.Issuer
        && exposure.Contains(AccessTransport.Workload(channel));
}
