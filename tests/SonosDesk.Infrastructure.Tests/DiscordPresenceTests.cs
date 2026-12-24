using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Localization;
using SonosDesk.Core.Services;
using SonosDesk.Core.Settings;
using SonosDesk.Infrastructure.Discord;

namespace SonosDesk.Infrastructure.Tests;

public class DiscordPresenceTests
{
    private const string AppId = "1234567890123456789";

    private static readonly NowListening Song = new(
        "UFO", "Nancy Franck & Lorenz Büffel", "Radio Bollerwagen",
        new Uri("https://is1-ssl.mzstatic.com/image/thumb/u/1.jpg/600x600bb.jpg"),
        new Uri("https://cdn-profiles.tunein.com/s1/images/logoq.png"), null, null);

    [Fact]
    public async Task ClientHandshakesAndSendsAListeningActivity()
    {
        var discord = new FakeDiscord();
        using var client = new DiscordIpcClient(_ => Task.FromResult<Stream?>(discord), NullLogger<DiscordIpcClient>.Instance);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var activity = DiscordPresenceService.ToActivity(Song with { Position = TimeSpan.FromSeconds(30), Duration = TimeSpan.FromMinutes(3) }, now);

        Assert.True(await client.SetActivityAsync(AppId, activity));

        Assert.Equal(AppId, discord.Handshake?.GetProperty("client_id").GetString());
        var sent = Assert.Single(discord.Commands).GetProperty("args").GetProperty("activity");
        Assert.Equal(2, sent.GetProperty("type").GetInt32());
        Assert.Equal(2, sent.GetProperty("status_display_type").GetInt32());
        Assert.Equal("UFO", sent.GetProperty("details").GetString());
        Assert.Equal("Nancy Franck & Lorenz Büffel", sent.GetProperty("state").GetString());
        var assets = sent.GetProperty("assets");
        Assert.Equal(Song.Cover!.AbsoluteUri, assets.GetProperty("large_image").GetString());
        Assert.Equal("SonosDesk", assets.GetProperty("large_text").GetString());
        Assert.Equal(DiscordPresenceService.ProjectUrl.AbsoluteUri, assets.GetProperty("large_url").GetString());
        Assert.Equal(Song.Logo!.AbsoluteUri, assets.GetProperty("small_image").GetString());
        Assert.Equal("Radio Bollerwagen", assets.GetProperty("small_text").GetString());
        Assert.Equal((now - TimeSpan.FromSeconds(30)).ToUnixTimeMilliseconds(), sent.GetProperty("timestamps").GetProperty("start").GetInt64());
        Assert.Equal((now + TimeSpan.FromSeconds(150)).ToUnixTimeMilliseconds(), sent.GetProperty("timestamps").GetProperty("end").GetInt64());
    }

    [Fact]
    public async Task ClearingSendsANullActivityOnTheSameConnection()
    {
        var discord = new FakeDiscord();
        var connects = 0;
        using var client = new DiscordIpcClient(_ => { connects++; return Task.FromResult<Stream?>(discord); }, NullLogger<DiscordIpcClient>.Instance);

        await client.SetActivityAsync(AppId, DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow));
        Assert.True(await client.SetActivityAsync(AppId, null));

