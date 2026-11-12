using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Localization;
using SonosDesk.Core.Models;

namespace SonosDesk.Core.Services;

/// <summary>
/// Plays an audio input of this computer on a Sonos room: what the PC plays (loopback), a microphone,
/// line-in or a virtual cable. The speaker fetches a live WAV/FLAC stream from SonosDesk, like a radio
/// station; Sonos buffers a few seconds, so it suits music, not video.
/// </summary>
public sealed partial class PcAudioService : IAsyncDisposable, IDisposable
{
    private readonly IAudioCaptureProvider _captureProvider;
    private readonly ILiveStreamHost _host;
    private readonly ISonosControlService _control;
    private readonly ISonosStateService _state;
    private readonly ISonosConfigurationService _configuration;
    private readonly ILogger<PcAudioService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;
    private bool _disposed;

    public PcAudioService(
        IAudioCaptureProvider captureProvider,
        ILiveStreamHost host,
        ISonosControlService control,
        ISonosStateService state,
        ISonosConfigurationService configuration,
        ILogger<PcAudioService> logger)
    {
        _captureProvider = captureProvider;
        _host = host;
        _control = control;
        _state = state;
        _configuration = configuration;
        _logger = logger;
        _host.ClientChanged += OnClientChanged;
        _state.GroupUpdated += OnGroupUpdated;
    }

    public event EventHandler<PcAudioState>? StateChanged;

    public bool IsSupported => _captureProvider.IsSupported;

    public PcAudioState State { get; private set; } = PcAudioState.Idle;

    /// <summary>A live stream SonosDesk serves (http://…/live/&lt;token&gt;.wav|.flac): not a radio station to pass on.</summary>
    public static bool IsLiveStreamUrl(Uri? url) => url is { IsAbsoluteUri: true } && LivePath().IsMatch(url.AbsolutePath);

    public IReadOnlyList<AudioInputDevice> GetDevices() => _captureProvider.GetDevices();

