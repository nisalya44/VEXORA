using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// Phase 3A: picture adjustments, zoom, aspect ratio, crop and deinterlacing.
/// The saved <see cref="VideoSettings"/> are the single source of truth. Edits go to the settings first, then to the engine
/// (throttled), and the engine is only called for values that actually changed. Talks to LibVLC only through <see cref="IVideoEffects"/>.
/// </summary>
public partial class VideoManager : ObservableObject
{
    private readonly IVideoEffects _fx;
    private readonly IPlayer _player;
    private readonly SettingsService _settings;
    private readonly MainViewModel _vm;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _pictureTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };    // slider drags fire many changes: send at most ~25 per second (throttled, see ScheduleEnginePush)
    private readonly DispatcherTimer _settleTimer = new();                                                   // the video output appears a moment after "playing": re-apply a couple of times
    private readonly DispatcherTimer _stateTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool _suppress, _shutdown;
    private int _settleStep;

    // What the engine currently holds, so unchanged values never cause another native call.
    private bool _filterOn;                    // is LibVLC's adjust filter running because of us?
    private PictureValues _appliedValues;
    private bool _viewDirty;
    private float _appliedScale;
    private string _appliedAspect = "", _appliedCrop = "", _appliedDeint = "";

    private VideoSettings S => _settings.Current.Video;
    private string Status { set => _vm.Status = value; }
    private bool HasMedia { get { try { return !_shutdown && (_player.IsPlaying || _player.Length > 0); } catch { return false; } } }

    public IReadOnlyList<string> PresetNames => PicturePresets.Names;
    public IReadOnlyList<VideoChoice> AspectChoices => VideoOptions.AspectChoices;
    public IReadOnlyList<VideoChoice> CropChoices => VideoOptions.CropChoices;
    public IReadOnlyList<VideoChoice> DeinterlaceChoices => VideoOptions.DeinterlaceChoices;

    // ---- picture ----
    [ObservableProperty] private bool pictureEnabled = true;
    [ObservableProperty] private double brightness = 1;
    [ObservableProperty] private double contrast = 1;
    [ObservableProperty] private double saturation = 1;
    [ObservableProperty] private double hue;
    [ObservableProperty] private double gamma = 1;
    [ObservableProperty] private string selectedPreset = PicturePresets.Original;

    // ---- view ----
    [ObservableProperty] private double zoomSlider = 1;               // slider position (0.25 - 4); "fit to window" is a button, not a slider value
    [ObservableProperty] private string aspect = "";
    [ObservableProperty] private string crop = "";
    [ObservableProperty] private string deinterlace = "";
    [ObservableProperty] private string hdrOutput = VideoSettings.HdrAuto;
    private string? _startupHdr;   // what the running engine was started with
    public IReadOnlyList<VideoChoice> HdrChoices { get; } = new VideoChoice[] { new("Automatic (recommended)", VideoSettings.HdrAuto), new("Force SDR", VideoSettings.HdrForceSdr) };
    public string HdrNote => (S.HdrOutput == VideoSettings.HdrForceSdr ? "Current choice: Force SDR." : "Current choice: Automatic.")
        + (_startupHdr is not null && _startupHdr != S.HdrOutput ? " Restart VEXORA to apply it." : "");
    partial void OnHdrOutputChanged(string value)
    {
        if (_suppress || value is null) return;
        S.HdrOutput = value; Persist(); OnPropertyChanged(nameof(HdrNote));
    }
    [ObservableProperty] private string customAspectText = "";
    [ObservableProperty] private string cropLeft = "0";
    [ObservableProperty] private string cropTop = "0";
    [ObservableProperty] private string cropRight = "0";
    [ObservableProperty] private string cropBottom = "0";

    // ---- behaviour / state ----
    [ObservableProperty] private bool resetPictureOnNewMedia;
    [ObservableProperty] private bool resetViewOnNewMedia;
    [ObservableProperty] private bool hasVideo;

    public VideoManager(MainViewModel vm, IPlayer player, IVideoEffects effects, SettingsService settings)
    {
        _vm = vm; _player = player; _fx = effects; _settings = settings;
        _pictureTimer.Tick += (_, _) => { _pictureTimer.Stop(); PushPicture(); if (_viewDirty) { _viewDirty = false; PushView(force: false); } };
        _stateTimer.Tick += (_, _) => { _stateTimer.Stop(); RefreshVideoState(); };
        _settleTimer.Tick += (_, _) => OnSettle();
        // LibVLC raises these on its own threads: hop to the UI thread and coalesce bursts.
        player.MediaStarted += () => _ui.BeginInvoke(OnMediaStarted);
        player.TracksChanged += () => _ui.BeginInvoke(() => { _stateTimer.Stop(); _stateTimer.Start(); });
    }

    // ------------------------------------------------------------------ load / reload
    public void Load() => ReloadFromSettings();

    /// <summary>Re-reads everything from the shared settings (startup, backup import, reset) and applies it.</summary>
    public void ReloadFromSettings()
    {
        var s = S;
        _suppress = true;
        PictureEnabled = s.PictureEnabled;
        var p = s.Picture;
        Brightness = p.Brightness; Contrast = p.Contrast; Saturation = p.Saturation; Hue = p.Hue; Gamma = p.Gamma;
        SelectedPreset = s.Preset;
        ZoomSlider = s.Zoom > 0 ? s.Zoom : 1; Aspect = s.AspectRatio; Crop = s.Crop; Deinterlace = s.Deinterlace;
        _startupHdr ??= s.HdrOutput; HdrOutput = s.HdrOutput;
        ResetPictureOnNewMedia = s.ResetPictureOnNewMedia; ResetViewOnNewMedia = s.ResetViewOnNewMedia;
        if (VideoOptions.TryParseBorders(s.Crop, out int l, out int t, out int r, out int b))
        { CropLeft = l.ToString(CultureInfo.InvariantCulture); CropTop = t.ToString(CultureInfo.InvariantCulture); CropRight = r.ToString(CultureInfo.InvariantCulture); CropBottom = b.ToString(CultureInfo.InvariantCulture); }
        CustomAspectText = VideoOptions.AspectChoices.Any(c => c.Value == s.AspectRatio) ? "" : s.AspectRatio;
        _suppress = false;
        RaiseLabels();
        RefreshVideoState();
        ApplyAll(force: true);
    }

    /// <summary>Stops pending timers. The settings file itself is written by SettingsService.Flush.</summary>
    public void Flush() { _shutdown = true; _pictureTimer.Stop(); _settleTimer.Stop(); _stateTimer.Stop(); }

    private void Persist() { S.Sanitize(); _settings.Save(); }

    // ------------------------------------------------------------------ media lifecycle
    private void OnMediaStarted()
    {
        if (_shutdown) return;                   // the player may already be disposed
        // New media: the saved settings decide what it starts with. Nothing from the previous video leaks through,
        // because the engine is told the saved values again (or the original ones when "reset on new video" is on).
        if (S.ResetPictureOnNewMedia && !(S.Picture.Matches(PictureValues.Original) && S.PictureEnabled)) ResetPictureValues();
        if (S.ResetViewOnNewMedia && !IsViewDefault) ResetViewValues();
        RefreshVideoState();
        ApplyAll(force: true);
        _settleStep = 0;
        _settleTimer.Interval = TimeSpan.FromMilliseconds(350);
        _settleTimer.Start();
    }

    private void OnSettle()
    {
        if (_shutdown) { _settleTimer.Stop(); return; }
        _settleStep++;
        RefreshVideoState();
        if (!HasVideo) { _settleTimer.Stop(); return; }     // audio-only media: nothing to re-apply
        ApplyAll(force: true);
        if (_settleStep >= 2) _settleTimer.Stop(); else _settleTimer.Interval = TimeSpan.FromMilliseconds(900);
    }

    private void RefreshVideoState()
    {
        if (_shutdown) return;
        bool v = false;
        try { v = HasMedia && _fx.HasVideo; } catch { }
        HasVideo = v;
        OnPropertyChanged(nameof(VideoNote)); OnPropertyChanged(nameof(ShowVideoNote));
    }

    public string VideoNote => !HasMedia ? "No media is playing. Changes are saved and applied when a video starts."
                              : !HasVideo ? "This media has no video, so these settings have nothing to change. They are saved for the next video."
                              : "";
    public bool ShowVideoNote => VideoNote.Length > 0;
    partial void OnHasVideoChanged(bool value) { OnPropertyChanged(nameof(VideoNote)); OnPropertyChanged(nameof(ShowVideoNote)); }

    // ------------------------------------------------------------------ applying to the engine
    private void ApplyAll(bool force)
    {
        if (!HasMedia) return;                   // nothing loaded: the values are stored and sent when media starts
        PushPicture(force);
        PushView(force);
    }

    /// <summary>
    /// Sends the picture to LibVLC. The adjust filter is only switched on when something differs from the original picture
    /// (and adjustments are enabled), so an untouched video never goes through an extra filter.
    /// </summary>
    private void PushPicture(bool force = false)
    {
        if (!HasMedia) return;
        var v = S.Picture;
        bool active = S.PictureEnabled && !v.Matches(PictureValues.Original);
        if (!active)
        {
            if (!_filterOn) return;
            _filterOn = false;
            _fx.ApplyPicture(false, v);                // filter off = the native picture
            return;
        }
        if (_filterOn && _appliedValues == v && !force) return;
        bool ok = _fx.ApplyPicture(true, v);           // enables the filter first, then sends the values
        _filterOn = true; _appliedValues = v;
        if (!ok && HasVideo) Status = "Picture adjustments could not be confirmed by the video engine";
    }

    private void PushView(bool force)
    {
        var s = S;
        // On a forced re-apply, only touch settings that are non-default or were non-default, so a plain video isn't poked needlessly.
        if (s.Zoom != _appliedScale || (force && s.Zoom != 0))
        {
            bool ok = _fx.SetScale(s.Zoom); _appliedScale = s.Zoom;
            if (!ok && HasVideo) Status = "This video output did not accept the zoom setting";
        }
        if (s.AspectRatio != _appliedAspect || (force && s.AspectRatio.Length > 0)) { _fx.SetAspectRatio(s.AspectRatio); _appliedAspect = s.AspectRatio; }
        if (s.Crop != _appliedCrop || (force && s.Crop.Length > 0)) { _fx.SetCrop(s.Crop); _appliedCrop = s.Crop; }
        if (s.Deinterlace != _appliedDeint || (force && s.Deinterlace.Length > 0)) { _fx.SetDeinterlace(s.Deinterlace); _appliedDeint = s.Deinterlace; }
    }

    // ------------------------------------------------------------------ picture editing
    public string BrightnessText => Brightness.ToString("0.00", CultureInfo.InvariantCulture);
    public string ContrastText => Contrast.ToString("0.00", CultureInfo.InvariantCulture);
    public string SaturationText => Saturation.ToString("0.00", CultureInfo.InvariantCulture);
    public string HueText => ((int)Math.Round(Hue)).ToString("+0;-0;0", CultureInfo.InvariantCulture) + "\u00B0";
    public string GammaText => Gamma.ToString("0.00", CultureInfo.InvariantCulture);
    public string PictureStateText => !PictureEnabled ? "Adjustments are off" : SelectedPreset == PicturePresets.Custom ? "Custom adjustments" : "Preset: " + SelectedPreset;

    private void RaiseLabels()
    {
        OnPropertyChanged(nameof(BrightnessText)); OnPropertyChanged(nameof(ContrastText)); OnPropertyChanged(nameof(SaturationText));
        OnPropertyChanged(nameof(HueText)); OnPropertyChanged(nameof(GammaText)); OnPropertyChanged(nameof(PictureStateText));
        OnPropertyChanged(nameof(ZoomText)); OnPropertyChanged(nameof(IsFit)); OnPropertyChanged(nameof(AspectText)); OnPropertyChanged(nameof(CropText)); OnPropertyChanged(nameof(DeinterlaceText));
        OnPropertyChanged(nameof(IsCustomAspect)); OnPropertyChanged(nameof(IsCustomCrop));
    }

    partial void OnBrightnessChanged(double value) { OnPropertyChanged(nameof(BrightnessText)); PictureEdited(); }
    partial void OnContrastChanged(double value) { OnPropertyChanged(nameof(ContrastText)); PictureEdited(); }
    partial void OnSaturationChanged(double value) { OnPropertyChanged(nameof(SaturationText)); PictureEdited(); }
    partial void OnHueChanged(double value) { OnPropertyChanged(nameof(HueText)); PictureEdited(); }
    partial void OnGammaChanged(double value) { OnPropertyChanged(nameof(GammaText)); PictureEdited(); }

    private PictureValues SliderValues() => new PictureValues((float)Brightness, (float)Contrast, (float)Saturation, (int)Math.Round(Hue), (float)Gamma).Clamped();

    /// <summary>A slider moved: save it, work out the preset name, and schedule one throttled engine update.</summary>
    private void PictureEdited()
    {
        if (_suppress) return;
        var v = SliderValues();
        S.Picture = v;
        SetPresetName(PicturePresets.Detect(v));
        if (!S.PictureEnabled) { S.PictureEnabled = true; _suppress = true; PictureEnabled = true; _suppress = false; }   // moving a slider means "I want to see this"
        Persist();
        ScheduleEnginePush();
    }

    /// <summary>Throttle, not debounce: the timer is NOT restarted by later changes, so during a continuous drag the engine still gets an update every ~40 ms and the picture follows the slider live.</summary>
    private void ScheduleEnginePush() { if (!_pictureTimer.IsEnabled) _pictureTimer.Start(); }

    private void SetPresetName(string name)
    {
        _suppress = true; SelectedPreset = name; _suppress = false;
        S.Preset = name;
        OnPropertyChanged(nameof(PictureStateText));
    }

    partial void OnPictureEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(PictureStateText));
        if (_suppress) return;
        S.PictureEnabled = value; Persist();
        PushPicture();
        Status = value ? "Video adjustments on" : "Video adjustments off (original picture)";
    }

    partial void OnSelectedPresetChanged(string value)
    {
        OnPropertyChanged(nameof(PictureStateText));
        if (_suppress || value is null) return;
        if (value == PicturePresets.Custom)       // "Custom" is only ever the result of editing; keep the name truthful
        {
            var d = PicturePresets.Detect(S.Picture);
            if (d != PicturePresets.Custom) _ui.BeginInvoke(() => SetPresetName(d));   // after the ComboBox finished its own update
            return;
        }
        if (!PicturePresets.TryGet(value, out var v)) return;
        SetValues(v);
        S.Picture = v; S.Preset = value; S.PictureEnabled = true;
        _suppress = true; PictureEnabled = true; _suppress = false;
        Persist();
        PushPicture();
        Status = "Picture preset: " + value;
    }

    private void SetValues(PictureValues v)
    {
        _suppress = true;
        Brightness = v.Brightness; Contrast = v.Contrast; Saturation = v.Saturation; Hue = v.Hue; Gamma = v.Gamma;
        _suppress = false;
        RaiseLabels();
    }

    /// <summary>Resets one slider to LibVLC's native value.</summary>
    [RelayCommand]
    private void ResetAdjustment(string name)
    {
        var v = S.Picture;
        switch (name)
        {
            case "Brightness": v = v with { Brightness = PictureValues.Original.Brightness }; break;
            case "Contrast": v = v with { Contrast = PictureValues.Original.Contrast }; break;
            case "Saturation": v = v with { Saturation = PictureValues.Original.Saturation }; break;
            case "Hue": v = v with { Hue = PictureValues.Original.Hue }; break;
            case "Gamma": v = v with { Gamma = PictureValues.Original.Gamma }; break;
            default: return;
        }
        SetValues(v);
        S.Picture = v;
        SetPresetName(PicturePresets.Detect(v));
        Persist();
        _pictureTimer.Stop(); PushPicture();
        Status = name + " reset";
    }

    [RelayCommand]
    private void ResetPicture()
    {
        ResetPictureValues();
        PushPicture();
        Status = "Picture reset to the original values";
    }

    private void ResetPictureValues()
    {
        SetValues(PictureValues.Original);
        S.Picture = PictureValues.Original; S.PictureEnabled = true;
        _suppress = true; PictureEnabled = true; _suppress = false;
        SetPresetName(PicturePresets.Original);
        Persist();
    }

    // ------------------------------------------------------------------ zoom
    public string ZoomText => VideoOptions.ZoomLabel(S.Zoom);
    public bool IsFit => S.Zoom <= 0;

    /// <summary>The slider moved: an explicit zoom factor. Throttled like the picture sliders.</summary>
    partial void OnZoomSliderChanged(double value)
    {
        if (_suppress) return;
        S.Zoom = (float)Math.Round(Math.Clamp(value, VideoOptions.ZoomMin, VideoOptions.ZoomMax), 2);
        OnPropertyChanged(nameof(ZoomText)); OnPropertyChanged(nameof(IsFit));
        Persist();
        _viewDirty = true; ScheduleEnginePush();
    }

    /// <summary>0 = fit to the window (the default); otherwise pixels on screen per video pixel, so 1.0 is the video's original size.</summary>
    public void SetZoom(float z)
    {
        z = z <= 0 ? 0f : Math.Clamp(z, VideoOptions.ZoomMin, VideoOptions.ZoomMax);
        S.Zoom = z;
        _suppress = true; ZoomSlider = z > 0 ? z : 1; _suppress = false;
        OnPropertyChanged(nameof(ZoomText)); OnPropertyChanged(nameof(IsFit));
        _viewDirty = false;
        Persist(); PushView(force: false);
        Status = z <= 0 ? "Zoom: fit to window" : "Zoom: " + VideoOptions.ZoomLabel(z) + " (1x = original size)";
    }
    [RelayCommand] private void ZoomPreset(string value) => SetZoom(float.Parse(value, CultureInfo.InvariantCulture));
    [RelayCommand] private void ResetZoom() => SetZoom(0);
    public float CurrentZoom => S.Zoom;

    // ------------------------------------------------------------------ aspect ratio
    public string AspectText => S.AspectRatio.Length == 0 ? "Original / Automatic" : S.AspectRatio;
    public bool IsCustomAspect => S.AspectRatio.Length > 0 && !VideoOptions.AspectChoices.Any(c => c.Value == S.AspectRatio);
    public string CurrentAspect => S.AspectRatio;

    partial void OnAspectChanged(string value)
    {
        if (_suppress || value is null) return;       // a ComboBox can write null when its selection is cleared: never treat that as "reset"
        SetAspect(value);
    }

    /// <summary>Sets a "W:H" ratio, or "" for the media's own. Anything invalid is rejected and the previous ratio stays.</summary>
    public bool SetAspect(string? value)
    {
        value ??= "";
        if (value.Length > 0)
        {
            if (!VideoOptions.TryNormalizeRatio(value, out var norm)) { Status = "Not a valid aspect ratio. Use W:H, for example 16:9."; ResyncView(); return false; }
            value = norm;
        }
        S.AspectRatio = value;
        _suppress = true; Aspect = value; _suppress = false;
        Persist(); PushView(force: false); RaiseLabels();
        Status = value.Length == 0 ? "Aspect ratio: original" : "Aspect ratio: " + value;
        return true;
    }
    [RelayCommand]
    private void ApplyCustomAspect()
    {
        if (string.IsNullOrWhiteSpace(CustomAspectText)) { Status = "Enter a ratio such as 2:1 or 2.39, or press Reset for the original ratio."; return; }
        if (SetAspect(CustomAspectText)) CustomAspectText = S.AspectRatio;
    }
    [RelayCommand] private void ResetAspect() { CustomAspectText = ""; SetAspect(""); }

    // ------------------------------------------------------------------ crop
    public string CropText => S.Crop.Length == 0 ? "No crop" : VideoOptions.TryParseBorders(S.Crop, out int l, out int t, out int r, out int b) ? $"Custom: L{l} T{t} R{r} B{b} px" : S.Crop;
    public bool IsCustomCrop => S.Crop.Length > 0 && !VideoOptions.CropChoices.Any(c => c.Value == S.Crop);
    public string CurrentCrop => S.Crop;

    partial void OnCropChanged(string value)
    {
        if (_suppress || value is null) return;
        SetCrop(value);
    }

    /// <summary>Applies "" (none), a "W:H" crop ratio or a "left+top+right+bottom" pixel geometry. Invalid values are rejected.</summary>
    public bool SetCrop(string? value)
    {
        value ??= "";
        if (!VideoOptions.IsValidCrop(value)) { Status = "That crop value is not valid."; ResyncView(); return false; }
        S.Crop = value;
        _suppress = true; Crop = value; _suppress = false;
        Persist(); PushView(force: false); RaiseLabels();
        Status = value.Length == 0 ? "Crop removed" : "Crop applied (the video file is not changed)";
        return true;
    }

    [RelayCommand]
    private void ApplyCustomCrop()
    {
        if (!TryInt(CropLeft, out int l) || !TryInt(CropTop, out int t) || !TryInt(CropRight, out int r) || !TryInt(CropBottom, out int b))
        { Status = "Crop values must be whole numbers of pixels."; return; }
        _fx.TryGetVideoSize(out int w, out int h);          // 0 x 0 when unknown: the size check is then skipped
        if (!VideoOptions.TryBuildCrop(l, t, r, b, w, h, out var geometry, out var error)) { Status = error; return; }
        SetCrop(geometry);
    }
    [RelayCommand] private void ResetCrop() { CropLeft = CropTop = CropRight = CropBottom = "0"; SetCrop(""); }
    private static bool TryInt(string? s, out int v) => int.TryParse((s ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out v);

    // ------------------------------------------------------------------ deinterlacing
    public string DeinterlaceText => VideoOptions.DeinterlaceChoices.FirstOrDefault(c => c.Value == S.Deinterlace)?.Label ?? "Disabled";
    public string CurrentDeinterlace => S.Deinterlace;

    partial void OnDeinterlaceChanged(string value)
    {
        if (_suppress || value is null) return;
        SetDeinterlace(value);
    }

    public void SetDeinterlace(string? mode)
    {
        mode ??= "";
        if (!VideoOptions.DeinterlaceChoices.Any(c => c.Value == mode)) { Status = "That deinterlace mode is not available."; ResyncView(); return; }
        S.Deinterlace = mode;
        _suppress = true; Deinterlace = mode; _suppress = false;
        Persist(); PushView(force: false); RaiseLabels();
        Status = mode.Length == 0 ? "Deinterlacing off" : "Deinterlacing: " + DeinterlaceText;
    }
    [RelayCommand] private void ResetDeinterlace() => SetDeinterlace("");

    // ------------------------------------------------------------------ resets and options
    private bool IsViewDefault => S.Zoom == 0 && S.AspectRatio.Length == 0 && S.Crop.Length == 0;

    private void ResetViewValues()
    {
        S.Zoom = 0; S.AspectRatio = ""; S.Crop = "";
        _suppress = true; ZoomSlider = 1; Aspect = ""; Crop = ""; CustomAspectText = ""; CropLeft = CropTop = CropRight = CropBottom = "0"; _suppress = false;
        Persist(); RaiseLabels();
    }

    /// <summary>The window re-reads the selection after a rejected value so a ComboBox never shows something that was not applied.</summary>
    private void ResyncView()
    {
        _suppress = true; Aspect = S.AspectRatio; Crop = S.Crop; Deinterlace = S.Deinterlace; _suppress = false;
        RaiseLabels();
    }

    /// <summary>Back to the untouched video: original picture, fit zoom, automatic aspect, no crop, no deinterlacing.</summary>
    [RelayCommand]
    private void ResetEverything()
    {
        ResetPictureValues();
        ResetViewValues();
        S.Deinterlace = ""; _suppress = true; Deinterlace = ""; _suppress = false;
        S.HdrOutput = VideoSettings.HdrAuto; _suppress = true; HdrOutput = S.HdrOutput; _suppress = false;
        OnPropertyChanged(nameof(HdrNote));
        Persist(); RaiseLabels();
        PushPicture(); PushView(force: false);
        Status = "All video settings reset";
    }

    partial void OnResetPictureOnNewMediaChanged(bool value) { if (_suppress) return; S.ResetPictureOnNewMedia = value; Persist(); }
    partial void OnResetViewOnNewMediaChanged(bool value) { if (_suppress) return; S.ResetViewOnNewMedia = value; Persist(); }
}
