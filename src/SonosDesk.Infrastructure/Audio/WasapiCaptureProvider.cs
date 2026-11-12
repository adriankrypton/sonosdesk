using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Localization;
using SonosDesk.Core.Models;
using static SonosDesk.Infrastructure.Audio.WasapiInterop;

namespace SonosDesk.Infrastructure.Audio;

// Audio inputs on Windows through WASAPI (shared mode, so other apps keep using the devices):
// - "loopback:<id>": what a playback device plays – the speakers, or "CABLE Input" of a virtual cable;
// - "capture:<id>": a recording device – microphone, line-in, "CABLE Output", Stereo Mix.
// Elsewhere IsSupported is false.
public sealed class WasapiCaptureProvider(ILogger<WasapiCaptureProvider> logger) : IAudioCaptureProvider
{
    internal const string LoopbackPrefix = "loopback:";
    internal const string CapturePrefix = "capture:";

    public bool IsSupported => OperatingSystem.IsWindows();

    public IReadOnlyList<AudioInputDevice> GetDevices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            return [.. ListDevices(DataFlow.Render), .. ListDevices(DataFlow.Capture)];
        }
        catch (COMException ex)
        {
            logger.LogWarning("Audio devices could not be listed: {Message}", ex.Message);
            return [];
        }
    }

    public IAudioCapture Open(string? deviceId)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new SonosException(SonosErrorKind.NotSupported, L.T("pcaudio.not_supported"));
        }

        return WasapiCapture.Open(deviceId, logger);
    }

    [SupportedOSPlatform("windows")]
    private static List<AudioInputDevice> ListDevices(DataFlow flow)
    {
        var enumerator = CreateEnumerator();
        var result = new List<AudioInputDevice>();
        try
        {
            string? defaultId = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(flow, Role.Console, out var defaultDevice);
                defaultDevice.GetId(out defaultId);
                Marshal.ReleaseComObject(defaultDevice);
            }
            catch (COMException)
            {
                // No device of this kind.
            }

            enumerator.EnumAudioEndpoints(flow, DeviceStateActive, out var collection);
            collection.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                collection.Item(i, out var device);
                try
                {
                    device.GetId(out var id);
                    var name = ReadFriendlyName(device) ?? id;
                    var kind = flow == DataFlow.Render ? AudioInputKind.Loopback : AudioInputKind.Capture;
                    var prefix = flow == DataFlow.Render ? LoopbackPrefix : CapturePrefix;
                    result.Add(new AudioInputDevice(prefix + id, name, kind, id == defaultId));
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }

            Marshal.ReleaseComObject(collection);
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }

        return [.. result.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
    }
}

// One open device. All COM calls run on the capture thread (an MTA thread of its own); Open waits until
// the device is initialized, so the sample rate is known before the stream is offered to a speaker.
[SupportedOSPlatform("windows")]
internal sealed class WasapiCapture : IAudioCapture
{
    // Asked of the Windows audio engine, which converts every device to it.
    public const int OutputRate = 48_000;
    private const long BufferDuration = 2_000_000; // 200 ms in 100-ns units
    private const int PollMilliseconds = 10;
    private const double SilenceAfterSeconds = 0.04;
    private const double MaxSilenceBlockSeconds = 0.2;

    private readonly ILogger _logger;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _initialized = new();
    private readonly ManualResetEventSlim _started = new();
    private volatile bool _stopping;
    private IPcmSink? _sink;
    private Exception? _openError;
    private AudioInputDevice? _device;
    private SampleConverter? _converter;

    private WasapiCapture(string? deviceId, ILogger logger)
    {
        _logger = logger;
        _thread = new Thread(() => Run(deviceId)) { IsBackground = true, Name = "SonosDesk audio capture", Priority = ThreadPriority.AboveNormal };
    }

    public event EventHandler<Exception>? Failed;

    public AudioInputDevice Device => _device!;

    public int SampleRate => _converter!.SampleRate;

    public static WasapiCapture Open(string? deviceId, ILogger logger)
    {
        var capture = new WasapiCapture(deviceId, logger);
        capture._thread.Start();
        capture._initialized.Wait();
        if (capture._openError is { } error)
        {
            capture._thread.Join();
            throw error is SonosException ? error : new SonosException(SonosErrorKind.Unreachable, L.F("pcaudio.open_failed", error.Message), error);
        }

        return capture;
    }

