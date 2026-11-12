using SonosDesk.Core.Models;

namespace SonosDesk.Core.Interfaces;

/// <summary>Receives captured audio: interleaved 16-bit stereo samples, in real time.</summary>
public interface IPcmSink
{
    void Write(ReadOnlySpan<short> interleavedStereo);
}

/// <summary>Audio inputs of this computer (WASAPI on Windows).</summary>
public interface IAudioCaptureProvider
{
    bool IsSupported { get; }

    IReadOnlyList<AudioInputDevice> GetDevices();

    /// <summary>Opens a device (null: what the default playback device plays). Capturing starts with <see cref="IAudioCapture.Start"/>.</summary>
    IAudioCapture Open(string? deviceId);
}

public interface IAudioCapture : IDisposable
{
    AudioInputDevice Device { get; }

    int SampleRate { get; }

    /// <summary>The device stopped delivering audio (unplugged, disabled, exclusive use by another app).</summary>
    event EventHandler<Exception>? Failed;

    /// <summary>
    /// Starts capturing into <paramref name="sink"/>. Silence fills the gaps when the input delivers nothing
    /// (a loopback device that plays nothing), so the stream never stalls.
    /// </summary>
    void Start(IPcmSink sink);
}

public sealed record LiveStreamRegistration(Uri Url, string ContentType);

/// <summary>A speaker connected to or left a live stream; ReachedLimit: a WAV stream reached the size its header announced.</summary>
public sealed record LiveStreamClientEvent(Uri Url, bool Connected, long BytesSent, bool ReachedLimit = false);

/// <summary>Serves live PCM to a speaker in the local network as a WAV or FLAC stream.</summary>
public interface ILiveStreamHost
{
    event EventHandler<LiveStreamClientEvent>? ClientChanged;

    /// <summary>Registers a stream only <paramref name="clientHost"/> may fetch.</summary>
    LiveStreamRegistration RegisterLive(IPcmSource source, PcAudioFormat format, string clientHost);

    void ReleaseLive(Uri url);
}

/// <summary>A live PCM source that several listeners can read from.</summary>
public interface IPcmSource
{
    int SampleRate { get; }

    IPcmReader Subscribe();
}

public interface IPcmReader : IDisposable
{
    /// <summary>The next block of interleaved stereo samples; null when the source has ended.</summary>
    ValueTask<short[]?> ReadAsync(CancellationToken cancellationToken);
}
