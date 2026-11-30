using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Grpc.Core;
using Grpc.Net.Client;

namespace Corfedo.Host.Transport;

/// <summary>
/// The process's channels to remote owners, owned and disposed by DI: one channel generation per owner, which presents the workload identity
/// current when it was created and checks servers against the CA bundle current at each handshake, and holds the workload tokens signed with
/// that identity, one per caller role, renewed at half their lifetime. A new identity, or a CA removed from the bundle, retires every
/// generation: new calls use a new generation at once, unary calls in flight finish on the retiring one, its streams end with
/// <see cref="RemoteStreamEnds.ChannelRenewed"/> and reopen on the new one, and it is disposed after its last call. After disposal, routes
/// refuse new calls.
/// </summary>
internal sealed class WorkloadChannels : IDisposable
{
    private readonly WorkloadCredentials _credentials;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;
    private readonly Dictionary<PlatformRole, Owner> _owners = [];
    private readonly Lock _gate = new();

    public WorkloadChannels(WorkloadCredentials credentials, IConfiguration configuration, TimeProvider time)
    {
        _credentials = credentials;
        _configuration = configuration;
        _time = time;
        credentials.Changed += Changed;
    }

    /// <summary>The route of <paramref name="caller"/> to <paramref name="owner"/> at <c>Workload:Addresses:&lt;owner&gt;</c>.</summary>
    public IRemoteRoute Route(PlatformRole caller, PlatformRole owner)
    {
        lock (_gate)
        {
            if (!_owners.TryGetValue(owner, out var destination))
            {
                var key = WorkloadSettingKeys.Address(owner);
                var address = new Uri(_configuration[key]!);
                if (!PlatformRoles.IsRemoteAddress(address))
                    throw new InvalidOperationException($"{key} must be an https://host:port/, dns:///host:port or http://host:port/ address.");
                if (address.Scheme == Uri.UriSchemeHttp && !WorkloadSettings.TransportProtectedExternally(_configuration))
                    throw new InvalidOperationException($"An http:// {key} requires {WorkloadSettingKeys.TransportProtectedExternally} true.");
                _owners.Add(owner, destination = new(this, owner, address));
            }

            return new CallerRoute(destination, caller);
        }
    }

    private void Changed(WorkloadCredentialChange change)
    {
        if (change == WorkloadCredentialChange.TrustAdded) return;
        lock (_gate) foreach (var owner in _owners.Values) owner.Retire();
    }

    public void Dispose()
    {
        _credentials.Changed -= Changed;
        lock (_gate) foreach (var owner in _owners.Values) owner.Dispose();
    }

    private sealed class CallerRoute(Owner owner, PlatformRole caller) : IRemoteRoute
    {
        public RemoteLease Acquire()
        {
            while (true)
            {
                ObjectDisposedException.ThrowIf(owner.Disposed, typeof(WorkloadChannels));
                if (owner.Current.TryAcquire(caller) is { } lease) return lease;
            }
        }
    }

    // Retire and Dispose run under the channels' gate.
    private sealed class Owner(WorkloadChannels channels, PlatformRole owner, Uri address)
    {
        private volatile Generation _current = new(channels, owner, address);
        private volatile bool _disposed;

        public Generation Current => _current;
        public bool Disposed => _disposed;

        public void Retire()
        {
            if (_disposed) return;
            var retired = _current;
            _current = new(channels, owner, address);
            retired.Retire();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _current.Retire();
        }
    }

    /// <summary>
    /// One channel generation. Its reference count holds one reference for the owner while it is current and one per lease; the last release
    /// disposes the channel.
    /// </summary>
    private sealed class Generation
    {
        private readonly WorkloadChannels _channels;
        private readonly PlatformRole _owner;
        private readonly WorkloadIdentity _identity;
        private readonly GrpcChannel _channel;
        private readonly CallInvoker _invoker;
        private readonly CancellationTokenSource _retired = new();
        private readonly Dictionary<PlatformRole, (string Token, DateTimeOffset RenewAt)> _tokens = [];
        private int _references = 1;

        public Generation(WorkloadChannels channels, PlatformRole owner, Uri address)
        {
            _channels = channels;
            _owner = owner;
            _identity = channels._credentials.Identity;
            _channel = RemoteChannel.Create(address, _identity.TlsContext, () => channels._credentials.Trust.Authorities);
            _invoker = _channel.CreateCallInvoker();
        }

        public RemoteLease? TryAcquire(PlatformRole caller)
        {
            int references;
            do
            {
                references = Volatile.Read(ref _references);
                if (references == 0) return null;
            } while (Interlocked.CompareExchange(ref _references, references + 1, references) != references);
            if (_retired.IsCancellationRequested)
            {
                Release();
                return null;
            }

            return new(_invoker, Token(caller), _retired.Token, Release);
        }

        public void Retire()
        {
            _retired.Cancel();
            Release();
        }

        private string Token(PlatformRole caller)
        {
            var now = _channels._time.GetUtcNow();
            lock (_tokens)
            {
                if (_tokens.TryGetValue(caller, out var held) && now < held.RenewAt) return held.Token;
                var token = WorkloadTokens.Create(_identity, caller, _owner, now);
                _tokens[caller] = (token, now + (WorkloadTokens.Expiry(_identity, now) - now) / 2);
                return token;
            }
        }

        private void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0) return;
            _channel.Dispose();
            _retired.Dispose();
        }
    }
}