    public void Start(IPcmSink sink)
    {
        _sink = sink;
        _started.Set();
    }

    public void Dispose()
    {
        _stopping = true;
        _started.Set();
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    private void Run(string? deviceId)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        var mixFormat = IntPtr.Zero;
        try
        {
            enumerator = CreateEnumerator();
            var loopback = deviceId is null || deviceId.StartsWith(WasapiCaptureProvider.LoopbackPrefix, StringComparison.Ordinal);
            if (deviceId is null)
            {
                enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console, out device);
            }
            else
            {
                var id = deviceId[(loopback ? WasapiCaptureProvider.LoopbackPrefix.Length : WasapiCaptureProvider.CapturePrefix.Length)..];
                try
                {
                    enumerator.GetDevice(id, out device);
                }
                catch (COMException)
                {
                    throw new SonosException(SonosErrorKind.NotFound, L.T("pcaudio.device_missing"));
                }
            }

            device.GetId(out var deviceKey);
            var name = ReadFriendlyName(device) ?? deviceKey;
            _device = new AudioInputDevice((loopback ? WasapiCaptureProvider.LoopbackPrefix : WasapiCaptureProvider.CapturePrefix) + deviceKey, name,
                loopback ? AudioInputKind.Loopback : AudioInputKind.Capture, false);

            var iid = AudioClientId;
            device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var clientObject);
            client = (IAudioClient)clientObject;
            client.GetMixFormat(out mixFormat);
            _converter = Initialize(client, loopback, mixFormat);

            var captureId = AudioCaptureClientId;
            client.GetService(ref captureId, out var captureObject);
            capture = (IAudioCaptureClient)captureObject;
        }
        catch (Exception ex)
        {
            _openError = ex;
        }

        _initialized.Set();
        if (_openError is null)
        {
            _started.Wait();
            if (!_stopping)
            {
                try
                {
                    client!.Start();
                    Pump(capture!);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    _logger.LogWarning("Audio capture from {Device} stopped: {Message}", _device?.Name, ex.Message);
                    Failed?.Invoke(this, ex);
                }
                finally
                {
                    try
                    {
                        client!.Stop();
                    }
                    catch (COMException)
                    {
                        // The device is gone already.
                    }
                }
            }
        }

        if (mixFormat != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(mixFormat);
        }

        foreach (var com in new object?[] { capture, client, device, enumerator })
        {
            if (com is not null)
            {
                Marshal.ReleaseComObject(com);
            }
        }
    }

    // First choice: 48 kHz 16-bit stereo, converted by the audio engine (Windows 10 and later). If the
    // device refuses, its own mix format is taken and converted here (without changing the sample rate).
    private SampleConverter Initialize(IAudioClient client, bool loopback, IntPtr mixFormat)
    {
        var flags = loopback ? StreamFlagsLoopback : 0;
        var wanted = new WaveFormatEx
        {
            FormatTag = 1,
            Channels = 2,
            SamplesPerSec = OutputRate,
            BitsPerSample = 16,
            BlockAlign = 4,
            AvgBytesPerSec = OutputRate * 4,
        };
        var buffer = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(wanted, buffer, false);
            client.Initialize(ShareModeShared, flags | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality, BufferDuration, 0, buffer, IntPtr.Zero);
            return SampleConverter.Pcm16Stereo(OutputRate);
        }
        catch (COMException ex)
        {
            _logger.LogInformation("Audio engine conversion refused ({Message}); using the device format", ex.Message);
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }

        client.Initialize(ShareModeShared, flags, BufferDuration, 0, mixFormat, IntPtr.Zero);
        return SampleConverter.From(mixFormat);
    }

    private void Pump(IAudioCaptureClient capture)
    {
        var converter = _converter!;
        var sink = _sink!;
        var output = new short[converter.SampleRate]; // up to 0.5 s of stereo frames
        var clock = Stopwatch.StartNew();
        var lastOutput = TimeSpan.Zero;
        while (!_stopping)
        {
            var delivered = false;
            capture.GetNextPacketSize(out var packet);
            while (packet > 0 && !_stopping)
            {
                capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                if (frames > 0)
                {
                    var count = (int)Math.Min(frames, (uint)(output.Length / 2));
                    if ((flags & BufferFlagsSilent) != 0)
                    {
                        Array.Clear(output, 0, count * 2);
                    }
                    else
                    {
                        converter.Convert(data, count, output);
                    }

                    sink.Write(output.AsSpan(0, count * 2));
                    delivered = true;
                }

                capture.ReleaseBuffer(frames);
                capture.GetNextPacketSize(out packet);
            }

            var now = clock.Elapsed;
            if (delivered)
            {
                lastOutput = now;
            }
            else if ((now - lastOutput).TotalSeconds >= SilenceAfterSeconds)
            {
                // A playback device that plays nothing delivers nothing; the speaker gets silence instead.
                var seconds = Math.Min((now - lastOutput).TotalSeconds, MaxSilenceBlockSeconds);
                var frames = (int)(seconds * converter.SampleRate);
                Array.Clear(output, 0, frames * 2);
                sink.Write(output.AsSpan(0, frames * 2));
                lastOutput = now;
            }

            Thread.Sleep(PollMilliseconds);
        }
    }
}

