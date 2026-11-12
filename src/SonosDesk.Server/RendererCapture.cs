using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Localization;
using SonosDesk.Core.Models;

namespace SonosDesk.Server;

public sealed record RendererInputDto(string Id, string Name);

public sealed record RendererInputsRequest(IReadOnlyList<RendererInputDto>? Devices);

// Audio inputs on macOS: the server has no capture API there, so the Electron window records the input
// (getUserMedia: microphone, line-in, a virtual device such as BlackHole) and sends it here over a
// WebSocket as 48 kHz 16-bit stereo. "pcAudioCapture" events tell the window when to start and stop.
public sealed class RendererCaptureProvider(EventHub hub, ILogger<RendererCaptureProvider> logger) : IAudioCaptureProvider
{
    public const int SampleRate = 48_000;
    private readonly ConcurrentDictionary<string, RendererCapture> _captures = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<AudioInputDevice> _devices = [];

    public bool IsSupported => true;

    public IReadOnlyList<AudioInputDevice> GetDevices() => _devices;

    // The window lists its inputs (names need the microphone permission there).
    public void SetDevices(IReadOnlyList<RendererInputDto> devices) => _devices = devices
        .Where(d => !string.IsNullOrWhiteSpace(d.Id))
        .Take(64)
        .Select((d, i) => new AudioInputDevice(d.Id.Length > 300 ? d.Id[..300] : d.Id, string.IsNullOrWhiteSpace(d.Name) ? d.Id : d.Name.Trim(), AudioInputKind.Capture, i == 0))
        .ToList();

    public IAudioCapture Open(string? deviceId)
    {
        var device = (deviceId is null ? _devices.FirstOrDefault() : _devices.FirstOrDefault(d => d.Id == deviceId))
            ?? throw new SonosException(SonosErrorKind.NotFound, L.T("pcaudio.device_missing"));
        if (hub.ClientCount == 0)
        {
            throw new SonosException(SonosErrorKind.Unreachable, L.T("pcaudio.device_missing"));
        }

        var capture = new RendererCapture(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), device, this);
        _captures[capture.Session] = capture;
        return capture;
    }

    public async Task AcceptAsync(string session, WebSocket socket, CancellationToken cancellationToken)
    {
        if (!_captures.TryGetValue(session, out var capture))
        {
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unknown session", cancellationToken).ConfigureAwait(false);
            return;
        }

        await capture.ReceiveAsync(socket, cancellationToken).ConfigureAwait(false);
    }

    internal void Publish(RendererCapture capture, string action) =>
        hub.Publish("pcAudioCapture", new { action, session = capture.Session, deviceId = capture.Device.Id, sampleRate = SampleRate });

    internal void Remove(RendererCapture capture)
    {
        _captures.TryRemove(capture.Session, out _);
        Publish(capture, "stop");
    }

    internal void Log(string message, string device) => logger.LogInformation(message, device);
}

public sealed class RendererCapture : IAudioCapture
{
    // The window needs a moment to open the input; until audio arrives the speaker gets silence.
    private static readonly TimeSpan SilenceAfter = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private readonly RendererCaptureProvider _owner;
    private readonly CancellationTokenSource _stop = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lock _gate = new();
    private IPcmSink? _sink;
    private TimeSpan _lastAudio;
    private bool _connected;
    private bool _disposed;

    internal RendererCapture(string session, AudioInputDevice device, RendererCaptureProvider owner)
    {
        Session = session;
        Device = device;
        _owner = owner;
    }

    public event EventHandler<Exception>? Failed;

    public string Session { get; }

    public AudioInputDevice Device { get; }

    public int SampleRate => RendererCaptureProvider.SampleRate;

    public void Start(IPcmSink sink)
    {
        _sink = sink;
        _lastAudio = _clock.Elapsed;
        _owner.Publish(this, "start");
        _ = FillSilenceAsync(_stop.Token);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _stop.Cancel();
        _owner.Remove(this);
    }

    internal async Task ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        // Received bytes after the incomplete stereo frame (up to 3 bytes) the last message ended with.
        const int FrameBytes = 4;
        var buffer = new byte[64 * 1024];
        var pending = 0;
        _connected = true;
        _owner.Log("PC audio from the window ({Device}) connected", Device.Name);
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(pending), linked.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
                    break;
                }

                // Little-endian 16-bit stereo; a message may end in the middle of a frame, which then
                // waits for the rest.
                var available = pending + result.Count;
                var whole = available / FrameBytes * FrameBytes;
                Write(MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, whole)));
                pending = available - whole;
                buffer.AsSpan(whole, pending).CopyTo(buffer);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // Closed by the window or on stop.
        }

        if (!_stop.IsCancellationRequested)
        {
            Failed?.Invoke(this, new IOException("The window stopped sending audio."));
        }
    }

    private void Write(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty || _sink is not { } sink)
        {
            return;
        }

        lock (_gate)
        {
            _lastAudio = _clock.Elapsed;
            sink.Write(samples);
        }
    }

    private async Task FillSilenceAsync(CancellationToken cancellationToken)
    {
        var silence = new short[SampleRate / 5 * 2];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!_connected && _clock.Elapsed > ConnectTimeout)
                {
                    Failed?.Invoke(this, new TimeoutException("The window did not start the audio input."));
                    return;
                }

                lock (_gate)
                {
                    var gap = _clock.Elapsed - _lastAudio;
                    if (gap >= SilenceAfter && _sink is { } sink)
                    {
                        var frames = (int)Math.Min(gap.TotalSeconds * SampleRate, silence.Length / 2);
                        sink.Write(silence.AsSpan(0, frames * 2));
                        _lastAudio = _clock.Elapsed;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
