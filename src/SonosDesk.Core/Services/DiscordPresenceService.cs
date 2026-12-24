using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Localization;
using SonosDesk.Core.Settings;

namespace SonosDesk.Core.Services;

// What the app is playing right now, as far as Discord needs to know.
// Cover is the song's cover, Logo the station logo (radio only); both public HTTPS addresses or null.
public sealed record NowListening(
    string Title,
    string? Artist,
    string? Context,
    Uri? Cover,
    Uri? Logo,
    TimeSpan? Position,
    TimeSpan? Duration)
{
    // The radio station's name; null for anything that is not radio.
    public string? Station { get; init; }

    // Radio, split like the "now playing" view: the song if the stream names one, else the station with its text.
    public static NowListening ForRadio(string? station, string? streamContent, Uri? cover, Uri? logo)
    {
        var stream = StreamTitleParser.Parse(streamContent);
        var (title, artist) = stream is { IsSong: true }
            ? (stream.Title, stream.Artist)
            : (station ?? stream?.Title ?? L.T("group.radio"), station is null ? null : stream?.Title);
        return new NowListening(title, artist, station, cover, logo, null, null) { Station = station };
    }
}

public sealed record DiscordOptions(
    DiscordImage Image = DiscordImage.CoverWithLogo,
    bool ShowStation = true,
    bool ShowTime = true,
    bool ShowSonosDesk = true,
    DiscordStatusLine StatusLine = DiscordStatusLine.Title,
    bool MaskSwearWords = true);