        Assert.Equal(1, connects);
        Assert.Equal(JsonValueKind.Null, discord.Commands[1].GetProperty("args").GetProperty("activity").ValueKind);
    }

    [Fact]
    public async Task NotRunningOrRefusedGivesFalse()
    {
        using var absent = new DiscordIpcClient(_ => Task.FromResult<Stream?>(null), NullLogger<DiscordIpcClient>.Instance);
        Assert.False(await absent.SetActivityAsync(AppId, DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow)));

        using var refused = new DiscordIpcClient(_ => Task.FromResult<Stream?>(new FakeDiscord { RejectHandshake = true }), NullLogger<DiscordIpcClient>.Instance);
        Assert.False(await refused.SetActivityAsync(AppId, DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow)));
    }

    [Theory]
    [InlineData(DiscordStatusLine.Title)]
    [InlineData(DiscordStatusLine.SongAtStation)]
    [InlineData(DiscordStatusLine.StationOnSonos)]
    [InlineData(DiscordStatusLine.Station)]
    public void StatusLineSaysWhatTheUserPicked(DiscordStatusLine line)
    {
        var radio = new NowListening("Sexy And I Know It", "LMFAO", "Radio Bollerwagen", null, null, null, null) { Station = "Radio Bollerwagen" };
        var song = L.F("discord.status.by", "Sexy And I Know It", "LMFAO");

        var activity = DiscordPresenceService.ToActivity(radio, DateTimeOffset.UtcNow, new DiscordOptions(StatusLine: line));

        var (details, state) = line switch
        {
            DiscordStatusLine.SongAtStation => (L.F("discord.status.at", song, "Radio Bollerwagen"), (string?)null),
            DiscordStatusLine.StationOnSonos => (L.F("discord.status.on_sonos", "Radio Bollerwagen"), song),
            DiscordStatusLine.Station => ("Radio Bollerwagen", song),
            _ => ("Sexy And I Know It", "LMFAO · Radio Bollerwagen"),
        };
        Assert.Equal(details, activity.Details);
        Assert.Equal(state, activity.State);
    }

    [Fact]
    public void StationStatusFallsBackToTheTitleWithoutRadio()
    {
        var album = new NowListening("Halo", "Beyoncé", "I Am... Sasha Fierce", null, null, null, null);

        var station = DiscordPresenceService.ToActivity(album, DateTimeOffset.UtcNow, new DiscordOptions(StatusLine: DiscordStatusLine.Station));
        var full = DiscordPresenceService.ToActivity(album, DateTimeOffset.UtcNow, new DiscordOptions(StatusLine: DiscordStatusLine.SongAtStation));

        Assert.Equal("Halo", station.Details);
        Assert.Equal(L.F("discord.status.by", "Halo", "Beyoncé"), full.Details);
        Assert.Equal("I Am... Sasha Fierce", full.State);
    }

    [Fact]
    public void ActivityTextsFitDiscordLimitsAndOnlyHttpsImages()
    {
        var activity = DiscordPresenceService.ToActivity(
            new NowListening("A", new string('x', 300), null, new Uri("http://example.com/a.png"), null, null, null),
            DateTimeOffset.UtcNow);

        Assert.Equal(2, activity.Details.Length);
        Assert.Equal(128, activity.State!.Length);
        Assert.Null(activity.ImageUrl);
        Assert.Null(activity.Start);
    }

    [Theory]
    [InlineData("1234567890123456789", true)]
    [InlineData("12345", false)]
    [InlineData("abcdefghijklmnopqrs", false)]
    [InlineData(null, false)]
    public void ApplicationIdMustBeASnowflake(string? id, bool valid) =>
        Assert.Equal(valid, DiscordPresenceService.IsValidApplicationId(id));

    [Fact]
    public async Task ServiceSendsOnlyChangesAndNothingWhenDisabled()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new RecordingClient();
        var configuration = new FakeConfiguration(new AppSettings { DiscordPresence = false, DiscordApplicationId = AppId });
        using var service = new DiscordPresenceService(client, configuration, time);

        service.Update(Song);
        await Task.Delay(50);
        Assert.Empty(client.Calls);

        configuration.Current = configuration.Current with { DiscordPresence = true };
        service.Update(Song);
        await client.WaitForAsync(1);
        Assert.Equal("UFO", client.Calls[0].Activity?.Details);

        // The same song again (every second from the ticker) sends nothing.
        time.Advance(TimeSpan.FromSeconds(10));
        service.Update(Song);
        await Task.Delay(50);
        Assert.Single(client.Calls);

        // Stopping clears the status.
        service.Update(null);
        await client.WaitForAsync(2);
        Assert.Null(client.Calls[1].Activity);
    }

    [Theory]
    [InlineData(null, DiscordPresenceService.DefaultApplicationId)]
    [InlineData("", DiscordPresenceService.DefaultApplicationId)]
    [InlineData("not an id", DiscordPresenceService.DefaultApplicationId)]
    [InlineData("9876543210987654321", "9876543210987654321")]
    public void WithoutOwnIdTheSonosDeskApplicationIsUsed(string? configured, string expected) =>
        Assert.Equal(expected, DiscordPresenceService.ApplicationIdFor(configured));

    [Fact]
    public async Task EnablingWorksWithoutEnteringAnId()
    {
        var client = new RecordingClient();
        using var service = new DiscordPresenceService(client, new FakeConfiguration(new AppSettings { DiscordPresence = true }), new FakeTimeProvider(DateTimeOffset.UtcNow));

        service.Update(Song);
        await client.WaitForAsync(1);

        Assert.Equal(DiscordPresenceService.DefaultApplicationId, client.Calls[0].App);
    }

    [Fact]
    public async Task ServiceKeepsToTheRateLimitAndSendsTheLatestSong()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new RecordingClient();
        using var service = new DiscordPresenceService(client, new FakeConfiguration(new AppSettings { DiscordPresence = true, DiscordApplicationId = AppId }), time);

        service.Update(Song);
        await client.WaitForAsync(1);
        service.Update(Song with { Title = "Second" });
        service.Update(Song with { Title = "Third" });
        await Task.Delay(50);
        Assert.Single(client.Calls);

        time.Advance(DiscordPresenceService.MinInterval);
        await client.WaitForAsync(2);
        Assert.Equal("Third", client.Calls[1].Activity?.Details);
    }

    [Fact]
    public void StationLogoChoiceShowsTheLogoAndStationNextToTheArtist()
    {
        var activity = DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow, new DiscordOptions(DiscordImage.StationLogo));

        Assert.Equal(Song.Logo, activity.ImageUrl);
        Assert.Null(activity.SmallImageUrl);
        Assert.Equal("Nancy Franck & Lorenz Büffel · Radio Bollerwagen", activity.State);
    }

    [Fact]
    public void NoPictureMeansNoSonosDeskLink()
    {
        var activity = DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow, new DiscordOptions(DiscordImage.None, ShowStation: false));

        Assert.Null(activity.ImageUrl);
        Assert.Null(activity.LargeText);
        Assert.Null(activity.LargeUrl);
        Assert.Equal("Nancy Franck & Lorenz Büffel", activity.State);
    }

    [Fact]
    public void CoverFallsBackToTheLogoAndTimeCanBeHidden()
    {
        var activity = DiscordPresenceService.ToActivity(
            Song with { Cover = null, Position = TimeSpan.FromSeconds(5), Duration = TimeSpan.FromMinutes(3) },
            DateTimeOffset.UtcNow,
            new DiscordOptions(DiscordImage.Cover, ShowTime: false));

        Assert.Equal(Song.Logo, activity.ImageUrl);
        Assert.Null(activity.Start);
    }

    [Fact]
    public async Task TurningOffAfterARefusedUpdateStillClearsTheStatus()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new RecordingClient();
        var configuration = new FakeConfiguration(new AppSettings { DiscordPresence = true });
        using var service = new DiscordPresenceService(client, configuration, time);

        service.Update(Song);
        await client.WaitForAsync(1);

        client.Refuse = true; // Discord rejects the next song, the first one stays visible
        time.Advance(DiscordPresenceService.MinInterval);
        service.Update(Song with { Title = "Second" });
        await client.WaitForAsync(2);

        client.Refuse = false;
        configuration.Current = configuration.Current with { DiscordPresence = false };
        time.Advance(DiscordPresenceService.MinInterval);
        service.Update(Song with { Title = "Second" });
        await client.WaitForAsync(3);

        Assert.Null(client.Calls[2].Activity);
        Assert.Equal(DiscordPresenceService.DefaultApplicationId, client.Calls[2].App);
    }

    [Fact]
    public void SonosDeskCanBeHiddenFromThePicture()
    {
        var activity = DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow, new DiscordOptions(ShowSonosDesk: false));

        Assert.Equal(Song.Cover, activity.ImageUrl);
        Assert.Null(activity.LargeText);
        Assert.Null(activity.LargeUrl);
        Assert.Equal("Nancy Franck & Lorenz Büffel", activity.Name); // "Listening to <artist>", not SonosDesk
        Assert.Equal("Radio Bollerwagen", DiscordPresenceService.ToActivity(Song with { Station = "Radio Bollerwagen" }, DateTimeOffset.UtcNow, new DiscordOptions(ShowSonosDesk: false)).Name);
        Assert.Null(DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow).Name);

        var json = JsonDocument.Parse(DiscordIpcClient.BuildSetActivity(1, activity, "n")).RootElement;
        Assert.Equal("Nancy Franck & Lorenz Büffel", json.GetProperty("args").GetProperty("activity").GetProperty("name").GetString());
    }

    [Fact]
    public void RadioWithoutASongNamesTheStationOnlyOnce()
    {
        var now = NowListening.ForRadio("Radio Bollerwagen", "Partymix", null, null);

        var activity = DiscordPresenceService.ToActivity(now, DateTimeOffset.UtcNow);
        Assert.Equal("Radio Bollerwagen", activity.Details);
        Assert.Equal("Partymix", activity.State);
        Assert.Null(DiscordPresenceService.ToActivity(NowListening.ForRadio("Radio Bollerwagen", null, null, null), DateTimeOffset.UtcNow).State);
    }

    [Theory]
    [InlineData(DiscordStatusLine.Title)]
    [InlineData(DiscordStatusLine.SongAtStation)]
    [InlineData(DiscordStatusLine.Station)]
    public void StationTextIsNotTakenForAnArtist(DiscordStatusLine line)
    {
        var activity = DiscordPresenceService.ToActivity(
            NowListening.ForRadio("Radio Bollerwagen", "Partymix", null, null), DateTimeOffset.UtcNow, new DiscordOptions(StatusLine: line));

        Assert.Equal(("Radio Bollerwagen", "Partymix"), (activity.Details, activity.State));
    }

    [Fact]
    public void ListeningToTheStationDoesNotRepeatItNextToTheArtist()
    {
        var now = NowListening.ForRadio("Radio Bollerwagen", "LMFAO - Sexy And I Know It", null, Song.Logo);
        var options = new DiscordOptions(DiscordImage.StationLogo, ShowSonosDesk: false);

        var activity = DiscordPresenceService.ToActivity(now, DateTimeOffset.UtcNow, options);
        Assert.Equal(("Radio Bollerwagen", "Sexy And I Know It", "LMFAO"), (activity.Name, activity.Details, activity.State));

        // Station hidden: "Listening to ..." must not name it either.
        Assert.Equal("LMFAO", DiscordPresenceService.ToActivity(now, DateTimeOffset.UtcNow, options with { ShowStation = false }).Name);
    }

    [Theory]
    [InlineData("Rumbombe - Hurensohn", "Rumbombe - H*******n")]
    [InlineData("HURENSÖHNE", "H********E")]
    [InlineData("Scheißegal (Remix)", "S********l (Remix)")]
    [InlineData("Fuck You, Motherfucker", "F**k You, M**********r")]
    [InlineData("Kurwa", "K***a")]
    [InlineData("Сука", "С**а")]
    [InlineData("Fickle Friends", "Fickle Friends")]
    [InlineData("Scunthorpe", "Scunthorpe")]
    [InlineData("Dick Dale & Moby Dick", "Dick Dale & Moby Dick")]
    [InlineData("The Pussycat Dolls", "The Pussycat Dolls")]
    [InlineData("Arschibald", "Arschibald")]
    [InlineData("Shiitake", "Shiitake")]
    [InlineData("Hoeren und Sehen", "Hoeren und Sehen")]
    [InlineData("Ein Computer, reputation", "Ein Computer, reputation")]
    [InlineData(null, null)]
    public void OnlyWholeSwearWordsAreMasked(string? text, string? expected) =>
        Assert.Equal(expected, ProfanityFilter.Mask(text));

    [Theory]
    [InlineData(DiscordStatusLine.Title)]
    [InlineData(DiscordStatusLine.SongAtStation)]
    [InlineData(DiscordStatusLine.StationOnSonos)]
    public void SwearWordsNeverReachDiscordUnlessAllowed(DiscordStatusLine line)
    {
        var now = NowListening.ForRadio("Scheiße FM", "Hure - Hurensohn", Song.Cover, Song.Logo);

        var json = System.Text.RegularExpressions.Regex.Unescape(System.Text.Encoding.UTF8.GetString(DiscordIpcClient.BuildSetActivity(
            1, DiscordPresenceService.ToActivity(now, DateTimeOffset.UtcNow, new DiscordOptions(ShowSonosDesk: false, StatusLine: line)), "n")));
        Assert.DoesNotContain("Hure", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Schei", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("H*******n", json, StringComparison.Ordinal);

        Assert.Equal("Hurensohn", DiscordPresenceService.ToActivity(now, DateTimeOffset.UtcNow, new DiscordOptions(MaskSwearWords: false)).Details);
    }

    [Fact]
    public async Task ReceiverArtworkIsPublicAndLookedUpOnce()
    {
        var resolver = new FakeArtwork();
        var artwork = new RadioArtwork(new TrackCoverService(resolver, new FakeConfiguration(new AppSettings { LookUpTrackCovers = true })), resolver);

        Assert.Null(artwork.CoverFor("LMFAO - Sexy And I Know It")); // the first call only starts the lookup
        resolver.Cover.SetResult(Song.Cover);
        await resolver.Cover.Task;
        Assert.Equal(Song.Cover, artwork.CoverFor("LMFAO - Sexy And I Know It"));
        Assert.Equal(1, resolver.CoverLookups);
        Assert.Null(artwork.CoverFor("Partymix"));

        Assert.Equal(Song.Logo, artwork.LogoFor("Radio Bollerwagen", Song.Logo));
        Assert.Equal(0, resolver.LogoLookups);
        Assert.Equal(FakeArtwork.Logo, artwork.LogoFor("Radio Bollerwagen", new Uri("https://192.168.1.2/logo.png")));
        Assert.Equal(FakeArtwork.Logo, artwork.LogoFor("Radio Bollerwagen", null));
        Assert.Equal(1, resolver.LogoLookups);
    }

    [Fact]
    public async Task TheStatusIsRepeatedSoARestartedDiscordGetsItAgain()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new RecordingClient();
        using var service = new DiscordPresenceService(client, new FakeConfiguration(new AppSettings { DiscordPresence = true }), time);

        service.Update(Song);
        await client.WaitForAsync(1);
        time.Advance(DiscordPresenceService.RepeatAfter);
        service.Update(Song);
        await client.WaitForAsync(2);
        Assert.Equal(client.Calls[0].Activity, client.Calls[1].Activity);

        // Nothing playing: nothing to repeat.
        time.Advance(DiscordPresenceService.MinInterval);
        service.Update(null);
        await client.WaitForAsync(3);
        time.Advance(DiscordPresenceService.RepeatAfter);
        service.Update(null);
        await Task.Delay(50);
        Assert.Equal(3, client.Calls.Count);
    }

    [Fact]
    public async Task ARestartedDiscordIsReconnectedRightAway()
    {
        var before = new FakeDiscord();
        var after = new FakeDiscord();
        var pipes = new Queue<FakeDiscord>([before, after]);
        using var client = new DiscordIpcClient(_ => Task.FromResult<Stream?>(pipes.Dequeue()), NullLogger<DiscordIpcClient>.Instance);
        var activity = DiscordPresenceService.ToActivity(Song, DateTimeOffset.UtcNow);

        Assert.True(await client.SetActivityAsync(AppId, activity));
        before.Gone = true;
        Assert.True(await client.SetActivityAsync(AppId, activity));

        Assert.Single(after.Commands);
    }

    [Fact]
    public void PositionTickingAlongIsNotAChange()
    {
        var now = DateTimeOffset.UtcNow;
        var first = DiscordPresenceService.ToActivity(Song with { Position = TimeSpan.FromSeconds(10) }, now);
        var later = DiscordPresenceService.ToActivity(Song with { Position = TimeSpan.FromSeconds(11) }, now.AddSeconds(1));

        Assert.Equal(first.Start, later.Start);
    }

    private sealed class FakeArtwork : ITrackArtworkResolver, IRadioLogoResolver
    {
        public static readonly Uri Logo = new("https://example.com/logo.png");

        public TaskCompletionSource<Uri?> Cover { get; } = new();

        public int CoverLookups { get; private set; }

        public int LogoLookups { get; private set; }

        public Task<Uri?> FindArtworkAsync(string artist, string title, CancellationToken cancellationToken = default)
        {
            CoverLookups++;
            return Cover.Task;
        }

        public Task<Uri?> FindLogoAsync(string stationName, Uri? homepage = null, CancellationToken cancellationToken = default)
        {
            LogoLookups++;
            return Task.FromResult<Uri?>(Logo);
        }
    }

    private sealed class RecordingClient : IDiscordPresenceClient
    {
        public List<(string App, DiscordActivity? Activity)> Calls { get; } = [];

        public bool Refuse { get; set; }

        public Task<bool> SetActivityAsync(string applicationId, DiscordActivity? activity, CancellationToken cancellationToken = default)
        {
            lock (Calls)
            {
                Calls.Add((applicationId, activity));
            }

            return Task.FromResult(!Refuse);
        }

        public async Task WaitForAsync(int count)
        {
            for (var i = 0; i < 200 && Calls.Count < count; i++)
            {
                await Task.Delay(10);
            }

            Assert.True(Calls.Count >= count, $"expected {count} calls, got {Calls.Count}");
        }

        public void Dispose()
        {
        }
    }

    // Plays Discord's side of the pipe: answers the handshake with READY and every command with its nonce.
    private sealed class FakeDiscord : Stream
    {
        private readonly MemoryStream _written = new();
        private readonly Queue<byte> _replies = new();

        public bool RejectHandshake { get; init; }

        // Discord was closed: the old pipe is broken.
        public bool Gone { get; set; }

        public JsonElement? Handshake { get; private set; }

        public List<JsonElement> Commands { get; } = [];

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Gone)
            {
                throw new IOException("Pipe is broken.");
            }

            _written.Write(buffer, offset, count);
            var data = _written.ToArray();
            while (data.Length >= 8)
            {
                var op = BinaryPrimitives.ReadInt32LittleEndian(data);
                var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
                if (data.Length < 8 + length)
                {
                    break;
                }

                var json = JsonDocument.Parse(data.AsMemory(8, length)).RootElement.Clone();
                data = data[(8 + length)..];
                if (op == DiscordIpcClient.OpHandshake)
                {
                    Handshake = json;
                    Reply(RejectHandshake ? DiscordIpcClient.OpClose : DiscordIpcClient.OpFrame,
                        RejectHandshake ? """{"code":4000,"message":"Invalid Client ID"}""" : """{"cmd":"DISPATCH","evt":"READY","data":{}}""");
                }
                else
                {
                    Commands.Add(json);
                    Reply(DiscordIpcClient.OpFrame, $$"""{"cmd":"SET_ACTIVITY","data":{},"evt":null,"nonce":"{{json.GetProperty("nonce").GetString()}}"}""");
                }
            }

            _written.SetLength(0);
            _written.Write(data);
        }

        private void Reply(int op, string json)
        {
            var body = System.Text.Encoding.UTF8.GetBytes(json);
            var header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, op);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), body.Length);
            foreach (var b in header.Concat(body))
            {
                _replies.Enqueue(b);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_replies.Count == 0)
            {
                return 0; // closed
            }

            var n = 0;
            while (n < count && _replies.Count > 0)
            {
                buffer[offset + n++] = _replies.Dequeue();
            }

            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
