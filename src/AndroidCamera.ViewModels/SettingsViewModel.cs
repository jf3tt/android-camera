using AndroidCamera.Core;
using CommunityToolkit.Mvvm.Input;

namespace AndroidCamera.ViewModels;

/// <summary>
/// The settings page: how the stream behaves (decoder, reconnects, pausing) and the app. Every change applies immediately
/// (after a short pause while the user keeps editing), so each setting is a ToggleSwitch or list. What the user changes while
/// looking at the picture (the source, the video quality and the picture itself) is on the controls panel next to the
/// preview (<see cref="StreamViewModel"/>, <see cref="PictureViewModel"/>) and is never changed here.
/// </summary>
public sealed partial class SettingsViewModel : PreferencesEditor
{
    public static readonly TimeSpan ApplyDelay = TimeSpan.FromMilliseconds(400);

    public static readonly IReadOnlyList<string> DecoderLabels = ["Automatic (Media Foundation, ffmpeg as fallback)", "Media Foundation (hardware)", "ffmpeg"];
    private static readonly string[] DecoderKeys = [DecoderChoice.Auto, DecoderChoice.MediaFoundation, DecoderChoice.FFmpeg];

    public SettingsViewModel(CameraSession session, TimeSpan? applyDelay = null) : base(session, applyDelay ?? ApplyDelay) => _shownAndroid = IsAndroid;

    /// <summary>Takes the fields of this page: decoder, reconnect, pause when unused, tray and autostart.</summary>
    public static Preferences Own(Preferences current, Preferences edited) =>
        current with
        {
            Decoder = edited.Decoder, Reconnect = edited.Reconnect, PauseIdle = edited.PauseIdle,
            CloseToTray = edited.CloseToTray, Autostart = edited.Autostart,
        };

    protected override Preferences Merge(Preferences current, Preferences edited) => Own(current, edited);

    // ---- Stream ----

    /// <summary>The decoder applies to the Android source only; iPhone streams always use ffmpeg.</summary>
    public bool IsAndroid => Model.Source == Sources.Android;

    public int DecoderIndex
    {
        get => Math.Max(0, Array.IndexOf(DecoderKeys, Model.Decoder));
        set
        {
            if (value < 0 || value >= DecoderKeys.Length) return;
            Change(nameof(DecoderIndex), p => p with { Decoder = DecoderKeys[value] });
        }
    }

    public bool Reconnect { get => Model.Reconnect; set => Change(nameof(Reconnect), p => p with { Reconnect = value }); }
    public bool PauseIdle { get => Model.PauseIdle; set => Change(nameof(PauseIdle), p => p with { PauseIdle = value }); }

    // ---- App ----

    public bool CloseToTray { get => Model.CloseToTray; set => Change(nameof(CloseToTray), p => p with { CloseToTray = value }); }
    public bool Autostart { get => Model.Autostart; set => Change(nameof(Autostart), p => p with { Autostart = value }); }

    private bool _shownAndroid;

    protected override void OnState(MonitorState state)
    {
        if (_shownAndroid == IsAndroid) return; // the source is chosen on the controls panel
        _shownAndroid = IsAndroid;
        OnPropertyChanged(nameof(IsAndroid));
    }

    /// <summary>Returns every setting on this page to its default and applies them; the controls panel is not touched.</summary>
    [RelayCommand]
    private Task ResetAsync() => ResetToAsync(Preferences.Defaults);
}
