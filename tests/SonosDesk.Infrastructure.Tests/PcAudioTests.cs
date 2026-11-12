using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Models;
using SonosDesk.Core.Services;
using SonosDesk.Infrastructure.Audio;
using SonosDesk.Infrastructure.Receivers;

namespace SonosDesk.Infrastructure.Tests;

public class FlacEncoderTests
{
    private static short[] Signal(int frames, Func<int, (double Left, double Right)> sample)
    {
        var result = new short[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var (l, r) = sample(i);
            result[i * 2] = (short)Math.Clamp(Math.Round(l), short.MinValue, short.MaxValue);
            result[(i * 2) + 1] = (short)Math.Clamp(Math.Round(r), short.MinValue, short.MaxValue);
        }

        return result;
    }

    private static byte[] Encode(short[] samples, int sampleRate = 48_000, int chunk = 960)
    {
        var encoder = new FlacEncoder(sampleRate);
        var output = new ArrayBufferWriter<byte>();
        output.Write(encoder.StreamHeader());
        for (var offset = 0; offset < samples.Length; offset += chunk * 2)
        {
            encoder.Encode(samples.AsSpan(offset, Math.Min(chunk * 2, samples.Length - offset)), output);
        }

        encoder.Flush(output);
        return output.WrittenSpan.ToArray();
    }

    [Fact]
    public void Music_like_audio_round_trips_and_is_smaller_than_wav()
    {
        var random = new Random(7);
        var samples = Signal(4096 * 3 + 1000, i => (
            (9000 * Math.Sin(i * 0.031)) + (3000 * Math.Sin(i * 0.17)) + random.Next(-300, 300),
            (8000 * Math.Sin((i * 0.029) + 1)) + (2500 * Math.Sin(i * 0.2)) + random.Next(-300, 300)));

        var flac = Encode(samples);
        var (rate, decoded) = FlacTestDecoder.Decode(flac);

        Assert.Equal(48_000, rate);
        Assert.Equal(samples, decoded);
        Assert.True(flac.Length < samples.Length * 2 * 0.7, $"FLAC {flac.Length} bytes for {samples.Length * 2} bytes of PCM");
    }

    [Fact]
    public void Silence_becomes_constant_subframes()
    {
        var samples = new short[4096 * 2 * 4];

        var flac = Encode(samples, 44_100);
        var (rate, decoded) = FlacTestDecoder.Decode(flac);

        Assert.Equal(44_100, rate);
        Assert.Equal(samples, decoded);
        Assert.True(flac.Length < 200, $"{flac.Length} bytes for 4 blocks of silence");
    }

    [Fact]
    public void Extreme_values_and_identical_channels_round_trip()
    {
        var random = new Random(3);
        var square = Signal(4096, i => i % 2 == 0 ? (short.MaxValue, short.MinValue) : (short.MinValue, short.MaxValue));
        var noise = Signal(4096, _ => (random.Next(short.MinValue, short.MaxValue + 1), random.Next(short.MinValue, short.MaxValue + 1)));
        var mono = Signal(5000, i => { var v = 20000 * Math.Sin(i * 0.05); return (v, v); });
        var samples = square.Concat(noise).Concat(mono).ToArray();

        Assert.Equal(samples, FlacTestDecoder.Decode(Encode(samples, 32_000)).Samples);
    }
}

public class LiveStreamTests
{
    private static StreamRelayServer CreateServer() => new(
        NullLogger<StreamRelayServer>.Instance,
        new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
        _ => IPAddress.Loopback,
        IPAddress.Loopback,
        TimeProvider.System);

