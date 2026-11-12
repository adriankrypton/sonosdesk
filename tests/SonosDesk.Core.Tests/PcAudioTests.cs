using Microsoft.Extensions.Logging.Abstractions;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Models;
using SonosDesk.Core.Services;

namespace SonosDesk.Core.Tests;

public class PcAudioServiceTests
{
    private readonly FakeControlService _control = new();
    private readonly FakeConfiguration _configuration = new();
    private readonly FakeCaptureProvider _capture = new();
    private readonly FakeLiveHost _host = new();
    private readonly LiveStateService _state = new();
    private readonly PcAudioService _service;

    public PcAudioServiceTests()
    {
        _service = new PcAudioService(_capture, _host, _control, _state, _configuration, NullLogger<PcAudioService>.Instance);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private GroupSnapshot Snapshot(string groupId, Uri? stream, TransportState transport = TransportState.Playing) => new()
    {
        Group = _state.Topology.FindGroup(groupId)!,
        Playback = new PlaybackState { Transport = transport, Source = PlaybackSource.Stream, StreamUri = stream },
    };

    [Fact]
    public async Task Start_offers_the_stream_to_the_coordinator_and_plays_it()
    {
        await _service.StartAsync("capture:mic", "G1", PcAudioFormat.Flac);

        Assert.Equal("192.168.1.10", _host.Client);
        Assert.Equal(PcAudioFormat.Flac, _host.Format);
        Assert.Contains($"live:G1=audio/flac@{_host.Url!.AbsolutePath}", _control.Calls);
        Assert.True(_capture.Last!.Started);
        Assert.True(_service.State.IsActive);
        Assert.Equal("Wohnzimmer", _service.State.Room);
        Assert.Equal(48_000, _service.State.SampleRate);
        Assert.Equal("capture:mic", _configuration.Current.PcAudioDeviceId);
        Assert.Equal(PcAudioFormat.Flac, _configuration.Current.PcAudioFormat);
    }

    [Fact]
    public async Task Stop_pauses_the_room_and_closes_the_input()
    {
        await _service.StartAsync(null, "G1");

        await _service.StopAsync();

        Assert.Contains("pause:G1", _control.Calls);
        Assert.True(_capture.Last!.Disposed);
        Assert.Equal(_host.Url, _host.Released);
        Assert.False(_service.State.IsActive);
    }

    [Fact]
    public async Task Another_source_in_the_room_ends_the_session_without_pausing()
    {
        await _service.StartAsync(null, "G1");
        var url = _host.Url!;

        // The room still reports the previous radio station: no reason to stop yet.
        _state.Raise(Snapshot("G1", new Uri("http://radio.example/stream.mp3")));
        await Task.Delay(50);
        Assert.True(_service.State.IsActive);

        _state.Raise(Snapshot("G1", url));
        _state.Raise(Snapshot("G1", new Uri("http://radio.example/stream.mp3")));
        await Eventually(() => !_service.State.IsActive);

        Assert.DoesNotContain("pause:G1", _control.Calls);
        Assert.True(_capture.Last!.Disposed);
    }

    [Fact]
    public async Task A_lost_input_ends_the_session_with_a_message()
    {
        await _service.StartAsync(null, "G1");

        _capture.Last!.Fail();
        await Eventually(() => !_service.State.IsActive);

        Assert.NotNull(_service.State.Error);
        Assert.Contains("pause:G1", _control.Calls);
    }

    [Fact]
    public async Task A_wav_stream_that_reached_its_size_limit_is_started_again()
    {
        await _service.StartAsync(null, "G1", PcAudioFormat.Wav);
        var url = _host.Url!;

        _host.Raise(new LiveStreamClientEvent(url, Connected: true, 0));
        await Eventually(() => _service.State.IsConnected);
        _host.Raise(new LiveStreamClientEvent(url, Connected: false, 2_000_000_000, ReachedLimit: true));

        await Eventually(() => _control.Calls.Count(c => c.StartsWith("live:G1", StringComparison.Ordinal)) == 2);
    }

    [Fact]
    public async Task The_session_follows_the_stream_into_a_new_group()
    {
        await _service.StartAsync(null, "G1");
        var url = _host.Url!;

        _state.Raise(Snapshot("G2", url));
        await Eventually(() => _service.State.GroupId == "G2");

        Assert.Equal("Büro", _service.State.Room);
        Assert.True(_service.State.IsActive);
    }

    private sealed class FakeCaptureProvider : IAudioCaptureProvider
    {
        public FakeCapture? Last { get; private set; }

        public bool IsSupported => true;

        public IReadOnlyList<AudioInputDevice> GetDevices() => [new("loopback:spk", "Speakers", AudioInputKind.Loopback, true)];

        public IAudioCapture Open(string? deviceId)
        {
            Last = new FakeCapture(new AudioInputDevice(deviceId ?? "loopback:spk", "Speakers", AudioInputKind.Loopback, deviceId is null));
            return Last;
        }
    }

    private sealed class FakeCapture(AudioInputDevice device) : IAudioCapture
    {
        public event EventHandler<Exception>? Failed;

        public AudioInputDevice Device { get; } = device;

        public int SampleRate => 48_000;

        public bool Started { get; private set; }

        public bool Disposed { get; private set; }

        public void Start(IPcmSink sink) => Started = true;

        public void Fail() => Failed?.Invoke(this, new InvalidOperationException("unplugged"));

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLiveHost : ILiveStreamHost
    {
        public event EventHandler<LiveStreamClientEvent>? ClientChanged;

        public string? Client { get; private set; }

        public PcAudioFormat Format { get; private set; }

        public Uri? Url { get; private set; }

        public Uri? Released { get; private set; }

        public LiveStreamRegistration RegisterLive(IPcmSource source, PcAudioFormat format, string clientHost)
        {
            Client = clientHost;
            Format = format;
            var extension = format == PcAudioFormat.Flac ? "flac" : "wav";
            Url = new Uri($"http://192.168.1.2:5000/live/{Guid.NewGuid():N}.{extension}");
            return new LiveStreamRegistration(Url, format == PcAudioFormat.Flac ? "audio/flac" : "audio/wav");
        }

        public void ReleaseLive(Uri url) => Released = url;

        public void Raise(LiveStreamClientEvent change) => ClientChanged?.Invoke(this, change);
    }

    private sealed class LiveStateService : ISonosStateService
    {
        public SonosTopology Topology { get; } = new(
            [
                new SonosGroup
                {
                    Id = "G1",
                    CoordinatorId = "LIVING",
                    Members = [TestTopology.Player("LIVING", "Wohnzimmer", "G1", coordinator: true) with { Location = new Uri("http://192.168.1.10:1400/xml/device_description.xml") }],
                },
                new SonosGroup
                {
                    Id = "G2",
                    CoordinatorId = "OFFICE",
                    Members = [TestTopology.Player("OFFICE", "Büro", "G2", coordinator: true) with { Location = new Uri("http://192.168.1.11:1400/xml/device_description.xml") }],
                },
            ],
            DateTimeOffset.UnixEpoch);

        public IReadOnlyList<GroupSnapshot> Groups => [];

        public string? ActiveRoom => null;

        public string? PreferredActiveRoom => null;

        public GroupSnapshot? ActiveGroup => null;

        public bool IsUiActive { get; set; }

        public event EventHandler? TopologyChanged { add { } remove { } }

        public event EventHandler<GroupSnapshot>? GroupUpdated;

        public event EventHandler? ActiveRoomChanged { add { } remove { } }

        public void Raise(GroupSnapshot snapshot) => GroupUpdated?.Invoke(this, snapshot);

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public void SetActiveRoom(string? roomName)
        {
        }

        public Task RefreshTopologyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<GroupSnapshot?> RefreshGroupAsync(string groupId, CancellationToken cancellationToken = default) => Task.FromResult<GroupSnapshot?>(null);

        public void RequestGroupRefresh(string groupId)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
