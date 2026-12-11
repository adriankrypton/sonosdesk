using SonosDesk.Core.Interfaces;

namespace SonosDesk.Core.Services;

// What the app is playing right now, as far as Discord needs to know.
public sealed record NowListening(
    string Title,
    string? Artist,
    string? Context,
    Uri? ImageUrl,
    TimeSpan? Position,
    TimeSpan? Duration);

// The "Listening to ..." status in Discord (beta). Sends only real changes and keeps to Discord's
// limit of five updates per 20 seconds; the last state always wins.
public sealed class DiscordPresenceService : IDisposable
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(4);

    private readonly IDiscordPresenceClient _client;
    private readonly ISonosConfigurationService _configuration;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DiscordActivity? _wanted;
    private string? _wantedApp;
    private DiscordActivity? _sent;
    private string? _sentApp;
    private bool _hasSent;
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

    public static bool IsValidApplicationId(string? id) =>
        id is { Length: >= 17 and <= 21 } && id.All(char.IsAsciiDigit);

    // Called whenever the shown track changes; null means nothing is playing.
    public void Update(NowListening? now)
    {
        var settings = _configuration.Current;
        var app = settings.DiscordPresence && IsValidApplicationId(settings.DiscordApplicationId) ? settings.DiscordApplicationId : null;
        var activity = app is null || now is null ? null : ToActivity(now, _time.GetUtcNow());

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
                return;
            }

            _wanted = activity;
            _wantedApp = app;
            _failedAt = null;
            ScheduleLocked();
        }
    }

    public static DiscordActivity ToActivity(NowListening now, DateTimeOffset utcNow)
    {
        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        if (now.Position is { } position && position >= TimeSpan.Zero)
        {
            start = utcNow - position;
            if (now.Duration is { } duration && duration > position)
            {
                end = start + duration;
            }
        }

        return new DiscordActivity(
            Fit(now.Title)!,
            Fit(now.Artist),
            Fit(now.Context),
            now.ImageUrl is { Scheme: "https" } image && image.AbsoluteUri.Length <= 256 ? image : null,
            start,
            end);
    }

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
                if (_hasSent && _sentApp is not null && !SameApp(_sentApp, app))
                {
                    await _client.SetActivityAsync(_sentApp, null).ConfigureAwait(false);
                }

                ok = app is null || await _client.SetActivityAsync(app, activity).ConfigureAwait(false);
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
            app = _hasSent ? _sentApp : null;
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
