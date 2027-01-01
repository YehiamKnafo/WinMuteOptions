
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
    public Func<Task>? OnToggleMuteRequested { get; set; }
    public Func<bool, Task>? OnSetMuteOnLockRequested { get; set; }
    public Func<bool>? GetMuteOnLockState { get; set; }
    public Func<bool, Task>? OnSetPauseMediaOnLockRequested { get; set; }
    public Func<bool>? GetPauseMediaOnLockState { get; set; }
    public Func<bool, Task>? OnSetLockClickToggleRequested { get; set; }
    public Func<bool>? GetLockClickToggleState { get; set; }
    public MuteIpcServer(
    string pipeName = "LockScreenMuteIpc",
     Func<Task>? onToggleMuteRequested = null,
     Func<bool, Task>? onSetMuteOnLockRequested = null)
    {
        _pipeName = pipeName;
        OnToggleMuteRequested = onToggleMuteRequested;
        OnSetMuteOnLockRequested = onSetMuteOnLockRequested;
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
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        while (!stoppingToken.IsCancellationRequested)
        {
            var server = NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 256,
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

                    client = new ClientConnection(
                        server, 
                        () => OnToggleMuteRequested is { } handler ? handler() : Task.CompletedTask,
                        enabled => OnSetMuteOnLockRequested is { } handler ? handler(enabled) : Task.CompletedTask,
                        () => GetMuteOnLockState?.Invoke() ?? false,
                        enabled => OnSetPauseMediaOnLockRequested is { } handler ? handler(enabled) : Task.CompletedTask,
                        () => GetPauseMediaOnLockState?.Invoke() ?? false,
                        enabled => OnSetLockClickToggleRequested is { } handler ? handler(enabled) : Task.CompletedTask,
                        () => GetLockClickToggleState?.Invoke() ?? true);
                    client.Enqueue(_currentMuted);
                    _clients.Add(client);
                }

                _ = RunClientAsync(client, stoppingToken);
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

    public void BroadcastLockClickToggle(bool enabled)
    {
        lock (_clientsLock)
        {
            if (_disposed)
                return;

            foreach (var client in _clients)
            {
                client.EnqueueLockClickToggle(enabled);
            }
        }
    }

    private async Task RunClientAsync(ClientConnection client, CancellationToken stoppingToken)
    {
        try
        {
            await client.RunAsync(stoppingToken);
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
        private readonly StreamReader _reader;
        private readonly Func<Task>? _onToggleMuteRequested;
        private readonly Func<bool, Task>? _onSetMuteOnLockRequested;
        private readonly Func<bool>? _getMuteOnLockState;
        private readonly Func<bool, Task>? _onSetPauseMediaOnLockRequested;
        private readonly Func<bool>? _getPauseMediaOnLockState;
        private readonly Func<bool, Task>? _onSetLockClickToggleRequested;
        private readonly Func<bool>? _getLockClickToggleState;
        private readonly Channel<bool> _channel;
        private readonly Channel<bool> _lockClickToggleChannel;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private bool _disposed;

        public ClientConnection(
            NamedPipeServerStream pipe, 
            Func<Task>? onToggleMuteRequested,
            Func<bool, Task>? onSetMuteOnLockRequested,
            Func<bool>? getMuteOnLockState,
            Func<bool, Task>? onSetPauseMediaOnLockRequested,
            Func<bool>? getPauseMediaOnLockState,
            Func<bool, Task>? onSetLockClickToggleRequested,
            Func<bool>? getLockClickToggleState)
        {
            _pipe = pipe;
            _onToggleMuteRequested = onToggleMuteRequested;
            _onSetMuteOnLockRequested = onSetMuteOnLockRequested;
            _getMuteOnLockState = getMuteOnLockState;
            _onSetPauseMediaOnLockRequested = onSetPauseMediaOnLockRequested;
            _getPauseMediaOnLockState = getPauseMediaOnLockState;
            _onSetLockClickToggleRequested = onSetLockClickToggleRequested;
            _getLockClickToggleState = getLockClickToggleState;
            _writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true) { AutoFlush = true };
            _reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _lockClickToggleChannel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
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

        public void EnqueueLockClickToggle(bool enabled)
        {
            _lockClickToggleChannel.Writer.TryWrite(enabled);
        }

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task writerTask = RunWriterAsync(linkedCts.Token);
            Task readerTask = RunReaderAsync(linkedCts.Token);

            try
            {
                // Drive connection lifetime from readerTask so a short-lived client
                // sending TOGGLE_MUTE and closing cannot get cancelled by writerTask.
                await readerTask;
            }
            finally
            {
                await linkedCts.CancelAsync();
                try
                {
                    await Task.WhenAll(writerTask, readerTask);
                }
                catch
                {
                    // Ignore cancellation/disconnect exceptions during teardown
                }
            }
        }

        private async Task WriteLineLockedAsync(string line, CancellationToken stoppingToken)
        {
            await _writeLock.WaitAsync(stoppingToken);
            try
            {
                if (!_pipe.IsConnected)
                    return;

                await _writer.WriteLineAsync(line.AsMemory(), stoppingToken);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task RunWriterAsync(CancellationToken stoppingToken)
        {
            Task mutePump = PumpChannelAsync(_channel.Reader, isMuted => isMuted ? "MUTED" : "UNMUTED", stoppingToken);
            Task lockClickPump = PumpChannelAsync(
                _lockClickToggleChannel.Reader,
                enabled => enabled ? "LOCK_CLICK_TOGGLE:TRUE" : "LOCK_CLICK_TOGGLE:FALSE",
                stoppingToken);

            await Task.WhenAll(mutePump, lockClickPump);
        }

        private async Task PumpChannelAsync(
            ChannelReader<bool> reader,
            Func<bool, string> formatMessage,
            CancellationToken stoppingToken)
        {
            await foreach (bool value in reader.ReadAllAsync(stoppingToken))
            {
                if (!_pipe.IsConnected)
                    break;

                await WriteLineLockedAsync(formatMessage(value), stoppingToken);
            }
        }

        private async Task RunReaderAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested && _pipe.IsConnected)
            {
                string? line = await _reader.ReadLineAsync(stoppingToken);
                if (line is null)
                    break;

                
                string trimmed = line.Trim();
                if (string.Equals(trimmed, "TOGGLE_MUTE", StringComparison.OrdinalIgnoreCase)
                    && _onToggleMuteRequested is not null)
                {
                    await _onToggleMuteRequested();
                }
                else if(string.Equals(trimmed, "SET_MUTE_ON_LOCK:TRUE", StringComparison.OrdinalIgnoreCase) && _onSetMuteOnLockRequested is not null)
                {
                    await _onSetMuteOnLockRequested(true);
                }
                else if (string.Equals(trimmed, "SET_MUTE_ON_LOCK:FALSE", StringComparison.OrdinalIgnoreCase)
                    && _onSetMuteOnLockRequested is not null)
                {
                    await _onSetMuteOnLockRequested(false);
                }
                else if (string.Equals(trimmed, "GET_MUTE_ON_LOCK", StringComparison.OrdinalIgnoreCase))
                {
                    bool currentMuteOnLock = _getMuteOnLockState?.Invoke() ?? false;
                    string response = currentMuteOnLock ? "MUTE_ON_LOCK:TRUE" : "MUTE_ON_LOCK:FALSE";
                    await WriteLineLockedAsync(response, stoppingToken);
                }
                else if (string.Equals(trimmed, "SET_PAUSE_MEDIA_ON_LOCK:TRUE", StringComparison.OrdinalIgnoreCase)
                    && _onSetPauseMediaOnLockRequested is not null)
                {
                    await _onSetPauseMediaOnLockRequested(true);
                }
                else if (string.Equals(trimmed, "SET_PAUSE_MEDIA_ON_LOCK:FALSE", StringComparison.OrdinalIgnoreCase)
                    && _onSetPauseMediaOnLockRequested is not null)
                {
                    await _onSetPauseMediaOnLockRequested(false);
                }
                else if (string.Equals(trimmed, "GET_PAUSE_MEDIA_ON_LOCK", StringComparison.OrdinalIgnoreCase))
                {
                    bool currentPauseMediaOnLock = _getPauseMediaOnLockState?.Invoke() ?? false;
                    string response = currentPauseMediaOnLock ? "PAUSE_MEDIA_ON_LOCK:TRUE" : "PAUSE_MEDIA_ON_LOCK:FALSE";
                    await WriteLineLockedAsync(response, stoppingToken);
                }
                else if (string.Equals(trimmed, "SET_LOCK_CLICK_TOGGLE:TRUE", StringComparison.OrdinalIgnoreCase)
                    && _onSetLockClickToggleRequested is not null)
                {
                    await _onSetLockClickToggleRequested(true);
                }
                else if (string.Equals(trimmed, "SET_LOCK_CLICK_TOGGLE:FALSE", StringComparison.OrdinalIgnoreCase)
                    && _onSetLockClickToggleRequested is not null)
                {
                    await _onSetLockClickToggleRequested(false);
                }
                else if (string.Equals(trimmed, "GET_LOCK_CLICK_TOGGLE", StringComparison.OrdinalIgnoreCase))
                {
                    bool currentLockClickToggle = _getLockClickToggleState?.Invoke() ?? true;
                    string response = currentLockClickToggle ? "LOCK_CLICK_TOGGLE:TRUE" : "LOCK_CLICK_TOGGLE:FALSE";
                    await WriteLineLockedAsync(response, stoppingToken);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _channel.Writer.TryComplete();
            _lockClickToggleChannel.Writer.TryComplete();
            _reader.Dispose();
            _writer.Dispose();
            _pipe.Dispose();
        }
    }
}