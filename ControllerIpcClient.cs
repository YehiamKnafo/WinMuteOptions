using System.IO;
using System.IO.Pipes;
using System.Text;

namespace LockScreenMuteController;

internal static class ControllerIpcClient
{
    public const string DefaultPipeName = "LockScreenMuteIpc";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    public static async Task<bool> GetMuteOnLockAsync(CancellationToken cancellationToken = default)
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

            await writer.WriteLineAsync("GET_MUTE_ON_LOCK".AsMemory(), ct);

            while (true)
            {
                string? response = await reader.ReadLineAsync(ct);
                if (response is null)
                    return false;

                string trimmed = response.Trim();
                if (string.Equals(trimmed, "MUTE_ON_LOCK:TRUE", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (string.Equals(trimmed, "MUTE_ON_LOCK:FALSE", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        catch
        {
            return false;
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

    public static Task<bool?> ToggleMuteAsync(
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        return SendAndReadMuteStateAsync("TOGGLE_MUTE", pipeName, connectTimeoutMs, cancellationToken);
    }
}