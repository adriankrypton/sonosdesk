using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SonosDesk.Core.Models;
using SonosDesk.Core.Services;
using SonosDesk.Core.Settings;
using SonosDesk.Infrastructure.Radio;

namespace SonosDesk.Infrastructure.Tests;

public class TrackCoverTests
{
    private const string Results = """
        {"resultCount":3,"results":[
          {"artistName":"Ralph Felix & SDJM","trackName":"The Heat (I Wanna Dance with Somebody)","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/b/190295853082.jpg/100x100bb.jpg"},
          {"artistName":"Alok & Jazzy","trackName":"The Heat","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/a/196872376388.jpg/100x100bb.jpg"},
          {"artistName":"Someone Else","trackName":"Fever","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/c/1.jpg/100x100bb.jpg"}
        ]}
        """;

    [Fact]
    public void PicksTheMatchingSongAndEnlargesTheCover()
    {
        var cover = ITunesArtworkResolver.PickCover(Encoding.UTF8.GetBytes(Results), "Alok", "The Heat");

        Assert.Equal("https://is1-ssl.mzstatic.com/image/thumb/a/196872376388.jpg/600x600bb.jpg", cover?.AbsoluteUri);
    }

    [Theory]
    [InlineData("Alok", "Fever")] // title fits, artist does not
    [InlineData("Unknown Artist", "The Heat")]
    [InlineData("Alok", "Completely Different")]
    public void NoCoverWithoutArtistAndTitleMatch(string artist, string title) =>
        Assert.Null(ITunesArtworkResolver.PickCover(Encoding.UTF8.GetBytes(Results), artist, title));

    [Theory]
    [InlineData("NANCY FRANCK UND LORENZ BÜFFEL", "UFO")] // capitals from the station
    [InlineData("Nancy Franck und Lorenz Büffel", "Ufo")]
    [InlineData("Lorenz Büffel", "UFO (Radio Edit)")]
    public void MatchesArtistsRegardlessOfCase(string artist, string title)
    {
        const string json = """
            {"resultCount":1,"results":[
              {"artistName":"Nancy Franck & Lorenz Büffel","trackName":"Ufo","artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/u/1.jpg/100x100bb.jpg"}
            ]}
            """;

        Assert.NotNull(ITunesArtworkResolver.PickCover(Encoding.UTF8.GetBytes(json), artist, title));
    }

    [Theory]
    [InlineData("A UND B", new[] { "A", "B" })]
    [InlineData("A FEAT. B", new[] { "A", "B" })]
    [InlineData("A x B, C", new[] { "A", "B", "C" })]
    [InlineData("A/B", new[] { "A", "B" })]
    [InlineData("Undercover", new[] { "Undercover" })] // no split inside words
    public void SplitsArtistsIgnoringCase(string artist, string[] expected) =>
        Assert.Equal(expected, ITunesArtworkResolver.SplitArtists(artist));

    [Theory]
    [InlineData("http://zeno.fm/favicon.ico", "https://zeno.fm/favicon.ico")]
    [InlineData("http://www.rmf.fm/a/icon.png?v=2", "https://www.rmf.fm/a/icon.png?v=2")]
    [InlineData("https://example.com/a.png", "https://example.com/a.png")]
    [InlineData("http://192.168.1.20:1400/getaa?u=x", "http://192.168.1.20:1400/getaa?u=x")] // Sonos speaker stays as is
    [InlineData("http://example.com:8080/a.png", "http://example.com:8080/a.png")] // custom port: no guessing
    public void StationLogosPreferHttps(string url, string expected) =>
        Assert.Equal(expected, Networking.AlbumArtService.PreferHttps(new Uri(url)).AbsoluteUri);

