using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SonosDesk.Core.Interfaces;

namespace SonosDesk.Infrastructure.Radio;

// Finds the cover of a radio song with the iTunes Search API (free, no key). Only artist and title are sent.
// Without a country iTunes searches the US store, which lacks many local songs (German party hits, for
// example). The store of the user's country is asked first, the US store only when it has no match.
public sealed class ITunesArtworkResolver(
    HttpClient http,
    TimeProvider time,
    ILogger<ITunesArtworkResolver> logger,
    Func<string?>? country = null) : ITrackArtworkResolver
{
    public static readonly Uri Endpoint = new("https://itunes.apple.com/search");
    public static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);
    public const int CacheSize = 300;
    public const int CoverSize = 600;
    private const int MaxResponseBytes = 512 * 1024;
    private const int MaxTermLength = 160;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, Task<Uri?> Lookup)> _cache = new(StringComparer.Ordinal);

    public Task<Uri?> FindArtworkAsync(string artist, string title, CancellationToken cancellationToken = default)
    {
        var key = Normalize(artist) + "|" + Normalize(CleanTitle(title));
        if (key.Length < 4 || key.StartsWith('|') || key.EndsWith('|'))
        {
            return Task.FromResult<Uri?>(null);
        }

        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_cache.TryGetValue(key, out var cached) && now - cached.At < CacheDuration && !cached.Lookup.IsFaulted && !cached.Lookup.IsCanceled)
            {
                return cached.Lookup;
            }

            if (_cache.Count >= CacheSize)
            {
                foreach (var old in _cache.OrderBy(e => e.Value.At).Take(CacheSize / 4).Select(e => e.Key).ToList())
                {
                    _cache.Remove(old);
                }
            }

            // Not tied to the caller's token: the result is shared and cached.
            var lookup = LookUpAsync(key, artist, title);
            _cache[key] = (now, lookup);
            return lookup;
        }
    }

    private async Task<Uri?> LookUpAsync(string key, string artist, string title)
    {
        // Yield first so the cache entry exists before a failure can remove it again.
        await Task.Yield();
        var term = $"{FirstArtist(artist)} {CleanTitle(title)}".Trim();
        if (term.Length > MaxTermLength)
        {
            term = term[..MaxTermLength];
        }

        foreach (var store in Stores(country?.Invoke()))
        {
            var (json, failed) = await SearchAsync(term, store).ConfigureAwait(false);
            if (failed)
            {
                Forget(key); // network trouble is not "no cover": ask again next time
                return null;
            }

            if (json is not null && PickCover(json, artist, title) is { } cover)
            {
                return cover;
            }
        }

        return null;
    }

    // The user's store first (from the radio country or the Windows region), then the US store.
    internal static IReadOnlyList<string> Stores(string? configured)
    {
        var local = IsCountry(configured) ? configured! : RegionCountry();
        return local is null || local.Equals("US", StringComparison.OrdinalIgnoreCase)
            ? ["US"]
            : [local.ToUpperInvariant(), "US"];
    }

    private static bool IsCountry(string? code) => code is { Length: 2 } && code.All(char.IsAsciiLetter);

    private static string? RegionCountry()
    {
        try
        {
            var code = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            return IsCountry(code) ? code : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private async Task<(byte[]? Json, bool Failed)> SearchAsync(string term, string store)
    {
        var uri = new Uri($"{Endpoint}?media=music&entity=song&limit=10&country={store}&term={Uri.EscapeDataString(term)}");
        try
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(RadioBrowserClient.UserAgent);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                logger.LogDebug("Cover lookup: HTTP {Status}", (int)response.StatusCode);
                // 429/5xx: ask again next time. Other answers (400 for a country without a store) move on to the next store.
                var status = (int)response.StatusCode;
                return (null, status == 429 || status >= 500);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var limited = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (limited.Length + read > MaxResponseBytes)
                {
                    return (null, false);
                }

                limited.Write(buffer, 0, read);
            }

            return (limited.ToArray(), false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            logger.LogDebug("Cover lookup failed: {Message}", ex.Message);
            return (null, true);
        }
    }

    private void Forget(string key)
    {
        lock (_gate)
        {
            _cache.Remove(key);
        }
    }

    // The best result whose title and artist match what the station sends; null if none fits.
    internal static Uri? PickCover(byte[] json, string artist, string title)
    {
        SearchResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<SearchResponse>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }

        var wantedTitle = Normalize(CleanTitle(title));
        var wantedArtists = SplitArtists(artist).Select(Normalize).Where(a => a.Length > 0).ToList();
        if (wantedTitle.Length == 0 || wantedArtists.Count == 0)
        {
            return null;
        }

        var best = (response?.Results ?? [])
            .OfType<SearchResult>()
            .Where(r => r is { ArtworkUrl100: not null, TrackName: not null, ArtistName: not null })
            .Select(r =>
            {
                var track = Normalize(CleanTitle(r.TrackName!));
                var artists = Normalize(r.ArtistName!);
                var titleScore = track == wantedTitle ? 2 : track.StartsWith(wantedTitle, StringComparison.Ordinal) || wantedTitle.StartsWith(track, StringComparison.Ordinal) ? 1 : 0;
                var artistScore = wantedArtists.Count(a => artists.Contains(a, StringComparison.Ordinal) || a.Contains(artists, StringComparison.Ordinal));
                return (Result: r, Score: titleScore == 0 || artistScore == 0 ? 0 : (titleScore * 10) + artistScore);
            })
            .Where(r => r.Score > 0)
            .OrderByDescending(r => r.Score)
            .Select(r => r.Result)
            .FirstOrDefault();

        return best?.ArtworkUrl100 is { } small ? Enlarge(small) : null;
    }

    // ".../100x100bb.jpg" -> ".../600x600bb.jpg"; only https covers from Apple's image hosts.
    internal static Uri? Enlarge(string artworkUrl)
    {
        if (!Uri.TryCreate(artworkUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var size = CoverSize.ToString(CultureInfo.InvariantCulture);
        var path = uri.AbsoluteUri.Replace("/100x100bb.", $"/{size}x{size}bb.", StringComparison.Ordinal);
        return Uri.TryCreate(path, UriKind.Absolute, out var large) ? large : uri;
    }

    // "Song (Radio Edit)" / "Song [Extended Mix]" / "Song feat. X" -> "Song"
    internal static string CleanTitle(string title)
    {
        var text = title ?? string.Empty;
        foreach (var open in new[] { '(', '[' })
        {
            var index = text.IndexOf(open, StringComparison.Ordinal);
            if (index > 0)
            {
                text = text[..index];
            }
        }

        foreach (var marker in new[] { " feat. ", " feat ", " ft. ", " ft ", " featuring " })
        {
            var index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                text = text[..index];
            }
        }

        return text.Trim();
    }

    // Stations often send the artist in capitals ("A UND B"), so the separators ignore case.
    private static readonly Regex ArtistSeparators = new(
        @"\s+(?:&|\+|x|feat\.?|ft\.?|featuring|vs\.?|und|and|with|mit)\s+|\s*[,/;]\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static IEnumerable<string> SplitArtists(string artist) =>
        ArtistSeparators.Split(artist ?? string.Empty).Select(a => a.Trim()).Where(a => a.Length > 0);

    private static string FirstArtist(string artist) => SplitArtists(artist).FirstOrDefault() ?? artist.Trim();

    internal static string Normalize(string? text)
    {
        var builder = new StringBuilder(text?.Length ?? 0);
        foreach (var c in (text ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    private sealed class SearchResponse
    {
        public List<SearchResult?>? Results { get; set; }
    }

    private sealed class SearchResult
    {
        public string? ArtistName { get; set; }

        public string? TrackName { get; set; }

        [JsonPropertyName("artworkUrl100")]
        public string? ArtworkUrl100 { get; set; }
    }
}
