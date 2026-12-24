using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using SonosDesk.App.ViewModels;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Settings;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace SonosDesk.App.Services;

public sealed class MediaSessionController : IDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly ISonosConfigurationService _configuration;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<MediaSessionController> _logger;
    private MediaPlayer? _player;
    private SystemMediaTransportControls? _controls;
    private IActiveTarget? _observed;
    private bool _updatePending;
    private object? _lastArt;

    public MediaSessionController(MainViewModel viewModel, ISonosConfigurationService configuration, IUiDispatcher dispatcher, ILogger<MediaSessionController> logger)
    {
        _viewModel = viewModel;
        _configuration = configuration;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public void Start()
    {
        _viewModel.PropertyChanged += OnViewModelChanged;
        _configuration.SettingsChanged += OnSettingsChanged;
        Apply(_configuration.Current);
    }

    public void Dispose()
    {
        _viewModel.PropertyChanged -= OnViewModelChanged;
        _configuration.SettingsChanged -= OnSettingsChanged;
        Disable();
    }

    private void OnSettingsChanged(object? sender, AppSettings settings) => _dispatcher.Post(() => Apply(settings));

    private void Apply(AppSettings settings)
    {
        if (settings.WindowsMediaControls)
        {
            Enable();
        }
        else
        {
            Disable();
        }
    }

    private void Enable()
    {
        if (_player is not null)
        {
            return;
        }

        try
        {
            _player = new MediaPlayer { IsMuted = true };
            _player.CommandManager.IsEnabled = false;
            _controls = _player.SystemMediaTransportControls;
            _controls.IsEnabled = true;
            _controls.ButtonPressed += OnButtonPressed;
            _lastArt = null;
            Observe(_viewModel.ActiveTarget);
        }
        catch (Exception ex)
        {
            // Older Windows editions without the media platform (N editions) simply have no overlay.
            _logger.LogInformation("Windows media controls are not available: {Message}", ex.Message);
            Disable();
        }
    }

    private void Disable()
    {
        Observe(null);
        if (_controls is not null)
        {
            _controls.ButtonPressed -= OnButtonPressed;
            try
            {
                _controls.DisplayUpdater.ClearAll();
                _controls.IsEnabled = false;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Media controls could not be reset: {Message}", ex.Message);
            }
        }

        _controls = null;
        _player?.Dispose();
        _player = null;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveTarget) && _controls is not null)
        {
            Observe(_viewModel.ActiveTarget);
        }
    }

    private void Observe(IActiveTarget? target)
    {
        if (_observed is not null)
        {
            _observed.PropertyChanged -= OnTargetChanged;
        }

        _observed = target;
        if (target is not null)
        {
            target.PropertyChanged += OnTargetChanged;
        }

        _lastArt = null;
        ScheduleUpdate();
    }

    private void OnTargetChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IActiveTarget.DisplayTitle) or nameof(IActiveTarget.DisplayArtist)
            or nameof(IActiveTarget.IsPlaying) or nameof(IActiveTarget.AlbumArt) or nameof(IActiveTarget.Album)
            or nameof(IActiveTarget.CanSkipNext) or nameof(IActiveTarget.CanSkipPrevious) or nameof(IActiveTarget.Name))
        {
            ScheduleUpdate();
        }
    }

    private void ScheduleUpdate()
    {
        if (_updatePending)
        {
            return;
        }

        _updatePending = true;
        _dispatcher.Post(() =>
        {
            _updatePending = false;
            Update();
        });
    }

    private void Update()
    {
        if (_controls is not { } controls)
        {
            return;
        }

        try
        {
            var target = _observed;
            if (target is null)
            {
                controls.PlaybackStatus = MediaPlaybackStatus.Closed;
                controls.DisplayUpdater.ClearAll();
                controls.DisplayUpdater.Update();
                return;
            }

            controls.IsPlayEnabled = true;
            controls.IsPauseEnabled = true;
            controls.IsNextEnabled = target.CanSkipNext;
            controls.IsPreviousEnabled = target.CanSkipPrevious;
            controls.PlaybackStatus = target.IsPlaying ? MediaPlaybackStatus.Playing
                : target.DisplayTitle is not null ? MediaPlaybackStatus.Paused
                : MediaPlaybackStatus.Stopped;

            var display = controls.DisplayUpdater;
            display.Type = MediaPlaybackType.Music;
            display.MusicProperties.Title = target.DisplayTitle ?? target.Name;
            display.MusicProperties.Artist = target.DisplayArtist ?? target.StationName ?? string.Empty;
            display.MusicProperties.AlbumTitle = target.Album ?? string.Empty;
            display.MusicProperties.AlbumArtist = target.Name;
            if (!ReferenceEquals(_lastArt, target.AlbumArt))
            {
                _lastArt = target.AlbumArt;
                display.Thumbnail = CreateThumbnail(target.AlbumArt as BitmapSource);
            }

            display.Update();
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Media controls update failed: {Message}", ex.Message);
        }
    }

    private static RandomAccessStreamReference? CreateThumbnail(BitmapSource? image)
    {
        if (image is null)
        {
            return null;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        var memory = new MemoryStream();
        encoder.Save(memory);
        memory.Position = 0;
        return RandomAccessStreamReference.CreateFromStream(memory.AsRandomAccessStream());
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        // Raised on a background thread.
        var button = args.Button;
        _dispatcher.Post(() =>
        {
            var target = _observed;
            switch (button)
            {
                case SystemMediaTransportControlsButton.Play when target is { IsPlaying: false }:
                case SystemMediaTransportControlsButton.Pause when target is { IsPlaying: true }:
                    _ = _viewModel.TogglePlayPauseActiveAsync();
                    break;
                case SystemMediaTransportControlsButton.Next:
                    _ = _viewModel.NextActiveAsync();
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    _ = _viewModel.PreviousActiveAsync();
                    break;
                case SystemMediaTransportControlsButton.Stop when target is { IsPlaying: true }:
                    _ = _viewModel.TogglePlayPauseActiveAsync();
                    break;
            }
        });
    }
}
