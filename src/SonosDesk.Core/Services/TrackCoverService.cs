using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Models;

namespace SonosDesk.Core.Services;

// Cover of the song on a radio station (artist - title from the stream), if the setting allows the lookup.
public sealed class TrackCoverService(ITrackArtworkResolver resolver, ISonosConfigurationService configuration)
{
    public bool IsEnabled => configuration.Current.LookUpTrackCovers;

    // Artist and title of the song a radio station is playing; null for talk, ads or the station name.
    public static StreamTitle? SongOf(PlaybackState playback)
    {
        ArgumentNullException.ThrowIfNull(playback);
        return playback.IsRadio && StreamTitleParser.Parse(playback.Track.StreamContent) is { IsSong: true } song ? song : null;
    }

    public Task<Uri?> FindAsync(StreamTitle song, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(song);
        return !IsEnabled || song.Artist is not { } artist
            ? Task.FromResult<Uri?>(null)
            : resolver.FindArtworkAsync(artist, song.Title, cancellationToken);
    }

    private Task<Uri?>? _watched;

    // Raised when a lookup started by Peek finds a cover, so callers can send the new artwork right away.
    public event EventHandler? CoverFound;

    // Without waiting: the cover once the lookup has finished, else null (the first call starts it).
    public Uri? Peek(PlaybackState playback)
    {
        if (SongOf(playback) is not { } song)
        {
            return null;
        }

        var lookup = FindAsync(song);
        if (lookup.IsCompletedSuccessfully)
        {
            return lookup.Result;
        }

        if (!ReferenceEquals(Interlocked.Exchange(ref _watched, lookup), lookup))
        {
            _ = lookup.ContinueWith(
                t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result is not null)
                    {
                        CoverFound?.Invoke(this, EventArgs.Empty);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return null;
    }
}