    // Reads the response while 'feed' writes audio every 10 ms, like a capture device.
    private static async Task<byte[]> FetchAsync(Uri url, int bytes, Action feed)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, url.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {url.PathAndQuery} HTTP/1.1\r\nHost: test\r\n\r\n"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var done = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var feeder = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                feed();
                await Task.Delay(10, CancellationToken.None);
            }
        });
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            while (buffer.Length < bytes)
            {
                var read = await stream.ReadAsync(chunk, timeout.Token);
                if (read == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            await done.CancelAsync();
            await feeder;
        }

        return buffer.ToArray();
    }

    private static int BodyStart(byte[] response) => response.AsSpan().IndexOf("\r\n\r\n"u8) + 4;

    [Fact]
    public async Task Wav_stream_starts_with_header_then_live_samples()
    {
        using var server = CreateServer();
        var source = new PcmBroadcaster(48_000);
        var registration = server.RegisterLive(source, PcAudioFormat.Wav, "127.0.0.1");
        var events = new List<bool>();
        server.ClientChanged += (_, e) => { lock (events) { events.Add(e.Connected); } };

        var response = await FetchAsync(registration.Url, 2000, () => source.Write(new short[] { 1, -1, 2, -2 }));
        var text = Encoding.Latin1.GetString(response);
        var body = response.AsSpan(BodyStart(response));

        Assert.Equal("audio/wav", registration.ContentType);
        Assert.EndsWith(".wav", registration.Url.AbsolutePath);
        Assert.StartsWith("HTTP/1.1 200 OK", text);
        Assert.Contains("Content-Type: audio/wav", text);
        Assert.True(body[..4].SequenceEqual("RIFF"u8));
        Assert.Equal(48_000u, BinaryPrimitives.ReadUInt32LittleEndian(body[24..]));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(body[44..]));
        Assert.Equal(-1, BinaryPrimitives.ReadInt16LittleEndian(body[46..]));
        Assert.True(PcAudioService.IsLiveStreamUrl(registration.Url));
        lock (events)
        {
            Assert.Contains(true, events);
        }
    }

    [Fact]
    public async Task Flac_stream_decodes_to_the_written_samples()
    {
        using var server = CreateServer();
        var source = new PcmBroadcaster(44_100);
        var registration = server.RegisterLive(source, PcAudioFormat.Flac, "127.0.0.1");
        var block = Enumerable.Range(0, 960 * 2).Select(i => (short)(i * 7 % 2000)).ToArray();

        var response = await FetchAsync(registration.Url, 20_000, () => source.Write(block));
        var body = response.AsSpan(BodyStart(response)).ToArray();
        var (rate, samples) = FlacTestDecoder.Decode(body, allowTruncated: true);

        Assert.Equal("audio/flac", registration.ContentType);
        Assert.Equal(44_100, rate);
        Assert.True(samples.Length >= 4096 * 2);
        Assert.Equal(block.Take(100), samples.Take(100));
    }

    [Fact]
    public async Task Only_the_registered_speaker_may_fetch_the_stream()
    {
        using var server = CreateServer();
        var registration = server.RegisterLive(new PcmBroadcaster(48_000), PcAudioFormat.Wav, "192.168.1.50");

        var response = Encoding.Latin1.GetString(await FetchAsync(registration.Url, 1, () => { }));

        Assert.StartsWith("HTTP/1.1 403", response);
    }

    [Fact]
    public void Wav_header_announces_an_endless_16_bit_stereo_stream()
    {
        var header = WavHeader.Create(44_100);

        Assert.Equal(44, header.Length);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22)));
        Assert.Equal(44_100u * 4, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34)));
        var data = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40));
        Assert.True(data is > 2_000_000_000 and <= int.MaxValue && data % 4 == 0);
    }

    [Theory]
    [InlineData("http://192.168.1.2:5000/live/0123456789abcdef0123456789abcdef.wav", true)]
    [InlineData("http://192.168.1.2:5000/live/0123456789abcdef0123456789abcdef.flac", true)]
    [InlineData("http://stream.example.com/live/radio.mp3", false)]
    [InlineData("http://192.168.1.2:5000/relay/0123456789abcdef0123456789abcdef.mp3", false)]
    public void Live_stream_urls_are_recognized(string url, bool expected) =>
        Assert.Equal(expected, PcAudioService.IsLiveStreamUrl(new Uri(url)));
}

public class PcAudioRegistrationTests
{
    [Fact]
    public async Task Pc_audio_shares_the_stream_server_with_the_receiver_relay()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSonosDesk(new Persistence.AppPaths(Path.Combine(Path.GetTempPath(), "sonosdesk-tests-" + Guid.NewGuid().ToString("N"))), new FakeConfiguration());
        services.AddSingleton<ISecretStore, InMemorySecretStore>();
        await using var provider = services.BuildServiceProvider();

        var pcAudio = provider.GetRequiredService<PcAudioService>();

        Assert.Same(provider.GetRequiredService<IStreamRelay>(), provider.GetRequiredService<ILiveStreamHost>());
        Assert.Equal(OperatingSystem.IsWindows(), pcAudio.IsSupported);
        Assert.False(pcAudio.State.IsActive);
    }
}

// A FLAC decoder written from RFC 9639 for the encoder's output (fixed predictors, Rice codes, stereo
// decorrelation); it checks both CRCs of every frame.
internal static class FlacTestDecoder
{
    public static (int SampleRate, short[] Samples) Decode(byte[] data, bool allowTruncated = false)
    {
        var reader = new BitReader(data);
        Assert.Equal(0x664C6143u, reader.Read(32));
        var sampleRate = 0;
        var last = false;
        while (!last)
        {
            last = reader.Read(1) == 1;
            var type = reader.Read(7);
            var length = (int)reader.Read(24);
            if (type == 0)
            {
                reader.Read(16 + 16 + 24 + 24);
                sampleRate = (int)reader.Read(20);
                Assert.Equal(1u, reader.Read(3));
                Assert.Equal(15u, reader.Read(5));
                reader.Read(36);
                reader.Skip(16);
            }
            else
            {
                reader.Skip(length);
            }
        }

        var samples = new List<short>();
        while (reader.Position < data.Length)
        {
            var frameStart = reader.Position;
            try
            {
                DecodeFrame(reader, data, frameStart, samples);
            }
            catch (IndexOutOfRangeException) when (allowTruncated)
            {
                break;
            }
        }

        return (sampleRate, samples.ToArray());
    }

