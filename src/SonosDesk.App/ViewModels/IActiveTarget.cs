using System.ComponentModel;
using System.Windows.Media;

namespace SonosDesk.App.ViewModels;

// What tray, media keys and hotkeys act on: the selected Sonos room or group, or the receiver in use.
public interface IActiveTarget : INotifyPropertyChanged
{
    string Name { get; }

    string? DisplayTitle { get; }

    string? DisplayArtist { get; }

    string? Album { get; }

    string? StationName { get; }

    ImageSource? AlbumArt { get; }

    bool IsPlaying { get; }

    bool IsBuffering { get; }

    int Volume { get; }

    bool CanSkipNext { get; }

    bool CanSkipPrevious { get; }
}
