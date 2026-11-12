using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SonosDesk.App.Services;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Localization;
using SonosDesk.Core.Models;
using SonosDesk.Core.Services;

namespace SonosDesk.App.ViewModels;

// An entry of the input list; Id null is "whatever Windows plays", which follows the default device.
public sealed record PcAudioInputItem(string? Id, string Name, AudioInputKind Kind)
{
    public string Glyph => Kind == AudioInputKind.Loopback ? "" : "";
}

public sealed record PcAudioFormatItem(PcAudioFormat Format, string Name);

// "PC audio" card: plays an input of this PC (what it plays, a microphone, line-in or a virtual cable)
// on the selected room.
public sealed partial class PcAudioViewModel : ViewModelBase
{
    private readonly PcAudioService _service;
    private readonly ISonosConfigurationService _configuration;
    private readonly IUiDispatcher _dispatcher;

    public PcAudioViewModel(
        PcAudioService service,
        ISonosConfigurationService configuration,
        IUiDispatcher dispatcher,
        UserNotifier notifier,
        ILogger<PcAudioViewModel> logger)
        : base(notifier, logger)
    {
        _service = service;
        _configuration = configuration;
        _dispatcher = dispatcher;
        Formats =
        [
            new(PcAudioFormat.Wav, L.T("pcaudio.format_wav")),
            new(PcAudioFormat.Flac, L.T("pcaudio.format_flac")),
        ];
        SelectedFormat = Formats.FirstOrDefault(f => f.Format == configuration.Current.PcAudioFormat) ?? Formats[0];
        _service.StateChanged += (_, state) => _dispatcher.Post(() => Apply(state));
        RefreshInputs();
        Apply(_service.State);
    }

    /// <summary>The room the card plays on: the selected Sonos room or group.</summary>
    public Func<GroupViewModel?>? TargetProvider { get; set; }

    public bool IsSupported => _service.IsSupported;

    public ObservableCollection<PcAudioInputItem> Inputs { get; } = [];

    public IReadOnlyList<PcAudioFormatItem> Formats { get; }

    [ObservableProperty]
    public partial PcAudioInputItem? SelectedInput { get; set; }

    [ObservableProperty]
    public partial PcAudioFormatItem SelectedFormat { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsActive { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    public partial string? PlayText { get; private set; }

    public bool IsIdle => !IsActive && !IsBusy;

    /// <summary>Called when the selected room changes, for the button text.</summary>
    public void TargetChanged() => PlayText = TargetProvider?.Invoke() is { } group ? L.F("pcaudio.play_in", group.Name) : L.T("pcaudio.play");

    public void RefreshLocalizedTexts()
    {
        TargetChanged();
        Apply(_service.State);
    }

    [RelayCommand]
    private void RefreshInputs()
    {
        var selected = SelectedInput?.Id ?? _configuration.Current.PcAudioDeviceId;
        Inputs.Clear();
        if (!_service.IsSupported)
        {
            return;
        }

        Inputs.Add(new PcAudioInputItem(null, L.T("pcaudio.default_output"), AudioInputKind.Loopback));
        foreach (var device in _service.GetDevices())
        {
            var name = device.Kind == AudioInputKind.Loopback ? L.F("pcaudio.device_loopback", device.Name) : L.F("pcaudio.device_capture", device.Name);
            Inputs.Add(new PcAudioInputItem(device.Id, name, device.Kind));
        }

        SelectedInput = Inputs.FirstOrDefault(i => i.Id == selected) ?? Inputs[0];
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (TargetProvider?.Invoke() is not { } group)
        {
            Notifier.Show(L.T("main.select_room_first"), NotificationSeverity.Warning);
            return;
        }

        IsBusy = true;
        ErrorText = null;
        try
        {
            var input = SelectedInput;
            var format = SelectedFormat.Format;
            await RunAsync(ct => _service.StartAsync(input?.Id, group.Id, format, ct));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        IsBusy = true;
        try
        {
            await RunAsync(ct => _service.StopAsync(ct));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(PcAudioState state)
    {
        IsActive = state.IsActive;
        ErrorText = state.Error;
        if (!state.IsActive)
        {
            StatusText = null;
            return;
        }

        var format = state.Format == PcAudioFormat.Flac ? "FLAC" : "WAV";
        var details = $"{state.Device?.Name} · {state.SampleRate / 1000.0:0.#} kHz {format}";
        StatusText = state.IsConnected
            ? L.F("pcaudio.status_playing", state.Room ?? string.Empty, details)
            : L.F("pcaudio.status_waiting", state.Room ?? string.Empty, details);
    }
}
