using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PaDDY.Services;

public class TcpIpcServer : IDisposable
{
    private sealed record ClientConnection(TcpClient Client, NetworkStream Stream, SemaphoreSlim SendLock);

    private readonly int _port;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();

    public event EventHandler<string>? MessageReceived;
    public event EventHandler<int>? ConnectionCountChanged;
    public int ConnectionCount => _clients.Count;

    public TcpIpcServer(int port = 12900)
    {
        _port = port;
    }

    public void Start()
    {
        if (_listener != null) return;

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();

        Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _listener = null;

        foreach (var kvp in _clients)
        {
            if (_clients.TryRemove(kvp.Key, out var conn))
            {
                try { conn.Client.Close(); } catch { }
                conn.SendLock.Dispose();
            }
        }
    }

    public async Task BroadcastAsync(string jsonMessage)
    {
        var buffer = Encoding.UTF8.GetBytes(jsonMessage + "\n");
        foreach (var kvp in _clients)
        {
            var conn = kvp.Value;
            if (!conn.Client.Connected) continue;
            bool lockAcquired = false;
            try
            {
                await conn.SendLock.WaitAsync();
                lockAcquired = true;
                if (!conn.Client.Connected) continue;
                await conn.Stream.WriteAsync(buffer, 0, buffer.Length);
                await conn.Stream.FlushAsync();
            }
            catch
            {
                // Client probably disconnected or disposed, cleaned up in read loop / Stop
            }
            finally
            {
                if (lockAcquired)
                {
                    try { conn.SendLock.Release(); } catch { }
                }
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener!.AcceptTcpClientAsync(ct);
                var id = Guid.NewGuid();
                var conn = new ClientConnection(client, client.GetStream(), new SemaphoreSlim(1, 1));
                if (_clients.TryAdd(id, conn))
                {
                    ConnectionCountChanged?.Invoke(this, _clients.Count);
                    _ = Task.Run(() => HandleClientAsync(id, conn, ct), ct);
                }
                else
                {
                    conn.SendLock.Dispose();
                    try { client.Close(); } catch { }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
    }

    private async Task HandleClientAsync(Guid id, ClientConnection conn, CancellationToken ct)
    {
        try
        {
            using var stream = conn.Stream;
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!ct.IsCancellationRequested && conn.Client.Connected)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line == null) break; // Disconnected

                if (!string.IsNullOrWhiteSpace(line))
                {
                    MessageReceived?.Invoke(this, line);
                }
            }
        }
        catch (Exception)
        {
            // Ignore connection errors
        }
        finally
        {
            if (_clients.TryRemove(id, out _))
            {
                ConnectionCountChanged?.Invoke(this, _clients.Count);
            }
            try { conn.Client.Close(); } catch { }
            conn.SendLock.Dispose();
        }
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