    [Fact]
    public async Task HttpLogoIsFetchedOverHttps()
    {
        Uri? asked = null;
        var handler = new FakeHttpHandler(request =>
        {
            asked = request.RequestUri;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]) };
            response.Content.Headers.ContentType = new("image/png");
            return response;
        });
        var art = new Networking.AlbumArtService(
            new Networking.GuardedHttpClient(handler, Networking.DeviceUrlValidator.ValidateArtworkUrl, TimeSpan.FromSeconds(1), NullLogger.Instance),
            NullLogger<Networking.AlbumArtService>.Instance);

        var image = await art.GetAlbumArtAsync(new Uri("http://www.skyradio.nl/favicon.ico"));

        Assert.NotNull(image);
        Assert.Equal("https://www.skyradio.nl/favicon.ico", asked?.AbsoluteUri);
    }

    [Fact]
    public void BrokenJsonGivesNoCover() =>
        Assert.Null(ITunesArtworkResolver.PickCover("{not json"u8.ToArray(), "Alok", "The Heat"));

    [Theory]
    [InlineData("The Heat (Radio Edit)", "The Heat")]
    [InlineData("Song [Extended Mix]", "Song")]
    [InlineData("Song feat. Somebody", "Song")]
    [InlineData("Plain", "Plain")]
    public void CleansMixAndFeatureNotes(string raw, string expected) =>
        Assert.Equal(expected, ITunesArtworkResolver.CleanTitle(raw));

    [Theory]
    [InlineData("http://is1-ssl.mzstatic.com/a/100x100bb.jpg")] // not https
    [InlineData("https://evil.example/a/100x100bb.jpg")] // not an Apple image host
    [InlineData("not a url")]
    public void OnlyHttpsCoversFromApple(string url) => Assert.Null(ITunesArtworkResolver.Enlarge(url));

    [Fact]
    public async Task LooksUpOncePerSongAndSendsOnlyArtistAndTitle()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Text(Results, HttpStatusCode.OK, "application/json"));
        var resolver = new ITunesArtworkResolver(new HttpClient(handler), new FakeTimeProvider(), NullLogger<ITunesArtworkResolver>.Instance, () => "DE");

        var first = await resolver.FindArtworkAsync("Alok & Jazzy", "The Heat (Radio Edit)");
        var second = await resolver.FindArtworkAsync("alok & jazzy", "The Heat");

        Assert.NotNull(first);
        Assert.Equal(first, second);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("itunes.apple.com", request.Uri.Host);
        Assert.Contains("term=Alok%20The%20Heat", request.Uri.Query, StringComparison.Ordinal);
        Assert.Contains("country=DE", request.Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalStoreFirstThenTheUsStore()
    {
        var handler = new FakeHttpHandler(request => FakeHttpHandler.Text(
            request.RequestUri!.Query.Contains("country=US", StringComparison.Ordinal) ? Results : """{"resultCount":0,"results":[]}""",
            HttpStatusCode.OK,
            "application/json"));
        var resolver = new ITunesArtworkResolver(new HttpClient(handler), new FakeTimeProvider(), NullLogger<ITunesArtworkResolver>.Instance, () => "de");

        var cover = await resolver.FindArtworkAsync("Alok", "The Heat");

        Assert.NotNull(cover);
        Assert.Equal(["DE", "US"], handler.Requests.Select(r => r.Uri.Query.Contains("country=DE", StringComparison.Ordinal) ? "DE" : "US"));
    }

    [Theory]
    [InlineData("DE", new[] { "DE", "US" })]
    [InlineData("us", new[] { "US" })]
    public void StoresAreTheCountryThenUs(string country, string[] expected) =>
        Assert.Equal(expected, ITunesArtworkResolver.Stores(country));

    [Fact]
    public async Task FailedLookupIsAskedAgainButAFoundCoverIsKept()
    {
        var calls = 0;
        var handler = new FakeHttpHandler(_ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : FakeHttpHandler.Text(Results, HttpStatusCode.OK, "application/json"));
        var resolver = new ITunesArtworkResolver(new HttpClient(handler), new FakeTimeProvider(), NullLogger<ITunesArtworkResolver>.Instance);

        Assert.Null(await resolver.FindArtworkAsync("Alok", "The Heat"));
        Assert.NotNull(await resolver.FindArtworkAsync("Alok", "The Heat"));
        Assert.NotNull(await resolver.FindArtworkAsync("Alok", "The Heat"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CountryWithoutAStoreFallsBackToTheUsStore()
    {
        var handler = new FakeHttpHandler(request => request.RequestUri!.Query.Contains("country=AQ", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            : FakeHttpHandler.Text(Results, HttpStatusCode.OK, "application/json"));
        var resolver = new ITunesArtworkResolver(new HttpClient(handler), new FakeTimeProvider(), NullLogger<ITunesArtworkResolver>.Instance, () => "AQ");

        Assert.NotNull(await resolver.FindArtworkAsync("Alok", "The Heat"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task PeekRaisesCoverFoundOnceTheLookupFinishes()
    {
        var release = new TaskCompletionSource();
        var handler = new FakeHttpHandler(async _ =>
        {
            await release.Task;
            return FakeHttpHandler.Text(Results, HttpStatusCode.OK, "application/json");
        });
        var resolver = new ITunesArtworkResolver(new HttpClient(handler), new FakeTimeProvider(), NullLogger<ITunesArtworkResolver>.Instance);
        var service = new TrackCoverService(resolver, new FakeConfiguration(new AppSettings { LookUpTrackCovers = true }));
        var song = new PlaybackState { Source = PlaybackSource.Radio, Track = new TrackInfo { StreamContent = "Alok - The Heat" } };
        var raised = 0;
        var found = new TaskCompletionSource();
        service.CoverFound += (_, _) =>
        {
            Interlocked.Increment(ref raised);
            found.TrySetResult();
        };

        Assert.Null(service.Peek(song));
        Assert.Null(service.Peek(song)); // still running: no second subscription
        release.SetResult();
        await found.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(service.Peek(song));
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task ServiceLooksUpOnlyRadioSongsAndOnlyWhenEnabled()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Text(Results, HttpStatusCode.OK, "application/json"));
        var resolver = new ITunesArtworkResolver(new HttpClient(handler), new FakeTimeProvider(), NullLogger<ITunesArtworkResolver>.Instance);
        var configuration = new FakeConfiguration(new AppSettings { LookUpTrackCovers = true });
        var service = new TrackCoverService(resolver, configuration);

        var song = new PlaybackState { Source = PlaybackSource.Radio, Track = new TrackInfo { StreamContent = "Alok - The Heat" } };
        var stationOnly = song with { Track = new TrackInfo { StreamContent = "Fomix" } };
        var queue = song with { Source = PlaybackSource.Queue };

        Assert.Equal(new StreamTitle("Alok", "The Heat"), TrackCoverService.SongOf(song));
        Assert.Null(TrackCoverService.SongOf(stationOnly));
        Assert.Null(TrackCoverService.SongOf(queue));
        Assert.NotNull(await service.FindAsync(TrackCoverService.SongOf(song)!));
        Assert.NotNull(service.Peek(song));

        var mix = song with { Track = new TrackInfo { StreamContent = "Alok - The Heat (Club Mix)" } };
        Assert.NotNull(service.Peek(mix)); // same song once the mix note is removed: from the cache

        configuration.Current = configuration.Current with { LookUpTrackCovers = false };
        Assert.Null(service.Peek(song));
        Assert.Single(handler.Requests);
    }
}