    public async Task StartAsync(string? deviceId, string groupId, PcAudioFormat? format = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_captureProvider.IsSupported)
        {
            throw new SonosException(SonosErrorKind.NotSupported, L.T("pcaudio.not_supported"));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Switching input or room: the old stream goes, the room plays the new one right away.
            await EndSessionAsync(pauseSonos: false, error: null).ConfigureAwait(false);

            var group = _state.Topology.FindGroup(groupId) ?? throw new SonosException(SonosErrorKind.NotFound, L.T("pcaudio.room_missing"));
            var coordinator = group.Coordinator ?? throw new SonosException(SonosErrorKind.NotFound, L.T("pcaudio.room_missing"));
            var host = coordinator.Location?.Host ?? throw new SonosException(SonosErrorKind.Unreachable, L.T("pcaudio.room_missing"));
            var chosen = format ?? _configuration.Current.PcAudioFormat;

            var capture = _captureProvider.Open(string.IsNullOrWhiteSpace(deviceId) ? null : deviceId);
            var broadcaster = new PcmBroadcaster(capture.SampleRate);
            Session? session = null;
            try
            {
                capture.Failed += OnCaptureFailed;
                capture.Start(broadcaster);
                var registration = _host.RegisterLive(broadcaster, chosen, host);
                session = new Session(capture, broadcaster, registration, group.Id, coordinator.RoomName, chosen);
                _session = session;
                await _control.Playback.PlayLiveAudioAsync(group.Id, registration.Url, registration.ContentType, L.T("pcaudio.stream_title"), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                _session = null;
                if (session is not null)
                {
                    _host.ReleaseLive(session.Url);
                }

                broadcaster.Complete();
                capture.Failed -= OnCaptureFailed;
                capture.Dispose();
                throw;
            }

            _logger.LogInformation("PC audio from {Device} plays in {Room} ({Format}, {Rate} Hz)", capture.Device.Name, coordinator.RoomName, chosen, capture.SampleRate);
            Publish(session.ToState());
            await RememberAsync(deviceId, chosen).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the stream; the room is paused.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EndSessionAsync(pauseSonos: true, error: null).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Without waiting for the network: the input and the stream are released, the room is not paused.
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.ClientChanged -= OnClientChanged;
        _state.GroupUpdated -= OnGroupUpdated;
        if (_session is { } session)
        {
            _session = null;
            _host.ReleaseLive(session.Url);
            session.Broadcaster.Complete();
            session.Capture.Failed -= OnCaptureFailed;
            session.Capture.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.ClientChanged -= OnClientChanged;
        _state.GroupUpdated -= OnGroupUpdated;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await EndSessionAsync(pauseSonos: true, error: null).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EndSessionAsync(bool pauseSonos, string? error)
    {
        if (_session is not { } session)
        {
            if (error is not null)
            {
                Publish(PcAudioState.Idle with { Error = error });
            }

            return;
        }

        _session = null;
        if (pauseSonos)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _control.Playback.PauseAsync(session.GroupId, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SonosException or OperationCanceledException)
            {
                _logger.LogDebug("Room could not be paused after PC audio: {Message}", ex.Message);
            }
        }

        _host.ReleaseLive(session.Url);
        session.Broadcaster.Complete();
        session.Capture.Failed -= OnCaptureFailed;
        session.Capture.Dispose();
        _logger.LogInformation("PC audio stopped{Reason}", error is null ? string.Empty : $" ({error})");
        Publish(PcAudioState.Idle with { Error = error });
    }

    private async Task RememberAsync(string? deviceId, PcAudioFormat format)
    {
        var current = _configuration.Current;
        var id = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        if (current.PcAudioDeviceId == id && current.PcAudioFormat == format)
        {
            return;
        }

        try
        {
            await _configuration.UpdateAsync(s => s with { PcAudioDeviceId = id, PcAudioFormat = format }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("PC audio choice could not be saved: {Message}", ex.Message);
        }
    }

    private void OnCaptureFailed(object? sender, Exception error) => _ = RunLockedAsync(async () =>
    {
        if (_session is { } session && ReferenceEquals(session.Capture, sender))
        {
            await EndSessionAsync(pauseSonos: true, L.T("pcaudio.device_lost")).ConfigureAwait(false);
        }
    });

    private void OnClientChanged(object? sender, LiveStreamClientEvent change) => _ = RunLockedAsync(async () =>
    {
        if (_session is not { } session || session.Url != change.Url)
        {
            return;
        }

        session.Connections = Math.Max(0, session.Connections + (change.Connected ? 1 : -1));
        Publish(session.ToState());

        // A WAV stream ends after about 2 GB (3 hours); the room simply starts it again.
        if (change.ReachedLimit)
        {
            try
            {
                await _control.Playback.PlayLiveAudioAsync(session.GroupId, session.Url, session.Registration.ContentType, L.T("pcaudio.stream_title"))
                    .ConfigureAwait(false);
            }
            catch (SonosException ex)
            {
                _logger.LogWarning("PC audio could not be resumed: {Message}", ex.Message);
            }
        }
    });

    // Follows the stream when rooms are grouped differently, and ends the session when the room plays
    // something else (another source chosen in the Sonos app or in SonosDesk).
    private void OnGroupUpdated(object? sender, GroupSnapshot snapshot) => _ = RunLockedAsync(async () =>
    {
        if (_session is not { } session || snapshot.Playback is not { } playback)
        {
            return;
        }

        var playsOurs = playback.StreamUri is { } stream && stream.AbsoluteUri == session.Url.AbsoluteUri;
        if (playsOurs)
        {
            session.Confirmed = true;
            if (session.GroupId != snapshot.Group.Id || session.Room != snapshot.Group.Coordinator?.RoomName)
            {
                session.GroupId = snapshot.Group.Id;
                session.Room = snapshot.Group.Coordinator?.RoomName ?? session.Room;
                Publish(session.ToState());
            }

            return;
        }

        var isOurRoom = snapshot.Group.Id == session.GroupId || (session.Room is { } room && snapshot.Group.Coordinator?.RoomName == room);
        if (isOurRoom && session.Confirmed && playback.IsPlaying)
        {
            await EndSessionAsync(pauseSonos: false, error: null).ConfigureAwait(false);
        }
    });

    private async Task RunLockedAsync(Func<Task> action)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SonosException or OperationCanceledException or IOException)
        {
            _logger.LogWarning("PC audio: {Message}", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Publish(PcAudioState state)
    {
        State = state;
        StateChanged?.Invoke(this, state);
    }

    [GeneratedRegex("^/live/[0-9a-f]{32}\\.(wav|flac)$")]
    private static partial Regex LivePath();

    private sealed class Session(IAudioCapture capture, PcmBroadcaster broadcaster, LiveStreamRegistration registration, string groupId, string room, PcAudioFormat format)
    {
        public IAudioCapture Capture { get; } = capture;

        public PcmBroadcaster Broadcaster { get; } = broadcaster;

        public LiveStreamRegistration Registration { get; } = registration;

        public Uri Url => Registration.Url;

        public PcAudioFormat Format { get; } = format;

        public string GroupId { get; set; } = groupId;

        public string? Room { get; set; } = room;

        public int Connections { get; set; }

        // The room reported the stream as its source at least once; until then its state may still show the
        // previous source, which must not end the session.
        public bool Confirmed { get; set; }

        public PcAudioState ToState() => new()
        {
            IsActive = true,
            Device = Capture.Device,
            GroupId = GroupId,
            Room = Room,
            Format = Format,
            SampleRate = Capture.SampleRate,
            IsConnected = Connections > 0,
        };
    }
}
