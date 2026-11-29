using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;

namespace LockScreenMuteService;

internal sealed class MuteIpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly object _clientsLock = new();
    private readonly List<ClientConnection> _clients = new();
    private bool _currentMuted;
    private bool _disposed;

    public MuteIpcServer(string pipeName = "LockScreenMuteIpc")
    {
        _pipeName = pipeName;
    }

    public void SetInitialMuteState(bool isMuted)
    {
        lock (_clientsLock)
        {
            _currentMuted = isMuted;
        }
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var pipeSecurity = new PipeSecurity();
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.Read,
            AccessControlType.Allow));

        while (!stoppingToken.IsCancellationRequested)
        {
            var server = NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.Out,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 256,
                pipeSecurity);

            try
            {
                await server.WaitForConnectionAsync(stoppingToken);

                ClientConnection? client = null;
                lock (_clientsLock)
                {
                    if (_disposed)
                    {
                        server.Dispose();
                        break;
                    }

                    client = new ClientConnection(server);
                    client.Enqueue(_currentMuted);
                    _clients.Add(client);
                }

                // Hand off writing to a dedicated per-client loop so the accept loop
                // immediately creates the next listening pipe instance.
                _ = RunClientWriterAsync(client, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                server.Dispose();
                break;
            }
            catch
            {
                server.Dispose();
            }
        }
    }

    public void BroadcastMuteState(bool isMuted)
    {
        lock (_clientsLock)
        {
            if (_disposed)
                return;

            _currentMuted = isMuted;
            foreach (var client in _clients)
            {
                client.Enqueue(isMuted);
            }
        }
    }

    private async Task RunClientWriterAsync(ClientConnection client, CancellationToken stoppingToken)
    {
        try
        {
            await client.RunWriterAsync(stoppingToken);
        }
        catch
        {
            // Expected on client disconnect or service shutdown
        }
        finally
        {
            lock (_clientsLock)
            {
                _clients.Remove(client);
            }
            client.Dispose();
        }
    }

    public void Dispose()
    {
        List<ClientConnection> snapshot;
        lock (_clientsLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            snapshot = _clients.ToList();
            _clients.Clear();
        }

        foreach (var client in snapshot)
        {
            client.Dispose();
        }
    }

    private sealed class ClientConnection : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly StreamWriter _writer;
        private readonly Channel<bool> _channel;
        private bool _disposed;

        public ClientConnection(NamedPipeServerStream pipe)
        {
            _pipe = pipe;
            _writer = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
            // Capacity 1 + DropOldest coalesces rapid spam toggles to the latest state
            // and guarantees only one task ever writes to _writer.
            _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
        }

        public void Enqueue(bool isMuted)
        {
            _channel.Writer.TryWrite(isMuted);
        }

        public async Task RunWriterAsync(CancellationToken stoppingToken)
        {
            await foreach (bool isMuted in _channel.Reader.ReadAllAsync(stoppingToken))
            {
                if (!_pipe.IsConnected)
                    break;

                string message = isMuted ? "MUTED" : "UNMUTED";
                await _writer.WriteLineAsync(message.AsMemory(), stoppingToken);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _channel.Writer.TryComplete();
            _writer.Dispose();
        }
    }
}