using System.IO;
using System.IO.Pipes;
using System.Text;

namespace LockScreenMuteController;

internal static class ControllerIpcClient
{
    public const string DefaultPipeName = "LockScreenMuteIpc";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly SemaphoreSlim ActivePipeWriteLock = new(1, 1);
    private static StreamWriter? _activeWriter;

    public static async Task ListenForMuteUpdatesAsync(
        Action<bool> onMuteStateChanged,
        Action? onConnectionStateChanged,
        CancellationToken cancellationToken)
    {
        bool wasConnected = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var client = new NamedPipeClientStream(
                    ".",
                    DefaultPipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                await client.ConnectAsync(500, cancellationToken);

                using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(client, Utf8NoBom, leaveOpen: true)
                {
                    AutoFlush = true
                };

                await ActivePipeWriteLock.WaitAsync(cancellationToken);
                try
                {
                    _activeWriter = writer;
                }
                finally
                {
                    ActivePipeWriteLock.Release();
                }

                wasConnected = true;
                onConnectionStateChanged?.Invoke();

                try
                {
                    while (!cancellationToken.IsCancellationRequested && client.IsConnected)
                    {
                        string? line = await reader.ReadLineAsync(cancellationToken);
                        if (line is null)
                            break;

                        string trimmed = line.Trim();
                        if (string.Equals(trimmed, "MUTED", StringComparison.OrdinalIgnoreCase))
                            onMuteStateChanged(true);
                        else if (string.Equals(trimmed, "UNMUTED", StringComparison.OrdinalIgnoreCase))
                            onMuteStateChanged(false);
                    }
                }
                finally
                {
                    await ActivePipeWriteLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (ReferenceEquals(_activeWriter, writer))
                            _activeWriter = null;
                    }
                    finally
                    {
                        ActivePipeWriteLock.Release();
                    }
                }

                if (wasConnected)
                {
                    wasConnected = false;
                    onConnectionStateChanged?.Invoke();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                if (wasConnected)
                {
                    wasConnected = false;
                    onConnectionStateChanged?.Invoke();
                }

                try
                {
                    await Task.Delay(1000, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    public static async Task<bool> SendToggleMuteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await ActivePipeWriteLock.WaitAsync(cancellationToken);
            try
            {
                if (_activeWriter is not null)
                {
                    await _activeWriter.WriteLineAsync("TOGGLE_MUTE".AsMemory(), cancellationToken);
                    return true;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                _activeWriter = null;
            }
            finally
            {
                ActivePipeWriteLock.Release();
            }

            return await SendLineAsync("TOGGLE_MUTE", DefaultPipeName, 500, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }
    public static Task<bool?> GetMuteOnLockAsync(CancellationToken cancellationToken = default) =>
        GetBooleanSettingAsync("GET_MUTE_ON_LOCK", "MUTE_ON_LOCK:", cancellationToken);

    public static Task<bool?> GetPauseMediaOnLockAsync(CancellationToken cancellationToken = default) =>
        GetBooleanSettingAsync("GET_PAUSE_MEDIA_ON_LOCK", "PAUSE_MEDIA_ON_LOCK:", cancellationToken);

    public static Task<bool?> GetLockScreenClickTogglesMuteAsync(CancellationToken cancellationToken = default) =>
        GetBooleanSettingAsync("GET_LOCK_CLICK_TOGGLE", "LOCK_CLICK_TOGGLE:", cancellationToken);

    private static async Task<bool?> GetBooleanSettingAsync(
        string queryCommand,
        string responsePrefix,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(1500);
            CancellationToken ct = timeoutCts.Token;

            await using var pipe = new NamedPipeClientStream(
                ".",
                DefaultPipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await pipe.ConnectAsync(500, ct);

            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, Utf8NoBom, leaveOpen: true)
            {
                AutoFlush = true
            };

            await writer.WriteLineAsync(queryCommand.AsMemory(), ct);

            while (true)
            {
                string? response = await reader.ReadLineAsync(ct);
                if (response is null)
                    return null;

                string trimmed = response.Trim();
                if (string.Equals(trimmed, $"{responsePrefix}TRUE", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (string.Equals(trimmed, $"{responsePrefix}FALSE", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> SendLineAsync(
        string message,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(connectTimeoutMs, cancellationToken);

            await using var writer = new StreamWriter(client, Utf8NoBom, leaveOpen: true)
            {
                AutoFlush = true
            };

            await writer.WriteLineAsync(message.AsMemory(), cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            // Service may be stopped, starting, or restarting
            return false;
        }
    }

    public static async Task<bool?> SendAndReadMuteStateAsync(
        string message,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(connectTimeoutMs, cancellationToken);

            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(client, Utf8NoBom, leaveOpen: true)
            {
                AutoFlush = true
            };

            await writer.WriteLineAsync(message.AsMemory(), cancellationToken);
            string? line = await reader.ReadLineAsync(cancellationToken);

            if (line is null)
                return null;

            string trimmed = line.Trim();
            if (string.Equals(trimmed, "MUTED", StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.Equals(trimmed, "UNMUTED", StringComparison.OrdinalIgnoreCase))
                return false;

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static Task<bool> SetMuteOnLockAsync(
        bool enabled,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        string command = enabled ? "SET_MUTE_ON_LOCK:TRUE" : "SET_MUTE_ON_LOCK:FALSE";
        return SendLineAsync(command, pipeName, connectTimeoutMs, cancellationToken);
    }

    public static Task<bool> SetPauseMediaOnLockAsync(
        bool enabled,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        string command = enabled ? "SET_PAUSE_MEDIA_ON_LOCK:TRUE" : "SET_PAUSE_MEDIA_ON_LOCK:FALSE";
        return SendLineAsync(command, pipeName, connectTimeoutMs, cancellationToken);
    }

    public static Task<bool> SetLockScreenClickTogglesMuteAsync(
        bool enabled,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        string command = enabled ? "SET_LOCK_CLICK_TOGGLE:TRUE" : "SET_LOCK_CLICK_TOGGLE:FALSE";
        return SendLineAsync(command, pipeName, connectTimeoutMs, cancellationToken);
    }

    public static Task<bool?> ToggleMuteAsync(
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        return SendAndReadMuteStateAsync("TOGGLE_MUTE", pipeName, connectTimeoutMs, cancellationToken);
    }
}