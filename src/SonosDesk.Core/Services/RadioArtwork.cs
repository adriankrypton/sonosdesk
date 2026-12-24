using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Models;

namespace SonosDesk.Core.Services;

// Public picture addresses for a radio stream SonosDesk plays itself (receivers): song cover and station
// logo. Asked every second and never waits: the first call starts the lookup, later calls return the result.
public sealed class RadioArtwork(TrackCoverService covers, IRadioLogoResolver logos)
{
    private StreamTitle? _song;
    private Task<Uri?>? _cover;
    private string? _station;
    private Task<Uri?>? _logo;

    public Uri? CoverFor(string? streamContent)
    {
        var song = covers.IsEnabled && StreamTitleParser.Parse(streamContent) is { IsSong: true } parsed ? parsed : null;
        if (song != _song)
        {
            _song = song;
            _cover = song is null ? null : covers.FindAsync(song);
        }

        return Shareable(Result(_cover));
    }

    // The logo saved with the station wins; otherwise it is looked up by name.
    public Uri? LogoFor(string station, Uri? saved)
    {
        if (Shareable(saved) is { } known)
        {
            return known;
        }

        if (!string.Equals(_station, station, StringComparison.Ordinal))
        {
            _station = station;
            _logo = logos.FindLogoAsync(station);
        }

        return Shareable(Result(_logo));
    }

    // Only public HTTPS addresses may leave the computer, never one from the local network.
    public static Uri? Shareable(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", HostNameType: UriHostNameType.Dns } && uri.Host.Contains('.', StringComparison.Ordinal) ? uri : null;

    private static Uri? Result(Task<Uri?>? lookup) => lookup is { IsCompletedSuccessfully: true } ? lookup.Result : null;
}
