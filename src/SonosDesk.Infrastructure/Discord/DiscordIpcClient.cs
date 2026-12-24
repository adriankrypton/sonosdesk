using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SonosDesk.Core.Interfaces;

namespace SonosDesk.Infrastructure.Discord;

// Discord's local RPC: a named pipe (\\.\pipe\discord-ipc-0..9) with frames of
// [opcode int32 LE][length int32 LE][UTF-8 JSON]. Nothing leaves the computer.
public sealed class DiscordIpcClient : IDiscordPresenceClient
{
    internal const int OpHandshake = 0;
    internal const int OpFrame = 1;
    internal const int OpClose = 2;
    internal const int OpPing = 3;
    internal const int OpPong = 4;
    private const int MaxFrameBytes = 64 * 1024;
    private const int ListeningType = 2;
    private const int ShowDetailsInStatus = 2; // member list reads "Listening to <title>", not the app name
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<CancellationToken, Task<Stream?>> _connect;
    private readonly ILogger<DiscordIpcClient> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Stream? _pipe;
    private string? _connectedApp;
    private bool _disposed;

    public DiscordIpcClient(ILogger<DiscordIpcClient> logger)
        : this(ConnectPipeAsync, logger)
    {
    }

    internal DiscordIpcClient(Func<CancellationToken, Task<Stream?>> connect, ILogger<DiscordIpcClient> logger)
    {
        _connect = connect;
        _logger = logger;
    }

    public async Task<bool> SetActivityAsync(string applicationId, DiscordActivity? activity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CallTimeout);
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }

            var reused = _pipe is not null && _connectedApp == applicationId;
            try
            {
                return await SendAsync(applicationId, activity, timeout.Token).ConfigureAwait(false);
            }
            catch (IOException) when (reused)
            {
                // Discord was restarted since the last status: connect to the new one.
                Disconnect();
                return await SendAsync(applicationId, activity, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidDataException or TimeoutException)
        {
            _logger.LogDebug("Discord status not updated: {Message}", ex.Message);
            Disconnect();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> SendAsync(string applicationId, DiscordActivity? activity, CancellationToken cancellationToken)
    {
        if (_pipe is null || _connectedApp != applicationId)
        {
            if (activity is null && _pipe is null)
            {
                return true; // nothing shown, nothing to clear
            }

            Disconnect();
            if (!await ConnectAsync(applicationId, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        var nonce = Guid.NewGuid().ToString("N");
        await WriteFrameAsync(_pipe!, OpFrame, BuildSetActivity(Environment.ProcessId, activity, nonce), cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var (op, body) = await ReadFrameAsync(_pipe!, cancellationToken).ConfigureAwait(false);
            switch (op)
            {
                case OpPing:
                    await WriteFrameAsync(_pipe!, OpPong, body, cancellationToken).ConfigureAwait(false);
                    continue;
                case OpClose:
                    _logger.LogInformation("Discord closed the connection: {Reason}", Describe(body));
                    Disconnect();
                    return false;
                case OpFrame:
                    using (var json = JsonDocument.Parse(body))
                    {
                        var root = json.RootElement;
                        if (!root.TryGetProperty("nonce", out var n) || n.GetString() != nonce)
                        {
                            continue;
                        }

                        if (root.TryGetProperty("evt", out var evt) && evt.GetString() == "ERROR")
                        {
                            _logger.LogInformation("Discord refused the status: {Reason}", Describe(body));
                            return false;
                        }

                        return true;
                    }
                default:
                    continue;
            }
        }
    }

    private async Task<bool> ConnectAsync(string applicationId, CancellationToken cancellationToken)
    {
        var pipe = await _connect(cancellationToken).ConfigureAwait(false);
        if (pipe is null)
        {
            return false; // Discord is not running
        }

        _pipe = pipe;
        await WriteFrameAsync(pipe, OpHandshake, BuildHandshake(applicationId), cancellationToken).ConfigureAwait(false);
        var (op, body) = await ReadFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
        if (op != OpFrame)
        {
            _logger.LogInformation("Discord did not accept application {App}: {Reason}", applicationId, Describe(body));
            Disconnect();
            return false;
        }

        _connectedApp = applicationId;
        _logger.LogInformation("Connected to Discord for the listening status");
        return true;
    }

    private static async Task<Stream?> ConnectPipeAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        for (var i = 0; i < 10; i++)
        {
            var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(150, cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }

        return null;
    }

    internal static byte[] BuildHandshake(string applicationId)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("client_id", applicationId);
            w.WriteEndObject();
        }

        return buffer.ToArray();
    }

    internal static byte[] BuildSetActivity(int processId, DiscordActivity? activity, string nonce)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("cmd", "SET_ACTIVITY");
            w.WriteStartObject("args");
            w.WriteNumber("pid", processId);
            if (activity is null)
            {
                w.WriteNull("activity");
            }
            else
            {
                w.WriteStartObject("activity");
                w.WriteNumber("type", ListeningType);
                w.WriteNumber("status_display_type", ShowDetailsInStatus);
                if (activity.Name is { } name)
                {
                    w.WriteString("name", name);
                }

                w.WriteString("details", activity.Details);
                if (activity.State is { } state)
                {
                    w.WriteString("state", state);
                }

                if (activity.ImageUrl is { } image)
                {
                    w.WriteStartObject("assets");
                    w.WriteString("large_image", image.AbsoluteUri);
                    if (activity.LargeText is { } text)
                    {
                        w.WriteString("large_text", text);
                    }

                    if (activity.LargeUrl is { } link)
                    {
                        w.WriteString("large_url", link.AbsoluteUri);
                    }

                    if (activity.SmallImageUrl is { } small)
                    {
                        w.WriteString("small_image", small.AbsoluteUri);
                        if (activity.SmallText is { } smallText)
                        {
                            w.WriteString("small_text", smallText);
                        }
                    }

                    w.WriteEndObject();
                }

                if (activity.Start is { } start)
                {
                    w.WriteStartObject("timestamps");
                    w.WriteNumber("start", start.ToUnixTimeMilliseconds());
                    if (activity.End is { } end)
                    {
                        w.WriteNumber("end", end.ToUnixTimeMilliseconds());
                    }

                    w.WriteEndObject();
                }

                w.WriteEndObject();
            }

            w.WriteEndObject();
            w.WriteString("nonce", nonce);
            w.WriteEndObject();
        }

        return buffer.ToArray();
    }

    internal static async Task WriteFrameAsync(Stream stream, int op, byte[] body, CancellationToken cancellationToken)
    {
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
        body.CopyTo(frame, 8);
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<(int Op, byte[] Body)> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var op = BinaryPrimitives.ReadInt32LittleEndian(header);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > MaxFrameBytes)
        {
            throw new InvalidDataException($"Discord frame of {length} bytes");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return (op, body);
    }

    private static string Describe(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        return text.Length <= 300 ? text : text[..300];
    }

    private void Disconnect()
    {
        _pipe?.Dispose();
        _pipe = null;
        _connectedApp = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_gate.Wait(TimeSpan.FromSeconds(1)))
        {
            Disconnect();
            _gate.Release();
        }
    }
}