// The "Listening to ..." status in Discord (beta). Sends only real changes and keeps to Discord's
// limit of five updates per 20 seconds; the last state always wins.
public sealed class DiscordPresenceService : IDisposable
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(4);

    // The same status is sent again this often: a restarted Discord has forgotten it and does not say so.
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(30);

    // The "SonosDesk" application in the Discord developer portal; its name and icon appear in the status.
    public const string DefaultApplicationId = "1580918378976252057";

    // "SonosDesk" appears only as the hover text of the picture, linking here.
    public static readonly Uri ProjectUrl = new("https://github.com/adriankrypton/sonosdesk");

    private readonly IDiscordPresenceClient _client;
    private readonly ISonosConfigurationService _configuration;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DiscordActivity? _wanted;
    private string? _wantedApp;
    private DiscordActivity? _sent;
    private string? _sentApp;
    private bool _hasSent;
    // The app whose status may still be visible in Discord, even after a refused update.
    private string? _visibleApp;
    private DateTimeOffset _lastSend = DateTimeOffset.MinValue;
    private ITimer? _pending;
    private bool _sending;
    private bool _disposed;
    private DateTimeOffset? _failedAt;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    public DiscordPresenceService(IDiscordPresenceClient client, ISonosConfigurationService configuration, TimeProvider time)
    {
        _client = client;
        _configuration = configuration;
        _time = time;
    }

    // An own application id from the settings, otherwise SonosDesk's.
    public static string ApplicationIdFor(string? configured) =>
        IsValidApplicationId(configured) ? configured!.Trim() : DefaultApplicationId;

    public static bool IsValidApplicationId(string? id) =>
        id is { Length: >= 17 and <= 21 } && id.All(char.IsAsciiDigit);

    // Called whenever the shown track changes; null means nothing is playing.
    public void Update(NowListening? now)
    {
        var settings = _configuration.Current;
        var app = settings.DiscordPresence ? ApplicationIdFor(settings.DiscordApplicationId) : null;
        var activity = app is null || now is null ? null : ToActivity(now, _time.GetUtcNow(), new DiscordOptions(settings.DiscordImage, settings.DiscordShowStation, settings.DiscordShowTime, settings.DiscordShowSonosDesk, settings.DiscordStatusLine, settings.DiscordMaskSwearWords));

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // A new start time caused only by the position ticking along is not a change.
            var retry = _failedAt is { } failed && _time.GetUtcNow() - failed >= RetryAfter;
            if (SameApp(_wantedApp, app) && Same(_wanted, activity) && !retry)
            {
                if (activity is null || !_hasSent || _sending || _time.GetUtcNow() - _lastSend < RepeatAfter)
                {
                    return;
                }

                _hasSent = false; // send it once more, unchanged
                ScheduleLocked();
                return;
            }

            _wanted = activity;
            _wantedApp = app;
            _failedAt = null;
            ScheduleLocked();
        }
    }

    public static DiscordActivity ToActivity(NowListening now, DateTimeOffset utcNow, DiscordOptions? options = null)
    {
        options ??= new DiscordOptions();
        if (options.MaskSwearWords)
        {
            now = now with
            {
                Title = ProfanityFilter.Mask(now.Title)!,
                Artist = ProfanityFilter.Mask(now.Artist),
                Context = ProfanityFilter.Mask(now.Context),
                Station = ProfanityFilter.Mask(now.Station),
            };
        }

        var cover = Usable(now.Cover);
        var logo = Usable(now.Logo);
        var (large, small) = options.Image switch
        {
            DiscordImage.None => (null, null),
            DiscordImage.StationLogo => (logo ?? cover, null),
            DiscordImage.Cover => (cover ?? logo, null),
            _ => (cover ?? logo, cover is not null && logo is not null && logo != cover ? logo : null),
        };

        var station = Fit(now.Station);
        var sameAsStation = station is not null && string.Equals(now.Title.Trim(), station, StringComparison.CurrentCultureIgnoreCase);

        // Without SonosDesk, Discord's "Listening to ..." names the station or the artist instead.
        var name = options.ShowSonosDesk ? null : (options.ShowStation ? station : null) ?? Fit(now.Artist) ?? Fit(now.Title);

        var context = options.ShowStation ? Fit(now.Context) : null;
        var smallText = small is null ? null : context;
        if (station is not null && context == station && (sameAsStation || name == station))
        {
            context = null; // the title or "Listening to ..." already names the station
        }

        var state = now.Artist;
        if (context is not null && small is null)
        {
            // Without the small station picture the station goes next to the artist.
            state = state is null ? context : $"{state} · {context}";
        }

        // Discord's status line shows the first text line; it says what the user picked.
        var details = now.Title;
        var song = now.Artist is null || sameAsStation ? now.Title : L.F("discord.status.by", now.Title, now.Artist);
        switch (options.StatusLine)
        {
            case DiscordStatusLine.SongAtStation:
                details = station is null || sameAsStation || !options.ShowStation ? song : L.F("discord.status.at", song, station);
                state = sameAsStation ? now.Artist : station is null || !options.ShowStation ? context : null;
                break;
            case DiscordStatusLine.StationOnSonos when station is not null:
            case DiscordStatusLine.Station when station is not null:
                details = options.StatusLine == DiscordStatusLine.Station ? station : L.F("discord.status.on_sonos", station);
                state = sameAsStation ? now.Artist : song; // the song moves to the second line
                break;
        }

        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        if (options.ShowTime && now.Position is { } position && position >= TimeSpan.Zero)
        {
            start = utcNow - position;
            if (now.Duration is { } duration && duration > position)
            {
                end = start + duration;
            }
        }

        return new DiscordActivity(
            Fit(details) ?? Fit(now.Title)!,
            Fit(state),
            large is null || !options.ShowSonosDesk ? null : "SonosDesk",
            large,
            start,
            end)
        {
            LargeUrl = large is null || !options.ShowSonosDesk ? null : ProjectUrl,
            SmallImageUrl = small,
            SmallText = smallText,
            Name = name,
        };
    }

    private static Uri? Usable(Uri? image) => image is { Scheme: "https" } && image.AbsoluteUri.Length <= 256 ? image : null;

    // Discord wants 2 to 128 characters per text field.
    private static string? Fit(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.Length < 2)
        {
            value += "\u200B"; // invisible padding
        }

        return value.Length <= 128 ? value : value[..127] + "…";
    }

    private static bool SameApp(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);

    private static bool Same(DiscordActivity? a, DiscordActivity? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        return a.Details == b.Details
            && a.State == b.State
            && a.LargeText == b.LargeText
            && a.ImageUrl == b.ImageUrl
            && a.SmallImageUrl == b.SmallImageUrl
            && a.SmallText == b.SmallText
            && a.Name == b.Name
            && Near(a.Start, b.Start)
            && Near(a.End, b.End);
    }

    // Sonos positions jump by a second or two between polls; only a real seek counts.
    private static bool Near(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null || b is null ? a is null && b is null : (a.Value - b.Value).Duration() < TimeSpan.FromSeconds(5);

    private void ScheduleLocked()
    {
        if (_sending || _pending is not null)
        {
            return;
        }

        var wait = _lastSend + MinInterval - _time.GetUtcNow();
        if (wait <= TimeSpan.Zero)
        {
            _sending = true;
            _ = SendAsync();
        }
        else
        {
            _pending = _time.CreateTimer(_ => OnTimer(), null, wait, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            _pending?.Dispose();
            _pending = null;
            if (_disposed || _sending)
            {
                return;
            }

            _sending = true;
        }

        _ = SendAsync();
    }

    private async Task SendAsync()
    {
        while (true)
        {
            DiscordActivity? activity;
            string? app;
            lock (_gate)
            {
                if (_disposed || (_hasSent && SameApp(_sentApp, _wantedApp) && Same(_sent, _wanted)))
                {
                    _sending = false;
                    return;
                }

                if (_lastSend + MinInterval > _time.GetUtcNow())
                {
                    _sending = false;
                    ScheduleLocked();
                    return;
                }

                activity = _wanted;
                app = _wantedApp;
                _lastSend = _time.GetUtcNow();
            }

            bool ok;
            try
            {
                // Turning the feature off (or a new app id) clears the status of the old app first.
                string? stale;
                lock (_gate)
                {
                    stale = _visibleApp is not null && !SameApp(_visibleApp, app) ? _visibleApp : null;
                }

                if (stale is not null && await _client.SetActivityAsync(stale, null).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        _visibleApp = null;
                    }
                }

                ok = app is null || await _client.SetActivityAsync(app, activity).ConfigureAwait(false);
                if (app is not null && activity is not null)
                {
                    lock (_gate)
                    {
                        // Shown, or possibly still showing the previous status if refused.
                        _visibleApp = app;
                    }
                }
            }
            catch (Exception)
            {
                ok = false;
            }

            lock (_gate)
            {
                if (ok)
                {
                    _sent = activity;
                    _sentApp = app;
                    _hasSent = true;
                    _visibleApp = activity is null ? null : app;
                    _failedAt = null;
                }
                else
                {
                    // Discord is not running: try again with a later update, not in a loop.
                    _failedAt = _time.GetUtcNow();
                    _sent = null;
                    _sentApp = null;
                    _hasSent = false;
                    _sending = false;
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        string? app;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pending?.Dispose();
            _pending = null;
            app = _visibleApp;
        }

        if (app is not null)
        {
            try
            {
                _client.SetActivityAsync(app, null).Wait(TimeSpan.FromSeconds(1));
            }
            catch (Exception)
            {
                // Discord clears the status itself once the connection closes.
            }
        }

        _client.Dispose();
    }
}
