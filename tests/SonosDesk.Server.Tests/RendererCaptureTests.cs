using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging.Abstractions;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Models;
using SonosDesk.Server;

namespace SonosDesk.Server.Tests;

public sealed class RendererCaptureTests
{
    private sealed class Sink : IPcmSink
    {
        private readonly List<short> _samples = [];

        public short[] Samples
        {
            get
            {
                lock (_samples)
                {
                    return [.. _samples];
                }
            }
        }

        public void Write(ReadOnlySpan<short> interleavedStereo)
        {
            lock (_samples)
            {
                _samples.AddRange(interleavedStereo.ToArray());
            }
        }
    }

    // A connected client/server WebSocket pair over loopback TCP.
    private static async Task<(WebSocket Client, WebSocket Server, IDisposable Connection)> PairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await listener.AcceptTcpClientAsync();
        await connect;
        listener.Stop();
        var clientSocket = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false });
        var serverSocket = WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true });
        return (clientSocket, serverSocket, new Connection(client, accepted));
    }

    private sealed class Connection(TcpClient a, TcpClient b) : IDisposable
    {
        public void Dispose()
        {
            a.Dispose();
            b.Dispose();
        }
    }

    private static RendererCaptureProvider Provider(out EventHub hub)
    {
        hub = new EventHub(NullLogger<EventHub>.Instance);
        var provider = new RendererCaptureProvider(hub, NullLogger<RendererCaptureProvider>.Instance);
        provider.SetDevices([new RendererInputDto("blackhole", "BlackHole 2ch"), new RendererInputDto("mic", "MacBook Pro Microphone")]);
        return provider;
    }

    [Fact]
    public void Inputs_from_the_window_are_listed_as_recording_devices()
    {
        var provider = Provider(out _);

        var devices = provider.GetDevices();

        Assert.Equal(["blackhole", "mic"], devices.Select(d => d.Id));
        Assert.All(devices, d => Assert.Equal(AudioInputKind.Capture, d.Kind));
        Assert.True(provider.IsSupported);
    }

    [Fact]
    public void Without_a_connected_window_no_input_can_be_opened()
    {
        var provider = Provider(out _);

        Assert.Throws<SonosException>(() => provider.Open("mic"));
    }

    [Fact]
    public async Task Audio_from_the_window_reaches_the_stream_even_when_split_mid_sample()
    {
        var provider = Provider(out var hub);
        var (eventsClient, eventsServer, eventsConnection) = await PairAsync();
        using var _ = eventsConnection;
        using var hubCancel = new CancellationTokenSource();
        var hubTask = hub.AcceptAsync(eventsServer, () => new { }, hubCancel.Token);
        for (var i = 0; i < 100 && hub.ClientCount == 0; i++)
        {
            await Task.Delay(10);
        }

        using var capture = (RendererCapture)provider.Open("blackhole");
        var sink = new Sink();
        capture.Start(sink);
        var (client, server, connection) = await PairAsync();
        using var __ = connection;
        var receive = provider.AcceptAsync(capture.Session, server, CancellationToken.None);

        // Samples 1, -2, 3, -4 as little-endian bytes, sent as 3 + 5 bytes.
        byte[] bytes = [0x01, 0x00, 0xFE, 0xFF, 0x03, 0x00, 0xFC, 0xFF];
        await client.SendAsync(bytes.AsMemory(0, 3), WebSocketMessageType.Binary, true, CancellationToken.None);
        await client.SendAsync(bytes.AsMemory(3), WebSocketMessageType.Binary, true, CancellationToken.None);
        for (var i = 0; i < 200 && !sink.Samples.Contains((short)-4); i++)
        {
            await Task.Delay(10);
        }

        var samples = sink.Samples.Where(s => s != 0).ToArray();
        Assert.Equal([1, -2, 3, -4], samples);

        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closeTimeout.Token);
        capture.Dispose();
        await receive.WaitAsync(TimeSpan.FromSeconds(5));
        await hubCancel.CancelAsync();
        await eventsClient.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        try
        {
            await hubTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task Silence_fills_the_stream_until_the_window_sends_audio()
    {
        var provider = Provider(out var hub);
        var (eventsClient, eventsServer, eventsConnection) = await PairAsync();
        using var _ = eventsConnection;
        using var hubCancel = new CancellationTokenSource();
        var hubTask = hub.AcceptAsync(eventsServer, () => new { }, hubCancel.Token);
        for (var i = 0; i < 100 && hub.ClientCount == 0; i++)
        {
            await Task.Delay(10);
        }

        using var capture = provider.Open(null);
        var sink = new Sink();
        capture.Start(sink);
        await Task.Delay(400);
        capture.Dispose();

        Assert.Equal("blackhole", capture.Device.Id);
        Assert.True(sink.Samples.Length >= RendererCaptureProvider.SampleRate / 10 * 2, $"{sink.Samples.Length} samples of silence");
        Assert.All(sink.Samples, s => Assert.Equal(0, s));
        await hubCancel.CancelAsync();
        try
        {
            await hubTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }

        eventsClient.Dispose();
    }
}