// Device samples → interleaved 16-bit stereo.
[SupportedOSPlatform("windows")]
internal sealed class SampleConverter
{
    private readonly bool _float;
    private readonly int _bits;
    private readonly int _channels;
    private readonly int _blockAlign;
    private byte[] _scratch = [];

    private SampleConverter(int sampleRate, bool isFloat, int bits, int channels, int blockAlign)
    {
        SampleRate = sampleRate;
        _float = isFloat;
        _bits = bits;
        _channels = channels;
        _blockAlign = blockAlign;
    }

    public int SampleRate { get; }

    public static SampleConverter Pcm16Stereo(int sampleRate) => new(sampleRate, false, 16, 2, 4);

    public static SampleConverter From(IntPtr waveFormat)
    {
        var format = Marshal.PtrToStructure<WaveFormatEx>(waveFormat);
        var tag = format.FormatTag;
        if (tag == 0xFFFE && format.ExtraSize >= 22)
        {
            var subtype = Marshal.PtrToStructure<Guid>(waveFormat + 24);
            tag = subtype == SubtypeFloat ? (ushort)3 : subtype == SubtypePcm ? (ushort)1 : (ushort)0;
        }

        var isFloat = tag == 3 && format.BitsPerSample == 32;
        if (!isFloat && !(tag == 1 && format.BitsPerSample is 16 or 24 or 32))
        {
            throw new SonosException(SonosErrorKind.NotSupported, L.T("pcaudio.format_unsupported"));
        }

        return new SampleConverter((int)format.SamplesPerSec, isFloat, format.BitsPerSample, Math.Max((int)format.Channels, 1), format.BlockAlign);
    }

    // Stereo devices pass through; mono is doubled; surround keeps front left/right.
    public void Convert(IntPtr data, int frames, short[] output)
    {
        if (!_float && _bits == 16 && _channels == 2 && _blockAlign == 4)
        {
            Marshal.Copy(data, output, 0, frames * 2);
            return;
        }

        var length = frames * _blockAlign;
        if (_scratch.Length < length)
        {
            _scratch = new byte[length];
        }

        Marshal.Copy(data, _scratch, 0, length);
        var bytesPerSample = _bits / 8;
        for (var i = 0; i < frames; i++)
        {
            var frame = _scratch.AsSpan(i * _blockAlign);
            var left = Read(frame);
            var right = _channels > 1 ? Read(frame[bytesPerSample..]) : left;
            output[i * 2] = left;
            output[(i * 2) + 1] = right;
        }
    }

    private short Read(ReadOnlySpan<byte> sample)
    {
        if (_float)
        {
            var value = BinaryPrimitives.ReadSingleLittleEndian(sample);
            return (short)Math.Clamp((int)MathF.Round(value * 32767f), short.MinValue, short.MaxValue);
        }

        return _bits switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(sample),
            24 => (short)((sample[2] << 8) | sample[1]),
            _ => (short)(BinaryPrimitives.ReadInt32LittleEndian(sample) >> 16),
        };
    }
}
