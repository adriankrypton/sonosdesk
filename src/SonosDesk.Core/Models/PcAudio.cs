namespace SonosDesk.Core.Models;

/// <summary>How an audio input is captured.</summary>
public enum AudioInputKind
{
    /// <summary>What a playback device plays ("what you hear"), e.g. speakers or "CABLE Input" of a virtual cable.</summary>
    Loopback,

    /// <summary>A recording device: microphone, line-in or the output side of a virtual cable ("CABLE Output").</summary>
    Capture,
}

public sealed record AudioInputDevice(string Id, string Name, AudioInputKind Kind, bool IsDefault);

/// <summary>Format of the stream the speaker fetches.</summary>
public enum PcAudioFormat
{
    /// <summary>Uncompressed 16-bit PCM in a WAV container; every Sonos plays it (about 1.5 Mbit/s).</summary>
    Wav,

    /// <summary>Lossless FLAC, about half the data of WAV; needs current Sonos software.</summary>
    Flac,
}

/// <summary>State of the PC audio stream ("play PC audio on a Sonos room").</summary>
public sealed record PcAudioState
{
    public static PcAudioState Idle { get; } = new();

    public bool IsActive { get; init; }

    public AudioInputDevice? Device { get; init; }

    public string? GroupId { get; init; }

    /// <summary>Coordinator room of the group that plays the stream.</summary>
    public string? Room { get; init; }

    public PcAudioFormat Format { get; init; }

    public int SampleRate { get; init; }

    /// <summary>True while the speaker fetches the stream.</summary>
    public bool IsConnected { get; init; }

    public string? Error { get; init; }
}