    private static void DecodeFrame(BitReader reader, byte[] data, int frameStart, List<short> output)
    {
        Assert.Equal(0xFFF8u, reader.Read(16));
        var blockCode = reader.Read(4);
        reader.Read(4);
        var assignment = reader.Read(4);
        Assert.Equal(0b100u, reader.Read(3));
        reader.Read(1);
        var first = reader.Read(8);
        var extra = first < 0x80 ? 0 : first >= 0xFE ? 6 : first >= 0xFC ? 5 : first >= 0xF8 ? 4 : first >= 0xF0 ? 3 : first >= 0xE0 ? 2 : 1;
        for (var i = 0; i < extra; i++)
        {
            Assert.Equal(0x80u, reader.Read(8) & 0xC0);
        }

        var count = blockCode switch
        {
            12 => 4096,
            6 => (int)reader.Read(8) + 1,
            7 => (int)reader.Read(16) + 1,
            _ => throw new InvalidDataException($"block size code {blockCode}"),
        };
        var headerEnd = reader.Position;
        Assert.Equal(FlacEncoder.Crc8(data.AsSpan(frameStart, headerEnd - frameStart)), reader.Read(8));

        var sideFirst = assignment == 9;
        var sideSecond = assignment is 8 or 10;
        var a = DecodeSubframe(reader, count, sideFirst ? 17 : 16);
        var b = DecodeSubframe(reader, count, sideSecond ? 17 : 16);
        reader.AlignToByte();
        var crcEnd = reader.Position;
        Assert.Equal(FlacEncoder.Crc16(data.AsSpan(frameStart, crcEnd - frameStart)), reader.Read(16));

        for (var i = 0; i < count; i++)
        {
            int left, right;
            switch (assignment)
            {
                case 8:
                    left = a[i];
                    right = a[i] - b[i];
                    break;
                case 9:
                    right = b[i];
                    left = a[i] + b[i];
                    break;
                case 10:
                    var mid = (a[i] << 1) | (b[i] & 1);
                    left = (mid + b[i]) >> 1;
                    right = (mid - b[i]) >> 1;
                    break;
                default:
                    left = a[i];
                    right = b[i];
                    break;
            }

            output.Add(checked((short)left));
            output.Add(checked((short)right));
        }
    }

    private static int[] DecodeSubframe(BitReader reader, int count, int bps)
    {
        Assert.Equal(0u, reader.Read(1));
        var type = reader.Read(6);
        Assert.Equal(0u, reader.Read(1));
        var samples = new int[count];
        if (type == 0)
        {
            Array.Fill(samples, reader.ReadSigned(bps));
            return samples;
        }

        if (type == 1)
        {
            for (var i = 0; i < count; i++)
            {
                samples[i] = reader.ReadSigned(bps);
            }

            return samples;
        }

        Assert.InRange(type, 8u, 12u);
        var order = (int)(type - 8);
        for (var i = 0; i < order; i++)
        {
            samples[i] = reader.ReadSigned(bps);
        }

        Assert.Equal(0u, reader.Read(2));
        var partitionOrder = (int)reader.Read(4);
        var index = order;
        for (var part = 0; part < 1 << partitionOrder; part++)
        {
            var k = (int)reader.Read(4);
            Assert.NotEqual(15, k);
            var n = (count >> partitionOrder) - (part == 0 ? order : 0);
            for (var j = 0; j < n; j++)
            {
                uint q = 0;
                while (reader.Read(1) == 0)
                {
                    q++;
                }

                var u = (q << k) | (k > 0 ? reader.Read(k) : 0);
                var residual = (int)(u >> 1) ^ -(int)(u & 1);
                samples[index] = residual + Predict(samples, index, order);
                index++;
            }
        }

        return samples;
    }

    private static int Predict(int[] x, int i, int order) => order switch
    {
        0 => 0,
        1 => x[i - 1],
        2 => (2 * x[i - 1]) - x[i - 2],
        3 => (3 * x[i - 1]) - (3 * x[i - 2]) + x[i - 3],
        _ => (4 * x[i - 1]) - (6 * x[i - 2]) + (4 * x[i - 3]) - x[i - 4],
    };

    private sealed class BitReader(byte[] data)
    {
        private long _bit;

        public int Position => (int)(_bit / 8);

        public uint Read(int count)
        {
            uint value = 0;
            for (var i = 0; i < count; i++)
            {
                var b = data[_bit >> 3];
                value = (value << 1) | (uint)((b >> (7 - (int)(_bit & 7))) & 1);
                _bit++;
            }

            return value;
        }

        public int ReadSigned(int count)
        {
            var value = Read(count);
            var shift = 32 - count;
            return (int)(value << shift) >> shift;
        }

        public void Skip(int bytes) => _bit += bytes * 8L;

        public void AlignToByte() => _bit = (_bit + 7) / 8 * 8;
    }
}
