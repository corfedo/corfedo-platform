using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Corfedo.Testing.Postgres;

/// <summary>Bounds a single test process's PostgreSQL transport and cuts its sockets without affecting the server.</summary>
public sealed class PostgresTcpFault : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sync = new();
    private readonly List<Task> _relays = [];
    private readonly HashSet<TcpClient> _connections = [];
    private readonly Task _accept;
    private readonly string _host;
    private readonly int _port;
    private bool _enabled = true;
    public string ConnectionString { get; }

    public PostgresTcpFault(string connection)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection);
        _host = settings.Host ?? throw new ArgumentException("PostgreSQL host is required.", nameof(connection)); _port = settings.Port;
        _listener.Start(32);
        settings.Host = "127.0.0.1"; settings.Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        settings.Timeout = 2; settings.CommandTimeout = 3; settings.Pooling = false;
        ConnectionString = settings.ConnectionString;
        _accept = AcceptAsync();
    }

    public void Cut()
    {
        lock (_sync)
        {
            _enabled = false;
            foreach (var connection in _connections) connection.Dispose();
        }
    }
    public void Restore() { lock (_sync) _enabled = true; }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_sync)
                {
                    _relays.RemoveAll(x => x.IsCompleted);
                    if (!_enabled || _relays.Count >= 32) { client.Dispose(); continue; }
                    _connections.Add(client); _relays.Add(RelayAsync(client));
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var server = new TcpClient(); using var connection = client;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        lock (_sync) _connections.Add(server);
        try
        {
            await server.ConnectAsync(_host, _port, stop.Token);
            var inbound = client.GetStream(); var outbound = server.GetStream();
            var request = inbound.CopyToAsync(outbound, stop.Token); var response = outbound.CopyToAsync(inbound, stop.Token);
            await Task.WhenAny(request, response);
            await stop.CancelAsync(); client.Dispose(); server.Dispose();
            await Task.WhenAll(request, response);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { lock (_sync) { _connections.Remove(client); _connections.Remove(server); } }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync(); _listener.Stop(); Cut(); await _accept;
        Task[] relays; lock (_sync) relays = _relays.ToArray();
        await Task.WhenAll(relays).WaitAsync(TimeSpan.FromSeconds(10)); _stop.Dispose();
    }
}
